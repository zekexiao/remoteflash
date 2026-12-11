// Wire format shared with core/include/remoteflash/relay_protocol.h and
// relay_auth.h. Every length, offset and endianness below is fixed by that
// header; keep this file and the C++ forwarder in sync.
//
//   TFR3 | type | payload
//
// Multi-byte integers are little-endian except the advertised forwarder port
// and the peer info port, which the C++ side writes big-endian.

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Remoteflash.Master;

public static class Wire
{
    public const string Magic = "TFR3";

    public const int HeaderSize = 5;
    public const int IdSize = 9;
    public const int TokenSize = 16;
    public const int IdentityKeySize = 32;

    public const int RegisterSize = HeaderSize + IdSize + IdentityKeySize; // 46
    public const int RegisterProofNonceSize = 16;
    public const int SignatureSize = 64;
    public const int RegisterProofSize = RegisterProofNonceSize + SignatureSize; // 80
    public const int RegisterAckSize = HeaderSize + 1;                            // 6
    public const int LookupIdSize = HeaderSize + IdSize;                          // 14
    public const int LookupReplySize = HeaderSize + 1;                            // 6
    public const int LookupReplyOkSize = HeaderSize + 1 + TokenSize + 6 + IdentityKeySize; // 60
    public const int RelayTokenMacSize = 32;
    public const int LookupReplyOkMacSize = LookupReplyOkSize + RelayTokenMacSize;        // 92
    public const int PairOfferSize = HeaderSize + TokenSize + 6;                  // 27
    public const int PairOfferMacSize = PairOfferSize + RelayTokenMacSize;        // 59
    public const int BindSize = HeaderSize + TokenSize;                           // 21
    public const int BindMacSize = BindSize + RelayTokenMacSize;                  // 53
    public const int PeerInfoSize = HeaderSize + 6;                               // 11
    public const int PunchSize = HeaderSize;                                      // 5

    public const int AuthHeaderSize = 1 + 8 + 2;        // 11

    public const int DeviceCertType = 1;
    public const int DeviceCertSignedSize = 1 + IdSize + IdentityKeySize + 16 + 8 + 8 + 2; // 76
    public const int DeviceCertSize = DeviceCertSignedSize + SignatureSize;                // 140

    public const int ForwarderHelloSize = HeaderSize + 2 + 4 + 8 + 32; // 51
    public const int ForwarderHelloTimestampOffset = HeaderSize + 6;   // 11
    public const int ForwarderHelloMacOffset = ForwarderHelloTimestampOffset + 8; // 19
    // Optional extension after the base hello: version, u16 BE load, region
    // length, region, HMAC over everything after the type byte before it.
    public const byte ForwarderHelloExtVersion = 1;
    public const int MaxRegionSize = 32;
    public const int ForwarderHelloExtMinSize = ForwarderHelloSize + 4 + 32; // 87
    public const int ForwarderHelloExtMaxSize = ForwarderHelloExtMinSize + MaxRegionSize; // 119

    public const int NatProbeSize = HeaderSize + 4;         // 9
    public const int NatReplySize = HeaderSize + 4 + 4 + 2; // 15

    public const uint AuthTimestampSkewSeconds = 300;
    public const int MaxRecordSize = 1400;
}

public enum MessageType : byte
{
    Register = 1,
    RegisterAck = 2,
    LookupId = 3,
    LookupReply = 4,
    PeerInfo = 6,
    Punch = 7,
    ForwarderHello = 8,
    PairOffer = 9,
    Bind = 10,
    NatProbe = 11,
    NatReply = 12,
}

public enum ReplyStatus : byte
{
    Ok = 0,
    NotFound = 1,
    IdCollision = 2,
    NoForwarder = 3,
    Unauthorized = 4,
    IdMismatch = 5,

    /// <summary>Internal only: silently drop the request (duplicate replay).</summary>
    Discard = 255,
}

/// <summary>
/// The only authentication mode this master accepts. The wire format still
/// reserves 0 (open) and 1 (access key) for relays that offer them; an
/// enterprise master answers Unauthorized to both.
/// </summary>
public enum AuthMode : byte
{
    Account = 2,
}

public readonly record struct AuthInfo(AuthMode Mode, ulong Timestamp, byte[] Payload);

