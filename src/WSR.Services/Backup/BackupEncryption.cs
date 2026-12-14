using System.Security.Cryptography;
using System.Text;

namespace WSR.Services.Backup;

/// <summary>
/// Client-side authenticated encryption (AES-256-GCM + PBKDF2-HMAC-SHA256) for
/// Cloudflare R2 backups. Format: [Magic "WSR1" (4B)][Salt (16B)][Nonce (12B)][Tag (16B)][Ciphertext].
/// Fails closed on wrong passphrase or tampered ciphertext.
/// </summary>
public static class BackupEncryption
{
    private static readonly byte[] Magic = "WSR1"u8.ToArray();
    private const int SaltLength = 16;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private const int KeyLength = 32;
    private const int Pbkdf2Iterations = 210_000;

    public static byte[] Encrypt(ReadOnlySpan<byte> plaintext, string passphrase)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(passphrase);

        var salt = RandomNumberGenerator.GetBytes(SaltLength);
        var nonce = RandomNumberGenerator.GetBytes(NonceLength);
        var key = DeriveKey(passphrase, salt);
        try
        {
            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[TagLength];
            using var aes = new AesGcm(key, TagLength);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, associatedData: Magic);

            var output = new byte[Magic.Length + SaltLength + NonceLength + TagLength + ciphertext.Length];
            var offset = 0;
            Magic.CopyTo(output, offset); offset += Magic.Length;
            salt.CopyTo(output, offset); offset += SaltLength;
            nonce.CopyTo(output, offset); offset += NonceLength;
            tag.CopyTo(output, offset); offset += TagLength;
            ciphertext.CopyTo(output, offset);
            return output;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public static byte[] Decrypt(ReadOnlySpan<byte> envelope, string passphrase)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(passphrase);

        var headerLength = Magic.Length + SaltLength + NonceLength + TagLength;
        if (envelope.Length < headerLength || !envelope[..Magic.Length].SequenceEqual(Magic))
        {
            throw new InvalidDataException("Backup payload is not a valid WSR encrypted envelope.");
        }

        var offset = Magic.Length;
        var salt = envelope.Slice(offset, SaltLength); offset += SaltLength;
        var nonce = envelope.Slice(offset, NonceLength); offset += NonceLength;
        var tag = envelope.Slice(offset, TagLength); offset += TagLength;
        var ciphertext = envelope[offset..];

        var key = DeriveKey(passphrase, salt);
        try
        {
            var plaintext = new byte[ciphertext.Length];
            using var aes = new AesGcm(key, TagLength);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, associatedData: Magic);
            return plaintext;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] DeriveKey(string passphrase, ReadOnlySpan<byte> salt)
    {
        var passwordBytes = Encoding.UTF8.GetBytes(passphrase);
        try
        {
            return Rfc2898DeriveBytes.Pbkdf2(
                passwordBytes,
                salt,
                Pbkdf2Iterations,
                HashAlgorithmName.SHA256,
                KeyLength);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
        }
    }
}
