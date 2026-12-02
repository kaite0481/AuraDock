using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace AuraDock.Services;

/// <summary>
/// 双击桌面空白处隐藏/显示桌面图标。
/// 用 WH_MOUSE_LL 判定双击 + 跨进程 LVM_HITTEST 判定是否点在图标上，
/// 隐藏/显示走 180ms 淡入淡出（不支持分层时自动回退 ShowWindow）。
/// </summary>
public sealed class DesktopIconService : IDisposable
{
    public static DesktopIconService Instance { get; } = new();

    private const int WH_MOUSE_LL = 14;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int SM_CXDOUBLECLK = 36;
    private const int SM_CYDOUBLECLK = 37;

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int LWA_ALPHA = 0x2;

    private const int SW_HIDE = 0;
    private const int SW_SHOW = 5;

    private const int LVM_HITTEST = 0x1000 + 18;

    private const uint PROCESS_VM_OPERATION = 0x0008;
    private const uint PROCESS_VM_READ = 0x0010;
    private const uint PROCESS_VM_WRITE = 0x0020;
    private const uint MEM_COMMIT = 0x1000;
    private const uint MEM_RELEASE = 0x8000;
    private const uint PAGE_READWRITE = 0x04;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
        public POINT(int x, int y) { X = x; Y = y; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LVHITTESTINFO
    {
        public int X;
        public int Y;
        public uint flags;
        public int iItem;
        public int iSubItem;
        public int iGroup;
    }

    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    private const uint GA_ROOT = 2;

    [DllImport("user32.dll")]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr hWndParent, IntPtr hWndChildAfter, string lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAllocEx(IntPtr hProcess, IntPtr lpAddress, UIntPtr dwSize, uint flAllocationType, uint flProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFreeEx(IntPtr hProcess, IntPtr lpAddress, UIntPtr dwSize, uint dwFreeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, IntPtr lpBuffer, UIntPtr nSize, out UIntPtr lpNumberOfBytesWritten);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, IntPtr lpBuffer, UIntPtr nSize, out UIntPtr lpNumberOfBytesRead);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);

    private readonly LowLevelMouseProc _proc;
    private IntPtr _hook;
    private long _lastClickTick;
    private POINT _lastPoint;

    private bool _hidden;
    private bool _busy;

    public bool Enabled => _hook != IntPtr.Zero;
    public bool Hidden => _hidden;

    public event Action<bool>? HiddenChanged;

    private DesktopIconService()
    {
        _proc = HookCallback;
    }

    #region 开关

