using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using AuraDock.Models;
using AuraDock.Services;
using Microsoft.Win32;

namespace AuraDock.Views;

/// <summary>
/// 无边框全屏动态/静态桌面壁纸宿主窗口。
/// 完整实现 Windows 11 24H2/25H2 (build 26200) RaisedDesktop（Progman WS_EX_NOREDIRECTIONBITMAP）
/// 以及 Windows 10 / Windows 11 23H2 经典 WorkerW 两种桌面嵌入路径：
/// 壁纸始终位于桌面图标层（SHELLDLL_DefView）之后、原生壁纸层（WorkerW）之前，
/// 鼠标完全穿透且不抢焦点，不影响双击隐藏桌面图标、AuraDock 桌面浮窗与 TranslucentTB 透明任务栏。
/// </summary>
public partial class WallpaperHostWindow : Window
{
    #region Win32 Interop

    private const uint WM_SPAWN_WORKER = 0x052C;
    private const uint SMTO_NORMAL = 0x0000;

    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;

    private const int WS_CHILD = 0x40000000;
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_CAPTION = 0x00C00000;
    private const int WS_THICKFRAME = 0x00040000;
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_CLIPSIBLINGS = 0x04000000;
    private const int WS_CLIPCHILDREN = 0x02000000;

    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_APPWINDOW = 0x00040000;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOREDIRECTIONBITMAP = 0x00200000;
    private const uint LWA_ALPHA = 0x00000002;

    private const int WM_ERASEBKGND = 0x0014;
    private const int WM_NCHITTEST = 0x0084;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private static readonly IntPtr HTTRANSPARENT = new(-1);
    private static readonly IntPtr MA_NOACTIVATE = new(3);
    private static readonly IntPtr HWND_BOTTOM = new(1);

    private const string LayerContainerClassName = "AuraDockWallpaperLayerHost";

    private delegate IntPtr NativeWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    private static readonly NativeWndProc LayerWndProcDelegate = LayerContainerWndProc;
    private static bool _layerClassRegistered;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public NativeWndProc lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    private const int SW_HIDE = 0;

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_SHOWWINDOW = 0x0040;

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;
    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;

    private const uint SPI_GETDESKWALLPAPER = 0x0073;
    private const uint SPI_SETDESKWALLPAPER = 0x0014;
    private const uint SPIF_SENDCHANGE = 0x0002;

