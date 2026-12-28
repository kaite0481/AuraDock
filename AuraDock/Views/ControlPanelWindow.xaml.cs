using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AuraDock.Models;
using AuraDock.Services;
using Microsoft.Win32;

namespace AuraDock.Views;

public partial class ControlPanelWindow : Window
{
    private bool _loading;
    private SupportAuthorWindow? _supportWindow;
    private SystemOptimizerWindow? _optimizerWindow;
    private UpdateWindow? _updateWindow;
    private FeedbackWindow? _feedbackWindow;
    private EasterEggWindow? _easterWindow;
    private int _logoTapCount;
    private DateTime _lastLogoTapUtc = DateTime.MinValue;
    private System.Windows.Threading.DispatcherTimer? _hintTimer;

    private App Host => (App)Application.Current;
    private AppConfig Cfg => Host.Config;

    public ControlPanelWindow()
    {
        _loading = true;
        InitializeComponent();
        TrayIconService.SyncWindowIcons(this);
        // 注意：不再设 WS_EX_TOOLWINDOW，让控制中心正常显示在 Windows 任务栏与 Alt+Tab 中
        Loaded += (_, _) =>
        {
            RefreshFromConfig();
            ApplyWorkAreaBounds();
            CenterOnScreen();
            if (Cfg.Wallpaper.SidebarOpen)
                OpenWallpaperDrawer();
        };

        TaskbarTransparencyService.Instance.StatusChanged += OnTaskbarStatusChanged;
        UpdateService.Instance.UpdateStateChanged += OnUpdateStateChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        // 关闭时退订静态事件，彻底消除控制面板关闭后无法被 GC 回收的内存泄漏
        Closed += (_, _) =>
        {
            TaskbarTransparencyService.Instance.StatusChanged -= OnTaskbarStatusChanged;
            UpdateService.Instance.UpdateStateChanged -= OnUpdateStateChanged;
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            _hintTimer?.Stop();
        };
    }

    public void RefreshFromConfig()
    {
        _loading = true;
        try
        {
            var c = Cfg;
            DockToggle.IsChecked = c.DockEnabled;
            ClockToggle.IsChecked = c.ClockEnabled;
            ShortToggle.IsChecked = c.ShortVisualizerEnabled;
            LongToggle.IsChecked = c.LongVisualizerEnabled;

            DockIconSize.Value = c.Dock.IconSize;
            DockOpacity.Value = c.Dock.Opacity;
            DockCeramicBase.IsChecked = c.Dock.CeramicBase;
            DockReflection.IsChecked = c.Dock.ShowReflection;
            DockHover.IsChecked = c.Dock.HoverMagnify;

            ClockScale.Value = c.Clock.Scale;
            ClockOpacity.Value = c.Clock.Opacity;

            ShortScale.Value = c.ShortVisualizer.Scale;
            ShortCount.Value = c.ShortVisualizer.BarCount;
            ShortSens.Value = c.ShortVisualizer.Sensitivity;

            LongWidth.Value = c.LongVisualizer.Width;
            LongHeight.Value = c.LongVisualizer.MaxHeight;
            LongSens.Value = c.LongVisualizer.Sensitivity;
            LongGlow.IsChecked = c.LongVisualizer.Glow;

            LockToggle.IsChecked = c.Locked;
            TopmostToggle.IsChecked = c.DockTopmost;
            AutoStartToggle.IsChecked = AutoStartService.IsEnabled();
            DesktopIconToggle.IsChecked = c.DesktopIconToggle;
            SoundFeedbackToggle.IsChecked = c.SoundFeedback;

            TbOff.IsChecked = c.TaskbarMode == "Off";
            TbClear.IsChecked = c.TaskbarMode == "Clear";
            TbAcrylic.IsChecked = c.TaskbarMode == "Acrylic";
            TbDynamic.IsChecked = c.TaskbarMode == "Dynamic";

            UpdateValueLabels();
        }
        finally
        {
            _loading = false;
        }

        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        string verText = ver != null ? $"v{ver.Major}.{ver.Minor}.{ver.Build}" : "v4.6.0";
        FooterText.Text = $"{verText} · 配置：{Host.ConfigStore.FilePath}";
        FooterText.ToolTip = Host.ConfigStore.FilePath;
        EnableTransparencyBtn.Visibility =
            TaskbarTransparencyService.SystemTransparencyEnabled() ? Visibility.Collapsed : Visibility.Visible;
        // Win10 走 SWCA，无需重启资源管理器，隐藏该按钮
        RestartExplorerBtn.Visibility = (Cfg.TaskbarMode == "Off" || TaskbarTransparencyService.IsWindows10)
            ? Visibility.Collapsed : Visibility.Visible;
        RefreshOptimizerCard();
        RefreshUpdateBadge();
        WallpaperDrawer?.SyncPlaybackBar();
    }

