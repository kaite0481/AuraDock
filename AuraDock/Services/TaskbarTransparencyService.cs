using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Threading;

namespace AuraDock.Services;

/// <summary>
/// 任务栏透明：按系统版本分流。
///   Windows 10 (Build &lt; 22000)：任务栏是传统 Win32 窗口，走 LegacyTaskbarAccentService（纯 SWCA，
///                                  不启动 TranslucentTB、不重启 explorer）；
///   Windows 11 (Build &gt;= 22000)：任务栏是 XAML 岛，走内嵌 TranslucentTB 便携版的 TAP 注入。
///
/// Win11 路径：托管内嵌的 TranslucentTB 便携版（GPL-3.0）。
/// 智能判断 + 手动刷新模式：
///   1) 先启动引擎并等待约 2 秒检测 explorer.exe 是否已自动注入 ExplorerTAP.dll；
///   2) 若已注入则零打扰直接生效（不杀资源管理器、不关用户文件夹窗口）；
///   3) 若确实未注入（如部分 Win11 25H2 首次环境），再自动重启一次 explorer.exe；
///   4) 同时提供手动 RestartExplorerAndReapply() 供面板/托盘按钮随时刷新。
/// </summary>
public sealed class TaskbarTransparencyService : IDisposable
{
    public static TaskbarTransparencyService Instance { get; } = new();

    #region 系统版本

    [DllImport("ntdll.dll", SetLastError = true)]
    private static extern int RtlGetVersion(ref OSVERSIONINFOEXW versionInfo);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OSVERSIONINFOEXW
    {
        public int dwOSVersionInfoSize;
        public int dwMajorVersion;
        public int dwMinorVersion;
        public int dwBuildNumber;
        public int dwPlatformId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szCSDVersion;
        public ushort wServicePackMajor;
        public ushort wServicePackMinor;
        public ushort wSuiteMask;
        public byte wProductType;
        public byte wReserved;
    }

    private static int? _build;

    /// <summary>真实系统 Build 号（绕过 manifest 兼容性声明，用 RtlGetVersion）。</summary>
    public static int OsBuild
    {
        get
        {
            if (_build.HasValue) return _build.Value;
            try
            {
                var info = new OSVERSIONINFOEXW { dwOSVersionInfoSize = Marshal.SizeOf<OSVERSIONINFOEXW>() };
                if (RtlGetVersion(ref info) == 0) { _build = info.dwBuildNumber; return _build.Value; }
            }
            catch { }
            _build = Environment.OSVersion.Version.Build;
            return _build.Value;
        }
    }

    /// <summary>Windows 10（含 1809~22H2）走 SWCA 分支；Win11 22000+ 走 TAP 分支。</summary>
    public static bool IsWindows10 => OsBuild < 22000;

    #endregion

    private const string TtbVersion = "2026.4";
    private const string ZipResource = "AuraDock.Assets.TranslucentTB.TranslucentTB-portable-x64.zip";
    private const string LicenseResource = "AuraDock.Assets.TranslucentTB.LICENSE.md";
    private const string ExeName = "TranslucentTB.exe";
    private const uint WM_CLOSE = 0x0010;

