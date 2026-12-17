
namespace Remoteflash.Master;

public enum LogLevel
{
    Debug = 0,
    Info = 1,
    Warn = 2,
    Error = 3,
}

/// <summary>
/// Process-wide logger. Plain text goes to stderr for terminals and log
/// collectors; --log-format json emits one JSON object per line.
/// </summary>
public static class Log
{
    private static readonly object Gate = new();
    private static LogLevel _level = LogLevel.Info;
    private static bool _json;

    public static void Configure(string level, string format)
    {
        _level = level.Trim().ToLowerInvariant() switch
        {
            "" or "info" => LogLevel.Info,
            "debug" => LogLevel.Debug,
            "warn" or "warning" => LogLevel.Warn,
            "error" => LogLevel.Error,
            _ => throw new ConfigException($"unknown log level \"{level}\" (want debug, info, warn or error)"),
        };
        _json = format.Trim().ToLowerInvariant() switch
        {
            "" or "text" => false,
            "json" => true,
            _ => throw new ConfigException($"unknown log format \"{format}\" (want text or json)"),
        };
    }

    public static void Debug(string message, params (string Key, object? Value)[] fields)
        => Write(LogLevel.Debug, message, fields);

    public static void Info(string message, params (string Key, object? Value)[] fields)
        => Write(LogLevel.Info, message, fields);

    public static void Warn(string message, params (string Key, object? Value)[] fields)
        => Write(LogLevel.Warn, message, fields);

    public static void Error(string message, params (string Key, object? Value)[] fields)
        => Write(LogLevel.Error, message, fields);

    private static void Write(LogLevel level, string message, (string Key, object? Value)[] fields)
    {
        if (level < _level) return;
        string timestamp = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        string tag = level.ToString().ToUpperInvariant();
        var line = new StringBuilder();
        lock (Gate)
        {
            if (_json)
            {
                line.Append($"{{\"time\":{JsonSerializer.Serialize(timestamp)},\"level\":{JsonSerializer.Serialize(tag)},\"msg\":{JsonSerializer.Serialize(message)}");
                foreach (var (key, value) in fields)
                    line.Append(',').Append(JsonSerializer.Serialize(key)).Append(':').Append(JsonValue(value));
                line.Append('}');
            }
            else
            {
                line.Append($"time={timestamp} level={tag} msg={Quote(message)}");
                foreach (var (key, value) in fields)
                    line.Append(' ').Append(key).Append('=').Append(Quote(value?.ToString() ?? ""));
            }
            Console.Error.WriteLine(line.ToString());
        }
    }

    private static string Quote(string value)
    {
        if (value.Length == 0)
        {
            return "\"\"";
        }
        bool plain = value.All(c => c is >= '!' and <= '~' && c != '"' && c != '\\');
        return plain ? value : JsonSerializer.Serialize(value);
    }

    private static string JsonValue(object? value) => value switch
    {
        null => "null",
        string text => JsonSerializer.Serialize(text),
        bool flag => flag ? "true" : "false",
        _ => JsonSerializer.Serialize(value),
    };
}
