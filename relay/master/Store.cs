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
    /// Version 3 persists lease billing and host confirmation across restarts.
    /// </summary>
    public const int SchemaVersion = 3;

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

    private Store(DbContextOptions<MasterDbContext> options, IDeploymentLock deploymentLock, string label)
    {
        _options = options;
        _deploymentLock = deploymentLock;
        _label = label;
    }

    /// <summary>What the master logs as the database it runs on.</summary>
    public string Path => _label;

    public static Store OpenPostgres(string connectionString, string deploymentId)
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
        string schema;
        int[] lockKeys;
        using (var connection = new NpgsqlConnection(builder.ConnectionString))
        {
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
        }
        using var identifiers = new NpgsqlCommandBuilder();
        builder.SearchPath = identifiers.QuoteIdentifier(schema);
        var options = new DbContextOptionsBuilder<MasterDbContext>().UseNpgsql(builder.ConnectionString).Options;
        return Open(options, new PostgresDeploymentLock(builder.ConnectionString, schema, lockKeys), "PostgreSQL", deploymentId);
    }

    public static Store OpenSqlite(string path, string deploymentId)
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
        return Open(options, new SqliteDeploymentLock(full), "SQLite", deploymentId);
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
                if (marker.SchemaVersion < SchemaVersion || !tables.Contains("rf_resource_usage") || !tables.Contains("rf_resource_deliveries"))
                {
                    using var upgrade = context.Database.BeginTransaction();
                    if (!tables.Contains("rf_resource_usage"))
                        context.Database.ExecuteSqlRaw("""
                            CREATE TABLE rf_resource_usage (
                                actor TEXT NOT NULL, org TEXT NOT NULL, day BIGINT NOT NULL,
                                seconds_used BIGINT NOT NULL, relay_bytes BIGINT NOT NULL, reserved BIGINT NOT NULL,
                                PRIMARY KEY(actor, org, day))
                            """);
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
                        context.Deployments.ExecuteUpdate(set => set.SetProperty(row => row.SchemaVersion, SchemaVersion));
                    }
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
            return new Store(options, deploymentLock, label);
        }
        catch
        {
            deploymentLock.Dispose();
            throw;
        }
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
            using var context = new MasterDbContext(_options);
            using var transaction = context.Database.BeginTransaction();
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

    public void Dispose()
    {
        lock (_gate)
        {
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
        lock (_gate)
        {
            using var context = new MasterDbContext(_options);
            byte[] value = key.ToArray();
            HostBindingRow? row = context.HostBindings.SingleOrDefault(binding => binding.Id == id);
            if (row is null)
            {
                context.HostBindings.Add(new HostBindingRow { Id = id, HostKey = value });
            }
            else
            {
                row.HostKey = value;
            }
            context.SaveChanges();
        }
    }

    public void DeleteBinding(string id)
    {
        lock (_gate)
        {
            using var context = new MasterDbContext(_options);
            HostBindingRow? row = context.HostBindings.SingleOrDefault(binding => binding.Id == id);
            if (row is null)
            {
                return;
            }
            context.HostBindings.Remove(row);
            context.SaveChanges();
        }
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

    public void SetForwarderDrain(string endpoint, bool draining)
    {
        lock (_gate)
        {
            using var context = new MasterDbContext(_options);
            ForwarderDrainRow? row = context.ForwarderDrains.SingleOrDefault(entry => entry.Endpoint == endpoint);
            if (draining)
            {
                if (row is null)
                {
                    context.ForwarderDrains.Add(new ForwarderDrainRow { Endpoint = endpoint });
                }
            }
            else if (row is not null)
            {
                context.ForwarderDrains.Remove(row);
            }
            else
            {
                return;
            }
            context.SaveChanges();
        }
    }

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
    public void SaveAccount(AccountData data)
    {
        lock (_gate)
        {
            using var context = new MasterDbContext(_options);
            using var transaction = context.Database.BeginTransaction();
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
            context.SaveChanges();
            transaction.Commit();
        }
    }

    internal void DeleteAccountDevice(string id, long cutoff) => EnterpriseTransaction(db =>
    {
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

    public void AddAudit(AuditEvent entry)
    {
        lock (_gate)
        {
            using var context = new MasterDbContext(_options);
            context.AuditEvents.Add(new AuditEventRow
            {
                Time = entry.Time,
                Kind = entry.Kind,
                Actor = entry.Actor,
                Detail = entry.Detail,
                Remote = entry.Remote,
            });
            context.SaveChanges();
        }
    }

    public int AuditCount()
    {
        lock (_gate)
        {
            using var context = new MasterDbContext(_options);
            return context.AuditEvents.Count();
        }
    }

    /// <summary>Keeps the newest <paramref name="keep"/> events.</summary>
    public void PruneAudit(int keep)
    {
        lock (_gate)
        {
            using var context = new MasterDbContext(_options);
            long? cutoff = context.AuditEvents.AsNoTracking()
                .OrderByDescending(row => row.Id)
                .Skip(keep)
                .Select(row => (long?)row.Id)
                .FirstOrDefault();
            if (cutoff is null)
            {
                return;
            }
            context.AuditEvents.Where(row => row.Id <= cutoff).ExecuteDelete();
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
