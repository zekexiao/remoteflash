
namespace RemoteFlash.App.Services;

public sealed record HostConfig(
    int Port,
    int Fps,
    int BitrateMbps,
    string Codec,
    string Chroma,
    int Monitor,
    bool Adaptive,
    string Relay,
    string RelayKey,
    bool ForceRelay,
    int TempPasswordMode,
    ServerMode ServerMode = ServerMode.DirectIp,
    string IssuerKey = "",
    string DeploymentId = "")
{
    // The host knows three server modes; the legacy one is gone, so an
    // unknown mode falls back to the default the host itself uses.
    internal string ModeArgument => ServerMode switch
    {
        ServerMode.Forward => "forward",
        ServerMode.Enterprise => "enterprise",
        _ => "direct-ip",
    };
}

// The host state directory, not control.json, owns enrollment.
public sealed record HostEnrollmentStatus(string DeviceId, long CertExpiresAt, string RefreshToken)
{
    public static HostEnrollmentStatus None { get; } = new("", 0, "");
    public bool Enrolled => DeviceId.Length == 9;
}

internal enum DiagnosticLogLookupStatus
{
    NotFound,
    FoundPortable,
    FoundService,
    PortableAccessDenied,
    ServiceAccessDenied,
}

internal sealed record DiagnosticLogLookup(DiagnosticLogLookupStatus Status, FileInfo? File);

internal enum DiagnosticLogFolderLookupStatus
{
    NotFound,
    FoundPortable,
    FoundService,
    PortableAccessDenied,
    ServiceAccessDenied,
}

internal sealed record DiagnosticLogFolderLookup(DiagnosticLogFolderLookupStatus Status, string? Directory);

// Drives the Windows service over a pipe or runs a portable child process.
public sealed class HostManager : IDisposable
{
    private static readonly int[] Backoffs = [1, 2, 4, 8, 16, 30];
    private const int ServiceConnectTimeoutMs = 600;
    private const int ServiceConnectAttempts = 5;

    private readonly object _gate = new();
    private readonly IntPtr _job;
    private Process? _process;
    private ServicePipe? _service;
    private HostConfig? _config;
    private string _permanent = "";
    private bool _wanted;
    private bool _disposed;
    private volatile bool _running;
    private int _backoffIndex;
    private int _generation;

    // Ignore late close callbacks from replaced pipes.
    private long _serviceConnectionId;
    private bool _serviceReconnectPending;
    private bool _elevationPending;
    // Identifies the current share attempt. Host events reach the view through
    // Dispatcher.Post, so a line from a replaced pipe or a host that has since
    // been stopped can still be queued when the view has moved on; the view
    // drops anything that does not belong to the attempt it captured.
    private int _shareEpoch;
    private volatile IReadOnlyList<IncomingSession> _incomingSessions = [];

    public HostManager() => _job = OperatingSystem.IsWindows() ? CreateJob() : IntPtr.Zero;

    public event Action<bool, int>? RunningChanged; // running, share epoch
    // HostEvent also carries the local "service disconnected" value when the
    // pipe to the service is lost; the service never sends that one.
    public event Action<string, string>? HostEvent; // event name, value
    internal event Action? IncomingSessionsChanged;
    internal IReadOnlyList<IncomingSession> IncomingSessions => _incomingSessions;

    // Bumped whenever the host behind the current share attempt is replaced,
    // stopped or lost. A receiver that queues events for another thread compares
    // it there and ignores everything from an older attempt.
    internal int ShareEpoch => Volatile.Read(ref _shareEpoch);

    private void BeginShareEpochLocked() => ++_shareEpoch;

    public string? LastError { get; private set; }

    public bool Available => ResolveExecutable() is not null || ServiceInstalled;

    public static bool ServiceInstalled => ServiceInstalledOverride ??
        (OperatingSystem.IsWindows() && WindowsServiceInfo.IsInstalled());
    // Tests exercise the portable enrollment/policy path without touching a real service.
    internal static bool? ServiceInstalledOverride { get; set; }
    public static bool ServiceRunning => OperatingSystem.IsWindows() && WindowsServiceInfo.IsRunning();

    public static string ExecutableName => OperatingSystem.IsWindows() ? "remoteflash_host.exe" : "remoteflash_host";

    public static string? ResolveExecutable()
    {
        var overridePath = Environment.GetEnvironmentVariable("REMOTEFLASH_HOST_EXE");
        if (!string.IsNullOrEmpty(overridePath) && File.Exists(overridePath))
            return Path.GetFullPath(overridePath);

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir is not null; ++i, dir = dir.Parent)
        {
            foreach (var candidate in new[]
                     {
                         Path.Combine(dir.FullName, ExecutableName),
                         Path.Combine(dir.FullName, "build", OperatingSystem.IsWindows() ? "win-release" : "linux-release",
                                      "bin", ExecutableName),
                         Path.Combine(dir.FullName, "bin", ExecutableName),
                         Path.Combine(dir.FullName, "host", ExecutableName),
                     })
            {
                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
        }
        return null;
    }