public sealed class DeviceCertificate
{
    public required string DeviceId { get; init; }
    public required byte[] HostKey { get; init; }
    public required byte[] TenantId { get; init; }
    public ulong IssuedAt { get; init; }
    public ulong NotAfter { get; init; }
    public ushort MaxBitrate { get; init; }
}

public static class Protocol
{
    public static bool IsControl(ReadOnlySpan<byte> data)
    {
        return data.Length >= 4 && data[..4].SequenceEqual("TFR3"u8);
    }

    /// <summary>A device id is exactly nine ASCII digits.</summary>
    public static bool ValidId(ReadOnlySpan<char> id)
    {
        if (id.Length != Wire.IdSize)
        {
            return false;
        }
        foreach (char c in id)
        {
            if (c < '0' || c > '9')
            {
                return false;
            }
        }
        return true;
    }

    public static bool ValidId(string? id) => id is not null && ValidId(id.AsSpan());

    public static ulong NowSeconds() => (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public static bool TimestampFresh(ulong timestamp)
    {
        ulong now = NowSeconds();
        ulong skew = now > timestamp ? now - timestamp : timestamp - now;
        return skew <= Wire.AuthTimestampSkewSeconds;
    }

    /// <summary>
    /// Mirrors relay_auth.h: derive a 32-byte key with SHA-256, then
    /// HMAC-SHA256. Any passphrase length stays usable.
    /// </summary>
    public static byte[] HmacSha256(string key, ReadOnlySpan<byte> data)
    {
        Span<byte> derived = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(key), derived);
        return HMACSHA256.HashData(derived, data);
    }

    public static byte[] TokenMac(ReadOnlySpan<byte> token, string secret) => HmacSha256(secret, token);

    public static bool VerifyTokenMac(ReadOnlySpan<byte> token, ReadOnlySpan<byte> mac, string secret)
    {
        if (secret.Length == 0)
        {
            return true;
        }
        if (mac.Length != Wire.RelayTokenMacSize)
        {
            return false;
        }
        byte[] expected = TokenMac(token, secret);
        return CryptographicOperations.FixedTimeEquals(expected, mac);
    }

