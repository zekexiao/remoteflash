using System.Text.Json.Nodes;

namespace Remoteflash.Master;

public sealed partial class PlanService
{
    private static JsonObject Subscription(string user, string plan, long start, long end, string fallback) => new()
    {
        ["userId"] = user, ["planId"] = plan, ["startsAt"] = start, ["expiresAt"] = end == 0 ? null : end,
        ["fallbackPlanId"] = fallback == "" ? null : fallback, ["paused"] = false, ["pausedAt"] = null
    };

    private static long End(long start, long days) => days is > 0 and <= 365000
        ? checked(start + days * 86400) : throw Bad("Invalid duration");

    private IEnumerable<string> Users(JsonObject request)
    {
        var ids = request["userIds"]?.AsArray().Select(n => n?.GetValue<string>() ?? "").Distinct().ToArray()
            ?? [Text(request, "userId")];
        if (ids.Length == 0) throw Bad("Users required");
        foreach (string id in ids)
        {
            if (!_accounts.Users.ContainsKey(id)) throw new AccountException(404, "not_found", "Unknown account");
            yield return id;
        }
    }

    private JsonObject Initial(AccountUser user)
    {
        var plan = _entries.GetValueOrDefault("plan:" + user.Plan) ?? _default;
        long days = Number(plan, "durationDays");
        return Subscription(user.Id, Text(plan, "id"), user.CreatedAt,
            days > 0 ? End(user.CreatedAt, days) : 0, Text(plan, "fallbackPlanId"));
    }

    // A pending assignment supersedes the current one at startsAt. Resolution is
    // independent of timers, including immediately after an offline interval.
    private JsonObject Current(string userId, long now, out string key)
    {
        key = "sub:" + userId;
        if (_entries.TryGetValue(key + ":pending", out var pending) && Number(pending, "startsAt") <= now)
        {
            key += ":pending";
            return pending;
        }
        if (_entries.TryGetValue(key, out var active)) return active;
        if (_accounts.Users.TryGetValue(userId, out var user)) return Initial(user);
        return Subscription(userId, Text(_default, "id"), now, 0, "");
    }

    private void Subscribe(Dictionary<string, JsonObject> entries, JsonObject request, long now)
    {
        long start = Number(request, "startsAt"), end = Number(request, "expiresAt"), days = Number(request, "days");
        if (start == 0) start = now;
        if (start < 0 || end < 0 || days < 0) throw Bad("Invalid subscription dates");
        foreach (string user in Users(request))
        {
            var current = Current(user, now, out var key);
            var sub = Copy(current);
            switch (Text(request, "action"))
            {
                case "assign":
                    string id = Text(request, "planId");
                    var plan = Enabled(entries, id);
                    string fallback = Text(request, "fallbackPlanId");
                    if (fallback == "") fallback = Text(plan, "fallbackPlanId");
                    if (fallback != "") _ = Enabled(entries, fallback);
                    if (fallback == id) throw Bad("Cannot fall back to the same plan");
                    if (days == 0) days = Number(plan, "durationDays");
                    if (end == 0 && days > 0) end = End(start, days);
                    if (end != 0 && end <= start) throw Bad("Expiry must follow start");
                    key = "sub:" + user;
                    if (start > now)
                    {
                        entries[key] = current;
                        key += ":pending";
                    }
                    else entries.Remove(key + ":pending");
                    sub = Subscription(user, id, start, end, fallback);
                    break;
                case "pause":
                    if (Flag(sub, "paused") || Expired(sub, now)) throw Bad("Cannot pause subscription");
                    sub["paused"] = true;
                    sub["pausedAt"] = now;
                    break;
                case "resume":
                    if (!Flag(sub, "paused")) throw Bad("Subscription is not paused");
                    if (Number(sub, "expiresAt") != 0)
                        sub["expiresAt"] = checked(Number(sub, "expiresAt") + now - Number(sub, "pausedAt"));
                    sub["paused"] = false;
                    sub["pausedAt"] = null;
                    break;
                case "extend":
                    long baseline = Math.Max(Number(sub, "expiresAt"), Flag(sub, "paused") ? Number(sub, "pausedAt") : now);
                    if (end != 0 && end <= baseline) throw Bad("Expiry must increase");
                    sub["expiresAt"] = end == 0 ? End(baseline, days) : end;
                    break;
            }
            entries[key] = sub;
        }
    }

    private static bool Expired(JsonObject sub, long now) => Number(sub, "expiresAt") is > 0 and var end && end <= now;

    private JsonObject Effective(string userId, long now, out long expires, out long nextChange)
    {
        var sub = Current(userId, now, out var key);
        var plan = _entries.GetValueOrDefault("plan:" + Text(sub, "planId"));
        expires = Number(sub, "expiresAt");
        if (plan == null || !Flag(plan, "enabled") || Flag(sub, "paused") || Expired(sub, now))
        {
            expires = 0;
            string fallback = Text(sub, "fallbackPlanId");
            if (plan != null && (fallback == "" || fallback == Text(plan, "id"))) fallback = Text(plan, "fallbackPlanId");
            if (!_entries.TryGetValue("plan:" + fallback, out plan) || !Flag(plan, "enabled")) plan = _default;
        }
        nextChange = expires;
        if (_entries.TryGetValue(key + ":pending", out var pending))
            nextChange = expires == 0 ? Number(pending, "startsAt") : Math.Min(expires, Number(pending, "startsAt"));
        return plan;
    }

    internal string EffectiveId(string userId)
    {
        lock (_gate) return Text(Effective(userId, Now, out _, out _), "id");
    }
}
