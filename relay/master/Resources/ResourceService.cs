using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace Remoteflash.Master;

public sealed partial class PlanService
{
    // A stricter individual limit must not hide the separate shared pool.
    internal JsonObject OrganizationPool(string org)
    {
        lock (_gate)
        {
            return ActiveRule($"rule:organization:{org}:override", Now, out _)?["limits"]!.AsObject() ?? new JsonObject();
        }
    }
}

public sealed partial class AccountService
{
    // Resolve takes the account gate. Always acquire it before entering Store.
    internal object ResourceGate => _gate;
    internal string? OwnerForDevice(string device)
    {
        lock (_gate) return _data.Devices.TryGetValue(device, out var value) ? value.UserId : null;
    }

    internal (string Owner, string Org, long Max, long OrgMax, bool Evict, byte[] Packet)? RegistrationPolicy(string device)
    {
        lock (_gate)
        {
            if (!_data.Devices.TryGetValue(device, out var entry)) return null;
            string owner = entry.UserId;
            string org = Store.EnterpriseTransaction(db => EnterpriseDirectory.OrganizationFor(db, owner)?.Id ?? "");
            var policy = Plans.Resolve(owner, device, org);
            var limits = policy["limits"]!;
            return (owner, org, ResourceService.Limit(limits, "maxOnlineDevices"),
                ResourceService.Limit(Plans.OrganizationPool(org), "maxOnlineDevices"), limits["excessDevices"]?.ToString() == "disconnect",
                MakeResourcePolicy(device));
        }
    }
}

public sealed partial class ResourceService
{
    private readonly AccountService _account;
    private static readonly ConditionalWeakTable<Store, ResourceService> Services = new();
    internal static ResourceService? For(Store store) => Services.TryGetValue(store, out var value) ? value : null;

    public ResourceService(AccountService account)
    {
        _account = account;
        // Only the initial deployment writer may settle balances left by a crash.
        // A read-only reopen still counts them against the available quota.
        if (For(account.Store) == null)
        {
            int recovered = account.Store.EnterpriseTransaction(db =>
            {
                if (db.Database.IsNpgsql() && db.Database.SqlQuery<string>(
                    $"SELECT current_setting('transaction_read_only') AS \"Value\"").Single() == "on") return 0;
                return db.Database.ExecuteSqlRaw("UPDATE rf_resource_usage SET relay_bytes=relay_bytes+reserved, reserved=0 WHERE reserved>0");
            });
            if (recovered > 0) QuarantineRecoveredRelay();
        }
        foreach (var row in account.Store.EnterpriseTransaction(db =>
            db.Database.SqlQuery<DeliveryRow>($"SELECT * FROM rf_resource_deliveries").ToList()))
            _deliveries[row.device] = new(row.owner, row.revision, row.sent, row.ack, row.status);
        Services.AddOrUpdate(account.Store, this);
    }

    internal object Gate => _account.ResourceGate;
    internal long RelayNotBefore => _relayNotBefore;
    internal static long Limit(JsonNode limits, string key, long fallback = long.MaxValue) =>
        limits[key]?.Deserialize<long>() ?? fallback;
    private static AccountException Denied(string key) => new(429, "resource_limit", key);
    internal static long Day(long t) => t / 86400;
    internal static long Period(long now, int resetDay)
    {
        var date = DateTimeOffset.FromUnixTimeSeconds(now);
        var month = new DateTimeOffset(date.Year, date.Month, 1, 0, 0, 0, TimeSpan.Zero);
        if (date.Day < Math.Min(resetDay, DateTime.DaysInMonth(date.Year, date.Month))) month = month.AddMonths(-1);
        return Day(month.AddDays(Math.Min(resetDay, DateTime.DaysInMonth(month.Year, month.Month)) - 1).ToUnixTimeSeconds());
    }

    private sealed class Usage
    {
        public string actor { get; set; } = "";
        public string org { get; set; } = "";
        public long day { get; set; }
        public long seconds_used { get; set; }
        public long relay_bytes { get; set; }
        public long reserved { get; set; }
        public long file_bytes { get; set; }
        public long file_reserved { get; set; }
    }

    private static List<Usage> Read(MasterDbContext db, string actor, string org, long now) =>
        db.Database.SqlQuery<Usage>($"SELECT * FROM rf_resource_usage WHERE (actor={actor} OR org={org}) AND day >= {Day(now)-32}").ToList();

