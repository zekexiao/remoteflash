using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Remoteflash.Master.Tests;

public sealed class PlanTests
{
    private sealed class Clock : TimeProvider
    {
        internal long Now = 2_000_000_000;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(Now);
    }

    private static JsonObject Request(string json) => JsonNode.Parse(json)!.AsObject();
    private static string Id(PlanService service, string user) => service.Resolve(user)["planId"]!.ToString();
    private static string Create(AccountService account, string email = "owner@example.com") =>
        AdminServer.ProvisionEnterpriseUser(account, "test", email, "password123", "member", "", "").User.Id;

    [Fact]
    public void DeleteFreezesImplicitFallbackBeforeChangingDefaultTemplate() => Databases.Each(open =>
    {
        using var dir = new TempDirectory();
        string user;
        long end;
        using (var store = open("test"))
        {
            var account = new AccountService(dir.Root, store) { Iterations = 1000 };
            var plans = account.Plans;
            plans.Apply(Request("""{"action":"save","plan":{"id":"a","name":"A"}}"""));
            plans.Apply(Request("""{"action":"save","plan":{"id":"c","name":"C"}}"""));
            plans.Apply(Request("""{"action":"save","plan":{"id":"b","name":"B","isDefault":true,"durationDays":1,"fallbackPlanId":"a"}}"""));
            user = Create(account);
            end = plans.Resolve(user)["expiresAt"]!.GetValue<long>();
            plans.Apply(Request("""{"action":"delete","planId":"a","fallbackPlanId":"c"}"""));
            Assert.Equal(end, plans.Resolve(user)["expiresAt"]!.GetValue<long>());
            var sub = Assert.Single(plans.Snapshot()["subscriptions"]!.AsArray());
            Assert.Equal("c", sub!["fallbackPlanId"]!.ToString());
        }
        using var reopened = open("test");
        var restored = new AccountService(dir.Root, reopened);
        restored.Plans.Clock = new Clock { Now = end };
        Assert.Equal("c", Id(restored.Plans, user));
    });

    [Fact]
    public void LateExplicitPendingWritesAreAtomicAndCancellationStillWorks() => Databases.Each(open =>
    {
        using var dir = new TempDirectory();
        string user, snapshot;
        var clock = new Clock();
        using (var store = open("test"))
        {
            var account = new AccountService(dir.Root, store) { Iterations = 1000 };
            user = Create(account);
            account.Plans.Clock = clock;
            account.Plans.Apply(Request("""{"action":"override","scope":"global","limits":{"maxDevices":1}}"""));
            var rule = Request("""{"action":"override","scope":"global","pending":true,"limits":{"maxDevices":null}}""");
            rule["startsAt"] = clock.Now + 10;
            account.Plans.Apply(rule);
            snapshot = account.Plans.Snapshot().ToJsonString();
            foreach (long end in new[] { clock.Now - 1, clock.Now + 10 })
            {
                rule["startsAt"] = clock.Now - 2;
                rule["expiresAt"] = end;
                Assert.Throws<AccountException>(() => account.Plans.Apply(rule));
                Assert.Equal(snapshot, account.Plans.Snapshot().ToJsonString());
                Assert.Equal("1", account.Plans.Resolve(user)["limits"]!["maxDevices"]!.ToString());
            }
        }
        using var reopened = open("test");
        var restored = new AccountService(dir.Root, reopened);
        restored.Plans.Clock = clock;
        Assert.Equal(snapshot, restored.Plans.Snapshot().ToJsonString());
        var cancel = Request("""{"action":"override","scope":"global","pending":true,"limits":{}}""");
        cancel["startsAt"] = clock.Now - 2;
        cancel["expiresAt"] = clock.Now - 1;
        restored.Plans.Apply(cancel);
        Assert.Single(restored.Plans.Snapshot()["overrides"]!.AsArray());
        Assert.Equal("1", restored.Plans.Resolve(user)["limits"]!["maxDevices"]!.ToString());
    });

