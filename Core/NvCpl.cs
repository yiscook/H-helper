using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace HHelper.Core;

/// <summary>驱动报告有程序会阻止切换内屏的显示输出, 切换请求没有发出去。</summary>
internal sealed class DisplayModeBlockedException(string message) : InvalidOperationException(message);

/// <summary>
/// NVIDIA 控制面板的驱动设置接口 nvcpl.dll。内屏连到哪块显卡由切换芯片决定, 只有 NVIDIA 驱动能切换它;
/// NVIDIA App 的“显示器模式”对话框最终调用的就是这个接口。
/// 接口没有文档, 这里的调用形式来自对 NVIDIA App 11.0.9.585 显示插件的反编译; 驱动组件升级后可能失效,
/// 失效时由调用方退回到操作 NVIDIA App 的界面。
/// </summary>
internal static class NvCpl
{
    private const uint DdsStatus = 23;
    private const uint InternalMuxState = 818;
    private const uint BlockingAppsPresent = 819;
    private const uint ApplySettings = 0x10000;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int IsUxdServiceRunning(out byte running);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Init(IntPtr first, IntPtr second);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Close();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetInfo(uint flag, IntPtr reserved, byte[] buffer, ref ulong size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetSetting(uint mode, byte[] argument, uint setting, ref uint value, uint size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SetSetting(uint mode, byte[] argument, uint setting, byte[] value, uint size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Execute(uint command, IntPtr first, int second);

    /// <summary>内屏走线的状态。Mux: 1 核显, 2 独显。</summary>
    public readonly record struct State(bool Supported, bool Automatic, int Mux, int KmdResponse);

    private sealed record Module(IntPtr Handle, IsUxdServiceRunning IsRunning, Init Init, Close Close, GetInfo GetInfo,
        GetSetting GetSetting, SetSetting SetSetting, Execute Execute);

    private sealed class Session(Module module) : IDisposable
    {
        public Module Module { get; } = module;

        // 与初始化同在一把锁里: 两个会话并存时, 先结束的那个关闭接口不能打断另一个正在用的
        public void Dispose()
        {
            lock (Gate)
                Module.Close();
        }
    }

    private static Module? _module;
    private static string? _unavailable;
    private static readonly object Gate = new();

    /// <summary>
    /// 驱动接口的组件在不在本机 (nvcpl.dll 与所需的导出)。独显弹出时驱动服务查询不了, 所以这里不看服务的状态,
    /// 服务没运行会在真正切换时报出来。
    /// </summary>
    public static bool IsPresent
    {
        get
        {
            lock (Gate)
                return Load() is not null;
        }
    }

    /// <summary>读内屏走线的状态。接口不可用时抛出 InvalidOperationException。</summary>
    public static State ReadState()
    {
        using var session = Open();
        return Read(session.Module);
    }

    /// <summary>驱动的设置接口是否已就绪。独显刚接入的几秒内初始化会失败或读不到状态。</summary>
    public static bool IsReady()
    {
        try
        {
            using var session = Open();
            return Read(session.Module).Supported;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// 让驱动把内屏的显示输出切到指定模式。调用会阻塞到驱动完成切换 (十几秒), 屏幕在此期间黑屏。
    /// 失败时抛出 InvalidOperationException, 消息里带着下一步。
    /// </summary>
    public static void SetDisplayMode(NvidiaDisplayMode mode)
    {
        var (automatic, mux) = mode switch
        {
            NvidiaDisplayMode.Automatic => (true, 0),
            NvidiaDisplayMode.Optimus => (false, 1),
            _ => (false, 2),
        };
        using var session = Open();
        var module = session.Module;
        var state = Read(module);
        if (!state.Supported)
            throw new InvalidOperationException("这台机器的 NVIDIA 驱动不支持动态切换内屏的显示输出");
        if (state.KmdResponse != 0)
            throw new InvalidOperationException($"驱动正在切换内屏的显示输出 (状态 {state.KmdResponse}), 等它结束后再试");
        if (state.Automatic == automatic && (automatic || state.Mux == mux))
            return;
        if (FindBlockingApps(module) is { } found && MustStop(found))
            throw new DisplayModeBlockedException(BlockingAppsText(found.Blocking));

        // 请求: [0] 固定为 1, [1] 是否自动, +4 走线目标
        var request = new byte[16];
        request[0] = 1;
        request[1] = automatic ? (byte)1 : (byte)0;
        BitConverter.GetBytes(mux).CopyTo(request, 4);
        int code = module.SetSetting(1, new byte[16], InternalMuxState, request, 16);
        if (code != 0)
            throw new InvalidOperationException($"驱动没有接受切换内屏显示输出的请求 (返回 {code})");
        // 写入的设置要再应用一次才生效
        module.Execute(ApplySettings, IntPtr.Zero, -1);
    }

    /// <summary>
    /// 自检用: 驱动当前认定的、会阻止切换内屏显示输出的程序, 注明哪些在驱动的例外名单里。没有时返回 null。
    /// 接口不可用时抛出 InvalidOperationException。
    /// </summary>
    public static string? DescribeBlockingApps()
    {
        using var session = Open();
        var found = FindBlockingApps(session.Module);
        if (found is null)
            return null;
        var text = MustStop(found) ? BlockingAppsText(found.Blocking) : "";
        if (found.Exempt.Count == 0)
            return text;
        return text.Length == 0
            ? Names(found.Exempt) + " 在驱动的例外名单里, 切换时不拦"
            : text + "; " + Names(found.Exempt) + " 在驱动的例外名单里, 切换时不拦";
    }

    /// <summary>驱动报告会阻止切换的程序: 要拦下的, 与在驱动的例外名单里、不用拦的。驱动报告没有时为 null。</summary>
    private sealed record BlockingApps(Dictionary<string, int> Blocking, Dictionary<string, int> Exempt);

    /// <summary>有不在例外名单里的要拦; 报告有程序却一个都没认出来时也拦。</summary>
    private static bool MustStop(BlockingApps found)
        => found.Blocking.Count > 0 || found.Exempt.Count == 0;

    private static BlockingApps? FindBlockingApps(Module module)
    {
        var counts = QueryBlockingApps(module);
        if (counts is null)
            return null;
        // 回答这一项的驱动组件只认它内置的名单; 处理切换请求的驱动还认设置库里的例外名单, 名单里的程序不用拦
        var exceptions = NvDrs.ReadExceptionApps();
        // 内屏由独显输出时本程序的面板窗口也由独显渲染, 会出现在名单里; 它不会因为切换而中断, 同一个程序文件的实例都不拦
        var own = Environment.ProcessPath;
        var others = counts.Where(pair => own is null || !string.Equals(pair.Key, own, StringComparison.OrdinalIgnoreCase)).ToDictionary();
        if (others.Count == 0)
            return null;
        return new BlockingApps(
            others.Where(pair => !IsException(pair.Key, exceptions)).ToDictionary(),
            others.Where(pair => IsException(pair.Key, exceptions)).ToDictionary());
    }

    private static Dictionary<string, int>? QueryBlockingApps(Module module)
    {
        var log = BlockingAppsLog();
        var position = log is null ? -1 : FileLength(log);
        var argument = new byte[16];
        var blocking = 0u;
        // 驱动给这一项的大小是 1 个字节
        if (module.GetSetting(0, argument, BlockingAppsPresent, ref blocking, 1) != 0 || blocking == 0)
            return null;
        return BlockingAppCounts(log, position);
    }

    // 与驱动一致: 程序路径里出现名单的条目就算, 不分大小写
    private static bool IsException(string path, IReadOnlyList<string> exceptions)
        => exceptions.Any(entry => path.Contains(entry, StringComparison.OrdinalIgnoreCase));

    private static string Names(Dictionary<string, int> counts)
        => string.Join("、", counts.Select(pair => $"{Path.GetFileName(pair.Key)}({pair.Value} 个进程)"));

    private static string BlockingAppsText(Dictionary<string, int> counts)
        => counts.Count == 0
            ? "驱动报告有程序在运行, 现在不宜切换内屏的显示输出 (加载了 Direct3D 的程序都算), 退出后再切换"
            : "会让驱动拒绝切换内屏显示输出的程序: " + Names(counts) + ", 完全退出它们后再切换";

    private static string? BlockingAppsLog()
    {
        var name = Path.GetFileName(Environment.ProcessPath);
        return name is null ? null : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "NVIDIA Corporation", "NVIDIA App", "UXD", "Log." + name + ".log");
    }

    private static long FileLength(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return -1;
        }
    }

    /// <summary>
    /// 驱动的设置接口只回答有没有, 是哪些程序写在 NVIDIA 用户体验驱动服务的日志里: 文件名带本进程的文件名,
    /// 每次查询之后追加 “Blocking APP:  路径  processId = 号”。这里读 position 之后新增的部分, 按完整路径计数;
    /// 日志不存在、读不了或格式变了时得到空字典。
    /// </summary>
    private static Dictionary<string, int> BlockingAppCounts(string? log, long position)
    {
        var counts = new Dictionary<string, int>();
        for (var attempt = 0; attempt < 5 && log is not null && position >= 0; attempt++)
        {
            string text;
            try
            {
                text = ReadAdded(log, position);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                break;
            }
            const string marker = "Blocking APP:";
            foreach (var line in text.Split('\n'))
            {
                var start = line.IndexOf(marker, StringComparison.Ordinal);
                if (start < 0)
                    continue;
                var end = line.IndexOf("processId", start, StringComparison.Ordinal);
                if (end < 0)
                    continue;
                var path = line.Substring(start + marker.Length, end - start - marker.Length).Trim();
                if (path.Length > 0)
                    counts[path] = counts.TryGetValue(path, out var count) ? count + 1 : 1;
            }
            if (counts.Count > 0)
                break;
            Thread.Sleep(200);
        }
        return counts;
    }

    private static string ReadAdded(string path, long position)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (stream.Length <= position)
            return "";
        var buffer = new byte[Math.Min(stream.Length - position, 65536)];
        stream.Position = position;
        var read = 0;
        while (read < buffer.Length)
        {
            var part = stream.Read(buffer, read, buffer.Length - read);
            if (part <= 0)
                break;
            read += part;
        }
        // 截断在多字节字符中间时末尾会出现替换符, 它只在最后一行, 不影响前面的行
        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    private static State Read(Module module)
    {
        var buffer = new byte[16];
        ulong size = 16;
        int code = module.GetInfo(DdsStatus, IntPtr.Zero, buffer, ref size);
        if (code != 0)
            throw new InvalidOperationException($"读不到内屏显示输出的状态 (返回 {code})");
        return new State(buffer[0] != 0, buffer[1] != 0, BitConverter.ToInt32(buffer, 4), BitConverter.ToInt32(buffer, 8));
    }

    private static Session Open()
    {
        Module module;
        lock (Gate)
        {
            module = Load() ?? throw new InvalidOperationException(_unavailable);
            int code = module.IsRunning(out byte running);
            if (code != 0 || running == 0)
                throw new InvalidOperationException("NVIDIA 的显示驱动服务没有运行, 重启电脑后再试");
            code = module.Init(IntPtr.Zero, IntPtr.Zero);
            if (code != 0)
                throw new InvalidOperationException($"NVIDIA 驱动拒绝了初始化 (返回 {code}), 这个版本的驱动可能换了接口");
        }
        return new Session(module);
    }

    private static Module? Load()
    {
        if (_module is not null || _unavailable is not null)
            return _module;
        var path = FindLibrary();
        if (path is null)
        {
            _unavailable = "本机没有 NVIDIA 控制面板的驱动设置组件 nvcpl.dll";
            return null;
        }
        try
        {
            var handle = NativeLibrary.Load(path);
            _module = new Module(handle,
                Export<IsUxdServiceRunning>(handle, "NvCplApiIsUxdServiceRunning"),
                Export<Init>(handle, "NvCplApiInit"),
                Export<Close>(handle, "NvCplApiClose"),
                Export<GetInfo>(handle, "NvCplApiGetInfo"),
                Export<GetSetting>(handle, "NvCplApiGetSetting"),
                Export<SetSetting>(handle, "NvCplApiSetSetting"),
                Export<Execute>(handle, "NvCplApiExecute"));
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or FileLoadException)
        {
            _unavailable = $"NVIDIA 的驱动设置组件 nvcpl.dll 加载不了: {e.Message}";
        }
        return _module;
    }

    private static T Export<T>(IntPtr handle, string name) where T : Delegate
    {
        var address = NativeLibrary.GetExport(handle, name);
        return Marshal.GetDelegateForFunctionPointer<T>(address);
    }

    /// <summary>nvcpl.dll 随 NVIDIA App 或 NVIDIA 控制面板安装, 在 NVIDIA Corporation 下某个子目录的 NvCpl 里。</summary>
    private static string? FindLibrary()
    {
        var roots = new List<string>();
        using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\NVIDIA Corporation\Global\NvApp"))
        {
            if (key?.GetValue("FullPath") is string fullPath)
                roots.Add(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(fullPath)))!);
        }
        roots.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation"));
        foreach (var root in roots.Distinct())
        {
            if (File.Exists(Path.Combine(root, "NvCpl", "nvcpl.dll")))
                return Path.Combine(root, "NvCpl", "nvcpl.dll");
            if (!Directory.Exists(root))
                continue;
            var nested = Directory.EnumerateDirectories(root).Select(dir => Path.Combine(dir, "NvCpl", "nvcpl.dll")).FirstOrDefault(File.Exists);
            if (nested is not null)
                return nested;
        }
        return null;
    }
}
