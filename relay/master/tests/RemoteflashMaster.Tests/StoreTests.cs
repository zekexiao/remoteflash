using System.Text.Json;
using Microsoft.Data.Sqlite;
using Npgsql;
using Xunit;

namespace Remoteflash.Master.Tests;

/// <summary>
/// The master keeps its state in one relational database, PostgreSQL or
/// SQLite. Every test here runs on both: SQLite always, PostgreSQL when
/// REMOTEFLASH_TEST_POSTGRES names a server.
/// </summary>
public sealed class StoreTests : IDisposable
{
    private readonly List<TempDirectory> _directories = [];

    public void Dispose()
    {
        foreach (TempDirectory directory in _directories)
        {
            directory.Dispose();
        }
    }

    private TempDirectory NewDirectory()
    {
        var directory = new TempDirectory();
        _directories.Add(directory);
        return directory;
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

    [PostgresFact]
    public void PostgresHealthReportsAndRecoversFromDroppedConnection()
    {
        Postgres.WithSchema(options =>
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

    [Fact]
    public void PersistenceSurvivesReopenAndKeepsASecondMasterOut()
    {
        Databases.Each(open =>
        {
            CheckAccountTablesRoundTrip(() => open("test-deployment"));
            var key = Binding("123456789");
            using (Store store = open("test-deployment"))
            {
                store.SaveBinding("123456789", key);
                store.AddAudit(new AuditEvent { Time = 12, Kind = "test" });
                Assert.Null(store.CheckHealth());
                // The deployment lock keeps a second master out.
                Assert.Throws<InvalidOperationException>(() => open("test-deployment"));
            }
            using (Store store = open("test-deployment"))
            {
                Assert.Contains(store.Path, new[] { "PostgreSQL", "SQLite" });
                Assert.Equal(key, store.LoadBindings()["123456789"]);
                Assert.Equal("test", Assert.Single(store.RecentAudit(1)).Kind);
            }
            // A database of another deployment is refused.
            Assert.Throws<InvalidOperationException>(() => open("other"));
        });
    }

    [Fact]
    public void TheDeploymentMarkerNamesTheOwnerAndTheSchemaVersion()
    {
        string path = Path.Combine(NewDirectory().Root, "state.db");
        using (Store store = Store.OpenSqlite(path, "marker-test"))
        {
            Assert.Equal("SQLite", store.Path);
        }

        using var connection = new SqliteConnection($"Data Source={path}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT deployment, version FROM remoteflash_deployment";
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal("marker-test", reader.GetString(0));
        Assert.Equal(Store.SchemaVersion, reader.GetInt32(1));
    }

    [Fact]
    public void ADatabaseOfAnotherSchemaIsRefused()
    {
        // The model changed with the move to EF Core and nothing migrates an
        // older database, so a file that holds tables this master did not
        // create must be refused instead of opened against the wrong model.
        string path = Path.Combine(NewDirectory().Root, "foreign.db");
        using (var connection = new SqliteConnection($"Data Source={path}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE unrelated (id INTEGER PRIMARY KEY)";
            command.ExecuteNonQuery();
        }

        InvalidOperationException error =
            Assert.Throws<InvalidOperationException>(() => Store.OpenSqlite(path, "foreign-test"));
        Assert.Contains("did not create", error.Message);
    }

    [Fact]
    public void EnablingOidcDiscardsPasswordSessionsAndPinsTheIdentityProvider()
    {
        Databases.Each(open =>
        {
            string root = NewDirectory().Root;
            using Store store = open("oidc-test");
            var directory = new EnterpriseDirectory(store);
            var account = new AccountService(root, store) { Iterations = 1000 };
            var created = AdminServer.ProvisionEnterpriseUser(account, "oidc-test",
                "test@example.com", "password123", "member", "", "");
            (_, string passwordToken) = account.SignInVerifiedMember(created.User.Id);
            Assert.True(account.UserForToken(passwordToken).Ok);

            directory.BindIdentityProvider("https://id.example", "remote");
            // The password session is gone once the identity provider is bound.
            var reloaded = new AccountService(root, store);
            Assert.False(reloaded.UserForToken(passwordToken).Ok);

            // A session issued afterwards survives.
            (_, string oidcToken) = reloaded.SignInVerifiedMember(created.User.Id);
            directory.BindIdentityProvider("https://id.example", "remote");
            Assert.True(new AccountService(root, store).UserForToken(oidcToken).Ok);

            // The identity provider is pinned.
            Assert.Throws<InvalidOperationException>(() => directory.BindIdentityProvider("", ""));
            Assert.Throws<InvalidOperationException>(() =>
                directory.BindIdentityProvider("https://other.example", "remote"));
        });
    }

    [Fact]
    public void AdminCreatedPasswordUsersJoinEnterpriseOrganization()
    {
        Databases.Each(open =>
        {
            string root = NewDirectory().Root;
            using Store store = open("password-users-test");
            var directory = new EnterpriseDirectory(store);
            var account = new AccountService(root, store) { Iterations = 1000 };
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

    [Fact]
    public void JoinLinksEnrollDevicesAndCarryTheControlPolicy()
    {
        Databases.Each(open =>
        {
            string root = NewDirectory().Root;
            using Store store = open("join-links-test");
            var directory = new EnterpriseDirectory(store);
            var account = new AccountService(root, store) { Iterations = 1000 };
            var admin = AdminServer.ProvisionEnterpriseUser(account, "join-links-test",
                "admin@example.com", "password123", "member", "", "");
            var member = AdminServer.ProvisionEnterpriseUser(account, "join-links-test",
                "member@example.com", "password123", "member", admin.Org, "");

            // Only an organization administrator may hand out a link.
            Assert.Throws<AccountException>(() =>
                directory.CreateJoinLink(admin.Org, member.User.Id, "lab", 1, 3600));

            JoinLinkIssue issue = directory.CreateJoinLink(admin.Org, admin.User.Id, "lab", 2, 3600);
            Assert.Equal(43, issue.Token.Length);
            Assert.DoesNotContain(issue.Token, directory.JoinLinks(admin.Org, admin.User.Id, 10, 0)
                .Select(link => link.Id));

            JoinTarget target = directory.ResolveJoinLink(issue.Token);
            Assert.Equal(admin.Org, target.Organization);
            Assert.Equal("lab", target.Name);

            // The device takes the control policy the host reports itself.
            JoinClaim first = directory.ClaimJoinLink(account, issue.Token, Binding("123456789"), "pc-1", true);
            Assert.True(first.AllowControl);
            Assert.True(directory.PolicyFor(first.Claim.DeviceId).AllowControl);
            Assert.True(Protocol.ValidId(first.Claim.DeviceId));
            Assert.True(account.DeviceCredentialValid(first.Claim.DeviceId, first.Claim.RefreshToken,
                Binding("123456789")));
            Assert.False(account.DeviceCredentialValid(first.Claim.DeviceId, first.Claim.RefreshToken,
                Binding("223456789")));

            JoinClaim second = directory.ClaimJoinLink(account, issue.Token, Binding("223456789"), "pc-2", false);
            Assert.False(second.AllowControl);
            Assert.False(directory.PolicyFor(second.Claim.DeviceId).AllowControl);
            Assert.NotEqual(first.Claim.DeviceId, second.Claim.DeviceId);

            // The link's own use count limits the fleet.
            var exhausted = Assert.Throws<AccountException>(() =>
                directory.ClaimJoinLink(account, issue.Token, Binding("323456789"), "pc-3", false));
            Assert.Equal(404, exhausted.Status);

            // An administrator can still change the policy afterwards.
            directory.SetDeviceControl(admin.Org, admin.User.Id, first.Claim.DeviceId, false);
            Assert.False(directory.PolicyFor(first.Claim.DeviceId).AllowControl);
            directory.SetDeviceControl(admin.Org, admin.User.Id, second.Claim.DeviceId, true);
            Assert.True(directory.PolicyFor(second.Claim.DeviceId).AllowControl);
            Assert.Contains(directory.Devices(admin.Org, admin.User.Id, 10, 0),
                device => device.Id == first.Claim.DeviceId && !device.AllowControl);
            Assert.Throws<AccountException>(() =>
                directory.SetDeviceControl(admin.Org, member.User.Id, first.Claim.DeviceId, true));

            directory.RevokeJoinLink(admin.Org, admin.User.Id, issue.Link.Id);
            Assert.Throws<AccountException>(() => directory.ResolveJoinLink(issue.Token));
            Assert.Equal(2, Assert.Single(directory.JoinLinks(admin.Org, admin.User.Id, 10, 0)).Uses);

            // A deployment administrator who is not a member issues the link on
            // behalf of an active organization administrator, so it can be claimed.
            JoinLinkIssue consoleIssue = directory.CreateJoinLink(admin.Org, "deployment-admin", "console", 1, 3600,
                adminKey: true);
            Assert.Equal(admin.User.Id, consoleIssue.Link.CreatedBy);
            JoinClaim enrolled = directory.ClaimJoinLink(account, consoleIssue.Token, Binding("423456789"), "pc-4",
                true);
            Assert.True(enrolled.AllowControl);
            Assert.True(directory.PolicyFor(enrolled.Claim.DeviceId).AllowControl);
        });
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
        data.RevokedDevices[deviceId] = 11;
        data.RevokedTenants["tenant-id"] = 12;

        using (Store store = open())
        {
            // An empty database loads an empty account, not a missing one.
            AccountData empty = store.LoadAccount();
            Assert.Empty(empty.Users);
            Assert.Empty(empty.Sessions);
            Assert.Empty(empty.Devices);
            Assert.Empty(empty.RevokedDevices);
            Assert.Empty(empty.RevokedTenants);
            store.SaveAccount(data);
        }

        using Store reopened = open();
        AccountData actual = reopened.LoadAccount();
        Assert.Equal(JsonSerializer.Serialize(data), JsonSerializer.Serialize(actual));

        reopened.SaveAccount(AccountData.Create());
        AccountData cleared = reopened.LoadAccount();
        Assert.Empty(cleared.Users);
        Assert.Empty(cleared.Sessions);
        Assert.Empty(cleared.Devices);
        Assert.Empty(cleared.RevokedDevices);
        Assert.Empty(cleared.RevokedTenants);
    }
}
