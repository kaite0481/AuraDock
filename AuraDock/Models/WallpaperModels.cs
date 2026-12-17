using System.IO;
using System.Text.Json.Serialization;

namespace AuraDock.Models;

/// <summary>壁纸媒体类型。</summary>
public enum WallpaperMediaKind
{
    Video,
    Image
}

/// <summary>壁纸引擎播放状态。</summary>
public enum WallpaperPlaybackState
{
    Stopped,
    Playing,
    Paused,
    PausedByFullscreen,
    Error
}

/// <summary>壁纸分类标签。</summary>
public class WallpaperCategory
{
    public string Id { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public int Count { get; set; }
    public bool IsLocal { get; set; }

    public WallpaperCategory() { }

    public WallpaperCategory(string id, string displayName, int count = 0, bool isLocal = false)
    {
        Id = id;
        DisplayName = displayName;
        Count = count;
        IsLocal = isLocal;
    }
}

/// <summary>单条云端或本地动态/静态壁纸条目。</summary>
public class WallpaperItem
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string CategoryName { get; set; } = "精选推荐";
    public string ThumbnailUrl { get; set; } = string.Empty;
    public string ManifestUrl { get; set; } = string.Empty;
    public string VideoUrl { get; set; } = string.Empty;
    public string SourceType { get; set; } = "sucrose"; // custom | sucrose | mixkit | local
    public WallpaperMediaKind MediaKind { get; set; } = WallpaperMediaKind.Video;
    public string Resolution { get; set; } = "动态视频";
    public long FileSizeBytes { get; set; }
    public string? LocalFilePath { get; set; }
    public string? LocalThumbnailPath { get; set; }
    public DateTime? DownloadedAt { get; set; }

    [JsonIgnore]
    public bool IsDownloaded => !string.IsNullOrWhiteSpace(LocalFilePath) && File.Exists(LocalFilePath);

    [JsonIgnore]
    public bool IsActive { get; set; }

    [JsonIgnore]
    public bool IsVideo => MediaKind == WallpaperMediaKind.Video;

    [JsonIgnore]
    public string FileSizeDisplay => FileSizeBytes switch
    {
        <= 0 => string.Empty,
        < 1024 * 1024 => $"{FileSizeBytes / 1024.0:F0} KB",
        _ => $"{FileSizeBytes / (1024.0 * 1024.0):F1} MB"
    };

    public WallpaperItem Clone() => new()
    {
        Id = Id,
        Title = Title,
        Author = Author,
        Description = Description,
        Category = Category,
        CategoryName = CategoryName,
        ThumbnailUrl = ThumbnailUrl,
        ManifestUrl = ManifestUrl,
        VideoUrl = VideoUrl,
        SourceType = SourceType,
        MediaKind = MediaKind,
        Resolution = Resolution,
        FileSizeBytes = FileSizeBytes,
        LocalFilePath = LocalFilePath,
        LocalThumbnailPath = LocalThumbnailPath,
        DownloadedAt = DownloadedAt,
        IsActive = IsActive
    };
}

/// <summary>持久化到 config.json 的动态壁纸设置。</summary>
public class WallpaperSettings
{
    public bool Enabled { get; set; } = false;
    public string ActiveWallpaperId { get; set; } = string.Empty;
    public string ActiveLocalPath { get; set; } = string.Empty;
    public string ActiveTitle { get; set; } = string.Empty;
    public double Volume { get; set; } = 0.35;
    public bool Muted { get; set; } = true;
    public bool PauseOnFullscreen { get; set; } = true;
    public bool SidebarOpen { get; set; } = false;
    public string LastCategory { get; set; } = string.Empty;
    public string CustomCatalogUrl { get; set; } = string.Empty;
    public string CustomMirrorBaseUrl { get; set; } = string.Empty;
}

/// <summary>壁纸下载实时进度快照。</summary>
public class WallpaperDownloadProgress
{
    public string WallpaperId { get; set; } = string.Empty;
    public long BytesReceived { get; set; }
    public long? TotalBytes { get; set; }
    public double Percentage { get; set; }
    public double BytesPerSecond { get; set; }
    public string RouteLabel { get; set; } = string.Empty;
    public bool IsCompleted { get; set; }
    public bool IsCanceled { get; set; }
    public string? ErrorMessage { get; set; }
    public string? LocalFilePath { get; set; }

    [JsonIgnore]
    public bool IsFailed => !string.IsNullOrWhiteSpace(ErrorMessage) && !IsCanceled && !IsCompleted;

    [JsonIgnore]
    public string SpeedDisplay => BytesPerSecond switch
    {
        <= 0 => string.Empty,
        < 1024 * 1024 => $"{BytesPerSecond / 1024.0:F0} KB/s",
        _ => $"{BytesPerSecond / (1024.0 * 1024.0):F1} MB/s"
    };
}
