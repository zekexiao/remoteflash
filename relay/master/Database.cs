// EF Core model of the master database.
//
// PostgreSQL and SQLite share this one model. The column types that differ
// between them (bytea and BLOB, bigint and INTEGER, boolean and INTEGER) are
// mapped by the providers, and no property uses a dialect specific type, so
// every query in the master is plain LINQ that both providers translate.
//
// Two things stay outside the model because LINQ cannot express them: the
// lock that keeps a second master out of one database (Store) and the
// deployment marker that pins a database to one deployment id (DeploymentRow).
//
// Byte arrays are never compared inside a query. Equality on byte[] in an
// expression tree is reference equality in C#, and neither provider promises
// to translate it, so the callers load the candidate row and compare with
// SequenceEqual. The tables are small (one row per device, per lease), so the
// extra round trip costs nothing.

using Microsoft.EntityFrameworkCore;

namespace Remoteflash.Master;

public sealed class MasterDbContext(DbContextOptions<MasterDbContext> options) : DbContext(options)
{
    internal DbSet<AuthEntry> AuthEntries => Set<AuthEntry>();
    internal DbSet<PlanEntry> PlanEntries => Set<PlanEntry>();
    public DbSet<DeploymentRow> Deployments => Set<DeploymentRow>();
    public DbSet<HostBindingRow> HostBindings => Set<HostBindingRow>();
    public DbSet<ForwarderDrainRow> ForwarderDrains => Set<ForwarderDrainRow>();
    public DbSet<UserRow> Users => Set<UserRow>();
    public DbSet<SessionRow> Sessions => Set<SessionRow>();
    public DbSet<DeviceRow> Devices => Set<DeviceRow>();
    public DbSet<RevocationRow> Revocations => Set<RevocationRow>();
    public DbSet<AuditEventRow> AuditEvents => Set<AuditEventRow>();
    public DbSet<IdentityProviderRow> IdentityProviders => Set<IdentityProviderRow>();
    public DbSet<OrganizationRow> Organizations => Set<OrganizationRow>();
    public DbSet<MemberRow> Members => Set<MemberRow>();
    public DbSet<GroupRow> Groups => Set<GroupRow>();
    public DbSet<GroupMemberRow> GroupMembers => Set<GroupMemberRow>();
    public DbSet<DeviceAccessRow> DeviceAccess => Set<DeviceAccessRow>();
    public DbSet<OrganizationAuditRow> OrganizationAudits => Set<OrganizationAuditRow>();
    public DbSet<SessionLeaseRow> SessionLeases => Set<SessionLeaseRow>();
    public DbSet<JoinLinkRow> JoinLinks => Set<JoinLinkRow>();
    public DbSet<DeviceControlRow> DeviceControls => Set<DeviceControlRow>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        // ResourceService accesses these tables through SQL, not tracked entities.
        builder.SharedTypeEntity<Dictionary<string, object>>("rf_resource_usage", entity =>
        {
            entity.ToTable("rf_resource_usage");
            entity.IndexerProperty<string>("actor").IsRequired();
            entity.IndexerProperty<string>("org").IsRequired();
            entity.IndexerProperty<long>("day");
            entity.IndexerProperty<long>("seconds_used");
            entity.IndexerProperty<long>("relay_bytes");
            entity.IndexerProperty<long>("reserved");
            entity.HasKey("actor", "org", "day");
        });
        builder.SharedTypeEntity<Dictionary<string, object>>("rf_resource_deliveries", entity =>
        {
            entity.ToTable("rf_resource_deliveries");
            entity.IndexerProperty<string>("device").IsRequired();
            entity.IndexerProperty<string>("owner").IsRequired();
            entity.IndexerProperty<long>("revision");
            entity.IndexerProperty<long>("sent");
            entity.IndexerProperty<long?>("ack");
            entity.IndexerProperty<int?>("status");
            entity.HasKey("device");
        });
        builder.Entity<PlanEntry>(entity =>
        {
            entity.ToTable("plan_entries");
            entity.HasKey(row => row.Key);
            entity.Property(row => row.Key).HasColumnName("entry_key");
            entity.Property(row => row.Value).HasColumnName("entry_value");
        });
        builder.Entity<AuthEntry>(entity =>
        {
            entity.ToTable("auth_entries");
            entity.HasKey(row => row.Key);
            entity.Property(row => row.Key).HasColumnName("entry_key");
            entity.Property(row => row.Value).HasColumnName("entry_value");
            entity.Property(row => row.Expires).HasColumnName("expires");
        });
        builder.Entity<DeploymentRow>(entity =>
        {
            entity.ToTable("remoteflash_deployment", table => table.HasCheckConstraint("deployment_singleton", "singleton"));
            entity.HasKey(row => row.Singleton);
            entity.Property(row => row.Singleton).HasColumnName("singleton");
            entity.Property(row => row.Deployment).HasColumnName("deployment");
            entity.Property(row => row.SchemaVersion).HasColumnName("version");
        });

