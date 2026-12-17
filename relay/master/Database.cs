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


using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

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
        Table<PlanEntry>(builder, "plan_entries", row => row.Key);
        Table<AuthEntry>(builder, "auth_entries", row => row.Key);
        Table<DeploymentRow>(builder, "remoteflash_deployment", row => row.Singleton,
            "deployment_singleton", "singleton");
        Table<HostBindingRow>(builder, "host_bindings", row => row.Id);
        Table<ForwarderDrainRow>(builder, "forwarder_drains", row => row.Endpoint);
        Table<UserRow>(builder, "account_users", row => row.Id)
            .HasIndex(row => row.Email).IsUnique().HasDatabaseName("account_users_email");
        Table<SessionRow>(builder, "account_sessions", row => row.TokenHash)
            .HasIndex(row => row.UserId).HasDatabaseName("account_sessions_user");
        Table<DeviceRow>(builder, "account_devices", row => row.DeviceId)
            .HasIndex(row => row.UserId).HasDatabaseName("account_devices_user");
        Table<RevocationRow>(builder, "account_revocations", row => new { row.Kind, row.Key });
        Table<AuditEventRow>(builder, "audit_events", row => row.Id).Property(row => row.Id).ValueGeneratedOnAdd();
        Table<IdentityProviderRow>(builder, "enterprise_identity_provider", row => row.Singleton,
            "identity_provider_singleton", "singleton");
        Table<OrganizationRow>(builder, "enterprise_organizations", row => row.Id);
        var members = Table<MemberRow>(builder, "enterprise_members", row => new { row.Org, row.Member },
            "enterprise_members_role", "role IN ('admin', 'member')");
        // An account belongs to exactly one organization, and one identity
        // provider subject belongs to at most one account.
        members.HasIndex(row => row.Member).IsUnique().HasDatabaseName("enterprise_members_member");
        members.HasIndex(row => row.OidcSubject).IsUnique().HasDatabaseName("enterprise_subject_unique");
        members.HasOne<OrganizationRow>().WithMany().HasForeignKey(row => row.Org).OnDelete(DeleteBehavior.Restrict);
        Table<GroupRow>(builder, "enterprise_groups", row => new { row.Org, row.Id })
            .HasOne<OrganizationRow>().WithMany().HasForeignKey(row => row.Org).OnDelete(DeleteBehavior.Restrict);
        var groupMembers = Table<GroupMemberRow>(builder, "enterprise_group_members",
            row => new { row.Org, row.GroupId, row.Member });
        groupMembers.HasOne<GroupRow>().WithMany().HasForeignKey(row => new { row.Org, row.GroupId })
            .HasPrincipalKey(group => new { group.Org, group.Id }).OnDelete(DeleteBehavior.Cascade);
        groupMembers.HasOne<MemberRow>().WithMany().HasForeignKey(row => new { row.Org, row.Member })
            .HasPrincipalKey(member => new { member.Org, member.Member }).OnDelete(DeleteBehavior.Cascade);
        Table<DeviceAccessRow>(builder, "enterprise_device_access", row => new { row.Org, row.GroupId, row.Device },
            "enterprise_device_access_permission", "permission IN ('view', 'control')")
            .HasOne<GroupRow>().WithMany().HasForeignKey(row => new { row.Org, row.GroupId })
            .HasPrincipalKey(group => new { group.Org, group.Id }).OnDelete(DeleteBehavior.Cascade);
        Table<OrganizationAuditRow>(builder, "enterprise_audit", row => row.Id).Property(row => row.Id).ValueGeneratedOnAdd();
        builder.Entity<OrganizationAuditRow>().HasIndex(row => new { row.Org, row.Id }).IsDescending(false, true)
            .HasDatabaseName("enterprise_audit_org");
        builder.Entity<OrganizationAuditRow>().HasOne<OrganizationRow>().WithMany()
            .HasForeignKey(row => row.Org).OnDelete(DeleteBehavior.Restrict);
        var leases = Table<SessionLeaseRow>(builder, "enterprise_session_leases", row => row.Id);
        leases.HasIndex(row => row.Expires).HasDatabaseName("enterprise_session_leases_expiry");
        leases.HasOne<OrganizationRow>().WithMany().HasForeignKey(row => row.Org).OnDelete(DeleteBehavior.Restrict);
        var links = Table<JoinLinkRow>(builder, "enterprise_join_links", row => row.Id);
        links.HasIndex(row => row.TokenHash).IsUnique().HasDatabaseName("enterprise_join_links_token");
        links.HasIndex(row => new { row.Org, row.Created }).IsDescending(false, true)
            .HasDatabaseName("enterprise_join_links_org");
        links.HasOne<OrganizationRow>().WithMany().HasForeignKey(row => row.Org).OnDelete(DeleteBehavior.Restrict);
        Table<DeviceControlRow>(builder, "enterprise_device_control", row => row.Device)
            .HasOne<OrganizationRow>().WithMany().HasForeignKey(row => row.Org).OnDelete(DeleteBehavior.Restrict);
        Table<LeaderLeaseRow>(builder, "rf_leader_lease", row => row.Singleton, "leader_lease_singleton", "singleton");
        Table<LoginMetricRow>(builder, "rf_login_metrics", row => row.Day);
        Table<FileBatchRow>(builder, "rf_file_batches", row => row.Id)
            .HasIndex(row => new { row.Device, row.State }).HasDatabaseName("rf_file_batches_device");
        Table<BillingMeterRow>(builder, "rf_billing_meter", row => new { row.Actor, row.Org, row.Day, row.PlanId });
        Table<SubscriptionDayRow>(builder, "rf_billing_subscription_days", row => new { row.UserId, row.Day });
        var statements = Table<BillingStatementRow>(builder, "rf_billing_statements", row => row.Id);
        statements.HasIndex(row => new { row.UserId, row.PeriodStart, row.PeriodEnd }).IsUnique()
            .HasDatabaseName("rf_billing_statements_period");
        statements.HasIndex(row => new { row.Currency, row.ExternalRef }).IsUnique()
            .HasDatabaseName("rf_billing_statements_external");
        Table<BillingConfigRow>(builder, "rf_billing_config", row => row.Singleton, "billing_config_singleton", "singleton");

        // Every column is the snake_case form of its property, with the few
        // legacy names below. Checking the model here keeps both providers and
        // existing databases on the same fixed schema.
        var entities = builder.Model.GetEntityTypes()
            .Select(entity => (entity.ClrType, entity.IsPropertyBag,
                Props: entity.GetProperties().Select(property => property.Name).ToList()))
            .ToList();
        foreach (var (clrType, isPropertyBag, props) in entities)
        {
            if (isPropertyBag) continue;
            foreach (string property in props)
            {
                string column = (clrType.Name, property) switch
                {
                    (nameof(DeploymentRow), nameof(DeploymentRow.SchemaVersion)) => "version",
                    (nameof(PlanEntry), "Key") => "entry_key",
                    (nameof(PlanEntry), "Value") => "entry_value",
                    (nameof(AuthEntry), "Key") => "entry_key",
                    (nameof(AuthEntry), "Value") => "entry_value",
                    _ => Snake(property),
                };
                builder.Entity(clrType).Property(property).HasColumnName(column);
            }
        }
    }

    private static EntityTypeBuilder<T> Table<T>(ModelBuilder builder, string table,
        Expression<Func<T, object?>> key, string? checkName = null, string? checkSql = null) where T : class
    {
        EntityTypeBuilder<T> entity = builder.Entity<T>();
        if (checkName is null) entity.ToTable(table);
        else entity.ToTable(table, t => t.HasCheckConstraint(checkName, checkSql!));
        entity.HasKey(key);
        return entity;
    }

    private static string Snake(string name)
    {
        var builder = new StringBuilder(name.Length + 4);
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (c is >= 'A' and <= 'Z')
            {
                if (i > 0) builder.Append('_');
                builder.Append(char.ToLowerInvariant(c));
            }
            else
            {
                builder.Append(c);
            }
        }
        return builder.ToString();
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
