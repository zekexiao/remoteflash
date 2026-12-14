using System.Text;
using System.Text.Json;

namespace RemoteFlash.App.Services;

public sealed record PlanDetails(string Name, string Summary, string Benefits, string Usage, bool Control)
{
    private static bool Chinese => AppLocalization.Culture.TwoLetterISOLanguageName == "zh";
    private static readonly Dictionary<string, string> Labels = new()
    {
        ["maxDevices"] = "设备数", ["maxOnlineDevices"] = "在线设备", ["maxLogins"] = "登录数",
        ["maxOutgoing"] = "发起会话", ["maxIncoming"] = "接入会话", ["maxPerDevice"] = "单设备会话",
        ["maxRelaySessions"] = "中继会话", ["maxDurationSeconds"] = "单次时长", ["idleTimeoutSeconds"] = "空闲超时",
        ["dailySeconds"] = "每日时长", ["monthlySeconds"] = "每月时长", ["maxShares"] = "分享数",
        ["sessionKbps"] = "会话带宽", ["accountKbps"] = "账号带宽", ["organizationKbps"] = "组织带宽",
        ["dailyRelayBytes"] = "每日中继流量", ["monthlyRelayBytes"] = "每月中继流量", ["periodRelayBytes"] = "周期中继流量",
        ["resetDay"] = "重置日", ["nodeGroups"] = "节点组", ["weight"] = "权重", ["onExhausted"] = "额度耗尽后",
        ["throttleKbps"] = "限速", ["maxFileBytes"] = "单文件大小", ["maxBatchBytes"] = "单批大小",
        ["uploadKbps"] = "上传速率", ["downloadKbps"] = "下载速率", ["dailyFileBytes"] = "每日文件流量",
        ["monthlyFileBytes"] = "每月文件流量", ["control"] = "控制其他设备", ["accept"] = "接受连接",
        ["input"] = "输入", ["keyboard"] = "键盘", ["mouse"] = "鼠标", ["ime"] = "输入法",
        ["clipboardRead"] = "读取剪贴板", ["clipboardWrite"] = "写入剪贴板", ["upload"] = "上传",
        ["download"] = "下载", ["browse"] = "浏览文件", ["delete"] = "删除", ["rename"] = "重命名",
        ["createDirectory"] = "新建目录", ["audio"] = "音频", ["hevc"] = "HEVC", ["h264"] = "H.264",
        ["chroma444"] = "4:4:4", ["chroma420"] = "4:2:0", ["originalResolution"] = "原始分辨率",
        ["customQuality"] = "自定义画质", ["customFps"] = "自定义帧率", ["share"] = "分享",
        ["excessSessions"] = "会话超限", ["excessDevices"] = "设备超限", ["default"] = "默认",
        ["plan"] = "套餐", ["user"] = "用户", ["device"] = "设备", ["organization"] = "组织",
        ["global"] = "全局", ["bonus"] = "加赠", ["sessions"] = "会话", ["usage"] = "用量",
        ["deliveries"] = "策略下发", ["Enabled"] = "可用", ["VideoKbps"] = "视频码率", ["Fps"] = "帧率",
        ["Width"] = "宽度", ["Height"] = "高度", ["FileKbps"] = "文件速率", ["Audio"] = "音频",
    };

    private static string Label(string key)
    {
        if (Chinese)
        {
            if (Labels.TryGetValue(key, out var label)) return label;
            foreach (var prefix in new[] { "lan", "p2p", "relay" })
                if (key.StartsWith(prefix, StringComparison.Ordinal) && Labels.TryGetValue(key[prefix.Length..], out label))
                    return (prefix == "relay" ? "中继" : prefix.ToUpperInvariant()) + " · " + label;
        }
        var text = new StringBuilder();
        foreach (var c in key)
        {
            if (text.Length > 0 && char.IsUpper(c)) text.Append(' ');
            text.Append(text.Length == 0 ? char.ToUpperInvariant(c) : c);
        }
        return text.ToString();
    }