    private static void Add(MasterDbContext db, string actor, string org, long day, long seconds, long bytes, long reserve,
        string? planId = null, long fileBytes = 0, long fileReserve = 0)
    {
        db.Database.ExecuteSql($"""
            INSERT INTO rf_resource_usage(actor,org,day,seconds_used,relay_bytes,reserved,file_bytes,file_reserved)
            VALUES({actor},{org},{day},{seconds},{bytes},{reserve},{fileBytes},{fileReserve})
            ON CONFLICT(actor,org,day) DO UPDATE SET seconds_used=rf_resource_usage.seconds_used+excluded.seconds_used,
            relay_bytes=rf_resource_usage.relay_bytes+excluded.relay_bytes, reserved=rf_resource_usage.reserved+excluded.reserved,
            file_bytes=rf_resource_usage.file_bytes+excluded.file_bytes, file_reserved=rf_resource_usage.file_reserved+excluded.file_reserved
            """);
        if (!string.IsNullOrEmpty(planId) && (seconds != 0 || bytes != 0 || fileBytes != 0))
            Meter(db, actor, org, day, planId, Math.Max(0, seconds), Math.Max(0, bytes), Math.Max(0, fileBytes));
    }

    internal static void Meter(MasterDbContext db, string actor, string org, long day, string planId,
        long seconds, long relayBytes, long fileBytes)
    {
        if (planId.Length == 0 || (seconds == 0 && relayBytes == 0 && fileBytes == 0)) return;
        db.Database.ExecuteSql($"""
            INSERT INTO rf_billing_meter(actor,org,day,plan_id,seconds,relay_bytes,file_bytes)
            VALUES({actor},{org},{day},{planId},{seconds},{relayBytes},{fileBytes})
            ON CONFLICT(actor,org,day,plan_id) DO UPDATE SET seconds=rf_billing_meter.seconds+excluded.seconds,
            relay_bytes=rf_billing_meter.relay_bytes+excluded.relay_bytes, file_bytes=rf_billing_meter.file_bytes+excluded.file_bytes
            """);
    }

    private long Remaining(JsonObject policy, string actor, string org, long now,
        IEnumerable<(string Actor, string Org, long Day, long Used)> rows, bool relay)
    {
        long remaining = long.MaxValue;
        var pool = _account.Plans.OrganizationPool(org);
        foreach (var limits in new[] { policy["limits"]!, pool })
        foreach (string prefix in relay ? new[] { "daily", "monthly", "period" } : new[] { "daily", "monthly" })
        {
            string key = prefix + (relay ? "RelayBytes" : "Seconds");
            if (limits[key] is null) continue;
            long start = prefix == "daily" ? Day(now) : Period(now, prefix == "monthly" ? 1 : (int)Limit(limits, "resetDay", 1));
            long used = rows.Where(r => r.Day >= start && r.Day <= Day(now) &&
                (limits == pool ? r.Org == org : r.Actor == actor)).Sum(r => r.Used);
            remaining = Math.Min(remaining, Math.Max(0, Limit(limits, key) - used));
        }
        return remaining;
    }

    internal void CheckShare(MasterDbContext db, string owner, string device, string org)
    {
        var policy = _account.Plans.Resolve(owner, device, org);
        var limits = policy["limits"]!;
        if (limits["share"]?.GetValue<bool>() == false) throw Denied("share");
        var shares = db.DeviceAccess.Where(a => a.Org == org && db.Devices.Any(d =>
            d.DeviceId == a.Device && db.Users.Any(u => u.Id == d.UserId) &&
            db.Members.Any(m => m.Member == d.UserId && m.Org == a.Org)));
        if (shares.Count() >= Limit(_account.Plans.OrganizationPool(org), "maxShares")) throw Denied("maxShares");
        shares = shares.Where(a => db.Devices.Any(d => d.DeviceId == a.Device && d.UserId == owner));
        if (shares.Count() >= Limit(limits, "maxShares")) throw Denied("maxShares");
    }

