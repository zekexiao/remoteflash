using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Xunit;

namespace Remoteflash.Master.Tests;

public static class TestKeys
{
    public static byte[] HostKey()
    {
        byte[] key = new byte[Wire.IdentityKeySize];
        for (int i = 0; i < key.Length; i++)
        {
            key[i] = (byte)i;
        }
        return key;
    }

    public static (Ed25519PrivateKeyParameters Private, byte[] Public) Generate()
    {
        var privateKey = new Ed25519PrivateKeyParameters(RandomNumberGenerator.GetBytes(32), 0);
        return (privateKey, privateKey.GeneratePublicKey().GetEncoded());
    }

    public static byte[] Sign(Ed25519PrivateKeyParameters privateKey, ReadOnlySpan<byte> data)
    {
        var signer = new Ed25519Signer();
        signer.Init(true, privateKey);
        byte[] buffer = data.ToArray();
        signer.BlockUpdate(buffer, 0, buffer.Length);
        return signer.GenerateSignature();
    }

    public static bool Verify(byte[] publicKey, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        var verifier = new Ed25519Signer();
        verifier.Init(false, new Ed25519PublicKeyParameters(publicKey, 0));
        byte[] buffer = data.ToArray();
        verifier.BlockUpdate(buffer, 0, buffer.Length);
        return verifier.VerifySignature(signature.ToArray());
    }

    public static byte[] BuildCert(string id, byte[] hostKey, byte[] tenant, Ed25519PrivateKeyParameters privateKey)
    {
        ulong now = Protocol.NowSeconds();
        byte[] output = new byte[Wire.DeviceCertSize];
        output[0] = Wire.DeviceCertType;
        Encoding.ASCII.GetBytes(id, output.AsSpan(1, Wire.IdSize));
        hostKey.CopyTo(output.AsSpan(1 + Wire.IdSize));
        tenant.CopyTo(output.AsSpan(1 + Wire.IdSize + Wire.IdentityKeySize));
        int offset = 1 + Wire.IdSize + Wire.IdentityKeySize + 16;
        BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(offset), now);
        BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(offset + 8), now + 3600);
        Sign(privateKey, output.AsSpan(0, Wire.DeviceCertSignedSize))
            .CopyTo(output.AsSpan(Wire.DeviceCertSignedSize));
        return output;
    }
}

public sealed class ProtocolTests
{
    private static (Ed25519PrivateKeyParameters Account, byte[] Public) NewAccountKey() => TestKeys.Generate();

    /// <summary>A register message with a valid account authentication tail.</summary>
    private static byte[] AccountMessage((Ed25519PrivateKeyParameters Account, byte[] Public) account,
        byte[]? hostKey = null)
    {
        hostKey ??= TestKeys.HostKey();
        byte[] tenant = Enumerable.Range(0, 16).Select(i => (byte)(100 + i)).ToArray();
        byte[] cert = TestKeys.BuildCert("123456789", hostKey, tenant, account.Account);
        return Protocol.AppendAccountAuth(
            Protocol.WriteRegister("123456789", hostKey), Wire.RegisterSize, cert);
    }

    [Fact]
    public void ManagedSessionGrantMatchesCppVector()
    {
        const string expected =
            "524653470666687aadf862bd776c8fc18b8e9f8e20089714856ee233b3902a591d0d5f2925b7bd55c11b781b" +
            "0ccc43aa6e57f9dadf0660e9d1d4e27e0979ee43a407d454ae000102030405060708090a0b0c0d0e0f313233" +
            "343536373839630dcd2966c4336691125448bbb25b4ff412a49c732db2c8abc1b8581bd710dd101112131415" +
            "161718191a1b1c1d1e1f0508070605040302011807060504030201202122232425262728292a2b2c2d2e2f30" +
            "3132333435363738393a3b3c3d3e3f404142434445464748494a4b4c4d4e4f";
        byte[] Range(int from, int length) => Enumerable.Range(from, length).Select(i => (byte)i).ToArray();
        byte[] bytes = SessionGrant.EncodeUnsigned(new byte[32], "deploy", "000102030405060708090a0b0c0d0e0f",
            "123456789", Range(0, 32), "101112131415161718191a1b1c1d1e1f",
            GrantPermission.View | GrantPermission.Clipboard, 0x0102030405060708, 0x0102030405060718,
            Range(32, 16), Range(48, 32));
        Assert.Equal(271, SessionGrant.Size);
        Assert.Equal(Convert.FromHexString(expected), bytes);
    }

