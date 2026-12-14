using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Remoteflash.Master.Tests;

public sealed class RelayCreditTests
{
    private sealed class Fixture
    {
        public readonly AccountService Account;
        public readonly string Owner, Device;
        public long Now = (long)Protocol.NowSeconds();
        private readonly EnterpriseDirectory _directory;
        private readonly long[] _sequences = new long[3];
        public Fixture(Store store, string root)
        {
            Account = new AccountService(root, store) { Iterations = 1000 };
            _directory = new EnterpriseDirectory(store);
            Owner = AdminServer.ProvisionEnterpriseUser(Account, "credits", "quota@example.com", "password123", "member", "", "").User.Id;
            Device = Account.ClaimDevice(Owner, "pc", TestKeys.HostKey(), _directory).DeviceId;
            Account.Resources.RelayNow = () => Now;
        }
        public void Limit(JsonObject limits) => Account.Plans.Apply(new JsonObject { ["action"] = "override",
            ["scope"] = "user", ["targetId"] = Owner, ["limits"] = limits });
        public long Reserved => Account.Resources.Snapshot(Owner)["usage"]!.AsArray().Sum(x => x!["reservedBytes"]!.Deserialize<long>());
        public long Send(byte id, long ack = 0, long used = 0, int frame = 1200, bool idle = false)
        {
            byte[] p = new byte[93];
            "TFR3"u8.CopyTo(p);
            p[4] = ResourceService.ReportType;
            p[5] = p[21] = id;
            var source = new IPEndPoint(IPAddress.Loopback, 47811 + id);
            if (_sequences[id] == 0)
            {
                var raw = _directory.IssueGrant(Account, "credits", Owner, Device, new byte[32]);
                var grant = SessionGrant.DecodeVerified(raw, Account.PublicKey, "credits", Device, Protocol.NowSeconds())!;
                Assert.True(Account.Resources.Bind(p[5..21], grant, Device, id == 1 ? "a" : "b", source, true));
            }
            BinaryPrimitives.WriteInt64LittleEndian(p.AsSpan(29), ++_sequences[id]);
            BinaryPrimitives.WriteInt64LittleEndian(p.AsSpan(37), used);
            BinaryPrimitives.WriteInt64LittleEndian(p.AsSpan(45), Now);
            BinaryPrimitives.WriteInt64LittleEndian(p.AsSpan(53), ((long)frame << 48) | (ack << 3) | (idle ? 5L : 1L));
            HMACSHA256.HashData("secret"u8, p.AsSpan(0, 61), p.AsSpan(61));
            byte[] reply = Account.Resources.Report(p, source, "secret")!;
            return BinaryPrimitives.ReadInt64LittleEndian(reply.AsSpan(53));
        }
    }
    private static void Run(Action<Fixture> check) => Databases.Each(open =>
    {
        using var dir = new TempDirectory();
        using var store = open("credits");
        check(new Fixture(store, dir.Root));
    });

    [Fact]
    public void LateSecondGrantSurvivesLostStopUntilItsOwnDeadline() => Run(f =>
    {
        f.Limit(new() { ["accountKbps"] = 64 });
        Assert.Equal(8000, f.Send(1));
        Assert.Equal(0, f.Send(2));
        f.Now++;
        Assert.Equal(4000, f.Send(1, 1));
        f.Limit(new() { ["accountKbps"] = 64, ["nodeGroups"] = new JsonArray("b") });
        f.Now++;
        Assert.Equal(0, f.Send(1, 1));
        f.Now++;
        Assert.Equal(4000, f.Send(2, 1));
        f.Now++;
        Assert.Equal(8000, f.Send(2, 2));
    });

    [Theory]
    [InlineData("deny", 0)]
    [InlineData("disconnect", 0)]
    [InlineData("throttle", 1000)]
    public void FrameLargerThanTailUsesExhaustionPolicy(string mode, long expected) => Run(f =>
    {
        f.Limit(new() { ["dailyRelayBytes"] = 1500, ["onExhausted"] = mode, ["throttleKbps"] = 8 });
        Assert.True(f.Send(1) > 0);
        Assert.Equal(expected, f.Send(1, 1, 1200));
        Assert.Equal(mode == "disconnect", f.Account.Resources.Snapshot(f.Owner)["sessions"]!.AsArray().Count == 0);
        Assert.Equal(expected, f.Send(1, 2, 1200));
    });

    [Fact]
    public void OtherReservationIsNotExhaustionAndStopRequiresConfirmation() => Run(f =>
    {
        f.Limit(new() { ["dailyRelayBytes"] = 2000, ["onExhausted"] = "disconnect" });
        Assert.True(f.Send(1) > 0);
        Assert.Equal(0, f.Send(2));
        Assert.Equal(2, f.Account.Resources.Snapshot(f.Owner)["sessions"]!.AsArray().Count);
        f.Limit(new() { ["dailyRelayBytes"] = 0 });
        Assert.Equal(0, f.Send(1, 1));
        Assert.Equal(2000, f.Reserved);
        Assert.Equal(0, f.Send(1, 2));
        Assert.Equal(0, f.Reserved);
    });

    [Fact]
    public void RecoveryWaitsForOldWindow() => Run(f =>
    {
        f.Account.Resources.QuarantineRecoveredRelay();
        Assert.Equal(0, f.Send(1));
        f.Now += 3;
        Assert.True(f.Send(1, 1) > 0);
    });
}
