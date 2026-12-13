using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.InteropServices;

namespace HHelper.Core;

/// <summary>独显的一次采样。</summary>
public sealed record NvGpuState(
    string Name,
    int PowerMilliwatts,
    int TemperatureC,
    int PerfState,
    int GraphicsClockMhz,
    int MemoryClockMhz,
    int GpuUtilization,
    int MemoryUtilization,
    int P0MinClockMhz,
    int P0MaxClockMhz,
    ulong EnergyMilliJoules,
    int PowerLimitMinMilliwatts,
    int PowerLimitMaxMilliwatts,
    int PowerLimitDefaultMilliwatts,
    int EnforcedLimitMilliwatts,
    bool PowerLimitAdjustable,
    int LockedMinMhz,
    int LockedMaxMhz)
{
    public double PowerWatts => PowerMilliwatts / 1000.0;

    public double EnforcedLimitWatts => EnforcedLimitMilliwatts / 1000.0;
}

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int NvmlCall();

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int NvmlHandleCall(uint index, out IntPtr handle);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int NvmlUintCall(IntPtr handle, out uint value);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int NvmlTempCall(IntPtr handle, int sensor, out uint value);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int NvmlIntCall(IntPtr handle, out int value);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int NvmlClockCall(IntPtr handle, int clockType, out uint mhz);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int NvmlRangeCall(IntPtr handle, int clockType, int pstate, out uint min, out uint max);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int NvmlLimitCall(IntPtr handle, out uint min, out uint max);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int NvmlEnergyCall(IntPtr handle, out ulong milliJoules);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int NvmlNameCall(IntPtr handle, IntPtr buffer, uint length);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int NvmlUtilizationCall(IntPtr handle, out NvmlUtilization utilization);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int NvmlLockCall(IntPtr handle, uint minMhz, uint maxMhz);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int NvmlSetLimitCall(IntPtr handle, uint milliwatts);

[StructLayout(LayoutKind.Sequential)]
internal struct NvmlUtilization
{
    public uint Gpu;
    public uint Memory;
}

/// <summary>NVML 调用返回了非 0 状态。Status 是驱动 nvmlReturn_t 的原始值。</summary>
public sealed class NvmlException(int status, string message) : InvalidOperationException(message)
{
    public int Status { get; } = status;
}

/// <summary>NVML 的延迟绑定封装。独显被弹出后库仍在但设备消失, 因此每次采样都重新解析设备句柄。</summary>
public sealed class NvmlLibrary : IDisposable
{
    private const int NvmlSuccess = 0;
    private const int ClockGraphics = 0, ClockMemory = 2, StateP0 = 0, TempGpu = 0;

    private readonly IntPtr _module;
    private readonly NvmlCall _init;
    private readonly NvmlCall _shutdown;
    private readonly NvmlHandleCall _getHandle;
    private readonly NvmlUintCall _getPower;
    private readonly NvmlTempCall _getTemperature;
    private readonly NvmlIntCall _getPstate;
    private readonly NvmlClockCall _getClock;
    private readonly NvmlRangeCall _getPstateRange;
    private readonly NvmlLimitCall _getLimitRange;
    private readonly NvmlUintCall _getDefaultLimit;
    private readonly NvmlEnergyCall _getEnergy;
    private readonly NvmlNameCall _getName;
    private readonly NvmlUtilizationCall _getUtilization;
    private readonly NvmlLockCall _setLockedClocks;
    private readonly NvmlResetClocksCall _resetLockedClocks;
    private readonly NvmlSetLimitCall _setPowerLimit;
    private readonly NvmlUintCall _getEnforcedLimit;
    private readonly NvmlUintCall _getLimit;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int NvmlResetClocksCall(IntPtr handle);

    private bool _initialized;
    private IntPtr _handle;
    private string _name = "NVIDIA 独立显卡";
    private int _limitMin, _limitMax, _limitDefault, _lowestClock, _enforcedLimit;
    private bool _limitAdjustable;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeLibrary(IntPtr module);

    /// <summary>编号与含义取自驱动自带的 nvmlErrorString。</summary>
    private static string Describe(int status) => status switch
    {
        1 => "NVML 库未初始化",
        2 => "参数无效(该频率或功耗值不被显卡支持)",
        3 => "显卡不支持此操作",
        4 => "没有权限(需要管理员权限)",
        5 => "NVML 库已初始化",
        6 => "找不到设备",
        7 => "参数长度不足",
        8 => "供电不足",
        9 => "NVIDIA 驱动未加载",
        10 => "请求超时",
        11 => "中断请求异常",
        12 => "找不到 NVML 库",
        13 => "找不到函数",
        14 => "infoROM 损坏",
        15 => "显卡已丢失(被弹出、重新枚举或驱动重载)",
        16 => "显卡需要复位",
        17 => "操作系统错误",
        18 => "驱动与库版本不匹配",
        19 => "被其它程序占用",
        20 => "内存不足",
        21 => "没有数据",
        22 => "不支持 vGPU ECC",
        23 => "资源不足",
        24 => "频率值无效",
        25 => "参数版本不匹配",
        26 => "该功能已被驱动弃用",
        _ => $"NVML 状态 {status}",
    };

