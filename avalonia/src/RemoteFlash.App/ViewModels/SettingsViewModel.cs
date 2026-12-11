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
        _accountTimer.Tick += async (_, _) => await RefreshAccountTicketAsync();
        // The device policy is only polled while this computer controls others,
        // so a revoked permission ends the session instead of lingering until
        // the next connect attempt.
        _policyTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _policyTimer.Tick += async (_, _) => await RefreshDevicePolicyTickAsync();
    }

    public MainViewModel Main { get; }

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
    // One ticket per device, so several account sessions can each refresh
    // their own. Only the most recent one is persisted.
    private readonly Dictionary<string, (byte[] Bytes, long ExpiresAt)> _tickets = new(StringComparer.Ordinal);
    private string _lastTicketDevice = "";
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

    public bool ShowHostRegistration => Main.Sharing.CanShareHost && ShowAccountSection && AccountSignedIn;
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

    // Account control plane.
    [ObservableProperty] private string _accountEmail = "";
    [ObservableProperty] private string _accountPassword = "";
    [ObservableProperty] private string _accountStatus = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccountPlanLabel))]
    private string _accountPlan = "";
    public string AccountPlanLabel => AccountPlan switch
    {
        "free" => Strings.FreePlan,
        "pro" => Strings.ProPlan,
        _ => AccountPlan,
    };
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
    public bool IsLegacy => ConnectionMode == ServerMode.Legacy;

    // An enterprise server is joined with a registration link: the link only
    // carries a one-time token, and the server hands out the relay endpoint,
    // the account origin, the deployment identity and the control policy.
    public bool ShowJoinSection => IsEnterprise;
    public bool ShowRelayLinkInput => !IsEnterprise;
    public bool ShowRelayAddressInput => UseServer && !IsEnterprise;

    /// <summary>
    /// Whether this computer may remote other computers. The server decides
    /// through the device policy; signing in is still required on top of it.
    /// </summary>
    public bool CanControlOthers => !IsEnterprise || (ServerAllowControl && AccountSignedIn);

    public string ControlPolicyText => !IsEnterprise ? ""
        : !ServerAllowControl ? Strings.ControlPolicyControlledOnly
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
        { Mode: "enterprise", Account: true, AccountRequired: true, AccessKey: false, DeploymentId: { Length: > 0 } id }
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

    public bool ShowAccountSection => RelayEnabled &&
        (IsEnterprise || IsLegacy && (_capabilities is null || _capabilities.Account));
    public bool ShowRelayKey => UseServer &&
        (ConnectionMode == ServerMode.Forward || IsLegacy && RelayEnabled && (_capabilities is null || _capabilities.AccessKey));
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
            : _capabilities.Account
                ? Strings.TheServerSupportsAccounts
                : _capabilities.AccessKey
                    ? Strings.TheServerUsesAnAccessKey
                    : Strings.TheServerDoesNotRestrictAccess;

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
        OnPropertyChanged(nameof(IsLegacy));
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
        AccountSignedIn = UseServer && _accountToken.Length > 0;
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
        string.Equals(Main.Settings.AccountServerAddress, origin, StringComparison.OrdinalIgnoreCase) &&
        (profile.Mode != ServerMode.Legacy || Main.Settings.AccountDeploymentId.Length == 0);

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
        _ = RefreshDevicePolicyAsync();
    }

    internal void RefreshProxyRoute()
    {
        if (RelayEnabled)
            _ = RefreshCapabilitiesAsync();
    }

    internal void StartAccountRefresh() => _accountTimer.Start();

    internal void StopAccountRefresh() => _accountTimer.Stop();

    internal void StartPolicyRefresh() => _policyTimer.Start();

    internal void StopPolicyRefresh() => _policyTimer.Stop();

    private async Task RefreshDevicePolicyTickAsync()
    {
        if (Main.Sessions.Count == 0 || !IsEnterprise)
        {
            _policyTimer.Stop();
            return;
        }
        await RefreshDevicePolicyAsync();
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
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (version != _capabilityQuery)
                return;
            _enterpriseCheckFailure = failure;
            EnterpriseCheckError = checkError;
            if (capabilities is not null || !IsEnterprise)
                ApplyCapabilities(capabilities);
        });
    }

    private void ApplyCapabilities(MasterCapabilities? capabilities)
    {
        _capabilities = capabilities;
        OnPropertyChanged(nameof(DeploymentId));
        NotifyCapabilityChanged();
        if (AccountSignedIn &&
            (capabilities is { Account: false } || IsEnterprise && capabilities is not null &&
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
    /// account origin, the deployment identity and the control policy all come
    /// from the server, so nothing else is typed.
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
                ServerAllowControl = true;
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
            var claim = await _account.JoinClaimAsync(link.Origin, link.Token, hostKey, name);
            if (!await WriteHostCertificateAsync(claim.Cert, claim.DeviceId, claim.RefreshToken))
                return;

            ApplyJoinedServer(info);
            ServerAllowControl = claim.AllowControl;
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
        _capabilities = new MasterCapabilities(true, false, 3600, 600, "enterprise", info.DeploymentId,
            AccountRequired: true, IssuerKey: info.IssuerKey, Oidc: false, Relay: info.Relay,
            AccountOrigin: info.AccountOrigin);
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
        var status = await Main.Sharing.Hosting.ReadAccountStatusAsync();
        if (!status.Enrolled || status.RefreshToken.Length == 0)
            return;
        var hostKey = await Main.Sharing.Hosting.ReadHostPublicKeyAsync();
        if (hostKey is null)
            return;
        var origin = AccountServer;
        try
        {
            var policy = await _account.DevicePolicyAsync(origin, status.DeviceId, status.RefreshToken, hostKey);
            if (origin != AccountServer)
                return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                ServerAllowControl = policy.AllowControl;
                if (policy.Organization.Length > 0)
                    JoinedOrganization = policy.Organization;
                SaveSettings();
            });
            if (!policy.AllowControl)
                await EndOutboundSessionsAsync(Strings.ControlPolicyControlledOnly);
        }
        catch (AccountException)
        {
            // Keep the last known policy when the server cannot be reached.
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
        AccountSignedIn = UseServer && _accountToken.Length > 0;
        var ticketText = SecretStore.Unprotect(settings.AccountTicketBlob);
        _tickets.Clear();
        _lastTicketDevice = "";
        if (_accountToken.Length > 0 && !string.IsNullOrEmpty(ticketText) && settings.AccountTicketDevice.Length > 0)
        {
            try
            {
                _tickets[settings.AccountTicketDevice] =
                    (Convert.FromBase64String(ticketText), settings.AccountTicketExpiresAt);
                _lastTicketDevice = settings.AccountTicketDevice;
            }
            catch (FormatException)
            {
            }
        }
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
        {
            settings.AccountTokenBlob = ProtectSetting(_accountToken, settings.AccountTokenBlob);
            if (_tickets.TryGetValue(_lastTicketDevice, out var cached) && cached.Bytes.Length > 0)
            {
                // Ticket metadata must match the encrypted blob.
                var ticketBlob = SecretStore.Protect(Convert.ToBase64String(cached.Bytes));
                if (ticketBlob is not null)
                {
                    settings.AccountTicketBlob = ticketBlob;
                    settings.AccountTicketDevice = _lastTicketDevice;
                    settings.AccountTicketExpiresAt = cached.ExpiresAt;
                }
            }
            else
            {
                settings.AccountTicketBlob = "";
                settings.AccountTicketDevice = "";
                settings.AccountTicketExpiresAt = 0;
            }
        }
        settings.AccountHostName = AccountHostName.Trim();

        Main.DeviceList.ScopeLegacyRecords(settings.EffectiveServer);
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
            _lastServerMode = settings.LastServerMode is ServerMode.Enterprise or ServerMode.Legacy
                ? settings.LastServerMode : ServerMode.Forward;
            ConnectionMode = profile.Mode;
            RelayAddress = profile.Address;
            EnterpriseAccountOrigin = profile.AccountOrigin;
            _relayKeyScope = ConfiguredServer.CredentialScope;
            RelayKey = settings.ServerProfile is null && profile.Mode == ServerMode.Legacy
                ? SecretStore.Unprotect(settings.RelayKeyBlob) ?? ""
                : ReadScopedRelayKey(_relayKeyScope);
        }
        else
        {
            settings.ServerProfile = Server;
            settings.LastServerMode = _lastServerMode;
            if (_lastServerMode is ServerMode.Legacy or ServerMode.Forward)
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

    private bool CachedTicketValid(string deviceId) =>
        TicketValidFor(deviceId, 30);

    private bool TicketValidFor(string deviceId, long marginSeconds) =>
        _tickets.TryGetValue(deviceId, out var cached) && cached.Bytes.Length > 0 &&
        cached.ExpiresAt > DateTimeOffset.UtcNow.ToUnixTimeSeconds() + marginSeconds;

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

    internal async Task<(ManagedSessionGrant? Grant, EnterpriseFailure Failure)> GetManagedGrantAsync(
        string deviceId, byte[] controller, string sessionId)
    {
        var server = AccountServer;
        var deployment = DeploymentId;
        var principal = _accountToken;
        if (EnterpriseConnectionFailure is var readiness && readiness != EnterpriseFailure.None)
            return (null, readiness);
        bool IsCurrent() => server == AccountServer && deployment == DeploymentId && principal == _accountToken;
        try
        {
            var grant = await _account.SessionGrantAsync(server, principal, deviceId, controller, sessionId);
            return IsCurrent() ? (grant, EnterpriseFailure.None) : (null, EnterpriseFailure.SetupRequired);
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

    internal async Task<byte[]?> GetAccountTicketAsync(string deviceId, bool force)
    {
        if (!AccountSignedIn || _accountToken.Length == 0 || AccountServer.Trim().Length == 0 ||
            deviceId.Length != 9 || IsEnterprise &&
            (DeploymentId.Length == 0 || Main.Settings.AccountDeploymentId != DeploymentId))
            return null;
        if (!force && CachedTicketValid(deviceId))
            return _tickets[deviceId].Bytes;

        var server = AccountServer;
        var deployment = DeploymentId;
        var principal = _accountToken;
        bool IsCurrent() => server == AccountServer && deployment == DeploymentId && principal == _accountToken;
        try
        {
            var ticket = await _account.TicketAsync(server, principal, deviceId);
            if (!IsCurrent())
                return null;
            _tickets[deviceId] = (ticket.Bytes, ticket.ExpiresAt);
            _lastTicketDevice = deviceId;
            foreach (var session in Main.Sessions)
            {
                if (session.UsesAccountTicket &&
                    session.ActiveProfile is { } profile && profile.DeviceId == deviceId &&
                    profile.ServerMode == ConnectionMode && profile.Relay == Relay && profile.DeploymentId == deployment)
                    session.Session.SetAccountTicket(ticket.Bytes);
            }
            SaveSettings();
            return ticket.Bytes;
        }
        catch (Exception) when (!IsCurrent())
        {
            return null;
        }
        catch (AccountException error) when (error.Status is 403 or 404)
        {
            // This device is gone or no longer shared with the account: end its
            // sessions, but the account and sessions to other devices are fine.
            _tickets.Remove(deviceId);
            AccountStatus = error.Message;
            await EndAccountSessionAsync(error.Message, deviceId);
            return null;
        }
        catch (AccountException error) when (error.IsAuthorizationFailure)
        {
            ClearAccountCredentials();
            AccountSignedIn = false;
            AccountPlan = "";
            AccountStatus = Strings.AccountExpired;
            Main.Settings.AccountServerAddress = "";
            SaveSettings();
            await EndAccountSessionAsync(Strings.AccountExpiredSessionEnded);
            return null;
        }
        catch (Exception)
        {
            // The account server can be temporarily unreachable; a still-valid
            // cached ticket is enough to keep an established session alive.
            return CachedTicketValid(deviceId) ? _tickets[deviceId].Bytes : null;
        }
    }

    // Warm the ticket cache from the connect sheet, before the user commits.
    internal async Task PrefetchTicketAsync(string deviceId)
    {
        if (IsEnterprise || !AccountSignedIn || deviceId.Length != 9 || CachedTicketValid(deviceId))
            return;
        await GetAccountTicketAsync(deviceId, false);
    }

    private async Task RefreshAccountTicketAsync()
    {
        foreach (var session in Main.Sessions.ToArray())
            await session.RenewManagedLeaseAsync();
        var devices = Main.Sessions
            .Where(session => session.UsesAccountTicket &&
                session.ActiveProfile is { DeviceId.Length: > 0, ServerMode: ServerMode.Legacy })
            .Select(session => session.ActiveProfile!.DeviceId)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (devices.Count == 0)
            return;
        if (!AccountSignedIn)
        {
            // The token was cleared by another account call; an account-ticket
            // session must not keep running without a refreshable ticket.
            await EndAccountSessionAsync(Strings.AccountExpiredSessionEnded);
            return;
        }
        foreach (var deviceId in devices)
        {
            if (TicketValidFor(deviceId, 300))
                continue;
            var ticket = await GetAccountTicketAsync(deviceId, true);
            AccountStatus = ticket is null ? Strings.SessionTicketRefreshFailed : Strings.SessionTicketRefreshed;
        }
    }

    // A definitive 401/403/404 from a call that carries the account token means
    // the account is gone: drop the token and end an account-ticket session
    // instead of leaving it running without a refreshable ticket. Calls that
    // authenticate with something else (enrollment code, device refresh token)
    // must not go through here.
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
        _tickets.Clear();
        _lastTicketDevice = "";
    }

    private Task EndAccountSessionAsync(string error, string? deviceId = null,
        EnterpriseFailure failure = EnterpriseFailure.None)
    {
        var sessions = Main.Sessions.Where(session => session.UsesAccountTicket &&
            (deviceId is null || string.Equals(session.ActiveProfile?.DeviceId, deviceId, StringComparison.Ordinal)))
            .ToList();
        foreach (var session in sessions)
        {
            session.ManagedFailure = failure;
            session.Error = error;
        }
        return Task.WhenAll(sessions.Select(session => session.CloseSessionAsync(true)));
    }

    [RelayCommand]
    private Task LoginAccountAsync() => AuthenticateAccountAsync(
        () => _account.LoginAsync(AccountServer, AccountEmail, AccountPassword),
        Strings.SigningIn, Strings.SignedInWithPlan);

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

    [RelayCommand]
    private Task SignupAccountAsync() => AuthenticateAccountAsync(
        () => _account.SignupAsync(AccountServer, AccountEmail, AccountPassword),
        Strings.CreatingAccount, Strings.AccountCreated);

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
            AccountPassword = "";
            AccountBusy = false;
        }
    }

    [RelayCommand]
    private async Task LogoutAccountAsync()
    {
        if (AccountBusy)
            return;
        AccountBusy = true;
        try
        {
            try
            {
                await _account.LogoutAsync(AccountServer, _accountToken);
            }
            catch (AccountException)
            {
                // Local state is cleared even when the server is unreachable.
            }
            ClearAccountCredentials();
            AccountSignedIn = false;
            AccountPlan = "";
            Main.DeviceList.AccountDevices.Clear();
            AccountStatus = Strings.SignedOut;
            Main.Settings.AccountServerAddress = "";
            SaveSettings();
            await EndAccountSessionAsync(Strings.SignedOutSessionEnded);
        }
        finally
        {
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
        if (!_hostEnrollment.Enrolled)
        {
            AccountHostRegistrationText = Strings.ThisComputerIsNotEnrolled;
            return;
        }
        var expiry = _hostEnrollment.CertExpiresAt > 0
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
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _hostEnrollment = status;
            UpdateAccountHostRegistrationText();
            if (!status.Enrolled && !string.IsNullOrEmpty(error))
                AccountHostRegistrationText = Strings.Format(Strings.ReadEnrollmentStatusFailed, error);
        });
        return string.IsNullOrEmpty(error);
    }

    [RelayCommand]
    private Task RegisterHostAsync() => RunHostEnrollmentAsync(async () =>
    {
        if (!AccountSignedIn || _accountToken.Length == 0)
        {
            AccountStatus = Strings.SignInToYourAccountFirst;
            return;
        }
        await RefreshHostEnrollmentAsync();
        if (_hostEnrollment.Enrolled)
        {
            AccountStatus = Strings.AlreadyEnrolled;
            return;
        }
        var name = AccountHostName.Trim();
        if (name.Length is 0 or > 64)
        {
            AccountStatus = Strings.DeviceNameLength;
            return;
        }
        AccountStatus = Strings.ReadingHostIdentity;
        var hostKey = await Main.Sharing.Hosting.ReadHostPublicKeyAsync(initialize: IsEnterprise);
        if (hostKey is null)
        {
            AccountStatus = Main.Sharing.Hosting.LastError ?? Strings.ReadHostIdentityStartSharing;
            return;
        }

        var origin = AccountServer;
        var deployment = DeploymentId;
        if (IsEnterprise && (deployment.Length == 0 || EnterpriseIssuerKey.Length == 0))
        {
            AccountStatus = Strings.ServerProfileMismatch;
            return;
        }
        AccountStatus = Strings.CreatingDeviceEnrollmentCode;
        var enrollment = await _account.CreateEnrollmentAsync(origin, _accountToken, name);
        AccountStatus = Strings.RequestingDeviceCertificate;
        var claim = await _account.ClaimAsync(origin, enrollment.Code, hostKey, "");
        if (origin != AccountServer || deployment != DeploymentId)
            return;
        if (!await WriteHostCertificateAsync(claim.Cert, claim.DeviceId, claim.RefreshToken))
            return;

        Main.Settings.HostEnrollmentDeploymentId = deployment;
        SaveHostEnrollment(new(claim.DeviceId, claim.CertExpiresAt, claim.RefreshToken));
        await RefreshAccountDevicesAsync();
        AccountStatus = Strings.Format(Strings.ComputerEnrolled, claim.DeviceId);
        RestartSharingAfterEnrollment(Strings.CertificateUpdatedRestarting, Strings.CertificateWrittenPending);
    });

    internal static bool EnrollmentMatchesServer(ServerMode mode, string enrolled, string current) => mode switch
    {
        ServerMode.Enterprise => current.Length > 0 && enrolled == current,
        ServerMode.Legacy => enrolled.Length == 0,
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
        if (!AccountSignedIn)
        {
            AccountStatus = Strings.SignInToYourAccountFirst;
            return;
        }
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


    public async Task ShareAccountDeviceAsync(AccountDevice device, string email, string permission)
    {
        if (!IsLegacy)
            return;
        if (!AccountSignedIn)
        {
            AccountStatus = Strings.SignInToYourAccountFirst;
            Main.DeviceList.Notice = AccountStatus;
            return;
        }
        try
        {
            await _account.ShareDeviceAsync(AccountServer, _accountToken, device.DeviceId, email, permission);
            AccountStatus = Strings.Format(Strings.DeviceSharedWith, device.DeviceId, email);
        }
        catch (AccountException error)
        {
            await HandleAccountAuthFailureAsync(error);
        }
        Main.DeviceList.Notice = AccountStatus;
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
