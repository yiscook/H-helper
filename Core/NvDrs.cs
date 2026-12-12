using System.IO;
using System.Runtime.InteropServices;

namespace HHelper.Core;

/// <summary>
/// NVIDIA 驱动的设置库里的一份例外名单: 驱动处理切换内屏显示输出时不检查名单里的程序。
/// 接口在 nvapi64.dll 里, 没有公开文档, 接口编号与结构布局取自 NVIDIA App 11.0.9.585 的驱动组件;
/// 驱动组件升级后可能读不到, 那时 <see cref="ReadExceptionApps"/> 返回空列表。
/// </summary>
internal static class NvDrs
{
    private const string ProfileName = "Blocking app exceptions";
    private const uint ExceptionsToBlockingApps = 0x104BC9A1;

    // 这个版本的设置结构: 大小 0x3020, 版本号是大小加上 (1 << 16)
    private const int SettingSize = 0x3020;
    private const uint SettingVersion = 0x13020;
    private const int SettingIdOffset = 4100;
    private const int SettingTypeOffset = 4104;
    private const int SettingValueOffset = 8220;
    private const int SettingTypeString = 3;
    private const int TextLength = 2048;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr QueryInterface(uint id);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Initialize();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CreateSession(out IntPtr session);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SessionCall(IntPtr session);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int FindProfileByName(IntPtr session, [MarshalAs(UnmanagedType.LPWStr)] string name, out IntPtr profile);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetSetting(IntPtr session, IntPtr profile, uint settingId, IntPtr setting, ref uint status);

    /// <summary>读例外名单里的条目。驱动接口库加载不了、找不到这一项或读出来不是字符串时返回空列表。</summary>
    public static IReadOnlyList<string> ReadExceptionApps()
    {
        try
        {
            return Read();
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
                                      or FileLoadException or InvalidOperationException or MissingMethodException)
        {
            return [];
        }
    }

    private static IReadOnlyList<string> Read()
    {
        var library = NativeLibrary.Load("nvapi64.dll");
        try
        {
            var query = NativeLibrary.GetExport(library, "nvapi_QueryInterface");
            var initialize = Function<Initialize>(query, 0x0150E828);
            var createSession = Function<CreateSession>(query, 0x0694D52E);
            var destroySession = Function<SessionCall>(query, 0xDAD9CFF8);
            var loadSettings = Function<SessionCall>(query, 0x375DBD6B);
            var findProfile = Function<FindProfileByName>(query, 0x7E4A9A0B);
            var getSetting = Function<GetSetting>(query, 0xEA99498D);
            // 本进程里的驱动组件也在用这个接口库: 初始化可以重复调用, 卸载 (NvAPI_Unload) 会把它们的状态一起卸掉, 所以不调
            if (initialize() != 0)
                return [];
            if (createSession(out var session) != 0)
                return [];
            try
            {
                if (loadSettings(session) != 0 || findProfile(session, ProfileName, out var profile) != 0)
                    return [];
                return ReadSetting(getSetting, session, profile);
            }
            finally
            {
                destroySession(session);
            }
        }
        finally
        {
            NativeLibrary.Free(library);
        }
    }

    private static T Function<T>(IntPtr query, uint id) where T : Delegate
    {
        var pointer = Marshal.GetDelegateForFunctionPointer<QueryInterface>(query)(id);
        return pointer != IntPtr.Zero
            ? Marshal.GetDelegateForFunctionPointer<T>(pointer)
            : throw new InvalidOperationException($"驱动接口库不认识接口 0x{id:X8}");
    }

    private static IReadOnlyList<string> ReadSetting(GetSetting getSetting, IntPtr session, IntPtr profile)
    {
        var setting = Marshal.AllocHGlobal(SettingSize);
        try
        {
            Marshal.Copy(new byte[SettingSize], 0, setting, SettingSize);
            Marshal.Copy(BitConverter.GetBytes(SettingVersion), 0, setting, 4);
            Marshal.Copy(BitConverter.GetBytes(ExceptionsToBlockingApps), 0, setting + SettingIdOffset, 4);
            uint status = 0;
            if (getSetting(session, profile, ExceptionsToBlockingApps, setting, ref status) != 0
                || Marshal.ReadInt32(setting, SettingTypeOffset) != SettingTypeString)
                return [];
            var buffer = new byte[TextLength * 2];
            Marshal.Copy(setting + SettingValueOffset, buffer, 0, buffer.Length);
            // 值是定长的宽字符数组, 到第一个空字符为止; 条目之间用英文分号分隔
            var value = new string(MemoryMarshal.Cast<byte, char>(buffer).ToArray()).Split('\0')[0];
            return value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        finally
        {
            Marshal.FreeHGlobal(setting);
        }
    }
}
