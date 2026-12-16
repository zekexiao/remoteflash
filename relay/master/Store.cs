// Master persistence on EF Core. Every table of the deployment lives in one
// relational database, PostgreSQL or SQLite, and the relay data plane reads
// the in-memory account snapshot and revocation cutoffs that AccountService
// keeps.
//
// The master is a single writer: Store serializes every operation on one lock
// and runs each one in its own DbContext and transaction, so a mutation is
// all-or-nothing without teaching each operation its own SQL. The account
// tables are small (a self-hosted relay has hundreds, not millions, of rows),
// so AccountService keeps its in-memory maps as the working set and
// SaveAccount rewrites the tables in one transaction.
//
// Two things are not LINQ and stay raw: the PostgreSQL advisory lock that
// keeps a second master out of one database, and the health probe on the
// connection that holds it. SQLite uses an exclusively opened lock file for
// the same job.

using System.Data;
using System.Data.Common;
using System.Net.Sockets;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Remoteflash.Master;

public sealed class Store : IDisposable
{
    /// <summary>
    /// Version 4 persists administrator metrics, account-wide file batches,
    /// the billing meter/statements and the leader lease fence.
    /// </summary>
    public const int SchemaVersion = 4;

    private readonly object _gate = new();
    private Action<MasterDbContext>? _planAudit;

    internal T WithPlanAudit<T>(AccountService account, Action<MasterDbContext> audit, Func<T> apply)
    {
        lock (account.ResourceGate)
        lock (_gate)
        {
            if (_planAudit != null) throw new InvalidOperationException("Nested plan audit");
            _planAudit = audit;
            try { return apply(); }
            finally { _planAudit = null; }
        }
    }
    private readonly DbContextOptions<MasterDbContext> _options;
    private readonly IDeploymentLock _deploymentLock;
    private readonly string _label;
    private readonly string _leaderOwner = Guid.NewGuid().ToString("N");
    private bool _readOnly;
    private bool _disposed;
    private long _leaderEpoch;

    private Store(DbContextOptions<MasterDbContext> options, IDeploymentLock deploymentLock, string label)
    {
        _options = options;
        _deploymentLock = deploymentLock;
        _label = label;
    }

    public string LeaderOwner => _leaderOwner;
    public long LeaderEpoch => _leaderEpoch;
    public bool IsReadOnly => _readOnly;

    /// <summary>What the master logs as the database it runs on.</summary>
    public string Path => _label;

