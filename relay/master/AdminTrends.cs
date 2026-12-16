using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace Remoteflash.Master;

public sealed class AdminTrends
{
    public static JsonObject Build(Store store, int requestedDays)
    {
        int days = Math.Clamp(requestedDays <= 0 ? 30 : requestedDays, 1, 90);
        long now = (long)Protocol.NowSeconds();
        long today = now / 86400;
        long start = today - days + 1;
        long end = today + 1;
        return store.EnterpriseTransaction(db =>
        {
            var users = db.Users.AsNoTracking().Select(u => u.CreatedAt / 86400).ToList();
            var devices = db.Devices.AsNoTracking().Select(d => d.CreatedAt / 86400).ToList();
            var usageSql = db.Database.IsSqlite()
                ? $"""
                    SELECT day AS "Day", COALESCE(SUM(relay_bytes),0) AS "RelayBytes", COALESCE(SUM(reserved),0) AS "ReservedBytes",
                           COALESCE(SUM(file_bytes),0) AS "FileBytes", COALESCE(SUM(file_reserved),0) AS "FileReservedBytes"
                    FROM rf_resource_usage WHERE day >= {start} AND day < {end} GROUP BY day
                    """
                : $"""
                    SELECT day AS "Day", CAST(COALESCE(SUM(relay_bytes),0) AS BIGINT) AS "RelayBytes",
                           CAST(COALESCE(SUM(reserved),0) AS BIGINT) AS "ReservedBytes",
                           CAST(COALESCE(SUM(file_bytes),0) AS BIGINT) AS "FileBytes",
                           CAST(COALESCE(SUM(file_reserved),0) AS BIGINT) AS "FileReservedBytes"
                    FROM rf_resource_usage WHERE day >= {start} AND day < {end} GROUP BY day
                    """;
            var usage = db.Database.SqlQueryRaw<UsageAggregate>(usageSql).ToList().ToDictionary(r => r.Day);
            var logins = db.LoginMetrics.AsNoTracking().Where(m => m.Day >= start && m.Day < end)
                .ToList().ToDictionary(m => m.Day);
            var buckets = new JsonArray();
            for (long day = start; day < end; day++)
            {
                usage.TryGetValue(day, out var u);
                logins.TryGetValue(day, out var l);
                buckets.Add(new JsonObject
                {
                    ["date"] = DateTimeOffset.FromUnixTimeSeconds(day * 86400).ToString("yyyy-MM-dd"),
                    ["dayStart"] = day * 86400,
                    ["newUsers"] = users.LongCount(created => created == day),
                    ["users"] = users.LongCount(created => created <= day),
                    ["newDevices"] = devices.LongCount(created => created == day),
                    ["devices"] = devices.LongCount(created => created <= day),
                    ["relayBytes"] = u?.RelayBytes ?? 0,
                    ["reservedBytes"] = u?.ReservedBytes ?? 0,
                    ["fileBytes"] = u?.FileBytes ?? 0,
                    ["fileReservedBytes"] = u?.FileReservedBytes ?? 0,
                    ["failedLogins"] = l?.Failures ?? 0,
                    ["blockedLogins"] = l?.Blocks ?? 0,
                });
            }
            return new JsonObject
            {
                ["days"] = days,
                ["rangeStart"] = start * 86400,
                ["rangeEnd"] = end * 86400,
                ["timezone"] = "UTC",
                ["buckets"] = buckets,
                ["semantics"] = new JsonObject
                {
                    ["users"] = "现有账号记录按账号创建 UTC 日累计；已删除记录不在历史中。",
                    ["devices"] = "现有设备记录按登记 UTC 日累计；已删除设备不在历史中。",
                    ["relayBytes"] = "已确认的中继转发字节（rf_resource_usage.relay_bytes，按所有者归属到对应 UTC 日）；未确认预留单列在 reservedBytes。",
                    ["fileBytes"] = "已结算的文件传输字节，按传输批次开启所在 UTC 日归属；尚未结算的批次预留在 fileReservedBytes。",
                    ["failedLogins"] = "记录的 login_fail 事件数；封禁期间被拒绝的重试不重复写审计，也不重复计数。",
                    ["blockedLogins"] = "触发登录封禁的 login_blocked 事件数。",
                },
            };
        });
    }

    private sealed class UsageAggregate
    {
        public long Day { get; set; }
        public long RelayBytes { get; set; }
        public long ReservedBytes { get; set; }
        public long FileBytes { get; set; }
        public long FileReservedBytes { get; set; }
    }
}
