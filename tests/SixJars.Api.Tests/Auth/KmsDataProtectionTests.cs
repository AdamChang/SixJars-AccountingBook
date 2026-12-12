using System.Xml.Linq;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SixJars.Api.Infrastructure;
using SixJars.Tests.Shared;
using Xunit;

namespace SixJars.Api.Tests.Auth;

/// <summary>
/// DataProtection 金鑰以 Cloud KMS 包住後才寫進 DB（2026-12-12 安全檢查 M2）：
/// 讀得到 DataProtectionKeys 表的人，沒有 KMS 解密權限就偽造不了登入 cookie 與 MCP token。
/// </summary>
public class KmsDataProtectionTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Keys_are_stored_encrypted_and_a_fresh_instance_can_decrypt_them()
    {
        var repository = new InMemoryXmlRepository();
        var cipher = new FakeKmsCipher();

        var protectedPayload = CreateProvider(repository, cipher).CreateProtector("test").Protect("hello");

        var stored = repository.GetAllElements().Should().ContainSingle().Subject.ToString();
        stored.Should().Contain("encryptedSecret").And.Contain(FakeKmsCipher.KeyName);
        stored.Should().NotContain("masterKey", "master key 的明文只能出現在 KMS 加密後的密文裡");
        cipher.EncryptCount.Should().Be(1);

        // 模擬另一個 Cloud Run instance：同一份 DB 金鑰，要靠 decryptorType 找到 KmsXmlDecryptor 才解得開。
        CreateProvider(repository, cipher).CreateProtector("test").Unprotect(protectedPayload).Should().Be("hello");
        cipher.DecryptCount.Should().BeGreaterThan(0);
    }

    [Fact]
    public void Startup_fails_without_kms_key_outside_development()
    {
        using var factory = new ApiFactory(
            "Host=127.0.0.1;Port=1;Database=x;Username=x;Password=x", useTestAuthentication: false,
            settings: new Dictionary<string, string>
            {
                ["environment"] = "Production",
                ["Authentication:Google:ClientId"] = "dummy-client-id",
                ["Authentication:Google:ClientSecret"] = "dummy-client-secret",
            });

        var act = () => factory.CreateClient();

        act.Should().Throw<InvalidOperationException>().WithMessage("*DataProtection__KmsKeyName*");
    }

    [Fact]
    public async Task Production_registers_the_kms_encryptor()
    {
        await using var factory = new ApiFactory(
            await postgres.CreateConnectionStringAsync(Ct),
            testServices: services => services.AddSingleton<IKmsCipher>(new FakeKmsCipher()),
            useTestAuthentication: false,
            settings: new Dictionary<string, string>
            {
                ["environment"] = "Production",
                ["Authentication:Google:ClientId"] = "dummy-client-id",
                ["Authentication:Google:ClientSecret"] = "dummy-client-secret",
                ["DataProtection:KmsKeyName"] = FakeKmsCipher.KeyName,
            });

        var options = factory.Services.GetRequiredService<IOptions<KeyManagementOptions>>().Value;

        options.XmlEncryptor.Should().BeOfType<KmsXmlEncryptor>();
    }

    /// <summary>
    /// 既有金鑰是明文時，app 要到產生新金鑰（約 90 天後）才會用到 KMS；忘了建 key 或授權，要在啟動時就失敗，
    /// 讓 Cloud Run 的新 revision 起不來、流量留在舊版，而不是幾個月後才登入不了。
    /// </summary>
    [Fact]
    public async Task Startup_fails_when_kms_is_unreachable()
    {
        using var factory = new ApiFactory(
            await postgres.CreateConnectionStringAsync(Ct),
            testServices: services => services.AddSingleton<IKmsCipher>(new BrokenKmsCipher()),
            useTestAuthentication: false,
            settings: new Dictionary<string, string>
            {
                ["environment"] = "Production",
                ["Authentication:Google:ClientId"] = "dummy-client-id",
                ["Authentication:Google:ClientSecret"] = "dummy-client-secret",
                ["DataProtection:KmsKeyName"] = FakeKmsCipher.KeyName,
            });

        var act = () => factory.CreateClient();

        act.Should().Throw<InvalidOperationException>().WithMessage("*KMS*").WithInnerException<UnauthorizedAccessException>();
    }

    /// <summary>本機與測試沒有 KMS：維持原本的行為（金鑰不加密），不需要 Google 憑證就能跑。</summary>
    [Fact]
    public async Task Development_without_kms_key_keeps_keys_unencrypted()
    {
        await using var factory = await ApiFactory.CreateAsync(postgres, Ct);

        var options = factory.Services.GetRequiredService<IOptions<KeyManagementOptions>>().Value;

        options.XmlEncryptor.Should().BeNull();
    }

    private static IDataProtectionProvider CreateProvider(IXmlRepository repository, IKmsCipher cipher)
    {
        var services = new ServiceCollection();
        services.AddSingleton(cipher);
        services.AddDataProtection()
            .SetApplicationName("SixJars")
            .ProtectKeysWithKms();
        services.Configure<KeyManagementOptions>(o => o.XmlRepository = repository);
        return services.BuildServiceProvider().GetRequiredService<IDataProtectionProvider>();
    }

    /// <summary>模擬 runtime service account 沒有這把 key 的權限。</summary>
    private sealed class BrokenKmsCipher : IKmsCipher
    {
        public string KeyName => FakeKmsCipher.KeyName;

        public byte[] Encrypt(byte[] plaintext) => throw new UnauthorizedAccessException("PermissionDenied");

        public byte[] Decrypt(byte[] ciphertext) => throw new UnauthorizedAccessException("PermissionDenied");
    }

    private sealed class InMemoryXmlRepository : IXmlRepository
    {
        private readonly List<XElement> _elements = [];

        public IReadOnlyCollection<XElement> GetAllElements() => _elements.Select(e => new XElement(e)).ToList();

        public void StoreElement(XElement element, string friendlyName) => _elements.Add(new XElement(element));
    }
}