    [Fact]
    public void OrphanSharesDoNotConsumeOrganizationPoolAfterReopen() => Databases.Each(open =>
    {
        using var dir = new TempDirectory();
        string actor, device, org;
        using (var store = open("test"))
        {
            var account = new AccountService(dir.Root, store) { Iterations = 1000 };
            actor = Create(account);
            device = account.ClaimDevice(actor, "pc", TestKeys.HostKey(), new EnterpriseDirectory(store)).DeviceId;
            org = new EnterpriseDirectory(store).OrganizationFor(actor)!.Id;
            account.Plans.Apply(new JsonObject { ["action"] = "override", ["scope"] = "organization", ["targetId"] = org,
                ["limits"] = new JsonObject { ["maxShares"] = 1 } });
            store.EnterpriseTransaction(db =>
            {
                db.Groups.Add(new GroupRow { Id = "g", Org = org, Name = "g" });
                db.Organizations.Add(new OrganizationRow { Id = "other", Name = "other" });
                db.Members.Add(new MemberRow { Member = "outside", Org = "other", Role = "member" });
                db.Users.Add(new UserRow { Id = "outside", Email = "outside@example.com" });
                db.Devices.Add(new DeviceRow { DeviceId = "foreign", UserId = "outside" });
                db.Devices.Add(new DeviceRow { DeviceId = "owner-gone", UserId = "missing" });
                foreach (string id in new[] { "deleted", "foreign", "owner-gone" })
                    db.DeviceAccess.Add(new DeviceAccessRow { Device = id, Org = org, GroupId = "g", Permission = "view" });
                return true;
            });
        }
        using var reopened = open("test");
        var restored = new AccountService(dir.Root, reopened);
        reopened.EnterpriseTransaction(db =>
        {
            restored.Resources.CheckShare(db, actor, device, org);
            db.DeviceAccess.Add(new DeviceAccessRow { Device = device, Org = org, GroupId = "g", Permission = "view" });
            return true;
        });
        Assert.Throws<AccountException>(() => reopened.EnterpriseTransaction(db =>
        {
            restored.Resources.CheckShare(db, actor, device, org);
            return true;
        }));
    });

