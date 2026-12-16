// Enterprise control plane: organizations, memberships, groups, device access,
// registration links, session leases and the organization audit trail.
//
// Every method runs inside one Store transaction. The public methods open one
// through the store; the internal static ones take the context of a
// transaction that is already running, so a new account and its membership
// commit together.
//
// The permission rules are the same on both backends. The device visibility
// query used to be one SQL statement with bool_or and CASE; here the rows are
// fetched with LINQ and the permission is folded in memory, because a
// portable aggregate would have to be written twice.

using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;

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
internal sealed record ManagedTarget(string Organization, byte[] HostKey, GrantPermission Permissions)
{
    internal ulong Expires { get; init; }
}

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
    internal static bool BindIdentityProvider(MasterDbContext db, string issuer, string client)
    {
        if (issuer.Length > 0 && !db.IdentityProviders.Any())
        {
            db.IdentityProviders.Add(new IdentityProviderRow { Singleton = true, Issuer = issuer, Client = client });
            db.Sessions.ExecuteDelete();
            db.SessionLeases.ExecuteUpdate(set => set.SetProperty(s => s.Revoked, true));
            return true;
        }
        if (db.IdentityProviders.Any(row => row.Issuer != issuer || row.Client != client))
        {
            throw new InvalidOperationException("Enterprise identity provider differs from the configured database");
        }
        return false;
    }

    private static AccountException Forbidden() => new(403, "forbidden", "No organization access");
    private static AccountException Missing() => new(404, "not_found", "Organization resource not found");

    private static void RequireAdmin(MasterDbContext db, string org, string actor)
    {
        bool admin = db.Members.Any(m => m.Org == org && m.Member == actor && m.Role == "admin") &&
                     db.Users.Any(u => u.Id == actor && u.Status == "active");
        if (!admin)
        {
            throw Forbidden();
        }
    }

    private static void RequireOrganization(MasterDbContext db, string org)
    {
        if (!db.Organizations.Any(o => o.Id == org))
        {
            throw Missing();
        }
    }

    /// <summary>
    /// An organization administrator acts on their own organization; the
    /// deployment administrator holds the master key and names the organization
    /// explicitly, so only the organization itself has to exist.
    /// </summary>
    private static void RequireIssuer(MasterDbContext db, string org, string actor, bool adminKey)
    {
        if (adminKey)
        {
            RequireOrganization(db, org);
        }
        else
        {
            RequireAdmin(db, org, actor);
        }
    }

    public Organization? OrganizationFor(string actor) => store.EnterpriseTransaction(db => OrganizationFor(db, actor));

    internal static Organization? OrganizationFor(MasterDbContext db, string actor)
    {
        var row = db.Members.AsNoTracking()
            .Where(m => m.Member == actor)
            .Join(db.Users.AsNoTracking().Where(u => u.Status == "active"), m => m.Member, u => u.Id, (m, u) => m)
            .Join(db.Organizations.AsNoTracking(), m => m.Org, o => o.Id, (m, o) => new { o.Id, o.Name })
            .SingleOrDefault();
        return row is null ? null : new Organization(row.Id, row.Name);
    }

    public List<Organization> Organizations() => store.EnterpriseTransaction(Organizations);

    internal static List<Organization> Organizations(MasterDbContext db) =>
        db.Organizations.AsNoTracking()
            .OrderBy(o => o.Id)
            .Select(o => new { o.Id, o.Name })
            .ToList()
            .Select(o => new Organization(o.Id, o.Name))
            .ToList();

    public Organization Bootstrap(string name, string actor, string subject = "") =>
        store.EnterpriseTransaction(db => Bootstrap(db, name, actor, subject));

    internal static Organization Bootstrap(MasterDbContext db, string name, string actor, string subject)
    {
        if (!AccountService.ValidUserId(actor))
        {
            throw Missing();
        }
        string org = Guid.NewGuid().ToString("N");
        db.Organizations.Add(new OrganizationRow { Id = org, Name = name });
        db.SaveChanges();
        if (!TryAddMember(db, org, actor, "admin"))
        {
            throw new AccountException(409, "cannot_assign_member", "Account missing or already assigned");
        }
        Record(db, org, "bootstrap", "organization_create", actor);
        if (subject.Length > 0)
        {
            SetSubject(db, org, "bootstrap", actor, subject);
        }
        return new Organization(org, name);
    }

    /// <summary>
    /// Adds one membership. False when the organization is unknown, the
    /// account is missing or disabled, or the account already belongs to an
    /// organization.
    /// </summary>
    private static bool TryAddMember(MasterDbContext db, string org, string member, string role)
    {
        if (db.Members.Any(m => m.Member == member) || !db.Organizations.Any(o => o.Id == org) ||
            !db.Users.Any(u => u.Id == member && u.Status == "active"))
        {
            return false;
        }
        db.Members.Add(new MemberRow { Org = org, Member = member, Role = role });
        db.SaveChanges();
        return true;
    }

    public string? AccountForSubject(string subject) => store.EnterpriseTransaction(db =>
        db.Members.AsNoTracking()
            .Where(m => m.OidcSubject == subject)
            .Join(db.Users.AsNoTracking().Where(u => u.Status == "active"), m => m.Member, u => u.Id, (m, u) => m.Member)
            .SingleOrDefault());

    internal static void AssignSubject(MasterDbContext db, string org, string actor, string member, string subject)
    {
        RequireAdmin(db, org, actor);
        SetSubject(db, org, actor, member, subject);
    }

    private static void SetSubject(MasterDbContext db, string org, string actor, string member, string subject)
    {
        if (subject.Length is < 1 or > 256 || subject.Any(char.IsControl))
        {
            throw new AccountException(400, "bad_subject", "Invalid identity provider subject");
        }
        MemberRow? row = db.Members.SingleOrDefault(m => m.Org == org && m.Member == member);
        if (row is null || row.OidcSubject is not null || db.Members.Any(m => m.OidcSubject == subject))
        {
            throw new AccountException(409, "subject_conflict", "Identity already assigned or member missing");
        }
        row.OidcSubject = subject;
        db.SaveChanges();
        Record(db, org, actor, "oidc_assign", member);
    }

    public List<OrganizationMember> Members(string org, string actor, int limit, int offset) =>
        store.EnterpriseTransaction(db =>
        {
            RequireAdmin(db, org, actor);
            return db.Members.AsNoTracking()
                .Where(m => m.Org == org)
                .Join(db.Users.AsNoTracking(), m => m.Member, u => u.Id, (m, u) => new { m.Member, u.Email, m.Role })
                .OrderBy(row => row.Member)
                .Skip(offset)
                .Take(limit)
                .ToList()
                .Select(row => new OrganizationMember(row.Member, row.Email, row.Role))
                .ToList();
        });

    internal static void SetRole(MasterDbContext db, string org, string actor, string member, string role)
    {
        RequireAdmin(db, org, actor);
        if (role is not ("admin" or "member") || !AccountService.ValidUserId(member) || member == actor)
        {
            throw new AccountException(400, "bad_role", "Invalid member or role");
        }
        MemberRow? row = db.Members.SingleOrDefault(m => m.Org == org && m.Member == member);
        if (row is null)
        {
            throw Missing();
        }
        row.Role = role;
        db.SaveChanges();
        RevokeLostLeases(db, org, actor: member);
        Record(db, org, actor, "role_set", member);
    }

    public void AddMember(string org, string actor, string member, string subject, bool bootstrap = false) =>
        store.EnterpriseTransaction(db => AddMember(db, org, actor, member, subject, bootstrap));

    internal static bool AddMember(MasterDbContext db, string org, string actor, string member, string subject,
        bool bootstrap = false)
    {
        if (!bootstrap)
        {
            RequireAdmin(db, org, actor);
        }
        if (!TryAddMember(db, org, member, "member"))
        {
            throw new AccountException(409, "cannot_assign_member", "Account missing or already assigned");
        }
        SetSubject(db, org, actor, member, subject);
        Record(db, org, actor, "member_add", member);
        return true;
    }

    internal static void AddPasswordMember(MasterDbContext db, string org, string member, string role)
    {
        if (role is not ("admin" or "member"))
        {
            throw new AccountException(400, "bad_role", "Invalid member role");
        }
        if (!db.Organizations.Any(o => o.Id == org))
        {
            throw Missing();
        }
        if (!TryAddMember(db, org, member, role))
        {
            throw new AccountException(409, "cannot_assign_member", "Account missing or already assigned");
        }
        Record(db, org, "bootstrap", "member_add", member);
    }

    public List<OrganizationGroup> Groups(string org, string actor, int limit, int offset) =>
        store.EnterpriseTransaction(db =>
        {
            RequireAdmin(db, org, actor);
            return db.Groups.AsNoTracking()
                .Where(g => g.Org == org)
                .OrderBy(g => g.Id)
                .Skip(offset)
                .Take(limit)
                .ToList()
                .Select(g => new OrganizationGroup(g.Id, g.Name))
                .ToList();
        });

    public OrganizationGroup CreateGroup(string org, string actor, string name) => store.EnterpriseTransaction(db =>
    {
        RequireAdmin(db, org, actor);
        string id = Guid.NewGuid().ToString("N");
        db.Groups.Add(new GroupRow { Org = org, Id = id, Name = name });
        db.SaveChanges();
        Record(db, org, actor, "group_create", id);
        return new OrganizationGroup(id, name);
    });

    public void SetGroupMember(string org, string actor, string group, string member, bool enabled)
    {
        var resources = ResourceService.For(store);
        lock (resources?.Gate ?? this)
        store.EnterpriseTransaction(db =>
        {
            RequireAdmin(db, org, actor);
            GroupMemberRow? row = db.GroupMembers.SingleOrDefault(x =>
                x.Org == org && x.GroupId == group && x.Member == member);
            if (enabled)
            {
                // The group and the member have to belong to the organization.
                if (!db.Groups.Any(g => g.Org == org && g.Id == group) ||
                    !db.Members.Any(m => m.Org == org && m.Member == member))
                {
                    throw Missing();
                }
                if (row is null)
                {
                    db.GroupMembers.Add(new GroupMemberRow { Org = org, GroupId = group, Member = member });
                    db.SaveChanges();
                }
            }
            else
            {
                if (row is null)
                {
                    throw Missing();
                }
                db.GroupMembers.Remove(row);
                db.SaveChanges();
            }
            RevokeLostLeases(db, org, actor: member);
            Record(db, org, actor, enabled ? "group_member_add" : "group_member_remove", $"{group}/{member}");
            return true;
        });
    }

    public void SetDeviceAccess(string org, string actor, string group, string device, string permission)
    {
        var resources = ResourceService.For(store);
        lock (resources?.Gate ?? this)
        store.EnterpriseTransaction(db =>
        {
            RequireAdmin(db, org, actor);
            if (permission is not ("view" or "control" or "none"))
            {
                throw new AccountException(400, "bad_permission", "Invalid permission");
            }
            if (permission == "none")
            {
                DeviceAccessRow? removed = db.DeviceAccess.SingleOrDefault(x =>
                    x.Org == org && x.GroupId == group && x.Device == device);
                if (removed is null)
                {
                    throw Missing();
                }
                db.DeviceAccess.Remove(removed);
                db.SaveChanges();
            }
            else
            {
                // The device has to be owned by a member of the organization.
                DeviceRow? owned = DeviceInOrganization(db, org, device);
                if (!db.Groups.Any(g => g.Org == org && g.Id == group) || owned is null)
                {
                    throw Missing();
                }
                DeviceAccessRow? row = db.DeviceAccess.SingleOrDefault(x =>
                    x.Org == org && x.GroupId == group && x.Device == device);
                if (row is null)
                {
                    resources?.CheckShare(db, owned.UserId, device, org);
                    db.DeviceAccess.Add(new DeviceAccessRow
                    {
                        Org = org,
                        GroupId = group,
                        Device = device,
                        HostKey = owned.HostKey,
                        Permission = permission,
                    });
                }
                else
                {
                    row.HostKey = owned.HostKey;
                    row.Permission = permission;
                }
                db.SaveChanges();
            }
            RevokeLostLeases(db, org, device: device);
            Record(db, org, actor, "device_access_" + permission, $"{group}/{device}");
            return true;
        });
    }

    /// <summary>The device row when a member of the organization owns it, else null.</summary>
    private static DeviceRow? DeviceInOrganization(MasterDbContext db, string org, string device)
    {
        DeviceRow? row = db.Devices.AsNoTracking().SingleOrDefault(d => d.DeviceId == device);
        if (row is null || !db.Members.Any(m => m.Org == org && m.Member == row.UserId))
        {
            return null;
        }
        return row;
    }

    public List<OrganizationDevice> Devices(string org, string actor, int limit, int offset) =>
        store.EnterpriseTransaction(db =>
        {
            RequireAdmin(db, org, actor);
            List<DeviceRow> devices = db.Devices.AsNoTracking()
                .Join(db.Members.AsNoTracking().Where(m => m.Org == org), d => d.UserId, m => m.Member, (d, m) => d)
                .OrderBy(d => d.DeviceId)
                .Skip(offset)
                .Take(limit)
                .ToList();
            List<string> ids = devices.Select(d => d.DeviceId).ToList();
            Dictionary<string, bool> controls = db.DeviceControls.AsNoTracking()
                .Where(c => ids.Contains(c.Device))
                .ToDictionary(c => c.Device, c => c.AllowControl);
            return devices
                .Select(d => new OrganizationDevice(d.DeviceId, d.Name, d.UserId, "control")
                {
                    AllowControl = controls.TryGetValue(d.DeviceId, out bool allow) ? allow : true,
                })
                .ToList();
        });

    /// <summary>One device of the actor's organization with the permission it has for the actor.</summary>
    private sealed record DeviceGrant(string DeviceId, string Name, string UserId, string Permission, string Org,
        byte[] HostKey);

    /// <summary>
    /// Every device of the actor's organization and what the actor may do with
    /// it: an organization administrator and the owner control it, everyone
    /// else gets what their groups grant. A grant only counts while it names
    /// the host key the device currently has.
    /// </summary>
    private static List<DeviceGrant> DeviceAccess(MasterDbContext db, string actor, string device)
    {
        MemberRow? membership = db.Members.AsNoTracking()
            .Where(m => m.Member == actor)
            .Join(db.Users.AsNoTracking().Where(u => u.Status == "active"), m => m.Member, u => u.Id, (m, u) => m)
            .SingleOrDefault();
        if (membership is null)
        {
            return [];
        }
        string org = membership.Org;
        List<DeviceRow> devices = db.Devices.AsNoTracking()
            .Join(db.Members.AsNoTracking().Where(m => m.Org == org), d => d.UserId, m => m.Member, (d, m) => d)
            .Join(db.Users.AsNoTracking().Where(u => u.Status == "active"), d => d.UserId, u => u.Id, (d, u) => d)
            .Where(d => device.Length == 0 || d.DeviceId == device)
            .OrderBy(d => d.DeviceId)
            .ToList();
        List<DeviceAccessRow> grants = db.GroupMembers.AsNoTracking()
            .Where(gm => gm.Org == org && gm.Member == actor)
            .Join(db.DeviceAccess.AsNoTracking(), gm => new { gm.Org, gm.GroupId },
                x => new { x.Org, x.GroupId }, (gm, x) => x)
            .ToList();

        var output = new List<DeviceGrant>(devices.Count);
        foreach (DeviceRow row in devices)
        {
            string permission;
            if (membership.Role == "admin" || row.UserId == actor)
            {
                permission = "control";
            }
            else
            {
                bool control = false, view = false;
                foreach (DeviceAccessRow grant in grants)
                {
                    if (grant.Device != row.DeviceId || !grant.HostKey.AsSpan().SequenceEqual(row.HostKey))
                    {
                        continue;
                    }
                    if (grant.Permission == "control")
                    {
                        control = true;
                    }
                    else if (grant.Permission == "view")
                    {
                        view = true;
                    }
                }
                permission = control ? "control" : view ? "view" : "";
            }
            output.Add(new DeviceGrant(row.DeviceId, row.Name, row.UserId, permission, org, row.HostKey));
        }
        return output;
    }

    public List<OrganizationDevice> VisibleDevices(string actor, string device = "") =>
        store.EnterpriseTransaction(db => DeviceAccess(db, actor, device)
            .Where(grant => grant.Permission.Length > 0)
            .Select(grant => new OrganizationDevice(grant.DeviceId, grant.Name, grant.UserId, grant.Permission))
            .ToList());

    internal byte[] IssueGrant(AccountService account, string deployment, string actor, string device, byte[] controller,
        string renewal = "")
    {
        if (!Protocol.ValidId(device) || controller.Length != Wire.IdentityKeySize)
        {
            throw new AccountException(400, "bad_grant_request", "Invalid device or controller public key");
        }
        lock (account.Resources.Gate)
        return store.EnterpriseTransaction<byte[]?>(db =>
        {
            ManagedTarget target = GrantTarget(db, actor, device) ?? throw Forbidden();
            ulong issued = Protocol.NowSeconds();
            long now = (long)issued, expires;
            string id = renewal.Length == 0 ? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)) : renewal;
            if (!AccountService.ValidUserId(id))
            {
                throw new AccountException(400, "bad_session", "Invalid session identifier");
            }
            if (renewal.Length == 0)
            {
                expires = account.Resources.Admit(db, actor, target.Organization, device, id, now, null);
                if (expires == 0) return null;
                db.SessionLeases.Add(new SessionLeaseRow
                {
                    Id = id,
                    Org = target.Organization,
                    Actor = actor,
                    Device = device,
                    HostKey = target.HostKey,
                    Controller = controller,
                    Permissions = (int)target.Permissions,
                    Issued = now,
                    Expires = expires,
                    BilledUntil = expires,
                });
                db.SaveChanges();
                Record(db, target.Organization, actor, "session_grant_issue", $"{device}/{id}");
            }
            else
            {
                SessionLeaseRow? lease = db.SessionLeases.SingleOrDefault(l => l.Id == id);
                if (lease is null || lease.Org != target.Organization || lease.Actor != actor ||
                    lease.Device != device || !lease.HostKey.AsSpan().SequenceEqual(target.HostKey) ||
                    !lease.Controller.AsSpan().SequenceEqual(controller) ||
                    lease.Permissions != (int)target.Permissions || lease.Revoked || lease.Expires <= now)
                {
                    throw Forbidden();
                }
                expires = account.Resources.Admit(db, actor, target.Organization, device, id, now, lease);
                if (expires == 0) return null;
                lease.Expires = expires;
                db.SaveChanges();
            }
            byte[] jti = Convert.FromHexString(id);
            byte[] signed = account.MakeSessionGrant(deployment, target with { Expires = (ulong)expires }, device, actor, issued, jti, controller);
            // The issuer and lease must agree exactly. Fail closed while a
            // parallel signing implementation is being integrated.
            if (System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(signed.AsSpan(151)) != (ulong)expires)
                throw new AccountException(503, "grant_deadline_mismatch", "Session grant deadline mismatch");
            return signed;
        }) ?? throw new AccountException(429, "resource_limit", "Session revoked or awaiting host termination");
    }

    private static ManagedTarget? GrantTarget(MasterDbContext db, string actor, string device)
    {
        DeviceGrant? grant = DeviceAccess(db, actor, device).SingleOrDefault();
        if (grant is null)
        {
            return null;
        }
        GrantPermission permissions = grant.Permission switch
        {
            "view" => GrantPermission.View,
            "control" => GrantPermission.View | GrantPermission.Input | GrantPermission.Clipboard | GrantPermission.File,
            _ => 0,
        };
        return permissions == 0 ? null : new ManagedTarget(grant.Org, grant.HostKey, permissions);
    }

    /// <summary>
    /// Revokes unexpired leases whose effective grant target no longer matches
    /// the organization, host key or exact permissions they were issued for.
    /// Runs inside the same transaction as the access change, so restoring a
    /// permission immediately afterwards cannot revive an old lease, while a
    /// lease still backed by another source keeps working. Revoked rows stay
    /// until their existing billed lifetime elapses so the host receives the
    /// normal session revocation notification.
    /// </summary>
    private static int RevokeLostLeases(MasterDbContext db, string org, string? actor = null, string? device = null)
    {
        long now = (long)Protocol.NowSeconds();
        List<SessionLeaseRow> leases = db.SessionLeases
            .Where(l => l.Org == org && !l.Revoked && l.Expires > now)
            .Where(l => actor == null || l.Actor == actor)
            .Where(l => device == null || l.Device == device)
            .ToList();
        int revoked = 0;
        foreach (SessionLeaseRow lease in leases)
        {
            ManagedTarget? target = GrantTarget(db, lease.Actor, lease.Device);
            if (target is not null && target.Organization == lease.Org &&
                target.HostKey.AsSpan().SequenceEqual(lease.HostKey) &&
                target.Permissions == (GrantPermission)lease.Permissions)
            {
                continue;
            }
            lease.Revoked = true;
            revoked++;
        }
        return revoked;
    }

    internal bool MayUseGrant(SessionGrant.Claims grant, string device) => store.EnterpriseTransaction(db =>
    {
        ManagedTarget? target = GrantTarget(db, grant.Actor, device);
        if (target is null || target.Organization != grant.Organization || target.Permissions != grant.Permissions ||
            !SHA256.HashData(target.HostKey).AsSpan().SequenceEqual(grant.HostHash))
        {
            return false;
        }
        SessionLeaseRow? lease = db.SessionLeases.AsNoTracking().SingleOrDefault(l => l.Id == grant.Id);
        return lease is not null && lease.Org == grant.Organization && lease.Actor == grant.Actor &&
               lease.Device == device && lease.HostKey.AsSpan().SequenceEqual(target.HostKey) &&
               lease.Controller.AsSpan().SequenceEqual(grant.Controller) &&
               lease.Permissions == (int)grant.Permissions && !lease.Revoked &&
               lease.Expires >= (long)grant.Expires;
    });

    public void RevokeSession(string org, string actor, string id) => store.EnterpriseTransaction(db =>
    {
        RequireAdmin(db, org, actor);
        SessionLeaseRow? lease = db.SessionLeases.SingleOrDefault(l => l.Org == org && l.Id == id);
        if (lease is null)
        {
            throw Missing();
        }
        lease.Revoked = true;
        db.SaveChanges();
        Record(db, org, actor, "session_revoke", id);
        return true;
    });

    /// <summary>Unexpired leases, newest first; revoked ones stay listed until they expire.</summary>
    public List<SessionLease> ListSessions(string org, string actor, int limit, int offset) =>
        store.EnterpriseTransaction(db =>
        {
            RequireAdmin(db, org, actor);
            return Sessions(db, org, limit, offset);
        });

    /// <summary>Every organization's unexpired leases for the deployment console.</summary>
    public List<SessionLease> ListAllSessions(int limit) =>
        store.EnterpriseTransaction(db => Sessions(db, null, limit, 0));

    public void RevokeSessionAsDeploymentAdmin(string id) => store.EnterpriseTransaction(db =>
    {
        SessionLeaseRow? lease = db.SessionLeases.SingleOrDefault(l => l.Id == id);
        if (lease is null)
        {
            throw Missing();
        }
        lease.Revoked = true;
        db.SaveChanges();
        Record(db, lease.Org, "deployment-admin", "session_revoke", id);
        return true;
    });

    private static List<SessionLease> Sessions(MasterDbContext db, string? org, int limit, int offset)
    {
        long now = (long)Protocol.NowSeconds();
        List<SessionLeaseRow> leases = db.SessionLeases.AsNoTracking()
            .Where(l => l.Expires > now)
            .Where(l => org == null || l.Org == org)
            .OrderByDescending(l => l.Issued)
            .ThenBy(l => l.Id)
            .Skip(offset)
            .Take(limit)
            .ToList();
        if (leases.Count == 0)
        {
            return [];
        }
        List<string> orgIds = leases.Select(l => l.Org).Distinct().ToList();
        List<string> actors = leases.Select(l => l.Actor).Distinct().ToList();
        List<string> deviceIds = leases.Select(l => l.Device).Distinct().ToList();
        Dictionary<string, string> organizations = db.Organizations.AsNoTracking()
            .Where(o => orgIds.Contains(o.Id))
            .ToDictionary(o => o.Id, o => o.Name);
        Dictionary<string, string> emails = db.Users.AsNoTracking()
            .Where(u => actors.Contains(u.Id))
            .ToDictionary(u => u.Id, u => u.Email);
        List<DeviceRow> devices = db.Devices.AsNoTracking().Where(d => deviceIds.Contains(d.DeviceId)).ToList();

        return leases.Select(lease =>
        {
            // A lease names the host key it was issued for, so the device name
            // is only shown while the device still has that key.
            string deviceName = devices
                .Where(d => d.DeviceId == lease.Device && d.HostKey.AsSpan().SequenceEqual(lease.HostKey))
                .Select(d => d.Name)
                .FirstOrDefault() ?? "";
            return new SessionLease(lease.Id, organizations.GetValueOrDefault(lease.Org, ""),
                emails.GetValueOrDefault(lease.Actor, lease.Actor), lease.Device, deviceName,
                (lease.Permissions & (int)GrantPermission.Input) != 0 ? "control" : "view", lease.Issued, lease.Expires,
                lease.Revoked);
        }).ToList();
    }

    internal void PruneSessionLeases() => store.EnterpriseTransaction(db =>
        db.SessionLeases.Where(l => l.Expires <= (long)Protocol.NowSeconds() && l.BilledUntil <= (long)Protocol.NowSeconds()).ExecuteDelete());

    public void RequireEnrollmentRole(string actor) => store.EnterpriseTransaction(db =>
    {
        string org = db.Members.AsNoTracking()
            .Where(m => m.Member == actor)
            .Select(m => m.Org)
            .SingleOrDefault() ?? throw Forbidden();
        RequireAdmin(db, org, actor);
        return true;
    });

    public void RequireOrganizationAdmin(string org, string actor) => store.EnterpriseTransaction(db =>
    {
        RequireAdmin(db, org, actor);
        return true;
    });

    public void RequireDeviceAdmin(string org, string actor, string device) =>
        store.EnterpriseTransaction(db =>
        {
            RequireDeviceAdmin(db, org, actor, device);
            return true;
        });

    private static void RequireDeviceAdmin(MasterDbContext db, string org, string actor, string device)
    {
        RequireAdmin(db, org, actor);
        if (DeviceInOrganization(db, org, device) is null)
        {
            throw Missing();
        }
    }

    public bool RegisteredDevice(string device, byte[]? hostKey = null) => store.EnterpriseTransaction(db =>
    {
        DeviceRow? row = db.Devices.AsNoTracking().SingleOrDefault(d => d.DeviceId == device);
        if (row is null)
        {
            return false;
        }
        bool active = db.Members.Any(m => m.Member == row.UserId) &&
                      db.Users.Any(u => u.Id == row.UserId && u.Status == "active");
        if (!active)
        {
            return false;
        }
        return hostKey is null || hostKey.Length == 0 || row.HostKey.AsSpan().SequenceEqual(hostKey);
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
        bool adminKey = false) => store.EnterpriseTransaction(db =>
    {
        RequireIssuer(db, org, actor, adminKey);
        // A link only resolves while its owner is an active member, so a
        // deployment administrator who is not a member issues it on behalf of an
        // active organization administrator.
        string owner = adminKey ? LinkOwner(db, org, actor) : actor;
        name = name.Trim();
        if (name.Length > AccountService.MaxNameLength)
        {
            throw new AccountException(400, "bad_name", "Invalid name");
        }
        maxUses = Math.Clamp(maxUses, 1, MaxJoinLinkUses);
        long now = (long)Protocol.NowSeconds();
        long ttl = Math.Clamp(ttlSeconds <= 0 ? DefaultJoinLinkTtl : ttlSeconds, 60, MaxJoinLinkTtl);
        string id = Guid.NewGuid().ToString("N");
        string token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=')
            .Replace('+', '-').Replace('/', '_');
        db.JoinLinks.Add(new JoinLinkRow
        {
            Id = id,
            Org = org,
            TokenHash = AccountService.Sha256Hex(token),
            Name = name,
            CreatedBy = owner,
            Created = now,
            Expires = now + ttl,
            MaxUses = maxUses,
        });
        db.SaveChanges();
        Record(db, org, actor, "join_link_create", id);
        return new JoinLinkIssue(
            new JoinLink(id, org, name, owner, now, now + ttl, maxUses, 0, false), token);
    });

    /// <summary>
    /// Who owns a link the deployment administrator issues: the actor when it is
    /// an active member of the organization, otherwise an active organization
    /// administrator. Without one there is nobody to own the enrolled computers.
    /// </summary>
    private static string LinkOwner(MasterDbContext db, string org, string actor)
    {
        if (db.Members.Any(m => m.Org == org && m.Member == actor) &&
            db.Users.Any(u => u.Id == actor && u.Status == "active"))
        {
            return actor;
        }
        return db.Members.AsNoTracking()
                   .Where(m => m.Org == org && m.Role == "admin")
                   .Join(db.Users.AsNoTracking().Where(u => u.Status == "active"), m => m.Member, u => u.Id,
                       (m, u) => m.Member)
                   .OrderBy(member => member)
                   .FirstOrDefault()
               ?? throw new AccountException(409, "no_organization_admin",
                   "The organization has no active administrator to own the link");
    }

    public List<JoinLink> JoinLinks(string org, string actor, int limit, int offset) =>
        store.EnterpriseTransaction(db =>
        {
            RequireAdmin(db, org, actor);
            return JoinLinkRows(db, org, limit, offset);
        });

    public void RevokeJoinLink(string org, string actor, string id, bool adminKey = false) =>
        store.EnterpriseTransaction(db =>
        {
            RequireIssuer(db, org, actor, adminKey);
            JoinLinkRow? link = db.JoinLinks.SingleOrDefault(l => l.Org == org && l.Id == id && !l.Revoked);
            if (link is null)
            {
                throw Missing();
            }
            link.Revoked = true;
            db.SaveChanges();
            Record(db, org, actor, "join_link_revoke", id);
            return true;
        });

    /// <summary>Every link of one organization for the deployment console.</summary>
    public List<JoinLink> JoinLinksFor(string org, int limit) =>
        store.EnterpriseTransaction(db => JoinLinkRows(db, org, limit, 0));

    private static List<JoinLink> JoinLinkRows(MasterDbContext db, string org, int limit, int offset) =>
        db.JoinLinks.AsNoTracking()
            .Where(l => l.Org == org)
            .OrderByDescending(l => l.Created)
            .ThenBy(l => l.Id)
            .Skip(offset)
            .Take(limit)
            .ToList()
            .Select(l => new JoinLink(l.Id, l.Org, l.Name, l.CreatedBy, l.Created, l.Expires, l.MaxUses, l.Uses,
                l.Revoked))
            .ToList();

    /// <summary>
    /// Looks a token up without consuming it, so a computer can show what it is
    /// about to join before it commits. A link whose owner left the organization
    /// or was disabled no longer resolves.
    /// </summary>
    public JoinTarget ResolveJoinLink(string token)
    {
        if (!ValidJoinToken(token))
        {
            throw InvalidLink();
        }
        return store.EnterpriseTransaction(db =>
        {
            string hash = AccountService.Sha256Hex(token);
            long now = (long)Protocol.NowSeconds();
            JoinLinkRow? link = db.JoinLinks.AsNoTracking().SingleOrDefault(l =>
                l.TokenHash == hash && !l.Revoked && l.Uses < l.MaxUses && l.Expires > now);
            if (link is null)
            {
                throw InvalidLink();
            }
            string? organization = db.Organizations.AsNoTracking()
                .Where(o => o.Id == link.Org)
                .Select(o => o.Name)
                .SingleOrDefault();
            bool ownerActive = db.Members.Any(m => m.Org == link.Org && m.Member == link.CreatedBy) &&
                               db.Users.Any(u => u.Id == link.CreatedBy && u.Status == "active");
            if (organization is null || !ownerActive)
            {
                throw InvalidLink();
            }
            return new JoinTarget(link.Id, link.Org, organization, link.CreatedBy, link.Name, link.Expires);
        });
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
        store.EnterpriseTransaction(db =>
        {
            SetControl(db, claim.DeviceId, target.Organization, allowControl);
            Record(db, target.Organization, target.CreatedBy, "join_link_claim", $"{target.Id}/{claim.DeviceId}");
            return true;
        });
        return new JoinClaim(claim, allowControl, target.OrganizationName);
    }

    public void SetDeviceControl(string org, string actor, string device, bool allow, bool adminKey = false) =>
        store.EnterpriseTransaction(db =>
        {
            if (adminKey)
            {
                RequireOrganization(db, org);
                if (DeviceInOrganization(db, org, device) is null)
                {
                    throw Missing();
                }
            }
            else
            {
                RequireDeviceAdmin(db, org, actor, device);
            }
            SetControl(db, device, org, allow);
            Record(db, org, actor, allow ? "device_control_allow" : "device_control_deny", device);
            return true;
        });

    /// <summary>
    /// Writes the control policy of one device. A policy row that already
    /// exists keeps the organization it was created under.
    /// </summary>
    private static void SetControl(MasterDbContext db, string device, string org, bool allow)
    {
        DeviceControlRow? row = db.DeviceControls.SingleOrDefault(c => c.Device == device);
        long now = (long)Protocol.NowSeconds();
        if (row is null)
        {
            db.DeviceControls.Add(new DeviceControlRow
            {
                Device = device,
                Org = org,
                AllowControl = allow,
                Updated = now,
            });
        }
        else
        {
            row.AllowControl = allow;
            row.Updated = now;
        }
        db.SaveChanges();
    }

    /// <summary>
    /// The control policy of one device. Devices without a policy row were
    /// enrolled before join links existed and keep being allowed to control.
    /// </summary>
    public DevicePolicy PolicyFor(string device) => store.EnterpriseTransaction(db =>
    {
        DeviceControlRow? control = db.DeviceControls.AsNoTracking().SingleOrDefault(c => c.Device == device);
        string? owner = db.Devices.AsNoTracking()
            .Where(d => d.DeviceId == device)
            .Select(d => d.UserId)
            .SingleOrDefault();
        string organization = owner is null
            ? ""
            : db.Members.AsNoTracking()
                .Where(m => m.Member == owner)
                .Join(db.Organizations.AsNoTracking(), m => m.Org, o => o.Id, (m, o) => o.Name)
                .FirstOrDefault() ?? "";
        return new DevicePolicy(control?.AllowControl ?? true, organization);
    });

    private void ReserveJoinUse(string id) => store.EnterpriseTransaction(db =>
    {
        JoinLinkRow? link = db.JoinLinks.SingleOrDefault(l => l.Id == id);
        if (link is null || link.Revoked || link.Uses >= link.MaxUses || link.Expires <= (long)Protocol.NowSeconds())
        {
            throw InvalidLink();
        }
        link.Uses++;
        db.SaveChanges();
        return true;
    });

    private void ReleaseJoinUse(string id)
    {
        try
        {
            store.EnterpriseTransaction(db =>
            {
                JoinLinkRow? link = db.JoinLinks.SingleOrDefault(l => l.Id == id);
                if (link is not null && link.Uses > 0)
                {
                    link.Uses--;
                    db.SaveChanges();
                }
                return true;
            });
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
        store.EnterpriseTransaction(db =>
        {
            string org = db.Members.AsNoTracking()
                .Where(m => m.Member == actor)
                .Select(m => m.Org)
                .SingleOrDefault() ?? throw Forbidden();
            if (admin)
            {
                RequireAdmin(db, org, actor);
            }
            Record(db, org, actor, action, target);
            return true;
        });

    public List<OrganizationAudit> Audit(string org, string actor, int limit, int offset) =>
        store.EnterpriseTransaction(db =>
        {
            RequireAdmin(db, org, actor);
            return db.OrganizationAudits.AsNoTracking()
                .Where(a => a.Org == org)
                .OrderByDescending(a => a.Id)
                .Skip(offset)
                .Take(limit)
                .ToList()
                .Select(a => new OrganizationAudit(a.Id, a.Time, a.Actor, a.Action, a.Target))
                .ToList();
        });

    private static void Record(MasterDbContext db, string org, string actor, string action, string target)
    {
        db.OrganizationAudits.Add(new OrganizationAuditRow
        {
            Org = org,
            Time = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Actor = actor,
            Action = action,
            Target = target,
        });
        db.SaveChanges();
    }
}
