using System.Security.Cryptography;

namespace Span.Services.ConnectionTransfer;

/// <summary>
/// SPAN 마이그레이션 패키지의 비밀번호 암호화.
/// PBKDF2(SHA-256)로 키를 유도하고 AES-256-GCM으로 payload를 보호한다.
/// </summary>
public static class SpanPackageCrypto
{
    private static readonly byte[] Magic = { (byte)'S', (byte)'P', (byte)'A', (byte)'N', (byte)'C', (byte)'1' };
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const int Iterations = 120_000;

    public static byte[] Encrypt(byte[] plaintext, string passphrase)
    {
        if (string.IsNullOrEmpty(passphrase))
            throw new ArgumentException("A passphrase is required for an encrypted package.", nameof(passphrase));

        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var key = Rfc2898DeriveBytes.Pbkdf2(
            passphrase, salt, Iterations, HashAlgorithmName.SHA256, KeySize);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagSize];

        using (var aes = new AesGcm(key, TagSize))
            aes.Encrypt(nonce, plaintext, ciphertext, tag);

        using var output = new MemoryStream();
        output.Write(Magic);
        output.Write(salt);
        output.Write(nonce);
        output.Write(tag);
        output.Write(ciphertext);
        return output.ToArray();
    }

    public static byte[] Decrypt(byte[] encrypted, string passphrase)
    {
        if (string.IsNullOrEmpty(passphrase))
            throw new ArgumentException("A passphrase is required for this package.", nameof(passphrase));

        int headerLength = Magic.Length + SaltSize + NonceSize + TagSize;
        if (encrypted.Length < headerLength)
            throw new InvalidDataException("The encrypted package is truncated.");

        var span = encrypted.AsSpan();
        if (!span[..Magic.Length].SequenceEqual(Magic))
            throw new InvalidDataException("The package is not a SPAN encrypted payload.");

        int offset = Magic.Length;
        var salt = span.Slice(offset, SaltSize).ToArray(); offset += SaltSize;
        var nonce = span.Slice(offset, NonceSize).ToArray(); offset += NonceSize;
        var tag = span.Slice(offset, TagSize).ToArray(); offset += TagSize;
        var ciphertext = span[offset..].ToArray();

        var key = Rfc2898DeriveBytes.Pbkdf2(
            passphrase, salt, Iterations, HashAlgorithmName.SHA256, KeySize);
        var plaintext = new byte[ciphertext.Length];

        using (var aes = new AesGcm(key, TagSize))
            aes.Decrypt(nonce, ciphertext, tag, plaintext);

        return plaintext;
    }
}
