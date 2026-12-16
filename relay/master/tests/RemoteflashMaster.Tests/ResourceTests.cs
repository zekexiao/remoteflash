using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Remoteflash.Master.Tests;

public sealed class ResourceTests
{
    private static void WithDevice(JsonObject limits, Action<AccountService, EnterpriseDirectory, string, string> check)
    {
        Databases.Each(open =>
        {
            using var dir = new TempDirectory();
            using var store = open("test-deployment");
            var account = new AccountService(dir.Root, store) { Iterations = 1000 };
            var orgs = new EnterpriseDirectory(store);
            string actor = AdminServer.ProvisionEnterpriseUser(account, "test-deployment", "quota@example.com",
                "password123", "member", "", "").User.Id;
            string device = account.ClaimDevice(actor, "pc", TestKeys.HostKey(), orgs).DeviceId;
            account.Plans.Apply(new JsonObject { ["action"] = "override", ["scope"] = "user", ["targetId"] = actor, ["limits"] = limits.DeepClone() });
            check(account, orgs, actor, device);
        });
    }

    [Theory]
    [InlineData("maxIncoming")]
    [InlineData("maxOutgoing")]
    [InlineData("maxPerDevice")]
    public void ConcurrentGrantIsAtomicAndReleaseIsScoped(string field)
    {
        WithDevice(new JsonObject { [field] = 1 }, (account, orgs, actor, device) =>
        {
            byte[] Issue() => orgs.IssueGrant(account, "test-deployment", actor, device, new byte[32]);
            int success = 0;
            Parallel.For(0, 4, i =>
            {
                try { Issue(); Interlocked.Increment(ref success); }
                catch (AccountException error) { Assert.Equal(429, error.Status); }
            });
            Assert.Equal(1, success);
            string id = account.Resources.Snapshot(actor)["sessions"]![0]!["id"]!.ToString();
            account.Resources.ReleaseSession("wrong", id);
            Assert.Throws<AccountException>(() => Issue());
            account.Resources.ReleaseSession(actor, id);
            Assert.Throws<AccountException>(() => Issue());
            Assert.Contains(id, account.Resources.PendingRevocations(device));
            Assert.True(account.Resources.RecordSessionState(device, id, false));
            Issue();
        });
    }

    [Fact]
    public void PermissionRevocationInvalidatesLeasesAndKeepsOtherSources()
    {
        Databases.Each(open =>
        {
            using var dir = new TempDirectory();
            using var store = open("access-lease-test");
            var account = new AccountService(dir.Root, store) { Iterations = 1000 };
            var orgs = new EnterpriseDirectory(store);
            const string deployment = "access-lease-test";
            var admin = AdminServer.ProvisionEnterpriseUser(account, deployment,
                "admin@example.com", "password123", "member", "", "");
            string org = admin.Org;
            var member = AdminServer.ProvisionEnterpriseUser(account, deployment,
                "member@example.com", "password123", "member", org, "");
            string device = account.ClaimDevice(admin.User.Id, "pc", TestKeys.HostKey(), orgs).DeviceId;
            string groupA = orgs.CreateGroup(org, admin.User.Id, "group-a").Id;
            string groupB = orgs.CreateGroup(org, admin.User.Id, "group-b").Id;
            orgs.SetGroupMember(org, admin.User.Id, groupA, member.User.Id, true);
            orgs.SetDeviceAccess(org, admin.User.Id, groupA, device, "control");
            byte[] controller = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
            byte[] raw = orgs.IssueGrant(account, deployment, member.User.Id, device, controller);
            var lease = SessionGrant.DecodeVerified(raw, account.PublicKey, deployment, device,
                Protocol.NowSeconds())!;
            Assert.True(orgs.MayUseGrant(lease, device));
            Assert.NotNull(orgs.IssueGrant(account, deployment, member.User.Id, device, controller, lease.Id));

            // Losing the shared permission persists the lease revocation in the
            // same transaction, rejects renewal and queues host notification.
            orgs.SetDeviceAccess(org, admin.User.Id, groupA, device, "none");
            Assert.DoesNotContain(orgs.VisibleDevices(member.User.Id), d => d.Id == device);
            Assert.False(orgs.MayUseGrant(lease, device));
            Assert.Throws<AccountException>(() =>
                orgs.IssueGrant(account, deployment, member.User.Id, device, controller, lease.Id));
            Assert.Contains(lease.Id, account.Resources.PendingRevocations(device));
            Assert.True(store.EnterpriseTransaction(db =>
                db.SessionLeases.Single(l => l.Id == lease.Id).Revoked));

            // Restoring the permission immediately must not resurrect the old
            // lease or its signed grant.
            orgs.SetDeviceAccess(org, admin.User.Id, groupA, device, "control");
            Assert.Contains(orgs.VisibleDevices(member.User.Id),
                d => d.Id == device && d.Permission == "control");
            Assert.False(orgs.MayUseGrant(lease, device));
            Assert.Throws<AccountException>(() =>
                orgs.IssueGrant(account, deployment, member.User.Id, device, controller, lease.Id));

            byte[] freshRaw = orgs.IssueGrant(account, deployment, member.User.Id, device, controller);
            var fresh = SessionGrant.DecodeVerified(freshRaw, account.PublicKey, deployment, device,
                Protocol.NowSeconds())!;
            Assert.NotEqual(lease.Id, fresh.Id);
            Assert.True(orgs.MayUseGrant(fresh, device));
            Assert.True(account.Resources.RecordSessionState(device, lease.Id, false));
            Assert.DoesNotContain(lease.Id, account.Resources.PendingRevocations(device));

            // A second group granting the same permission protects the fresh lease.
            orgs.SetGroupMember(org, admin.User.Id, groupB, member.User.Id, true);
            orgs.SetDeviceAccess(org, admin.User.Id, groupB, device, "control");
            orgs.SetDeviceAccess(org, admin.User.Id, groupA, device, "none");
            Assert.True(orgs.MayUseGrant(fresh, device));
            Assert.NotNull(orgs.IssueGrant(account, deployment, member.User.Id, device, controller, fresh.Id));

            // Downgrading the remaining source to view invalidates control.
            orgs.SetDeviceAccess(org, admin.User.Id, groupB, device, "view");
            Assert.False(orgs.MayUseGrant(fresh, device));
            Assert.Contains(fresh.Id, account.Resources.PendingRevocations(device));
        });
    }

