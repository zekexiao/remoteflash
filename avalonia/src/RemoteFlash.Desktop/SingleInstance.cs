using System.IO.Pipes;
using System.Text;

namespace RemoteFlash.Desktop;

// One control center per user. A second launch forwards "activate" to the
// first instance over a named pipe and exits. On Windows the installer and
// uninstaller signal QuitEventName to ask the running client to exit, then wait
// for MutexName to disappear (tools/installer/remoteflash.iss).
public static class SingleInstance
{
    private const string MutexName = @"Local\remoteflash-avalonia";
    private const string QuitEventName = @"Local\remoteflash-avalonia-quit";
    private static readonly string PipeName = OperatingSystem.IsLinux()
        ? Path.Combine(LinuxRuntimeDir(), "activate.sock")
        : "remoteflash-avalonia-activate";
    private static Mutex? _mutex;
    private static FileStream? _lock;

    // .NET scopes Local\ mutexes to the POSIX session and puts relative pipe
    // names under /tmp, so on Linux a per-user flock and a socket in the
    // user's runtime directory give the same one-per-user semantics.
    private static string LinuxRuntimeDir()
    {
        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        var dir = string.IsNullOrEmpty(runtime)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "remoteflash")
            : Path.Combine(runtime, "remoteflash");
        Directory.CreateDirectory(dir);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return dir;
    }

    public static bool TryAcquire()
    {
        if (OperatingSystem.IsLinux())
        {
            try
            {
                _lock = new FileStream(Path.Combine(LinuxRuntimeDir(), "avalonia.lock"), FileMode.OpenOrCreate,
                                       FileAccess.ReadWrite, FileShare.None);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }

        _mutex = new Mutex(initiallyOwned: false, MutexName);
        try
        {
            if (_mutex.WaitOne(0))
                return true;
        }
        catch (AbandonedMutexException)
        {
            // Previous owner crashed; the wait still acquired the mutex.
            return true;
        }
        return false;
    }

    public static bool SignalExisting()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(800);
            using var writer = new StreamWriter(client, Encoding.UTF8);
            writer.Write("activate");
            writer.Flush();
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    public static void StartServer(Action onActivate)
    {
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(
                        PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync().ConfigureAwait(false);
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    _ = await reader.ReadToEndAsync().ConfigureAwait(false);
                    onActivate();
                }
                catch (IOException)
                {
                    await Task.Delay(500).ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
            }
        });
    }

    public static void StartQuitListener(Action onQuit)
    {
        if (!OperatingSystem.IsWindows())
            return;
        EventWaitHandle quit;
        try
        {
            quit = new EventWaitHandle(false, EventResetMode.AutoReset, QuitEventName);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            return;
        }
        var thread = new Thread(() =>
        {
            quit.WaitOne();
            onQuit();
        })
        {
            IsBackground = true,
            Name = "remoteflash-quit",
        };
        thread.Start();
    }
}
