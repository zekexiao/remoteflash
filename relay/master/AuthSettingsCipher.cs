using System.Security.Cryptography;
using System.Text.Json;

namespace Remoteflash.Master;

// Keep the delivery credentials and their destination in one authenticated envelope.
internal sealed class AuthSettingsCipher
{
    internal const string RowKey = "settings:aes-gcm:v1";
    private static ReadOnlySpan<byte> Context => "remoteflash/master/auth-settings/v1"u8;
    private readonly byte[] _key = new byte[32];

    internal AuthSettingsCipher(byte[] seed)
    {
        try { HKDF.DeriveKey(HashAlgorithmName.SHA256, seed.AsSpan(), _key.AsSpan(), salt: default, info: Context); }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    internal string Protect(AuthSettings settings)
    {
        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(settings);
        try
        {
            var envelope = new byte[28 + plaintext.Length];
            var nonce = envelope.AsSpan(0, 12);
            RandomNumberGenerator.Fill(nonce);
            using var cipher = new AesGcm(_key, 16);
            cipher.Encrypt(nonce, plaintext, envelope.AsSpan(28), envelope.AsSpan(12, 16), Context);
            return Convert.ToBase64String(envelope);
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    internal AuthSettings Unprotect(string value)
    {
        try
        {
            var envelope = Convert.FromBase64String(value);
            if (envelope.Length <= 28) throw new FormatException();
            byte[] plaintext = new byte[envelope.Length - 28];
            try
            {
                using var cipher = new AesGcm(_key, 16);
                cipher.Decrypt(envelope.AsSpan(0, 12), envelope.AsSpan(28), envelope.AsSpan(12, 16), plaintext, Context);
                return JsonSerializer.Deserialize<AuthSettings>(plaintext) ?? throw new JsonException();
            }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
        {
            throw new InvalidOperationException("Cannot authenticate saved settings. Restore the matching database and account.ed25519 from backup.", ex);
        }
    }
}