    [Fact]
    public void WireSizesMatchTheCppHeader()
    {
        Assert.Equal(46, Wire.RegisterSize);
        Assert.Equal(14, Wire.LookupIdSize);
        Assert.Equal(6, Wire.RegisterAckSize);
        Assert.Equal(60, Wire.LookupReplyOkSize);
        Assert.Equal(92, Wire.LookupReplyOkMacSize);
        Assert.Equal(27, Wire.PairOfferSize);
        Assert.Equal(59, Wire.PairOfferMacSize);
        Assert.Equal(21, Wire.BindSize);
        Assert.Equal(53, Wire.BindMacSize);
        Assert.Equal(51, Wire.ForwarderHelloSize);
        Assert.Equal(2, Wire.DeviceCertType);
        Assert.Equal(138, Wire.DeviceCertSize);
        Assert.Equal(74, Wire.DeviceCertSignedSize);
        Assert.Equal(275, Wire.RegisterSize + Wire.AuthHeaderSize + Wire.DeviceCertSize + Wire.RegisterProofSize);
        Assert.Equal(11, Wire.AuthHeaderSize);
        Assert.Equal(80, Wire.RegisterProofSize);
        Assert.Equal(15, Wire.NatReplySize);
        // The single packet limit still holds.
        Assert.True(Wire.ForwarderHelloExtMaxSize < 1200);
    }

    [Fact]
    public void AccountAuthRoundTrips()
    {
        (Ed25519PrivateKeyParameters accountKey, byte[] publicKey) = NewAccountKey();
        byte[] hostKey = TestKeys.HostKey();
        byte[] tenant = Enumerable.Range(0, 16).Select(i => (byte)(100 + i)).ToArray();
        byte[] cert = TestKeys.BuildCert("123456789", hostKey, tenant, accountKey);
        byte[] message = Protocol.AppendAccountAuth(
            Protocol.WriteRegister("123456789", hostKey), Wire.RegisterSize, cert);

        Assert.Equal(Wire.RegisterSize + Wire.AuthHeaderSize + Wire.DeviceCertSize, message.Length);
        Assert.True(Protocol.TryVerifyAuth(message, Wire.RegisterSize, publicKey, out AuthInfo info));
        Assert.Equal(AuthMode.Account, info.Mode);
        Assert.Equal(cert, info.Payload);

        DeviceCertificate? decoded = Protocol.DecodeDeviceCert(info.Payload);
        Assert.NotNull(decoded);
        Assert.Equal("123456789", decoded!.DeviceId);
        Assert.Equal(3600UL, decoded.NotAfter - decoded.IssuedAt);
        Assert.Equal(tenant, decoded.TenantId);
        Assert.Equal(hostKey, decoded.HostKey);

        // A flipped byte inside the signed payload breaks the signature.
        byte[] tampered = (byte[])message.Clone();
        tampered[Wire.RegisterSize + Wire.AuthHeaderSize + 10] ^= 1;
        Assert.False(Protocol.TryVerifyAuth(tampered, Wire.RegisterSize, publicKey, out _));

        // Another account key does not verify the signature either.
        (_, byte[] otherKey) = NewAccountKey();
        Assert.False(Protocol.TryVerifyAuth(message, Wire.RegisterSize, otherKey, out _));

        // Without the account public key nothing can be verified.
        Assert.False(Protocol.TryVerifyAuth(message, Wire.RegisterSize, [], out _));
    }

    [Fact]
    public void IdentityCertificateRejectsRetiredTypeAndEmbeddedBitrate()
    {
        var account = NewAccountKey();
        byte[] cert = TestKeys.BuildCert("123456789", TestKeys.HostKey(), new byte[16], account.Account);
        Assert.Equal(2, cert[0]);
        byte[] withBitrate = [.. cert.AsSpan(0, 74), 30, 0, .. cert.AsSpan(74)];
        Assert.Null(Protocol.DecodeDeviceCert(withBitrate));
        cert[0] = 1;
        Assert.Null(Protocol.DecodeDeviceCert(cert));
    }

