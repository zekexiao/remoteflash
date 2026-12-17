namespace RemoteFlash.Native;

// Thin, non-throwing bridge to the native client logger. Initialization reports
// whether the native file sink owns the log; once it does, Write is a
// best-effort handoff whose result does not imply file persistence (the native
// logger degrades internally). The desktop UI uses its own managed writer only
// when initialization says the native sink is unavailable.
public static class NativeClientLog
{
    public static bool Initialize(string directory)
    {
        if (string.IsNullOrEmpty(directory))
            return false;
        try
        {
            return NativeMethods.rf_init_logging(directory) != 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static void Write(int level, string message)
    {
        try
        {
            NativeMethods.rf_write_log(level, message);
        }
        catch (Exception)
        {
        }
    }

    public static void Shutdown()
    {
        try
        {
            NativeMethods.rf_shutdown_logging();
        }
        catch (Exception)
        {
        }
    }
}