    internal long Admit(MasterDbContext db, string actor, string org, string device, string id, long now, SessionLeaseRow? renewal)
    {
        string owner = db.Devices.Single(d => d.DeviceId == device).UserId;
        var outgoing = _account.Plans.Resolve(actor, null, org);
        var incoming = _account.Plans.Resolve(owner, device, org);
        var limits = outgoing["limits"]!;
        var host = incoming["limits"]!;
        if (limits["control"]?.GetValue<bool>() == false || host["accept"]?.GetValue<bool>() == false)
            throw Denied("control");
        // Renewals must not give the caller priority over the other JTIs.
        // Run the same deterministic reduction as the periodic sweep first.
        if (renewal != null)
        {
            ReconcileSessions(db, now);
            if (renewal.Revoked) return 0;
        }
        // Absence of an activation report is not proof of non-use: a signed
        // ticket may already be active while its host report is in flight.
        var active = db.SessionLeases.Where(l => l.Id != id && !l.HostEnded &&
            (l.Expires > now || l.BilledUntil > now));
        bool awaitingHost = false;
        void Check(IQueryable<SessionLeaseRow> sessions, JsonNode policy, string key)
        {
            long max = Limit(policy, key);
            if (max == long.MaxValue) return;
            var peers = sessions.OrderByDescending(l => l.Issued).ThenByDescending(l => l.Id).ToList();
            if (peers.Count < max) return;
            if (max == 0) throw Denied(key);
            if (renewal != null) return;
            // Do not evict more peers while a previous disconnect is in flight.
            if (peers.Any(l => l.Revoked || l.Expires <= now))
            {
                if (awaitingHost) return;
                throw Denied(key);
            }
            if ((policy["excessSessions"] ?? limits["excessSessions"])?.ToString() != "disconnect")
            {
                throw Denied(key);
            }
            foreach (var peer in peers.Skip((int)max - 1))
            {
                peer.Revoked = true;
                awaitingHost = true;
            }
        }
        Check(active.Where(l => l.Actor == actor), limits, "maxOutgoing");
        Check(active.Where(l => db.Devices.Any(d => d.DeviceId == l.Device && d.UserId == owner)), host, "maxIncoming");
        Check(active.Where(l => l.Device == device), host, "maxPerDevice");
        var pool = _account.Plans.OrganizationPool(org);
        Check(active.Where(l => l.Org == org), pool, "maxOutgoing");
        Check(active.Where(l => l.Org == org), pool, "maxIncoming");
        // Commit revocations without issuing or charging for a replacement yet.
        if (awaitingHost) return 0;
        var rows = Read(db, actor, org, now);
        long duration = Math.Min(Limit(limits, "maxDurationSeconds"), Limit(host, "maxDurationSeconds"));
        long elapsed = now - (renewal?.Issued ?? now);
        long end = now + Math.Min(SessionGrant.MaxLeaseSeconds, duration - elapsed);
        long previous = renewal == null ? now : Math.Max(renewal.BilledUntil, renewal.Expires);
        foreach (var policy in new[] { outgoing, incoming }) end = Math.Min(end, Limit(policy, "nextChangeAt"));
        if (end <= now) throw Denied("duration");
        // Charge only the newly authorized part of overlapping signed leases.
        string sessionPlan = outgoing["planId"]?.GetValue<string>() ?? "";
        for (long t = previous; t < end; )
        {
            long until = Math.Min(end, (Day(t) + 1) * 86400);
            long left = Remaining(outgoing, actor, org, t, rows.Select(r => (r.actor, r.org, r.day, r.seconds_used)), false);
            if (until - t > left) until = end = t + left;
            if (until == t) break;
            Add(db, actor, org, Day(t), until - t, 0, 0, sessionPlan);
            rows.Add(new Usage { actor = actor, org = org, day = Day(t), seconds_used = until - t });
            t = until;
        }
        if (end <= now) throw Denied("duration");
        if (renewal != null) renewal.BilledUntil = Math.Max(previous, end);
        return end;
    }

    public void ReleaseSession(string actor, string id) => _account.Store.EnterpriseTransaction(db =>
        db.SessionLeases.Where(l => l.Actor == actor && l.Id == id && !l.Revoked).ExecuteUpdate(s => s.SetProperty(l => l.Revoked, true)));

