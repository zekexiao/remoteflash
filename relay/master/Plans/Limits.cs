using System.Text.Json;
using System.Text.Json.Nodes;

namespace Remoteflash.Master;

public sealed partial class PlanService
{
    private static readonly HashSet<string> Permissions = new(("control accept input keyboard mouse ime clipboardRead " +
        "clipboardWrite upload download browse delete rename createDirectory audio hevc h264 chroma444 chroma420 " +
        "originalResolution customQuality customFps share lanEnabled p2pEnabled relayEnabled lanAudio p2pAudio relayAudio").Split(' '));
    private static readonly HashSet<string> Numbers = new(("maxDevices maxOnlineDevices maxLogins maxOutgoing maxIncoming " +
        "maxPerDevice maxRelaySessions maxDurationSeconds idleTimeoutSeconds dailySeconds monthlySeconds maxShares " +
        "sessionKbps accountKbps organizationKbps dailyRelayBytes monthlyRelayBytes periodRelayBytes resetDay weight " +
        "throttleKbps maxFileBytes maxBatchBytes uploadKbps downloadKbps dailyFileBytes monthlyFileBytes").Split(' ')
        .Concat(from path in new[] { "lan", "p2p", "relay" } from field in new[] { "VideoKbps", "Fps", "Width", "Height", "FileKbps" }
                select path + field));

    private static void Validate(JsonObject limits, bool bonus = false)
    {
        foreach (var (name, value) in limits)
        {
            if (bonus && (!Numbers.Contains(name) || value == null || name == "resetDay")) throw Bad("Numeric bonuses required");
            if (Numbers.Contains(name))
            {
                if (value == null) continue;
                long n = Number(limits, name);
                if (n < 0 || (name == "resetDay" && n is < 1 or > 31) ||
                    (!name.EndsWith("Bytes") && n > int.MaxValue)) throw Bad("Invalid limit: " + name);
            }
            else if (Permissions.Contains(name)) _ = Flag(limits, name);
            else if (name == "nodeGroups")
            {
                if (value != null && value.AsArray().Any(n => string.IsNullOrWhiteSpace(n?.GetValue<string>())))
                    throw Bad("Invalid node groups");
            }
            else if (name is "onExhausted" or "excessSessions" or "excessDevices")
            {
                if (value != null && Text(limits, name) is not ("deny" or "disconnect") &&
                    !(name == "onExhausted" && Text(limits, name) == "throttle")) throw Bad("Invalid policy");
            }
            else throw Bad("Unknown limit: " + name);
        }
    }

    // Select by time, not by the storage slot: no sweeper is needed when a
    // scheduled rule takes over. Its expiry must not resurrect its predecessor.
    private (JsonObject? Current, JsonObject? Pending) RuleSlots(string key, long now)
    {
        var current = _entries.GetValueOrDefault(key);
        var pending = _entries.GetValueOrDefault(key + ":pending");
        // Older databases stored a future rule in the main slot.
        if (current != null && Number(current, "startsAt") > now)
        {
            pending ??= current;
            current = null;
        }
        if (pending != null && Number(pending, "startsAt") <= now) return (pending, null);
        return (current, pending);
    }

    private JsonObject? ActiveRule(string key, long now, out long boundary)
    {
        var (current, pending) = RuleSlots(key, now);
        boundary = pending == null ? 0 : Number(pending, "startsAt");
        if (current == null || Expired(current, now)) return null;
        long end = Number(current, "expiresAt");
        if (end > 0 && (boundary == 0 || end < boundary)) boundary = end;
        return current;
    }

    private IEnumerable<JsonObject> RuleSnapshot(long now)
    {
        const string suffix = ":pending";
        foreach (string key in _entries.Keys.Where(k => k.StartsWith("rule:", StringComparison.Ordinal))
                     .Select(k => k.EndsWith(suffix, StringComparison.Ordinal) ? k[..^suffix.Length] : k).Distinct())
        {
            var (current, pending) = RuleSlots(key, now);
            if (current != null) yield return current;
            if (pending == null) continue;
            var future = Copy(pending);
            future["pending"] = true;
            yield return future;
        }
    }

    private void Rule(Dictionary<string, JsonObject> entries, JsonObject request, long now)
    {
        bool bonus = Text(request, "action") == "bonus";
        string scope = Text(request, "scope");
        if (scope == "org") scope = "organization";
        if (scope == "" && bonus) scope = "user";
        if (scope is not ("user" or "device" or "organization" or "global")) throw Bad("Invalid scope");
        string target = scope == "global" ? "" : Text(request, "targetId");
        IEnumerable<string> targets = scope == "user" && target == "" ? Users(request) : [target];
        long start = Number(request, "startsAt"), end = Number(request, "expiresAt");
        if (start == 0) start = now;
        if (end == 0 && Number(request, "days") != 0) end = End(start, Number(request, "days"));
        if (start < 0 || (end != 0 && end <= start)) throw Bad("Invalid override dates");
        var limits = request["limits"]?.AsObject() ?? throw Bad("Limits required");
        Validate(limits, bonus);
        if (limits.Count != 0 && Flag(request, "pending") && start <= now)
            throw Bad("Scheduled rule must start in the future");
        if (bonus && limits.Count != 0 && end == 0) throw Bad("Bonus expiry required");
        foreach (var id in targets)
        {
            if ((scope != "global" && id == "") || (scope == "user" && !_accounts.Users.ContainsKey(id)) ||
                (scope == "device" && !_accounts.Devices.ContainsKey(id)) ||
                (scope == "organization" && !_store.EnterpriseTransaction(db => db.Organizations.Any(o => o.Id == id))))
                throw Bad("Unknown override target");
            string key = $"rule:{scope}:{id}:{(bonus ? "bonus" : "override")}";
            var (current, pending) = RuleSlots(key, now);
            if (limits.Count == 0)
            {
                if (Flag(request, "pending") || start > now) pending = null;
                else if (request.ContainsKey("pending")) current = null;
                else current = pending = null;
            }
            else
            {
                var row = new JsonObject { ["scope"] = scope, ["targetId"] = id, ["bonus"] = bonus,
                    ["startsAt"] = start, ["expiresAt"] = end == 0 ? null : end, ["limits"] = Copy(limits) };
                if (start > now) pending = row;
                else
                {
                    current = row;
                    if (Flag(request, "pending")) pending = null;
                }
            }
            if (current == null) entries.Remove(key); else entries[key] = current;
            if (pending == null) entries.Remove(key + ":pending"); else entries[key + ":pending"] = pending;
        }
    }

