using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AuraDock.Models;
using AuraDock.Services;

namespace AuraDock.Views;

public partial class SystemOptimizerWindow : Window
{
    private readonly OptimizerLaunchMode _mode;
    private bool _isRunning;
    private bool _previewMode;
    private bool _unlocked;
    private CancellationTokenSource? _preScanCts;
    private Storyboard? _shimmerStory;
    private Storyboard? _orbStory;

    private double _displayRatio;
    private double _targetRatio;
    private double _displayEta;
    private bool _smoothActive;

    public bool DidMutateState { get; private set; }

    public SystemOptimizerWindow(OptimizerLaunchMode mode = OptimizerLaunchMode.Optimize)
    {
        _mode = mode;
        InitializeComponent();
        SetupModeChrome();

        Loaded += OnWindowLoaded;
        Closed += (_, _) =>
        {
            _preScanCts?.Cancel();
            _preScanCts?.Dispose();
            StopAnimations();
            DetachSmoothing();
        };
    }

    private void SetupModeChrome()
    {
        var os = SystemOptimizerCatalog.DetectOs();
        OsBadgeText.Text = $"已识别 {os.ShortBadge}";

        if (_mode == OptimizerLaunchMode.Restore)
        {
            HeaderTitleText.Text = "还原默认系统设置";
            HeaderIconGlyph.Text = "\uE777";
            HeaderIconBadge.Background = (Brush)FindResource("RestoreAccentBrush");
            ConfirmOptimizeBody.Visibility = Visibility.Collapsed;
            ConfirmRestoreBody.Visibility = Visibility.Visible;
            ScanPillBorder.Visibility = Visibility.Collapsed;
            ConfirmOsTitle.Text = FormatOsHeadline(os);
            ConfirmOsSub.Text = "将按首次优化前的原始快照逐项恢复注册表与计划任务";
            StartConfirmIcon.Text = "\uE777";
            StartConfirmText.Text = "确认还原默认";
            SafetyNoteText.Text = "恢复期间将请求一次管理员授权以还原系统级策略，若取消则不做任何改动";
        }
        else
        {
            HeaderTitleText.Text = "AuraDock 系统优化";
            HeaderIconGlyph.Text = "\uE945";
            ConfirmOsTitle.Text = FormatOsHeadline(os);
            ConfirmOsSub.Text = FormatOsSubline(os);
            PopulatePreviewGroups(SystemOptimizerCatalog.GetPreviewGroups(os));
        }
    }

    private static string FormatOsHeadline(SystemOsInfo os)
    {
        string name = os.IsWindows11 ? "Windows 11" : "Windows 10";
        if (!string.IsNullOrWhiteSpace(os.Edition)) name += $" {os.Edition}";
        if (!string.IsNullOrWhiteSpace(os.DisplayVersion)) name += $" {os.DisplayVersion}";
        return name;
    }

    private static string FormatOsSubline(SystemOsInfo os)
    {
        string build = os.Ubr > 0 ? $"{os.BuildNumber}.{os.Ubr}" : os.BuildNumber.ToString();
        return $"Build {build} · {os.Architecture} · 已匹配专属安全策略";
    }

    private void PopulatePreviewGroups(IReadOnlyList<OptimizerPreviewGroup> groups)
    {
        PreviewGroupsList.Items.Clear();
        foreach (var g in groups)
        {
            var accentColor = (Color)ColorConverter.ConvertFromString(g.AccentHex);
            var badgeBg = Color.FromArgb(0x28, accentColor.R, accentColor.G, accentColor.B);
            var badgeBorder = Color.FromArgb(0x58, accentColor.R, accentColor.G, accentColor.B);

            var card = new Border
            {
                Margin = new Thickness(0, 0, 0, 7),
                Padding = new Thickness(12, 9.5, 12, 9.5),
                CornerRadius = new CornerRadius(12),
                Background = new SolidColorBrush(Color.FromArgb(0x13, 0xFF, 0xFF, 0xFF)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var iconBox = new Border
            {
                Width = 30,
                Height = 30,
                CornerRadius = new CornerRadius(9),
                Background = new SolidColorBrush(badgeBg),
                BorderBrush = new SolidColorBrush(badgeBorder),
                BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 11, 0),
                Child = new TextBlock
                {
                    Text = g.IconGlyph,
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                    FontSize = 13.5,
                    Foreground = new SolidColorBrush(accentColor),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Grid.SetColumn(iconBox, 0);

            var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            textStack.Children.Add(new TextBlock
            {
                Text = g.Title,
                Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0xF7, 0xFA)),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold
            });
            textStack.Children.Add(new TextBlock
            {
                Text = g.Description,
                Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA2, 0xB4)),
                FontSize = 10.3,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0),
                LineHeight = 14.5
            });
            Grid.SetColumn(textStack, 1);

