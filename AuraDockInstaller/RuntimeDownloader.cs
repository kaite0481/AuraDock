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
/// .NET 8 Desktop Runtime (x64) 检测 + 中国大陆多线路并行加速 & 低速自动切换下载器。
/// 支持 HTTP Range 6 线程分片并行加速、Connect 超时中断、低速连续低于阈值自动切线与断点续传。
/// </summary>
public static class RuntimeDownloader
{
    private const string FallbackVersion = "8.0.34";
    private const string FallbackMsDownloadUrl =
        "https://download.microsoft.com/download/f5126c7f-c450-4883-a6ac-db5a8625bd16/3a6bc153-80ae-4859-80d1-3f251d2485e0/windowsdesktop-runtime-8.0.34-win-x64.exe";
    private const long MinValidExeBytes = 35L * 1024 * 1024; // .NET 8 Desktop Runtime x64 约 55 MB
    private const long MinParallelBytes = 8L * 1024 * 1024;
    private const int ParallelSegments = 6;
    private const double LowSpeedThresholdBytesPerSec = 250.0 * 1024.0;
    private const int LowSpeedWarmupMs = 5000;
    private const int LowSpeedBailoutDurationMs = 6000;
    private const int StallTimeoutMs = 12000;
    private const int ConnectTimeoutMs = 7000;
    private const string UserAgent = "AuraDockSetup/4.4";

    static RuntimeDownloader()
    {
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        if (ServicePointManager.DefaultConnectionLimit < 16)
            ServicePointManager.DefaultConnectionLimit = 16;
        ServicePointManager.Expect100Continue = false;
    }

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

    private static bool HasSystemProxy(string url)
    {
        try
        {
            var sysProxy = WebRequest.DefaultWebProxy;
            if (sysProxy == null) return false;
            return !sysProxy.IsBypassed(new Uri(url));
        }
        catch
        {
            return false;
        }
    }

