using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace ThreadOptimization.Services;

/// <summary>
/// 纯 Win32 系统托盘服务（无需加载 WinForms 与 GDI+，显著降低常驻内存占用）
/// </summary>
public class TrayService : IDisposable
{
    #region Win32 API

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;

    private const uint NIIF_INFO = 0x00000001;

    private const int WM_NULL = 0x0000;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_TRAYICON = 0x8001; // WM_APP + 1

    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x00000010;
    private const uint LR_DEFAULTSIZE = 0x00000040;
    private const int IDI_APPLICATION = 32512;

    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_BOTTOMALIGN = 0x0020;
    private const uint TPM_RETURNCMD = 0x0100;

    private const uint CMD_SHOW = 1001;
    private const uint CMD_TOGGLE = 1002;
    private const uint CMD_EXIT = 1003;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(
        string lpszFile,
        int nIconIndex,
        IntPtr phiconLarge,
        out IntPtr phiconSmall,
        uint nIcons);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImageW(
        IntPtr hInst,
        string lpszName,
        uint uType,
        int cxDesired,
        int cyDesired,
        uint fuLoad);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr hmenu, uint fuFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessageW(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);

    #endregion

    private HwndSource? _messageWindow;
    private IntPtr _hIcon = IntPtr.Zero;
    private bool _ownsIcon;
    private uint _taskbarCreatedMsg;
    private bool _isAdded;
    private bool _isMonitoring;
    private string _tooltip = "Thread Optimization - CPU 核心调度工具";
    private bool _isDisposed;

    public event Action? OnShowWindow;
    public event Action? OnExitApp;
    public event Action? OnToggleMonitoring;

    public TrayService(Window mainWindow)
    {
        _ = mainWindow;
    }

    /// <summary>
    /// 初始化系统托盘图标
    /// </summary>
    public void Initialize()
    {
        if (_isDisposed || _messageWindow != null) return;

        var parameters = new HwndSourceParameters("ThreadOpt_TrayHost")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ExtendedWindowStyle = 0x00000080 // WS_EX_TOOLWINDOW
        };
        _messageWindow = new HwndSource(parameters);
        _messageWindow.AddHook(WndProc);

        _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");
        _hIcon = LoadTrayIcon(out _ownsIcon);

