using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;

namespace AuraDock.Services;

/// <summary>
/// Windows 10 任务栏透明（纯 SetWindowCompositionAttribute 方案）。
///
/// Win10 的任务栏是传统 Win32 窗口（Shell_TrayWnd + ToolbarWindow32），不是 Win11 的 XAML 岛，
/// 因此不需要 TranslucentTB 的 TAP 注入，也不需要重启 explorer：
///   Clear   → ACCENT_ENABLE_TRANSPARENTGRADIENT + 全透明渐变
///   Acrylic → Build &gt;= 17134 使用 ACCENT_ENABLE_ACRYLICBLURBEHIND(4) + 系统任务栏主题底色（静态任务栏无拖窗卡顿且正确着色）；
///             更早版本回退 ACCENT_ENABLE_BLURBEHIND(3)
///   Dynamic → 桌面用 Clear，检测到当前桌面存在真实最大化窗口时切 Acrylic（若系统透明已关闭则退化为纯色底色）
///
/// 通过轻量 WinEvent 钩子 + 兜底守护定时器，在 Win10 开始菜单/任务中心/窗口切换/自动隐藏重置外观后快速幂等重刷，
/// 并在关闭或退出时完整还原原生任务栏半透明效果。
/// </summary>
public sealed class LegacyTaskbarAccentService : IDisposable
{
    public static LegacyTaskbarAccentService Instance { get; } = new();

