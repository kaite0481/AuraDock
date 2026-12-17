using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AuraDock.Models;

namespace AuraDock.Services;

/// <summary>
/// 壁纸按需下载服务：支持 8 线程 HTTP/1.1 Range 并发加速、.pdl/.part 原子重命名、
/// 直连优先 + 低速自动切换系统代理 + 自定义国内 CDN 镜像、实时进度/网速/取消，
/// 以及本地壁纸索引 library.json 管理。
/// </summary>
public sealed class WallpaperDownloadService
{
    public static WallpaperDownloadService Instance { get; } = new();

    private const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private const string SucroseStorePrefix = "https://sucrose.soferity.com/Store";
    private const long ParallelMinBytes = 2L * 1024 * 1024;
    private const int DefaultDirectThreads = 8;
    private const int MixkitMaxThreads = 4;
    private const int ProxyThreads = 6;
    private const long SlowBailoutWarmupMs = 3000;
    private const long SlowBailoutSustainMs = 3500;
    private const double SlowBailoutThresholdBps = 800.0 * 1024.0;
    private const int SegmentReadTimeoutMs = 20000;

    private sealed class SlowRouteException : Exception { }

    private static readonly Regex ContentRangeTotalRegex = new(
        @"bytes\s+\d+-\d+/(\d+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".wmv", ".mov", ".m4v", ".avi"
    };

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".webp"
    };

    private readonly object _libraryLock = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeCts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, WallpaperDownloadProgress> _progressMap = new(StringComparer.OrdinalIgnoreCase);
    private volatile string _customMirrorBaseUrl = string.Empty;

    internal HttpClient DirectHttp { get; }
    internal HttpClient SystemProxyHttp { get; }
    internal HttpClient DirectRangeHttp { get; }
    internal HttpClient ProxyRangeHttp { get; }

    public string RootFolder { get; }
    public string MediaFolder { get; }
    public string ThumbsFolder { get; }
    public string LibraryIndexPath { get; }

    public event Action<WallpaperDownloadProgress>? ProgressChanged;
    public event Action? LibraryChanged;

    private WallpaperDownloadService()
    {
        RootFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AuraDock", "wallpapers");
        MediaFolder = Path.Combine(RootFolder, "media");
        ThumbsFolder = Path.Combine(RootFolder, "thumbs");
        LibraryIndexPath = Path.Combine(RootFolder, "library.json");

        EnsureDirectories();

        DirectHttp = CreateHttpClient(useProxy: false, automaticDecompression: true);
        SystemProxyHttp = CreateHttpClient(useProxy: true, automaticDecompression: true);
        DirectRangeHttp = CreateHttpClient(useProxy: false, automaticDecompression: false);
        ProxyRangeHttp = CreateHttpClient(useProxy: true, automaticDecompression: false);
    }

    internal void EnsureDirectories()
    {
        Directory.CreateDirectory(RootFolder);
        Directory.CreateDirectory(MediaFolder);
        Directory.CreateDirectory(ThumbsFolder);
    }

    public void ApplySettings(WallpaperSettings? settings)
    {
        var mirror = (settings?.CustomMirrorBaseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (!Uri.TryCreate(mirror, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            mirror = string.Empty;
        }
        _customMirrorBaseUrl = mirror;
    }

    internal string ApplyMirrorRewrite(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return url;
        var mirror = _customMirrorBaseUrl;
        if (string.IsNullOrEmpty(mirror)) return url;

        if (url.StartsWith(SucroseStorePrefix, StringComparison.OrdinalIgnoreCase))
            return mirror + url[SucroseStorePrefix.Length..];

        return url;
    }

    internal bool IsMirroredUrl(string url)
    {
        var mirror = _customMirrorBaseUrl;
        return !string.IsNullOrEmpty(mirror) &&
               !string.IsNullOrEmpty(url) &&
               url.StartsWith(mirror, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool HasSystemProxy(string url)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            var proxy = HttpClient.DefaultProxy;
            if (proxy == null || proxy.IsBypassed(uri)) return false;
            var proxyUri = proxy.GetProxy(uri);
            return proxyUri != null && !Uri.Equals(proxyUri, uri);
        }
        catch
        {
            return false;
        }
    }

    private static HttpClient CreateHttpClient(bool useProxy, bool automaticDecompression = true)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = useProxy,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 6,
            MaxConnectionsPerServer = 16,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            PooledConnectionLifetime = TimeSpan.FromMinutes(3),
            AutomaticDecompression = automaticDecompression
                ? (DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli)
                : DecompressionMethods.None
        };

        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(DefaultUserAgent);
        client.DefaultRequestHeaders.Accept.ParseAdd("*/*");
        return client;
    }

    /// <summary>
    /// 直连优先（绕过潜在失效系统代理）、失败回落系统代理的弹性 HTTP 发送器。
    /// </summary>
    internal async Task<HttpResponseMessage> SendResilientAsync(
        Func<HttpRequestMessage> requestFactory,
        HttpCompletionOption completionOption,
        CancellationToken ct,
        TimeSpan? perAttemptTimeout = null)
    {
        Exception? directError = null;
        try
        {
            using var req = requestFactory();
            using var linkedCts = perAttemptTimeout.HasValue
                ? CancellationTokenSource.CreateLinkedTokenSource(ct)
                : null;
            if (linkedCts != null && perAttemptTimeout.HasValue)
                linkedCts.CancelAfter(perAttemptTimeout.Value);

            var resp = await DirectHttp.SendAsync(req, completionOption, linkedCts?.Token ?? ct)
                .ConfigureAwait(false);
            if (resp.IsSuccessStatusCode || resp.StatusCode == HttpStatusCode.PartialContent)
                return resp;

            // 明确的 404/416 直接返回，无需重试代理
            if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.RequestedRangeNotSatisfiable)
                return resp;

            resp.Dispose();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            directError = ex;
        }

        // 回落到系统代理通道
        try
        {
            using var req = requestFactory();
            using var linkedCts = perAttemptTimeout.HasValue
                ? CancellationTokenSource.CreateLinkedTokenSource(ct)
                : null;
            if (linkedCts != null && perAttemptTimeout.HasValue)
                linkedCts.CancelAfter(perAttemptTimeout.Value);

            return await SystemProxyHttp.SendAsync(req, completionOption, linkedCts?.Token ?? ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception proxyEx)
        {
            throw directError ?? proxyEx;
        }
    }

    #region 下载管理

    public bool IsDownloading(string wallpaperId) =>
        !string.IsNullOrWhiteSpace(wallpaperId) && _activeCts.ContainsKey(wallpaperId);

    public WallpaperDownloadProgress? GetProgress(string wallpaperId) =>
        !string.IsNullOrWhiteSpace(wallpaperId) && _progressMap.TryGetValue(wallpaperId, out var p) ? p : null;

    public void CancelDownload(string wallpaperId)
    {
        if (string.IsNullOrWhiteSpace(wallpaperId)) return;
        if (_activeCts.TryRemove(wallpaperId, out var cts))
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    public void CancelAll()
    {
        foreach (var id in _activeCts.Keys.ToArray())
            CancelDownload(id);
    }

    /// <summary>
    /// 按需下载云端壁纸到本地 media 目录。若已存在则直接返回本地路径；
    /// 若 VideoUrl 尚未解析且存在 ManifestUrl，会自动先解析出真实 MP4 直链。
    /// </summary>
    public async Task<string> DownloadAsync(
        WallpaperItem item,
        IProgress<WallpaperDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (item == null) throw new ArgumentNullException(nameof(item));

        EnsureDirectories();

        // 已下载直接返回
        var existing = TryGetLocalPath(item.Id);
        if (!string.IsNullOrWhiteSpace(existing) && File.Exists(existing))
        {
            item.LocalFilePath = existing;
            long len = new FileInfo(existing).Length;
            ReportProgress(new WallpaperDownloadProgress
            {
                WallpaperId = item.Id,
                BytesReceived = len,
                TotalBytes = len,
                Percentage = 100,
                IsCompleted = true,
                LocalFilePath = existing
            }, progress);
            return existing;
        }

        // 若同一条目正在下载，先取消旧任务避免并发写同一 .part
        CancelDownload(item.Id);

        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _activeCts[item.Id] = linkedCts;
        var token = linkedCts.Token;

        try
        {
            ReportProgress(new WallpaperDownloadProgress
            {
                WallpaperId = item.Id,
                Percentage = 0
            }, progress);

            // 若 VideoUrl 为空但有 ManifestUrl，先自动解析
            if (string.IsNullOrWhiteSpace(item.VideoUrl) && !string.IsNullOrWhiteSpace(item.ManifestUrl))
            {
                var resolved = await WallpaperCatalogService.Instance
                    .ResolveVideoInfoAsync(item, token)
                    .ConfigureAwait(false);
                if (resolved != null && !string.IsNullOrWhiteSpace(resolved.VideoUrl))
                {
                    item.VideoUrl = resolved.VideoUrl;
                    if (!string.IsNullOrWhiteSpace(resolved.Title)) item.Title = resolved.Title;
                    if (!string.IsNullOrWhiteSpace(resolved.Author)) item.Author = resolved.Author;
                }
            }

            if (string.IsNullOrWhiteSpace(item.VideoUrl))
            {
                const string err = "未能获取有效的动态壁纸视频直链";
                ReportProgress(new WallpaperDownloadProgress
                {
                    WallpaperId = item.Id,
                    ErrorMessage = err
                }, progress);
                throw new InvalidOperationException(err);
            }

            string originalUrl = item.VideoUrl;
            string mirroredUrl = ApplyMirrorRewrite(originalUrl);
            var urlsToTry = string.Equals(mirroredUrl, originalUrl, StringComparison.OrdinalIgnoreCase)
                ? new[] { originalUrl }
                : new[] { mirroredUrl, originalUrl };

            string safeId = SanitizeFileName(item.Id);
            string initialExt = GuessExtension(originalUrl, item.MediaKind);

            string? finalPath = null;
            Exception? lastErr = null;

            foreach (string url in urlsToTry)
            {
                bool isDomestic = string.Equals(item.SourceType, "custom", StringComparison.OrdinalIgnoreCase) ||
                                  IsMirroredUrl(url);
                try
                {
                    finalPath = await DownloadFromUrlWithFailoverAsync(
                        item, url, safeId, initialExt, isDomestic, progress, token).ConfigureAwait(false);
                    break;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastErr = ex;
                }
            }

            if (string.IsNullOrWhiteSpace(finalPath) || !File.Exists(finalPath))
            {
                throw lastErr ?? new InvalidOperationException("壁纸下载失败");
            }

            var fi = new FileInfo(finalPath);
            var savedItem = item.Clone();
            savedItem.LocalFilePath = finalPath;
            savedItem.FileSizeBytes = fi.Length;
            savedItem.MediaKind = DetectMediaKind(finalPath, item.MediaKind);
            savedItem.DownloadedAt = DateTime.Now;

            string? cachedThumb = TryGetExistingThumbPath(item.Id, item.ThumbnailUrl);
            if (!string.IsNullOrWhiteSpace(cachedThumb))
                savedItem.LocalThumbnailPath = cachedThumb;

            UpsertLibraryItem(savedItem);

            item.LocalFilePath = finalPath;
            item.FileSizeBytes = fi.Length;
            item.DownloadedAt = savedItem.DownloadedAt;

            ReportProgress(new WallpaperDownloadProgress
            {
                WallpaperId = item.Id,
                BytesReceived = fi.Length,
                TotalBytes = fi.Length,
                Percentage = 100,
                BytesPerSecond = 0,
                IsCompleted = true,
                LocalFilePath = finalPath
            }, progress);

            return finalPath;
        }
        catch (OperationCanceledException)
        {
            ReportProgress(new WallpaperDownloadProgress
            {
                WallpaperId = item.Id,
                IsCanceled = true,
                ErrorMessage = "已取消下载"
            }, progress);
            throw;
        }
        catch (Exception ex)
        {
            ReportProgress(new WallpaperDownloadProgress
            {
                WallpaperId = item.Id,
                ErrorMessage = ex.Message
            }, progress);
            throw;
        }
        finally
        {
            if (_activeCts.TryRemove(item.Id, out var removed))
            {
                try { removed.Dispose(); } catch { }
            }
        }
    }

    private async Task<string> DownloadFromUrlWithFailoverAsync(
        WallpaperItem item,
        string url,
        string safeId,
        string initialExt,
        bool isDomestic,
        IProgress<WallpaperDownloadProgress>? progress,
        CancellationToken token)
    {
        bool hasProxy = HasSystemProxy(url);
        bool bailedForSlowSpeed = false;

        try
        {
            return await DownloadSingleRouteAsync(
                item, url, safeId, initialExt, isDomestic,
                useProxy: false,
                allowLowSpeedBailout: hasProxy,
                progress, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (SlowRouteException)
        {
            bailedForSlowSpeed = true;
        }
        catch
        {
            if (!hasProxy) throw;
        }

        // 直连慢速或失败且检测到系统代理可用时，自动切换代理通道
        try
        {
            return await DownloadSingleRouteAsync(
                item, url, safeId, initialExt, isDomestic,
                useProxy: true,
                allowLowSpeedBailout: false,
                progress, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            if (!bailedForSlowSpeed) throw;
            // 若代理通道实际不可用且直连此前仅因慢速退出，则耐心完成直连下载
            return await DownloadSingleRouteAsync(
                item, url, safeId, initialExt, isDomestic,
                useProxy: false,
                allowLowSpeedBailout: false,
                progress, token).ConfigureAwait(false);
        }
    }

    private async Task<string> DownloadSingleRouteAsync(
        WallpaperItem item,
        string url,
        string safeId,
        string initialExt,
        bool isDomestic,
        bool useProxy,
        bool allowLowSpeedBailout,
        IProgress<WallpaperDownloadProgress>? progress,
        CancellationToken token)
    {
        var rangeClient = useProxy ? ProxyRangeHttp : DirectRangeHttp;
        var streamClient = useProxy ? SystemProxyHttp : DirectHttp;

        var probe = await ProbeRangeAsync(rangeClient, url, token).ConfigureAwait(false);
        string finalExt = RefineExtension(initialExt, probe.ContentType, item.MediaKind);
        string finalPath = Path.Combine(MediaFolder, $"{safeId}{finalExt}");

        if (probe.SupportsRange && probe.TotalBytes is long totalBytes && totalBytes >= ParallelMinBytes)
        {
            return await DownloadParallelAsync(
                item, probe.EffectiveUrl, totalBytes, safeId, initialExt, finalPath,
                isDomestic, useProxy, allowLowSpeedBailout, rangeClient, progress, token).ConfigureAwait(false);
        }

        return await DownloadSingleStreamAsync(
            item, url, safeId, initialExt,
            isDomestic, useProxy, allowLowSpeedBailout, streamClient, progress, token).ConfigureAwait(false);
    }

    private sealed record ProbeResult(bool SupportsRange, long? TotalBytes, string EffectiveUrl, string ContentType);

    private static async Task<ProbeResult> ProbeRangeAsync(HttpClient client, string url, CancellationToken ct)
    {
        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probeCts.CancelAfter(TimeSpan.FromSeconds(10));

        using var req = new HttpRequestMessage(HttpMethod.Get, url)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        req.Headers.Range = new RangeHeaderValue(0, 0);

        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, probeCts.Token)
            .ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.PartialContent)
            throw new HttpRequestException($"下载失败 (HTTP {(int)resp.StatusCode})");

        var contentType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
        if (contentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) ||
            contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("下载源返回了无效网页而非视频文件");
        }

        string effectiveUrl = resp.RequestMessage?.RequestUri?.AbsoluteUri ?? url;

        if (resp.StatusCode == HttpStatusCode.PartialContent)
        {
            long? total = resp.Content.Headers.ContentRange?.Length;
            if (total is null or <= 0)
            {
                var raw = resp.Content.Headers.ContentRange?.ToString();
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    var m = ContentRangeTotalRegex.Match(raw);
                    if (m.Success && long.TryParse(m.Groups[1].Value, out long parsed) && parsed > 0)
                        total = parsed;
                }
            }

            if (total is > 0)
                return new ProbeResult(true, total, effectiveUrl, contentType);
        }

        return new ProbeResult(false, resp.Content.Headers.ContentLength, effectiveUrl, contentType);
    }

    private async Task<string> DownloadParallelAsync(
        WallpaperItem item,
        string url,
        long totalBytes,
        string safeId,
        string initialExt,
        string finalPath,
        bool isDomestic,
        bool useProxy,
        bool allowLowSpeedBailout,
        HttpClient client,
        IProgress<WallpaperDownloadProgress>? progress,
        CancellationToken ct)
    {
        bool isMixkit = Uri.TryCreate(url, UriKind.Absolute, out var parsedUri) &&
                        parsedUri.Host.Contains("mixkit.co", StringComparison.OrdinalIgnoreCase);

        int maxT = isMixkit ? MixkitMaxThreads : (useProxy ? ProxyThreads : DefaultDirectThreads);
        int threadCount = Math.Clamp(maxT, 2, (int)Math.Min(maxT, Math.Max(2, totalBytes / (512L * 1024))));
        string routeLabel = isDomestic
            ? "国内高速源"
            : (useProxy ? $"{threadCount}线程代理" : $"{threadCount}线程直连");

        string pdlPath = Path.Combine(MediaFolder, $"{safeId}{initialExt}.pdl");
        try { if (File.Exists(pdlPath)) File.Delete(pdlPath); } catch { }

        await using (var preAlloc = new FileStream(pdlPath, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            preAlloc.SetLength(totalBytes);
        }

        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        long totalReceived = 0;
        long slowBailedFlag = 0;
        bool finished = false;

        var watchdogTask = Task.Run(async () =>
        {
            var sw = Stopwatch.StartNew();
            long lastReportMs = 0;
            long lastBytes = 0;
            double speed = 0;
            long lowSinceMs = -1;

            ReportProgress(new WallpaperDownloadProgress
            {
                WallpaperId = item.Id,
                BytesReceived = 0,
                TotalBytes = totalBytes,
                Percentage = 0,
                BytesPerSecond = 0,
                RouteLabel = routeLabel
            }, progress);

            while (!attemptCts.IsCancellationRequested && !Volatile.Read(ref finished))
            {
                try { await Task.Delay(150, attemptCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }

                long recv = Interlocked.Read(ref totalReceived);
                long nowMs = sw.ElapsedMilliseconds;
                double elapsedSec = Math.Max((nowMs - lastReportMs) / 1000.0, 0.05);
                long delta = Math.Max(0, recv - lastBytes);
                double instantSpeed = delta / elapsedSec;
                speed = speed <= 0 ? instantSpeed : (speed * 0.65 + instantSpeed * 0.35);
                lastBytes = recv;
                lastReportMs = nowMs;

                double pct = Math.Clamp(recv * 100.0 / totalBytes, 0, 99.5);
                ReportProgress(new WallpaperDownloadProgress
                {
                    WallpaperId = item.Id,
                    BytesReceived = recv,
                    TotalBytes = totalBytes,
                    Percentage = pct,
                    BytesPerSecond = speed,
                    RouteLabel = routeLabel
                }, progress);

                if (allowLowSpeedBailout && nowMs >= SlowBailoutWarmupMs && pct < 75.0)
                {
                    if (speed < SlowBailoutThresholdBps)
                    {
                        if (lowSinceMs < 0) lowSinceMs = nowMs;
                        else if (nowMs - lowSinceMs >= SlowBailoutSustainMs)
                        {
                            Interlocked.Exchange(ref slowBailedFlag, 1);
                            try { attemptCts.Cancel(); } catch { }
                            break;
                        }
                    }
                    else
                    {
                        lowSinceMs = -1;
                    }
                }
            }
        }, CancellationToken.None);

        try
        {
            long chunkSize = totalBytes / threadCount;
            var workers = new Task[threadCount];

            for (int i = 0; i < threadCount; i++)
            {
                long start = i * chunkSize;
                long end = (i == threadCount - 1) ? (totalBytes - 1) : ((i + 1) * chunkSize - 1);
                workers[i] = DownloadSegmentAsync(
                    client, url, pdlPath, start, end,
                    n => Interlocked.Add(ref totalReceived, n),
                    attemptCts.Token);
            }

            await Task.WhenAll(workers).ConfigureAwait(false);
            Volatile.Write(ref finished, true);
            try { attemptCts.Cancel(); } catch { }
            await watchdogTask.ConfigureAwait(false);

            var pdlInfo = new FileInfo(pdlPath);
            if (!pdlInfo.Exists || pdlInfo.Length != totalBytes)
                throw new IOException("分片合并长度校验失败");

            if (File.Exists(finalPath))
            {
                try { File.Delete(finalPath); } catch { }
            }
            File.Move(pdlPath, finalPath, overwrite: true);
            return finalPath;
        }
        catch (OperationCanceledException) when (Interlocked.Read(ref slowBailedFlag) == 1 && !ct.IsCancellationRequested)
        {
            Volatile.Write(ref finished, true);
            try { await watchdogTask.ConfigureAwait(false); } catch { }
            try { if (File.Exists(pdlPath)) File.Delete(pdlPath); } catch { }
            throw new SlowRouteException();
        }
        catch
        {
            Volatile.Write(ref finished, true);
            try { attemptCts.Cancel(); } catch { }
            try { await watchdogTask.ConfigureAwait(false); } catch { }
            try { if (File.Exists(pdlPath)) File.Delete(pdlPath); } catch { }
            throw;
        }
    }

    private static async Task DownloadSegmentAsync(
        HttpClient client,
        string url,
        string pdlPath,
        long segStart,
        long segEnd,
        Action<int> onBytesWritten,
        CancellationToken ct)
    {
        long segOffset = segStart;
        Exception? lastErr = null;

        for (int attempt = 0; attempt < 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (attempt > 0)
                await Task.Delay(250 * attempt, ct).ConfigureAwait(false);

            try
            {
                using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                headerCts.CancelAfter(TimeSpan.FromSeconds(10));

                using var req = new HttpRequestMessage(HttpMethod.Get, url)
                {
                    Version = HttpVersion.Version11,
                    VersionPolicy = HttpVersionPolicy.RequestVersionExact
                };
                req.Headers.Range = new RangeHeaderValue(segOffset, segEnd);

                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
                    .ConfigureAwait(false);

                if (resp.StatusCode != HttpStatusCode.PartialContent &&
                    !(segOffset == 0 && resp.IsSuccessStatusCode))
                {
                    throw new HttpRequestException($"分片下载状态异常 (HTTP {(int)resp.StatusCode})");
                }

                var ctMedia = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
                if (ctMedia.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) ||
                    ctMedia.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("下载源返回了无效网页而非视频文件");
                }

                await using var remoteStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var fileStream = new FileStream(
                    pdlPath,
                    FileMode.Open,
                    FileAccess.Write,
                    FileShare.ReadWrite,
                    bufferSize: 65536,
                    useAsync: true);
                fileStream.Seek(segOffset, SeekOrigin.Begin);

                var buffer = new byte[65536];
                while (segOffset <= segEnd)
                {
                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    readCts.CancelAfter(SegmentReadTimeoutMs);

                    int read = await remoteStream.ReadAsync(buffer, readCts.Token).ConfigureAwait(false);
                    if (read <= 0) break;

                    int toWrite = (int)Math.Min(read, segEnd - segOffset + 1);
                    if (toWrite <= 0) break;

                    await fileStream.WriteAsync(buffer.AsMemory(0, toWrite), ct).ConfigureAwait(false);
                    segOffset += toWrite;
                    onBytesWritten(toWrite);
                }

                await fileStream.FlushAsync(ct).ConfigureAwait(false);

                if (segOffset == segEnd + 1)
                    return;

                lastErr = new EndOfStreamException($"分片提前结束 ({segOffset - segStart}/{segEnd - segStart + 1})");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastErr = ex;
            }
        }

        throw lastErr ?? new IOException("分片下载失败");
    }

    private async Task<string> DownloadSingleStreamAsync(
        WallpaperItem item,
        string url,
        string safeId,
        string initialExt,
        bool isDomestic,
        bool useProxy,
        bool allowLowSpeedBailout,
        HttpClient client,
        IProgress<WallpaperDownloadProgress>? progress,
        CancellationToken token)
    {
        string routeLabel = isDomestic ? "国内高速源" : (useProxy ? "代理直下" : "单线直连");
        string partPath = Path.Combine(MediaFolder, $"{safeId}{initialExt}.part");

        long existingBytes = 0;
        if (File.Exists(partPath))
        {
            try { existingBytes = new FileInfo(partPath).Length; } catch { existingBytes = 0; }
        }

        using var hdrCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        hdrCts.CancelAfter(TimeSpan.FromSeconds(12));

        HttpRequestMessage BuildReq(long from)
        {
            var r = new HttpRequestMessage(HttpMethod.Get, url)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact
            };
            if (from > 0) r.Headers.Range = new RangeHeaderValue(from, null);
            return r;
        }

        using var initialReq = BuildReq(existingBytes);
        HttpResponseMessage response = await client.SendAsync(initialReq, HttpCompletionOption.ResponseHeadersRead, hdrCts.Token)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existingBytes > 0)
        {
            try { File.Delete(partPath); } catch { }
            existingBytes = 0;
            response.Dispose();

            using var retryReq = BuildReq(0);
            response = await client.SendAsync(retryReq, HttpCompletionOption.ResponseHeadersRead, hdrCts.Token)
                .ConfigureAwait(false);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.PartialContent)
                throw new HttpRequestException($"下载失败 (HTTP {(int)response.StatusCode})");

            var contentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            if (contentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) ||
                contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("下载源返回了无效网页而非视频文件");
            }

            bool resumed = response.StatusCode == HttpStatusCode.PartialContent && existingBytes > 0;
            if (!resumed) existingBytes = 0;

            long? contentLength = response.Content.Headers.ContentLength;
            long? totalBytes = contentLength.HasValue && contentLength.Value > 0
                ? existingBytes + contentLength.Value
                : response.Content.Headers.ContentRange?.Length ?? (item.FileSizeBytes > 0 ? item.FileSizeBytes : null);

            string finalExt = RefineExtension(initialExt, contentType, item.MediaKind);
            string finalPath = Path.Combine(MediaFolder, $"{safeId}{finalExt}");

            await using (var remoteStream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
            await using (var fileStream = new FileStream(
                partPath,
                resumed ? FileMode.Append : FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81920,
                useAsync: true))
            {
                var buffer = new byte[81920];
                long received = existingBytes;
                long windowBytes = 0;
                var sw = Stopwatch.StartNew();
                long lastReportMs = 0;
                long lowSinceMs = -1;
                double speed = 0;

                while (true)
                {
                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    readCts.CancelAfter(SegmentReadTimeoutMs);

                    int read;
                    try
                    {
                        read = await remoteStream.ReadAsync(buffer, readCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        if (allowLowSpeedBailout) throw new SlowRouteException();
                        throw new TimeoutException("下载流读取超时");
                    }

                    if (read <= 0) break;

                    await fileStream.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    received += read;
                    windowBytes += read;

                    long nowMs = sw.ElapsedMilliseconds;
                    if (nowMs - lastReportMs >= 150)
                    {
                        double elapsedSec = Math.Max((nowMs - lastReportMs) / 1000.0, 0.05);
                        double instantSpeed = windowBytes / elapsedSec;
                        speed = speed <= 0 ? instantSpeed : (speed * 0.65 + instantSpeed * 0.35);
                        windowBytes = 0;
                        lastReportMs = nowMs;

                        double pct = totalBytes.HasValue && totalBytes.Value > 0
                            ? Math.Clamp(received * 100.0 / totalBytes.Value, 0, 99.5)
                            : 0;

                        ReportProgress(new WallpaperDownloadProgress
                        {
                            WallpaperId = item.Id,
                            BytesReceived = received,
                            TotalBytes = totalBytes,
                            Percentage = pct,
                            BytesPerSecond = speed,
                            RouteLabel = routeLabel
                        }, progress);

                        if (allowLowSpeedBailout && nowMs >= SlowBailoutWarmupMs && pct < 75.0)
                        {
                            if (speed < SlowBailoutThresholdBps)
                            {
                                if (lowSinceMs < 0) lowSinceMs = nowMs;
                                else if (nowMs - lowSinceMs >= SlowBailoutSustainMs)
                                    throw new SlowRouteException();
                            }
                            else
                            {
                                lowSinceMs = -1;
                            }
                        }
                    }
                }

                await fileStream.FlushAsync(token).ConfigureAwait(false);
            }

            if (File.Exists(finalPath))
            {
                try { File.Delete(finalPath); } catch { }
            }
            File.Move(partPath, finalPath, overwrite: true);
            return finalPath;
        }
    }

    private void ReportProgress(WallpaperDownloadProgress snapshot, IProgress<WallpaperDownloadProgress>? progress)
    {
        _progressMap[snapshot.WallpaperId] = snapshot;
        progress?.Report(snapshot);
        ProgressChanged?.Invoke(snapshot);
    }

    #endregion

    #region 本地壁纸库管理 (library.json)

    public IReadOnlyList<WallpaperItem> GetLibraryItems()
    {
        lock (_libraryLock)
        {
            var items = LoadIndexUnsafe();
            bool dirty = false;

            for (int i = items.Count - 1; i >= 0; i--)
            {
                if (string.IsNullOrWhiteSpace(items[i].LocalFilePath) || !File.Exists(items[i].LocalFilePath))
                {
                    items.RemoveAt(i);
                    dirty = true;
                }
            }

            // 自动补录 media 目录中未被索引的孤立媒体文件
            if (Directory.Exists(MediaFolder))
            {
                var knownPaths = new HashSet<string>(
                    items.Where(x => !string.IsNullOrWhiteSpace(x.LocalFilePath)).Select(x => x.LocalFilePath!),
                    StringComparer.OrdinalIgnoreCase);

                foreach (var file in Directory.EnumerateFiles(MediaFolder))
                {
                    if (file.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
                        file.EndsWith(".pdl", StringComparison.OrdinalIgnoreCase)) continue;
                    var ext = Path.GetExtension(file);
                    if (!VideoExtensions.Contains(ext) && !ImageExtensions.Contains(ext)) continue;
                    if (knownPaths.Contains(file)) continue;

                    var fi = new FileInfo(file);
                    var kind = DetectMediaKind(file, WallpaperMediaKind.Video);
                    items.Add(new WallpaperItem
                    {
                        Id = Path.GetFileNameWithoutExtension(file),
                        Title = Path.GetFileNameWithoutExtension(file),
                        Category = "__local__",
                        CategoryName = "本地已下载",
                        LocalFilePath = file,
                        LocalThumbnailPath = kind == WallpaperMediaKind.Image ? file : null,
                        MediaKind = kind,
                        FileSizeBytes = fi.Length,
                        Resolution = kind == WallpaperMediaKind.Video ? "本地视频" : "本地图片",
                        SourceType = "local",
                        DownloadedAt = fi.LastWriteTime
                    });
                    dirty = true;
                }
            }

            if (dirty) SaveIndexUnsafe(items);

            string? activeId = WallpaperEngineService.Instance.CurrentWallpaperId;
            return items
                .OrderByDescending(x => x.DownloadedAt ?? DateTime.MinValue)
                .Select(x =>
                {
                    var clone = x.Clone();
                    clone.IsActive = !string.IsNullOrWhiteSpace(activeId) &&
                                     string.Equals(clone.Id, activeId, StringComparison.OrdinalIgnoreCase);
                    return clone;
                })
                .ToList();
        }
    }

    public WallpaperItem? GetLibraryItem(string wallpaperId)
    {
        if (string.IsNullOrWhiteSpace(wallpaperId)) return null;
        lock (_libraryLock)
        {
            var items = LoadIndexUnsafe();
            var match = items.FirstOrDefault(x => string.Equals(x.Id, wallpaperId, StringComparison.OrdinalIgnoreCase));
            if (match != null && !string.IsNullOrWhiteSpace(match.LocalFilePath) && File.Exists(match.LocalFilePath))
                return match.Clone();
            return null;
        }
    }

    public string? TryGetLocalPath(string wallpaperId) => GetLibraryItem(wallpaperId)?.LocalFilePath;

    public WallpaperItem? ImportLocalFile(string sourceFilePath)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
            return null;

        EnsureDirectories();
        var ext = Path.GetExtension(sourceFilePath);
        if (!VideoExtensions.Contains(ext) && !ImageExtensions.Contains(ext))
            return null;

        var title = Path.GetFileNameWithoutExtension(sourceFilePath);
        var srcInfo = new FileInfo(sourceFilePath);
        var id = $"local_{ComputeShortHash(sourceFilePath + "_" + srcInfo.Length)}";
        var destPath = Path.Combine(MediaFolder, $"{id}{ext.ToLowerInvariant()}");

        if (!string.Equals(Path.GetFullPath(sourceFilePath), Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(sourceFilePath, destPath, overwrite: true);
        }

        var fi = new FileInfo(destPath);
        var kind = DetectMediaKind(destPath, WallpaperMediaKind.Video);

        var item = new WallpaperItem
        {
            Id = id,
            Title = string.IsNullOrWhiteSpace(title) ? "本地壁纸" : title,
            Category = "__local__",
            CategoryName = "本地已下载",
            LocalFilePath = destPath,
            LocalThumbnailPath = kind == WallpaperMediaKind.Image ? destPath : null,
            MediaKind = kind,
            Resolution = kind == WallpaperMediaKind.Video ? "本地视频" : "本地图片",
            FileSizeBytes = fi.Length,
            SourceType = "local",
            DownloadedAt = DateTime.Now
        };

        UpsertLibraryItem(item);
        return item;
    }

    public bool DeleteLocalWallpaper(string wallpaperId)
    {
        if (string.IsNullOrWhiteSpace(wallpaperId)) return false;

        CancelDownload(wallpaperId);

        // 若删除的正是当前正在播放的壁纸，先停止引擎释放文件句柄
        if (string.Equals(WallpaperEngineService.Instance.CurrentWallpaperId, wallpaperId, StringComparison.OrdinalIgnoreCase))
        {
            WallpaperEngineService.Instance.Stop();
        }

        bool removed = false;
        string? fileToDelete = null;

        lock (_libraryLock)
        {
            var items = LoadIndexUnsafe();
            var target = items.FirstOrDefault(x => string.Equals(x.Id, wallpaperId, StringComparison.OrdinalIgnoreCase));
            if (target != null)
            {
                fileToDelete = target.LocalFilePath;
                items.Remove(target);
                SaveIndexUnsafe(items);
                removed = true;
            }
        }

        if (!string.IsNullOrWhiteSpace(fileToDelete) && File.Exists(fileToDelete))
        {
            try { File.Delete(fileToDelete); } catch { }
        }

        try
        {
            string safeId = SanitizeFileName(wallpaperId);
            foreach (var part in Directory.EnumerateFiles(MediaFolder, $"{safeId}*.part"))
            {
                try { File.Delete(part); } catch { }
            }
            foreach (var pdl in Directory.EnumerateFiles(MediaFolder, $"{safeId}*.pdl"))
            {
                try { File.Delete(pdl); } catch { }
            }
        }
        catch { }

        _progressMap.TryRemove(wallpaperId, out _);
        if (removed) LibraryChanged?.Invoke();
        return removed;
    }

    public void OpenCacheFolder()
    {
        try
        {
            EnsureDirectories();
            Process.Start(new ProcessStartInfo
            {
                FileName = RootFolder,
                UseShellExecute = true
            });
        }
        catch { }
    }

    internal void UpsertLibraryItem(WallpaperItem item)
    {
        lock (_libraryLock)
        {
            var items = LoadIndexUnsafe();
            int idx = items.FindIndex(x => string.Equals(x.Id, item.Id, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) items[idx] = item.Clone();
            else items.Insert(0, item.Clone());
            SaveIndexUnsafe(items);
        }
        LibraryChanged?.Invoke();
    }

    private List<WallpaperItem> LoadIndexUnsafe()
    {
        try
        {
            if (File.Exists(LibraryIndexPath))
            {
                var json = File.ReadAllText(LibraryIndexPath, Encoding.UTF8);
                var list = JsonSerializer.Deserialize<List<WallpaperItem>>(json, JsonOpts);
                if (list != null) return list;
            }
        }
        catch { }
        return new List<WallpaperItem>();
    }

    private void SaveIndexUnsafe(List<WallpaperItem> items)
    {
        try
        {
            EnsureDirectories();
            var tmp = LibraryIndexPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(items, JsonOpts), new UTF8Encoding(false));
            File.Move(tmp, LibraryIndexPath, overwrite: true);
        }
        catch { }
    }

    #endregion

    #region 路径与格式辅助

    internal string GetThumbCachePath(string wallpaperId, string url)
    {
        EnsureDirectories();
        string key = !string.IsNullOrWhiteSpace(wallpaperId) ? SanitizeFileName(wallpaperId) : ComputeShortHash(url);
        string ext = ".jpg";
        try
        {
            var uriExt = Path.GetExtension(new Uri(url).AbsolutePath).ToLowerInvariant();
            if (uriExt is ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp")
                ext = uriExt;
        }
        catch { }
        return Path.Combine(ThumbsFolder, $"{key}_{ComputeShortHash(url)}{ext}");
    }

    private string? TryGetExistingThumbPath(string wallpaperId, string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var p = GetThumbCachePath(wallpaperId, url);
        return File.Exists(p) ? p : null;
    }

    public static WallpaperMediaKind DetectMediaKind(string path, WallpaperMediaKind fallback = WallpaperMediaKind.Video)
    {
        var ext = Path.GetExtension(path);
        if (VideoExtensions.Contains(ext)) return WallpaperMediaKind.Video;
        if (ImageExtensions.Contains(ext)) return WallpaperMediaKind.Image;
        return fallback;
    }

    internal static bool IsSupportedVideoFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        return VideoExtensions.Contains(Path.GetExtension(fileName));
    }

    private static string GuessExtension(string url, WallpaperMediaKind kind)
    {
        try
        {
            var ext = Path.GetExtension(new Uri(url).AbsolutePath).ToLowerInvariant();
            if (VideoExtensions.Contains(ext) || ImageExtensions.Contains(ext))
                return ext;
        }
        catch { }
        return kind == WallpaperMediaKind.Image ? ".jpg" : ".mp4";
    }

    private static string RefineExtension(string currentExt, string contentType, WallpaperMediaKind kind)
    {
        if (string.IsNullOrWhiteSpace(contentType)) return currentExt;
        return contentType.ToLowerInvariant() switch
        {
            "video/mp4" => ".mp4",
            "video/quicktime" => ".mov",
            "video/x-ms-wmv" => ".wmv",
            "image/jpeg" => ".jpg",
            "image/png" => ".png",
            "image/webp" => ".webp",
            _ => string.IsNullOrWhiteSpace(currentExt)
                ? (kind == WallpaperMediaKind.Image ? ".jpg" : ".mp4")
                : currentExt
        };
    }

    internal static string SanitizeFileName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "wp";
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (char.IsLetterOrDigit(c) || c == '_' || c == '-')
                sb.Append(c);
            else
                sb.Append('_');
        }
        var s = sb.ToString();
        return s.Length > 64 ? s[..64] : s;
    }

    internal static string ComputeShortHash(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input ?? string.Empty));
        return Convert.ToHexString(bytes)[..10].ToLowerInvariant();
    }

    #endregion
}