    // Called only after Master verifies the host signature. Terminal confirmation
    // wins over delayed or duplicated activation packets for the same JTI.
    internal bool RecordSessionState(string device, string session, bool active) => _account.Store.EnterpriseTransaction(db =>
    {
        long now = (long)Protocol.NowSeconds();
        var lease = db.SessionLeases.SingleOrDefault(l => l.Device == device && l.Id == session);
        if (lease == null || lease.BilledUntil <= now) return false;
        if (!active)
        {
            lease.HostEnded = lease.Revoked = true;
            return true;
        }
        if (lease.HostEnded) return false;
        lease.HostActive = true;
        return !lease.Revoked && lease.Expires > now;
    });

    internal List<string> PendingRevocations(string device) => _account.Store.EnterpriseTransaction(db =>
    {
        long now = (long)Protocol.NowSeconds();
        return db.SessionLeases.Where(l => l.Device == device && !l.HostEnded && l.BilledUntil > now &&
                (l.Revoked || l.Expires <= now)).OrderBy(l => l.Id).Select(l => l.Id).ToList();
    });

    internal void ReconcileSessions()
    {
        lock (Gate)
        _account.Store.EnterpriseTransaction(db => ReconcileSessions(db, (long)Protocol.NowSeconds()));
    }

    private bool ReconcileSessions(MasterDbContext db, long now)
    {
            var live = (from lease in db.SessionLeases
                        join device in db.Devices on lease.Device equals device.DeviceId
                        join owner in db.Users on device.UserId equals owner.Id
                        where !lease.Revoked && lease.Expires > now
                        orderby lease.Issued descending, lease.Id descending
                        select new { Lease = lease, Owner = device.UserId, owner.Status }).ToList();
            foreach (var row in live.Where(x => x.Status != "active")) row.Lease.Revoked = true;
            void Trim(IEnumerable<SessionLeaseRow> leases, JsonNode limits, string key)
            {
                if (limits["excessSessions"]?.ToString() != "disconnect" || limits[key] == null) return;
                foreach (var row in leases.Where(l => !l.Revoked).Skip((int)Limit(limits, key))) row.Revoked = true;
            }
            foreach (var group in live.GroupBy(x => (x.Lease.Actor, x.Lease.Org)))
                Trim(group.Select(x => x.Lease), _account.Plans.Resolve(group.Key.Actor, null, group.Key.Org)["limits"]!, "maxOutgoing");
            foreach (var group in live.GroupBy(x => (x.Owner, x.Lease.Org)))
                Trim(group.Select(x => x.Lease), _account.Plans.Resolve(group.Key.Owner, null, group.Key.Org)["limits"]!, "maxIncoming");
            foreach (var group in live.GroupBy(x => (x.Owner, x.Lease.Device, x.Lease.Org)))
            {
                var limits = _account.Plans.Resolve(group.Key.Owner, group.Key.Device, group.Key.Org)["limits"]!;
                Trim(group.Select(x => x.Lease), limits, "maxIncoming");
                Trim(group.Select(x => x.Lease), limits, "maxPerDevice");
            }
            foreach (var group in live.GroupBy(x => x.Lease.Org))
            {
                var pool = _account.Plans.OrganizationPool(group.Key);
                Trim(group.Select(x => x.Lease), pool, "maxOutgoing");
                Trim(group.Select(x => x.Lease), pool, "maxIncoming");
            }
            return true;
    }

    private sealed record Delivery(string Owner, long Revision, long Sent, long? Ack, int? Status);
    private sealed class DeliveryRow
    {
        public string device { get; set; } = "";
        public string owner { get; set; } = "";
        public long revision { get; set; }
        public long sent { get; set; }
        public long? ack { get; set; }
        public int? status { get; set; }
    }
    private readonly Dictionary<string, Delivery> _deliveries = new();
    private void SaveDelivery(string device, Delivery row) => _account.Store.EnterpriseTransaction(db =>
        db.Database.ExecuteSql($"""
            INSERT INTO rf_resource_deliveries(device,owner,revision,sent,ack,status)
            VALUES({device},{row.Owner},{row.Revision},{row.Sent},{row.Ack},{row.Status})
            ON CONFLICT(device) DO UPDATE SET owner=excluded.owner,revision=excluded.revision,
                sent=excluded.sent,ack=excluded.ack,status=excluded.status
            """));
    internal bool Sent(string device, string owner, long revision, bool force)
    {
        // Serialize the ownership check and persistence with device deletion.
        lock (Gate)
        {
            if (_account.OwnerForDevice(device) != owner) return false;
            return RecordSent(device, owner, revision, force);
        }
    }

