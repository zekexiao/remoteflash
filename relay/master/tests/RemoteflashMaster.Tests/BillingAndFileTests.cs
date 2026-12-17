using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Remoteflash.Master.Tests;

public sealed class BillingAndFileTests
{
    private static void WithAccount(Action<AccountService, EnterpriseDirectory, string, string, string> body)
    {
        Databases.Each(open =>
        {
            using var dir = new TempDirectory();
            using var store = open("billing-file-test");
            var account = new AccountService(dir.Root, store) { Iterations = 1000 };
            var organizations = new EnterpriseDirectory(store);
            string user = AdminServer.ProvisionEnterpriseUser(account, "billing-file-test", "owner@example.com",
                "password123", "member", "", "").User.Id;
            string device1 = account.ClaimDevice(user, "pc-1", TestKeys.HostKey(), organizations).DeviceId;
            byte[] otherKey = TestKeys.HostKey().Select(b => (byte)(b ^ 0x5a)).ToArray();
            string device2 = account.ClaimDevice(user, "pc-2", otherKey, organizations).DeviceId;
            body(account, organizations, user, device1, device2);
        });
    }

    private static string Batch(int seed)
    {
        Span<byte> raw = stackalloc byte[16];
        for (int i = 0; i < raw.Length; i++) raw[i] = (byte)(seed + i);
        return Convert.ToHexStringLower(raw);
    }

    [Fact]
    public void FileBatchesAreAccountWideIdempotentAndReleaseReservations() => WithAccount((account, orgs, user, first, second) =>
    {
        account.Plans.Apply(new JsonObject
        {
            ["action"] = "override", ["scope"] = "user", ["targetId"] = user,
            ["limits"] = new JsonObject { ["dailyFileBytes"] = 1000, ["monthlyFileBytes"] = 5000,
                ["maxFileBytes"] = 400, ["maxBatchBytes"] = 350 },
        });
        string a = Batch(1), b = Batch(2), c = Batch(3);
        // Exceeds per-batch cap even though daily quota is larger.
        Assert.False(account.Resources.RecordFileBatch(first, Batch(9), 0, ResourceService.FileBatchOpen, 400, 0).Accepted);
        var opened = account.Resources.RecordFileBatch(first, a, 0, ResourceService.FileBatchOpen, 350, 0);
        Assert.True(opened.Accepted, opened.Reason);
        var usage = account.Resources.Snapshot(user)["usage"]!.AsArray().Single()!;
        Assert.Equal(350, usage["fileReservedBytes"]!.GetValue<long>());
        Assert.Equal(0, usage["fileBytes"]!.GetValue<long>());
        // Progress is cumulative and idempotent.
        Assert.True(account.Resources.RecordFileBatch(first, a, 0, ResourceService.FileBatchActive, 350, 200).Accepted);
        Assert.True(account.Resources.RecordFileBatch(first, a, 0, ResourceService.FileBatchActive, 350, 200).Accepted);
        Assert.False(account.Resources.RecordFileBatch(first, a, 0, ResourceService.FileBatchActive, 350, 150).Accepted);
        Assert.False(account.Resources.RecordFileBatch(first, a, 0, ResourceService.FileBatchActive, 350, 351).Accepted);
        usage = account.Resources.Snapshot(user)["usage"]!.AsArray().Single()!;
        Assert.Equal(200, usage["fileBytes"]!.GetValue<long>());
        Assert.Equal(150, usage["fileReservedBytes"]!.GetValue<long>());
        // Second device sees the same account reservation pool.
        var secondBatch = account.Resources.RecordFileBatch(second, b, 1, ResourceService.FileBatchOpen, 300, 0);
        Assert.True(secondBatch.Accepted, secondBatch.Reason);
        // 200 + 150 + 300 = 650; 351 would exceed 1000 after adding to reserved? remaining 350.
        var third = account.Resources.RecordFileBatch(second, c, 0, ResourceService.FileBatchOpen, 350, 0);
        Assert.True(third.Accepted, third.Reason); // reaches exactly 1000
        Assert.False(account.Resources.RecordFileBatch(first, Batch(4), 0, ResourceService.FileBatchOpen, 1, 0).Accepted);
        // Complete first at declared size: remaining reservation released and final bytes charged once.
        Assert.True(account.Resources.RecordFileBatch(first, a, 0, ResourceService.FileBatchCompleted, 350, 350).Accepted);
        Assert.True(account.Resources.RecordFileBatch(first, a, 0, ResourceService.FileBatchCompleted, 350, 350).Accepted);
        Assert.Equal(350, account.Resources.RecordFileBatch(first, a, 0, ResourceService.FileBatchCompleted, 350, 350).Bytes);
        // Cancel second: 300 reservation released, 350 bytes stay charged.
        Assert.True(account.Resources.RecordFileBatch(second, b, 1, ResourceService.FileBatchCancelled, 300, 20).Accepted);
        usage = account.Resources.Snapshot(user)["usage"]!.AsArray().Single()!;
        Assert.Equal(370, usage["fileBytes"]!.GetValue<long>()); // 350 + 20
        Assert.Equal(350, usage["fileReservedBytes"]!.GetValue<long>()); // third batch still reserved
        var batches = account.Resources.Snapshot(user)["batches"]!.AsArray();
        Assert.Contains(batches, x => x!["id"]!.ToString() == a && x["state"]!.ToString() == "completed");
        Assert.Contains(batches, x => x!["id"]!.ToString() == b && x["state"]!.ToString() == "cancelled");
        Assert.Contains(batches, x => x!["id"]!.ToString() == c && x["state"]!.ToString() == "open");
        // Deleting the device releases its open batch reservation.
        account.DeleteDeviceForOwner(user, second);
        usage = account.Resources.Snapshot(user)["usage"]!.AsArray().Single()!;
        Assert.Equal(0, usage["fileReservedBytes"]!.GetValue<long>());
        Assert.Equal(370, usage["fileBytes"]!.GetValue<long>());
    });