    /// <summary>这些状态说明库或设备句柄已经失效, 继续用它调用不会自行恢复。</summary>
    private static bool HandleStale(int status) => status is 1 or 6 or 9 or 15 or 16;

    private static T Bind<T>(IntPtr module, string name) where T : Delegate
    {
        var pointer = GetProcAddress(module, name);
        if (pointer == IntPtr.Zero)
            throw new EntryPointNotFoundException($"nvml.dll 中没有 {name}");
        return Marshal.GetDelegateForFunctionPointer<T>(pointer);
    }

    private static void Check(int status, string what)
    {
        if (status != NvmlSuccess)
            throw new NvmlException(status, $"{what}失败: {Describe(status)}");
    }

    /// <summary>加载 nvml.dll; 找不到时返回 null 表示本机没有可用的 NVIDIA 驱动库。</summary>
    public static NvmlLibrary? TryLoad()
    {
        var module = LoadLibraryW("nvml.dll");
        if (module == IntPtr.Zero)
            return null;
        try
        {
            return new NvmlLibrary(module);
        }
        catch
        {
            FreeLibrary(module);
            throw;
        }
    }

    private NvmlLibrary(IntPtr module)
    {
        _module = module;
        _init = Bind<NvmlCall>(module, "nvmlInit_v2");
        _shutdown = Bind<NvmlCall>(module, "nvmlShutdown");
        _getHandle = Bind<NvmlHandleCall>(module, "nvmlDeviceGetHandleByIndex_v2");
        _getPower = Bind<NvmlUintCall>(module, "nvmlDeviceGetPowerUsage");
        _getTemperature = Bind<NvmlTempCall>(module, "nvmlDeviceGetTemperature");
        _getPstate = Bind<NvmlIntCall>(module, "nvmlDeviceGetPerformanceState");
        _getClock = Bind<NvmlClockCall>(module, "nvmlDeviceGetClockInfo");
        _getPstateRange = Bind<NvmlRangeCall>(module, "nvmlDeviceGetMinMaxClockOfPState");
        _getLimitRange = Bind<NvmlLimitCall>(module, "nvmlDeviceGetPowerManagementLimitConstraints");
        _getDefaultLimit = Bind<NvmlUintCall>(module, "nvmlDeviceGetPowerManagementDefaultLimit");
        _getEnergy = Bind<NvmlEnergyCall>(module, "nvmlDeviceGetTotalEnergyConsumption");
        _getName = Bind<NvmlNameCall>(module, "nvmlDeviceGetName");
        _getUtilization = Bind<NvmlUtilizationCall>(module, "nvmlDeviceGetUtilizationRates");
        _setLockedClocks = Bind<NvmlLockCall>(module, "nvmlDeviceSetGpuLockedClocks");
        _resetLockedClocks = Bind<NvmlResetClocksCall>(module, "nvmlDeviceResetGpuLockedClocks");
        // 不用 _v2 版本: 它的第二个参数是 nvmlPowerValue_v2_t 结构体指针, 不是毫瓦整数
        _setPowerLimit = Bind<NvmlSetLimitCall>(module, "nvmlDeviceSetPowerManagementLimit");
        _getEnforcedLimit = Bind<NvmlUintCall>(module, "nvmlDeviceGetEnforcedPowerLimit");
        _getLimit = Bind<NvmlUintCall>(module, "nvmlDeviceGetPowerManagementLimit");
    }

    /// <summary>
    /// 本进程最后一次成功下发的频率锁定范围; LockedMaxMhz 为 0 表示未锁定。
    /// 驱动没有查询锁定状态的接口(GetMinMaxClockOfPState 返回的是 P 状态的固有范围, 不随锁定变化),
    /// 因此无法发现本进程之外设置的锁定。
    /// </summary>
    public int LockedMinMhz { get; private set; }

    public int LockedMaxMhz { get; private set; }

    public bool IsClockLocked => LockedMaxMhz > 0;

    /// <summary>
    /// 长驻实例把没有解除的频率锁定记在这个文件里: 被强行结束时来不及解除, 下次启动见到它就先解除。
    /// 命令行任务结束时不解除锁定是有意保留, 不设它。
    /// </summary>
    public string? LockMarkerPath { get; set; }

