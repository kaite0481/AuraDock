using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AuraDock.Services;

public sealed class AppReleaseInfo
{
    public required string TagName { get; init; }
    public required Version Version { get; init; }
    public string Title { get; init; } = "";
    public string Notes { get; init; } = "";
    public DateTime? PublishedAtUtc { get; init; }
    public string HtmlUrl { get; init; } = "https://github.com/kaite0481/AuraDock/releases";
    public string AssetName { get; init; } = "";
    public string AssetUrl { get; init; } = "";
    public long AssetSize { get; init; }
    public string? AssetSha256 { get; init; }
}

public sealed record UpdateDownloadProgress(
    long BytesReceived,
    long TotalBytes,
    double SpeedBytesPerSec,
    string RouteLabel,
    double Ratio);

public sealed record UpdateCheckResult(
    bool Success,
    bool HasUpdate,
    AppReleaseInfo? Latest,
    string? ErrorMessage);

/// <summary>
/// 应用内 GitHub 自动检测与无感更新服务：
/// 支持直连 → 系统代理 → 国内加速镜像多路由回落；下载后校验 PE 头与 SHA-256，
/// 通过 --auto-update 自动拉起新版安装器覆盖升级并保留全部用户配置。
/// </summary>
public sealed class UpdateService
{
    public static UpdateService Instance { get; } = new();

    private const string RepoOwner = "kaite0481";
    private const string RepoName = "AuraDock";
    private const string ReleasesApiUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
    public const string ReleasesPageUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases";
    public const string IssuesPageUrl = $"https://github.com/{RepoOwner}/{RepoName}/issues";

    private static readonly string[] ChinaMirrors =
    {
        "https://ghfast.top/",
        "https://gh-proxy.com/"
    };

    private readonly HttpClient _directHttp;
    private readonly HttpClient _proxyHttp;
    private int _checking;

    public Version CurrentVersion { get; }
    public AppReleaseInfo? LatestRelease { get; private set; }
    public bool HasUpdate => LatestRelease != null && LatestRelease.Version > CurrentVersion;
    public DateTime? LastCheckedUtc { get; private set; }

    public event Action? UpdateStateChanged;

    private UpdateService()
    {
        var v = Assembly.GetExecutingAssembly().GetName().Version;
        CurrentVersion = v != null ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : new Version(4, 6, 0);

        _directHttp = CreateHttpClient(useSystemProxy: false, TimeSpan.FromSeconds(12));
        _proxyHttp = CreateHttpClient(useSystemProxy: true, TimeSpan.FromSeconds(12));
    }