    [Fact]
    public void FileQuotaIsAttributedToBatchOpenDayAcrossMidnight() => WithAccount((account, orgs, user, first, second) =>
    {
        long day = (long)Protocol.NowSeconds() / 86400;
        account.Resources.RelayNow = () => day * 86400 + 86300;
        account.Plans.Apply(new JsonObject
        {
            ["action"] = "override", ["scope"] = "user", ["targetId"] = user,
            ["limits"] = new JsonObject { ["dailyFileBytes"] = 100, ["maxFileBytes"] = 100, ["maxBatchBytes"] = 100 },
        });
        string id = Batch(2);
        Assert.True(account.Resources.RecordFileBatch(first, id, 0, ResourceService.FileBatchOpen, 80, 0).Accepted);
        account.Resources.RelayNow = () => (day + 1) * 86400 + 10;
        // A new UTC day has a fresh daily quota.
        Assert.True(account.Resources.RecordFileBatch(first, Batch(3), 0, ResourceService.FileBatchOpen, 90, 0).Accepted);
        Assert.True(account.Resources.RecordFileBatch(first, id, 0, ResourceService.FileBatchCompleted, 80, 80).Accepted);
        var rows = account.Resources.Snapshot(user)["usage"]!.AsArray();
        var opened = rows.Single(r => r!["date"]!.ToString() == DateTimeOffset.FromUnixTimeSeconds(day * 86400).ToString("yyyy-MM-dd"))!;
        Assert.Equal(80, opened["fileBytes"]!.GetValue<long>());
        Assert.Equal(0, opened["fileReservedBytes"]!.GetValue<long>());
    });

