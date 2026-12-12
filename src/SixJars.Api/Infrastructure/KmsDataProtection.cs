using System.Text;
using System.Xml.Linq;
using Google.Cloud.Kms.V1;
using Google.Protobuf;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.Options;

namespace SixJars.Api.Infrastructure;

/// <summary>
/// 以 Google Cloud KMS 包住 DataProtection 金鑰再寫進 DB（2026-12-12 安全檢查 M2）。
/// 金鑰同時加密登入 cookie 與 MCP 的 authorization code／access token；包住之後，只讀得到 DataProtectionKeys 表
/// （備份外流、DB 帳號外洩）偽造不了它們，還必須有 runtime service account 的 KMS 解密權限。
/// </summary>
/// <remarks>
/// <para>
/// 自己寫 encryptor 而不用 <c>Google.Cloud.AspNetCore.DataProtection.Kms</c>：那個套件停在 2022 年的 1.0.0-alpha04，
/// 依賴 DataProtection 6.0 與舊版 Kms.V1。這裡只是把 XML 交給 GA 的 <see cref="KeyManagementServiceClient"/> 加解密再 base64，
/// 密碼學本身由 KMS 負責。
/// </para>
/// <para>
/// 這只防「讀」不防「寫」：DataProtection 會接受沒加密的金鑰，能寫 DataProtectionKeys 表的人可以塞自己的金鑰。
/// 但能寫 DB 的人本來就能直接改帳本，不另外防。
/// </para>
/// </remarks>
internal static class KmsDataProtection
{
    /// <summary>
    /// 以 DI 裡的 <see cref="IKmsCipher"/> 加密新產生的金鑰；解密由寫在金鑰 XML 裡的 <see cref="KmsXmlDecryptor"/> 負責。
    /// </summary>
    public static IDataProtectionBuilder ProtectKeysWithKms(this IDataProtectionBuilder builder)
    {
        builder.Services.AddSingleton<IConfigureOptions<KeyManagementOptions>>(services =>
            new ConfigureOptions<KeyManagementOptions>(o => o.XmlEncryptor = new KmsXmlEncryptor(services.GetRequiredService<IKmsCipher>())));
        return builder;
    }
}

