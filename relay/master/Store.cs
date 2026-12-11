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
using Npgsql;

namespace Remoteflash.Master;

public sealed class Store : IDisposable
{
    /// <summary>
    /// Version of the model in Database.cs. A database created by an older
    /// master is refused instead of being opened against a model it does not
    /// match; this master does not migrate an existing database.
    /// </summary>
    public const int SchemaVersion = 1;

    private readonly object _gate = new();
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
        var options = new DbContextOptionsBuilder<MasterDbContext>().UseNpgsql(builder.ConnectionString).Options;
        return Open(options, new PostgresDeploymentLock(builder.ConnectionString), "PostgreSQL", deploymentId);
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
            if (!context.Database.EnsureCreated())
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
                if (marker.SchemaVersion != SchemaVersion)
                {
                    throw new InvalidOperationException($"unsupported {label} schema version {marker.SchemaVersion}");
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
            return new Store(options, deploymentLock, label);
        }
        catch
        {
            deploymentLock.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Runs one operation in its own transaction. The operation flushes what
    /// it needs with SaveChanges; whatever it left pending is flushed here
    /// before the commit.
    /// </summary>
    internal T EnterpriseTransaction<T>(Func<MasterDbContext, T> operation)
    {
        lock (_gate)
        {
            using var context = new MasterDbContext(_options);
            using var transaction = context.Database.BeginTransaction();
            T result = operation(context);
            context.SaveChanges();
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
    private const string LockSql = "SELECT pg_try_advisory_lock(1380338764, hashtext(current_schema()))";

    private readonly NpgsqlConnection _connection;

    public PostgresDeploymentLock(string connectionString)
    {
        _connection = new NpgsqlConnection(connectionString);
        try
        {
            _connection.Open();
            if (!TryLock())
            {
                throw new InvalidOperationException("another master holds the PostgreSQL deployment lock");
            }
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
    }

    private bool TryLock()
    {
        using DbCommand command = _connection.CreateCommand();
        command.CommandText = LockSql;
        return command.ExecuteScalar() is true;
    }

    public string? Check()
    {
        try
        {
            if (_connection.FullState != ConnectionState.Open)
            {
                _connection.Close();
                _connection.Open();
                if (!TryLock())
                {
                    _connection.Close();
                    return "another master holds the PostgreSQL deployment lock";
                }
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
