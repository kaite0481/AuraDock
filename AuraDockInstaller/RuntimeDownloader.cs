using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace AuraDockSetup;

public sealed class DownloadProgressInfo
{
    public string RouteName { get; set; } = "";
    public long BytesReceived { get; set; }
    public long TotalBytes { get; set; }
    public double SpeedBytesPerSec { get; set; }
    public string Message { get; set; } = "";
}

/// <summary>
/// .NET 8 Desktop Runtime (x64) 检测 + 中国大陆直连多线路容灾下载器（无需代理/梯子）。
/// 线路顺序：
///   1. builds.dotnet.microsoft.com（微软全球边缘 CDN，大陆直连首选）
///   2. dotnetcli.azureedge.net（Azure Edge CDN）
///   3. aka.ms（微软官方自动重定向）
///   4. dotnetcli.blob.core.windows.net（Azure Blob 源站兜底）
/// 每条线路均先直连绕过可能失效的本地代理，失败再尝试系统代理，支持断点续传与卡死超时自动切换。
/// </summary>
public static class RuntimeDownloader
{
    private const string FallbackVersion = "8.0.34";
    private const long MinValidExeBytes = 35 * 1024 * 1024; // .NET 8 Desktop Runtime x64 约 55 MB

    public static bool HasNet8DesktopRuntimeX64()
    {
        try
        {
            // 1) 检查 64 位 Program Files\dotnet
            string pf64 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (HasVersion8Dir(Path.Combine(pf64, "dotnet", "shared", "Microsoft.WindowsDesktop.App")))
                return true;

            // 2) 检查 DOTNET_ROOT 环境变量
            string? dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
            if (!string.IsNullOrWhiteSpace(dotnetRoot) &&
                HasVersion8Dir(Path.Combine(dotnetRoot!, "shared", "Microsoft.WindowsDesktop.App")))
                return true;

            // 3) 检查 64 位注册表
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey(@"SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App");
            if (key != null && key.GetValueNames().Any(v => v.StartsWith("8.", StringComparison.Ordinal)))
                return true;
        }
        catch { }

        return false;
    }

    private static bool HasVersion8Dir(string dir)
    {
        if (!Directory.Exists(dir)) return false;
        return Directory.GetDirectories(dir).Any(d =>
            Path.GetFileName(d).StartsWith("8.", StringComparison.Ordinal));
    }

    public static async Task<string> DownloadInstallerAsync(
        Action<DownloadProgressInfo> onProgress,
        CancellationToken ct)
    {
        onProgress(new DownloadProgressInfo { Message = "正在获取最新 .NET 8 桌面运行时版本信息…" });
        string ver = await ResolveLatestVersionAsync(ct);

        var routes = new List<(string Name, string Url)>
        {
            ("线路 1/4 · 微软边缘 CDN（直连）",
                $"https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/{ver}/windowsdesktop-runtime-{ver}-win-x64.exe"),
            ("线路 2/4 · Azure Edge CDN（直连）",
                $"https://dotnetcli.azureedge.net/dotnet/WindowsDesktop/{ver}/windowsdesktop-runtime-{ver}-win-x64.exe"),
            ("线路 3/4 · 微软官方通道",
                "https://aka.ms/dotnet/8.0/windowsdesktop-runtime-win-x64.exe"),
            ("线路 4/4 · Azure 源站兜底",
                $"https://dotnetcli.blob.core.windows.net/dotnet/WindowsDesktop/{ver}/windowsdesktop-runtime-{ver}-win-x64.exe")
        };

        string finalExe = Path.Combine(Path.GetTempPath(), $"AuraDock_dotnet8_desktop_{ver}_x64.exe");
        string partFile = finalExe + ".part";

        // 如果之前已经完整下载过并校验通过，直接复用
        if (IsValidPeExecutable(finalExe))
            return finalExe;

        var errors = new List<string>();

        foreach (var (name, url) in routes)
        {
            ct.ThrowIfCancellationRequested();

            // 先尝试完全直连（绕过可能残留/失效的本地代理），若直连失败再尝试系统默认网络（含代理）
            foreach (bool bypassProxy in new[] { true, false })
            {
                ct.ThrowIfCancellationRequested();
                string modeLabel = bypassProxy ? name : name.Replace("（直连）", "") + "（系统网络）";

                try
                {
                    onProgress(new DownloadProgressInfo
                    {
                        RouteName = modeLabel,
                        Message = $"正在连接 {modeLabel}…"
                    });

                    await DownloadFileWithResumeAsync(url, partFile, bypassProxy, modeLabel, onProgress, ct);

                    if (!IsValidPeExecutable(partFile))
                        throw new InvalidDataException("下载文件不完整或校验未通过");

                    if (File.Exists(finalExe)) File.Delete(finalExe);
                    File.Move(partFile, finalExe);
                    return finalExe;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    errors.Add($"{modeLabel}: {ex.Message}");
                    // 若是无效文件头（例如返回了 HTML 拦截页），清掉坏分片避免污染下一条线路
                    if (File.Exists(partFile) && new FileInfo(partFile).Length < 1024 * 1024)
                    {
                        try { File.Delete(partFile); } catch { }
                    }
                }
            }
        }

        throw new InvalidOperationException(
            "所有微软官方下载线路均未能完成下载，请检查网络连接后重试。\n\n" +
            string.Join("\n", errors.Take(4)));
    }