    [Fact]
    public void TryVerifyAuthRejectsAnyOtherMode()
    {
        (Ed25519PrivateKeyParameters accountKey, byte[] publicKey) = NewAccountKey();
        byte[] message = AccountMessage(account: (accountKey, publicKey));
        Assert.True(Protocol.TryVerifyAuth(message, Wire.RegisterSize, publicKey, out _));

        // The wire format still reserves 0 (open) and 1 (access key); the
        // enterprise master answers neither.
        foreach (byte mode in new byte[] { 0, 1, 3 })
        {
            byte[] other = (byte[])message.Clone();
            other[Wire.RegisterSize] = mode;
            Assert.False(Protocol.TryVerifyAuth(other, Wire.RegisterSize, publicKey, out _));
        }
    }

    [Fact]
    public void TryVerifyAuthRejectsAMessageWithoutAnAuthTail()
    {
        (Ed25519PrivateKeyParameters accountKey, byte[] publicKey) = NewAccountKey();
        byte[] message = AccountMessage(account: (accountKey, publicKey));

        // No tail at all.
        byte[] bare = Protocol.WriteRegister("123456789", TestKeys.HostKey());
        Assert.False(Protocol.TryVerifyAuth(bare, Wire.RegisterSize, publicKey, out _));

        // A tail that stops in the middle.
        Assert.False(Protocol.TryVerifyAuth(
            message.AsSpan(0, Wire.RegisterSize + Wire.AuthHeaderSize).ToArray(), Wire.RegisterSize, publicKey, out _));
        Assert.False(Protocol.TryVerifyAuth(
            message.AsSpan(0, message.Length - 1).ToArray(), Wire.RegisterSize, publicKey, out _));

        // A tail whose payload length does not match the message.
        byte[] lying = (byte[])message.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(lying.AsSpan(Wire.RegisterSize + 9), Wire.DeviceCertSize + 1);
        Assert.False(Protocol.TryVerifyAuth(lying, Wire.RegisterSize, publicKey, out _));
    }

    [Fact]
    public void RegisterProofIsSignedByTheHostKey()
    {
        (Ed25519PrivateKeyParameters accountKey, byte[] accountPublicKey) = NewAccountKey();
        (Ed25519PrivateKeyParameters hostKey, byte[] hostPublicKey) = NewAccountKey();
        byte[] cert = TestKeys.BuildCert("123456789", hostPublicKey, new byte[16], accountKey);
        byte[] message = Protocol.AppendAccountAuth(
            Protocol.WriteRegister("123456789", hostPublicKey), Wire.RegisterSize, cert);

        // The host appends a nonce and its own signature over everything before.
        byte[] nonce = new byte[Wire.RegisterProofNonceSize];
        RandomNumberGenerator.Fill(nonce);
        byte[] signed = [.. message, .. nonce];
        byte[] complete = [.. signed, .. TestKeys.Sign(hostKey, signed)];
        int accountRegisterSize = Wire.RegisterSize + Wire.AuthHeaderSize + Wire.DeviceCertSize;

        Assert.Equal(accountRegisterSize + Wire.RegisterProofSize, complete.Length);

        // The account tail is verified over the credential part of the message.
        Assert.True(Protocol.TryVerifyAuth(complete.AsSpan(0, accountRegisterSize).ToArray(),
            Wire.RegisterSize, accountPublicKey, out _));

        // The host signature covers everything before it, including the nonce.
        Assert.True(Ed25519Ops.Verify(hostPublicKey,
            complete.AsSpan(0, complete.Length - Wire.SignatureSize),
            complete.AsSpan(complete.Length - Wire.SignatureSize)));

        // Another host key does not.
        (_, byte[] otherHostKey) = NewAccountKey();
        Assert.False(Ed25519Ops.Verify(otherHostKey,
            complete.AsSpan(0, complete.Length - Wire.SignatureSize),
            complete.AsSpan(complete.Length - Wire.SignatureSize)));
    }

