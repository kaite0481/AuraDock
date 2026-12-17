param(
    [string]$OutputDir = ".\cn_wallpapers_pack",
    [string]$PublicBaseUrl = "https://your-cdn.example.com/auradock-wallpapers",
    [int]$Count = 30,
    [int]$MaxSizeMB = 35,
    [string[]]$Categories = @("Anime", "Landscape", "Science Fiction", "Abstract", "Space", "Game", "Fantasy", "Vehicles"),
    [string]$Proxy = ""
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Net.Http

[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
[Net.ServicePointManager]::DefaultConnectionLimit = 16

$sucroseBase = "https://sucrose.soferity.com/Store"
$storeUrl = "$sucroseBase/src/Store.json"
$maxBytes = [int64]$MaxSizeMB * 1024L * 1024L
$publicBaseTrimmed = $PublicBaseUrl.Trim().TrimEnd('/')

$categoryNameMap = @{
    "Anime"           = "动漫二次元"
    "Landscape"       = "自然风景"
    "Nature"          = "自然风景"
    "Science Fiction" = "赛博科幻"
    "Cyberpunk"       = "赛博科幻"
    "Game"            = "游戏世界"
    "Fantasy"         = "奇幻唯美"
    "Abstract"        = "抽象极简"
    "Minimalist"      = "抽象极简"
    "Space"           = "星空宇宙"
    "Galaxy"          = "星空宇宙"
    "Vehicles"        = "炫酷载具"
    "Cars"            = "炫酷载具"
}

$handler = New-Object System.Net.Http.HttpClientHandler
$handler.AllowAutoRedirect = $true
$handler.AutomaticDecompression = [System.Net.DecompressionMethods]::GZip -bor [System.Net.DecompressionMethods]::Deflate
if (-not [string]::IsNullOrWhiteSpace($Proxy)) {
    $handler.UseProxy = $true
    $handler.Proxy = New-Object System.Net.WebProxy($Proxy.Trim())
} else {
    $handler.UseProxy = $false
}

$http = New-Object System.Net.Http.HttpClient($handler)
$http.Timeout = [TimeSpan]::FromSeconds(45)
[void]$http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 AuraDockSync/1.0")

Add-Type -TypeDefinition @"
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

public static class AuraSyncRangeHelper
{
    public static long ProbeTotalBytes(HttpClient client, string url)
    {
        using (var req = new HttpRequestMessage(HttpMethod.Get, url))
        {
            req.Version = HttpVersion.Version11;
            req.Headers.Range = new RangeHeaderValue(0, 0);
            using (var resp = client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
            {
                if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.PartialContent)
                    return -1;
                if (resp.StatusCode == HttpStatusCode.PartialContent && resp.Content.Headers.ContentRange != null)
                {
                    if (resp.Content.Headers.ContentRange.Length.HasValue)
                        return resp.Content.Headers.ContentRange.Length.Value;
                    var m = Regex.Match(resp.Content.Headers.ContentRange.ToString(), @"/(\d+)");
                    long parsed;
                    if (m.Success && long.TryParse(m.Groups[1].Value, out parsed))
                        return parsed;
                }
                return resp.Content.Headers.ContentLength.HasValue ? resp.Content.Headers.ContentLength.Value : -1;
            }
        }
    }

    public static void DownloadParallel(HttpClient client, string url, string destPath, long totalBytes, int threads)
    {
        string tmp = destPath + ".pdl";
        if (File.Exists(tmp)) File.Delete(tmp);
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
        {
            fs.SetLength(totalBytes);
        }

        int n = Math.Max(1, Math.Min(threads, (int)Math.Max(1, totalBytes / (512L * 1024))));
        long chunk = totalBytes / n;
        Task[] tasks = new Task[n];

        for (int i = 0; i < n; i++)
        {
            long start = i * chunk;
            long end = (i == n - 1) ? (totalBytes - 1) : ((i + 1) * chunk - 1);
            tasks[i] = Task.Run(async () =>
            {
                using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    req.Version = HttpVersion.Version11;
                    req.Headers.Range = new RangeHeaderValue(start, end);
                    using (var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
                    {
                        resp.EnsureSuccessStatusCode();
                        using (var remote = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var fs = new FileStream(tmp, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 65536, true))
                        {
                            fs.Seek(start, SeekOrigin.Begin);
                            byte[] buf = new byte[65536];
                            long left = end - start + 1;
                            while (left > 0)
                            {
                                int read = await remote.ReadAsync(buf, 0, (int)Math.Min(buf.Length, left)).ConfigureAwait(false);
                                if (read <= 0) break;
                                await fs.WriteAsync(buf, 0, read).ConfigureAwait(false);
                                left -= read;
                            }
                            if (left > 0) throw new EndOfStreamException("Segment incomplete");
                        }
                    }
                }
            });
        }

        try
        {
            Task.WaitAll(tasks);
            if (File.Exists(destPath)) File.Delete(destPath);
            File.Move(tmp, destPath);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }
}
"@ -ReferencedAssemblies "System.Net.Http"

function Encode-PathSegments([string]$path) {
    if ([string]::IsNullOrWhiteSpace($path)) { return "" }
    $parts = $path.Split('/', [StringSplitOptions]::RemoveEmptyEntries)
    return ($parts | ForEach-Object { [Uri]::EscapeDataString($_) }) -join '/'
}

function Get-ShortHash([string]$text) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($text)
        $hash = $sha.ComputeHash($bytes)
        return ([BitConverter]::ToString($hash).Replace("-", "").Substring(0, 10)).ToLowerInvariant()
    } finally {
        $sha.Dispose()
    }
}

$outFull = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir)
$mediaDir = Join-Path $outFull "media"
$thumbsDir = Join-Path $outFull "thumbs"
New-Item -ItemType Directory -Force -Path $outFull, $mediaDir, $thumbsDir | Out-Null

