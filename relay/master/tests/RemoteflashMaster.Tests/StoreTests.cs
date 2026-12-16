using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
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

    private static void WriteResources(Store store) => store.EnterpriseTransaction(db =>
    {
        db.Database.ExecuteSqlRaw("INSERT INTO rf_resource_usage(actor,org,day,seconds_used,relay_bytes,reserved) VALUES ('actor','org',1,5,6000000000,7)");
        return db.Database.ExecuteSqlRaw("INSERT INTO rf_resource_deliveries(device,owner,revision,sent,ack,status) VALUES ('device','actor',8000000000,9,NULL,NULL)");
    });

    private static void CheckResources(Store store) => store.EnterpriseTransaction(db =>
    {
        Assert.Equal(6000000000L, db.Database.SqlQueryRaw<long>("SELECT relay_bytes AS \"Value\" FROM rf_resource_usage WHERE seconds_used=5 AND reserved=7").Single());
        Assert.Equal(8000000000L, db.Database.SqlQueryRaw<long>("SELECT revision AS \"Value\" FROM rf_resource_deliveries WHERE ack IS NULL AND status IS NULL").Single());
        return true;
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResourceTablesSurviveCreationUpgradeAndReopen(bool alreadyPresent) => Databases.Each(open =>
    {
        using (var fresh = open("resources"))
        {
            WriteResources(fresh);
            CheckResources(fresh);
            fresh.EnterpriseTransaction(db =>
            {
                if (!alreadyPresent)
                {
                    db.Database.ExecuteSqlRaw("DROP TABLE rf_resource_usage");
                    db.Database.ExecuteSqlRaw("DROP TABLE rf_resource_deliveries");
                }
                db.Database.ExecuteSqlRaw("DROP TABLE plan_entries");
                return db.Database.ExecuteSqlRaw("UPDATE remoteflash_deployment SET version=1");
            });
        }
        using (var upgraded = open("resources"))
        {
            if (!alreadyPresent) WriteResources(upgraded);
            CheckResources(upgraded);
        }
        using var reopened = open("resources");
        CheckResources(reopened);
    });

    [PostgresFact]
    public void PostgresCreatesOnlyInEmptyDeploymentSchema()
    {
        Postgres.WithSchema(first => Postgres.WithSchema(second =>
        {
            using var existing = Store.OpenPostgres(first.ConnectionString, "first");
            WriteResources(existing);
            using (var independent = Store.OpenPostgres(second.ConnectionString, "second"))
                WriteResources(independent);
            CheckResources(existing);
            Postgres.WithSchema(foreign =>
            {
                using var connection = new NpgsqlConnection(foreign.ConnectionString);
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE unrelated (id integer)";
                command.ExecuteNonQuery();
                Assert.Throws<InvalidOperationException>(() => Store.OpenPostgres(foreign.ConnectionString, "foreign"));
                command.CommandText = "SELECT pg_catalog.to_regclass('rf_resource_usage') IS NULL";
                Assert.True(command.ExecuteScalar() is true);
            });
        }));
    }

    [PostgresFact]
    public void PostgresUsesMarkerSchemaForUpgradePolicyAndLock()
    {
        Postgres.WithSchema(front => Postgres.WithSchema(back =>
        {
            const string deployment = "multi-schema";
            string root = NewDirectory().Root;
            using (var legacy = Store.OpenPostgres(back.ConnectionString, deployment))
                legacy.EnterpriseTransaction(db => db.Database.ExecuteSqlRaw("DROP TABLE auth_entries"));

            var both = new NpgsqlConnectionStringBuilder(back.ConnectionString)
            {
                SearchPath = front.SearchPath + "," + back.SearchPath
            };
            using (var upgraded = Store.OpenPostgres(both.ConnectionString, deployment))
            {
                Assert.Throws<InvalidOperationException>(() => Store.OpenPostgres(back.ConnectionString, deployment));
                var account = new AccountService(root, upgraded);
                account.Auth.Configure(account.Auth.Settings with { UsernamePassword = true, EmailPassword = false });
            }
            using var connection = new NpgsqlConnection(front.ConnectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT pg_catalog.to_regclass('auth_entries') IS NULL";
            Assert.True(command.ExecuteScalar() is true);

            both.Options = "-c default_transaction_read_only=on";
            void CheckPolicy()
            {
                using var reopened = Store.OpenPostgres(both.ConnectionString, deployment);
                var settings = new AccountService(root, reopened).Auth.Settings;
                Assert.True(settings.UsernamePassword);
                Assert.False(settings.EmailPassword);
            }
            CheckPolicy();
            command.CommandText = "CREATE TABLE auth_entries(entry_key text PRIMARY KEY, entry_value text NOT NULL, expires bigint NOT NULL)";
            command.ExecuteNonQuery();
            CheckPolicy();
        }));
    }

    [PostgresFact]
    public void PostgresMultiSchemaLockExcludesLegacyMastersAndRecoversBothKeys()
    {
        Postgres.WithSchema(front => Postgres.WithSchema(back =>
        {
            const string deployment = "legacy-lock";
            using (Store.OpenPostgres(back.ConnectionString, deployment)) { }
            var both = new NpgsqlConnectionStringBuilder(back.ConnectionString)
            {
                SearchPath = front.SearchPath + "," + back.SearchPath,
                Pooling = false
            };
            using var legacy = new NpgsqlConnection(both.ConnectionString);
            using var actual = new NpgsqlConnection(back.ConnectionString);
            legacy.Open();
            actual.Open();
            static bool TryLegacyLock(NpgsqlConnection connection)
            {
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT pg_try_advisory_lock(1380338764, hashtext(current_schema()))";
                return command.ExecuteScalar() is true;
            }
            static void Release(NpgsqlConnection connection)
            {
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT pg_advisory_unlock_all()";
                command.ExecuteNonQuery();
            }

            // Exercise both orders so one failure happens after acquiring the first key.
            foreach (var (holder, free) in new[] { (legacy, actual), (actual, legacy) })
            {
                Assert.True(TryLegacyLock(holder));
                Assert.Throws<InvalidOperationException>(() => Store.OpenPostgres(both.ConnectionString, deployment));
                Assert.True(TryLegacyLock(free));
                Release(free);
                Release(holder);
            }

            both.ApplicationName = "rf-dual-lock-" + Guid.NewGuid().ToString("N");
            using (var store = Store.OpenPostgres(both.ConnectionString, deployment))
            {
                Assert.False(TryLegacyLock(legacy));
                Assert.False(TryLegacyLock(actual));
                using var kill = legacy.CreateCommand();
                kill.CommandText = "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE application_name = @name";
                kill.Parameters.AddWithValue("name", both.ApplicationName);
                Assert.True(kill.ExecuteScalar() is true);
                Assert.NotNull(store.CheckHealth());
                Assert.True(TryLegacyLock(legacy));
                Assert.NotNull(store.CheckHealth());
                Assert.NotNull(store.CheckHealth());
                Assert.True(TryLegacyLock(actual));
                Release(actual);
                Release(legacy);
                Assert.Null(store.CheckHealth());
                Assert.False(TryLegacyLock(legacy));
                Assert.False(TryLegacyLock(actual));
            }
            Assert.True(TryLegacyLock(legacy));
            Assert.True(TryLegacyLock(actual));
            Release(legacy);
            Release(actual);
        }));
    }

    [PostgresFact]
    public void ExistingPostgresSchemaReopensInReadOnlyMode()
    {
        Postgres.WithSchema(options =>
        {
            using (var fresh = Store.OpenPostgres(options.ConnectionString, "read-only")) WriteResources(fresh);
            options.Options = "-c default_transaction_read_only=on";
            using var readOnly = Store.OpenPostgres(options.ConnectionString, "read-only");
            CheckResources(readOnly);
            Assert.Empty(readOnly.LoadAccount().Users);
        });
    }

    [PostgresFact]
    public void PostgresStandbyTakesOverGracefullyAndFencesStaleLease()
    {
        Postgres.WithSchema(options =>
        {
            using var leader = Store.OpenPostgres(options.ConnectionString, "pg-standby");
            leader.SaveBinding("123456789", Binding("1"));
            string oldOwner = leader.LeaderOwner;
            long oldEpoch = leader.LeaderEpoch;
            using var firstCancel = new CancellationTokenSource();
            Task<Store> waiting = Task.Run(() => Store.OpenPostgres(options.ConnectionString, "pg-standby",
                waitForLeadership: true, firstCancel.Token));
            Thread.Sleep(400);
            Assert.False(waiting.IsCompleted);
            leader.Dispose();
            Assert.True(waiting.Wait(TimeSpan.FromSeconds(10)));
            using Store standby = waiting.Result;
            Assert.NotEqual(oldOwner, standby.LeaderOwner);
            Assert.True(standby.LeaderEpoch > oldEpoch);
            Assert.Equal(Binding("1"), standby.LoadBindings()["123456789"]);
            Assert.Throws<LeaderLostException>(() => leader.SaveBinding("123456789", Binding("2")));

            using var secondCancel = new CancellationTokenSource();
            Task<Store> second = Task.Run(() => Store.OpenPostgres(options.ConnectionString, "pg-standby",
                waitForLeadership: true, secondCancel.Token));
            Thread.Sleep(400);
            Assert.False(second.IsCompleted);
            using (var admin = new NpgsqlConnection(options.ConnectionString))
            {
                admin.Open();
                using var command = admin.CreateCommand();
                command.CommandText = "UPDATE rf_leader_lease SET owner='other-owner' WHERE singleton=TRUE";
                Assert.Equal(1, command.ExecuteNonQuery());
            }
            Assert.Throws<LeaderLostException>(() => standby.SaveBinding("123456789", Binding("2")));
            secondCancel.Cancel();
            var cancelled = Record.Exception(() => second.GetAwaiter().GetResult());
            Assert.IsAssignableFrom<OperationCanceledException>(cancelled);
            standby.Dispose();
            using var reopened = Store.OpenPostgres(options.ConnectionString, "pg-standby");
            Assert.Equal(Binding("1"), reopened.LoadBindings()["123456789"]);
        });
    }

    [PostgresFact]
    public void PostgresConnectionTerminationLetsStandbyTakeOverAndFencesOldLeader()
    {
        Postgres.WithSchema(options =>
        {
            options.ApplicationName = "rf-fence-" + Guid.NewGuid().ToString("N")[..12];
            using var leader = Store.OpenPostgres(options.ConnectionString, "pg-fence");
            leader.SaveBinding("123456789", Binding("1"));
            string oldOwner = leader.LeaderOwner;
            long oldEpoch = leader.LeaderEpoch;
            using var cancel = new CancellationTokenSource();
            Task<Store> waiting = Task.Run(() => Store.OpenPostgres(options.ConnectionString, "pg-fence",
                waitForLeadership: true, cancel.Token));
            Thread.Sleep(400);
            Assert.False(waiting.IsCompleted);
            // Kill the old leader's deployment-lock backend without closing the
            // process. The standby can now acquire the advisory lock.
            using (var admin = new NpgsqlConnection(Environment.GetEnvironmentVariable("REMOTEFLASH_TEST_POSTGRES")!))
            {
                admin.Open();
                using var kill = admin.CreateCommand();
                kill.CommandText = "SELECT pg_terminate_backend(pid) FROM pg_stat_activity " +
                                   "WHERE datname=current_database() AND application_name=@name";
                kill.Parameters.AddWithValue("name", options.ApplicationName);
                kill.ExecuteNonQuery();
            }
            Assert.True(waiting.Wait(TimeSpan.FromSeconds(10)));
            using Store standby = waiting.Result;
            Assert.NotEqual(oldOwner, standby.LeaderOwner);
            Assert.True(standby.LeaderEpoch > oldEpoch);
            Assert.Equal(Binding("1"), standby.LoadBindings()["123456789"]);
            // The old process still has its Store, but every write transaction
            // checks the new owner in rf_leader_lease and is fenced out.
            Assert.Throws<LeaderLostException>(() => leader.SaveBinding("123456789", Binding("2")));
            standby.SaveBinding("123456789", Binding("3"));
            Assert.Equal(Binding("3"), standby.LoadBindings()["123456789"]);
        });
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
            var account = new AccountService(root, store) { Iterations = 1000 };
            var created = AdminServer.ProvisionEnterpriseUser(account, "oidc-test",
                "test@example.com", "password123", "member", "", "");
            account.Auth.Configure(account.Auth.Settings with { UsernamePassword = true });
            store.EnterpriseTransaction(db =>
            {
                db.SessionLeases.Add(new SessionLeaseRow { Id = "lease", Org = created.Org, Actor = created.User.Id });
                return true;
            });
            (_, string passwordToken) = account.SignInVerifiedMember(created.User.Id);
            Assert.True(account.UserForToken(passwordToken).Ok);

            string wrongRoot = NewDirectory().Root;
            File.WriteAllBytes(Path.Combine(wrongRoot, AccountService.KeyFilename), new byte[32]);
            Assert.Throws<InvalidOperationException>(() => new AccountService(wrongRoot, store, "https://id.example", "remote"));
            Assert.True(store.EnterpriseTransaction(db => !db.IdentityProviders.Any() && db.Sessions.Any() && !db.SessionLeases.Single().Revoked));
            Assert.True(new AccountService(root, store).UserForToken(passwordToken).Ok);
            string valid = store.EnterpriseTransaction(db => db.AuthEntries.Find(AuthSettingsCipher.RowKey)!.Value);
            store.EnterpriseTransaction(db => db.AuthEntries.Find(AuthSettingsCipher.RowKey)!.Value = "invalid");
            Assert.Throws<InvalidOperationException>(() => new AccountService(root, store, "https://id.example", "remote"));
            Assert.True(store.EnterpriseTransaction(db => !db.IdentityProviders.Any() && db.Sessions.Any() && !db.SessionLeases.Single().Revoked));
            store.EnterpriseTransaction(db => db.AuthEntries.Find(AuthSettingsCipher.RowKey)!.Value = valid);
            var reloaded = new AccountService(root, store, "https://id.example", "remote");
            Assert.Equal("oidc", reloaded.Auth.Settings.Mode);
            Assert.True(store.EnterpriseTransaction(db => db.SessionLeases.Single().Revoked));
            Assert.False(reloaded.UserForToken(passwordToken).Ok);

            // A session issued afterwards survives.
            (_, string oidcToken) = reloaded.SignInVerifiedMember(created.User.Id);
            Assert.True(new AccountService(root, store, "https://id.example", "remote").UserForToken(oidcToken).Ok);

            // The identity provider is pinned.
            Assert.Throws<InvalidOperationException>(() => new AccountService(root, store));
            Assert.Throws<InvalidOperationException>(() =>
                new AccountService(root, store, "https://other.example", "remote"));
        });
    }

    [Fact]
    public void LegacyAccountKeyLossMismatchAndUnwritablePublicKeyPreventBinding() => Databases.Each(open =>
    {
        string root = NewDirectory().Root;
        string keyPath = Path.Combine(root, AccountService.KeyFilename), publicPath = Path.Combine(root, AccountService.PublicFilename);
        using var store = open("legacy-keys");
        var original = new AccountService(root, store) { Iterations = 1000 };
        var admin = AdminServer.ProvisionEnterpriseUser(original, "legacy-keys", "a@example.org", "password", "admin", "", "");
        string token = original.SignInVerifiedMember(admin.User.Id).Token;
        Assert.True(store.EnterpriseTransaction(db => !db.AuthEntries.Any()));
        string empty = NewDirectory().Root;
        Assert.Throws<InvalidOperationException>(() => new AccountService(empty, store, "https://id.example", "client"));
        Assert.False(File.Exists(Path.Combine(empty, AccountService.KeyFilename)));
        byte[] seed = File.ReadAllBytes(keyPath), publicKey = File.ReadAllBytes(publicPath);
        File.WriteAllBytes(keyPath, new byte[32]);
        Assert.Throws<InvalidOperationException>(() => new AccountService(root, store, "https://id.example", "client"));
        Assert.Equal(publicKey, File.ReadAllBytes(publicPath));
        File.WriteAllBytes(keyPath, seed);
        File.Delete(publicPath);
        Directory.CreateDirectory(publicPath);
        var failure = Record.Exception(() => new AccountService(root, store, "https://id.example", "client"));
        Assert.True(failure is IOException or UnauthorizedAccessException);
        Assert.True(store.EnterpriseTransaction(db => !db.IdentityProviders.Any() && !db.AuthEntries.Any() && db.Sessions.Any()));
        Directory.Delete(publicPath);
        Assert.True(new AccountService(root, store).UserForToken(token).Ok);
        Assert.Equal(publicKey, File.ReadAllBytes(publicPath));
    });

    [Fact]
    public void ExistingDeviceAlsoRequiresOriginalAccountKey() => Databases.Each(open =>
    {
        using var store = open("legacy-device");
        var data = AccountData.Create();
        data.Devices["123456789"] = new AccountDevice { DeviceId = "123456789", HostKey = TestKeys.HostKey(), UserId = "missing" };
        store.SaveAccount(data);
        string root = NewDirectory().Root;
        Assert.Throws<InvalidOperationException>(() => new AccountService(root, store));
        Assert.False(File.Exists(Path.Combine(root, AccountService.KeyFilename)));
    });

    [Fact]
    public void VersionOneDatabaseWithoutAuthEntriesUpgradesWithoutLosingMembers() => Databases.Each(open =>
    {
        string root = NewDirectory().Root;
        string id, token;
        using (var store = open("v1-upgrade"))
        {
            var legacy = new AccountService(root, store) { Iterations = 1000 };
            id = AdminServer.ProvisionEnterpriseUser(legacy, "v1-upgrade", "legacy@example.org", "password", "member", "", "").User.Id;
            token = legacy.SignInVerifiedMember(id).Token;
            store.EnterpriseTransaction(db => db.Database.ExecuteSqlRaw("DROP TABLE auth_entries"));
        }
        using var upgraded = open("v1-upgrade");
        var account = new AccountService(root, upgraded);
        Assert.True(account.UserForToken(token).Ok);
        Assert.Equal(id, account.VerifyCredentials("legacy@example.org", "password").Id);
        Assert.Equal("admin", Assert.Single(account.AdminSnapshot().Users).Role);
        account.Auth.SetAliases(id, "legacy", "", null);
        Assert.Equal("legacy", Assert.Single(account.AdminSnapshot().Users).Username);
    });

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