    [Fact]
    public void DevicePolicyRequiresActiveMemberAndDeletionClearsRulesAndReceipts() => Databases.Each(open =>
    {
        using var dir = new TempDirectory();
        string user, device;
        using (var store = open("test"))
        {
            var account = new AccountService(dir.Root, store) { Iterations = 1000 };
            var organizations = new EnterpriseDirectory(store);
            user = Create(account);
            var key = TestKeys.HostKey();
            var claim = account.ClaimDevice(user, "pc", key, organizations);
            device = claim.DeviceId;
            bool Valid() => account.DeviceCredentialValid(device, claim.RefreshToken, key);
            Assert.True(Valid());
            account.SetStatus(user, "disabled");
            Assert.False(Valid());
            account.SetStatus(user, "active");
            Assert.True(Valid());
            Assert.NotEmpty(account.RefreshCert(device, claim.RefreshToken, key, organizations).Cert);
            var rule = Request("""{"action":"override","scope":"device","limits":{"maxIncoming":2}}""");
            rule["targetId"] = device;
            account.Plans.Apply(rule);
            rule["action"] = "bonus";
            rule["days"] = 1;
            account.Plans.Apply(rule);
            Assert.Equal("4", account.Plans.Resolve(user, device)["limits"]!["maxIncoming"]!.ToString());
            Assert.True(account.Resources.Sent(device, user, 42, true));
            rule["startsAt"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600;
            account.Plans.Apply(rule);
            rule["action"] = "override";
            account.Plans.Apply(rule);
            string org = organizations.OrganizationFor(user)!.Id;
            store.EnterpriseTransaction(db =>
            {
                db.Groups.Add(new GroupRow { Id = "g", Org = org, Name = "shared" });
                db.DeviceAccess.Add(new DeviceAccessRow { Org = org, GroupId = "g", Device = device, HostKey = key, Permission = "view" });
                db.DeviceControls.Add(new DeviceControlRow { Device = device, Org = org });
                db.SessionLeases.Add(new SessionLeaseRow { Id = "lease", Device = device, HostKey = key, Org = org, Actor = user, Expires = long.MaxValue });
                return true;
            });
            store.EnterpriseTransaction(db => db.Members.Where(m => m.Member == user).ExecuteDelete());
            Assert.False(Valid());
            account.DeleteDeviceForOwner(user, device);
            account.Resources.Acknowledge(device, 42, 0);
            Assert.Empty(account.Resources.Snapshot()["deliveries"]!.AsArray());
            Assert.Empty(account.Plans.Snapshot()["overrides"]!.AsArray());
        }
        using var reopened = open("test");
        var restored = new AccountService(dir.Root, reopened);
        Assert.Empty(restored.AdminSnapshot().Devices);
        Assert.Empty(restored.Resources.Snapshot()["deliveries"]!.AsArray());
        Assert.Empty(restored.Plans.Snapshot()["overrides"]!.AsArray());
        Assert.False(reopened.EnterpriseTransaction(db => db.DeviceAccess.Any() || db.DeviceControls.Any() || db.SessionLeases.Any()));
    });

    [Fact]
    public void PolicyChangesDoNotShortenSubscriptionExpiry() => Databases.Each(open =>
    {
        using var dir = new TempDirectory();
        using var store = open("test");
        var account = new AccountService(dir.Root, store) { Iterations = 1000 };
        string user = Create(account);
        var plans = account.Plans;
        var clock = new Clock();
        plans.Clock = clock;
        long start = clock.Now;
        var assign = Request("""{"action":"assign","planId":"pro","days":10}""");
        assign["userIds"] = new JsonArray(user);
        assign["startsAt"] = start + 5;
        plans.Apply(assign);
        Assert.Null(plans.Resolve(user)["expiresAt"]);
        Assert.Equal(start + 5, plans.Resolve(user)["nextChangeAt"]!.GetValue<long>());
        clock.Now += 5;
        var bonus = Request("""{"action":"bonus","days":1,"limits":{"sessionKbps":100}}""");
        bonus["userIds"] = new JsonArray(user);
        plans.Apply(bonus);
        var policy = plans.Resolve(user);
        Assert.Equal(clock.Now + 864000, policy["expiresAt"]!.GetValue<long>());
        Assert.Equal(clock.Now + 86400, policy["nextChangeAt"]!.GetValue<long>());
        clock.Now += 86400;
        Assert.Equal(start + 5 + 864000, plans.Resolve(user)["nextChangeAt"]!.GetValue<long>());
    });

    [Fact]
    public void DeletedPlanCannotBecomeItsOwnFallback() => Databases.Each(open =>
    {
        using var dir = new TempDirectory();
        using var store = open("test");
        var account = new AccountService(dir.Root, store) { Iterations = 1000 };
        string user = Create(account);
        var clock = new Clock();
        var plans = account.Plans;
        plans.Clock = clock;
        plans.Apply(Request("""{"action":"save","plan":{"id":"a","name":"A"}}"""));
        var assign = Request("""{"action":"assign","planId":"a","fallbackPlanId":"pro","days":1}""");
        assign["userIds"] = new JsonArray(user);
        plans.Apply(assign);
        assign["planId"] = "pro";
        assign["fallbackPlanId"] = "a";
        assign["startsAt"] = clock.Now + 172800;
        plans.Apply(assign);
        var result = plans.Apply(Request("""{"action":"delete","planId":"a","fallbackPlanId":"pro"}"""));
        Assert.All(result["subscriptions"]!.AsArray(), s => Assert.Null(s!["fallbackPlanId"]));
        Assert.Equal("pro", Id(plans, user));
        clock.Now += 86400;
        Assert.Equal("free", Id(plans, user));
        clock.Now += 86400;
        Assert.Equal("pro", Id(plans, user));
        clock.Now += 86400;
        Assert.Equal("free", Id(plans, user));
    });

    [Fact]
    public void ScheduledRulesPreserveActiveCapsAcrossRestartAndReplacement() => Databases.Each(open =>
    {
        using var dir = new TempDirectory();
        string org, first, second;
        var clock = new Clock();
        var cap = Request("""{"action":"override","scope":"organization","limits":{"maxLogins":1}}""");
        using (var store = open("test"))
        {
            var account = new AccountService(dir.Root, store) { Iterations = 1000 };
            first = Create(account);
            second = Create(account, "second@example.com");
            org = new EnterpriseDirectory(store).OrganizationFor(first)!.Id;
            account.Plans.Clock = clock;
            cap["targetId"] = org;
            account.Plans.Apply(cap);
            cap["limits"]!["maxLogins"] = 2;
            cap["startsAt"] = clock.Now + 5;
            account.Plans.Apply(cap);
            cap["startsAt"] = clock.Now + 10;
            account.Plans.Apply(cap);
            account.SignInVerifiedMember(first);
        }
        using var reopened = open("test");
        var restored = new AccountService(dir.Root, reopened);
        var plans = restored.Plans;
        plans.Clock = clock;
        Assert.Equal(clock.Now + 10, plans.Resolve(first)["nextChangeAt"]!.GetValue<long>());
        Assert.Equal("1", plans.OrganizationPool(org)["maxLogins"]!.ToString());
        Assert.Single(plans.Snapshot()["overrides"]!.AsArray(), r => r!["pending"]?.GetValue<bool>() == true);
        Assert.Throws<AccountException>(() => restored.SignInVerifiedMember(second));
        clock.Now += 10;
        Assert.Equal("2", plans.OrganizationPool(org)["maxLogins"]!.ToString());
        restored.SignInVerifiedMember(second);
        Assert.Null(Assert.Single(plans.Snapshot()["overrides"]!.AsArray())!["pending"]);
        cap["limits"]!["maxLogins"] = 3;
        cap["startsAt"] = clock.Now + 10;
        plans.Apply(cap);
        cap["limits"] = new JsonObject();
        cap["pending"] = true;
        plans.Apply(cap);
        clock.Now += 10;
        Assert.Equal("2", plans.OrganizationPool(org)["maxLogins"]!.ToString());
        Assert.Null(plans.Resolve(first)["nextChangeAt"]);
    });

    [Fact]
    public void ScheduledBonusDoesNotCancelOrResurrectPreviousBonus() => Databases.Each(open =>
    {
        using var dir = new TempDirectory();
        using var store = open("test");
        var account = new AccountService(dir.Root, store) { Iterations = 1000 };
        string user = Create(account);
        var plans = account.Plans;
        var clock = new Clock();
        plans.Clock = clock;
        var bonus = Request("""{"action":"bonus","scope":"user","days":1,"limits":{"sessionKbps":100}}""");
        bonus["targetId"] = user;
        plans.Apply(bonus);
        bonus["limits"]!["sessionKbps"] = 200;
        bonus["startsAt"] = clock.Now + 10;
        bonus["expiresAt"] = clock.Now + 20;
        plans.Apply(bonus);
        string Rate() => plans.Resolve(user)["limits"]!["sessionKbps"]!.ToString();
        Assert.Equal("2100", Rate());
        clock.Now += 10;
        Assert.Equal("2200", Rate());
        Assert.Equal(clock.Now + 10, plans.Resolve(user)["nextChangeAt"]!.GetValue<long>());
        clock.Now += 10;
        Assert.Equal("2000", Rate());
        Assert.Null(plans.Resolve(user)["nextChangeAt"]);
    });

    [Fact]
    public void VersioningDefaultDeletionAndRestart() => Databases.Each(open =>
    {
        using var dir = new TempDirectory();
        string user;
        using (var store = open("test"))
        {
            var account = new AccountService(dir.Root, store) { Iterations = 1000 };
            var plans = account.Plans;
            plans.Apply(Request("""{"action":"save","plan":{"id":"team","name":"Team","isDefault":true}}"""));
            user = Create(account);
            Assert.Equal("team", Id(plans, user));
            Assert.Throws<AccountException>(() => plans.Apply(Request("""{"action":"delete","planId":"team"}""")));
            plans.Apply(Request("""{"action":"save","plan":{"id":"team","name":"Updated","revision":1}}"""));
            Assert.Throws<AccountException>(() => plans.Apply(Request("""{"action":"save","plan":{"id":"team","name":"Stale","revision":1}}""")));
            plans.Apply(Request("""{"action":"rollback","planId":"team","revision":1}"""));
            var policy = plans.Resolve(user);
            Assert.Equal("Team", policy["name"]!.ToString());
            Assert.Equal("3", policy["revision"]!.ToString());
            plans.Apply(Request("""{"action":"save","plan":{"id":"free","isDefault":true}}"""));
            plans.Apply(Request("""{"action":"save","plan":{"id":"team","enabled":false}}"""));
            Assert.Equal("free", Id(plans, user));
            plans.Apply(Request("""{"action":"delete","planId":"team","fallbackPlanId":"pro"}"""));
            account.SignInVerifiedMember(user);
        }
        using var reopened = open("test");
        var restored = new AccountService(dir.Root, reopened);
        Assert.Equal("pro", restored.VerifyCredentials("owner@example.com", "password123").Plan);
        Assert.DoesNotContain(restored.Plans.Snapshot()["plans"]!.AsArray(), p => p!["id"]!.ToString() == "team");
    });

    [Fact]
    public void ScheduledBatchPauseResumeRenewAndFallback() => Databases.Each(open =>
    {
        using var dir = new TempDirectory();
        using var store = open("test");
        var account = new AccountService(dir.Root, store) { Iterations = 1000 };
        string first = Create(account), second = Create(account, "member@example.com");
        var plans = account.Plans;
        var clock = new Clock();
        plans.Clock = clock;
        var request = Request("""{"action":"assign","planId":"pro","days":1,"fallbackPlanId":"free"}""");
        request["userIds"] = new JsonArray(first, "missing");
        Assert.Throws<AccountException>(() => plans.Apply(request));
        Assert.Equal("free", Id(plans, first));
        request["userIds"] = new JsonArray(first, second);
        request["startsAt"] = clock.Now + 10;
        plans.Apply(request);
        Assert.Equal("free", Id(plans, first));
        clock.Now += 10;
        Assert.Equal("pro", Id(plans, first));
        Assert.Equal("pro", Id(plans, second));
        request["userIds"] = new JsonArray(first);
        request["action"] = "pause";
        plans.Apply(request);
        Assert.Equal("free", Id(plans, first));
        clock.Now += 86400;
        request["action"] = "resume";
        plans.Apply(request);
        Assert.Equal("free", Id(plans, second));
        Assert.Equal("pro", Id(plans, first));
        request["action"] = "extend";
        plans.Apply(request);
        clock.Now += 172799;
        Assert.Equal("pro", Id(plans, first));
        clock.Now++;
        Assert.Equal("free", Id(plans, first));
    });

    [Fact]
    public void OverridesBonusHardCapsAndAtomicAdmission() => Databases.Each(open =>
    {
        using var dir = new TempDirectory();
        using var store = open("test");
        var account = new AccountService(dir.Root, store) { Iterations = 1000 };
        var organizations = new EnterpriseDirectory(store);
        var user = Create(account);
        var plans = account.Plans;
        var clock = new Clock();
        plans.Clock = clock;
        plans.Apply(Request("""{"action":"override","scope":"global","limits":{"maxDevices":1,"maxLogins":1,"upload":false,"dailySeconds":100}}"""));
        account.SignInVerifiedMember(user);
        Assert.Equal("login_limit", Assert.Throws<AccountException>(() => account.SignInVerifiedMember(user)).Code);
        int claimed = 0;
        Parallel.For(0, 6, i =>
        {
            try { account.ClaimDevice(user, "pc", TestKeys.HostKey(), organizations); Interlocked.Increment(ref claimed); }
            catch (AccountException ex) when (ex.Code == "device_limit") { }
        });
        Assert.Equal(1, claimed);
        var device = account.AdminSnapshot().Devices.Single().DeviceId;
        var rule = Request("""{"action":"override","scope":"organization","limits":{"dailySeconds":90}}""");
        rule["targetId"] = organizations.OrganizationFor(user)!.Id;
        plans.Apply(rule);
        rule = Request("""{"action":"override","scope":"user","limits":{"upload":true,"dailySeconds":50,"sessionKbps":null}}""");
        rule["targetId"] = user;
        plans.Apply(rule);
        rule = Request("""{"action":"override","scope":"device","limits":{"dailySeconds":80}}""");
        rule["targetId"] = device;
        plans.Apply(rule);
        rule = Request("""{"action":"bonus","days":1,"limits":{"dailySeconds":30}}""");
        rule["userIds"] = new JsonArray(user);
        plans.Apply(rule);
        var policy = plans.Resolve(user, device);
        Assert.Equal("90", policy["limits"]!["dailySeconds"]!.ToString());
        Assert.Equal("organization", policy["sources"]!["dailySeconds"]!.ToString());
        Assert.False(policy["limits"]!["upload"]!.GetValue<bool>());
        Assert.Null(policy["limits"]!["sessionKbps"]);
        clock.Now += 86400;
        Assert.Equal("80", plans.Resolve(user, device)["limits"]!["dailySeconds"]!.ToString());
        Assert.Equal("50", plans.Resolve(user)["limits"]!["dailySeconds"]!.ToString());
    });

    [Fact]
    public void OrganizationCapsAreSharedAndCannotBeRaisedByOverrides() => Databases.Each(open =>
    {
        using var dir = new TempDirectory();
        using var store = open("test");
        var account = new AccountService(dir.Root, store) { Iterations = 1000 };
        var organizations = new EnterpriseDirectory(store);
        string first = Create(account), second = Create(account, "second@example.com");
        var cap = Request("""{"action":"override","scope":"organization","limits":{"maxDevices":1,"maxLogins":1}}""");
        cap["targetId"] = organizations.OrganizationFor(first)!.Id;
        account.Plans.Apply(cap);
        var overrideRule = Request("""{"action":"override","scope":"user","limits":{"maxDevices":null,"maxLogins":10}}""");
        overrideRule["targetId"] = second;
        account.Plans.Apply(overrideRule);
        account.SignInVerifiedMember(first);
        var claimed = account.ClaimDevice(first, "pc", TestKeys.HostKey(), organizations);
        var cert = Convert.FromBase64String(claimed.Cert);
        Assert.Equal(2, cert[0]);
        Assert.Equal(138, cert.Length);
        Assert.Equal(74, Wire.DeviceCertSignedSize);
        Assert.Equal("login_limit", Assert.Throws<AccountException>(() => account.SignInVerifiedMember(second)).Code);
        Assert.Equal("device_limit", Assert.Throws<AccountException>(() =>
            account.ClaimDevice(second, "pc2", TestKeys.HostKey(), organizations)).Code);
        Assert.True(account.TryDeleteDevice(claimed.DeviceId));
        account.ClaimDevice(second, "pc2", TestKeys.HostKey(), organizations);
    });

    [Fact]
    public void SchemaUpgradeRetainsCredentialsDevicesAndPlanOnEachBackend() => Databases.Each(open =>
    {
        using var dir = new TempDirectory();
        string user, device, token, refresh;
        byte[] key = TestKeys.HostKey();
        using (var store = open("test"))
        {
            var account = new AccountService(dir.Root, store) { Iterations = 1000 };
            user = Create(account);
            token = account.SignInVerifiedMember(user).Token;
            var claim = account.ClaimDevice(user, "pc", key, new EnterpriseDirectory(store));
            device = claim.DeviceId;
            refresh = claim.RefreshToken;
            store.EnterpriseTransaction(db =>
            {
                db.Database.ExecuteSqlRaw("DROP TABLE plan_entries");
                db.Database.ExecuteSqlRaw("UPDATE remoteflash_deployment SET version=1");
                return db.Database.ExecuteSqlRaw("UPDATE account_users SET plan='pro'");
            });
        }
        using var upgraded = open("test");
        var restored = new AccountService(dir.Root, upgraded);
        Assert.Equal(user, restored.VerifyCredentials("owner@example.com", "password123").Id);
        Assert.True(restored.UserForToken(token).Ok);
        Assert.Equal(device, restored.RefreshCert(device, refresh, key, new EnterpriseDirectory(upgraded)).DeviceId);
        Assert.Equal(device, restored.AdminSnapshot().Devices.Single().DeviceId);
        Assert.Equal("pro", Id(restored.Plans, user));
        Assert.Equal(Store.SchemaVersion, upgraded.EnterpriseTransaction(db => db.Deployments.Single().SchemaVersion));
    });
}