Write-Host "[1/4] Fetching Sucrose Store catalog..." -ForegroundColor Cyan
$storeJson = $http.GetStringAsync($storeUrl).GetAwaiter().GetResult()
$storeObj = $storeJson | ConvertFrom-Json

$buckets = New-Object System.Collections.Generic.List[object]
foreach ($catKey in $Categories) {
    $catProp = $storeObj.Categories.PSObject.Properties[$catKey]
    if ($null -eq $catProp -or $null -eq $catProp.Value.Wallpapers) { continue }
    $entries = @()
    foreach ($wpProp in $catProp.Value.Wallpapers.PSObject.Properties) {
        $val = $wpProp.Value
        if ($val.Adult -eq $true) { continue }
        $source = if ($val.Source) { [string]$val.Source } else { "src/$catKey" }
        $cover = if ($val.Cover) { [string]$val.Cover } else { "thumbnail.jpg" }
        $entries += [pscustomobject]@{
            Category   = $catKey
            FolderName = $wpProp.Name
            Source     = $source
            Cover      = $cover
        }
    }
    if ($entries.Count -gt 0) {
        $buckets.Add([pscustomobject]@{ Category = $catKey; Entries = $entries; Index = 0 })
    }
}

Write-Host "[2/4] Selecting up to $Count lightweight MP4 wallpapers (<= $MaxSizeMB MB)..." -ForegroundColor Cyan
$catalogItems = New-Object System.Collections.Generic.List[object]
$seenIds = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)

