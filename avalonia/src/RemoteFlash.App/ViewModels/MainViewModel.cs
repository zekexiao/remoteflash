using RemoteFlash.App.Views;

namespace RemoteFlash.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    public static MainViewModel? Current { get; private set; }

    public DevicesViewModel DeviceList { get; }
    public SharingViewModel Sharing { get; }
    public SettingsViewModel Preferences { get; }
    // The connect form and the quality/HUD defaults new sessions start from.
    // It never connects itself; every connection gets its own tab in Sessions.
    public SessionViewModel RemoteSession { get; }
    public ObservableCollection<SessionViewModel> Sessions { get; } = new();
    public UpdatesViewModel Updates { get; }
    public ProxySettingsViewModel Proxy { get; }
    internal ControlSettings Settings { get; }
    public bool IsAndroid => OperatingSystem.IsAndroid();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHomeTab), nameof(IsDevicesTab), nameof(IsSettingsTab))]
    private int _selectedTabIndex;

    public bool IsHomeTab => SelectedTabIndex == 0;
    public bool IsDevicesTab => SelectedTabIndex == 1;
    public bool IsSettingsTab => SelectedTabIndex == 2;
    public bool HasRecentDevices => DeviceList.RecentEntries.Count > 0;

    // A saved device connection reuses RemoteSession. Keep an unfinished home
    // address independent from that form and its credentials.
    [ObservableProperty] private string _quickAddress = "";
    [ObservableProperty] private string _quickId = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(QuickByAddress))]
    private bool _quickById;
    public bool QuickByAddress
    {
        get => !QuickById;
        set { if (value) QuickById = false; }
    }

    partial void OnQuickByIdChanged(bool value)
    {
        if (RemoteSession is not null && Preferences is not null)
            RemoteSession.ConnectByDeviceId = value && Preferences.RelayEnabled;
    }

    private DeviceConnectMode DefaultConnectMode => Settings.DefaultWatch
        ? DeviceConnectMode.Watch : DeviceConnectMode.Control;

    [ObservableProperty] private bool _showEnterpriseRetry;
    [ObservableProperty] private bool _showEnterpriseSettings;
    private SessionViewModel.EnterpriseAttempt? _enterpriseRetry;

    // The selected window tab: null is the control center, otherwise one of
    // Sessions. Every session keeps running whichever tab is selected.
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsControlCenterActive))]
    private SessionViewModel? _activeSession;

    public bool IsControlCenterActive => ActiveSession is null;
    public bool HasSessions => Sessions.Count > 0;

    // The session whose window currently owns clipboard sync: the focused
    // detached window wins over the selected tab; null falls back to the
    // selected tab (and to the old behavior where no window focus is tracked,
    // e.g. Android).
    internal SessionViewModel? ClipboardOwner { get; set; }

    // The selected session hid its chrome (full screen or on request).
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowTabStrip), nameof(ShowTopBar))]
    private bool _tabStripHidden;

    // The strip always carries the control center tab on desktop, even before
    // the first session exists; Android keeps it session-only since its
    // control center lives in the bottom nav.
    public bool ShowTabStrip => (HasSessions || !IsAndroid) && !(TabStripHidden && ActiveSession is not null);
    public bool ShowTopBar => !IsAndroid || ShowTabStrip;

    private SessionViewModel? _sheetSession;
    private string _pendingDisplayName = "";
    private DeviceEntry? _pendingDeviceEntry;

    // The desktop file transfer windows, one per session that opened one.
    private readonly List<FileTransferWindow> _fileTransferWindows = [];

    // The main window's close confirmation is separate from the shared sheet:
    // a pending disconnect prompt keeps its own state underneath it. SessionView
    // observes this so the native video host and remote input are suppressed
    // while the confirmation covers the main window.
    [ObservableProperty] private bool _exitConfirmationVisible;

    // Sheets are in-app overlays so they also work on Android.
    [ObservableProperty] private bool _sheetVisible;
    [ObservableProperty] private bool _sheetIsConnect;
    [ObservableProperty] private bool _sheetIsQuick;
    [ObservableProperty] private bool _sheetIsConfirm;
    [ObservableProperty] private bool _sheetIsDanger;
    [ObservableProperty] private string _sheetTitle = "";
    [ObservableProperty] private string _sheetMessage = "";
    [ObservableProperty] private string _sheetTarget = "";
    [ObservableProperty] private string _sheetError = "";
    [ObservableProperty] private string _sheetPrimaryText = Strings.Confirm;
    private Func<Task>? _sheetPrimary;

    public string AppVersion { get; } =
        typeof(MainViewModel).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    internal MainViewModel(ControlSettings settings)
    {
        RemoteSession = new SessionViewModel(this);
        Sharing = new SharingViewModel(this);
        DeviceList = new DevicesViewModel(this);
        Preferences = new SettingsViewModel(this);
        RemoteSession.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(SessionViewModel.ConnectByDeviceId))
                OnPropertyChanged(nameof(SheetNeedsPassword));
        };
        Preferences.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(SettingsViewModel.RelayEnabled))
                QuickById = Preferences.RelayEnabled;
            if (change.PropertyName is not (nameof(SettingsViewModel.CanControlOthers) or
                nameof(SettingsViewModel.ControlPolicyText)))
                return;
            OnPropertyChanged(nameof(CanControlOthers));
            DeviceList.NotifyControlPolicyChanged();
        };
        Current = this;
        Settings = settings;
        Updates = new UpdatesViewModel(Settings, AppVersion);
        Proxy = new ProxySettingsViewModel(Settings, Updates.RefreshProxyRoute, Preferences.RefreshProxyRoute);
        DeviceList.LoadSettings();
        Preferences.LoadSettingsIntoFields();
        if (Settings.PreventSleep)
            Preferences.ApplySleepInhibition(true);
        QuickId = Settings.ConnectDeviceId;
        QuickAddress = Settings.ConnectHost.Length == 0 ? "" : Settings.ConnectHost.Contains(':') && !Settings.ConnectHost.StartsWith('[')
            ? $"[{Settings.ConnectHost}]:{Settings.ConnectPort}" : $"{Settings.ConnectHost}:{Settings.ConnectPort}";
        QuickById = Preferences.RelayEnabled && Settings.ConnectByDeviceId;
        Sharing.LocalAddresses = SharingViewModel.GetLocalAddresses();
        DeviceList.ObserveCollections();
        DeviceList.RecentEntries.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasRecentDevices));
        Preferences.RefreshServerState();
        Sharing.StartMonitoring();
        Sessions.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasSessions));
            OnPropertyChanged(nameof(ShowTabStrip));
            OnPropertyChanged(nameof(ShowTopBar));
        };
    }

    public int CodecCaps
    {
        get => RemoteSession.CodecCaps;
        set => RemoteSession.CodecCaps = value;
    }

    public void SetBackground(bool background)
    {
        RemoteSession.SetBackground(background);
        foreach (var session in Sessions.ToList())
            session.SetBackground(background);
    }

    // Network callbacks arrive on a background thread; Sessions is UI-owned.
    public void NotifyNetworkChanged() => Dispatcher.UIThread.Post(() =>
    {
        foreach (var session in Sessions.ToList())
            session.NotifyNetworkChanged();
    });

    partial void OnActiveSessionChanged(SessionViewModel? oldValue, SessionViewModel? newValue)
    {
        // Deactivate first so the old tab drops the keyboard and its overlays
        // before the new one takes them.
        if (oldValue is not null)
            oldValue.IsActiveTab = false;
        if (newValue is not null)
            newValue.IsActiveTab = true;
        else
            TabStripHidden = false;
        OnPropertyChanged(nameof(ShowTabStrip));
        OnPropertyChanged(nameof(ShowTopBar));
    }

    [RelayCommand]
    public void ShowControlCenter() => ActiveSession = null;

    internal void ActivateSession(SessionViewModel session)
    {
        if (!Sessions.Contains(session))
            return;
        // Clicking a detached session's tab brings its window back.
        if (session.IsDetached)
        {
            DockSession(session);
            return;
        }
        ActiveSession = session;
    }

    // Moves the session's view into its own window. HostedView reads as null
    // while detached, so the main window releases the view and the detached
    // window re-hosts the same instance; the native video surface is rebuilt
    // in the new top level rather than duplicated.
    internal void DetachSession(SessionViewModel session)
    {
        if (IsAndroid || session.IsDetached || !Sessions.Contains(session))
            return;
        if (session.HostedView is not { } view)
            return;
        var window = new DetachedSessionWindow();
        // DetachedWindow releases HostedView first so the main window's
        // ContentControl lets go of the view before the detached window claims
        // the same instance.
        session.DetachedWindow = window;
        window.Attach(session, view);
        window.Show();
        if (ReferenceEquals(ActiveSession, session))
            ActiveSession = null;
    }

    // The desktop file transfer surface: the file transfer mode of the device
    // list and the session page both open this window for the session. The
    // phone has no separate window, so the page is hosted in the session
    // page instead.
    internal void OpenFileTransfer(SessionViewModel session)
    {
        if (!Sessions.Contains(session))
            return;
        if (IsAndroid)
        {
            session.OpenFileTransfer();
            return;
        }
        foreach (var window in _fileTransferWindows.Where(w => ReferenceEquals(w.Session, session)).ToList())
        {
            if (window.IsVisible)
            {
                window.Activate();
                return;
            }
            _fileTransferWindows.Remove(window);
            window.ForceClose();
        }
        var created = new FileTransferWindow();
        created.Attach(session);
        _fileTransferWindows.Add(created);
        created.Closed += (_, _) => _fileTransferWindows.Remove(created);
        created.Show();
    }

    internal void DockSession(SessionViewModel session)
    {
        if (session.DetachedWindow is not { } window)
        {
            ActivateSession(session);
            return;
        }
        // Release the view before HostedView comes back so it is never claimed
        // by two parents at once; the main window's ContentControl picks it up.
        window.ReleaseView();
        session.DetachedWindow = null;
        window.Close();
        ActivateSession(session);
    }

    // A second connect to a target that already has a tab selects that tab.
    internal SessionViewModel? FindSession(SessionViewModel form)
    {
        var scope = DeviceList.CurrentDeviceScope;
        return Sessions.FirstOrDefault(session => session is { InSession: true, ActiveProfile: { } profile } &&
            (form.ConnectByDeviceId
                ? DevicesViewModel.MatchesScopedDevice(profile.DeviceId, DevicesViewModel.DeviceScope(profile),
                    form.DeviceId.Trim(), scope)
                : profile.DeviceId.Length == 0 && string.Equals(DevicesViewModel.TargetKey(profile),
                    $"{form.Host.Trim()}:{form.PortText.Trim()}", StringComparison.OrdinalIgnoreCase)));
    }

    internal async Task ConnectNewSessionAsync(string displayName = "",
        (DeviceEntry Entry, DeviceConnectMode Mode)? rememberedDevice = null,
        Func<SessionViewModel, Task>? connect = null)
    {
        if (BlockRemoteOthers())
            return;
        var form = RemoteSession;
        if (FindSession(form) is { } existing)
        {
            var mode = form.PendingConnectMode;
            form.ResetConnectMode();
            ActiveSession = existing;
            if (mode == DeviceConnectMode.Files)
            {
                // The desktop opens the file transfer window of the session
                // that is already there; the phone hosts the page in the
                // session page.
                if (IsAndroid)
                    existing.RequestSendFile();
                else
                    OpenFileTransfer(existing);
            }
            return;
        }
        var session = new SessionViewModel(this) { RememberedDevice = rememberedDevice };
        session.CopyConnectForm(form);
        session.DisplayName = displayName;
        form.ResetConnectMode();
        form.Error = "";
        ClearEnterpriseRecovery();
        Sessions.Add(session);
        ActiveSession = session;
        try
        {
            await (connect ?? (static target => target.ConnectAsync()))(session);
        }
        catch (Exception error)
        {
            ClientLog.Error("connect_failed", ("stage", "start"), ("error_class", error.GetType().Name));
            Trace.TraceError($"remoteflash: connection start failed: {error}");
            if (session.Error.Length == 0)
                session.Error = DescribeException(error);
        }
        finally
        {
            if (!session.InSession)
                RemoveSession(session, keepError: true);
        }
    }

    private static string DescribeException(Exception error) =>
        string.IsNullOrWhiteSpace(error.Message) ? error.GetType().Name : error.Message;

    internal void ReportCloseError(Exception error) =>
        RemoteSession.Error = DescribeException(error);

    // Called once a session has stopped: drop its tab and release its native
    // handle. A failure moves to the control center so the reason stays visible.
    internal void RemoveSession(SessionViewModel session, bool keepError, SessionFail initialFailure = SessionFail.None)
    {
        var index = Sessions.IndexOf(session);
        if (index < 0)
            return;
        var failed = keepError && session.Error.Length > 0;
        if (failed)
        {
            RemoteSession.ShowEndedSession(session);
            _enterpriseRetry = session.ManagedAttempt;
            ShowEnterpriseRetry = _enterpriseRetry is not null;
            ShowEnterpriseSettings = session.ManagedFailure is EnterpriseFailure.SignInRequired
                or EnterpriseFailure.SignInExpired or EnterpriseFailure.SetupRequired or EnterpriseFailure.ServerUnavailable;
        }
        var wasActive = ReferenceEquals(ActiveSession, session);
        if (wasActive)
            ActiveSession = failed || Sessions.Count == 1 ? null : Sessions[index > 0 ? index - 1 : 1];
        DismissDisconnectConfirmation(session);
        Sessions.RemoveAt(index);
        if (session.DetachedWindow is { } detachedWindow)
        {
            detachedWindow.ReleaseView();
            session.DetachedWindow = null;
            detachedWindow.ForceClose();
        }
        // The file transfer window browses this session, so it goes with it.
        CloseFileTransferWindows(session);
        if (ReferenceEquals(ClipboardOwner, session))
            ClipboardOwner = null;
        session.StopPolling();
        if (!Sessions.Any(other => other.UsesServerTicket))
            Preferences.StopAccountRefresh();
        // The view detaches with the tab and destroys the video host on this
        // pass; free the native session after that.
        Dispatcher.UIThread.Post(session.DisposeSession, DispatcherPriority.Background);
        if (failed && initialFailure == SessionFail.Auth && wasActive && ActiveSession is null && !SheetVisible &&
            session.RememberedDevice is { } device && DeviceList.IsCurrent(device.Entry))
        {
            ConnectDevice(device.Entry, device.Mode, showOptions: true);
            SheetError = Strings.PasswordMayHaveChanged;
        }
        session.NotifyRemoved();
    }

    // The main window's confirmed close: disconnect running sessions, but let
    // a still-connecting session finish its existing cancellation path so a
    // late enterprise grant is still released before the tab is removed.
    internal async Task<bool> CloseAllSessionsForMinimizeAsync()
    {
        var sessions = Sessions.ToList();
        await Task.WhenAll(sessions.Select(DisconnectForMinimizeAsync));
        return sessions.All(session => !Sessions.Contains(session));
    }

    private async Task DisconnectForMinimizeAsync(SessionViewModel session)
    {
        try
        {
            await session.CloseForMinimizeAsync();
        }
        catch (Exception error)
        {
            ClientLog.Error("session_close_failed", ("error_class", error.GetType().Name));
            Trace.TraceError($"remoteflash: failed to disconnect session {session.TabTitle}: {error}");
            session.Error = DescribeException(error);
            if (Sessions.Contains(session))
                RemoteSession.ShowEndedSession(session);
        }
    }

    private void CloseFileTransferWindows(SessionViewModel? session = null)
    {
        foreach (var window in _fileTransferWindows
                     .Where(w => session is null || ReferenceEquals(w.Session, session)).ToList())
        {
            _fileTransferWindows.Remove(window);
            window.ForceClose();
        }
    }

    private void ClearEnterpriseRecovery()
    {
        _enterpriseRetry = null;
        ShowEnterpriseRetry = false;
        ShowEnterpriseSettings = false;
    }

    [RelayCommand]
    private void OpenEnterpriseSettings()
    {
        ActiveSession = null;
        Preferences.OpenNetwork();
        SelectedTabIndex = 2;
        DeviceList.CloseDeviceDetail();
    }

    [RelayCommand]
    private async Task RetryEnterpriseConnectionAsync()
    {
        if (_enterpriseRetry is not { } attempt)
            return;
        if (attempt.Server == Preferences.Server && Preferences.DeploymentId.Length == 0)
            await Preferences.RefreshCapabilitiesAsync();
        if (!ReferenceEquals(_enterpriseRetry, attempt))
            return;
        if (attempt.Server != Preferences.Server ||
            (attempt.Deployment.Length > 0 && Preferences.DeploymentId.Length > 0 &&
             attempt.Deployment != Preferences.DeploymentId))
        {
            ClearEnterpriseRecovery();
            RemoteSession.Error = Strings.ServerProfileMismatch;
            return;
        }
        RemoteSession.ConnectByDeviceId = true;
        RemoteSession.DeviceId = attempt.DeviceId;
        RemoteSession.ForceRelay = attempt.ForceRelay;
        RemoteSession.SetConnectMode(attempt.Mode);
        await ConnectNewSessionAsync(attempt.DisplayName);
    }

    /// <summary>
    /// Handles text from the OS URI protocol, a scanned QR code, or a pasted
    /// link. Never connects or joins by itself: a share link fills the connect
    /// sheet, an enterprise registration link fills the join field, and the
    /// user still performs the explicit action.
    /// </summary>
    public bool ApplyIncomingLink(string text)
    {
        text = (text ?? "").Trim();
        switch (IncomingLink.Classify(text))
        {
            case IncomingLinkKind.EnterpriseJoin:
                ActiveSession = null;
                Preferences.ConnectionMode = ServerMode.Enterprise;
                Preferences.OpenNetwork();
                Preferences.JoinLinkInput = text;
                Preferences.JoinStatus = Strings.RegistrationLinkReady;
                SheetVisible = false;
                _sheetPrimary = null;
                SelectedTabIndex = 2;
                DeviceList.Notice = Preferences.JoinStatus;
                return true;
            case IncomingLinkKind.Share:
                return ApplyShareLink(text);
            case IncomingLinkKind.ForwardRelay:
                if (!Preferences.ApplyRelayLink(text))
                    return false;
                ActiveSession = null;
                Preferences.OpenNetwork();
                SelectedTabIndex = 2;
                return true;
            default:
                return false;
        }
    }

    public bool ApplyShareLink(string link)
    {
        if (BlockRemoteOthers())
            return false;
        var current = Preferences.Server;
        var parsed = ShareLink.Parse(link, current);
        if (parsed is null)
            return false;
        ApplyParsedShareLink(parsed);
        return true;
    }

    private void ApplyParsedShareLink(ShareLink parsed)
    {
        if (parsed.Relay.Length > 0 && parsed.Mode != ServerMode.Enterprise)
        {
            Preferences.ConnectionMode = parsed.Mode;
            Preferences.RelayAddress = parsed.Relay;
        }

        QuickId = parsed.DeviceId;
        QuickAddress = parsed.Host.Length == 0 ? "" : parsed.Host.Contains(':') && !parsed.Host.StartsWith('[')
            ? $"[{parsed.Host}]:{parsed.Port}" : $"{parsed.Host}:{parsed.Port}";
        QuickById = parsed.Relay.Length > 0;
        ActiveSession = null;
        SelectedTabIndex = 0;
        OpenQuickConnect();
        SheetMessage = Strings.ShareLinkPrefilledHelp;
        DeviceList.Notice = Strings.ShareLinkPrefilled;
    }

    private enum SheetKind { Connect, Quick, Confirm }

    public bool SheetNeedsPassword => !Preferences.IsEnterprise || !RemoteSession.ConnectByDeviceId;

    /// <summary>
    /// Whether this computer may remote other computers. Enterprise servers
    /// decide it per device, and signing in is required on top of that.
    /// </summary>
    public bool CanControlOthers => Preferences.CanControlOthers;

    private bool BlockRemoteOthers()
    {
        if (CanControlOthers)
            return false;
        var notice = Preferences.ControlPolicyText;
        DeviceList.Notice = notice;
        RemoteSession.Error = notice;
        return true;
    }

    private void ShowSheet(SheetKind kind, Func<Task> primary)
    {
        _sheetPrimary = primary;
        _sheetSession = null;
        SheetIsConnect = kind == SheetKind.Connect;
        SheetIsQuick = kind == SheetKind.Quick;
        SheetIsConfirm = kind == SheetKind.Confirm;
        SheetError = "";
        OnPropertyChanged(nameof(SheetNeedsPassword));
        SheetVisible = true;
    }

    public void StartDeviceMode(DeviceConnectMode mode)
    {
        if (DeviceList.SelectedDevice is not { } entry)
            return;
        ConnectDevice(entry, mode);
    }

    [RelayCommand]
    private void ConnectDevice(DeviceEntry? entry) => ConnectDevice(entry, DefaultConnectMode);

    [RelayCommand]
    private void OpenConnectOptions(DeviceEntry? entry) => ConnectDevice(entry, DefaultConnectMode, showOptions: true);

    private void ConnectDevice(DeviceEntry? entry, DeviceConnectMode mode, bool showOptions = false)
    {
        if (entry is null || !DeviceList.IsCurrent(entry))
            return;
        if (BlockRemoteOthers())
            return;
        _pendingDeviceEntry = entry;
        RemoteSession.SetConnectMode(mode);
        DeviceList.SelectedDevice = entry;
        SheetIsDanger = false;
        SheetTitle = entry.Title;
        SheetMessage = mode switch
        {
            DeviceConnectMode.Watch =>
                Strings.ViewOnlyPasswordHelp,
            DeviceConnectMode.Files =>
                Strings.FileTransferPasswordHelp,
            _ => Strings.RemoteAccessPasswordHelp,
        };
        SheetTarget = entry.Subtitle;
        SheetPrimaryText = Strings.Connect;
        _pendingDisplayName = entry.Title;
        RemoteSession.Host = entry.Host;
        RemoteSession.PortText = entry.PortText;
        RemoteSession.DeviceId = entry.DeviceId;
        RemoteSession.ConnectByDeviceId = entry.IsDeviceId;
        RemoteSession.Password = Preferences.RememberPasswords
            ? DeviceList.CachedPassword(entry.Key) ?? "" : "";
        RemoteSession.ForceRelay = Preferences.RelayEnabled && Settings.ConnectForceRelay;
        if (!showOptions && CanSkipPasswordSheet(SheetNeedsPassword, RemoteSession.Password) && ValidateConnectForm())
        {
            StartPreparedConnection(SheetNeedsPassword ? (entry, mode) : null);
            return;
        }
        ShowSheet(SheetKind.Connect, ConnectFromSheetAsync);
    }

    internal static bool CanSkipPasswordSheet(bool needsPassword, string password) =>
        !needsPassword || password.Length is >= 4 and <= 32;

    [RelayCommand]
    private void OpenQuickConnect()
    {
        if (BlockRemoteOthers())
            return;
        RemoteSession.SetConnectMode(DefaultConnectMode);
        SheetIsDanger = false;
        SheetTitle = Strings.QuickConnect;
        SheetMessage = Settings.DefaultWatch ? Strings.ViewOnlyPasswordHelp : "";
        SheetTarget = "";
        SheetPrimaryText = Strings.Connect;
        _pendingDisplayName = "";
        _pendingDeviceEntry = null;
        RemoteSession.Password = "";
        RemoteSession.ConnectByDeviceId = Preferences.RelayEnabled && QuickById;
        RemoteSession.ForceRelay = Preferences.RelayEnabled && Settings.ConnectForceRelay;
        ShowSheet(SheetKind.Quick, ConnectFromSheetAsync);
    }

    public void ConfirmDisconnect(SessionViewModel session)
    {
        if (!Sessions.Contains(session))
            return;
        if (!session.InSession)
        {
            // Still before rf_start: nothing to confirm.
            session.CancelPendingConnect();
            return;
        }
        if (session.IsDetached)
        {
            // The shared sheet lives in the main window, which may be hidden
            // in the tray; the detached window shows its own confirmation.
            session.DetachedWindow?.RequestDisconnect();
            return;
        }
        SheetIsDanger = true;
        SheetTitle = Sessions.Count > 1
            ? Strings.Format(Strings.ConfirmDisconnectFrom, session.TabTitle)
            : Strings.ConfirmDisconnect;
        SheetMessage = Strings.DisconnectHelp;
        SheetPrimaryText = Strings.Disconnect;
        ShowSheet(SheetKind.Confirm, () => session.CloseSessionAsync(false));
        _sheetSession = session;
    }

    [RelayCommand]
    private void CloseSessionTab(SessionViewModel? session)
    {
        if (session is not null)
            ConfirmDisconnect(session);
    }

    [RelayCommand]
    private void SelectSessionTab(SessionViewModel? session)
    {
        if (session is not null)
            ActivateSession(session);
    }

    [RelayCommand]
    private async Task SheetPrimaryAsync()
    {
        if (_sheetPrimary is not { } primary)
            return;
        _sheetPrimary = null;
        try
        {
            await primary();
        }
        finally
        {
            // 校验失败时浮层留在原地，恢复处理器，修正输入后才能再次提交。
            if (SheetVisible && _sheetPrimary is null)
                _sheetPrimary = primary;
        }
    }

    [RelayCommand]
    private void SheetCancel()
    {
        _sheetPrimary = null;
        _sheetSession = null;
        RemoteSession.ResetConnectMode();
        SheetVisible = false;
    }

    internal void DismissDisconnectConfirmation(SessionViewModel session)
    {
        if (!SheetIsConfirm || !ReferenceEquals(_sheetSession, session))
            return;
        _sheetPrimary = null;
        _sheetSession = null;
        SheetVisible = false;
    }

    private Task ConnectFromSheetAsync()
    {
        if (SheetIsQuick)
        {
            if (RemoteSession.ConnectByDeviceId)
            {
                var id = QuickId.Replace(" ", "").Trim();
                if (!Preferences.RelayEnabled || !ConnectionTarget.ValidDeviceId(id))
                {
                    SheetError = Preferences.RelayEnabled ? Strings.DeviceIDsMustBeDigits : Strings.RelayRequiredForDeviceId;
                    return Task.CompletedTask;
                }
                RemoteSession.DeviceId = id;
                RemoteSession.Host = "";
                RemoteSession.PortText = "47800";
            }
            else
            {
                if (!DevicesViewModel.TryParseLanTarget(QuickAddress.Trim().Replace('：', ':'), out var host, out var port))
                {
                    SheetError = Strings.LocalHostAddressHint;
                    return Task.CompletedTask;
                }
                RemoteSession.Host = host;
                RemoteSession.PortText = (port == 0 ? 47800 : port).ToString(CultureInfo.InvariantCulture);
                RemoteSession.DeviceId = "";
            }
            QuickById = RemoteSession.ConnectByDeviceId;
        }
        if (ValidateConnectForm())
            StartPreparedConnection();
        return Task.CompletedTask;
    }

    private bool ValidateConnectForm()
    {
        if (_pendingDeviceEntry is { } entry && !DeviceList.IsCurrent(entry))
        {
            SheetError = Strings.ServerProfileMismatch;
            return false;
        }
        if (RemoteSession.Host.Trim().Length == 0 && (!Preferences.RelayEnabled || RemoteSession.DeviceId.Trim().Length == 0))
        {
            SheetError = Preferences.RelayEnabled ? Strings.EnterADeviceIDOrHostAddress : Strings.EnterAHostAddress;
            return false;
        }
        if (!int.TryParse(RemoteSession.PortText, out var port) || port is < 1 or > 65535)
        {
            SheetError = Strings.InvalidPort;
            return false;
        }
        if (!CanSkipPasswordSheet(SheetNeedsPassword, RemoteSession.Password))
        {
            SheetError = Strings.AccessPasswordLength;
            return false;
        }
        return true;
    }

    private void StartPreparedConnection((DeviceEntry Entry, DeviceConnectMode Mode)? rememberedDevice = null)
    {
        SheetVisible = false;
        DeviceList.Notice = "";
        RemoteSession.Error = "";
        // Do not hold the sheet command for the whole connect: another tab's
        // disconnect confirmation must stay usable meanwhile.
        _ = ConnectNewSessionAsync(_pendingDisplayName, rememberedDevice);
    }

    // Automation/CI hook: the desktop head can prefill and connect without
    // driving the UI. Unset variables keep the interactive defaults.
    public bool ApplyEnvironment()
    {
        // Appearance override for screenshots and smoke tests; not persisted.
        var appearance = Environment.GetEnvironmentVariable("REMOTEFLASH_APPEARANCE");
        if (!string.IsNullOrEmpty(appearance))
            SettingsViewModel.ApplyAppearance(appearance.ToLowerInvariant() switch
            {
                "light" => 1,
                "dark" => 2,
                _ => 0,
            });
        var permanent = Environment.GetEnvironmentVariable("REMOTEFLASH_PERMANENT_PASSWORD");
        if (!string.IsNullOrEmpty(permanent))
            Sharing.PermanentPassword = permanent;
        var host = Environment.GetEnvironmentVariable("REMOTEFLASH_HOST");
        var port = Environment.GetEnvironmentVariable("REMOTEFLASH_PORT");
        var password = Environment.GetEnvironmentVariable("REMOTEFLASH_PASSWORD");
        var id = Environment.GetEnvironmentVariable("REMOTEFLASH_DEVICE_ID");
        var relay = Environment.GetEnvironmentVariable("REMOTEFLASH_RELAY");
        var relayKey = Environment.GetEnvironmentVariable("REMOTEFLASH_RELAY_KEY");
        var accountEmail = Environment.GetEnvironmentVariable("REMOTEFLASH_ACCOUNT_EMAIL");
        if (string.IsNullOrEmpty(host) && string.IsNullOrEmpty(id))
            return false;
        if (!string.IsNullOrEmpty(host))
            RemoteSession.Host = host;
        if (!string.IsNullOrEmpty(port) && int.TryParse(port, out _))
            RemoteSession.PortText = port;
        if (!string.IsNullOrEmpty(password))
            RemoteSession.Password = password;
        if (!string.IsNullOrEmpty(id))
        {
            RemoteSession.DeviceId = id;
            RemoteSession.ConnectByDeviceId = true;
        }
        if (!string.IsNullOrEmpty(relay))
            Preferences.RelayAddress = ControlSettings.NormalizeRelayAddress(relay);
        if (!string.IsNullOrEmpty(relayKey))
            Preferences.RelayKey = relayKey;
        if (!string.IsNullOrEmpty(accountEmail))
            Preferences.AccountEmail = accountEmail;
        RemoteSession.AutoAcceptFingerprint = Environment.GetEnvironmentVariable("REMOTEFLASH_ACCEPT_FINGERPRINT") == "1";
        return !string.IsNullOrEmpty(password);
    }

    public void Dispose()
    {
        if (Settings.PreventSleep || Preferences.SleepRequestFailed)
            Preferences.ApplySleepInhibition(false);
        Updates.Dispose();
        Preferences.StopAccountRefresh();
        Preferences.StopPolicyRefresh();
        Sharing.Dispose();
        CloseFileTransferWindows();
        foreach (var session in Sessions.ToList())
        {
            session.StopPolling();
            // DisposeSession joins native writers and reconciles completed
            // downloads without synchronously waiting for UI continuations.
            session.DisposeSession();
        }
        RemoteSession.DisposeSession();
        Preferences.SaveSettings();
        if (ReferenceEquals(Current, this))
            Current = null;
    }
}
