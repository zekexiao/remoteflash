
namespace Remoteflash.Master;

[Flags]
public enum GrantPermission : byte
{
    View = 1,
    Input = 2,
    Clipboard = 4,
    File = 8,
}

public static class SessionGrant
{
    public const int Version = 6;
    public const int SignedSize = 207;
    public const int Size = SignedSize + Wire.SignatureSize;
    public const int MaxLeaseSeconds = 30;
    private const GrantPermission Defined = GrantPermission.View | GrantPermission.Input |
        GrantPermission.Clipboard | GrantPermission.File;

    internal sealed record Claims(string Id, string Actor, string Organization, byte[] HostHash,
        byte[] Controller, GrantPermission Permissions, ulong Expires);

    internal static Claims? DecodeVerified(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> issuer, string deployment,
        string device, ulong now)
    {
        if (bytes.Length != Size || !bytes[..4].SequenceEqual("RFSG"u8) || bytes[4] != Version ||
            !Protocol.ValidId(device) || !bytes.Slice(85, Wire.IdSize).SequenceEqual(Encoding.ASCII.GetBytes(device)) ||
            !bytes.Slice(5, 32).SequenceEqual(SHA256.HashData(issuer)) ||
            !bytes.Slice(37, 32).SequenceEqual(SHA256.HashData(Encoding.UTF8.GetBytes(deployment))))
            return null;
        var permissions = (GrantPermission)bytes[142];
        ulong issued = BinaryPrimitives.ReadUInt64LittleEndian(bytes[143..]);
        ulong expires = BinaryPrimitives.ReadUInt64LittleEndian(bytes[151..]);
        if ((permissions & GrantPermission.View) == 0 || (permissions & ~Defined) != 0 ||
            issued > now || expires <= now || expires - issued > MaxLeaseSeconds)
            return null;
        return new(Convert.ToHexStringLower(bytes.Slice(159, 16)), Convert.ToHexStringLower(bytes.Slice(126, 16)),
            Convert.ToHexStringLower(bytes.Slice(69, 16)), bytes.Slice(94, 32).ToArray(),
            bytes.Slice(175, 32).ToArray(), permissions, expires);
    }

    public static byte[] EncodeUnsigned(ReadOnlySpan<byte> issuer, string deployment, string organization, string device,
        ReadOnlySpan<byte> host, string actor, GrantPermission permissions, ulong issued, ulong expires,
        ReadOnlySpan<byte> jti, ReadOnlySpan<byte> controller)
    {
        if (issuer.Length != Wire.IdentityKeySize || host.Length != Wire.IdentityKeySize ||
            controller.Length != Wire.IdentityKeySize || jti.Length != 16 ||
            !Guid.TryParseExact(organization, "N", out _) || !AccountService.ValidUserId(actor) ||
            !Protocol.ValidId(device) || (permissions & GrantPermission.View) == 0 ||
            (permissions & ~Defined) != 0 || expires <= issued || expires - issued > MaxLeaseSeconds)
            throw new ArgumentException("Invalid managed session grant fields");

        byte[] bytes = new byte[SignedSize];
        "RFSG"u8.CopyTo(bytes);
        bytes[4] = Version;
        SHA256.HashData(issuer, bytes.AsSpan(5, 32));
        SHA256.HashData(Encoding.UTF8.GetBytes(deployment), bytes.AsSpan(37, 32));
        Convert.FromHexString(organization).CopyTo(bytes, 69);
        Encoding.ASCII.GetBytes(device, bytes.AsSpan(85, Wire.IdSize));
        SHA256.HashData(host, bytes.AsSpan(94, 32));
        Convert.FromHexString(actor).CopyTo(bytes, 126);
        bytes[142] = (byte)permissions;
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(143), issued);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(151), expires);
        jti.CopyTo(bytes.AsSpan(159));
        controller.CopyTo(bytes.AsSpan(175));
        return bytes;
    }
}
