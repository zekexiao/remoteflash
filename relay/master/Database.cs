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
    public DbSet<LeaderLeaseRow> LeaderLeases => Set<LeaderLeaseRow>();
    public DbSet<LoginMetricRow> LoginMetrics => Set<LoginMetricRow>();
    public DbSet<FileBatchRow> FileBatches => Set<FileBatchRow>();
    public DbSet<BillingMeterRow> BillingMeters => Set<BillingMeterRow>();
    public DbSet<SubscriptionDayRow> SubscriptionDays => Set<SubscriptionDayRow>();
    public DbSet<BillingStatementRow> BillingStatements => Set<BillingStatementRow>();
    public DbSet<BillingConfigRow> BillingConfigs => Set<BillingConfigRow>();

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
            entity.IndexerProperty<long>("file_bytes").HasDefaultValue(0L);
            entity.IndexerProperty<long>("file_reserved").HasDefaultValue(0L);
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

        builder.Entity<LeaderLeaseRow>(entity =>
        {
            entity.ToTable("rf_leader_lease",
                table => table.HasCheckConstraint("leader_lease_singleton", "singleton"));
            entity.HasKey(row => row.Singleton);
            entity.Property(row => row.Singleton).HasColumnName("singleton");
            entity.Property(row => row.Owner).HasColumnName("owner");
            entity.Property(row => row.Epoch).HasColumnName("epoch");
        });

        builder.Entity<LoginMetricRow>(entity =>
        {
            entity.ToTable("rf_login_metrics");
            entity.HasKey(row => row.Day);
            entity.Property(row => row.Day).HasColumnName("day");
            entity.Property(row => row.Failures).HasColumnName("failures");
            entity.Property(row => row.Blocks).HasColumnName("blocks");
        });

        builder.Entity<FileBatchRow>(entity =>
        {
            entity.ToTable("rf_file_batches");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasColumnName("id");
            entity.Property(row => row.Device).HasColumnName("device");
            entity.Property(row => row.Owner).HasColumnName("owner");
            entity.Property(row => row.Org).HasColumnName("org");
            entity.Property(row => row.Direction).HasColumnName("direction");
            entity.Property(row => row.State).HasColumnName("state");
            entity.Property(row => row.Declared).HasColumnName("declared");
            entity.Property(row => row.Bytes).HasColumnName("bytes");
            entity.Property(row => row.Opened).HasColumnName("opened");
            entity.Property(row => row.Updated).HasColumnName("updated");
            entity.Property(row => row.Closed).HasColumnName("closed");
            entity.HasIndex(row => new { row.Device, row.State }).HasDatabaseName("rf_file_batches_device");
        });

        builder.Entity<BillingMeterRow>(entity =>
        {
            entity.ToTable("rf_billing_meter");
            entity.HasKey(row => new { row.Actor, row.Org, row.Day, row.PlanId });
            entity.Property(row => row.Actor).HasColumnName("actor");
            entity.Property(row => row.Org).HasColumnName("org");
            entity.Property(row => row.Day).HasColumnName("day");
            entity.Property(row => row.PlanId).HasColumnName("plan_id");
            entity.Property(row => row.Seconds).HasColumnName("seconds");
            entity.Property(row => row.RelayBytes).HasColumnName("relay_bytes");
            entity.Property(row => row.FileBytes).HasColumnName("file_bytes");
        });

        builder.Entity<SubscriptionDayRow>(entity =>
        {
            entity.ToTable("rf_billing_subscription_days");
            entity.HasKey(row => new { row.UserId, row.Day });
            entity.Property(row => row.UserId).HasColumnName("user_id");
            entity.Property(row => row.Day).HasColumnName("day");
            entity.Property(row => row.PlanId).HasColumnName("plan_id");
        });

        builder.Entity<BillingStatementRow>(entity =>
        {
            entity.ToTable("rf_billing_statements");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasColumnName("id");
            entity.Property(row => row.UserId).HasColumnName("user_id");
            entity.Property(row => row.Org).HasColumnName("org");
            entity.Property(row => row.PeriodStart).HasColumnName("period_start");
            entity.Property(row => row.PeriodEnd).HasColumnName("period_end");
            entity.Property(row => row.Currency).HasColumnName("currency");
            entity.Property(row => row.AmountMicros).HasColumnName("amount_micros");
            entity.Property(row => row.Status).HasColumnName("status");
            entity.Property(row => row.ExternalRef).HasColumnName("external_ref");
            entity.Property(row => row.SettledAt).HasColumnName("settled_at");
            entity.Property(row => row.CreatedAt).HasColumnName("created_at");
            entity.Property(row => row.LinesJson).HasColumnName("lines_json");
            entity.HasIndex(row => new { row.UserId, row.PeriodStart, row.PeriodEnd }).IsUnique()
                .HasDatabaseName("rf_billing_statements_period");
            entity.HasIndex(row => new { row.Currency, row.ExternalRef }).IsUnique()
                .HasDatabaseName("rf_billing_statements_external");
        });

        builder.Entity<BillingConfigRow>(entity =>
        {
            entity.ToTable("rf_billing_config",
                table => table.HasCheckConstraint("billing_config_singleton", "singleton"));
            entity.HasKey(row => row.Singleton);
            entity.Property(row => row.Singleton).HasColumnName("singleton");
            entity.Property(row => row.Json).HasColumnName("json");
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

public sealed class LeaderLeaseRow
{
    public bool Singleton { get; set; }
    public string Owner { get; set; } = "";
    public long Epoch { get; set; }
}

public sealed class LoginMetricRow
{
    public long Day { get; set; }
    public long Failures { get; set; }
    public long Blocks { get; set; }
}

public sealed class FileBatchRow
{
    public string Id { get; set; } = "";
    public string Device { get; set; } = "";
    public string Owner { get; set; } = "";
    public string Org { get; set; } = "";
    public int Direction { get; set; }
    public int State { get; set; }
    public long Declared { get; set; }
    public long Bytes { get; set; }
    public long Opened { get; set; }
    public long Updated { get; set; }
    public long? Closed { get; set; }
}

public sealed class BillingMeterRow
{
    public string Actor { get; set; } = "";
    public string Org { get; set; } = "";
    public long Day { get; set; }
    public string PlanId { get; set; } = "";
    public long Seconds { get; set; }
    public long RelayBytes { get; set; }
    public long FileBytes { get; set; }
}

public sealed class SubscriptionDayRow
{
    public string UserId { get; set; } = "";
    public long Day { get; set; }
    public string PlanId { get; set; } = "";
}

public sealed class BillingStatementRow
{
    public string Id { get; set; } = "";
    public string UserId { get; set; } = "";
    public string Org { get; set; } = "";
    public long PeriodStart { get; set; }
    public long PeriodEnd { get; set; }
    public string Currency { get; set; } = "";
    public long AmountMicros { get; set; }
    public string Status { get; set; } = "open";
    public string? ExternalRef { get; set; }
    public long? SettledAt { get; set; }
    public long CreatedAt { get; set; }
    public string LinesJson { get; set; } = "[]";
}

public sealed class BillingConfigRow
{
    public bool Singleton { get; set; }
    public string Json { get; set; } = "";
}
