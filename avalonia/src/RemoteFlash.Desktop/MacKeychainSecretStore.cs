using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace RemoteFlash.Desktop;

// macOS credential protection. A random AES-GCM key lives in the login
// Keychain; each protected value remains a self-contained blob in control.json,
// matching the DPAPI/Keystore contract used by the shared view model. The key
// itself is piped to the security tool's password prompt so it never appears
// in a process command line.
public sealed class MacKeychainSecretStore : ISecretStore
{
    private const string Service = "remoteflash";
    private const string Account = "avalonia-secret-key";
    private const string Prefix = "v1.";
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private readonly object _gate = new();
    private byte[]? _key;

    public string? Protect(string plaintext)
    {
        var key = EnsureKey();
        if (key is null)
            return null;
        var plain = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var tag = new byte[TagSize];
        var cipher = new byte[plain.Length];
        using (var aes = new AesGcm(key, TagSize))
            aes.Encrypt(nonce, plain, cipher, tag);
        var packed = new byte[NonceSize + TagSize + cipher.Length];
        Buffer.BlockCopy(nonce, 0, packed, 0, NonceSize);
        Buffer.BlockCopy(tag, 0, packed, NonceSize, TagSize);
        Buffer.BlockCopy(cipher, 0, packed, NonceSize + TagSize, cipher.Length);
        return Prefix + Convert.ToBase64String(packed);
    }

    public string? Unprotect(string blob)
    {
        if (!blob.StartsWith(Prefix, StringComparison.Ordinal))
            return null;
        byte[] packed;
        try
        {
            packed = Convert.FromBase64String(blob[Prefix.Length..]);
        }
        catch (FormatException)
        {
            return null;
        }
        if (packed.Length < NonceSize + TagSize)
            return null;
        var key = EnsureKey();
        if (key is null)
            return null;
        var nonce = packed.AsSpan(0, NonceSize);
        var tag = packed.AsSpan(NonceSize, TagSize);
        var cipher = packed.AsSpan(NonceSize + TagSize);
        var plain = new byte[cipher.Length];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, cipher, tag, plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private byte[]? EnsureKey()
    {
        lock (_gate)
        {
            if (_key is not null)
                return _key;
            var existing = RunSecurity(["find-generic-password", "-a", Account, "-s", Service, "-w"], null);
            if (existing.Success && !string.IsNullOrWhiteSpace(existing.Stdout))
            {
                try
                {
                    var decoded = Convert.FromBase64String(existing.Stdout.Trim());
                    if (decoded.Length == 32)
                    {
                        _key = decoded;
                        return _key;
                    }
                }
                catch (FormatException)
                {
                }
            }

            var created = RandomNumberGenerator.GetBytes(32);
            var encoded = Convert.ToBase64String(created);
            // With -w as the final option, security(1) prompts twice instead of
            // taking the secret in argv. Feed both prompts through stdin.
            var add = RunSecurity(["add-generic-password", "-a", Account, "-s", Service, "-U", "-w"],
                encoded + "\n" + encoded + "\n");
            if (!add.Success)
                return null;
            _key = created;
            return _key;
        }
    }

    private static (bool Success, string Stdout) RunSecurity(string[] arguments, string? stdin)
    {
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = "/usr/bin/security",
                RedirectStandardInput = stdin is not null,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start);
            if (process is null)
                return (false, "");
            if (stdin is not null)
            {
                process.StandardInput.Write(stdin);
                process.StandardInput.Close();
            }
            var stdout = process.StandardOutput.ReadToEnd();
            _ = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(5000))
            {
                try
                {
                    process.Kill();
                }
                catch (InvalidOperationException)
                {
                }
                return (false, "");
            }
            return (process.ExitCode == 0, stdout);
        }
        catch (Exception)
        {
            return (false, "");
        }
    }
}
