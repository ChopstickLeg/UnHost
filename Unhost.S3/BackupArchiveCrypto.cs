using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Unhost.S3;

/// <summary>
/// Encrypts and decrypts UnHost control-plane backup archives using PBKDF2-HMAC-SHA256 + AES-256-GCM.
/// Wire format (all integers big-endian):
///   [0..4)   Magic: "UHBK"
///   [4]      Version: 0x01
///   [5..9)   PBKDF2 iterations (uint32)
///   [9..41)  Salt (32 bytes)
///   [41..53) AES-GCM nonce (12 bytes)
///   [53..69) AES-GCM authentication tag (16 bytes)
///   [69..)   Ciphertext
/// Header bytes [0..53) are bound as AES-GCM Associated Authenticated Data (AAD).
/// </summary>
public static class BackupArchiveCrypto
{
    public const int DefaultIterations = 600_000;
    public const int MinIterations = 100_000;
    public const int MaxIterations = 5_000_000;
    public const int MinPassphraseLength = 12;
    public const int MaxPassphraseLength = 1024;

    private static readonly byte[] Magic = "UHBK"u8.ToArray();
    private const byte FormatVersion = 1;
    private const int SaltSize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const int HeaderSize = 4 + 1 + 4 + SaltSize + NonceSize; // 53
    private const int MinArchiveSize = HeaderSize + TagSize;         // 69

    public static string ValidatePassphrase(string? passphrase)
    {
        if (string.IsNullOrEmpty(passphrase) ||
            string.IsNullOrWhiteSpace(passphrase) ||
            passphrase.Length < MinPassphraseLength ||
            passphrase.Length > MaxPassphraseLength)
        {
            throw new S3OperationException(400,
                $"Enter a backup passphrase between {MinPassphraseLength} and {MaxPassphraseLength} characters.");
        }

        return passphrase;
    }

    public static byte[] Encrypt(ReadOnlySpan<byte> plaintext, string passphrase, int iterations = DefaultIterations)
    {
        ValidatePassphrase(passphrase);
        if (iterations is < MinIterations or > MaxIterations)
            throw new ArgumentOutOfRangeException(nameof(iterations));

        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var key = DeriveKey(passphrase, salt, iterations);

        try
        {
            var output = new byte[HeaderSize + TagSize + plaintext.Length];
            Magic.CopyTo(output, 0);
            output[4] = FormatVersion;
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(5, 4), (uint)iterations);
            salt.CopyTo(output, 9);
            nonce.CopyTo(output, 41);

            var aad = output.AsSpan(0, HeaderSize);
            var tag = output.AsSpan(HeaderSize, TagSize);
            var ciphertext = output.AsSpan(HeaderSize + TagSize);

            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
            return output;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public static byte[] Decrypt(ReadOnlySpan<byte> encryptedArchive, string passphrase)
    {
        if (string.IsNullOrEmpty(passphrase) || passphrase.Length > MaxPassphraseLength)
        {
            throw new S3OperationException(400, "Enter the backup passphrase.");
        }

        if (encryptedArchive.Length < MinArchiveSize || !encryptedArchive[..4].SequenceEqual(Magic))
        {
            throw new S3OperationException(422,
                "The selected file is not a valid UnHost encrypted backup archive.");
        }

        var version = encryptedArchive[4];
        if (version != FormatVersion)
        {
            throw new S3OperationException(422,
                $"Unsupported backup archive format version {version}. Upgrade UnHost before restoring this backup.");
        }

        var iterations = BinaryPrimitives.ReadUInt32BigEndian(encryptedArchive.Slice(5, 4));
        if (iterations is < MinIterations or > MaxIterations)
        {
            throw new S3OperationException(422,
                "The backup archive header is invalid or corrupted.");
        }

        var salt = encryptedArchive.Slice(9, SaltSize);
        var nonce = encryptedArchive.Slice(41, NonceSize);
        var aad = encryptedArchive[..HeaderSize];
        var tag = encryptedArchive.Slice(HeaderSize, TagSize);
        var ciphertext = encryptedArchive[(HeaderSize + TagSize)..];

        var key = DeriveKey(passphrase, salt, (int)iterations);
        try
        {
            var plaintext = new byte[ciphertext.Length];
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
            return plaintext;
        }
        catch (AuthenticationTagMismatchException ex)
        {
            throw new S3OperationException(422,
                "The backup passphrase is incorrect or the backup archive has been modified.",
                ex);
        }
        catch (CryptographicException ex)
        {
            throw new S3OperationException(422,
                "Could not decrypt the backup archive. Verify the passphrase and try again.",
                ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] DeriveKey(string passphrase, ReadOnlySpan<byte> salt, int iterations)
    {
        var passwordBytes = Encoding.UTF8.GetBytes(passphrase);
        try
        {
            return Rfc2898DeriveBytes.Pbkdf2(passwordBytes, salt, iterations, HashAlgorithmName.SHA256, KeySize);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
        }
    }
}
