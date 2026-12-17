// Ed25519 helpers backed by BouncyCastle. The .NET base library does not
// expose a portable Ed25519 implementation on every platform this relay
// targets, so the account control plane uses one pure-managed implementation
// for signing and verification alike.


namespace Remoteflash.Master;

public static class Ed25519Ops
{
    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != Wire.IdentityKeySize || signature.Length != Wire.SignatureSize)
        {
            return false;
        }
        try
        {
            var verifier = new Ed25519Signer();
            verifier.Init(false, new Ed25519PublicKeyParameters(publicKey.ToArray(), 0));
            byte[] buffer = data.ToArray();
            verifier.BlockUpdate(buffer, 0, buffer.Length);
            return verifier.VerifySignature(signature.ToArray());
        }
        catch (Exception)
        {
            // A malformed point is a rejected signature, not a server error.
            return false;
        }
    }

    public static byte[] Sign(ReadOnlySpan<byte> seed, ReadOnlySpan<byte> data)
    {
        if (seed.Length != Wire.IdentityKeySize)
        {
            throw new ArgumentException("ed25519 seed must be 32 bytes", nameof(seed));
        }
        var signer = new Ed25519Signer();
        signer.Init(true, new Ed25519PrivateKeyParameters(seed.ToArray(), 0));
        byte[] buffer = data.ToArray();
        signer.BlockUpdate(buffer, 0, buffer.Length);
        return signer.GenerateSignature();
    }
}