    // Starts or reconfigures. Returns false when neither the service nor the
    // portable executable can be used; details are in LastError.
    public bool Start(HostConfig config, string permanentPassword)
    {
        lock (_gate)
        {
            if (_disposed)
                return false;
            // A new share attempt starts here: anything still queued for the
            // view from the previous one must not land in it.
            BeginShareEpochLocked();
            var previous = _config;
            _config = config;
            _permanent = permanentPassword ?? "";
            _wanted = true;
            _backoffIndex = 0;
            LastError = null;

            if (_service is not null || (_process is null && OperatingSystem.IsWindows()))
            {
                if (_process is not null)
                    StopProcessLocked();
                if (TryUseServiceLocked())
                    return true;
            }

            return StartPortableLocked(config, previous);
        }
    }

    private bool StartPortableLocked(HostConfig config, HostConfig? previous)
    {
        var running = _process is { HasExited: false };
        if (running && previous == config)
        {
            ApplyPermanentLocked();
            SetRunning(true);
            return true;
        }
        if (running)
            StopProcessLocked();
        return LaunchLocked();
    }

    public void Stop()
    {
        ServicePipe? service;
        lock (_gate)
        {
            service = ReleaseHostLocked();
            // Bind "not running" to the attempt being stopped. A Start that
            // wins the race afterwards runs in a newer epoch, so its posted
            // running change is the one the view must keep.
            SetRunning(false);
        }
        if (service is not null)
        {
            service.TryWriteLine("stop");
            service.Dispose();
        }
        LastError = null;
    }

    private ServicePipe? ReleaseHostLocked()
    {
        _wanted = false;
        ++_generation;
        BeginShareEpochLocked();
        _serviceReconnectPending = false;
        var service = _service;
        _service = null;
        ++_serviceConnectionId;
        SetIncomingSessions([]);
        StopProcessLocked();
        return service;
    }

    public void RotatePassword()
    {
        if (TryServiceCommand("rotate"))
            return;
        lock (_gate)
            WriteLineLocked("rotate");
    }

    internal void DisconnectIncomingSession(ulong id)
    {
        var command = "disconnect " + id.ToString(CultureInfo.InvariantCulture);
        lock (_gate)
        {
            if (!_incomingSessions.Any(session => session.Id == id))
                return;
            if (_service is { } service)
                service.TryWriteLine(command);
            else
                WriteLineLocked(command);
        }
    }

    internal bool SetIncomingSessionPermission(ulong id, IncomingPermission permission, bool enabled)
    {
        var group = IncomingSession.GroupName(permission);
        if (group is null)
            return false;
        var command = "permission " + id.ToString(CultureInfo.InvariantCulture) + " " + group +
                      (enabled ? " on" : " off");
        lock (_gate)
        {
            if (!_incomingSessions.Any(session => session.Id == id))
                return false;
            return _service is { } service ? service.TryWriteLine(command) : WriteLineLocked(command);
        }
    }

    public void SetPermanentPassword(string password)
    {
        password ??= "";
        lock (_gate)
            _permanent = password;

        if (TryServiceCommand(password.Length == 0 ? "permanent" : "permanent " + password))
            return;

        lock (_gate)
            ApplyPermanentLocked();
    }

    public void SetTempPasswordMode(int mode)
    {
        var command = mode == 1 ? "tempmode daily" : "tempmode after-use";
        if (TryServiceCommand(command))
            return;

        lock (_gate)
        {
            if (_config is not null)
                _config = _config with { TempPasswordMode = mode };
            WriteLineLocked(command);
        }
    }

    private bool TryServiceCommand(string line)
    {
        ServicePipe? service;
        lock (_gate)
            service = _service;
        return service is not null && service.TryWriteLine(line);
    }

    // State directory used by a portable host. The service owns a machine-wide
    // directory instead and is driven through the pipe.
    public static string PortableStateDirectory
    {
        get
        {
            var root = Environment.GetEnvironmentVariable("REMOTEFLASH_HOST_APPDATA");
            if (string.IsNullOrEmpty(root))
                root = Environment.GetEnvironmentVariable(OperatingSystem.IsWindows() ? "APPDATA" : "XDG_CONFIG_HOME");
            if (string.IsNullOrEmpty(root) && !OperatingSystem.IsWindows() &&
                Environment.GetEnvironmentVariable("HOME") is { Length: > 0 } home)
                root = Path.Combine(home, ".config");
            if (string.IsNullOrEmpty(root))
                root = Path.GetTempPath();
            return Path.Combine(root, "remoteflash");
        }
    }

    internal DiagnosticLogLookup FindDiagnosticLogLookup()
    {
        bool serviceActive;
        bool portableActive;
        lock (_gate)
        {
            serviceActive = _service is not null;
            portableActive = _process is not null;
        }

        return SelectDiagnosticLog(serviceActive, portableActive, ServiceInstalled,
            Path.Combine(PortableStateDirectory, "logs"), DiagnosticLogFiles.ServiceLogDirectory);
    }

    internal DiagnosticLogFolderLookup FindDiagnosticLogFolderLookup()
    {
        bool serviceActive;
        bool portableActive;
        lock (_gate)
        {
            serviceActive = _service is not null;
            portableActive = _process is not null;
        }

        return SelectDiagnosticLogFolder(serviceActive, portableActive, ServiceInstalled,
            Path.Combine(PortableStateDirectory, "logs"), DiagnosticLogFiles.ServiceLogDirectory);
    }