    private static byte[] Report(byte[] token, long instance, long sequence, long used, long timestamp)
    {
        byte[] packet = new byte[93];
        Encoding.ASCII.GetBytes("TFR3", packet);
        packet[4] = ResourceService.ReportType;
        token.CopyTo(packet, 5);
        packet[21] = (byte)instance;
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(21), instance);
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(29), sequence);
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(37), used);
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(45), timestamp);
        HMACSHA256.HashData("key"u8, packet.AsSpan(0, 61), packet.AsSpan(61));
        return packet;
    }

    [Fact]
    public void SubscriptionDayFailureDoesNotCacheTheDayAndRetries() => Databases.Each(open =>
    {
        using var dir = new TempDirectory();
        long last = -1;
        long firstDay = (long)Protocol.NowSeconds() / 86400;
        long secondDay = firstDay + 1;
        using (var store = open("subscription-retry-test"))
        {
            var account = new AccountService(dir.Root, store) { Iterations = 1000 };
            account.Billing.Clock = () => firstDay * 86400 + 100;
            AdminServer.ProvisionEnterpriseUser(account, "subscription-retry-test",
                "owner@example.com", "password123", "member", "", "");
            Master.RecordSubscriptionDay(account, ref last, firstDay);
            account.Billing.Clock = () => secondDay * 86400 + 100;
            Assert.Equal(firstDay, last);
            Assert.True(store.EnterpriseTransaction(db => db.SubscriptionDays.Any(s => s.Day == firstDay)));
            store.Dispose();
            Assert.Throws<LeaderLostException>(() =>
                Master.RecordSubscriptionDay(account, ref last, secondDay));
            Assert.Equal(firstDay, last);
        }
        using (var reopened = open("subscription-retry-test"))
        {
            Assert.True(reopened.EnterpriseTransaction(db =>
                db.SubscriptionDays.Any(s => s.Day == firstDay) &&
                !db.SubscriptionDays.Any(s => s.Day == secondDay)));
            var account = new AccountService(dir.Root, reopened) { Iterations = 1000 };
            account.Billing.Clock = () => secondDay * 86400 + 100;
            Master.RecordSubscriptionDay(account, ref last, secondDay);
            Assert.Equal(secondDay, last);
            Assert.True(reopened.EnterpriseTransaction(db => db.SubscriptionDays.Any(s => s.Day == secondDay)));
            // The same day is a no-op once cached.
            Master.RecordSubscriptionDay(account, ref last, secondDay);
            Assert.Equal(secondDay, last);
        }
    });

    [Fact]
    public void BillingStatementsAreExactIdempotentAndSettledLocally() => WithAccount((account, orgs, user, device, _) =>
    {
        byte[] grant = orgs.IssueGrant(account, "billing-file-test", user, device, new byte[32]);
        // Read the clock after issuing: a second boundary between the two
        // calls would otherwise make the fresh grant look issued in the future.
        long now = (long)Protocol.NowSeconds();
        long today = now / 86400;
        long periodStart = today * 86400, periodEnd = periodStart + 86400;
        account.Billing.Clock = () => now;
        // Generate some usage: session seconds, a file batch, and relay bytes.
        var decoded = SessionGrant.DecodeVerified(grant, account.PublicKey, "billing-file-test", device, (ulong)now);
        Assert.NotNull(decoded);
        string fileBatch = Batch(7);
        Assert.True(account.Resources.RecordFileBatch(device, fileBatch, 0, ResourceService.FileBatchOpen, 200, 0).Accepted);
        Assert.True(account.Resources.RecordFileBatch(device, fileBatch, 0, ResourceService.FileBatchActive, 200, 150).Accepted);
        byte[] token = new byte[16];
        for (int i = 0; i < token.Length; i++) token[i] = (byte)(0x40 + i);
        var node = new IPEndPoint(IPAddress.Loopback, 47811);
        Assert.True(account.Resources.Bind(token, decoded, device, "", node, false));
        Assert.NotNull(account.Resources.Report(Report(token, 1, 1, 0, now), node, "key"));
        Assert.NotNull(account.Resources.Report(Report(token, 1, 2, 100, now), node, "key"));
        account.Billing.RecordSubscriptionDay();
        // Explicit price book: USD, integer micros per unit.
        var config = new JsonObject
        {
            ["currency"] = "usd",
            ["plans"] = new JsonObject
            {
                ["free"] = new JsonObject
                {
                    ["dailySubscriptionMicros"] = 1_000_000,
                    ["sessionSecondMicros"] = 200,
                    ["relayByteMicros"] = 3,
                    ["fileByteMicros"] = 5,
                },
            },
        };
        account.Billing.SetConfig(config);
        Assert.Throws<AccountException>(() => account.Billing.GenerateStatement(user, periodStart, periodEnd + 86400));
        // Period must be closed; move the billing clock two days ahead.
        account.Billing.Clock = () => periodEnd + 2 * 86400;
        var first = account.Billing.GenerateStatement(user, periodStart, periodEnd);
        Assert.Equal("USD", first["currency"]!.ToString());
        Assert.Equal("open", first["status"]!.ToString());
        long seconds = 30; // SessionGrant.MaxLeaseSeconds
        long expected = 1_000_000 + seconds * 200 + 150 * 5 + 100 * 3;
        Assert.Equal(expected, first["amountMicros"]!.GetValue<long>());
        Assert.Equal("1.00705", first["amount"]!.ToString());
        var again = account.Billing.GenerateStatement(user, periodStart, periodEnd);
        Assert.Equal(first["id"]!.ToString(), again["id"]!.ToString());
        Assert.Equal(expected, again["amountMicros"]!.GetValue<long>());
        // Concurrent retries return the same immutable statement.
        var concurrent = new JsonObject[4];
        Parallel.For(0, concurrent.Length, i =>
            concurrent[i] = account.Billing.GenerateStatement(user, periodStart, periodEnd));
        Assert.All(concurrent, row => Assert.Equal(first["id"]!.ToString(), row["id"]!.ToString()));
        string id = first["id"]!.ToString();
        // Wrong currency/amount/reference rules.
        Assert.Throws<AccountException>(() => account.Billing.SettleStatement(id, new JsonObject
        {
            ["externalRef"] = "pay-1", ["currency"] = "EUR", ["amountMicros"] = expected,
        }));
        Assert.Throws<AccountException>(() => account.Billing.SettleStatement(id, new JsonObject
        {
            ["externalRef"] = "pay-1", ["currency"] = "USD", ["amountMicros"] = expected + 1,
        }));
        var settled = account.Billing.SettleStatement(id, new JsonObject
        {
            ["externalRef"] = "pay-1", ["currency"] = "USD", ["amountMicros"] = expected,
        });
        Assert.Equal("settled", settled["status"]!.ToString());
        Assert.Equal("pay-1", settled["externalRef"]!.ToString());
        var replay = account.Billing.SettleStatement(id, new JsonObject
        {
            ["externalRef"] = "pay-1", ["currency"] = "USD", ["amountMicros"] = expected,
        });
        Assert.Equal(settled["settledAt"]!.GetValue<long>(), replay["settledAt"]!.GetValue<long>());
        Assert.Throws<AccountException>(() => account.Billing.SettleStatement(id, new JsonObject
        {
            ["externalRef"] = "pay-2", ["currency"] = "USD", ["amountMicros"] = expected,
        }));
        // Rates changed later do not rewrite an existing statement, and a new period
        // uses the new rate. Also an unchanged period cannot be generated with a new price.
        config["plans"]!["free"]!["fileByteMicros"] = 9;
        account.Billing.SetConfig(config);
        Assert.Equal(expected, account.Billing.GenerateStatement(user, periodStart, periodEnd)["amountMicros"]!.GetValue<long>());
        Assert.Throws<AccountException>(() => account.Billing.VoidStatement(id, "duplicate"));
        var next = account.Billing.GenerateStatement(user, periodStart + 86400, periodEnd + 86400);
        Assert.NotEqual(id, next["id"]!.ToString());
        Assert.Equal(0, next["amountMicros"]!.GetValue<long>());
        // The same external reference cannot settle another statement.
        var secondOpen = account.Billing.GenerateStatement(user, periodStart + 2 * 86400, periodEnd + 2 * 86400);
        Assert.Throws<AccountException>(() => account.Billing.SettleStatement(secondOpen["id"]!.ToString(), new JsonObject
        {
            ["externalRef"] = "pay-1", ["currency"] = "USD", ["amountMicros"] = 0,
        }));
    });

    [Fact]
    public void BillingRequiresExplicitConfigurationBeforeAnyStatement() => WithAccount((account, orgs, user, device, _) =>
    {
        Assert.False(account.Billing.GetConfig()["configured"]!.GetValue<bool>());
        long now = (long)Protocol.NowSeconds();
        long today = now / 86400;
        account.Billing.Clock = () => (today + 2) * 86400;
        Assert.Throws<AccountException>(() =>
            account.Billing.GenerateStatement(user, today * 86400, (today + 1) * 86400));
        Assert.Throws<AccountException>(() => account.Billing.SetConfig(new JsonObject
        {
            ["currency"] = "US", ["plans"] = new JsonObject(),
        }));
        Assert.Throws<AccountException>(() => account.Billing.SetConfig(new JsonObject
        {
            ["currency"] = "USD", ["plans"] = new JsonObject { ["missing"] = new JsonObject() },
        }));
    });

    [Fact]
    public void BillingConfigParsingPreservesEmptyNullAndMalformedRows() => Databases.Each(open =>
    {
        using var dir = new TempDirectory();
        using var store = open("billing-config-parse");
        var account = new AccountService(dir.Root, store) { Iterations = 1000 };
        var orgs = new EnterpriseDirectory(store);
        string user = AdminServer.ProvisionEnterpriseUser(account, "billing-config-parse", "parse@example.com",
            "password123", "member", "", "").User.Id;
        void Set(string json) => store.EnterpriseTransaction(db =>
        {
            var row = db.BillingConfigs.SingleOrDefault();
            if (row is null) db.BillingConfigs.Add(new BillingConfigRow { Singleton = true, Json = json });
            else row.Json = json;
            return true;
        });
        long now = (long)Protocol.NowSeconds(), today = now / 86400;
        long start = today * 86400, end = (today + 1) * 86400;
        account.Billing.Clock = () => (today + 2) * 86400;

        Assert.False(account.Billing.GetConfig()["configured"]!.GetValue<bool>());
        Set("");
        Assert.False(account.Billing.GetConfig()["configured"]!.GetValue<bool>());
        Set("null");
        JsonObject parsedNull = account.Billing.GetConfig();
        Assert.True(parsedNull["configured"]!.GetValue<bool>());
        Assert.Null(parsedNull["currency"]);
        Assert.Throws<AccountException>(() => account.Billing.GenerateStatement(user, start, end));
        Set("{bad");
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => account.Billing.GetConfig());
        Assert.Throws<AccountException>(() => account.Billing.GenerateStatement(user, start, end));
    });

    [Fact]
    public void FileBatchReportWireLayoutIsSignedAndFixed()
    {
        Assert.Equal(120, Wire.FileBatchReportSize);
        Assert.Equal(56, Wire.FileBatchReportSignedSize);
        Assert.Equal((byte)63, (byte)MessageType.FileBatchReport);
        var (privateKey, publicKey) = TestKeys.Generate();
        byte[] packet = new byte[Wire.FileBatchReportSize];
        "TFR3"u8.CopyTo(packet);
        packet[4] = (byte)MessageType.FileBatchReport;
        Encoding.ASCII.GetBytes("123456789", packet.AsSpan(5, 9));
        for (int i = 0; i < 16; i++) packet[14 + i] = (byte)(0xa0 + i);
        packet[30] = 1;
        packet[31] = ResourceService.FileBatchActive;
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(32), 400);
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(40), 250);
        ulong now = Protocol.NowSeconds();
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(48), now);
        TestKeys.Sign(privateKey, packet.AsSpan(0, 56)).CopyTo(packet, 56);
        Assert.True(Protocol.VerifyFileBatchReport(packet, publicKey, now, out string device, out string batch,
            out byte direction, out byte state, out long declared, out long bytes));
        Assert.Equal("123456789", device);
        Assert.Equal("a0a1a2a3a4a5a6a7a8a9aaabacadaeaf", batch);
        Assert.Equal(1, direction);
        Assert.Equal(ResourceService.FileBatchActive, state);
        Assert.Equal(400, declared);
        Assert.Equal(250, bytes);
        packet[31] = ResourceService.FileBatchFailed;
        Assert.False(Protocol.VerifyFileBatchReport(packet, publicKey, now, out _, out _, out _, out _, out _, out _));
        packet[31] = ResourceService.FileBatchActive;
        Assert.False(Protocol.VerifyFileBatchReport(packet, publicKey, now + 301, out _, out _, out _, out _, out _,
            out _));
    }

    [Fact]
    public void FileBatchReplyWireLayoutIsSignedAndBound() => WithAccount((account, orgs, user, device, otherDevice) =>
    {
        Assert.Equal(121, Wire.FileBatchReplySize);
        Assert.Equal(57, Wire.FileBatchReplySignedSize);
        Assert.Equal((byte)64, (byte)MessageType.FileBatchReply);
        string batch = Batch(11);
        ulong now = Protocol.NowSeconds();
        byte[] reply = Protocol.WriteFileBatchReply(device, batch, 1, true, (byte)FileBatchReason.None, 400, now,
            account);
        Assert.Equal((byte)64, reply[4]);
        Assert.True(Protocol.VerifyFileBatchReply(reply, account.PublicKey, now, out string parsedDevice,
            out string parsedBatch, out byte direction, out FileBatchDecision decision, out FileBatchReason reason,
            out long declared, out ulong reportTimestamp, out ulong issued));
        Assert.Equal(device, parsedDevice);
        Assert.Equal(batch, parsedBatch);
        Assert.Equal(1, direction);
        Assert.Equal(FileBatchDecision.Accepted, decision);
        Assert.Equal(FileBatchReason.None, reason);
        Assert.Equal(400, declared);
        Assert.Equal(now, reportTimestamp);
        Assert.Equal(now, issued);
        // Any single signed field change invalidates the issuer signature.
        foreach (int offset in new[] { 5, 14, 30, 31, 32, 33, 41, 49 })
        {
            byte[] forged = (byte[])reply.Clone();
            forged[offset] ^= 1;
            Assert.False(Protocol.VerifyFileBatchReply(forged, account.PublicKey, now, out _, out _, out _,
                out _, out _, out _, out _, out _));
        }
        // A reply from another issuer key, an invalid decision or stale times is refused.
        var (_, otherPublic) = TestKeys.Generate();
        Assert.False(Protocol.VerifyFileBatchReply(reply, otherPublic, now, out _, out _, out _, out _, out _,
            out _, out _, out _));
        Assert.False(Protocol.VerifyFileBatchReply(reply, account.PublicKey, now + 301, out _, out _, out _, out _,
            out _, out _, out _, out _));
        byte[] rejected = Protocol.WriteFileBatchReply(device, batch, 0, false, (byte)FileBatchReason.Quota, 123, now,
            account);
        Assert.True(Protocol.VerifyFileBatchReply(rejected, account.PublicKey, now, out _, out _, out byte dir,
            out FileBatchDecision denied, out FileBatchReason quota, out long rejectedDeclared, out _, out _));
        Assert.Equal(0, dir);
        Assert.Equal(FileBatchDecision.Rejected, denied);
        Assert.Equal(FileBatchReason.Quota, quota);
        Assert.Equal(123, rejectedDeclared);
    });

    [Fact]
    public void ConcurrentDevicesCompeteForOneAccountQuota()
    {
        WithAccount((account, orgs, user, first, second) =>
        {
            account.Plans.Apply(new JsonObject
            {
                ["action"] = "override", ["scope"] = "user", ["targetId"] = user,
                ["limits"] = new JsonObject { ["dailyFileBytes"] = 500, ["maxFileBytes"] = 500,
                    ["maxBatchBytes"] = 500 },
            });
            string firstBatch = Batch(21), secondBatch = Batch(22);
            Task<ResourceService.FileBatchResult> a = Task.Run(() =>
                account.Resources.RecordFileBatch(first, firstBatch, 0, ResourceService.FileBatchOpen, 300, 0));
            Task<ResourceService.FileBatchResult> b = Task.Run(() =>
                account.Resources.RecordFileBatch(second, secondBatch, 0, ResourceService.FileBatchOpen, 300, 0));
            Assert.True(Task.WaitAll(new Task[] { a, b }, TimeSpan.FromSeconds(10)));
            var results = new[] { a.Result, b.Result };
            Assert.Equal(1, results.Count(r => r.Accepted));
            Assert.Equal(1, results.Count(r => !r.Accepted && r.Reason == "dailyFileBytes"));
            Assert.True(a.Result.Accepted || b.Result.Accepted);
            var usage = account.Resources.Snapshot(user)["usage"]!.AsArray().Single()!;
            Assert.Equal(300, usage["fileReservedBytes"]!.GetValue<long>());
            Assert.Equal(0, usage["fileBytes"]!.GetValue<long>());
            // The winning device's batch id is the only reserved one; a retry
            // cannot open a second reservation while 200 bytes remain.
            bool firstWon = a.Result.Accepted;
            string winnerDevice = firstWon ? first : second;
            string winnerBatch = firstWon ? firstBatch : secondBatch;
            string loserDevice = firstWon ? second : first;
            string loserBatch = firstWon ? secondBatch : firstBatch;
            Assert.False(account.Resources.RecordFileBatch(winnerDevice, Batch(23), 0, ResourceService.FileBatchOpen,
                201, 0).Accepted);
            Assert.False(account.Resources.RecordFileBatch(loserDevice, loserBatch, 0, ResourceService.FileBatchOpen,
                300, 0).Accepted);
            Assert.True(account.Resources.RecordFileBatch(winnerDevice, winnerBatch, 0,
                ResourceService.FileBatchCancelled, 300, 0).Accepted);
            // Re-running the previously rejected open succeeds after release.
            var retry = account.Resources.RecordFileBatch(loserDevice, loserBatch, 0, ResourceService.FileBatchOpen,
                300, 0);
            Assert.True(retry.Accepted, retry.Reason);
            usage = account.Resources.Snapshot(user)["usage"]!.AsArray().Single()!;
            Assert.Equal(300, usage["fileReservedBytes"]!.GetValue<long>());
        });
    }

    [Fact]
    public void StandbyWaitsForLockSerializesTakeoverAndFencesOldLeader()
    {
        string path = Path.Combine(Path.GetTempPath(), "rf-standby-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            using var leader = Store.OpenSqlite(path, "standby-test");
            leader.SaveBinding("123456789", TestKeys.HostKey());
            string oldOwner = leader.LeaderOwner;
            long oldEpoch = leader.LeaderEpoch;
            using var cancel = new CancellationTokenSource();
            Task<Store> waiting = Task.Run(() => Store.OpenSqlite(path, "standby-test",
                waitForLeadership: true, cancel.Token));
            Thread.Sleep(350);
            Assert.False(waiting.IsCompleted);
            leader.Dispose();
            Assert.True(waiting.Wait(TimeSpan.FromSeconds(5)));
            Store standby = waiting.Result;
            using (standby)
            {
                Assert.NotEqual(oldOwner, standby.LeaderOwner);
                Assert.True(standby.LeaderEpoch > oldEpoch);
                Assert.Equal(TestKeys.HostKey(), standby.LoadBindings()["123456789"]);
                // An old writer cannot commit after another instance owns the lease.
                Assert.Throws<LeaderLostException>(() => leader.SaveBinding("123456789", new byte[32]));
                // Two waiters cannot both become leader.
                using var secondWaitCancel = new CancellationTokenSource();
                Task<Store> secondWait = Task.Run(() => Store.OpenSqlite(path, "standby-test",
                    waitForLeadership: true, secondWaitCancel.Token));
                Thread.Sleep(350);
                Assert.False(secondWait.IsCompleted);
                // Simulated stale leader: changing the lease row fences this instance.
                using (var connection = new SqliteConnection($"Data Source={path}"))
                {
                    connection.Open();
                    using var command = connection.CreateCommand();
                    command.CommandText = "UPDATE rf_leader_lease SET owner='other-owner' WHERE singleton=1";
                    Assert.Equal(1, command.ExecuteNonQuery());
                }
                Assert.Throws<LeaderLostException>(() => standby.SaveBinding("123456789", new byte[32]));
                // Re-open after fencing requires a new leader epoch; cancel the waiter first.
                secondWaitCancel.Cancel();
                var cancelled = Record.Exception(() => secondWait.GetAwaiter().GetResult());
                Assert.IsAssignableFrom<OperationCanceledException>(cancelled);
                standby.Dispose();
                // The disposed standby cannot write either.
                Assert.Throws<LeaderLostException>(() => standby.SaveBinding("123456789", new byte[32]));
            }
            using var reopened = Store.OpenSqlite(path, "standby-test");
            Assert.Equal(TestKeys.HostKey(), reopened.LoadBindings()["123456789"]);
        }
        finally
        {
            foreach (string file in new[] { path, path + ".lock" })
            {
                try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    [Fact]
    public void AdminTrendsExposeDurableGrowthBandwidthAndLoginHistory() => Databases.Each(open =>
    {
        using var dir = new TempDirectory();
        using var store = open("trends-test");
        var account = new AccountService(dir.Root, store) { Iterations = 1000 };
        var orgs = new EnterpriseDirectory(store);
        long now = (long)Protocol.NowSeconds(), today = now / 86400;
        var created = AdminServer.ProvisionEnterpriseUser(account, "trends-test", "trend@example.com",
            "password123", "member", "", "");
        string device = account.ClaimDevice(created.User.Id, "pc", TestKeys.HostKey(), orgs).DeviceId;
        long yesterday = (today - 1) * 86400;
        // Move the existing account/device creation dates into yesterday to verify buckets.
        store.EnterpriseTransaction(db =>
        {
            var userRow = db.Users.Single(u => u.Id == created.User.Id);
            userRow.CreatedAt = yesterday + 100;
            var deviceRow = db.Devices.Single(d => d.DeviceId == device);
            deviceRow.CreatedAt = yesterday + 200;
            db.Database.ExecuteSqlRaw($"""
                INSERT INTO rf_resource_usage(actor,org,day,seconds_used,relay_bytes,reserved,file_bytes,file_reserved)
                VALUES ('{created.User.Id}','{created.Org}',{today - 1},0,12345,7,678,11)
                """);
            return true;
        });
        var audit = new AuditLog();
        audit.UseStore(store);
        audit.Add(new AuditEvent { Kind = "login_fail", Actor = "a", Detail = "wrong" });
        audit.Add(new AuditEvent { Kind = "login_fail", Actor = "a", Detail = "wrong" });
        audit.Add(new AuditEvent { Kind = "login_blocked", Actor = "a", Detail = "block" });
        var trends = AdminTrends.Build(store, 7);
        var buckets = trends["buckets"]!.AsArray();
        Assert.Equal(7, buckets.Count);
        Assert.Equal(30, AdminTrends.Build(store, 0)["days"]!.GetValue<int>());
        Assert.Equal(30, AdminTrends.Build(store, -5)["days"]!.GetValue<int>());
        var yesterdayBucket = buckets.Single(b => b!["dayStart"]!.GetValue<long>() == yesterday)!;
        Assert.Equal(1, yesterdayBucket["newUsers"]!.GetValue<long>());
        Assert.Equal(1, yesterdayBucket["users"]!.GetValue<long>());
        Assert.Equal(1, yesterdayBucket["newDevices"]!.GetValue<long>());
        Assert.Equal(1, yesterdayBucket["devices"]!.GetValue<long>());
        Assert.Equal(12345, yesterdayBucket["relayBytes"]!.GetValue<long>());
        Assert.Equal(7, yesterdayBucket["reservedBytes"]!.GetValue<long>());
        Assert.Equal(678, yesterdayBucket["fileBytes"]!.GetValue<long>());
        Assert.Equal(11, yesterdayBucket["fileReservedBytes"]!.GetValue<long>());
        var todayBucket = buckets.Single(b => b!["dayStart"]!.GetValue<long>() == today * 86400)!;
        Assert.Equal(1, todayBucket["users"]!.GetValue<long>());
        Assert.Equal(1, todayBucket["devices"]!.GetValue<long>());
        Assert.Equal(2, todayBucket["failedLogins"]!.GetValue<long>());
        Assert.Equal(1, todayBucket["blockedLogins"]!.GetValue<long>());
        Assert.NotEmpty(trends["semantics"]!.AsObject());
    });
}
