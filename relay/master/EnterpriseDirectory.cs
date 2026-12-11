using System.Data.Common;
using System.Security.Cryptography;

namespace Remoteflash.Master;

public sealed record Organization(string Id, string Name);
public sealed record OrganizationMember(string Id, string Email, string Role);
public sealed record OrganizationGroup(string Id, string Name);
public sealed record OrganizationDevice(string Id, string Name, string Owner, string Permission)
{
    /// <summary>
    /// Whether the computer behind this device may control other computers.
    /// Devices enrolled before join links existed have no policy row and keep
    /// the historical default of being allowed to control.
    /// </summary>
    public bool AllowControl { get; init; } = true;
}
public sealed record OrganizationAudit(long Id, long Time, string Actor, string Action, string Target);
public sealed record SessionLease(string Id, string Organization, string Email, string Device, string DeviceName,
    string Permission, long Issued, long Expires, bool Revoked);
internal sealed record ManagedTarget(string Organization, byte[] HostKey, GrantPermission Permissions);

/// <summary>A registration link an organization administrator hands to a computer.</summary>
public sealed record JoinLink(string Id, string Organization, string Name, string CreatedBy, long Created,
    long Expires, int MaxUses, int Uses, bool Revoked);

/// <summary>The one time the token itself is revealed.</summary>
public sealed record JoinLinkIssue(JoinLink Link, string Token);

/// <summary>What a valid, still usable link authorizes.</summary>
public sealed record JoinTarget(string Id, string Organization, string OrganizationName, string CreatedBy, string Name,
    long Expires);

public sealed record JoinClaim(AccountClaim Claim, bool AllowControl, string OrganizationName);

/// <summary>Whether the computer behind a device may control other computers.</summary>
public sealed record DevicePolicy(bool AllowControl, string Organization);

public sealed class EnterpriseDirectory(Store store)
{
    public void BindIdentityProvider(string issuer, string client) => store.EnterpriseTransaction(tx =>
    {
        if (issuer.Length != 0 && Execute(tx, """
                INSERT INTO enterprise_identity_provider(singleton, issuer, client)
                VALUES (TRUE, @p0, @p1) ON CONFLICT DO NOTHING
                """, issuer, client) == 1)
            Execute(tx, "DELETE FROM account_sessions");
        using var command = Command(tx, """
            SELECT NOT EXISTS(SELECT 1 FROM enterprise_identity_provider WHERE issuer <> @p0 OR client <> @p1)
            """, issuer, client);
        if (command.ExecuteScalar() is not true)
            throw new InvalidOperationException("Enterprise identity provider differs from the configured database");
        return true;
    });

    public const string Schema = """
        CREATE TABLE enterprise_organizations (
            id TEXT PRIMARY KEY,
            name TEXT NOT NULL
        );
        CREATE TABLE enterprise_members (
            org TEXT NOT NULL REFERENCES enterprise_organizations(id),
            member TEXT NOT NULL UNIQUE,
            role TEXT NOT NULL CHECK (role IN ('admin', 'member')),
            PRIMARY KEY (org, member)
        );
        CREATE TABLE enterprise_groups (
            org TEXT NOT NULL REFERENCES enterprise_organizations(id),
            id TEXT NOT NULL,
            name TEXT NOT NULL,
            PRIMARY KEY (org, id)
        );
        CREATE TABLE enterprise_group_members (
            org TEXT NOT NULL,
            group_id TEXT NOT NULL,
            member TEXT NOT NULL,
            PRIMARY KEY (org, group_id, member),
            FOREIGN KEY (org, group_id) REFERENCES enterprise_groups(org, id) ON DELETE CASCADE,
            FOREIGN KEY (org, member) REFERENCES enterprise_members(org, member) ON DELETE CASCADE
        );
        CREATE TABLE enterprise_device_access (
            org TEXT NOT NULL,
            group_id TEXT NOT NULL,
            device TEXT NOT NULL,
            host_key BYTEA NOT NULL,
            permission TEXT NOT NULL CHECK (permission IN ('view', 'control')),
            PRIMARY KEY (org, group_id, device),
            FOREIGN KEY (org, group_id) REFERENCES enterprise_groups(org, id) ON DELETE CASCADE
        );
        CREATE TABLE enterprise_audit (
            id BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            org TEXT NOT NULL REFERENCES enterprise_organizations(id),
            time BIGINT NOT NULL,
            actor TEXT NOT NULL,
            action TEXT NOT NULL,
            target TEXT NOT NULL
        );
        CREATE INDEX enterprise_audit_org ON enterprise_audit(org, id DESC);
        """;

