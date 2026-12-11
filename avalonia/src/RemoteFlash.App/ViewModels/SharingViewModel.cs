using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QRCoder;
using RemoteFlash.App.Services;
using RemoteFlash.Native;

namespace RemoteFlash.App.ViewModels;

public sealed partial class SharingViewModel : ObservableObject, IDisposable
{
    internal SharingViewModel(MainViewModel main) => Main = main;

    public MainViewModel Main { get; }

    internal void StartMonitoring()
    {
        HostStatus = Hosting.Available
            ? HostManager.ServiceInstalled
                ? HostManager.ServiceRunning ? Strings.BackgroundServiceIsReady : Strings.BackgroundServiceInstalled
                : Strings.BackgroundHostIsNotRunning
            : Strings.WindowsHostMissing;
        Hosting.HostEvent += OnHostEvent;
        Hosting.RunningChanged += running => Dispatcher.UIThread.Post(() =>
        {
            ShareRunning = running;
            if (!running)
            {
                SharePassword = "";
                ConnectedClients = 0;
                _streaming = false;
            }
        });
    }

    public void Dispose()
    {
        ShareQr?.Dispose();
        ShareQr = null;
        Hosting.HostEvent -= OnHostEvent;
        Hosting.Dispose();
    }

    private bool _streaming;
    public HostManager Hosting { get; } = new();
    public bool CanShareHost => OperatingSystem.IsWindows() || OperatingSystem.IsLinux();

