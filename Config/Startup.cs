using System.IO;
using Microsoft.Win32;

namespace HHelper.Config;

/// <summary>开机自启: 当前用户的 Run 注册表项。</summary>
internal static class Startup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "HHelper";

    public static bool IsEnabled()
    {
        var exe = Environment.ProcessPath;
        if (exe is null)
            return false;
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is string command && command.Contains(exe, StringComparison.OrdinalIgnoreCase);
    }

    public static bool SetEnabled(bool enabled, out string? error)
    {
        error = null;
        var exe = Environment.ProcessPath;
        if (exe is null)
        {
            error = "无法确定程序自身的路径";
            return false;
        }
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            if (key is null)
            {
                error = "无法打开启动项注册表位置";
                return false;
            }
            if (enabled)
                key.SetValue(ValueName, $"\"{exe}\" --minimized", RegistryValueKind.String);
            else
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            return true;
        }
        catch (UnauthorizedAccessException e)
        {
            error = $"没有写入权限: {e.Message}";
            return false;
        }
        catch (IOException e)
        {
            error = $"写入失败: {e.Message}";
            return false;
        }
    }
}
