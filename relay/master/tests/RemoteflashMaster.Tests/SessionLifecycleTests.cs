using Microsoft.EntityFrameworkCore;
using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Xunit;

namespace Remoteflash.Master.Tests;

public sealed class SessionLifecycleTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1234)]
    public void ReopenQuarantinesRelayOnlyWhenItSettlesReservations(int reserved) => Databases.Each(open =>
    {
        using var dir = new TempDirectory();
        string actor, device;
        using (var store = open("test"))
        {
            var account = new AccountService(dir.Root, store) { Iterations = 1000 };
            (actor, device) = Setup(account);
            string org = new EnterpriseDirectory(store).OrganizationFor(actor)!.Id;
            long day = ResourceService.Day((long)Protocol.NowSeconds());
            store.EnterpriseTransaction(db => db.Database.ExecuteSql($"INSERT INTO rf_resource_usage(actor,org,day,seconds_used,relay_bytes,reserved) VALUES({actor},{org},{day},0,10,{reserved})"));
        }
        using var reopened = open("test");
        long before = (long)Protocol.NowSeconds();
        var restored = new AccountService(dir.Root, reopened);
        var service = restored.Resources;
        long now = (long)Protocol.NowSeconds();
        Assert.Equal(10L + reserved, reopened.EnterpriseTransaction(db => db.Database.SqlQueryRaw<long>("SELECT relay_bytes AS \"Value\" FROM rf_resource_usage WHERE reserved=0").Single()));
        if (reserved == 0) Assert.Equal(0, service.RelayNotBefore);
        else
        {
            Assert.InRange(service.RelayNotBefore, before + 3, now + 3);
            now = service.RelayNotBefore - 3;
        }
        service.RelayNow = () => now;
        var raw = new EnterpriseDirectory(reopened).IssueGrant(restored, "test", actor, device, new byte[32]);
        var grant = SessionGrant.DecodeVerified(raw, restored.PublicKey, "test", device, Protocol.NowSeconds())!;
        var source = new IPEndPoint(IPAddress.Loopback, 47811);
        byte[] packet = new byte[93];
        "TFR3"u8.CopyTo(packet);
        packet[4] = ResourceService.ReportType;
        packet[5] = packet[21] = 1;
        Assert.True(service.Bind(packet[5..21], grant, device, "a", source, true));
        long Send(long sequence)
        {
            BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(29), sequence);
            BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(45), now);
            BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(53), (1200L << 48) | ((sequence - 1) << 3) | 1L);
            HMACSHA256.HashData("secret"u8, packet.AsSpan(0, 61), packet.AsSpan(61));
            return BinaryPrimitives.ReadInt64LittleEndian(service.Report(packet, source, "secret")!.AsSpan(53));
        }
        if (reserved == 0) Assert.True(Send(1) > 0);
        else
        {
            Assert.Equal(0, Send(1));
            now += 2;
            Assert.Equal(0, Send(2));
            now++;
            Assert.True(Send(3) > 0);
        }
    });

    private static (string Actor, string Device) Setup(AccountService account)
    {
        var actor = AdminServer.ProvisionEnterpriseUser(account, "test", "lease@example.com", "password123", "member", "", "").User.Id;
        return (actor, account.ClaimDevice(actor, "pc", TestKeys.HostKey(), new EnterpriseDirectory(account.Store)).DeviceId);
    }

    private static string Issue(AccountService account, string actor, string device, string renewal = "")
    {
        var raw = new EnterpriseDirectory(account.Store).IssueGrant(account, "test", actor, device, new byte[32], renewal);
        return SessionGrant.DecodeVerified(raw, account.PublicKey, "test", device, Protocol.NowSeconds())!.Id;
    }

    private static void Rule(AccountService account, string actor, JsonObject limits) => account.Plans.Apply(new JsonObject
    {
        ["action"] = "override", ["scope"] = "user", ["targetId"] = actor, ["limits"] = limits
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DelayedActivationCannotRecycleReleasedOrReplacedTicket(bool replace) => Databases.Each(open =>
    {
        using var dir = new TempDirectory();
        string actor, device, id;
        using (var store = open("test"))
        {
            var account = new AccountService(dir.Root, store) { Iterations = 1000 };
            (actor, device) = Setup(account);
            Rule(account, actor, new JsonObject { ["maxPerDevice"] = 1,
                ["excessSessions"] = replace ? "disconnect" : "deny" });
            id = Issue(account, actor, device);
            Assert.False(store.EnterpriseTransaction(db => db.SessionLeases.Single().HostActive));
            if (replace) Assert.Throws<AccountException>(() => Issue(account, actor, device));
            else account.Resources.ReleaseSession(actor, id);
            Assert.Throws<AccountException>(() => Issue(account, actor, device));
            // Active arrives after release in the same timestamp resolution.
            Assert.False(account.Resources.RecordSessionState(device, id, true));
            Assert.Contains(id, account.Resources.PendingRevocations(device));
            Assert.Throws<AccountException>(() => Issue(account, actor, device));
        }
        using var reopened = open("test");
        var restored = new AccountService(dir.Root, reopened);
        Assert.Throws<AccountException>(() => Issue(restored, actor, device));
        Assert.True(restored.Resources.RecordSessionState(device, id, false));
        Assert.False(restored.Resources.RecordSessionState(device, id, true));
        Assert.True(restored.Resources.RecordSessionState(device, id, false));
        string next = Issue(restored, actor, device);
        restored.Resources.ReleaseSession(actor, id);
        Assert.Equal(next, Issue(restored, actor, device, next));
    });

    [Fact]
    public void UnreportedCanceledTicketReservesSlotUntilLongestDeadline() => Databases.Each(open =>
    {
        using var dir = new TempDirectory();
        using var store = open("test");
        var account = new AccountService(dir.Root, store) { Iterations = 1000 };
        var (actor, device) = Setup(account);
        Rule(account, actor, new JsonObject { ["maxPerDevice"] = 1 });
        string id = Issue(account, actor, device);
        account.Resources.ReleaseSession(actor, id);
        long expired = (long)Protocol.NowSeconds() - 1;
        store.EnterpriseTransaction(db => db.SessionLeases.ExecuteUpdate(s => s.SetProperty(l => l.Expires, expired)));
        Assert.Contains(id, account.Resources.PendingRevocations(device));
        Assert.Throws<AccountException>(() => Issue(account, actor, device));
        store.EnterpriseTransaction(db => db.SessionLeases.ExecuteUpdate(s => s.SetProperty(l => l.BilledUntil, expired)));
        Assert.NotEqual(id, Issue(account, actor, device));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ActivatedReleaseOrDisableWaitsForTerminalReportAcrossRestart(bool disable) => Databases.Each(open =>
    {
        using var dir = new TempDirectory();
        string actor, device, id;
        using (var store = open("test"))
        {
            var account = new AccountService(dir.Root, store) { Iterations = 1000 };
            (actor, device) = Setup(account);
            Rule(account, actor, new JsonObject { ["maxOutgoing"] = 1 });
            id = Issue(account, actor, device);
            Assert.True(account.Resources.RecordSessionState(device, id, true));
            if (disable)
            {
                account.SetStatus(actor, "disabled");
                account.SetStatus(actor, "active");
            }
            else account.Resources.ReleaseSession(actor, id);
            Assert.Contains(id, account.Resources.PendingRevocations(device));
        }
        using var reopened = open("test");
        var restored = new AccountService(dir.Root, reopened);
        Assert.False(restored.Resources.RecordSessionState("other", id, false));
        Assert.Throws<AccountException>(() => Issue(restored, actor, device));
        Assert.True(restored.Resources.RecordSessionState(device, id, false));
        Assert.False(restored.Resources.RecordSessionState(device, id, true));
        Assert.Empty(restored.Resources.PendingRevocations(device));
        string next = Issue(restored, actor, device);
        restored.Resources.ReleaseSession(actor, id);
        Assert.Equal(next, Issue(restored, actor, device, next));
    });

    [Fact]
    public void ExpiredShortRenewalCannotFreeAnOlderLiveTicket() => Databases.Each(open =>
    {
        using var dir = new TempDirectory();
        using var store = open("test");
        var account = new AccountService(dir.Root, store) { Iterations = 1000 };
        var (actor, device) = Setup(account);
        Rule(account, actor, new JsonObject { ["maxPerDevice"] = 1 });
        string id = Issue(account, actor, device);
        Assert.True(account.Resources.RecordSessionState(device, id, true));
        var directory = new EnterpriseDirectory(store);
        long expired = (long)Protocol.NowSeconds() - 1;
        store.EnterpriseTransaction(db => db.SessionLeases.ExecuteUpdate(s => s.SetProperty(l => l.Expires, expired)));
        directory.PruneSessionLeases();
        Assert.Equal(id, Assert.Single(account.Resources.PendingRevocations(device)));
        Assert.Throws<AccountException>(() => Issue(account, actor, device));
        store.EnterpriseTransaction(db => db.SessionLeases.ExecuteUpdate(s => s.SetProperty(l => l.BilledUntil, expired)));
        directory.PruneSessionLeases();
        Assert.Empty(account.Resources.PendingRevocations(device));
        Assert.NotEqual(id, Issue(account, actor, device));
    });

    [Fact]
    public void DeviceIncomingDowngradeKeepsWinnerAcrossRenewalsAndRestartWithoutActiveReport() => Databases.Each(open =>
    {
        using var dir = new TempDirectory();
        string actor, device, winner, victim;
        using (var store = open("test"))
        {
            var account = new AccountService(dir.Root, store) { Iterations = 1000 };
            (actor, device) = Setup(account);
            Issue(account, actor, device);
            Issue(account, actor, device);
            var ids = store.EnterpriseTransaction(db => db.SessionLeases.OrderByDescending(l => l.Issued)
                .ThenByDescending(l => l.Id).Select(l => l.Id).ToArray());
            (winner, victim) = (ids[0], ids[1]);
            Assert.Null(account.Plans.Resolve(actor)["limits"]!["maxIncoming"]);
            account.Plans.Apply(new JsonObject { ["action"] = "override", ["scope"] = "device", ["targetId"] = device,
                ["limits"] = new JsonObject { ["maxIncoming"] = 1, ["excessSessions"] = "disconnect" } });
            // Renewal invokes the same reduction even before the periodic sweep.
            Assert.Throws<AccountException>(() => Issue(account, actor, device, victim));
            for (int i = 0; i < 3; i++)
            {
                Assert.Equal(winner, Issue(account, actor, device, winner));
                account.Resources.ReconcileSessions();
                Assert.Equal(victim, Assert.Single(account.Resources.PendingRevocations(device)));
            }
            Assert.False(store.EnterpriseTransaction(db => db.SessionLeases.Any(l => l.HostActive)));
            Assert.Throws<AccountException>(() => Issue(account, actor, device));
        }
        using var reopened = open("test");
        var restored = new AccountService(dir.Root, reopened);
        for (int i = 0; i < 3; i++)
        {
            restored.Resources.ReconcileSessions();
            Assert.Equal(winner, Issue(restored, actor, device, winner));
            Assert.Throws<AccountException>(() => Issue(restored, actor, device, victim));
        }
        Assert.Throws<AccountException>(() => Issue(restored, actor, device));
        Assert.True(restored.Resources.RecordSessionState(device, victim, false));
        Assert.Empty(restored.Resources.PendingRevocations(device));
        Assert.Equal(winner, Issue(restored, actor, device, winner));
        Assert.Equal(winner, reopened.EnterpriseTransaction(db => db.SessionLeases.Single(l => !l.Revoked).Id));
    });

    [Fact]
    public void DowngradeKeepsSameWinnerRegardlessOfRenewalOrder() => Databases.Each(open =>
    {
        using var dir = new TempDirectory();
        using var store = open("test");
        var account = new AccountService(dir.Root, store) { Iterations = 1000 };
        var (actor, device) = Setup(account);
        for (int i = 0; i < 2; i++)
            Assert.True(account.Resources.RecordSessionState(device, Issue(account, actor, device), true));
        var ids = store.EnterpriseTransaction(db => db.SessionLeases.OrderByDescending(l => l.Issued).ThenByDescending(l => l.Id).Select(l => l.Id).ToArray());
        Rule(account, actor, new JsonObject { ["maxOutgoing"] = 1, ["excessSessions"] = "disconnect" });
        Assert.Throws<AccountException>(() => Issue(account, actor, device, ids[1]));
        Assert.Equal(ids[0], Issue(account, actor, device, ids[0]));
        account.Resources.ReconcileSessions();
        Assert.Equal(ids[1], Assert.Single(account.Resources.PendingRevocations(device)));
        Assert.Throws<AccountException>(() => Issue(account, actor, device));
        Assert.True(account.Resources.RecordSessionState(device, ids[1], false));
        Assert.Equal(ids[0], Issue(account, actor, device, ids[0]));
    });

    [Fact]
    public void ShorteningThenExtendingAcrossMidnightChargesOnlyNewSeconds() => Databases.Each(open =>
    {
        using var dir = new TempDirectory();
        string actor, device, org;
        const long start = 20000L * 86400 - 12;
        const string id = "11111111111111111111111111111111";
        using (var store = open("test"))
        {
            var account = new AccountService(dir.Root, store) { Iterations = 1000 };
            (actor, device) = Setup(account);
            org = new EnterpriseDirectory(store).OrganizationFor(actor)!.Id;
            store.EnterpriseTransaction(db =>
            {
                long end = account.Resources.Admit(db, actor, org, device, id, start, null);
                db.SessionLeases.Add(new SessionLeaseRow { Id = id, Actor = actor, Org = org, Device = device,
                    Issued = start, Expires = end, BilledUntil = end });
                return true;
            });
            Rule(account, actor, new JsonObject { ["maxDurationSeconds"] = 15 });
            store.EnterpriseTransaction(db =>
            {
                var lease = db.SessionLeases.Single();
                lease.Expires = account.Resources.Admit(db, actor, org, device, id, start + 5, lease);
                Assert.Equal(start + 15, lease.Expires);
                Assert.Equal(start + 30, lease.BilledUntil);
                return true;
            });
        }
        using var reopened = open("test");
        var restored = new AccountService(dir.Root, reopened);
        Rule(restored, actor, new JsonObject());
        reopened.EnterpriseTransaction(db =>
        {
            var lease = db.SessionLeases.Single();
            lease.Expires = restored.Resources.Admit(db, actor, org, device, id, start + 10, lease);
            Assert.Equal(start + 40, lease.BilledUntil);
            Assert.Equal(new long[] { 12, 28 }, db.Database.SqlQueryRaw<long>("SELECT seconds_used FROM rf_resource_usage ORDER BY day").ToArray());
            return true;
        });
    });

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void LegacyLeaseUpgradePreservesOutstandingDeadline(int version) => Databases.Each(open =>
    {
        using var dir = new TempDirectory();
        using (var store = open("test"))
        {
            var account = new AccountService(dir.Root, store) { Iterations = 1000 };
            var (actor, device) = Setup(account);
            Issue(account, actor, device);
            store.EnterpriseTransaction(db =>
            {
                db.Database.ExecuteSqlRaw("ALTER TABLE enterprise_session_leases DROP COLUMN billed_until");
                db.Database.ExecuteSqlRaw("ALTER TABLE enterprise_session_leases DROP COLUMN host_active");
                db.Database.ExecuteSqlRaw("ALTER TABLE enterprise_session_leases DROP COLUMN host_ended");
                return db.Database.ExecuteSql($"UPDATE remoteflash_deployment SET version={version}");
            });
        }
        using var reopened = open("test");
        var row = reopened.EnterpriseTransaction(db => db.SessionLeases.Single());
        Assert.Equal(row.Expires, row.BilledUntil);
        Assert.True(row.HostActive);
        Assert.False(row.HostEnded);
    });
}
