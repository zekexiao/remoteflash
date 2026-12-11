// Master persistence for device bindings, accounts and audit in PostgreSQL.
// The relay data plane reads the in-memory account snapshot and revocation
// cutoffs.
//
// The account tables are small (a self-hosted relay has hundreds, not
// millions, of rows), so AccountService keeps its in-memory maps as the
// working set and SaveAccount rewrites the tables in one transaction. That
// keeps every mutation all-or-nothing without teaching each account operation
// its own SQL statements.

using System.Data;
using System.Data.Common;
using Npgsql;

namespace Remoteflash.Master;

public sealed class Store : IDisposable
{
    public const int SchemaVersion = 9;
    private const string PostgresLockSql = "SELECT pg_try_advisory_lock(1380338764, hashtext(current_schema()))";

    private readonly NpgsqlConnection _connection;
    private readonly object _gate = new();

    public string Path => "PostgreSQL";

    private Store(NpgsqlConnection connection)
    {
        _connection = connection;
    }

    public static Store OpenPostgres(string connectionString, string deploymentId)
    {
        var options = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false, IncludeErrorDetail = false };
        var connection = new NpgsqlConnection(options.ConnectionString);
        try
        {
            connection.Open();
            using DbCommand command = connection.CreateCommand();
            command.CommandText = PostgresLockSql;
            if (command.ExecuteScalar() is not true)
            {
                throw new InvalidOperationException("another master holds the PostgreSQL deployment lock");
            }
            using DbTransaction transaction = connection.BeginTransaction();
            command.Transaction = transaction;
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS remoteflash_schema (
                    singleton BOOLEAN PRIMARY KEY CHECK (singleton),
                    version INTEGER NOT NULL,
                    deployment TEXT NOT NULL
                )
                """;
            command.ExecuteNonQuery();
            command.CommandText = "SELECT version, deployment FROM remoteflash_schema WHERE singleton";
            int version = 0;
            using (DbDataReader row = command.ExecuteReader())
            {
                if (row.Read())
                {
                    if (row.GetString(1) != deploymentId)
                        throw new InvalidOperationException("PostgreSQL database belongs to a different deployment");
                    version = row.GetInt32(0);
                }
            }
            if (version == 0)
            {
                command.CommandText = BaseSchema;
                command.ExecuteNonQuery();
                command.CommandText = "INSERT INTO remoteflash_schema VALUES (TRUE, @version, @deployment)";
                AddParameter(command, "@version", 1);
                AddParameter(command, "@deployment", deploymentId);
                command.ExecuteNonQuery();
                command.Parameters.Clear();
                version = 1;
            }
            if (version == 1)
            {
                command.CommandText = """
                    CREATE TABLE remoteflash_import (
                        singleton BOOLEAN PRIMARY KEY CHECK (singleton),
                        imported_at TIMESTAMPTZ NOT NULL DEFAULT CURRENT_TIMESTAMP
                    );
                    UPDATE remoteflash_schema SET version = 2 WHERE singleton;
                    """;
                command.ExecuteNonQuery();
                version = 2;
            }
            if (version == 2)
            {
                command.CommandText = EnterpriseDirectory.Schema + "\n" +
                    "UPDATE remoteflash_schema SET version = 3 WHERE singleton;";
                command.ExecuteNonQuery();
                version = 3;
            }
            if (version == 3)
            {
                command.CommandText = """
                    ALTER TABLE enterprise_members ADD COLUMN oidc_subject TEXT,
                        ADD CONSTRAINT enterprise_subject_unique UNIQUE(oidc_subject);
                    UPDATE remoteflash_schema SET version = 4 WHERE singleton;
                    """;
                command.ExecuteNonQuery();
                version = 4;
            }
            if (version == 4)
            {
                command.CommandText = """
                    CREATE TABLE enterprise_identity_provider (
                        singleton BOOLEAN PRIMARY KEY CHECK (singleton),
                        issuer TEXT NOT NULL,
                        client TEXT NOT NULL
                    );
                    UPDATE remoteflash_schema SET version = 5 WHERE singleton;
                    """;
                command.ExecuteNonQuery();
                version = 5;
            }
            if (version == 5)
            {
                command.CommandText = """
                    CREATE TABLE enterprise_session_leases (
                        id TEXT PRIMARY KEY,
                        org TEXT NOT NULL REFERENCES enterprise_organizations(id),
                        actor TEXT NOT NULL,
                        device TEXT NOT NULL,
                        host_key BYTEA NOT NULL,
                        controller BYTEA NOT NULL,
                        permissions INTEGER NOT NULL,
                        expires BIGINT NOT NULL,
                        revoked BOOLEAN NOT NULL DEFAULT FALSE
                    );
                    CREATE INDEX enterprise_session_leases_expiry ON enterprise_session_leases(expires);
                    UPDATE remoteflash_schema SET version = 6 WHERE singleton;
                    """;
                command.ExecuteNonQuery();
                version = 6;
            }
            if (version == 6)
            {
                command.CommandText = """
                    ALTER TABLE enterprise_session_leases ADD COLUMN issued BIGINT NOT NULL DEFAULT 0;
                    CREATE TABLE IF NOT EXISTS forwarder_drains (endpoint TEXT PRIMARY KEY);
                    UPDATE remoteflash_schema SET version = 7 WHERE singleton;
                    """;
                command.ExecuteNonQuery();
                version = 7;
            }
            if (version == 7)
            {
                command.CommandText = """
                    CREATE TABLE enterprise_join_links (
                        id TEXT PRIMARY KEY,
                        org TEXT NOT NULL REFERENCES enterprise_organizations(id),
                        token_hash TEXT NOT NULL UNIQUE,
                        name TEXT NOT NULL DEFAULT '',
                        created_by TEXT NOT NULL,
                        created BIGINT NOT NULL,
                        expires BIGINT NOT NULL,
                        max_uses INTEGER NOT NULL,
                        uses INTEGER NOT NULL DEFAULT 0,
                        allow_control BOOLEAN NOT NULL DEFAULT FALSE,
                        revoked BOOLEAN NOT NULL DEFAULT FALSE
                    );
                    CREATE INDEX enterprise_join_links_org ON enterprise_join_links(org, created DESC);
                    CREATE TABLE enterprise_device_control (
                        device TEXT PRIMARY KEY,
                        org TEXT NOT NULL REFERENCES enterprise_organizations(id),
                        allow_control BOOLEAN NOT NULL DEFAULT FALSE,
                        updated BIGINT NOT NULL
                    );
                    UPDATE remoteflash_schema SET version = 8 WHERE singleton;
                    """;
                command.ExecuteNonQuery();
                version = 8;
            }
            if (version == 8)
            {
                // The legacy account system is gone: enrollment codes, device
                // shares and the import marker have no reader, and a join link
                // no longer carries a control flag because the host reports its
                // own setting when it claims the link.
                command.CommandText = """
                    DROP TABLE IF EXISTS account_enrollments;
                    DROP TABLE IF EXISTS account_shares;
                    DROP TABLE IF EXISTS remoteflash_import;
                    ALTER TABLE enterprise_join_links DROP COLUMN IF EXISTS allow_control;
                    UPDATE remoteflash_schema SET version = 9 WHERE singleton;
                    """;
                command.ExecuteNonQuery();
                version = 9;
            }
            if (version != SchemaVersion)
            {
                throw new InvalidOperationException($"unsupported PostgreSQL schema version {version}");
            }
            transaction.Commit();
            return new Store(connection);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    internal T EnterpriseTransaction<T>(Func<DbTransaction, T> operation)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            T result = operation(transaction);
            transaction.Commit();
            return result;
        }
    }

    internal static DbParameter AddParameter(DbCommand command, string name, object value)
    {
        DbParameter parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
        return parameter;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _connection.Dispose();
        }
    }

    // ---------------------------------------------------------------- bindings

    public Dictionary<string, byte[]> LoadBindings()
    {
        var output = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        lock (_gate)
        {
            using DbCommand command = _connection.CreateCommand();
            command.CommandText = "SELECT id, host_key FROM host_bindings";
            using DbDataReader reader = command.ExecuteReader();
            while (reader.Read())
            {
                string id = reader.GetString(0);
                byte[] key = reader.GetFieldValue<byte[]>(1);
                if (key.Length != Wire.IdentityKeySize || !Protocol.ValidId(id))
                {
                    continue;
                }
                output[id] = key;
            }
        }
        return output;
    }

    public void SaveBinding(string id, ReadOnlySpan<byte> key)
    {
        lock (_gate)
        {
            using DbCommand command = _connection.CreateCommand();
            command.CommandText = "INSERT INTO host_bindings (id, host_key) VALUES (@id, @key) " +
                                  "ON CONFLICT(id) DO UPDATE SET host_key = excluded.host_key";
            AddParameter(command, "@id", id);
            AddParameter(command, "@key", key.ToArray());
            command.ExecuteNonQuery();
        }
    }

    public void DeleteBinding(string id)
    {
        lock (_gate)
        {
            using DbCommand command = _connection.CreateCommand();
            command.CommandText = "DELETE FROM host_bindings WHERE id = @id";
            AddParameter(command, "@id", id);
            command.ExecuteNonQuery();
        }
    }

    // -------------------------------------------------------- forwarder drains

    public HashSet<string> LoadForwarderDrains()
    {
        var output = new HashSet<string>(StringComparer.Ordinal);
        lock (_gate)
        {
            using DbCommand command = _connection.CreateCommand();
            command.CommandText = "SELECT endpoint FROM forwarder_drains";
            using DbDataReader reader = command.ExecuteReader();
            while (reader.Read())
            {
                output.Add(reader.GetString(0));
            }
        }
        return output;
    }

    public void SetForwarderDrain(string endpoint, bool draining)
    {
        lock (_gate)
        {
            using DbCommand command = _connection.CreateCommand();
            command.CommandText = draining
                ? "INSERT INTO forwarder_drains (endpoint) VALUES (@endpoint) ON CONFLICT(endpoint) DO NOTHING"
                : "DELETE FROM forwarder_drains WHERE endpoint = @endpoint";
            AddParameter(command, "@endpoint", endpoint);
            command.ExecuteNonQuery();
        }
    }

    // ------------------------------------------------------------------ health

    /// <summary>
    /// Runs a trivial query and returns null when the database answers, else
    /// the reason. A connection that broke (server restart, network drop) is
    /// reopened and re-takes the deployment lock, so the master recovers by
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
            if (_connection.FullState != ConnectionState.Open)
            {
                _connection.Close();
                _connection.Open();
                using DbCommand relock = _connection.CreateCommand();
                relock.CommandText = PostgresLockSql;
                relock.CommandTimeout = 5;
                if (relock.ExecuteScalar() is not true)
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
                                          or IOException or System.Net.Sockets.SocketException)
        {
            return error.Message;
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    // ---------------------------------------------------------------- accounts

    private const string Users = "account_users";
    private const string Sessions = "account_sessions";
    private const string Devices = "account_devices";
    private const string Revocations = "account_revocations";

    private const string UserColumns =
        "id, email, password_salt, password_hash, password_iterations, tenant_id, plan, created_at, status";
    private const string SessionColumns = "token_hash, user_id, created_at, expires_at";
    private const string DeviceColumns = "device_id, host_key, user_id, name, refresh_hash, created_at, last_seen";
    private const string RevocationColumns = "kind, key, cutoff";

    /// <summary>Loads the stored account tables.</summary>
    public AccountData LoadAccount()
    {
        AccountData data = AccountData.Create();
        lock (_gate)
        {
            ReadRows(Users, UserColumns, row =>
            {
                var user = new AccountUser
                {
                    Id = row.GetString(0),
                    Email = row.GetString(1),
                    PasswordSalt = row.GetFieldValue<byte[]>(2),
                    PasswordHash = row.GetFieldValue<byte[]>(3),
                    PasswordIterations = row.GetInt32(4),
                    TenantId = row.GetFieldValue<byte[]>(5),
                    Plan = row.GetString(6),
                    CreatedAt = row.GetInt64(7),
                    Status = row.GetString(8),
                };
                data.Users[user.Id] = user;
            });
            ReadRows(Sessions, SessionColumns, row => data.Sessions[row.GetString(0)] = new AccountSession
            {
                UserId = row.GetString(1),
                CreatedAt = row.GetInt64(2),
                ExpiresAt = row.GetInt64(3),
            });
            ReadRows(Devices, DeviceColumns, row =>
            {
                var device = new AccountDevice
                {
                    DeviceId = row.GetString(0),
                    HostKey = row.GetFieldValue<byte[]>(1),
                    UserId = row.GetString(2),
                    Name = row.GetString(3),
                    RefreshHash = row.GetString(4),
                    CreatedAt = row.GetInt64(5),
                    LastSeen = row.GetInt64(6),
                };
                data.Devices[device.DeviceId] = device;
            });
            ReadRows(Revocations, RevocationColumns, row =>
            {
                string kind = row.GetString(0);
                string key = row.GetString(1);
                long cutoff = row.GetInt64(2);
                switch (kind)
                {
                    case "device":
                        data.RevokedDevices[key] = cutoff;
                        break;
                    case "tenant":
                        data.RevokedTenants[key] = cutoff;
                        break;
                }
            });
            return data;
        }
    }

    private void ReadRows(string table, string columns, Action<DbDataReader> read)
    {
        using DbCommand command = _connection.CreateCommand();
        command.CommandText = $"SELECT {columns} FROM {table}";
        using DbDataReader reader = command.ExecuteReader();
        while (reader.Read())
        {
            read(reader);
        }
    }

    public void SaveAccount(AccountData data)
    {
        lock (_gate)
        {
            using DbTransaction transaction = _connection.BeginTransaction();
            foreach (string table in new[] { Users, Sessions, Devices, Revocations })
            {
                using DbCommand delete = _connection.CreateCommand();
                delete.Transaction = transaction;
                delete.CommandText = $"DELETE FROM {table}";
                delete.ExecuteNonQuery();
            }

            InsertRows(transaction, Users, UserColumns, data.Users.Values.Select(UserRow));
            InsertRows(transaction, Sessions, SessionColumns, data.Sessions.Select(entry => new object[]
            {
                entry.Key, entry.Value.UserId, entry.Value.CreatedAt, entry.Value.ExpiresAt,
            }));
            InsertRows(transaction, Devices, DeviceColumns, data.Devices.Values.Select(device => new object[]
            {
                device.DeviceId, device.HostKey, device.UserId, device.Name, device.RefreshHash, device.CreatedAt,
                device.LastSeen,
            }));
            InsertRows(transaction, Revocations, RevocationColumns,
                RevocationRows("device", data.RevokedDevices)
                    .Concat(RevocationRows("tenant", data.RevokedTenants)));
            transaction.Commit();
        }
    }

    internal void InsertAccountUser(DbTransaction tx, AccountUser user) =>
        InsertRows(tx, Users, UserColumns, [UserRow(user)]);

    private static object[] UserRow(AccountUser user) =>
    [
        user.Id, user.Email, user.PasswordSalt, user.PasswordHash, user.PasswordIterations,
        user.TenantId, user.Plan, user.CreatedAt, user.Status,
    ];

    private static IEnumerable<object[]> RevocationRows(string kind, Dictionary<string, long> entries) =>
        entries.Select(entry => new object[] { kind, entry.Key, entry.Value });

    private void InsertRows(DbTransaction transaction, string table, string columns, IEnumerable<object[]> rows)
    {
        using DbCommand command = _connection.CreateCommand();
        command.Transaction = transaction;
        int count = columns.Split(',').Length;
        string[] placeholders = Enumerable.Range(0, count).Select(i => "@p" + i).ToArray();
        command.CommandText = $"INSERT INTO {table} ({columns}) VALUES ({string.Join(", ", placeholders)})";
        DbParameter[] parameters = placeholders.Select(name => AddParameter(command, name, DBNull.Value))
            .ToArray();
        foreach (object[] row in rows)
        {
            for (int i = 0; i < parameters.Length; i++)
            {
                parameters[i].Value = row[i];
            }
            command.ExecuteNonQuery();
        }
    }

    // ------------------------------------------------------------------- audit

    public void AddAudit(AuditEvent entry)
    {
        lock (_gate)
        {
            using DbCommand command = _connection.CreateCommand();
            command.CommandText = """
                INSERT INTO audit_events (time, kind, actor, detail, remote)
                VALUES (@time, @kind, @actor, @detail, @remote)
                """;
            AddParameter(command, "@time", entry.Time);
            AddParameter(command, "@kind", entry.Kind);
            AddParameter(command, "@actor", entry.Actor);
            AddParameter(command, "@detail", entry.Detail);
            AddParameter(command, "@remote", entry.Remote);
            command.ExecuteNonQuery();
        }
    }

    public int AuditCount()
    {
        lock (_gate)
        {
            using DbCommand command = _connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM audit_events";
            return Convert.ToInt32(command.ExecuteScalar());
        }
    }

    /// <summary>Keeps the newest <paramref name="keep"/> events.</summary>
    public void PruneAudit(int keep)
    {
        lock (_gate)
        {
            using DbCommand command = _connection.CreateCommand();
            command.CommandText = """
                DELETE FROM audit_events WHERE id <= (
                  SELECT id FROM audit_events ORDER BY id DESC LIMIT 1 OFFSET @keep)
                """;
            AddParameter(command, "@keep", keep);
            command.ExecuteNonQuery();
        }
    }

    public List<AuditEvent> RecentAudit(int limit)
    {
        if (limit <= 0 || limit > AuditLog.MaxEvents)
        {
            limit = AuditLog.MaxEvents;
        }
        var output = new List<AuditEvent>(limit);
        lock (_gate)
        {
            using DbCommand command = _connection.CreateCommand();
            command.CommandText = """
                SELECT time, kind, actor, detail, remote
                FROM audit_events ORDER BY id DESC LIMIT @limit
                """;
            AddParameter(command, "@limit", limit);
            using DbDataReader reader = command.ExecuteReader();
            while (reader.Read())
            {
                output.Add(new AuditEvent
                {
                    Time = reader.GetInt64(0),
                    Kind = reader.GetString(1),
                    Actor = reader.GetString(2),
                    Detail = reader.GetString(3),
                    Remote = reader.GetString(4),
                });
            }
        }
        return output;
    }

    private const string BaseSchema = """
        CREATE TABLE IF NOT EXISTS host_bindings (
            id       TEXT PRIMARY KEY,
            host_key BYTEA NOT NULL
        );

        CREATE TABLE IF NOT EXISTS account_users (
            id                  TEXT PRIMARY KEY,
            email               TEXT NOT NULL UNIQUE,
            password_salt       BYTEA NOT NULL,
            password_hash       BYTEA NOT NULL,
            password_iterations INTEGER NOT NULL,
            tenant_id           BYTEA NOT NULL,
            plan                TEXT NOT NULL,
            created_at          BIGINT NOT NULL,
            status              TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS account_sessions (
            token_hash TEXT PRIMARY KEY,
            user_id    TEXT NOT NULL,
            created_at BIGINT NOT NULL,
            expires_at BIGINT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS account_sessions_user ON account_sessions(user_id);

        CREATE TABLE IF NOT EXISTS account_devices (
            device_id    TEXT PRIMARY KEY,
            host_key     BYTEA NOT NULL,
            user_id      TEXT NOT NULL,
            name         TEXT NOT NULL,
            refresh_hash TEXT NOT NULL,
            created_at   BIGINT NOT NULL,
            last_seen    BIGINT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS account_devices_user ON account_devices(user_id);

        CREATE TABLE IF NOT EXISTS account_revocations (
            kind   TEXT NOT NULL,
            key    TEXT NOT NULL,
            cutoff BIGINT NOT NULL,
            PRIMARY KEY (kind, key)
        );

        CREATE TABLE IF NOT EXISTS forwarder_drains (
            endpoint TEXT PRIMARY KEY
        );

        CREATE TABLE IF NOT EXISTS audit_events (
            id     BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            time   BIGINT NOT NULL,
            kind   TEXT NOT NULL,
            actor  TEXT NOT NULL,
            detail TEXT NOT NULL,
            remote TEXT NOT NULL
        );
        """;
}