    [Fact]
    public void RegisterWithProofVerifiesThroughTheMasterPath()
    {
        (Ed25519PrivateKeyParameters accountKey, byte[] accountPublicKey) = NewAccountKey();
        (Ed25519PrivateKeyParameters hostKey, byte[] hostPublicKey) = NewAccountKey();
        byte[] cert = TestKeys.BuildCert("123456789", hostPublicKey, new byte[16], accountKey);
        byte[] message = Protocol.AppendAccountAuth(
            Protocol.WriteRegister("123456789", hostPublicKey), Wire.RegisterSize, cert);
        byte[] nonce = new byte[Wire.RegisterProofNonceSize];
        RandomNumberGenerator.Fill(nonce);
        byte[] signed = [.. message, .. nonce];
        byte[] complete = [.. signed, .. TestKeys.Sign(hostKey, signed)];

        // The master verifies the tail over the credential part of a complete
        // message; handing it the whole message used to reject every host.
        Assert.True(Master.TryVerifyRegisterTail(complete, accountPublicKey, out AuthInfo info));
        Assert.Equal(AuthMode.Account, info.Mode);
        Assert.Equal(cert, info.Payload);

        // A message without the proof, or with a truncated one, is not a
        // complete register.
        Assert.False(Master.TryVerifyRegisterTail(message, accountPublicKey, out _));
        Assert.False(Master.TryVerifyRegisterTail(complete.AsSpan(0, complete.Length - 1).ToArray(), accountPublicKey,
            out _));

        // Another account key does not verify.
        (_, byte[] otherAccountKey) = NewAccountKey();
        Assert.False(Master.TryVerifyRegisterTail(complete, otherAccountKey, out _));
    }

    [Fact]
    public void DeviceIdsAreNineDigits()
    {
        Assert.True(Protocol.ValidId("123456789"));
        Assert.False(Protocol.ValidId("12345678"));
        Assert.False(Protocol.ValidId("1234567890"));
        Assert.False(Protocol.ValidId("12345678a"));
        Assert.False(Protocol.ValidId(""));
        Assert.False(Protocol.ValidId((string?)null));
        byte[] register = Protocol.WriteRegister("123456789", TestKeys.HostKey());
        Assert.True(Protocol.ValidId(Encoding.ASCII.GetString(register, 5, Wire.IdSize)));
    }

    [Fact]
    public void TokenAndForwarderHelloMac()
    {
        byte[] token = Encoding.ASCII.GetBytes("0123456789abcdef");
        byte[] mac = Protocol.TokenMac(token, "secret");
        Assert.Equal("72ce6d2979a6ad18510d7564e9a59bbb9e7920fa8241d186585c78e9793bad5f", Convert.ToHexStringLower(mac));
        Assert.False(Protocol.VerifyTokenMac(token, Protocol.HmacSha256("secret", token), "secret"));
        Assert.False(Protocol.VerifyTokenMac(token, mac, ""));
        Assert.True(Protocol.VerifyTokenMac(token, mac, "secret"));
        Assert.False(Protocol.VerifyTokenMac(token, mac, "other"));

        byte[] hello = new byte[Wire.ForwarderHelloSize];
        Encoding.ASCII.GetBytes(Wire.Magic, hello);
        hello[4] = (byte)MessageType.ForwarderHello;
        BinaryPrimitives.WriteUInt16BigEndian(hello.AsSpan(5), 47811);
        new byte[] { 203, 0, 113, 9 }.CopyTo(hello.AsSpan(7));
        BinaryPrimitives.WriteUInt64LittleEndian(hello.AsSpan(Wire.ForwarderHelloTimestampOffset),
            Protocol.NowSeconds());
        Protocol.ForwarderHelloMac(hello, "forwarder")
            .CopyTo(hello.AsSpan(Wire.ForwarderHelloMacOffset));
        Assert.False(Protocol.VerifyForwarderHello(hello, "forwarder"));
        hello[7] ^= 1;
        Assert.False(Protocol.VerifyForwarderHello(hello, "forwarder"));
    }