    private static async Task<string> ResolveLatestVersionAsync(CancellationToken ct)
    {
        var versionUrls = new[]
        {
            "https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/8.0/latest.version",
            "https://dotnetcli.azureedge.net/dotnet/WindowsDesktop/8.0/latest.version"
        };

        foreach (var u in versionUrls)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(4500);

                var req = (HttpWebRequest)WebRequest.Create(u);
                req.Proxy = null;
                req.Timeout = 4500;
                req.ReadWriteTimeout = 4500;
                req.UserAgent = "AuraDockSetup/4.3";

                using var reg = cts.Token.Register(() => { try { req.Abort(); } catch { } });
                using var resp = (HttpWebResponse)await req.GetResponseAsync();
                using var sr = new StreamReader(resp.GetResponseStream()!);
                string text = (await sr.ReadToEndAsync()).Trim();
                if (Regex.IsMatch(text, @"^8\.\d+\.\d+$"))
                    return text;
            }
            catch { }
        }

        return FallbackVersion;
    }

    private static async Task DownloadFileWithResumeAsync(
        string url,
        string partFile,
        bool bypassProxy,
        string routeName,
        Action<DownloadProgressInfo> onProgress,
        CancellationToken ct)
    {
        long existing = File.Exists(partFile) ? new FileInfo(partFile).Length : 0;

        var req = (HttpWebRequest)WebRequest.Create(url);
        req.Method = "GET";
        req.AllowAutoRedirect = true;
        req.Timeout = 12000;
        req.ReadWriteTimeout = 12000;
        req.UserAgent = "AuraDockSetup/4.3";
        if (bypassProxy)
            req.Proxy = null;

        if (existing > 0)
            req.AddRange(existing);

        using var cancelReg = ct.Register(() => { try { req.Abort(); } catch { } });

        HttpWebResponse resp;
        try
        {
            resp = (HttpWebResponse)await req.GetResponseAsync();
        }
        catch (WebException wex) when (wex.Response is HttpWebResponse errResp &&
                                       (int)errResp.StatusCode == 416) // Range Not Satisfiable
        {
            errResp.Close();
            if (File.Exists(partFile)) File.Delete(partFile);
            existing = 0;

            var retryReq = (HttpWebRequest)WebRequest.Create(url);
            retryReq.Method = "GET";
            retryReq.AllowAutoRedirect = true;
            retryReq.Timeout = 12000;
            retryReq.ReadWriteTimeout = 12000;
            retryReq.UserAgent = "AuraDockSetup/4.3";
            if (bypassProxy) retryReq.Proxy = null;
            resp = (HttpWebResponse)await retryReq.GetResponseAsync();
        }

        using (resp)
        {
            bool append = resp.StatusCode == HttpStatusCode.PartialContent && existing > 0;
            if (!append) existing = 0;

            long contentLen = resp.ContentLength;
            long totalBytes = contentLen > 0 ? existing + contentLen : 0;

            using var netStream = resp.GetResponseStream()
                ?? throw new IOException("无法读取下载流");
            using var fs = new FileStream(
                partFile,
                append ? FileMode.Append : FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                65536,
                useAsync: true);

            byte[] buf = new byte[65536];
            long received = existing;
            long windowBytes = 0;
            var sw = Stopwatch.StartNew();
            var lastUi = TimeSpan.Zero;
            double speed = 0;

            while (true)
            {
                ct.ThrowIfCancellationRequested();

                // 12 秒无数据到达自动中断，触发下一条线路无缝切换
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readCts.CancelAfter(12000);
                using var readReg = readCts.Token.Register(() => { try { req.Abort(); } catch { } });

                int read = await netStream.ReadAsync(buf, 0, buf.Length, readCts.Token);
                if (read <= 0) break;

                await fs.WriteAsync(buf, 0, read, ct);
                received += read;
                windowBytes += read;

                var elapsed = sw.Elapsed;
                if ((elapsed - lastUi).TotalMilliseconds >= 180)
                {
                    double dt = Math.Max(0.1, (elapsed - lastUi).TotalSeconds);
                    double inst = windowBytes / dt;
                    speed = speed <= 0 ? inst : speed * 0.65 + inst * 0.35;
                    windowBytes = 0;
                    lastUi = elapsed;

                    onProgress(new DownloadProgressInfo
                    {
                        RouteName = routeName,
                        BytesReceived = received,
                        TotalBytes = totalBytes,
                        SpeedBytesPerSec = speed,
                        Message = $"正在下载 .NET 8 桌面运行时（{routeName}）"
                    });
                }
            }

            if (totalBytes > 0 && received < totalBytes)
                throw new IOException($"连接提前中断（已下载 {received / 1048576.0:0.1} / {totalBytes / 1048576.0:0.1} MB）");

            onProgress(new DownloadProgressInfo
            {
                RouteName = routeName,
                BytesReceived = received,
                TotalBytes = totalBytes > 0 ? totalBytes : received,
                SpeedBytesPerSec = speed,
                Message = "下载完成，正在校验安装程序…"
            });
        }
    }

    private static bool IsValidPeExecutable(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            var fi = new FileInfo(path);
            if (fi.Length < MinValidExeBytes) return false;
            using var fs = File.OpenRead(path);
            int b0 = fs.ReadByte();
            int b1 = fs.ReadByte();
            return b0 == 'M' && b1 == 'Z';
        }
        catch { return false; }
    }

    public static async Task RunSilentRuntimeInstallAsync(string installerExe, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(installerExe, "/install /quiet /norestart")
        {
            UseShellExecute = true,
            Verb = "runas"
        };

        Process p;
        try
        {
            p = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 .NET 8 运行时安装程序");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("已取消管理员权限授权，未安装 .NET 8 桌面运行时。");
        }

        using (p)
        {
            await Task.Run(() =>
            {
                while (!p.WaitForExit(300))
                {
                    if (ct.IsCancellationRequested)
                    {
                        try { p.Kill(); } catch { }
                        ct.ThrowIfCancellationRequested();
                    }
                }
            }, ct);

            // 0 = 成功, 3010 = 成功但可选重启, 1638 = 已装更新版本
            if (p.ExitCode != 0 && p.ExitCode != 3010 && p.ExitCode != 1638)
                throw new InvalidOperationException($".NET 8 运行时安装失败（退出码 {p.ExitCode}）");
        }

        try { File.Delete(installerExe); } catch { }
    }
}