    private void ShellClipGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 2 && e.NewSize.Height > 2)
            ShellClipGrid.Clip = new RectangleGeometry(new Rect(0, 0, e.NewSize.Width, e.NewSize.Height), 21, 21);
    }

    private void OnUpdateStateChanged()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (IsLoaded) RefreshUpdateBadge();
        }));
    }

    private void RefreshUpdateBadge()
    {
        if (CheckUpdateBtn?.Template == null) return;
        CheckUpdateBtn.ApplyTemplate();
        bool hasUpd = UpdateService.Instance.HasUpdate;
        var latest = UpdateService.Instance.LatestRelease;

        if (CheckUpdateBtn.Template.FindName("UpdateDot", CheckUpdateBtn) is FrameworkElement dot)
            dot.Visibility = hasUpd ? Visibility.Visible : Visibility.Collapsed;
        if (CheckUpdateBtn.Template.FindName("UpdateBtnText", CheckUpdateBtn) is TextBlock txt)
        {
            txt.Text = hasUpd && latest != null ? $"发现新版 {latest.TagName}" : "检查更新";
            txt.Foreground = hasUpd
                ? new SolidColorBrush(Color.FromRgb(0x1B, 0x6B, 0x5A))
                : new SolidColorBrush(Color.FromRgb(0x3A, 0x30, 0x27));
        }
    }

    private void RefreshOptimizerCard()
    {
        var os = SystemOptimizerCatalog.DetectOs();
        OptimizerOsBadge.Text = os.ShortBadge;

        var opt = Cfg.Optimizer;
        if (opt.LastOptimizedUtc.HasValue)
        {
            var local = opt.LastOptimizedUtc.Value.ToLocalTime();
            string timeText = local.Date == DateTime.Today
                ? $"今天 {local:HH:mm}"
                : $"{local:MM-dd HH:mm}";
            string freedText = opt.LastFreedBytes > 0
                ? $" · 释放 {SystemOptimizerCatalog.FormatBytes(opt.LastFreedBytes)}"
                : "";
            OptimizerSubText.Text = $"上次优化：{timeText}{freedText}";
        }
        else
        {
            OptimizerSubText.Text = $"适配 {os.ShortBadge} · 提速与安全清理";
        }

        OptimizerRestoreRow.Visibility = SystemOptimizerService.Instance.HasBackup()
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdateValueLabels()
    {
        DockIconSizeValue.Text = $"{Cfg.Dock.IconSize:0} px";
        DockOpacityValue.Text = $"{Cfg.Dock.Opacity * 100:0}%";
        ClockScaleValue.Text = $"{Cfg.Clock.Scale:0.00}×";
        ClockOpacityValue.Text = $"{Cfg.Clock.Opacity * 100:0}%";
        ShortScaleValue.Text = $"{Cfg.ShortVisualizer.Scale:0.00}×";
        ShortCountValue.Text = $"{Cfg.ShortVisualizer.BarCount} 个";
        ShortSensValue.Text = $"{Cfg.ShortVisualizer.Sensitivity:0.0}";
        LongWidthValue.Text = $"{Cfg.LongVisualizer.Width:0} px";
        LongHeightValue.Text = $"{Cfg.LongVisualizer.MaxHeight:0} px";
        LongSensValue.Text = $"{Cfg.LongVisualizer.Sensitivity:0.0}";

        HoverEffectBtn.Content = DockEffects.NameOf(Cfg.Dock.HoverEffect);
        string tbStatus = TaskbarTransparencyService.Instance.Status;
        if (tbStatus == "未开启" && !string.Equals(Cfg.TaskbarMode, "Off", StringComparison.OrdinalIgnoreCase))
        {
            tbStatus = Cfg.TaskbarMode switch
            {
                "Clear" => "已开启 · 全透明",
                "Acrylic" => "已开启 · 毛玻璃",
                "Dynamic" => "已开启 · 智能动态",
                _ => tbStatus
            };
        }
        TaskbarStatus.Text = tbStatus;
        // Win10 走 SWCA，无需重启资源管理器，隐藏该按钮
        RestartExplorerBtn.Visibility = (Cfg.TaskbarMode == "Off" || TaskbarTransparencyService.IsWindows10)
            ? Visibility.Collapsed : Visibility.Visible;
        DateFormatBtn.Content = Cfg.Clock.DateFormat == "zh" ? "中文 · 6月30日" : "英文 · 30 June";
        ShortModeBtn.Content = Cfg.ShortVisualizer.GrowthMode == "symmetric" ? "双向居中" : "向上生长";
        LongModeBtn.Content = Cfg.LongVisualizer.GrowthMode == "symmetric" ? "双向居中" : "向上生长";
    }

    private void Apply()
    {
        Host.ApplyConfig();
        Host.ConfigStore.Save(Cfg);
    }

    #region 组件开关

    private void DockToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        Cfg.DockEnabled = DockToggle.IsChecked == true;
        UiFeedbackService.PlaySwitch(Cfg.DockEnabled);
        Apply();
    }

    private void ClockToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        Cfg.ClockEnabled = ClockToggle.IsChecked == true;
        UiFeedbackService.PlaySwitch(Cfg.ClockEnabled);
        Apply();
    }

    private void ShortToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        Cfg.ShortVisualizerEnabled = ShortToggle.IsChecked == true;
        UiFeedbackService.PlaySwitch(Cfg.ShortVisualizerEnabled);
        Apply();
    }

    private void LongToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        Cfg.LongVisualizerEnabled = LongToggle.IsChecked == true;
        UiFeedbackService.PlaySwitch(Cfg.LongVisualizerEnabled);
        Apply();
    }

    #endregion

    #region 折叠（丝滑箭头旋转 + 抽屉淡入滑出）

    private static void TogglePanel(FrameworkElement panel, Button chevron)
    {
        bool expand = panel.Visibility != Visibility.Visible;
        UiFeedbackService.PlayExpand(expand);

        // 顺滑旋转折叠箭头 0° ↔ 180°
        if (chevron.RenderTransform is not RotateTransform rot)
        {
            chevron.RenderTransformOrigin = new Point(0.5, 0.5);
            rot = new RotateTransform(0);
            chevron.RenderTransform = rot;
        }
        rot.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(expand ? 180 : 0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });

        if (expand)
        {
            panel.Visibility = Visibility.Visible;
            var tx = new TranslateTransform(0, -6);
            panel.RenderTransform = tx;
            panel.Opacity = 0;

            panel.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
            tx.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-6, 0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }
        else
        {
            panel.Visibility = Visibility.Collapsed;
        }
    }

    private void DockChevron_Click(object sender, RoutedEventArgs e) => TogglePanel(DockPanel, DockChevron);
    private void ClockChevron_Click(object sender, RoutedEventArgs e) => TogglePanel(ClockPanel, ClockChevron);
    private void ShortChevron_Click(object sender, RoutedEventArgs e) => TogglePanel(ShortPanel, ShortChevron);
    private void LongChevron_Click(object sender, RoutedEventArgs e) => TogglePanel(LongPanel, LongChevron);

    #endregion

    #region 应用栏

    private void DockIconSize_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        Cfg.Dock.IconSize = Math.Round(e.NewValue);
        UiFeedbackService.PlayTick();
        UpdateValueLabels();
        Apply();
    }

    private void DockOpacity_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        Cfg.Dock.Opacity = e.NewValue;
        UiFeedbackService.PlayTick();
        UpdateValueLabels();
        Apply();
    }

    private void DockOption_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool on = sender is System.Windows.Controls.Primitives.ToggleButton tb && tb.IsChecked == true;
        UiFeedbackService.PlaySwitch(on);
        Cfg.Dock.CeramicBase = DockCeramicBase.IsChecked == true;
        Cfg.Dock.ShowReflection = DockReflection.IsChecked == true;
        Cfg.Dock.HoverMagnify = DockHover.IsChecked == true;
        Apply();
    }

    private void DockCenter_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        Cfg.DockPlacement = new Placement();
        Host.Dock?.CenterOnScreen();
        Apply();
    }

    private void DockRestore_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        Cfg.EnsureItems();
        var items = Cfg.Items!;
        if (!items.Any(i => i.Kind == DockItemKind.ThisPC))
            items.Insert(0, new DockItem { Name = "此电脑", Kind = DockItemKind.ThisPC });
        if (!items.Any(i => i.Kind == DockItemKind.RecycleBin))
            items.Add(new DockItem { Name = "回收站", Kind = DockItemKind.RecycleBin });

        Host.Dock?.Rebuild();
        Apply();
    }

    #endregion

    #region 时钟

    private void ClockScale_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        Cfg.Clock.Scale = e.NewValue;
        UiFeedbackService.PlayTick();
        UpdateValueLabels();
        Apply();
    }

    private void ClockOpacity_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        Cfg.Clock.Opacity = e.NewValue;
        UiFeedbackService.PlayTick();
        UpdateValueLabels();
        Apply();
    }

    private void DateFormat_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        Cfg.Clock.DateFormat = Cfg.Clock.DateFormat == "zh" ? "en" : "zh";
        UpdateValueLabels();
        Apply();
    }

    #endregion

    #region 短白色音频条

    private void ShortScale_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        Cfg.ShortVisualizer.Scale = e.NewValue;
        UiFeedbackService.PlayTick();
        UpdateValueLabels();
        Apply();
    }

    private void ShortCount_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        Cfg.ShortVisualizer.BarCount = (int)Math.Round(e.NewValue);
        UiFeedbackService.PlayTick();
        UpdateValueLabels();
        Apply();
    }

    private void ShortSens_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        Cfg.ShortVisualizer.Sensitivity = e.NewValue;
        UiFeedbackService.PlayTick();
        UpdateValueLabels();
        Apply();
    }

    private void ShortMode_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        Cfg.ShortVisualizer.GrowthMode = Cfg.ShortVisualizer.GrowthMode == "symmetric" ? "upward" : "symmetric";
        UpdateValueLabels();
        Apply();
    }

    #endregion

    #region 长条紫青音频条

    private void LongWidth_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        Cfg.LongVisualizer.Width = Math.Round(e.NewValue);
        UiFeedbackService.PlayTick();
        UpdateValueLabels();
        Apply();
    }

    private void LongHeight_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        Cfg.LongVisualizer.MaxHeight = Math.Round(e.NewValue);
        UiFeedbackService.PlayTick();
        UpdateValueLabels();
        Apply();
    }

    private void LongSens_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        Cfg.LongVisualizer.Sensitivity = e.NewValue;
        UiFeedbackService.PlayTick();
        UpdateValueLabels();
        Apply();
    }

    private void LongOption_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        Cfg.LongVisualizer.Glow = LongGlow.IsChecked == true;
        UiFeedbackService.PlaySwitch(Cfg.LongVisualizer.Glow);
        Apply();
    }

    private void LongMode_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        Cfg.LongVisualizer.GrowthMode = Cfg.LongVisualizer.GrowthMode == "symmetric" ? "upward" : "symmetric";
        UpdateValueLabels();
        Apply();
    }

    #endregion

    #region 全局

    private void HoverEffect_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        Cfg.Dock.HoverEffect = DockEffects.Next(Cfg.Dock.HoverEffect);
        UpdateValueLabels();
        Apply();
    }

    private void DesktopIconToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        Cfg.DesktopIconToggle = DesktopIconToggle.IsChecked == true;
        UiFeedbackService.PlaySwitch(Cfg.DesktopIconToggle);
        DesktopIconService.Instance.SetEnabled(Cfg.DesktopIconToggle);
        Host.ConfigStore.Save(Cfg);
    }

    private void ToggleIcons_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        DesktopIconService.Instance.Toggle();
        Cfg.DesktopIconsHidden = DesktopIconService.Instance.Hidden;
        Host.ConfigStore.Save(Cfg);
    }

    private void SoundFeedbackToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        Cfg.SoundFeedback = SoundFeedbackToggle.IsChecked == true;
        if (Cfg.SoundFeedback) UiFeedbackService.PlaySwitch(true);
        Host.ConfigStore.Save(Cfg);
    }

    private void OnTaskbarStatusChanged()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!IsLoaded) return;
            TaskbarStatus.Text = TaskbarTransparencyService.Instance.Status;
            EnableTransparencyBtn.Visibility =
                TaskbarTransparencyService.SystemTransparencyEnabled() ? Visibility.Collapsed : Visibility.Visible;
        }));
    }

    private void EnableTransparency_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:colors") { UseShellExecute = true });
        }
        catch { }
    }

    private void RestartExplorer_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        TaskbarTransparencyService.Instance.RestartExplorerAndReapply();
    }

    private void TaskbarMode_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (sender is not RadioButton rb || rb.Tag is not string mode) return;

        UiFeedbackService.PlayTap();
        Cfg.TaskbarMode = mode;
        TaskbarTransparencyService.Instance.Apply(mode);
        UpdateValueLabels();
        Host.ConfigStore.Save(Cfg);
    }

    private void LockToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        Cfg.Locked = LockToggle.IsChecked == true;
        UiFeedbackService.PlaySwitch(Cfg.Locked);
        Apply();
    }

    private void TopmostToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        Cfg.DockTopmost = TopmostToggle.IsChecked == true;
        UiFeedbackService.PlaySwitch(Cfg.DockTopmost);
        Apply();
    }

    private void AutoStartToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        Cfg.AutoStart = AutoStartToggle.IsChecked == true;
        UiFeedbackService.PlaySwitch(Cfg.AutoStart);
        AutoStartService.SetEnabled(Cfg.AutoStart);
        Host.ConfigStore.Save(Cfg);
    }

    private void ResetLayout_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        Cfg.DockPlacement = new Placement();
        Cfg.ClockPlacement = new Placement();
        Cfg.ShortPlacement = new Placement();
        Cfg.LongPlacement = new Placement();
        Cfg.Dock.IconSize = 48;
        Cfg.Dock.Opacity = 1;
        Cfg.Clock.Scale = 1;
        Cfg.Clock.Opacity = 1;
        Cfg.ShortVisualizer.Scale = 1;
        Cfg.LongVisualizer.Scale = 1;

        Host.Dock?.CenterOnScreen();
        Host.Clock?.ResetPosition();
        Host.ShortVis?.ResetPosition();
        Host.LongVis?.ResetPosition();

        RefreshFromConfig();
        Apply();
    }

    private void Exit_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        Host.ExitApp();
    }

    #endregion

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        try { DragMove(); } catch { }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        WindowState = WindowState.Minimized;
    }

    private void AppLogo_Click(object sender, RoutedEventArgs e)
    {
        var now = DateTime.UtcNow;
        if ((now - _lastLogoTapUtc).TotalSeconds > 3.2)
            _logoTapCount = 0;
        _lastLogoTapUtc = now;
        _logoTapCount++;

        if (_logoTapCount >= 5 && _logoTapCount < 10)
        {
            UiFeedbackService.PlayTick();
            int remain = 10 - _logoTapCount;
            EasterHintText.Text = $"再点 {remain} 次解锁神秘彩蛋…";
            EasterHintToast.Visibility = Visibility.Visible;
            EasterHintToast.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)));
            _hintTimer ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
            _hintTimer.Stop();
            _hintTimer.Tick -= OnHintTimerTick;
            _hintTimer.Tick += OnHintTimerTick;
            _hintTimer.Start();
            return;
        }

        if (_logoTapCount >= 10)
        {
            _logoTapCount = 0;
            _hintTimer?.Stop();
            EasterHintToast.Visibility = Visibility.Collapsed;
            UiFeedbackService.PlaySparkle();
            if (_easterWindow != null && _easterWindow.IsLoaded)
            {
                _easterWindow.Activate();
                return;
            }
            var ew = new EasterEggWindow(() => OpenOptimizerWindow(OptimizerLaunchMode.Optimize)) { Owner = this };
            TrayIconService.SyncWindowIcons(ew);
            ew.Closed += (_, _) => _easterWindow = null;
            _easterWindow = ew;
            ew.Show();
            return;
        }

        UiFeedbackService.PlayTap();
    }

    private void OnHintTimerTick(object? sender, EventArgs e)
    {
        _hintTimer?.Stop();
        EasterHintToast.Visibility = Visibility.Collapsed;
    }

    private void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        if (_updateWindow != null && _updateWindow.IsLoaded)
        {
            _updateWindow.Activate();
            return;
        }
        var uw = new UpdateWindow { Owner = this };
        TrayIconService.SyncWindowIcons(uw);
        uw.Closed += (_, _) => { _updateWindow = null; RefreshUpdateBadge(); };
        _updateWindow = uw;
        uw.Show();
    }

    private void Feedback_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        if (_feedbackWindow != null && _feedbackWindow.IsLoaded)
        {
            _feedbackWindow.Activate();
            return;
        }
        var fw = new FeedbackWindow { Owner = this };
        TrayIconService.SyncWindowIcons(fw);
        fw.Closed += (_, _) => _feedbackWindow = null;
        _feedbackWindow = fw;
        fw.Show();
    }

    private void SystemOptimize_Click(object sender, RoutedEventArgs e)
    {
        OpenOptimizerWindow(OptimizerLaunchMode.Optimize);
    }

    private void SystemRestore_Click(object sender, RoutedEventArgs e)
    {
        OpenOptimizerWindow(OptimizerLaunchMode.Restore);
    }

    private void OpenOptimizerWindow(OptimizerLaunchMode mode)
    {
        UiFeedbackService.PlaySparkle();
        if (_optimizerWindow != null && _optimizerWindow.IsLoaded)
        {
            if (_optimizerWindow.WindowState == WindowState.Minimized)
                _optimizerWindow.WindowState = WindowState.Normal;
            _optimizerWindow.Activate();
            _optimizerWindow.Focus();
            return;
        }

        var w = new SystemOptimizerWindow(mode) { Owner = this };
        TrayIconService.SyncWindowIcons(w);
        w.Closed += (_, _) =>
        {
            _optimizerWindow = null;
            RefreshOptimizerCard();
        };
        _optimizerWindow = w;
        w.Show();
    }

    private void SupportAuthor_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlaySparkle();
        if (_supportWindow != null && _supportWindow.IsLoaded)
        {
            if (_supportWindow.WindowState == WindowState.Minimized)
                _supportWindow.WindowState = WindowState.Normal;
            _supportWindow.Activate();
            _supportWindow.Focus();
            return;
        }

        var w = new SupportAuthorWindow { Owner = this };
        TrayIconService.SyncWindowIcons(w);
        w.Closed += (_, _) => _supportWindow = null;
        _supportWindow = w;
        w.Show();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        Close();
    }

    private bool _centered;

    public void CenterOnScreen()
    {
        if (_centered) return;
        _centered = true;
        ApplyWorkAreaBounds();
        UpdateLayout();
        var wa = SystemParameters.WorkArea;
        double w = ActualWidth > 1 ? ActualWidth : PanelWidth;
        double h = ActualHeight > 1 ? ActualHeight : 600;
        Left = wa.Left + Math.Max(0, (wa.Width - w) / 2);
        Top = wa.Top + Math.Max(8, (wa.Height - h) / 2);
    }

    private void ApplyWorkAreaBounds()
    {
        var wa = SystemParameters.WorkArea;
        double maxWinHeight = Math.Max(460, Math.Min(990, wa.Height - 16));
        MaxHeight = maxWinHeight;
        // 标题栏 54px + 底部固定操作区约 116px，避免小屏裁切同时在 1080p/1440p 下无需滚动即可完整展示
        ContentScrollViewer.MaxHeight = Math.Max(220, Math.Min(805, maxWinHeight - 174));
        if (_drawerOpen)
        {
            WallpaperDrawerHost.Height = Math.Max(460, Math.Min(DrawerMaxHeight, Math.Min(wa.Height - 48, maxWinHeight - 8)));
        }
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!IsLoaded) return;
            ApplyWorkAreaBounds();
            UpdateLayout();
            var wa = SystemParameters.WorkArea;
            double w = ActualWidth > 1 ? ActualWidth : PanelWidth;
            double h = ActualHeight > 1 ? ActualHeight : 600;
            Left = Math.Max(wa.Left, Math.Min(Left, wa.Right - w));
            Top = Math.Max(wa.Top + 4, Math.Min(Top, wa.Bottom - h));
        }));
    }

    #region v4.4 左侧云端动态壁纸库抽屉

    private const double PanelWidth = 408;          // 暖白陶瓷控制中心宽度
    private const double DrawerWidth = 580;         // 左侧壁纸库宽度
    private const double DrawerExtra = DrawerWidth + 1; // + 1px 分隔线
    private const double DrawerMaxHeight = 854;

    private bool _drawerOpen;
    private int _drawerToken;
    private double? _topBeforeDrawer;

    public bool IsWallpaperDrawerOpen => _drawerOpen;

    /// <summary>托盘「打开动态壁纸库」等外部入口调用。</summary>
    public void OpenWallpaperDrawer()
    {
        if (!_drawerOpen) SetWallpaperDrawer(true);
    }

    public void CloseWallpaperDrawer()
    {
        if (_drawerOpen) SetWallpaperDrawer(false);
    }

    private void WallpaperTab_Click(object sender, RoutedEventArgs e)
    {
        SetWallpaperDrawer(WallpaperTabBtn.IsChecked == true);
    }

    private void WallpaperDrawer_CloseRequested(object? sender, EventArgs e) => SetWallpaperDrawer(false);

    private void SetWallpaperDrawer(bool open)
    {
        WallpaperTabBtn.IsChecked = open;
        if (open == _drawerOpen) return;
        _drawerOpen = open;
        if (Cfg.Wallpaper.SidebarOpen != open)
        {
            Cfg.Wallpaper.SidebarOpen = open;
            Host.ConfigStore.Save(Cfg);
        }
        int token = ++_drawerToken;
        UiFeedbackService.PlayExpand(open);

        var wa = SystemParameters.WorkArea;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        if (open)
        {
            if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
            double right = Left + (ActualWidth > 1 ? ActualWidth : PanelWidth);
            double openW = PanelWidth + DrawerExtra;

            WallpaperDrawerHost.Height = Math.Max(460, Math.Min(DrawerMaxHeight, Math.Min(wa.Height - 48, MaxHeight - 8)));
            WallpaperDrawerHost.Visibility = Visibility.Visible;
            WallpaperDrawerDivider.Visibility = Visibility.Visible;
            DrawerAnimHost.Opacity = 0;
            DrawerSlide.X = 26;

            // 右侧控制中心保持锚定：窗口向左扩展，并夹取在工作区内（由 SizeToContent="WidthAndHeight" 自动同步 Win32 HWND 宽度）
            UpdateLayout();
            double realOpenW = ActualWidth > PanelWidth ? ActualWidth : openW;
            double newLeft = right - realOpenW;
            newLeft = Math.Max(wa.Left, Math.Min(newLeft, wa.Right - realOpenW));
            Left = newLeft;

            DrawerAnimHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
            DrawerSlide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(26, 0, TimeSpan.FromMilliseconds(300))
            {
                EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.22 }
            });

            // 布局完成后确保窗口底部不超出工作区
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                if (token != _drawerToken || !_drawerOpen) return;
                var area = SystemParameters.WorkArea;
                double h = ActualHeight;
                if (Top + h > area.Bottom)
                {
                    _topBeforeDrawer ??= Top;
                    Top = Math.Max(area.Top, area.Bottom - h);
                }
            }));

            WallpaperDrawer.OnDrawerOpened();
        }
        else
        {
            var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease };
            fade.Completed += (_, _) =>
            {
                if (token != _drawerToken || _drawerOpen) return;
                DrawerAnimHost.BeginAnimation(OpacityProperty, null);
                DrawerSlide.BeginAnimation(TranslateTransform.XProperty, null);
                double right = Left + ActualWidth;
                WallpaperDrawerHost.Visibility = Visibility.Collapsed;
                WallpaperDrawerDivider.Visibility = Visibility.Collapsed;
                UpdateLayout();

                var area = SystemParameters.WorkArea;
                double realCollapsedW = ActualWidth > 1 && ActualWidth < 500 ? ActualWidth : PanelWidth;
                double newLeft = right - realCollapsedW;
                newLeft = Math.Max(area.Left, Math.Min(newLeft, area.Right - realCollapsedW));
                Left = newLeft;
                if (_topBeforeDrawer is double t)
                {
                    Top = t;
                    _topBeforeDrawer = null;
                }
                WallpaperDrawer.OnDrawerClosed();
            };
            DrawerAnimHost.BeginAnimation(OpacityProperty, fade);
            DrawerSlide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(18, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
        }
    }

    #endregion
}
