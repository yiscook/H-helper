using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace HHelper.Core;

/// <summary>内核驱动服务的登记与启动, 经服务控制管理器完成, 只有管理员能做。</summary>
internal static class KernelDriver
{
    private const string ServicesKey = @"SYSTEM\CurrentControlSet\Services";

    private const uint ScManagerConnect = 0x0001, ScManagerCreateService = 0x0002;
    private const uint ServiceChangeConfig = 0x0002, ServiceQueryStatus = 0x0004, ServiceStart = 0x0010;
    private const uint KernelDriverType = 0x00000001, DemandStart = 0x00000003, ErrorNormal = 0x00000001;
    /// <summary>SERVICE_NO_CHANGE: 服务登记过时只改映像路径, 启动类型等保持原样。</summary>
    private const uint NoChange = 0xFFFFFFFF;
    private const uint StateRunning = 0x00000004;
    private const int ErrorServiceAlreadyRunning = 1056;

    /// <summary>内核驱动的映像路径在注册表里写成 NT 命名空间里的路径。</summary>
    private const string NtPathPrefix = @"\??\";

    /// <summary>服务登记的驱动文件; 这个服务没有登记时为 null。</summary>
    public static string? ImageFile(string name)
    {
        using var key = Registry.LocalMachine.OpenSubKey(ServicesKey + @"\" + name);
        if (key?.GetValue("ImagePath") is not string imagePath)
            return null;
        var path = Environment.ExpandEnvironmentVariables(imagePath.Trim().Trim('"'));
        if (path.StartsWith(NtPathPrefix, StringComparison.OrdinalIgnoreCase))
            return path[NtPathPrefix.Length..];
        // 不带盘符的写法相对 Windows 目录, 如 System32\drivers\x.sys
        return path.Contains(':')
            ? path
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), path.Replace(@"\SystemRoot", string.Empty, StringComparison.OrdinalIgnoreCase).TrimStart('\\'));
    }

    /// <summary>登记驱动文件。服务已经登记过时只改映像路径。</summary>
    public static void Register(string name, string file)
    {
        WithManager(ScManagerConnect | ScManagerCreateService, manager =>
        {
            var imagePath = NtPathPrefix + file;
            var service = OpenServiceW(manager, name, ServiceChangeConfig);
            var created = service == IntPtr.Zero;
            if (created)
                service = CreateServiceW(manager, name, name, ServiceStart, KernelDriverType, DemandStart, ErrorNormal, imagePath, null, IntPtr.Zero, null, null, null);
            if (service == IntPtr.Zero)
                throw Failure("登记驱动服务", name);
            try
            {
                if (!created && !ChangeServiceConfigW(service, NoChange, NoChange, NoChange, imagePath, null, IntPtr.Zero, null, null, null, null))
                    throw Failure("改写驱动服务的映像路径", name);
            }
            finally
            {
                CloseServiceHandle(service);
            }
        });
    }

    public static bool IsRunning(string name) =>
        WithService(name, ServiceQueryStatus, service =>
        {
            if (!QueryServiceStatus(service, out var status))
                throw Failure("查询驱动服务的状态", name);
            return status.CurrentState == StateRunning;
        });

    public static void Start(string name) =>
        WithService(name, ServiceStart, service =>
        {
            // 已经在运行时系统报 1056: 荣耀电脑管家或另一个 H-Helper 实例刚启动过它
            if (!StartServiceW(service, 0, IntPtr.Zero) && Marshal.GetLastWin32Error() != ErrorServiceAlreadyRunning)
                throw Failure("启动驱动服务", name);
        });

    private static void WithService(string name, uint access, Action<IntPtr> action)
    {
        WithManager(ScManagerConnect, manager =>
        {
            var service = OpenServiceW(manager, name, access);
            if (service == IntPtr.Zero)
                throw Failure("打开驱动服务", name);
            try
            {
                action(service);
            }
            finally
            {
                CloseServiceHandle(service);
            }
        });
    }

    private static T WithService<T>(string name, uint access, Func<IntPtr, T> action) =>
        WithManager(ScManagerConnect, manager =>
        {
            var service = OpenServiceW(manager, name, access);
            if (service == IntPtr.Zero)
                throw Failure("打开驱动服务", name);
            try
            {
                return action(service);
            }
            finally
            {
                CloseServiceHandle(service);
            }
        });

    private static void WithManager(uint access, Action<IntPtr> action)
    {
        var manager = OpenSCManagerW(null, null, access);
        if (manager == IntPtr.Zero)
            throw Failure("打开服务控制管理器", string.Empty);
        try
        {
            action(manager);
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }

    private static T WithManager<T>(uint access, Func<IntPtr, T> action)
    {
        var manager = OpenSCManagerW(null, null, access);
        if (manager == IntPtr.Zero)
            throw Failure("打开服务控制管理器", string.Empty);
        try
        {
            return action(manager);
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }

    private static InvalidOperationException Failure(string action, string name)
    {
        var error = new Win32Exception(Marshal.GetLastWin32Error());
        return new InvalidOperationException($"{action} {(name.Length > 0 ? name + " " : string.Empty)}失败: {error.Message}", error);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr manager, string name, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr CreateServiceW(IntPtr manager, string name, string display, uint access, uint type, uint startType, uint errorControl, string binaryPath,
        string? loadOrderGroup, IntPtr tagId, string? dependencies, string? account, string? password);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool ChangeServiceConfigW(IntPtr service, uint type, uint startType, uint errorControl, string binaryPath, string? loadOrderGroup, IntPtr tagId,
        string? dependencies, string? account, string? password, string? displayName);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool StartServiceW(IntPtr service, uint argumentCount, IntPtr arguments);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
