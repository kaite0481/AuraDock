using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace AuraDock.Services;

/// <summary>桌面组件窗口基类：工具窗口样式、置底、鼠标穿透、拖动与 Win+D 保护。</summary>
public class WidgetWindowBase : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_APPWINDOW = 0x00040000;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOPMOST = 0x00000008;

    private const int WM_SYSCOMMAND = 0x0112;
    private const int WM_WINDOWPOSCHANGING = 0x0046;
    private const int SC_MINIMIZE = 0xF020;
    private const int SWP_NOZORDER = 0x0004;
    private static readonly IntPtr HWND_BOTTOM = new(1);
    private static readonly IntPtr HWND_NOTOPMOST = new(-2);

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr hWndParent, IntPtr hWndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    private const uint GW_HWNDNEXT = 2;
    private const uint GW_HWNDPREV = 3;
    private static readonly IntPtr HWND_TOP = IntPtr.Zero;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;

    public IntPtr Handle { get; private set; }

    /// <summary>锁定位置时为 true：鼠标事件完全穿透到桌面。</summary>
    public bool ClickThrough { get; private set; }

    /// <summary>贴合桌面底层（非置顶）时为 true。</summary>
    public bool BottomMost { get; private set; }

    /// <summary>是否允许按住左键拖动。</summary>
    protected bool Draggable { get; set; } = true;

    public event EventHandler? DragFinished;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        Handle = new WindowInteropHelper(this).Handle;
        var ex = GetWindowLong(Handle, GWL_EXSTYLE);
        ex = (ex | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW;
        SetWindowLong(Handle, GWL_EXSTYLE, ex);
        HwndSource.FromHwnd(Handle)?.AddHook(WndProc);
        StartDesktopWatch();
    }

    #region Win+D / 显示桌面保护

    private System.Windows.Threading.DispatcherTimer? _zWatch;
    private bool _desktopWasOnTop;
    private bool _allowRaise;

    /// <summary>
    /// Win10/11 的“显示桌面”不是最小化窗口，而是把桌面窗口抬到最上层，
    /// 因此需要在检测到“桌面在最上层”时把自己的窗口重新提到桌面上方；
    /// 离开“显示桌面”后若启用了 BottomMost，再温和归回桌面底层。
    /// </summary>
    private void StartDesktopWatch()
    {
        _zWatch = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(400)
        };
        _zWatch.Tick += (_, _) =>
        {
            if (Topmost || !IsVisible || Handle == IntPtr.Zero) return;

            bool onTop = DesktopIsOnTop();
            if (onTop && !_desktopWasOnTop)
            {
                RaiseAboveDesktop();
            }
            else if (BottomMost && ((!onTop && _desktopWasOnTop) || IsBuriedBelowDesktop(Handle)))
            {
                _allowRaise = true;
                try
                {
                    SetWindowPos(Handle, GetBottomInsertAfter(Handle), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                }
                finally
                {
                    _allowRaise = false;
                }
            }
            _desktopWasOnTop = onTop;
        };
        _zWatch.Start();
    }

    protected override void OnClosed(EventArgs e)
    {
        _zWatch?.Stop();
        base.OnClosed(e);
    }

    private void RaiseAboveDesktop()
    {
        _allowRaise = true;
        try
        {
            SetWindowPos(Handle, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
        finally
        {
            _allowRaise = false;
        }
    }

    private static string ClassOf(IntPtr hwnd)
    {
        var sb = new System.Text.StringBuilder(256);
        GetClassName(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static bool DesktopIsOnTop()
    {
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;

        var cls = ClassOf(fg);
        if (cls != "Progman" && cls != "WorkerW") return false;

        uint myPid = (uint)Environment.ProcessId;
        var w = GetWindow(fg, GW_HWNDPREV);
        int guard = 0;
        while (w != IntPtr.Zero && guard++ < 64)
        {
            if (IsWindowVisible(w))
            {
                var c = ClassOf(w);
                bool ignorable = c is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Progman" or "WorkerW";
                if (!ignorable)
                {
                    GetWindowThreadProcessId(w, out uint pid);
                    if (pid != myPid) return false;
                }
            }
            w = GetWindow(w, GW_HWNDPREV);
        }
        return true;
    }

    #endregion

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // 按 Win+D 时系统会发 SC_MINIMIZE，吞掉即可保持桌面组件可见
        if (msg == WM_SYSCOMMAND && ((long)wParam & 0xFFF0) == SC_MINIMIZE)
        {
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == WM_WINDOWPOSCHANGING && BottomMost && !_allowRaise)
        {
            var wp = Marshal.PtrToStructure<WINDOWPOS>(lParam);
            if ((wp.flags & SWP_NOZORDER) == 0)
            {
                wp.hwndInsertAfter = GetBottomInsertAfter(hwnd);
                Marshal.StructureToPtr(wp, lParam, false);
            }
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// 定位当前承载桌面图标层（SHELLDLL_DefView）的顶层窗口：
    /// Win11 为 Progman；Win10 触发 WM_SPAWN_WORKER 挂载动态壁纸后会变为顶层 WorkerW。
    /// </summary>
    private static IntPtr FindDesktopTopLevelHost()
    {
        IntPtr progman = FindWindow("Progman", null);
        if (progman != IntPtr.Zero && FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
            return progman;

        IntPtr host = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            if (FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
            {
                host = h;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return host;
    }

    /// <summary>
    /// 计算兼容 Win10 WorkerW 架构的置底锚点：紧邻桌面图标 WorkerW 上方，避免被 HWND_BOTTOM 压到动态壁纸背后。
    /// </summary>
    private static IntPtr GetBottomInsertAfter(IntPtr selfHwnd)
    {
        IntPtr desktopHost = FindDesktopTopLevelHost();
        IntPtr progman = FindWindow("Progman", null);
        if (desktopHost == IntPtr.Zero || desktopHost == progman)
            return HWND_BOTTOM;

        IntPtr prev = GetWindow(desktopHost, GW_HWNDPREV);
        while (prev == selfHwnd)
            prev = GetWindow(prev, GW_HWNDPREV);

        if (prev == IntPtr.Zero || (GetWindowLong(prev, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0)
            return HWND_NOTOPMOST;

        return prev;
    }

    private static bool IsBuriedBelowDesktop(IntPtr selfHwnd)
    {
        IntPtr desktopHost = FindDesktopTopLevelHost();
        if (desktopHost == IntPtr.Zero) return false;

        IntPtr w = GetWindow(desktopHost, GW_HWNDNEXT);
        int guard = 0;
        while (w != IntPtr.Zero && guard++ < 64)
        {
            if (w == selfHwnd) return true;
            w = GetWindow(w, GW_HWNDNEXT);
        }
        return false;
    }

    public void SetClickThrough(bool on)
    {
        ClickThrough = on;
        if (Handle == IntPtr.Zero) return;
        var ex = GetWindowLong(Handle, GWL_EXSTYLE);
        ex = on ? (ex | WS_EX_TRANSPARENT) : (ex & ~WS_EX_TRANSPARENT);
        SetWindowLong(Handle, GWL_EXSTYLE, ex);
    }

    public void SetBottomMost(bool on)
    {
        BottomMost = on;
        if (Handle == IntPtr.Zero) return;
        if (on)
        {
            Topmost = false;
            _allowRaise = true;
            try
            {
                SetWindowPos(Handle, GetBottomInsertAfter(Handle), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
            }
            finally
            {
                _allowRaise = false;
            }
        }
    }

    public void ApplyTopmost(bool topmost)
    {
        Topmost = topmost;
        if (Handle != IntPtr.Zero && topmost)
        {
            SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
        }
    }

    protected void BeginDrag()
    {
        if (!Draggable || ClickThrough) return;
        try
        {
            DragMove();
        }
        catch
        {
            // DragMove 在鼠标已释放时会抛异常，忽略即可
        }
        DragFinished?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>给组件挂一个精简右键菜单：锁定位置 / 隐藏此组件 / 打开控制面板。</summary>
    public void EnableWidgetContextMenu(Action<bool> setEnabled)
    {
        MouseRightButtonUp += (_, e) =>
        {
            var app = (App)System.Windows.Application.Current;
            var style = (Style)System.Windows.Application.Current.FindResource("DarkMenuItem");
            var sepStyle = (Style)System.Windows.Application.Current.FindResource("DarkSeparator");
            var menu = new System.Windows.Controls.ContextMenu
            {
                Style = (Style)System.Windows.Application.Current.FindResource("DarkContextMenu")
            };

            var lockItem = new System.Windows.Controls.MenuItem
            {
                Header = "锁定组件位置",
                Style = style,
                IsCheckable = true,
                IsChecked = app.Config.Locked
            };
            lockItem.Click += (_, _) =>
            {
                app.Config.Locked = !app.Config.Locked;
                app.ApplyConfig();
                app.ConfigStore.Save(app.Config);
                app.NotifyConfigChanged();
            };
            menu.Items.Add(lockItem);

            var hide = new System.Windows.Controls.MenuItem { Header = "隐藏此组件", Style = style };
            hide.Click += (_, _) =>
            {
                setEnabled(false);
                app.ApplyConfig();
                app.ConfigStore.Save(app.Config);
                app.NotifyConfigChanged();
            };
            menu.Items.Add(hide);

            menu.Items.Add(new System.Windows.Controls.Separator { Style = sepStyle });

            var panel = new System.Windows.Controls.MenuItem { Header = "打开控制面板…", Style = style };
            panel.Click += (_, _) => app.ShowControlPanel();
            menu.Items.Add(panel);

            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            menu.IsOpen = true;
            e.Handled = true;
        };
    }
}

/// <summary>普通窗口的桌面化辅助。</summary>
public static class DesktopChrome
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_APPWINDOW = 0x00040000;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    public static void MakeToolWindow(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        var ex = GetWindowLong(handle, GWL_EXSTYLE);
        SetWindowLong(handle, GWL_EXSTYLE, (ex | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW);
    }
}
