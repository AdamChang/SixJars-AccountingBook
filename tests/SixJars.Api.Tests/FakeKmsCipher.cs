using System.Security.Cryptography;
using SixJars.Api.Infrastructure;

namespace SixJars.Api.Tests;

/// <summary>
/// 不連 Google 的 <see cref="IKmsCipher"/>：以 XOR 做可逆轉換，密文裡看不出原本的 XML，並加上前綴驗證「確實是經過它加密的」。
/// </summary>
internal sealed class FakeKmsCipher : IKmsCipher
{
    public const string KeyName = "projects/test/locations/asia-east1/keyRings/sixjars/cryptoKeys/dataprotection";

    private static readonly byte[] Prefix = "FAKEKMS:"u8.ToArray();

    public int EncryptCount { get; private set; }

    public int DecryptCount { get; private set; }

    string IKmsCipher.KeyName => KeyName;

    public byte[] Encrypt(byte[] plaintext)
    {
        EncryptCount++;
        return [.. Prefix, .. plaintext.Select(b => (byte)(b ^ 0x5A))];
    }

    public byte[] Decrypt(byte[] ciphertext)
    {
        DecryptCount++;
        if (!ciphertext.AsSpan().StartsWith(Prefix))
        {
            throw new CryptographicException("不是 FakeKmsCipher 產生的密文。");
        }

        return [.. ciphertext.Skip(Prefix.Length).Select(b => (byte)(b ^ 0x5A))];
    }
}