    [Fact]
    public void ForwarderHelloExtensionLayout()
    {
        Assert.Equal(87, Wire.ForwarderHelloExtMinSize);
        Assert.Equal(119, Wire.ForwarderHelloExtMaxSize);
        Assert.True(Wire.ForwarderHelloExtMaxSize < 1200);

        // Same bytes as testForwarderHelloExtension in tests/core_tests.cpp.
        byte[] hello = new byte[91];
        Encoding.ASCII.GetBytes(Wire.Magic, hello);
        hello[4] = (byte)MessageType.ForwarderHello;
        BinaryPrimitives.WriteUInt16BigEndian(hello.AsSpan(5), 0xBAC3);
        new byte[] { 203, 0, 113, 9 }.CopyTo(hello.AsSpan(7));
        BinaryPrimitives.WriteUInt64LittleEndian(hello.AsSpan(Wire.ForwarderHelloTimestampOffset),
            Protocol.NowSeconds());
        Protocol.ForwarderHelloMac(hello.AsSpan(0, Wire.ForwarderHelloSize), "forwarder")
            .CopyTo(hello.AsSpan(Wire.ForwarderHelloMacOffset));
        new byte[] { 2, 0x01, 0x02, 4, (byte)'s', (byte)'h', (byte)'-', (byte)'1' }
            .CopyTo(hello.AsSpan(Wire.ForwarderHelloSize));
        Protocol.ForwarderHelloExtMac(hello, "forwarder").CopyTo(hello.AsSpan(59));

        Assert.False(Protocol.VerifyForwarderHello(hello, ""));
        Assert.True(Protocol.VerifyForwarderHello(hello, "forwarder"));
        Assert.True(Protocol.TryReadForwarderHelloExt(hello, "forwarder", out ushort pairs, out string region));
        Assert.Equal(0x0102, pairs);
        Assert.Equal("sh-1", region);

        Assert.False(Protocol.TryReadForwarderHelloExt(hello, "other", out _, out _));
        Assert.False(Protocol.TryReadForwarderHelloExt(hello.AsSpan(0, 90), "forwarder", out _, out _));
        Assert.False(Protocol.TryReadForwarderHelloExt(hello.AsSpan(0, Wire.ForwarderHelloSize), "forwarder",
            out _, out _));
        hello[51] = 1;
        Protocol.ForwarderHelloExtMac(hello, "forwarder").CopyTo(hello.AsSpan(59));
        Assert.False(Protocol.VerifyForwarderHello(hello, "forwarder"));
        hello[51] = 2; // Version must be authenticated, not just parsed.
        Assert.False(Protocol.VerifyForwarderHello(hello, "forwarder"));
        hello[Wire.ForwarderHelloSize + 4] = (byte)' ';
        Protocol.ForwarderHelloExtMac(hello, "forwarder").CopyTo(hello.AsSpan(59));
        Assert.False(Protocol.TryReadForwarderHelloExt(hello, "forwarder", out _, out _));
        hello[55] = (byte)'s';
        hello[Wire.ForwarderHelloMacOffset] ^= 1;
        Protocol.ForwarderHelloExtMac(hello, "forwarder").CopyTo(hello.AsSpan(59));
        Assert.False(Protocol.VerifyForwarderHello(hello, "forwarder"));
    }

    [Fact]
    public void LookupReplyLayout()
    {
        byte[] token = new byte[Wire.TokenSize];
        byte[] mac = new byte[Wire.RelayTokenMacSize];
        byte[] ip = [203, 0, 113, 7];
        byte[] port = [0xB8, 0x23];
        byte[] host = TestKeys.HostKey();

        byte[] reply = Protocol.WriteLookupReplyOk(token, mac, ip, port, host);
        Assert.Equal(Wire.LookupReplyOkMacSize, reply.Length);
        Assert.Equal((byte)ReplyStatus.Ok, reply[5]);
        Assert.Equal(0xB8, reply[6 + Wire.TokenSize + Wire.RelayTokenMacSize + 4]);

        byte[] legacy = Protocol.WriteLookupReplyOk(token, null, ip, port, host);
        Assert.Equal(Wire.LookupReplyOkSize, legacy.Length);
    }
}
