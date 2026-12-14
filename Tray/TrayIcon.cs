using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace HHelper.Tray;

/// <summary>托盘菜单的一项。Id 为 0 的项是分隔线。</summary>
public sealed record TrayMenuItem(string Text, int Id, bool Checked = false, IReadOnlyList<TrayMenuItem>? Children = null);

/// <summary>系统托盘图标与原生右键菜单。</summary>
public sealed class TrayIcon : IDisposable
{
    private const uint NimAdd = 0, NimModify = 1, NimDelete = 2;
    private const uint NifMessage = 0x1, NifIcon = 0x2, NifTip = 0x4;
    private const int WmLButtonUp = 0x202, WmRButtonUp = 0x205, WmNull = 0;
    private const uint CallbackMessage = 0x401;
    private const uint MfString = 0, MfChecked = 0x8, MfPopup = 0x10, MfSeparator = 0x800;
    private const uint TpmRightButton = 0x2, TpmReturnCmd = 0x100, TpmBottomAlign = 0x20;
    private const int IconResourceId = 32512, SmCxSmIcon = 49, SmCySmIcon = 50;
    private const uint ImageIcon = 1, LrDefaultColor = 0;
    private const uint MsgfltAllow = 1;
    /// <summary>托盘消息窗口的窗口名; 类名由 WPF 生成, 每次都不一样。再次启动的进程靠这个名字找到这个窗口。</summary>
    private const string TrayWindowName = "HHelper.Tray";
    private const string ShowPanelMessage = "HHelper.ShowPanel";

    private readonly HwndSource _window;
    private readonly IntPtr _icon;
    private bool _added;
    private bool _disposed;
    private int _taskbarCreatedMessage;
    private int _showPanelMessage;

    /// <summary>左键单击托盘图标。</summary>
    public event Action? LeftClick;

    /// <summary>程序已经在运行时又被启动了一次, 新的进程要求把面板显示出来。</summary>
    public event Action? ShowRequested;

    public Func<IReadOnlyList<TrayMenuItem>>? MenuBuilder { get; set; }

    /// <summary>菜单命令被选中。参数是菜单项的 Id。</summary>
    public event Action<int>? Command;

    public TrayIcon()
    {
        var parameters = new HwndSourceParameters(TrayWindowName)
        {
            WindowStyle = unchecked((int)0x80000000),
            ExtendedWindowStyle = 0x80,
            Width = 0,
            Height = 0,
        };
        _window = new HwndSource(parameters);
        _window.AddHook(WndProc);
        _showPanelMessage = RegisterWindowMessage(ShowPanelMessage);
        // 以管理员身份运行时, 再次启动的进程可能是标准权限: 系统默认拦下它投递的消息
        ChangeWindowMessageFilterEx(_window.Handle, unchecked((uint)_showPanelMessage), MsgfltAllow, IntPtr.Zero);
        _icon = LoadImage(GetModuleHandle(null), new IntPtr(IconResourceId), ImageIcon,
            GetSystemMetrics(SmCxSmIcon), GetSystemMetrics(SmCySmIcon), LrDefaultColor);
        _taskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");
        var data = CreateData(string.Empty);
        data.uFlags = NifIcon | NifTip | NifMessage;
        _added = Shell_NotifyIcon(NimAdd, ref data);
    }

    /// <summary>让已经在运行的那个实例把面板显示出来; 它的托盘窗口已经不在时什么也不做。</summary>
    public static void ShowRunningInstance()
    {
        var message = RegisterWindowMessage(ShowPanelMessage);
        var window = FindWindow(null, TrayWindowName);
        if (message != 0 && window != IntPtr.Zero)
            PostMessage(window, message, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>更新鼠标悬停提示。</summary>
    public void SetTooltip(string text)
    {
        if (!_added)
            return;
        var data = CreateData(text);
        data.uFlags = NifTip;
        Shell_NotifyIcon(NimModify, ref data);
    }

    private NotifyIconData CreateData(string tip) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
        hWnd = _window.Handle,
        uID = 1,
        uCallbackMessage = CallbackMessage,
        hIcon = _icon,
        szTip = tip.Length <= 127 ? tip : tip[..127],
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == _taskbarCreatedMessage && _taskbarCreatedMessage != 0)
        {
            // 资源管理器重启后托盘图标会消失, 需要重新注册
            var data = CreateData(string.Empty);
            data.uFlags = NifIcon | NifTip | NifMessage;
            _added = Shell_NotifyIcon(NimAdd, ref data);
            handled = true;
        }
        else if (msg == CallbackMessage)
        {
            var mouse = lParam.ToInt32();
            if (mouse == WmLButtonUp)
                LeftClick?.Invoke();
            else if (mouse == WmRButtonUp)
                ShowMenu();
            handled = true;
        }
        else if (msg == _showPanelMessage && _showPanelMessage != 0)
        {
            ShowRequested?.Invoke();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void ShowMenu()
    {
        var items = MenuBuilder?.Invoke();
        if (items is null || items.Count == 0)
            return;
        var menu = CreatePopupMenu();
        var owned = new List<IntPtr>();
        try
        {
            Fill(menu, items, owned);
            GetCursorPos(out var point);
            // 菜单需要前台窗口才能在点击别处时关闭
            SetForegroundWindow(_window.Handle);
            var chosen = TrackPopupMenuEx(menu, TpmRightButton | TpmReturnCmd | TpmBottomAlign, point.X, point.Y, _window.Handle, IntPtr.Zero);
            PostMessage(_window.Handle, WmNull, IntPtr.Zero, IntPtr.Zero);
            if (chosen != 0)
                Command?.Invoke((int)chosen);
        }
        finally
        {
            foreach (var handle in owned)
                DestroyMenu(handle);
            DestroyMenu(menu);
        }
    }

    private static void Fill(IntPtr menu, IReadOnlyList<TrayMenuItem> items, List<IntPtr> owned)
    {
        foreach (var item in items)
        {
            if (item.Id == 0)
            {
                AppendMenuW(menu, MfSeparator, IntPtr.Zero, null);
                continue;
            }
            if (item.Children is { Count: > 0 } children)
            {
                var sub = CreatePopupMenu();
                owned.Add(sub);
                Fill(sub, children, owned);
                AppendMenuW(menu, MfPopup, sub, item.Text);
                continue;
            }
            AppendMenuW(menu, MfString | (item.Checked ? MfChecked : 0), new IntPtr(item.Id), item.Text);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_added)
        {
            var data = CreateData(string.Empty);
            Shell_NotifyIcon(NimDelete, ref data);
            _added = false;
        }
        _window.RemoveHook(WndProc);
        _window.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        // 结构体含字段初始值设定项, 因此需要显式声明的构造函数
        public NotifyIconData()
        {
        }

        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip = string.Empty;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo = string.Empty;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle = string.Empty;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint message, ref NotifyIconData data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImage(IntPtr instance, IntPtr name, uint type, int cx, int cy, uint load);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string message);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? className, string? windowName);

    [DllImport("user32.dll")]
    private static extern bool ChangeWindowMessageFilterEx(IntPtr window, uint message, uint action, IntPtr filter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr menu, uint flags, IntPtr newItem, string? text);

    // 带 TPM_RETURNCMD 时返回值是所选菜单项的命令 ID, 不是简单的是/否
    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr hwnd, IntPtr parameters);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);
}