    private static DbCommand Command(DbTransaction tx, string sql, params object[] args)
    {
        var command = tx.Connection!.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        for (int i = 0; i < args.Length; i++)
            Store.AddParameter(command, "@p" + i, args[i]);
        return command;
    }

    private static List<T> Query<T>(DbTransaction tx, string sql, Func<DbDataReader, T> map, params object[] args)
    {
        using var command = Command(tx, sql, args);
        using var reader = command.ExecuteReader();
        List<T> result = [];
        while (reader.Read())
            result.Add(map(reader));
        return result;
    }

    private static int Execute(DbTransaction tx, string sql, params object[] args)
    {
        using var command = Command(tx, sql, args);
        return command.ExecuteNonQuery();
    }

    private static AccountException Forbidden() => new(403, "forbidden", "No organization access");
    private static AccountException Missing() => new(404, "not_found", "Organization resource not found");

    private static void RequireAdmin(DbTransaction tx, string org, string actor)
    {
        using var command = Command(tx, """
            SELECT EXISTS(SELECT 1 FROM enterprise_members m JOIN account_users u ON u.id = m.member
              WHERE m.org = @p0 AND m.member = @p1 AND m.role = 'admin' AND u.status = 'active')
            """, org, actor);
        if (command.ExecuteScalar() is not true)
            throw Forbidden();
    }

    private static void RequireOrganization(DbTransaction tx, string org)
    {
        using var command = Command(tx, "SELECT EXISTS(SELECT 1 FROM enterprise_organizations WHERE id = @p0)", org);
        if (command.ExecuteScalar() is not true)
            throw Missing();
    }

    /// <summary>
    /// An organization administrator acts on their own organization; the
    /// deployment administrator holds the master key and names the organization
    /// explicitly, so only the organization itself has to exist.
    /// </summary>
    private static void RequireIssuer(DbTransaction tx, string org, string actor, bool adminKey)
    {
        if (adminKey)
            RequireOrganization(tx, org);
        else
            RequireAdmin(tx, org, actor);
    }

    public Organization? OrganizationFor(string actor) => store.EnterpriseTransaction(tx => Query(tx, """
        SELECT o.id, o.name FROM enterprise_organizations o
        JOIN enterprise_members m ON m.org = o.id
        JOIN account_users u ON u.id = m.member
        WHERE m.member = @p0 AND u.status = 'active'
        """, r => new Organization(r.GetString(0), r.GetString(1)), actor).SingleOrDefault());

    public List<Organization> Organizations() => store.EnterpriseTransaction(Organizations);

    internal static List<Organization> Organizations(DbTransaction tx) => Query(tx,
        "SELECT id, name FROM enterprise_organizations ORDER BY id",
        r => new Organization(r.GetString(0), r.GetString(1)));

    public Organization Bootstrap(string name, string actor, string subject = "") =>
        store.EnterpriseTransaction(tx => Bootstrap(tx, name, actor, subject));

    internal static Organization Bootstrap(DbTransaction tx, string name, string actor, string subject)
    {
        if (!AccountService.ValidUserId(actor))
            throw Missing();
        string org = Guid.NewGuid().ToString("N");
        Execute(tx, "INSERT INTO enterprise_organizations VALUES (@p0, @p1)", org, name);
        if (Execute(tx, """
            INSERT INTO enterprise_members(org, member, role)
            SELECT @p0, id, 'admin' FROM account_users WHERE id = @p1 AND status = 'active'
            ON CONFLICT DO NOTHING
            """, org, actor) != 1)
            throw new AccountException(409, "cannot_assign_member", "Account missing or already assigned");
        Record(tx, org, "bootstrap", "organization_create", actor);
        if (subject.Length > 0)
            SetSubject(tx, org, "bootstrap", actor, subject);
        return new Organization(org, name);
    }

    public string? AccountForSubject(string subject) => store.EnterpriseTransaction(tx => Query(tx, """
        SELECT m.member FROM enterprise_members m JOIN account_users u ON u.id = m.member AND u.status = 'active'
        WHERE m.oidc_subject = @p0
        """, r => r.GetString(0), subject).SingleOrDefault());

    public void SetSubject(string org, string actor, string member, string subject) => store.EnterpriseTransaction(tx =>
    {
        RequireAdmin(tx, org, actor);
        SetSubject(tx, org, actor, member, subject);
        return true;
    });

    private static void SetSubject(DbTransaction tx, string org, string actor, string member, string subject)
    {
        if (subject.Length is < 1 or > 256 || subject.Any(char.IsControl))
            throw new AccountException(400, "bad_subject", "Invalid identity provider subject");
        if (Execute(tx, """
            UPDATE enterprise_members SET oidc_subject = @p2
            WHERE org = @p0 AND member = @p1 AND oidc_subject IS NULL
              AND NOT EXISTS(SELECT 1 FROM enterprise_members WHERE oidc_subject = @p2)
            """, org, member, subject) != 1)
            throw new AccountException(409, "subject_conflict", "Identity already assigned or member missing");
        Record(tx, org, actor, "oidc_assign", member);
    }