        builder.Entity<HostBindingRow>(entity =>
        {
            entity.ToTable("host_bindings");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasColumnName("id");
            entity.Property(row => row.HostKey).HasColumnName("host_key");
        });

        builder.Entity<ForwarderDrainRow>(entity =>
        {
            entity.ToTable("forwarder_drains");
            entity.HasKey(row => row.Endpoint);
            entity.Property(row => row.Endpoint).HasColumnName("endpoint");
        });

        builder.Entity<UserRow>(entity =>
        {
            entity.ToTable("account_users");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasColumnName("id");
            entity.Property(row => row.Email).HasColumnName("email");
            entity.Property(row => row.PasswordSalt).HasColumnName("password_salt");
            entity.Property(row => row.PasswordHash).HasColumnName("password_hash");
            entity.Property(row => row.PasswordIterations).HasColumnName("password_iterations");
            entity.Property(row => row.TenantId).HasColumnName("tenant_id");
            entity.Property(row => row.Plan).HasColumnName("plan");
            entity.Property(row => row.CreatedAt).HasColumnName("created_at");
            entity.Property(row => row.Status).HasColumnName("status");
            entity.HasIndex(row => row.Email).IsUnique().HasDatabaseName("account_users_email");
        });

        builder.Entity<SessionRow>(entity =>
        {
            entity.ToTable("account_sessions");
            entity.HasKey(row => row.TokenHash);
            entity.Property(row => row.TokenHash).HasColumnName("token_hash");
            entity.Property(row => row.UserId).HasColumnName("user_id");
            entity.Property(row => row.CreatedAt).HasColumnName("created_at");
            entity.Property(row => row.ExpiresAt).HasColumnName("expires_at");
            entity.HasIndex(row => row.UserId).HasDatabaseName("account_sessions_user");
        });

        builder.Entity<DeviceRow>(entity =>
        {
            entity.ToTable("account_devices");
            entity.HasKey(row => row.DeviceId);
            entity.Property(row => row.DeviceId).HasColumnName("device_id");
            entity.Property(row => row.HostKey).HasColumnName("host_key");
            entity.Property(row => row.UserId).HasColumnName("user_id");
            entity.Property(row => row.Name).HasColumnName("name");
            entity.Property(row => row.RefreshHash).HasColumnName("refresh_hash");
            entity.Property(row => row.CreatedAt).HasColumnName("created_at");
            entity.Property(row => row.LastSeen).HasColumnName("last_seen");
            entity.HasIndex(row => row.UserId).HasDatabaseName("account_devices_user");
        });

        builder.Entity<RevocationRow>(entity =>
        {
            entity.ToTable("account_revocations");
            entity.HasKey(row => new { row.Kind, row.Key });
            entity.Property(row => row.Kind).HasColumnName("kind");
            entity.Property(row => row.Key).HasColumnName("key");
            entity.Property(row => row.Cutoff).HasColumnName("cutoff");
        });