    #region Win32

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? cls, string? name);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    [DllImport("user32.dll")]
    private static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd, uint msg, IntPtr wParam, string lParam, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(
        uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    private delegate void WinEventDelegate(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    private const uint GW_OWNER = 4;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int DWMWA_CLOAKED = 14;

    private const uint RDW_INVALIDATE = 0x0001;
    private const uint RDW_ERASE = 0x0004;
    private const uint RDW_ALLCHILDREN = 0x0080;
    private const uint RDW_FRAME = 0x0400;

    private static readonly IntPtr HWND_BROADCAST = new(0xFFFF);
    private const uint WM_SETTINGCHANGE = 0x001A;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint EVENT_SYSTEM_MENUEND = 0x0005;
    private const uint EVENT_SYSTEM_MINIMIZESTART = 0x0016;
    private const uint EVENT_SYSTEM_MINIMIZEEND = 0x0017;

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public int GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    private const int WCA_ACCENT_POLICY = 19;

    // ACCENT_STATE
    private const int ACCENT_DISABLED = 0;
    private const int ACCENT_ENABLE_GRADIENT = 1;
    private const int ACCENT_ENABLE_TRANSPARENTGRADIENT = 2;
    private const int ACCENT_ENABLE_BLURBEHIND = 3;
    private const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;

    #endregion

    private readonly WinEventDelegate _winEventCallback;
    private string _mode = "Off";
    private DispatcherTimer? _guard;
    private DispatcherTimer? _dynamicTimer;
    private DispatcherTimer? _reapplyDebounce;
    private IntPtr _fgMenuHook;
    private IntPtr _minimizeHook;
    private long _lastEventApplyTick;
    private bool _hasApplied;
    private bool _disposed;
    private bool _lastMaximized;

    private LegacyTaskbarAccentService()
    {
        _winEventCallback = OnWinEvent;
    }

    public string Mode => _mode;
    public string Status { get; private set; } = "未开启";

    public event Action? StatusChanged;

    private void SetStatus(string text)
    {
        if (Status == text) return;
        Status = text;
        StatusChanged?.Invoke();
    }

    #region 对外入口

    public void Apply(string mode)
    {
        var m = mode switch
        {
            "Clear" => "Clear",
            "Acrylic" => "Acrylic",
            "Dynamic" => "Dynamic",
            _ => "Off"
        };

        _mode = m;

        if (m == "Off")
        {
            StopAllMonitoring();
            RestoreNativeTaskbar();
            SetStatus("未开启");
            return;
        }

        // Win10 的毛玻璃依赖系统「透明效果」，关闭时会退化成不透明
        if (m == "Acrylic" && !SystemTransparencyEnabled())
        {
            StopAllMonitoring();
            RestoreNativeTaskbar();
            SetStatus("系统「透明效果」已关闭，毛玻璃不可用 · 点右侧去开启");
            return;
        }

        ApplyCurrent();
        _hasApplied = true;
        EnsureWinEventHooks();

        // 守护：Win10 在开始菜单/任务中心/自动隐藏后会重置外观，结合 WinEvent 与低频兜底重刷
        _guard ??= new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(450) };
        _guard.Tick -= OnGuardTick;
        _guard.Tick += OnGuardTick;
        if (!_guard.IsEnabled) _guard.Start();

        // 动态模式：轮询是否有最大化窗口
        if (m == "Dynamic")
        {
            _dynamicTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _dynamicTimer.Tick -= OnDynamicTick;
            _dynamicTimer.Tick += OnDynamicTick;
            if (!_dynamicTimer.IsEnabled) _dynamicTimer.Start();
        }
        else
        {
            _dynamicTimer?.Stop();
        }

        SetStatus(m switch
        {
            "Clear" => "已开启 · 完全透明（Win10 原生）",
            "Acrylic" => "已开启 · 毛玻璃（Win10 原生）",
            "Dynamic" => "已开启 · 智能动态（Win10 原生）",
            _ => "未开启"
        });
    }

    /// <summary>Win10 不需要重启 explorer，保留此方法仅为接口一致。</summary>
    public void RestartExplorerAndReapply()
    {
        if (_mode == "Off")
        {
            StopAllMonitoring();
            RestoreNativeTaskbar();
            SetStatus("未开启");
            return;
        }

        if (_mode == "Acrylic" && !SystemTransparencyEnabled())
        {
            StopAllMonitoring();
            RestoreNativeTaskbar();
            SetStatus("系统「透明效果」已关闭，毛玻璃不可用 · 点右侧去开启");
            return;
        }

        ApplyCurrent();
        _hasApplied = true;
        SetStatus("已重新应用（Win10 无需重启资源管理器）");
    }

    #endregion

    #region 核心

    private void ApplyCurrent()
    {
        switch (_mode)
        {
            case "Clear":
                ApplyAccent(ACCENT_ENABLE_TRANSPARENTGRADIENT, 2, 0x00000000);
                break;

            case "Acrylic":
                ApplyAcrylic();
                break;

            case "Dynamic":
                bool max = HasMaximizedWindow();
                _lastMaximized = max;
                if (max)
                {
                    if (SystemTransparencyEnabled())
                        ApplyAcrylic();
                    else
                        ApplyAccent(ACCENT_ENABLE_GRADIENT, 2, SolidThemeColor());
                }
                else
                {
                    ApplyAccent(ACCENT_ENABLE_TRANSPARENTGRADIENT, 2, 0x00000000);
                }
                break;

            default:
                ApplyAccent(ACCENT_DISABLED, 0, 0);
                break;
        }
    }

    private static void ApplyAcrylic()
    {
        // 静态 Shell_TrayWnd 任务栏不存在拖窗卡顿问题；
        // Win10 1803+ (17134+) 用 ACCENT_ENABLE_ACRYLICBLURBEHIND(4) 才能真正按 GradientColor 着色，早期版本回退 BLURBEHIND(3)
        int state = TaskbarTransparencyService.OsBuild >= 17134
            ? ACCENT_ENABLE_ACRYLICBLURBEHIND
            : ACCENT_ENABLE_BLURBEHIND;
        ApplyAccent(state, 2, AcrylicColor());
    }

    /// <summary>把 accent 施加到主任务栏与所有副屏任务栏。</summary>
    private static void ApplyAccent(int state, int flags, int gradientColor)
    {
        var targets = GetTaskbarHandles();
        foreach (var hwnd in targets)
        {
            try
            {
                var policy = new AccentPolicy
                {
                    AccentState = state,
                    AccentFlags = flags,
                    GradientColor = gradientColor,
                    AnimationId = 0
                };

                int size = Marshal.SizeOf<AccentPolicy>();
                IntPtr ptr = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(policy, ptr, false);
                    var data = new WindowCompositionAttributeData
                    {
                        Attribute = WCA_ACCENT_POLICY,
                        Data = ptr,
                        SizeOfData = size
                    };
                    SetWindowCompositionAttribute(hwnd, ref data);
                }
                finally { Marshal.FreeHGlobal(ptr); }
            }
            catch { }
        }
    }

    /// <summary>关闭或退出时还原 Win10 原生任务栏半透明外观。</summary>
    private void RestoreNativeTaskbar()
    {
        if (!_hasApplied) return;
        _hasApplied = false;

        ApplyAccent(ACCENT_DISABLED, 0, 0);

        foreach (var hwnd in GetTaskbarHandles())
        {
            try
            {
                RedrawWindow(hwnd, IntPtr.Zero, IntPtr.Zero,
                    RDW_ERASE | RDW_INVALIDATE | RDW_FRAME | RDW_ALLCHILDREN);
            }
            catch { }
        }

        try
        {
            SendMessageTimeout(HWND_BROADCAST, WM_SETTINGCHANGE, IntPtr.Zero,
                "ImmersiveColorSet", SMTO_ABORTIFHUNG, 100, out _);
        }
        catch { }
    }

    private void EnsureWinEventHooks()
    {
        if (_disposed) return;

        if (_fgMenuHook == IntPtr.Zero)
        {
            _fgMenuHook = SetWinEventHook(
                EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_MENUEND,
                IntPtr.Zero, _winEventCallback, 0, 0,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        }

        if (_minimizeHook == IntPtr.Zero)
        {
            _minimizeHook = SetWinEventHook(
                EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZEEND,
                IntPtr.Zero, _winEventCallback, 0, 0,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        }
    }

    private void UnhookWinEvents()
    {
        if (_fgMenuHook != IntPtr.Zero)
        {
            try { UnhookWinEvent(_fgMenuHook); } catch { }
            _fgMenuHook = IntPtr.Zero;
        }

        if (_minimizeHook != IntPtr.Zero)
        {
            try { UnhookWinEvent(_minimizeHook); } catch { }
            _minimizeHook = IntPtr.Zero;
        }
    }

    private void StopAllMonitoring()
    {
        _guard?.Stop();
        _dynamicTimer?.Stop();
        _reapplyDebounce?.Stop();
        UnhookWinEvents();
    }

    private void OnWinEvent(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (_disposed || _mode == "Off") return;

        long now = Environment.TickCount64;
        if (now - _lastEventApplyTick >= 40)
        {
            _lastEventApplyTick = now;
            ApplyCurrent();
        }

        // 在 Win10 开始菜单/动作中心动画收尾后补刷一次，消除闪烁回弹
        if (_reapplyDebounce == null)
        {
            _reapplyDebounce = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(60)
            };
            _reapplyDebounce.Tick += OnDebounceTick;
        }

        _reapplyDebounce.Stop();
        _reapplyDebounce.Start();
    }

    private void OnDebounceTick(object? sender, EventArgs e)
    {
        _reapplyDebounce?.Stop();
        if (_disposed || _mode == "Off") return;
        ApplyCurrent();
    }

    private static List<IntPtr> GetTaskbarHandles()
    {
        var list = new List<IntPtr>();

        var main = FindWindow("Shell_TrayWnd", null);
        if (main != IntPtr.Zero) list.Add(main);

        // 副屏任务栏
        EnumWindows((h, _) =>
        {
            var cls = new StringBuilder(128);
            GetClassName(h, cls, cls.Capacity);
            if (cls.ToString() == "Shell_SecondaryTrayWnd") list.Add(h);
            return true;
        }, IntPtr.Zero);

        return list;
    }

    /// <summary>是否存在真实可见的最大化窗口（用于 Dynamic 模式，过滤 DWM 隐藏/最小化/工具窗口）。</summary>
    private static bool HasMaximizedWindow()
    {
        uint selfPid = (uint)Environment.ProcessId;
        bool found = false;

        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            if (IsIconic(h)) return true;
            if (!IsZoomed(h)) return true;
            if (GetWindow(h, GW_OWNER) != IntPtr.Zero) return true;
            if ((GetWindowLong(h, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return true;
            if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            GetWindowThreadProcessId(h, out uint pid);
            if (pid == 0 || pid == selfPid) return true;

            var cls = new StringBuilder(128);
            GetClassName(h, cls, cls.Capacity);
            var name = cls.ToString();
            if (name is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
                or "Windows.UI.Core.CoreWindow" or "XamlExplorerHostIslandWindow"
                or "NotifyIconOverflowWindow" or "TaskListThumbnailWnd" or "MultitaskingViewFrame")
                return true;

            found = true;
            return false;
        }, IntPtr.Zero);

        return found;
    }

    private void OnGuardTick(object? sender, EventArgs e)
    {
        if (_disposed || _mode == "Off") { _guard?.Stop(); return; }
        ApplyCurrent();
    }

    private void OnDynamicTick(object? sender, EventArgs e)
    {
        if (_disposed || _mode != "Dynamic") { _dynamicTimer?.Stop(); return; }

        bool max = HasMaximizedWindow();
        if (max == _lastMaximized) return;

        _lastMaximized = max;
        ApplyCurrent();
    }

    /// <summary>判断系统任务栏主题是否为浅色（读取 SystemUsesLightTheme，而非应用主题）。</summary>
    private static bool IsSystemLightTheme()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var v = key?.GetValue("SystemUsesLightTheme");
            if (v is int i) return i != 0;
        }
        catch { }

        return false;
    }

    /// <summary>
    /// 毛玻璃底色（ABGR 格式，SWCA 的 GradientColor 为 0xAABBGGRR，Alpha 不可为 0）：
    /// 浅色任务栏用浅灰白半透明，深色任务栏用深炭黑半透明。
    /// </summary>
    private static int AcrylicColor()
        => IsSystemLightTheme() ? unchecked((int)0x99F3F6FA) : unchecked((int)0xA614161D);

    /// <summary>Dynamic 模式下当系统「透明效果」关闭时，最大化状态使用的不透明主题色（ABGR）。</summary>
    private static int SolidThemeColor()
        => IsSystemLightTheme() ? unchecked((int)0xFFEEEEEE) : unchecked((int)0xFF14161D);

    public static bool SystemTransparencyEnabled()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var v = key?.GetValue("EnableTransparency");
            return v is int i ? i != 0 : true;
        }
        catch { return true; }
    }

    #endregion

    public void Dispose()
    {
        _disposed = true;
        StopAllMonitoring();
        RestoreNativeTaskbar();
    }
}
