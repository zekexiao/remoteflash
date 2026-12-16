using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Styling;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteFlash.App.Services;
using RemoteFlash.Native;

namespace RemoteFlash.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    internal SettingsViewModel(MainViewModel main)
    {
        Main = main;
        _account = new AccountApi(() => Main.Settings.AppProxy);
        _accountTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _accountTimer.Tick += async (_, _) =>
        {
            await RefreshManagedLeasesAsync();
            // Account devices and group shares follow the server without a
            // manual refresh; a failed poll keeps the last list and status.
            if (!AccountBusy && AccountSignedIn && ShowAccountDevices)
                await RefreshAccountDevicesAsync();
        };
        // Refresh account and device policy even between sessions.
        _policyTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _policyTimer.Tick += async (_, _) => await RefreshDevicePolicyTickAsync();
    }

    public MainViewModel Main { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GeneralSelected), nameof(RemoteSelected), nameof(SharingSelected),
        nameof(NetworkSelected), nameof(AboutSelected))]
    private int _selectedSection;

    public bool GeneralSelected => SelectedSection == 0;
    public bool RemoteSelected => SelectedSection == 1;
    public bool SharingSelected => SelectedSection == 2;
    public bool NetworkSelected => SelectedSection == 3;
    public bool AboutSelected => SelectedSection == 4;

    [RelayCommand]
    private void SelectSection(string? index)
    {
        if (int.TryParse(index, out var section) && section is >= 0 and <= 4)
            SelectedSection = section;
    }

    public void OpenNetwork() => SelectedSection = 3;

    public bool PreventSleep
    {
        get => Main.Settings.PreventSleep;
        set
        {
            if (!SetProperty(Main.Settings.PreventSleep, value, v => Main.Settings.PreventSleep = v))
                return;
            ApplySleepInhibition(value);
            SleepSaveFailed = !Main.Settings.TrySave();
        }
    }

    public string PreventSleepHelp => PlatformFeatures.IsAndroid ? Strings.PreventSleepAndroid : Strings.PreventSleepDesktop;

    public bool ShowLinuxSleepHint => OperatingSystem.IsLinux() && !PlatformFeatures.IsAndroid;
    [ObservableProperty] private bool _sleepSaveFailed;
    [ObservableProperty] private bool _sleepRequestFailed;

    public void ApplySleepInhibition(bool enabled)
    {
        SleepRequestFailed = false;
        try
        {
            if (PlatformFeatures.SetSleepInhibition is { } apply)
                apply(enabled, () => SleepRequestFailed = true);
            else
                SleepRequestFailed = enabled && !PlatformFeatures.IsAndroid; // Android applies on resume.
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            SleepRequestFailed = true;
        }
    }

    public bool DefaultWatch
    {
        get => Main.Settings.DefaultWatch;
        set => SetSessionDefault(Main.Settings.DefaultWatch, value, v => Main.Settings.DefaultWatch = v);
    }

    public int DefaultQuality
    {
        get => Math.Clamp(Main.Settings.DefaultQuality, 0, SessionQuality.CustomIndex);
        set
        {
            if (value is >= 0 and <= SessionQuality.CustomIndex &&
                SetSessionDefault(Main.Settings.DefaultQuality, value,
                                  v => Main.Settings.DefaultQuality = v))
                OnPropertyChanged(nameof(IsDefaultCustomQuality));
        }
    }

    public bool IsDefaultCustomQuality => DefaultQuality == SessionQuality.CustomIndex;

    public int DefaultCustomBitrateMbps
    {
        get => SessionQuality.ClampBitrate(Main.Settings.CustomBitrateMbps);
        set
        {
            if (SetSessionDefault(Main.Settings.CustomBitrateMbps, SessionQuality.ClampBitrate(value),
                                  v => Main.Settings.CustomBitrateMbps = v))
                OnPropertyChanged(nameof(DefaultCustomBitrateText));
        }
    }

    public string DefaultCustomBitrateText => DefaultCustomBitrateMbps == 0
        ? Strings.Auto
        : Strings.Format(Strings.BitrateMbpsFormat, DefaultCustomBitrateMbps);

    public int DefaultCustomFpsIndex
    {
        get => SessionQuality.FpsIndexFor(Main.Settings.CustomFps);
        set
        {
            if (value >= 0 && value < SessionQuality.FpsValues.Length)
                SetSessionDefault(Main.Settings.CustomFps, SessionQuality.FpsValues[value], v => Main.Settings.CustomFps = v);
        }
    }

    public int DefaultCustomChromaIndex
    {
        get => SessionQuality.ChromaIndexFor(Main.Settings.CustomChroma);
        set
        {
            if (value >= 0 && value < SessionQuality.ChromaValues.Length)
                SetSessionDefault(Main.Settings.CustomChroma, SessionQuality.ChromaValues[value], v => Main.Settings.CustomChroma = v);
        }
    }

    public int DefaultCustomCodecIndex
    {
        get => SessionQuality.CodecIndexFor(Main.Settings.CustomCodec);
        set
        {
            if (value >= 0 && value < SessionQuality.CodecValues.Length)
                SetSessionDefault(Main.Settings.CustomCodec, SessionQuality.CodecValues[value], v => Main.Settings.CustomCodec = v);
        }
    }

    public bool DefaultShowHud
    {
        get => Main.Settings.ShowSessionHud;
        set => SetSessionDefault(Main.Settings.ShowSessionHud, value, v => Main.Settings.ShowSessionHud = v);
    }

    public bool DefaultShowRemoteCursor
    {
        get => Main.Settings.ShowRemoteCursor;
        set => SetSessionDefault(Main.Settings.ShowRemoteCursor, value, v => Main.Settings.ShowRemoteCursor = v);
    }

    public bool DefaultSyncClipboard
    {
        get => Main.Settings.SyncClipboard;
        set => SetSessionDefault(Main.Settings.SyncClipboard, value, v => Main.Settings.SyncClipboard = v);
    }

    private bool SetSessionDefault<T>(T previous, T value, Action<T> assign, [CallerMemberName] string? name = null)
    {
        if (!SetProperty(previous, value, assign, name))
            return false;
        Main.Settings.Save();
        return true;
    }

    private readonly DispatcherTimer _accountTimer;
    private readonly DispatcherTimer _policyTimer;
    private readonly AccountApi _account;
    private string _accountToken = "";
    private HostEnrollmentStatus _hostEnrollment = HostEnrollmentStatus.None;
    private MasterCapabilities? _capabilities;
    private int _capabilityQuery;
    private bool _settingsLoaded;
    private AppLanguage _startupLanguage;
    public IReadOnlyList<string> LanguageOptions { get; } = [Strings.FollowSystem, "简体中文", "English"];
    [ObservableProperty] private int _selectedLanguage;
    [ObservableProperty] private bool _languageRestartRequired;

    partial void OnSelectedLanguageChanged(int value)
    {
        if (!_settingsLoaded || !Enum.IsDefined((AppLanguage)value))
            return;

        Main.Settings.Language = (AppLanguage)value;
        Main.Settings.Save();
        LanguageRestartRequired = (AppLanguage)value != _startupLanguage;
    }

    // This computer joins a deployment with a registration link, so there is
    // nothing to enroll by hand: the row only reports the state of a computer
    // that already joined and offers to refresh or drop its certificate.
    public bool ShowHostRegistration => Main.Sharing.CanShareHost && ShowAccountSection &&
        _hostEnrollment.Enrolled;
    [ObservableProperty] private string _relayAddress = "";
    [ObservableProperty] private string _relayKey = "";
    [ObservableProperty] private string _relayLinkInput = "";
    [ObservableProperty] private string _relayLinkStatus = "";
    [ObservableProperty] private string _joinLinkInput = "";
    [ObservableProperty] private string _joinStatus = "";
    [ObservableProperty] private bool _joinBusy;
    [ObservableProperty] private string _joinedOrganization = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanControlOthers), nameof(ControlPolicyText))]
    private bool _serverAllowControl = true;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsAppearanceSystem), nameof(IsAppearanceLight), nameof(IsAppearanceDark))]
    private int _selectedAppearance;

    public bool IsAppearanceSystem => SelectedAppearance == 0;
    public bool IsAppearanceLight => SelectedAppearance == 1;
    public bool IsAppearanceDark => SelectedAppearance == 2;

    [RelayCommand]
    private void SetAppearance(string? value)
    {
        if (int.TryParse(value, out var appearance))
            SelectedAppearance = Math.Clamp(appearance, 0, 2);
    }

    partial void OnSelectedAppearanceChanged(int value)
    {
        var clamped = Math.Clamp(value, 0, 2);
        Main.Settings.Appearance = clamped;
        Main.Settings.Save();
        ApplyAppearance(clamped);
    }

    internal static void ApplyAppearance(int value)
    {
        if (Application.Current is not { } app)
            return;
        app.RequestedThemeVariant = value switch
        {
            1 => ThemeVariant.Light,
            2 => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };
    }

    // Account control plane. An enterprise deployment signs in with the
    // browser; there is no self-service account and no password here.
    [ObservableProperty] private string _accountEmail = "";
    [ObservableProperty] private string _accountStatus = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccountPlanLabel))]
    private string _accountPlan = "";
    public string AccountPlanLabel => AccountDetails?.Name ?? AccountPlan;
    [ObservableProperty] private bool _accountBusy;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowHostRegistration), nameof(ShowAccountDevices), nameof(CanControlOthers),
        nameof(ControlPolicyText))]
    private bool _accountSignedIn;
    [ObservableProperty] private bool _rememberPasswords = true;
    [ObservableProperty] private string _accountHostName = Environment.MachineName;
    [ObservableProperty] private string _accountHostRegistrationText = Strings.ReadingDeviceEnrollmentStatus;
    [ObservableProperty] private bool _accountHostBusy;
    [ObservableProperty] private string _relayProbeText = "";
    [ObservableProperty] private bool _relayProbeBusy;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CapabilityText))]
    private string _enterpriseCheckError = "";
    private EnterpriseFailure _enterpriseCheckFailure;

    [ObservableProperty] private ServerMode _connectionMode = ServerMode.DirectIp;
    [ObservableProperty] private string _enterpriseAccountOrigin = "";
    private string _relayKeyScope = "";
    private ServerMode _lastServerMode = ServerMode.Forward;

    public bool UseServer
    {
        get => ConnectionMode != ServerMode.DirectIp;
        set
        {
            if (value != UseServer)
                ConnectionMode = value ? _lastServerMode : ServerMode.DirectIp;
        }
    }

    public int ServerTypeSelection
    {
        get => ConnectionMode switch { ServerMode.Forward => 0, ServerMode.Enterprise => 1, _ => -1 };
        set
        {
            if (UseServer && value is 0 or 1)
                ConnectionMode = value == 0 ? ServerMode.Forward : ServerMode.Enterprise;
        }
    }

    public bool IsEnterprise => ConnectionMode == ServerMode.Enterprise;

    // An enterprise server is joined with a registration link: the link only
    // carries a one-time token, and the server hands out the relay endpoint,
    // the account origin, the deployment identity and the control policy.
    public bool ShowJoinSection => IsEnterprise;
    public bool ShowRelayLinkInput => UseServer && !IsEnterprise;
    public bool ShowRelayAddressInput => UseServer && !IsEnterprise;

    /// <summary>
    /// Whether this computer may remote other computers. The server decides
    /// through the device policy; signing in is still required on top of it.
    /// </summary>
    public bool CanControlOthers => !IsEnterprise || (ServerAllowControl && AccountSignedIn && AccountDetails?.Control != false);

    public string ControlPolicyText => !IsEnterprise ? ""
        : !ServerAllowControl || AccountDetails?.Control == false ? Strings.ControlPolicyControlledOnly
        : AccountSignedIn ? Strings.ControlPolicyMayControl : Strings.ControlPolicySignInRequired;
    public string ServiceConnectionLabel => IsEnterprise ? Strings.ConnectViaEnterpriseService : Strings.ConnectViaRelayService;
    public string SharingServerHeading => !UseServer ? Strings.JoinAServer
        : IsEnterprise ? Strings.ConnectionModeEnterprise : Strings.ConnectionModeForward;
    public bool UseBrowserSignIn => IsEnterprise;
    internal ServerProfile Server => new(ConnectionMode, ControlSettings.NormalizeRelayAddress(RelayAddress),
                                         EnterpriseAccountOrigin);
    private ServerProfile ConfiguredServer => UseServer ? Server : Server with { Mode = _lastServerMode };
    public string Relay => Server.Endpoint;
    internal string DeploymentId => IsEnterprise && _capabilities is
        { Mode: "enterprise", AccountRequired: true, DeploymentId: { Length: > 0 } id }
        ? id : "";
    internal string EnterpriseIssuerKey => IsEnterprise && _capabilities?.IssuerKey is { Length: 64 } issuer &&
        issuer.All(Uri.IsHexDigit) ? issuer : "";

    internal Uri? ResolveRelayProxy(HttpProxyOptions options)
    {
        if (!TryParseEndpoint(Relay, out var host, out var port) ||
            !Uri.TryCreate($"https://{(host.Contains(':') ? $"[{host}]" : host)}:{port}", UriKind.Absolute, out var master))
            throw new InvalidOperationException(Strings.InvalidMasterAddressFormat);
        return options.RelayProxy(master);
    }

    public string AccountServer => Server.AccountServer;

    public string AccountServerDisplay =>
        AccountServer.Length == 0 ? Strings.AccountServerFromRelay : Strings.Format(Strings.AccountServerAddress, AccountServer);

    public string RelayDisplay => Relay.Length == 0
        ? Strings.DirectIpModeHelp
        : Strings.Format(Strings.ViaRelay, Relay);

    public bool RelayEnabled =>
        Relay.Length > 0 && RelayLinkFormat.Format(Relay, "").Length > 0;

    public bool ShowAccountSection => RelayEnabled && IsEnterprise;
    public bool ShowRelayKey => UseServer && ConnectionMode == ServerMode.Forward;
    internal bool HasEnterpriseEnrollment => _hostEnrollment.Enrolled &&
        _hostEnrollment.CertExpiresAt > DateTimeOffset.UtcNow.ToUnixTimeSeconds() &&
        DeploymentId.Length > 0 && EnterpriseIssuerKey.Length > 0 &&
        Main.Settings.HostEnrollmentDeploymentId == DeploymentId;
    public bool ShowAccountDevices => ShowAccountSection && AccountSignedIn;
    public bool ShowForceRelay => Main.Sharing.CanShareHost && RelayEnabled;

    public string CapabilityText => IsEnterprise && (!RelayEnabled || AccountServer.Length == 0)
        ? Strings.EnterpriseJoinRequired
        : !RelayEnabled
        ? Strings.NoRelayConfiguredLocalDirectIPOnly
        : ConnectionMode == ServerMode.Forward ? Strings.ForwardAccessKeyRequired
        : IsEnterprise && EnterpriseCheckError.Length > 0 ? EnterpriseCheckError
        : IsEnterprise && _capabilities is not null && DeploymentId.Length == 0 ? Strings.ServerProfileMismatch
        : IsEnterprise && DeploymentId.Length > 0 ? Strings.EnterpriseServerReady
        : _capabilities is null
            ? Strings.CheckingServerCapabilities
            : Strings.EnterpriseServerReady;

    public string SettingsSubtitle => RelayEnabled
        ? Strings.SettingsWithRelay
        : Strings.SettingsWithoutRelay;

    public int ShareInfoColumnSpan => RelayEnabled ? 1 : 3;

    partial void OnConnectionModeChanged(ServerMode value)
    {
        if (UseServer)
            _lastServerMode = value;
        OnPropertyChanged(nameof(UseServer));
        OnPropertyChanged(nameof(ServerTypeSelection));
        OnPropertyChanged(nameof(IsEnterprise));
        OnPropertyChanged(nameof(ServiceConnectionLabel));
        OnPropertyChanged(nameof(SharingServerHeading));
        OnPropertyChanged(nameof(UseBrowserSignIn));
        OnPropertyChanged(nameof(ShowJoinSection));
        OnPropertyChanged(nameof(ShowRelayLinkInput));
        OnPropertyChanged(nameof(ShowRelayAddressInput));
        OnPropertyChanged(nameof(CanControlOthers));
        OnPropertyChanged(nameof(ControlPolicyText));
        OnRelayAddressChanged(RelayAddress);
    }

    partial void OnServerAllowControlChanged(bool value)
    {
        Main.Settings.ServerAllowControl = value;
        Main.DeviceList.NotifyControlPolicyChanged();
    }

    partial void OnEnterpriseAccountOriginChanged(string value) => OnRelayAddressChanged(RelayAddress);

    partial void OnRelayAddressChanged(string value)
    {
        ResetPlans();
        var configured = ConfiguredServer;
        var newScope = configured.CredentialScope;
        if (_relayKeyScope != newScope && _settingsLoaded)
        {
            SaveScopedRelayKey();
            _relayKeyScope = newScope;
            RelayKey = ReadScopedRelayKey(newScope);
        }
        ++_capabilityQuery;
        _capabilities = null;
        _enterpriseCheckFailure = EnterpriseFailure.None;
        EnterpriseCheckError = "";
        OnPropertyChanged(nameof(Relay));
        OnPropertyChanged(nameof(AccountServer));
        OnPropertyChanged(nameof(AccountServerDisplay));
        OnPropertyChanged(nameof(RelayDisplay));
        OnPropertyChanged(nameof(RelayEnabled));
        OnPropertyChanged(nameof(SettingsSubtitle));
        Main.DeviceList.NotifyRelayChanged();
        OnPropertyChanged(nameof(ShareInfoColumnSpan));
        OnPropertyChanged(nameof(ShowForceRelay));
        NotifyCapabilityChanged();
        if (!RelayEnabled)
        {
            Main.DeviceList.NewDeviceByDeviceId = false;
            Main.RemoteSession.ConnectByDeviceId = false;
        }
        if (_settingsLoaded && _accountToken.Length > 0 && !AccountCredentialsMatch(configured))
        {
            ClearAccountCredentials();
            AccountPlan = "";
            Main.DeviceList.AccountDevices.Clear();
            AccountStatus = Strings.TheServerChangedSignInAgain;
            Main.Settings.AccountServerAddress = "";
        }
        AccountSignedIn = IsEnterprise && _accountToken.Length > 0;
        Main.DeviceList.RefreshDeviceEntries();
        if (!RelayEnabled && Main.Sharing.ShareLink.Length > 0)
        {
            Main.Sharing.ShareLink = "";
            Main.Sharing.ShareQr?.Dispose();
            Main.Sharing.ShareQr = null;
        }
        if (AccountServer.Length > 0)
            _ = RefreshCapabilitiesAsync();
        else
            ApplyCapabilities(null);
    }

    private bool AccountCredentialsMatch(ServerProfile profile) =>
        profile.AccountServer is { Length: > 0 } origin &&
        string.Equals(Main.Settings.AccountServerAddress, origin, StringComparison.OrdinalIgnoreCase);

    private void NotifyCapabilityChanged()
    {
        OnPropertyChanged(nameof(CapabilityText));
        OnPropertyChanged(nameof(ShowAccountSection));
        OnPropertyChanged(nameof(UseBrowserSignIn));
        OnPropertyChanged(nameof(ShowRelayKey));
        OnPropertyChanged(nameof(ShowAccountDevices));
        OnPropertyChanged(nameof(ShowHostRegistration));
    }

    internal void RefreshServerState()
    {
        RefreshProxyRoute();
        _ = RefreshHostEnrollmentAsync();
        if (IsEnterprise && RelayEnabled) StartPolicyRefresh();
    }

    internal void RefreshProxyRoute()
    {
        if (RelayEnabled)
            _ = RefreshCapabilitiesAsync();
    }

    internal void StartAccountRefresh() => _accountTimer.Start();

    internal void StopAccountRefresh() => _accountTimer.Stop();

    internal void StartPolicyRefresh() => _policyTimer.Start();

    internal void StopPolicyRefresh()
    {
        _policyTimer.Stop();
        ++_planGeneration;
        ++_accountQuery;
    }

    private async Task RefreshDevicePolicyTickAsync()
    {
        if (!IsEnterprise || !RelayEnabled)
        {
            _policyTimer.Stop();
            return;
        }
        if (DeploymentId.Length == 0) await RefreshCapabilitiesAsync();
        else await RefreshPlansAsync();
    }

    [RelayCommand]
    internal async Task RefreshCapabilitiesAsync()
    {
        var version = ++_capabilityQuery;
        await Task.Delay(300);
        if (version != _capabilityQuery)
            return;
        var server = AccountServer;
        if (!IsEnterprise)
            ApplyCapabilities(null);
        _enterpriseCheckFailure = EnterpriseFailure.None;
        EnterpriseCheckError = "";
        if (!RelayEnabled || server.Length == 0)
            return;

        MasterCapabilities? capabilities = null;
        string checkError = "";
        var failure = EnterpriseFailure.None;
        try
        {
            capabilities = await _account.MetaAsync(server);
        }
        catch (AccountException error)
        {
            failure = EnterpriseErrors.Classify(error);
            checkError = failure == EnterpriseFailure.ServerUnavailable
                ? Strings.EnterpriseServerUnavailable : error.Message;
        }
        catch (InvalidOperationException)
        {
            checkError = Strings.ServerProfileMismatch;
        }
        if (version != _capabilityQuery)
            return;
        _enterpriseCheckFailure = failure;
        EnterpriseCheckError = checkError;
        if (capabilities is not null || !IsEnterprise)
            ApplyCapabilities(capabilities);
    }

    private void ApplyCapabilities(MasterCapabilities? capabilities)
    {
        if (DeploymentId.Length > 0 && DeploymentId != capabilities?.DeploymentId) ResetPlans();
        _capabilities = capabilities;
        OnPropertyChanged(nameof(DeploymentId));
        NotifyCapabilityChanged();
        if (AccountSignedIn &&
            (capabilities is { AccountRequired: false } || IsEnterprise && capabilities is not null &&
             (DeploymentId.Length == 0 || !string.Equals(Main.Settings.AccountDeploymentId, DeploymentId, StringComparison.Ordinal))))
        {
            ClearAccountCredentials();
            AccountSignedIn = false;
            AccountPlan = "";
            Main.DeviceList.AccountDevices.Clear();
            Main.Settings.AccountServerAddress = "";
            AccountStatus = Strings.ThisServerDoesNotSupportAccounts;
            SaveSettings();
        }
        Main.DeviceList.RefreshDeviceEntries();
        if (IsEnterprise && DeploymentId.Length > 0)
        {
            StartPolicyRefresh();
            _ = RefreshPlansAsync();
        }
    }

    partial void OnRelayLinkInputChanged(string value)
    {
        var text = value.Trim();
        // Do not autofill while the user is typing a bare hostname.
        var complete = text.StartsWith(RelayLinkFormat.UriPrefix, StringComparison.OrdinalIgnoreCase) ||
                       text.StartsWith(RelayLinkFormat.ForwardPrefix, StringComparison.OrdinalIgnoreCase) ||
                       text.StartsWith(RelayLinkFormat.EnterprisePrefix, StringComparison.OrdinalIgnoreCase) ||
                       text.Contains('#') ||
                       text.Contains(':');
        if (complete)
            ApplyRelayLink(text, report: false);
    }

    public string GetRelayLink() =>
        RelayLinkFormat.Format(Server);

    public bool ApplyRelayLink(string text, bool report = true)
    {
        if (!RelayLinkFormat.TryParse(text, out var link, out var error))
        {
            if (report)
                RelayLinkStatus = error;
            return false;
        }

        ConnectionMode = link.Mode;
        RelayAddress = link.Address;
        if (link.Key.Length > 0)
            RelayKey = link.Key;
        RelayLinkStatus = link.Key.Length == 0
            ? Strings.Format(Strings.RelayAddressFilled, link.Address)
            : Strings.Format(Strings.RelayAddressAndKeyFilled, link.Address);
        return true;
    }

    [RelayCommand]
    private void ApplyRelayLinkFromInput()
    {
        if (string.IsNullOrWhiteSpace(RelayLinkInput))
        {
            RelayLinkStatus = Strings.PasteTheRelayConnectionStringFirst;
            return;
        }
        if (ApplyRelayLink(RelayLinkInput))
            RelayLinkInput = "";
    }

    /// <summary>
    /// Joins an enterprise server with the registration link an administrator
    /// handed out. The link carries a one-time token; the relay endpoint, the
    /// account origin and the deployment identity all come from the server, so
    /// nothing else is typed. Whether this computer may control other
    /// computers is this computer's own setting and travels with the claim.
    /// </summary>
    [RelayCommand]
    private async Task JoinServerAsync()
    {
        if (JoinBusy)
            return;
        if (!JoinLinkFormat.TryParse(JoinLinkInput, out var link, out var error))
        {
            JoinStatus = error;
            return;
        }
        JoinBusy = true;
        try
        {
            JoinStatus = Strings.ReadingTheRegistrationLink;
            var info = await _account.JoinInfoAsync(link.Origin, link.Token);
            if (!Main.Sharing.CanShareHost)
            {
                // A client that cannot share this computer has nothing to enroll,
                // so the link only configures the server. Controlling other
                // computers still requires signing in.
                ApplyJoinedServer(info);
                SaveSettings();
                await RefreshCapabilitiesAsync();
                JoinLinkInput = "";
                JoinStatus = Strings.Format(Strings.ServerConfiguredSignIn, info.Organization);
                return;
            }
            await RefreshHostEnrollmentAsync();
            if (_hostEnrollment.Enrolled)
            {
                JoinStatus = Strings.AlreadyEnrolled;
                return;
            }
            var name = AccountHostName.Trim();
            if (name.Length is 0 or > 64)
            {
                JoinStatus = Strings.DeviceNameLength;
                return;
            }

            JoinStatus = Strings.ReadingHostIdentity;
            var hostKey = await Main.Sharing.Hosting.ReadHostPublicKeyAsync(initialize: true);
            if (hostKey is null)
            {
                JoinStatus = Main.Sharing.Hosting.LastError ?? Strings.ReadHostIdentityStartSharing;
                return;
            }

            JoinStatus = Strings.RegisteringThisComputer;
            var claim = await _account.JoinClaimAsync(link.Origin, link.Token, hostKey, name, ServerAllowControl);
            if (!await WriteHostCertificateAsync(claim.Cert, claim.DeviceId, claim.RefreshToken))
                return;

            ApplyJoinedServer(info);
            // The link and the reply carry no policy of their own: the local
            // switch stays what the user set, and the server policy read with
            // this computer's own credentials decides from then on.
            JoinedOrganization = claim.Organization;
            Main.Settings.HostEnrollmentDeploymentId = info.DeploymentId;
            SaveHostEnrollment(new(claim.DeviceId, claim.CertExpiresAt, claim.RefreshToken));
            SaveSettings();
            await RefreshCapabilitiesAsync();
            JoinLinkInput = "";
            JoinStatus = Strings.Format(Strings.JoinedTheServer, claim.Organization, claim.DeviceId);
            // The host needs the new certificate and the server arguments.
            RestartSharingAfterEnrollment(Strings.CertificateUpdatedRestarting, Strings.CertificateWrittenPending);
        }
        catch (AccountException joinError)
        {
            JoinStatus = joinError.Message;
        }
        finally
        {
            JoinBusy = false;
        }
    }

    // Everything the server decided, applied in one place. The address setters
    // reset the cached capabilities, so the values from the link are seeded
    // afterwards and then confirmed against /v1/meta.
    private void ApplyJoinedServer(JoinInfo info)
    {
        ConnectionMode = ServerMode.Enterprise;
        RelayAddress = info.Relay;
        EnterpriseAccountOrigin = info.AccountOrigin;
        _capabilities = new MasterCapabilities("enterprise", info.DeploymentId, true, info.IssuerKey, false,
            info.Relay, info.AccountOrigin);
        JoinedOrganization = info.Organization;
        OnPropertyChanged(nameof(DeploymentId));
        OnPropertyChanged(nameof(EnterpriseIssuerKey));
        NotifyCapabilityChanged();
    }

    /// <summary>
    /// Re-reads the control policy with this computer's own device credentials,
    /// so an administrator's change takes effect without anyone signing in.
    /// </summary>
    internal async Task RefreshDevicePolicyAsync()
    {
        if (!IsEnterprise || !Main.Sharing.CanShareHost || AccountServer.Length == 0)
            return;
        var origin = AccountServer;
        var deployment = DeploymentId;
        var generation = ++_planGeneration;
        bool Current() => generation == _planGeneration && origin == AccountServer && deployment == DeploymentId &&
            EnrollmentMatchesServer(ConnectionMode, Main.Settings.HostEnrollmentDeploymentId, deployment);
        if (!Current()) return;
        var status = await Main.Sharing.Hosting.ReadAccountStatusAsync();
        if (!Current()) return;
        if (!status.Enrolled || status.RefreshToken.Length == 0)
        {
            DeviceDetails = null;
            return;
        }
        if (status.CertExpiresAt <= DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() && !AccountHostBusy)
            await RefreshHostCertificateAsync();
        var hostKey = await Main.Sharing.Hosting.ReadHostPublicKeyAsync();
        if (hostKey is null || !Current())
            return;
        try
        {
            var policy = await _account.DevicePolicyAsync(origin, status.DeviceId, status.RefreshToken, hostKey);
            if (!Current())
                return;
            DeviceDetails = PlanDetails.Read(policy.ResourcePolicy, policy.Usage);
            if (DeviceDetails is null) DevicePlanError = Strings.AccountServerInvalidResponse;
            var allowed = policy.AllowControl && DeviceDetails?.Control != false;
            if (ServerAllowControl != allowed || policy.Organization.Length > 0 && JoinedOrganization != policy.Organization)
            {
                ServerAllowControl = allowed;
                if (policy.Organization.Length > 0) JoinedOrganization = policy.Organization;
                SaveSettings();
            }
            if (!allowed)
                await EndOutboundSessionsAsync(Strings.ControlPolicyControlledOnly);
        }
        catch (AccountException error)
        {
            if (Current()) DevicePlanError = error.Message;
        }
        catch (Exception error) when (error is InvalidOperationException or System.Text.Json.JsonException)
        {
            if (Current()) DevicePlanError = Strings.AccountServerInvalidResponse;
        }
    }

    // A revoked control policy also applies to sessions that are already
    // running: this computer may no longer control other computers.
    private Task EndOutboundSessionsAsync(string error)
    {
        var sessions = Main.Sessions.ToArray();
        foreach (var session in sessions)
            session.Error = error;
        return Task.WhenAll(sessions.Select(session => session.CloseSessionAsync(true)));
    }

    internal void LoadSettingsIntoFields()
    {
        var settings = Main.Settings;
        SyncSettingsFields(load: true);
        SelectedAppearance = Math.Clamp(settings.Appearance, 0, 2);
        _startupLanguage = AppLocalization.Normalize(settings.Language);
        SelectedLanguage = (int)_startupLanguage;

        AccountEmail = settings.AccountEmail;
        AccountPlan = settings.AccountPlan;
        ServerAllowControl = settings.ServerAllowControl;
        JoinedOrganization = settings.JoinOrganization;
        _accountToken = SecretStore.Unprotect(settings.AccountTokenBlob) ?? "";
        if (_accountToken.Length > 0 && !AccountCredentialsMatch(ConfiguredServer))
        {
            ClearAccountCredentials();
            settings.AccountServerAddress = "";
            AccountStatus = Strings.TheServerChangedSignInAgain;
        }
        AccountSignedIn = IsEnterprise && _accountToken.Length > 0;
        AccountHostName = string.IsNullOrWhiteSpace(settings.AccountHostName)
            ? Environment.MachineName
            : settings.AccountHostName;
        UpdateAccountHostRegistrationText();
        if (AccountSignedIn)
            AccountStatus = AccountPlan.Length > 0
                ? Strings.Format(Strings.SignedInWithPlan, AccountEmail, AccountPlanLabel)
                : Strings.Format(Strings.SignedInAs, AccountEmail);
        _settingsLoaded = true;
    }

    private static string ProtectSetting(string plaintext, string existingBlob)
    {
        if (string.IsNullOrEmpty(plaintext))
            return "";
        return SecretStore.Protect(plaintext) ?? existingBlob;
    }

    private string ReadScopedRelayKey(string scope) =>
        SecretStore.Unprotect(Main.Settings.ServerKeyBlobs.GetValueOrDefault(scope)) ?? "";

    private void SaveScopedRelayKey()
    {
        if (_relayKeyScope.Length == 0 || !SecretStore.Available)
            return;
        if (RelayKey.Trim().Length == 0)
            Main.Settings.ServerKeyBlobs.Remove(_relayKeyScope);
        else if (SecretStore.Protect(RelayKey.Trim()) is { } blob)
            Main.Settings.ServerKeyBlobs[_relayKeyScope] = blob;
    }

    internal void SaveSettings()
    {
        var settings = Main.Settings;
        SyncSettingsFields(load: false);
        settings.AccountEmail = AccountEmail.Trim();
        settings.AccountPlan = AccountPlan;
        settings.ServerAllowControl = ServerAllowControl;
        settings.JoinOrganization = JoinedOrganization;
        // Preserve ciphertext when no protector is available.
        if (SecretStore.Available)
            settings.AccountTokenBlob = ProtectSetting(_accountToken, settings.AccountTokenBlob);
        settings.AccountHostName = AccountHostName.Trim();

        settings.Devices = Main.DeviceList.Devices.ToList();
        settings.Recents = Main.DeviceList.Recents.ToList();
        settings.Save();
    }

    private void SyncSettingsFields(bool load)
    {
        var (settings, sharing, session) = (Main.Settings, Main.Sharing, Main.RemoteSession);
        MapNumber(settings.HostPort, v => sharing.HostPortText = v, sharing.HostPortText, v => settings.HostPort = v);
        MapNumber(settings.Monitor, v => sharing.HostMonitorText = v, sharing.HostMonitorText, v => settings.Monitor = v);
        Map(settings.Adaptive, v => sharing.HostAdaptive = v, sharing.HostAdaptive, v => settings.Adaptive = v);
        if (load)
        {
            var profile = settings.EffectiveServer;
            // A saved mode that no longer exists (the removed legacy
            // deployment) falls back to the relay service.
            _lastServerMode = settings.LastServerMode is ServerMode.Enterprise or ServerMode.Forward
                ? settings.LastServerMode : ServerMode.Forward;
            ConnectionMode = profile.Mode;
            RelayAddress = profile.Address;
            EnterpriseAccountOrigin = profile.AccountOrigin;
            _relayKeyScope = ConfiguredServer.CredentialScope;
            RelayKey = ReadScopedRelayKey(_relayKeyScope);
        }
        else
        {
            settings.ServerProfile = Server;
            settings.LastServerMode = _lastServerMode;
            if (_lastServerMode == ServerMode.Forward)
                SaveScopedRelayKey();
        }
        Map(settings.ForceRelay, v => sharing.HostForceRelay = v, sharing.HostForceRelay, v => settings.ForceRelay = v);
        Map(settings.TempPasswordMode == 1, v => sharing.TempPasswordDaily = v, sharing.TempPasswordDaily,
            v => settings.TempPasswordMode = v ? 1 : 0);
        Map(settings.ConnectHost, v => session.Host = v, session.Host, v => settings.ConnectHost = v);
        Map(settings.ConnectPort, v => session.PortText = v, session.PortText, v => settings.ConnectPort = v);
        Map(settings.ConnectDeviceId, v => session.DeviceId = v, session.DeviceId, v => settings.ConnectDeviceId = v);
        Map(settings.ConnectByDeviceId && RelayEnabled && ConnectionTarget.ValidDeviceId(settings.ConnectDeviceId.Trim()),
            v => session.ConnectByDeviceId = v, session.ConnectByDeviceId, v => settings.ConnectByDeviceId = v);
        Map(settings.ConnectForceRelay, v => session.ForceRelay = v, session.ForceRelay, v => settings.ConnectForceRelay = v);
        Map(settings.RememberPasswords, v => RememberPasswords = v, RememberPasswords, v => settings.RememberPasswords = v);

        void Map<T>(T stored, Action<T> loadField, T field, Action<T> saveField) =>
            (load ? loadField : saveField)(load ? stored : field);

        void MapNumber(int stored, Action<string> loadField, string field, Action<int> saveField)
        {
            if (load)
                loadField(stored.ToString(CultureInfo.InvariantCulture));
            else if (int.TryParse(field, out var number))
                saveField(number);
        }
    }

    partial void OnRememberPasswordsChanged(bool value)
    {
        Main.Settings.RememberPasswords = value;
        if (!value)
        {
            Main.Settings.PasswordBlobs.Clear();
            Main.Settings.Save();
        }
    }

    [RelayCommand]
    private async Task ProbeMasterRelayAsync()
    {
        const string label = "Master";
        if (RelayProbeBusy)
            return;
        var text = Relay.Trim();
        if (text.Length == 0)
        {
            RelayProbeText = Strings.EnterTheMasterServerAddressFirst;
            return;
        }
        if (!TryParseEndpoint(text, out var host, out var port))
        {
            RelayProbeText = Strings.InvalidMasterAddressFormat;
            return;
        }

        RelayProbeBusy = true;
        RelayProbeText = Strings.Format(Strings.TestingRelayEndpoint, host, port);
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host);
            if (addresses.Length == 0)
            {
                RelayProbeText = Strings.CouldNotResolveTheRelayAddress;
                return;
            }

            Exception? lastError = null;
            foreach (var address in addresses)
            {
                var stopwatch = Stopwatch.StartNew();
                try
                {
                    using var client = new TcpClient(address.AddressFamily);
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await client.ConnectAsync(address, port, cts.Token);
                    stopwatch.Stop();
                    RelayProbeText = $"{label} {host}:{port} · {stopwatch.ElapsedMilliseconds} ms";
                    return;
                }
                catch (Exception error) when (error is SocketException or OperationCanceledException)
                {
                    lastError = error;
                }
            }

            RelayProbeText = lastError is OperationCanceledException
                ? Strings.Format(Strings.RelayProbeTimeout, label, host, port)
                : Strings.Format(Strings.RelayProbeError, label, host, port, lastError?.Message ?? Strings.CannotConnect);
        }
        catch (Exception error)
        {
            RelayProbeText = $"{label} {host}:{port} · {error.Message}";
        }
        finally
        {
            RelayProbeBusy = false;
        }
    }

    private static bool TryParseEndpoint(string text, out string host, out int port)
    {
        host = text;
        port = 47810;
        if (text.StartsWith('['))
        {
            var end = text.IndexOf(']');
            if (end <= 1)
                return false;
            host = text[1..end];
            if (end + 1 < text.Length && text[end + 1] == ':')
                return int.TryParse(text[(end + 2)..], out port) && port is > 0 and <= 65535;
            return true;
        }

        var colon = text.LastIndexOf(':');
        if (colon > 0 && text.IndexOf(':') == colon)
        {
            host = text[..colon];
            return int.TryParse(text[(colon + 1)..], out port) && port is > 0 and <= 65535;
        }
        return true;
    }

    internal EnterpriseFailure EnterpriseConnectionFailure =>
        !IsEnterprise || !RelayEnabled || AccountServer.Length == 0
            ? EnterpriseFailure.SetupRequired
            : DeploymentId.Length == 0 && _enterpriseCheckFailure == EnterpriseFailure.ServerUnavailable
                ? EnterpriseFailure.ServerUnavailable
            : DeploymentId.Length == 0 && (_capabilities is not null || EnterpriseCheckError.Length > 0)
                ? EnterpriseFailure.SetupRequired
            : !AccountSignedIn || _accountToken.Length == 0
                ? EnterpriseFailure.SignInRequired
                : DeploymentId.Length == 0
                    ? EnterpriseFailure.SetupRequired
                    : Main.Settings.AccountDeploymentId != DeploymentId
                        ? EnterpriseFailure.SignInRequired : EnterpriseFailure.None;

    // UI-thread owned. A scope survives removal of a session tab while its
    // grant request or best-effort release is still on the wire.
    internal sealed class LeaseScope(string server, string deployment, string token)
    {
        private readonly HashSet<Task> _pending = [];
        internal readonly HashSet<ManagedSessionGrant> Owners = new(ReferenceEqualityComparer.Instance);
        internal bool Draining { get; set; }
        internal bool Matches(string origin, string id, string principal) =>
            server == origin && deployment == id && token == principal;

        internal async Task TrackAsync(Task operation)
        {
            _pending.Add(operation);
            try { await operation; }
            finally { _pending.Remove(operation); }
        }

        internal async Task DrainAsync()
        {
            // Also cover the gap between grant allocation and the awaiting
            // connection adopting its owner (including a removed tab).
            foreach (var owner in Owners.ToArray()) owner.Release();
            // A late initial grant can enqueue its release during this await.
            while (_pending.Count != 0)
            {
                var batch = _pending.ToArray();
                await Task.WhenAll(batch);
                _pending.ExceptWith(batch);
            }
        }
    }

    private LeaseScope? _leaseScope;
    internal LeaseScope? CurrentLeaseScope()
    {
        if (EnterpriseConnectionFailure != EnterpriseFailure.None || _loggingOut) return null;
        if (_leaseScope?.Matches(AccountServer, DeploymentId, _accountToken) != true)
            _leaseScope = new(AccountServer, DeploymentId, _accountToken);
        return _leaseScope;
    }

    private bool _loggingOut;
    internal Task<(ManagedSessionGrant? Grant, EnterpriseFailure Failure)> GetManagedGrantAsync(
        LeaseScope scope, string deviceId, byte[] controller, string sessionId)
    {
        if (scope.Draining || scope != CurrentLeaseScope())
            return Task.FromResult<(ManagedSessionGrant?, EnterpriseFailure)>((null, EnterpriseFailure.SignInRequired));
        var request = RequestManagedGrantAsync(scope, deviceId, controller, sessionId);
        _ = scope.TrackAsync(request);
        return request;
    }

    private async Task<(ManagedSessionGrant? Grant, EnterpriseFailure Failure)> RequestManagedGrantAsync(
        LeaseScope scope, string deviceId, byte[] controller, string sessionId)
    {
        var server = AccountServer;
        var deployment = DeploymentId;
        var principal = _accountToken;
        if (EnterpriseConnectionFailure is var readiness && readiness != EnterpriseFailure.None)
            return (null, readiness);
        bool IsCurrent() => !scope.Draining && scope == _leaseScope && scope.Matches(AccountServer, DeploymentId, _accountToken);
        try
        {
            var grant = await _account.SessionGrantAsync(server, principal, deviceId, controller, sessionId);
            // Only a fresh allocation owns the slot. A late renewal must never
            // release a still-active session. Pin both origin and principal.
            if (sessionId.Length == 0)
            {
                var id = grant.SessionId;
                scope.Owners.Add(grant);
                grant.BindRelease(() =>
                {
                    scope.Owners.Remove(grant);
                    if (server == AccountServer && deployment != DeploymentId) return;
                    _ = scope.TrackAsync(_account.ReleaseGrantAsync(server, principal, id));
                });
            }
            else if (grant.SessionId != sessionId)
                return (null, EnterpriseFailure.LeaseEnded);
            if (IsCurrent()) return (grant, EnterpriseFailure.None);
            grant.Release();
            return (null, EnterpriseFailure.SetupRequired);
        }
        catch (AccountException error)
        {
            if (!IsCurrent())
                return (null, EnterpriseFailure.SetupRequired);
            var failure = EnterpriseErrors.Classify(error, renewing: sessionId.Length > 0);
            if (failure == EnterpriseFailure.SignInExpired)
                await HandleAccountAuthFailureAsync(error);
            return (null, failure);
        }
    }

    // Renews the lease of every managed session. The server issues the
    // session grant; there is no longer a separate per-device ticket.
    private async Task RefreshManagedLeasesAsync()
    {
        foreach (var session in Main.Sessions.ToArray())
            await session.RenewManagedLeaseAsync();
    }

    // A definitive 401/403/404 from a call that carries the account token means
    // the account is gone: drop the token and end a managed session instead of
    // leaving it running without a refreshable grant. Calls that authenticate
    // with something else (a device refresh token) must not go through here.
    private async Task HandleAccountAuthFailureAsync(AccountException error)
    {
        if (IsEnterprise)
        {
            var failure = EnterpriseErrors.Classify(error);
            AccountStatus = failure == EnterpriseFailure.RequestFailed ? error.Message : EnterpriseErrors.Describe(failure);
            if (failure != EnterpriseFailure.SignInExpired)
                return;
            ClearAccountCredentials();
            AccountSignedIn = false;
            Main.DeviceList.AccountDevices.Clear();
            Main.Settings.AccountServerAddress = "";
            SaveSettings();
            await EndAccountSessionAsync(AccountStatus, failure: failure);
            return;
        }
        AccountStatus = error.Message;
        if (!error.IsAuthorizationFailure)
            return;
        AccountSignedIn = false;
        _accountToken = "";
        Main.Settings.AccountServerAddress = "";
        SaveSettings();
        await EndAccountSessionAsync(Strings.AccountExpiredSessionEnded);
    }

    private void ClearAccountCredentials()
    {
        _accountToken = "";
    }

    private Task EndAccountSessionAsync(string error, string? deviceId = null,
        EnterpriseFailure failure = EnterpriseFailure.None)
    {
        var sessions = Main.Sessions.Where(session => session.UsesServerTicket &&
            (deviceId is null || string.Equals(session.ActiveProfile?.DeviceId, deviceId, StringComparison.Ordinal)))
            .ToList();
        foreach (var session in sessions)
        {
            session.ManagedFailure = failure;
            session.Error = error;
        }
        return Task.WhenAll(sessions.Select(session => session.CloseSessionAsync(true)));
    }

    internal Task LoginBrowserAsync(Func<Uri, Task<bool>> open) => AuthenticateAccountAsync(async () =>
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        try
        {
            return await _account.LoginBrowserAsync(AccountServer, (browser, confirmation) =>
                Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    AccountStatus = Strings.Format(Strings.BrowserSignInConfirmation, confirmation);
                    return await open(browser);
                }), timeout.Token);
        }
        catch (OperationCanceledException)
        {
            throw new AccountException(Strings.AccountServerTimedOut);
        }
    }, Strings.SigningIn, Strings.SignedInWithPlan);

    private async Task AuthenticateAccountAsync(Func<Task<AccountLogin>> authenticate, string pending, string success)
    {
        if (AccountBusy)
            return;
        var origin = AccountServer;
        var mode = ConnectionMode;
        AccountBusy = true;
        AccountStatus = pending;
        try
        {
            if (IsEnterprise && DeploymentId.Length == 0)
            {
                await RefreshCapabilitiesAsync();
                if (origin != AccountServer || mode != ConnectionMode)
                    return;
                if (DeploymentId.Length == 0)
                {
                    AccountStatus = EnterpriseCheckError.Length > 0 ? EnterpriseCheckError : Strings.EnterpriseSetupRequired;
                    return;
                }
            }
            var deployment = DeploymentId;
            var login = await authenticate();
            if (origin != AccountServer || deployment != DeploymentId)
                return;
            _accountToken = login.Token;
            AccountEmail = login.Email;
            AccountPlan = login.Plan;
            AccountSignedIn = true;
            AccountStatus = Strings.Format(success, login.Email, AccountPlanLabel);
            Main.Settings.AccountServerAddress = AccountServer;
            Main.Settings.AccountDeploymentId = deployment;
            _ = RefreshPlansAsync();
            SaveSettings();
            await RefreshAccountDevicesAsync();
        }
        catch (AccountException error)
        {
            AccountStatus = IsEnterprise && EnterpriseErrors.Classify(error) == EnterpriseFailure.ServerUnavailable
                ? Strings.EnterpriseServerUnavailable : error.Message;
        }
        finally
        {
            AccountBusy = false;
        }
    }

    internal static bool CanLogoutSavedAccount(string savedOrigin, string configuredOrigin,
        string savedDeployment, string? confirmedDeployment) =>
        savedOrigin.Length > 0 && string.Equals(savedOrigin, configuredOrigin, StringComparison.OrdinalIgnoreCase) &&
        (confirmedDeployment is null || savedDeployment == confirmedDeployment && confirmedDeployment.Length > 0);

    [RelayCommand]
    private async Task LogoutAccountAsync()
    {
        if (AccountBusy)
            return;
        // Credentials belong to this saved origin even before /v1/meta returns.
        var server = Main.Settings.AccountServerAddress;
        var deployment = Main.Settings.AccountDeploymentId;
        var principal = _accountToken;
        var scope = _leaseScope;
        _loggingOut = true;
        AccountBusy = true;
        try
        {
            if (scope != null && scope.Matches(server, deployment, principal))
            {
                scope.Draining = true;
                var closing = Main.Sessions.ToArray().Select(session => session.EndLeaseScopeAsync(scope)).ToArray();
                try
                {
                    await Task.WhenAll(Task.WhenAll(closing), scope.DrainAsync()).WaitAsync(TimeSpan.FromSeconds(4));
                }
                catch (Exception error) when (error is TimeoutException or OperationCanceledException or
                    AccountException or HttpRequestException or IOException)
                {
                    // Outstanding leases expire on the master; logout must still proceed.
                }
            }
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                if (string.Equals(server, Main.Settings.AccountServerAddress, StringComparison.OrdinalIgnoreCase) &&
                    deployment == Main.Settings.AccountDeploymentId && principal == _accountToken &&
                    CanLogoutSavedAccount(server, AccountServer, deployment, _capabilities is null ? null : DeploymentId))
                    await _account.LogoutAsync(server, principal, timeout.Token);
            }
            catch (Exception error) when (error is AccountException or OperationCanceledException or HttpRequestException or IOException)
            {
                // Local state is cleared even when the server is unreachable.
            }
            if (principal != _accountToken) return;
            ClearAccountCredentials();
            AccountSignedIn = false;
            AccountPlan = "";
            Main.DeviceList.AccountDevices.Clear();
            AccountStatus = Strings.SignedOut;
            Main.Settings.AccountServerAddress = "";
            SaveSettings();
        }
        finally
        {
            if (_leaseScope == scope) _leaseScope = null;
            _loggingOut = false;
            AccountBusy = false;
        }
    }

    [RelayCommand]
    private async Task RefreshAccountDevicesAsync()
    {
        if (!RelayEnabled || !AccountSignedIn)
            return;
        var origin = AccountServer;
        var token = _accountToken;
        var scope = Main.DeviceList.CurrentDeviceScope;
        bool IsCurrent() => origin == AccountServer && token == _accountToken && scope == Main.DeviceList.CurrentDeviceScope;
        try
        {
            var devices = await _account.DevicesAsync(origin, token);
            if (!IsCurrent())
                return;
            Main.DeviceList.AccountDeviceScope = scope;
            Main.DeviceList.AccountDevices.Clear();
            foreach (var device in devices)
                Main.DeviceList.AccountDevices.Add(device);
            AccountStatus = devices.Count == 0 ? Strings.TheAccountHasNoDevicesYet : Strings.Format(Strings.AccountDevicesRefreshed, devices.Count);
        }
        catch (AccountException error)
        {
            if (IsCurrent())
                await HandleAccountAuthFailureAsync(error);
        }
    }

    private void UpdateAccountHostRegistrationText()
    {
        OnPropertyChanged(nameof(ShowHostRegistration));
        if (!_hostEnrollment.Enrolled)
        {
            AccountHostRegistrationText = Strings.ThisComputerIsNotEnrolled;
            return;
        }
        var expiry = _hostEnrollment.CertExpiresAt is > 0 and <= 253402300799
            ? DateTimeOffset.FromUnixTimeSeconds(_hostEnrollment.CertExpiresAt).LocalDateTime.ToString("g", CultureInfo.CurrentCulture)
            : Strings.Unknown;
        AccountHostRegistrationText = Strings.Format(Strings.CertificateExpiry, _hostEnrollment.DeviceId, expiry);
    }

    // The host state directory (portable user dir or the SYSTEM service state)
    // is the source of truth for enrollment; this only mirrors it into the UI.
    private async Task<bool> RefreshHostEnrollmentAsync()
    {
        if (!Main.Sharing.CanShareHost)
            return false;
        var status = await Main.Sharing.Hosting.ReadAccountStatusAsync();
        var error = Main.Sharing.Hosting.LastError;
        _hostEnrollment = status;
        UpdateAccountHostRegistrationText();
        if (!status.Enrolled && !string.IsNullOrEmpty(error))
            AccountHostRegistrationText = Strings.Format(Strings.ReadEnrollmentStatusFailed, error);
        return string.IsNullOrEmpty(error);
    }

    internal static bool EnrollmentMatchesServer(ServerMode mode, string enrolled, string current) => mode switch
    {
        ServerMode.Enterprise => current.Length > 0 && enrolled == current,
        _ => false,
    };

    internal enum EnrollmentUnlink { NotEnrolled, ServerAndLocal, MigratedLocalOnly, Mismatch }

    internal static EnrollmentUnlink GetEnrollmentUnlink(bool enrolled, ServerMode mode, string binding, string current)
    {
        if (!enrolled)
            return EnrollmentUnlink.NotEnrolled;
        if (EnrollmentMatchesServer(mode, binding, current))
            return EnrollmentUnlink.ServerAndLocal;
        return mode == ServerMode.Enterprise && binding.Length == 0
            ? EnrollmentUnlink.MigratedLocalOnly : EnrollmentUnlink.Mismatch;
    }

    [RelayCommand]
    private Task RefreshHostCertificateAsync() => RunHostEnrollmentAsync(async () =>
    {
        // Renewal authenticates with the enrolled device, including v1 migration.
        await RefreshHostEnrollmentAsync();
        var enrollment = _hostEnrollment;
        var origin = AccountServer;
        var deployment = DeploymentId;
        var mode = ConnectionMode;
        if (!enrollment.Enrolled || enrollment.RefreshToken.Length == 0)
        {
            AccountStatus = Strings.MissingEnrollmentOrRefreshCredential;
            return;
        }
        if (!EnrollmentMatchesServer(mode, Main.Settings.HostEnrollmentDeploymentId, deployment))
        {
            AccountStatus = Strings.HostEnrollmentServerMismatch;
            return;
        }
        var hostKey = await Main.Sharing.Hosting.ReadHostPublicKeyAsync();
        if (hostKey is null)
        {
            AccountStatus = Main.Sharing.Hosting.LastError ?? Strings.CouldNotReadTheHostIdentity;
            return;
        }
        if (origin != AccountServer || deployment != DeploymentId || mode != ConnectionMode)
            return;

        AccountStatus = Strings.RefreshingDeviceCertificate;
        var refreshed = await _account.RefreshCertAsync(
            origin, enrollment.DeviceId, enrollment.RefreshToken, hostKey);
        if (refreshed.DeviceId != enrollment.DeviceId) throw new AccountException(Strings.InvalidDeviceCertificate);
        if (origin != AccountServer || deployment != DeploymentId || mode != ConnectionMode ||
            !await WriteHostCertificateAsync(refreshed.Cert, refreshed.DeviceId, enrollment.RefreshToken))
            return;

        Main.Settings.HostEnrollmentDeploymentId = deployment;
        SaveHostEnrollment(new(refreshed.DeviceId, refreshed.CertExpiresAt, enrollment.RefreshToken));
        AccountStatus = Strings.DeviceCertificateRefreshed;
        RestartSharingAfterEnrollment(Strings.CertificateRefreshedRestarting, Strings.CertificateRefreshedPending);
    });

    [RelayCommand]
    private Task ClearHostRegistrationAsync() => RunHostEnrollmentAsync(async () =>
    {
        if (!await RefreshHostEnrollmentAsync())
        {
            AccountStatus = Main.Sharing.Hosting.LastError ?? Strings.CouldNotUnlinkTheAccount;
            return;
        }
        var unlink = GetEnrollmentUnlink(_hostEnrollment.Enrolled, ConnectionMode,
            Main.Settings.HostEnrollmentDeploymentId, DeploymentId);
        if (unlink == EnrollmentUnlink.Mismatch)
        {
            AccountStatus = Strings.HostEnrollmentServerMismatch;
            return;
        }
        if (unlink == EnrollmentUnlink.ServerAndLocal)
        {
            if (!AccountSignedIn || _accountToken.Length == 0)
            {
                AccountStatus = Strings.SignInBeforeUnlinking;
                return;
            }
            try
            {
                AccountStatus = Strings.RemovingDeviceFromTheServer;
                await _account.DeleteDeviceAsync(
                    AccountServer, _accountToken, _hostEnrollment.DeviceId);
            }
            catch (AccountException error)
            {
                // 404 means the server record is already gone, so local
                // cleanup can still complete. Anything else (auth or
                // network) would leave an orphan, so stop instead.
                if (error.Status != 404)
                {
                    AccountStatus = error.Message;
                    return;
                }
            }
        }

        if (!await Main.Sharing.Hosting.ClearAccountCertificateAsync())
        {
            AccountStatus = Main.Sharing.Hosting.LastError ?? Strings.CouldNotUnlinkTheAccount;
            return;
        }

        Main.Settings.HostEnrollmentDeploymentId = "";
        ++_planGeneration;
        DeviceDetails = null;
        DevicePlanError = "";
        SaveHostEnrollment(HostEnrollmentStatus.None);
        if (unlink != EnrollmentUnlink.MigratedLocalOnly)
            await RefreshAccountDevicesAsync();
        AccountStatus = unlink == EnrollmentUnlink.MigratedLocalOnly
            ? Strings.MigratedEnrollmentClearedLocally : Strings.ThisComputerHasBeenUnlinked;
        RestartSharingAfterEnrollment(Strings.AccountUnlinkedRestarting, Strings.AccountUnlinkedPending);
    }, reportAccountErrors: false);

    private async Task<bool> WriteHostCertificateAsync(byte[] cert, string deviceId, string refreshToken)
    {
        var hosting = Main.Sharing.Hosting;
        if (await hosting.WriteAccountCertificateAsync(cert, deviceId, refreshToken))
            return true;
        AccountStatus = hosting.LastError ?? Strings.CouldNotWriteTheDeviceCertificate;
        return false;
    }

    private void SaveHostEnrollment(HostEnrollmentStatus status)
    {
        _hostEnrollment = status;
        SaveSettings();
        UpdateAccountHostRegistrationText();
    }

    private void RestartSharingAfterEnrollment(string restarting, string pending)
    {
        var sharing = Main.Sharing;
        if (sharing.ShareRunning)
            sharing.HostStatus = sharing.Hosting.Restart() ? restarting : pending;
    }

    private async Task RunHostEnrollmentAsync(Func<Task> operation, bool reportAccountErrors = true)
    {
        if (AccountHostBusy)
            return;
        AccountHostBusy = true;
        try
        {
            await operation();
        }
        catch (AccountException error) when (reportAccountErrors)
        {
            AccountStatus = error.Message;
        }
        finally
        {
            AccountHostBusy = false;
        }
    }


    [RelayCommand]
    private void ClearKnownHosts()
    {
        try
        {
            var path = Path.Combine(SessionController.StateDirectory, "known_hosts");
            if (File.Exists(path))
                File.Delete(path);
            Main.RemoteSession.Status = Strings.TrustedFingerprintsCleared;
        }
        catch (IOException)
        {
            Main.RemoteSession.Status = Strings.CouldNotClearKnownHosts;
        }
        catch (UnauthorizedAccessException)
        {
            Main.RemoteSession.Status = Strings.CouldNotClearKnownHosts;
        }
    }

    [RelayCommand]
    private void ClearSavedPasswords()
    {
        Main.Settings.PasswordBlobs.Clear();
        SaveSettings();
        Main.RemoteSession.Status = Strings.AllSavedPasswordsCleared;
        Main.DeviceList.RefreshDeviceEntries();
    }
}
