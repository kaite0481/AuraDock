using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AuraDock.Services;

namespace AuraDock.Views;

public partial class UpdateWindow : Window
{
    private AppReleaseInfo? _release;
    private CancellationTokenSource? _cts;
    private Storyboard? _spinStory;
    private bool _previewMode;
    private bool _downloading;

    public UpdateWindow()
    {
        InitializeComponent();
        CurrentVerSub.Text = $"当前版本 v{UpdateService.Instance.CurrentVersion}";
        Loaded += OnLoaded;
        Closed += (_, _) =>
        {
            _cts?.Cancel();
            _cts?.Dispose();
            _spinStory?.Stop();
        };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_previewMode) return;

        Opacity = 0;
        var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.25 };
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
        PopScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.93, 1.0, TimeSpan.FromMilliseconds(250)) { EasingFunction = ease });
        PopScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.93, 1.0, TimeSpan.FromMilliseconds(250)) { EasingFunction = ease });

        await CheckAsync();
    }

    private void InnerClipGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 2 && e.NewSize.Height > 2)
            InnerClipGrid.Clip = new RectangleGeometry(new Rect(0, 0, e.NewSize.Width, e.NewSize.Height), 19, 19);
    }

    private void SetView(FrameworkElement view)
    {
        CheckingView.Visibility = Visibility.Collapsed;
        UpToDateView.Visibility = Visibility.Collapsed;
        AvailableView.Visibility = Visibility.Collapsed;
        DownloadingView.Visibility = Visibility.Collapsed;
        ErrorView.Visibility = Visibility.Collapsed;
        view.Visibility = Visibility.Visible;
    }

    private void StartSpinner()
    {
        if (_spinStory != null) return;
        var anim = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.8)) { RepeatBehavior = RepeatBehavior.Forever };
        Storyboard.SetTarget(anim, SpinAngle);
        Storyboard.SetTargetProperty(anim, new PropertyPath(RotateTransform.AngleProperty));
        _spinStory = new Storyboard();
        _spinStory.Children.Add(anim);
        _spinStory.Begin();
    }

    private async Task CheckAsync()
    {
        SetView(CheckingView);
        StartSpinner();
        _cts?.Cancel();
        _cts = new CancellationTokenSource();

        var res = await UpdateService.Instance.CheckForUpdateAsync(_cts.Token);
        _spinStory?.Stop();
        if (!IsLoaded) return;

        if (!res.Success || res.Latest == null)
        {
            ErrorDescText.Text = res.ErrorMessage ?? "无法连接 GitHub，请检查网络或稍后再试。";
            SetView(ErrorView);
            return;
        }

        _release = res.Latest;
        if (!res.HasUpdate)
        {
            UpToDateDesc.Text = $"你正在使用最新的 AuraDock v{UpdateService.Instance.CurrentVersion}，无需更新。";
            SetView(UpToDateView);
            return;
        }

        ShowAvailable(_release);
    }

    private void ShowAvailable(AppReleaseInfo info)
    {
        OldVerPill.Text = $"v{UpdateService.Instance.CurrentVersion}";
        NewVerPill.Text = info.TagName.StartsWith('v') ? info.TagName : $"v{info.TagName}";
        ReleaseTitleText.Text = string.IsNullOrWhiteSpace(info.Title) ? $"AuraDock {info.TagName}" : info.Title;
        AssetSizeText.Text = info.AssetSize > 0 ? $"约 {SystemOptimizerCatalog.FormatBytes(info.AssetSize)}" : "在线升级";
        ReleaseNotesText.Text = UpdateService.FormatReleaseNotes(info.Notes);
        SetView(AvailableView);
    }

    private async void StartDownload_Click(object sender, RoutedEventArgs e)
    {
        if (_release == null || _downloading) return;
        UiFeedbackService.PlaySparkle();
        _downloading = true;
        CloseBtn.IsEnabled = false;
        SetView(DownloadingView);
        DlTitleText.Text = $"正在下载 {_release.TagName} 安装包…";
        DlBytesText.Text = $"0 B / {SystemOptimizerCatalog.FormatBytes(_release.AssetSize)}";
        DlSpeedText.Text = "连接中…";
        DlFill.Width = 0;

        _cts?.Cancel();
        _cts = new CancellationTokenSource();

        var progress = new Progress<UpdateDownloadProgress>(p =>
        {
            if (!IsLoaded) return;
            DlRouteText.Text = p.RouteLabel;
            DlBytesText.Text = p.TotalBytes > 0
                ? $"{SystemOptimizerCatalog.FormatBytes(p.BytesReceived)} / {SystemOptimizerCatalog.FormatBytes(p.TotalBytes)}"
                : SystemOptimizerCatalog.FormatBytes(p.BytesReceived);
            DlSpeedText.Text = $"{SystemOptimizerCatalog.FormatBytes((long)p.SpeedBytesPerSec)}/s";
            double maxW = DlTrack.ActualWidth > 10 ? DlTrack.ActualWidth : 396;
            DlFill.Width = Math.Max(p.Ratio > 0 ? 10 : 0, maxW * p.Ratio);
        });

        try
        {
            var (ok, path, err) = await UpdateService.Instance.DownloadInstallerAsync(_release, progress, _cts.Token);
            if (!IsLoaded) return;

            if (!ok || string.IsNullOrEmpty(path))
            {
                _downloading = false;
                CloseBtn.IsEnabled = true;
                ErrorDescText.Text = err ?? "下载失败，请稍后重试。";
                SetView(ErrorView);
                return;
            }

            DlTitleText.Text = "校验通过，正在启动自动升级…";
            DlSpeedText.Text = "已完成";
            double maxW = DlTrack.ActualWidth > 10 ? DlTrack.ActualWidth : 396;
            DlFill.Width = maxW;
            await Task.Delay(350);
            if (!UpdateService.Instance.LaunchInstallerAndExit(path))
            {
                _downloading = false;
                CloseBtn.IsEnabled = true;
                ErrorDescText.Text = "安装包已下载完成，但未能自动启动安装器。";
                SetView(ErrorView);
            }
        }
        catch (OperationCanceledException)
        {
            _downloading = false;
            CloseBtn.IsEnabled = true;
            if (_release != null) ShowAvailable(_release);
        }
    }

    private void CancelDownload_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        _cts?.Cancel();
    }

    private async void Recheck_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        await CheckAsync();
    }

    private void OpenReleases_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        try { Process.Start(new ProcessStartInfo(UpdateService.ReleasesPageUrl) { UseShellExecute = true }); } catch { }
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            try { DragMove(); } catch { }
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (_downloading) return;
        UiFeedbackService.PlayTap();
        Close();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !_downloading) Close();
    }

    internal void ConfigureForPreview(string stage)
    {
        _previewMode = true;
        Opacity = 1;
        PopScale.ScaleX = 1;
        PopScale.ScaleY = 1;

        var mock = new AppReleaseInfo
        {
            TagName = "v4.7.0",
            Version = new Version(4, 7, 0),
            Title = "AuraDock v4.7.0 — 性能与交互体验提升",
            AssetSize = 2_985_000,
            Notes = "核心更新亮点\n• 全面升级暖白陶釉陶瓷美学与 8 枚透明 3D 陶瓷小件\n• 新增 60fps 可拖拽 360° 旋转极光陶瓷星球\n• 支持 GitHub 多线路自动检测更新与 SHA-256 校验\n• 新增问题反馈弹窗，直达作者邮箱"
        };

        switch (stage)
        {
            case "downloading":
                SetView(DownloadingView);
                DlTitleText.Text = "正在下载 v4.7.0 安装包…";
                DlRouteText.Text = "国内加速镜像";
                DlBytesText.Text = "2.1 MB / 2.8 MB";
                DlSpeedText.Text = "4.2 MB/s";
                DlFill.Width = 290;
                break;
            case "uptodate":
                SetView(UpToDateView);
                break;
            default:
                ShowAvailable(mock);
                break;
        }
    }
}
