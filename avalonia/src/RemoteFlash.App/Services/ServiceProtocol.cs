using System.Globalization;

namespace RemoteFlash.App.Services;

// Mirrors host/common/service_protocol.h. The service parses one
// newline-delimited "start ..." command, so every value has to stay on one
// token: a whitespace-containing relay address or key would silently shift the
// remaining fields. SerializeStart returns null instead of producing a line the
// service would reject.
public static class ServiceProtocol
{
    public const string ServiceName = "remoteflash";
    public const string PipeName = "remoteflash-service";
    public const string ElevatedStartSwitch = "--service-elevate-start";
    public const string MissingStartParameters = "helper-missing-start-parameters";
    public const string CannotConnectToBackgroundService = "helper-cannot-connect";
    public const string CannotSendStartCommand = "helper-cannot-send-start";

    public static string? SerializeStart(HostConfig config)
    {
        if (HasWhitespace(config.Codec) || HasWhitespace(config.Chroma) || HasWhitespace(config.Relay) ||
            HasWhitespace(config.RelayKey) || HasWhitespace(config.IssuerKey) || HasWhitespace(config.DeploymentId))
            return null;

        // The host knows three server modes and its own default is direct-ip.
        // The line must never name a mode it no longer accepts.
        var mode = config.ModeArgument;
        if (mode is not ("direct-ip" or "forward" or "enterprise"))
            return null;

        return string.Create(CultureInfo.InvariantCulture,
            $"start port={config.Port} fps={config.Fps} bitrate={config.BitrateMbps} codec={config.Codec} chroma={config.Chroma} monitor={config.Monitor} adaptive={(config.Adaptive ? 1 : 0)} relay={config.Relay} relayKey={config.RelayKey} forceRelay={(config.ForceRelay ? 1 : 0)} tempmode={config.TempPasswordMode} serverMode={mode} issuerKey={config.IssuerKey}") +
            (config.DeploymentId.Length == 0 ? "" : $" deploymentId={config.DeploymentId}");
    }

    private static bool HasWhitespace(string value) => value.Any(char.IsWhiteSpace);
}