    public void SetEnabled(bool enabled)
    {
        if (enabled && _hook == IntPtr.Zero)
        {
            _hook = SetWindowsHookEx(WH_MOUSE_LL, _proc, IntPtr.Zero, 0);
            _lastClickTick = 0;
        }
        else if (!enabled && _hook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
    }

    /// <summary>手动切换图标显隐（面板按钮 / 托盘）。</summary>
    public void Toggle() => SetHidden(!_hidden);

    /// <summary>启动时无条件确保图标可见，避免上次异常退出导致图标“丢失”。</summary>
    public void EnsureVisible()
    {
        var lv = GetDesktopListView();
        if (lv == IntPtr.Zero) return;
        RemoveLayered(lv);
        ShowWindow(lv, SW_SHOW);
        _hidden = false;
    }

    public void RestoreOnExit()
    {
        if (_hidden) SetHidden(false, animate: false);
    }

    #endregion

    #region 钩子

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        // 回调必须极快返回：只做双击判定，重活丢给 UI 线程
        if (nCode >= 0 && wParam == (IntPtr)WM_LBUTTONDOWN)
        {
            try
            {
                var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                if (IsDoubleClick(info.pt))
                {
                    var pt = info.pt;
                    Application.Current?.Dispatcher.BeginInvoke(new Action(() => Evaluate(pt)));
                }
            }
            catch { }
        }

        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    private bool IsDoubleClick(POINT pt)
    {
        long now = Environment.TickCount64;
        long dt = now - _lastClickTick;
        int dx = Math.Abs(pt.X - _lastPoint.X);
        int dy = Math.Abs(pt.Y - _lastPoint.Y);

        _lastClickTick = now;
        _lastPoint = pt;

        if (dt > GetDoubleClickTime()) return false;
        if (dx > GetSystemMetrics(SM_CXDOUBLECLK) / 2) return false;
        if (dy > GetSystemMetrics(SM_CYDOUBLECLK) / 2) return false;

        _lastClickTick = 0; // 防止三击再触发
        return true;
    }

    private void Evaluate(POINT screenPoint)
    {
        if (_busy) return;

        // 排除自己进程的窗口
        var hit = WindowFromPoint(screenPoint);
        if (hit != IntPtr.Zero)
        {
            GetWindowThreadProcessId(hit, out uint pid);
            if (pid == (uint)Environment.ProcessId) return;
        }

        var listView = GetDesktopListView();

        // 若资源管理器曾重启，新的 SysListView32 默认可见，自动同步状态防止需要双击两次
        if (listView != IntPtr.Zero)
        {
            bool actuallyHidden = !IsWindowVisible(listView);
            if (actuallyHidden != _hidden)
                _hidden = actuallyHidden;
        }

        if (_hidden)
        {
            // 图标已隐藏：命中桌面宿主即可恢复（含 Wallpaper Engine 等 WorkerW 宿主）
            if (IsDesktopHost(hit)) SetHidden(false);
            return;
        }

        if (listView == IntPtr.Zero) return;
        if (hit != listView) return;

        // 只有点在空白处才隐藏
        if (IsBlankArea(listView, screenPoint))
            SetHidden(true);
    }


    /// <summary>判断窗口是否属于桌面宿主（DefView / WorkerW / Progman，含其根祖先）。</summary>
    private static bool IsDesktopHost(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;

        var cls = ClassOf(hwnd);
        if (cls is "SHELLDLL_DefView" or "WorkerW" or "Progman") return true;

        var root = GetAncestor(hwnd, GA_ROOT);
        if (root != IntPtr.Zero && root != hwnd)
        {
            var rootCls = ClassOf(root);
            if (rootCls is "WorkerW" or "Progman") return true;
        }

        return false;
    }

    private static string ClassOf(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return "";
        var sb = new StringBuilder(256);
        GetClassName(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static IntPtr GetDesktopListView()
    {
        var progman = FindWindow("Progman", null);
        var defView = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);

        if (defView == IntPtr.Zero)
        {
            IntPtr found = IntPtr.Zero;
            EnumWindows((h, _) =>
            {
                var dv = FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (dv == IntPtr.Zero) return true;
                found = dv;
                return false;
            }, IntPtr.Zero);
            defView = found;
        }

        if (defView == IntPtr.Zero) return IntPtr.Zero;
        return FindWindowEx(defView, IntPtr.Zero, "SysListView32", null);
    }

    /// <summary>跨进程 LVM_HITTEST：返回 iItem == -1 表示点在空白处。</summary>
    private static bool IsBlankArea(IntPtr listView, POINT screenPoint)
    {
        var client = screenPoint;
        if (!ScreenToClient(listView, ref client)) return false;

        GetWindowThreadProcessId(listView, out uint pid);
        if (pid == 0) return false;

        var hProc = OpenProcess(PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_VM_WRITE, false, pid);
        if (hProc == IntPtr.Zero) return false;

        int size = Marshal.SizeOf<LVHITTESTINFO>();
        var remote = VirtualAllocEx(hProc, IntPtr.Zero, (UIntPtr)size, MEM_COMMIT, PAGE_READWRITE);
        if (remote == IntPtr.Zero)
        {
            CloseHandle(hProc);
            return false;
        }

        try
        {
            var info = new LVHITTESTINFO { X = client.X, Y = client.Y, iItem = -2 };
            var local = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, local, false);
                if (!WriteProcessMemory(hProc, remote, local, (UIntPtr)size, out _)) return false;

                SendMessage(listView, LVM_HITTEST, IntPtr.Zero, remote);

                if (!ReadProcessMemory(hProc, remote, local, (UIntPtr)size, out _)) return false;
                var result = Marshal.PtrToStructure<LVHITTESTINFO>(local);
                return result.iItem == -1;
            }
            finally
            {
                Marshal.FreeHGlobal(local);
            }
        }
        finally
        {
            VirtualFreeEx(hProc, remote, UIntPtr.Zero, MEM_RELEASE);
            CloseHandle(hProc);
        }
    }

    #endregion

    #region 显隐（零闪屏瞬切）

    public void SetHidden(bool hide, bool animate = true)
    {
        if (_hidden == hide && animate) return;

        var lv = GetDesktopListView();
        if (lv == IntPtr.Zero) return;

        // 严禁改桌面窗口的 GWL_EXSTYLE：给全屏子窗口临时加 WS_EX_LAYERED 会触发
        // DWM 离屏重定向，整屏闪黑约 0.5 秒。这里只做纯 ShowWindow 瞬切。
        ShowWindow(lv, hide ? SW_HIDE : SW_SHOW);
        Finish(hide);
    }

    private void Finish(bool hidden)
    {
        _hidden = hidden;
        _busy = false;
        HiddenChanged?.Invoke(hidden);

        var app = (App)Application.Current;
        if (app != null)
        {
            app.Config.DesktopIconsHidden = hidden;
            app.ConfigStore.Save(app.Config);
        }
    }

    /// <summary>清掉历史版本可能残留的 WS_EX_LAYERED（不改变可见性）。</summary>
    private static void RemoveLayered(IntPtr lv)
    {
        int ex = GetWindowLong(lv, GWL_EXSTYLE);
        if ((ex & WS_EX_LAYERED) != 0)
            SetWindowLong(lv, GWL_EXSTYLE, ex & ~WS_EX_LAYERED);
    }

    #endregion

    public void Dispose()
    {
        RestoreOnExit();
        SetEnabled(false);
    }
}