    private bool RecordSent(string device, string owner, long revision, bool force)
    {
        lock (_deliveries)
        {
            _deliveries.TryGetValue(device, out var old);
            if (old?.Owner != owner) old = null;
            if (old?.Revision > revision) return false;
            long now = (long)Protocol.NowSeconds();
            if (old?.Revision != revision) old = new(owner, revision, now, null, null);
            else if (!force && (old.Status == 0 || now - old.Sent < 5)) return false;
            var row = old with { Sent = now };
            SaveDelivery(device, row);
            _deliveries[device] = row;
            return true;
        }
    }
    internal void Acknowledge(string device, long revision, byte status)
    {
        lock (_deliveries)
        {
            // Installation can succeed while the first stream subsequently fails.
            // Failure is terminal for this serial, even across retransmits.
            if (_deliveries.TryGetValue(device, out var old) && old.Revision == revision && status <= 1 &&
                (old.Status == null || old.Status < status))
            {
                var row = old with { Ack = (long)Protocol.NowSeconds(), Status = status };
                // Master holds its registration lock here. Never acquire the
                // account gate or recreate a delivery from a stale cache.
                int changed = _account.Store.EnterpriseTransaction(db => db.Database.ExecuteSql($"""
                    UPDATE rf_resource_deliveries SET ack={row.Ack}, status={row.Status}
                    WHERE device={device} AND owner={row.Owner} AND revision={revision}
                        AND (status IS NULL OR status < {(int)status})
                    """));
                if (changed == 1) _deliveries[device] = row;
            }
        }
    }

    public JsonObject Snapshot(string? userId = null)
    {
        long now = (long)Protocol.NowSeconds();
        var data = _account.Store.EnterpriseTransaction(db =>
        {
            var sessions = db.SessionLeases.AsNoTracking().Where(s => s.Expires > now && !s.Revoked && (userId == null || s.Actor == userId))
                .Select(s => new { id = s.Id, userId = s.Actor, organization = s.Org, device = s.Device, issued = s.Issued, expires = s.Expires }).ToList();
            var query = db.Database.SqlQuery<Usage>($"SELECT * FROM rf_resource_usage WHERE day >= {Day(now)-32}");
            var usage = (userId == null ? query : query.Where(r => r.actor == userId)).ToList().Select(r => new {
                userId = r.actor, organization = r.org, date = DateTimeOffset.FromUnixTimeSeconds(r.day*86400).ToString("yyyy-MM-dd"),
                seconds = r.seconds_used, relayBytes = r.relay_bytes, reservedBytes = r.reserved,
                fileBytes = r.file_bytes, fileReservedBytes = r.file_reserved });
            return new JsonObject { ["sessions"] = JsonSerializer.SerializeToNode(sessions), ["usage"] = JsonSerializer.SerializeToNode(usage) };
        });
        var deliveries = _account.Store.EnterpriseTransaction(db => db.Database.SqlQuery<DeliveryRow>($"SELECT * FROM rf_resource_deliveries" ).ToList());
        data["deliveries"] = JsonSerializer.SerializeToNode(deliveries
            .Where(p => userId == null || p.owner == userId)
            .Select(p => new { device = p.device, userId = p.owner, revision = p.revision, serial = p.revision.ToString(), sent = p.sent,
                acknowledged = p.ack, status = p.status }));
        var batches = _account.Store.EnterpriseTransaction(db => db.FileBatches.AsNoTracking().ToList());
        data["batches"] = JsonSerializer.SerializeToNode(batches
            .Where(b => userId == null || b.Owner == userId)
            .OrderByDescending(b => b.Opened)
            .Take(200)
            .Select(b => new { id = b.Id, device = b.Device, userId = b.Owner, organization = b.Org,
                direction = b.Direction == 0 ? "upload" : "download", state = b.State switch
                {
                    FileBatchOpen => "open", FileBatchActive => "active", FileBatchCompleted => "completed",
                    FileBatchCancelled => "cancelled", _ => "failed",
                }, declared = b.Declared, bytes = b.Bytes, opened = b.Opened, updated = b.Updated, closed = b.Closed }));
        return data;
    }
}