    private const uint RDW_INVALIDATE = 0x0001;
    private const uint RDW_ERASE = 0x0004;
    private const uint RDW_ALLCHILDREN = 0x0080;
    private const uint RDW_UPDATENOW = 0x0100;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(
        int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr hWndParent, IntPtr hWndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
        uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetParent(IntPtr hWndChild, IntPtr hWndNewParent);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool EnableWindow(IntPtr hWnd, bool bEnable);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, StringBuilder pvParam, uint fWinIni);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, string? pvParam, uint fWinIni);

    [DllImport("user32.dll")]
    private static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);

    #endregion

    internal readonly record struct DesktopTarget(
        IntPtr ParentHwnd,
        IntPtr InsertAfterHwnd,
        IntPtr BackgroundWorkerW,
        bool IsRaisedDesktop);

    private MfVideoPlayer? _mfPlayer;
    private bool _usingMfFallback;
    private int _loadGeneration;
    private IntPtr _hwnd;
    private IntPtr _layerContainer;
    private DesktopTarget _target;
    private bool _attached;
    private bool _shouldPlay;
    private bool _isVideo;
    private string? _currentPath;

    public IntPtr WindowHandle => _hwnd;
    public IntPtr LayerContainerHandle => _layerContainer;
    public IntPtr DesktopParentHandle => _target.ParentHwnd;
    public bool IsRaisedDesktop => _target.IsRaisedDesktop;

    public bool IsAttached
    {
        get
        {
            if (!_attached ||
                _hwnd == IntPtr.Zero || !IsWindow(_hwnd) ||
                _target.ParentHwnd == IntPtr.Zero || !IsWindow(_target.ParentHwnd))
                return false;

            if (_layerContainer != IntPtr.Zero)
            {
                return IsWindow(_layerContainer) &&
                       GetParent(_layerContainer) == _target.ParentHwnd &&
                       GetParent(_hwnd) == _layerContainer &&
                       (GetWindowLong(_layerContainer, GWL_EXSTYLE) & WS_EX_LAYERED) != 0;
            }

            return GetParent(_hwnd) == _target.ParentHwnd;
        }
    }

    public event Action<string>? PlaybackError;

    public WallpaperHostWindow()
    {
        InitializeComponent();
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;

        int ex = GetWindowLong(_hwnd, GWL_EXSTYLE);
        ex = (ex | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE) & ~WS_EX_APPWINDOW;
        SetWindowLong(_hwnd, GWL_EXSTYLE, ex);

        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
    }

    private static IntPtr LayerContainerWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_ERASEBKGND)
            return new IntPtr(1);
        if (msg == WM_NCHITTEST)
            return HTTRANSPARENT;
        if (msg == WM_MOUSEACTIVATE)
            return MA_NOACTIVATE;
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private static void EnsureLayerClassRegistered()
    {
        if (_layerClassRegistered) return;

        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = LayerWndProcDelegate,
            hInstance = GetModuleHandle(null),
            lpszClassName = LayerContainerClassName
        };

        // 若进程内已注册则返回 0（ERROR_CLASS_ALREADY_EXISTS），均可视为就绪
        RegisterClassEx(ref wc);
        _layerClassRegistered = true;
    }

    private void DestroyLayerContainer()
    {
        if (_layerContainer == IntPtr.Zero) return;
        IntPtr old = _layerContainer;
        _layerContainer = IntPtr.Zero;
        try
        {
            if (IsWindow(old))
            {
                ShowWindow(old, SW_HIDE);
                SetParent(old, IntPtr.Zero);
                DestroyWindow(old);
            }
        }
        catch { }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_NCHITTEST)
        {
            handled = true;
            return HTTRANSPARENT;
        }
        if (msg == WM_MOUSEACTIVATE)
        {
            handled = true;
            return MA_NOACTIVATE;
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// 按验证过的 Win11 24H2/25H2 RaisedDesktop 与 Win10 WorkerW 规范将壁纸窗口挂载到桌面图标层下方。
    /// 关键点：WPF 的 HwndTarget(AllowsTransparency=False) 会在 WM_STYLECHANGING 中强行剥离 WS_EX_LAYERED，
    /// 且 Win32 SetParent 本身也会剥离 WS_EX_LAYERED；因此在 RaisedDesktop（Progman 带 WS_EX_NOREDIRECTIONBITMAP）下，
    /// 必须由原生 Win32 分层容器作为 Progman 的 WS_CHILD，在 SetParent 之后设置 WS_EX_LAYERED + LWA_ALPHA=255，
    /// 再将 WPF 播放窗口作为该分层容器的子窗口嵌入（与系统自身 SHELLDLL_DefView -> SysListView32 架构完全一致）。
    /// </summary>
    public bool AttachToDesktop()
    {
        if (_hwnd == IntPtr.Zero) return false;

        try
        {
            DestroyLayerContainer();

            var target = ResolveDesktopHostTarget();
            if (target.ParentHwnd == IntPtr.Zero) return false;

            _target = target;

            // 准备 WPF 播放窗口为无边框子窗口
            int style = GetWindowLong(_hwnd, GWL_STYLE);
            style = (style & ~(WS_POPUP | WS_CAPTION | WS_THICKFRAME))
                    | WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS | WS_CLIPCHILDREN;
            SetWindowLong(_hwnd, GWL_STYLE, style);

            if (target.IsRaisedDesktop)
            {
                EnsureLayerClassRegistered();
                IntPtr hInst = GetModuleHandle(null);

                IntPtr container = CreateWindowEx(
                    WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT,
                    LayerContainerClassName,
                    "AuraDock Wallpaper Layer",
                    WS_POPUP | WS_CLIPSIBLINGS | WS_CLIPCHILDREN,
                    0, 0, 1, 1,
                    IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);

                if (container == IntPtr.Zero)
                {
                    _attached = false;
                    return false;
                }

                // 1) 先转为 WS_CHILD 并 SetParent 到 Progman
                SetWindowLong(container, GWL_STYLE,
                    WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS | WS_CLIPCHILDREN);
                SetParent(container, target.ParentHwnd);

                // 2) SetParent 之后再设置 WS_EX_LAYERED + LWA_ALPHA=255，确保不会被 SetParent 剥离
                SetWindowLong(container, GWL_EXSTYLE,
                    WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT);
                SetLayeredWindowAttributes(container, 0, 255, LWA_ALPHA);
                EnableWindow(container, false);

                _layerContainer = container;

                // 3) 内层 WPF 播放窗口不带 WS_EX_TRANSPARENT（穿透由外层 container + EnableWindow(false) 保障）
                int ex = GetWindowLong(_hwnd, GWL_EXSTYLE);
                ex = (ex | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE) & ~(WS_EX_APPWINDOW | WS_EX_TRANSPARENT);
                SetWindowLong(_hwnd, GWL_EXSTYLE, ex);

                SetParent(_hwnd, _layerContainer);
                EnableWindow(_hwnd, false);
            }
            else
            {
                // 经典 WorkerW 子窗口同样不设 WS_EX_TRANSPARENT（避免破坏子窗口绘制排序）；
                // 鼠标穿透由 EnableWindow(_hwnd, false) + WndProc(WM_NCHITTEST -> HTTRANSPARENT) 保障
                int ex = GetWindowLong(_hwnd, GWL_EXSTYLE);
                ex = (ex | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE) & ~(WS_EX_APPWINDOW | WS_EX_TRANSPARENT);
                SetWindowLong(_hwnd, GWL_EXSTYLE, ex);

                SetParent(_hwnd, target.ParentHwnd);
                EnableWindow(_hwnd, false);
            }

            _attached = true;
            SyncBoundsToDesktop();
            return true;
        }
        catch
        {
            DestroyLayerContainer();
            _attached = false;
            return false;
        }
    }

    /// <summary>
    /// 解析当前系统桌面宿主层级：
    /// - Win11 24H2/25H2 (Progman 具有 WS_EX_NOREDIRECTIONBITMAP)：挂到 Progman 下、置于 SHELLDLL_DefView 之后，并将 WorkerW 置底。
    /// - Win10 / Win11 &lt;24H2：枚举顶层包含 SHELLDLL_DefView 的窗口，挂到其后的背景 WorkerW 内。
    /// </summary>
    internal static DesktopTarget ResolveDesktopHostTarget()
    {
        IntPtr progman = FindWindow("Progman", null);
        if (progman == IntPtr.Zero)
            return default;

        SendMessageTimeout(progman, WM_SPAWN_WORKER, new IntPtr(0xD), new IntPtr(0x1),
            SMTO_NORMAL, 1000, out _);

        int progmanEx = GetWindowLong(progman, GWL_EXSTYLE);
        bool isRaised = (progmanEx & WS_EX_NOREDIRECTIONBITMAP) != 0;

        if (isRaised)
        {
            IntPtr shellDefView = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            IntPtr workerW = FindWindowEx(progman, IntPtr.Zero, "WorkerW", null);
            return new DesktopTarget(progman, shellDefView, workerW, IsRaisedDesktop: true);
        }

        // 经典 Win10 / Win11 22H2-23H2 路径
        IntPtr targetWorkerW = IntPtr.Zero;
        EnumWindows((topHandle, _) =>
        {
            IntPtr dv = FindWindowEx(topHandle, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (dv != IntPtr.Zero)
            {
                targetWorkerW = FindWindowEx(IntPtr.Zero, topHandle, "WorkerW", null);
                return false;
            }
            return true;
        }, IntPtr.Zero);

        if (targetWorkerW != IntPtr.Zero)
            return new DesktopTarget(targetWorkerW, IntPtr.Zero, IntPtr.Zero, IsRaisedDesktop: false);

        // 兜底：若 SHELLDLL_DefView 仍在 Progman 下
        IntPtr fallbackDefView = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
        IntPtr fallbackWorkerW = FindWindowEx(progman, IntPtr.Zero, "WorkerW", null);
        return new DesktopTarget(progman, fallbackDefView, fallbackWorkerW, IsRaisedDesktop: fallbackDefView != IntPtr.Zero);
    }

    /// <summary>按物理像素覆盖全屏/多屏虚拟桌面（含透明任务栏后方区域）。</summary>
    public void SyncBoundsToDesktop()
    {
        if (_hwnd == IntPtr.Zero || _target.ParentHwnd == IntPtr.Zero) return;

        int x = 0, y = 0;
        int w = GetSystemMetrics(SM_CXSCREEN);
        int h = GetSystemMetrics(SM_CYSCREEN);

        int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);

        if (vw > 0 && vh > 0)
        {
            var pt = new POINT { X = vx, Y = vy };
            if (ScreenToClient(_target.ParentHwnd, ref pt))
            {
                x = pt.X;
                y = pt.Y;
                w = vw;
                h = vh;
            }
        }
        else if (GetClientRect(_target.ParentHwnd, out RECT rc) &&
                 (rc.Right - rc.Left) > 0 && (rc.Bottom - rc.Top) > 0)
        {
            x = 0;
            y = 0;
            w = rc.Right - rc.Left;
            h = rc.Bottom - rc.Top;
        }

        uint flags = SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_FRAMECHANGED;
        if (_target.InsertAfterHwnd == IntPtr.Zero)
            flags |= SWP_NOZORDER;

        if (_layerContainer != IntPtr.Zero && IsWindow(_layerContainer))
        {
            if ((GetWindowLong(_layerContainer, GWL_EXSTYLE) & WS_EX_LAYERED) == 0)
            {
                SetWindowLong(_layerContainer, GWL_EXSTYLE,
                    WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT);
                SetLayeredWindowAttributes(_layerContainer, 0, 255, LWA_ALPHA);
            }

            SetWindowPos(_layerContainer, _target.InsertAfterHwnd, x, y, w, h, flags);
            SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, w, h,
                SWP_NOZORDER | SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_FRAMECHANGED);
        }
        else
        {
            SetWindowPos(_hwnd, _target.InsertAfterHwnd, x, y, w, h, flags);
        }

        // RaisedDesktop 下确保原生背景 WorkerW 始终位于我们的壁纸窗口下方
        if (_target.IsRaisedDesktop &&
            _target.BackgroundWorkerW != IntPtr.Zero &&
            IsWindow(_target.BackgroundWorkerW))
        {
            SetWindowPos(_target.BackgroundWorkerW, HWND_BOTTOM, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_attached) return;
            SyncBoundsToDesktop();
        }));
    }

    #region 媒体播放控制

    public void LoadMedia(string filePath, WallpaperMediaKind mediaKind, bool muted, double volume)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            throw new FileNotFoundException("找不到壁纸文件", filePath);

        _loadGeneration++;
        _currentPath = filePath;
        _isVideo = mediaKind == WallpaperMediaKind.Video;

        StopCurrentMedia();

        if (_isVideo)
        {
            StaticImage.Source = null;
            StaticImage.Visibility = Visibility.Collapsed;

            VideoPlayer.IsMuted = muted;
            VideoPlayer.Volume = Math.Clamp(volume, 0.0, 1.0);
            VideoPlayer.Visibility = Visibility.Visible;
            VideoPlayer.Source = new Uri(filePath, UriKind.Absolute);
            _shouldPlay = true;
            VideoPlayer.Play();
        }
        else
        {
            var bmp = LoadFrozenBitmap(filePath);
            StaticImage.Source = bmp;
            StaticImage.Visibility = Visibility.Visible;
            VideoPlayer.Visibility = Visibility.Collapsed;
            _shouldPlay = false;
        }
    }

    public void PausePlayback()
    {
        _shouldPlay = false;
        if (!_isVideo) return;
        if (_usingMfFallback)
        {
            _mfPlayer?.Pause();
            return;
        }
        try { VideoPlayer.Pause(); } catch { }
    }

    public void ResumePlayback()
    {
        if (!_isVideo || string.IsNullOrWhiteSpace(_currentPath)) return;
        _shouldPlay = true;
        if (_usingMfFallback)
        {
            _mfPlayer?.Resume();
            return;
        }
        try { VideoPlayer.Play(); } catch { }
    }

    public void SetAudio(bool muted, double volume)
    {
        try
        {
            VideoPlayer.IsMuted = muted;
            VideoPlayer.Volume = Math.Clamp(volume, 0.0, 1.0);
        }
        catch { }
    }

    public void StopCurrentMedia()
    {
        _shouldPlay = false;
        _usingMfFallback = false;

        var mf = _mfPlayer;
        _mfPlayer = null;
        if (mf != null)
        {
            try { mf.Dispose(); } catch { }
        }

        try
        {
            VideoPlayer.Stop();
            VideoPlayer.Close();
            VideoPlayer.Source = null;
            VideoPlayer.Visibility = Visibility.Collapsed;
        }
        catch { }

        try
        {
            StaticImage.Source = null;
            StaticImage.Visibility = Visibility.Collapsed;
        }
        catch { }
    }

    private bool TryActivateMfFallback(int gen)
    {
        if (gen != _loadGeneration || !_isVideo || _usingMfFallback)
            return false;
        if (string.IsNullOrWhiteSpace(_currentPath) || !File.Exists(_currentPath))
            return false;

        try
        {
            VideoPlayer.Stop();
            VideoPlayer.Close();
            VideoPlayer.Source = null;
            VideoPlayer.Visibility = Visibility.Collapsed;
        }
        catch { }

        _usingMfFallback = true;
        var player = new MfVideoPlayer(
            _currentPath,
            Dispatcher,
            bmp =>
            {
                if (gen != _loadGeneration || !_usingMfFallback) return;
                StaticImage.Source = bmp;
                StaticImage.Visibility = Visibility.Visible;
            },
            err =>
            {
                if (gen == _loadGeneration)
                    PlaybackError?.Invoke(err);
            });

        _mfPlayer = player;
        player.Start(paused: !_shouldPlay);
        return true;
    }

    public void DetachAndClose()
    {
        StopCurrentMedia();
        _attached = false;

        var oldTarget = _target;
        _target = default;

        try
        {
            if (_hwnd != IntPtr.Zero && IsWindow(_hwnd))
            {
                ShowWindow(_hwnd, SW_HIDE);
                SetParent(_hwnd, IntPtr.Zero);
            }
        }
        catch { }

        DestroyLayerContainer();

        try { Close(); } catch { }

        RefreshSystemWallpaper(oldTarget);
    }

    /// <summary>刷新系统原生壁纸，确保退出或停止后桌面立即恢复且不残留旧画面。</summary>
    internal static void RefreshSystemWallpaper(DesktopTarget oldTarget = default)
    {
        try
        {
            if (oldTarget.ParentHwnd != IntPtr.Zero && IsWindow(oldTarget.ParentHwnd))
            {
                RedrawWindow(oldTarget.ParentHwnd, IntPtr.Zero, IntPtr.Zero,
                    RDW_INVALIDATE | RDW_ERASE | RDW_ALLCHILDREN | RDW_UPDATENOW);
            }

            var progman = FindWindow("Progman", null);
            if (progman != IntPtr.Zero)
            {
                RedrawWindow(progman, IntPtr.Zero, IntPtr.Zero,
                    RDW_INVALIDATE | RDW_ERASE | RDW_ALLCHILDREN | RDW_UPDATENOW);
            }

            // 通知 Windows 刷新原生桌面壁纸（仅 SPIF_SENDCHANGE，不改写用户注册表配置）
            var sb = new StringBuilder(1024);
            if (SystemParametersInfo(SPI_GETDESKWALLPAPER, (uint)sb.Capacity, sb, 0))
            {
                var nativePath = sb.ToString();
                if (!string.IsNullOrWhiteSpace(nativePath) && File.Exists(nativePath))
                    SystemParametersInfo(SPI_SETDESKWALLPAPER, 0, nativePath, SPIF_SENDCHANGE);
                else
                    SystemParametersInfo(SPI_SETDESKWALLPAPER, 0, (string?)null, SPIF_SENDCHANGE);
            }
            else
            {
                SystemParametersInfo(SPI_SETDESKWALLPAPER, 0, (string?)null, SPIF_SENDCHANGE);
            }
        }
        catch { }
    }

    private static BitmapImage LoadFrozenBitmap(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = fs;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private void VideoPlayer_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (_usingMfFallback) return;

        // 部分 Win10 / 虚拟机驱动环境 WMP 会无报错静默丢弃视频轨（HasVideo=false / 0x0），此时主动切换至 Media Foundation 接管
        if (_isVideo && (!VideoPlayer.HasVideo || VideoPlayer.NaturalVideoWidth <= 0))
        {
            TryActivateMfFallback(_loadGeneration);
            return;
        }

        if (_shouldPlay)
        {
            try { VideoPlayer.Play(); } catch { }
        }
        else
        {
            try { VideoPlayer.Pause(); } catch { }
        }
    }

    private void VideoPlayer_MediaEnded(object sender, RoutedEventArgs e)
    {
        if (_usingMfFallback || !_shouldPlay || !_isVideo) return;
        try
        {
            VideoPlayer.Position = TimeSpan.Zero;
            VideoPlayer.Play();
        }
        catch { }
    }

    private void VideoPlayer_MediaFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        if (_isVideo && !_usingMfFallback && TryActivateMfFallback(_loadGeneration))
            return;

        var msg = e.ErrorException?.Message ?? "媒体解码失败（仅支持 H.264 MP4/WMV/MOV 或常见图片格式）";
        PlaybackError?.Invoke(msg);
    }

    protected override void OnClosed(EventArgs e)
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        StopCurrentMedia();
        DestroyLayerContainer();
        base.OnClosed(e);
    }

    #endregion
}