    private static void Merge(JsonObject limits, JsonObject sources, JsonObject layer, string source,
        bool hard = false, bool bonus = false)
    {
        foreach (var (key, value) in layer)
        {
            JsonNode? result = value?.DeepClone();
            if (bonus)
            {
                if (limits[key] == null) continue;
                long amount = Number(layer, key), current = Number(limits, key);
                long ceiling = key.EndsWith("Bytes") ? long.MaxValue : int.MaxValue;
                result = current > ceiling - amount ? ceiling : current + amount;
            }
            if (hard)
            {
                if (value == null) continue;
                if (limits[key] != null)
                {
                    if (Permissions.Contains(key) && !Flag(limits, key)) continue;
                    if (Numbers.Contains(key) && key != "resetDay" && (Number(limits, key) < Number(layer, key) ||
                        (source == "global" && Number(limits, key) == Number(layer, key)))) continue;
                    if (key == "nodeGroups")
                    {
                        var allowed = value.AsArray().Select(n => n!.GetValue<string>()).ToHashSet();
                        result = new JsonArray(limits[key]!.AsArray().Where(n => allowed.Contains(n!.GetValue<string>()))
                            .Select(n => n!.DeepClone()).ToArray());
                    }
                }
            }
            limits[key] = result;
            sources[key] = source;
        }
    }

    // Called under the account lock, before inserting a device or issuing a token.
    // An organization ceiling also bounds the total across all of its members,
    // even when an individual account has a smaller limit.
    internal bool AtCapacity(string userId, string field, IEnumerable<string> owners)
    {
        if (Resolve(userId)["limits"]![field] is JsonNode limit && owners.LongCount(id => id == userId) >= limit.Deserialize<long>())
            return true;
        if (!_hasOrganizationRules) return false;
        long now = Now;
        return _store.EnterpriseTransaction(db =>
        {
            string? org = EnterpriseDirectory.OrganizationFor(db, userId)?.Id;
            if (org == null || ActiveRule($"rule:organization:{org}:override", now, out _)?["limits"]![field] is not JsonNode ceiling)
                return false;
            var members = db.Members.Where(m => m.Org == org).Select(m => m.Member).ToHashSet();
            return owners.LongCount(members.Contains) >= ceiling.Deserialize<long>();
        });
    }

    public JsonObject Resolve(string userId, string? deviceId = null, string? organizationId = null)
    {
        lock (_gate)
        {
            long now = Now;
            var plan = Effective(userId, now, out long expires, out long nextChange);
            var limits = new JsonObject();
            var sources = new JsonObject();
            var standard = _default;
            if (standard != plan) Merge(limits, sources, standard["limits"]!.AsObject(), "default");
            Merge(limits, sources, plan["limits"]!.AsObject(), "plan");
            if (string.IsNullOrEmpty(organizationId) && _hasOrganizationRules)
                organizationId = _store.EnterpriseTransaction(db => EnterpriseDirectory.OrganizationFor(db, userId)?.Id);
            void Layer(string scope, string? id, bool hard = false, bool bonus = false)
            {
                if (id == null) return;
                var rule = ActiveRule($"rule:{scope}:{id}:{(bonus ? "bonus" : "override")}", now, out long boundary);
                if (boundary > 0 && (nextChange == 0 || boundary < nextChange)) nextChange = boundary;
                if (rule != null) Merge(limits, sources, rule["limits"]!.AsObject(), bonus ? "bonus" : scope, hard, bonus);
            }
            Layer("user", userId);
            Layer("device", deviceId);
            Layer("global", "", bonus: true);
            Layer("organization", organizationId, bonus: true);
            Layer("user", userId, bonus: true);
            Layer("device", deviceId, bonus: true);
            Layer("organization", organizationId, hard: true);
            Layer("global", "", hard: true);
            return new JsonObject { ["planId"] = Text(plan, "id"), ["name"] = Text(plan, "name"),
                ["revision"] = Number(plan, "revision"), ["expiresAt"] = expires == 0 ? null : expires,
                ["nextChangeAt"] = nextChange == 0 ? null : nextChange,
                ["limits"] = limits, ["sources"] = sources };
        }
    }
}