    [Fact]
    public void LateSendAndCachedAckCannotRestoreDeletedDelivery()
    {
        WithDevice(new JsonObject(), (account, orgs, owner, device) =>
        {
            var resources = account.Resources;
            Assert.True(resources.Sent(device, owner, 10, true));
            // A delayed send for a previous owner cannot overwrite this owner's row.
            Assert.False(resources.Sent(device, Guid.NewGuid().ToString("N"), 11, true));
            Assert.Single(resources.Snapshot(owner)["deliveries"]!.AsArray());
            var stale = new ResourceService(account);
            account.DeleteDeviceForOwner(owner, device);
            Assert.False(resources.Sent(device, owner, 11, true));
            stale.Acknowledge(device, 10, 0);
            Assert.Empty(resources.Snapshot()["deliveries"]!.AsArray());
        });
    }

    [Fact]
    public void StreamFailureSupersedesInstallationUntilNewSerialEvenAfterReload()
    {
        WithDevice(new JsonObject(), (account, orgs, actor, device) =>
        {
            var resources = account.Resources;
            int? Status() => resources.Snapshot(actor)["deliveries"]![0]!["status"]?.Deserialize<int>();
            Assert.True(resources.Sent(device, actor, 10, true));
            resources.Acknowledge(device, 10, 0);
            Assert.Equal(0, Status());
            resources.Acknowledge(device, 10, 1);
            Assert.Equal(1, Status());
            resources = new ResourceService(account);
            Assert.True(resources.Sent(device, actor, 10, true));
            resources.Acknowledge(device, 10, 0);
            Assert.Equal(1, Status());
            Assert.True(resources.Sent(device, actor, 11, true));
            resources.Acknowledge(device, 10, 1);
            Assert.Null(Status());
            resources.Acknowledge(device, 11, 0);
            Assert.Equal(0, Status());
        });
    }

    [Fact]
    public void DeviceOverrideCannotRaiseControllerQuota()
    {
        WithDevice(new JsonObject { ["maxOutgoing"] = 1 }, (account, orgs, actor, device) =>
        {
            account.Plans.Apply(new JsonObject { ["action"] = "override", ["scope"] = "device", ["targetId"] = device,
                ["limits"] = new JsonObject { ["maxOutgoing"] = 10 } });
            orgs.IssueGrant(account, "test-deployment", actor, device, new byte[32]);
            Assert.Throws<AccountException>(() => orgs.IssueGrant(account, "test-deployment", actor, device, new byte[32]));
        });
    }

    [Fact]
    public void DowngradeDisconnectsOnlyExcessSessions()
    {
        WithDevice(new JsonObject { ["maxOutgoing"] = 2 }, (account, orgs, actor, device) =>
        {
            for (int i = 0; i < 2; ++i) orgs.IssueGrant(account, "test-deployment", actor, device, new byte[32]);
            account.Plans.Apply(new JsonObject { ["action"] = "override", ["scope"] = "user", ["targetId"] = actor,
                ["limits"] = new JsonObject { ["maxOutgoing"] = 1, ["excessSessions"] = "disconnect" } });
            account.Resources.ReconcileSessions();
            Assert.Single(account.Resources.Snapshot(actor)["sessions"]!.AsArray());
        });
    }