    public List<OrganizationMember> Members(string org, string actor, int limit, int offset) =>
        store.EnterpriseTransaction(tx =>
        {
            RequireAdmin(tx, org, actor);
            return Query(tx, """
                SELECT m.member, u.email, m.role FROM enterprise_members m JOIN account_users u ON u.id = m.member
                WHERE m.org = @p0 ORDER BY m.member LIMIT @p1 OFFSET @p2
                """, r => new OrganizationMember(r.GetString(0), r.GetString(1), r.GetString(2)),
                org, limit, offset);
        });

    public void SetRole(string org, string actor, string member, string role) => store.EnterpriseTransaction(tx =>
    {
        RequireAdmin(tx, org, actor);
        if (role is not ("admin" or "member") || !AccountService.ValidUserId(member) || member == actor)
            throw new AccountException(400, "bad_role", "Invalid member or role");
        if (Execute(tx, """
            UPDATE enterprise_members SET role = @p2 WHERE org = @p0 AND member = @p1
            """, org, member, role) != 1)
            throw Missing();
        Record(tx, org, actor, "role_set", member);
        return true;
    });

    public void AddMember(string org, string actor, string member, string subject, bool bootstrap = false) =>
        store.EnterpriseTransaction(tx => AddMember(tx, org, actor, member, subject, bootstrap));

    internal static bool AddMember(DbTransaction tx, string org, string actor, string member, string subject,
        bool bootstrap = false)
    {
        if (!bootstrap)
            RequireAdmin(tx, org, actor);
        if (Execute(tx, """
            INSERT INTO enterprise_members(org, member, role)
            SELECT o.id, u.id, 'member' FROM enterprise_organizations o CROSS JOIN account_users u
            WHERE o.id = @p0 AND u.id = @p1 AND u.status = 'active'
            ON CONFLICT DO NOTHING
            """, org, member) != 1)
            throw new AccountException(409, "cannot_assign_member", "Account missing or already assigned");
        SetSubject(tx, org, actor, member, subject);
        Record(tx, org, actor, "member_add", member);
        return true;
    }

    internal static void AddPasswordMember(DbTransaction tx, string org, string member, string role)
    {
        if (role is not ("admin" or "member"))
            throw new AccountException(400, "bad_role", "Invalid member role");
        using (var exists = Command(tx, "SELECT EXISTS(SELECT 1 FROM enterprise_organizations WHERE id = @p0)", org))
        {
            if (exists.ExecuteScalar() is not true)
                throw Missing();
        }
        if (Execute(tx, """
            INSERT INTO enterprise_members(org, member, role)
            SELECT o.id, u.id, @p2 FROM enterprise_organizations o CROSS JOIN account_users u
            WHERE o.id = @p0 AND u.id = @p1 AND u.status = 'active'
            ON CONFLICT DO NOTHING
            """, org, member, role) != 1)
            throw new AccountException(409, "cannot_assign_member", "Account missing or already assigned");
        Record(tx, org, "bootstrap", "member_add", member);
    }

    public List<OrganizationGroup> Groups(string org, string actor, int limit, int offset) =>
        store.EnterpriseTransaction(tx =>
        {
            RequireAdmin(tx, org, actor);
            return Query(tx, "SELECT id, name FROM enterprise_groups WHERE org = @p0 ORDER BY id LIMIT @p1 OFFSET @p2",
                r => new OrganizationGroup(r.GetString(0), r.GetString(1)), org, limit, offset);
        });

    public OrganizationGroup CreateGroup(string org, string actor, string name) => store.EnterpriseTransaction(tx =>
    {
        RequireAdmin(tx, org, actor);
        string id = Guid.NewGuid().ToString("N");
        Execute(tx, "INSERT INTO enterprise_groups VALUES (@p0, @p1, @p2)", org, id, name);
        Record(tx, org, actor, "group_create", id);
        return new OrganizationGroup(id, name);
    });

