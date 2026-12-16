using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace Remoteflash.Master;

public sealed partial class ResourceService
{
    // See relay/forwarder/relay_credit.h. A new master has no outstanding
    // token bindings. Old workers therefore cannot renew past their deadline.
    internal const byte ReportType = 0x70;
    internal Func<long> RelayNow { get; set; } = () => (long)Protocol.NowSeconds();
    private long _relayNotBefore;
    internal void QuarantineRecoveredRelay() => _relayNotBefore = RelayNow() + 3;

    private readonly record struct Commitment(long Sequence, long Rate, long Until);
    private sealed record Route(string Session, string Actor, string Owner, string Org, string Device, string Region,
        IPEndPoint Source, bool Tcp, long Until)
    {
        internal long Instance, Sequence, Used, Ceiling, Day, Rate, Deadline, Last, Weight = 1, Ack;
        internal Commitment[] Grants = [];
        internal long Committed(long now) => Grants.Where(g => g.Until > now).Select(g => g.Rate).DefaultIfEmpty().Max();
        internal long DemandUntil;
        internal bool Closed;
    }
    private readonly Dictionary<string, Route> _routes = new();

    internal bool Bind(byte[] token, SessionGrant.Claims grant, string device, string region, IPEndPoint source, bool tcp)
    {
        lock (Gate)
        {
            long now = RelayNow();
            if (_routes.Count >= 65536) return false;
            string? owner = _account.OwnerForDevice(device);
            if (owner == null) return false;
            _routes[Convert.ToHexString(token)] = new(grant.Id, grant.Actor, owner, grant.Organization, device, region,
                source, tcp, now + 30);
            return true;
        }
    }

    internal void Prune()
    {
        lock (Gate)
        {
            long now = RelayNow();
            foreach (var (key, r) in _routes.ToArray())
                if (r.Closed || Math.Max(r.Until, r.Last + 30) < now)
                {
                    if (!r.Closed && r.Ceiling > r.Used)
                    {
                        string planId = _account.Plans.Resolve(r.Owner, r.Device, r.Org)["planId"]?.ToString() ?? "";
                        _account.Store.EnterpriseTransaction(db =>
                        {
                            Add(db, r.Owner, r.Org, r.Day, 0, r.Ceiling-r.Used, r.Used-r.Ceiling, planId);
                            return true;
                        });
                    }
                    _routes.Remove(key);
                }
        }
        PruneFileBatches();
    }

    internal void ReleaseDevice(string device) => _account.Store.EnterpriseTransaction(db =>
        db.SessionLeases.Where(l => l.Device == device && !l.Revoked)
            .ExecuteUpdate(s => s.SetProperty(l => l.Revoked, true)));

