using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Remoteflash.Master.Tests;

public sealed class AuditTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);

    [Fact]
    public void AuditedWriterWaitsForAccountWithoutHoldingStore()
    {
        Databases.Each(open =>
        {
            using var dir = new TempDirectory();
            using var store = open("audit-lock-order");
            var account = new AccountService(dir.Root, store);
            using var entered = new ManualResetEventSlim();
            Task writer;
            lock (account.ResourceGate)
            {
                writer = Task.Run(() => { entered.Set(); return store.WithPlanAudit(account, _ => { }, () => account.Plans.Snapshot()); });
                Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
                // With the account held, a writer cannot own Store. An independent
                // Store read must finish, and AdminSnapshot can reenter the account.
                var read = Task.Run(() => store.AuditCount());
                Assert.True(read.Wait(TimeSpan.FromSeconds(5)));
                account.AdminSnapshot();
                Assert.False(writer.IsCompleted);
            }
            Assert.True(writer.Wait(TimeSpan.FromSeconds(5)));
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TransactionalPlanAndOrdinaryAuditShareExactRetention(bool planFirst)
    {
        Databases.Each(open =>
        {
            using var dir = new TempDirectory();
            using var store = open("mixed-audit");
            var account = new AccountService(dir.Root, store);
            var log = new AuditLog();
            log.UseStore(store);
            void Plan()
            {
                var request = JsonNode.Parse("""{"action":"save","plan":{"id":"mixed","name":"mixed"}}""")!.AsObject();
                var before = account.Plans.Snapshot();
                store.WithPlanAudit(account, db => AuditLog.PersistPlan(db, request, before, "local"), () => account.Plans.Apply(request));
            }
            if (planFirst) Plan();
            for (int i = 0; i < AuditLog.MaxEvents + 17; i++)
                log.Add(new AuditEvent { Kind = "admin", Actor = $"user{i}", Detail = "ordinary" });
            if (!planFirst) Plan();
            var events = store.RecentAudit(AuditLog.MaxEvents + 1);
            Assert.Equal(AuditLog.MaxEvents, store.AuditCount());
            Assert.Equal(AuditLog.MaxEvents, events.Count);
            Assert.Equal(planFirst ? "user17" : "user18", events[^1].Actor);
            Assert.Equal(planFirst ? "admin" : "plan", events[0].Kind);
        });
    }

    [Fact]
    public void OrganizationValidationCannotConsumeCommitAuditIncludingScheduledBonus()
    {
        Databases.Each(open =>
        {
            using var dir = new TempDirectory();
            using var store = open("org-audit");
            var account = new AccountService(dir.Root, store) { Iterations = 1000 };
            string user = AdminServer.ProvisionEnterpriseUser(account, "org-audit", "org@example.com", "password123", "member", "", "").User.Id;
            string org = new EnterpriseDirectory(store).OrganizationFor(user)!.Id;
            foreach (string action in new[] { "override", "bonus" })
            foreach (bool pending in new[] { false, true })
            {
                long now = (long)Protocol.NowSeconds();
                var request = new JsonObject { ["action"] = action, ["scope"] = "organization", ["targetId"] = org,
                    ["pending"] = pending, ["startsAt"] = pending ? now + 3600 : now,
                    ["expiresAt"] = now + 7200, ["limits"] = new JsonObject { ["maxDevices"] = pending ? 9 : 7 } };
                var before = account.Plans.Snapshot();
                int calls = 0;
                store.WithPlanAudit(account, db => { calls++; AuditLog.PersistPlan(db, request, before, "local"); }, () => account.Plans.Apply(request));
                Assert.Equal(1, calls);
                var detail = JsonNode.Parse(store.RecentAudit(1).Single().Detail)!;
                Assert.Equal(action, detail["action"]!.ToString());
                Assert.Contains(detail["overrides"]!.AsArray(), row =>
                    (row!["pending"]?.GetValue<bool>() ?? false) == pending && row["limits"]!["maxDevices"]!.GetValue<int>() == (pending ? 9 : 7));
            }
            var failing = new JsonObject { ["action"] = "override", ["scope"] = "organization", ["targetId"] = org,
                ["limits"] = new JsonObject { ["maxDevices"] = 100 } };
            string cached = account.Plans.Snapshot().ToJsonString();
            int count = store.AuditCount();
            Assert.Throws<InvalidOperationException>(() => store.WithPlanAudit<bool>(account, _ => throw new InvalidOperationException("audit unavailable"),
                () => { account.Plans.Apply(failing); return true; }));
            Assert.Equal(count, store.AuditCount());
            Assert.Equal(cached, account.Plans.Snapshot().ToJsonString());
            Assert.DoesNotContain(new AccountService(dir.Root, store).Plans.Snapshot()["overrides"]!.AsArray(),
                row => row!["limits"]!["maxDevices"]?.ToString() == "100");
        });
    }

    [Fact]
    public void PlanAuditUsesPublishedRevisionAndLimitsWithoutUnrelatedInput()
    {
        Databases.Each(open =>
        {
            using Store store = open("plan-audit");
            var log = new AuditLog();
            log.UseStore(store);
            log.Add(new AuditEvent { Kind = "admin", Detail = new string('a', 300) });
            var request = JsonNode.Parse("""{"action":"save","plan":{"id":"generated","revision":3,"password":"secret"},"key":"secret"}""")!.AsObject();
            var before = JsonNode.Parse("""{"plans":[]}""")!.AsObject();
            var after = JsonNode.Parse("""{"plans":[{"id":"generated","revision":4,"limits":{"nodeGroups":[],"upload":false,"maxDevices":null}}]}""")!.AsObject();
            log.RecordPlan(request, before, after, "127.0.0.1");
            var events = log.Recent(2);
            Assert.Equal(AuditLog.MaxDetailLength, events[1].Detail.Length);
            Assert.DoesNotContain("secret", events[0].Detail);
            var detail = JsonNode.Parse(events[0].Detail)!;
            Assert.Equal("generated", detail["planId"]!.GetValue<string>());
            Assert.Equal(4, detail["revision"]!.GetValue<int>());
            Assert.True(JsonNode.DeepEquals(after["plans"]![0]!["limits"], detail["limits"]));
        });
    }

    [Fact]
    public void PlanAuditReassemblesEveryBatchTargetAndScheduledRule()
    {
        Databases.Each(open =>
        {
            using Store store = open("plan-audit-batch");
            var log = new AuditLog();
            log.UseStore(store);
            var users = new JsonArray();
            var rows = new JsonArray();
            for (int i = 0; i < 800; i++)
            {
                string id = i.ToString("x32");
                users.Add(id);
                rows.Add(new JsonObject { ["scope"] = "user", ["targetId"] = id, ["pending"] = true,
                    ["bonus"] = false, ["startsAt"] = 2000000000, ["limits"] = new JsonObject { ["maxDevices"] = 7 } });
            }
            var request = new JsonObject { ["action"] = "override", ["scope"] = "user", ["userIds"] = users,
                ["pending"] = true, ["limits"] = new JsonObject { ["maxDevices"] = 7 }, ["token"] = "secret" };
            var snapshot = new JsonObject { ["plans"] = new JsonArray(), ["overrides"] = rows };
            log.RecordPlan(request, snapshot, snapshot, "127.0.0.1");
            for (int i = 0; i < 501; i++) log.Add(new AuditEvent { Kind = "admin", Detail = "later" });
            Assert.DoesNotContain(log.Recent(500), e => e.Kind == "plan");
            var stored = store.RecentAudit(AuditLog.MaxEvents).Single(e => e.Kind == "plan");
            string joined = stored.Detail;
            Assert.DoesNotContain("secret", joined);
            var detail = JsonNode.Parse(joined)!;
            Assert.Equal(users.Count, detail["userIds"]!.AsArray().Count);
            Assert.Equal(users.Select(u => u!.ToString()).Order(), detail["userIds"]!.AsArray().Select(u => u!.ToString()).Order());
            Assert.Equal(rows.Count, detail["overrides"]!.AsArray().Count);
            Assert.True(detail["overrides"]![799]!["pending"]!.GetValue<bool>());
            Assert.Equal(7, detail["overrides"]![799]!["limits"]!["maxDevices"]!.GetValue<int>());
        });
    }

    [Fact]
    public void DeleteWithNullDefaultFlagAuditsInsideCommitAndAuditFailureRollsBack()
    {
        Databases.Each(open =>
        {
            using var dir = new TempDirectory();
            using var store = open("audit-atomic");
            var account = new AccountService(dir.Root, store);
            account.Plans.Apply(JsonNode.Parse("""{"action":"save","plan":{"id":"nullable","name":"nullable","isDefault":null}}""")!.AsObject());
            account.Plans.Apply(JsonNode.Parse("""{"action":"save","plan":{"id":"victim","name":"victim"}}""")!.AsObject());
            var request = JsonNode.Parse("""{"action":"delete","planId":"victim"}""")!.AsObject();
            var before = account.Plans.Snapshot();
            store.WithPlanAudit(account, db => AuditLog.PersistPlan(db, request, before, "local"), () => account.Plans.Apply(request));
            var detail = JsonNode.Parse(store.RecentAudit(1).Single().Detail)!;
            Assert.Equal("free", detail["fallbackPlanId"]!.ToString());
            var save = JsonNode.Parse("""{"action":"save","plan":{"id":"failed","name":"failed"}}""")!.AsObject();
            Assert.Throws<InvalidOperationException>(() => store.WithPlanAudit<bool>(account, _ => throw new InvalidOperationException("audit failed"),
                () => { account.Plans.Apply(save); return true; }));
            Assert.DoesNotContain(account.Plans.Snapshot()["plans"]!.AsArray(), p => p!["id"]!.ToString() == "failed");
            var restarted = new AccountService(dir.Root, store);
            Assert.DoesNotContain(restarted.Plans.Snapshot()["plans"]!.AsArray(), p => p!["id"]!.ToString() == "failed");
        });
    }

    [Fact]
    public void EmailBlockAfterThreshold()
    {
        var limiter = new LoginLimiter();
        const string email = "user@example.com";
        const string ip = "192.0.2.10";
        Assert.Equal(TimeSpan.Zero, limiter.RetryAfter(email, ip, T0));
        for (int i = 0; i < LoginLimiter.EmailMaxFailures - 1; i++)
        {
            Assert.Equal(TimeSpan.Zero, limiter.Failure(email, ip, T0));
        }
        Assert.Equal(LoginLimiter.EmailBlock, limiter.Failure(email, ip, T0));
        Assert.Equal(LoginLimiter.EmailBlock - TimeSpan.FromMinutes(1),
            limiter.RetryAfter(email, "198.51.100.7", T0.AddMinutes(1)));
        // One locked email must not lock unrelated accounts behind the same NAT.
        Assert.Equal(TimeSpan.Zero, limiter.RetryAfter("other@example.com", ip, T0));
        Assert.Equal(TimeSpan.Zero,
            limiter.RetryAfter(email, ip, T0 + LoginLimiter.EmailBlock + TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void SuccessResetsTheEmailCounter()
    {
        var limiter = new LoginLimiter();
        const string email = "user@example.com";
        const string ip = "192.0.2.10";
        for (int i = 0; i < LoginLimiter.EmailMaxFailures - 1; i++)
        {
            limiter.Failure(email, ip, T0);
        }
        limiter.Success(email);
        for (int i = 0; i < LoginLimiter.EmailMaxFailures - 1; i++)
        {
            Assert.Equal(TimeSpan.Zero, limiter.Failure(email, ip, T0));
        }
    }

    [Fact]
    public void IpBlockAfterThreshold()
    {
        var limiter = new LoginLimiter();
        const string ip = "203.0.113.7";
        TimeSpan wait = TimeSpan.Zero;
        for (int i = 0; i < LoginLimiter.IpMaxFailures; i++)
        {
            wait = limiter.Failure($"user{i}@example.com", ip, T0);
        }
        Assert.Equal(LoginLimiter.IpBlock, wait);
        Assert.Equal(LoginLimiter.IpBlock, limiter.RetryAfter("fresh@example.com", ip, T0));
    }

    [Fact]
    public void KeyNormalizationSharesBuckets()
    {
        var limiter = new LoginLimiter();
        for (int i = 0; i < LoginLimiter.EmailMaxFailures; i++)
        {
            limiter.Failure(" User@Example.com ", "192.0.2.10", T0);
        }
        Assert.Equal(LoginLimiter.EmailBlock,
            limiter.RetryAfter("user@example.com", "192.0.2.10", T0));

        var huge = new LoginLimiter();
        string key = new('z', 10_000);
        huge.Failure(key + "a", "192.0.2.11", T0);
        huge.Failure(key + "b", "192.0.2.11", T0);
        Assert.Equal(1, huge.EmailEntries);
    }

    [Fact]
    public void LimiterStaysBounded()
    {
        var limiter = new LoginLimiter();
        for (int i = 0; i < LoginLimiter.MaxEntries + 200; i++)
        {
            limiter.Failure($"user{i}@example.com", $"198.51.100.{i % 250}", T0);
        }
        Assert.True(limiter.EmailEntries <= LoginLimiter.MaxEntries);
        Assert.True(limiter.IpEntries <= LoginLimiter.MaxEntries);
    }

    [Fact]
    public void AuditLogStaysBounded()
    {
        // The audit trail lives in the database, so the bounded log needs a
        // database of its own.
        Databases.Each(open =>
        {
            using Store store = open("audit-test");
            var log = new AuditLog();
            log.UseStore(store);
            for (int i = 0; i < AuditLog.MaxEvents + 17; i++)
            {
                log.Add(new AuditEvent
                {
                    Kind = "login_fail",
                    Actor = $"user{i}@example.com",
                    Detail = "x",
                });
            }
            List<AuditEvent> events = log.Recent(AuditLog.MaxEvents * 2);
            Assert.Equal(AuditLog.MaxEvents, events.Count);
            Assert.Equal($"user{AuditLog.MaxEvents + 16}@example.com", events[0].Actor);
            Assert.Equal("user17@example.com", events[^1].Actor);
        });
    }

    [Fact]
    public void CleanTextStripsControlCharactersAndCapsRunes()
    {
        Assert.Equal("abc", AuditLog.CleanText("  a\nb\r\tc\u0000  ", 8));
        Assert.Equal(16, AuditLog.CleanText(new string('x', 1000), 16).Length);
    }

    [Fact]
    public void RequestLimiterBlocksOnceTheWindowIsFull()
    {
        var limiter = new RequestLimiter();
        TimeSpan window = TimeSpan.FromMinutes(1);
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(TimeSpan.Zero, limiter.Take("/v1/claim/203.0.113.7", 3, window, T0));
        }
        Assert.Equal(window, limiter.Take("/v1/claim/203.0.113.7", 3, window, T0));
        // Another address keeps its own bucket, and the next window starts over.
        Assert.Equal(TimeSpan.Zero, limiter.Take("/v1/claim/198.51.100.4", 3, window, T0));
        // The wait shrinks as the window runs out.
        Assert.Equal(TimeSpan.FromSeconds(20),
            limiter.Take("/v1/claim/203.0.113.7", 3, window, T0.AddSeconds(40)));
        // The next window starts over.
        Assert.Equal(TimeSpan.Zero, limiter.Take("/v1/claim/203.0.113.7", 3, window, T0.AddMinutes(1)));
    }

    [Fact]
    public void RequestLimiterStaysBounded()
    {
        var limiter = new RequestLimiter();
        TimeSpan window = TimeSpan.FromMinutes(1);
        for (int i = 0; i < RequestLimiter.MaxEntries + 500; i++)
        {
            limiter.Take($"/v1/claim/198.51.{i / 250}.{i % 250}", 1, window, T0);
        }
        Assert.True(limiter.Entries <= RequestLimiter.MaxEntries);
    }

    private static HttpContext Caller(string peer, string? forwarded)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        if (forwarded is not null)
        {
            context.Request.Headers["X-Forwarded-For"] = forwarded;
        }
        return context;
    }

    [Fact]
    public void ForwardedHeaderIsIgnoredWithoutTrustedProxies()
    {
        Assert.Equal("127.0.0.1", HttpAudit.RequestHost(Caller("127.0.0.1", "203.0.113.9")));
        Assert.Equal("127.0.0.1", HttpAudit.RequestHost(Caller("127.0.0.1", "203.0.113.9"), []));
    }

    [Fact]
    public void ForwardedHeaderIsIgnoredFromAnUntrustedPeer()
    {
        IReadOnlyList<IPNetwork> proxies = [IPNetwork.Parse("10.0.0.0/8")];
        Assert.Equal("203.0.113.5", HttpAudit.RequestHost(Caller("203.0.113.5", "127.0.0.1"), proxies));
    }

    [Fact]
    public void TrustedProxyReportsTheRightmostUntrustedHop()
    {
        IReadOnlyList<IPNetwork> proxies = [IPNetwork.Parse("10.0.0.0/8")];
        Assert.Equal("203.0.113.9", HttpAudit.RequestHost(Caller("10.0.0.5", "203.0.113.9"), proxies));
        // A chain of proxies ends at the last address that is not one of them.
        Assert.Equal("203.0.113.9", HttpAudit.RequestHost(Caller("10.0.0.5", "203.0.113.9, 10.0.0.7"), proxies));
        Assert.Equal("203.0.113.9",
            HttpAudit.RequestHost(Caller("10.0.0.5", "203.0.113.9, 10.0.0.7, 10.0.0.8"), proxies));
        // Nothing but proxies, a malformed hop or no header at all: the peer.
        Assert.Equal("10.0.0.5", HttpAudit.RequestHost(Caller("10.0.0.5", "10.0.0.7, 10.0.0.8"), proxies));
        Assert.Equal("10.0.0.5", HttpAudit.RequestHost(Caller("10.0.0.5", "not-an-address"), proxies));
        Assert.Equal("10.0.0.5", HttpAudit.RequestHost(Caller("10.0.0.5", null), proxies));
    }
}
