using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace Remoteflash.Master;

/// <summary>
/// Explicit price book, immutable usage statements and local settlement
/// records. No payment provider is contacted: currency and unit prices must be
/// configured deliberately, and a settlement records an externally verified
/// payment reference with the exact currency and amount.
///
/// All amounts are exact integer micros of the configured ISO currency
/// (1 unit = 1,000,000 micros). Usage is metered per UTC day and attributed to
/// the plan in force when the resource was charged. A statement covers the
/// half-open UTC-day range [periodStart, periodEnd), requires a closed period,
/// and is immutable once created; generating the same range again returns the
/// same statement. Settlement is idempotent for the same external reference
/// and rejects a different reference/amount/currency.
/// </summary>
public sealed class BillingService
{
    private readonly AccountService _account;
    internal Func<long> Clock { get; set; } = () => (long)Protocol.NowSeconds();
    private static AccountException Bad(string code, string message) => new(400, code, message);

    public BillingService(AccountService account) => _account = account;
    private object Gate => _account.ResourceGate;
    private Store Store => _account.Store;
    private static long Now() => (long)Protocol.NowSeconds();

    private static readonly HashSet<string> RateFields =
        ["dailySubscriptionMicros", "sessionSecondMicros", "relayByteMicros", "fileByteMicros"];

    private static JsonObject EmptyConfig() => new()
    {
        ["configured"] = false,
        ["currency"] = null,
        ["plans"] = new JsonObject(),
    };

    public JsonObject GetConfig()
    {
        lock (Gate)
        {
            var row = Store.EnterpriseTransaction(db => db.BillingConfigs.AsNoTracking().SingleOrDefault());
            if (row is null || row.Json.Length == 0) return EmptyConfig();
            var parsed = JsonNode.Parse(row.Json)?.AsObject() ?? EmptyConfig();
            parsed["configured"] = true;
            return parsed;
        }
    }

    private static long IntegerMicros(JsonNode? node, string errorCode, string message)
    {
        if (node is null) throw Bad(errorCode, message);
        if (long.TryParse(node.ToJsonString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long value) &&
            value >= 0)
            return value;
        throw Bad(errorCode, message);
    }

    public JsonObject SetConfig(JsonObject request)
    {
        lock (Gate)
        {
            string currency = request["currency"]?.GetValue<string>()?.Trim().ToUpperInvariant() ?? "";
            if (currency.Length != 3 || !currency.All(c => c is >= 'A' and <= 'Z'))
                throw Bad("bad_billing_currency", "Currency must be a three-letter ISO code");
            JsonObject inputPlans = request["plans"]?.AsObject()
                ?? throw Bad("bad_billing_rates", "Plans rate table required");
            var plans = new JsonObject();
            foreach (var (planId, value) in inputPlans)
            {
                if (planId.Length is < 1 or > 64 || !_account.Plans.HasPlan(planId))
                    throw Bad("bad_billing_plan", "Unknown plan: " + planId);
                if (value is not JsonObject rates)
                    throw Bad("bad_billing_rates", "Rate object required for " + planId);
                var normalized = new JsonObject();
                foreach (var (field, number) in rates)
                {
                    if (!RateFields.Contains(field))
                        throw Bad("bad_billing_rate", "Unknown rate field: " + field);
                    if (number is null) continue;
                    long amount = IntegerMicros(number, "bad_billing_rate", "Rate must be an integer micro amount");
                    normalized[field] = amount;
                }
                plans[planId] = normalized;
            }
            var clean = new JsonObject { ["currency"] = currency, ["plans"] = plans };
            string json = clean.ToJsonString();
            Store.EnterpriseTransaction(db =>
            {
                var row = db.BillingConfigs.SingleOrDefault();
                if (row is null) db.BillingConfigs.Add(new BillingConfigRow { Singleton = true, Json = json });
                else row.Json = json;
                return true;
            });
            clean["configured"] = true;
            return clean;
        }
    }

    /// <summary>Records the plan in force for today for every active account.</summary>
    public int RecordSubscriptionDay()
    {
        lock (Gate)
        {
            long day = ResourceService.Day(Clock());
            return Store.EnterpriseTransaction(db =>
            {
                int changed = 0;
                foreach (string id in db.Users.AsNoTracking().Where(u => u.Status == "active").Select(u => u.Id).ToList())
                {
                    string plan = _account.Plans.Resolve(id)["planId"]?.ToString() ?? "";
                    if (plan.Length == 0) continue;
                    var existing = db.SubscriptionDays.Find(id, day);
                    if (existing is null)
                    {
                        db.SubscriptionDays.Add(new SubscriptionDayRow { UserId = id, Day = day, PlanId = plan });
                        changed++;
                    }
                    else if (existing.PlanId != plan)
                    {
                        existing.PlanId = plan;
                        changed++;
                    }
                }
                return changed;
            });
        }
    }

