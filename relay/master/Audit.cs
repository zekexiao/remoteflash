// Security audit trail and login throttling for the admin HTTP listener.
//
// Events are appended to the master PostgreSQL database and the newest
// AuditLog.MaxEvents rows are kept so the table cannot grow without bound.
// Login throttling stays in memory: it only mirrors recent failures and needs
// no durability across a restart. Security-relevant transitions (successful
// logins, blocks, admin mutations) also go to stderr so they survive even if
// the database becomes unavailable.

using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace Remoteflash.Master;

public sealed class AuditEvent
{
    public long Id { get; set; }
    public long Time { get; set; }
    public string Kind { get; set; } = "";
    public string Actor { get; set; } = "";
    public string Detail { get; set; } = "";
    public string Remote { get; set; } = "";
}

public sealed class AuditLog
{
    public const int MaxEvents = 2048;
    public const int MaxActorLength = 96;
    public const int MaxDetailLength = 160;

    private readonly object _gate = new();
    private Store? _store;

    /// <summary>Attaches the database and sizes the in-memory counter from it.</summary>
    public void UseStore(Store? store)
    {
        lock (_gate)
        {
            _store = store;
            if (store is null)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Stores one event without touching the process log. Use it for events an
    /// unauthenticated caller can generate at will (failed logins); Record() is
    /// for the low-volume events that belong in the durable log.
    /// </summary>
    public void Add(AuditEvent entry) => Append(entry, MaxDetailLength);

    private void Append(AuditEvent entry, int detailLimit)
    {
        entry.Time = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        entry.Actor = CleanText(entry.Actor, MaxActorLength);
        entry.Detail = CleanText(entry.Detail, detailLimit);
        entry.Remote = CleanText(entry.Remote, MaxActorLength);
        lock (_gate)
        {
            if (_store is null)
            {
                return;
            }
            try
            {
                _store.AddAudit(entry);
            }
            catch (Exception error)
            {
                Log.Error("cannot write audit event", ("error", error.Message));
                return;
            }
            try
            {
                _store.PruneAudit(MaxEvents);
            }
            catch (Exception error)
            {
                Log.Error("cannot prune audit events", ("error", error.Message));
            }
        }
    }

    // Only the plan writer can exceed the ordinary 160-rune limit. Persist
    // committed state, not arbitrary fields supplied in the HTTP body.
    internal void RecordPlan(JsonObject request, JsonObject before, JsonObject after, string remote)
        => WritePlanDetail(BuildPlanDetail(request, before, after), remote);

    internal static string BuildPlanDetail(JsonObject request, JsonObject before, JsonObject after)
    {
        string operation = Guid.NewGuid().ToString("N");
        string action = request["action"]!.GetValue<string>();
        var detail = new JsonObject { ["operation"] = operation, ["action"] = action };
        static IEnumerable<JsonObject> Rows(JsonObject snapshot, string key) => (snapshot[key] as JsonArray)?.OfType<JsonObject>() ?? [];
        static string Text(JsonObject row, string key) => row[key]?.ToString().Trim() ?? "";
        static JsonObject Fields(JsonObject row, string keys)
        {
            var result = new JsonObject();
            foreach (string key in keys.Split(' '))
                if (row.ContainsKey(key)) result[key] = row[key]?.DeepClone();
            return result;
        }
        const string planFields = "id revision enabled isDefault isPublic sortOrder durationDays fallbackPlanId limits";
        var previous = Rows(before, "plans").ToDictionary(p => Text(p, "id"));
        var plans = Rows(after, "plans").ToDictionary(p => Text(p, "id"));
        if (action is "save" or "rollback" or "delete")
        {
            string id = action == "save" ? Text(request["plan"]!.AsObject(), "id") : Text(request, "planId");
            var plan = action == "delete" ? previous[id] : plans[id];
            detail["planId"] = id;
            detail["revision"] = plan["revision"]?.DeepClone();
            detail["limits"] = plan["limits"]?.DeepClone();
            detail["plan"] = Fields(plan, planFields);
            if (action == "rollback") detail["fromRevision"] = request["revision"]?.DeepClone();
            var related = new JsonArray();
            foreach (var (otherId, row) in plans)
                if (otherId != id && !JsonNode.DeepEquals(previous.GetValueOrDefault(otherId), row))
                    related.Add(Fields(row, planFields));
            if (related.Count != 0) detail["relatedPlans"] = related;
            if (action == "delete")
            {
                string replacement = Text(request, "fallbackPlanId");
                if (replacement == "") replacement = plans.Single(p => p.Value["isDefault"]?.GetValue<bool>() == true).Key;
                detail["fallbackPlanId"] = replacement;
                detail["replacement"] = Fields(plans[replacement], planFields);
            }
        }

        bool rule = action is "override" or "bonus";
        string scope = rule ? Text(request, "scope") switch { "org" => "organization", "" => "user", var s => s } : "user";
        string target = rule ? Text(request, "targetId") : "";
        var targets = new HashSet<string>(StringComparer.Ordinal);
        if (action == "delete")
        {
            string id = Text(detail, "planId");
            foreach (var sub in Rows(before, "subscriptions"))
                if (Text(sub, "planId") == id || Text(sub, "fallbackPlanId") == id) targets.Add(Text(sub, "userId"));
        }
        else if (action is not ("save" or "rollback"))
        {
            // Apply has validated these exact targets. Ignore unused request fields.
            if (scope == "global") targets.Add("");
            else if (target != "") targets.Add(target);
            else if (request["userIds"] is JsonArray users)
                foreach (var user in users) targets.Add(user!.GetValue<string>());
            else targets.Add(Text(request, "userId"));
        }
        if (targets.Count != 0)
        {
            detail["scope"] = scope;
            detail[scope == "user" ? "userIds" : "targetIds"] = new JsonArray(targets.Select(t => JsonValue.Create(t)).ToArray());
            if (rule)
            {
                bool pending = request["pending"] is JsonValue flag && flag.TryGetValue<bool>(out bool value) && value;
                detail["pending"] = pending;
                detail["clear"] = request["limits"]!.AsObject().Count == 0;
                detail["limits"] = request["limits"]!.DeepClone(); // validated by PlanService.Validate
                if (!request.ContainsKey("pending")) detail["slot"] = "automatic";
            }
            var rows = new JsonArray();
            var planIds = new HashSet<string>();
            foreach (var row in Rows(after, rule ? "overrides" : "subscriptions"))
            {
                if (!targets.Contains(Text(row, rule ? "targetId" : "userId"))) continue;
                if (rule)
                {
                    if (Text(row, "scope") != scope || (row["bonus"]?.GetValue<bool>() ?? false) != (action == "bonus")) continue;
                    rows.Add(Fields(row, "targetId pending startsAt expiresAt limits"));
                }
                else
                {
                    rows.Add(Fields(row, "userId planId fallbackPlanId startsAt expiresAt paused pausedAt"));
                    planIds.Add(Text(row, "planId"));
                }
            }
            detail[rule ? "overrides" : "subscriptions"] = rows;
            if (!rule) detail["plans"] = new JsonArray(planIds.Where(plans.ContainsKey).Select(id => Fields(plans[id], planFields)).ToArray());
        }
        return detail.ToJsonString();
    }

    internal static void PersistPlan(MasterDbContext db, JsonObject request, JsonObject before, string remote)
    {
        var entries = db.PlanEntries.AsNoTracking().ToList();
        JsonArray Rows(string prefix) => new(entries.Where(e => e.Key.StartsWith(prefix, StringComparison.Ordinal))
            .Select(e =>
            {
                var row = JsonNode.Parse(e.Value)!.AsObject();
                if (e.Key.EndsWith(":pending", StringComparison.Ordinal)) row["pending"] = true;
                return row;
            }).ToArray());
        var after = new JsonObject { ["plans"] = Rows("plan:"), ["subscriptions"] = Rows("sub:"), ["overrides"] = Rows("rule:") };
        string detail = BuildPlanDetail(request, before, after);
        db.AuditEvents.Add(new AuditEventRow { Time = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Kind = "plan", Actor = "admin",
            Remote = CleanText(remote, MaxActorLength), Detail = detail });
        db.SaveChanges();
        long? cutoff = db.AuditEvents.OrderByDescending(e => e.Id).Skip(MaxEvents).Select(e => (long?)e.Id).FirstOrDefault();
        if (cutoff != null) db.AuditEvents.Where(e => e.Id <= cutoff).ExecuteDelete();
    }

    private void WritePlanDetail(string json, string remote)
    {
        lock (_gate)
        {
            if (_store == null) throw new InvalidOperationException("Audit store required");
            _store.AddAudit(new AuditEvent { Time = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Kind = "plan", Actor = "admin",
                Remote = CleanText(remote, MaxActorLength), Detail = json });
            _store.PruneAudit(MaxEvents);
        }
    }

    public void Record(AuditEvent entry)
    {
        Add(entry);
        Log.Info("audit",
            ("kind", entry.Kind),
            ("actor", CleanText(entry.Actor, MaxActorLength)),
            ("detail", CleanText(entry.Detail, MaxDetailLength)),
            ("remote", CleanText(entry.Remote, MaxActorLength)));
    }

    /// <summary>Returns the newest <paramref name="limit"/> events, newest first.</summary>
    public List<AuditEvent> Recent(int limit)
    {
        Store? store;
        lock (_gate)
        {
            store = _store;
        }
        if (store is null)
        {
            return [];
        }
        try
        {
            return store.RecentAudit(limit);
        }
        catch (Exception error)
        {
            Log.Error("cannot read audit events", ("error", error.Message));
            return [];
        }
    }

    /// <summary>
    /// Strips control characters (log injection) and caps the length by rune
    /// count so one hostile email cannot fill the ring.
    /// </summary>
    public static string CleanText(string value, int limit)
    {
        var builder = new StringBuilder(value.Length);
        foreach (Rune rune in value.EnumerateRunes())
        {
            int scalar = rune.Value;
            if (scalar < 0x20 || scalar == 0x7f)
            {
                continue;
            }
            builder.Append(rune.ToString());
        }
        string trimmed = builder.ToString().Trim();
        var capped = new StringBuilder(trimmed.Length);
        int runes = 0;
        foreach (Rune rune in trimmed.EnumerateRunes())
        {
            if (runes == limit)
            {
                break;
            }
            capped.Append(rune.ToString());
            runes++;
        }
        return capped.ToString();
    }
}

public sealed class LoginAttempt
{
    public int Failures;
    public DateTimeOffset WindowStart;
    public DateTimeOffset BlockedUntil;
    public DateTimeOffset LastSeen;
}

/// <summary>
/// Throttles account login attempts by email and by client host. The maps are
/// created on the first failure.
/// </summary>
public sealed class LoginLimiter
{
    public const int EmailMaxFailures = 5;
    public static readonly TimeSpan EmailWindow = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan EmailBlock = TimeSpan.FromMinutes(5);
    public const int IpMaxFailures = 40;
    public static readonly TimeSpan IpWindow = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan IpBlock = TimeSpan.FromMinutes(5);
    public const int MaxEntries = 4096;

    private readonly object _gate = new();
    private readonly Dictionary<string, LoginAttempt> _byEmail = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LoginAttempt> _byIp = new(StringComparer.Ordinal);

    /// <summary>Applies the same normalization to every attempt for a key.</summary>
    public static string NormalizeKey(string key)
    {
        key = key.Trim().ToLowerInvariant();
        if (key.Length > AccountService.MaxEmailLength)
        {
            key = key[..AccountService.MaxEmailLength];
        }
        return key;
    }

    /// <summary>Reports how long the caller must wait before another attempt.</summary>
    public TimeSpan RetryAfter(string email, string ip, DateTimeOffset now)
    {
        email = NormalizeKey(email);
        lock (_gate)
        {
            TimeSpan emailWait = BlockedFor(_byEmail, email, now);
            TimeSpan ipWait = BlockedFor(_byIp, ip, now);
            return ipWait > emailWait ? ipWait : emailWait;
        }
    }

    private static TimeSpan BlockedFor(Dictionary<string, LoginAttempt> attempts, string key, DateTimeOffset now)
    {
        if (key.Length == 0 || attempts.Count == 0)
        {
            return TimeSpan.Zero;
        }
        if (attempts.TryGetValue(key, out LoginAttempt? attempt) && now < attempt.BlockedUntil)
        {
            return attempt.BlockedUntil - now;
        }
        return TimeSpan.Zero;
    }

    /// <summary>
    /// Records a wrong password (or an unknown email) and returns the block
    /// duration when this attempt crossed a threshold.
    /// </summary>
    public TimeSpan Failure(string email, string ip, DateTimeOffset now)
    {
        email = NormalizeKey(email);
        lock (_gate)
        {
            TimeSpan emailWait = Bump(_byEmail, email, EmailMaxFailures, EmailWindow, EmailBlock, now);
            TimeSpan ipWait = Bump(_byIp, ip, IpMaxFailures, IpWindow, IpBlock, now);
            return ipWait > emailWait ? ipWait : emailWait;
        }
    }

    /// <summary>
    /// Clears the email counter: the password was right, so earlier typos are
    /// no longer evidence of guessing. The IP counter is kept, otherwise one
    /// valid account could reset a shared address bucket.
    /// </summary>
    public void Success(string email)
    {
        email = NormalizeKey(email);
        lock (_gate)
        {
            _byEmail.Remove(email);
        }
    }

    private static TimeSpan Bump(Dictionary<string, LoginAttempt> attempts, string key,
        int max, TimeSpan window, TimeSpan block, DateTimeOffset now)
    {
        if (key.Length == 0)
        {
            return TimeSpan.Zero;
        }
        if (!attempts.TryGetValue(key, out LoginAttempt? attempt))
        {
            if (attempts.Count >= MaxEntries)
            {
                Trim(attempts, now, window);
            }
            attempt = new LoginAttempt { WindowStart = now };
            attempts[key] = attempt;
        }
        else if (now - attempt.WindowStart > window)
        {
            attempt.Failures = 0;
            attempt.WindowStart = now;
            attempt.BlockedUntil = default;
        }
        attempt.Failures++;
        attempt.LastSeen = now;
        if (attempt.Failures < max)
        {
            return TimeSpan.Zero;
        }
        attempt.Failures = 0;
        attempt.WindowStart = now;
        attempt.BlockedUntil = now + block;
        return block;
    }

    /// <summary>
    /// Keeps the table bounded when it is full: first drop entries that are
    /// neither blocked nor inside their counting window, then evict the least
    /// recently seen rows.
    /// </summary>
    private static void Trim(Dictionary<string, LoginAttempt> attempts, DateTimeOffset now, TimeSpan window)
    {
        foreach (var (key, attempt) in attempts.ToList())
        {
            if (now > attempt.BlockedUntil && now - attempt.WindowStart > window)
            {
                attempts.Remove(key);
            }
        }
        while (attempts.Count >= MaxEntries)
        {
            string? oldestKey = null;
            DateTimeOffset oldest = default;
            foreach (var (key, attempt) in attempts)
            {
                if (oldestKey is null || attempt.LastSeen < oldest)
                {
                    oldestKey = key;
                    oldest = attempt.LastSeen;
                }
            }
            if (oldestKey is null)
            {
                return;
            }
            attempts.Remove(oldestKey);
        }
    }

    public int EmailEntries
    {
        get { lock (_gate) { return _byEmail.Count; } }
    }

    public int IpEntries
    {
        get { lock (_gate) { return _byIp.Count; } }
    }
}

public static class HttpAudit
{
    public static string RetryAfterHeader(TimeSpan duration)
    {
        long seconds = (long)Math.Ceiling(duration.TotalSeconds);
        if (seconds < 1)
        {
            seconds = 1;
        }
        return seconds.ToString();
    }

    /// <summary>
    /// The audit identity of an HTTP caller. X-Forwarded-For is only read when
    /// the immediate peer is one of the configured trusted proxies: without
    /// that configuration the header is just a client-supplied string, and
    /// trusting it would let any caller pick its own throttling bucket or pass
    /// the loopback admin check. With trusted proxies the rightmost address
    /// that is not itself a trusted proxy is the client.
    /// </summary>
    public static string RequestHost(Microsoft.AspNetCore.Http.HttpContext context,
        IReadOnlyList<IPNetwork>? trustedProxies = null)
    {
        IPAddress? address = context.Connection.RemoteIpAddress;
        if (address is null)
        {
            return "";
        }
        address = Unmap(address);
        if (trustedProxies is null || trustedProxies.Count == 0 || !IsTrusted(address, trustedProxies))
        {
            return address.ToString();
        }
        string forwarded = context.Request.Headers["X-Forwarded-For"].ToString();
        string[] hops = forwarded.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (int i = hops.Length - 1; i >= 0; i--)
        {
            // A malformed hop makes the whole chain untrustworthy, so fall back
            // to the peer address instead of guessing which entry was real.
            if (!IPAddress.TryParse(hops[i], out IPAddress? hop))
            {
                break;
            }
            hop = Unmap(hop);
            if (!IsTrusted(hop, trustedProxies))
            {
                return hop.ToString();
            }
        }
        return address.ToString();
    }

    private static IPAddress Unmap(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static bool IsTrusted(IPAddress address, IReadOnlyList<IPNetwork> trustedProxies)
    {
        foreach (IPNetwork network in trustedProxies)
        {
            if (network.Contains(address))
            {
                return true;
            }
        }
        return false;
    }

    public static bool RemoteIsLoopback(string remote)
    {
        if (IPAddress.TryParse(remote, out IPAddress? address))
        {
            return IPAddress.IsLoopback(address);
        }
        return false;
    }
}

/// <summary>
/// Fixed-window per-address throttle for the public write endpoints. An
/// unauthenticated caller must not be able to drive unbounded password
/// hashing, account writes or audit rows, so every such request takes a slot
/// here before it reaches the handler. The map is bounded and in memory: it
/// only mirrors recent traffic and needs no durability across a restart.
/// </summary>
public sealed class RequestLimiter
{
    public const int MaxEntries = 8192;

    private sealed class Window
    {
        public long StartMs;
        public int Count;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Window> _windows = new(StringComparer.Ordinal);

    /// <summary>
    /// Takes one slot for <paramref name="key"/> and reports how long the caller
    /// must wait when the window is full. Zero means the request may proceed.
    /// </summary>
    public TimeSpan Take(string key, int max, TimeSpan window, DateTimeOffset now)
    {
        if (key.Length == 0 || max <= 0 || window <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }
        long nowMs = now.ToUnixTimeMilliseconds();
        long windowMs = (long)window.TotalMilliseconds;
        lock (_gate)
        {
            if (!_windows.TryGetValue(key, out Window? entry))
            {
                if (_windows.Count >= MaxEntries)
                {
                    Trim(nowMs, windowMs);
                }
                entry = new Window { StartMs = nowMs };
                _windows[key] = entry;
            }
            else if (nowMs - entry.StartMs >= windowMs)
            {
                entry.StartMs = nowMs;
                entry.Count = 0;
            }
            entry.Count++;
            return entry.Count <= max
                ? TimeSpan.Zero
                : TimeSpan.FromMilliseconds(entry.StartMs + windowMs - nowMs);
        }
    }

    public int Entries
    {
        get { lock (_gate) { return _windows.Count; } }
    }

    /// <summary>Drops windows that are already over, then the oldest ones.</summary>
    private void Trim(long nowMs, long windowMs)
    {
        foreach (var (key, entry) in _windows.ToList())
        {
            if (nowMs - entry.StartMs >= windowMs)
            {
                _windows.Remove(key);
            }
        }
        while (_windows.Count >= MaxEntries)
        {
            string? oldestKey = null;
            long oldest = long.MaxValue;
            foreach (var (key, entry) in _windows)
            {
                if (entry.StartMs < oldest)
                {
                    oldest = entry.StartMs;
                    oldestKey = key;
                }
            }
            if (oldestKey is null)
            {
                return;
            }
            _windows.Remove(oldestKey);
        }
    }
}