    private static HttpClient CreateHttpClient(bool useSystemProxy, TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = useSystemProxy,
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ConnectTimeout = TimeSpan.FromSeconds(7),
            PooledConnectionLifetime = TimeSpan.FromMinutes(3)
        };
        if (useSystemProxy)
            handler.Proxy = WebRequest.DefaultWebProxy;

        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("AuraDock", CurrentVersionStringSafe()));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    private static string CurrentVersionStringSafe()
    {
        var v = Assembly.GetExecutingAssembly().GetName().Version;
        return v != null ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "4.6.0";
    }

    private static bool HasSystemProxy()
    {
        try
        {
            var proxy = WebRequest.DefaultWebProxy;
            if (proxy == null) return false;
            var uri = new Uri("https://api.github.com/");
            var resolved = proxy.GetProxy(uri);
            return resolved != null && !resolved.Equals(uri);
        }
        catch { return false; }
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _checking, 1) == 1)
        {
            return new UpdateCheckResult(
                Success: LatestRelease != null,
                HasUpdate: HasUpdate,
                Latest: LatestRelease,
                ErrorMessage: null);
        }

        try
        {
            var candidates = new List<(string Label, HttpClient Client, string Url)>
            {
                ("GitHub 直连", _directHttp, ReleasesApiUrl)
            };
            if (HasSystemProxy())
                candidates.Add(("系统代理", _proxyHttp, ReleasesApiUrl));

            string? lastErr = null;
            foreach (var c in candidates)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, c.Url);
                    using var resp = await c.Client.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
                    if (!resp.IsSuccessStatusCode)
                    {
                        lastErr = $"{c.Label} 返回 {(int)resp.StatusCode}";
                        continue;
                    }

                    string json = await resp.Content.ReadAsStringAsync(ct);
                    var info = ParseReleaseJson(json);
                    if (info == null)
                    {
                        lastErr = "发布信息解析失败";
                        continue;
                    }

                    LatestRelease = info;
                    LastCheckedUtc = DateTime.UtcNow;
                    UpdateStateChanged?.Invoke();
                    return new UpdateCheckResult(true, info.Version > CurrentVersion, info, null);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastErr = $"{c.Label}：{ex.Message}";
                }
            }

            // 回落：尝试读取 Releases 最新跳转 Tag（应对国内 API 限流）
            var fallbackInfo = await TryResolveTagViaRedirectAsync(ct);
            if (fallbackInfo != null)
            {
                LatestRelease = fallbackInfo;
                LastCheckedUtc = DateTime.UtcNow;
                UpdateStateChanged?.Invoke();
                return new UpdateCheckResult(true, fallbackInfo.Version > CurrentVersion, fallbackInfo, null);
            }

            return new UpdateCheckResult(false, false, LatestRelease, lastErr ?? "无法连接 GitHub 更新服务器");
        }
        finally
        {
            Interlocked.Exchange(ref _checking, 0);
        }
    }

    private async Task<AppReleaseInfo?> TryResolveTagViaRedirectAsync(CancellationToken ct)
    {
        var proxyModes = new List<bool> { false };
        if (HasSystemProxy()) proxyModes.Add(true);

        foreach (var useProxy in proxyModes)
        {
            try
            {
                using var handler = new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    UseProxy = useProxy,
                    ConnectTimeout = TimeSpan.FromSeconds(6)
                };
                if (useProxy) handler.Proxy = WebRequest.DefaultWebProxy;
                using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
                http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("AuraDock", CurrentVersionStringSafe()));
                using var resp = await http.GetAsync($"{ReleasesPageUrl}/latest", ct);
                var loc = resp.Headers.Location?.ToString();
                if (string.IsNullOrWhiteSpace(loc)) continue;

                var m = Regex.Match(loc, @"/tag/(v?\d+\.\d+\.\d+)", RegexOptions.IgnoreCase);
                if (!m.Success) continue;

                string tag = m.Groups[1].Value;
                if (!TryParseVersion(tag, out var ver)) continue;
                string assetName = $"AuraDockSetup_{tag}.exe";
                return new AppReleaseInfo
                {
                    TagName = tag,
                    Version = ver,
                    Title = $"AuraDock {tag}",
                    Notes = "已通过快速通道检测到新版本。点击「立即下载并更新」即可自动覆盖升级。",
                    HtmlUrl = $"{ReleasesPageUrl}/tag/{tag}",
                    AssetName = assetName,
                    AssetUrl = $"{ReleasesPageUrl}/download/{tag}/{assetName}"
                };
            }
            catch { }
        }
        return null;
    }

    public static AppReleaseInfo? ParseReleaseJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string tag = root.TryGetProperty("tag_name", out var tg) ? tg.GetString() ?? "" : "";
            if (!TryParseVersion(tag, out var ver)) return null;

            string title = root.TryGetProperty("name", out var nm) ? nm.GetString() ?? $"AuraDock {tag}" : $"AuraDock {tag}";
            string notes = root.TryGetProperty("body", out var bd) ? bd.GetString() ?? "" : "";
            string htmlUrl = root.TryGetProperty("html_url", out var hu) ? hu.GetString() ?? ReleasesPageUrl : ReleasesPageUrl;

            DateTime? published = null;
            if (root.TryGetProperty("published_at", out var pa) &&
                DateTime.TryParse(pa.GetString(), out var dt))
            {
                published = dt.ToUniversalTime();
            }

            string assetName = "";
            string assetUrl = "";
            long assetSize = 0;
            string? sha256 = null;

            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assets.EnumerateArray())
                {
                    string name = a.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "";
                    if (!name.StartsWith("AuraDockSetup", StringComparison.OrdinalIgnoreCase) ||
                        !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        continue;

                    assetName = name;
                    assetUrl = a.TryGetProperty("browser_download_url", out var au) ? au.GetString() ?? "" : "";
                    assetSize = a.TryGetProperty("size", out var sz) ? sz.GetInt64() : 0;
                    if (a.TryGetProperty("digest", out var dg))
                    {
                        var ds = dg.GetString();
                        if (!string.IsNullOrEmpty(ds) && ds.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                            sha256 = ds.Substring(7).Trim().ToLowerInvariant();
                    }
                    break;
                }
            }

            return new AppReleaseInfo
            {
                TagName = tag,
                Version = ver,
                Title = title,
                Notes = notes,
                PublishedAtUtc = published,
                HtmlUrl = htmlUrl,
                AssetName = assetName,
                AssetUrl = assetUrl,
                AssetSize = assetSize,
                AssetSha256 = sha256
            };
        }
        catch { return null; }
    }

    public static bool TryParseVersion(string tag, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(tag)) return false;
        string cleaned = tag.Trim().TrimStart('v', 'V');
        var m = Regex.Match(cleaned, @"^(\d+)\.(\d+)(?:\.(\d+))?");
        if (!m.Success) return false;
        int major = int.Parse(m.Groups[1].Value);
        int minor = int.Parse(m.Groups[2].Value);
        int patch = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0;
        version = new Version(major, minor, patch);
        return true;
    }

    public async Task<(bool Ok, string? InstallerPath, string? Error)> DownloadInstallerAsync(
        AppReleaseInfo info,
        IProgress<UpdateDownloadProgress> progress,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(info.AssetUrl))
            return (false, null, "该版本未提供可执行安装包。");

        var routes = new List<(string Label, bool UseProxy, string Url)>();
        foreach (var mirror in ChinaMirrors)
            routes.Add(("国内加速镜像", false, mirror + info.AssetUrl));
        if (HasSystemProxy())
            routes.Add(("系统代理", true, info.AssetUrl));
        routes.Add(("GitHub 直连", false, info.AssetUrl));

        string fileName = string.IsNullOrWhiteSpace(info.AssetName)
            ? $"AuraDockSetup_{info.TagName}.exe"
            : info.AssetName;
        string targetPath = Path.Combine(Path.GetTempPath(), fileName);
        string partPath = targetPath + ".part";
        string? lastErr = null;

        foreach (var route in routes)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var dlClient = CreateHttpClient(route.UseProxy, TimeSpan.FromMinutes(3));
                using var resp = await dlClient.GetAsync(route.Url, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    lastErr = $"{route.Label} 返回 {(int)resp.StatusCode}";
                    continue;
                }

                long total = resp.Content.Headers.ContentLength ?? info.AssetSize;
                if (File.Exists(partPath)) File.Delete(partPath);

                await using (var net = await resp.Content.ReadAsStreamAsync(ct))
                await using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                {
                    var buffer = new byte[65536];
                    long received = 0;
                    var sw = Stopwatch.StartNew();
                    var lastTick = TimeSpan.Zero;

                    while (true)
                    {
                        int read = await net.ReadAsync(buffer, ct);
                        if (read <= 0) break;
                        await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                        received += read;

                        if (sw.Elapsed - lastTick >= TimeSpan.FromMilliseconds(90) || (total > 0 && received == total))
                        {
                            lastTick = sw.Elapsed;
                            double speed = received / Math.Max(0.15, sw.Elapsed.TotalSeconds);
                            double ratio = total > 0 ? Math.Clamp(received / (double)total, 0, 1) : 0;
                            progress.Report(new UpdateDownloadProgress(received, total, speed, route.Label, ratio));
                        }
                    }
                }

                var fi = new FileInfo(partPath);
                if (!fi.Exists || fi.Length < 1_000_000)
                {
                    lastErr = $"{route.Label} 下载文件过小，已自动切换下一线路";
                    continue;
                }

                // 校验 PE MZ 文件头
                byte[] header = new byte[2];
                await using (var hs = File.OpenRead(partPath))
                {
                    if (await hs.ReadAsync(header, ct) != 2 || header[0] != (byte)'M' || header[1] != (byte)'Z')
                    {
                        lastErr = $"{route.Label} 返回非有效安装程序";
                        continue;
                    }
                }

                // 校验 SHA-256（若 GitHub Release API 提供了摘要）
                if (!string.IsNullOrWhiteSpace(info.AssetSha256))
                {
                    string actualHash;
                    await using (var hs = File.OpenRead(partPath))
                    {
                        byte[] digest = await SHA256.HashDataAsync(hs, ct);
                        actualHash = Convert.ToHexString(digest).ToLowerInvariant();
                    }
                    if (!string.Equals(actualHash, info.AssetSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        lastErr = "安装包 SHA-256 校验未通过，已自动切换线路重试";
                        continue;
                    }
                }

                if (File.Exists(targetPath)) File.Delete(targetPath);
                File.Move(partPath, targetPath);
                return (true, targetPath, null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
                throw;
            }
            catch (Exception ex)
            {
                lastErr = $"{route.Label}：{ex.Message}";
            }
        }

        try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
        return (false, null, lastErr ?? "所有下载线路均不可用，请稍后重试或前往 GitHub 手动下载。");
    }

    public bool LaunchInstallerAndExit(string installerPath)
    {
        try
        {
            if (!File.Exists(installerPath)) return false;
            Process.Start(new ProcessStartInfo
            {
                FileName = installerPath,
                Arguments = "--auto-update",
                UseShellExecute = true
            });
            App.Current?.Dispatcher.BeginInvoke(new Action(() => App.Current.ExitApp()));
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string FormatReleaseNotes(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "• 包含最新功能改进与稳定性优化。";

        var lines = raw.Replace("\r\n", "\n").Split('\n');
        var cleaned = new List<string>();
        foreach (var line in lines)
        {
            string s = line.Trim();
            if (s == "---" || s.StartsWith("**Full Changelog**", StringComparison.OrdinalIgnoreCase))
                continue;
            s = Regex.Replace(s, @"^#{1,4}\s*", "");
            s = s.Replace("**", "").Replace("`", "");
            if (s.StartsWith("- ")) s = "• " + s.Substring(2);
            cleaned.Add(s);
        }

        string text = string.Join("\n", cleaned);
        text = Regex.Replace(text, @"\n{3,}", "\n\n").Trim();
        return string.IsNullOrWhiteSpace(text) ? "• 包含最新功能改进与稳定性优化。" : text;
    }
}