    public void SetGroupMember(string org, string actor, string group, string member, bool enabled) =>
        store.EnterpriseTransaction(tx =>
        {
            RequireAdmin(tx, org, actor);
            if (enabled)
            {
                if (Execute(tx, """
                    INSERT INTO enterprise_group_members(org, group_id, member)
                    SELECT g.org, g.id, m.member FROM enterprise_groups g
                    JOIN enterprise_members m ON m.org = g.org
                    WHERE g.org = @p0 AND g.id = @p1 AND m.member = @p2
                    ON CONFLICT (org, group_id, member) DO UPDATE SET member = EXCLUDED.member
                    """, org, group, member) != 1)
                    throw Missing();
            }
            else if (Execute(tx, """
                DELETE FROM enterprise_group_members WHERE org = @p0 AND group_id = @p1 AND member = @p2
                """, org, group, member) != 1)
                throw Missing();
            Record(tx, org, actor, enabled ? "group_member_add" : "group_member_remove", $"{group}/{member}");
            return true;
        });

    public void SetDeviceAccess(string org, string actor, string group, string device, string permission) =>
        store.EnterpriseTransaction(tx =>
        {
            RequireAdmin(tx, org, actor);
            if (permission is not ("view" or "control" or "none"))
                throw new AccountException(400, "bad_permission", "Invalid permission");
            if (permission == "none")
            {
                if (Execute(tx, """
                    DELETE FROM enterprise_device_access WHERE org = @p0 AND group_id = @p1 AND device = @p2
                    """, org, group, device) != 1)
                    throw Missing();
            }
            else if (Execute(tx, """
                INSERT INTO enterprise_device_access(org, group_id, device, host_key, permission)
                SELECT g.org, g.id, d.device_id, d.host_key, @p3 FROM enterprise_groups g
                JOIN enterprise_members m ON m.org = g.org JOIN account_devices d ON d.user_id = m.member
                WHERE g.org = @p0 AND g.id = @p1 AND d.device_id = @p2
                ON CONFLICT (org, group_id, device) DO UPDATE SET permission = EXCLUDED.permission,
                    host_key = EXCLUDED.host_key
                """, org, group, device, permission) != 1)
                throw Missing();
            Record(tx, org, actor, "device_access_" + permission, $"{group}/{device}");
            return true;
        });

    public List<OrganizationDevice> Devices(string org, string actor, int limit, int offset) =>
        store.EnterpriseTransaction(tx =>
        {
            RequireAdmin(tx, org, actor);
            return Query(tx, """
                SELECT d.device_id, d.name, d.user_id, COALESCE(c.allow_control, TRUE)
                FROM account_devices d
                JOIN enterprise_members m ON m.member = d.user_id
                LEFT JOIN enterprise_device_control c ON c.device = d.device_id
                WHERE m.org = @p0 ORDER BY d.device_id LIMIT @p1 OFFSET @p2
                """, r => new OrganizationDevice(r.GetString(0), r.GetString(1), r.GetString(2), "control")
                {
                    AllowControl = r.GetBoolean(3),
                }, org, limit, offset);
        });

    private const string DeviceAccessQuery = """
            SELECT d.device_id, d.name, d.user_id,
              CASE WHEN a.role = 'admin' OR a.member = d.user_id THEN 'control'
                   WHEN bool_or(x.permission = 'control') THEN 'control'
                   WHEN bool_or(x.permission = 'view') THEN 'view' ELSE '' END AS permission,
              a.org, d.host_key
            FROM enterprise_members a
            JOIN account_users au ON au.id = a.member AND au.status = 'active'
            JOIN enterprise_members o ON o.org = a.org
            JOIN account_users ou ON ou.id = o.member AND ou.status = 'active'
            JOIN account_devices d ON d.user_id = o.member
            LEFT JOIN enterprise_group_members gm ON gm.org = a.org AND gm.member = a.member
            LEFT JOIN enterprise_device_access x ON x.org = gm.org AND x.group_id = gm.group_id
              AND x.device = d.device_id AND x.host_key = d.host_key
            WHERE a.member = @p0 AND (@p1 = '' OR d.device_id = @p1)
            GROUP BY d.device_id, d.name, d.user_id, a.role, a.member, a.org, d.host_key
            ORDER BY d.device_id
            """;

