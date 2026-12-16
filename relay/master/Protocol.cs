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
    public const int ResourcePolicyAckSize = 87;
    public const int FileBatchReportSignedSize = 56;
    public const int FileBatchReportSize = FileBatchReportSignedSize + SignatureSize; // 120
    public const int FileBatchReplySignedSize = 57;
    public const int FileBatchReplySize = FileBatchReplySignedSize + SignatureSize; // 121
    public const int SessionStateSignedSize = 39;
    public const int SessionStateSize = SessionStateSignedSize + SignatureSize;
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

    public const int DeviceCertType = 2;
    public const int DeviceCertSignedSize = 1 + IdSize + IdentityKeySize + 16 + 8 + 8; // 74
    public const int DeviceCertSize = DeviceCertSignedSize + SignatureSize;                // 138

    public const int ForwarderHelloSize = HeaderSize + 2 + 4 + 8 + 32; // 51
    public const int ForwarderHelloTimestampOffset = HeaderSize + 6;   // 11
    public const int ForwarderHelloMacOffset = ForwarderHelloTimestampOffset + 8; // 19
    // Mandatory credit-capable extension: version, u16 BE load, region
    // length, region, HMAC over everything after the type byte before it.
    public const byte ForwarderHelloExtVersion = 2;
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
    ResourcePolicyAck = 60,
    SessionState = 61,
    SessionRevoke = 62,
    FileBatchReport = 63,
    FileBatchReply = 64,
}

/// <summary>Master decision in a signed FileBatchReply.</summary>
public enum FileBatchDecision : byte
{
    Accepted = 0,
    Rejected = 1,
}

public enum FileBatchReason : byte
{
    None = 0,
    Quota = 1,
    Policy = 2,
    Invalid = 3,
    Unavailable = 4,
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

    internal static bool VerifySessionState(ReadOnlySpan<byte> data, ReadOnlySpan<byte> hostKey, ulong now,
        out string session, out bool active, out ulong issued)
    {
        session = "";
        active = false;
        issued = 0;
        if (data.Length != Wire.SessionStateSize || !IsControl(data) || data[4] != (byte)MessageType.SessionState ||
            data[30] > 1 || !ValidId(Encoding.ASCII.GetString(data.Slice(5, Wire.IdSize)))) return false;
        issued = BinaryPrimitives.ReadUInt64LittleEndian(data[31..]);
        if ((issued > now ? issued - now : now - issued) > 30 ||
            !Ed25519Ops.Verify(hostKey, data[..Wire.SessionStateSignedSize], data[Wire.SessionStateSignedSize..])) return false;
        session = Convert.ToHexStringLower(data.Slice(14, 16));
        active = data[30] == 1;
        return true;
    }

    internal static bool VerifyFileBatchReport(ReadOnlySpan<byte> data, ReadOnlySpan<byte> hostKey, ulong now,
        out string device, out string batchId, out byte direction, out byte state, out long declared, out long bytes)
    {
        device = "";
        batchId = "";
        direction = 0;
        state = 0;
        declared = 0;
        bytes = 0;
        if (data.Length != Wire.FileBatchReportSize || !IsControl(data) ||
            data[4] != (byte)MessageType.FileBatchReport)
            return false;
        device = Encoding.ASCII.GetString(data.Slice(5, Wire.IdSize));
        if (!ValidId(device)) return false;
        batchId = Convert.ToHexStringLower(data.Slice(14, 16));
        direction = data[30];
        state = data[31];
        if (direction > 1 || state > 4) return false;
        declared = BinaryPrimitives.ReadInt64LittleEndian(data[32..]);
        bytes = BinaryPrimitives.ReadInt64LittleEndian(data[40..]);
        ulong timestamp = BinaryPrimitives.ReadUInt64LittleEndian(data[48..]);
        if (declared < 0 || bytes < 0 || (timestamp > now ? timestamp - now : now - timestamp) > 300)
            return false;
        return Ed25519Ops.Verify(hostKey, data[..Wire.FileBatchReportSignedSize],
            data[Wire.FileBatchReportSignedSize..]);
    }

    internal static byte[] WriteFileBatchReply(string device, string batchId, byte direction, bool accepted,
        byte reason, long declared, ulong reportTimestamp, AccountService account)
    {
        if (!ValidId(device) || batchId.Length != 32 || !batchId.All(char.IsAsciiHexDigitLower) ||
            direction > 1 || reason > (byte)FileBatchReason.Unavailable || declared < 0)
            throw new ArgumentException("Invalid file batch reply fields");
        byte[] output = new byte[Wire.FileBatchReplySize];
        Span<byte> signed = output.AsSpan(0, Wire.FileBatchReplySignedSize);
        "TFR3"u8.CopyTo(signed);
        signed[4] = (byte)MessageType.FileBatchReply;
        Encoding.ASCII.GetBytes(device, signed.Slice(5, Wire.IdSize));
        Convert.FromHexString(batchId).CopyTo(signed.Slice(14, 16));
        signed[30] = direction;
        signed[31] = (byte)(accepted ? FileBatchDecision.Accepted : FileBatchDecision.Rejected);
        signed[32] = reason;
        BinaryPrimitives.WriteInt64LittleEndian(signed.Slice(33), declared);
        BinaryPrimitives.WriteUInt64LittleEndian(signed.Slice(41), reportTimestamp);
        BinaryPrimitives.WriteUInt64LittleEndian(signed.Slice(49), NowSeconds());
        account.Sign(signed).CopyTo(output.AsSpan(Wire.FileBatchReplySignedSize));
        return output;
    }