        builder.Entity<AuditEventRow>(entity =>
        {
            entity.ToTable("audit_events");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasColumnName("id").ValueGeneratedOnAdd();
            entity.Property(row => row.Time).HasColumnName("time");
            entity.Property(row => row.Kind).HasColumnName("kind");
            entity.Property(row => row.Actor).HasColumnName("actor");
            entity.Property(row => row.Detail).HasColumnName("detail");
            entity.Property(row => row.Remote).HasColumnName("remote");
        });

        builder.Entity<IdentityProviderRow>(entity =>
        {
            entity.ToTable("enterprise_identity_provider",
                table => table.HasCheckConstraint("identity_provider_singleton", "singleton"));
            entity.HasKey(row => row.Singleton);
            entity.Property(row => row.Singleton).HasColumnName("singleton");
            entity.Property(row => row.Issuer).HasColumnName("issuer");
            entity.Property(row => row.Client).HasColumnName("client");
        });

        builder.Entity<OrganizationRow>(entity =>
        {
            entity.ToTable("enterprise_organizations");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasColumnName("id");
            entity.Property(row => row.Name).HasColumnName("name");
        });

        builder.Entity<MemberRow>(entity =>
        {
            entity.ToTable("enterprise_members",
                table => table.HasCheckConstraint("enterprise_members_role", "role IN ('admin', 'member')"));
            entity.HasKey(row => new { row.Org, row.Member });
            entity.Property(row => row.Org).HasColumnName("org");
            entity.Property(row => row.Member).HasColumnName("member");
            entity.Property(row => row.Role).HasColumnName("role");
            entity.Property(row => row.OidcSubject).HasColumnName("oidc_subject");
            // An account belongs to exactly one organization, and one identity
            // provider subject belongs to at most one account.
            entity.HasIndex(row => row.Member).IsUnique().HasDatabaseName("enterprise_members_member");
            entity.HasIndex(row => row.OidcSubject).IsUnique().HasDatabaseName("enterprise_subject_unique");
            entity.HasOne<OrganizationRow>().WithMany().HasForeignKey(row => row.Org)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<GroupRow>(entity =>
        {
            entity.ToTable("enterprise_groups");
            entity.HasKey(row => new { row.Org, row.Id });
            entity.Property(row => row.Org).HasColumnName("org");
            entity.Property(row => row.Id).HasColumnName("id");
            entity.Property(row => row.Name).HasColumnName("name");
            entity.HasOne<OrganizationRow>().WithMany().HasForeignKey(row => row.Org)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<GroupMemberRow>(entity =>
        {
            entity.ToTable("enterprise_group_members");
            entity.HasKey(row => new { row.Org, row.GroupId, row.Member });
            entity.Property(row => row.Org).HasColumnName("org");
            entity.Property(row => row.GroupId).HasColumnName("group_id");
            entity.Property(row => row.Member).HasColumnName("member");
            entity.HasOne<GroupRow>().WithMany().HasForeignKey(row => new { row.Org, row.GroupId })
                .HasPrincipalKey(group => new { group.Org, group.Id }).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<MemberRow>().WithMany().HasForeignKey(row => new { row.Org, row.Member })
                .HasPrincipalKey(member => new { member.Org, member.Member }).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<DeviceAccessRow>(entity =>
        {
            entity.ToTable("enterprise_device_access",
                table => table.HasCheckConstraint("enterprise_device_access_permission",
                    "permission IN ('view', 'control')"));
            entity.HasKey(row => new { row.Org, row.GroupId, row.Device });
            entity.Property(row => row.Org).HasColumnName("org");
            entity.Property(row => row.GroupId).HasColumnName("group_id");
            entity.Property(row => row.Device).HasColumnName("device");
            entity.Property(row => row.HostKey).HasColumnName("host_key");
            entity.Property(row => row.Permission).HasColumnName("permission");
            entity.HasOne<GroupRow>().WithMany().HasForeignKey(row => new { row.Org, row.GroupId })
                .HasPrincipalKey(group => new { group.Org, group.Id }).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<OrganizationAuditRow>(entity =>
        {
            entity.ToTable("enterprise_audit");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasColumnName("id").ValueGeneratedOnAdd();
            entity.Property(row => row.Org).HasColumnName("org");
            entity.Property(row => row.Time).HasColumnName("time");
            entity.Property(row => row.Actor).HasColumnName("actor");
            entity.Property(row => row.Action).HasColumnName("action");
            entity.Property(row => row.Target).HasColumnName("target");
            entity.HasIndex(row => new { row.Org, row.Id }).IsDescending(false, true)
                .HasDatabaseName("enterprise_audit_org");
            entity.HasOne<OrganizationRow>().WithMany().HasForeignKey(row => row.Org)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<SessionLeaseRow>(entity =>
        {
            entity.ToTable("enterprise_session_leases");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasColumnName("id");
            entity.Property(row => row.Org).HasColumnName("org");
            entity.Property(row => row.Actor).HasColumnName("actor");
            entity.Property(row => row.Device).HasColumnName("device");
            entity.Property(row => row.HostKey).HasColumnName("host_key");
            entity.Property(row => row.Controller).HasColumnName("controller");
            entity.Property(row => row.Permissions).HasColumnName("permissions");
            entity.Property(row => row.Issued).HasColumnName("issued");
            entity.Property(row => row.BilledUntil).HasColumnName("billed_until");
            entity.Property(row => row.HostActive).HasColumnName("host_active");
            entity.Property(row => row.HostEnded).HasColumnName("host_ended");
            entity.Property(row => row.Expires).HasColumnName("expires");
            entity.Property(row => row.Revoked).HasColumnName("revoked");
            entity.HasIndex(row => row.Expires).HasDatabaseName("enterprise_session_leases_expiry");
            entity.HasOne<OrganizationRow>().WithMany().HasForeignKey(row => row.Org)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<JoinLinkRow>(entity =>
        {
            entity.ToTable("enterprise_join_links");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasColumnName("id");
            entity.Property(row => row.Org).HasColumnName("org");
            entity.Property(row => row.TokenHash).HasColumnName("token_hash");
            entity.Property(row => row.Name).HasColumnName("name");
            entity.Property(row => row.CreatedBy).HasColumnName("created_by");
            entity.Property(row => row.Created).HasColumnName("created");
            entity.Property(row => row.Expires).HasColumnName("expires");
            entity.Property(row => row.MaxUses).HasColumnName("max_uses");
            entity.Property(row => row.Uses).HasColumnName("uses");
            entity.Property(row => row.Revoked).HasColumnName("revoked");
            entity.HasIndex(row => row.TokenHash).IsUnique().HasDatabaseName("enterprise_join_links_token");
            entity.HasIndex(row => new { row.Org, row.Created }).IsDescending(false, true)
                .HasDatabaseName("enterprise_join_links_org");
            entity.HasOne<OrganizationRow>().WithMany().HasForeignKey(row => row.Org)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<DeviceControlRow>(entity =>
        {
            entity.ToTable("enterprise_device_control");
            entity.HasKey(row => row.Device);
            entity.Property(row => row.Device).HasColumnName("device");
            entity.Property(row => row.Org).HasColumnName("org");
            entity.Property(row => row.AllowControl).HasColumnName("allow_control");
            entity.Property(row => row.Updated).HasColumnName("updated");
            entity.HasOne<OrganizationRow>().WithMany().HasForeignKey(row => row.Org)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}

/// <summary>
/// The single row that says which deployment owns a database and which model
/// version created it. A database without it was not created by this master.
/// </summary>
public sealed class DeploymentRow
{
    public bool Singleton { get; set; }
    public string Deployment { get; set; } = "";
    public int SchemaVersion { get; set; }
}

public sealed class HostBindingRow
{
    public string Id { get; set; } = "";
    public byte[] HostKey { get; set; } = [];
}

public sealed class ForwarderDrainRow
{
    public string Endpoint { get; set; } = "";
}

public sealed class UserRow
{
    public string Id { get; set; } = "";
    public string Email { get; set; } = "";
    public byte[] PasswordSalt { get; set; } = [];
    public byte[] PasswordHash { get; set; } = [];
    public int PasswordIterations { get; set; }
    public byte[] TenantId { get; set; } = [];
    public string Plan { get; set; } = "";
    public long CreatedAt { get; set; }
    public string Status { get; set; } = "";
}

public sealed class SessionRow
{
    public string TokenHash { get; set; } = "";
    public string UserId { get; set; } = "";
    public long CreatedAt { get; set; }
    public long ExpiresAt { get; set; }
}

public sealed class DeviceRow
{
    public string DeviceId { get; set; } = "";
    public byte[] HostKey { get; set; } = [];
    public string UserId { get; set; } = "";
    public string Name { get; set; } = "";
    public string RefreshHash { get; set; } = "";
    public long CreatedAt { get; set; }
    public long LastSeen { get; set; }
}

public sealed class RevocationRow
{
    public string Kind { get; set; } = "";
    public string Key { get; set; } = "";
    public long Cutoff { get; set; }
}

public sealed class AuditEventRow
{
    public long Id { get; set; }
    public long Time { get; set; }
    public string Kind { get; set; } = "";
    public string Actor { get; set; } = "";
    public string Detail { get; set; } = "";
    public string Remote { get; set; } = "";
}

public sealed class IdentityProviderRow
{
    public bool Singleton { get; set; }
    public string Issuer { get; set; } = "";
    public string Client { get; set; } = "";
}

public sealed class OrganizationRow
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
}

public sealed class MemberRow
{
    public string Org { get; set; } = "";
    public string Member { get; set; } = "";
    public string Role { get; set; } = "";
    public string? OidcSubject { get; set; }
}

public sealed class GroupRow
{
    public string Org { get; set; } = "";
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
}

public sealed class GroupMemberRow
{
    public string Org { get; set; } = "";
    public string GroupId { get; set; } = "";
    public string Member { get; set; } = "";
}

public sealed class DeviceAccessRow
{
    public string Org { get; set; } = "";
    public string GroupId { get; set; } = "";
    public string Device { get; set; } = "";
    public byte[] HostKey { get; set; } = [];
    public string Permission { get; set; } = "";
}

public sealed class OrganizationAuditRow
{
    public long Id { get; set; }
    public string Org { get; set; } = "";
    public long Time { get; set; }
    public string Actor { get; set; } = "";
    public string Action { get; set; } = "";
    public string Target { get; set; } = "";
}

public sealed class SessionLeaseRow
{
    public string Id { get; set; } = "";
    public string Org { get; set; } = "";
    public string Actor { get; set; } = "";
    public string Device { get; set; } = "";
    public byte[] HostKey { get; set; } = [];
    public byte[] Controller { get; set; } = [];
    public int Permissions { get; set; }
    public long Issued { get; set; }
    // Longest signed deadline for this JTI, even after a shortened renewal.
    public long BilledUntil { get; set; }
    public bool HostActive { get; set; }
    public bool HostEnded { get; set; }
    public long Expires { get; set; }
    public bool Revoked { get; set; }
}

public sealed class JoinLinkRow
{
    public string Id { get; set; } = "";
    public string Org { get; set; } = "";
    public string TokenHash { get; set; } = "";
    public string Name { get; set; } = "";
    public string CreatedBy { get; set; } = "";
    public long Created { get; set; }
    public long Expires { get; set; }
    public int MaxUses { get; set; }
    public int Uses { get; set; }
    public bool Revoked { get; set; }
}

public sealed class DeviceControlRow
{
    public string Device { get; set; } = "";
    public string Org { get; set; } = "";
    public bool AllowControl { get; set; }
    public long Updated { get; set; }
}