    public List<OrganizationDevice> VisibleDevices(string actor, string device = "") => store.EnterpriseTransaction(tx =>
        Query(tx, DeviceAccessQuery,
            r => new OrganizationDevice(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)),
            actor, device).Where(d => d.Permission.Length > 0).ToList());

    internal byte[] IssueGrant(AccountService account, string deployment, string actor, string device, byte[] controller,
        string renewal = "")
    {
        if (!Protocol.ValidId(device) || controller.Length != Wire.IdentityKeySize)
            throw new AccountException(400, "bad_grant_request", "Invalid device or controller public key");
        return store.EnterpriseTransaction(tx =>
        {
            ManagedTarget target = GrantTarget(tx, actor, device) ?? throw Forbidden();
            ulong issued = Protocol.NowSeconds();
            long now = (long)issued, expires = now + SessionGrant.MaxLeaseSeconds;
            string id = renewal.Length == 0 ? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)) : renewal;
            if (!AccountService.ValidUserId(id))
                throw new AccountException(400, "bad_session", "Invalid session identifier");
            if (renewal.Length == 0)
            {
                Execute(tx, """
                    INSERT INTO enterprise_session_leases(id, org, actor, device, host_key, controller, permissions, expires, issued)
                    VALUES (@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p7,@p8)
                    """, id, target.Organization, actor, device, target.HostKey, controller, (int)target.Permissions, expires,
                    now);
                Record(tx, target.Organization, actor, "session_grant_issue", $"{device}/{id}");
            }
            else if (Execute(tx, """
                UPDATE enterprise_session_leases SET expires = @p7
                WHERE id = @p0 AND org = @p1 AND actor = @p2 AND device = @p3 AND host_key = @p4
                  AND controller = @p5 AND permissions = @p6 AND NOT revoked AND expires > @p8
                """, id, target.Organization, actor, device, target.HostKey, controller, (int)target.Permissions, expires, now) != 1)
                throw Forbidden();
            byte[] jti = Convert.FromHexString(id);
            byte[] grant = account.MakeSessionGrant(deployment, target, device, actor, issued, jti, controller);
            return grant;
        });
    }

    private static ManagedTarget? GrantTarget(DbTransaction tx, string actor, string device) =>
        Query<ManagedTarget?>(tx, DeviceAccessQuery, r =>
        {
            GrantPermission permissions = r.GetString(3) switch
            {
                "view" => GrantPermission.View,
                "control" => GrantPermission.View | GrantPermission.Input | GrantPermission.Clipboard | GrantPermission.File,
                _ => 0,
            };
            return permissions == 0 ? null : new ManagedTarget(r.GetString(4), r.GetFieldValue<byte[]>(5), permissions);
        }, actor, device).SingleOrDefault();

    internal bool MayUseGrant(SessionGrant.Claims grant, string device) => store.EnterpriseTransaction(tx =>
    {
        ManagedTarget? target = GrantTarget(tx, grant.Actor, device);
        if (target is null || target.Organization != grant.Organization || target.Permissions != grant.Permissions ||
            !SHA256.HashData(target.HostKey).AsSpan().SequenceEqual(grant.HostHash))
            return false;
        using var command = Command(tx, """
            SELECT EXISTS(SELECT 1 FROM enterprise_session_leases WHERE id = @p0 AND org = @p1 AND actor = @p2
                AND device = @p3 AND host_key = @p4 AND controller = @p5 AND permissions = @p6
                AND NOT revoked AND expires >= @p7)
            """, grant.Id, grant.Organization, grant.Actor, device, target.HostKey, grant.Controller,
            (int)grant.Permissions, (long)grant.Expires);
        return command.ExecuteScalar() is true;
    });

    public void RevokeSession(string org, string actor, string id) => store.EnterpriseTransaction(tx =>
    {
        RequireAdmin(tx, org, actor);
        if (Execute(tx, "UPDATE enterprise_session_leases SET revoked = TRUE WHERE org = @p0 AND id = @p1", org, id) != 1)
            throw Missing();
        Record(tx, org, actor, "session_revoke", id);
        return true;
    });

    /// <summary>Unexpired leases, newest first; revoked ones stay listed until they expire.</summary>
    public List<SessionLease> ListSessions(string org, string actor, int limit, int offset) =>
        store.EnterpriseTransaction(tx =>
        {
            RequireAdmin(tx, org, actor);
            return Sessions(tx, "AND l.org = @p3", limit, offset, org);
        });

    /// <summary>Every organization's unexpired leases for the deployment console.</summary>
    public List<SessionLease> ListAllSessions(int limit) =>
        store.EnterpriseTransaction(tx => Sessions(tx, "", limit, 0));

    public void RevokeSessionAsDeploymentAdmin(string id) => store.EnterpriseTransaction(tx =>
    {
        string org = Query(tx, "UPDATE enterprise_session_leases SET revoked = TRUE WHERE id = @p0 RETURNING org",
            r => r.GetString(0), id).SingleOrDefault() ?? throw Missing();
        Record(tx, org, "deployment-admin", "session_revoke", id);
        return true;
    });

    private static List<SessionLease> Sessions(DbTransaction tx, string filter, int limit, int offset, params object[] extra) =>
        Query(tx, $"""
            SELECT l.id, o.name, COALESCE(u.email, l.actor), l.device, COALESCE(d.name, ''), l.permissions,
                   l.issued, l.expires, l.revoked
            FROM enterprise_session_leases l
            JOIN enterprise_organizations o ON o.id = l.org
            LEFT JOIN account_users u ON u.id = l.actor
            LEFT JOIN account_devices d ON d.device_id = l.device AND d.host_key = l.host_key
            WHERE l.expires > @p0 {filter}
            ORDER BY l.issued DESC, l.id
            LIMIT @p1 OFFSET @p2
            """, r => new SessionLease(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                (r.GetInt32(5) & (int)GrantPermission.Input) != 0 ? "control" : "view", r.GetInt64(6), r.GetInt64(7),
                r.GetBoolean(8)),
            [(long)Protocol.NowSeconds(), limit, offset, .. extra]);

    internal void PruneSessionLeases() => store.EnterpriseTransaction(tx =>
        Execute(tx, "DELETE FROM enterprise_session_leases WHERE expires <= @p0", (long)Protocol.NowSeconds()));

    public void RequireEnrollmentRole(string actor) => store.EnterpriseTransaction(tx =>
    {
        string org = Query(tx, "SELECT org FROM enterprise_members WHERE member = @p0", r => r.GetString(0), actor)
            .SingleOrDefault() ?? throw Forbidden();
        RequireAdmin(tx, org, actor);
        return true;
    });

    public void RequireOrganizationAdmin(string org, string actor) => store.EnterpriseTransaction(tx =>
    {
        RequireAdmin(tx, org, actor);
        return true;
    });

    public void RequireDeviceAdmin(string org, string actor, string device) =>
        store.EnterpriseTransaction(tx =>
        {
            RequireDeviceAdmin(tx, org, actor, device);
            return true;
        });

    private static void RequireDeviceAdmin(DbTransaction tx, string org, string actor, string device)
    {
        RequireAdmin(tx, org, actor);
        using var command = Command(tx, """
            SELECT EXISTS(SELECT 1 FROM account_devices d JOIN enterprise_members m ON m.member = d.user_id
              WHERE m.org = @p0 AND d.device_id = @p1)
            """, org, device);
        if (command.ExecuteScalar() is not true)
            throw Missing();
    }

    public bool RegisteredDevice(string device, byte[]? hostKey = null) => store.EnterpriseTransaction(tx =>
    {
        using var command = Command(tx, """
            SELECT EXISTS(SELECT 1 FROM account_devices d JOIN enterprise_members m ON m.member = d.user_id
              JOIN account_users u ON u.id = m.member AND u.status = 'active'
              WHERE d.device_id = @p0 AND (octet_length(@p1) = 0 OR d.host_key = @p1))
            """, device, hostKey ?? []);
        return command.ExecuteScalar() is true;
    });

    // ------------------------------------------------------------ join links

    public const long DefaultJoinLinkTtl = 7L * 24 * 3600;
    public const long MaxJoinLinkTtl = 90L * 24 * 3600;
    public const int MaxJoinLinkUses = 10_000;

    /// <summary>
    /// Issues a registration link. The token is only returned here; the database
    /// keeps its SHA-256 so a leaked backup cannot be replayed as a link. A link
    /// carries no control policy: the computer reports its own setting when it
    /// claims the link.
    /// </summary>
    public JoinLinkIssue CreateJoinLink(string org, string actor, string name, int maxUses, long ttlSeconds,
        bool adminKey = false) => store.EnterpriseTransaction(tx =>
    {
        RequireIssuer(tx, org, actor, adminKey);
        // A link only resolves while its owner is an active member, so a
        // deployment administrator who is not a member issues it on behalf of an
        // active organization administrator.
        string owner = adminKey ? LinkOwner(tx, org, actor) : actor;
        name = name.Trim();
        if (name.Length > AccountService.MaxNameLength)
            throw new AccountException(400, "bad_name", "Invalid name");
        maxUses = Math.Clamp(maxUses, 1, MaxJoinLinkUses);
        long now = (long)Protocol.NowSeconds();
        long ttl = Math.Clamp(ttlSeconds <= 0 ? DefaultJoinLinkTtl : ttlSeconds, 60, MaxJoinLinkTtl);
        string id = Guid.NewGuid().ToString("N");
        string token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=')
            .Replace('+', '-').Replace('/', '_');
        Execute(tx, """
            INSERT INTO enterprise_join_links(id, org, token_hash, name, created_by, created, expires, max_uses,
                uses, revoked)
            VALUES (@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p7,0,FALSE)
            """, id, org, AccountService.Sha256Hex(token), name, owner, now, now + ttl, maxUses);
        Record(tx, org, actor, "join_link_create", id);
        return new JoinLinkIssue(
            new JoinLink(id, org, name, owner, now, now + ttl, maxUses, 0, false), token);
    });

    /// <summary>
    /// Who owns a link the deployment administrator issues: the actor when it is
    /// an active member of the organization, otherwise an active organization
    /// administrator. Without one there is nobody to own the enrolled computers.
    /// </summary>
    private static string LinkOwner(DbTransaction tx, string org, string actor)
    {
        string? member = Query(tx, """
            SELECT m.member FROM enterprise_members m JOIN account_users u ON u.id = m.member
            WHERE m.org = @p0 AND m.member = @p1 AND u.status = 'active'
            """, r => r.GetString(0), org, actor).SingleOrDefault();
        if (member is not null)
            return member;
        return Query(tx, """
            SELECT m.member FROM enterprise_members m JOIN account_users u ON u.id = m.member
            WHERE m.org = @p0 AND m.role = 'admin' AND u.status = 'active'
            ORDER BY m.member LIMIT 1
            """, r => r.GetString(0), org).SingleOrDefault()
            ?? throw new AccountException(409, "no_organization_admin",
                "The organization has no active administrator to own the link");
    }

    public List<JoinLink> JoinLinks(string org, string actor, int limit, int offset) =>
        store.EnterpriseTransaction(tx =>
        {
            RequireAdmin(tx, org, actor);
            return Query(tx, """
                SELECT id, org, name, created_by, created, expires, max_uses, uses, revoked
                FROM enterprise_join_links WHERE org = @p0 ORDER BY created DESC, id LIMIT @p1 OFFSET @p2
                """, r => new JoinLink(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4),
                    r.GetInt64(5), r.GetInt32(6), r.GetInt32(7), r.GetBoolean(8)), org, limit, offset);
        });

    public void RevokeJoinLink(string org, string actor, string id, bool adminKey = false) =>
        store.EnterpriseTransaction(tx =>
        {
            RequireIssuer(tx, org, actor, adminKey);
            if (Execute(tx,
                    "UPDATE enterprise_join_links SET revoked = TRUE WHERE org = @p0 AND id = @p1 AND NOT revoked",
                    org, id) != 1)
                throw Missing();
            Record(tx, org, actor, "join_link_revoke", id);
            return true;
        });

    /// <summary>Every link of one organization for the deployment console.</summary>
    public List<JoinLink> JoinLinksFor(string org, int limit) => store.EnterpriseTransaction(tx =>
        Query(tx, """
            SELECT id, org, name, created_by, created, expires, max_uses, uses, revoked
            FROM enterprise_join_links WHERE org = @p0 ORDER BY created DESC, id LIMIT @p1
            """, r => new JoinLink(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4),
            r.GetInt64(5), r.GetInt32(6), r.GetInt32(7), r.GetBoolean(8)), org, limit));

    /// <summary>
    /// Looks a token up without consuming it, so a computer can show what it is
    /// about to join before it commits. A link whose owner left the organization
    /// or was disabled no longer resolves.
    /// </summary>
    public JoinTarget ResolveJoinLink(string token)
    {
        if (!ValidJoinToken(token))
            throw InvalidLink();
        return store.EnterpriseTransaction(tx => Query(tx, """
            SELECT l.id, l.org, o.name, l.created_by, l.name, l.expires
            FROM enterprise_join_links l
            JOIN enterprise_organizations o ON o.id = l.org
            JOIN enterprise_members m ON m.org = l.org AND m.member = l.created_by
            JOIN account_users u ON u.id = m.member AND u.status = 'active'
            WHERE l.token_hash = @p0 AND NOT l.revoked AND l.uses < l.max_uses AND l.expires > @p1
            """, r => new JoinTarget(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                r.GetInt64(5)), AccountService.Sha256Hex(token), (long)Protocol.NowSeconds())
            .SingleOrDefault() ?? throw InvalidLink());
    }

    /// <summary>
    /// Enrolls the calling computer through a link. The link's owner becomes the
    /// device owner, and the device takes the control policy the computer itself
    /// reports: whether this computer may control other computers is the host's
    /// own setting, not something a link hands out. An organization administrator
    /// can still change the policy afterwards.
    /// </summary>
    public JoinClaim ClaimJoinLink(AccountService account, string token, byte[] hostKey, string name, bool allowControl)
    {
        JoinTarget target = ResolveJoinLink(token);
        ReserveJoinUse(target.Id);
        AccountClaim claim;
        try
        {
            string deviceName = name.Trim();
            claim = account.ClaimDevice(target.CreatedBy, deviceName.Length > 0 ? deviceName : target.Name, hostKey,
                this);
        }
        catch
        {
            ReleaseJoinUse(target.Id);
            throw;
        }
        store.EnterpriseTransaction(tx =>
        {
            Execute(tx, """
                INSERT INTO enterprise_device_control(device, org, allow_control, updated)
                VALUES (@p0,@p1,@p2,@p3)
                ON CONFLICT (device) DO UPDATE SET allow_control = EXCLUDED.allow_control, updated = EXCLUDED.updated
                """, claim.DeviceId, target.Organization, allowControl, (long)Protocol.NowSeconds());
            Record(tx, target.Organization, target.CreatedBy, "join_link_claim", $"{target.Id}/{claim.DeviceId}");
            return true;
        });
        return new JoinClaim(claim, allowControl, target.OrganizationName);
    }

    public void SetDeviceControl(string org, string actor, string device, bool allow, bool adminKey = false) =>
        store.EnterpriseTransaction(tx =>
        {
            if (adminKey)
            {
                RequireOrganization(tx, org);
                using var command = Command(tx, """
                    SELECT EXISTS(SELECT 1 FROM account_devices d JOIN enterprise_members m ON m.member = d.user_id
                      WHERE m.org = @p0 AND d.device_id = @p1)
                    """, org, device);
                if (command.ExecuteScalar() is not true)
                    throw Missing();
            }
            else
            {
                RequireDeviceAdmin(tx, org, actor, device);
            }
            Execute(tx, """
                INSERT INTO enterprise_device_control(device, org, allow_control, updated)
                VALUES (@p0,@p1,@p2,@p3)
                ON CONFLICT (device) DO UPDATE SET allow_control = EXCLUDED.allow_control, updated = EXCLUDED.updated
                """, device, org, allow, (long)Protocol.NowSeconds());
            Record(tx, org, actor, allow ? "device_control_allow" : "device_control_deny", device);
            return true;
        });

    /// <summary>
    /// The control policy of one device. Devices without a policy row were
    /// enrolled before join links existed and keep being allowed to control.
    /// </summary>
    public DevicePolicy PolicyFor(string device) => store.EnterpriseTransaction(tx =>
    {
        using var command = Command(tx, """
            SELECT COALESCE(c.allow_control, TRUE),
                   COALESCE((SELECT o.name FROM enterprise_organizations o
                             JOIN enterprise_members m ON m.org = o.id
                             JOIN account_devices d ON d.user_id = m.member
                             WHERE d.device_id = @p0 LIMIT 1), '')
            FROM (SELECT 1) AS one
            LEFT JOIN enterprise_device_control c ON c.device = @p0
            """, device);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new DevicePolicy(reader.GetBoolean(0), reader.GetString(1)) : new DevicePolicy(true, "");
    });

    private void ReserveJoinUse(string id) => store.EnterpriseTransaction(tx =>
    {
        if (Execute(tx, """
                UPDATE enterprise_join_links SET uses = uses + 1
                WHERE id = @p0 AND NOT revoked AND uses < max_uses AND expires > @p1
                """, id, (long)Protocol.NowSeconds()) != 1)
            throw InvalidLink();
        return true;
    });

    private void ReleaseJoinUse(string id)
    {
        try
        {
            store.EnterpriseTransaction(tx =>
                Execute(tx, "UPDATE enterprise_join_links SET uses = uses - 1 WHERE id = @p0 AND uses > 0", id));
        }
        catch (Exception error)
        {
            // The caller is already reporting the claim failure; losing one use
            // of the link is better than replacing that error with this one.
            Log.Warn("join link use could not be released", ("link", id), ("error", error.Message));
        }
    }

    private static bool ValidJoinToken(string token) => token.Length == 43 &&
        token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static AccountException InvalidLink() =>
        new(404, "bad_join_link", "注册链接无效、已过期或已被撤销");

    public void RecordActor(string actor, string action, string target, bool admin = false) =>
        store.EnterpriseTransaction(tx =>
        {
            string org = Query(tx, "SELECT org FROM enterprise_members WHERE member = @p0", r => r.GetString(0), actor)
                .SingleOrDefault() ?? throw Forbidden();
            if (admin)
                RequireAdmin(tx, org, actor);
            Record(tx, org, actor, action, target);
            return true;
        });

    public List<OrganizationAudit> Audit(string org, string actor, int limit, int offset) =>
        store.EnterpriseTransaction(tx =>
        {
            RequireAdmin(tx, org, actor);
            return Query(tx, """
                SELECT id, time, actor, action, target FROM enterprise_audit WHERE org = @p0
                ORDER BY id DESC LIMIT @p1 OFFSET @p2
                """, r => new OrganizationAudit(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4)),
                org, limit, offset);
        });

    private static void Record(DbTransaction tx, string org, string actor, string action, string target) =>
        Execute(tx, "INSERT INTO enterprise_audit(org,time,actor,action,target) VALUES (@p0,@p1,@p2,@p3,@p4)",
            org, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), actor, action, target);
}
