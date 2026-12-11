using System.Text.Json;
using Microsoft.Data.Sqlite;
using Npgsql;
using Xunit;

namespace Remoteflash.Master.Tests;

public sealed class StoreTests : IDisposable
{
    private readonly List<string> _directories = [];

    private string TempDirectory()
    {
        string dir = Path.Combine(Path.GetTempPath(), "rf-dotnet-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _directories.Add(dir);
        return dir;
    }

    public void Dispose()
    {
        foreach (string dir in _directories)
        {
            try
            {
                Directory.Delete(dir, true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static byte[] Binding(string id)
    {
        byte[] key = new byte[Wire.IdentityKeySize];
        for (int i = 0; i < key.Length; i++)
        {
            key[i] = (byte)(i ^ id[0]);
        }
        return key;
    }

    [Fact]
    public void BindingsSurviveRestart()
    {
        string path = Path.Combine(TempDirectory(), "relay.db");
        byte[] key = Binding("123456789");
        using (Store store = Store.Open(path)!)
        {
            store.SaveBinding("123456789", key);
            store.SaveBinding("223456789", key);
            store.DeleteBinding("223456789");
        }

        using Store reopened = Store.Open(path)!;
        Dictionary<string, byte[]> bindings = reopened.LoadBindings();
        Assert.Single(bindings);
        Assert.Equal(key, bindings["123456789"]);
    }

    [Fact]
    public void ForwarderDrainsSurviveRestartAndVersionOneUpgrades()
    {
        string path = Path.Combine(TempDirectory(), "relay.db");
        Store.Open(path)!.Dispose();
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "DROP TABLE forwarder_drains; PRAGMA user_version = 1";
            command.ExecuteNonQuery();
        }
        using (Store store = Store.Open(path)!)
        {
            Assert.Null(store.CheckHealth());
            store.SetForwarderDrain("10.0.0.1:47811", true);
            store.SetForwarderDrain("10.0.0.1:47811", true);
            store.SetForwarderDrain("10.0.0.2:47811", true);
            store.SetForwarderDrain("10.0.0.2:47811", false);
        }
        using Store reopened = Store.Open(path)!;
        Assert.Equal(["10.0.0.1:47811"], reopened.LoadForwarderDrains());
    }

    [Fact]
    public void NewDatabaseUsesCurrentSchemaAndRejectsOthers()
    {
        string path = Path.Combine(TempDirectory(), "relay.db");
        Store.Open(path)!.Dispose();
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version";
            Assert.Equal(Store.SchemaVersion, Convert.ToInt32(command.ExecuteScalar()));
            command.CommandText = $"PRAGMA user_version = {Store.SchemaVersion + 1}";
            command.ExecuteNonQuery();
        }
        Assert.Throws<InvalidOperationException>(() => Store.Open(path));
    }

    [Fact]
    public void AuditSurvivesRestart()
    {
        string path = Path.Combine(TempDirectory(), "relay.db");
        using (Store store = Store.Open(path)!)
        {
            store.AddAudit(new AuditEvent
            {
                Time = 10, Kind = "signup", Actor = "a@example.com", Detail = "account created",
            });
            store.AddAudit(new AuditEvent
            {
                Time = 11, Kind = "admin", Actor = "admin", Detail = "plan x=pro", Remote = "127.0.0.1",
            });
        }

        using Store reopened = Store.Open(path)!;
        List<AuditEvent> events = reopened.RecentAudit(0);
        Assert.Equal(2, events.Count);
        Assert.Equal("admin", events[0].Kind);
        Assert.Equal("signup", events[1].Kind);
    }

    [Fact]
    public void AccountTablesSurviveRestart()
    {
        string path = Path.Combine(TempDirectory(), "relay.db");
        CheckAccountTablesRoundTrip(() => Store.Open(path)!);
    }

    [PostgresFact]
    public void PostgresHealthReportsAndRecoversFromDroppedConnection()
    {
        WithPostgresSchema(options =>
        {
            options.ApplicationName = "rf-health-" + Guid.NewGuid().ToString("N")[..12];
            options.Pooling = false;
            using Store store = Store.OpenPostgres(options.ConnectionString, "test-deployment");
            Assert.Null(store.CheckHealth());
            store.SetForwarderDrain("10.0.0.1:47811", true);

            using (var admin = new NpgsqlConnection(Environment.GetEnvironmentVariable("REMOTEFLASH_TEST_POSTGRES")))
            {
                admin.Open();
                using var kill = admin.CreateCommand();
                kill.CommandText = "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE application_name = @name";
                kill.Parameters.AddWithValue("name", options.ApplicationName);
                kill.ExecuteNonQuery();
            }

            Assert.NotNull(store.CheckHealth());
            Assert.Null(store.CheckHealth());
            Assert.Equal(["10.0.0.1:47811"], store.LoadForwarderDrains());
            // The reconnect took the deployment lock back.
            Assert.Throws<InvalidOperationException>(() =>
                Store.OpenPostgres(options.ConnectionString, "test-deployment"));
        });
    }

    [PostgresFact]
    public void PostgresMigrationAndPersistence()
    {
        WithPostgresSchema(options =>
        {
            Store Open() => Store.OpenPostgres(options.ConnectionString, "test-deployment");
            CheckAccountTablesRoundTrip(Open);
            var key = Binding("123456789");
            using (Store store = Open())
            {
                store.SaveBinding("123456789", key);
                store.AddAudit(new AuditEvent { Time = 12, Kind = "test" });
                Assert.Throws<InvalidOperationException>(() => Open());
            }
            using (Store store = Open())
            {
                Assert.Equal(key, store.LoadBindings()["123456789"]);
                Assert.Equal("test", Assert.Single(store.RecentAudit(1)).Kind);
            }
            Assert.Throws<InvalidOperationException>(() => Store.OpenPostgres(options.ConnectionString, "other"));
        });
    }

    [PostgresFact]
    public void EnablingOidcDiscardsPasswordSessionsAndPinsTheIdentityProvider()
    {
        WithPostgresSchema(options =>
        {
            string root = TempDirectory();
            using Store store = Store.OpenPostgres(options.ConnectionString, "oidc-test");
            var directory = new EnterpriseDirectory(store);
            var account = new AccountService(root, 3600, store) { Iterations = 1000 };
            var (user, passwordToken) = account.Signup("test@example.com", "password123");
            directory.BindIdentityProvider("https://id.example", "remote");
            account = new AccountService(root, 3600, store);
            Assert.False(account.UserForToken(passwordToken).Ok);
            var (_, oidcToken) = account.SignInVerifiedMember(user.Id);
            directory.BindIdentityProvider("https://id.example", "remote");
            Assert.True(new AccountService(root, 3600, store).UserForToken(oidcToken).Ok);
            Assert.Throws<InvalidOperationException>(() => directory.BindIdentityProvider("", ""));
            Assert.Throws<InvalidOperationException>(() => directory.BindIdentityProvider("https://other.example", "remote"));
        });
    }

    [PostgresFact]
    public void AdminCreatedPasswordUsersJoinEnterpriseOrganization()
    {
        WithPostgresSchema(options =>
        {
            string root = TempDirectory();
            using Store store = Store.OpenPostgres(options.ConnectionString, "password-users-test");
            var directory = new EnterpriseDirectory(store);
            var account = new AccountService(root, 3600, store) { Iterations = 1000 };
            var first = AdminServer.ProvisionEnterpriseUser(account, "password-users-test",
                "first@example.com", "password123", "member", "", "");
            Assert.Equal("admin", first.Role);
            Assert.Single(directory.Organizations());
            Assert.Equal(first.Org, directory.OrganizationFor(first.User.Id)?.Id);

            var second = AdminServer.ProvisionEnterpriseUser(account, "password-users-test",
                "second@example.com", "password123", "member", "", "");
            Assert.Equal("member", second.Role);
            Assert.Equal(first.Org, second.Org);
            Assert.Equal(first.Org, directory.OrganizationFor(second.User.Id)?.Id);
            var members = directory.Members(first.Org, first.User.Id, 10, 0)
                .ToDictionary(member => member.Id, member => member.Role);
            Assert.Equal("admin", members[first.User.Id]);
            Assert.Equal("member", members[second.User.Id]);

            var duplicate = Assert.Throws<AccountException>(() => AdminServer.ProvisionEnterpriseUser(account,
                "password-users-test", "first@example.com", "password123", "member", "", ""));
            Assert.Equal(409, duplicate.Status);
            Assert.Equal(first.User.Id, account.VerifyCredentials("first@example.com", "password123").Id);
            Assert.Equal(second.User.Id, account.VerifyCredentials("second@example.com", "password123").Id);
        });
    }

    [PostgresFact]
    public void SqliteImportIsAtomicAndDoesNotMoveLoginSessionsOrEnrollments()
    {
        string root = TempDirectory();
        string path = Path.Combine(root, "legacy.sqlite");
        const string deviceId = "123456789";
        var identity = Binding(deviceId);
        string originalToken, enrollment, refreshToken;
        using (Store store = Store.Open(path)!)
        {
            var account = new AccountService(root, 3600, store) { Iterations = 1000 };
            var (user, token) = account.Signup("test@example.com", "password123");
            originalToken = token;
            var claim = account.Claim(account.CreateEnrollment(user.Id, "Migrated machine"), identity, deviceId);
            refreshToken = claim.RefreshToken;
            enrollment = account.CreateEnrollment(user.Id, "Not migrated");
            store.SaveBinding(deviceId, identity);
            store.AddAudit(new AuditEvent { Time = 1, Kind = "legacy" });
        }

        using var original = new SqliteConnection($"Data Source={path};Pooling=False");
        original.Open();
        using var alter = original.CreateCommand();
        alter.CommandText = "ALTER TABLE audit_events RENAME TO audit_backup";
        alter.ExecuteNonQuery();

        WithPostgresSchema(options =>
        {
            using Store destination = Store.OpenPostgres(options.ConnectionString, "import-test");
            Assert.Throws<SqliteException>(() => destination.ImportLegacySqlite(path));
            Assert.Empty(destination.LoadBindings());
            Assert.False(destination.LoadAccount().Found);
            alter.CommandText = "ALTER TABLE audit_backup RENAME TO audit_events";
            alter.ExecuteNonQuery();
            destination.ImportLegacySqlite(path);
            Assert.Throws<InvalidOperationException>(() => destination.ImportLegacySqlite(path));
            Assert.Equal(identity, destination.LoadBindings()[deviceId]);
            Assert.Equal("legacy", Assert.Single(destination.RecentAudit(1)).Kind);
            var migrated = new AccountService(root, 3600, destination);
            Assert.False(migrated.UserForToken(originalToken).Ok);
            var (user, _) = migrated.Login("test@example.com", "password123");
            Assert.Equal(deviceId, Assert.Single(migrated.DevicesFor(user.Id)).DeviceId);
            Assert.Equal(deviceId, migrated.RefreshCert(deviceId, refreshToken, identity).DeviceId);
            Assert.Throws<AccountException>(() => migrated.Claim(enrollment, identity, ""));
        });
    }

    [PostgresFact]
    public void JoinLinksEnrollDevicesAndCarryTheControlPolicy()
    {
        WithPostgresSchema(options =>
        {
            string root = TempDirectory();
            using Store store = Store.OpenPostgres(options.ConnectionString, "join-links-test");
            var directory = new EnterpriseDirectory(store);
            var account = new AccountService(root, 3600, store) { Iterations = 1000 };
            var admin = AdminServer.ProvisionEnterpriseUser(account, "join-links-test",
                "admin@example.com", "password123", "member", "", "");
            var member = AdminServer.ProvisionEnterpriseUser(account, "join-links-test",
                "member@example.com", "password123", "member", admin.Org, "");

            // Only an organization administrator may hand out a link.
            Assert.Throws<AccountException>(() =>
                directory.CreateJoinLink(admin.Org, member.User.Id, "lab", 1, 3600, false));

            JoinLinkIssue issue = directory.CreateJoinLink(admin.Org, admin.User.Id, "lab", 2, 3600, false);
            Assert.Equal(43, issue.Token.Length);
            Assert.DoesNotContain(issue.Token, directory.JoinLinks(admin.Org, admin.User.Id, 10, 0)
                .Select(link => link.Id));

            JoinTarget target = directory.ResolveJoinLink(issue.Token);
            Assert.Equal(admin.Org, target.Organization);
            Assert.False(target.AllowControl);

            JoinClaim first = directory.ClaimJoinLink(account, issue.Token, Binding("123456789"), "pc-1");
            Assert.False(first.AllowControl);
            Assert.True(Protocol.ValidId(first.Claim.DeviceId));
            Assert.True(account.DeviceCredentialValid(first.Claim.DeviceId, first.Claim.RefreshToken,
                Binding("123456789")));
            Assert.False(account.DeviceCredentialValid(first.Claim.DeviceId, first.Claim.RefreshToken,
                Binding("223456789")));
            Assert.False(directory.PolicyFor(first.Claim.DeviceId).AllowControl);

            // The plan quota of a personal account does not cap the fleet, but
            // the link's own use count does.
            JoinClaim second = directory.ClaimJoinLink(account, issue.Token, Binding("223456789"), "pc-2");
            Assert.NotEqual(first.Claim.DeviceId, second.Claim.DeviceId);
            var exhausted = Assert.Throws<AccountException>(() =>
                directory.ClaimJoinLink(account, issue.Token, Binding("323456789"), "pc-3"));
            Assert.Equal(404, exhausted.Status);

            // An administrator can let one of them control other computers.
            directory.SetDeviceControl(admin.Org, admin.User.Id, first.Claim.DeviceId, true);
            Assert.True(directory.PolicyFor(first.Claim.DeviceId).AllowControl);
            Assert.False(directory.PolicyFor(second.Claim.DeviceId).AllowControl);
            Assert.Contains(directory.Devices(admin.Org, admin.User.Id, 10, 0),
                device => device.Id == first.Claim.DeviceId && device.AllowControl);
            Assert.Throws<AccountException>(() =>
                directory.SetDeviceControl(admin.Org, member.User.Id, first.Claim.DeviceId, false));

            directory.RevokeJoinLink(admin.Org, admin.User.Id, issue.Link.Id);
            Assert.Throws<AccountException>(() => directory.ResolveJoinLink(issue.Token));
            Assert.Equal(2, Assert.Single(directory.JoinLinks(admin.Org, admin.User.Id, 10, 0)).Uses);
        });
    }

    private static void WithPostgresSchema(Action<NpgsqlConnectionStringBuilder> body)
    {
        string connectionString = Environment.GetEnvironmentVariable("REMOTEFLASH_TEST_POSTGRES")!;
        string schema = "rf_test_" + Guid.NewGuid().ToString("N");
        using var connection = new NpgsqlConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"CREATE SCHEMA {schema}";
        command.ExecuteNonQuery();
        try
        {
            var options = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema };
            body(options);
        }
        finally
        {
            command.CommandText = $"DROP SCHEMA {schema} CASCADE";
            command.ExecuteNonQuery();
        }
    }

    private static void CheckAccountTablesRoundTrip(Func<Store> open)
    {
        const string userId = "user-id";
        const string deviceId = "123456789";
        AccountData data = AccountData.Create();
        data.Users[userId] = new AccountUser
        {
            Id = userId, Email = "user@example.com", PasswordSalt = [1], PasswordHash = [2],
            PasswordIterations = 1000, TenantId = [3], Plan = "pro", CreatedAt = 4, Status = "disabled",
        };
        data.Sessions["token-hash"] = new AccountSession { UserId = userId, CreatedAt = 5, ExpiresAt = 6 };
        data.Devices[deviceId] = new AccountDevice
        {
            DeviceId = deviceId, HostKey = Binding(deviceId), UserId = userId, Name = "device",
            RefreshHash = "refresh-hash", CreatedAt = 7, LastSeen = 8,
        };
        data.Enrollments["code-hash"] = new AccountEnrollment
        {
            UserId = userId, Name = "enrollment", CreatedAt = 9, ExpiresAt = 10, Used = true,
        };
        data.Shares[AccountService.ShareKey(deviceId, userId)] = "control";
        data.RevokedDevices[deviceId] = 11;
        data.RevokedTenants["tenant-id"] = 12;
        data.RevokedUsers[userId] = 13;

        using (Store store = open())
        {
            Assert.False(store.LoadAccount().Found);
            store.SaveAccount(data);
        }

        using Store reopened = open();
        var (actual, found) = reopened.LoadAccount();
        Assert.True(found);
        Assert.Equal(JsonSerializer.Serialize(data), JsonSerializer.Serialize(actual));

        reopened.SaveAccount(AccountData.Create());
        Assert.False(reopened.LoadAccount().Found);
    }

    [Fact]
    public void AccountRefusesUnimportedLegacyJson()
    {
        string dir = TempDirectory();
        File.WriteAllText(Path.Combine(dir, "account.json"), "{}");
        using Store store = Store.Open(Path.Combine(dir, "relay.db"))!;
        Assert.Throws<InvalidOperationException>(() => new AccountService(dir, 3600, store));
    }

    private sealed class PostgresFactAttribute : FactAttribute
    {
        public PostgresFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("REMOTEFLASH_TEST_POSTGRES")))
                Skip = "REMOTEFLASH_TEST_POSTGRES is not configured";
        }
    }
}