    /// <summary>上一个进程留在驱动里的频率锁定在本进程里被解除时发出一句说明。</summary>
    public event Action<string>? Note;

    /// <summary>
    /// 功耗墙能否由本工具设置。读不到当前功耗墙的显卡(查询返回"不支持")功耗预算由整机电源管理分配,
    /// 驱动同样拒绝客户端设置功耗墙。
    /// </summary>
    public bool PowerLimitAdjustable { get; private set; }

    /// <summary>当前生效的功耗墙(含 Dynamic Boost 预算), 0 表示读不到。</summary>
    public double EnforcedLimitWatts => _enforcedLimit / 1000.0;

    private void EnsureDevice()
    {
        if (_initialized && _handle != IntPtr.Zero)
            return;
        lock (this)
        {
            if (_initialized && _handle != IntPtr.Zero)
                return;
            if (!_initialized)
            {
                Check(_init(), "初始化 NVML");
                _initialized = true;
            }
            var status = _getHandle(0, out _handle);
            if (status != NvmlSuccess)
            {
                _handle = IntPtr.Zero;
                throw new NvmlException(status, $"NVIDIA 独立显卡当前不在位: {Describe(status)}");
            }
            var buffer = Marshal.AllocHGlobal(96);
            try
            {
                if (_getName(_handle, buffer, 96) == NvmlSuccess)
                    _name = Marshal.PtrToStringAnsi(buffer) ?? _name;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
            _getLimitRange(_handle, out var min, out var max);
            _limitMin = (int)min;
            _limitMax = (int)max;
            _getDefaultLimit(_handle, out var def);
            _limitDefault = (int)def;
            if (_getPstateRange(_handle, ClockGraphics, StateP0, out var low, out _) == NvmlSuccess)
                _lowestClock = (int)low;
            if (_getEnforcedLimit(_handle, out var enforced) == NvmlSuccess)
                _enforcedLimit = (int)enforced;
            _limitAdjustable = _getLimit(_handle, out _) == NvmlSuccess;
        }
        ClearResidualLock();
    }

    private bool _residueChecked;

    /// <summary>
    /// 上一个长驻实例没有解除就结束时, 锁定还留在驱动里, 本进程却对它一无所知: 界面显示未锁定, 切档位也不会去解除。
    /// 所以独显在本进程里第一次可用时先解除它。
    /// </summary>
    private void ClearResidualLock()
    {
        if (LockMarkerPath is not { } marker)
            return;
        lock (this)
        {
            // 只查这一次: 之后独显重新枚举时, 标记记的是本次运行里自己下发的锁定
            if (_residueChecked)
                return;
            _residueChecked = true;
        }
        string range;
        try
        {
            range = File.Exists(marker) ? File.ReadAllText(marker).Trim() : "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return;
        }
        if (range.Length == 0 || ActionGate.DryRun)
            return;
        // 解除不了时标记留着, 下次启动再试
        if (!ResetLockedClocks().Ok)
            return;
        ForgetLock();
        Note?.Invoke($"上一次没有正常退出, 驱动里还留着 4060 的频率锁定 ({range}), 已解除");
    }

    private void RememberLock(int min, int top)
    {
        if (LockMarkerPath is not { } marker)
            return;
        try
        {
            File.WriteAllText(marker, $"{min}~{top} MHz");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 记不下来只是下次启动找不到它, 退回到不解除
        }
    }

    /// <summary>驱动里已经没有这道锁定时把标记去掉, 不要留到下次启动。</summary>
    public void ForgetLock()
    {
        if (LockMarkerPath is not { } marker)
            return;
        try
        {
            File.Delete(marker);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 删不掉时下次启动多解除一次, 驱动里没有锁定时解除不出错
        }
    }

    /// <summary>
    /// 释放库与设备句柄, 下次采样时重新初始化并重新枚举设备。
    /// 独显重新枚举后驱动会丢弃本进程下发的频率锁定, 记录随之清零, 调用方需要重新下发。
    /// </summary>
    public void Invalidate()
    {
        lock (this)
        {
            if (_initialized)
                _shutdown();
            _initialized = false;
            _handle = IntPtr.Zero;
            LockedMinMhz = 0;
            LockedMaxMhz = 0;
            _failures = 0;
        }
    }

    /// <summary>库已初始化, 并且手里有设备的句柄。</summary>
    public bool IsPrepared => _initialized && _handle != IntPtr.Zero;

    /// <summary>
    /// 只让库初始化并取设备的句柄, 不读数。独显刚接回的一两秒里库初始化不了, 这时抛 NvmlException。
    /// </summary>
    public void Prepare() => EnsureDevice();

    public NvGpuState Sample()
    {
        EnsureDevice();
        lock (this)
        {
            var handle = _handle;
            Check(_getPower(handle, out var power), "读取显卡功耗");
            _getTemperature(handle, TempGpu, out var temperature);
            _getPstate(handle, out var pstate);
            _getClock(handle, ClockGraphics, out var graphics);
            _getClock(handle, ClockMemory, out var memory);
            _getUtilization(handle, out var utilization);
            _getPstateRange(handle, ClockGraphics, StateP0, out var p0min, out var p0max);
            _getEnergy(handle, out var energy);
            // 功耗墙的生效值随固件档位变化, 不能只在取句柄时读一次
            if (_getEnforcedLimit(handle, out var enforced) == NvmlSuccess)
                _enforcedLimit = (int)enforced;
            return new NvGpuState(_name, (int)power, (int)temperature, pstate, (int)graphics, (int)memory,
                (int)utilization.Gpu, (int)utilization.Memory, (int)p0min, (int)p0max, energy, _limitMin, _limitMax, _limitDefault,
                _enforcedLimit, _limitAdjustable, LockedMinMhz, LockedMaxMhz);
        }
    }

    /// <summary>连续采样失败的次数; 达到阈值时即使状态码不明确也重建库。</summary>
    private int _failures;

    public bool TrySample([NotNullWhen(true)] out NvGpuState? state)
    {
        try
        {
            state = Sample();
            lock (this)
                _failures = 0;
            return true;
        }
        catch (NvmlException e)
        {
            state = null;
            bool rebuild;
            lock (this)
                rebuild = HandleStale(e.Status) || ++_failures >= 3;
            if (rebuild)
                Invalidate();
            return false;
        }
        catch (Exception)
        {
            state = null;
            return false;
        }
    }

    public ActionStep SetLockedClocks(int maxMhz, int? minMhz = null)
    {
        var lowest = _lowestClock > 0 ? _lowestClock : ClockScale.LowestMhz;
        var top = Math.Max(maxMhz, lowest);
        var min = Math.Clamp(minMhz ?? lowest, lowest, top);
        return ActionGate.Run($"4060 锁定频率 {min} ~ {top} MHz", $"nvmlDeviceSetGpuLockedClocks({min}, {top})", () =>
        {
            EnsureDevice();
            lock (this)
            {
                Check(_setLockedClocks(_handle, (uint)min, (uint)top), "锁定显卡频率");
                LockedMinMhz = min;
                LockedMaxMhz = top;
                RememberLock(min, top);
                return $"驱动已接受 {min}~{top} MHz";
            }
        });
    }

    public ActionStep ResetLockedClocks()
    {
        return ActionGate.Run("解除 4060 频率锁定", "nvmlDeviceResetGpuLockedClocks", () =>
        {
            EnsureDevice();
            lock (this)
            {
                Check(_resetLockedClocks(_handle), "解除频率锁定");
                LockedMinMhz = 0;
                LockedMaxMhz = 0;
                ForgetLock();
                return "已解除";
            }
        });
    }

    public ActionStep SetPowerLimit(int watts)
    {
        if (!PowerLimitAdjustable)
        {
            return new ActionStep($"4060 功耗墙 = {watts} W",
                $"本机显卡的功耗墙由整机电源管理分配(当前 {_enforcedLimit / 1000.0:F0} W), 驱动不接受客户端设置; 需要 4060 少耗电请降低频率上限",
                StepState.Failed);
        }
        // 驱动给过可调范围时按它折算; 独显不在位时没有范围, 这时只写要设的瓦数
        var shown = _limitMax > 0 ? Math.Clamp(watts * 1000, _limitMin, _limitMax) / 1000.0 : watts;
        return ActionGate.Run($"4060 功耗墙 = {shown:F1} W", $"nvmlDeviceSetPowerManagementLimit({shown:F1} W)", () =>
        {
            // 独显不在位时取句柄会抛出异常, 放在闸门里它就是一个失败的步骤
            EnsureDevice();
            if (_limitMax <= 0)
                throw new InvalidOperationException("驱动没有给出功耗墙的可调范围, 没有设置");
            var milliwatts = (uint)Math.Clamp(watts * 1000, _limitMin, _limitMax);
            lock (this)
            {
                Check(_setPowerLimit(_handle, milliwatts), "设置显卡功耗墙");
                return $"{milliwatts / 1000.0:F1} W";
            }
        });
    }

    public void Dispose()
    {
        Invalidate();
        FreeLibrary(_module);
        GC.SuppressFinalize(this);
    }
}

