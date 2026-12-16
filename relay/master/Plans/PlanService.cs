using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace Remoteflash.Master;

internal sealed class PlanEntry
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}

// Published entries are immutable. Mutations replace entries in a private copy,
// then publish only after the database transaction succeeds under the account lock.
public sealed partial class PlanService
{
    private readonly Store _store;
    private readonly AccountData _accounts;
    private readonly object _gate;
    private Dictionary<string, JsonObject> _entries;
    private JsonObject _default = null!;
    private bool _hasOrganizationRules;
    internal TimeProvider Clock { get; set; } = TimeProvider.System;
    private long Now => Clock.GetUtcNow().ToUnixTimeSeconds();
    private static AccountException Bad(string message) => new(400, "bad_plan", message);
    private static string Text(JsonObject obj, string key) => obj[key]?.GetValue<string>()?.Trim() ?? "";
    private static long Number(JsonObject obj, string key) => obj[key]?.Deserialize<long>() ?? 0;
    private static bool Flag(JsonObject obj, string key) => obj[key]?.GetValue<bool>() ?? false;
    private static JsonObject Copy(JsonObject obj) => obj.DeepClone().AsObject();
    private static IEnumerable<JsonObject> Rows(Dictionary<string, JsonObject> entries, string prefix) =>
        entries.Where(p => p.Key.StartsWith(prefix, StringComparison.Ordinal)).Select(p => p.Value);
    private static JsonObject Default(Dictionary<string, JsonObject> entries) =>
        Rows(entries, "plan:").Single(p => Flag(p, "isDefault"));
    internal string DefaultId { get { lock (_gate) return Text(_default, "id"); } }
    internal bool HasPlan(string id) { lock (_gate) return _entries.ContainsKey("plan:" + id); }

    internal PlanService(Store store, AccountData accounts, object gate)
    {
        _store = store;
        _accounts = accounts;
        _gate = gate;
        _entries = store.EnterpriseTransaction(db => db.PlanEntries.AsNoTracking().AsEnumerable()
            .ToDictionary(r => r.Key, r => JsonNode.Parse(r.Value)!.AsObject()));
        if (_entries.Count == 0)
        {
            var initial = new Dictionary<string, JsonObject>();
            foreach (var (id, name, rate, order) in new[] { ("free", "免费版", 2000, 0), ("pro", "专业版", 20000, 1) })
                Save(initial, new JsonObject { ["id"] = id, ["name"] = name, ["isDefault"] = order == 0,
                    ["sortOrder"] = order, ["isPublic"] = true, ["color"] = order == 0 ? "#64748b" : "#2563eb",
                    ["limits"] = new JsonObject { ["relayVideoKbps"] = rate, ["sessionKbps"] = rate } }, Now);
            Commit(initial);
        }
        else RefreshIndexes();
    }

    private void RefreshIndexes()
    {
        _default = Default(_entries);
        _hasOrganizationRules = _entries.Keys.Any(k => k.StartsWith("rule:organization:", StringComparison.Ordinal));
    }

    private void Commit(Dictionary<string, JsonObject> next, string? deleted = null, string? replacement = null)
    {
        // Freeze the original term before editing a template. Existing users
        // (including v1 accounts) otherwise need no separate subscription row.
        foreach (var user in _accounts.Users.Values)
            if (_entries.TryGetValue("plan:" + user.Plan, out var previous) &&
                !ReferenceEquals(previous, next.GetValueOrDefault("plan:" + user.Plan)) && !next.ContainsKey("sub:" + user.Id))
                next["sub:" + user.Id] = Initial(user);
        _store.PlanCommitTransaction(db =>
        {
            if (deleted != null)
                db.Users.Where(u => u.Plan == deleted).ExecuteUpdate(s => s.SetProperty(u => u.Plan, replacement!));
            foreach (string key in _entries.Keys.Except(next.Keys))
                db.PlanEntries.Remove(new PlanEntry { Key = key });
            foreach (var (key, value) in next)
            {
                bool exists = _entries.TryGetValue(key, out var old);
                if (ReferenceEquals(value, old)) continue;
                var row = new PlanEntry { Key = key, Value = value.ToJsonString() };
                if (exists) db.PlanEntries.Update(row);
                else db.PlanEntries.Add(row);
            }
            return true;
        });
        if (deleted != null)
            foreach (var user in _accounts.Users.Values.Where(u => u.Plan == deleted)) user.Plan = replacement!;
        _entries = next;
        RefreshIndexes();
    }