    public static async Task<string> DownloadInstallerAsync(
        Action<DownloadProgressInfo> onProgress,
        CancellationToken ct)
    {
        onProgress(new DownloadProgressInfo { Message = "正在获取最新 .NET 8 桌面运行时版本信息…" });
        string ver = await ResolveLatestVersionAsync(ct);

        string buildsUrl = $"https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/{ver}/windowsdesktop-runtime-{ver}-win-x64.exe";
        string blobUrl = $"https://dotnetcli.blob.core.windows.net/dotnet/WindowsDesktop/{ver}/windowsdesktop-runtime-{ver}-win-x64.exe";
        const string akaMsUrl = "https://aka.ms/dotnet/8.0/windowsdesktop-runtime-win-x64.exe";

        bool hasProxy = HasSystemProxy(buildsUrl);
        bool isFallbackVer = string.Equals(ver, FallbackVersion, StringComparison.Ordinal);

        var attempts = new List<(string Name, string Url, bool BypassProxy, bool AllowLowSpeedBailout, bool ResetPartOnSingleStream)>();

        if (isFallbackVer)
            attempts.Add(("线路 1 · 微软下载中心（直连）", FallbackMsDownloadUrl, true, true, false));

        attempts.Add(("线路 2 · 微软边缘 CDN（直连）", buildsUrl, true, true, false));

        if (hasProxy)
            attempts.Add(("线路 3 · 微软边缘 CDN（系统网络）", buildsUrl, false, true, false));

        attempts.Add(("线路 4 · Azure 源站（直连）", blobUrl, true, true, false));

        if (hasProxy)
            attempts.Add(("线路 5 · 微软官方通道（系统网络）", akaMsUrl, false, false, true));

        // 兜底慢速直连：关闭低速踢出，确保无代理且网速较慢环境下仍可稳定完成下载
        if (isFallbackVer)
            attempts.Add(("兜底线路 · 微软下载中心（直连）", FallbackMsDownloadUrl, true, false, false));

        attempts.Add(("兜底线路 · 微软边缘 CDN（直连）", buildsUrl, true, false, false));
        attempts.Add(("兜底线路 · 微软官方通道（直连）", akaMsUrl, true, false, true));
        attempts.Add(("兜底线路 · Azure 源站（直连）", blobUrl, true, false, false));

        string finalExe = Path.Combine(Path.GetTempPath(), $"AuraDock_dotnet8_desktop_{ver}_x64.exe");
        string partFile = finalExe + ".part";

        // 如果之前已经完整下载过并校验通过，直接复用
        if (IsValidPeExecutable(finalExe))
            return finalExe;

        var errors = new List<string>();

        foreach (var attempt in attempts)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                onProgress(new DownloadProgressInfo
                {
                    RouteName = attempt.Name,
                    Message = "正在连接微软官方下载线路…"
                });

                bool parallelDone = await TryDownloadParallelAsync(
                    attempt.Url,
                    partFile,
                    attempt.BypassProxy,
                    attempt.Name,
                    attempt.AllowLowSpeedBailout,
                    onProgress,
                    ct);

                if (!parallelDone)
                {
                    if (attempt.ResetPartOnSingleStream && File.Exists(partFile))
                    {
                        try { File.Delete(partFile); } catch { }
                    }

                    await DownloadSingleStreamAsync(
                        attempt.Url,
                        partFile,
                        attempt.BypassProxy,
                        attempt.Name,
                        attempt.AllowLowSpeedBailout,
                        onProgress,
                        ct);
                }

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
                errors.Add($"{attempt.Name}: {ex.Message}");
                // 若是无效文件头（例如返回了 HTML 拦截页），清掉坏分片避免污染下一条线路
                if (File.Exists(partFile) && new FileInfo(partFile).Length < 1024 * 1024)
                {
                    try { File.Delete(partFile); } catch { }
                }
            }
        }

        throw new InvalidOperationException(
            "所有微软官方下载线路均未能完成下载，请检查网络连接后重试。\n\n" +
            string.Join("\n", errors.Take(5)));
    }

    private static async Task<string> ResolveLatestVersionAsync(CancellationToken ct)
    {
        const string versionUrl = "https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/8.0/latest.version";
        var modes = HasSystemProxy(versionUrl) ? new[] { true, false } : new[] { true };

        foreach (bool bypassProxy in modes)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(3000);

                var req = (HttpWebRequest)WebRequest.Create(versionUrl);
                if (bypassProxy) req.Proxy = null;
                req.Timeout = 3000;
                req.ReadWriteTimeout = 3000;
                req.UserAgent = UserAgent;

                using var reg = cts.Token.Register(() => { try { req.Abort(); } catch { } });
                using var resp = (HttpWebResponse)await req.GetResponseAsync();
                using var sr = new StreamReader(resp.GetResponseStream()!);
                string text = (await sr.ReadToEndAsync()).Trim();
                if (Regex.IsMatch(text, @"^8\.\d+\.\d+$"))
                    return text;
            }
            catch
            {
                if (ct.IsCancellationRequested) throw;
            }
        }

        return FallbackVersion;
    }

    private static HttpWebRequest CreateRequest(string url, string method, bool bypassProxy)
    {
        var req = (HttpWebRequest)WebRequest.Create(url);
        req.Method = method;
        req.AllowAutoRedirect = true;
        req.Timeout = ConnectTimeoutMs;
        req.ReadWriteTimeout = StallTimeoutMs;
        req.UserAgent = UserAgent;
        if (bypassProxy)
            req.Proxy = null;
        return req;
    }

    private static async Task<HttpWebResponse> GetResponseWithTimeoutAsync(
        HttpWebRequest req,
        int timeoutMs,
        CancellationToken ct)
    {
        using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connCts.CancelAfter(timeoutMs);
        using var reg = connCts.Token.Register(() => { try { req.Abort(); } catch { } });
        try
        {
            return (HttpWebResponse)await req.GetResponseAsync();
        }
        catch when (!ct.IsCancellationRequested && connCts.IsCancellationRequested)
        {
            throw new TimeoutException("连接下载服务器超时");
        }
    }

    private static async Task<bool> TryDownloadParallelAsync(
        string url,
        string partFile,
        bool bypassProxy,
        string routeName,
        bool allowLowSpeedBailout,
        Action<DownloadProgressInfo> onProgress,
        CancellationToken ct)
    {
        long totalBytes = 0;
        string effectiveUrl;

        // 用轻量 GET Range(0-0) 探测分片支持与总大小，避开部分 CDN 屏蔽或遗漏 HEAD Accept-Ranges 的问题
        var probeReq = CreateRequest(url, "GET", bypassProxy);
        probeReq.AddRange(0, 0);
        using (var probeResp = await GetResponseWithTimeoutAsync(probeReq, ConnectTimeoutMs, ct))
        {
            if (probeResp.StatusCode != HttpStatusCode.PartialContent)
            {
                try { probeReq.Abort(); } catch { }
                return false;
            }

            string contentRange = probeResp.Headers["Content-Range"] ?? "";
            var m = Regex.Match(contentRange, @"/(\d+)$");
            if (!m.Success || !long.TryParse(m.Groups[1].Value, out totalBytes) || totalBytes < MinParallelBytes)
            {
                try { probeReq.Abort(); } catch { }
                return false;
            }

            effectiveUrl = probeResp.ResponseUri?.AbsoluteUri ?? url;
        }

        string parallelFile = partFile + ".pdl";
        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var attemptCt = attemptCts.Token;

        try
        {
            using (var preFs = new FileStream(parallelFile, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                preFs.SetLength(totalBytes);
            }

            long totalReceived = 0;
            var sw = Stopwatch.StartNew();
            long lastProgressMs = 0;
            int nonRangeResponse = 0;
            string? bailoutReason = null;

            var tasks = new Task[ParallelSegments];
            long chunk = totalBytes / ParallelSegments;
            for (int i = 0; i < ParallelSegments; i++)
            {
                long start = i * chunk;
                long end = (i == ParallelSegments - 1) ? totalBytes - 1 : (i + 1) * chunk - 1;
                tasks[i] = DownloadSegmentAsync(
                    effectiveUrl,
                    parallelFile,
                    start,
                    end,
                    bypassProxy,
                    bytes =>
                    {
                        Interlocked.Add(ref totalReceived, bytes);
                        Interlocked.Exchange(ref lastProgressMs, sw.ElapsedMilliseconds);
                    },
                    () =>
                    {
                        Interlocked.Exchange(ref nonRangeResponse, 1);
                        attemptCts.Cancel();
                    },
                    attemptCt);
            }

            var allTasks = Task.WhenAll(tasks);
            string parallelLabel = $"{routeName} · {ParallelSegments}线程";
            long lastWindowMs = 0;
            long lastWindowBytes = 0;
            double speed = 0;
            long? lowSpeedSinceMs = null;

            while (!allTasks.IsCompleted)
            {
                await Task.WhenAny(allTasks, Task.Delay(200));
                if (ct.IsCancellationRequested)
                {
                    attemptCts.Cancel();
                    break;
                }

                long received = Interlocked.Read(ref totalReceived);
                long nowMs = sw.ElapsedMilliseconds;
                long idleMs = nowMs - Interlocked.Read(ref lastProgressMs);

                if (nowMs - lastWindowMs >= 180)
                {
                    double dt = Math.Max(0.1, (nowMs - lastWindowMs) / 1000.0);
                    double inst = Math.Max(0, received - lastWindowBytes) / dt;
                    speed = speed <= 0 ? inst : speed * 0.65 + inst * 0.35;
                    lastWindowMs = nowMs;
                    lastWindowBytes = received;

                    onProgress(new DownloadProgressInfo
                    {
                        RouteName = parallelLabel,
                        BytesReceived = received,
                        TotalBytes = totalBytes,
                        SpeedBytesPerSec = speed,
                        Message = "正在下载 .NET 8 桌面运行时…"
                    });
                }

                if (idleMs >= StallTimeoutMs)
                {
                    bailoutReason = "下载停滞超时，切换下一条线路";
                    attemptCts.Cancel();
                    break;
                }

                if (allowLowSpeedBailout &&
                    nowMs >= LowSpeedWarmupMs &&
                    received < (long)(totalBytes * 0.85))
                {
                    if (speed < LowSpeedThresholdBytesPerSec)
                    {
                        lowSpeedSinceMs ??= nowMs;
                        if (nowMs - lowSpeedSinceMs.Value >= LowSpeedBailoutDurationMs)
                        {
                            bailoutReason = $"当前线路速度过慢（{speed / 1024.0:0} KB/s），切换下一条线路";
                            attemptCts.Cancel();
                            break;
                        }
                    }
                    else
                    {
                        lowSpeedSinceMs = null;
                    }
                }
            }

            try
            {
                await allTasks;
            }
            catch
            {
                if (ct.IsCancellationRequested)
                    throw new OperationCanceledException(ct);
                if (Volatile.Read(ref nonRangeResponse) != 0)
                    return false;
                if (bailoutReason != null)
                    throw new IOException(bailoutReason);
                throw;
            }

            ct.ThrowIfCancellationRequested();
            if (Volatile.Read(ref nonRangeResponse) != 0)
                return false;
            if (bailoutReason != null)
                throw new IOException(bailoutReason);

            long finalRecv = Interlocked.Read(ref totalReceived);
            if (finalRecv != totalBytes || new FileInfo(parallelFile).Length != totalBytes)
                throw new IOException($"并行分片校验长度不匹配（{finalRecv} / {totalBytes}）");

            if (File.Exists(partFile)) File.Delete(partFile);
            File.Move(parallelFile, partFile);

            onProgress(new DownloadProgressInfo
            {
                RouteName = parallelLabel,
                BytesReceived = totalBytes,
                TotalBytes = totalBytes,
                SpeedBytesPerSec = speed,
                Message = "下载完成，正在校验安装程序…"
            });

            return true;
        }
        finally
        {
            try
            {
                if (File.Exists(parallelFile))
                    File.Delete(parallelFile);
            }
            catch { }
        }
    }

    private static async Task DownloadSegmentAsync(
        string url,
        string filePath,
        long start,
        long end,
        bool bypassProxy,
        Action<long> onBytes,
        Action onNonRangeResponse,
        CancellationToken attemptCt)
    {
        long expected = end - start + 1;
        long segRead = 0;

        var req = CreateRequest(url, "GET", bypassProxy);
        req.AddRange(start, end);

        using var abortReg = attemptCt.Register(() => { try { req.Abort(); } catch { } });
        using var resp = await GetResponseWithTimeoutAsync(req, ConnectTimeoutMs, attemptCt);

        if (resp.StatusCode != HttpStatusCode.PartialContent)
        {
            onNonRangeResponse();
            return;
        }

        string mediaType = resp.ContentType ?? "";
        if (mediaType.IndexOf("text/html", StringComparison.OrdinalIgnoreCase) >= 0)
            throw new InvalidDataException("服务器返回了网页而非安装包");

        using var netStream = resp.GetResponseStream() ?? throw new IOException("无法读取下载流");
        using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Write,
            FileShare.ReadWrite,
            65536,
            useAsync: true);
        fs.Seek(start, SeekOrigin.Begin);

        byte[] buf = new byte[65536];
        while (segRead < expected)
        {
            attemptCt.ThrowIfCancellationRequested();

            int toAsk = (int)Math.Min(buf.Length, expected - segRead);
            int read = await netStream.ReadAsync(buf, 0, toAsk, attemptCt);
            if (read <= 0) break;

            await fs.WriteAsync(buf, 0, read, attemptCt);
            segRead += read;
            onBytes(read);
        }

        if (segRead < expected)
            throw new IOException($"分片连接提前中断（{segRead} / {expected}）");

        await fs.FlushAsync(attemptCt);
    }

    private static async Task DownloadSingleStreamAsync(
        string url,
        string partFile,
        bool bypassProxy,
        string routeName,
        bool allowLowSpeedBailout,
        Action<DownloadProgressInfo> onProgress,
        CancellationToken ct)
    {
        long existing = File.Exists(partFile) ? new FileInfo(partFile).Length : 0;

        var req = CreateRequest(url, "GET", bypassProxy);
        if (existing > 0)
            req.AddRange(existing);

        using var cancelReg = ct.Register(() => { try { req.Abort(); } catch { } });

        HttpWebResponse resp;
        try
        {
            resp = await GetResponseWithTimeoutAsync(req, ConnectTimeoutMs, ct);
        }
        catch (WebException wex) when (wex.Response is HttpWebResponse errResp &&
                                       (int)errResp.StatusCode == 416) // Range Not Satisfiable
        {
            errResp.Close();
            if (File.Exists(partFile)) File.Delete(partFile);
            existing = 0;

            req = CreateRequest(url, "GET", bypassProxy);
            resp = await GetResponseWithTimeoutAsync(req, ConnectTimeoutMs, ct);
        }

        using (resp)
        {
            string mediaType = resp.ContentType ?? "";
            if (mediaType.IndexOf("text/html", StringComparison.OrdinalIgnoreCase) >= 0)
                throw new InvalidDataException("服务器返回了网页而非安装包");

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
            double? lowSpeedSinceSec = null;

            while (true)
            {
                ct.ThrowIfCancellationRequested();

                // 12 秒无数据到达自动中断，触发下一条线路无缝切换
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readCts.CancelAfter(StallTimeoutMs);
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
                        Message = "正在下载 .NET 8 桌面运行时…"
                    });

                    if (allowLowSpeedBailout &&
                        elapsed.TotalMilliseconds >= LowSpeedWarmupMs &&
                        (totalBytes <= 0 || received < (long)(totalBytes * 0.85)))
                    {
                        if (speed < LowSpeedThresholdBytesPerSec)
                        {
                            lowSpeedSinceSec ??= elapsed.TotalSeconds;
                            if ((elapsed.TotalSeconds - lowSpeedSinceSec.Value) * 1000.0 >= LowSpeedBailoutDurationMs)
                                throw new IOException($"当前线路速度过慢（{speed / 1024.0:0} KB/s），切换下一条线路");
                        }
                        else
                        {
                            lowSpeedSinceSec = null;
                        }
                    }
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
