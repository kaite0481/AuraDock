using System.Diagnostics;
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
///   Acrylic → ACCENT_ENABLE_BLURBEHIND（Win10 上用高斯模糊更稳，acrylic 有拖窗卡顿的已知问题）
///   Dynamic → 桌面用 Clear，检测到最大化窗口时切 Acrylic
///
/// 注意：Win10 在开始菜单/任务中心开关、任务栏自动隐藏后会重置外观，需定时重刷（幂等，不闪）。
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
    private static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    private const uint GW_OWNER = 4;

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
    private const int ACCENT_ENABLE_TRANSPARENTGRADIENT = 2;
    private const int ACCENT_ENABLE_BLURBEHIND = 3;

    #endregion

    private string _mode = "Off";
    private DispatcherTimer? _guard;
    private DispatcherTimer? _dynamicTimer;
    private bool _disposed;
    private bool _lastMaximized;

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
            _guard?.Stop();
            _dynamicTimer?.Stop();
            ApplyAccent(ACCENT_DISABLED, 0, 0);
            SetStatus("未开启");
            return;
        }

        // Win10 的毛玻璃依赖系统「透明效果」，关闭时会退化成不透明
        if (m == "Acrylic" && !SystemTransparencyEnabled())
        {
            ApplyAccent(ACCENT_DISABLED, 0, 0);
            SetStatus("系统「透明效果」已关闭，毛玻璃不可用 · 点右侧去开启");
            return;
        }

        ApplyCurrent();

        // 守护：Win10 在开始菜单/任务中心/自动隐藏后会重置外观，幂等重刷不闪
        _guard ??= new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(900) };
        _guard.Tick -= OnGuardTick;
        _guard.Tick += OnGuardTick;
        if (!_guard.IsEnabled) _guard.Start();

        // 动态模式：轮询是否有最大化窗口
        if (m == "Dynamic")
        {
            _dynamicTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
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
        ApplyCurrent();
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
                // Win10 上 acrylic(4) 有拖窗卡顿的已知问题，用高斯模糊(3)更稳；
                // 颜色跟随系统主题，避免浅色主题下糊成一块黑
                ApplyAccent(ACCENT_ENABLE_BLURBEHIND, 2, AcrylicColor());
                break;

            case "Dynamic":
                bool max = HasMaximizedWindow();
                _lastMaximized = max;
                if (max)
                    ApplyAccent(ACCENT_ENABLE_BLURBEHIND, 2, AcrylicColor());
                else
                    ApplyAccent(ACCENT_ENABLE_TRANSPARENTGRADIENT, 2, 0x00000000);
                break;

            default:
                ApplyAccent(ACCENT_DISABLED, 0, 0);
                break;
        }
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

    /// <summary>是否存在可见的最大化窗口（用于 Dynamic 模式）。</summary>
    private static bool HasMaximizedWindow()
    {
        uint selfPid = (uint)Environment.ProcessId;
        bool found = false;

        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            if (!IsZoomed(h)) return true;
            if (GetWindow(h, GW_OWNER) != IntPtr.Zero) return true;

            GetWindowThreadProcessId(h, out uint pid);
            if (pid == 0 || pid == selfPid) return true;

            var cls = new StringBuilder(128);
            GetClassName(h, cls, cls.Capacity);
            var name = cls.ToString();
            if (name is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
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

    /// <summary>
    /// 毛玻璃底色（ABGR 格式，SWCA 的 GradientColor 不是 ARGB）：
    /// 浅色主题用白色半透明，深色主题用黑色半透明。
    /// </summary>
    private static int AcrylicColor()
    {
        bool light = true;
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var v = key?.GetValue("AppsUseLightTheme");
            if (v is int i) light = i != 0;
        }
        catch { }

        // ABGR：0xAABBGGRR
        return light ? unchecked((int)0x99FFFFFF) : unchecked((int)0xB0000000);
    }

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
        _guard?.Stop();
        _dynamicTimer?.Stop();
        ApplyAccent(ACCENT_DISABLED, 0, 0);
    }
}
