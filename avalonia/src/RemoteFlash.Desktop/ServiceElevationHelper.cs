using System.Text;

namespace RemoteFlash.Desktop;

// Elevated one-shot helper. The service refuses to launch the SYSTEM host for a
// non-elevated control center, so the control center re-runs this executable
// through UAC with a temporary start file. The helper connects, sends the same
// "start ..." line and exits; the normal control-center connection stays open,
// which is what keeps the service from stopping the host again.
internal static class ServiceElevationHelper
{
    public static bool TryRun(string[] args)
    {
        if (args.Length == 0 || args[0] != ServiceProtocol.ElevatedStartSwitch)
            return false;

        var startFile = args.Length > 1 ? args[1] : "";
        var resultFile = args.Length > 2 ? args[2] : "";
        var message = "ok";

        try
        {
            if (!File.Exists(startFile))
            {
                message = "error " + ServiceProtocol.MissingStartParameters;
            }
            else
            {
                var line = File.ReadAllText(startFile, Encoding.UTF8).TrimEnd('\r', '\n');
                using var pipe = ServicePipe.TryConnect(3000);
                if (pipe is null)
                {
                    message = "error " + ServiceProtocol.CannotConnectToBackgroundService;
                }
                else
                {
                    var error = "";
                    var sent = 0;
                    using var done = new ManualResetEventSlim();
                    pipe.LineReceived += received =>
                    {
                        if (Volatile.Read(ref sent) == 0 ||
                            !received.StartsWith("@event service ", StringComparison.Ordinal))
                            return;
                        var value = received["@event service ".Length..];
                        if (value.StartsWith("error ", StringComparison.Ordinal))
                        {
                            error = value[6..];
                            done.Set();
                        }
                        else if (value.StartsWith("failed ", StringComparison.Ordinal))
                        {
                            error = value[7..];
                            done.Set();
                        }
                    };
                    pipe.StartReading();
                    if (!pipe.TryWriteLine(line))
                    {
                        message = "error " + ServiceProtocol.CannotSendStartCommand;
                    }
                    else
                    {
                        Volatile.Write(ref sent, 1);
                        done.Wait(TimeSpan.FromSeconds(2));
                        if (error.Length > 0)
                            message = "error " + error;
                    }
                }
            }
        }
        catch (Exception exception)
        {
            message = "error " + exception.Message;
        }

        if (!string.IsNullOrEmpty(resultFile))
        {
            try
            {
                File.WriteAllText(resultFile, message, new UTF8Encoding(false));
            }
            catch (Exception)
            {
                // The parent falls back to the exit code when the result file
                // cannot be written.
            }
        }

        Environment.ExitCode = message.StartsWith("ok", StringComparison.Ordinal) ? 0 : 1;
        return true;
    }
}
