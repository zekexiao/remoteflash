
namespace RemoteFlash.App.Services;

// Minimal SCM query used to prefer the installed service over a portable host.
// Querying is allowed for normal users; starting the service is not, so
// TryStart simply returns false without an elevation prompt and the caller
// falls back to the portable host.
public static class WindowsServiceInfo
{
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceStart = 0x0010;
    private const uint ServiceRunning = 0x00000004;
    private const uint ServiceStartPending = 0x00000002;
    private const int ErrorServiceAlreadyRunning = 1056;

    public static bool IsInstalled()
    {
        if (!OperatingSystem.IsWindows())
            return false;
        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero)
            return false;
        try
        {
            var service = OpenServiceW(scm, ServiceProtocol.ServiceName, ServiceQueryStatus);
            if (service == IntPtr.Zero)
                return false;
            CloseServiceHandle(service);
            return true;
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    public static bool IsRunning()
    {
        if (!OperatingSystem.IsWindows())
            return false;
        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero)
            return false;
        try
        {
            var service = OpenServiceW(scm, ServiceProtocol.ServiceName, ServiceQueryStatus);
            if (service == IntPtr.Zero)
                return false;
            try
            {
                var status = new ServiceStatus();
                if (!QueryServiceStatus(service, ref status))
                    return false;
                return status.CurrentState is ServiceRunning or ServiceStartPending;
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    public static bool TryStart()
    {
        if (!OperatingSystem.IsWindows())
            return false;
        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero)
            return false;
        try
        {
            var service = OpenServiceW(scm, ServiceProtocol.ServiceName, ServiceStart | ServiceQueryStatus);
            if (service == IntPtr.Zero)
                return false;
            try
            {
                if (StartServiceW(service, 0, IntPtr.Zero))
                    return true;
                return Marshal.GetLastWin32Error() == ErrorServiceAlreadyRunning;
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr scm, string serviceName, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(IntPtr service, ref ServiceStatus status);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceW(IntPtr service, uint argumentCount, IntPtr arguments);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