    private static JsonElement Get(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;

    private static string Format(JsonElement value, string key) => value.ValueKind switch
    {
        JsonValueKind.Null => Chinese ? "不限" : "Unlimited",
        JsonValueKind.True => Chinese ? "允许" : "Allowed",
        JsonValueKind.False => Chinese ? "禁止" : "Denied",
        JsonValueKind.Array => string.Join(", ", value.EnumerateArray().Select(v => Format(v, key))),
        JsonValueKind.Object => string.Join(" · ", value.EnumerateObject().Select(p => $"{Label(p.Name)} {Format(p.Value, p.Name)}")),
        JsonValueKind.Number when value.TryGetInt64(out var n) => n.ToString("N0", AppLocalization.Culture) +
            (key.EndsWith("Bytes", StringComparison.Ordinal) ? " B" : key.EndsWith("Seconds", StringComparison.Ordinal) ? " s" :
             key.EndsWith("Kbps", StringComparison.Ordinal) ? " kbps" : ""),
        _ => value.ToString(),
    };

    private static string UsageSummary(JsonElement snapshot)
    {
        var lines = new List<string>();
        var sessions = Get(snapshot, "sessions");
        if (sessions.ValueKind == JsonValueKind.Array)
            lines.Add($"{Label("sessions")}  {sessions.GetArrayLength()}");
        var usage = snapshot.ValueKind == JsonValueKind.Array ? snapshot : Get(snapshot, "usage");
        if (usage.ValueKind == JsonValueKind.Array)
        {
            static decimal Sum(IEnumerable<JsonElement> rows, string field) => rows.Sum(row =>
                Get(row, field) is { ValueKind: JsonValueKind.Number } n && n.TryGetDecimal(out var value) ? value : 0m);
            var now = DateTime.UtcNow;
            foreach (var period in new[] { "daily", "monthly" })
            {
                var prefix = now.ToString(period == "daily" ? "yyyy-MM-dd" : "yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
                var rows = usage.EnumerateArray().Where(row => Get(row, "date").ToString().StartsWith(prefix, StringComparison.Ordinal)).ToArray();
                lines.Add($"{Label(period + "Seconds")}  {Sum(rows, "seconds"):N0} s  ·  {Label(period + "RelayBytes")}  {Sum(rows, "relayBytes"):N0} B (UTC)");
            }
        }
        else if (usage.ValueKind == JsonValueKind.Object) lines.Add(Format(usage, "usage"));
        var deliveries = Get(snapshot, "deliveries");
        if (deliveries.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in deliveries.EnumerateArray())
            {
                var state = Get(item, "status").ToString() switch
                {
                    "0" => Chinese ? "已生效" : "Applied",
                    "1" => Chinese ? "未生效" : "Rejected",
                    _ => Chinese ? "等待确认" : "Pending",
                };
                var timestamp = Get(item, "acknowledged");
                if (timestamp.ValueKind != JsonValueKind.Number) timestamp = Get(item, "sent");
                var time = timestamp.ValueKind == JsonValueKind.Number && timestamp.TryGetInt64(out var seconds) &&
                    seconds is > 0 and <= 253402300799
                    ? DateTimeOffset.FromUnixTimeSeconds(seconds).LocalDateTime.ToString("g", AppLocalization.Culture)
                    : "";
                lines.Add($"{Label("deliveries")}  {state}" + (time.Length == 0 ? "" : $" · {time}"));
            }
        }
        return lines.Count == 0 ? "—" : string.Join("\n", lines);
    }

    internal static PlanDetails? Read(JsonElement policy, JsonElement usage)
    {
        var limits = Get(policy, "limits");
        if (limits.ValueKind != JsonValueKind.Object) return null;
        var sources = Get(policy, "sources");
        var rows = new List<string>();
        foreach (var field in limits.EnumerateObject())
        {
            var source = Get(sources, field.Name).ToString();
            rows.Add($"{Label(field.Name)}  {Format(field.Value, field.Name)}" + (source.Length == 0 ? "" : $"  ·  {Label(source)}"));
        }
        var expiry = Get(policy, "expiresAt");
        var date = expiry.ValueKind == JsonValueKind.Number && expiry.TryGetInt64(out var seconds) && seconds is > 0 and <= 253402300799
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).LocalDateTime.ToString("g", AppLocalization.Culture)
            : Chinese ? "长期有效" : "No expiry";
        var summary = $"{Get(policy, "planId")} · r{Get(policy, "revision")} · {date}";
        return new(Get(policy, "name").ToString(), summary, string.Join("\n", rows), UsageSummary(usage),
            Get(limits, "control").ValueKind != JsonValueKind.False);
    }
}
