using System.Text;
using System.Text.Json;

namespace RemoteFlash.App.Services;

public sealed record PlanDetails(string Name, string Summary, string Benefits, string Usage, bool Control)
{
    private static string? KnownLabel(string key) => key switch
    {
        "maxDevices" => Strings.PlanFieldMaxDevices,
        "maxOnlineDevices" => Strings.PlanFieldMaxOnlineDevices,
        "maxLogins" => Strings.PlanFieldMaxLogins,
        "maxOutgoing" => Strings.PlanFieldMaxOutgoing,
        "maxIncoming" => Strings.PlanFieldMaxIncoming,
        "maxPerDevice" => Strings.PlanFieldMaxPerDevice,
        "maxRelaySessions" => Strings.PlanFieldMaxRelaySessions,
        "maxDurationSeconds" => Strings.PlanFieldMaxDurationSeconds,
        "idleTimeoutSeconds" => Strings.PlanFieldIdleTimeoutSeconds,
        "dailySeconds" => Strings.PlanFieldDailySeconds,
        "monthlySeconds" => Strings.PlanFieldMonthlySeconds,
        "maxShares" => Strings.PlanFieldMaxShares,
        "sessionKbps" => Strings.PlanFieldSessionKbps,
        "accountKbps" => Strings.PlanFieldAccountKbps,
        "organizationKbps" => Strings.PlanFieldOrganizationKbps,
        "dailyRelayBytes" => Strings.PlanFieldDailyRelayBytes,
        "monthlyRelayBytes" => Strings.PlanFieldMonthlyRelayBytes,
        "periodRelayBytes" => Strings.PlanFieldPeriodRelayBytes,
        "resetDay" => Strings.PlanFieldResetDay,
        "nodeGroups" => Strings.PlanFieldNodeGroups,
        "weight" => Strings.PlanFieldWeight,
        "onExhausted" => Strings.PlanFieldOnExhausted,
        "throttleKbps" => Strings.PlanFieldThrottleKbps,
        "maxFileBytes" => Strings.PlanFieldMaxFileBytes,
        "maxBatchBytes" => Strings.PlanFieldMaxBatchBytes,
        "uploadKbps" => Strings.PlanFieldUploadKbps,
        "downloadKbps" => Strings.PlanFieldDownloadKbps,
        "dailyFileBytes" => Strings.PlanFieldDailyFileBytes,
        "monthlyFileBytes" => Strings.PlanFieldMonthlyFileBytes,
        "control" => Strings.PlanFieldControl,
        "accept" => Strings.PlanFieldAccept,
        "input" => Strings.PlanFieldInput,
        "keyboard" => Strings.PlanFieldKeyboard,
        "mouse" => Strings.PlanFieldMouse,
        "ime" => Strings.PlanFieldIme,
        "clipboardRead" => Strings.PlanFieldClipboardRead,
        "clipboardWrite" => Strings.PlanFieldClipboardWrite,
        "upload" => Strings.PlanFieldUpload,
        "download" => Strings.PlanFieldDownload,
        "browse" => Strings.PlanFieldBrowse,
        "delete" => Strings.PlanFieldDelete,
        "rename" => Strings.PlanFieldRename,
        "createDirectory" => Strings.PlanFieldCreateDirectory,
        "audio" => Strings.PlanFieldAudio,
        "hevc" => Strings.PlanFieldHevc,
        "h264" => Strings.PlanFieldH264,
        "chroma444" => Strings.PlanFieldChroma444,
        "chroma420" => Strings.PlanFieldChroma420,
        "originalResolution" => Strings.PlanFieldOriginalResolution,
        "customQuality" => Strings.PlanFieldCustomQuality,
        "customFps" => Strings.PlanFieldCustomFps,
        "share" => Strings.PlanFieldShare,
        "excessSessions" => Strings.PlanFieldExcessSessions,
        "excessDevices" => Strings.PlanFieldExcessDevices,
        "default" => Strings.PlanFieldDefault,
        "plan" => Strings.PlanFieldPlan,
        "user" => Strings.PlanFieldUser,
        "device" => Strings.PlanFieldDevice,
        "organization" => Strings.PlanFieldOrganization,
        "global" => Strings.PlanFieldGlobal,
        "bonus" => Strings.PlanFieldBonus,
        "sessions" => Strings.PlanFieldSessions,
        "usage" => Strings.PlanFieldUsage,
        "deliveries" => Strings.PlanFieldDeliveries,
        "Enabled" => Strings.PlanFieldEnabled,
        "VideoKbps" => Strings.PlanFieldVideoKbps,
        "Fps" => Strings.PlanFieldFps,
        "Width" => Strings.PlanFieldWidth,
        "Height" => Strings.PlanFieldHeight,
        "FileKbps" => Strings.PlanFieldFileKbps,
        "Audio" => Strings.PlanFieldAudio,
        _ => null,
    };

    private static string Label(string key)
    {
        if (KnownLabel(key) is { } label) return label;
        var path = key.Length < 4 ? null : key[..3] switch
        {
            "lan" => Strings.PlanFieldLan,
            "p2p" => Strings.PlanFieldP2p,
            _ => null,
        };
        if (path != null && KnownLabel(key[3..]) is { } pathLabel)
            return Strings.Format(Strings.PlanPathField, path, pathLabel);
        if (key.StartsWith("relay", StringComparison.Ordinal) && KnownLabel(key[5..]) is { } relayLabel)
            return Strings.Format(Strings.PlanPathField, Strings.PlanFieldRelay, relayLabel);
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
        JsonValueKind.Null => Strings.PlanUnlimited,
        JsonValueKind.True => Strings.PlanAllowed,
        JsonValueKind.False => Strings.PlanDenied,
        JsonValueKind.String when key is "onExhausted" or "excessSessions" or "excessDevices" => value.GetString() switch
        {
            "deny" => Strings.PlanFieldDeny,
            "disconnect" => Strings.PlanFieldDisconnect,
            "throttle" => Strings.PlanFieldThrottle,
            _ => value.ToString(),
        },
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
                lines.Add(Strings.Format(Strings.PlanUsagePeriod, Label(period + "Seconds"), Sum(rows, "seconds"),
                    Label(period + "RelayBytes"), Sum(rows, "relayBytes")));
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
                    "0" => Strings.PlanApplied,
                    "1" => Strings.PlanRejected,
                    _ => Strings.PlanPending,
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
            : Strings.PlanNoExpiry;
        var summary = Strings.Format(Strings.PlanSummary, Get(policy, "planId"), Get(policy, "revision"), date);
        return new(Get(policy, "name").ToString(), summary, string.Join("\n", rows), UsageSummary(usage),
            Get(limits, "control").ValueKind != JsonValueKind.False);
    }
}
