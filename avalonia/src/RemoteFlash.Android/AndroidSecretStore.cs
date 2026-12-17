using System.Text;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;

namespace RemoteFlash.Android;

// Android Keystore-backed AES-GCM. The key never leaves the Keystore; the
// blob in control.json only contains the random IV and ciphertext. Any failure
// returns null so the caller drops the secret instead of writing plaintext.
public sealed class AndroidSecretStore : ISecretStore
{
    private const string Alias = "remoteflash-control-secrets";

    private static readonly object Gate = new();
    private static IKey? _key;

    public string? Protect(string plaintext)
    {
        try
        {
            lock (Gate)
            {
                var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
                cipher.Init(CipherMode.EncryptMode, GetKey());
                var iv = cipher.GetIV();
                if (iv is not { Length: > 0 and <= 255 })
                    return null;
                var encrypted = cipher.DoFinal(Encoding.UTF8.GetBytes(plaintext));
                if (encrypted is null)
                    return null;

                var blob = new byte[2 + iv.Length + encrypted.Length];
                blob[0] = 1;
                blob[1] = (byte)iv.Length;
                Buffer.BlockCopy(iv, 0, blob, 2, iv.Length);
                Buffer.BlockCopy(encrypted, 0, blob, 2 + iv.Length, encrypted.Length);
                return Convert.ToBase64String(blob);
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    public string? Unprotect(string blob)
    {
        try
        {
            var bytes = Convert.FromBase64String(blob);
            if (bytes.Length < 3 || bytes[0] != 1)
                return null;
            var ivLength = bytes[1];
            if (ivLength is 0 or > 32 || bytes.Length < 2 + ivLength + 16)
                return null;

            var iv = new byte[ivLength];
            var ciphertext = new byte[bytes.Length - 2 - ivLength];
            Buffer.BlockCopy(bytes, 2, iv, 0, ivLength);
            Buffer.BlockCopy(bytes, 2 + ivLength, ciphertext, 0, ciphertext.Length);

            lock (Gate)
            {
                var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
                cipher.Init(CipherMode.DecryptMode, GetKey(), new GCMParameterSpec(128, iv));
                var plain = cipher.DoFinal(ciphertext);
                return plain is null ? null : Encoding.UTF8.GetString(plain);
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static IKey GetKey()
    {
        if (_key is not null)
            return _key;

        var store = Java.Security.KeyStore.GetInstance("AndroidKeyStore")!;
        store.Load((Java.Security.KeyStore.ILoadStoreParameter?)null);
        if (!store.ContainsAlias(Alias))
        {
            var generator = Javax.Crypto.KeyGenerator.GetInstance("AES", "AndroidKeyStore")!;
            var spec = new KeyGenParameterSpec.Builder(
                    Alias,
                    KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
                .SetBlockModes(KeyProperties.BlockModeGcm)
                .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)
                .SetKeySize(256)
                .SetRandomizedEncryptionRequired(true)
                .Build();
            generator.Init(spec);
            generator.GenerateKey();
        }

        _key = store.GetKey(Alias, null)! ?? throw new InvalidOperationException("Keystore key unavailable");
        return _key;
    }
}