while ($catalogItems.Count -lt $Count) {
    $progressed = $false
    foreach ($bucket in $buckets) {
        if ($catalogItems.Count -ge $Count) { break }
        if ($bucket.Index -ge $bucket.Entries.Count) { continue }

        $entry = $bucket.Entries[$bucket.Index]
        $bucket.Index++
        $progressed = $true

        $folderBase = "$sucroseBase/$(Encode-PathSegments $entry.Source)/$([Uri]::EscapeDataString($entry.FolderName))"
        $manifestUrl = "$folderBase/SucroseInfo.json"

        try {
            $mJson = $http.GetStringAsync($manifestUrl).GetAwaiter().GetResult()
            $manifest = $mJson | ConvertFrom-Json
            if ([int]$manifest.Type -ne 3) { continue }

            $videoFile = [string]$manifest.Source
            $ext = [System.IO.Path]::GetExtension($videoFile).ToLowerInvariant()
            if ($ext -notin @(".mp4", ".wmv", ".mov", ".m4v")) { continue }

            $videoRemoteUrl = "$folderBase/$(Encode-PathSegments $videoFile)"
            $totalBytes = [AuraSyncRangeHelper]::ProbeTotalBytes($http, $videoRemoteUrl)
            if ($totalBytes -le 0 -or $totalBytes -gt $maxBytes) {
                Write-Host "  Skip ($($entry.FolderName)): $([math]::Round($totalBytes / 1MB, 1)) MB > $MaxSizeMB MB" -ForegroundColor DarkGray
                continue
            }

            $id = "cn_$($entry.Category -replace '[^a-zA-Z0-9]', '_')_$(Get-ShortHash ($entry.Source + '/' + $entry.FolderName))".ToLowerInvariant()
            if (-not $seenIds.Add($id)) { continue }

            $thumbRemoteUrl = "$folderBase/$(Encode-PathSegments $entry.Cover)"
            $thumbExt = [System.IO.Path]::GetExtension($entry.Cover).ToLowerInvariant()
            if ($thumbExt -notin @(".jpg", ".jpeg", ".png", ".webp")) { $thumbExt = ".jpg" }

            $mediaFileName = "$id$ext"
            $thumbFileName = "$id$thumbExt"
            $mediaDest = Join-Path $mediaDir $mediaFileName
            $thumbDest = Join-Path $thumbsDir $thumbFileName

            if (-not (Test-Path $thumbDest) -or (Get-Item $thumbDest).Length -lt 128) {
                $tb = $http.GetByteArrayAsync($thumbRemoteUrl).GetAwaiter().GetResult()
                [System.IO.File]::WriteAllBytes($thumbDest, $tb)
            }

            if (-not (Test-Path $mediaDest) -or (Get-Item $mediaDest).Length -ne $totalBytes) {
                Write-Host ("  [{0}/{1}] Downloading {2} ({3:N1} MB)..." -f ($catalogItems.Count + 1), $Count, $manifest.Title, ($totalBytes / 1MB)) -ForegroundColor White
                [AuraSyncRangeHelper]::DownloadParallel($http, $videoRemoteUrl, $mediaDest, $totalBytes, 6)
            } else {
                Write-Host ("  [{0}/{1}] Cached {2} ({3:N1} MB)" -f ($catalogItems.Count + 1), $Count, $manifest.Title, ($totalBytes / 1MB)) -ForegroundColor DarkGreen
            }

            $title = if ($manifest.Title) { ([string]$manifest.Title).Trim() } else { ($entry.FolderName -replace '-\d+$', '').Trim() }
            $author = if ($manifest.Author) { ([string]$manifest.Author).Trim() } else { "AuraDock Curated" }
            $catDisplay = if ($categoryNameMap.ContainsKey($entry.Category)) { $categoryNameMap[$entry.Category] } else { $entry.Category }

            $catalogItems.Add([ordered]@{
                id            = $id
                title         = $title
                author        = $author
                category      = $entry.Category
                categoryName  = $catDisplay
                thumbnailUrl  = "thumbs/$thumbFileName"
                videoUrl      = "media/$mediaFileName"
                fileSizeBytes = $totalBytes
                resolution    = "1080P MP4"
            })
        }
        catch {
            Write-Host "  Skip ($($entry.FolderName)): $($_.Exception.Message)" -ForegroundColor DarkYellow
        }
    }
    if (-not $progressed) { break }
}

Write-Host "[3/4] Writing catalog.json ($($catalogItems.Count) wallpapers)..." -ForegroundColor Cyan
$catalogObj = [ordered]@{
    version     = 1
    name        = "AuraDock CN Curated Wallpapers"
    baseUrl     = $publicBaseTrimmed
    generatedAt = (Get-Date).ToString("yyyy-MM-ddTHH:mm:sszzz")
    items       = $catalogItems
}
$catalogPath = Join-Path $outFull "catalog.json"
$jsonText = $catalogObj | ConvertTo-Json -Depth 6
[System.IO.File]::WriteAllText($catalogPath, $jsonText, (New-Object System.Text.UTF8Encoding($false)))

Write-Host "[4/4] Package ready at: $outFull" -ForegroundColor Green
Write-Host ""
Write-Host "=== Next Steps for China 10-50 MB/s Domestic CDN ===" -ForegroundColor Yellow
Write-Host "1. Upload '$outFull' (catalog.json + media/ + thumbs/) to Tencent COS, Alibaba OSS, or Qiniu."
Write-Host "2. Set -PublicBaseUrl (or edit 'baseUrl' inside catalog.json) to your CDN/Bucket public HTTPS domain."
Write-Host "3. In AuraDock -> Live Wallpaper -> Globe Icon (Source Settings), paste:"
Write-Host "   $publicBaseTrimmed/catalog.json" -ForegroundColor Cyan
