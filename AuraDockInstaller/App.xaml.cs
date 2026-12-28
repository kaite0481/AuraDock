using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Windows;
using Microsoft.Win32;

namespace AuraDockSetup;

public partial class App : Application
{
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\AuraDock";

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 启用 TLS 1.2 / 1.3，确保在 Win10/11 上直连微软 HTTPS 下载线路无握手失败
        try
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)3072;
            ServicePointManager.DefaultConnectionLimit = 8;
        }
        catch { }

        bool uninstallMode = false;
        bool isTempWorker = false;
        bool autoUpdate = false;
        string? previewPath = null;
        string? targetDir = null;

        for (int i = 0; i < e.Args.Length; i++)
        {
            var arg = e.Args[i];
            if (arg.Equals("/uninstall", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("--uninstall", StringComparison.OrdinalIgnoreCase))
            {
                uninstallMode = true;
            }
            else if (arg.Equals("--auto-update", StringComparison.OrdinalIgnoreCase))
            {
                autoUpdate = true;
            }
            else if (arg.Equals("--preview", StringComparison.OrdinalIgnoreCase) && i + 1 < e.Args.Length)
            {
                previewPath = e.Args[++i];
            }
            else if (arg.Equals("/uninstall-worker", StringComparison.OrdinalIgnoreCase))
            {
                uninstallMode = true;
                isTempWorker = true;
                if (i + 1 < e.Args.Length) targetDir = e.Args[++i];
            }
        }

        if (!string.IsNullOrWhiteSpace(previewPath))
        {
            RenderPreview(previewPath!);
            Shutdown();
            return;
        }

        // 如果卸载入口是从安装目录自身启动的，自动先复制一份到 %TEMP% 再运行，
        // 彻底避免卸载删除安装目录时因 AuraDockSetup.exe 自身被锁而报错！
        if (uninstallMode && !isTempWorker)
        {
            string? selfPath = Process.GetCurrentProcess().MainModule?.FileName;
            string installedDir = ResolveInstalledDir();
            if (!string.IsNullOrEmpty(selfPath) &&
                !string.IsNullOrEmpty(installedDir) &&
                IsPathInside(selfPath!, installedDir))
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
                    Shutdown();
                    return;
                }
                catch { }
            }
        }

        var win = new MainWindow(uninstallMode, isTempWorker, targetDir, autoUpdate);
        MainWindow = win;
        win.Show();
    }

    private static void RenderPreview(string outPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(outPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var win = new MainWindow(false, false, null, false)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -30000,
                Top = -30000,
                ShowInTaskbar = false
            };
            win.Show();
            win.UpdateLayout();
            if (win.Content is FrameworkElement root)
            {
                root.UpdateLayout();
                win.Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.Render, new Action(() => { }));
                int w = Math.Max(1, (int)Math.Ceiling(root.ActualWidth));
                int h = Math.Max(1, (int)Math.Ceiling(root.ActualHeight));
                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                rtb.Render(root);
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                using var fs = File.Create(outPath);
                enc.Save(fs);
            }
            win.Close();
        }
        catch { }
    }

    public static string ResolveInstalledDir()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKey, false);
            var loc = key?.GetValue("InstallLocation") as string;
            if (!string.IsNullOrWhiteSpace(loc)) return loc!;
        }
        catch { }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AuraDock");
    }

    private static bool IsPathInside(string filePath, string folderPath)
    {
        try
        {
            var fullFile = Path.GetFullPath(filePath).TrimEnd('\\');
            var fullDir = Path.GetFullPath(folderPath).TrimEnd('\\') + "\\";
            return fullFile.StartsWith(fullDir, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
}
