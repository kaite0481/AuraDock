using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using AuraDock.Models;
using AuraDock.Views;

namespace AuraDock.Services;

/// <summary>
/// 动态壁纸引擎单例：管理 WallpaperHostWindow 生命周期、播放/暂停/音量控制、
/// 全屏与最大化前台应用自动暂停看门狗（SHQueryUserNotificationState + 窗口覆盖双重检测），
/// 以及资源管理器重启后的自动重新挂载。
/// </summary>
public sealed class WallpaperEngineService : IDisposable
{
    public static WallpaperEngineService Instance { get; } = new();

    #region Win32 Fullscreen & Notification State Detection

    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const int DWMWA_CLOAKED = 14;

    private enum QUERY_USER_NOTIFICATION_STATE
    {
        QUNS_NOT_PRESENT = 1,
        QUNS_BUSY = 2,
        QUNS_RUNNING_D3D_FULL_SCREEN = 3,
        QUNS_PRESENTATION_MODE = 4,
        QUNS_ACCEPTS_NOTIFICATIONS = 5,
        QUNS_QUIET_TIME = 6,
        QUNS_APP = 7
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out QUERY_USER_NOTIFICATION_STATE pquns);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    #endregion

    private WallpaperHostWindow? _host;
    private DispatcherTimer? _watchdog;
    private bool _disposed;

    private bool _isActive;
    private bool _isPausedByUser;
    private bool _isAutoPaused;
    private bool _isMuted = true;
    private double _volume = 0.35;
    private bool _pauseOnFullscreen = true;
    private string? _currentId;
    private string? _currentTitle;
    private string? _currentLocalPath;
    private WallpaperMediaKind _mediaKind = WallpaperMediaKind.Video;
    private string? _lastError;

    public event Action? StateChanged;

    public WallpaperPlaybackState State
    {
        get
        {
            if (!_isActive) return WallpaperPlaybackState.Stopped;
            if (!string.IsNullOrWhiteSpace(_lastError)) return WallpaperPlaybackState.Error;
            if (_isPausedByUser) return WallpaperPlaybackState.Paused;
            if (_isAutoPaused) return WallpaperPlaybackState.PausedByFullscreen;
            return WallpaperPlaybackState.Playing;
        }
    }

    public bool IsActive => _isActive;
    public bool IsPlaying => State == WallpaperPlaybackState.Playing;
    public bool IsMuted => _isMuted;
    public double Volume => _volume;
    public bool PauseOnFullscreen => _pauseOnFullscreen;
    public string? CurrentWallpaperId => _currentId;
    public string? CurrentTitle => _currentTitle;
    public string? CurrentLocalPath => _currentLocalPath;
    public WallpaperMediaKind CurrentMediaKind => _mediaKind;
    public string? LastError => _lastError;

    public string StatusText => State switch
    {
        WallpaperPlaybackState.Stopped => "未启用动态壁纸",
        WallpaperPlaybackState.Error => $"播放异常：{_lastError}",
        WallpaperPlaybackState.Paused => "已暂停",
        WallpaperPlaybackState.PausedByFullscreen => "全屏应用运行 · 自动暂停",
        WallpaperPlaybackState.Playing => _mediaKind == WallpaperMediaKind.Image ? "静态壁纸展示中" : "播放中",
        _ => "未启用"
    };

    private WallpaperEngineService() { }

    /// <summary>同步来自 AppConfig.Wallpaper 的音频与自动暂停偏好。</summary>
    public void ApplySettings(WallpaperSettings settings)
    {
        if (settings == null) return;
        _isMuted = settings.Muted;
        _volume = Math.Clamp(settings.Volume, 0.0, 1.0);
        _pauseOnFullscreen = settings.PauseOnFullscreen;

        RunOnUi(() =>
        {
            _host?.SetAudio(_isMuted, _volume);
            if (!_pauseOnFullscreen && _isAutoPaused)
            {
                _isAutoPaused = false;
                if (_isActive && !_isPausedByUser)
                    _host?.ResumePlayback();
            }
            UpdateWatchdogState();
            NotifyStateChanged();
        });
    }

