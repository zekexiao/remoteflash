using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace RemoteFlash.Desktop;

// Linux has no DPAPI. Secrets in control.json are sealed with AES-256-GCM
// under a random per-user key kept in $XDG_CONFIG_HOME/remoteflash/secret.key
// (mode 0600). Like DPAPI's user scope this protects against copies of
// control.json, not against code running as the same user.
[SupportedOSPlatform("linux")]
public sealed class LinuxSecretStore : ISecretStore
{
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const string Prefix = "rf1:";
    private readonly byte[]? _key;

    public LinuxSecretStore()
    {
        _key = LoadOrCreateKey();
    }

    // False when the key file cannot be read or created; Program does not
    // install the store then, so encrypted blobs are never rewritten.
    public bool Ready => _key is not null;

    public string? Protect(string plaintext)
    {
        if (_key is null)
            return null;
        var plain = Encoding.UTF8.GetBytes(plaintext);
        var output = new byte[NonceSize + TagSize + plain.Length];
        var nonce = output.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(_key, TagSize);
        aes.Encrypt(nonce, plain, output.AsSpan(NonceSize + TagSize), output.AsSpan(NonceSize, TagSize));
        return Prefix + Convert.ToBase64String(output);
    }

    public string? Unprotect(string blob)
    {
        if (_key is null || !blob.StartsWith(Prefix, StringComparison.Ordinal))
            return null;
        try
        {
            var data = Convert.FromBase64String(blob[Prefix.Length..]);
            if (data.Length < NonceSize + TagSize)
                return null;
            var plain = new byte[data.Length - NonceSize - TagSize];
            using var aes = new AesGcm(_key, TagSize);
            aes.Decrypt(data.AsSpan(0, NonceSize), data.AsSpan(NonceSize + TagSize), data.AsSpan(NonceSize, TagSize),
                        plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch (FormatException)
        {
            return null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static byte[]? LoadOrCreateKey()
    {
        try
        {
            var root = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (string.IsNullOrEmpty(root))
                root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            var dir = Path.Combine(root, "remoteflash");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "secret.key");
            if (File.Exists(path))
            {
                var existing = File.ReadAllBytes(path);
                return existing.Length == 32 ? existing : null;
            }
            var key = RandomNumberGenerator.GetBytes(32);
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            };
            using (var stream = new FileStream(path, options))
                stream.Write(key);
            return key;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