/// <summary>
/// 啟動時以 KMS 加解密一次探測值，失敗就讓 app 起不來（Cloud Run 的 startup probe 不會過，流量留在舊版）。
/// </summary>
/// <remarks>
/// 沒有這一步時，設定錯誤會被藏很久：DB 裡還是明文金鑰時，app 只有在產生新金鑰（約 90 天一次）才用到 KMS，
/// 漏建 key 或漏授權的版本照樣部署成功，幾個月後才突然沒人能登入。代價是每次冷啟動多兩次 KMS 呼叫。
/// </remarks>
internal sealed class KmsStartupCheck(IKmsCipher cipher) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var probe = "SixJars KMS startup check"u8.ToArray();
        try
        {
            // IKmsCipher 只有同步 API（見 GoogleKmsCipher）；這裡只在啟動時跑一次。
            if (!cipher.Decrypt(cipher.Encrypt(probe)).AsSpan().SequenceEqual(probe))
            {
                throw new InvalidOperationException("KMS 解密結果與原文不符。");
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"無法以 Cloud KMS key {cipher.KeyName} 加解密 DataProtection 金鑰：確認 key 已建立，" +
                "且 runtime service account 有 roles/cloudkms.cryptoKeyEncrypterDecrypter（docs/deploy.md §7.1）。", ex);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>對稱加解密的 KMS key；正式環境是 <see cref="GoogleKmsCipher"/>，測試換成不連網路的假實作。</summary>
internal interface IKmsCipher
{
    /// <summary>CryptoKey 的完整資源名稱，記在金鑰 XML 裡方便排查（解密一律用目前設定的 key）。</summary>
    string KeyName { get; }

    byte[] Encrypt(byte[] plaintext);

    byte[] Decrypt(byte[] ciphertext);
}

/// <summary>
/// Cloud KMS 的 <see cref="IKmsCipher"/>。認證走 Application Default Credentials：Cloud Run 上就是 runtime service account，
/// 它只需要這把 key 的 <c>roles/cloudkms.cryptoKeyEncrypterDecrypter</c>。
/// </summary>
/// <remarks>
/// <para>client 延遲到第一次加解密才建立：DataProtection 在啟動時就會解析 options，沒有憑證的環境不該因此起不來。</para>
/// <para>
/// 用同步 API 是因為 <see cref="IXmlEncryptor"/>／<see cref="IXmlDecryptor"/> 只有同步介面。
/// 呼叫只發生在產生新金鑰（約 90 天一次）與每個 instance 載入金鑰環時（啟動後與每 24 小時），不在一般請求的路徑上。
/// </para>
/// </remarks>
internal sealed class GoogleKmsCipher(string keyName) : IKmsCipher
{
    /// <summary>綁在密文上的 AAD：同一把 KMS key 若日後也拿來加密別的東西，那些密文不能被當成 DataProtection 金鑰解開。</summary>
    private static readonly ByteString AdditionalAuthenticatedData = ByteString.CopyFromUtf8("SixJars.DataProtection.v1");

    private readonly Lazy<KeyManagementServiceClient> _client = new(KeyManagementServiceClient.Create);

    public string KeyName => keyName;

    public byte[] Encrypt(byte[] plaintext) =>
        _client.Value.Encrypt(new EncryptRequest
        {
            Name = keyName,
            Plaintext = ByteString.CopyFrom(plaintext),
            AdditionalAuthenticatedData = AdditionalAuthenticatedData,
        }).Ciphertext.ToByteArray();

    public byte[] Decrypt(byte[] ciphertext) =>
        _client.Value.Decrypt(new DecryptRequest
        {
            Name = keyName,
            Ciphertext = ByteString.CopyFrom(ciphertext),
            AdditionalAuthenticatedData = AdditionalAuthenticatedData,
        }).Plaintext.ToByteArray();
}

internal sealed class KmsXmlEncryptor(IKmsCipher cipher) : IXmlEncryptor
{
    public EncryptedXmlInfo Encrypt(XElement plaintextElement)
    {
        var plaintext = Encoding.UTF8.GetBytes(plaintextElement.ToString(SaveOptions.DisableFormatting));
        var element = new XElement(KmsXmlDecryptor.ElementName,
            new XComment(" 以 Google Cloud KMS 加密；解密需要 runtime service account 對這把 key 的 cloudkms.cryptoKeyEncrypterDecrypter "),
            new XElement(KmsXmlDecryptor.KeyNameElementName, cipher.KeyName),
            new XElement(KmsXmlDecryptor.ValueElementName, Convert.ToBase64String(cipher.Encrypt(plaintext))));
        return new EncryptedXmlInfo(element, typeof(KmsXmlDecryptor));
    }
}

/// <summary>
/// DataProtection 依金鑰 XML 裡記錄的型別名稱建立 decryptor，只會傳入 <see cref="IServiceProvider"/>，
/// 所以 <see cref="IKmsCipher"/> 從 DI 取得，而不是建構子注入。
/// </summary>
internal sealed class KmsXmlDecryptor(IServiceProvider services) : IXmlDecryptor
{
    public const string ElementName = "encryptedKey";
    public const string KeyNameElementName = "kmsKeyName";
    public const string ValueElementName = "value";

    public XElement Decrypt(XElement encryptedElement)
    {
        var cipher = services.GetService<IKmsCipher>()
            ?? throw new InvalidOperationException(
                "DataProtection 金鑰以 Cloud KMS 加密，但沒有設定 DataProtection__KmsKeyName：讀不到這組金鑰。");
        var value = encryptedElement.Element(ValueElementName)?.Value
            ?? throw new InvalidOperationException($"KMS 加密的金鑰缺少 <{ValueElementName}>。");
        var plaintext = cipher.Decrypt(Convert.FromBase64String(value));
        return XElement.Parse(Encoding.UTF8.GetString(plaintext));
    }
}