    /// <summary>ForwarderHello uses the raw secret, not a SHA-256 derived key.</summary>
    public static byte[] ForwarderHelloMac(ReadOnlySpan<byte> message, string secret)
    {
        return HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret),
            message[Wire.HeaderSize..Wire.ForwarderHelloMacOffset]);
    }

    public static bool VerifyForwarderHello(ReadOnlySpan<byte> message, string secret)
    {
        if (secret.Length == 0)
        {
            return true;
        }
        if (message.Length < Wire.ForwarderHelloSize)
        {
            return false;
        }
        ulong timestamp = BinaryPrimitives.ReadUInt64LittleEndian(
            message[Wire.ForwarderHelloTimestampOffset..]);
        if (!TimestampFresh(timestamp))
        {
            return false;
        }
        byte[] expected = ForwarderHelloMac(message, secret);
        return CryptographicOperations.FixedTimeEquals(
            expected,
            message.Slice(Wire.ForwarderHelloMacOffset, 32));
    }

    public static bool ValidRegion(string region) =>
        region.Length <= Wire.MaxRegionSize && region.All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z')
            or (>= '0' and <= '9') or '.' or '_' or '-');

    public static byte[] ForwarderHelloExtMac(ReadOnlySpan<byte> message, string secret) =>
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), message[Wire.HeaderSize..^32]);

    /// <summary>
    /// Reads the load/region extension of an already verified ForwarderHello.
    /// Returns false for a base-only hello or a malformed or unauthenticated
    /// extension, which the caller treats as a hello without metadata.
    /// </summary>
    public static bool TryReadForwarderHelloExt(ReadOnlySpan<byte> message, string secret,
        out ushort activePairs, out string region)
    {
        activePairs = 0;
        region = "";
        if (message.Length < Wire.ForwarderHelloExtMinSize ||
            message[Wire.ForwarderHelloSize] != Wire.ForwarderHelloExtVersion)
        {
            return false;
        }
        int regionLength = message[Wire.ForwarderHelloSize + 3];
        if (regionLength > Wire.MaxRegionSize || message.Length != Wire.ForwarderHelloExtMinSize + regionLength)
        {
            return false;
        }
        if (secret.Length > 0 && !CryptographicOperations.FixedTimeEquals(
                ForwarderHelloExtMac(message, secret), message[^32..]))
        {
            return false;
        }
        string text = Encoding.ASCII.GetString(message.Slice(Wire.ForwarderHelloSize + 4, regionLength));
        if (!ValidRegion(text))
        {
            return false;
        }
        activePairs = BinaryPrimitives.ReadUInt16BigEndian(message[(Wire.ForwarderHelloSize + 1)..]);
        region = text;
        return true;
    }

    public static byte[] AppendAccountAuth(ReadOnlySpan<byte> message, int baseLength, ReadOnlySpan<byte> payload)
    {
        int start = baseLength;
        byte[] output = new byte[start + Wire.AuthHeaderSize + payload.Length];
        message[..baseLength].CopyTo(output);
        output[start] = (byte)AuthMode.Account;
        BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(start + 1), NowSeconds());
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(start + 9), (ushort)payload.Length);
        payload.CopyTo(output.AsSpan(start + Wire.AuthHeaderSize));
        return output;
    }

    /// <summary>
    /// Verifies the account authentication tail: an account-mode header whose
    /// payload carries a signature from the account control plane. A message
    /// without a tail, or with any other mode, is rejected.
    /// </summary>
    public static bool TryVerifyAuth(ReadOnlySpan<byte> message, int baseLength,
        ReadOnlySpan<byte> accountPublicKey, out AuthInfo info)
    {
        info = default;
        if (accountPublicKey.Length == 0 || message.Length < baseLength + Wire.AuthHeaderSize)
        {
            return false;
        }
        AuthMode mode = (AuthMode)message[baseLength];
        ulong timestamp = BinaryPrimitives.ReadUInt64LittleEndian(message[(baseLength + 1)..]);
        int payloadLength = BinaryPrimitives.ReadUInt16LittleEndian(message[(baseLength + 9)..]);
        if (mode != AuthMode.Account || payloadLength < Wire.SignatureSize ||
            message.Length != baseLength + Wire.AuthHeaderSize + payloadLength)
        {
            return false;
        }
        ReadOnlySpan<byte> payload = message[(baseLength + Wire.AuthHeaderSize)..];
        ReadOnlySpan<byte> signature = payload[^Wire.SignatureSize..];
        if (!Ed25519Ops.Verify(accountPublicKey, payload[..^Wire.SignatureSize], signature))
        {
            return false;
        }
        info = new AuthInfo(mode, timestamp, payload.ToArray());
        return true;
    }

    public static DeviceCertificate? DecodeDeviceCert(ReadOnlySpan<byte> payload)
    {
        if (payload.Length != Wire.DeviceCertSize || payload[0] != Wire.DeviceCertType)
        {
            return null;
        }
        int offset = 1 + Wire.IdSize + Wire.IdentityKeySize + 16;
        return new DeviceCertificate
        {
            DeviceId = Encoding.ASCII.GetString(payload.Slice(1, Wire.IdSize)),
            HostKey = payload.Slice(1 + Wire.IdSize, Wire.IdentityKeySize).ToArray(),
            TenantId = payload.Slice(1 + Wire.IdSize + Wire.IdentityKeySize, 16).ToArray(),
            IssuedAt = BinaryPrimitives.ReadUInt64LittleEndian(payload[offset..]),
            NotAfter = BinaryPrimitives.ReadUInt64LittleEndian(payload[(offset + 8)..]),
            MaxBitrate = BinaryPrimitives.ReadUInt16LittleEndian(payload[(offset + 16)..]),
        };
    }

    public static byte[] WriteRegister(string id, ReadOnlySpan<byte> hostKey)
    {
        byte[] output = new byte[Wire.RegisterSize];
        Encoding.ASCII.GetBytes(Wire.Magic, output);
        output[4] = (byte)MessageType.Register;
        Encoding.ASCII.GetBytes(id, output.AsSpan(5));
        hostKey[..Wire.IdentityKeySize].CopyTo(output.AsSpan(5 + Wire.IdSize));
        return output;
    }

    public static byte[] WriteLookupId(string id)
    {
        byte[] output = new byte[Wire.LookupIdSize];
        Encoding.ASCII.GetBytes(Wire.Magic, output);
        output[4] = (byte)MessageType.LookupId;
        Encoding.ASCII.GetBytes(id, output.AsSpan(5));
        return output;
    }

    public static byte[] WriteRegisterAck(ReplyStatus status)
    {
        byte[] output = new byte[Wire.RegisterAckSize];
        Encoding.ASCII.GetBytes(Wire.Magic, output);
        output[4] = (byte)MessageType.RegisterAck;
        output[5] = (byte)status;
        return output;
    }

    public static byte[] WriteLookupReply(ReplyStatus status)
    {
        byte[] output = new byte[Wire.LookupReplySize];
        Encoding.ASCII.GetBytes(Wire.Magic, output);
        output[4] = (byte)MessageType.LookupReply;
        output[5] = (byte)status;
        return output;
    }

    public static byte[] WriteLookupReplyOk(ReadOnlySpan<byte> token, byte[]? tokenMac,
        ReadOnlySpan<byte> forwarderIp, ReadOnlySpan<byte> forwarderPort, ReadOnlySpan<byte> hostKey)
    {
        bool mac = tokenMac is not null;
        byte[] output = new byte[mac ? Wire.LookupReplyOkMacSize : Wire.LookupReplyOkSize];
        Encoding.ASCII.GetBytes(Wire.Magic, output);
        output[4] = (byte)MessageType.LookupReply;
        output[5] = (byte)ReplyStatus.Ok;
        token[..Wire.TokenSize].CopyTo(output.AsSpan(6));
        int offset = 6 + Wire.TokenSize;
        if (mac)
        {
            tokenMac.AsSpan().CopyTo(output.AsSpan(offset));
            offset += Wire.RelayTokenMacSize;
        }
        forwarderIp[..4].CopyTo(output.AsSpan(offset));
        forwarderPort[..2].CopyTo(output.AsSpan(offset + 4));
        offset += 6;
        hostKey[..Wire.IdentityKeySize].CopyTo(output.AsSpan(offset));
        return output;
    }

    public static byte[] WritePairOffer(ReadOnlySpan<byte> token, byte[]? tokenMac,
        ReadOnlySpan<byte> forwarderIp, ReadOnlySpan<byte> forwarderPort)
    {
        bool mac = tokenMac is not null;
        byte[] output = new byte[mac ? Wire.PairOfferMacSize : Wire.PairOfferSize];
        Encoding.ASCII.GetBytes(Wire.Magic, output);
        output[4] = (byte)MessageType.PairOffer;
        token[..Wire.TokenSize].CopyTo(output.AsSpan(5));
        int offset = 5 + Wire.TokenSize;
        if (mac)
        {
            tokenMac.AsSpan().CopyTo(output.AsSpan(offset));
            offset += Wire.RelayTokenMacSize;
        }
        forwarderIp[..4].CopyTo(output.AsSpan(offset));
        forwarderPort[..2].CopyTo(output.AsSpan(offset + 4));
        return output;
    }

    public static byte[] WriteBind(ReadOnlySpan<byte> token, byte[]? tokenMac)
    {
        bool mac = tokenMac is not null;
        byte[] output = new byte[mac ? Wire.BindMacSize : Wire.BindSize];
        Encoding.ASCII.GetBytes(Wire.Magic, output);
        output[4] = (byte)MessageType.Bind;
        token[..Wire.TokenSize].CopyTo(output.AsSpan(5));
        if (mac)
        {
            tokenMac.AsSpan().CopyTo(output.AsSpan(5 + Wire.TokenSize));
        }
        return output;
    }

    public static byte[] WritePeerInfo(ReadOnlySpan<byte> ip, ReadOnlySpan<byte> port)
    {
        byte[] output = new byte[Wire.PeerInfoSize];
        Encoding.ASCII.GetBytes(Wire.Magic, output);
        output[4] = (byte)MessageType.PeerInfo;
        ip[..4].CopyTo(output.AsSpan(5));
        port[..2].CopyTo(output.AsSpan(9));
        return output;
    }

    public static byte[] WritePunch()
    {
        byte[] output = new byte[Wire.PunchSize];
        Encoding.ASCII.GetBytes(Wire.Magic, output);
        output[4] = (byte)MessageType.Punch;
        return output;
    }

    public static byte[] WriteNatReply(ReadOnlySpan<byte> cookie, ReadOnlySpan<byte> ip, ReadOnlySpan<byte> port)
    {
        byte[] output = new byte[Wire.NatReplySize];
        Encoding.ASCII.GetBytes(Wire.Magic, output);
        output[4] = (byte)MessageType.NatReply;
        cookie[..4].CopyTo(output.AsSpan(5));
        ip[..4].CopyTo(output.AsSpan(9));
        port[..2].CopyTo(output.AsSpan(13));
        return output;
    }
}
