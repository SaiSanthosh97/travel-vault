using System.Security.Cryptography;
using System.Text;

namespace TravelVault.Core.Security;

/// <summary>Turns the user's backup password into the backup's encryption key (PBKDF2-SHA256, 600,000 rounds, random salt).</summary>
public static class BackupKey
{
    public const int SaltSize = 16;
    public const int DefaultIterations = 600_000;
    public const int MinPasswordLength = 8;

    public static byte[] Derive(string password, ReadOnlySpan<byte> salt, int iterations = DefaultIterations) =>
        // Normalised, so the same letters typed on another keyboard give the same key.
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormC)), salt, iterations, HashAlgorithmName.SHA256, AeadBox.KeySize);
}