    internal static DiagnosticLogFolderLookup SelectDiagnosticLogFolder(bool serviceActive, bool portableActive,
        bool serviceInstalled, string portableDirectory, string serviceDirectory,
        Func<string, FileInfo?>? findLatest = null)
    {
        var lookup = SelectDiagnosticLog(serviceActive, portableActive, serviceInstalled, portableDirectory,
            serviceDirectory, findLatest);
        return lookup.Status switch
        {
            DiagnosticLogLookupStatus.FoundPortable =>
                new DiagnosticLogFolderLookup(DiagnosticLogFolderLookupStatus.FoundPortable, portableDirectory),
            DiagnosticLogLookupStatus.FoundService =>
                new DiagnosticLogFolderLookup(DiagnosticLogFolderLookupStatus.FoundService, serviceDirectory),
            DiagnosticLogLookupStatus.PortableAccessDenied =>
                new DiagnosticLogFolderLookup(DiagnosticLogFolderLookupStatus.PortableAccessDenied, null),
            DiagnosticLogLookupStatus.ServiceAccessDenied =>
                new DiagnosticLogFolderLookup(DiagnosticLogFolderLookupStatus.ServiceAccessDenied, null),
            _ => new DiagnosticLogFolderLookup(DiagnosticLogFolderLookupStatus.NotFound, null),
        };
    }

    internal static DiagnosticLogLookup SelectDiagnosticLog(bool serviceActive, bool portableActive, bool serviceInstalled,
        string portableDirectory, string serviceDirectory, Func<string, FileInfo?>? findLatest = null)
    {
        findLatest ??= DiagnosticLogFiles.FindLatestHostLog;
        if (serviceActive)
        {
            try
            {
                var service = findLatest(serviceDirectory);
                return service is null
                    ? new DiagnosticLogLookup(DiagnosticLogLookupStatus.NotFound, null)
                    : new DiagnosticLogLookup(DiagnosticLogLookupStatus.FoundService, service);
            }
            catch (UnauthorizedAccessException)
            {
                return new DiagnosticLogLookup(DiagnosticLogLookupStatus.ServiceAccessDenied, null);
            }
        }

        FileInfo? portable;
        try
        {
            portable = findLatest(portableDirectory);
        }
        catch (UnauthorizedAccessException)
        {
            // An unreadable per-user directory is a portable-log failure, not
            // evidence that the installed service's logs need elevation.
            return new DiagnosticLogLookup(DiagnosticLogLookupStatus.PortableAccessDenied, null);
        }

        if (portableActive || !serviceInstalled)
            return portable is null
                ? new DiagnosticLogLookup(DiagnosticLogLookupStatus.NotFound, null)
                : new DiagnosticLogLookup(DiagnosticLogLookupStatus.FoundPortable, portable);

        try
        {
            var service = findLatest(serviceDirectory);
            if (portable is null)
                return service is null
                    ? new DiagnosticLogLookup(DiagnosticLogLookupStatus.NotFound, null)
                    : new DiagnosticLogLookup(DiagnosticLogLookupStatus.FoundService, service);
            return service is not null && service.LastWriteTimeUtc > portable.LastWriteTimeUtc
                ? new DiagnosticLogLookup(DiagnosticLogLookupStatus.FoundService, service)
                : new DiagnosticLogLookup(DiagnosticLogLookupStatus.FoundPortable, portable);
        }
        catch (UnauthorizedAccessException)
        {
            // Keep the existing readable portable fallback while the service
            // is idle; elevation is only warranted when no portable log exists.
            return portable is null
                ? new DiagnosticLogLookup(DiagnosticLogLookupStatus.ServiceAccessDenied, null)
                : new DiagnosticLogLookup(DiagnosticLogLookupStatus.FoundPortable, portable);
        }
    }

    // Returns the host ed25519 public key (32 bytes), or null with LastError.
    public Task<byte[]?> ReadHostPublicKeyAsync(bool initialize = false) => RunAccountCommandAsync<byte[]?>(
        () => initialize ? "account-init-identity" : "account-pubkey",
        value => value.StartsWith("account-pubkey ", StringComparison.Ordinal),
        value =>
        {
            try
            {
                if (Convert.FromBase64String(value["account-pubkey ".Length..]) is { Length: 32 } key)
                    return key;
            }
            catch (FormatException)
            {
            }
            LastError = Strings.InvalidHostPublicKey;
            return null;
        },
        () => ReadPortablePublicKey(initialize), null, Strings.CannotReadServiceState);

    public async Task<bool> WriteAccountCertificateAsync(byte[] cert, string deviceId, string refreshToken)
    {
        if (!AccountApi.IsDeviceCertificate(cert) || deviceId.Length != 9 || !deviceId.All(char.IsAsciiDigit) ||
            !ValidRefreshToken(refreshToken))
        {
            LastError = Strings.InvalidEnrollmentCredentials;
            return false;
        }

        return await WriteAccountStateAsync(
            () => $"account-cert {Convert.ToBase64String(cert)} {deviceId} {refreshToken}", "account-cert ok",
            () => WritePortableAccountCertificate(cert, deviceId, refreshToken)).ConfigureAwait(false);
    }

