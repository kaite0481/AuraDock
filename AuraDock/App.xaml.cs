using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AuraDock.Models;
using AuraDock.Services;
using AuraDock.Views;

namespace AuraDock;

public partial class App : Application
{
    private const string MutexName = @"Local\AuraDock_SingleInstance_9F2A";
    private const string ShowEventName = @"Local\AuraDock_ShowPanel_9F2A";
    private const string ExitEventName = @"Local\AuraDock_Exit_9F2A";

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr min, IntPtr max);

    private Mutex? _mutex;
    private bool _ownsMutex;
    private EventWaitHandle? _showEvent;
    private RegisteredWaitHandle? _showWait;
    private EventWaitHandle? _exitEvent;
    private RegisteredWaitHandle? _exitWait;
    private TrayIconService? _tray;
    private ControlPanelWindow? _panel;

    public static new App Current => (App)Application.Current;

    public AppConfig Config { get; private set; } = new();
    public ConfigService ConfigStore { get; private set; } = null!;

    public DockWindow? Dock { get; private set; }
    public ClockWindow? Clock { get; private set; }
    public ShortWhiteVisualizerWindow? ShortVis { get; private set; }
    public LongGradientVisualizerWindow? LongVis { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _mutex = new Mutex(true, MutexName, out bool createdNew);
        _ownsMutex = createdNew;
        if (!createdNew)
        {
            try
            {
                if (EventWaitHandle.TryOpenExisting(ShowEventName, out var ev))
                {
                    ev.Set();
                    ev.Dispose();
                }
            }
            catch { }
            Shutdown();
            return;
        }

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        _showWait = ThreadPool.RegisterWaitForSingleObject(
            _showEvent,
            (_, _) => Dispatcher.BeginInvoke(new Action(ShowControlPanel)),
            null, Timeout.Infinite, false);

        // 供安装器在升级或卸载时优雅通知退出（先恢复桌面图标与任务栏再关闭进程）
        _exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventName);
        _exitWait = ThreadPool.RegisterWaitForSingleObject(
            _exitEvent,
            (_, _) => Dispatcher.BeginInvoke(new Action(ExitApp)),
            null, Timeout.Infinite, false);

        DispatcherUnhandledException += (_, args) =>
        {
            LogError(args.Exception);
            args.Handled = true;
        };

        ConfigStore = new ConfigService();
        Config = ConfigStore.Load();
        Config.EnsureItems();

        if (e.Args.Length > 0 && e.Args[0].Equals("--preview", StringComparison.OrdinalIgnoreCase))
        {
            PreviewRenderer.RenderAll(e.Args.Length > 1 ? e.Args[1] : "preview");
            Shutdown();
            return;
        }

        if (Config.FirstRun) ApplyFirstRunScaling();

        CleanIconCache();

        ApplyConfig();
        RestoreWallpaperOnStartup();
        CreateTray();

        // 异常退出后可能残留“图标已隐藏”状态，启动时先恢复，避免用户以为图标丢了
        DesktopIconService.Instance.EnsureVisible();
        if (Config.DesktopIconsHidden)
        {
            Config.DesktopIconsHidden = false;
            ConfigStore.Save(Config);
        }

        if (Config.FirstRun)
        {
            Config.FirstRun = false;
            ConfigStore.SaveNow(Config);
            ShowControlPanel();
        }
    }

    #region 应用配置

    /// <summary>首次启动按屏幕宽度等比放大，保证 2K/4K 屏上开箱即视。</summary>
    private void ApplyFirstRunScaling()
    {
        double f = Math.Clamp(SystemParameters.PrimaryScreenWidth / 1920.0, 1.0, 1.6);
        Config.Dock.IconSize = Math.Round(Math.Clamp(48 * f, 48, 72));
        Config.Dock.Spacing = Math.Round(Math.Clamp(18 * f, 18, 26));
        Config.Clock.Scale = Math.Round(Math.Clamp(f, 1.0, 1.5), 2);
        Config.ShortVisualizer.Scale = Math.Round(Math.Clamp(f, 1.0, 1.4), 2);
        Config.LongVisualizer.Width = Math.Round(Math.Clamp(620 * f, 620, 1100));
    }

    public void ApplyConfig()
    {
        bool closedAny = false;

        // 应用栏
        if (Config.DockEnabled)
        {
            if (Dock == null)
            {
                var w = new DockWindow();
                w.Closed += (_, _) => Dock = null;
                Dock = w;
                w.Rebuild();
            }
            if (!Dock.IsVisible) Dock.Show();
            Dock.ApplySettings();
        }
        else if (Dock != null)
        {
            Dock.Close();
            Dock = null;
            closedAny = true;
        }

        // 花体时钟
        if (Config.ClockEnabled)
        {
            if (Clock == null)
            {
                var w = new ClockWindow();
                w.Closed += (_, _) => Clock = null;
                Clock = w;
            }
            if (!Clock.IsVisible) Clock.Show();
            Clock.ApplySettings();
        }
        else if (Clock != null)
        {
            Clock.Close();
            Clock = null;
            closedAny = true;
        }

        // 短白色音频条
        if (Config.ShortVisualizerEnabled)
        {
            if (ShortVis == null)
            {
                var w = new ShortWhiteVisualizerWindow();
                w.Closed += (_, _) => ShortVis = null;
                ShortVis = w;
            }
            if (!ShortVis.IsVisible) ShortVis.Show();
            ShortVis.ApplySettings();
        }
        else if (ShortVis != null)
        {
            ShortVis.Close();
            ShortVis = null;
            closedAny = true;
        }

        // 长条紫青音频条
        if (Config.LongVisualizerEnabled)
        {
            if (LongVis == null)
            {
                var w = new LongGradientVisualizerWindow();
                w.Closed += (_, _) => LongVis = null;
                LongVis = w;
            }
            if (!LongVis.IsVisible) LongVis.Show();
            LongVis.ApplySettings();
        }
        else if (LongVis != null)
        {
            LongVis.Close();
            LongVis = null;
            closedAny = true;
        }

        // 共享音频引擎（幂等开关）：两个音频条都关闭时立即彻底停采，0 音频占用
        AudioSpectrumService.Instance.SetActive(Config.ShortVisualizerEnabled || Config.LongVisualizerEnabled);

        if (Config.AutoStart != AutoStartService.IsEnabled())
            AutoStartService.SetEnabled(Config.AutoStart);

        // 任务栏透明 + 桌面图标双击 + 动态壁纸设置同步
        TaskbarTransparencyService.Instance.Apply(Config.TaskbarMode);
        DesktopIconService.Instance.SetEnabled(Config.DesktopIconToggle);
        WallpaperCatalogService.Instance.ApplySettings(Config.Wallpaper);
        WallpaperEngineService.Instance.ApplySettings(Config.Wallpaper);

        if (closedAny) ScheduleMemoryTrim();
    }

    public void ScheduleMemoryTrim()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            try
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, false);
                SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, (IntPtr)(-1), (IntPtr)(-1));
            }
            catch { }
        }));
    }

    /// <summary>图标缓存格式升级（v4 修复左上角小图标回落）后清理旧文件。</summary>
    private void CleanIconCache()
    {
        try
        {
            var dir = ConfigStore.IconCacheFolder;
            var marker = Path.Combine(dir, ".v4");
            if (File.Exists(marker)) return;

            foreach (var f in Directory.GetFiles(dir, "*.png"))
            {
                try { File.Delete(f); } catch { }
            }
            File.WriteAllText(marker, "4");
        }
        catch { }
    }

    /// <summary>配置被右键菜单等外部入口改动后，同步控制面板显示。</summary>
    public void NotifyConfigChanged()
    {
        _panel?.RefreshFromConfig();
    }

    #endregion

    #region 托盘

    private void CreateTray()
    {
        _tray = new TrayIconService(ShowControlPanel, BuildTrayMenu);
    }

    private ContextMenu? BuildTrayMenu()
    {
        var style = (Style)FindResource("DarkMenuItem");
        var sepStyle = (Style)FindResource("DarkSeparator");
        var menu = new ContextMenu { Style = (Style)FindResource("DarkContextMenu") };

        var open = new MenuItem { Header = "打开控制面板", Style = style };
        open.Click += (_, _) => ShowControlPanel();
        menu.Items.Add(open);

        var openWp = new MenuItem { Header = "打开动态壁纸库", Style = style };
        openWp.Click += (_, _) => ShowControlPanel(openWallpaperDrawer: true);
        menu.Items.Add(openWp);

        if (WallpaperEngineService.Instance.IsActive)
        {
            if (WallpaperEngineService.Instance.CurrentMediaKind == WallpaperMediaKind.Video)
            {
                bool paused = WallpaperEngineService.Instance.State == WallpaperPlaybackState.Paused;
                var pauseWp = new MenuItem { Header = paused ? "继续动态壁纸" : "暂停动态壁纸", Style = style };
                pauseWp.Click += (_, _) =>
                {
                    WallpaperEngineService.Instance.TogglePause();
                    NotifyConfigChanged();
                };
                menu.Items.Add(pauseWp);
            }

            var stopWp = new MenuItem { Header = "停止动态壁纸", Style = style };
            stopWp.Click += (_, _) =>
            {
                WallpaperEngineService.Instance.Stop();
                Config.Wallpaper.Enabled = false;
                ConfigStore.Save(Config);
                NotifyConfigChanged();
            };
            menu.Items.Add(stopWp);
        }

        menu.Items.Add(new Separator { Style = sepStyle });

        menu.Items.Add(CheckItem("应用栏", () => Config.DockEnabled, v => Config.DockEnabled = v, style));
        menu.Items.Add(CheckItem("花体时钟", () => Config.ClockEnabled, v => Config.ClockEnabled = v, style));
        menu.Items.Add(CheckItem("短白色音频条", () => Config.ShortVisualizerEnabled, v => Config.ShortVisualizerEnabled = v, style));
        menu.Items.Add(CheckItem("长条紫青音频条", () => Config.LongVisualizerEnabled, v => Config.LongVisualizerEnabled = v, style));

        menu.Items.Add(new Separator { Style = sepStyle });

        // 任务栏透明快捷子菜单
        var tbMenu = new MenuItem { Header = "任务栏透明", Style = style };
        foreach (var (mode, label) in new[] { ("Off", "关闭"), ("Clear", "全透明"), ("Acrylic", "毛玻璃"), ("Dynamic", "智能动态") })
        {
            var mi = new MenuItem
            {
                Header = label,
                Style = style,
                IsCheckable = true,
                IsChecked = string.Equals(Config.TaskbarMode, mode, StringComparison.OrdinalIgnoreCase)
            };
            var captured = mode;
            mi.Click += (_, _) =>
            {
                Config.TaskbarMode = captured;
                TaskbarTransparencyService.Instance.Apply(captured);
                ConfigStore.Save(Config);
                NotifyConfigChanged();
            };
            tbMenu.Items.Add(mi);
        }
        tbMenu.Items.Add(new Separator { Style = sepStyle });
        var refreshTb = new MenuItem
        {
            Header = TaskbarTransparencyService.IsWindows10 ? "重新应用任务栏透明" : "重启资源管理器使透明生效",
            Style = style
        };
        refreshTb.Click += (_, _) => TaskbarTransparencyService.Instance.RestartExplorerAndReapply();
        tbMenu.Items.Add(refreshTb);
        menu.Items.Add(tbMenu);

        menu.Items.Add(CheckItem("锁定组件位置", () => Config.Locked, v => Config.Locked = v, style));
        menu.Items.Add(CheckItem("双击隐藏桌面图标", () => Config.DesktopIconToggle, v =>
        {
            Config.DesktopIconToggle = v;
            DesktopIconService.Instance.SetEnabled(v);
        }, style));

        menu.Items.Add(new Separator { Style = sepStyle });

        var exit = new MenuItem { Header = "退出 AuraDock", Style = style };
        exit.Click += (_, _) => ExitApp();
        menu.Items.Add(exit);

        return menu;
    }

    private MenuItem CheckItem(string header, Func<bool> get, Action<bool> set, Style style)
    {
        var item = new MenuItem
        {
            Header = header,
            Style = style,
            IsCheckable = true,
            IsChecked = get()
        };
        item.Click += (_, _) =>
        {
            set(!get());
            ApplyConfig();
            ConfigStore.Save(Config);
            NotifyConfigChanged();
        };
        return item;
    }

    #endregion

    private void RestoreWallpaperOnStartup()
    {
        try
        {
            WallpaperCatalogService.Instance.ApplySettings(Config.Wallpaper);
            WallpaperEngineService.Instance.ApplySettings(Config.Wallpaper);
            if (!Config.Wallpaper.Enabled) return;

            var path = Config.Wallpaper.ActiveLocalPath;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                _ = WallpaperEngineService.Instance.ApplyLocalFileAsync(
                    path,
                    Config.Wallpaper.ActiveWallpaperId,
                    Config.Wallpaper.ActiveTitle);
            }
            else
            {
                Config.Wallpaper.Enabled = false;
                ConfigStore.Save(Config);
            }
        }
        catch (Exception ex)
        {
            LogError(ex);
        }
    }

    public void ShowControlPanel() => ShowControlPanel(openWallpaperDrawer: false);

    public void ShowControlPanel(bool openWallpaperDrawer)
    {
        if (_panel == null || !_panel.IsLoaded)
        {
            _panel = new ControlPanelWindow();
            _panel.Closed += (_, _) =>
            {
                _panel = null;
                ScheduleMemoryTrim();
            };
        }

        _panel.RefreshFromConfig();
        if (_panel.WindowState == WindowState.Minimized)
            _panel.WindowState = WindowState.Normal;
        if (!_panel.IsVisible) _panel.Show();
        if (openWallpaperDrawer)
            _panel.OpenWallpaperDrawer();
        _panel.Activate();
        _panel.Topmost = true;
        _panel.Topmost = false;
        _panel.Focus();
    }

    public void ExitApp()
    {
        try
        {
            ConfigStore.SaveNow(Config);
        }
        catch { }

        try { WallpaperDownloadService.Instance.CancelAll(); } catch { }
        try { WallpaperEngineService.Instance.Stop(); } catch { }
        try { TaskbarTransparencyService.Instance.Apply("Off"); } catch { }

        // 退出前务必还原：桌面图标 + 任务栏样式
        try { DesktopIconService.Instance.RestoreOnExit(); } catch { }

        _tray?.Dispose();
        _tray = null;

        AudioSpectrumService.Instance.Dispose();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { WallpaperDownloadService.Instance.CancelAll(); } catch { }
        try { WallpaperEngineService.Instance.Dispose(); } catch { }
        try { _tray?.Dispose(); } catch { }
        try { _showWait?.Unregister(null); } catch { }
        try { _showEvent?.Dispose(); } catch { }
        try { _exitWait?.Unregister(null); } catch { }
        try { _exitEvent?.Dispose(); } catch { }
        try { TaskbarTransparencyService.Instance.Dispose(); } catch { }
        try { DesktopIconService.Instance.Dispose(); } catch { }
        try { UiFeedbackService.Dispose(); } catch { }

        // 只有创建者才持有互斥体，第二个实例 ReleaseMutex 会抛异常
        if (_ownsMutex)
        {
            try { _mutex?.ReleaseMutex(); } catch { }
        }
        try { _mutex?.Dispose(); } catch { }

        base.OnExit(e);
    }

    private void LogError(Exception ex)
    {
        try
        {
            var dir = ConfigStore?.Folder ?? Path.Combine(Path.GetTempPath(), "AuraDock");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "error.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\r\n\r\n");
        }
        catch { }
    }
}