    public JsonObject GenerateStatement(string userId, long periodStart, long periodEnd)
    {
        if (!AccountService.ValidUserId(userId)) throw new AccountException(404, "not_found", "Unknown account");
        if (periodStart < 0 || periodStart % 86400 != 0 || periodEnd % 86400 != 0 || periodEnd <= periodStart ||
            periodEnd - periodStart > 366L * 86400)
            throw Bad("bad_billing_period", "Period must be a bounded range of whole UTC days");
        long now = Clock();
        if (periodEnd > ResourceService.Day(now) * 86400)
            throw new AccountException(409, "period_open", "Billing period must contain completed UTC days");
        lock (Gate)
        {
            JsonObject? config = null;
            return Store.EnterpriseTransaction(db =>
            {
                var existing = db.BillingStatements.AsNoTracking()
                    .SingleOrDefault(s => s.UserId == userId && s.PeriodStart == periodStart && s.PeriodEnd == periodEnd);
                if (existing is not null) return Describe(existing);
                UserRow? user = db.Users.AsNoTracking().SingleOrDefault(u => u.Id == userId);
                if (user is null) throw new AccountException(404, "not_found", "Unknown account");
                string org = EnterpriseDirectory.OrganizationFor(db, userId)?.Id ?? "";
                config = ReadConfig(db) ?? throw new AccountException(409, "billing_not_configured",
                    "Configure billing currency and rates before generating statements");
                string currency = config["currency"]!.GetValue<string>();
                JsonObject configuredPlans = config["plans"]!.AsObject();
                long startDay = periodStart / 86400, endDay = periodEnd / 86400;
                var meterRows = db.BillingMeters.AsNoTracking()
                    .Where(m => m.Actor == userId && m.Day >= startDay && m.Day < endDay).ToList();
                var subscriptionRows = db.SubscriptionDays.AsNoTracking()
                    .Where(s => s.UserId == userId && s.Day >= startDay && s.Day < endDay).ToList();
                var lines = new JsonArray();
                long total = 0;
                JsonObject Rates(string planId) => configuredPlans[planId]?.AsObject()
                    ?? throw new AccountException(409, "billing_rate_missing", "No billing rate for plan " + planId);

                foreach (var group in subscriptionRows.GroupBy(s => s.PlanId).OrderBy(g => g.Key, StringComparer.Ordinal))
                {
                    var rates = Rates(group.Key);
                    long days = group.Count();
                    long rate = rates["dailySubscriptionMicros"]?.GetValue<long>() ?? 0;
                    long amount = Multiply(days, rate);
                    if (days > 0)
                        lines.Add(Line(userId, org, group.Key, "subscription_day", days, rate, amount));
                    total = checked(total + amount);
                }

                foreach (var group in meterRows.GroupBy(m => m.PlanId).OrderBy(g => g.Key, StringComparer.Ordinal))
                {
                    var rates = Rates(group.Key);
                    foreach (var (category, quantity, rateField) in new[]
                             {
                                 ("session_seconds", group.Sum(m => m.Seconds), "sessionSecondMicros"),
                                 ("relay_bytes", group.Sum(m => m.RelayBytes), "relayByteMicros"),
                                 ("file_bytes", group.Sum(m => m.FileBytes), "fileByteMicros"),
                             })
                    {
                        if (quantity <= 0) continue;
                        long rate = rates[rateField]?.GetValue<long>() ?? 0;
                        long amount = Multiply(quantity, rate);
                        lines.Add(Line(userId, org, group.Key, category, quantity, rate, amount));
                        total = checked(total + amount);
                    }
                }

                var statement = new BillingStatementRow
                {
                    Id = Guid.NewGuid().ToString("N"),
                    UserId = userId,
                    Org = org,
                    PeriodStart = periodStart,
                    PeriodEnd = periodEnd,
                    Currency = currency,
                    AmountMicros = total,
                    Status = "open",
                    CreatedAt = now,
                    LinesJson = lines.ToJsonString(),
                };
                db.BillingStatements.Add(statement);
                db.SaveChanges();
                return Describe(statement);
            });
        }
    }

    private static JsonObject Line(string userId, string org, string planId, string category,
        long quantity, long unitRateMicros, long amountMicros) => new()
    {
        ["userId"] = userId,
        ["organization"] = org,
        ["planId"] = planId,
        ["category"] = category,
        ["quantity"] = quantity,
        ["unitRateMicros"] = unitRateMicros,
        ["amountMicros"] = amountMicros,
    };

    private static long Multiply(long quantity, long rate)
    {
        try { return checked(quantity * rate); }
        catch (OverflowException) { throw new AccountException(400, "amount_overflow", "Billing amount overflow"); }
    }