    // An absent enrollment is a valid None snapshot, not a read error.
    public Task<HostEnrollmentStatus> ReadAccountStatusAsync() => RunAccountCommandAsync(
        () => "account-status", value => value.StartsWith("account-status ", StringComparison.Ordinal),
        value =>
        {
            var parts = value["account-status ".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3)
            {
                LastError = Strings.InvalidEnrollmentStatus;
                return HostEnrollmentStatus.None;
            }
            _ = long.TryParse(parts[1], out var expires);
            LastError = null;
            return new HostEnrollmentStatus(parts[0] == "-" ? "" : parts[0], expires, parts[2] == "-" ? "" : parts[2]);
        },
        ReadPortableAccountStatus, HostEnrollmentStatus.None, Strings.CannotReadServiceState);

    public Task<bool> ClearAccountCertificateAsync() =>
        WriteAccountStateAsync(() => "account-clear", "account-clear ok", ClearPortableAccountCertificate);

    private Task<bool> WriteAccountStateAsync(Func<string> command, string success, Func<bool> portable) =>
        RunAccountCommandAsync(command, value => value == success, _ => true, portable, false, Strings.CannotWriteServiceState);

    private async Task<T> RunAccountCommandAsync<T>(Func<string> command, Func<string, bool> success,
        Func<string, T> parse, Func<T> portable, T failure, string unavailable)
    {
        if (!UseServiceForAccount())
            return portable();

        var result = await RunServiceAccountCommandAsync(command(), success).ConfigureAwait(false);
        if (result is not null)
        {
            if (!result.StartsWith("error ", StringComparison.Ordinal))
                return parse(result);
            LastError = result[6..];
            return failure;
        }

        // An installed service may own a different identity than the user directory.
        if (!UseServiceForAccount())
            return portable();

        LastError = unavailable;
        return failure;
    }
    // service to stop/relaunch; portable mode stops and starts the child.
    public bool Restart()
    {
        lock (_gate)
        {
            if (_disposed || _config is null)
                return false;
            if (_service is { } service)
                return service.TryWriteLine("restart");
            if (_process is not null)
            {
                StopProcessLocked();
                return LaunchLocked();
            }
            return false;
        }
    }

    private bool UseServiceForAccount()
    {
        lock (_gate)
        {
            if (_service is not null)
                return true;
            if (_process is not null)
                return false;
        }
        return ServiceInstalled;
    }

    private static async Task<string?> RunServiceAccountCommandAsync(string command, Func<string, bool> success)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        var pipe = await Task.Run(ConnectService).ConfigureAwait(false);
        if (pipe is null)
            return null;

        using (pipe)
        {
            var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            pipe.LineReceived += line =>
            {
                if (!line.StartsWith("@event service ", StringComparison.Ordinal))
                    return;
                var value = line["@event service ".Length..];
                if (success(value) || value.StartsWith("error ", StringComparison.Ordinal))
                    completion.TrySetResult(value);
            };
            pipe.StartReading();
            if (!pipe.TryWriteLine(command))
                return null;
            var completed = await Task.WhenAny(completion.Task, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
            return completed == completion.Task ? await completion.Task.ConfigureAwait(false) : null;
        }
    }

