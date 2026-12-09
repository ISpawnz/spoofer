using System.ComponentModel;
using System.Runtime.InteropServices;

namespace SpooferGui;

internal enum DriverState
{
    NotInstalled,
    Stopped,
    Running,
    Pending,
    Unknown
}

/// <summary>
/// Minimal service control manager client for a legacy (non-PnP) kernel
/// driver: install, start, stop, delete and query.
/// </summary>
internal static class DriverService
{
    private const uint ScManagerAllAccess = 0xF003F;
    private const uint ServiceAllAccess = 0xF01FF;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceStart = 0x0010;
    private const uint ServiceStop = 0x0020;

    private const uint ServiceKernelDriver = 0x00000001;
    private const uint ServiceDemandStart = 0x00000003;
    private const uint ServiceErrorControlNormal = 0x00000001;
    private const uint ServiceControlStop = 0x00000001;

    private const int ErrorServiceAlreadyRunning = 1056;
    private const int ErrorServiceDoesNotExist = 1060;
    private const int ErrorServiceNotActive = 1062;
    private const int ErrorServiceMarkedForDelete = 1072;

    private const uint StateStopped = 0x00000001;
    private const uint StateStartPending = 0x00000002;
    private const uint StateStopPending = 0x00000003;
    private const uint StateRunning = 0x00000004;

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

    [DllImport("advapi32.dll", EntryPoint = "OpenSCManagerW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManager(string? machineName, string? databaseName, uint access);

    [DllImport("advapi32.dll", EntryPoint = "OpenServiceW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenService(IntPtr manager, string serviceName, uint access);

    [DllImport("advapi32.dll", EntryPoint = "CreateServiceW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateService(
        IntPtr manager,
        string serviceName,
        string displayName,
        uint access,
        uint serviceType,
        uint startType,
        uint errorControl,
        string binaryPath,
        string? loadOrderGroup,
        IntPtr tagId,
        string? dependencies,
        string? accountName,
        string? password);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool StartService(IntPtr service, uint argumentCount, IntPtr arguments);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ControlService(IntPtr service, uint control, ref ServiceStatus status);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr service, ref ServiceStatus status);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DeleteService(IntPtr service);

    public static DriverState GetState(string serviceName)
    {
        var manager = OpenScm();
        try
        {
            var service = OpenService(manager, serviceName, ServiceQueryStatus);
            if (service == IntPtr.Zero)
            {
                var error = Marshal.GetLastWin32Error();
                if (error == ErrorServiceDoesNotExist)
                    return DriverState.NotInstalled;

                throw new Win32Exception(error, "OpenService");
            }

            try
            {
                var status = new ServiceStatus();
                if (!QueryServiceStatus(service, ref status))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "QueryServiceStatus");

                return status.CurrentState switch
                {
                    StateStopped => DriverState.Stopped,
                    StateRunning => DriverState.Running,
                    StateStartPending or StateStopPending => DriverState.Pending,
                    _ => DriverState.Unknown
                };
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }

    public static void Install(string serviceName, string driverPath)
    {
        for (var attempt = 0; ; attempt++)
        {
            var manager = OpenScm();
            try
            {
                var service = CreateService(
                    manager,
                    serviceName,
                    "Storage Serial Spoofer",
                    ServiceAllAccess,
                    ServiceKernelDriver,
                    ServiceDemandStart,
                    ServiceErrorControlNormal,
                    driverPath,
                    null,
                    IntPtr.Zero,
                    null,
                    null,
                    null);

                if (service != IntPtr.Zero)
                {
                    CloseServiceHandle(service);
                    return;
                }

                var error = Marshal.GetLastWin32Error();
                if (error == ErrorServiceMarkedForDelete && attempt < 20)
                {
                    Thread.Sleep(250);
                    continue;
                }

                throw new Win32Exception(error, "CreateService");
            }
            finally
            {
                CloseServiceHandle(manager);
            }
        }
    }

    public static void Start(string serviceName)
    {
        var manager = OpenScm();
        try
        {
            var service = OpenService(manager, serviceName, ServiceStart | ServiceQueryStatus);
            if (service == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "OpenService");

            try
            {
                if (!StartService(service, 0, IntPtr.Zero))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error != ErrorServiceAlreadyRunning)
                        throw new Win32Exception(error, "StartService (o driver está assinado e com test signing ativo?)");
                }
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }

    public static void Stop(string serviceName)
    {
        var manager = OpenScm();
        try
        {
            var service = OpenService(manager, serviceName, ServiceStart | ServiceStop | ServiceQueryStatus);
            if (service == IntPtr.Zero)
            {
                var error = Marshal.GetLastWin32Error();
                if (error == ErrorServiceDoesNotExist)
                    return;

                throw new Win32Exception(error, "OpenService");
            }

            try
            {
                var status = new ServiceStatus();
                if (!ControlService(service, ServiceControlStop, ref status))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error != ErrorServiceNotActive && error != ErrorServiceDoesNotExist)
                        throw new Win32Exception(error, "ControlService");
                }
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }

    public static void Remove(string serviceName)
    {
        var state = GetState(serviceName);
        if (state == DriverState.NotInstalled)
            return;

        Stop(serviceName);
        WaitForState(serviceName, DriverState.Stopped, 5000);

        var manager = OpenScm();
        try
        {
            var service = OpenService(manager, serviceName, 0x00010000 /* DELETE */);
            if (service == IntPtr.Zero)
            {
                var error = Marshal.GetLastWin32Error();
                if (error == ErrorServiceDoesNotExist)
                    return;

                throw new Win32Exception(error, "OpenService");
            }

            try
            {
                if (!DeleteService(service))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error != ErrorServiceDoesNotExist)
                        throw new Win32Exception(error, "DeleteService");
                }
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(manager);
        }

        WaitForState(serviceName, DriverState.NotInstalled, 5000);
    }

    public static bool WaitForState(string serviceName, DriverState desired, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (GetState(serviceName) == desired)
                return true;

            Thread.Sleep(100);
        }

        return GetState(serviceName) == desired;
    }

    private static IntPtr OpenScm()
    {
        var manager = OpenSCManager(null, null, ScManagerAllAccess);
        if (manager == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(),
                "OpenSCManager (execute como administrador)");
        }

        return manager;
    }
}
