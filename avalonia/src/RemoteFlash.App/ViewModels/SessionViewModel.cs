using RemoteFlash.App.Views;

namespace RemoteFlash.App.ViewModels;

public sealed partial class SessionViewModel : ObservableObject
{
    internal SessionViewModel(MainViewModel main)
    {
        Main = main;
        _monitorState = new(id => { _session?.CancelMonitorRequest(id); });
        _stateTimer = PollTimer(200, PollState);
        _statsTimer = PollTimer(1000, PollStats);
        _cursorTimer = PollTimer(50, PollCursor);
    }

    private static DispatcherTimer PollTimer(int intervalMs, Action poll)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(intervalMs) };
        timer.Tick += (_, _) => poll();
        return timer;
    }

    public MainViewModel Main { get; }

    private readonly DispatcherTimer _stateTimer;
    private readonly DispatcherTimer _statsTimer;
    private readonly DispatcherTimer _cursorTimer;
    private DateTime _deadline = DateTime.MaxValue;
    private DateTime _connectStartedUtc;
    private InitialConnectionProbe _initialProbe;
    // Give native recovery time before restarting with fresh DNS and tickets.
    private static readonly TimeSpan NativeRecoveryWindow = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RestartWindow = TimeSpan.FromSeconds(10);
    private const int InitialRetryLimit = 3;
    private DateTime _dropDetectedUtc = DateTime.MinValue;
    private DateTime _nextRestartUtc = DateTime.MaxValue;
    private int _reconnectAttempts;
    private bool _restartInFlight;
    private bool _everConnected;
    private bool _connected;
    private bool _closing;
    private Task? _closeTask;
    private readonly TaskCompletionSource _removed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _autoAcceptedFingerprint;
    private bool _inputSelfTestStarted;
    private ConnectionProfile? _activeProfile;
    private ConnectionTarget? _activeSessionTarget;
    private bool _serverTicketInUse;
    private DeviceConnectMode _pendingConnectMode = DeviceConnectMode.Control;
    private bool _pendingFileTransfer;
    private bool _appBackground;
    private bool _cancelPending;
    private int _loggedConnectStage = -1;
    private int _loggedPathKind = int.MinValue;
    private bool _loggedFingerprintPrompt;
    private string _loggedMediaSummary = "";

    internal bool UsesServerTicket => InSession && _serverTicketInUse;
    internal (DeviceEntry Entry, DeviceConnectMode Mode)? RememberedDevice { get; init; }
    internal sealed record EnterpriseAttempt(ServerProfile Server, string Deployment, string DeviceId,
        string DisplayName, DeviceConnectMode Mode, bool ForceRelay);

    internal EnterpriseAttempt? ManagedAttempt { get; private set; }
    internal EnterpriseFailure ManagedFailure { get; set; }
    private byte[]? _managedController;
    private ManagedSessionGrant? _managedGrant;
    private ManagedSessionGrant? _leaseOwner;
    private SettingsViewModel.LeaseScope? _leaseScope;

    internal Task EndLeaseScopeAsync(SettingsViewModel.LeaseScope scope)
    {
        if (_leaseScope != scope) return Task.CompletedTask;
        if (!InSession)
        {
            CancelPendingConnect();
            return Task.CompletedTask;
        }
        Error = Strings.SignedOutSessionEnded;
        return CloseSessionAsync(true);
    }
    private bool _renewingManagedGrant;

    internal async Task RenewManagedLeaseAsync()
    {
        if (_renewingManagedGrant || !SessionConnected || _closing || _managedController is not { } controller ||
            _managedGrant is not { } grant || _activeProfile is not { ServerMode: ServerMode.Enterprise } profile ||
            profile.DeploymentId != Main.Preferences.DeploymentId ||
            grant.Remaining > TimeSpan.FromSeconds(23))
            return;
        _renewingManagedGrant = true;
        try
        {
            var id = grant.SessionId;
            if (_leaseScope is not { Draining: false } scope) return;
            var (renewed, failure) = await Main.Preferences.GetManagedGrantAsync(scope, profile.DeviceId, controller, id);
            if (_closing || !ReferenceEquals(_managedGrant, grant))
                return;
            if (renewed is not null && renewed.ExpiresAt > grant.ExpiresAt)
            {
                _managedGrant = renewed;
                Session.SetAccountTicket(renewed.Bytes);
            }
            else if (failure is EnterpriseFailure.LeaseEnded or EnterpriseFailure.SignInRequired or EnterpriseFailure.ResourceLimit)
            {
                ShowManagedFailure(failure);
                await CloseSessionAsync(true);
            }
        }
        finally
        {
            _renewingManagedGrant = false;
        }
    }

    private void ShowManagedFailure(EnterpriseFailure failure)
    {
        ManagedFailure = failure;
        Error = EnterpriseErrors.Describe(failure);
        if (failure != EnterpriseFailure.None)
            ClientLog.Warn("managed_failure", ("failure", FailureName(failure)));
    }

    private string DescribeSessionTimeout(int stage) => SessionMessages.DescribeTimeout(stage, ManagedAttempt is not null);
    internal bool CanCaptureKeyboard => InSession && SessionConnected && CanUseKeyboard && !WatchMode && !_closing && IsPresented;
    internal ConnectionProfile? ActiveProfile => _activeProfile;

    internal void SetConnectMode(DeviceConnectMode mode) => _pendingConnectMode = mode;

    internal void ResetConnectMode()
    {
        _pendingConnectMode = DeviceConnectMode.Control;
        _pendingFileTransfer = false;
    }

    internal void StopPolling()
    {
        ResetVirtualDisplay();
        ResetMonitors();
        _stateTimer.Stop();
        _statsTimer.Stop();
        _cursorTimer.Stop();
    }

    private bool _suppressQualitySync;
    private string _hudPathLabel = "";
    private string _hudFpsText = "0";
    private string _hudBitrateText = "0.0M";
    private string _hudRttText = "-";
    private string _hudDecodeText = "0.0ms";
    private string _hudLossText = "0.0%";
    private MetricLevel _hudRttLevel = MetricLevel.Good;
    private MetricLevel _hudLossLevel = MetricLevel.Good;
    private string _hudHostSummary = "";
    private string _hudLocalSummary = "";
    private string _hudRemoteSummary = "";
    private string _hudSystemSummary = "";
    private readonly SessionOverloadControl _overload = new();
    private string _overloadNotice = "";
    // Test seam: avoids creating a native session when exercising quality
    // decisions in managed tests.
    internal Action<MediaQualityConfig>? MediaConfigApplyOverride { get; set; }

    [ObservableProperty] private SessionRuntimeDetails _runtimeDetails = SessionRuntimeDetails.Empty;

    // Created on first use: the connect form in MainViewModel.RemoteSession
    // never starts a session, so it needs no native handle.
    private SessionController? _session;
    public SessionController Session => _session ??= new();

    internal void DisposeSession()
    {
        _cancelPending = true;
        _leaseOwner?.Release();
        _leaseOwner = null;
        // Dispose synchronously joins the native writer before destroying its
        // handle. Reconcile final files without waiting on the UI dispatcher.
        _session?.Dispose();
        FileTransfer?.CompleteAfterNativeStop();
        FileTransferWindow.CompleteAfterNativeStop(this);
        FileTransfer?.Dispose();
        FileTransfer = null;
    }

    // The tab this session is shown in is the selected one. Only that tab owns
    // the keyboard, the overlays and full media quality.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPresented))]
    private bool _isActiveTab;

    // A desktop session can move its view into its own window. While detached
    // it stays "presented" — full quality, input and overlays — regardless of
    // which tab is selected in the main window.
    public bool IsDetached => _detachedWindow is not null;
    public bool IsPresented => IsActiveTab || IsDetached;

    private DetachedSessionWindow? _detachedWindow;
    public DetachedSessionWindow? DetachedWindow
    {
        get => _detachedWindow;
        internal set
        {
            var wasPresented = IsPresented;
            if (SetProperty(ref _detachedWindow, value))
            {
                OnPropertyChanged(nameof(IsDetached));
                OnPropertyChanged(nameof(IsPresented));
                OnPropertyChanged(nameof(HostedView));
                // Detaching a background tab makes it presented again; restore
                // full media quality and ask for a fresh reference frame.
                if (!wasPresented && IsPresented && InSession)
                {
                    ApplyQuality();
                    Session.RequestKeyFrame();
                }
            }
        }
    }

    private Control? _sessionView;
    // In-process drag payload for dragging a detached session back onto the
    // main window's tab strip (see SessionView and MainView).
    internal static readonly DataFormat<SessionViewModel> DockDragFormat =
        DataFormat.CreateInProcessFormat<SessionViewModel>("RemoteFlash.DockSession");
    // The single SessionView for this session, hosted either by the main
    // window's tab area or by DetachedWindow. It reads as null while detached
    // so the main window's ContentControl releases it; the detached window
    // holds the same instance, so the native video surface is rebuilt in the
    // new top level instead of duplicated.
    public Control? HostedView => _detachedWindow is null
        ? _sessionView ??= SessionViewFactory.Create?.Invoke(this)
        : null;

    // The device name the tab was opened from; empty for quick connect.
    [ObservableProperty, NotifyPropertyChangedFor(nameof(TabTitle))]
    private string _displayName = "";

    public string TabTitle => DisplayName.Length > 0 ? DisplayName
        : TargetText.Length > 0 ? TargetText : Strings.RemoteSession;

    // Inactive tabs and a backgrounded app keep the session alive on a low
    // media profile; the picture comes back with a key frame.
    private bool Throttled => _appBackground || !IsPresented;

    partial void OnIsActiveTabChanged(bool value)
    {
        if (!value)
            _session?.ReleaseAll();
        if (!InSession)
            return;
        ApplyQuality();
        if (!Throttled)
            Session.RequestKeyFrame();
    }

    partial void OnPromptVisibleChanged(bool value)
    {
        // The fingerprint prompt blocks this session only; bring its tab forward.
        if (value)
            Main.ActivateSession(this);
    }

    internal void CopyConnectForm(SessionViewModel form)
    {
        Host = form.Host;
        PortText = form.PortText;
        Password = form.Password;
        DeviceId = form.DeviceId;
        ForceRelay = form.ForceRelay;
        ConnectByDeviceId = form.ConnectByDeviceId;
        AutoAcceptFingerprint = form.AutoAcceptFingerprint;
        CodecCaps = form.CodecCaps;
        _pendingConnectMode = form._pendingConnectMode;
        _appBackground = form._appBackground;
    }

    // The control center shows why the last session ended once its tab is gone.
    internal void ShowEndedSession(SessionViewModel ended)
    {
        TargetText = ended.TargetText;
        Status = ended.Status;
        Error = ended.Error;
    }

    internal DeviceConnectMode PendingConnectMode => _pendingConnectMode;

    // Files-mode sessions keep file permissions but never advertise or use
    // clipboard capabilities, so file browsing and clipboard auth stay
    // isolated. Mirrors the native fileTransferOnly flag.
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanReadClipboard), nameof(CanWriteClipboard),
        nameof(RestrictionText))]
    private bool _fileOnlyMode;

    // Closing a tab that is still before rf_start: let ConnectAsync stop at its
    // next await instead of starting a session nobody is looking at.
    internal void CancelPendingConnect()
    {
        if (InSession) return;
        _cancelPending = true;
        _leaseOwner?.Release();
    }

    internal bool IsClosing => _closing || _closeTask is not null;

    internal Task Removed => _removed.Task;

    internal Task CloseForMinimizeAsync()
    {
        if (InSession || IsClosing)
            return CloseSessionAsync(false);
        CancelPendingConnect();
        return Removed;
    }

    internal void NotifyRemoved() => _removed.TrySetResult();

    internal void RequestSendFile()
    {
        if (SessionConnected)
            RequestFileTransferPage();
        else
            _pendingFileTransfer = true;
    }

    // The file transfer page of this session. The desktop opens it in a
    // window of its own; the phone has no separate window and hosts it
    // inside the session page.
    private void RequestFileTransferPage()
    {
        if (!CanBrowseFiles) return;
        if (Main.IsAndroid)
        {
            OpenFileTransfer();
            return;
        }
        SendFileRequested?.Invoke();
    }

    // Raised once a file-transfer connect reaches the host; the desktop
    // session page opens the file transfer window of the session.
    public event Action? SendFileRequested;

    // The phone has no separate window, so the file transfer page is a
    // full-page overlay of the session page.
    [ObservableProperty] private bool _fileTransferVisible;

    private FileTransferViewModel? _fileTransfer;

    // The page of this session. It is created when the page is opened the
    // first time and lives as long as the session does.
    internal FileTransferViewModel? FileTransfer
    {
        get => _fileTransfer;
        private set => SetProperty(ref _fileTransfer, value);
    }

    // Opens the file transfer page of this session. The session keeps
    // running behind it; only the page stops polling when it is closed.
    internal void OpenFileTransfer()
    {
        if (!SessionConnected)
            return;
        FileTransfer ??= new FileTransferViewModel(this);
        FileTransferVisible = true;
        FileTransfer.Start();
    }

    internal void CloseFileTransfer()
    {
        FileTransferVisible = false;
        FileTransfer?.StopPolling();
    }

    public IReadOnlyList<string> QualityOptions { get; } =
    [
        Strings.DataSaver,
        Strings.Balanced,
        Strings.Original,
        Strings.HighQuality,
        Strings.Fastest,
        Strings.Custom,
    ];

    public IReadOnlyList<string> FpsOptions { get; } =
    [
        Strings.Auto,
        Strings.Format(Strings.FpsFormat, 30),
        Strings.Format(Strings.FpsFormat, 60),
        Strings.Format(Strings.FpsFormat, 90),
        Strings.Format(Strings.FpsFormat, 120),
        Strings.Format(Strings.FpsFormat, 144),
        Strings.Format(Strings.FpsFormat, 240),
    ];

    public IReadOnlyList<string> ChromaOptions { get; } =
    [
        Strings.Auto,
        Strings.Chroma420,
        Strings.Chroma444,
        Strings.ChromaGray,
    ];

    public IReadOnlyList<string> CodecOptions { get; } =
    [
        Strings.Auto,
        Strings.CodecH264,
        Strings.CodecHevc,
        Strings.CodecAv1,
        Strings.CodecVp9,
    ];

    // Test-only: accept the first-contact fingerprint without a human.
    public bool AutoAcceptFingerprint { get; internal set; }

    // Desktop decoders handle H.264, HEVC and 4:4:4 for both codecs, plus
    // AV1/VP9 8-bit 4:2:0 through FFmpeg. Android overrides this with the
    // MediaCodec capability mask before connecting.
    // Bits: kCodecCapH264/Hevc, per-codec H.264/HEVC 4:4:4 bits
    // (kCodecCapH264Chroma444/Hevc), and AV1/VP9 (bits 5/6).
    public int CodecCaps { get; set; } = 0x7B;

    [ObservableProperty] private string _host = "127.0.0.1";
    [ObservableProperty] private string _portText = "47800";
    [ObservableProperty] private string _password = "";
    [ObservableProperty] private string _deviceId = "";
    [ObservableProperty] private bool _forceRelay;
    [ObservableProperty] private bool _inSession;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowConnectionStatus))]
    private bool _isBusy;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RemoteConnectionStatus)),
     NotifyPropertyChangedFor(nameof(HudState))]
    private string _status = Strings.NotConnected;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RemoteConnectionStatus)),
     NotifyPropertyChangedFor(nameof(ShowConnectionStatus)),
     NotifyPropertyChangedFor(nameof(HudState))]
    private string _error = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RemoteConnectionStatus))]
    private string _latencyText = "";
    [ObservableProperty] private string _statsText = "";
    [ObservableProperty] private string _fileProgressText = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RemoteConnectionStatus)),
     NotifyPropertyChangedFor(nameof(HudState)), NotifyPropertyChangedFor(nameof(TabTitle))]
    private string _targetText = "";
    [ObservableProperty] private bool _promptVisible;
    [ObservableProperty] private string _promptTarget = "";
    public string FingerprintVerificationHelp => _activeProfile?.ServerMode == ServerMode.Forward
        ? Strings.VerifyForwardHostFingerprint : Strings.FirstDirectIpVerification;
    [ObservableProperty] private string _promptFingerprint = "";

    public bool ShowConnectionStatus => IsBusy || Error.Length > 0;

    public ConnectionStatus RemoteConnectionStatus => new(
        TargetText.Length > 0 ? TargetText : Strings.RemoteSession,
        Error.Length > 0 ? Error : SessionConnected && LatencyText.Length > 0
            ? $"{Status} · {LatencyText}" : Status,
        Error.Length > 0 ? ConnectionPhase.Error :
        SessionConnected ? ConnectionPhase.Connected : ConnectionPhase.Pending);

    partial void OnSessionConnectedChanged(bool value)
    {
        EffectivePermissions = value ? Session.EffectiveAllow : 0;
        CanSendSecureAttention = value && Session.CanSendSecureAttention;
        OnPropertyChanged(nameof(RestrictionText));
        if (!value)
        {
            HostLimits = null;
            LatencyText = "";
            ResetHudMetrics();
            ResetOverload();
        }
        OnPropertyChanged(nameof(HudState));
    }

    // Session presentation, HUD, and quality.
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsCustomQuality)),
     NotifyPropertyChangedFor(nameof(QualityButtonText)),
     NotifyPropertyChangedFor(nameof(HudState)),
     NotifyPropertyChangedFor(nameof(IsPresetDataSaver)),
     NotifyPropertyChangedFor(nameof(IsPresetBalanced)),
     NotifyPropertyChangedFor(nameof(IsPresetOriginal)),
     NotifyPropertyChangedFor(nameof(IsPresetHighQuality)),
     NotifyPropertyChangedFor(nameof(IsPresetFastest))]
    private int _selectedQuality = 1;

    private MediaQualityConfig _customQuality;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HudToggleText)),
     NotifyPropertyChangedFor(nameof(ShowOverloadNoticeInBar))]
    private bool _showHud = true;

    public bool ShowOverloadNoticeInBar => !ShowHud && _overloadNotice.Length > 0;
    public bool IsCustomQuality => SelectedQuality == SessionQuality.CustomIndex;
    public bool IsPresetDataSaver => SelectedQuality == 0;
    public bool IsPresetBalanced => SelectedQuality == 1;
    public bool IsPresetOriginal => SelectedQuality == 2;
    public bool IsPresetHighQuality => SelectedQuality == 3;
    public bool IsPresetFastest => SelectedQuality == 4;

    public string HudToggleText => ShowHud ? Strings.HideHud : Strings.ShowHud;

    public string QualityButtonText
    {
        get
        {
            var idx = EffectiveQuality;
            if (idx < 0) return Strings.Auto;
            if (idx != SessionQuality.CustomIndex)
                return QualityOptions[idx];
            var cfg = ResolveCurrentQuality();
            var bitrate = cfg.BitrateMbps > 0 ? $"{cfg.BitrateMbps}M" : Strings.Auto;
            var fps = cfg.Fps > 0 ? $"{cfg.Fps}fps" : Strings.Auto;
            return $"{Strings.Custom} · {bitrate}/{fps}";
        }
    }

    public SessionHudState HudState => new(
        TargetText.Length > 0 ? TargetText : Strings.RemoteSession,
        Error.Length > 0 ? Error : Status,
        Error.Length > 0 ? ConnectionPhase.Error :
        SessionConnected ? ConnectionPhase.Connected : ConnectionPhase.Pending,
        SessionConnected,
        _hudPathLabel,
        QualityButtonText,
        VideoWidth > 0 && VideoHeight > 0 ? $"{VideoWidth}×{VideoHeight}" : "",
        _hudFpsText,
        _hudBitrateText,
        _hudRttText,
        _hudDecodeText,
        _hudLossText,
        _hudRttLevel,
        _hudLossLevel,
        _hudHostSummary,
        _hudLocalSummary,
        _hudRemoteSummary,
        _hudSystemSummary,
        _overloadNotice);

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HudState))] private int _videoWidth;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HudState))] private int _videoHeight;
    [ObservableProperty] private CursorSnapshot? _remotePointer;
    [ObservableProperty] private bool _showRemoteCursor;
    [ObservableProperty] private bool _syncClipboard = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(UseActualSize))] private bool _actualSize;
    public bool UseActualSize => ActualSize && !Main.IsAndroid;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowMobileToolbar))]
    private bool _watchMode;

    public bool ShowMobileToolbar => Main.IsAndroid && !WatchMode;

    partial void OnWatchModeChanged(bool value)
    {
        OnPropertyChanged(nameof(RestrictionText));
        Session.SetVirtualDisplayWatchMode(value);
        if (value)
        {
            CanSendSecureAttention = false;
            Session.ClearClipboardFiles();
        }
        if (!value)
        {
            CanSendSecureAttention = SessionConnected && Session.CanSendSecureAttention;
            return;
        }
        ResetVirtualDisplay();
        ResetMonitors();
        Session.ReleaseAll();
        Session.SetKeyboardCapture(false);
    }

    // Quick-connect sheet target selector.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectByAddress))]
    private bool _connectByDeviceId;

    public bool ConnectByAddress
    {
        get => !ConnectByDeviceId;
        set
        {
            if (value)
                ConnectByDeviceId = false;
        }
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(RemoteConnectionStatus)),
     NotifyPropertyChangedFor(nameof(HudState))]
    private bool _sessionConnected;

    private void LoadSessionOptions(SessionOptions options)
    {
        _suppressQualitySync = true;
        try
        {
            SetCustomQuality(SessionQuality.Resolve(SessionQuality.CustomIndex, options.CustomBitrateMbps,
                options.CustomFps, options.CustomCodec, options.CustomChroma));
            SelectedQuality = Math.Clamp(options.Quality, 0, SessionQuality.CustomIndex);
            ShowHud = options.ShowHud;
            ShowRemoteCursor = options.ShowRemoteCursor;
            SyncClipboard = options.SyncClipboard;
            ActualSize = options.ActualSize;
        }
        finally
        {
            _suppressQualitySync = false;
        }
    }

    private void SetCustomQuality(MediaQualityConfig quality)
    {
        if (SetProperty(ref _customQuality, quality, nameof(QualityButtonText)))
            OnPropertyChanged(nameof(HudState));
    }

    private MediaQualityConfig RequestedQuality =>
        IsCustomQuality ? _customQuality : SessionQuality.Preset(SelectedQuality);

    public int EffectiveQuality => HostLimits?.Allows(SelectedQuality) == true ? SelectedQuality : -1;
    public MediaQualityConfig ResolveCurrentQuality() =>
        HostLimits?.Resolve(SelectedQuality, RequestedQuality) ?? SessionQuality.Auto;

    internal void ChooseQuality(int index)
    {
        if (HostLimits?.Allows(index) == true) SelectedQuality = index;
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(QualityButtonText), nameof(RestrictionText))]
    private MediaLimits? _hostLimits;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanUseKeyboard), nameof(CanUseIme), nameof(CanUsePointer), nameof(CanSendFiles),
        nameof(CanBrowseFiles), nameof(CanReadClipboard), nameof(CanWriteClipboard), nameof(RestrictionText))]
    private uint _effectivePermissions;

    // Host advertises kCapSecureAttention (Windows service host) and this
    // session may send keyboard input, so Ctrl+Alt+Del can be sent remotely.
    [ObservableProperty] private bool _canSendSecureAttention;

    public bool SendSecureAttention()
    {
        if (!CanSendSecureAttention || !SessionConnected)
            return false;
        // Drop held modifiers (a physical Ctrl+Alt+Del reaches the key handler
        // on platforms that let applications see it) before asking for the SAS.
        Session.ReleaseAll();
        return Session.SendSecureAttention();
    }

    // protocol.h kCap* bits, after intersecting both peers' capabilities and allow revisions.
    public bool CanUseKeyboard => (EffectivePermissions & 1) != 0;
    public bool CanUseIme => (EffectivePermissions & 2) != 0;
    public bool CanUsePointer => (EffectivePermissions & 4) != 0;
    public bool CanWriteClipboard => SyncClipboard && !FileOnlyMode && (EffectivePermissions & 8) != 0;
    public bool CanReadClipboard => SyncClipboard && !FileOnlyMode && (EffectivePermissions & 16) != 0;
    public bool CanSendFiles => (EffectivePermissions & 64) != 0;
    public bool CanBrowseFiles => (EffectivePermissions & 256) != 0;
    public bool CanModifyFiles => (EffectivePermissions & 512) != 0;

    public string RestrictionText
    {
        get
        {
            if (!SessionConnected) return "";
            var denied = new List<string>();
            if (!WatchMode && !CanUseKeyboard) denied.Add(Strings.Keyboard);
            if (!WatchMode && (EffectivePermissions & 4) == 0) denied.Add(Strings.PlanPointer);
            if (!CanUseIme) denied.Add("IME");
            if (SyncClipboard && !CanReadClipboard) denied.Add(Strings.ReadRemoteClipboard);
            if (SyncClipboard && !CanWriteClipboard) denied.Add(Strings.SendLocalClipboard);
            if (!CanSendFiles) denied.Add(Strings.FileTransferUpload);
            if (!CanBrowseFiles) denied.Add(Strings.Files);
            else if (!CanModifyFiles) denied.Add(Strings.PlanModify);
            if (HostLimits is { } limits && (EffectiveQuality < 0 || RequestedQuality != ResolveCurrentQuality()))
                denied.Add($"{Strings.Quality} · {limits.RateLabel}");
            return denied.Count == 0 ? "" : Strings.Format(Strings.SessionRestricted, string.Join(" · ", denied));
        }
    }

    public void ApplyCustomQuality(int bitrateMbps, int fpsIndex, int chromaIndex, int codecIndex)
    {
        if (HostLimits is not { Custom: true } limits) return;
        var requested = new MediaQualityConfig(
            SessionQuality.ClampBitrate(bitrateMbps),
            SessionQuality.FpsValues[Math.Clamp(fpsIndex, 0, SessionQuality.FpsValues.Length - 1)],
            SessionQuality.CodecValues[Math.Clamp(codecIndex, 0, SessionQuality.CodecValues.Length - 1)],
            SessionQuality.ChromaValues[Math.Clamp(chromaIndex, 0, SessionQuality.ChromaValues.Length - 1)]);
        var permitted = limits.CustomFps ? requested : requested with { Fps = 0 };
        if (limits.Apply(permitted) != permitted) return;
        _suppressQualitySync = true;
        try
        {
            SetCustomQuality(limits.CustomFps ? requested : requested with { Fps = _customQuality.Fps });
            SelectedQuality = SessionQuality.CustomIndex;
        }
        finally
        {
            _suppressQualitySync = false;
        }
        OnQualityChanged();
    }

    public void ApplyCustomFps(int fpsIndex)
    {
        if (HostLimits is not { } limits || fpsIndex < 0 || fpsIndex >= SessionQuality.FpsValues.Length ||
            !limits.TryChangeFps(_customQuality, SessionQuality.FpsValues[fpsIndex], out var updated)) return;
        _suppressQualitySync = true;
        try
        {
            SetCustomQuality(updated);
            SelectedQuality = SessionQuality.CustomIndex;
        }
        finally { _suppressQualitySync = false; }
        OnQualityChanged();
    }

    [RelayCommand]
    private void SelectQualityPreset(string? parameter)
    {
        if (int.TryParse(parameter, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
            ChooseQuality(index);
    }

    [RelayCommand]
    private void ToggleHud() => ShowHud = !ShowHud;

    partial void OnShowHudChanged(bool value) => SaveSessionOptions();

    partial void OnActualSizeChanged(bool value) => SaveSessionOptions();

    partial void OnSyncClipboardChanged(bool value)
    {
        OnPropertyChanged(nameof(RestrictionText));
        OnPropertyChanged(nameof(CanReadClipboard));
        OnPropertyChanged(nameof(CanWriteClipboard));
        Session.SetClipboardSyncEnabled(value);
        if (!value)
            Session.ClearClipboardFiles();
        SaveSessionOptions();
    }

    partial void OnShowRemoteCursorChanged(bool value)
    {
        if (OperatingSystem.IsLinux())
            Session.SetRemoteCursorVisible(value);
        SaveSessionOptions();
    }

    partial void OnSelectedQualityChanged(int value) => OnQualityChanged();

    private void OnQualityChanged()
    {
        OnPropertyChanged(nameof(RestrictionText));
        if (_suppressQualitySync)
            return;
        // A manual choice replaces any temporary automatic ceiling.
        ResetOverload();
        SaveSessionOptions();
        if (InSession)
            ApplyQuality();
    }

    private void SaveSessionOptions()
    {
        if (_suppressQualitySync || !_everConnected || _closing || _activeSessionTarget is not { } target)
            return;
        var options = new SessionOptions(SelectedQuality, _customQuality.BitrateMbps, _customQuality.Fps,
            _customQuality.Codec, _customQuality.Chroma, ShowHud, ShowRemoteCursor, SyncClipboard, ActualSize);
        if (EffectiveQuality < 0)
        {
            var previous = Main.Settings.GetSessionOptions(target);
            options = previous with
            {
                ShowHud = ShowHud, ShowRemoteCursor = ShowRemoteCursor, SyncClipboard = SyncClipboard,
                ActualSize = ActualSize,
            };
        }
        if (Main.Settings.RememberSessionOptions(target, options))
            Main.Settings.Save();
    }

    private void ApplyQuality()
    {
        MediaQualityConfig cfg;
        if (Throttled)
        {
            ResetOverload();
            cfg = HostLimits is { } limits
                ? limits.Apply(new MediaQualityConfig(1, 5, -1, -1)) : ResolveCurrentQuality();
        }
        else
        {
            cfg = _overload.ResolveConfig(ResolveCurrentQuality(), HostLimits);
        }
        ApplySessionConfig(cfg);
    }

    private void ApplySessionConfig(MediaQualityConfig cfg)
    {
        if (MediaConfigApplyOverride is { } apply)
        {
            apply(cfg);
            return;
        }
        Session.SetConfig(cfg.BitrateMbps, cfg.Fps, cfg.Codec, cfg.Chroma);
    }

    private void ResetOverload()
    {
        _overload.Reset();
        UpdateOverloadNotice();
    }

    private void UpdateOverloadNotice()
    {
        var notice = "";
        if (_overload.ShowNotice)
            notice = _overload.AppliedFpsCap is { } fps
                ? Strings.Format(Strings.ClientDecodeSlowLimited, fps)
                : Strings.ClientDecodeSlow;
        if (_overloadNotice == notice)
            return;
        _overloadNotice = notice;
        OnPropertyChanged(nameof(HudState));
        OnPropertyChanged(nameof(ShowOverloadNoticeInBar));
    }

    internal ClientOverloadUpdate ObserveClientOverload(ClientDecodeSample sample)
    {
        // On Android DecodeMs spans MediaCodec feed-to-output pipeline latency
        // rather than a direct decode call, so a budget comparison is not a
        // reliable local-overload signal there; only act where it is.
        if (Main.IsAndroid || !SessionConnected || Throttled || HostLimits is not { } limits)
            return default;
        var update = _overload.Observe(sample, ResolveCurrentQuality(), limits);
        if (!update.Changed)
            return update;
        UpdateOverloadNotice();
        if (update.ConfigChanged || update.OverloadChanged)
            ApplyQuality();
        if (update.OverloadChanged)
        {
            if (update.Overloaded)
                ClientLog.Info("client_decode_overload",
                    ("decoded_fps", sample.DecodedFps.ToString(CultureInfo.InvariantCulture)),
                    ("decode_ms", sample.DecodeMs.ToString("F1", CultureInfo.InvariantCulture)),
                    ("fps_cap", update.FpsCap?.ToString(CultureInfo.InvariantCulture) ?? ""),
                    ("applied_fps", update.AppliedFpsCap?.ToString(CultureInfo.InvariantCulture) ?? ""));
            else
                ClientLog.Info("client_decode_recovered");
        }
        else if (update.ConfigChanged && update.Overloaded && update.AppliedFpsCap is { } stepped)
        {
            ClientLog.Info("client_decode_fps_step",
                ("applied_fps", stepped.ToString(CultureInfo.InvariantCulture)));
        }
        return update;
    }

    [RelayCommand]
    internal async Task ConnectAsync()
    {
        if (IsBusy || InSession)
            return;
        TargetText = "";
        Error = "";
        ConnectionTarget target;
        if (ConnectByDeviceId)
        {
            if (!Main.Preferences.RelayEnabled)
            {
                Error = Strings.DeviceIdWithoutRelay;
                ClientLog.Warn("connect_rejected", ("stage", "validate"), ("reason", "relay_required"));
                return;
            }
            var deviceId = DeviceId.Trim();
            if (!ConnectionTarget.ValidDeviceId(deviceId))
            {
                Error = Strings.DeviceIDsMustBeDigits;
                ClientLog.Warn("connect_rejected", ("stage", "validate"), ("reason", "device_id_invalid"));
                return;
            }
            target = ConnectionTarget.ForDeviceId(deviceId);
        }
        else
        {
            var host = Host.Trim();
            if (host.Length == 0)
            {
                Error = Strings.EnterAHostAddress;
                ClientLog.Warn("connect_rejected", ("stage", "validate"), ("reason", "host_missing"));
                return;
            }
            if (!int.TryParse(PortText, out var port) || port is < 1 or > 65535)
            {
                Error = Strings.InvalidPort;
                ClientLog.Warn("connect_rejected", ("stage", "validate"), ("reason", "port_invalid"));
                return;
            }
            target = ConnectionTarget.ForAddress(host, port);
        }
        var server = Main.Preferences.Server;
        var serverMode = target.IsDeviceId ? server.Mode : ServerMode.DirectIp;
        var deploymentId = serverMode == ServerMode.Enterprise ? Main.Preferences.DeploymentId : "";
        if (serverMode == ServerMode.Forward && string.IsNullOrWhiteSpace(Main.Preferences.RelayKey))
        {
            Error = Strings.ForwardAccessKeyRequired;
            ClientLog.Warn("connect_rejected", ("stage", "validate"), ("reason", "access_key_required"));
            return;
        }
        if (serverMode == ServerMode.Enterprise)
        {
            TargetText = Strings.Format(Strings.DeviceLabel, target.DeviceId);
            ManagedAttempt = new(server, deploymentId, target.DeviceId, DisplayName, _pendingConnectMode, ForceRelay);
            if (Main.Preferences.EnterpriseConnectionFailure is var failure && failure != EnterpriseFailure.None)
            {
                ShowManagedFailure(failure);
                return;
            }
        }
        if (serverMode != ServerMode.Enterprise && (Password.Length is < 4 or > 32))
        {
            Error = Strings.PasswordLength;
            ClientLog.Warn("connect_rejected", ("stage", "validate"), ("reason", "password_length"));
            return;
        }

        LoadSessionOptions(Main.Settings.GetSessionOptions(target));
        TargetText = target.IsDeviceId ? Strings.Format(Strings.DeviceLabel, target.DeviceId) : $"{target.Host}:{target.Port}";
        IsBusy = true;
        Status = Strings.Starting;
        try
        {
            await StartConnectionAsync(target, server, serverMode, deploymentId);
        }
        finally
        {
            if (!InSession)
            {
                IsBusy = false;
                _leaseOwner?.Release();
                _leaseOwner = null;
            }
        }
    }

    private void AbortStart(string error = "", EnterpriseFailure failure = EnterpriseFailure.None)
    {
        IsBusy = false;
        Status = Strings.NotConnected;
        if (failure != EnterpriseFailure.None)
        {
            ClientLog.Warn("connect_failed", ("stage", "managed"), ("reason", FailureName(failure)));
            ShowManagedFailure(failure);
        }
        else if (error.Length > 0)
        {
            ClientLog.Warn("connect_failed", ("stage", "managed"), ("reason", "setup_incomplete"));
            Error = error;
        }
    }

    private async Task StartConnectionAsync(ConnectionTarget target, ServerProfile server, ServerMode serverMode, string deploymentId)
    {
        byte[]? accountTicket = null;
        byte[]? managedController = null;
        ManagedSessionGrant? managedGrant = null;
        var grantFailure = EnterpriseFailure.RequestFailed;
        _leaseScope = serverMode == ServerMode.Enterprise ? Main.Preferences.CurrentLeaseScope() : null;
        if (serverMode == ServerMode.Enterprise)
        {
            Status = Strings.RequestingASessionTicket;
            managedController = await Session.PrepareManagedControllerAsync();
            if (!_cancelPending && _leaseScope is { Draining: false } scope && managedController is not null && server == Main.Preferences.Server &&
                deploymentId == Main.Preferences.DeploymentId)
                (managedGrant, grantFailure) = await Main.Preferences.GetManagedGrantAsync(scope, target.DeviceId, managedController, "");
            _leaseOwner = managedGrant;
            accountTicket = managedGrant?.Bytes;
            if (_cancelPending || _leaseScope is { Draining: true })
            {
                ClientLog.Info("connect_cancelled", ("stage", "grant"));
                AbortStart();
                return;
            }
            if (server != Main.Preferences.Server ||
                (serverMode == ServerMode.Enterprise && deploymentId != Main.Preferences.DeploymentId))
            {
                ClientLog.Warn("connect_failed", ("stage", "grant"), ("reason", "profile_mismatch"));
                AbortStart(Strings.ServerProfileMismatch);
                return;
            }
            if (accountTicket is null)
            {
                AbortStart(failure: grantFailure);
                return;
            }
        }

        var appProxy = target.IsDeviceId ? Main.Settings.AppProxy : default;
        var useSystemProxy = appProxy.Enabled && string.IsNullOrWhiteSpace(appProxy.Address);
        Uri? relayProxy;
        try
        {
            relayProxy = appProxy.Enabled ? Main.Preferences.ResolveRelayProxy(appProxy) : null;
        }
        catch (InvalidOperationException ex)
        {
            IsBusy = false;
            Status = "未连接";
            Error = ex.Message;
            ClientLog.Warn("connect_failed", ("stage", "proxy"), ("reason", "invalid_proxy"));
            return;
        }

        var mode = _pendingConnectMode;
        _pendingConnectMode = DeviceConnectMode.Control;
        _pendingFileTransfer = mode == DeviceConnectMode.Files;
        FileOnlyMode = mode == DeviceConnectMode.Files;
        Session.SetFileTransferOnlyMode(FileOnlyMode);
        if (FileOnlyMode)
            Session.ClearClipboardFiles();

        var profile = new ConnectionProfile
        {
            Host = target.Host,
            Port = target.Port,
            Password = serverMode == ServerMode.Enterprise ? "" : Password,
            Relay = target.IsDeviceId ? server.Endpoint : "",
            RelayKey = serverMode == ServerMode.Forward ? Main.Preferences.RelayKey.Trim() : "",
            ServerMode = serverMode,
            DeploymentId = deploymentId,
            DeviceId = target.DeviceId,
            ForceRelay = target.IsDeviceId && ForceRelay,
            RelayTcpOnly = appProxy.Enabled,
            RelayProxy = useSystemProxy ? null : relayProxy,
            ResolveRelayProxy = useSystemProxy
                ? destination => appProxy.RelayProxy(new Uri($"https://{destination}"))
                : null,
            CodecCaps = CodecCaps,
            AccountTicket = accountTicket,
        };
        _activeProfile = profile;
        ResetReconnectState();
        ResetConnectLogging();
        Main.Preferences.SaveSettings();
        ResetOverload();
        ApplyQuality();

        ClientLog.Info("connect_start",
            ("server_mode", ServerModeName(serverMode)),
            ("target_kind", target.IsDeviceId ? "device_id" : "address"),
            ("host", target.IsDeviceId ? "" : target.Host),
            ("port", target.IsDeviceId ? "" : target.Port.ToString(CultureInfo.InvariantCulture)),
            ("device_id", target.IsDeviceId ? target.DeviceId : ""),
            ("force_relay", BoolText(profile.ForceRelay)),
            ("file_only", BoolText(FileOnlyMode)),
            ("proxy", BoolText(profile.RelayProxy is not null || profile.ResolveRelayProxy is not null)));
        var started = await Session.StartAsync(profile);
        IsBusy = false;
        if (_cancelPending)
        {
            await Session.StopAsync();
            _pendingFileTransfer = false;
            Status = Strings.NotConnected;
            ClientLog.Info("connect_cancelled", ("stage", "start"));
            return;
        }
        if (!started)
        {
            _pendingFileTransfer = false;
            WatchMode = false;
            Error = Strings.SessionSocketFailed;
            Status = Strings.NotConnected;
            ClientLog.Warn("connect_failed", ("stage", "start"), ("reason", "native_start_rejected"));
            return;
        }
        ClientLog.Info("connect_started", ("server_mode", ServerModeName(serverMode)));

        _activeSessionTarget = target;
        InSession = true;
        var watch = mode == DeviceConnectMode.Watch;
        if (WatchMode == watch)
            Session.SetVirtualDisplayWatchMode(watch);
        else
            WatchMode = watch;
        _connected = false;
        SessionConnected = false;
        _closing = false;
        _autoAcceptedFingerprint = null;
        _serverTicketInUse = accountTicket is not null;
        _managedController = managedController;
        _managedGrant = managedGrant;
        Status = Strings.Connecting;
        _connectStartedUtc = DateTime.UtcNow;
        _deadline = _connectStartedUtc.AddSeconds(25);
        Main.Preferences.SaveSettings();
        _stateTimer.Start();
        _statsTimer.Start();
        _cursorTimer.Start();
        if (_serverTicketInUse)
            Main.Preferences.StartAccountRefresh();
        // While this computer controls others, keep the server's control
        // policy current so a revocation ends the session.
        Main.Preferences.StartPolicyRefresh();
    }

    [RelayCommand]
    private void AcceptFingerprint()
    {
        Session.RespondHostKey(true);
        PromptVisible = false;
        Status = Strings.VerifyingHostFingerprint;
        _deadline = DateTime.UtcNow.AddSeconds(25);
        _loggedFingerprintPrompt = false;
        ClientLog.Info("fingerprint_decision", ("decision", "accepted"));
    }

    [RelayCommand]
    private void RejectFingerprint()
    {
        Session.RespondHostKey(false);
        PromptVisible = false;
        _loggedFingerprintPrompt = false;
        ClientLog.Info("fingerprint_decision", ("decision", "rejected"));
    }

    public void NotifyNetworkChanged()
    {
        Session.NotifyNetworkChanged();
        ClientLog.Info("network_changed");
        // If a reconnect is waiting, a new interface can make the current
        // rendezvous work immediately; do not wait out the whole window.
        if (InSession && _dropDetectedUtc != DateTime.MinValue && !_restartInFlight)
            _nextRestartUtc = DateTime.UtcNow + TimeSpan.FromSeconds(2);
    }

    public void SetBackground(bool background)
    {
        _appBackground = background;
        if (!InSession)
            return;
        if (background)
            Session.ReleaseAll();
        ApplyQuality();
        if (!Throttled)
            Session.RequestKeyFrame();
    }

    private void PollState()
    {
        if (!InSession || _closing)
            return;

        if (_managedGrant is { } grant && grant.Remaining <= TimeSpan.Zero)
        {
            ShowManagedFailure(EnterpriseFailure.LeaseEnded);
            _ = CloseSessionAsync(true);
            return;
        }

        var prompt = Session.ReadHostKeyPrompt();
        if (prompt is not null)
        {
            if (!_loggedFingerprintPrompt)
            {
                _loggedFingerprintPrompt = true;
                ClientLog.Info("connect_stage", ("stage", "verify_host_key"));
            }
            VirtualDisplayVisible = false;
            ResetMonitors();
            _initialProbe.NoteHostAnswer();
            if (AutoAcceptFingerprint && _activeProfile?.ServerMode != ServerMode.Forward)
            {
                if (_autoAcceptedFingerprint != prompt.Fingerprint)
                {
                    _autoAcceptedFingerprint = prompt.Fingerprint;
                    AcceptFingerprint();
                }
                else
                {
                    _deadline = DateTime.UtcNow.AddSeconds(25);
                }
                return;
            }
            if (PromptTarget != prompt.Target || PromptFingerprint != prompt.Fingerprint)
            {
                PromptTarget = prompt.Target;
                PromptFingerprint = prompt.Fingerprint;
                OnPropertyChanged(nameof(FingerprintVerificationHelp));
                PromptVisible = true;
            }
            _deadline = DateTime.UtcNow.AddSeconds(25);
            return;
        }
        PromptVisible = false;

        if (Session.FailReason == (int)SessionFail.DisconnectedByHost)
        {
            Error = Strings.DisconnectedByHost;
            ClientLog.Warn("connect_failed", ("reason", "disconnected_by_host"),
                ("stage", StageName(Session.ReadConnectStage())));
            _ = CloseSessionAsync(true);
            return;
        }

        if (Session.Connected)
        {
            if (!_connected)
            {
                _connected = true;
                SessionConnected = true;
                Status = Strings.Connected;
                Error = "";
                var firstConnection = !_everConnected;
                _everConnected = true;
                _loggedConnectStage = (int)ConnectStage.Active;
                ClientLog.Info(firstConnection ? "session_connected" : "session_reconnected",
                    ("elapsed_ms", ElapsedMsText()));
                SaveSessionOptions();
                _reconnectAttempts = 0;
                _dropDetectedUtc = DateTime.MinValue;
                _nextRestartUtc = DateTime.MaxValue;
                if (_activeProfile is { } profile)
                {
                    if (firstConnection && profile.ServerMode != ServerMode.Enterprise)
                        Main.DeviceList.CachePassword(profile, profile.Password);
                    Main.DeviceList.RecordRecent(profile);
                }
                if (_pendingFileTransfer)
                {
                    _pendingFileTransfer = false;
                    RequestFileTransferPage();
                }
                if (Environment.GetEnvironmentVariable("REMOTEFLASH_AUTOTEST_INPUT") == "1" &&
                    !_inputSelfTestStarted)
                {
                    _inputSelfTestStarted = true;
                    _ = RunInputSelfTestAsync();
                }
            }
            EffectivePermissions = Session.EffectiveAllow;
            var canSas = Session.CanSendSecureAttention;
            if (CanSendSecureAttention != canSas)
                CanSendSecureAttention = canSas;
            RefreshMediaLimits();
            PollVirtualDisplay();
            PollMonitors();
            return;
        }

        // A live session lost its path. The native session keeps its keys and
        // re-rendezvouses on its own; give it a window before restarting the
        // whole session.
        if (_connected)
        {
            VirtualDisplayVisible = false;
            ResetMonitors();
            _connected = false;
            SessionConnected = false;
            RemotePointer = null;
            _loggedPathKind = int.MinValue;
            _dropDetectedUtc = DateTime.UtcNow;
            var dropReason = Session.FailReason;
            ClientLog.Info("session_disconnected",
                ("reason", dropReason == (int)SessionFail.None ? "path_lost" : FailName(dropReason)),
                ("stage", StageName(Session.ReadConnectStage())));
            ScheduleRestart(DateTime.UtcNow + NativeRecoveryWindow, backoffFirst: false);
            Status = Strings.ConnectionLostReconnecting;
            Error = "";
            return;
        }

        var currentStage = Session.ReadConnectStage();
        if (currentStage is not ((int)ConnectStage.Idle or (int)ConnectStage.Active or (int)ConnectStage.Failed) &&
            currentStage != _loggedConnectStage)
        {
            _loggedConnectStage = currentStage;
            ClientLog.Info("connect_stage", ("stage", StageName(currentStage)), ("elapsed_ms", ElapsedMsText()));
        }

        var reason = Session.FailReason;
        // Do not retry terminal failures: unanswered handshakes can also
        // indicate bad credentials, and retries can spend the host's auth budget.
        if (!IsRetryableFailure(reason))
        {
            ClientLog.Warn("connect_failed", ("reason", FailName(reason)),
                ("stage", StageName(currentStage)), ("reconnecting", BoolText(_everConnected)));
            if (ManagedAttempt is not null && reason == (int)SessionFail.RelayAuth)
                ShowManagedFailure(EnterpriseFailure.LeaseEnded);
            else
                Error = SessionMessages.DescribeFailure(reason);
            _ = CloseSessionAsync(true, _everConnected ? SessionFail.None : (SessionFail)reason);
            return;
        }

        if (!_everConnected && !_restartInFlight && reason == 0 &&
            _initialProbe.Poll((ConnectStage)Session.ReadConnectStage(), DateTime.UtcNow) is { } failedStage)
        {
            ClientLog.Warn("connect_failed", ("reason", "timeout"),
                ("stage", StageName((int)failedStage)), ("elapsed_ms", ElapsedMsText()));
            Error = DescribeSessionTimeout((int)failedStage);
            _ = CloseSessionAsync(true);
            return;
        }

        if (_dropDetectedUtc == DateTime.MinValue)
        {
            var socketFailed = reason == (int)SessionFail.Socket;
            if (socketFailed || DateTime.UtcNow > _deadline)
            {
                _dropDetectedUtc = DateTime.UtcNow;
                if (!ScheduleRestart(DateTime.UtcNow, backoffFirst: true))
                {
                    ClientLog.Warn("connect_failed",
                        ("reason", socketFailed ? FailName(reason) : "timeout"),
                        ("stage", StageName(Session.ReadConnectStage())),
                        ("attempts", _reconnectAttempts.ToString(CultureInfo.InvariantCulture)));
                    Error = socketFailed ? SessionMessages.DescribeFailure(reason)
                        : DescribeSessionTimeout(Session.ReadConnectStage());
                    _ = CloseSessionAsync(true);
                    return;
                }
            }
            else
            {
                ShowConnectProgress();
                return;
            }
        }

        // Reconnecting: wait out the current attempt and its backoff, then
        // restart the session. A restart re-resolves DNS and reloads the
        // account ticket, which the in-place native recovery cannot do.
        if (_restartInFlight || DateTime.UtcNow < _deadline || DateTime.UtcNow < _nextRestartUtc)
        {
            ShowReconnectProgress();
            return;
        }
        _ = RestartSessionAsync();
    }

    // 1/2/4/8 s between full restarts; `nextAttempt` is the index of the
    // restart about to run (0 = first).
    internal static TimeSpan ReconnectDelay(int nextAttempt) =>
        TimeSpan.FromSeconds(Math.Min(8, 1 << Math.Min(nextAttempt, 3)));

    // Password/fingerprint/version/relay-auth failures are terminal: retrying
    // only spends the host's authentication budget or loops on a mismatch.
    internal static bool IsRetryableFailure(int reason) =>
        reason == (int)SessionFail.None || reason == (int)SessionFail.Socket;

    internal static TimeSpan NativeRecoveryWindowDuration => NativeRecoveryWindow;

    // Queue the next restart after `attemptEnds`. The first restart after a
    // live drop does not add a backoff: the native recovery window already is
    // the wait.
    private bool ScheduleRestart(DateTime attemptEnds, bool backoffFirst)
    {
        if (!_everConnected && _reconnectAttempts >= InitialRetryLimit)
            return false;
        _deadline = attemptEnds;
        var delay = !backoffFirst && _reconnectAttempts == 0 ? TimeSpan.Zero : ReconnectDelay(_reconnectAttempts);
        _nextRestartUtc = attemptEnds + delay;
        ClientLog.Info("reconnect_scheduled",
            ("attempt", _reconnectAttempts.ToString(CultureInfo.InvariantCulture)),
            ("delay_ms", ((int)delay.TotalMilliseconds).ToString(CultureInfo.InvariantCulture)));
        return true;
    }

    private async Task RestartSessionAsync()
    {
        if (_restartInFlight || !InSession || _activeProfile is null)
            return;
        if (!_everConnected && _reconnectAttempts >= InitialRetryLimit)
        {
            ClientLog.Warn("connect_failed", ("reason", "timeout"), ("stage", StageName(Session.ReadConnectStage())),
                ("attempts", _reconnectAttempts.ToString(CultureInfo.InvariantCulture)));
            Error = DescribeSessionTimeout(Session.ReadConnectStage());
            await CloseSessionAsync(true);
            return;
        }
        var profile = _activeProfile;
        if (profile.ServerMode == ServerMode.Enterprise)
        {
            ClientLog.Warn("connect_failed", ("reason", "managed_reconnect_ended"),
                ("stage", StageName(Session.ReadConnectStage())));
            Error = DescribeSessionTimeout(Session.ReadConnectStage());
            await CloseSessionAsync(true);
            return;
        }
        _restartInFlight = true;
        try
        {
            // A managed session runs with a server-issued grant; it is closed
            // above instead of being restarted, so a plain session reconnects
            // with the profile it was started with.
            if (!InSession || _closing || Session.Connected)
                return;
            _reconnectAttempts++;
            ResetConnectLogging();
            ResetVirtualDisplay();
            ResetMonitors();
            ClientLog.Info("reconnect_attempt",
                ("attempt", _reconnectAttempts.ToString(CultureInfo.InvariantCulture)),
                ("server_mode", ServerModeName(profile.ServerMode)),
                ("target_kind", profile.DeviceId.Length > 0 ? "device_id" : "address"));
            var started = await Session.StartAsync(profile);
            if (!started)
                ClientLog.Warn("reconnect_failed",
                    ("attempt", _reconnectAttempts.ToString(CultureInfo.InvariantCulture)),
                    ("reason", "native_start_rejected"));
            if (started && !_closing && InSession)
                Session.SetVirtualDisplayWatchMode(WatchMode);
            // A disconnect that raced this restart must win.
            if (!InSession || _closing)
            {
                await Session.StopAsync();
                return;
            }
            _deadline = DateTime.UtcNow + RestartWindow;
            _connectStartedUtc = DateTime.UtcNow;
            _initialProbe = default;
            // After a live drop the immediate background-host recovery has
            // already consumed the native window; the first failed full
            // restart then waits 1 s, followed by 2/4/8 s. Initial connection
            // retries wait 1/2/4 s.
            var backoffIndex = _everConnected ? Math.Max(0, _reconnectAttempts - 1) : _reconnectAttempts;
            _nextRestartUtc = _deadline + ReconnectDelay(backoffIndex);
            Error = started ? "" : Strings.SessionSocketRetry;
        }
        finally
        {
            _restartInFlight = false;
        }
    }

    // Name the leg the attempt is on and how long it has taken, so a slow
    // relay lookup is distinguishable from a host that never answers.
    private void ShowConnectProgress()
    {
        var label = SessionMessages.DescribeStage(Session.ReadConnectStage());
        if (label.Length == 0)
            return;
        var elapsed = (DateTime.UtcNow - _connectStartedUtc).TotalSeconds;
        Status = $"{label}… {elapsed:F1}s";
    }

    private void ShowReconnectProgress()
    {
        var label = SessionMessages.DescribeStage(Session.ReadConnectStage());
        var prefix = _everConnected ? Strings.Reconnecting : Strings.Retrying;
        var elapsed = (DateTime.UtcNow - _dropDetectedUtc).TotalSeconds;
        Status = label.Length > 0 ? $"{prefix}… {label} {elapsed:F0}s" : $"{prefix}… {elapsed:F0}s";
    }

    private void PollCursor()
    {
        if (SessionConnected)
            RemotePointer = Session.RefreshCursor();
    }

    private void RefreshMediaLimits()
    {
        MediaLimits? limits = Session.TryGetMediaInfo(out var codecs, out var chroma, out var fps, out _,
            out var kbps, out var options)
            ? new MediaLimits(CodecCaps != 0 ? codecs & CodecCaps : codecs, chroma, fps, kbps, options)
            : null;
        if (HostLimits == limits) return;
        ResetOverload();
        HostLimits = limits;
        ApplyQuality();
        OnPropertyChanged(nameof(HudState));
    }

    private void PollStats()
    {
        if (!InSession || !Session.Refresh())
            return;
        var s = Session.Stats;
        if (s.VideoWidth > 0 && s.VideoHeight > 0)
        {
            VideoWidth = s.VideoWidth;
            VideoHeight = s.VideoHeight;
        }
        var rtt = s.RttMs < 0 ? "-" : s.RttMs.ToString("F1", CultureInfo.InvariantCulture);
        LatencyText = SessionConnected && s.RttMs >= 0 ? $"{rtt} ms" : "";
        if (Environment.GetEnvironmentVariable("REMOTEFLASH_STATS_STDOUT") == "1")
        {
            Console.WriteLine(
                $"stats decoded={s.DecodedFps} rendered={s.RenderedFps} " +
                $"mbps={s.MegabitsPerSecond.ToString("F1", CultureInfo.InvariantCulture)} " +
                $"rtt={rtt} quality={s.QualityScore} lost={s.PacketsLost} nacks={s.NacksSent}");
        }
        var path = s.PathKind switch
        {
            0 => Strings.RelayUdp,
            1 => Strings.DirectUdp,
            2 => Strings.RelayTcp,
            _ => "-",
        };
        if (SessionConnected && s.PathKind != _loggedPathKind)
        {
            _loggedPathKind = s.PathKind;
            if (s.PathKind is >= 0 and <= 2)
                ClientLog.Info("session_path", ("path", PathName(s.PathKind)));
        }
        var lossPct = s.PathLossPermille / 10.0;
        _hudPathLabel = path == "-" ? "" : path;
        _hudFpsText = s.DecodedFps.ToString(CultureInfo.InvariantCulture);
        _hudBitrateText = string.Create(CultureInfo.InvariantCulture, $"{s.MegabitsPerSecond:F1}M");
        _hudRttText = s.RttMs < 0 ? "-" : string.Create(CultureInfo.InvariantCulture, $"{s.RttMs:F1}ms");
        _hudDecodeText = string.Create(CultureInfo.InvariantCulture, $"{s.DecodeMs:F1}ms");
        _hudLossText = string.Create(CultureInfo.InvariantCulture, $"{lossPct:F1}%");
        _hudRttLevel = s.RttMs < 0 || s.RttMs < 30 ? MetricLevel.Good
            : s.RttMs < 80 ? MetricLevel.Warn : MetricLevel.Bad;
        _hudLossLevel = lossPct < 1.0 ? MetricLevel.Good
            : lossPct < 3.0 ? MetricLevel.Warn : MetricLevel.Bad;

        StatsText = Strings.Format(Strings.SessionStatistics, s.DecodedFps, s.MegabitsPerSecond,
            s.DecodeMs, rtt, path, s.QualityScore, lossPct,
            s.PacketsLost, s.NacksSent, s.BacklogDrops);
        if (SessionConnected && HostLimits is { } limits)
        {
            var codecCaps = limits.CodecCaps;
            var hostMaxFps = limits.Fps;
            var codecs = SessionQuality.DescribeCodecCaps(codecCaps);
            _hudHostSummary = (hostMaxFps > 0 ? $"{codecs} · ≤{hostMaxFps}fps" : codecs) + $" · {limits.RateLabel}";
            StatsText += "\n" + Strings.Format(Strings.HostStatistics, codecs, hostMaxFps) +
                         (limits.MaxVideoKbps > 0
                             ? $" · ≤{limits.RateLabel}"
                             : Strings.HostBitrateAdaptive);
        }
        else
        {
            _hudHostSummary = "";
        }
        var runtime = Session.GetRuntimeDetails();
        RuntimeDetails = runtime;
        if (SessionConnected)
        {
            var mediaSummary = string.Join('|', runtime.HostVersion, runtime.HostCapture, runtime.HostEncoder,
                runtime.LocalDecoder, runtime.LocalCodec);
            if (mediaSummary != _loggedMediaSummary && mediaSummary.Trim('|').Length > 0)
            {
                _loggedMediaSummary = mediaSummary;
                ClientLog.Info("session_media",
                    ("host_version", runtime.HostVersion),
                    ("host_capture", runtime.HostCapture),
                    ("host_encoder", runtime.HostEncoder),
                    ("local_decoder", runtime.LocalDecoder),
                    ("local_codec", runtime.LocalCodec));
            }
        }
        _hudLocalSummary = SessionHudState.FormatLocalSummary(Main.AppVersion, runtime, Strings.HudSoftwareDecode);
        _hudRemoteSummary = SessionHudState.FormatRemoteSummary(runtime, s.PathKind);
        _hudSystemSummary = SessionHudState.FormatSystemSummary(runtime);
        StatsText += "\n" + _hudSystemSummary;
        if (SessionConnected && !Throttled)
            ObserveClientOverload(new ClientDecodeSample(s.DecodedFps, s.DecodeMs));
        OnPropertyChanged(nameof(HudState));

        if (Session.TryGetFileProgress(out var done, out var total, out var queued))
        {
            var name = Session.CurrentFileName();
            if (name is not null)
            {
                var percent = total > 0 ? done * 100.0 / total : 0;
                FileProgressText =
                    Strings.Format(Strings.FileProgress, name, done / 1024.0 / 1024.0, total / 1024.0 / 1024.0) +
                    $"({percent:F0}%)" + (queued > 0 ? Strings.Format(Strings.FileQueueCount, queued) : "");
            }
            else
            {
                FileProgressText = Session.FileFailReason() switch
                {
                    1 => Strings.FileReadFailed,
                    2 => Strings.FileRejected,
                    3 => Strings.FileWriteFailed,
                    4 => Strings.FileTransferTimeout,
                    _ => "",
                };
            }
        }
    }

    internal Task CloseSessionAsync(bool keepError, SessionFail initialFailure = SessionFail.None)
    {
        if (_closeTask is { } closing)
            return closing;
        if (_closing)
            return Task.CompletedTask;
        var logReason = initialFailure != SessionFail.None ? "failure" : keepError && Error.Length > 0 ? "error" : "user";
        ClientLog.Info("session_closed", ("reason", logReason), ("failure", FailName((int)initialFailure)),
            ("ever_connected", BoolText(_everConnected)));
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _closeTask = completion.Task;
        _closing = true;
        _ = CloseSessionCoreAsync(completion, keepError, initialFailure);
        return completion.Task;
    }

    private async Task CloseSessionCoreAsync(TaskCompletionSource completion, bool keepError, SessionFail initialFailure)
    {
        Exception? error = null;
        try
        {
            if (!InSession) _cancelPending = true;
            _leaseOwner?.Release();
            _leaseOwner = null;
            // The disconnect confirmation belongs to the session, so whatever ends
            // it (the sheet button, a timeout or an auth failure) must take the
            // sheet down too; otherwise it stays over the device list.
            Main.DismissDisconnectConfirmation(this);
            StopPolling();
            IsBusy = false;
            PromptVisible = false;
            // The file transfer page browses this session, so it goes with it.
            CloseFileTransfer();
            if (FileTransfer is { } transferPage)
                await transferPage.PrepareSessionCloseAsync();
            await FileTransferWindow.PrepareSessionCloseAsync(this);
            _connected = false;
            SessionConnected = false;
            _serverTicketInUse = false;
            _managedController = null;
            _managedGrant = null;
            RemotePointer = null;
            StatsText = "";
            ResetHudMetrics();
            ResetOverload();
            WatchMode = false;
            ResetConnectMode();
            Session.SetKeyboardCapture(false);
            Session.ReleaseAll();
            // Leaving the session releases the video surface on the UI thread.
            // Stop the decoder first so it can finish presenting while that thread pumps messages.
            await Session.StopAsync();
            FileTransfer?.CompleteAfterNativeStop();
            FileTransferWindow.CompleteAfterNativeStop(this);
            FileTransfer?.Dispose();
            FileTransfer = null;
            InSession = false;
            _activeSessionTarget = null;
            Status = keepError ? Strings.Disconnected : Strings.NotConnected;
            if (!keepError)
                Error = "";
            ResetReconnectState();
            Main.RemoveSession(this, keepError, initialFailure);
        }
        catch (Exception ex)
        {
            error = ex;
        }
        finally
        {
            _closing = false;
            _closeTask = null;
        }
        if (error is not null)
            completion.TrySetException(error);
        else
            completion.TrySetResult();
    }

    private void ResetHudMetrics()
    {
        _hudPathLabel = "";
        _hudFpsText = "0";
        _hudBitrateText = "0.0M";
        _hudRttText = "-";
        _hudDecodeText = "0.0ms";
        _hudLossText = "0.0%";
        _hudRttLevel = MetricLevel.Good;
        _hudLossLevel = MetricLevel.Good;
        _hudHostSummary = "";
        _hudLocalSummary = "";
        _hudRemoteSummary = "";
        _hudSystemSummary = "";
        RuntimeDetails = SessionRuntimeDetails.Empty;
    }

    private void ResetReconnectState()
    {
        _reconnectAttempts = 0;
        _dropDetectedUtc = DateTime.MinValue;
        _nextRestartUtc = DateTime.MaxValue;
        _restartInFlight = false;
        _everConnected = false;
        _initialProbe = default;
    }

    private void ResetConnectLogging()
    {
        _loggedConnectStage = -1;
        _loggedPathKind = int.MinValue;
        _loggedFingerprintPrompt = false;
        _loggedMediaSummary = "";
    }

    private string ElapsedMsText() =>
        _connectStartedUtc == default
            ? "0"
            : Math.Max(0L, (long)(DateTime.UtcNow - _connectStartedUtc).TotalMilliseconds)
                .ToString(CultureInfo.InvariantCulture);

    private static string BoolText(bool value) => value ? "1" : "0";

    private static string ServerModeName(ServerMode mode) => mode switch
    {
        ServerMode.Forward => "forward",
        ServerMode.Enterprise => "enterprise",
        _ => "direct-ip",
    };

    private static string PathName(int pathKind) => pathKind switch
    {
        0 => "relay_udp",
        1 => "direct_udp",
        2 => "relay_tcp",
        _ => "unknown",
    };

    private static string StageName(int stage) => (ConnectStage)stage switch
    {
        ConnectStage.Resolving => "resolving",
        ConnectStage.Rendezvous => "rendezvous",
        ConnectStage.Probing => "probing",
        ConnectStage.Handshaking => "handshaking",
        ConnectStage.Activating => "activating",
        ConnectStage.Active => "active",
        ConnectStage.Failed => "failed",
        ConnectStage.HostUnavailable => "host_unavailable",
        ConnectStage.NoForwarder => "no_forwarder",
        _ => "idle",
    };

    private static string FailName(int reason) => (SessionFail)reason switch
    {
        SessionFail.HostKeyChanged => "host_key_changed",
        SessionFail.VersionMismatch => "version_mismatch",
        SessionFail.BadSignature => "bad_signature",
        SessionFail.Socket => "socket",
        SessionFail.Auth => "auth",
        SessionFail.HostKeyRejected => "host_key_rejected",
        SessionFail.ForwardAccessKeyRejected => "forward_access_key_rejected",
        SessionFail.RelayAuth => "relay_auth",
        SessionFail.DisconnectedByHost => "disconnected_by_host",
        _ => "none",
    };

    private static string FailureName(EnterpriseFailure failure) => failure switch
    {
        EnterpriseFailure.SignInRequired => "sign_in_required",
        EnterpriseFailure.SignInExpired => "sign_in_expired",
        EnterpriseFailure.PermissionDenied => "permission_denied",
        EnterpriseFailure.ResourceLimit => "resource_limit",
        EnterpriseFailure.LeaseEnded => "lease_ended",
        EnterpriseFailure.ServerUnavailable => "server_unavailable",
        EnterpriseFailure.SetupRequired => "setup_required",
        EnterpriseFailure.RequestFailed => "request_failed",
        _ => "none",
    };

    public ClipboardUpdate? TakeRemoteClipboard() => CanReadClipboard ? Session.FetchClipboard() : null;

    public int SendClipboard(ClipboardUpdate update)
    {
        if (!CanWriteClipboard)
            return 0;
        var result = Session.PostClipboard(update.Mode, update.Data);
        if (result == 0 && update.Mode == ClipboardMode.Html && !string.IsNullOrEmpty(update.FallbackText))
            result = Session.PostClipboard(ClipboardMode.Text, Encoding.UTF8.GetBytes(update.FallbackText));
        return result;
    }

    public int SendLocalClipboardFiles() => CanWriteClipboard ? Session.PostLocalClipboardFiles() : 0;

    public bool ApplyRemoteClipboardFiles(ClipboardUpdate update) =>
        CanReadClipboard && OperatingSystem.IsWindows() && update.Mode == ClipboardMode.Files &&
        Session.ApplyClipboardFiles(update.Clock, update.Data) == 1;

    public void ClearClipboardFiles() => Session.ClearClipboardFiles();

    public void ReportClipboardResult(ClipboardUpdate update, bool applied) =>
        Session.ReportClipboardResult(update.Clock, applied);

    public void ReportStatus(string message) => Status = message;

    private async Task RunInputSelfTestAsync()
    {
        Console.WriteLine("rf: input self-test start");
        await Task.Delay(1500);
        if (!InSession)
        {
            Console.WriteLine("rf: input self-test aborted (no session)");
            return;
        }
        for (var i = 0; i < 3; ++i)
        {
            Session.MouseMove(0.5, 0.5);
            Session.MouseButton(0, true, 0.5, 0.5);
            Session.MouseButton(0, false, 0.5, 0.5);
            var usage = PhysicalKeyMap.ToHidUsage(Avalonia.Input.PhysicalKey.A);
            if (usage != 0)
            {
                Session.KeyHid(PhysicalKeyMap.KeyboardPage, usage, true);
                Session.KeyHid(PhysicalKeyMap.KeyboardPage, usage, false);
            }
            Console.WriteLine($"rf: input self-test round {i}, usage {usage}");
            await Task.Delay(700);
        }
    }
}