    [Fact]
    public void SignedDurationAndDailyQuotaUseTheSameDeadline()
    {
        WithDevice(new JsonObject { ["dailySeconds"] = 9, ["maxDurationSeconds"] = 7 }, (account, orgs, actor, device) =>
        {
            long Issue()
            {
                byte[] grant = orgs.IssueGrant(account, "test-deployment", actor, device, new byte[32]);
                return BinaryPrimitives.ReadInt64LittleEndian(grant.AsSpan(151)) - BinaryPrimitives.ReadInt64LittleEndian(grant.AsSpan(143));
            }
            Assert.Equal(7, Issue());
            Assert.Equal(2, Issue());
            Assert.Throws<AccountException>(() => Issue());
        });
    }

    [Fact]
    public void ShortResourceGrantExpiryIsSignedIntoSessionGrant()
    {
        WithDevice(new JsonObject { ["maxDurationSeconds"] = 2 }, (account, orgs, actor, device) =>
        {
            byte[] raw = orgs.IssueGrant(account, "test-deployment", actor, device, new byte[32]);
            var decoded = SessionGrant.DecodeVerified(raw, account.PublicKey, "test-deployment", device,
                Protocol.NowSeconds());
            Assert.NotNull(decoded);
            ulong issued = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(143));
            Assert.Equal(2, (long)decoded!.Expires - (long)issued);
            Assert.True(SessionGrant.DecodeVerified(raw, account.PublicKey, "test-deployment", device,
                decoded.Expires + 1) is null);
        });
    }

    [Fact]
    public void ReportsAreAuthenticatedMonotoneAndReservationsAreShared()
    {
        WithDevice(new JsonObject { ["dailyRelayBytes"] = 5000, ["sessionKbps"] = 8 }, (account, orgs, actor, device) =>
        {
            string controller = AdminServer.ProvisionEnterpriseUser(account, "test-deployment", "controller@example.com",
                "password123", "admin", "", "").User.Id;
            byte[] raw = orgs.IssueGrant(account, "test-deployment", controller, device, new byte[32]);
            var grant = SessionGrant.DecodeVerified(raw, account.PublicKey, "test-deployment", device, Protocol.NowSeconds())!;
            var resources = account.Resources;
            var node = new IPEndPoint(IPAddress.Loopback, 47811);
            byte[] Request(long instance, long seq, long used)
            {
                byte[] packet = new byte[93];
                System.Text.Encoding.ASCII.GetBytes(Wire.Magic, packet);
                packet[4] = ResourceService.ReportType;
                packet[5] = (byte)instance;
                BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(21), instance);
                BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(29), seq);
                BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(37), used);
                BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(45), Protocol.NowSeconds());
                HMACSHA256.HashData("key"u8, packet.AsSpan(0, 61), packet.AsSpan(61));
                return packet;
            }
            byte[] first = Request(1, 1, 0);
            resources.Bind(first[5..21], grant, device, "", node, false);
            Assert.Null(resources.Report(first, node, "wrong"));
            Assert.Null(resources.Report(first, new IPEndPoint(IPAddress.Loopback, 47812), "key"));
            var reply = resources.Report(first, node, "key")!;
            Assert.Equal(3000, BinaryPrimitives.ReadInt64LittleEndian(reply.AsSpan(37)));
            Assert.Null(resources.Report(first, node, "key"));
            Assert.Null(resources.Report(Request(1, 2, 3001), node, "key"));
            Assert.NotNull(resources.Report(Request(1, 2, 1100), node, "key"));
            Assert.Null(resources.Report(Request(1, 3, 500), node, "key"));
            var second = Request(2, 1, 0);
            resources.Bind(second[5..21], grant, device, "", node, false);
            Assert.NotNull(resources.Report(second, node, "key"));
            var usage = resources.Snapshot(actor)["usage"]![0]!;
            var controllerUsage = resources.Snapshot(controller)["usage"]![0]!;
            Assert.Equal(0, controllerUsage["relayBytes"]!.Deserialize<long>());
            Assert.True(controllerUsage["seconds"]!.Deserialize<long>() > 0);
            Assert.Equal(1100, usage["relayBytes"]!.Deserialize<long>());
            Assert.InRange(usage["reservedBytes"]!.Deserialize<long>(), 0L, 3900L);
        });
    }

    [Fact]
    public void FutureDeviceRuleTruncatesSignedLeaseWithoutChangingSubscriptionExpiry()
    {
        WithDevice(new JsonObject(), (account, orgs, actor, device) =>
        {
            long boundary = (long)Protocol.NowSeconds() + 15;
            account.Plans.Apply(new JsonObject { ["action"] = "override", ["scope"] = "device", ["targetId"] = device,
                ["startsAt"] = boundary, ["limits"] = new JsonObject { ["accept"] = false } });
            var policy = account.Plans.Resolve(actor, device);
            Assert.Null(policy["expiresAt"]);
            Assert.Equal(boundary, policy["nextChangeAt"]!.Deserialize<long>());
            var raw = orgs.IssueGrant(account, "test-deployment", actor, device, new byte[32]);
            Assert.Equal(boundary, BinaryPrimitives.ReadInt64LittleEndian(raw.AsSpan(151)));
        });
    }

    [Fact]
    public void ThrottlePersistsAcrossRenewalAndIdleReturnsCredit()
    {
        WithDevice(new JsonObject { ["dailyRelayBytes"] = 500, ["accountKbps"] = 80,
            ["onExhausted"] = "throttle", ["throttleKbps"] = 8 }, (account, orgs, actor, device) =>
        {
            var send = Reporter(account, orgs, actor, device, 1);
            Assert.Equal(500, send(0, false).Ceiling);
            Assert.Equal(1000, send(500, false).Rate);
            Assert.Equal(1000, send(600, false).Rate);
            Assert.Equal(600, send(600, true).Ceiling);
            Assert.Equal(0, account.Resources.Snapshot(actor)["usage"]![0]!["reservedBytes"]!.Deserialize<long>());
        });
    }

    [Fact]
    public void MidnightReleasesPreviousReservationBeforeMonthlyRenewal()
    {
        WithDevice(new JsonObject { ["monthlyRelayBytes"] = 4000, ["accountKbps"] = 8 }, (account, orgs, actor, device) =>
        {
            long now = ResourceService.Day((long)Protocol.NowSeconds()) * 86400 - 1;
            account.Resources.RelayNow = () => now;
            var send = Reporter(account, orgs, actor, device, 1);
            Assert.Equal(3000, send(0, false).Ceiling);
            now++;
            Assert.Equal(3500, send(500, false).Ceiling);
            send(750, true);
            var rows = account.Resources.Snapshot(actor)["usage"]!.AsArray();
            Assert.Equal(750, rows.Sum(x => x!["relayBytes"]!.Deserialize<long>()));
            Assert.All(rows, x => Assert.Equal(0, x!["reservedBytes"]!.Deserialize<long>()));
        });
    }

    [Fact]
    public void WaitingRouteGetsShareAfterIncumbentAcknowledgesNewRate()
    {
        WithDevice(new JsonObject { ["accountKbps"] = 80 }, (account, orgs, actor, device) =>
        {
            var a = Reporter(account, orgs, actor, device, 1);
            var b = Reporter(account, orgs, actor, device, 2);
            Assert.Equal(10000, a(0, false).Rate);
            Assert.Equal(0, b(0, false).Rate);
            Assert.Equal(5000, a(200, false).Rate);
            Assert.Equal(0, b(0, false).Rate);
            Assert.Equal(5000, a(400, false).Rate);
            Assert.Equal(5000, b(0, false).Rate);
        });
    }

    private static Func<long, bool, (long Rate, long Ceiling)> Reporter(AccountService account, EnterpriseDirectory orgs,
        string actor, string device, byte id)
    {
        var raw = orgs.IssueGrant(account, "test-deployment", actor, device, new byte[32]);
        var grant = SessionGrant.DecodeVerified(raw, account.PublicKey, "test-deployment", device, Protocol.NowSeconds())!;
        var node = new IPEndPoint(IPAddress.Loopback, 47811 + id);
        byte[] packet = new byte[93];
        System.Text.Encoding.ASCII.GetBytes(Wire.Magic, packet);
        packet[4] = ResourceService.ReportType;
        packet[5] = packet[21] = id;
        Assert.True(account.Resources.Bind(packet[5..21], grant, device, "", node, false));
        long seq = 0;
        return (used, idle) =>
        {
            BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(53), (seq << 3) | (idle ? 4L : 0L));
            BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(29), ++seq);
            BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(37), used);
            BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(45), account.Resources.RelayNow());
            HMACSHA256.HashData("key"u8, packet.AsSpan(0, 61), packet.AsSpan(61));
            var reply = account.Resources.Report(packet, node, "key")!;
            return (BinaryPrimitives.ReadInt64LittleEndian(reply.AsSpan(53)), BinaryPrimitives.ReadInt64LittleEndian(reply.AsSpan(37)));
        };
    }

    [Fact]
    public void ResetDayClampsToLastDayOfShortMonth()
    {
        var march = new DateTimeOffset(2024, 3, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(ResourceService.Day(march.AddDays(-1).ToUnixTimeSeconds()), ResourceService.Period(march.ToUnixTimeSeconds(), 31));
    }
}