    public static Store OpenPostgres(string connectionString, string deploymentId,
        bool waitForLeadership = false, CancellationToken cancellationToken = default)
    {
        // One connection per operation, no pool: the master is a low rate
        // single writer, and a pooled connection that a server restart killed
        // would turn into a failed request instead of a fresh connection.
        var builder = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Pooling = false,
            IncludeErrorDetail = false,
        };
        // Resolve the same unqualified marker that EF reads. Pin every subsequent
        // connection (including the advisory lock) to that schema alone, so an
        // earlier search_path entry cannot shadow individual deployment tables.
        string? schema = null;
        int[] lockKeys = [];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var connection = new NpgsqlConnection(builder.ConnectionString);
                connection.Open();
                using var resolve = connection.CreateCommand();
                resolve.CommandText = """
                    SELECT deployment_schema, pg_catalog.hashtext(deployment_schema), pg_catalog.hashtext(current_schema())
                    FROM (SELECT COALESCE((SELECT n.nspname FROM pg_catalog.pg_class AS c
                        JOIN pg_catalog.pg_namespace AS n ON n.oid = c.relnamespace
                        WHERE c.oid = pg_catalog.to_regclass('remoteflash_deployment')), current_schema()) AS deployment_schema) AS resolved
                    """;
                using var reader = resolve.ExecuteReader();
                if (!reader.Read() || reader.IsDBNull(0) || reader.IsDBNull(2))
                    throw new InvalidOperationException("No usable PostgreSQL schema");
                schema = reader.GetString(0);
                // Older masters locked the first schema on the original search path.
                // Order and deduplicate actual advisory keys, including hash collisions.
                lockKeys = new[] { reader.GetInt32(1), reader.GetInt32(2) }.Distinct().Order().ToArray();
                break;
            }
            catch (Exception error) when (waitForLeadership && error is NpgsqlException or TimeoutException or IOException or SocketException)
            {
                Log.Warn("standby database unavailable, retrying", ("error", error.Message));
                Thread.Sleep(500);
            }
        }
        using var identifiers = new NpgsqlCommandBuilder();
        builder.SearchPath = identifiers.QuoteIdentifier(schema!);
        var options = new DbContextOptionsBuilder<MasterDbContext>().UseNpgsql(builder.ConnectionString).Options;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PostgresDeploymentLock? deploymentLock = null;
            try
            {
                deploymentLock = new PostgresDeploymentLock(builder.ConnectionString, schema!, lockKeys);
                return Open(options, deploymentLock, "PostgreSQL", deploymentId);
            }
            catch (InvalidOperationException error) when (waitForLeadership &&
                error.Message.StartsWith("another master holds the PostgreSQL deployment lock", StringComparison.Ordinal))
            {
                deploymentLock?.Dispose();
                Log.Info("standby waiting for the PostgreSQL deployment lock", ("deployment", deploymentId));
                cancellationToken.WaitHandle.WaitOne(250);
            }
            catch
            {
                deploymentLock?.Dispose();
                throw;
            }
        }
    }

    public static Store OpenSqlite(string path, string deploymentId,
        bool waitForLeadership = false, CancellationToken cancellationToken = default)
    {
        string full = System.IO.Path.GetFullPath(path);
        string? directory = System.IO.Path.GetDirectoryName(full);
        if (directory is { Length: > 0 })
        {
            System.IO.Directory.CreateDirectory(directory);
        }
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = full,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            // The model carries the same foreign keys PostgreSQL enforces, so
            // a mistake that would be refused there is refused here as well.
            ForeignKeys = true,
        };
        var options = new DbContextOptionsBuilder<MasterDbContext>().UseSqlite(builder.ConnectionString).Options;
        bool logged = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SqliteDeploymentLock? deploymentLock = null;
            try
            {
                deploymentLock = new SqliteDeploymentLock(full);
                return Open(options, deploymentLock, "SQLite", deploymentId);
            }
            catch (InvalidOperationException error) when (waitForLeadership &&
                error.Message.StartsWith("another master holds the SQLite deployment lock", StringComparison.Ordinal))
            {
                deploymentLock?.Dispose();
                if (!logged)
                {
                    logged = true;
                    Log.Info("standby waiting for the SQLite deployment lock", ("deployment", deploymentId));
                }
                cancellationToken.WaitHandle.WaitOne(250);
            }
            catch
            {
                deploymentLock?.Dispose();
                throw;
            }
        }
    }

    /// <summary>
    /// Takes the deployment lock, creates the schema in an empty database and
    /// pins it to one deployment id. A database that already holds tables
    /// this master did not create is refused: the model changed with the move
    /// to EF Core and nothing migrates the old hand written schema.
    /// </summary>
    private static Store Open(DbContextOptions<MasterDbContext> options, IDeploymentLock deploymentLock, string label,
        string deploymentId)
    {
        try
        {
            using var context = new MasterDbContext(options);
            if (!EnsureDeploymentCreated(context))
            {
                DeploymentRow? marker;
                try
                {
                    marker = context.Deployments.AsNoTracking().SingleOrDefault();
                }
                catch (DbException)
                {
                    throw new InvalidOperationException(
                        "the database holds a schema this master did not create; start with an empty database");
                }
                if (marker is null)
                {
                    throw new InvalidOperationException(
                        "the database holds a schema this master did not create; start with an empty database");
                }
                if (marker.Deployment != deploymentId)
                {
                    throw new InvalidOperationException($"{label} database belongs to a different deployment");
                }
                if (marker.SchemaVersion is < 1 or > SchemaVersion)
                    throw new InvalidOperationException($"unsupported {label} schema version {marker.SchemaVersion}");
                // Early v2 deployments may already have one or both resource tables.
                // Never issue CREATE (even IF NOT EXISTS) on a complete read-only schema.
                var tables = context.Database.SqlQueryRaw<string>(context.Database.IsSqlite()
                    ? "SELECT name AS \"Value\" FROM main.sqlite_schema WHERE type='table'"
                    : "SELECT tablename::text AS \"Value\" FROM pg_catalog.pg_tables WHERE schemaname=current_schema()")
                    .ToHashSet(StringComparer.Ordinal);
                if (marker.SchemaVersion < SchemaVersion || !tables.Contains("rf_resource_usage") ||
                    !tables.Contains("rf_resource_deliveries") || !tables.Contains("rf_leader_lease") ||
                    !tables.Contains("rf_login_metrics") || !tables.Contains("rf_file_batches") ||
                    !tables.Contains("rf_billing_meter") || !tables.Contains("rf_billing_subscription_days") ||
                    !tables.Contains("rf_billing_statements") || !tables.Contains("rf_billing_config"))
                {
                    using var upgrade = context.Database.BeginTransaction();
                    if (!tables.Contains("rf_resource_usage"))
                        context.Database.ExecuteSqlRaw("""
                            CREATE TABLE rf_resource_usage (
                                actor TEXT NOT NULL, org TEXT NOT NULL, day BIGINT NOT NULL,
                                seconds_used BIGINT NOT NULL, relay_bytes BIGINT NOT NULL, reserved BIGINT NOT NULL,
                                file_bytes BIGINT NOT NULL DEFAULT 0, file_reserved BIGINT NOT NULL DEFAULT 0,
                                PRIMARY KEY(actor, org, day))
                            """);
                    else
                    {
                        var usageColumns = Columns(context, "rf_resource_usage");
                        if (!usageColumns.Contains("file_bytes"))
                            context.Database.ExecuteSqlRaw("ALTER TABLE rf_resource_usage ADD COLUMN file_bytes BIGINT NOT NULL DEFAULT 0");
                        if (!usageColumns.Contains("file_reserved"))
                            context.Database.ExecuteSqlRaw("ALTER TABLE rf_resource_usage ADD COLUMN file_reserved BIGINT NOT NULL DEFAULT 0");
                    }
                    if (!tables.Contains("rf_resource_deliveries"))
                        context.Database.ExecuteSqlRaw("""
                            CREATE TABLE rf_resource_deliveries (
                                device TEXT NOT NULL PRIMARY KEY, owner TEXT NOT NULL, revision BIGINT NOT NULL,
                                sent BIGINT NOT NULL, ack BIGINT NULL, status INTEGER NULL)
                            """);
                    if (marker.SchemaVersion < SchemaVersion)
                    {
                        if (!tables.Contains("plan_entries"))
                            context.Database.ExecuteSqlRaw("CREATE TABLE plan_entries (entry_key text PRIMARY KEY, entry_value text NOT NULL)");
                        var columns = context.Database.SqlQueryRaw<string>(context.Database.IsSqlite()
                            ? "SELECT name AS \"Value\" FROM pragma_table_info('enterprise_session_leases')"
                            : "SELECT column_name::text AS \"Value\" FROM information_schema.columns WHERE table_schema=current_schema() AND table_name='enterprise_session_leases'")
                            .ToHashSet(StringComparer.Ordinal);
                        if (!columns.Contains("billed_until"))
                        {
                            context.Database.ExecuteSqlRaw("ALTER TABLE enterprise_session_leases ADD COLUMN billed_until BIGINT NOT NULL DEFAULT 0");
                            context.Database.ExecuteSqlRaw("UPDATE enterprise_session_leases SET billed_until=expires");
                        }
                        // Pre-upgrade tickets have no activation record. Conservatively
                        // reserve their slots until confirmation or the signed deadline.
                        if (!columns.Contains("host_active"))
                        {
                            context.Database.ExecuteSqlRaw("ALTER TABLE enterprise_session_leases ADD COLUMN host_active BOOLEAN NOT NULL DEFAULT FALSE");
                            context.Database.ExecuteSqlRaw("UPDATE enterprise_session_leases SET host_active=TRUE");
                        }
                        if (!columns.Contains("host_ended"))
                            context.Database.ExecuteSqlRaw("ALTER TABLE enterprise_session_leases ADD COLUMN host_ended BOOLEAN NOT NULL DEFAULT FALSE");
                    }
                    CreateV4Tables(context, tables);
                    if (marker.SchemaVersion < SchemaVersion)
                        context.Deployments.ExecuteUpdate(set => set.SetProperty(row => row.SchemaVersion, SchemaVersion));
                    upgrade.Commit();
                }
            }
            else
            {
                context.Deployments.Add(new DeploymentRow
                {
                    Singleton = true,
                    Deployment = deploymentId,
                    SchemaVersion = SchemaVersion,
                });
                context.SaveChanges();
            }
            // EnsureCreated skips existing v1 deployments. Keep aliases separate from
            // account_users, which SaveAccount rewrites in its entirety.
            // PostgreSQL checks CREATE privileges even for CREATE TABLE IF NOT EXISTS.
            // Only the first upgrade needs DDL, under the deployment lock held here.
            string probe = context.Database.IsSqlite()
                ? "SELECT 1 AS \"Value\" FROM main.sqlite_schema WHERE type='table' AND name='auth_entries'"
                : "SELECT 1 AS \"Value\" FROM pg_catalog.pg_tables WHERE schemaname=current_schema() AND tablename='auth_entries'";
            if (!context.Database.SqlQueryRaw<int>(probe).Any())
                context.Database.ExecuteSqlRaw("""
                    CREATE TABLE auth_entries (
                        entry_key text PRIMARY KEY, entry_value text NOT NULL, expires bigint NOT NULL)
                    """);
            var store = new Store(options, deploymentLock, label);
            store._readOnly = context.Database.IsNpgsql() && context.Database
                .SqlQueryRaw<string>("SELECT current_setting('transaction_read_only') AS \"Value\"").Single() == "on";
            if (!store._readOnly)
            {
                using var leaseTransaction = context.Database.BeginTransaction();
                LeaderLeaseRow? lease = context.LeaderLeases.SingleOrDefault();
                if (lease is null)
                {
                    lease = new LeaderLeaseRow { Singleton = true, Owner = store._leaderOwner, Epoch = 1 };
                    context.LeaderLeases.Add(lease);
                }
                else
                {
                    lease.Owner = store._leaderOwner;
                    lease.Epoch++;
                }
                context.SaveChanges();
                leaseTransaction.Commit();
                store._leaderEpoch = lease.Epoch;
            }
            return store;
        }
        catch
        {
            deploymentLock.Dispose();
            throw;
        }
    }

    private static HashSet<string> Columns(MasterDbContext context, string table) =>
        context.Database.SqlQueryRaw<string>(context.Database.IsSqlite()
            ? $"SELECT name AS \"Value\" FROM pragma_table_info('{table}')"
            : $"SELECT column_name::text AS \"Value\" FROM information_schema.columns WHERE table_schema=current_schema() AND table_name='{table}'")
            .ToHashSet(StringComparer.Ordinal);

    private static void CreateV4Tables(MasterDbContext context, HashSet<string> tables)
    {
        if (!tables.Contains("rf_leader_lease"))
            context.Database.ExecuteSqlRaw("""
                CREATE TABLE rf_leader_lease (
                    singleton BOOLEAN NOT NULL PRIMARY KEY CHECK(singleton),
                    owner TEXT NOT NULL, epoch BIGINT NOT NULL)
                """);
        if (!tables.Contains("rf_login_metrics"))
            context.Database.ExecuteSqlRaw("""
                CREATE TABLE rf_login_metrics (
                    day BIGINT NOT NULL PRIMARY KEY,
                    failures BIGINT NOT NULL, blocks BIGINT NOT NULL)
                """);
        if (!tables.Contains("rf_file_batches"))
        {
            context.Database.ExecuteSqlRaw("""
                CREATE TABLE rf_file_batches (
                    id TEXT NOT NULL PRIMARY KEY, device TEXT NOT NULL, owner TEXT NOT NULL, org TEXT NOT NULL,
                    direction INTEGER NOT NULL, state INTEGER NOT NULL, declared BIGINT NOT NULL,
                    bytes BIGINT NOT NULL, opened BIGINT NOT NULL, updated BIGINT NOT NULL, closed BIGINT NULL)
                """);
            context.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS rf_file_batches_device ON rf_file_batches(device, state)");
        }
        if (!tables.Contains("rf_billing_meter"))
            context.Database.ExecuteSqlRaw("""
                CREATE TABLE rf_billing_meter (
                    actor TEXT NOT NULL, org TEXT NOT NULL, day BIGINT NOT NULL, plan_id TEXT NOT NULL,
                    seconds BIGINT NOT NULL, relay_bytes BIGINT NOT NULL, file_bytes BIGINT NOT NULL,
                    PRIMARY KEY(actor, org, day, plan_id))
                """);
        if (!tables.Contains("rf_billing_subscription_days"))
            context.Database.ExecuteSqlRaw("""
                CREATE TABLE rf_billing_subscription_days (
                    user_id TEXT NOT NULL, day BIGINT NOT NULL, plan_id TEXT NOT NULL,
                    PRIMARY KEY(user_id, day))
                """);
        if (!tables.Contains("rf_billing_statements"))
        {
            context.Database.ExecuteSqlRaw("""
                CREATE TABLE rf_billing_statements (
                    id TEXT NOT NULL PRIMARY KEY, user_id TEXT NOT NULL, org TEXT NOT NULL,
                    period_start BIGINT NOT NULL, period_end BIGINT NOT NULL, currency TEXT NOT NULL,
                    amount_micros BIGINT NOT NULL, status TEXT NOT NULL, external_ref TEXT NULL,
                    settled_at BIGINT NULL, created_at BIGINT NOT NULL, lines_json TEXT NOT NULL)
                """);
            context.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IF NOT EXISTS rf_billing_statements_period ON rf_billing_statements(user_id, period_start, period_end)");
            context.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IF NOT EXISTS rf_billing_statements_external ON rf_billing_statements(currency, external_ref)");
        }
        if (!tables.Contains("rf_billing_config"))
            context.Database.ExecuteSqlRaw("""
                CREATE TABLE rf_billing_config (
                    singleton BOOLEAN NOT NULL PRIMARY KEY CHECK(singleton),
                    json TEXT NOT NULL)
                """);
    }

    private static bool EnsureDeploymentCreated(MasterDbContext context)
    {
        if (!context.Database.IsNpgsql()) return context.Database.EnsureCreated();
        // Npgsql EnsureCreated/HasTables checks the entire database, including
        // other deployments' schemas. Our deployment lock and search_path are
        // schema-scoped, so inspect only the pinned schema before creating.
        // Any existing relation still requires a valid deployment marker.
        bool occupied = context.Database.SqlQueryRaw<int>("""
            SELECT 1 AS "Value" FROM pg_catalog.pg_class AS c
            JOIN pg_catalog.pg_namespace AS n ON n.oid=c.relnamespace
            WHERE n.nspname=current_schema() AND c.relkind IN ('r','p','v','m','f','S')
            LIMIT 1
            """).Any();
        if (occupied) return false;
        context.GetService<IRelationalDatabaseCreator>().CreateTables();
        return true;
    }

    /// <summary>
    /// Runs one operation in its own transaction. The operation flushes what
    /// it needs with SaveChanges; whatever it left pending is flushed here
    /// before the commit.
    /// </summary>
    internal T EnterpriseTransaction<T>(Func<MasterDbContext, T> operation)
        => Transaction(operation, planCommit: false);

    // Only PlanService.Commit may consume the audit callback. Validation and
    // snapshot reads can open ordinary transactions before that commit.
    internal T PlanCommitTransaction<T>(Func<MasterDbContext, T> operation)
        => Transaction(operation, planCommit: true);

    private T Transaction<T>(Func<MasterDbContext, T> operation, bool planCommit)
    {
        lock (_gate)
        {
            if (_disposed) throw new LeaderLostException("The master no longer holds leadership");
            using var context = new MasterDbContext(_options);
            using var transaction = context.Database.BeginTransaction();
            RequireLeader(context);
            T result = operation(context);
            context.SaveChanges();
            if (planCommit && _planAudit != null)
            {
                var audit = _planAudit;
                _planAudit = null;
                audit(context);
                context.SaveChanges();
            }
            transaction.Commit();
            return result;
        }
    }

    /// <summary>
    /// Fences every write transaction against a previous leader. The lease row
    /// is locked in the transaction; a new leader replaces its owner only
    /// after acquiring the deployment lock, so an old process whose lock
    /// connection died can no longer commit writes.
    /// </summary>
    private void RequireLeader(MasterDbContext context)
    {
        if (_readOnly) return;
        string? owner = context.Database.IsNpgsql()
            ? context.Database.SqlQueryRaw<string>("SELECT owner AS \"Value\" FROM rf_leader_lease WHERE singleton=TRUE FOR UPDATE").SingleOrDefault()
            : context.Database.SqlQueryRaw<string>("SELECT owner AS \"Value\" FROM rf_leader_lease WHERE singleton=1").SingleOrDefault();
        if (owner != _leaderOwner)
            throw new LeaderLostException("The master no longer holds leadership");
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _deploymentLock.Dispose();
        }
    }

    // ---------------------------------------------------------------- bindings

    public Dictionary<string, byte[]> LoadBindings()
    {
        lock (_gate)
        {
            using var context = new MasterDbContext(_options);
            var output = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (HostBindingRow row in context.HostBindings.AsNoTracking())
            {
                if (row.HostKey.Length != Wire.IdentityKeySize || !Protocol.ValidId(row.Id))
                {
                    continue;
                }
                output[row.Id] = row.HostKey;
            }
            return output;
        }
    }

    public void SaveBinding(string id, ReadOnlySpan<byte> key)
    {
        byte[] value = key.ToArray();
        Transaction(db =>
        {
            HostBindingRow? row = db.HostBindings.SingleOrDefault(binding => binding.Id == id);
            if (row is null)
            {
                db.HostBindings.Add(new HostBindingRow { Id = id, HostKey = value });
            }
            else
            {
                row.HostKey = value;
            }
            return true;
        }, planCommit: false);
    }

    public void DeleteBinding(string id)
    {
        Transaction(db =>
        {
            HostBindingRow? row = db.HostBindings.SingleOrDefault(binding => binding.Id == id);
            if (row is null)
            {
                return false;
            }
            db.HostBindings.Remove(row);
            return true;
        }, planCommit: false);
    }

    // -------------------------------------------------------- forwarder drains

    public HashSet<string> LoadForwarderDrains()
    {
        lock (_gate)
        {
            using var context = new MasterDbContext(_options);
            return context.ForwarderDrains.AsNoTracking()
                .Select(row => row.Endpoint)
                .ToHashSet(StringComparer.Ordinal);
        }
    }

    public void SetForwarderDrain(string endpoint, bool draining) => Transaction(db =>
    {
        ForwarderDrainRow? row = db.ForwarderDrains.SingleOrDefault(entry => entry.Endpoint == endpoint);
        if (draining)
        {
            if (row is null)
            {
                db.ForwarderDrains.Add(new ForwarderDrainRow { Endpoint = endpoint });
            }
        }
        else if (row is not null)
        {
            db.ForwarderDrains.Remove(row);
        }
        else
        {
            return false;
        }
        return true;
    }, planCommit: false);

    // ------------------------------------------------------------------ health

    /// <summary>
    /// Runs a trivial query and returns null when the database answers, else
    /// the reason. A lock connection that broke (server restart, network drop)
    /// is reopened and re-takes the deployment lock, so the master recovers by
    /// itself once the database is back.
    /// </summary>
    public string? CheckHealth()
    {
        if (!Monitor.TryEnter(_gate, TimeSpan.FromSeconds(5)))
        {
            return "database is busy";
        }
        try
        {
            if (_disposed)
            {
                return "master is disposed";
            }
            string? error = _deploymentLock.Check();
            if (error is not null)
            {
                return error;
            }
            using var context = new MasterDbContext(_options);
            context.Deployments.AsNoTracking().Any();
            return null;
        }
        catch (Exception error) when (error is DbException or InvalidOperationException or TimeoutException
                                          or IOException or SocketException)
        {
            return error.Message;
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    // ---------------------------------------------------------------- accounts

    /// <summary>Loads the stored account tables.</summary>
    public AccountData LoadAccount()
    {
        lock (_gate)
        {
            using var context = new MasterDbContext(_options);
            AccountData data = AccountData.Create();
            foreach (UserRow row in context.Users.AsNoTracking())
            {
                data.Users[row.Id] = new AccountUser
                {
                    Id = row.Id,
                    Email = row.Email,
                    PasswordSalt = row.PasswordSalt,
                    PasswordHash = row.PasswordHash,
                    PasswordIterations = row.PasswordIterations,
                    TenantId = row.TenantId,
                    Plan = row.Plan,
                    CreatedAt = row.CreatedAt,
                    Status = row.Status,
                };
            }
            foreach (SessionRow row in context.Sessions.AsNoTracking())
            {
                data.Sessions[row.TokenHash] = new AccountSession
                {
                    UserId = row.UserId,
                    CreatedAt = row.CreatedAt,
                    ExpiresAt = row.ExpiresAt,
                };
            }
            foreach (DeviceRow row in context.Devices.AsNoTracking())
            {
                data.Devices[row.DeviceId] = new AccountDevice
                {
                    DeviceId = row.DeviceId,
                    HostKey = row.HostKey,
                    UserId = row.UserId,
                    Name = row.Name,
                    RefreshHash = row.RefreshHash,
                    CreatedAt = row.CreatedAt,
                    LastSeen = row.LastSeen,
                };
            }
            foreach (RevocationRow row in context.Revocations.AsNoTracking())
            {
                switch (row.Kind)
                {
                    case "device":
                        data.RevokedDevices[row.Key] = row.Cutoff;
                        break;
                    case "tenant":
                        data.RevokedTenants[row.Key] = row.Cutoff;
                        break;
                }
            }
            return data;
        }
    }

    /// <summary>
    /// Rewrites the four account tables from the in-memory snapshot, so every
    /// account mutation is all-or-nothing.
    /// </summary>
    public void SaveAccount(AccountData data) => Transaction(context =>
    {
        context.Sessions.ExecuteDelete();
        context.Devices.ExecuteDelete();
        context.Revocations.ExecuteDelete();
        context.Users.ExecuteDelete();

        context.Users.AddRange(data.Users.Values.Select(user => new UserRow
        {
            Id = user.Id,
            Email = user.Email,
            PasswordSalt = user.PasswordSalt,
            PasswordHash = user.PasswordHash,
            PasswordIterations = user.PasswordIterations,
            TenantId = user.TenantId,
            Plan = user.Plan,
            CreatedAt = user.CreatedAt,
            Status = user.Status,
        }));
        context.Sessions.AddRange(data.Sessions.Select(entry => new SessionRow
        {
            TokenHash = entry.Key,
            UserId = entry.Value.UserId,
            CreatedAt = entry.Value.CreatedAt,
            ExpiresAt = entry.Value.ExpiresAt,
        }));
        context.Devices.AddRange(data.Devices.Values.Select(device => new DeviceRow
        {
            DeviceId = device.DeviceId,
            HostKey = device.HostKey,
            UserId = device.UserId,
            Name = device.Name,
            RefreshHash = device.RefreshHash,
            CreatedAt = device.CreatedAt,
            LastSeen = device.LastSeen,
        }));
        context.Revocations.AddRange(RevocationRows("device", data.RevokedDevices)
            .Concat(RevocationRows("tenant", data.RevokedTenants)));
        return true;
    }, planCommit: false);

    internal void DeleteAccountDevice(string id, long cutoff) => EnterpriseTransaction(db =>
    {
        var openBatches = db.FileBatches.Where(b => b.Device == id && b.State < ResourceService.FileBatchCompleted).ToList();
        foreach (var batch in openBatches)
        {
            long release = batch.Declared - batch.Bytes;
            if (release > 0)
                db.Database.ExecuteSql($"UPDATE rf_resource_usage SET file_reserved = CASE WHEN file_reserved >= {release} THEN file_reserved - {release} ELSE 0 END WHERE actor={batch.Owner} AND org={batch.Org} AND day={batch.Opened / 86400}");
        }
        db.FileBatches.Where(b => b.Device == id).ExecuteDelete();
        db.Devices.Where(d => d.DeviceId == id).ExecuteDelete();
        db.DeviceAccess.Where(d => d.Device == id).ExecuteDelete();
        db.DeviceControls.Where(d => d.Device == id).ExecuteDelete();
        db.SessionLeases.Where(l => l.Device == id).ExecuteDelete();
        var revocation = db.Revocations.Find("device", id);
        if (revocation == null) db.Revocations.Add(new RevocationRow { Kind = "device", Key = id, Cutoff = cutoff });
        else revocation.Cutoff = cutoff;
        string rule = $"rule:device:{id}:override", bonus = $"rule:device:{id}:bonus";
        db.PlanEntries.Where(e => e.Key == rule || e.Key == bonus || e.Key == rule + ":pending" || e.Key == bonus + ":pending").ExecuteDelete();
        return db.Database.ExecuteSql($"DELETE FROM rf_resource_deliveries WHERE device={id}");
    });

    private static IEnumerable<RevocationRow> RevocationRows(string kind, Dictionary<string, long> entries) =>
        entries.Select(entry => new RevocationRow { Kind = kind, Key = entry.Key, Cutoff = entry.Value });

    /// <summary>
    /// Adds one account inside a running enterprise transaction, so a new user
    /// and its organization membership commit together.
    /// </summary>
    internal static void InsertAccountUser(MasterDbContext context, AccountUser user)
    {
        context.Users.Add(new UserRow
        {
            Id = user.Id,
            Email = user.Email,
            PasswordSalt = user.PasswordSalt,
            PasswordHash = user.PasswordHash,
            PasswordIterations = user.PasswordIterations,
            TenantId = user.TenantId,
            Plan = user.Plan,
            CreatedAt = user.CreatedAt,
            Status = user.Status,
        });
        context.SaveChanges();
    }

    // ------------------------------------------------------------------- audit

    public void AddAudit(AuditEvent entry) => Transaction(context =>
    {
        var row = new AuditEventRow
        {
            Time = entry.Time,
            Kind = entry.Kind,
            Actor = entry.Actor,
            Detail = entry.Detail,
            Remote = entry.Remote,
        };
        context.AuditEvents.Add(row);
        long day = entry.Time <= 0 ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 86400 : entry.Time / 86400;
        if (entry.Kind == "login_fail")
            context.Database.ExecuteSqlRaw(
                "INSERT INTO rf_login_metrics(day,failures,blocks) VALUES ({0},1,0) ON CONFLICT(day) DO UPDATE SET failures=rf_login_metrics.failures+1",
                day);
        else if (entry.Kind == "login_blocked")
            context.Database.ExecuteSqlRaw(
                "INSERT INTO rf_login_metrics(day,failures,blocks) VALUES ({0},0,1) ON CONFLICT(day) DO UPDATE SET blocks=rf_login_metrics.blocks+1",
                day);
        context.SaveChanges();
        entry.Id = row.Id;
        return true;
    }, planCommit: false);

    public int AuditCount()
    {
        lock (_gate)
        {
            using var context = new MasterDbContext(_options);
            return context.AuditEvents.Count();
        }
    }

    /// <summary>Keeps the newest <paramref name="keep"/> events.</summary>
    public void PruneAudit(int keep) => Transaction(context =>
    {
        long? cutoff = context.AuditEvents.AsNoTracking()
            .OrderByDescending(row => row.Id)
            .Skip(keep)
            .Select(row => (long?)row.Id)
            .FirstOrDefault();
        if (cutoff is null)
        {
            return false;
        }
        context.AuditEvents.Where(row => row.Id <= cutoff).ExecuteDelete();
        return true;
    }, planCommit: false);

    public List<AuditEvent> RecentAuditAfter(long afterId, int limit)
    {
        limit = Math.Clamp(limit, 1, 1000);
        lock (_gate)
        {
            using var context = new MasterDbContext(_options);
            return context.AuditEvents.AsNoTracking()
                .Where(row => row.Id > afterId)
                .OrderBy(row => row.Id)
                .Take(limit)
                .ToList()
                .Select(row => new AuditEvent
                {
                    Id = row.Id,
                    Time = row.Time,
                    Kind = row.Kind,
                    Actor = row.Actor,
                    Detail = row.Detail,
                    Remote = row.Remote,
                })
                .ToList();
        }
    }

    public List<AuditEvent> RecentAudit(int limit)
    {
        if (limit <= 0 || limit > AuditLog.MaxEvents)
        {
            limit = AuditLog.MaxEvents;
        }
        lock (_gate)
        {
            using var context = new MasterDbContext(_options);
            return context.AuditEvents.AsNoTracking()
                .OrderByDescending(row => row.Id)
                .Take(limit)
                .ToList()
                .Select(row => new AuditEvent
                {
                    Id = row.Id,
                    Time = row.Time,
                    Kind = row.Kind,
                    Actor = row.Actor,
                    Detail = row.Detail,
                    Remote = row.Remote,
                })
                .ToList();
        }
    }
}

/// <summary>
/// Raised when a former leader tries to write after another instance took
/// over the deployment lock. The database leader lease fences it out.
/// </summary>
public sealed class LeaderLostException(string message) : InvalidOperationException(message);

/// <summary>
/// Keeps a second master out of one database. PostgreSQL holds a session
/// advisory lock on its own connection; SQLite holds an exclusively opened
/// lock file next to the database.
/// </summary>
internal interface IDeploymentLock : IDisposable
{
    /// <summary>Null when the lock is held and its connection answers, else the reason.</summary>
    string? Check();
}

internal sealed class PostgresDeploymentLock : IDeploymentLock
{
    private readonly string _schema;
    private readonly int[] _lockKeys;
    private readonly NpgsqlConnection _connection;

    public PostgresDeploymentLock(string connectionString, string schema, int[] lockKeys)
    {
        _schema = schema;
        _lockKeys = lockKeys;
        _connection = new NpgsqlConnection(connectionString);
        try
        {
            OpenAndLock();
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
    }

    private void OpenAndLock()
    {
        try
        {
            _connection.Open();
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT current_schema()";
            if (command.ExecuteScalar() as string != _schema)
                throw new InvalidOperationException("Cannot select the PostgreSQL deployment schema");
            command.CommandText = "SELECT pg_catalog.pg_try_advisory_lock(1380338764, @key)";
            var parameter = command.Parameters.Add("key", NpgsqlTypes.NpgsqlDbType.Integer);
            foreach (int key in _lockKeys)
            {
                parameter.Value = key;
                if (command.ExecuteScalar() is not true)
                    throw new InvalidOperationException("another master holds the PostgreSQL deployment lock");
            }
        }
        catch
        {
            // Both session locks share one unpooled connection. Closing releases
            // even a partially acquired set and forces the next check to retry.
            _connection.Close();
            throw;
        }
    }

    public string? Check()
    {
        try
        {
            if (_connection.FullState != ConnectionState.Open)
            {
                _connection.Close();
                OpenAndLock();
            }
            using DbCommand command = _connection.CreateCommand();
            command.CommandText = "SELECT 1";
            command.CommandTimeout = 5;
            command.ExecuteScalar();
            return null;
        }
        catch (Exception error) when (error is DbException or InvalidOperationException or TimeoutException
                                          or IOException or SocketException)
        {
            return error.Message;
        }
    }

    public void Dispose() => _connection.Dispose();
}

internal sealed class SqliteDeploymentLock : IDeploymentLock
{
    private readonly FileStream _stream;

    public SqliteDeploymentLock(string databasePath)
    {
        string lockPath = databasePath + ".lock";
        try
        {
            _stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception error) when (error is (IOException or UnauthorizedAccessException) && File.Exists(lockPath))
        {
            // The file exists and cannot be opened exclusively, so another
            // master holds it. A failure to create it at all is a real I/O
            // error and keeps its own message.
            throw new InvalidOperationException("another master holds the SQLite deployment lock");
        }
    }

    /// <summary>
    /// The handle is held for the lifetime of the process, so there is no
    /// connection that could break. Whether the database itself still answers
    /// is the probe Store runs after this.
    /// </summary>
    public string? Check() => null;

    public void Dispose() => _stream.Dispose();
}