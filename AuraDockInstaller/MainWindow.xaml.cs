using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace AuraDockSetup;

public partial class MainWindow : Window
{
    private const string AppName = "AuraDock";
    private const string AppVersion = "4.6.0";
    private const string UninstallRegKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\AuraDock";
    private const string RunRegKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ExitEventName = @"Local\AuraDock_Exit_9F2A";

    private readonly bool _isTempWorker;
    private bool _uninstallMode;
    private bool _runtimeReady;
    private bool _busy;
    private bool _completed;
    private CancellationTokenSource? _cts;
    private string _targetDir;

    #region Win32 兜底清理

    private const uint WM_CLOSE = 0x0010;
    private const int SW_SHOW = 5;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? cls, string? title);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? cls, string? title);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr w, IntPtr l);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int cmd);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);

    private const uint SHCNE_ASSOCCHANGED = 0x08000000;
    private const uint SHCNE_UPDATEITEM = 0x00002000;
    private const uint SHCNF_IDLIST = 0x0000;
    private const uint SHCNF_PATHW = 0x0005;
    private const uint WM_SETICON = 0x0080;
    private const int SM_CXSMICON = 49;
    private const int SM_CYSMICON = 50;
    private const int SM_CXICON = 11;
    private const int SM_CYICON = 12;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, string dwItem1, IntPtr dwItem2);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImage(IntPtr hinst, IntPtr lpszName, uint uType, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    private void SyncInstallerWindowIcons()
    {
        SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            IntPtr hMod = GetModuleHandle(null);
            int smX = Math.Max(16, GetSystemMetrics(SM_CXSMICON));
            int smY = Math.Max(16, GetSystemMetrics(SM_CYSMICON));
            int lgX = Math.Max(32, GetSystemMetrics(SM_CXICON));
            int lgY = Math.Max(32, GetSystemMetrics(SM_CYICON));
            IntPtr hSmall = LoadImage(hMod, new IntPtr(32512), 1, smX, smY, 0);
            IntPtr hBig = LoadImage(hMod, new IntPtr(32512), 1, lgX, lgY, 0);
            if (hSmall != IntPtr.Zero) SendMessage(hwnd, WM_SETICON, IntPtr.Zero, hSmall);
            if (hBig != IntPtr.Zero) SendMessage(hwnd, WM_SETICON, new IntPtr(1), hBig);
        };
    }

    private static void RefreshShellIconCache(string installDir)
    {
        try
        {
            string exe = Path.Combine(installDir, "AuraDock.exe");
            string deskLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "AuraDock.lnk");
            string startLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppName, "AuraDock.lnk");
            if (File.Exists(exe)) SHChangeNotify(SHCNE_UPDATEITEM, SHCNF_PATHW, exe, IntPtr.Zero);
            if (File.Exists(deskLnk)) SHChangeNotify(SHCNE_UPDATEITEM, SHCNF_PATHW, deskLnk, IntPtr.Zero);
            if (File.Exists(startLnk)) SHChangeNotify(SHCNE_UPDATEITEM, SHCNF_PATHW, startLnk, IntPtr.Zero);
            SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
        }
        catch { }
    }

    #endregion

    public MainWindow(bool uninstallMode, bool isTempWorker, string? explicitDir, bool autoUpdate = false)
    {
        InitializeComponent();
        SyncInstallerWindowIcons();

        _uninstallMode = uninstallMode;
        _isTempWorker = isTempWorker;
        _targetDir = !string.IsNullOrWhiteSpace(explicitDir)
            ? explicitDir!
            : App.ResolveInstalledDir();

        Closed += OnWindowClosed;
        InitView();

        if (autoUpdate && !uninstallMode)
        {
            Loaded += async (_, _) =>
            {
                await Task.Delay(350);
                if (!_busy && !_completed)
                    await RunInstallAsync();
            };
        }
    }

    private void InnerClipGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 2 && e.NewSize.Height > 2)
        {
            InnerClipGrid.Clip = new System.Windows.Media.RectangleGeometry(
                new Rect(0, 0, e.NewSize.Width, e.NewSize.Height), 21, 21);
        }
    }

    private void InitView()
    {
        TitleText.Text = $"{AppName} v{AppVersion}";
        InstallPathBox.Text = _targetDir;

        bool alreadyInstalled = File.Exists(Path.Combine(_targetDir, "AuraDock.exe"));
        AutoStartCheck.IsChecked = IsAutoStartEnabled();

        if (_uninstallMode)
        {
            ModeBadgeText.Text = "卸载向导";
            InstallOptionsPanel.Visibility = Visibility.Collapsed;
            UninstallOptionsPanel.Visibility = Visibility.Visible;
            SwitchUninstallBtn.Visibility = Visibility.Collapsed;
            ActionBtn.Content = "确认卸载";
            ActionBtn.Style = (Style)FindResource("DangerBtn");
            UninstallInfoText.Text =
                $"安装目录：{_targetDir}\n卸载前会自动安全关闭 AuraDock 与任务栏透明引擎、还原桌面图标，并移除快捷方式与注册表项。";
            StatusText.Text = "点击「确认卸载」开始移除。";
            DetailText.Text = "";
        }
        else
        {
            InstallOptionsPanel.Visibility = Visibility.Visible;
            UninstallOptionsPanel.Visibility = Visibility.Collapsed;
            SwitchUninstallBtn.Visibility = alreadyInstalled ? Visibility.Visible : Visibility.Collapsed;

            if (alreadyInstalled)
            {
                ModeBadgeText.Text = "覆盖更新";
                SubtitleText.Text = "检测到已有版本 · 更新将保留全部配置与桌面图标";
                ActionBtn.Content = "立即更新";
            }
            else
            {
                ModeBadgeText.Text = "安装向导";
                ActionBtn.Content = "立即安装";
            }

            RefreshRuntimeStatus();
        }
    }

    private void RefreshRuntimeStatus()
    {
        _runtimeReady = RuntimeDownloader.HasNet8DesktopRuntimeX64();
        if (_runtimeReady)
        {
            RuntimePill.Background = new SolidColorBrush(Color.FromArgb(0x22, 0x1E, 0x75, 0x63));
            RuntimePill.BorderBrush = new SolidColorBrush(Color.FromArgb(0x45, 0x1E, 0x75, 0x63));
            RuntimePillText.Foreground = new SolidColorBrush(Color.FromRgb(0x1B, 0x6B, 0x5A));
            RuntimePillText.Text = "✓ 已就绪";
            RuntimeDescText.Text = "系统已安装 .NET 8 桌面运行时，可直接秒速安装。";
            bool isUpgrade = File.Exists(Path.Combine(_targetDir, "AuraDock.exe"));
            StatusText.Text = isUpgrade
                ? "准备就绪，点击右侧「立即更新」开始升级。"
                : "准备就绪，点击右侧「立即安装」开始安装。";
            DetailText.Text = "安装体积仅约 4 MB，普通权限安装并保留桌面快捷方式与全部配置。";
        }
        else
        {
            RuntimePill.Background = new SolidColorBrush(Color.FromArgb(0x26, 0xD9, 0x77, 0x45));
            RuntimePill.BorderBrush = new SolidColorBrush(Color.FromArgb(0x52, 0xD9, 0x77, 0x45));
            RuntimePillText.Foreground = new SolidColorBrush(Color.FromRgb(0xB4, 0x53, 0x24));
            RuntimePillText.Text = "将自动补齐";
            RuntimeDescText.Text = "当前电脑未装 .NET 8，点安装后将通过中国大陆直连多线路自动下载并静默安装（约 55 MB，无需梯子）。";
            StatusText.Text = "安装时会自动为您下载配置微软官方 .NET 8 运行时。";
            DetailText.Text = "内置多线路并发加速、低速自动切换与断点续传；运行时安装阶段会弹出一次管理员权限确认。";
        }
    }

    private void SetProgress(double ratio)
    {
        ratio = Math.Max(0, Math.Min(1, ratio));
        Dispatcher.Invoke(() =>
        {
            double maxW = ProgressFill.Parent is FrameworkElement parent && parent.ActualWidth > 1
                ? parent.ActualWidth
                : 448;
            ProgressFill.Width = maxW * ratio;
        });
    }

    private void SetUiBusy(bool busy)
    {
        _busy = busy;
        InstallPathBox.IsEnabled = !busy;
        BrowseBtn.IsEnabled = !busy;
        DesktopShortcutCheck.IsEnabled = !busy;
        StartMenuCheck.IsEnabled = !busy;
        AutoStartCheck.IsEnabled = !busy;
        LaunchAfterCheck.IsEnabled = !busy;
        RemoveUserDataCheck.IsEnabled = !busy;
        SwitchUninstallBtn.IsEnabled = !busy;
        ActionBtn.IsEnabled = !busy;
        TopCloseBtn.IsEnabled = !busy;
        CancelBtn.Content = busy ? "中止" : (_completed ? "关闭" : "取消");
    }

    #region 按钮事件

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            try { DragMove(); } catch { }
        }
    }

    private void BrowseBtn_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "选择 AuraDock 安装目录",
            SelectedPath = Directory.Exists(InstallPathBox.Text)
                ? InstallPathBox.Text
                : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
        {
            string chosen = dlg.SelectedPath;
            if (!chosen.TrimEnd('\\').EndsWith(AppName, StringComparison.OrdinalIgnoreCase))
                chosen = Path.Combine(chosen, AppName);
            InstallPathBox.Text = chosen;
        }
    }

    private void SwitchUninstallBtn_Click(object sender, RoutedEventArgs e)
    {
        string installedDir = App.ResolveInstalledDir();
        string? selfPath = Process.GetCurrentProcess().MainModule?.FileName;

        // 如果当前是从安装目录内部打开的，转由 %TEMP% 副本执行卸载，彻底规避目录占用
        if (!string.IsNullOrEmpty(selfPath) &&
            Path.GetFullPath(selfPath!).StartsWith(
                Path.GetFullPath(installedDir).TrimEnd('\\') + "\\",
                StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                string tempExe = Path.Combine(Path.GetTempPath(), $"AuraDock_Uninstall_{Process.GetCurrentProcess().Id}.exe");
                File.Copy(selfPath!, tempExe, true);
                Process.Start(new ProcessStartInfo(tempExe, $"/uninstall-worker \"{installedDir}\"")
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetTempPath()
                });
                Close();
                return;
            }
            catch { }
        }

        _uninstallMode = true;
        _targetDir = installedDir;
        InitView();
    }

    private async void ActionBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_completed)
        {
            Close();
            return;
        }

        if (_uninstallMode)
            await RunUninstallAsync();
        else
            await RunInstallAsync();
    }

    private void CancelBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            _cts?.Cancel();
            StatusText.Text = "正在中止…";
            return;
        }
        Close();
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        Close();
    }

    #endregion

    #region 安装 / 更新流程

    private async Task RunInstallAsync()
    {
        string installDir = InstallPathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(installDir))
        {
            MessageBox.Show("请先选择有效的安装路径。", "AuraDock 安装程序", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _targetDir = installDir;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        SetUiBusy(true);
        SpeedText.Text = "";
        SetProgress(0.02);

        try
        {
            // 1. 确保 .NET 8 Desktop Runtime (x64) 就绪
            if (!RuntimeDownloader.HasNet8DesktopRuntimeX64())
            {
                string runtimeExe = await RuntimeDownloader.DownloadInstallerAsync(info =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        StatusText.Text = info.Message;
                        if (info.TotalBytes > 0)
                        {
                            double pct = (double)info.BytesReceived / info.TotalBytes;
                            SetProgress(0.04 + pct * 0.62);
                            double recvMb = info.BytesReceived / 1048576.0;
                            double totalMb = info.TotalBytes / 1048576.0;
                            double mbps = info.SpeedBytesPerSec / 1048576.0;
                            SpeedText.Text = mbps >= 0.01 ? $"{mbps:0.00} MB/s" : (info.SpeedBytesPerSec >= 1024 ? $"{info.SpeedBytesPerSec / 1024.0:0} KB/s" : "");
                            DetailText.Text = $"已下载 {recvMb:0.1} / {totalMb:0.1} MB（{pct * 100:0}%） · {info.RouteName}";
                        }
                        else
                        {
                            DetailText.Text = info.RouteName;
                        }
                    });
                }, ct);

                ct.ThrowIfCancellationRequested();
                StatusText.Text = "正在静默安装微软官方 .NET 8 桌面运行时（请在弹窗点「是」）…";
                SpeedText.Text = "";
                DetailText.Text = "预计需要 15~35 秒，安装完成后会自动继续安装 AuraDock。";
                SetProgress(0.70);

                await RuntimeDownloader.RunSilentRuntimeInstallAsync(runtimeExe, ct);
                if (!RuntimeDownloader.HasNet8DesktopRuntimeX64())
                    throw new InvalidOperationException("运行时安装已结束，但系统仍未检测到 .NET 8 (x64) 桌面运行时，请重启电脑后重试。");

                RefreshRuntimeStatus();
            }

            ct.ThrowIfCancellationRequested();
            SetProgress(0.76);
            StatusText.Text = "正在安全关闭旧版本进程…";
            DetailText.Text = "保留你的个人配置与图标缓存。";
            await StopRunningAuraDockAsync();

            ct.ThrowIfCancellationRequested();
            SetProgress(0.84);
            StatusText.Text = "正在释放 AuraDock v" + AppVersion + " 程序文件…";
            Directory.CreateDirectory(installDir);

            int extracted = await Task.Run(() => ExtractPayloadZip(installDir), ct);

            // 复制安装器自身到安装目录，供「设置 → 应用」与开始菜单卸载调用
            SetProgress(0.92);
            try
            {
                string? self = Process.GetCurrentProcess().MainModule?.FileName;
                string destSetup = Path.Combine(installDir, "AuraDockSetup.exe");
                if (!string.IsNullOrEmpty(self) &&
                    !string.Equals(Path.GetFullPath(self!), Path.GetFullPath(destSetup), StringComparison.OrdinalIgnoreCase))
                {
                    File.Copy(self!, destSetup, true);
                }
            }
            catch { }

            SetProgress(0.96);
            StatusText.Text = "正在创建快捷方式、刷新图标缓存与卸载入口…";
            CreateShortcuts(installDir, StartMenuCheck.IsChecked == true, DesktopShortcutCheck.IsChecked == true);
            RegisterUninstall(installDir);
            ApplyAutoStart(installDir, AutoStartCheck.IsChecked == true);
            RefreshShellIconCache(installDir);

            SetProgress(1.0);
            _completed = true;
            StatusText.Text = $"安装完成！（已写入 {extracted} 个程序文件）";
            SpeedText.Text = "v" + AppVersion;
            DetailText.Text = $"安装目录：{installDir}\n桌面 / 任务栏 / 系统托盘图标已同步刷新。";
            ActionBtn.Content = "完成";

            if (LaunchAfterCheck.IsChecked == true)
            {
                string exe = Path.Combine(installDir, "AuraDock.exe");
                if (File.Exists(exe))
                {
                    Process.Start(new ProcessStartInfo(exe, "--show-panel --upgraded")
                    {
                        UseShellExecute = true,
                        WorkingDirectory = installDir
                    });
                }
            }
        }
        catch (OperationCanceledException ex)
        {
            StatusText.Text = "已取消安装";
            SpeedText.Text = "";
            DetailText.Text = string.IsNullOrWhiteSpace(ex.Message) ? "操作已被用户中止。" : ex.Message;
            SetProgress(0);
        }
        catch (Exception ex)
        {
            StatusText.Text = "安装未完成";
            SpeedText.Text = "";
            DetailText.Text = ex.Message;
            MessageBox.Show(ex.Message, "AuraDock 安装失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            SetUiBusy(false);
            if (_completed) ActionBtn.IsEnabled = true;
        }
    }

    private static int ExtractPayloadZip(string installDir)
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream("AuraDockPayload.zip")
            ?? throw new InvalidOperationException("安装包内嵌程序资源缺失");
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);

        int count = 0;
        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;

            // 严禁覆盖用户个人配置或缓存
            if (entry.FullName.Equals("config.json", StringComparison.OrdinalIgnoreCase))
                continue;

            string dest = Path.Combine(installDir, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
            string? dir = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            entry.ExtractToFile(dest, overwrite: true);
            count++;
        }
        return count;
    }

    #endregion

    #region 卸载流程

    private async Task RunUninstallAsync()
    {
        SetUiBusy(true);
        SetProgress(0.15);
        bool deleteAll = RemoveUserDataCheck.IsChecked == true;

        try
        {
            StatusText.Text = "正在安全关闭 AuraDock 与任务栏透明引擎…";
            await StopRunningAuraDockAsync();

            SetProgress(0.45);
            StatusText.Text = "正在移除快捷方式与开机启动项…";
            RemoveAutoStart();
            RemoveShortcuts();

            SetProgress(0.70);
            StatusText.Text = "正在清理安装目录…";
            if (Directory.Exists(_targetDir))
            {
                if (deleteAll)
                {
                    await DeleteDirectoryWithRetryAsync(_targetDir);
                }
                else
                {
                    DeleteProgramFilesOnly(_targetDir);
                }
            }

            // 如果之前 %LocalAppData%\AuraDock\ttb 与安装目录不同，也一并清理
            string defaultTtb = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                AppName, "ttb");
            if (deleteAll && Directory.Exists(defaultTtb))
            {
                await DeleteDirectoryWithRetryAsync(defaultTtb);
            }

            // v4.4：彻底清理时一并移除动态壁纸缓存（已下载视频 / 缩略图 / library.json），释放磁盘空间
            if (deleteAll)
            {
                StatusText.Text = "正在清理动态壁纸缓存…";
                foreach (var wpDir in new[]
                {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppName, "wallpapers"),
                    Path.Combine(_targetDir, "wallpapers")
                }.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (Directory.Exists(wpDir))
                        await DeleteDirectoryWithRetryAsync(wpDir);
                }

                // 若 %LocalAppData%\AuraDock 已被清空，则连同空目录一起移除
                try
                {
                    string localRoot = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppName);
                    if (Directory.Exists(localRoot) && !Directory.EnumerateFileSystemEntries(localRoot).Any())
                        Directory.Delete(localRoot, false);
                }
                catch { }
            }

            SetProgress(0.90);
            try { Registry.CurrentUser.DeleteSubKeyTree(UninstallRegKey, false); } catch { }

            SetProgress(1.0);
            _completed = true;
            StatusText.Text = "卸载完成！";
            DetailText.Text = deleteAll
                ? "AuraDock 程序文件、快捷方式、注册表、个人配置与动态壁纸缓存已彻底移除。"
                : "AuraDock 程序文件与快捷方式已移除，个人配置 config.json 已保留。";
            ActionBtn.Style = (Style)FindResource("PrimaryBtn");
            ActionBtn.Content = "完成";
        }
        catch (Exception ex)
        {
            StatusText.Text = "卸载过程中出现错误";
            DetailText.Text = ex.Message;
            MessageBox.Show(ex.Message, "卸载失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetUiBusy(false);
            if (_completed) ActionBtn.IsEnabled = true;
        }
    }

    private static async Task DeleteDirectoryWithRetryAsync(string dir)
    {
        for (int attempt = 0; attempt < 6; attempt++)
        {
            try
            {
                if (!Directory.Exists(dir)) return;
                Directory.Delete(dir, true);
                return;
            }
            catch when (attempt < 5)
            {
                await Task.Delay(350);
            }
        }
        // 最后一次若仍有残留，尽力删掉所有未锁定的文件
        foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
        {
            try { File.Delete(f); } catch { }
        }
    }

    private static void DeleteProgramFilesOnly(string dir)
    {
        string[] keep = { "config.json", "error.log" };
        foreach (var f in Directory.GetFiles(dir))
        {
            string name = Path.GetFileName(f);
            if (keep.Any(k => k.Equals(name, StringComparison.OrdinalIgnoreCase))) continue;
            try { File.Delete(f); } catch { }
        }
        string ttbDir = Path.Combine(dir, "ttb");
        if (Directory.Exists(ttbDir))
        {
            try { Directory.Delete(ttbDir, true); } catch { }
        }
    }

    #endregion

    #region 进程关闭 / 快捷方式 / 注册表

    private static async Task StopRunningAuraDockAsync()
    {
        // 1) 优先通过具名事件通知 AuraDock v4.3+ 优雅退出（自动还原桌面图标与任务栏并清托盘）
        try
        {
            if (EventWaitHandle.TryOpenExisting(ExitEventName, out var ev))
            {
                ev.Set();
                ev.Dispose();
            }
        }
        catch { }

        // 等待进程优雅退出（最长 2.2 秒）
        for (int i = 0; i < 11; i++)
        {
            if (Process.GetProcessesByName(AppName).Length == 0) break;
            await Task.Delay(200);
        }

        // 2) 若仍是旧版 AuraDock（无优雅退出事件）或卡住，先优雅关 TTB 再结束进程
        try
        {
            var worker = FindWindowEx(IntPtr.Zero, IntPtr.Zero, "TTB_WorkerWindow", null);
            if (worker != IntPtr.Zero) PostMessage(worker, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }
        catch { }

        foreach (var procName in new[] { AppName, "TranslucentTB" })
        {
            foreach (var p in Process.GetProcessesByName(procName))
            {
                try
                {
                    // 只关我们自己目录下的 TranslucentTB，避免误杀用户独立安装的外部 TranslucentTB
                    if (procName == "TranslucentTB")
                    {
                        string? mod = null;
                        try { mod = p.MainModule?.FileName; } catch { }
                        if (!string.IsNullOrEmpty(mod) &&
                            mod!.IndexOf("AuraDock", StringComparison.OrdinalIgnoreCase) < 0)
                            continue;
                    }

                    if (!p.HasExited)
                    {
                        p.Kill();
                        p.WaitForExit(1500);
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
        }

        // 3) 安全兜底：确保桌面图标可见，防止强制结束旧版进程时图标停留在隐藏态
        EnsureDesktopIconsVisible();
        await Task.Delay(350);
    }

    private static void EnsureDesktopIconsVisible()
    {
        try
        {
            var progman = FindWindow("Progman", null);
            var defView = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (defView == IntPtr.Zero)
            {
                IntPtr found = IntPtr.Zero;
                EnumWindows((h, _) =>
                {
                    var dv = FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null);
                    if (dv == IntPtr.Zero) return true;
                    found = dv;
                    return false;
                }, IntPtr.Zero);
                defView = found;
            }
            if (defView != IntPtr.Zero)
            {
                var lv = FindWindowEx(defView, IntPtr.Zero, "SysListView32", null);
                if (lv != IntPtr.Zero) ShowWindow(lv, SW_SHOW);
            }
        }
        catch { }
    }

    private static void CreateShortcuts(string installDir, bool startMenu, bool desktop)
    {
        string exe = Path.Combine(installDir, "AuraDock.exe");
        string setup = Path.Combine(installDir, "AuraDockSetup.exe");

        if (startMenu)
        {
            string startMenuDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppName);
            Directory.CreateDirectory(startMenuDir);

            CreateShortcut(Path.Combine(startMenuDir, "AuraDock.lnk"), exe, installDir, "AuraDock 极简桌面美化");
            CreateShortcut(Path.Combine(startMenuDir, "卸载 AuraDock.lnk"), setup, installDir, "卸载 AuraDock", "/uninstall");
        }

        if (desktop)
        {
            string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            CreateShortcut(Path.Combine(desk, "AuraDock.lnk"), exe, installDir, "AuraDock 极简桌面美化");
        }
    }

    private static void RemoveShortcuts()
    {
        try
        {
            string startMenuDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppName);
            if (Directory.Exists(startMenuDir)) Directory.Delete(startMenuDir, true);
        }
        catch { }

        try
        {
            string deskLnk = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "AuraDock.lnk");
            if (File.Exists(deskLnk)) File.Delete(deskLnk);
        }
        catch { }
    }

    private static void CreateShortcut(string linkPath, string target, string workDir, string description, string args = "")
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return;
            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic shortcut = shell.CreateShortcut(linkPath);
            shortcut.TargetPath = target;
            shortcut.Arguments = args;
            shortcut.Description = description;
            shortcut.WorkingDirectory = workDir;
            shortcut.IconLocation = Path.Combine(workDir, "AuraDock.exe") + ",0";
            shortcut.Save();
        }
        catch { }
    }

    private static void RegisterUninstall(string installDir)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(UninstallRegKey);
            if (key == null) return;
            key.SetValue("DisplayName", AppName);
            key.SetValue("DisplayVersion", AppVersion);
            key.SetValue("Publisher", AppName);
            key.SetValue("InstallLocation", installDir);
            key.SetValue("DisplayIcon", Path.Combine(installDir, "AuraDock.exe"));
            key.SetValue("UninstallString", $"\"{Path.Combine(installDir, "AuraDockSetup.exe")}\" /uninstall");
            key.SetValue("EstimatedSize", 5800, RegistryValueKind.DWord);
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
        catch { }
    }

    private static bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegKey, false);
            return key?.GetValue(AppName) != null;
        }
        catch { return false; }
    }

    private static void ApplyAutoStart(string installDir, bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegKey, true);
            if (key == null) return;
            if (enable)
                key.SetValue(AppName, $"\"{Path.Combine(installDir, "AuraDock.exe")}\"");
            else if (key.GetValue(AppName) != null)
                key.DeleteValue(AppName, false);
        }
        catch { }
    }

    private static void RemoveAutoStart()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegKey, true);
            if (key?.GetValue(AppName) != null) key.DeleteValue(AppName, false);
        }
        catch { }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        // 如果是以 %TEMP% 卸载副本身份运行，退出后延迟自删临时文件，不留垃圾
        if (_isTempWorker)
        {
            try
            {
                string? self = Process.GetCurrentProcess().MainModule?.FileName;
                if (!string.IsNullOrEmpty(self) &&
                    self!.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
                {
                    Process.Start(new ProcessStartInfo("cmd.exe", $"/c ping 127.0.0.1 -n 3 >nul & del /f /q \"{self}\"")
                    {
                        CreateNoWindow = true,
                        UseShellExecute = false
                    });
                }
            }
            catch { }
        }
    }

    #endregion
}
