using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using AuraDock.Models;
using AuraDock.Services;
using Microsoft.Win32;

namespace AuraDock.Views;

public partial class WallpaperDrawerControl : UserControl
{
    private const int PageSize = 18;

    private readonly ObservableCollection<WallpaperCardVm> _cards = new();
    private readonly List<RadioButton> _categoryTabs = new();

    private CancellationTokenSource? _queryCts;
    private CancellationTokenSource? _thumbCts;
    private CancellationTokenSource? _toastCts;

    private Storyboard? _spinnerStory;
    private Storyboard? _pulseStory;

    private bool _initialized;
    private bool _loading;
    private bool _loadingMore;
    private bool _hasMore;
    private int _currentPage = 1;
    private string _currentCategory = string.Empty;
    private string _currentKeyword = string.Empty;
    private bool _syncingUi;

    public event EventHandler? CloseRequested;

    private App Host => (App)Application.Current;
    private AppConfig Cfg => Host.Config;

    public WallpaperDrawerControl()
    {
        InitializeComponent();
        CardList.ItemsSource = _cards;

        Loaded += (_, _) =>
        {
            WallpaperEngineService.Instance.StateChanged += OnEngineStateChanged;
            WallpaperDownloadService.Instance.ProgressChanged += OnDownloadProgressChanged;
            WallpaperDownloadService.Instance.LibraryChanged += OnLibraryChanged;
            SyncPlaybackBar();
        };

        Unloaded += (_, _) =>
        {
            WallpaperEngineService.Instance.StateChanged -= OnEngineStateChanged;
            WallpaperDownloadService.Instance.ProgressChanged -= OnDownloadProgressChanged;
            WallpaperDownloadService.Instance.LibraryChanged -= OnLibraryChanged;
            StopSpinner();
            StopPulse();
            CancelPendingLoads();
        };
    }

    public async void OnDrawerOpened()
    {
        SyncPlaybackBar();
        UpdateSourceStatusUi();
        if (!_initialized)
        {
            _initialized = true;
            _currentCategory = Cfg.Wallpaper.LastCategory ?? string.Empty;
            await LoadCategoriesAndFirstPageAsync();
        }
        else
        {
            SyncCardStates();
            if (string.Equals(_currentCategory, WallpaperCatalogService.LocalCategoryId, StringComparison.OrdinalIgnoreCase))
            {
                await QueryPageAsync(reset: true);
            }
        }
    }

    public void OnDrawerClosed()
    {
        // 抽屉关闭时只取消目录与缩略图加载，后台下载任务继续保持
        CancelPendingLoads();
    }

    private void CancelPendingLoads()
    {
        try { _queryCts?.Cancel(); } catch { }
        try { _thumbCts?.Cancel(); } catch { }
    }

    #region 分类与目录加载

    private async Task LoadCategoriesAndFirstPageAsync()
    {
        SetLoadingState(true, "正在连接云端壁纸库…");
        try
        {
            var cats = await WallpaperCatalogService.Instance.GetCategoriesAsync();
            BuildCategoryTabs(cats);
        }
        catch
        {
            BuildFallbackCategoryTabs();
        }

        await QueryPageAsync(reset: true);
    }

    private void BuildFallbackCategoryTabs()
    {
        var fallback = new[]
        {
            new WallpaperCategory(string.Empty, "精选推荐"),
            new WallpaperCategory("Anime", "动漫二次元"),
            new WallpaperCategory("Landscape", "自然风景"),
            new WallpaperCategory("Science Fiction", "赛博科幻"),
            new WallpaperCategory("Game", "游戏世界"),
            new WallpaperCategory("Fantasy", "奇幻唯美"),
            new WallpaperCategory("Abstract", "抽象极简"),
            new WallpaperCategory("Space", "星空宇宙"),
            new WallpaperCategory("Vehicles", "炫酷载具"),
            new WallpaperCategory(WallpaperCatalogService.LocalCategoryId, "本地已下载", isLocal: true)
        };
        BuildCategoryTabs(fallback);
    }

