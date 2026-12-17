namespace RemoteFlash.App.Services;

internal enum ClientLogLevel
{
    Debug = 0,
    Info = 1,
    Warn = 2,
    Error = 3,
}

// Desktop client diagnostic log. The writer owner is fixed at initialization:
// when the native logger owns client_yyyy-MM-dd.log, native session/decoder
// messages and managed lifecycle events share that single sink (and single
// retention/pruning owner), and runtime write failures degrade there instead of
// opening a second managed writer. Only when the native library or its file
// sink is unavailable does the managed writer provide the same file format,
// daily rotation and 31-day filtering. Every operation is best-effort and must
// never block the application. Android keeps its existing logcat behavior.
public static class ClientLog
{
    private static readonly object Gate = new();
    private static bool _initialized;
    private static bool _initializing;
    private static bool _native;
    private static string _directory = "";
    private static StreamWriter? _writer;
    private static DateOnly _writerDate;
    private static Timer? _timer;

    internal static bool IsEnabled => !OperatingSystem.IsAndroid();

    internal static string Directory => ClientLogFiles.ResolveClientLogDirectory();

    internal static bool TryEnsureDirectory(out string directory)
    {
        directory = Directory;
        try
        {
            System.IO.Directory.CreateDirectory(directory);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                           NotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    public static void Initialize()
    {
        if (!IsEnabled)
            return;
        string directory;
        lock (Gate)
        {
            if (_initialized || _initializing)
                return;
            _initializing = true;
            _directory = Directory;
            directory = _directory;
        }

        try
        {
            try
            {
                System.IO.Directory.CreateDirectory(directory);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                               NotSupportedException or ArgumentException)
            {
            }

            var native = false;
            try
            {
                native = NativeClientLog.Initialize(directory);
            }
            catch (Exception)
            {
            }

            lock (Gate)
            {
                _native = native;
                _initialized = true;
                if (!native)
                    OpenManagedWriterLocked(DateTime.Now);
                if (!_native)
                    EnsureTimerLocked();
            }
        }
        finally
        {
            lock (Gate)
                _initializing = false;
        }

        Info("startup", ("app_version", typeof(ClientLog).Assembly.GetName().Version?.ToString(3) ?? "0.0.0"),
            ("os", OperatingSystemName()));
    }

    internal static void Shutdown()
    {
        bool native;
        lock (Gate)
        {
            if (!_initialized)
                return;
            _initialized = false;
            native = _native;
            _native = false;
            try
            {
                _writer?.Flush();
                _writer?.Dispose();
            }
            catch (Exception)
            {
            }
            _writer = null;
            _timer?.Dispose();
            _timer = null;
        }
        if (native)
            NativeClientLog.Shutdown();
    }

    internal static void Debug(string eventName, params (string Key, string Value)[] fields) =>
        Write(ClientLogLevel.Debug, eventName, fields);

    internal static void Info(string eventName, params (string Key, string Value)[] fields) =>
        Write(ClientLogLevel.Info, eventName, fields);

    internal static void Warn(string eventName, params (string Key, string Value)[] fields) =>
        Write(ClientLogLevel.Warn, eventName, fields);

    internal static void Error(string eventName, params (string Key, string Value)[] fields) =>
        Write(ClientLogLevel.Error, eventName, fields);

    private static void Write(ClientLogLevel level, string eventName, (string Key, string Value)[] fields)
    {
        if (!IsEnabled)
            return;
        try
        {
            var message = ClientLogFiles.FormatEventMessage(eventName, fields);
            bool native;
            lock (Gate)
                native = _initialized && _native;
            if (native)
            {
                // Single owner stays with the native sink; its write path is
                // already best-effort and degrades to console-only on failure.
                NativeClientLog.Write((int)level, message);
                return;
            }

            var now = DateTime.Now;
            lock (Gate)
            {
                if (!_initialized || _native)
                    return;
                if (_writer is null || DateOnly.FromDateTime(now) != _writerDate || _directory.Length == 0)
                    OpenManagedWriterLocked(now);
                if (_writer is null)
                    return;
                _writer.WriteLine(ClientLogFiles.FormatLine(now, LevelName(level), "client", message));
                _writer.Flush();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                           ObjectDisposedException or NotSupportedException or ArgumentException)
        {
            lock (Gate)
            {
                try
                {
                    _writer?.Dispose();
                }
                catch (Exception)
                {
                }
                _writer = null;
            }
        }
        catch (Exception)
        {
        }
    }

    private static void OpenManagedWriterLocked(DateTime now)
    {
        if (_native)
            return;
        try
        {
            if (_directory.Length == 0)
                _directory = Directory;
            System.IO.Directory.CreateDirectory(_directory);
            ClientLogFiles.PruneClientLogs(_directory, now);
            var path = Path.Combine(_directory, ClientLogFiles.LogFileName(now));
            var stream = new FileStream(path, FileMode.Append, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete, 4096);
            _writer?.Dispose();
            _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
            _writerDate = DateOnly.FromDateTime(now);
            EnsureTimerLocked();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                           NotSupportedException or ArgumentException)
        {
            try
            {
                _writer?.Dispose();
            }
            catch (Exception)
            {
            }
            _writer = null;
        }
    }

    private static void EnsureTimerLocked()
    {
        if (!_initialized || _timer is not null)
            return;
        _timer = new Timer(_ => OnTimer(), null, TimeSpan.FromHours(1), TimeSpan.FromHours(1));
    }

    private static void OnTimer()
    {
        try
        {
            var now = DateTime.Now;
            lock (Gate)
            {
                if (!_initialized || _native)
                    return;
                if (_writer is not null && DateOnly.FromDateTime(now) != _writerDate)
                    OpenManagedWriterLocked(now);
                else if (_directory.Length > 0)
                    ClientLogFiles.PruneClientLogs(_directory, now);
            }
        }
        catch (Exception)
        {
        }
    }

    private static string LevelName(ClientLogLevel level) => level switch
    {
        ClientLogLevel.Debug => "debug",
        ClientLogLevel.Info => "info",
        ClientLogLevel.Warn => "warning",
        _ => "error",
    };

    private static string OperatingSystemName() =>
        OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";
}
