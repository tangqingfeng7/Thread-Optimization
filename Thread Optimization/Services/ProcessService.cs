using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ThreadOptimization.Models;

namespace ThreadOptimization.Services;

/// <summary>
/// 进程管理与真实应用图标提取服务
/// </summary>
public class ProcessService
{
    #region Win32 API

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(
        IntPtr hProcess,
        int dwFlags,
        StringBuilder lpExeName,
        ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(uint dwProcessId, out uint pSessionId);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    private const uint TH32CS_SNAPPROCESS = 0x00000002;
    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(
        string pszPath,
        uint dwFileAttributes,
        ref SHFILEINFO psfi,
        uint cbFileInfo,
        uint uFlags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(
        string lpszFile,
        int nIconIndex,
        IntPtr phiconLarge,
        IntPtr phiconSmall,
        uint nIcons);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd,
        uint Msg,
        IntPtr wParam,
        IntPtr lParam,
        uint fuFlags,
        uint uTimeout,
        out IntPtr lpdwResult);

    [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")]
    private static extern IntPtr GetClassLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetClassLongW")]
    private static extern uint GetClassLong32(IntPtr hWnd, int nIndex);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_LARGEICON = 0x000000000;
    private const uint WM_GETICON = 0x007F;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const int ICON_BIG = 1;
    private const int ICON_SMALL2 = 2;
    private const int GCLP_HICON = -14;

    #endregion

    // 弱引用缓存已冻结的 32x32 图标：界面打开时命中缓存，窗口关闭后未被引用的图标可立即被 GC 回收
    private static readonly ConcurrentDictionary<string, WeakReference<ImageSource>> IconCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 清理已失效的弱引用图标缓存项
    /// </summary>
    public static void TrimIconCache()
    {
        foreach (var kv in IconCache)
        {
            if (!kv.Value.TryGetTarget(out _))
            {
                IconCache.TryRemove(kv.Key, out _);
            }
        }
    }

    /// <summary>
    /// 使用轻量 Toolhelp32 快照枚举所有进程（PID + 去 .exe 后缀进程名），避免 Process.GetProcesses() 的全线程分配开销
    /// </summary>
    public static List<(int Pid, string Name)> EnumerateProcessesLightweight(List<(int Pid, string Name)>? reuseList = null)
    {
        var result = reuseList ?? new List<(int Pid, string Name)>(192);
        result.Clear();

        IntPtr snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snapshot == IntPtr.Zero || snapshot == INVALID_HANDLE_VALUE)
        {
            return result;
        }

        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (Process32FirstW(snapshot, ref entry))
            {
                do
                {
                    var exe = entry.szExeFile;
                    if (string.IsNullOrEmpty(exe)) continue;
                    var name = exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe[..^4] : exe;
                    result.Add(((int)entry.th32ProcessID, name));
                }
                while (Process32NextW(snapshot, ref entry));
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }

        return result;
    }

    /// <summary>
    /// 轻量填充当前运行的所有进程名集合（用于低开销游戏运行状态监测）
    /// </summary>
    public static void FillRunningProcessNamesLightweight(HashSet<string> targetSet)
    {
        targetSet.Clear();
        IntPtr snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snapshot == IntPtr.Zero || snapshot == INVALID_HANDLE_VALUE)
        {
            return;
        }

        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (Process32FirstW(snapshot, ref entry))
            {
                do
                {
                    var exe = entry.szExeFile;
                    if (string.IsNullOrEmpty(exe)) continue;
                    var name = exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe[..^4] : exe;
                    targetSet.Add(name);
                }
                while (Process32NextW(snapshot, ref entry));
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }

    /// <summary>
    /// 查询进程所属 Windows 会话 ID（0 表示系统服务会话）
    /// </summary>
    public static bool TryGetProcessSessionId(int pid, out int sessionId)
    {
        if (pid > 0 && ProcessIdToSessionId((uint)pid, out uint sid))
        {
            sessionId = (int)sid;
            return true;
        }
        sessionId = 0;
        return false;
    }

    /// <summary>
    /// 根据进程名称查找进程
    /// </summary>
    public List<ProcessInfo> FindProcessesByName(string processName)
    {
        var result = new List<ProcessInfo>();

        try
        {
            var name = processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? processName[..^4]
                : processName;

            var processes = Process.GetProcessesByName(name);

            foreach (var process in processes)
            {
                try
                {
                    result.Add(ProcessInfo.FromProcess(process));
                }
                catch
                {
                    // 忽略无权限访问的进程
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
        catch
        {
            // 忽略错误
        }

        return result;
    }

    /// <summary>
    /// 根据进程名尝试获取该程序的真实图标（用于首页展示）
    /// </summary>
    public ImageSource? TryGetProcessIconByName(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return null;

        try
        {
            var name = processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? processName[..^4]
                : processName;

            var processes = Process.GetProcessesByName(name);
            try
            {
                foreach (var process in processes)
                {
                    var exePath = TryGetExecutablePath(process.Id);
                    var icon = ExtractProcessIcon(process, exePath);
                    if (icon != null) return icon;
                }
            }
            finally
            {
                foreach (var p in processes) p.Dispose();
            }
        }
        catch
        {
            // 忽略权限或已退出进程
        }
        return null;
    }

    /// <summary>
    /// 获取所有运行中的进程（可选包含后台进程与真实应用图标）
    /// </summary>
    public List<ProcessInfo> GetAllProcesses(bool includeBackground = false, bool loadIcons = false)
    {
        var result = new List<ProcessInfo>(includeBackground ? 192 : 64);

        try
        {
            var processes = Process.GetProcesses();

            foreach (var process in processes)
            {
                try
                {
                    bool hasWindow = !string.IsNullOrEmpty(process.MainWindowTitle);
                    if (includeBackground || hasWindow)
                    {
                        var info = ProcessInfo.FromProcess(process);
                        if (loadIcons)
                        {
                            info.ExecutablePath = TryGetExecutablePath(process.Id);
                            info.AppIcon = ExtractProcessIcon(process, info.ExecutablePath);
                        }
                        result.Add(info);
                    }
                }
                catch
                {
                    // 忽略无权限访问的进程
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
        catch
        {
            // 忽略错误
        }

        var ordered = result
            .OrderByDescending(p => !string.IsNullOrEmpty(p.WindowTitle))
            .ThenBy(p => p.ProcessName, StringComparer.OrdinalIgnoreCase);

        if (!includeBackground)
        {
            return ordered.ToList();
        }

        // 显示后台进程时：保留所有有窗口的实例，同名无窗口后台子进程去重为一条（避免浏览器等刷屏）
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deduped = new List<ProcessInfo>(result.Count);
        foreach (var item in ordered)
        {
            if (!string.IsNullOrEmpty(item.WindowTitle))
            {
                seenNames.Add(item.ProcessName);
                deduped.Add(item);
            }
            else if (seenNames.Add(item.ProcessName))
            {
                deduped.Add(item);
            }
        }
        return deduped;
    }

    /// <summary>
    /// 异步获取进程列表并提取每个程序的真实图标（避免阻塞 UI 线程）
    /// </summary>
    public Task<List<ProcessInfo>> GetAllProcessesWithIconsAsync(bool includeBackground = false)
    {
        return Task.Run(() => GetAllProcesses(includeBackground, loadIcons: true));
    }

    /// <summary>
    /// 通过 QueryFullProcessImageName 安全获取进程完整路径（兼容跨 32/64 位进程）
    /// </summary>
    private static string TryGetExecutablePath(int processId)
    {
        IntPtr hProcess = IntPtr.Zero;
        try
        {
            hProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
            if (hProcess == IntPtr.Zero) return string.Empty;

            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            if (QueryFullProcessImageName(hProcess, 0, sb, ref size) && size > 0)
            {
                return sb.ToString();
            }
        }
        catch
        {
            // 忽略受保护进程
        }
        finally
        {
            if (hProcess != IntPtr.Zero)
            {
                CloseHandle(hProcess);
            }
        }
        return string.Empty;
    }

    /// <summary>
    /// 提取进程真实图标（优先窗口图标/exe 文件图标，冻结后可跨线程安全绑定）
    /// </summary>
    private static ImageSource? ExtractProcessIcon(Process process, string exePath)
    {
        // 1. 优先尝试从可执行文件提取（命中弱引用缓存几乎零开销）
        if (!string.IsNullOrEmpty(exePath))
        {
            // ApplicationFrameHost 承载 UWP 应用时需优先读窗口图标，避免全显示成同一个宿主图标
            bool isUwpHost = process.ProcessName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase);
            if (!isUwpHost)
            {
                var cached = GetOrExtractCachedFileIcon(exePath);
                if (cached != null) return cached;
            }
        }

        // 2. 兜底从主窗口句柄读取图标（兼容 UWP 与特殊无路径进程）
        try
        {
            IntPtr hwnd = process.MainWindowHandle;
            if (hwnd != IntPtr.Zero)
            {
                var windowIcon = ExtractIconFromWindow(hwnd);
                if (windowIcon != null) return windowIcon;
            }
        }
        catch
        {
            // 忽略已退出窗口
        }

        // 3. 若 UWP 窗口未取到，再退回宿主路径图标
        if (!string.IsNullOrEmpty(exePath))
        {
            return GetOrExtractCachedFileIcon(exePath);
        }

        return null;
    }

    private static ImageSource? GetOrExtractCachedFileIcon(string filePath)
    {
        if (IconCache.TryGetValue(filePath, out var weakRef) && weakRef.TryGetTarget(out var cached))
        {
            return cached;
        }

        var extracted = ExtractIconFromFilePath(filePath);
        if (extracted != null)
        {
            IconCache[filePath] = new WeakReference<ImageSource>(extracted);
        }
        return extracted;
    }

    /// <summary>
    /// 检测可执行文件或 DLL 是否内嵌了真实图标资源（避免对无图标二进制提取出系统默认空白图标）
    /// </summary>
    public static bool HasEmbeddedIcon(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !System.IO.File.Exists(filePath))
            return false;

        try
        {
            return ExtractIconExW(filePath, -1, IntPtr.Zero, IntPtr.Zero, 0) > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 从可执行文件、.ico 或图片文件提取 36x36 冻结图标（支持弱引用缓存，可跨线程安全绑定）
    /// </summary>
    public static ImageSource? TryGetFileIcon(string filePath, bool requireEmbeddedForExe = false)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !System.IO.File.Exists(filePath))
            return null;

        if (IconCache.TryGetValue(filePath, out var weakRef) && weakRef.TryGetTarget(out var cached))
        {
            return cached;
        }

        var ext = System.IO.Path.GetExtension(filePath);
        ImageSource? extracted;
        if (ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".ico", StringComparison.OrdinalIgnoreCase))
        {
            extracted = LoadImageFileAsFrozenIcon(filePath, 36);
        }
        else
        {
            if (requireEmbeddedForExe && !HasEmbeddedIcon(filePath))
            {
                return null;
            }
            extracted = ExtractIconFromFilePath(filePath);
        }

        if (extracted != null)
        {
            IconCache[filePath] = new WeakReference<ImageSource>(extracted);
        }
        return extracted;
    }

    private static ImageSource? LoadImageFileAsFrozenIcon(string filePath, int decodeWidth)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(filePath, UriKind.Absolute);
            bmp.DecodePixelWidth = decodeWidth;
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static ImageSource? ExtractIconFromFilePath(string filePath)
    {
        try
        {
            var shinfo = new SHFILEINFO();
            IntPtr res = SHGetFileInfo(
                filePath,
                0,
                ref shinfo,
                (uint)Marshal.SizeOf<SHFILEINFO>(),
                SHGFI_ICON | SHGFI_LARGEICON);

            if (res != IntPtr.Zero && shinfo.hIcon != IntPtr.Zero)
            {
                try
                {
                    return CreateFrozenImageSource(shinfo.hIcon);
                }
                finally
                {
                    DestroyIcon(shinfo.hIcon);
                }
            }
        }
        catch
        {
            // 忽略异常图标
        }
        return null;
    }

    private static ImageSource? ExtractIconFromWindow(IntPtr hwnd)
    {
        try
        {
            IntPtr hIcon = IntPtr.Zero;
            if (SendMessageTimeout(hwnd, WM_GETICON, (IntPtr)ICON_BIG, IntPtr.Zero, SMTO_ABORTIFHUNG, 120, out hIcon) == IntPtr.Zero || hIcon == IntPtr.Zero)
            {
                SendMessageTimeout(hwnd, WM_GETICON, (IntPtr)ICON_SMALL2, IntPtr.Zero, SMTO_ABORTIFHUNG, 120, out hIcon);
            }

            if (hIcon == IntPtr.Zero)
            {
                hIcon = IntPtr.Size == 8
                    ? GetClassLongPtr64(hwnd, GCLP_HICON)
                    : (IntPtr)GetClassLong32(hwnd, GCLP_HICON);
            }

            if (hIcon != IntPtr.Zero)
            {
                return CreateFrozenImageSource(hIcon);
            }
        }
        catch
        {
            // 忽略窗口句柄失效
        }
        return null;
    }

    private static ImageSource? CreateFrozenImageSource(IntPtr hIcon)
    {
        // 统一限制解码为 32x32（4KB），避免 256x256 窗口大图标占满非托管显存/内存
        var source = Imaging.CreateBitmapSourceFromHIcon(
            hIcon,
            Int32Rect.Empty,
            BitmapSizeOptions.FromWidthAndHeight(32, 32));
        source.Freeze();
        return source;
    }

    /// <summary>
    /// 检查进程是否仍在运行
    /// </summary>
    public bool IsProcessRunning(int processId)
    {
        try
        {
            var process = Process.GetProcessById(processId);
            var running = !process.HasExited;
            process.Dispose();
            return running;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 获取进程的当前亲和性掩码
    /// </summary>
    public long GetProcessAffinity(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return (long)process.ProcessorAffinity;
        }
        catch
        {
            return 0;
        }
    }
}