    private void BuildCategoryTabs(IReadOnlyList<WallpaperCategory> cats)
    {
        CategoryPanel.Children.Clear();
        _categoryTabs.Clear();

        var tabStyle = (Style)Resources["WpTab"];
        bool matched = false;

        foreach (var cat in cats)
        {
            var label = cat.Count > 0 ? $"{cat.DisplayName} ({cat.Count})" : cat.DisplayName;
            var rb = new RadioButton
            {
                Content = label,
                Tag = cat.Id,
                GroupName = "WallpaperCategory",
                Style = tabStyle
            };
            if (string.Equals(cat.Id, _currentCategory, StringComparison.OrdinalIgnoreCase))
            {
                rb.IsChecked = true;
                matched = true;
            }
            rb.Click += CategoryTab_Click;
            CategoryPanel.Children.Add(rb);
            _categoryTabs.Add(rb);
        }

        if (!matched && _categoryTabs.Count > 0)
        {
            _categoryTabs[0].IsChecked = true;
            _currentCategory = _categoryTabs[0].Tag as string ?? string.Empty;
        }

        // 确保当前选中的分类标签（如靠右的「本地已下载」）自动滚动到可视区内
        var activeTab = _categoryTabs.FirstOrDefault(t => t.IsChecked == true);
        if (activeTab != null)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try { activeTab.BringIntoView(); } catch { }
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    private void UpdateLocalCategoryCount()
    {
        int count = WallpaperCatalogService.Instance.GetDownloadedWallpapers().Count;
        foreach (var rb in _categoryTabs)
        {
            if (string.Equals(rb.Tag as string, WallpaperCatalogService.LocalCategoryId, StringComparison.OrdinalIgnoreCase))
            {
                rb.Content = count > 0 ? $"本地已下载 ({count})" : "本地已下载";
                break;
            }
        }
    }

    private async Task QueryPageAsync(bool reset)
    {
        if (reset)
        {
            CancelPendingLoads();
            _queryCts = new CancellationTokenSource();
            _thumbCts = new CancellationTokenSource();
            _currentPage = 1;
            _loading = true;
            _loadingMore = false;
            _hasMore = false;

            _cards.Clear();
            LoadMoreArea.Visibility = Visibility.Collapsed;
            EndText.Visibility = Visibility.Collapsed;
            EmptyState.Visibility = Visibility.Collapsed;
            SetLoadingState(true, string.IsNullOrWhiteSpace(_currentKeyword) ? "正在加载云端壁纸…" : $"正在搜索「{_currentKeyword}」…");
            GridScroller.ScrollToTop();
        }
        else
        {
            if (_loading || _loadingMore || !_hasMore) return;
            _loadingMore = true;
            LoadMoreBtn.IsEnabled = false;
            LoadMoreText.Text = "正在加载更多…";
        }

        var qCt = _queryCts?.Token ?? CancellationToken.None;
        var tCt = _thumbCts?.Token ?? CancellationToken.None;
        int targetPage = reset ? 1 : _currentPage + 1;

        try
        {
            var (items, hasMore) = await WallpaperCatalogService.Instance.QueryCatalogAsync(
                _currentCategory, _currentKeyword, targetPage, PageSize, qCt);

            if (qCt.IsCancellationRequested) return;

            _currentPage = targetPage;
            _hasMore = hasMore;

            var newVms = new List<WallpaperCardVm>(items.Count);
            foreach (var item in items)
            {
                var vm = new WallpaperCardVm(item);
                vm.SyncActive(WallpaperEngineService.Instance.CurrentWallpaperId, WallpaperEngineService.Instance.CurrentLocalPath);
                var dl = WallpaperDownloadService.Instance.GetProgress(item.Id);
                if (dl != null && !dl.IsCompleted && !dl.IsCanceled && !dl.IsFailed)
                    vm.ApplyDownloadProgress(dl);
                _cards.Add(vm);
                newVms.Add(vm);
            }

            SetLoadingState(false);
            UpdateEmptyAndPaginationState();
            _ = LoadThumbnailsAsync(newVms, tCt);
        }
        catch (OperationCanceledException)
        {
            // 被新查询取消，忽略
        }
        catch
        {
            if (qCt.IsCancellationRequested) return;
            SetLoadingState(false);
            if (reset)
                ShowEmptyState(isError: true);
            else
                ShowToast("加载更多失败，请稍后重试");
        }
        finally
        {
            _loading = false;
            _loadingMore = false;
            LoadMoreBtn.IsEnabled = true;
            LoadMoreText.Text = "加载更多";
        }
    }

    private async Task LoadThumbnailsAsync(List<WallpaperCardVm> vms, CancellationToken ct)
    {
        var tasks = new List<Task>(vms.Count);
        foreach (var vm in vms)
        {
            tasks.Add(LoadSingleThumbAsync(vm, ct));
        }
        try { await Task.WhenAll(tasks); } catch { }
    }

    private async Task LoadSingleThumbAsync(WallpaperCardVm vm, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return;
        try
        {
            var bmp = await WallpaperCatalogService.Instance.GetThumbnailAsync(vm.Item, ct);
            if (bmp != null && !ct.IsCancellationRequested)
            {
                await Dispatcher.InvokeAsync(() => vm.Thumb = bmp);
            }
        }
        catch { }
    }

    private void UpdateEmptyAndPaginationState()
    {
        if (_cards.Count == 0)
        {
            ShowEmptyState(isError: false);
            LoadMoreArea.Visibility = Visibility.Collapsed;
            EndText.Visibility = Visibility.Collapsed;
            return;
        }

        EmptyState.Visibility = Visibility.Collapsed;
        LoadMoreArea.Visibility = _hasMore ? Visibility.Visible : Visibility.Collapsed;
        EndText.Visibility = !_hasMore ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowEmptyState(bool isError)
    {
        EmptyState.Visibility = Visibility.Visible;
        bool isLocal = string.Equals(_currentCategory, WallpaperCatalogService.LocalCategoryId, StringComparison.OrdinalIgnoreCase);

        if (isError)
        {
            EmptyGlyph.Text = "\uE774";
            EmptyTitle.Text = "暂时无法连接云端壁纸库";
            EmptyDesc.Text = "请检查网络连接后点击重新加载，已下载的壁纸仍可在「本地已下载」中使用。";
            RetryText.Text = "重新加载";
            RetryBtn.Visibility = Visibility.Visible;
        }
        else if (isLocal)
        {
            EmptyGlyph.Text = "\uE8B9";
            EmptyTitle.Text = "本地壁纸库还是空的";
            EmptyDesc.Text = "在云端分类点击任意壁纸即可自动下载，或点击右上角「导入本地」选择你的视频或图片。";
            RetryText.Text = "导入本地壁纸";
            RetryBtn.Visibility = Visibility.Visible;
        }
        else if (!string.IsNullOrWhiteSpace(_currentKeyword))
        {
            EmptyGlyph.Text = "\uE721";
            EmptyTitle.Text = $"没有找到与「{_currentKeyword}」匹配的壁纸";
            EmptyDesc.Text = "换个关键词试试，如 赛博 / 动漫 / 星空 / 风景 / 极简，或清空搜索查看全部。";
            RetryText.Text = "清空搜索";
            RetryBtn.Visibility = Visibility.Visible;
        }
        else
        {
            EmptyGlyph.Text = "\uE774";
            EmptyTitle.Text = "当前分类暂无可用壁纸";
            EmptyDesc.Text = "请尝试刷新或切换其他分类浏览更多精彩动态壁纸。";
            RetryText.Text = "重新加载";
            RetryBtn.Visibility = Visibility.Visible;
        }
    }

    private void SetLoadingState(bool loading, string? message = null)
    {
        if (loading)
        {
            if (!string.IsNullOrWhiteSpace(message)) LoadingText.Text = message;
            LoadingState.Visibility = Visibility.Visible;
            StartSpinner();
        }
        else
        {
            LoadingState.Visibility = Visibility.Collapsed;
            StopSpinner();
        }
    }

    private void StartSpinner()
    {
        if (_spinnerStory != null) return;
        var anim = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(900))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        Storyboard.SetTarget(anim, SpinnerRot);
        Storyboard.SetTargetProperty(anim, new PropertyPath(RotateTransform.AngleProperty));
        _spinnerStory = new Storyboard();
        _spinnerStory.Children.Add(anim);
        _spinnerStory.Begin();
    }

    private void StopSpinner()
    {
        _spinnerStory?.Stop();
        _spinnerStory = null;
    }

    #endregion

    #region 交互事件（工具栏 / 分类 / 卡片 / 下载与本地操作）

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        try { Window.GetWindow(this)?.DragMove(); } catch { }
    }

