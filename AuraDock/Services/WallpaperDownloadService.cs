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
using AuraDock.Models;

namespace AuraDock.Services;

/// <summary>
/// 壁纸按需下载服务：支持 HTTP Range 断点续传、.part 原子重命名、
/// 直连优先 + 系统代理双通道回落、实时进度/网速/取消，以及本地壁纸索引 library.json 管理。
/// </summary>
public sealed class WallpaperDownloadService
{
    public static WallpaperDownloadService Instance { get; } = new();

    private const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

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

    internal HttpClient DirectHttp { get; }
    internal HttpClient SystemProxyHttp { get; }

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

        DirectHttp = CreateHttpClient(useProxy: false);
        SystemProxyHttp = CreateHttpClient(useProxy: true);
    }

    internal void EnsureDirectories()
    {
        Directory.CreateDirectory(RootFolder);
        Directory.CreateDirectory(MediaFolder);
        Directory.CreateDirectory(ThumbsFolder);
    }

    private static HttpClient CreateHttpClient(bool useProxy)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = useProxy,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 6,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(3),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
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

            string safeId = SanitizeFileName(item.Id);
            string initialExt = GuessExtension(item.VideoUrl, item.MediaKind);
            string partPath = Path.Combine(MediaFolder, $"{safeId}{initialExt}.part");

            long existingBytes = 0;
            if (File.Exists(partPath))
            {
                try { existingBytes = new FileInfo(partPath).Length; } catch { existingBytes = 0; }
            }

            HttpResponseMessage response = await SendResilientAsync(() =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, item.VideoUrl);
                if (existingBytes > 0)
                    req.Headers.Range = new RangeHeaderValue(existingBytes, null);
                return req;
            }, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existingBytes > 0)
            {
                try { File.Delete(partPath); } catch { }
                existingBytes = 0;
                response.Dispose();
                response = await SendResilientAsync(
                    () => new HttpRequestMessage(HttpMethod.Get, item.VideoUrl),
                    HttpCompletionOption.ResponseHeadersRead,
                    token).ConfigureAwait(false);
            }

            using (response)
            {
                if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.PartialContent)
                {
                    string err = $"下载失败 (HTTP {(int)response.StatusCode})";
                    ReportProgress(new WallpaperDownloadProgress
                    {
                        WallpaperId = item.Id,
                        ErrorMessage = err
                    }, progress);
                    throw new HttpRequestException(err);
                }

                var contentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
                if (contentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) ||
                    contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
                {
                    const string err = "下载源返回了无效网页而非视频文件";
                    ReportProgress(new WallpaperDownloadProgress
                    {
                        WallpaperId = item.Id,
                        ErrorMessage = err
                    }, progress);
                    throw new InvalidOperationException(err);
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
                    double speed = 0;

                    while (true)
                    {
                        int read = await remoteStream.ReadAsync(buffer, token).ConfigureAwait(false);
                        if (read <= 0) break;

                        await fileStream.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                        received += read;
                        windowBytes += read;

                        long nowMs = sw.ElapsedMilliseconds;
                        if (nowMs - lastReportMs >= 120)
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
                                BytesPerSecond = speed
                            }, progress);
                        }
                    }

                    await fileStream.FlushAsync(token).ConfigureAwait(false);
                }

                // 原子重命名 .part -> 最终媒体文件
                if (File.Exists(finalPath))
                {
                    try { File.Delete(finalPath); } catch { }
                }
                File.Move(partPath, finalPath, overwrite: true);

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
                    if (file.EndsWith(".part", StringComparison.OrdinalIgnoreCase)) continue;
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