    public JsonObject Snapshot()
    {
        lock (_gate)
        {
            static JsonArray ArrayOf(IEnumerable<JsonObject> rows) => new(rows.Select(Copy).ToArray());
            long now = Now;
            IEnumerable<JsonObject> Subscriptions()
            {
                foreach (var user in _accounts.Users.Keys)
                {
                    yield return Current(user, now, out var key);
                    if (_entries.TryGetValue(key + ":pending", out var pending)) yield return pending;
                }
            }
            return new JsonObject
            {
                ["plans"] = ArrayOf(Rows(_entries, "plan:").OrderBy(p => Number(p, "sortOrder")).ThenBy(p => Text(p, "id"))),
                ["subscriptions"] = ArrayOf(Subscriptions().OrderBy(s => Number(s, "startsAt"))),
                ["overrides"] = ArrayOf(RuleSnapshot(now)),
                ["history"] = ArrayOf(Rows(_entries, "history:").OrderByDescending(h => Number(h, "createdAt"))
                    .ThenByDescending(h => Number(h, "revision")))
            };
        }
    }

    public JsonObject Apply(JsonObject request)
    {
        lock (_gate)
        {
            var next = new Dictionary<string, JsonObject>(_entries);
            string? deleted = null, replacement = null;
            long now = Now;
            try
            {
                string id = Text(request, "planId");
                switch (Text(request, "action"))
                {
                    case "save": Save(next, request["plan"]?.AsObject() ?? throw Bad("Plan required"), now); break;
                    case "rollback":
                        if (!next.TryGetValue($"history:{id}:{Number(request, "revision")}", out var history))
                            throw Bad("Unknown revision");
                        var restored = Copy(history["plan"]!.AsObject());
                        restored.Remove("revision");
                        if (next.TryGetValue("plan:" + id, out var current) && Flag(current, "isDefault"))
                            restored["isDefault"] = true;
                        Save(next, restored, now);
                        break;
                    case "delete":
                        deleted = id;
                        replacement = Text(request, "fallbackPlanId");
                        if (replacement == "") replacement = Text(Default(next), "id");
                        Delete(next, id, replacement, now);
                        break;
                    case "override": case "bonus": Rule(next, request, now); break;
                    case "assign": case "pause": case "resume": case "extend": Subscribe(next, request, now); break;
                    default: throw Bad("Unknown plan action");
                }
                _ = Default(next);
            }
            catch (Exception e) when (e is InvalidOperationException or FormatException or JsonException or OverflowException)
            {
                throw Bad("Invalid plan fields or missing default");
            }
            Commit(next, deleted, replacement);
            return Snapshot();
        }
    }

    private static JsonObject Enabled(Dictionary<string, JsonObject> entries, string id) =>
        entries.TryGetValue("plan:" + id, out var plan) && Flag(plan, "enabled") ? plan : throw Bad("Unknown or disabled plan");

    private static void Publish(Dictionary<string, JsonObject> entries, JsonObject plan, long now)
    {
        string id = Text(plan, "id");
        long revision = Number(plan, "revision") + 1;
        plan["revision"] = revision;
        entries["plan:" + id] = plan;
        entries.Add($"history:{id}:{revision}", new JsonObject { ["planId"] = id, ["revision"] = revision,
            ["createdAt"] = now, ["plan"] = Copy(plan) });
    }