    private byte[]? ReadPortablePublicKey(bool initialize)
    {
        var path = Path.Combine(PortableStateDirectory, "identity.key");
        return WithPortableState<byte[]?>(() =>
        {
            if (initialize && !File.Exists(path) && !InitializePortableIdentity())
                return null;
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length == 96)
                return bytes.AsSpan(0, 32).ToArray();
            LastError = Strings.InvalidHostIdentityFileFormat;
            return null;
        }, null, missing: Strings.MissingHostIdentity);
    }

    private bool InitializePortableIdentity()
    {
        lock (_gate)
        {
            if (File.Exists(Path.Combine(PortableStateDirectory, "identity.key")))
                return true;
            var exe = ResolveExecutable();
            if (exe is null || _process is not null || _disposed)
            {
                LastError = Strings.MissingHostIdentity;
                return false;
            }
            var start = new ProcessStartInfo { FileName = exe, UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("--init-identity");
            start.ArgumentList.Add("--state-dir");
            start.ArgumentList.Add(PortableStateDirectory);
            start.ArgumentList.Add("--no-harden-state");
            try
            {
                using var process = Process.Start(start);
                if (process is not null)
                {
                    if (process.WaitForExit(5000))
                    {
                        if (process.ExitCode == 0)
                            return true;
                    }
                    else
                        process.Kill();
                }
            }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException)
            {
                LastError = error.Message;
                return false;
            }
            LastError = Strings.MissingHostIdentity;
            return false;
        }
    }

    private bool WritePortableAccountCertificate(byte[] cert, string deviceId, string refreshToken) =>
        UpdatePortableState(directory =>
        {
            Directory.CreateDirectory(directory);
            var certPath = Path.Combine(directory, "account.cert");
            var temp = certPath + ".tmp";
            File.WriteAllBytes(temp, cert);
            File.Move(temp, certPath, true);
            File.WriteAllText(Path.Combine(directory, "account.id"), deviceId, new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(directory, "account.refresh"), refreshToken, new UTF8Encoding(false));
        });

    private HostEnrollmentStatus ReadPortableAccountStatus() => WithPortableState(() =>
    {
        var directory = PortableStateDirectory;
        var deviceId = ReadPortableText(Path.Combine(directory, "account.id"));
        var refresh = ReadPortableText(Path.Combine(directory, "account.refresh"));
        long expires = 0;
        var certPath = Path.Combine(directory, "account.cert");
        if (File.Exists(certPath))
        {
            var cert = File.ReadAllBytes(certPath);
            // relay_protocol.h: notAfter follows type, device ID, host key, tenant and issued.
            if (AccountApi.IsDeviceCertificate(cert))
                expires = (long)BinaryPrimitives.ReadUInt64LittleEndian(cert.AsSpan(1 + 9 + 32 + 16 + 8));
        }
        LastError = null;
        return new HostEnrollmentStatus(deviceId, expires, ValidRefreshToken(refresh) ? refresh : "");
    }, HostEnrollmentStatus.None);

    private static string ReadPortableText(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path).Trim() : "";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    private static bool ValidRefreshToken(string token) =>
        token.Length is > 0 and <= 128 &&
        token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private bool ClearPortableAccountCertificate() => UpdatePortableState(directory =>
    {
        File.Delete(Path.Combine(directory, "account.cert"));
        File.Delete(Path.Combine(directory, "account.id"));
        File.Delete(Path.Combine(directory, "account.refresh"));
    });

    private bool UpdatePortableState(Action<string> update) => WithPortableState(() =>
    {
        update(PortableStateDirectory);
        LastError = null;
        return true;
    }, false);

    private T WithPortableState<T>(Func<T> operation, T fallback, string? missing = null)
    {
        try
        {
            return operation();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LastError = missing is not null && error is (FileNotFoundException or DirectoryNotFoundException)
                ? missing : error.Message;
            return fallback;
        }
    }

    private bool TryUseServiceLocked()
    {
        var pipe = _service;
        if (pipe is null)
        {
            pipe = ConnectService();
            if (pipe is null)
                return false;
            AdoptServiceLocked(pipe);
        }

        if (!SendStartLocked(pipe))
        {
            DetachServiceLocked(pipe);
            return false;
        }

        _serviceReconnectPending = false;
        // Starting must not clear the service's machine-DPAPI password.
        if (!string.IsNullOrEmpty(_permanent))
            pipe.TryWriteLine("permanent " + _permanent);
        return true;
    }

    private static ServicePipe? ConnectService()
    {
        var installed = ServiceInstalled;
        if (installed && !ServiceRunning)
        {
            var started = WindowsServiceInfo.TryStart();
            if (started)
            {
                // SCM reports SERVICE_START_PENDING as "running"; this loop
                // covers a service that is still transitioning to RUNNING.
                for (var i = 0; i < 10 && !ServiceRunning; ++i)
                    Thread.Sleep(100);
            }
            // A non-elevated caller cannot start the service. Do not spend the
            // retry budget on a pipe that will never appear; one attempt still
            // covers the SCM finishing an automatic start.
            if (!ServiceRunning)
                installed = false;
        }

        var attempts = installed ? ServiceConnectAttempts : 1;
        for (var i = 0; i < attempts; ++i)
        {
            var pipe = ServicePipe.TryConnect(installed ? 300 : ServiceConnectTimeoutMs);
            if (pipe is not null)
                return pipe;
            if (!installed)
                return null;
            Thread.Sleep(150);
        }
        return null;
    }

    private void AdoptServiceLocked(ServicePipe pipe)
    {
        var connectionId = ++_serviceConnectionId;
        _service = pipe;
        pipe.LineReceived += line => OnLine(line, pipe, connectionId);
        pipe.Closed += _ => OnServiceClosed(connectionId);
        pipe.StartReading();
    }

    private void DetachServiceLocked(ServicePipe pipe)
    {
        ++_serviceConnectionId;
        if (ReferenceEquals(_service, pipe))
        {
            _service = null;
            SetIncomingSessions([]);
        }
        pipe.Dispose();
    }

    private bool SendStartLocked(ServicePipe pipe)
    {
        if (_config is null)
            return false;
        var line = ServiceProtocol.SerializeStart(_config);
        if (line is null)
        {
            LastError = Strings.UnsupportedServiceArguments;
            return false;
        }
        return pipe.TryWriteLine(line);
    }

    private void OnServiceClosed(long connectionId)
    {
        ServicePipe? pipe;
        bool reconnect;
        int token;
        lock (_gate)
        {
            if (connectionId != _serviceConnectionId || _service is null)
                return;
            pipe = _service;
            _service = null;
            SetIncomingSessions([]);
            ++_serviceConnectionId;
            BeginShareEpochLocked();
            // The view watched this host through this pipe. Tell it directly:
            // after a retry promise the running flag is already false, so the
            // running change below is deduplicated and the view would keep
            // showing "will restart automatically" over a dead pipe. Both the
            // running change and this signal are bound to the epoch advanced
            // here, so a Start/Stop that follows owns the state afterwards.
            SetRunning(false);
            HostEvent?.Invoke("service", "disconnected");
            reconnect = _wanted && !_disposed;
            token = _generation;
            _serviceReconnectPending = reconnect;
        }

        pipe.Dispose();
        if (reconnect)
            _ = ReconnectServiceAsync(token);
    }

    private async Task ReconnectServiceAsync(int token)
    {
        while (true)
        {
            int delay;
            lock (_gate)
            {
                if (!ShouldReconnect(token))
                    return;
                delay = NextBackoff();
            }

            await Task.Delay(TimeSpan.FromSeconds(delay)).ConfigureAwait(false);

            lock (_gate)
            {
                if (!ShouldReconnect(token))
                    return;
                if (!TryUseServiceLocked())
                    continue;
                _backoffIndex = 0;
            }
            return;
        }
    }

    private bool ShouldReconnect(int token) =>
        !_disposed && _wanted && token == _generation && _serviceReconnectPending;

    private void OnLine(string? line, object source, long serviceConnection = 0)
    {
        if (line is null || !line.StartsWith("@event ", StringComparison.Ordinal))
            return;

        var body = line[7..];
        var split = body.IndexOf(' ');
        var name = split < 0 ? body : body[..split];
        var value = split < 0 ? "" : body[(split + 1)..];

        if (source is ServicePipe)
        {
            // Validating the pipe, applying the state it describes and handing
            // it to the view share one critical section: a Start/Stop between a
            // separate check and this dispatch would otherwise let a line from
            // the replaced pipe land in the new attempt under its epoch. The
            // view's handlers only post to the dispatcher, so holding the lock
            // here cannot call back into this manager.
            lock (_gate)
            {
                if (_service is null || serviceConnection != _serviceConnectionId ||
                    !ReferenceEquals(source, _service))
                    return;
                DispatchLineLocked(name, value);
            }
            return;
        }

        // Portable child. This path deliberately stays outside the manager lock:
        // a stop holds it while waiting for the child to exit, and the async
        // stdout reader must keep draining so the child can finish. The child
        // never emits `service` events, so a line read after a stop cannot
        // re-arm the restart notice; the view still drops anything queued for
        // an attempt whose epoch has moved on.
        if (name == "incoming")
        {
            lock (_gate)
            {
                if (ReferenceEquals(source, _process) &&
                    IncomingSession.TryParseSnapshot(value, out var sessions))
                    SetIncomingSessions(sessions);
            }
        }
        else
        {
            HostEvent?.Invoke(name, value);
        }
    }

    private void DispatchLineLocked(string name, string value)
    {
        if (name == "incoming")
        {
            if (IncomingSession.TryParseSnapshot(value, out var sessions))
                SetIncomingSessions(sessions);
        }
        else if (name == "service")
            HandleServiceEvent(value);
        else
            HostEvent?.Invoke(name, value);
    }

    private void SetIncomingSessions(IReadOnlyList<IncomingSession> sessions)
    {
        if (_incomingSessions.Count == 0 && sessions.Count == 0)
            return;
        _incomingSessions = sessions;
        IncomingSessionsChanged?.Invoke();
    }

    private void HandleServiceEvent(string value)
    {
        switch (value)
        {
        case "starting":
        case "running":
        case "waiting-session":
            if (value != "running")
            {
                lock (_gate)
                    SetIncomingSessions([]);
            }
            SetRunning(true);
            break;
        case "stopped":
            SetRunning(false);
            break;
        default:
            if (value.StartsWith("exited ", StringComparison.Ordinal) ||
                value.StartsWith("failed ", StringComparison.Ordinal))
            {
                if (value.StartsWith("failed ", StringComparison.Ordinal))
                    LastError = value[7..];
                SetRunning(false);
            }
            else if (value.StartsWith("error ", StringComparison.Ordinal))
            {
                var error = value[6..];
                LastError = error;
                if (string.Equals(error, "elevation-required", StringComparison.Ordinal))
                {
                    SetRunning(false);
                    lock (_gate)
                        BeginElevationLocked();
                }
            }
            break;
        }

        HostEvent?.Invoke("service", value);
    }

    private void BeginElevationLocked()
    {
        if (_elevationPending || _disposed || !OperatingSystem.IsWindows() || _config is not { } config)
            return;
        _elevationPending = true;
        _ = Task.Run(() => ElevateStartAsync(config));
    }

    private async Task ElevateStartAsync(HostConfig config)
    {
        string? startFile = null;
        string? resultFile = null;
        try
        {
            var directory = Path.Combine(Path.GetTempPath(), "remoteflash-elevate");
            Directory.CreateDirectory(directory);
            startFile = Path.Combine(directory, $"{Guid.NewGuid():N}.start");
            resultFile = startFile + ".result";
            var line = ServiceProtocol.SerializeStart(config);
            if (line is null)
            {
                LastError = Strings.UnsupportedServiceArguments;
                HostEvent?.Invoke("service", "error " + Strings.UnsupportedServiceArguments);
                return;
            }
            File.WriteAllText(startFile, line, new UTF8Encoding(false));

            var process = Process.Start(BuildElevationStartInfo(startFile, resultFile));
            if (process is null)
                throw new InvalidOperationException(Strings.CouldNotStartTheAdministratorHelper);

            using (process)
            {
                await process.WaitForExitAsync().ConfigureAwait(false);
                var result = File.Exists(resultFile)
                    ? File.ReadAllText(resultFile).Trim()
                    : process.ExitCode == 0 ? "ok" : "error " + Strings.Format(Strings.ElevationHelperExitCode, process.ExitCode);
                if (!result.StartsWith("ok", StringComparison.Ordinal))
                {
                    var message = result.StartsWith("error ", StringComparison.Ordinal) ? result[6..] : result;
                    message = message switch
                    {
                        ServiceProtocol.MissingStartParameters => Strings.MissingStartParameters,
                        ServiceProtocol.CannotConnectToBackgroundService => Strings.CannotConnectToBackgroundService,
                        ServiceProtocol.CannotSendStartCommand => Strings.CannotSendStartCommand,
                        _ => message,
                    };
                    LastError = message;
                    HostEvent?.Invoke("service", "error " + message);
                }
                else
                {
                    // The service's own "starting"/"running" events carry the
                    // real host state. Just clear the UAC error; a host that
                    // was already running produces no further event.
                    LastError = null;
                    HostEvent?.Invoke("service", "elevated");
                }
            }
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            LastError = Strings.AdministratorApprovalWasCanceled;
            HostEvent?.Invoke("service", "error " + Strings.ElevationCanceledEvent);
        }
        catch (Exception error)
        {
            LastError = error.Message;
            HostEvent?.Invoke("service", "error " + error.Message);
        }
        finally
        {
            TryDelete(startFile);
            TryDelete(resultFile);
            lock (_gate)
                _elevationPending = false;
        }
    }

    private static ProcessStartInfo BuildElevationStartInfo(string startFile, string resultFile)
    {
        var processPath = Environment.ProcessPath;
        var isDotnet = processPath is not null &&
                       string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet",
                           StringComparison.OrdinalIgnoreCase);
        // A native executable re-runs itself; under `dotnet app.dll` the managed
        // entry point is argv[0]. Assembly.Location is empty in single-file and
        // NativeAOT builds, so it cannot be used to find the client.
        var arguments = isDotnet
            ? $"{Quote(Environment.GetCommandLineArgs()[0])} " +
              $"{ServiceProtocol.ElevatedStartSwitch} {Quote(startFile)} {Quote(resultFile)}"
            : $"{ServiceProtocol.ElevatedStartSwitch} {Quote(startFile)} {Quote(resultFile)}";

        return new ProcessStartInfo
        {
            FileName = processPath ?? throw new InvalidOperationException(Strings.CouldNotDetermineTheProgramPath),
            Arguments = arguments,
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";

    private static void TryDelete(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return;
        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void ApplyPermanentLocked() => WriteLineLocked(_permanent.Length == 0 ? "permanent" : "permanent " + _permanent);

    private bool LaunchLocked()
    {
        var exe = ResolveExecutable();
        if (exe is null || _config is null)
        {
            var error = ServiceInstalled
                ? Strings.ServiceAndPortableHostUnavailable
                : Strings.Format(Strings.ExecutableNotFound, ExecutableName);
            LastError = error;
            SetRunning(false);
            // The automatic restart reaches this path after the retry notice is
            // already on screen. Terminate it with the same event the failure
            // below sends, so the view shows the real error instead of waiting
            // for a host that will never start.
            HostEvent?.Invoke("service", "failed " + error);
            return false;
        }

        var args = new List<string>();
        void Add(string key, string value)
        {
            args.Add(key);
            args.Add(value);
        }

        Add("--port", _config.Port.ToString());
        if (_config.Fps > 0)
            Add("--fps", _config.Fps.ToString());
        if (_config.BitrateMbps > 0)
            Add("--bitrate", _config.BitrateMbps.ToString());
        if (_config.Codec != "auto")
            Add("--codec", _config.Codec);
        if (_config.Chroma != "auto")
            Add("--chroma", _config.Chroma);
        Add("--monitor", _config.Monitor.ToString());
        if (!_config.Adaptive)
            args.Add("--no-adaptive");
        if (!string.IsNullOrWhiteSpace(_config.Relay))
        {
            Add("--relay", _config.Relay);
            if (_config.ForceRelay)
                args.Add("--force-relay");
        }
        Add("--server-mode", _config.ModeArgument);
        if (_config.IssuerKey.Length > 0)
            Add("--issuer-key", _config.IssuerKey);
        if (_config.DeploymentId.Length > 0)
            Add("--deployment-id", _config.DeploymentId);
        Add("--temp-password-mode", _config.TempPasswordMode == 1 ? "daily" : "after-use");

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        // Match the per-user state location the portable control center uses;
        // the override keeps sandboxed runs away from an unwritable APPDATA.
        var stateRoot = Environment.GetEnvironmentVariable("REMOTEFLASH_HOST_APPDATA");
        if (!string.IsNullOrEmpty(stateRoot))
            psi.Environment[OperatingSystem.IsWindows() ? "APPDATA" : "XDG_CONFIG_HOME"] = stateRoot;

        // The relay access key is a deployment secret. Hand it to the host
        // through the environment instead of the command line, where any
        // process on the machine could read it; an inherited value must not
        // leak into a host that has no key configured.
        if (!string.IsNullOrWhiteSpace(_config.RelayKey))
            psi.Environment["REMOTEFLASH_HOST_RELAY_KEY"] = _config.RelayKey;
        else
            psi.Environment.Remove("REMOTEFLASH_HOST_RELAY_KEY");

        try
        {
            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            DataReceivedEventHandler onLine = (_, e) => OnLine(e.Data, process);
            process.OutputDataReceived += onLine;
            process.ErrorDataReceived += onLine;
            process.Exited += (_, _) => OnProcessExited(process);
            process.Start();
            HostEvent?.Invoke("service", "starting");
            _process = process;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            AssignToJob(process);
            LastError = null;
            SetRunning(true);
            HostEvent?.Invoke("service", "running");
            if (!string.IsNullOrEmpty(_permanent))
                WriteLineLocked("permanent " + _permanent);
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            SetRunning(false);
            HostEvent?.Invoke("service", "failed " + ex.Message);
            return false;
        }
    }

    private void StopProcessLocked()
    {
        var process = _process;
        _process = null;
        SetIncomingSessions([]);
        if (process is null)
            return;
        try
        {
            if (!process.HasExited)
            {
                try
                {
                    process.StandardInput.WriteLine("quit");
                    process.StandardInput.Flush();
                }
                catch (IOException)
                {
                }
                if (!process.WaitForExit(2000))
                    process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
        finally
        {
            process.Dispose();
        }
    }

    // Portable mode owns the relaunch itself, so it can promise one whenever
    // sharing is still wanted. Stopping clears that promise; a disposed broker
    // emits nothing. Mirrors the service's `exited <code> retrying` / `stopped`
    // vocabulary so the view interprets both modes identically.
    internal static string? PortableExitEvent(bool wanted, bool disposed, int? exitCode)
    {
        if (!wanted)
            return "stopped";
        if (disposed)
            return null;
        return $"exited {(exitCode is null ? "?" : exitCode.Value.ToString(CultureInfo.InvariantCulture))} retrying";
    }

    private void OnProcessExited(Process process)
    {
        int? code = null;
        try
        {
            if (process.HasExited)
                code = process.ExitCode;
        }
        catch (InvalidOperationException)
        {
        }

        int generation;
        lock (_gate)
        {
            if (!ReferenceEquals(_process, process))
                return;
            _process = null;
            // The child that produced the queued lines is gone; the relaunch
            // that follows (if any) is a new attempt for the view.
            BeginShareEpochLocked();
            generation = _generation;
            var restart = _wanted && !_disposed;
            var exitEvent = PortableExitEvent(_wanted, _disposed, code);
            SetRunning(false);
            if (exitEvent is not null)
                HostEvent?.Invoke("service", exitEvent);
            if (!restart)
                return;
        }

        _ = RestartAfterBackoffAsync(generation);
    }

    private async Task RestartAfterBackoffAsync(int generation)
    {
        await Task.Delay(TimeSpan.FromSeconds(NextBackoff())).ConfigureAwait(false);
        lock (_gate)
        {
            if (_disposed || !_wanted || _process is not null || generation != _generation)
                return;
            LaunchLocked();
        }
    }

    private int NextBackoff()
    {
        var last = Backoffs.Length - 1;
        var delay = Backoffs[Math.Min(_backoffIndex, last)];
        _backoffIndex = Math.Min(_backoffIndex + 1, last);
        return delay;
    }

    private bool WriteLineLocked(string line)
    {
        var process = _process;
        if (process is null || process.HasExited)
            return false;
        try
        {
            process.StandardInput.WriteLine(line);
            process.StandardInput.Flush();
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            return false;
        }
    }

    private void SetRunning(bool running)
    {
        int epoch;
        lock (_gate)
        {
            if (!running)
                SetIncomingSessions([]);
            if (_running == running)
                return;
            _running = running;
            // Tag the transition with the attempt it belongs to: the view
            // applies it through the dispatcher and must ignore it if a later
            // Start/Stop has already advanced the epoch.
            epoch = _shareEpoch;
        }
        RunningChanged?.Invoke(running, epoch);
    }

    private static IntPtr CreateJob()
    {
        try
        {
            var job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero)
                return IntPtr.Zero;
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = 0x2000; // KILL_ON_JOB_CLOSE
            if (!SetInformationJobObject(job, 9, ref info, (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
            {
                CloseHandle(job);
                return IntPtr.Zero;
            }
            return job;
        }
        catch (DllNotFoundException)
        {
            return IntPtr.Zero;
        }
    }

    private void AssignToJob(Process process)
    {
        if (_job == IntPtr.Zero)
            return;
        try
        {
            AssignProcessToJobObject(_job, process.Handle);
        }
        catch (Exception)
        {
            // A sandbox may already own the process; the stdin pipe still makes
            // the host exit when this process dies.
        }
    }

    public void Dispose()
    {
        ServicePipe? service;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            service = ReleaseHostLocked();
        }
        service?.Dispose();
        if (_job != IntPtr.Zero)
            CloseHandle(_job);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr securityAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info,
                                                       uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
