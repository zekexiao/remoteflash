using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Remoteflash.Master.Tests;

public sealed class AccountAuthTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("text/plain")]
    [InlineData("application/x-www-form-urlencoded")]
    [InlineData("multipart/form-data; boundary=x")]
    [InlineData("application/jsonx")]
    [InlineData("application/json, text/plain")]
    public void AuthenticationWritesRequireJson(string? contentType)
    {
        Assert.Equal(415, Assert.Throws<AccountException>(() => AdminServer.RequireAuthJson(contentType)).Status);
        AdminServer.RequireAuthJson("APPLICATION/JSON; charset=utf-8");
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Time = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Time;
    }

    [Fact]
    public void CodesAreBoundLimitedExpiringAndSingleUse()
    {
        var clock = new Clock();
        var codes = new VerificationCodes(clock);
        const string address = "a@example.org";
        codes.Limit(address, "ip");
        Assert.Throws<AccountException>(() => codes.Limit(address, "other"));
        string Issue() => codes.Issue("state", "login", address, "id");
        string Consume(string code) => codes.Consume("state", "login", address, code);
        var value = Issue();
        Assert.Throws<AccountException>(() => codes.Consume("other", "login", address, value));
        Assert.Throws<AccountException>(() => codes.Consume("state", "reset", address, value));
        Assert.Equal("id", Consume(value));
        Assert.Throws<AccountException>(() => Consume(value));
        value = Issue();
        for (int i = 0; i < 5; i++) Assert.Throws<AccountException>(() => Consume("wrong"));
        Assert.Throws<AccountException>(() => Consume(value));
        value = Issue();
        clock.Time = clock.Time.AddMinutes(3);
        Assert.Throws<AccountException>(() => Consume(value));
    }

    [Fact]
    public void DisableEitherCommitsAllRevocationsOrKeepsAccountUsable()
    {
        using var root = new TempDirectory();
        using var store = Store.OpenSqlite(Path.Combine(root.Root, "db.sqlite"), "status-test");
        var account = new AccountService(root.Root, store) { Iterations = 1000 };
        var member = AdminServer.ProvisionEnterpriseUser(account, "test", "member@example.org", "password", "admin", "", "");
        string id = member.User.Id, token = account.SignInVerifiedMember(id).Token;
        var claim = account.ClaimDevice(id, "pc", TestKeys.HostKey(), new EnterpriseDirectory(store));
        var cert = Protocol.DecodeDeviceCert(Convert.FromBase64String(claim.Cert))!;
        var flows = new PasswordSignIn();
        var approved = flows.Start();
        flows.Approve(approved.Url.Split('=')[1], approved.Confirmation, () => id);
        var codes = account.Auth.Codes;
        string otp = codes.Issue("state", "reset", member.User.Email, id);
        store.EnterpriseTransaction(db =>
        {
            db.SessionLeases.Add(new SessionLeaseRow { Id = "lease", Actor = id, Org = member.Org });
            return db.Database.ExecuteSqlRaw("""
                CREATE TRIGGER abort_disable BEFORE UPDATE OF status ON account_users
                WHEN NEW.status='disabled' BEGIN SELECT RAISE(ABORT, 'test failure'); END
                """);
        });
        Assert.Throws<DbUpdateException>(() => account.SetStatus(id, "disabled", flows));
        Assert.True(account.UserForToken(token).Ok);
        Assert.False(account.RevokedCert(cert.DeviceId, cert.TenantId, cert.IssuedAt));
        Assert.Equal(id, codes.Consume("state", "reset", member.User.Email, otp, checkOnly: true));
        Assert.True(store.EnterpriseTransaction(db => db.Users.Single().Status == "active" && db.Sessions.Any() &&
            !db.SessionLeases.Single().Revoked && !db.Revocations.Any()));
        store.EnterpriseTransaction(db => db.Database.ExecuteSqlRaw("DROP TRIGGER abort_disable"));
        account.SetStatus(id, "disabled", flows);
        Assert.False(account.UserForToken(token).Ok);
        Assert.Throws<AccountException>(() => flows.Consume(approved.Poll));
        Assert.Throws<AccountException>(() => codes.Consume("state", "reset", member.User.Email, otp));
        Assert.True(store.EnterpriseTransaction(db => db.Users.Single().Status == "disabled" && !db.Sessions.Any() &&
            db.SessionLeases.Single().Revoked && db.Revocations.Any(r => r.Kind == "tenant") &&
            db.Revocations.Any(r => r.Kind == "device" && r.Key == cert.DeviceId)));
        account.SetStatus(id, "active", flows);
        Assert.False(new AccountService(root.Root, store).UserForToken(token).Ok);
    }

    [Fact]
    public async Task DeliveryDoesNotBlockRequestsAndDropsInvalidatedAndExcessWork()
    {
        using var root = new TempDirectory();
        using var store = Store.OpenSqlite(Path.Combine(root.Root, "db.sqlite"), "queue-test");
        var account = new AccountService(root.Root, store) { Iterations = 1000 };
        var auth = account.Auth;
        auth.Configure(auth.Settings with { EmailCode = true, Delivery = new DeliverySettings
            { SmtpHost = "host.example.org", SmtpFrom = "sender@example.org" } });
        string Add(string name) => AdminServer.ProvisionEnterpriseUser(account, "test", name + "@example.org",
            "password", "member", "", "").User.Id;
        Add("first");
        var revoked = Add("revoked");
        Add("approved");
        Add("last");
        Add("overflow");
        var signin = new PasswordSignIn();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lastStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new List<string>();
        async Task Send(DeliverySettings settings, bool sms, string address, string code, CancellationToken ct)
        {
            sent.Add(address);
            if (address == "first@example.org")
            {
                firstStarted.SetResult();
                await unblock.Task.WaitAsync(ct);
                throw new AccountException(502, "delivery_failed", "fixture");
            }
            if (address == "last@example.org") lastStarted.SetResult();
        }
        using var queue = new VerificationDeliveryQueue(auth, signin, Send, capacity: 4, workers: 1);
        OidcStart Request(string name)
        {
            var start = signin.Start();
            queue.Enqueue(start.Url.Split('=')[1], "login", name + "@example.org", "", "ip");
            return start;
        }
        await queue.StartAsync(default);
        try
        {
            Request("first");
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Request("missing");
            Request("revoked");
            account.SetStatus(revoked, "disabled", signin);
            account.SetStatus(revoked, "active", signin);
            var approved = Request("approved");
            signin.Approve(approved.Url.Split('=')[1], approved.Confirmation, () => "approved");
            Request("last");
            Request("overflow");
            Assert.Equal(429, Assert.Throws<AccountException>(() => Request("overflow")).Status);
            unblock.SetResult();
            await lastStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { await queue.StopAsync(default); }
        Assert.Equal(["first@example.org", "last@example.org"], sent);
    }

    [Fact]
    public void CodesDoNotDisplaceAnotherFlowOrPurpose()
    {
        var codes = new VerificationCodes();
        const string address = "o'neill@example.org";
        string first = codes.Issue("a", "login", address, "user");
        string second = codes.Issue("b", "login", address, "user");
        string reset = codes.Issue("a", "reset", address, "user");
        Assert.Equal("user", codes.Consume("a", "login", address, first));
        Assert.Equal("user", codes.Consume("b", "login", address, second));
        Assert.Equal("user", codes.Consume("a", "reset", address, reset));
        var limiter = new VerificationCodes();
        for (int i = 0; i < 101; i++) limiter.Limit($"unknown{i}@example.org", $"ip{i}");
        Assert.Equal(6, limiter.Issue("state", "login", address, "user").Length);
    }

    [Fact]
    public void LegacyEmailWorksAndPreparedChangesRecheckCredentialsAndPolicy() => Databases.Each(open =>
    {
        using var root = new TempDirectory();
        using var store = open("auth-test");
        var account = new AccountService(root.Root, store) { Iterations = 1000 };
        var auth = account.Auth;
        const string address = "o'neill@example.org";
        var created = AdminServer.ProvisionEnterpriseUser(account, "test", address, "password", "admin", "", "");
        var id = created.User.Id;
        auth.Configure(auth.Settings with { EmailCode = true, Delivery = new DeliverySettings
            { SmtpHost = "host.example.org", SmtpFrom = "sender@example.org" } });
        Assert.False(AccountAuth.DeliverableEmail("recipient@example.org\r\nBcc:other@example.org"));
        Assert.False(AccountAuth.DeliverableEmail("<recipient@example.org>"));
        Func<string> Prepare(string action) => auth.PrepareVerification("flow", action, address, "",
            auth.Codes.Issue("flow", action, address, id), "", "replacement");
        Assert.Equal(id, Prepare("login")());
        var reset = Prepare("reset");
        var adminReset = account.PrepareAdminReset(id, "replacement");
        var checkedUser = account.VerifyCredentials(address, "password");
        account.SetPassword(id, "intervening");
        Assert.Equal(409, Assert.Throws<AccountException>(adminReset).Status);
        Assert.Throws<AccountException>(() => account.RecheckCredentials(address, checkedUser));
        Assert.Throws<AccountException>(() => reset());
        var resetAfterChange = Prepare("reset");
        auth.Configure(auth.Settings with { EmailCode = false });
        Assert.Equal(409, Assert.Throws<AccountException>(() => resetAfterChange()).Status);
        Assert.Equal(id, account.VerifyCredentials(address, "intervening").Id);
    });

    [Fact]
    public void RoleAndRevocationCommitTogether() => Databases.Each(open =>
    {
        using var root = new TempDirectory();
        using var store = open("auth-test");
        var account = new AccountService(root.Root, store) { Iterations = 1000 };
        var admin = AdminServer.ProvisionEnterpriseUser(account, "test", "admin@example.org", "password", "admin", "", "");
        var member = AdminServer.ProvisionEnterpriseUser(account, "test", "member@example.org", "password", "member", admin.Org, "");
        string id = member.User.Id, token = account.SignInVerifiedMember(id).Token;
        store.EnterpriseTransaction(db =>
        {
            db.SessionLeases.Add(new SessionLeaseRow { Id = "lease", Actor = id, Org = admin.Org });
            return true;
        });
        void Promote(MasterDbContext db) => EnterpriseDirectory.SetRole(db, admin.Org, admin.User.Id, id, "admin");
        Assert.Throws<InvalidOperationException>(() => account.Auth.ChangeMember(id, null, db =>
        {
            Promote(db);
            throw new InvalidOperationException("Abort transaction");
        }));
        Assert.True(account.UserForToken(token).Ok);
        Assert.Equal("member", account.AdminSnapshot().Users.Single(u => u.Id == id).Role);
        Assert.False(store.EnterpriseTransaction(db => db.SessionLeases.Single().Revoked));
        account.Auth.ChangeMember(id, null, Promote);
        Assert.False(account.UserForToken(token).Ok);
        Assert.Equal("admin", account.AdminSnapshot().Users.Single(u => u.Id == id).Role);
        Assert.True(store.EnterpriseTransaction(db => db.SessionLeases.Single().Revoked));
        Assert.False(new AccountService(root.Root, store).UserForToken(token).Ok);
    });

    [Fact]
    public void AliasAndMethodChangesDoNotBypassSubjectBinding() => Databases.Each(open =>
    {
        using var root = new TempDirectory();
        using var store = open("auth-test");
        var orgs = new EnterpriseDirectory(store);
        var account = new AccountService(root.Root, store, "https://id.example", "client") { Iterations = 1000 };
        var auth = account.Auth;
        Assert.Equal("oidc", auth.Settings.Mode);
        auth.Configure(auth.Settings with { Mode = "mixed", UsernamePassword = true, PhonePassword = true });
        var admin = AdminServer.ProvisionEnterpriseUser(account, "test", "admin@example.org", "password", "admin", "", "");
        var member = AdminServer.ProvisionEnterpriseUser(account, "test", "m@example.org", "password", "member", admin.Org, "", "Alice", "+14155550123");
        var id = member.User.Id;
        Assert.Equal(id, account.VerifyCredentials("alice", "password").Id);
        Assert.Equal(id, account.VerifyCredentials("+14155550123", "password").Id);
        var token = account.SignInVerifiedMember(id).Token;
        auth.Configure(auth.Settings with { EmailPassword = false });
        Assert.False(account.UserForToken(token).Ok);
        Assert.Throws<AccountException>(() => account.VerifyCredentials("m@example.org", "password"));
        string boundToken = account.SignInVerifiedMember(id).Token;
        auth.ChangeMember(id, null, db => EnterpriseDirectory.AssignSubject(db, admin.Org, admin.User.Id, id, "subject"));
        Assert.False(account.UserForToken(boundToken).Ok);
        Assert.True(account.AdminSnapshot().Users.Single(u => u.Id == id).Oidc);
        Assert.Throws<AccountException>(() => auth.SetAliases(id, "other", "", null));
        Assert.Throws<AccountException>(() => account.VerifyCredentials("alice", "password"));
        Assert.Throws<AccountException>(() => account.SetPassword(id, "replacement"));
        Assert.Equal(id, orgs.AccountForSubject("subject"));
        auth.Configure(auth.Settings with { Mode = "oidc" });
        Assert.Equal(400, Assert.Throws<AccountException>(() => account.SetPassword(admin.User.Id, "replacement")).Status);
        auth.Configure(auth.Settings with { Mode = "mixed" });
        Assert.Equal("mixed", new AccountService(root.Root, store, "https://id.example", "client").Auth.Settings.Mode);
    });

    [Fact]
    public void ReplacingLegacyAliasesRevokesOnlyThatAccountAndRollsBackOnConflict() => Databases.Each(open =>
    {
        using var root = new TempDirectory();
        using var store = open("auth-test");
        var account = new AccountService(root.Root, store) { Iterations = 1000 };
        var auth = account.Auth;
        var admin = AdminServer.ProvisionEnterpriseUser(account, "test", "admin@example.org", "password", "admin", "", "", "admin", "+14155550123");
        var user = AdminServer.ProvisionEnterpriseUser(account, "test", "user@example.org", "password", "member", admin.Org, "");
        string id = user.User.Id;
        auth.Configure(auth.Settings with { UsernamePassword = true, PhonePassword = true });
        var flows = new PasswordSignIn();
        auth.SetAliases(id, "Legacy", "+14155550124", flows);
        Assert.Equal(id, account.VerifyCredentials("legacy", "password").Id);
        var session = account.SignInVerifiedMember(id);
        var other = account.SignInVerifiedMember(admin.User.Id);
        var pending = flows.Start();
        flows.Approve(pending.Url.Split('=')[1], pending.Confirmation, () => id);
        var code = auth.Codes.Issue("state", "reset", "+14155550124", id);
        store.EnterpriseTransaction(db =>
        {
            db.SessionLeases.Add(new SessionLeaseRow { Id = "lease", Actor = id, Org = admin.Org });
            return true;
        });
        Assert.Throws<AccountException>(() => auth.SetAliases(id, "ADMIN", "", flows));
        Assert.Throws<AccountException>(() => auth.SetAliases(id, "other", "+14155550123", flows));
        Assert.Throws<AccountException>(() => auth.SetAliases(id, "other", "14155550125", flows));
        Assert.True(account.UserForToken(session.Token).Ok);
        Assert.Equal(id, account.VerifyCredentials("+14155550124", "password").Id);
        auth.SetAliases(id, "", "", flows);
        Assert.Throws<AccountException>(() => account.VerifyCredentials("legacy", "password"));
        Assert.Throws<AccountException>(() => account.VerifyCredentials("+14155550124", "password"));
        Assert.Throws<AccountException>(() => auth.Codes.Consume("state", "reset", "+14155550124", code));
        Assert.Throws<AccountException>(() => flows.Consume(pending.Poll));
        Assert.True(store.EnterpriseTransaction(db => db.SessionLeases.Single().Revoked));
        Assert.False(account.UserForToken(session.Token).Ok);
        Assert.True(account.UserForToken(other.Token).Ok);
        var reloaded = new AccountService(root.Root, store);
        Assert.False(reloaded.UserForToken(session.Token).Ok);
        Assert.False(reloaded.AdminSnapshot().Users.Single(u => u.Id == id).Oidc);
    });

    [Fact]
    public void SettingsRequireOriginalKeyAndAuthenticatedCiphertext() => Databases.Each(open =>
    {
        using var root = new TempDirectory();
        using var store = open("auth-test");
        var auth = new AccountService(root.Root, store).Auth;
        var delivery = new DeliverySettings { SmtpHost = "smtp.example.org", SmtpUser = "sender", SmtpFrom = "sender@example.org",
            SmtpPassword = "private-password", SmsUrl = "https://sms.example.org/send", SmsToken = "private-token" };
        auth.Configure(auth.Settings with { Delivery = delivery });
        string Saved() => store.EnterpriseTransaction(db => db.AuthEntries.Find(AuthSettingsCipher.RowKey)!.Value);
        string first = Saved();
        Assert.DoesNotContain(delivery.SmtpPassword, first);
        Assert.DoesNotContain(delivery.SmsToken, first);
        auth.Configure(auth.Settings with { Delivery = delivery with { SmtpPassword = "", SmsToken = "" } });
        string second = Saved();
        Assert.NotEqual(first, second);
        Assert.Equal(delivery, new AccountService(root.Root, store).Auth.Settings.Delivery);
        using var missing = new TempDirectory();
        Assert.Throws<InvalidOperationException>(() => new AccountService(missing.Root, store));
        string key = Path.Combine(missing.Root, AccountService.KeyFilename);
        Assert.False(File.Exists(key));
        File.WriteAllBytes(key, new byte[32]);
        Assert.Throws<InvalidOperationException>(() => new AccountService(missing.Root, store));
        Assert.Equal(second, Saved());
        store.EnterpriseTransaction(db =>
        {
            var bytes = Convert.FromBase64String(second);
            bytes[^1] ^= 1;
            db.AuthEntries.Find(AuthSettingsCipher.RowKey)!.Value = Convert.ToBase64String(bytes);
            return true;
        });
        Assert.Throws<InvalidOperationException>(() => new AccountService(root.Root, store));
    });

    [Fact]
    public void RegistrationCannotReserveDisabledAliasesOrUseSubdomains() => Databases.Each(open =>
    {
        using var root = new TempDirectory();
        using var store = open("auth-test");
        var account = new AccountService(root.Root, store) { Iterations = 1000 };
        var admin = AdminServer.ProvisionEnterpriseUser(account, "test", "admin@example.org", "password", "admin", "", "");
        var auth = account.Auth;
        auth.Configure(auth.Settings with { Registration = "domain", OrgId = admin.Org, Domains = "example.org",
            Delivery = new DeliverySettings { SmtpHost = "host.example.org", SmtpFrom = "sender@example.org" } });
        string Register(string email, string username) => auth.Verify("state", "register", email, "",
            auth.Codes.Issue("state", "register", email, "new"), username, "password");
        Assert.Throws<AccountException>(() => Register("a@example.org", "reserved"));
        Assert.Throws<AccountException>(() => Register("a@sub.example.org", ""));
        string id = Register("a@example.org", "");
        Assert.Empty(account.AdminSnapshot().Users.Single(u => u.Id == id).Username);
    });

    [Fact]
    public void ImportAndInviteAreAtomicAndRecoveryRevokesSessions() => Databases.Each(open =>
    {
        using var root = new TempDirectory();
        using var store = open("auth-test");
        var account = new AccountService(root.Root, store) { Iterations = 1000 };
        var admin = AdminServer.ProvisionEnterpriseUser(account, "test", "admin@example.org", "password", "admin", "", "");
        var row = new ImportUser("m@example.org", "member", "", "password", "member", admin.Org);
        Assert.Throws<AccountException>(() => account.Import([row, row with { Email = "b@example.org" }]));
        Assert.Single(account.AdminSnapshot().Users);
        Assert.Equal(1, account.Import([row]));
        var auth = account.Auth;
        auth.Configure(auth.Settings with { Registration = "invite", OrgId = admin.Org, EmailCode = true, UsernamePassword = true,
            Delivery = new DeliverySettings { SmtpHost = "host.example.org", SmtpFrom = "sender@example.org", SmtpUser = "sender", SmtpPassword = "private-value" } });
        Assert.DoesNotContain("private-value", JsonSerializer.Serialize(auth.Settings.Redacted()));
        string invite = auth.Invite(admin.Org).Code;
        string Register(string email, string username) => auth.Verify("state", "register", email, invite,
            auth.Codes.Issue("state", "register", email, "new"), username, "password");
        const string email = "new@example.org";
        Assert.Throws<AccountException>(() => Register(email, "member"));
        string id = Register(email, "new");
        Assert.Equal("member", account.AdminSnapshot().Users.Single(u => u.Id == id).Role);
        Assert.Throws<AccountException>(() => Register("other@example.org", "other"));
        var token = account.SignInVerifiedMember(id).Token;
        auth.Verify("state", "reset", email, "", auth.Codes.Issue("state", "reset", email, id), "", "replacement");
        Assert.False(account.UserForToken(token).Ok);
        Assert.Equal(id, account.VerifyCredentials(email, "replacement").Id);
    });

    [Fact]
    public async Task MixedFlowRetainsConfirmationAndCannotAlsoApproveLocally()
    {
        var flows = new PasswordSignIn();
        var start = flows.Start();
        string state = start.Url.Split('=')[1];
        Action? finish = null;
        var latest = DateTimeOffset.UtcNow.AddMinutes(4);
        await flows.ChooseOidc(state, (confirmation, deadline, retire) =>
        {
            Assert.True(deadline <= latest);
            finish = retire;
            Assert.Equal(start.Confirmation, confirmation);
            return Task.FromResult(new OidcStart("https://id.example", "secondary", confirmation));
        });
        Assert.Equal("secondary", flows.ExternalPoll(start.Poll));
        Assert.Throws<AccountException>(() => flows.Approve(state, start.Confirmation, () => "local"));
        finish!();
        Assert.Throws<AccountException>(() => flows.ExternalPoll(start.Poll));
        for (int i = 0; i < 257; i++)
        {
            var next = flows.Start();
            await flows.ChooseOidc(next.Url.Split('=')[1], (confirmation, _, retire) =>
            {
                finish = retire;
                return Task.FromResult(new OidcStart("https://id.example", "secondary", confirmation));
            });
            finish!();
        }
    }
}