    /// <summary>应用本地视频或图片文件到桌面壁纸层。</summary>
    public Task<bool> ApplyLocalFileAsync(string path, string? id = null, string? title = null)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        RunOnUi(() =>
        {
            try
            {
                if (_disposed || string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    _lastError = "壁纸文件不存在";
                    NotifyStateChanged();
                    tcs.TrySetResult(false);
                    return;
                }

                var mediaKind = WallpaperDownloadService.DetectMediaKind(path, WallpaperMediaKind.Video);

                EnsureHostWindow();
                if (_host == null)
                {
                    _lastError = "无法创建桌面壁纸宿主窗口";
                    NotifyStateChanged();
                    tcs.TrySetResult(false);
                    return;
                }

                if (!_host.IsAttached)
                    _host.AttachToDesktop();

                _currentId = string.IsNullOrWhiteSpace(id) ? Path.GetFileNameWithoutExtension(path) : id;
                _currentTitle = string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(path) : title;
                _currentLocalPath = path;
                _mediaKind = mediaKind;
                _isActive = true;
                _isPausedByUser = false;
                _isAutoPaused = false;
                _lastError = null;

                _host.LoadMedia(path, mediaKind, _isMuted, _volume);
                _host.SyncBoundsToDesktop();

                UpdateWatchdogState();
                NotifyStateChanged();
                tcs.TrySetResult(true);
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                NotifyStateChanged();
                tcs.TrySetResult(false);
            }
        });