    #region Win32

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? cls, string? title);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr w, IntPtr l);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdcDest, int nXDest, int nYDest, int nWidth, int nHeight, IntPtr hdcSrc, int nXSrc, int nYSrc, uint dwRop);

    private const uint SRCCOPY = 0x00CC0020;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr param);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr attr, string? name);

    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint len);

    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Module32FirstW(IntPtr hSnapshot, ref MODULEENTRY32W lpme);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Module32NextW(IntPtr hSnapshot, ref MODULEENTRY32W lpme);

    private const uint TH32CS_SNAPMODULE = 0x00000008;
    private const uint TH32CS_SNAPMODULE32 = 0x00000010;
    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MODULEENTRY32W
    {
        public uint dwSize;
        public uint th32ModuleID;
        public uint th32ProcessID;
        public uint GlblcntUsage;
        public uint ProccntUsage;
        public IntPtr modBaseAddr;
        public uint modBaseSize;
        public IntPtr hModule;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szModule;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExePath;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
    private const int JobObjectExtendedLimitInformation = 9;

    #endregion

    private string _mode = "Off";
    private Process? _proc;
    private IntPtr _job;
    private DispatcherTimer? _watch;
    private DispatcherTimer? _welcomeTimer;
    private DispatcherTimer? _probeTimer;
    private int _restartCount;
    private DateTime _restartWindow = DateTime.MinValue;
    private bool _disposed;
    private bool _autoRestartedOnce;
    private bool _restartingExplorer;
    private int _blackStreak;
    private int _autoHealCount;
    private DateTime _lastAutoHealUtc = DateTime.MinValue;
    private DateTime _engineStartUtc = DateTime.MinValue;
    private DispatcherTimer? _visualVerifyTimer;

    public string Mode => _mode;
    public bool IsActive => _mode != "Off";
    public string Status { get; private set; } = "未开启";

    public event Action? StatusChanged;

    private TaskbarTransparencyService()
    {
        // Win10 分支的状态变化转发给面板
        LegacyTaskbarAccentService.Instance.StatusChanged += () =>
        {
            if (IsWindows10) SetStatus(LegacyTaskbarAccentService.Instance.Status);
        };
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    private void OnUserPreferenceChanged(object? sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (IsWindows10 || _disposed || _mode == "Off") return;
        // 系统深浅主题/透明设置切换后，重置自愈计数并在 2 秒后复检任务栏状态
        _autoHealCount = 0;
        _blackStreak = 0;
        Application.Current?.Dispatcher.BeginInvoke(new Action(() => ScheduleVisualHealthCheck(2200, allowImmediateAutoHeal: true)));
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (IsWindows10 || _disposed || _mode == "Off") return;
        Application.Current?.Dispatcher.BeginInvoke(new Action(() => ScheduleVisualHealthCheck(2200, allowImmediateAutoHeal: true)));
    }

    private static string BaseDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AuraDock", "ttb");
    private static string ExePath => Path.Combine(BaseDir, ExeName);
    private static string SettingsPath => Path.Combine(BaseDir, "settings.json");
    private static string VersionPath => Path.Combine(BaseDir, ".version");

    #region 对外入口

    public void Apply(string mode, bool force = false, bool afterUpgrade = false)
    {
        // Windows 10：任务栏是传统 Win32 窗口，直接走 SWCA，无需 TranslucentTB / explorer 重启
        if (IsWindows10)
        {
            _mode = Normalize(mode);
            LegacyTaskbarAccentService.Instance.Apply(_mode);
            SetStatus(LegacyTaskbarAccentService.Instance.Status);
            return;
        }

        var m = Normalize(mode);

        if (!force && !afterUpgrade && m == _mode && (m == "Off" ? _proc == null : IsEngineRunning()))
            return;

        _mode = m;
        _probeTimer?.Stop();
        _visualVerifyTimer?.Stop();
        _blackStreak = 0;

        if (m == "Off")
        {
            StopEngine();
            // Win11 严禁调用 Win10 SWCA RestoreSystemAccent()，否则会破坏 XAML 合成层导致任务栏黑不溜秋
            if (IsWindows10) RestoreSystemAccent();
            SetStatus("未开启");
            _watch?.Stop();
            return;
        }

        if (ExternalInstanceRunning())
        {
            StopEngine();
            SetStatus("检测到系统已运行外部 TranslucentTB，请先退出它");
            return;
        }

        if (!SystemTransparencyEnabled())
        {
            StopEngine();
            SetStatus("系统「透明效果」已关闭 · 点右侧去开启");
            return;
        }

        try
        {
            EnsureExtracted();
            WriteSettings(m);

            // 关键诊断：在我们启动 TranslucentTB 之前，explorer.exe 里若已残留旧进程留下的 ExplorerTAP.dll，
            // 说明这是覆盖升级/重启后的“陈旧注入态”，极易出现任务栏黑不溜秋，绝不能直接信任旧 DLL！
            bool hadStaleTapBeforeStart = !IsEngineRunning() && IsTapInjected();

            if (!IsEngineRunning())
            {
                StartEngine();
                _engineStartUtc = DateTime.UtcNow;
                StartWatch();
            }

            if (hadStaleTapBeforeStart || afterUpgrade)
            {
                SetStatus("正在验证任务栏透明状态…");
                ScheduleVisualHealthCheck(afterUpgrade ? 1600 : 1800, allowImmediateAutoHeal: true);
                return;
            }

            // 正常已运行态切换档位：如果 TAP 已注入，直接生效并顺手做一次静默视觉自检
            if (IsTapInjected())
            {
                SetStatus(ActiveStatusText(m, "已生效"));
                ScheduleVisualHealthCheck(1800, allowImmediateAutoHeal: false);
                return;
            }

            // 刚启动引擎时先等待最多 2.1 秒让 TranslucentTB 自主完成注入；若仍未注入再自动重启一次 explorer
            SetStatus("正在检测任务栏透明注入…");
            StartSmartTapProbe(m);
        }
        catch (Exception ex)
        {
            StopEngine();
            SetStatus("启动失败：" + ex.Message);
        }
    }

    /// <summary>延迟检测真实任务栏画面：若检测到任务栏卡在纯黑/不透明异常状态，自动刷新一次任务栏自愈。</summary>
    private void ScheduleVisualHealthCheck(int delayMs, bool allowImmediateAutoHeal)
    {
        if (IsWindows10 || _disposed || _mode == "Off") return;
        _visualVerifyTimer?.Stop();
        _visualVerifyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(600, delayMs)) };
        _visualVerifyTimer.Tick += (s, args) =>
        {
            ((DispatcherTimer)s!).Stop();
            if (_disposed || _mode == "Off" || _restartingExplorer) return;

            if (!IsTapInjected() || IsTaskbarVisuallyStuckDark(_mode))
            {
                if (allowImmediateAutoHeal && CanAutoHealNow())
                {
                    _autoHealCount++;
                    _lastAutoHealUtc = DateTime.UtcNow;
                    _autoRestartedOnce = true;
                    _ = ExecuteExplorerRestartAsync(isAutoHeal: true);
                    return;
                }
            }

            SetStatus(ActiveStatusText(_mode, "已生效"));
        };
        _visualVerifyTimer.Start();
    }

    private bool CanAutoHealNow()
    {
        if (_restartingExplorer || _disposed || _mode == "Off") return false;
        if (_autoHealCount >= 2) return false;
        if ((DateTime.UtcNow - _lastAutoHealUtc).TotalSeconds < 90) return false;
        return true;
    }

    /// <summary>
    /// 真实画面像素自检（约 1.5ms）：抓取 Shell_TrayWnd 空白区域及其上方 8px 桌面/窗口像素对比。
    /// 仅当任务栏整体呈现均匀纯黑/暗块且上方内容明显更亮（证明透明未生效、黑不溜秋）时才返回 true，
    /// 深色壁纸或全屏窗口场景下零误判。
    /// </summary>
    public static bool IsTaskbarVisuallyStuckDark(string targetMode)
    {
        if (IsWindows10 || targetMode == "Off") return false;

        try
        {
            // Dynamic 模式下如果有最大化窗口，任务栏变深灰毛玻璃是预期行为，跳过检测
            if (targetMode == "Dynamic")
            {
                IntPtr fg = GetForegroundWindow();
                if (fg != IntPtr.Zero && IsZoomed(fg)) return false;
            }

            IntPtr tb = FindWindow("Shell_TrayWnd", null);
            if (tb == IntPtr.Zero || !IsWindowVisible(tb)) return false;
            if (!GetWindowRect(tb, out RECT r)) return false;

            int w = r.Right - r.Left;
            int h = r.Bottom - r.Top;
            if (w < 400 || h < 24 || r.Top < 200) return false;

            int capY = r.Top - 10;
            int capH = h + 10;

            IntPtr hdcScreen = GetDC(IntPtr.Zero);
            if (hdcScreen == IntPtr.Zero) return false;
            IntPtr hdcMem = IntPtr.Zero;
            IntPtr hBmp = IntPtr.Zero;
            IntPtr hOld = IntPtr.Zero;
            try
            {
                hdcMem = CreateCompatibleDC(hdcScreen);
                if (hdcMem == IntPtr.Zero) return false;

                var bmi = new BITMAPINFO
                {
                    bmiHeader = new BITMAPINFOHEADER
                    {
                        biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                        biWidth = w,
                        biHeight = -capH, // top-down DIB
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = 0
                    }
                };
                hBmp = CreateDIBSection(hdcMem, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
                if (hBmp == IntPtr.Zero || bits == IntPtr.Zero) return false;

                hOld = SelectObject(hdcMem, hBmp);
                if (!BitBlt(hdcMem, 0, 0, w, capH, hdcScreen, r.Left, capY, SRCCOPY)) return false;

                int stride = w * 4;
                int yAbove = 2;              // r.Top - 8
                int yTopIn = 10 + 5;         // r.Top + 5
                int yMidIn = 10 + h / 2;     // r.Top + h/2

                // 在任务栏左右两侧空白区采样 20 个点（避开左小组件、居中图标区与右系统托盘）
                Span<int> xs = stackalloc int[20];
                for (int i = 0; i < 10; i++) xs[i] = (int)(w * (0.10 + i * 0.017));
                for (int i = 0; i < 10; i++) xs[10 + i] = (int)(w * (0.72 + i * 0.013));

                int valid = 0;
                int pitchBlackCount = 0;
                int darkLimit = targetMode == "Acrylic" ? 8 : 34;

                Span<int> inR = stackalloc int[20];
                Span<int> inG = stackalloc int[20];
                Span<int> inB = stackalloc int[20];
                Span<int> abR = stackalloc int[20];
                Span<int> abG = stackalloc int[20];
                Span<int> abB = stackalloc int[20];

                for (int i = 0; i < 20; i++)
                {
                    int x = Math.Clamp(xs[i], 4, w - 5);
                    int offA = yAbove * stride + x * 4;
                    int offT = yTopIn * stride + x * 4;
                    int offM = yMidIn * stride + x * 4;

                    byte tB = Marshal.ReadByte(bits, offT);
                    byte tG = Marshal.ReadByte(bits, offT + 1);
                    byte tR = Marshal.ReadByte(bits, offT + 2);

                    byte mB = Marshal.ReadByte(bits, offM);
                    byte mG = Marshal.ReadByte(bits, offM + 1);
                    byte mR = Marshal.ReadByte(bits, offM + 2);

                    // 排除恰好命中图标/按钮的点（任务栏上下两行差异过大则跳过）
                    if (Math.Abs(tR - mR) + Math.Abs(tG - mG) + Math.Abs(tB - mB) > 18) continue;

                    byte aB = Marshal.ReadByte(bits, offA);
                    byte aG = Marshal.ReadByte(bits, offA + 1);
                    byte aR = Marshal.ReadByte(bits, offA + 2);

                    inR[valid] = mR; inG[valid] = mG; inB[valid] = mB;
                    abR[valid] = aR; abG[valid] = aG; abB[valid] = aB;
                    if (mR <= 6 && mG <= 6 && mB <= 6) pitchBlackCount++;
                    valid++;
                }

                if (valid < 10) return false;

                // 计算任务栏采样点的均值颜色并判断是否为均匀暗黑实色条
                int sumR = 0, sumG = 0, sumB = 0;
                for (int i = 0; i < valid; i++) { sumR += inR[i]; sumG += inG[i]; sumB += inB[i]; }
                int avgR = sumR / valid, avgG = sumG / valid, avgB = sumB / valid;

                if (avgR > darkLimit || avgG > darkLimit || avgB > darkLimit) return false;

                int flatDark = 0;
                int aboveBrighter = 0;
                for (int i = 0; i < valid; i++)
                {
                    if (Math.Abs(inR[i] - avgR) + Math.Abs(inG[i] - avgG) + Math.Abs(inB[i] - avgB) <= 14)
                        flatDark++;

                    int inLum = (inR[i] + inG[i] + inB[i]) / 3;
                    int abLum = (abR[i] + abG[i] + abB[i]) / 3;
                    int delta = Math.Abs(abR[i] - inR[i]) + Math.Abs(abG[i] - inG[i]) + Math.Abs(abB[i] - inB[i]);
                    if (delta >= 42 && abLum >= inLum + 14)
                        aboveBrighter++;
                }

                bool isUniformDarkBar = flatDark * 100 >= valid * 85;
                if (!isUniformDarkBar) return false;

                // 场景 A：任务栏几乎整条是纯黑 (RGB<=6)，且上方至少 3 处存在可见亮色画面
                if (pitchBlackCount * 100 >= valid * 85 && aboveBrighter >= 3)
                    return true;

                // 场景 B：任务栏整条是均匀暗黑实色块 (RGB<=34)，且上方至少 35% 区域明显比任务栏更亮
                if (aboveBrighter * 100 >= valid * 35 && aboveBrighter >= 4)
                    return true;

                return false;
            }
            finally
            {
                if (hOld != IntPtr.Zero && hdcMem != IntPtr.Zero) SelectObject(hdcMem, hOld);
                if (hBmp != IntPtr.Zero) DeleteObject(hBmp);
                if (hdcMem != IntPtr.Zero) DeleteDC(hdcMem);
                ReleaseDC(IntPtr.Zero, hdcScreen);
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>手动按钮触发：重启资源管理器并重新应用当前透明档位。</summary>
    public void RestartExplorerAndReapply()
    {
        if (IsWindows10)
        {
            LegacyTaskbarAccentService.Instance.RestartExplorerAndReapply();
            SetStatus(LegacyTaskbarAccentService.Instance.Status);
            return;
        }

        if (_disposed || _restartingExplorer) return;

        if (_mode == "Off")
        {
            SetStatus("请先选择「全透明 / 毛玻璃 / 动态」档位");
            return;
        }

        _probeTimer?.Stop();
        _autoRestartedOnce = true;
        _ = ExecuteExplorerRestartAsync();
    }

    private void StartSmartTapProbe(string targetMode)
    {
        _probeTimer?.Stop();
        int ticks = 0;
        _probeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _probeTimer.Tick += (s, args) =>
        {
            if (_disposed || _mode == "Off")
            {
                ((DispatcherTimer)s!).Stop();
                return;
            }

            ticks++;
            if (IsTapInjected())
            {
                ((DispatcherTimer)s!).Stop();
                // 注入成功后重写一次 settings 触发立即刷新
                try { WriteSettings(_mode); } catch { }
                SetStatus(ActiveStatusText(_mode, "已生效"));
                return;
            }

            // 等待约 2.1 秒（6 次轮询）仍未注入 → 仅自动重启一次 explorer，不反复打扰用户
            if (ticks >= 6)
            {
                ((DispatcherTimer)s!).Stop();
                if (!_autoRestartedOnce && !_restartingExplorer)
                {
                    _autoRestartedOnce = true;
                    _ = ExecuteExplorerRestartAsync();
                }
                else
                {
                    SetStatus(ActiveStatusText(targetMode, "未检测到注入 · 可点右侧刷新"));
                }
            }
        };
        _probeTimer.Start();
    }

    private async Task ExecuteExplorerRestartAsync(bool isAutoHeal = false)
    {
        if (_disposed || _restartingExplorer) return;
        _restartingExplorer = true;
        _blackStreak = 0;

        try
        {
            SetStatus(isAutoHeal
                ? "检测到任务栏变黑异常，正在自动刷新恢复透明…"
                : "正在重启资源管理器以注入透明…");

            await Task.Run(() =>
            {
                foreach (var p in Process.GetProcessesByName("explorer"))
                {
                    try
                    {
                        p.CloseMainWindow();
                        if (!p.WaitForExit(1200)) p.Kill();
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            });

            await Task.Delay(2200);
            if (_disposed || _mode == "Off") return;

            if (!Process.GetProcessesByName("explorer").Any())
            {
                try { Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true }); }
                catch { }
                await Task.Delay(1500);
            }

            if (_disposed || _mode == "Off") return;

            if (!IsEngineRunning())
            {
                EnsureExtracted();
                WriteSettings(_mode);
                StartEngine();
                _engineStartUtc = DateTime.UtcNow;
                StartWatch();
            }

            await Task.Delay(1400);
            if (_disposed || _mode == "Off") return;

            try { WriteSettings(_mode); } catch { }

            bool ok = IsTapInjected();
            SetStatus(ok
                ? ActiveStatusText(_mode, isAutoHeal ? "已自动刷新生效" : "已生效")
                : ActiveStatusText(_mode, "已重启资源管理器"));
        }
        catch (Exception ex)
        {
            SetStatus("刷新失败：" + ex.Message);
        }
        finally
        {
            _restartingExplorer = false;
        }
    }

    /// <summary>检查当前运行中的 explorer.exe 是否已加载 TranslucentTB 的 ExplorerTAP.dll。</summary>
    public static bool IsTapInjected()
    {
        try
        {
            foreach (var p in Process.GetProcessesByName("explorer"))
            {
                try
                {
                    IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, (uint)p.Id);
                    if (snap == IntPtr.Zero || snap == INVALID_HANDLE_VALUE) continue;
                    try
                    {
                        var me = new MODULEENTRY32W { dwSize = (uint)Marshal.SizeOf<MODULEENTRY32W>() };
                        if (Module32FirstW(snap, ref me))
                        {
                            do
                            {
                                if (me.szModule.Equals("ExplorerTAP.dll", StringComparison.OrdinalIgnoreCase))
                                    return true;
                            } while (Module32NextW(snap, ref me));
                        }
                    }
                    finally { CloseHandle(snap); }
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }
        return false;
    }

    private static string ActiveStatusText(string mode, string detail) => mode switch
    {
        "Clear" => $"已开启 · 完全透明（{detail}）",
        "Acrylic" => $"已开启 · 毛玻璃（{detail}）",
        "Dynamic" => $"已开启 · 智能动态（{detail}）",
        _ => "未开启"
    };

    private static string Normalize(string mode) => mode switch
    {
        "Clear" => "Clear",
        "Acrylic" => "Acrylic",
        "Dynamic" => "Dynamic",
        _ => "Off"
    };

    private void SetStatus(string text)
    {
        if (Status == text) return;
        Status = text;
        StatusChanged?.Invoke();
    }

    #endregion

    #region 内嵌资源解压

    private static void EnsureExtracted()
    {
        if (File.Exists(ExePath) && File.Exists(VersionPath) &&
            File.ReadAllText(VersionPath).Trim() == TtbVersion)
            return;

        try
        {
            if (Directory.Exists(BaseDir)) Directory.Delete(BaseDir, true);
        }
        catch { }

        Directory.CreateDirectory(BaseDir);

        var asm = typeof(TaskbarTransparencyService).Assembly;
        using (var stream = asm.GetManifestResourceStream(ZipResource)
                            ?? throw new InvalidOperationException("内嵌的 TranslucentTB 资源缺失"))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
        {
            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;
                var target = Path.Combine(BaseDir, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, true);
            }
        }

        try
        {
            using var lic = asm.GetManifestResourceStream(LicenseResource);
            if (lic != null)
            {
                using var fs = File.Create(Path.Combine(BaseDir, "LICENSE.md"));
                lic.CopyTo(fs);
            }
        }
        catch { }

        File.WriteAllText(VersionPath, TtbVersion);
    }

    #endregion

    #region 配置生成

    private static JsonObject Appearance(string accent, string color, bool showLine) => new()
    {
        ["accent"] = accent,
        ["color"] = color,
        ["show_peek"] = false,
        ["show_line"] = showLine
    };

    private static JsonObject Disabled() => new()
    {
        ["enabled"] = false,
        ["accent"] = "clear",
        ["color"] = "#00000000",
        ["show_peek"] = false,
        ["show_line"] = false
    };

    private static void WriteSettings(string mode)
    {
        var root = new JsonObject
        {
            ["$schema"] = "https://translucenttb.github.io/settings.schema.json",
            ["hide_tray"] = true,
            ["disable_saving"] = true,
            ["verbosity"] = "warn",
            ["desktop_appearance"] = Appearance("clear", "#00000000", false),
            ["visible_window_appearance"] = Disabled(),
            ["maximized_window_appearance"] = Disabled(),
            ["start_opened_appearance"] = Disabled(),
            ["search_opened_appearance"] = Disabled(),
            ["task_view_opened_appearance"] = Disabled(),
            ["battery_saver_appearance"] = Disabled()
        };

        switch (mode)
        {
            case "Clear":
                root["desktop_appearance"] = Appearance("clear", "#00000000", false);
                break;

            case "Acrylic":
                root["desktop_appearance"] = Appearance("acrylic", "#00000055", false);
                break;

            case "Dynamic":
                var maximized = Disabled();
                maximized["enabled"] = true;
                maximized["accent"] = "acrylic";
                maximized["color"] = "#00000070";
                maximized["show_line"] = true;
                root["maximized_window_appearance"] = maximized;
                break;
        }

        File.WriteAllText(SettingsPath, root.ToJsonString(new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true
        }), new UTF8Encoding(false));
    }

    #endregion

    #region 进程托管

    public bool IsEngineRunning()
    {
        var p = _proc;
        if (p == null) return false;
        try { return !p.HasExited; } catch { return false; }
    }

    private void StartEngine()
    {
        // 如果之前有残留的本目录 TranslucentTB 实例，先干净回收，避免冲突
        CleanupStaleOwnInstances();

        var psi = new ProcessStartInfo
        {
            FileName = ExePath,
            WorkingDirectory = BaseDir,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        var p = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 TranslucentTB");
        _proc = p;

        if (_job == IntPtr.Zero) _job = CreateKillOnCloseJob();
        if (_job != IntPtr.Zero)
        {
            try { AssignProcessToJobObject(_job, p.Handle); } catch { }
        }

        p.EnableRaisingEvents = true;
        p.Exited += OnEngineExited;
        SuppressWelcomeWindow(p.Id);
    }

    private static void CleanupStaleOwnInstances()
    {
        foreach (var p in Process.GetProcessesByName("TranslucentTB"))
        {
            try
            {
                var path = p.MainModule?.FileName;
                if (!string.IsNullOrEmpty(path) &&
                    path.Equals(ExePath, StringComparison.OrdinalIgnoreCase))
                {
                    var worker = FindWindowEx(IntPtr.Zero, IntPtr.Zero, "TTB_WorkerWindow", null);
                    if (worker != IntPtr.Zero) PostMessage(worker, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    if (!p.WaitForExit(1200)) p.Kill();
                }
            }
            catch { }
            finally { p.Dispose(); }
        }
    }

    private static IntPtr CreateKillOnCloseJob()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return IntPtr.Zero;

        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;

        int len = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        IntPtr ptr = Marshal.AllocHGlobal(len);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            SetInformationJobObject(job, JobObjectExtendedLimitInformation, ptr, (uint)len);
        }
        finally { Marshal.FreeHGlobal(ptr); }
        return job;
    }

    private void StopEngine()
    {
        var p = _proc;
        _proc = null;
        if (p == null) return;

        try { p.Exited -= OnEngineExited; } catch { }

        try
        {
            if (!p.HasExited)
            {
                var worker = FindWindowEx(IntPtr.Zero, IntPtr.Zero, "TTB_WorkerWindow", null);
                if (worker != IntPtr.Zero) PostMessage(worker, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                if (!p.WaitForExit(2000)) { p.Kill(); p.WaitForExit(1000); }
            }
        }
        catch { }

        try { p.Dispose(); } catch { }

        if (_job != IntPtr.Zero) { CloseHandle(_job); _job = IntPtr.Zero; }
    }

    private void OnEngineExited(object? sender, EventArgs e)
    {
        // Exited 在线程池触发，必须切回 UI 线程创建 DispatcherTimer，否则自动恢复永远不触发
        Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_disposed || _mode == "Off") return;

            var now = DateTime.UtcNow;
            if ((now - _restartWindow).TotalSeconds > 30)
            {
                _restartWindow = now;
                _restartCount = 0;
            }
            if (_restartCount >= 2)
            {
                SetStatus("TranslucentTB 反复退出，已停止重试");
                return;
            }
            _restartCount++;

            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            timer.Tick += (s, _) =>
            {
                ((DispatcherTimer)s!).Stop();
                if (_disposed || _mode == "Off" || IsEngineRunning()) return;
                try
                {
                    WriteSettings(_mode);
                    StartEngine();
                    SetStatus(ActiveStatusText(_mode, "已自动恢复"));
                }
                catch { }
            };
            timer.Start();
        }));
    }

    private void StartWatch()
    {
        _watch ??= new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(5) };
        _watch.Tick -= OnWatchTick;
        _watch.Tick += OnWatchTick;
        if (!_watch.IsEnabled) _watch.Start();
    }

    private void OnWatchTick(object? sender, EventArgs e)
    {
        if (_mode == "Off") { _watch?.Stop(); return; }
        if (_restartingExplorer) return;

        if (!IsEngineRunning() && _proc == null)
        {
            Apply(_mode, force: true);
            return;
        }

        // 启动稳定 4 秒后，低频巡检任务栏是否意外变黑/失效；连续 2 次确认异常且未超过冷却期才自动刷新一次
        if (!IsWindows10 && (DateTime.UtcNow - _engineStartUtc).TotalSeconds >= 4 && CanAutoHealNow())
        {
            if (IsTaskbarVisuallyStuckDark(_mode))
            {
                _blackStreak++;
                if (_blackStreak >= 2)
                {
                    _blackStreak = 0;
                    _autoHealCount++;
                    _lastAutoHealUtc = DateTime.UtcNow;
                    _autoRestartedOnce = true;
                    _ = ExecuteExplorerRestartAsync(isAutoHeal: true);
                }
            }
            else
            {
                _blackStreak = 0;
            }
        }
    }

    /// <summary>只关真正的欢迎/安装窗，绝不碰 TTB_WorkerWindow / TrayWindow。</summary>
    private void SuppressWelcomeWindow(int pid)
    {
        _welcomeTimer?.Stop();
        var sw = Stopwatch.StartNew();
        _welcomeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _welcomeTimer.Tick += (s, _) =>
        {
            if (sw.Elapsed.TotalSeconds > 5) { ((DispatcherTimer)s!).Stop(); return; }

            EnumWindows((h, _) =>
            {
                GetWindowThreadProcessId(h, out uint wpid);
                if (wpid != (uint)pid || !IsWindowVisible(h)) return true;

                var cls = new StringBuilder(128);
                GetClassName(h, cls, cls.Capacity);
                var title = new StringBuilder(256);
                GetWindowText(h, title, title.Capacity);

                var clsName = cls.ToString();
                var titleText = title.ToString();

                if (clsName.Contains("Welcome", StringComparison.OrdinalIgnoreCase) ||
                    clsName.Contains("Setup", StringComparison.OrdinalIgnoreCase) ||
                    (titleText.Contains("Welcome", StringComparison.OrdinalIgnoreCase) &&
                     titleText.Contains("TranslucentTB", StringComparison.OrdinalIgnoreCase)))
                {
                    PostMessage(h, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                }
                return true;
            }, IntPtr.Zero);
        };
        _welcomeTimer.Start();
    }

    /// <summary>读取 Windows「透明效果」开关。</summary>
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

    private static bool ExternalInstanceRunning()
    {
        foreach (var p in Process.GetProcessesByName("TranslucentTB"))
        {
            try
            {
                var path = p.MainModule?.FileName;
                if (!string.IsNullOrEmpty(path) &&
                    !path.Equals(ExePath, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch { }
            finally { p.Dispose(); }
        }
        return false;
    }

    #endregion

    #region 系统样式兜底还原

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

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? cls, string? name);

    private void RestoreSystemAccent()
    {
        try
        {
            var hwnd = FindWindow("Shell_TrayWnd", null);
            if (hwnd == IntPtr.Zero) return;

            var policy = new AccentPolicy { AccentState = 0, AccentFlags = 0, GradientColor = 0, AnimationId = 0 };
            int size = Marshal.SizeOf<AccentPolicy>();
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(policy, ptr, false);
                var data = new WindowCompositionAttributeData { Attribute = 19, Data = ptr, SizeOfData = size };
                SetWindowCompositionAttribute(hwnd, ref data);
            }
            finally { Marshal.FreeHGlobal(ptr); }
        }
        catch { }
    }

    #endregion

    public void Dispose()
    {
        _disposed = true;
        try { Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged; } catch { }
        try { Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged; } catch { }
        if (IsWindows10)
        {
            try { LegacyTaskbarAccentService.Instance.Dispose(); } catch { }
        }
        _watch?.Stop();
        _welcomeTimer?.Stop();
        _probeTimer?.Stop();
        _visualVerifyTimer?.Stop();
        StopEngine();
        // Win11 下关闭 TranslucentTB 会自动干净还原任务栏，不可再调用 Win10 SWCA 导致变黑
        if (IsWindows10) RestoreSystemAccent();
    }
}