    internal static bool VerifyReport(ReadOnlySpan<byte> packet, string secret)
    {
        if (secret.Length == 0 || packet.Length != 93 || !Protocol.IsControl(packet) || packet[4] != ReportType) return false;
        Span<byte> digest = stackalloc byte[32];
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), packet[..61], digest);
        return CryptographicOperations.FixedTimeEquals(packet[61..], digest);
    }

    internal byte[]? Report(ReadOnlySpan<byte> packet, IPEndPoint source, string secret)
    {
        if (!VerifyReport(packet, secret)) return null;
        long now = RelayNow(), timestamp = BinaryPrimitives.ReadInt64LittleEndian(packet[45..]);
        long instance = BinaryPrimitives.ReadInt64LittleEndian(packet[21..]);
        long sequence = BinaryPrimitives.ReadInt64LittleEndian(packet[29..]);
        long used = BinaryPrimitives.ReadInt64LittleEndian(packet[37..]);
        long flags = BinaryPrimitives.ReadInt64LittleEndian(packet[53..]);
        // Keep the low ACK bits compatible with the original v2 report.
        long acknowledged = (flags >> 3) & ((1L << 45) - 1);
        long frame = Math.Max(1, flags >> 48);
        bool idle = (flags & 4) != 0;
        if (timestamp < now - 10 || timestamp > now + 10 || flags < 0) return null;
        string key = Convert.ToHexString(packet.Slice(5, 16));
        lock (Gate)
        {
            if (!_routes.TryGetValue(key, out Route? old) || old.Closed || !old.Source.Equals(source) ||
                old.Tcp != ((flags & 1) != 0) || sequence <= old.Sequence || acknowledged > old.Sequence || acknowledged < old.Ack || used < old.Used || used > old.Ceiling ||
                (old.Sequence != 0 && old.Instance != instance) || Math.Max(old.Until, old.Last + 30) < now) return null;
            Route r = old with { Instance = instance, Sequence = sequence, Last = now, Closed = (flags & 2) != 0 };
            r.Ack = acknowledged;
            // A worker can still receive any newer reply, not just the latest
            // one. ACK N only retires grants strictly older than N.
            r.Grants = old.Grants.Where(g => g.Sequence >= acknowledged && g.Until > Math.Min(now, timestamp)).ToArray();
            r.Rate = 0;
            string meterPlan = _account.Plans.Resolve(r.Owner, r.Device, r.Org)["planId"]?.ToString() ?? "";
            // Publish the high-water mark only after committing the increment.
            _account.Store.EnterpriseTransaction(db =>
            {
                long delta = used - r.Used;
                // Only a report generated after the old UTC window ended can
                // surrender its unused balance. A pre-midnight packet in flight
                // may not yet include all bytes spent against yesterday's grant.
                bool rollover = r.Day != Day(now) && Day(timestamp) == Day(now);
                bool surrender = r.Closed || idle || rollover || r.Grants.Length == 0;
                if (delta > 0 || (surrender && r.Ceiling > used))
                    Add(db, r.Owner, r.Org, r.Day, 0, delta, surrender ? r.Used - r.Ceiling : -delta, meterPlan);
                r.Used = used;
                if (surrender) { r.Ceiling = used; r.Grants = []; }
                if (rollover) r.Day = Day(now);
                r.DemandUntil = 0;
                if (r.Closed) return true;
                var lease = db.SessionLeases.AsNoTracking().SingleOrDefault(l => l.Id == r.Session && !l.Revoked && l.Expires > now);
                if (lease == null) { r.Last = old.Last; return true; }
                if (idle || r.Day != Day(now) || now < _relayNotBefore || r.Grants.Length >= 64) return true;
                var plan = _account.Plans.Resolve(r.Owner, r.Device, r.Org);
                Allocate(db, old, r, plan, Math.Min(lease.Expires, Limit(plan, "nextChangeAt")), now, frame);
                if (r.Rate > 0) r.Grants = [..r.Grants, new(sequence, r.Rate, r.Deadline)];
                return true;
            });
            _routes[key] = r;
            if (r.Closed) return null;
            byte[] reply = packet.ToArray();
            reply[4] = 0x71;
            BinaryPrimitives.WriteInt64LittleEndian(reply.AsSpan(37), r.Rate > 0 ? r.Ceiling : r.Used);
            BinaryPrimitives.WriteInt64LittleEndian(reply.AsSpan(45), r.Rate > 0 ? r.Deadline : now + 3);
            BinaryPrimitives.WriteInt64LittleEndian(reply.AsSpan(53), r.Rate);
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), reply.AsSpan(0,61), reply.AsSpan(61));
            return reply;
        }
    }

    private void Allocate(MasterDbContext db, Route old, Route r, JsonObject plan, long expires, long now, long frame)
    {
        var limits = plan["limits"]!;
        var others = _routes.Values.Where(p => !ReferenceEquals(p, old) && !p.Closed && p.Org == r.Org &&
            (p.DemandUntil > now || p.Committed(now) > 0)).ToList();
        r.Rate = 0;
        if (limits["relayEnabled"]?.GetValue<bool>() == false ||
            limits["nodeGroups"] is JsonArray groups && !groups.Any(g => g?.ToString() == r.Region)) return;
        var pool = others.Where(p => p.Session != r.Session && p.Committed(now) > 0).ToList();
        if (pool.Where(p => p.Owner == r.Owner).Select(p => p.Session).Distinct().Count() >= Limit(limits, "maxRelaySessions") ||
            pool.Select(p => p.Session).Distinct().Count() >= Limit(_account.Plans.OrganizationPool(r.Org), "maxRelaySessions")) return;
        // A zero-rate waiter participates in the next fair split even though it
        // holds no grant. Old rates remain committed until ACK or expiry.
        r.DemandUntil = Math.Min(now + 5, expires);
        r.Weight = Math.Max(1, Limit(limits, "weight", 1));
        long Share(string key, IEnumerable<Route> peers, JsonNode? scope = null)
        {
            var ceiling = scope ?? limits;
            if (ceiling[key] == null) return long.MaxValue;
            long cap = Limit(ceiling, key) * 125;
            decimal committed = peers.Sum(p => (decimal)p.Committed(now));
            long available = (long)Math.Max(0, cap - committed);
            long fair = (long)((decimal)cap * r.Weight / (r.Weight + peers.Where(p => p.DemandUntil > now).Sum(p => p.Weight)));
            return Math.Min(available, fair);
        }
        long rate = Math.Min(Share("sessionKbps", others.Where(p => p.Session == r.Session)),
            Math.Min(Share("accountKbps", others.Where(p => p.Owner == r.Owner)),
                Math.Min(Share("organizationKbps", others), Share("organizationKbps", others, _account.Plans.OrganizationPool(r.Org)))));
        if (rate == 0) return;
        var rows = Read(db, r.Owner, r.Org, now);
        long outstanding = r.Ceiling - r.Used;
        long actual = Remaining(plan, r.Owner, r.Org, now, rows.Select(u => (u.actor, u.org, u.day, u.relay_bytes)), true);
        // Compare the frame to real usage first. A peer holding the last
        // reservation is not a reason to revoke a lease or bypass the cap.
        long available = Remaining(plan, r.Owner, r.Org, now, rows.Select(u => (u.actor, u.org, u.day,
            u.relay_bytes + u.reserved - (u.actor == r.Owner && u.org == r.Org && u.day == r.Day ? outstanding : 0))), true);
        if (actual < frame)
        {
            if (limits["onExhausted"]?.ToString() == "disconnect")
                db.SessionLeases.Where(l => l.Id == r.Session).ExecuteUpdate(s => s.SetProperty(l => l.Revoked, true));
            if (limits["onExhausted"]?.ToString() != "throttle") return;
            rate = Math.Min(rate, Limit(limits, "throttleKbps", 0) * 125);
            if (rate == 0) return;
            available = long.MaxValue;
        }
        // Do not perpetuate an oversized credit after a policy cut. A zero
        // grant stops spending; only its ACK or expiry frees the reservation.
        if (available < frame || outstanding > available) return;
        r.Deadline = Math.Min(Math.Min(now + 3, expires), (Day(now) + 1) * 86400);
        r.Rate = rate;
        long window = rate == long.MaxValue ? 128L << 20 : Math.Max(2400, 3 * rate);
        long grant = Math.Min(available - outstanding, Math.Max(0, window - outstanding));
        if (grant > 0)
        {
            Add(db, r.Owner, r.Org, r.Day, 0, 0, grant);
            r.Ceiling += grant;
        }
    }
}