    private void Collapse_Click(object sender, RoutedEventArgs e)
    {
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private async void CategoryTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton rb) return;
        var next = rb.Tag as string ?? string.Empty;
        UiFeedbackService.PlayTap();

        if (string.Equals(next, _currentCategory, StringComparison.OrdinalIgnoreCase)) return;
        _currentCategory = next;
        Cfg.Wallpaper.LastCategory = _currentCategory;
        Host.ConfigStore.Save(Cfg);
        await QueryPageAsync(reset: true);
    }

    private void Tabs_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        TabsScroller.ScrollToHorizontalOffset(TabsScroller.HorizontalOffset - e.Delta * 0.6);
        e.Handled = true;
    }

    private async void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        UiFeedbackService.PlayTap();
        _currentKeyword = SearchBox.Text.Trim();
        await QueryPageAsync(reset: true);
    }

    private async void Search_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        _currentKeyword = SearchBox.Text.Trim();
        await QueryPageAsync(reset: true);
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        RefreshRot.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(480))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });

        try
        {
            SetLoadingState(true, "正在刷新云端目录…");
            await WallpaperCatalogService.Instance.RefreshCatalogAsync();
            var cats = await WallpaperCatalogService.Instance.GetCategoriesAsync();
            BuildCategoryTabs(cats);
        }
        catch { }

        await QueryPageAsync(reset: true);
    }

    private void UpdateSourceStatusUi()
    {
        bool hasCustom = WallpaperCatalogService.Instance.HasCustomCatalog ||
                         WallpaperCatalogService.Instance.HasCustomMirror;
        HeaderSubText.Text = hasCustom ? "国内高速源 · 多线程" : "多线程直连加速";
        SourceBtn.Foreground = new SolidColorBrush(hasCustom
            ? Color.FromRgb(0x4A, 0xDE, 0x80)
            : Color.FromRgb(0xC9, 0xD0, 0xDE));
        SourceBtn.BorderBrush = new SolidColorBrush(hasCustom
            ? Color.FromArgb(0x66, 0x4A, 0xDE, 0x80)
            : Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF));
    }

    private void SourceBtn_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        if (SourceOverlay.Visibility == Visibility.Visible)
        {
            SourceOverlay.Visibility = Visibility.Collapsed;
            return;
        }

        CustomCatalogBox.Text = Cfg.Wallpaper.CustomCatalogUrl ?? string.Empty;
        CustomMirrorBox.Text = Cfg.Wallpaper.CustomMirrorBaseUrl ?? string.Empty;
        SourceOverlay.Visibility = Visibility.Visible;
        CustomCatalogBox.Focus();
        CustomCatalogBox.CaretIndex = CustomCatalogBox.Text.Length;
    }

    private void SourceCancel_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        SourceOverlay.Visibility = Visibility.Collapsed;
    }

    private async void SourceReset_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        CustomCatalogBox.Text = string.Empty;
        CustomMirrorBox.Text = string.Empty;
        await ApplyAndReloadSourceAsync(string.Empty, string.Empty, "已恢复默认壁纸源并开启多线程加速");
    }

    private async void SourceSave_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        string catalogUrl = CustomCatalogBox.Text.Trim();
        string mirrorUrl = CustomMirrorBox.Text.Trim().TrimEnd('/');

        if (!string.IsNullOrEmpty(catalogUrl) && !IsValidHttpUrl(catalogUrl))
        {
            ShowToast("目录 URL 必须以 http:// 或 https:// 开头");
            CustomCatalogBox.Focus();
            return;
        }
        if (!string.IsNullOrEmpty(mirrorUrl) && !IsValidHttpUrl(mirrorUrl))
        {
            ShowToast("镜像域名必须以 http:// 或 https:// 开头");
            CustomMirrorBox.Focus();
            return;
        }

        await ApplyAndReloadSourceAsync(catalogUrl, mirrorUrl,
            string.IsNullOrEmpty(catalogUrl) && string.IsNullOrEmpty(mirrorUrl)
                ? "已恢复默认壁纸源"
                : "壁纸源配置已保存并刷新目录");
    }

    private static bool IsValidHttpUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private async Task ApplyAndReloadSourceAsync(string catalogUrl, string mirrorUrl, string toastMessage)
    {
        SourceOverlay.Visibility = Visibility.Collapsed;

        Cfg.Wallpaper.CustomCatalogUrl = catalogUrl;
        Cfg.Wallpaper.CustomMirrorBaseUrl = mirrorUrl;
        Host.ConfigStore.Save(Cfg);
        WallpaperCatalogService.Instance.ApplySettings(Cfg.Wallpaper);
        UpdateSourceStatusUi();

        try
        {
            SetLoadingState(true, "正在连接新的壁纸源…");
            await WallpaperCatalogService.Instance.RefreshCatalogAsync();
            var cats = await WallpaperCatalogService.Instance.GetCategoriesAsync();
            if (!string.IsNullOrEmpty(catalogUrl) && cats.Any(c => c.Id == WallpaperCatalogService.CustomCategoryId))
            {
                _currentCategory = WallpaperCatalogService.CustomCategoryId;
                Cfg.Wallpaper.LastCategory = _currentCategory;
                Host.ConfigStore.Save(Cfg);
            }
            BuildCategoryTabs(cats);
        }
        catch { }

        await QueryPageAsync(reset: true);
        ShowToast(toastMessage);
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        await ImportAndApplyLocalAsync();
    }

    private async Task ImportAndApplyLocalAsync()
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择本地动态或静态壁纸",
            Filter = "支持的图片与视频|*.mp4;*.wmv;*.mov;*.jpg;*.jpeg;*.png;*.webp|视频文件 (*.mp4;*.wmv;*.mov)|*.mp4;*.wmv;*.mov|图片文件 (*.jpg;*.png;*.webp)|*.jpg;*.jpeg;*.png;*.webp|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;

        var item = await WallpaperCatalogService.Instance.ImportLocalWallpaperAsync(dlg.FileName);
        if (item == null)
        {
            ShowToast("导入失败：不支持的文件格式或文件无法读取");
            return;
        }

        UpdateLocalCategoryCount();
        await ApplyWallpaperItemAsync(item);

        if (string.Equals(_currentCategory, WallpaperCatalogService.LocalCategoryId, StringComparison.OrdinalIgnoreCase))
        {
            await QueryPageAsync(reset: true);
        }
        else
        {
            SyncCardStates();
        }
        ShowToast($"已导入并应用「{item.Title}」");
    }

    private async void Retry_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        bool isLocal = string.Equals(_currentCategory, WallpaperCatalogService.LocalCategoryId, StringComparison.OrdinalIgnoreCase);
        if (isLocal && _cards.Count == 0)
        {
            await ImportAndApplyLocalAsync();
            return;
        }

        if (!string.IsNullOrWhiteSpace(_currentKeyword) && _cards.Count == 0)
        {
            SearchBox.Text = string.Empty;
            _currentKeyword = string.Empty;
        }
        await LoadCategoriesAndFirstPageAsync();
    }

    private async void GridScroller_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_loading || _loadingMore || !_hasMore) return;
        if (e.ExtentHeight <= e.ViewportHeight) return;
        if (e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 160)
        {
            await QueryPageAsync(reset: false);
        }
    }

    private async void LoadMore_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        await QueryPageAsync(reset: false);
    }

    private void Card_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (sender is not FrameworkElement el) return;
        AnimateCardScale(el, 0.96, 70);
    }

    private async void Card_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (sender is not FrameworkElement el) return;
        AnimateCardScale(el, 1.0, 200);

        if (el.DataContext is not WallpaperCardVm vm) return;
        if (vm.IsDownloading) return;
        await HandleCardActionAsync(vm);
    }

    private void Card_MouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement el)
            AnimateCardScale(el, 1.0, 180);
    }

    private static void AnimateCardScale(FrameworkElement el, double target, int ms)
    {
        if (el.RenderTransform is not TransformGroup tg) return;
        var st = tg.Children.OfType<ScaleTransform>().FirstOrDefault();
        if (st == null) return;

        IEasingFunction ease = target < 1.0
            ? new QuadraticEase { EasingMode = EasingMode.EaseOut }
            : new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 };

        st.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(target, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease });
        st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(target, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease });
    }

    private async void CardAction_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement el || el.DataContext is not WallpaperCardVm vm) return;
        await HandleCardActionAsync(vm);
    }

    private async Task HandleCardActionAsync(WallpaperCardVm vm)
    {
        UiFeedbackService.PlayTap();
        if (vm.IsDownloading) return;

        if (vm.IsDownloaded && !string.IsNullOrWhiteSpace(vm.Item.LocalFilePath) && File.Exists(vm.Item.LocalFilePath))
        {
            await ApplyWallpaperItemAsync(vm.Item);
            return;
        }

        vm.IsDownloading = true;
        vm.ProgressRatio = 0;
        vm.ProgressText = "准备中…";
        vm.SpeedText = string.IsNullOrWhiteSpace(vm.Item.VideoUrl) ? "正在解析视频地址…" : "正在探测多线路加速…";

        try
        {
            var localPath = await WallpaperDownloadService.Instance.DownloadAsync(vm.Item);
            vm.Item.LocalFilePath = localPath;
            vm.IsDownloading = false;
            vm.RefreshComputed();
            UpdateLocalCategoryCount();

            await ApplyWallpaperItemAsync(vm.Item);
            ShowToast($"已下载并应用「{vm.Title}」");
        }
        catch (OperationCanceledException)
        {
            vm.IsDownloading = false;
            vm.RefreshComputed();
            ShowToast($"已取消下载「{vm.Title}」");
        }
        catch (Exception ex)
        {
            vm.IsDownloading = false;
            vm.RefreshComputed();
            ShowToast($"下载失败：{ex.Message}");
        }
    }

    private void CardCancel_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement el || el.DataContext is not WallpaperCardVm vm) return;
        UiFeedbackService.PlayTap();
        WallpaperDownloadService.Instance.CancelDownload(vm.Item.Id);
    }

    private async void CardDelete_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement el || el.DataContext is not WallpaperCardVm vm) return;
        UiFeedbackService.PlayTap();

        bool wasActive = vm.IsActive;
        bool deleted = WallpaperCatalogService.Instance.DeleteLocalWallpaper(vm.Item.Id);
        if (!deleted)
        {
            ShowToast("未能删除本地文件，请稍后重试");
            return;
        }

        vm.Item.LocalFilePath = null;
        vm.Item.DownloadedAt = null;
        vm.IsActive = false;
        vm.RefreshComputed();

        if (wasActive)
        {
            Cfg.Wallpaper.Enabled = false;
            Cfg.Wallpaper.ActiveWallpaperId = string.Empty;
            Cfg.Wallpaper.ActiveLocalPath = string.Empty;
            Cfg.Wallpaper.ActiveTitle = string.Empty;
            Host.ConfigStore.Save(Cfg);
        }

        UpdateLocalCategoryCount();
        if (string.Equals(_currentCategory, WallpaperCatalogService.LocalCategoryId, StringComparison.OrdinalIgnoreCase))
        {
            _cards.Remove(vm);
            UpdateEmptyAndPaginationState();
        }
        else
        {
            SyncCardStates();
        }
        ShowToast($"已清理本地缓存「{vm.Title}」");
        await Task.CompletedTask;
    }

    private async Task ApplyWallpaperItemAsync(WallpaperItem item)
    {
        if (string.IsNullOrWhiteSpace(item.LocalFilePath) || !File.Exists(item.LocalFilePath))
        {
            ShowToast("壁纸文件不存在，无法应用");
            return;
        }

        WallpaperEngineService.Instance.ApplySettings(Cfg.Wallpaper);
        bool ok = await WallpaperEngineService.Instance.ApplyLocalFileAsync(item.LocalFilePath, item.Id, item.Title);
        if (!ok)
        {
            ShowToast(WallpaperEngineService.Instance.LastError ?? "应用壁纸失败");
            return;
        }

        Cfg.Wallpaper.Enabled = true;
        Cfg.Wallpaper.ActiveWallpaperId = item.Id;
        Cfg.Wallpaper.ActiveLocalPath = item.LocalFilePath;
        Cfg.Wallpaper.ActiveTitle = item.Title;
        Host.ConfigStore.Save(Cfg);

        SyncCardStates();
        SyncPlaybackBar();
    }

    #endregion

    #region 底部迷你播放控制栏与引擎事件同步

    public void SyncPlaybackBar()
    {
        _syncingUi = true;
        try
        {
            var eng = WallpaperEngineService.Instance;
            bool active = eng.IsActive;

            NowTitle.Text = active && !string.IsNullOrWhiteSpace(eng.CurrentTitle)
                ? eng.CurrentTitle
                : "未启用动态壁纸";
            NowSub.Text = eng.StatusText;

            switch (eng.State)
            {
                case WallpaperPlaybackState.Playing:
                    StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80));
                    StatusDotHalo.Fill = new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80));
                    StartPulse();
                    PlayPauseGlyph.Text = "\uE769"; // Pause
                    break;
                case WallpaperPlaybackState.Paused:
                    StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24));
                    StopPulse();
                    PlayPauseGlyph.Text = "\uE768"; // Play
                    break;
                case WallpaperPlaybackState.PausedByFullscreen:
                    StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0x60, 0xA5, 0xFA));
                    StopPulse();
                    PlayPauseGlyph.Text = "\uE768";
                    break;
                case WallpaperPlaybackState.Error:
                    StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
                    StopPulse();
                    PlayPauseGlyph.Text = "\uE768";
                    break;
                default:
                    StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0x5E, 0x66, 0x76));
                    StopPulse();
                    PlayPauseGlyph.Text = "\uE768";
                    break;
            }

            bool isVideo = active && eng.CurrentMediaKind == WallpaperMediaKind.Video;
            PlayPauseBtn.IsEnabled = isVideo;
            StopBtn.IsEnabled = active;
            MuteBtn.IsEnabled = true;

            bool muted = Cfg.Wallpaper.Muted;
            MuteGlyph.Text = muted ? "\uE74F" : "\uE767";
            VolumeSlider.Value = Cfg.Wallpaper.Volume;
            FullscreenPauseToggle.IsChecked = Cfg.Wallpaper.PauseOnFullscreen;
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private void StartPulse()
    {
        if (_pulseStory != null) return;
        var scaleX = new DoubleAnimation(1.0, 2.2, TimeSpan.FromMilliseconds(1400)) { RepeatBehavior = RepeatBehavior.Forever };
        var scaleY = new DoubleAnimation(1.0, 2.2, TimeSpan.FromMilliseconds(1400)) { RepeatBehavior = RepeatBehavior.Forever };
        var fade = new DoubleAnimation(0.65, 0.0, TimeSpan.FromMilliseconds(1400)) { RepeatBehavior = RepeatBehavior.Forever };

        Storyboard.SetTarget(scaleX, StatusHaloScale);
        Storyboard.SetTargetProperty(scaleX, new PropertyPath(ScaleTransform.ScaleXProperty));
        Storyboard.SetTarget(scaleY, StatusHaloScale);
        Storyboard.SetTargetProperty(scaleY, new PropertyPath(ScaleTransform.ScaleYProperty));
        Storyboard.SetTarget(fade, StatusDotHalo);
        Storyboard.SetTargetProperty(fade, new PropertyPath(OpacityProperty));

        _pulseStory = new Storyboard();
        _pulseStory.Children.Add(scaleX);
        _pulseStory.Children.Add(scaleY);
        _pulseStory.Children.Add(fade);
        _pulseStory.Begin();
    }

    private void StopPulse()
    {
        _pulseStory?.Stop();
        _pulseStory = null;
        StatusDotHalo.Opacity = 0;
    }

    private void SyncCardStates()
    {
        string? activeId = WallpaperEngineService.Instance.CurrentWallpaperId;
        string? activePath = WallpaperEngineService.Instance.CurrentLocalPath;
        var lib = WallpaperCatalogService.Instance.GetDownloadedWallpapers()
            .ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);

        foreach (var vm in _cards)
        {
            if (lib.TryGetValue(vm.Item.Id, out var local))
            {
                vm.Item.LocalFilePath = local.LocalFilePath;
                vm.Item.FileSizeBytes = local.FileSizeBytes;
                vm.Item.DownloadedAt = local.DownloadedAt;
            }
            else if (!string.Equals(vm.Item.SourceType, "local", StringComparison.OrdinalIgnoreCase)
                     && !string.IsNullOrWhiteSpace(vm.Item.LocalFilePath)
                     && !File.Exists(vm.Item.LocalFilePath))
            {
                vm.Item.LocalFilePath = null;
            }
            vm.SyncActive(activeId, activePath);
        }
    }

    private void OnEngineStateChanged()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!IsLoaded) return;
            SyncPlaybackBar();
            SyncCardStates();
        }));
    }

    private void OnDownloadProgressChanged(WallpaperDownloadProgress p)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!IsLoaded) return;
            foreach (var vm in _cards)
            {
                if (string.Equals(vm.Item.Id, p.WallpaperId, StringComparison.OrdinalIgnoreCase))
                {
                    vm.ApplyDownloadProgress(p);
                }
            }
        }));
    }

    private void OnLibraryChanged()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!IsLoaded) return;
            UpdateLocalCategoryCount();
            SyncCardStates();
        }));
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        WallpaperEngineService.Instance.TogglePause();
        SyncPlaybackBar();
    }

    private void Mute_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingUi) return;
        Cfg.Wallpaper.Muted = !Cfg.Wallpaper.Muted;
        UiFeedbackService.PlaySwitch(!Cfg.Wallpaper.Muted);
        WallpaperEngineService.Instance.SetMuted(Cfg.Wallpaper.Muted);
        Host.ConfigStore.Save(Cfg);
        SyncPlaybackBar();
    }

    private void Volume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingUi) return;
        double v = Math.Clamp(e.NewValue, 0.0, 1.0);
        Cfg.Wallpaper.Volume = v;
        if (Cfg.Wallpaper.Muted && v > 0.01)
        {
            Cfg.Wallpaper.Muted = false;
            WallpaperEngineService.Instance.SetMuted(false);
            MuteGlyph.Text = "\uE767";
        }
        UiFeedbackService.PlayTick();
        WallpaperEngineService.Instance.SetVolume(v);
        Host.ConfigStore.Save(Cfg);
    }

    private void FullscreenPause_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingUi) return;
        bool on = FullscreenPauseToggle.IsChecked == true;
        Cfg.Wallpaper.PauseOnFullscreen = on;
        UiFeedbackService.PlaySwitch(on);
        WallpaperEngineService.Instance.SetPauseOnFullscreen(on);
        Host.ConfigStore.Save(Cfg);
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        WallpaperEngineService.Instance.Stop();
        Cfg.Wallpaper.Enabled = false;
        Host.ConfigStore.Save(Cfg);
        SyncPlaybackBar();
        SyncCardStates();
        ShowToast("已停止动态壁纸并恢复系统桌面壁纸");
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        UiFeedbackService.PlayTap();
        WallpaperCatalogService.Instance.OpenCacheFolder();
    }

    #endregion

    #region 轻提示 Toast

    private async void ShowToast(string message)
    {
        _toastCts?.Cancel();
        _toastCts = new CancellationTokenSource();
        var ct = _toastCts.Token;

        ToastText.Text = message;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        Toast.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        ToastTx.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });

        try
        {
            await Task.Delay(2600, ct);
            Toast.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
            ToastTx.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        }
        catch (OperationCanceledException) { }
    }

    #endregion

    #region 卡片视图模型

    private sealed class WallpaperCardVm : INotifyPropertyChanged
    {
        private BitmapImage? _thumb;
        private bool _isDownloading;
        private double _progressRatio;
        private string _progressText = string.Empty;
        private string _speedText = string.Empty;

        public WallpaperItem Item { get; }

        public WallpaperCardVm(WallpaperItem item)
        {
            Item = item;
        }

        public string Title => string.IsNullOrWhiteSpace(Item.Title) ? "动态壁纸" : Item.Title;
        public string Badge => !string.IsNullOrWhiteSpace(Item.Resolution)
            ? Item.Resolution
            : (Item.IsVideo ? "动态视频" : "静态图片");
        public bool HasBadge => !string.IsNullOrWhiteSpace(Badge);

        public bool IsActive
        {
            get => Item.IsActive;
            set
            {
                if (Item.IsActive == value) return;
                Item.IsActive = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ActionText));
                OnPropertyChanged(nameof(ShowDownloadedMark));
            }
        }

        public bool IsDownloaded => Item.IsDownloaded;
        public bool ShowDownloadedMark => IsDownloaded && !IsActive && !IsDownloading;
        public bool CanDelete => IsDownloaded && !IsDownloading;

        public string ActionText => IsActive
            ? "重新应用"
            : (IsDownloaded ? "应用壁纸" : "下载并应用");

        public string SubText
        {
            get
            {
                var parts = new List<string>(2);
                if (!string.IsNullOrWhiteSpace(Item.CategoryName)) parts.Add(Item.CategoryName);
                if (!string.IsNullOrWhiteSpace(Item.FileSizeDisplay))
                    parts.Add(Item.FileSizeDisplay);
                else if (!string.IsNullOrWhiteSpace(Item.Author))
                    parts.Add(Item.Author);
                return parts.Count > 0 ? string.Join(" · ", parts) : "云端动态壁纸";
            }
        }

        public BitmapImage? Thumb
        {
            get => _thumb;
            set
            {
                if (ReferenceEquals(_thumb, value)) return;
                _thumb = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasThumb));
            }
        }

        public bool HasThumb => _thumb != null;

        public bool IsDownloading
        {
            get => _isDownloading;
            set
            {
                if (_isDownloading == value) return;
                _isDownloading = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ShowDownloadedMark));
                OnPropertyChanged(nameof(CanDelete));
            }
        }

        public double ProgressRatio
        {
            get => _progressRatio;
            set
            {
                if (Math.Abs(_progressRatio - value) < 0.001) return;
                _progressRatio = value;
                OnPropertyChanged();
            }
        }

        public string ProgressText
        {
            get => _progressText;
            set
            {
                if (_progressText == value) return;
                _progressText = value;
                OnPropertyChanged();
            }
        }

        public string SpeedText
        {
            get => _speedText;
            set
            {
                if (_speedText == value) return;
                _speedText = value;
                OnPropertyChanged();
            }
        }

        public void SyncActive(string? activeId, string? activePath)
        {
            bool matchById = !string.IsNullOrWhiteSpace(activeId)
                             && string.Equals(Item.Id, activeId, StringComparison.OrdinalIgnoreCase);
            bool matchByPath = !string.IsNullOrWhiteSpace(activePath)
                               && !string.IsNullOrWhiteSpace(Item.LocalFilePath)
                               && string.Equals(Item.LocalFilePath, activePath, StringComparison.OrdinalIgnoreCase);
            IsActive = matchById || matchByPath;
            RefreshComputed();
        }

        public void RefreshComputed()
        {
            OnPropertyChanged(nameof(IsDownloaded));
            OnPropertyChanged(nameof(ShowDownloadedMark));
            OnPropertyChanged(nameof(CanDelete));
            OnPropertyChanged(nameof(ActionText));
            OnPropertyChanged(nameof(SubText));
        }

        public void ApplyDownloadProgress(WallpaperDownloadProgress p)
        {
            if (p.IsCompleted)
            {
                if (!string.IsNullOrWhiteSpace(p.LocalFilePath))
                    Item.LocalFilePath = p.LocalFilePath;
                if (p.TotalBytes is long tb && tb > 0)
                    Item.FileSizeBytes = tb;
                IsDownloading = false;
                ProgressRatio = 1;
                RefreshComputed();
                return;
            }

            if (p.IsCanceled || p.IsFailed)
            {
                IsDownloading = false;
                ProgressRatio = 0;
                RefreshComputed();
                return;
            }

            IsDownloading = true;
            double ratio = Math.Clamp(p.Percentage / 100.0, 0.0, 1.0);
            ProgressRatio = ratio;
            string basePct = p.TotalBytes > 0 ? $"{p.Percentage:0}%" : "下载中";
            ProgressText = string.IsNullOrWhiteSpace(p.RouteLabel)
                ? (p.TotalBytes > 0 ? basePct : "下载中…")
                : $"{basePct} · {p.RouteLabel}";

            if (p.TotalBytes is long total && total > 0)
            {
                double recvMb = p.BytesReceived / 1048576.0;
                double totalMb = total / 1048576.0;
                SpeedText = string.IsNullOrEmpty(p.SpeedDisplay)
                    ? $"{recvMb:F1} / {totalMb:F1} MB"
                    : $"{p.SpeedDisplay} · {recvMb:F1}/{totalMb:F1}MB";
            }
            else
            {
                double recvMb = p.BytesReceived / 1048576.0;
                SpeedText = string.IsNullOrEmpty(p.SpeedDisplay)
                    ? $"{recvMb:F1} MB"
                    : $"{p.SpeedDisplay} · {recvMb:F1} MB";
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    #endregion
}