    private static void Save(Dictionary<string, JsonObject> entries, JsonObject input, long now)
    {
        string id = Text(input, "id");
        if (id == "") id = Guid.NewGuid().ToString("N");
        if (!Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{1,64}\z")) throw Bad("Invalid plan id");
        entries.TryGetValue("plan:" + id, out var old);
        if (old == null && entries.ContainsKey($"history:{id}:1")) throw Bad("Deleted plan id");
        if (input["revision"] != null && Number(input, "revision") != (old == null ? 0 : Number(old, "revision")))
            throw new AccountException(409, "plan_conflict", "Plan has changed");
        var plan = old == null ? new JsonObject { ["id"] = id, ["description"] = "", ["color"] = "#2563eb",
            ["enabled"] = true, ["isDefault"] = false, ["isPublic"] = false, ["sortOrder"] = 0,
            ["durationDays"] = null, ["fallbackPlanId"] = null, ["limits"] = new JsonObject() } : Copy(old);
        foreach (var (key, value) in input)
            if (key is not ("revision" or "id") && (key == "name" || plan.ContainsKey(key))) plan[key] = value?.DeepClone();
        if (Text(plan, "name").Length is < 1 or > 128 || Text(plan, "description").Length > 4096 ||
            !Regex.IsMatch(Text(plan, "color"), @"\A#[0-9a-fA-F]{6}\z") || Number(plan, "durationDays") is < 0 or > 365000)
            throw Bad("Invalid plan details");
        _ = Number(plan, "sortOrder");
        _ = Flag(plan, "enabled");
        _ = Flag(plan, "isPublic");
        Validate(plan["limits"]?.AsObject() ?? throw Bad("Limits required"));
        string fallback = Text(plan, "fallbackPlanId");
        var seen = new HashSet<string> { id };
        while (fallback != "")
        {
            if (!seen.Add(fallback)) throw Bad("Circular fallback");
            fallback = Text(Enabled(entries, fallback), "fallbackPlanId");
        }
        if (Flag(plan, "isDefault"))
        {
            if (!Flag(plan, "enabled")) throw Bad("Default must be enabled");
            foreach (var other in Rows(entries, "plan:").Where(p => Flag(p, "isDefault") && Text(p, "id") != id).ToArray())
            {
                var demoted = Copy(other);
                demoted["isDefault"] = false;
                Publish(entries, demoted, now);
            }
        }
        else if (old != null && Flag(old, "isDefault")) throw Bad("Choose another default first");
        Publish(entries, plan, now);
    }

    private void Delete(Dictionary<string, JsonObject> entries, string id, string replacement, long now)
    {
        if (!entries.TryGetValue("plan:" + id, out var plan) || Flag(plan, "isDefault")) throw Bad("Cannot delete plan");
        if (replacement == id) throw Bad("Invalid replacement");
        _ = Enabled(entries, replacement);
        entries.Remove("plan:" + id);
        // Freeze affected implicit terms before changing their template. Commit
        // must not introduce old fallback references after normalization below.
        foreach (var user in _accounts.Users.Values.Where(u => u.Plan == id ||
                     (_entries.TryGetValue("plan:" + u.Plan, out var original) && Text(original, "fallbackPlanId") == id)))
            entries.TryAdd("sub:" + user.Id, Initial(user));
        foreach (var (key, row) in entries.ToArray())
        {
            if (key.StartsWith("sub:") && (Text(row, "planId") == id || Text(row, "fallbackPlanId") == id))
            {
                var sub = Copy(row);
                if (Text(row, "planId") == id) sub["planId"] = replacement;
                if (Text(row, "fallbackPlanId") == id) sub["fallbackPlanId"] = replacement;
                if (Text(sub, "fallbackPlanId") == Text(sub, "planId")) sub["fallbackPlanId"] = null;
                entries[key] = sub;
            }
            if (key.StartsWith("plan:") && Text(row, "fallbackPlanId") == id)
            {
                var changed = Copy(row);
                string target = replacement;
                while (target != "" && target != id && target != Text(row, "id"))
                    target = Text(entries["plan:" + target], "fallbackPlanId");
                changed["fallbackPlanId"] = target == "" ? replacement : null;
                Publish(entries, changed, now);
            }
        }
    }
}