    [ObservableProperty, NotifyPropertyChangedFor(nameof(LocalConnectionStatus))]
    private bool _shareRunning;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(LocalConnectionStatus))]
    private bool _clientConnected;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(LocalConnectionStatus))]
    private int _connectedClients;
    [ObservableProperty] private string _sharePassword = "";
    [ObservableProperty] private string _hostDeviceId = "";
    [ObservableProperty] private string _hostFingerprint = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(LocalConnectionStatus))]
    private string _hostStatus = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(LocalConnectionStatus))]
    private string _shareError = "";
    [ObservableProperty] private string _localAddresses = "";
    [ObservableProperty] private string _shareLink = "";
    [ObservableProperty] private Bitmap? _shareQr;

    [ObservableProperty] private string _hostPortText = "47800";
    [ObservableProperty] private string _hostMonitorText = "0";
    [ObservableProperty] private bool _hostAdaptive = true;
    [ObservableProperty] private bool _hostForceRelay;
    [ObservableProperty] private bool _tempPasswordDaily;
    [ObservableProperty] private string _permanentPassword = "";

    public ConnectionStatus LocalConnectionStatus => new(
        !ShareRunning ? Strings.NotSharingThisComputer
            : ClientConnected ? (ConnectedClients > 1 ? Strings.Format(Strings.ConnectedClientCount, ConnectedClients) : Strings.ClientConnected)
            : Strings.LocalSharing,
        ShareError.Length > 0 ? ShareError
            : ClientConnected && (HostStatus == Strings.ClientConnected || HostStatus == Strings.Format(Strings.ConnectedClientCount, ConnectedClients))
                ? ""
                : HostStatus,
        ShareError.Length > 0 ? ConnectionPhase.Error :
        !ShareRunning ? ConnectionPhase.Idle :
        ClientConnected ? ConnectionPhase.Connected : ConnectionPhase.Pending);

    partial void OnShareRunningChanged(bool value)
    {
        if (!value)
        {
            ClientConnected = false;
            ConnectedClients = 0;
            _streaming = false;
        }
    }

    [RelayCommand]
    private async Task StartShareAsync()
    {
        if (!TrySaveHostSettings(out var config))
            return;
        ShareRunning = true;
        HostStatus = Strings.StartingBackgroundHost;
        var ok = await Task.Run(() => Hosting.Start(config, PermanentPassword));
        if (!ok)
        {
            ShareRunning = false;
            ShareError = Hosting.LastError ?? Strings.BackgroundHostFailedToStart;
            HostStatus = Strings.BackgroundHostFailedToStart;
        }
    }

    [RelayCommand]
    private async Task StopShareAsync()
    {
        await Task.Run(Hosting.Stop);
        ShareRunning = false;
        SharePassword = "";
        ShareError = "";
        HostStatus = Strings.BackgroundHostIsNotRunning;
    }

    [RelayCommand]
    private void RotatePassword()
    {
        Hosting.RotatePassword();
        HostStatus = Strings.RotatingTemporaryPassword;
    }

    [RelayCommand]
    private void ApplyPermanentPassword()
    {
        if (PermanentPassword.Length is > 0 and (< 4 or > 32))
        {
            ShareError = Strings.PermanentPasswordLength;
            return;
        }
        ShareError = "";
        Hosting.SetPermanentPassword(PermanentPassword);
        HostStatus = PermanentPassword.Length == 0 ? Strings.PermanentPasswordCleared : Strings.PermanentPasswordUpdated;
    }

    [RelayCommand]
    private void BuildShareLink()
    {
        var relay = Main.Preferences.Relay;
        var mode = relay.Length > 0 ? Main.Preferences.ConnectionMode : ServerMode.DirectIp;
        var host = "";
        if (!int.TryParse(HostPortText, out var port) || port is < 1 or > 65535)
            port = 47800;

        if (mode == ServerMode.DirectIp)
        {
            // No device ID or relay: share the LAN address so the other side
            // can connect by IP. The first address is the same one the host
            // card shows.
            host = LocalAddresses.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            if (host.Length == 0)
            {
                ShareLink = "";
                ShareQr?.Dispose();
                ShareQr = null;
                HostStatus = Strings.NoLocalAddressForLink;
                return;
            }
        }

        var id = relay.Length > 0 && ConnectionTarget.ValidDeviceId(HostDeviceId.Trim()) ? HostDeviceId.Trim() : "";
        ShareLink = new ShareLink(mode, host, port, id, relay, Main.Preferences.Server.AccountOrigin).Format();
        ShareQr?.Dispose();
        ShareQr = CreateQr(ShareLink);
        HostStatus = Strings.ShareLinkGenerated;
    }

    private static Bitmap? CreateQr(string text)
    {
        try
        {
            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
            var png = new PngByteQRCode(data).GetGraphic(8);
            using var stream = new MemoryStream(png);
            return new Bitmap(stream);
        }
        catch (Exception)
        {
            return null;
        }
    }

    [RelayCommand]
    private async Task ApplyHostSettingsAsync()
    {
        if (!TrySaveHostSettings(out var config))
            return;
        if (ShareRunning)
        {
            var ok = await Task.Run(() => Hosting.Start(config, PermanentPassword));
            if (!ok)
            {
                ShareError = Hosting.LastError ?? Strings.BackgroundHostFailedToStart;
                ShareRunning = false;
            }
        }
        else
        {
            HostStatus = Strings.SettingsSaved;
        }
        if (ShareRunning)
            Hosting.SetTempPasswordMode(TempPasswordDaily ? 1 : 0);
    }

    private bool TrySaveHostSettings(out HostConfig config)
    {
        ShareError = "";
        if (!TryBuildHostConfig(out config, out var error))
        {
            ShareError = error;
            return false;
        }
        Main.Preferences.SaveSettings();
        return true;
    }

    private bool TryBuildHostConfig(out HostConfig config, out string error)
    {
        config = null!;
        error = "";
        if (!int.TryParse(HostPortText, out var port) || port is < 1 or > 65535)
        {
            error = Strings.InvalidHostPort;
            return false;
        }
        if (!int.TryParse(HostMonitorText, out var monitor) || monitor < 0)
        {
            error = Strings.InvalidMonitorIndex;
            return false;
        }
        if (PermanentPassword.Length is > 0 and (< 4 or > 32))
        {
            error = Strings.PermanentPasswordLength;
            return false;
        }
        var preferences = Main.Preferences;
        var relayEnabled = preferences.RelayEnabled;
        if (preferences.UseServer && !relayEnabled)
        {
            error = Strings.CheckRelayAddress;
            return false;
        }
        var relay = relayEnabled ? preferences.Relay : "";
        var relayKey = preferences.ConnectionMode == ServerMode.Forward
            ? preferences.RelayKey.Trim() : "";
        if (preferences.ConnectionMode == ServerMode.Forward && relayKey.Length == 0)
        {
            error = Strings.ForwardAccessKeyRequired;
            return false;
        }
        if (preferences.IsEnterprise && !preferences.HasEnterpriseEnrollment)
        {
            error = Strings.EnterpriseEnrollmentRequired;
            return false;
        }
        if (relayKey.Any(char.IsWhiteSpace))
        {
            error = Strings.RelayKeySpacesInServiceMode;
            return false;
        }
        // 0 / "auto" mean "no host override": the host follows the display and
        // its encoder, while each client sends its own media requirement.
        config = new HostConfig(port, 0, 0, "auto", "auto", monitor, HostAdaptive, relay,
                                relayKey, relayEnabled && HostForceRelay, TempPasswordDaily ? 1 : 0,
                                preferences.ConnectionMode, preferences.EnterpriseIssuerKey,
                                preferences.IsEnterprise ? preferences.DeploymentId : "");
        return true;
    }

    private void OnHostEvent(string name, string value)
    {
        Dispatcher.UIThread.Post(() =>
        {
            switch (name)
            {
            case "password":
                SharePassword = value;
                break;
            case "device-id":
                HostDeviceId = value;
                break;
            case "host-fingerprint":
                HostFingerprint = value;
                break;
            case "relay":
                switch (value)
                {
                case "registering":
                    HostStatus = Strings.ConnectingToRelay;
                    break;
                case "registered":
                    HostStatus = Strings.ConnectedToRelay;
                    break;
                case "unauthorized":
                    HostStatus = Strings.RelayRejectedCredentials;
                    break;
                case "id-mismatch":
                    HostStatus = Strings.DeviceIdAlreadyBound;
                    break;
                }
                break;
            case "clients":
                if (int.TryParse(value, out var count) && count >= 0)
                {
                    ConnectedClients = count;
                    ClientConnected = count > 0;
                    if (count == 0)
                    {
                        _streaming = false;
                        HostStatus = Strings.WaitingForClients;
                    }
                    else
                        HostStatus = ClientStatus(_streaming, count);
                }
                break;
            case "state":
                if (value == "listening")
                {
                    ConnectedClients = 0;
                    _streaming = false;
                    ClientConnected = false;
                }
                else if (value == "capturing")
                {
                    ClientConnected = false;
                }
                else if (value == "connected")
                {
                    ClientConnected = true;
                }
                else if (value == "streaming")
                {
                    _streaming = true;
                    ClientConnected = true;
                }
                HostStatus = value switch
                {
                    "capturing" => Strings.InitializingScreenCapture,
                    "listening" => Strings.WaitingForClients,
                    "connected" => ClientStatus(false, ConnectedClients),
                    "streaming" => ClientStatus(true, ConnectedClients),
                    _ => HostStatus,
                };
                break;
            case "service":
                HandleServiceEvent(value);
                break;
            }
        });
    }

    private static string ClientStatus(bool streaming, int clients) => streaming
        ? clients > 1 ? Strings.Format(Strings.StreamingClientCount, clients) : Strings.Streaming
        : clients > 1 ? Strings.Format(Strings.ConnectedClientCount, clients) : Strings.ClientConnected;

    private void HandleServiceEvent(string value)
    {
        if (value is "starting" or "waiting-session")
        {
            ShareRunning = true;
            ClientConnected = false;
            ConnectedClients = 0;
            _streaming = false;
            ShareError = "";
            HostStatus = value == "starting" ? Strings.StartingBackgroundHost : Strings.WaitingForConsoleLogin;
        }
        else if (value == "running")
        {
            ShareRunning = true;
            ShareError = "";
            HostStatus = Strings.BackgroundHostStarted;
        }
        else if (value == "elevated")
        {
            ShareError = "";
            if (!ShareRunning)
                HostStatus = Strings.StartingHostWithElevation;
        }
        else if (value == "stopped" || value.StartsWith("exited ", StringComparison.Ordinal))
        {
            ShareRunning = false;
            SharePassword = "";
            if (value == "stopped")
                HostStatus = Strings.BackgroundHostIsNotRunning;
            else
            {
                ShareError = Strings.BackgroundHostRestarting;
                HostStatus = Strings.BackgroundHostRestarting;
            }
        }
        else if (value.StartsWith("failed ", StringComparison.Ordinal))
        {
            ShareRunning = false;
            ShareError = value[7..];
            HostStatus = Strings.BackgroundHostFailedToStart;
        }
        else if (value.StartsWith("error ", StringComparison.Ordinal))
        {
            var error = value[6..];
            ShareError = error switch
            {
                "elevation-required" => Strings.ServiceElevationRequired,
                "invalid-start" => Strings.InvalidSharingArguments,
                "invalid-password" => Strings.PermanentPasswordLength,
                _ => error,
            };
            if (error == "elevation-required")
                HostStatus = Strings.WaitingForAdministratorApproval;
        }
    }

    internal static string GetLocalAddresses()
    {
        try
        {
            var addresses = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
                .Select(a => a.ToString())
                .Distinct()
                .OrderBy(a => a.StartsWith("100.", StringComparison.Ordinal) ? 0
                    : a.StartsWith("10.", StringComparison.Ordinal) || a.StartsWith("192.168.", StringComparison.Ordinal)
                        ? 1
                        : 2)
                .ThenBy(a => a);
            return string.Join("  ", addresses);
        }
        catch (NetworkInformationException)
        {
            return "";
        }
    }
}