    internal static bool VerifyFileBatchReply(ReadOnlySpan<byte> data, ReadOnlySpan<byte> issuerKey, ulong now,
        out string device, out string batchId, out byte direction, out FileBatchDecision decision,
        out FileBatchReason reason, out long declared, out ulong reportTimestamp, out ulong issued)
    {
        device = "";
        batchId = "";
        direction = 0;
        decision = FileBatchDecision.Rejected;
        reason = FileBatchReason.Invalid;
        declared = 0;
        reportTimestamp = 0;
        issued = 0;
        if (data.Length != Wire.FileBatchReplySize || !IsControl(data) ||
            data[4] != (byte)MessageType.FileBatchReply || data[31] > (byte)FileBatchDecision.Rejected ||
            data[32] > (byte)FileBatchReason.Unavailable || data[30] > 1)
            return false;
        device = Encoding.ASCII.GetString(data.Slice(5, Wire.IdSize));
        if (!ValidId(device)) return false;
        batchId = Convert.ToHexStringLower(data.Slice(14, 16));
        direction = data[30];
        decision = (FileBatchDecision)data[31];
        reason = (FileBatchReason)data[32];
        declared = BinaryPrimitives.ReadInt64LittleEndian(data[33..]);
        reportTimestamp = BinaryPrimitives.ReadUInt64LittleEndian(data[41..]);
        issued = BinaryPrimitives.ReadUInt64LittleEndian(data[49..]);
        if (declared < 0 ||
            (reportTimestamp > now ? reportTimestamp - now : now - reportTimestamp) > 300 ||
            (issued > now ? issued - now : now - issued) > 300 ||
            !Ed25519Ops.Verify(issuerKey, data[..Wire.FileBatchReplySignedSize],
                data[Wire.FileBatchReplySignedSize..]))
            return false;
        return true;
    }

    internal static byte[] WriteSessionRevoke(string device, string session, AccountService account)
    {
        if (!ValidId(device) || session.Length != 32) throw new ArgumentException("Invalid session target");
        byte[] output = new byte[Wire.SessionStateSize];
        "TFR3"u8.CopyTo(output);
        output[4] = (byte)MessageType.SessionRevoke;
        Encoding.ASCII.GetBytes(device, output.AsSpan(5, Wire.IdSize));
        Convert.FromHexString(session).CopyTo(output, 14);
        BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(31), NowSeconds());
        account.Sign(output.AsSpan(0, Wire.SessionStateSignedSize)).CopyTo(output, Wire.SessionStateSignedSize);
        return output;
    }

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

    public static byte[] TokenMac(ReadOnlySpan<byte> token, string secret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(secret);
        if (token.Length != Wire.TokenSize) throw new ArgumentException("Invalid token size", nameof(token));
        return HmacSha256(secret, [.. "RF-credit-v2:"u8, .. token]);
    }

    public static bool VerifyTokenMac(ReadOnlySpan<byte> token, ReadOnlySpan<byte> mac, string secret)
    {
        if (string.IsNullOrWhiteSpace(secret) || token.Length != Wire.TokenSize || mac.Length != Wire.RelayTokenMacSize)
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

    public static bool VerifyForwarderHello(ReadOnlySpan<byte> message, string secret) =>
        TryReadForwarderHelloExt(message, secret, out _, out _);

    private static bool VerifyHelloPrefix(ReadOnlySpan<byte> message, string secret)
    {
        if (string.IsNullOrWhiteSpace(secret) || message.Length < Wire.ForwarderHelloSize ||
            !IsControl(message) || message[4] != (byte)MessageType.ForwarderHello)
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
    /// Verifies both signatures and the mandatory credit capability before
    /// returning any scheduling metadata. No legacy fallback.
    /// </summary>
    public static bool TryReadForwarderHelloExt(ReadOnlySpan<byte> message, string secret,
        out ushort activePairs, out string region)
    {
        activePairs = 0;
        region = "";
        if (message.Length < Wire.ForwarderHelloExtMinSize ||
            message[Wire.ForwarderHelloSize] != Wire.ForwarderHelloExtVersion || !VerifyHelloPrefix(message, secret))
        {
            return false;
        }
        int regionLength = message[Wire.ForwarderHelloSize + 3];
        if (regionLength > Wire.MaxRegionSize || message.Length != Wire.ForwarderHelloExtMinSize + regionLength)
        {
            return false;
        }
        if (!CryptographicOperations.FixedTimeEquals(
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

    public static byte[] WriteRegisterAck(ReplyStatus status, ReadOnlySpan<byte> policy = default)
    {
        byte[] output = new byte[Wire.RegisterAckSize + policy.Length];
        policy.CopyTo(output.AsSpan(Wire.RegisterAckSize));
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
