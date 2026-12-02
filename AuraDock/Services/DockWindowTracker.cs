using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace AuraDock.Services;

/// <summary>
/// 检测 Dock 条目对应的程序是否正在运行，并支持点击已运行程序时切换到它的窗口或关闭窗口。
/// 通过单次枚举缓存 PID→进程名 + 窗口可见性匹配，低开销且准确支持中文快捷方式与 UWP 应用。
/// </summary>
public static class DockWindowTracker
{
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int cmd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint flags, StringBuilder exeName, ref uint size);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    private const uint GW_OWNER = 4;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int SW_SHOW = 5;
    private const int SW_RESTORE = 9;
    private const uint WM_CLOSE = 0x0010;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    private sealed class WindowInfo
    {
        public IntPtr Handle;
        public uint Pid;
        public string ProcessName = "";
        public string Title = "";
        public string ClassName = "";
    }

    private static List<WindowInfo>? _cache;
    private static DateTime _cacheTime;

    private static string QueryProcessName(uint pid, Dictionary<uint, string> memo)
    {
        if (memo.TryGetValue(pid, out var cached)) return cached;

        string name = "";
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h != IntPtr.Zero)
        {
            try
            {
                var sb = new StringBuilder(512);
                uint sz = (uint)sb.Capacity;
                if (QueryFullProcessImageName(h, 0, sb, ref sz) && sz > 0)
                    name = Path.GetFileNameWithoutExtension(sb.ToString());
            }
            catch { }
            finally { CloseHandle(h); }
        }

        memo[pid] = name;
        return name;
    }

    /// <summary>枚举当前所有可见的顶层应用窗口（缓存 1 秒，PID 进程名只查一次）。</summary>
    private static List<WindowInfo> GetWindows()
    {
        if (_cache != null && (DateTime.UtcNow - _cacheTime).TotalSeconds < 1.0)
            return _cache;

        var list = new List<WindowInfo>();
        var pidNames = new Dictionary<uint, string>();
        uint selfPid = (uint)Environment.ProcessId;

        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            if (GetWindow(h, GW_OWNER) != IntPtr.Zero) return true;
            if ((GetWindowLong(h, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return true;

            GetWindowThreadProcessId(h, out uint pid);
            if (pid == 0 || pid == selfPid) return true;

            var title = new StringBuilder(512);
            GetWindowText(h, title, title.Capacity);
            if (title.Length == 0) return true;

            var cls = new StringBuilder(128);
            GetClassName(h, cls, cls.Capacity);
            string className = cls.ToString();

            // 排除桌面 / 任务栏 / 通知等系统窗口
            if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
                or "Windows.UI.Core.CoreWindow")
                return true;

            list.Add(new WindowInfo
            {
                Handle = h,
                Pid = pid,
                ProcessName = QueryProcessName(pid, pidNames),
                Title = title.ToString(),
                ClassName = className
            });
            return true;
        }, IntPtr.Zero);

        _cache = list;
        _cacheTime = DateTime.UtcNow;
        return list;
    }

    public static void Invalidate() => _cache = null;

    /// <summary>优先取真实目标可执行文件名（如 微信.lnk → WeChat），再回落到原始路径。</summary>
    private static string ProcessKey(Models.DockItem item)
    {
        string target = string.IsNullOrEmpty(item.Target)
            ? ""
            : Environment.ExpandEnvironmentVariables(item.Target);

        if (!string.IsNullOrEmpty(target) &&
            target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            try { return Path.GetFileNameWithoutExtension(target); }
            catch { }
        }

        string fallback = !string.IsNullOrEmpty(target) ? target : item.SourcePath;
        if (string.IsNullOrEmpty(fallback)) return "";

        try { return Path.GetFileNameWithoutExtension(fallback); }
        catch { return ""; }
    }

    private static bool Matches(WindowInfo w, Models.DockItem item, string processKey)
    {
        if (item.Kind == Models.DockItemKind.Folder)
        {
            if (w.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrEmpty(item.Name) &&
                w.Title.IndexOf(item.Name, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            return false;
        }

        if (!string.IsNullOrEmpty(processKey) &&
            !string.IsNullOrEmpty(w.ProcessName) &&
            string.Equals(w.ProcessName, processKey, StringComparison.OrdinalIgnoreCase))
            return true;

        // 对 UWP (ApplicationFrameHost) 或启动器重定向进程按窗口标题兜底匹配
        if (!string.IsNullOrEmpty(item.Name) && item.Name.Length >= 2 &&
            w.Title.IndexOf(item.Name, StringComparison.OrdinalIgnoreCase) >= 0)
            return true;

        return false;
    }

    /// <summary>条目是否有正在运行的窗口。</summary>
    public static bool IsRunning(Models.DockItem item)
    {
        if (item.IsSpecial) return false;
        string key = ProcessKey(item);
        if (string.IsNullOrEmpty(key) && string.IsNullOrEmpty(item.Name)) return false;

        foreach (var w in GetWindows())
        {
            if (Matches(w, item, key)) return true;
        }
        return false;
    }

    /// <summary>把条目对应的窗口切到前台（最大化窗口保持最大化，最小化才还原）。</summary>
    public static bool Activate(Models.DockItem item)
    {
        if (item.IsSpecial) return false;
        Invalidate();
        string key = ProcessKey(item);
        if (string.IsNullOrEmpty(key) && string.IsNullOrEmpty(item.Name)) return false;

        WindowInfo? best = null;
        foreach (var w in GetWindows())
        {
            if (Matches(w, item, key) && IsWindow(w.Handle))
            {
                best = w;
                break;
            }
        }

        if (best == null) return false;

        try
        {
            if (IsIconic(best.Handle))
                ShowWindow(best.Handle, SW_RESTORE);
            else
                ShowWindow(best.Handle, SW_SHOW);

            BringWindowToTop(best.Handle);
            SetForegroundWindow(best.Handle);
            return true;
        }
        catch { return false; }
    }

    /// <summary>优雅关闭条目对应的所有顶层窗口。</summary>
    public static bool CloseWindows(Models.DockItem item)
    {
        if (item.IsSpecial) return false;
        Invalidate();
        string key = ProcessKey(item);
        if (string.IsNullOrEmpty(key) && string.IsNullOrEmpty(item.Name)) return false;

        bool any = false;
        foreach (var w in GetWindows())
        {
            if (Matches(w, item, key) && IsWindow(w.Handle))
            {
                PostMessage(w.Handle, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                any = true;
            }
        }
        if (any) Invalidate();
        return any;
    }
}