    public JsonObject ListStatements(string? userId = null, int limit = 100)
    {
        lock (Gate)
        {
            return Store.EnterpriseTransaction(db =>
            {
                var query = db.BillingStatements.AsNoTracking().AsQueryable();
                if (!string.IsNullOrEmpty(userId)) query = query.Where(s => s.UserId == userId);
                var rows = query.OrderByDescending(s => s.CreatedAt).ThenBy(s => s.Id).Take(Math.Clamp(limit, 1, 500)).ToList();
                var list = new JsonArray();
                foreach (var row in rows) list.Add(Describe(row));
                return new JsonObject { ["statements"] = list };
            });
        }
    }

    public JsonObject SettleStatement(string id, JsonObject request)
    {
        if (id.Length == 0) throw new AccountException(404, "not_found", "Statement not found");
        string externalRef = request["externalRef"]?.GetValue<string>()?.Trim() ?? "";
        string currency = request["currency"]?.GetValue<string>()?.Trim().ToUpperInvariant() ?? "";
        long amount = IntegerMicros(request["amountMicros"], "bad_billing_settlement",
            "amountMicros must be a non-negative integer");
        if (externalRef.Length is < 1 or > 128 || externalRef.Any(char.IsControl))
            throw Bad("bad_billing_settlement", "externalRef required");
        if (currency.Length != 3 || !currency.All(c => c is >= 'A' and <= 'Z'))
            throw Bad("bad_billing_settlement", "currency required");
        if (amount < 0) throw Bad("bad_billing_settlement", "amountMicros cannot be negative");
        long now = Clock();
        lock (Gate)
        {
            return Store.EnterpriseTransaction(db =>
            {
                var row = db.BillingStatements.AsNoTracking().SingleOrDefault(s => s.Id == id)
                    ?? throw new AccountException(404, "not_found", "Statement not found");
                if (row.Status == "settled")
                {
                    if (row.Currency == currency && row.AmountMicros == amount && row.ExternalRef == externalRef)
                        return Describe(row);
                    throw new AccountException(409, "settlement_conflict", "Statement already settled with different details");
                }
                if (row.Status != "open" || row.Currency != currency || row.AmountMicros != amount)
                    throw new AccountException(409, "settlement_mismatch", "Statement currency or amount does not match");
                if (db.BillingStatements.Any(s => s.Id != id && s.Currency == currency && s.ExternalRef == externalRef))
                    throw new AccountException(409, "external_ref_used", "External settlement reference already used");
                db.Database.ExecuteSql($"""
                    UPDATE rf_billing_statements SET status='settled', external_ref={externalRef}, settled_at={now}
                    WHERE id={id} AND status='open' AND currency={currency} AND amount_micros={amount}
                    """);
                var updated = db.BillingStatements.AsNoTracking().Single(s => s.Id == id);
                return Describe(updated);
            });
        }
    }

    public JsonObject VoidStatement(string id, string reason)
    {
        reason = reason.Trim();
        if (reason.Length is < 1 or > 200 || reason.Any(char.IsControl))
            throw Bad("bad_billing_void", "reason required");
        lock (Gate)
        {
            long now = Clock();
            return Store.EnterpriseTransaction(db =>
            {
                var row = db.BillingStatements.AsNoTracking().SingleOrDefault(s => s.Id == id)
                    ?? throw new AccountException(404, "not_found", "Statement not found");
                if (row.Status == "void") return Describe(row);
                if (row.Status == "settled")
                    throw new AccountException(409, "settlement_conflict", "Settled statement cannot be voided");
                db.Database.ExecuteSql($"UPDATE rf_billing_statements SET status='void', settled_at={now} WHERE id={id} AND status='open'");
                return Describe(db.BillingStatements.AsNoTracking().Single(s => s.Id == id));
            });
        }
    }

    private static JsonObject? ReadConfig(MasterDbContext db)
    {
        var row = db.BillingConfigs.AsNoTracking().SingleOrDefault();
        if (row is null || row.Json.Length == 0) return null;
        try { return JsonNode.Parse(row.Json)?.AsObject(); }
        catch (JsonException) { return null; }
    }

    internal static JsonObject Describe(BillingStatementRow row)
    {
        JsonArray lines;
        try { lines = JsonNode.Parse(row.LinesJson)?.AsArray() ?? new JsonArray(); }
        catch (JsonException) { lines = new JsonArray(); }
        string amount = (row.AmountMicros / 1_000_000m).ToString("0.######", CultureInfo.InvariantCulture);
        return new JsonObject
        {
            ["id"] = row.Id,
            ["userId"] = row.UserId,
            ["organization"] = row.Org,
            ["periodStart"] = row.PeriodStart,
            ["periodEnd"] = row.PeriodEnd,
            ["currency"] = row.Currency,
            ["amountMicros"] = row.AmountMicros,
            ["amount"] = amount,
            ["status"] = row.Status,
            ["externalRef"] = row.ExternalRef,
            ["settledAt"] = row.SettledAt,
            ["createdAt"] = row.CreatedAt,
            ["lines"] = lines,
        };
    }
}