        AddNotifyIcon();
    }

    private static IntPtr LoadTrayIcon(out bool ownsIcon)
    {
        ownsIcon = false;
        try
        {
            // 1. 优先从输出目录 Assets\app.ico 加载小尺寸图标
            var iconPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "app.ico");
            if (File.Exists(iconPath))
            {
                IntPtr h = LoadImageW(IntPtr.Zero, iconPath, IMAGE_ICON, 16, 16, LR_LOADFROMFILE | LR_DEFAULTSIZE);
                if (h != IntPtr.Zero)
                {
                    ownsIcon = true;
                    return h;
                }
            }

            // 2. 直接从当前可执行文件嵌入的 ApplicationIcon 提取（零 GDI+ 分配）
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath) &&
                exePath.EndsWith("ThreadOptimization.exe", StringComparison.OrdinalIgnoreCase))
            {
                if (ExtractIconExW(exePath, 0, IntPtr.Zero, out IntPtr hSmall, 1) > 0 && hSmall != IntPtr.Zero)
                {
                    ownsIcon = true;
                    return hSmall;
                }
            }
        }
        catch
        {
            // 回落至系统默认图标
        }

        return LoadIconW(IntPtr.Zero, (IntPtr)IDI_APPLICATION);
    }

    private void AddNotifyIcon()
    {
        if (_messageWindow == null) return;

        var data = CreateBaseData(NIF_MESSAGE | NIF_ICON | NIF_TIP);
        if (Shell_NotifyIconW(NIM_ADD, ref data))
        {
            _isAdded = true;
        }
    }

    private NOTIFYICONDATAW CreateBaseData(uint flags)
    {
        return new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _messageWindow?.Handle ?? IntPtr.Zero,
            uID = 1,
            uFlags = flags,
            uCallbackMessage = WM_TRAYICON,
            hIcon = _hIcon,
            szTip = Truncate(_tooltip, 127),
            szInfo = string.Empty,
            szInfoTitle = string.Empty
        };
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_TRAYICON)
        {
            int mouseMsg = unchecked((int)(lParam.ToInt64() & 0xFFFF));
            if (mouseMsg == WM_LBUTTONDBLCLK)
            {
                OnShowWindow?.Invoke();
                handled = true;
            }
            else if (mouseMsg == WM_RBUTTONUP)
            {
                ShowContextMenu(hwnd);
                handled = true;
            }
        }
        else if (_taskbarCreatedMsg != 0 && msg == (int)_taskbarCreatedMsg && _isAdded)
        {
            AddNotifyIcon();
        }

        return IntPtr.Zero;
    }

    private void ShowContextMenu(IntPtr hwnd)
    {
        IntPtr hMenu = CreatePopupMenu();
        if (hMenu == IntPtr.Zero) return;

        try
        {
            AppendMenuW(hMenu, MF_STRING, (UIntPtr)CMD_SHOW, "显示主窗口");
            AppendMenuW(hMenu, MF_STRING, (UIntPtr)CMD_TOGGLE, _isMonitoring ? "停止优化监控" : "开始优化监控");
            AppendMenuW(hMenu, MF_SEPARATOR, UIntPtr.Zero, null);
            AppendMenuW(hMenu, MF_STRING, (UIntPtr)CMD_EXIT, "退出");

            GetCursorPos(out POINT pt);
            SetForegroundWindow(hwnd);
            uint cmd = TrackPopupMenuEx(hMenu, TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_BOTTOMALIGN, pt.X, pt.Y, hwnd, IntPtr.Zero);
            PostMessageW(hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);

            switch (cmd)
            {
                case CMD_SHOW:
                    OnShowWindow?.Invoke();
                    break;
                case CMD_TOGGLE:
                    OnToggleMonitoring?.Invoke();
                    break;
                case CMD_EXIT:
                    OnExitApp?.Invoke();
                    break;
            }
        }
        finally
        {
            DestroyMenu(hMenu);
        }
    }

    /// <summary>
    /// 显示托盘图标
    /// </summary>
    public void Show()
    {
        if (_isDisposed || _messageWindow == null) return;
        if (!_isAdded) AddNotifyIcon();
    }

    /// <summary>
    /// 隐藏托盘图标
    /// </summary>
    public void Hide()
    {
        if (_isDisposed || !_isAdded || _messageWindow == null) return;
        var data = CreateBaseData(0);
        Shell_NotifyIconW(NIM_DELETE, ref data);
        _isAdded = false;
    }

    /// <summary>
    /// 显示系统托盘通知气泡
    /// </summary>
    public void ShowBalloonTip(string title, string text)
    {
        if (_isDisposed || !_isAdded || _messageWindow == null) return;

        var data = CreateBaseData(NIF_INFO);
        data.szInfoTitle = Truncate(title, 63);
        data.szInfo = Truncate(text, 255);
        data.dwInfoFlags = NIIF_INFO;
        Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    /// <summary>
    /// 更新托盘悬停状态提示
    /// </summary>
    public void UpdateStatus(bool isRunning, string processName = "")
    {
        _isMonitoring = isRunning;
        if (_isDisposed || !_isAdded || _messageWindow == null) return;

        _tooltip = isRunning
            ? $"Thread Optimization - 监控: {processName}"
            : "Thread Optimization - 待机中";

        var data = CreateBaseData(NIF_TIP);
        Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    private static string Truncate(string text, int maxLen)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text.Length <= maxLen ? text : text[..(maxLen - 3)] + "...";
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        if (_isAdded && _messageWindow != null)
        {
            var data = CreateBaseData(0);
            Shell_NotifyIconW(NIM_DELETE, ref data);
            _isAdded = false;
        }

        if (_messageWindow != null)
        {
            _messageWindow.RemoveHook(WndProc);
            _messageWindow.Dispose();
            _messageWindow = null;
        }

        if (_ownsIcon && _hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
            _ownsIcon = false;
        }

        OnShowWindow = null;
        OnExitApp = null;
        OnToggleMonitoring = null;
    }
}