            var check = new TextBlock
            {
                Text = "\uE73E",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromRgb(0x6E, 0xE7, 0xB7)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 2, 0)
            };
            Grid.SetColumn(check, 2);

            grid.Children.Add(iconBox);
            grid.Children.Add(textStack);
            grid.Children.Add(check);
            card.Child = grid;
            PreviewGroupsList.Items.Add(card);
        }
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (_previewMode) return;

        Opacity = 0;
        var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.25 };
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
        PopScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.93, 1.0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
        PopScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.93, 1.0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
        StartAmbientOrbs();

        // 默认进入阶段 0 密码验证门并自动聚焦
        Dispatcher.BeginInvoke(new Action(() => AccessPasswordBox.Focus()),
            System.Windows.Threading.DispatcherPriority.Input);
    }

    #region 阶段 0：密码验证门

    private void AccessPasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        PasswordPlaceholder.Visibility = string.IsNullOrEmpty(AccessPasswordBox.Password)
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (LockErrorText.Visibility == Visibility.Visible)
        {
            LockErrorText.Visibility = Visibility.Collapsed;
            PasswordFieldBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(0x3A, 0x63, 0x84, 0xDE));
        }
    }

    private void AccessPasswordBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            TryUnlock();
        }
    }

    private void Unlock_Click(object sender, RoutedEventArgs e)
    {
        TryUnlock();
    }

    private async void TryUnlock()
    {
        if (_unlocked) return;

        if (!SystemOptimizerService.VerifyAccessPassword(AccessPasswordBox.Password))
        {
            UiFeedbackService.PlayTap();
            LockErrorText.Visibility = Visibility.Visible;
            PasswordFieldBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(0xFB, 0x71, 0x85));

            var shake = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(320) };
            shake.KeyFrames.Add(new EasingDoubleKeyFrame(-7, KeyTime.FromPercent(0.18)));
            shake.KeyFrames.Add(new EasingDoubleKeyFrame(7, KeyTime.FromPercent(0.36)));
            shake.KeyFrames.Add(new EasingDoubleKeyFrame(-5, KeyTime.FromPercent(0.56)));
            shake.KeyFrames.Add(new EasingDoubleKeyFrame(4, KeyTime.FromPercent(0.76)));
            shake.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromPercent(1.0)));
            PasswordShakeTx.BeginAnimation(TranslateTransform.XProperty, shake);

            AccessPasswordBox.SelectAll();
            AccessPasswordBox.Focus();
            return;
        }

        _unlocked = true;
        UiFeedbackService.PlaySparkle();
        AccessPasswordBox.Clear();
        SwitchPanel(LockPanel, ConfirmPanel);
        await LoadConfirmDataAsync();
    }

    private async Task LoadConfirmDataAsync()
    {
        if (_mode == OptimizerLaunchMode.Restore)
        {
            var snap = SystemOptimizerService.Instance.LoadBackup();
            if (snap == null || (snap.Entries.Count == 0 && snap.DisabledTasks.Count == 0))
            {
                RestoreSummaryText.Text = "未检测到可用的备份快照，可能已被还原或删除。";
                StartConfirmBtn.IsEnabled = false;
            }
            else
            {
                var localTime = snap.CreatedAtUtc.ToLocalTime();
                string taskPart = snap.DisabledTasks.Count > 0
                    ? $"\n包含任务：共 {snap.DisabledTasks.Count} 项遥测计划任务"
                    : "";
                RestoreSummaryText.Text =
                    $"备份时间：{localTime:yyyy-MM-dd HH:mm}\n记录系统：{snap.OsLabel}\n包含键值：共 {snap.Entries.Count} 项原始系统设置（含不存在状态标记）{taskPart}";
            }
            return;
        }

        _preScanCts = new CancellationTokenSource();
        try
        {
            var scan = await SystemOptimizerService.Instance.PreScanAsync(_preScanCts.Token);
            if (!IsLoaded) return;
            OsBadgeText.Text = $"已识别 {scan.OsInfo.ShortBadge}";
            ConfirmOsTitle.Text = FormatOsHeadline(scan.OsInfo);
            ConfirmOsSub.Text = FormatOsSubline(scan.OsInfo);
            ScanPillText.Text = scan.EstimatedJunkBytes > 1024
                ? $"预估可清理 {SystemOptimizerCatalog.FormatBytes(scan.EstimatedJunkBytes)}"
                : $"{scan.StepCount} 项安全优化";
        }
        catch
        {
            if (IsLoaded) ScanPillText.Text = "26 项安全优化";
        }
    }

    #endregion

    #region 动画控制

    private void StartAmbientOrbs()
    {
        if (_orbStory != null) return;
        var a1 = new DoubleAnimation(0.11, 0.22, TimeSpan.FromMilliseconds(2800))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        var a2 = new DoubleAnimation(0.20, 0.10, TimeSpan.FromMilliseconds(3200))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Storyboard.SetTarget(a1, GlowOrbLeft);
        Storyboard.SetTargetProperty(a1, new PropertyPath(OpacityProperty));
        Storyboard.SetTarget(a2, GlowOrbRight);
        Storyboard.SetTargetProperty(a2, new PropertyPath(OpacityProperty));

        _orbStory = new Storyboard();
        _orbStory.Children.Add(a1);
        _orbStory.Children.Add(a2);
        _orbStory.Begin();
    }

    private void StartProgressAnimations()
    {
        StopProgressAnimations();

        BlackHoleVortex.Start(_mode == OptimizerLaunchMode.Restore);

        var shimmer = new DoubleAnimation(-95, 450, TimeSpan.FromMilliseconds(1450))
        {
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Storyboard.SetTarget(shimmer, ShimmerTx);
        Storyboard.SetTargetProperty(shimmer, new PropertyPath(TranslateTransform.XProperty));

        _shimmerStory = new Storyboard();
        _shimmerStory.Children.Add(shimmer);
        _shimmerStory.Begin();

        if (!_smoothActive)
        {
            _smoothActive = true;
            CompositionTarget.Rendering += OnSmoothRenderFrame;
        }
    }

    private void StopProgressAnimations()
    {
        BlackHoleVortex.Stop();
        _shimmerStory?.Stop();
        _shimmerStory = null;
        DetachSmoothing();
    }

    private void StopAnimations()
    {
        StopProgressAnimations();
        _orbStory?.Stop();
        _orbStory = null;
    }

    private void DetachSmoothing()
    {
        if (!_smoothActive) return;
        _smoothActive = false;
        CompositionTarget.Rendering -= OnSmoothRenderFrame;
    }

    private void OnSmoothRenderFrame(object? sender, EventArgs e)
    {
        double diff = _targetRatio - _displayRatio;
        if (Math.Abs(diff) < 0.0008)
            _displayRatio = _targetRatio;
        else
            _displayRatio += diff * 0.16;

        ApplyVisualProgress(_displayRatio);

        if (_targetRatio < 0.999 && _displayEta > 0.25)
        {
            _displayEta = Math.Max(0.2, _displayEta - (1.0 / 60.0));
            EtaValueText.Text = FormatEta(_displayEta);
        }
    }

    private void ApplyVisualProgress(double ratio)
    {
        ratio = Math.Clamp(ratio, 0, 1);
        double trackW = ShimmerTrack.ActualWidth > 10 ? ShimmerTrack.ActualWidth : 434;
        double fillW = Math.Max(ratio > 0 ? 10 : 0, trackW * ratio);
        ShimmerBarFill.Width = fillW;
        ShimmerOverlayHost.Width = fillW;
        ShimmerOverlayHost.Clip = fillW > 0
            ? new RectangleGeometry(new Rect(0, 0, fillW, 9), 4.5, 4.5)
            : null;
    }

    private void InnerClipGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 2 && e.NewSize.Height > 2)
        {
            InnerClipGrid.Clip = new RectangleGeometry(
                new Rect(0, 0, e.NewSize.Width, e.NewSize.Height), 17, 17);
        }
    }

    private void ShimmerTrack_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_displayRatio > 0) ApplyVisualProgress(_displayRatio);
    }

    private static string FormatEta(double seconds)
    {
        if (seconds <= 0.4) return "即将完成";
        int s = Math.Max(1, (int)Math.Ceiling(seconds));
        return $"约 {s} 秒";
    }

    #endregion

    #region 阶段切换与交互

    private void SwitchPanel(FrameworkElement hidePanel, FrameworkElement showPanel)
    {
        hidePanel.Visibility = Visibility.Collapsed;
        showPanel.Opacity = 0;
        showPanel.Visibility = Visibility.Visible;
        showPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    private async void StartConfirm_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        UiFeedbackService.PlaySparkle();
        _preScanCts?.Cancel();

        ConfirmNoticeBorder.Visibility = Visibility.Collapsed;
        StartConfirmBtn.IsEnabled = false;
        CancelConfirmBtn.IsEnabled = false;
        CloseBtn.IsEnabled = false;
        _isRunning = true;

        _displayRatio = 0;
        _targetRatio = 0;
        _displayEta = _mode == OptimizerLaunchMode.Restore ? 3.0 : 8.5;
        LogItemsPanel.Children.Clear();
        EtaValueText.Text = _mode == OptimizerLaunchMode.Restore ? "约 3 秒" : "约 9 秒";
        FreedValueText.Text = _mode == OptimizerLaunchMode.Restore ? "—" : "0 B";
        StepCounterPill.Text = _mode == OptimizerLaunchMode.Restore ? "正在请求授权…" : "步骤 0 / 26";
        ProgressCountText.Text = _mode == OptimizerLaunchMode.Restore ? "准备中" : "0 / 26";
        CurrentStepText.Text = "正在请求管理员授权…";

        SwitchPanel(ConfirmPanel, ProgressPanel);
        StartProgressAnimations();

        var progress = new Progress<OptimizerUiProgress>(p =>
        {
            if (!IsLoaded) return;
            _targetRatio = Math.Clamp(p.ProgressRatio, 0, 1);
            if (p.EstimatedRemainingSeconds > 0)
                _displayEta = p.EstimatedRemainingSeconds;

            string vortexPhase = _mode == OptimizerLaunchMode.Restore
                ? "正在还原系统"
                : (p.PhaseText.Contains("系统项") ? "深度吞噬中" : "吞噬清理中");
            BlackHoleVortex.UpdateTargetProgress(_targetRatio, vortexPhase);

            StepCounterPill.Text = $"步骤 {Math.Max(1, p.CurrentStepIndex)} / {Math.Max(1, p.TotalSteps)}";
            ProgressCountText.Text = $"{p.CompletedSteps} / {Math.Max(1, p.TotalSteps)}";
            CurrentStepText.Text = p.CurrentTitle;
            EtaValueText.Text = p.ProgressRatio >= 0.999 ? "即将完成" : FormatEta(_displayEta);

            if (_mode == OptimizerLaunchMode.Optimize)
                FreedValueText.Text = SystemOptimizerCatalog.FormatBytes(p.TotalFreedBytes);

            if (!string.IsNullOrEmpty(p.LogLine))
            {
                AppendLogRow(LogItemsPanel, p.LogLine, p.LogSuccess, p.LogFreedBytes);
                LogScrollViewer.ScrollToEnd();
                BlackHoleVortex.TriggerAbsorbBurst();
                if (p.LogSuccess) UiFeedbackService.PlayTick();
            }
        });

        OptimizerRunResult result;
        try
        {
            result = _mode == OptimizerLaunchMode.Restore
                ? await SystemOptimizerService.Instance.RunRestoreAsync(progress)
                : await SystemOptimizerService.Instance.RunOptimizeAsync(progress);
        }
        catch (Exception ex)
        {
            result = new OptimizerRunResult
            {
                Mode = _mode,
                Success = false,
                ErrorMessage = ex.Message
            };
        }

        _isRunning = false;
        CloseBtn.IsEnabled = true;

        if (result.Cancelled)
        {
            StopProgressAnimations();
            StartConfirmBtn.IsEnabled = true;
            CancelConfirmBtn.IsEnabled = true;
            SwitchPanel(ProgressPanel, ConfirmPanel);
            ConfirmNoticeText.Text = string.IsNullOrWhiteSpace(result.ErrorMessage)
                ? "已取消操作，未对系统做任何更改。"
                : result.ErrorMessage;
            ConfirmNoticeBorder.Visibility = Visibility.Visible;
            return;
        }

        DidMutateState = true;
        _displayRatio = 1.0;
        _targetRatio = 1.0;
        BlackHoleVortex.SetFinalProgress(1.0, _mode == OptimizerLaunchMode.Restore ? "还原完成" : "吞噬完成");
        ApplyVisualProgress(1.0);
        await Task.Delay(380);
        StopProgressAnimations();
        ShowResult(result);
    }

    private void ShowResult(OptimizerRunResult result)
    {
        bool isRestore = result.Mode == OptimizerLaunchMode.Restore;

        if (!result.Success && result.StepsSucceeded == 0)
        {
            ResultBadge.Background = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
            ResultBadgeGlyph.Text = "\uE783";
            ResultTitleText.Text = isRestore ? "还原遇到异常" : "优化遇到异常";
            ResultSubtitleText.Text = result.ErrorMessage ?? "请稍后重试。";
        }
        else if (isRestore)
        {
            ResultBadge.Background = (Brush)FindResource("EmeraldCyanBrush");
            ResultBadgeGlyph.Text = "\uE73E";
            ResultTitleText.Text = "已还原系统默认设置";
            ResultSubtitleText.Text = "优化前备份的注册表策略与计划任务已安全恢复。";
        }
        else
        {
            ResultBadge.Background = (Brush)FindResource("EmeraldCyanBrush");
            ResultBadgeGlyph.Text = "\uE73E";
            ResultTitleText.Text = "系统优化完成！";
            ResultSubtitleText.Text = result.StepsSkipped > 0
                ? $"已完成 {result.StepsSucceeded} 项优化（跳过 {result.StepsSkipped} 项受限项），已保存还原备份"
                : "已安全完成全部 26 项深度优化，并自动保存默认还原备份";
        }

        Stat1Label.Text = isRestore ? "已还原批次" : "已优化项目";
        Stat1Value.Text = $"{result.StepsSucceeded} / {Math.Max(1, result.StepsTotal)}";
        Stat2Label.Text = isRestore ? "还原状态" : "共释放空间";
        Stat2Value.Text = isRestore
            ? (result.Success ? "完整恢复" : "部分跳过")
            : SystemOptimizerCatalog.FormatBytes(result.FreedBytes);
        Stat3Value.Text = $"{result.ElapsedSeconds:0.0} 秒";

        ResultLogsPanel.Children.Clear();
        foreach (var log in result.Logs)
        {
            string text = string.IsNullOrEmpty(log.Detail) ? log.Title : $"{log.Title} · {log.Detail}";
            AppendLogRow(ResultLogsPanel, text, log.Success, log.FreedBytes);
        }

        ExplorerHintCard.Visibility = result.NeedsExplorerRefresh ? Visibility.Visible : Visibility.Collapsed;
        SwitchPanel(ProgressPanel, ResultPanel);

        var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.45 };
        ResultBadgeScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.55, 1.0, TimeSpan.FromMilliseconds(360)) { EasingFunction = ease });
        ResultBadgeScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.55, 1.0, TimeSpan.FromMilliseconds(360)) { EasingFunction = ease });
        UiFeedbackService.PlaySparkle();
    }

    private static void AppendLogRow(Panel target, string text, bool success, long freedBytes)
    {
        var grid = new Grid { Margin = new Thickness(0, 2.2, 0, 2.2) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new TextBlock
        {
            Text = success ? "\uE73E" : "\uE7BA",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 10,
            Foreground = new SolidColorBrush(success
                ? Color.FromRgb(0x34, 0xD3, 0x99)
                : Color.FromRgb(0xFB, 0xBF, 0x24)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 1, 7, 0)
        };
        Grid.SetColumn(icon, 0);

        var msg = new TextBlock
        {
            Text = text,
            Foreground = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1)),
            FontSize = 10.3,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(msg, 1);

        grid.Children.Add(icon);
        grid.Children.Add(msg);

        if (freedBytes > 0)
        {
            var badge = new TextBlock
            {
                Text = $"+{SystemOptimizerCatalog.FormatBytes(freedBytes)}",
                Foreground = new SolidColorBrush(Color.FromRgb(0x6E, 0xE7, 0xB7)),
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(8, 0, 2, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(badge, 2);
            grid.Children.Add(badge);
        }

        target.Children.Add(grid);
    }

    private void RefreshExplorer_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        TaskbarTransparencyService.Instance.RestartExplorerAndReapply();
        RefreshExplorerBtn.Content = "已发送刷新";
        RefreshExplorerBtn.IsEnabled = false;
    }

    private void Finish_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        UiFeedbackService.PlayTap();
        Close();
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        try { DragMove(); } catch { }
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !_isRunning)
        {
            UiFeedbackService.PlayTap();
            Close();
        }
    }

    #endregion

    #region 离屏视觉预览（纯内存模拟状态，零系统改动）

    internal void ConfigureForPreview(string stage)
    {
        _previewMode = true;
        Opacity = 1;
        PopScale.ScaleX = 1;
        PopScale.ScaleY = 1;

        var mockOs = new SystemOsInfo
        {
            IsWindows11 = true,
            BuildNumber = 26200,
            DisplayVersion = "25H2",
            Edition = "专业版",
            Architecture = "64位",
            ShortBadge = "Win11 25H2",
            FullLabel = "Windows 11 专业版 25H2 · Build 26200.8037 · 64位"
        };

        OsBadgeText.Text = $"已识别 {mockOs.ShortBadge}";
        ConfirmOsTitle.Text = FormatOsHeadline(mockOs);
        ConfirmOsSub.Text = "Build 26200.8037 · 64位 · 已匹配专属安全策略";
        PopulatePreviewGroups(SystemOptimizerCatalog.GetPreviewGroups(mockOs));

        LockPanel.Visibility = Visibility.Collapsed;
        ConfirmPanel.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Collapsed;
        ResultPanel.Visibility = Visibility.Collapsed;

        switch (stage)
        {
            case "lock":
                LockPanel.Visibility = Visibility.Visible;
                break;

            case "confirm":
                ScanPillText.Text = "预估可清理 318.4 MB";
                ConfirmPanel.Visibility = Visibility.Visible;
                break;

            case "running":
                ProgressPanel.Visibility = Visibility.Visible;
                CloseBtn.IsEnabled = false;
                ShimmerTx.X = 155;
                StepCounterPill.Text = "步骤 19 / 26";
                CurrentStepText.Text = "精简冗余诊断与零售演示后台服务（DiagTrack）";
                EtaValueText.Text = "约 3 秒";
                long mockTemp = 141L * 1024 * 1024 + 615 * 1024;
                long mockDx = 44L * 1024 * 1024 + 615 * 1024;
                FreedValueText.Text = SystemOptimizerCatalog.FormatBytes(mockTemp + mockDx);
                ProgressCountText.Text = "18 / 26";
                _displayRatio = 0.70;
                _targetRatio = 0.70;
                BlackHoleVortex.SetPreviewSnapshot(0.70, "深度吞噬中");
                ApplyVisualProgress(0.70);
                LogItemsPanel.Children.Clear();
                AppendLogRow(LogItemsPanel, "优化资源管理器与窗口交互响应 · 已应用 7 项策略", true, 0);
                AppendLogRow(LogItemsPanel, "关闭 Office 与 Visual Studio 遥测 · 已应用 7 项策略", true, 0);
                AppendLogRow(LogItemsPanel, "启用长路径与 NTFS 访问时间戳优化 · 已应用 4 项策略", true, 0);
                AppendLogRow(LogItemsPanel, "清理当前用户临时文件（%TEMP%）", true, mockTemp);
                AppendLogRow(LogItemsPanel, "清理着色器、缩略图与用户崩溃转储", true, mockDx);
                break;

            case "done":
                ResultPanel.Visibility = Visibility.Visible;
                Stat1Label.Text = "已优化项目";
                Stat1Value.Text = "26 / 26";
                Stat2Label.Text = "共释放空间";
                Stat2Value.Text = "318.4 MB";
                Stat3Value.Text = "7.4 秒";
                ResultLogsPanel.Children.Clear();
                AppendLogRow(ResultLogsPanel, "性能提速与游戏网络调度 · 全部应用", true, 0);
                AppendLogRow(ResultLogsPanel, "隐私净化与多应用去遥测 · 全部应用", true, 0);
                AppendLogRow(ResultLogsPanel, "精简冗余诊断服务与遥测计划任务 · 已完成", true, 0);
                AppendLogRow(ResultLogsPanel, "深度清理临时、旧预读取与更新缓存", true, 318L * 1024 * 1024 + 410 * 1024);
                ExplorerHintCard.Visibility = Visibility.Visible;
                break;
        }
    }

    #endregion
}
