using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;
using AuraDock.Models;

namespace AuraDock.Services;

/// <summary>
/// 云端动态壁纸目录与缩略图缓存服务。
/// 主源：Sucrose Store (Soferity CDN，3200+ 条目，中国大陆免 VPN 直连，懒解析 SucroseInfo.json 过滤纯 H.264 视频壁纸)。
/// 备源：Mixkit Free Stock Video（主源异常时自动无缝回落）。
/// 缩略图使用磁盘缓存 + DecodePixelWidth=320 冻结 BitmapImage，严格控制内存占用。
/// </summary>
public sealed class WallpaperCatalogService
{
    public static WallpaperCatalogService Instance { get; } = new();

    public const string LocalCategoryId = "__local__";
    private const string SucroseBaseUrl = "https://sucrose.soferity.com/Store";
    private const string SucroseCatalogUrl = "https://sucrose.soferity.com/Store/src/Store.json";
    private static readonly TimeSpan CatalogCacheTtl = TimeSpan.FromHours(12);
    private const int MaxMemoryThumbnails = 120;

    private static readonly Regex MixkitVideoRegex = new(
        @"assets\.mixkit\.co/videos/(\d+)/\1-360\.mp4",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex TrailingIndexRegex = new(
        @"-\d+$",
        RegexOptions.Compiled);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private sealed record CategorySpec(string Id, string DisplayName, string[] RemoteKeys, string MixkitSlug);

    private static readonly CategorySpec[] CategorySpecs =
    {
        new(string.Empty,      "精选推荐", Array.Empty<string>(),                                     "wallpaper"),
        new("Anime",           "动漫二次元", new[] { "Anime" },                                       "neon"),
        new("Landscape",       "自然风景", new[] { "Landscape", "Nature", "Sea", "Sky", "Forest" },   "nature"),
        new("Science Fiction", "赛博科幻", new[] { "Science Fiction", "Cyberpunk", "Technology" },    "technology"),
        new("Game",            "游戏世界", new[] { "Game", "Video Games" },                           "gaming"),
        new("Fantasy",         "奇幻唯美", new[] { "Fantasy", "Magic" },                              "sky"),
        new("Abstract",        "抽象极简", new[] { "Abstract", "Minimalist", "Geometry" },            "abstract"),
        new("Space",           "星空宇宙", new[] { "Space", "Galaxy", "Universe" },                   "space"),
        new("Vehicles",        "炫酷载具", new[] { "Vehicles", "Cars" },                              "car"),
    };

    // 中文搜索词 -> 常见英文标签映射，提升国内用户搜云端国际壁纸库的命中率
    private static readonly (string Zh, string[] En)[] SearchAliases =
    {
        ("动漫", new[] { "anime", "manga" }),
        ("二次元", new[] { "anime", "girl", "waifu" }),
        ("风景", new[] { "landscape", "nature", "mountain", "valley", "forest" }),
        ("自然", new[] { "nature", "forest", "waterfall", "river", "mountain" }),
        ("海", new[] { "ocean", "sea", "beach", "wave" }),
        ("赛博", new[] { "cyber", "cyberpunk", "neon", "sci-fi", "science fiction" }),
        ("科幻", new[] { "sci-fi", "science fiction", "space", "future", "neon" }),
        ("游戏", new[] { "game", "genshin", "league", "valorant", "elden", "minecraft" }),
        ("奇幻", new[] { "fantasy", "dragon", "magic", "castle" }),
        ("抽象", new[] { "abstract", "fluid", "wave", "minimal" }),
        ("极简", new[] { "minimal", "minimalist", "clean", "simple" }),
        ("星空", new[] { "star", "space", "galaxy", "night", "nebula" }),
        ("宇宙", new[] { "space", "galaxy", "planet", "cosmos" }),
        ("车", new[] { "car", "vehicle", "bmw", "porsche", "gtr", "jdm", "racing" }),
        ("跑车", new[] { "car", "porsche", "lamborghini", "ferrari", "gtr", "jdm" }),
        ("猫", new[] { "cat", "kitten", "neko" }),
        ("雨", new[] { "rain", "rainy", "storm" }),
        ("雪", new[] { "snow", "winter", "ice" }),
        ("城市", new[] { "city", "tokyo", "street", "night", "urban" }),
        ("夜景", new[] { "night", "neon", "city", "moon" }),
        ("樱花", new[] { "sakura", "cherry", "blossom" }),
        ("火", new[] { "fire", "flame", "firewatch" }),
    };

    private sealed class ManifestCacheEntry
    {
        public bool IsVideo { get; set; }
        public string Title { get; set; } = string.Empty;
        public string Author { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string VideoUrl { get; set; } = string.Empty;
    }

    private readonly SemaphoreSlim _catalogLock = new(1, 1);
    private readonly SemaphoreSlim _manifestGate = new(8, 8);
    private readonly SemaphoreSlim _thumbGate = new(6, 6);
    private readonly object _thumbMemLock = new();
    private readonly object _manifestFileLock = new();

    private readonly Dictionary<string, BitmapImage> _thumbMemCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _thumbLru = new();
    private readonly ConcurrentDictionary<string, ManifestCacheEntry> _manifestCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _pageEndCursors = new(StringComparer.OrdinalIgnoreCase);

    private List<WallpaperItem>? _sucroseAllItems;
    private Dictionary<string, int> _sucroseCategoryCounts = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _catalogLoadedUtc = DateTime.MinValue;
    private bool _manifestCacheLoaded;

    private string CatalogCacheFile => Path.Combine(WallpaperDownloadService.Instance.RootFolder, "sucrose_catalog.json");
    private string ManifestCacheFile => Path.Combine(WallpaperDownloadService.Instance.RootFolder, "sucrose_manifests.json");

    private WallpaperCatalogService() { }

    #region 分类与目录查询

    public async Task<IReadOnlyList<WallpaperCategory>> GetCategoriesAsync(CancellationToken ct = default)
    {
        await TryEnsureSucroseCatalogAsync(forceRefresh: false, ct).ConfigureAwait(false);

        int localCount = WallpaperDownloadService.Instance.GetLibraryItems().Count;
        var list = new List<WallpaperCategory>(CategorySpecs.Length + 1);

        foreach (var spec in CategorySpecs)
        {
            int count = 0;
            if (string.IsNullOrEmpty(spec.Id))
            {
                count = _sucroseAllItems?.Count ?? 0;
            }
            else
            {
                foreach (var rk in spec.RemoteKeys)
                {
                    if (_sucroseCategoryCounts.TryGetValue(rk, out int c))
                        count += c;
                }
            }
            list.Add(new WallpaperCategory(spec.Id, spec.DisplayName, count, isLocal: false));
        }

        list.Add(new WallpaperCategory(LocalCategoryId, "本地已下载", localCount, isLocal: true));
        return list;
    }

    /// <summary>
    /// 分页查询云端或本地壁纸目录。自动过滤仅支持可流畅播放的 MP4/WMV/MOV 视频壁纸，
    /// 并同步每条壁纸的本地已下载/当前使用中状态。
    /// </summary>
    public async Task<(IReadOnlyList<WallpaperItem> Items, bool HasMore)> QueryCatalogAsync(
        string categoryId,
        string? keyword = null,
        int page = 1,
        int pageSize = 18,
        CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 6, 48);
        categoryId ??= string.Empty;

        // 1) 本地已下载分类
        if (string.Equals(categoryId, LocalCategoryId, StringComparison.OrdinalIgnoreCase))
        {
            var local = WallpaperDownloadService.Instance.GetLibraryItems();
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                var kw = keyword.Trim();
                local = local
                    .Where(x => x.Title.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                                x.CategoryName.Contains(kw, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
            return (local, false);
        }

        // 2) 主源：Sucrose Store (Soferity CDN)
        bool catalogReady = await TryEnsureSucroseCatalogAsync(forceRefresh: false, ct).ConfigureAwait(false);
        if (catalogReady && _sucroseAllItems != null && _sucroseAllItems.Count > 0)
        {
            var res = await QuerySucrosePageAsync(categoryId, keyword, page, pageSize, ct).ConfigureAwait(false);
            if (res.Items.Count > 0 || !string.IsNullOrWhiteSpace(keyword))
                return res;
        }

        // 3) 备源：Mixkit Free Stock Video（中国大陆直连兜底）
        var fallback = await QueryMixkitFallbackAsync(categoryId, keyword, page, pageSize, ct).ConfigureAwait(false);
        return fallback;
    }

    /// <summary>强制刷新云端目录缓存。</summary>
    public async Task RefreshCatalogAsync(CancellationToken ct = default)
    {
        _pageEndCursors.Clear();
        await TryEnsureSucroseCatalogAsync(forceRefresh: true, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 按需解析单条 Sucrose 壁纸的 SucroseInfo.json，补全真实标题、作者与 MP4 直链。
    /// </summary>
    public async Task<WallpaperItem?> ResolveVideoInfoAsync(WallpaperItem item, CancellationToken ct = default)
    {
        if (item == null) return null;
        if (!string.IsNullOrWhiteSpace(item.VideoUrl)) return item;
        if (string.IsNullOrWhiteSpace(item.ManifestUrl)) return item;

        EnsureManifestCacheLoaded();

        if (_manifestCache.TryGetValue(item.Id, out var cached))
        {
            if (!cached.IsVideo) return null;
            ApplyManifestToItem(item, cached);
            return item;
        }

        await _manifestGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_manifestCache.TryGetValue(item.Id, out cached))
            {
                if (!cached.IsVideo) return null;
                ApplyManifestToItem(item, cached);
                return item;
            }

            using var resp = await WallpaperDownloadService.Instance.SendResilientAsync(
                () => new HttpRequestMessage(HttpMethod.Get, item.ManifestUrl),
                HttpCompletionOption.ResponseContentRead,
                ct,
                perAttemptTimeout: TimeSpan.FromSeconds(8)).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
                return null;

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            int type = 0;
            if (root.TryGetProperty("Type", out var typeEl) && typeEl.ValueKind == JsonValueKind.Number)
                type = typeEl.GetInt32();

            string source = root.TryGetProperty("Source", out var srcEl) && srcEl.ValueKind == JsonValueKind.String
                ? srcEl.GetString() ?? string.Empty
                : string.Empty;

            bool isVideo = type == 3 && WallpaperDownloadService.IsSupportedVideoFileName(source);

            string title = root.TryGetProperty("Title", out var tEl) && tEl.ValueKind == JsonValueKind.String
                ? (tEl.GetString() ?? string.Empty).Trim()
                : string.Empty;
            string author = root.TryGetProperty("Author", out var aEl) && aEl.ValueKind == JsonValueKind.String
                ? (aEl.GetString() ?? string.Empty).Trim()
                : string.Empty;
            string desc = root.TryGetProperty("Description", out var dEl) && dEl.ValueKind == JsonValueKind.String
                ? (dEl.GetString() ?? string.Empty).Trim()
                : string.Empty;

            string videoUrl = string.Empty;
            if (isVideo)
            {
                int slash = item.ManifestUrl.LastIndexOf('/');
                if (slash > 0)
                {
                    string folderBase = item.ManifestUrl[..slash];
                    videoUrl = $"{folderBase}/{EncodePathSegments(source)}";
                }
            }

            var entry = new ManifestCacheEntry
            {
                IsVideo = isVideo && !string.IsNullOrWhiteSpace(videoUrl),
                Title = title,
                Author = author,
                Description = desc,
                VideoUrl = videoUrl
            };

            _manifestCache[item.Id] = entry;

            if (!entry.IsVideo) return null;
            ApplyManifestToItem(item, entry);
            return item;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            _manifestGate.Release();
        }
    }

    #endregion

    #region Sucrose Store 目录解析与分页

    private async Task<bool> TryEnsureSucroseCatalogAsync(bool forceRefresh, CancellationToken ct)
    {
        if (!forceRefresh && _sucroseAllItems != null && (DateTime.UtcNow - _catalogLoadedUtc) < CatalogCacheTtl)
            return true;

        await _catalogLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && _sucroseAllItems != null && (DateTime.UtcNow - _catalogLoadedUtc) < CatalogCacheTtl)
                return true;

            WallpaperDownloadService.Instance.EnsureDirectories();
            EnsureManifestCacheLoaded();

            string? json = null;

            // 先检查磁盘缓存（12 小时有效）
            if (!forceRefresh && File.Exists(CatalogCacheFile))
            {
                try
                {
                    var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(CatalogCacheFile);
                    if (age < CatalogCacheTtl)
                        json = await File.ReadAllTextAsync(CatalogCacheFile, ct).ConfigureAwait(false);
                }
                catch { json = null; }
            }

            // 在线拉取 Store.json
            if (string.IsNullOrWhiteSpace(json))
            {
                try
                {
                    using var resp = await WallpaperDownloadService.Instance.SendResilientAsync(
                        () => new HttpRequestMessage(HttpMethod.Get, SucroseCatalogUrl),
                        HttpCompletionOption.ResponseContentRead,
                        ct,
                        perAttemptTimeout: TimeSpan.FromSeconds(15)).ConfigureAwait(false);

                    if (resp.IsSuccessStatusCode)
                    {
                        json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                        try
                        {
                            var tmp = CatalogCacheFile + ".tmp";
                            await File.WriteAllTextAsync(tmp, json, new UTF8Encoding(false), ct).ConfigureAwait(false);
                            File.Move(tmp, CatalogCacheFile, overwrite: true);
                        }
                        catch { }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // 在线拉取失败时若存在过期磁盘缓存，仍兜底使用
                    if (File.Exists(CatalogCacheFile))
                    {
                        try { json = await File.ReadAllTextAsync(CatalogCacheFile, ct).ConfigureAwait(false); }
                        catch { }
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(json))
                return _sucroseAllItems != null && _sucroseAllItems.Count > 0;

            ParseSucroseCatalog(json);
            _catalogLoadedUtc = DateTime.UtcNow;
            return _sucroseAllItems != null && _sucroseAllItems.Count > 0;
        }
        finally
        {
            _catalogLock.Release();
        }
    }

    private void ParseSucroseCatalog(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("Categories", out var categoriesEl) ||
            categoriesEl.ValueKind != JsonValueKind.Object)
            return;

        var items = new List<WallpaperItem>(3200);
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var catProp in categoriesEl.EnumerateObject())
        {
            string catKey = catProp.Name;
            if (!catProp.Value.TryGetProperty("Wallpapers", out var wpObj) ||
                wpObj.ValueKind != JsonValueKind.Object)
                continue;

            int validInCat = 0;
            string displayCat = ResolveCategoryDisplayName(catKey);

            foreach (var wpProp in wpObj.EnumerateObject())
            {
                string folderName = wpProp.Name;
                var val = wpProp.Value;
                if (val.ValueKind != JsonValueKind.Object) continue;

                // 过滤成人内容
                if (val.TryGetProperty("Adult", out var adultEl) &&
                    adultEl.ValueKind == JsonValueKind.True)
                    continue;

                string source = val.TryGetProperty("Source", out var srcEl) && srcEl.ValueKind == JsonValueKind.String
                    ? srcEl.GetString() ?? $"src/{catKey}"
                    : $"src/{catKey}";

                string cover = val.TryGetProperty("Cover", out var covEl) && covEl.ValueKind == JsonValueKind.String
                    ? covEl.GetString() ?? "thumbnail.jpg"
                    : "thumbnail.jpg";

                string encodedSource = EncodePathSegments(source);
                string encodedFolder = Uri.EscapeDataString(folderName);
                string folderBase = $"{SucroseBaseUrl}/{encodedSource}/{encodedFolder}";
                string thumbUrl = $"{folderBase}/{EncodePathSegments(cover)}";
                string manifestUrl = $"{folderBase}/SucroseInfo.json";

                string id = $"sucrose_{WallpaperDownloadService.SanitizeFileName(catKey)}_{WallpaperDownloadService.ComputeShortHash(source + "/" + folderName)}";
                string cleanTitle = TrailingIndexRegex.Replace(folderName, string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(cleanTitle)) cleanTitle = folderName;

                items.Add(new WallpaperItem
                {
                    Id = id,
                    Title = cleanTitle,
                    Category = catKey,
                    CategoryName = displayCat,
                    ThumbnailUrl = thumbUrl,
                    ManifestUrl = manifestUrl,
                    SourceType = "sucrose",
                    MediaKind = WallpaperMediaKind.Video,
                    Resolution = "MP4 动态"
                });

                validInCat++;
            }

            counts[catKey] = validInCat;
        }

        _sucroseAllItems = items;
        _sucroseCategoryCounts = counts;
    }

    private async Task<(IReadOnlyList<WallpaperItem> Items, bool HasMore)> QuerySucrosePageAsync(
        string categoryId,
        string? keyword,
        int page,
        int pageSize,
        CancellationToken ct)
    {
        var pool = BuildSucrosePool(categoryId, keyword);
        if (pool.Count == 0)
            return (Array.Empty<WallpaperItem>(), false);

        string queryPrefix = $"{categoryId}|{keyword?.Trim() ?? string.Empty}|{pageSize}|";
        int startIndex = 0;
        if (page > 1)
        {
            startIndex = _pageEndCursors.TryGetValue(queryPrefix + (page - 1), out int prevCursor)
                ? prevCursor
                : (page - 1) * pageSize;
        }
        if (startIndex >= pool.Count)
            return (Array.Empty<WallpaperItem>(), false);

        var verified = new List<WallpaperItem>(pageSize);
        int cursor = startIndex;
        int maxScan = Math.Min(pool.Count, startIndex + pageSize * 4);
        bool manifestCacheDirty = false;

        while (verified.Count < pageSize && cursor < maxScan)
        {
            ct.ThrowIfCancellationRequested();

            int need = pageSize - verified.Count;
            int batchCount = Math.Min(Math.Max(need + 4, 8), maxScan - cursor);
            var batch = new List<WallpaperItem>(batchCount);

            for (int i = 0; i < batchCount; i++)
            {
                var candidate = pool[cursor++].Clone();
                // 如果已经缓存判定为非视频（如 HTML），直接跳过不发请求
                if (_manifestCache.TryGetValue(candidate.Id, out var cached))
                {
                    if (!cached.IsVideo) continue;
                    ApplyManifestToItem(candidate, cached);
                    verified.Add(candidate);
                    if (verified.Count >= pageSize) break;
                    continue;
                }
                batch.Add(candidate);
            }

            if (verified.Count >= pageSize) break;
            if (batch.Count == 0) continue;

            var tasks = batch.Select(item => ResolveVideoInfoAsync(item, ct)).ToArray();
            var resolved = await Task.WhenAll(tasks).ConfigureAwait(false);
            manifestCacheDirty = true;

            foreach (var r in resolved)
            {
                if (r == null) continue;
                verified.Add(r);
                if (verified.Count >= pageSize) break;
            }
        }

        _pageEndCursors[queryPrefix + page] = cursor;

        if (manifestCacheDirty)
            SaveManifestCacheAsync();

        HydrateRuntimeState(verified);
        bool hasMore = cursor < pool.Count;
        return (verified, hasMore);
    }

    private List<WallpaperItem> BuildSucrosePool(string categoryId, string? keyword)
    {
        var all = _sucroseAllItems;
        if (all == null || all.Count == 0)
            return new List<WallpaperItem>();

        List<WallpaperItem> filtered;

        if (string.IsNullOrWhiteSpace(categoryId))
        {
            // 「精选推荐」：按热门分类轮询交错排列，首页即呈现多元精品动态壁纸
            var featuredKeys = new[] { "Anime", "Landscape", "Science Fiction", "Abstract", "Game", "Space", "Fantasy", "Vehicles", "Nature" };
            var buckets = featuredKeys
                .Select(k => all.Where(x => string.Equals(x.Category, k, StringComparison.OrdinalIgnoreCase)).ToList())
                .Where(b => b.Count > 0)
                .ToList();

            filtered = new List<WallpaperItem>(all.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int maxLen = buckets.Count > 0 ? buckets.Max(b => b.Count) : 0;

            for (int i = 0; i < maxLen; i++)
            {
                foreach (var bucket in buckets)
                {
                    if (i < bucket.Count && seen.Add(bucket[i].Id))
                        filtered.Add(bucket[i]);
                }
            }

            // 其余分类附在后面，保持全部 3200+ 可搜索/翻页
            foreach (var item in all)
            {
                if (seen.Add(item.Id))
                    filtered.Add(item);
            }
        }
        else
        {
            var spec = CategorySpecs.FirstOrDefault(s => string.Equals(s.Id, categoryId, StringComparison.OrdinalIgnoreCase));
            var keys = spec != null && spec.RemoteKeys.Length > 0
                ? new HashSet<string>(spec.RemoteKeys, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(new[] { categoryId }, StringComparer.OrdinalIgnoreCase);

            filtered = all.Where(x => keys.Contains(x.Category)).ToList();
        }

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var terms = ExpandSearchTerms(keyword.Trim());
            filtered = filtered.Where(item =>
            {
                foreach (var term in terms)
                {
                    if (item.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                        item.Category.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                        item.CategoryName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                        item.Author.Contains(term, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            }).ToList();
        }

        return filtered;
    }

    private static List<string> ExpandSearchTerms(string keyword)
    {
        var terms = new List<string> { keyword };
        foreach (var (zh, enList) in SearchAliases)
        {
            if (keyword.Contains(zh, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var en in enList)
                    terms.Add(en);
            }
        }
        return terms;
    }

    private static string ResolveCategoryDisplayName(string remoteKey)
    {
        foreach (var spec in CategorySpecs)
        {
            if (spec.RemoteKeys.Any(k => string.Equals(k, remoteKey, StringComparison.OrdinalIgnoreCase)))
                return spec.DisplayName;
        }
        return remoteKey;
    }

    private static void ApplyManifestToItem(WallpaperItem item, ManifestCacheEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.Title)) item.Title = entry.Title;
        if (!string.IsNullOrWhiteSpace(entry.Author)) item.Author = entry.Author;
        if (!string.IsNullOrWhiteSpace(entry.Description)) item.Description = entry.Description;
        if (!string.IsNullOrWhiteSpace(entry.VideoUrl)) item.VideoUrl = entry.VideoUrl;
    }

    #endregion

    #region 备源：Mixkit Free Stock Video

    private async Task<(IReadOnlyList<WallpaperItem> Items, bool HasMore)> QueryMixkitFallbackAsync(
        string categoryId,
        string? keyword,
        int page,
        int pageSize,
        CancellationToken ct)
    {
        var spec = CategorySpecs.FirstOrDefault(s => string.Equals(s.Id, categoryId, StringComparison.OrdinalIgnoreCase));
        string slug = !string.IsNullOrWhiteSpace(keyword)
            ? Uri.EscapeDataString(ExpandSearchTerms(keyword.Trim()).Last())
            : (spec?.MixkitSlug ?? "wallpaper");

        string url = $"https://mixkit.co/free-stock-video/{slug}/?page={page}";
        var items = new List<WallpaperItem>();

        try
        {
            using var resp = await WallpaperDownloadService.Instance.SendResilientAsync(
                () => new HttpRequestMessage(HttpMethod.Get, url),
                HttpCompletionOption.ResponseContentRead,
                ct,
                perAttemptTimeout: TimeSpan.FromSeconds(12)).ConfigureAwait(false);

            if (resp.IsSuccessStatusCode)
            {
                var html = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (Match m in MixkitVideoRegex.Matches(html))
                {
                    string vid = m.Groups[1].Value;
                    if (!seen.Add(vid)) continue;

                    items.Add(new WallpaperItem
                    {
                        Id = $"mixkit_{vid}",
                        Title = $"{(spec?.DisplayName ?? "精选动态")} #{vid}",
                        Author = "Mixkit",
                        Category = categoryId,
                        CategoryName = spec?.DisplayName ?? "精选推荐",
                        ThumbnailUrl = $"https://assets.mixkit.co/videos/{vid}/{vid}-thumb-360-0.jpg",
                        VideoUrl = $"https://assets.mixkit.co/videos/{vid}/{vid}-720.mp4",
                        SourceType = "mixkit",
                        MediaKind = WallpaperMediaKind.Video,
                        Resolution = "720P MP4"
                    });

                    if (items.Count >= pageSize) break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch { }

        HydrateRuntimeState(items);
        return (items, items.Count >= 10);
    }

    #endregion

    #region 缩略图异步磁盘缓存（内存安全冻结 BitmapImage）

    public async Task<BitmapImage?> GetThumbnailAsync(WallpaperItem item, CancellationToken ct = default)
    {
        if (item == null) return null;

        // 1) 本地已有缩略图或本地图片壁纸
        string? localImg = !string.IsNullOrWhiteSpace(item.LocalThumbnailPath) && File.Exists(item.LocalThumbnailPath)
            ? item.LocalThumbnailPath
            : (item.MediaKind == WallpaperMediaKind.Image && !string.IsNullOrWhiteSpace(item.LocalFilePath) && File.Exists(item.LocalFilePath)
                ? item.LocalFilePath
                : null);

        if (!string.IsNullOrWhiteSpace(localImg))
        {
            return await LoadBitmapCachedAsync(localImg, localImg, ct).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(item.ThumbnailUrl))
            return null;

        string memKey = item.ThumbnailUrl;
        if (TryGetMemoryThumb(memKey, out var cachedBmp))
            return cachedBmp;

        string diskPath = WallpaperDownloadService.Instance.GetThumbCachePath(item.Id, item.ThumbnailUrl);
        if (File.Exists(diskPath))
        {
            return await LoadBitmapCachedAsync(memKey, diskPath, ct).ConfigureAwait(false);
        }

        await _thumbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (TryGetMemoryThumb(memKey, out cachedBmp))
                return cachedBmp;

            if (!File.Exists(diskPath))
            {
                using var resp = await WallpaperDownloadService.Instance.SendResilientAsync(
                    () => new HttpRequestMessage(HttpMethod.Get, item.ThumbnailUrl),
                    HttpCompletionOption.ResponseContentRead,
                    ct,
                    perAttemptTimeout: TimeSpan.FromSeconds(12)).ConfigureAwait(false);

                if (!resp.IsSuccessStatusCode)
                    return null;

                var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                if (bytes.Length < 128) return null;

                try
                {
                    var tmp = diskPath + ".tmp";
                    await File.WriteAllBytesAsync(tmp, bytes, ct).ConfigureAwait(false);
                    File.Move(tmp, diskPath, overwrite: true);
                }
                catch { }

                var bmp = DecodeFrozenThumbnail(bytes);
                if (bmp != null)
                {
                    PutMemoryThumb(memKey, bmp);
                    item.LocalThumbnailPath = diskPath;
                }
                return bmp;
            }

            return await LoadBitmapCachedAsync(memKey, diskPath, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            _thumbGate.Release();
        }
    }

    public void ClearMemoryThumbnailCache()
    {
        lock (_thumbMemLock)
        {
            _thumbMemCache.Clear();
            _thumbLru.Clear();
        }
    }

    private async Task<BitmapImage?> LoadBitmapCachedAsync(string memKey, string filePath, CancellationToken ct)
    {
        if (TryGetMemoryThumb(memKey, out var existing))
            return existing;

        try
        {
            var bytes = await File.ReadAllBytesAsync(filePath, ct).ConfigureAwait(false);
            var bmp = DecodeFrozenThumbnail(bytes);
            if (bmp != null)
                PutMemoryThumb(memKey, bmp);
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static BitmapImage? DecodeFrozenThumbnail(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.DecodePixelWidth = 320;
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private bool TryGetMemoryThumb(string key, out BitmapImage? bmp)
    {
        lock (_thumbMemLock)
        {
            if (_thumbMemCache.TryGetValue(key, out bmp))
                return true;
            bmp = null;
            return false;
        }
    }

    private void PutMemoryThumb(string key, BitmapImage bmp)
    {
        lock (_thumbMemLock)
        {
            if (_thumbMemCache.ContainsKey(key))
            {
                _thumbMemCache[key] = bmp;
                return;
            }

            while (_thumbMemCache.Count >= MaxMemoryThumbnails && _thumbLru.First != null)
            {
                var oldest = _thumbLru.First.Value;
                _thumbLru.RemoveFirst();
                _thumbMemCache.Remove(oldest);
            }

            _thumbMemCache[key] = bmp;
            _thumbLru.AddLast(key);
        }
    }

    #endregion

    #region 本地壁纸库代理入口

    public IReadOnlyList<WallpaperItem> GetDownloadedWallpapers()
    {
        return WallpaperDownloadService.Instance.GetLibraryItems();
    }

    public Task<WallpaperItem?> ImportLocalWallpaperAsync(string sourceFilePath)
    {
        return Task.Run(() => WallpaperDownloadService.Instance.ImportLocalFile(sourceFilePath));
    }

    public bool DeleteLocalWallpaper(string id)
    {
        return WallpaperDownloadService.Instance.DeleteLocalWallpaper(id);
    }

    public void OpenCacheFolder()
    {
        WallpaperDownloadService.Instance.OpenCacheFolder();
    }

    #endregion

    #region 运行时状态同步与持久化缓存

    private static void HydrateRuntimeState(List<WallpaperItem> items)
    {
        var lib = WallpaperDownloadService.Instance.GetLibraryItems()
            .ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
        string? activeId = WallpaperEngineService.Instance.CurrentWallpaperId;

        foreach (var item in items)
        {
            if (lib.TryGetValue(item.Id, out var local))
            {
                item.LocalFilePath = local.LocalFilePath;
                item.FileSizeBytes = local.FileSizeBytes;
                item.DownloadedAt = local.DownloadedAt;
                if (string.IsNullOrWhiteSpace(item.LocalThumbnailPath))
                    item.LocalThumbnailPath = local.LocalThumbnailPath;
            }
            item.IsActive = !string.IsNullOrWhiteSpace(activeId) &&
                            string.Equals(item.Id, activeId, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void EnsureManifestCacheLoaded()
    {
        if (_manifestCacheLoaded) return;
        lock (_manifestFileLock)
        {
            if (_manifestCacheLoaded) return;
            _manifestCacheLoaded = true;
            try
            {
                if (File.Exists(ManifestCacheFile))
                {
                    var json = File.ReadAllText(ManifestCacheFile, Encoding.UTF8);
                    var dict = JsonSerializer.Deserialize<Dictionary<string, ManifestCacheEntry>>(json, JsonOpts);
                    if (dict != null)
                    {
                        foreach (var kv in dict)
                            _manifestCache[kv.Key] = kv.Value;
                    }
                }
            }
            catch { }
        }
    }

    private void SaveManifestCacheAsync()
    {
        _ = Task.Run(() =>
        {
            lock (_manifestFileLock)
            {
                try
                {
                    WallpaperDownloadService.Instance.EnsureDirectories();
                    var snapshot = _manifestCache.ToDictionary(kv => kv.Key, kv => kv.Value);
                    var tmp = ManifestCacheFile + ".tmp";
                    File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot, JsonOpts), new UTF8Encoding(false));
                    File.Move(tmp, ManifestCacheFile, overwrite: true);
                }
                catch { }
            }
        });
    }

    private static string EncodePathSegments(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return string.Join('/', parts.Select(Uri.EscapeDataString));
    }

    #endregion
}
