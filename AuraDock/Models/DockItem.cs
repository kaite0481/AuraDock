using System.Text.Json.Serialization;

namespace AuraDock.Models;

public enum DockItemKind
{
    Application,
    Folder,
    File,
    ThisPC,
    RecycleBin
}

/// <summary>应用栏中的一个条目。</summary>
public class DockItem
{
    public string Name { get; set; } = "";
    /// <summary>真实目标路径；系统项为空。</summary>
    public string Target { get; set; } = "";
    public string Arguments { get; set; } = "";
    public string WorkingDirectory { get; set; } = "";
    /// <summary>图标缓存文件名（icon_cache 目录下）。</summary>
    public string IconCache { get; set; } = "";
    public DockItemKind Kind { get; set; } = DockItemKind.Application;
    /// <summary>.lnk 原始路径，用于「打开所在位置」。</summary>
    public string SourcePath { get; set; } = "";

    [JsonIgnore]
    public bool IsSpecial => Kind is DockItemKind.ThisPC or DockItemKind.RecycleBin;
}