        return tcs.Task;
    }

    public void Pause()
    {
        RunOnUi(() =>
        {
            if (!_isActive) return;
            _isPausedByUser = true;
            _host?.PausePlayback();
            NotifyStateChanged();
        });
    }

    public void Resume()
    {
        RunOnUi(() =>
        {
            if (!_isActive) return;
            _isPausedByUser = false;
            if (!_isAutoPaused)
                _host?.ResumePlayback();
            NotifyStateChanged();
        });
    }

    public void TogglePause()
    {
        RunOnUi(() =>
        {
            if (!_isActive) return;
            if (_isPausedByUser)
            {
                _isPausedByUser = false;
                if (!_isAutoPaused) _host?.ResumePlayback();
            }
            else
            {
                _isPausedByUser = true;
                _host?.PausePlayback();
            }
            NotifyStateChanged();
        });
    }

    /// <summary>停止动态壁纸，卸载宿主窗口并立即刷新恢复系统原生壁纸。</summary>
    public void Stop()
    {
        RunOnUi(() =>
        {
            StopWatchdog();

            var host = _host;
            _host = null;
            if (host != null)
            {
                host.PlaybackError -= OnHostPlaybackError;
                host.DetachAndClose();
            }

            _isActive = false;
            _isPausedByUser = false;
            _isAutoPaused = false;
            _currentId = null;
            _currentTitle = null;
            _currentLocalPath = null;
            _lastError = null;

            NotifyStateChanged();
        });
    }

    public void SetVolume(double vol)
    {
        _volume = Math.Clamp(vol, 0.0, 1.0);
        RunOnUi(() =>
        {
            _host?.SetAudio(_isMuted, _volume);
            NotifyStateChanged();
        });
    }

    public void SetMuted(bool muted)
    {
        _isMuted = muted;
        RunOnUi(() =>
        {
            _host?.SetAudio(_isMuted, _volume);
            NotifyStateChanged();
        });
    }

    public void SetPauseOnFullscreen(bool enabled)
    {
        _pauseOnFullscreen = enabled;
        RunOnUi(() =>
        {
            if (!enabled && _isAutoPaused)
            {
                _isAutoPaused = false;
                if (_isActive && !_isPausedByUser)
                    _host?.ResumePlayback();
            }
            UpdateWatchdogState();
            NotifyStateChanged();
        });
    }

    #region 宿主窗口与看门狗

    private void EnsureHostWindow()
    {
        if (_host != null && _host.IsLoaded && _host.IsAttached)
            return;

        if (_host != null)
        {
            try
            {
                _host.PlaybackError -= OnHostPlaybackError;
                _host.DetachAndClose();
            }
            catch { }
            _host = null;
        }

        var w = new WallpaperHostWindow();
        w.PlaybackError += OnHostPlaybackError;
        w.Show();
        w.AttachToDesktop();
        _host = w;
    }

    private void OnHostPlaybackError(string message)
    {
        _lastError = message;
        NotifyStateChanged();
    }

    private void UpdateWatchdogState()
    {
        if (_isActive)
        {
            if (_watchdog == null)
            {
                _watchdog = new DispatcherTimer(DispatcherPriority.Background)
                {
                    Interval = TimeSpan.FromMilliseconds(1200)
                };
                _watchdog.Tick += OnWatchdogTick;
            }
            if (!_watchdog.IsEnabled)
                _watchdog.Start();
        }
        else
        {
            StopWatchdog();
        }
    }

    private void StopWatchdog()
    {
        _watchdog?.Stop();
    }

    private void OnWatchdogTick(object? sender, EventArgs e)
    {
        if (_disposed || !_isActive)
        {
            StopWatchdog();
            return;
        }

        // 1) 资源管理器重启自愈（例如触发 TranslucentTB 刷新重启 explorer.exe 后自动恢复动态壁纸）
        if (_host == null || !_host.IsAttached)
        {
            if (!string.IsNullOrWhiteSpace(_currentLocalPath) && File.Exists(_currentLocalPath))
            {
                var target = WallpaperHostWindow.ResolveDesktopHostTarget();
                if (target.ParentHwnd != IntPtr.Zero)
                {
                    try
                    {
                        EnsureHostWindow();
                        _host?.LoadMedia(_currentLocalPath, _mediaKind, _isMuted, _volume);
                        if (_isPausedByUser || _isAutoPaused)
                            _host?.PausePlayback();
                    }
                    catch { }
                }
            }
            return;
        }

        // 2) 全屏/最大化应用自动暂停（仅对视频媒体生效）
        if (_mediaKind != WallpaperMediaKind.Video) return;

        if (!_pauseOnFullscreen)
        {
            if (_isAutoPaused)
            {
                _isAutoPaused = false;
                if (!_isPausedByUser) _host.ResumePlayback();
                NotifyStateChanged();
            }
            return;
        }

        bool occluding = IsForegroundAppOccludingDesktop();
        if (occluding && !_isAutoPaused)
        {
            _isAutoPaused = true;
            if (!_isPausedByUser) _host.PausePlayback();
            NotifyStateChanged();
        }
        else if (!occluding && _isAutoPaused)
        {
            _isAutoPaused = false;
            if (!_isPausedByUser) _host.ResumePlayback();
            NotifyStateChanged();
        }
    }

    private static bool IsForegroundAppOccludingDesktop()
    {
        try
        {
            // 先查系统全屏通知状态（精准识别独占 Direct3D 游戏与演示全屏）
            if (SHQueryUserNotificationState(out var qstate) == 0)
            {
                if (qstate is QUERY_USER_NOTIFICATION_STATE.QUNS_BUSY
                    or QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN
                    or QUERY_USER_NOTIFICATION_STATE.QUNS_PRESENTATION_MODE)
                {
                    // 仍排除 AuraDock 自身为前台窗口的情况
                    IntPtr fgCheck = GetForegroundWindow();
                    if (fgCheck != IntPtr.Zero)
                    {
                        GetWindowThreadProcessId(fgCheck, out uint fgPid);
                        if (fgPid != (uint)Environment.ProcessId)
                            return true;
                    }
                    else
                    {
                        return true;
                    }
                }
            }

            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero || !IsWindowVisible(fg) || IsIconic(fg))
                return false;

            // 忽略 AuraDock 自身窗口
            GetWindowThreadProcessId(fg, out uint pid);
            if (pid == (uint)Environment.ProcessId)
                return false;

            // 忽略系统桌面与任务栏外壳
            var cls = new StringBuilder(128);
            GetClassName(fg, cls, cls.Capacity);
            var clsName = cls.ToString();
            if (clsName is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
                or "NotifyIconOverflowWindow" or "Windows.UI.Core.CoreWindow" or "XamlExplorerHostIslandWindow")
                return false;

            // 忽略 DWM Cloaked 隐形 UWP 窗口
            if (DwmGetWindowAttribute(fg, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return false;

            if (DwmGetWindowAttribute(fg, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT rect, Marshal.SizeOf<RECT>()) != 0)
            {
                if (!GetWindowRect(fg, out rect)) return false;
            }

            if (rect.Width <= 0 || rect.Height <= 0) return false;

            IntPtr monitor = MonitorFromWindow(fg, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(monitor, ref mi)) return false;

            // 全屏游戏/全屏视频覆盖完整屏幕
            if (rect.Width >= mi.rcMonitor.Width - 12 &&
                rect.Height >= mi.rcMonitor.Height - 12)
                return true;

            // 最大化前台窗口覆盖完整工作区
            if (IsZoomed(fg) &&
                rect.Width >= mi.rcWork.Width - 12 &&
                rect.Height >= mi.rcWork.Height - 12)
                return true;

            return false;
        }
        catch
        {
            return false;
        }
    }

    #endregion

    private void NotifyStateChanged()
    {
        StateChanged?.Invoke();
    }

    private static void RunOnUi(Action action)
    {
        var disp = Application.Current?.Dispatcher;
        if (disp == null || disp.CheckAccess())
            action();
        else
            disp.Invoke(action);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
