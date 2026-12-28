namespace AuraDock.Models;

/// <summary>窗口位置（WPF 逻辑坐标 / DIP）。</summary>
public class Placement
{
    public double Left { get; set; }
    public double Top { get; set; }
    public bool Valid { get; set; }

    public Placement Clone() => new() { Left = Left, Top = Top, Valid = Valid };
}

/// <summary>应用栏悬停特效。</summary>
public enum DockHoverEffect
{
    /// <summary>丝滑弹跳（默认）</summary>
    SpringBounce,
    /// <summary>经典波浪放大</summary>
    MacMagnify,
    /// <summary>果冻 Q 弹形变</summary>
    JellySquash,
    /// <summary>悬浮霓虹光晕</summary>
    FloatGlow,
    /// <summary>灵动微摇摆</summary>
    PlayfulTilt,
    /// <summary>极简轻呼吸</summary>
    SubtleFocus
}

public class DockSettings
{
    public double IconSize { get; set; } = 48;
    public double Spacing { get; set; } = 18;
    public bool ShowReflection { get; set; } = true;
    public bool HoverMagnify { get; set; } = true;
    public bool CeramicBase { get; set; } = true;
    public DockHoverEffect HoverEffect { get; set; } = DockHoverEffect.SpringBounce;
    public double ReflectionRatio { get; set; } = 0.42;
    public double Opacity { get; set; } = 1.0;
}

public class ClockSettings
{
    public double Scale { get; set; } = 1.0;
    public double Opacity { get; set; } = 1.0;
    public string DateFormat { get; set; } = "en"; // en | zh
    public double WeekdayOpacity { get; set; } = 0.46;
}

public class ShortVisualizerSettings
{
    public double Scale { get; set; } = 1.0;
    public int BarCount { get; set; } = 13;
    public double Sensitivity { get; set; } = 1.0;
    public string GrowthMode { get; set; } = "upward"; // upward | symmetric
    public double Opacity { get; set; } = 0.95;
}

public class LongVisualizerSettings
{
    public double Scale { get; set; } = 1.0;
    public double Width { get; set; } = 620;
    public double MaxHeight { get; set; } = 92;
    public double Sensitivity { get; set; } = 1.0;
    public string GrowthMode { get; set; } = "upward";
    public bool Glow { get; set; } = true;
    public double Opacity { get; set; } = 1.0;
}

public class OptimizerSettings
{
    public DateTime? LastOptimizedUtc { get; set; }
    public int LastOptimizedCount { get; set; }
    public long LastFreedBytes { get; set; }
    public string LastOsLabel { get; set; } = "";
}

public class AppConfig
{
    public int Version { get; set; } = 2;
    public bool FirstRun { get; set; } = true;

    public bool DockEnabled { get; set; } = true;
    public bool ClockEnabled { get; set; } = true;
    public bool ShortVisualizerEnabled { get; set; } = true;
    public bool LongVisualizerEnabled { get; set; } = false;

    /// <summary>锁定位置：锁定后时钟与音频条鼠标穿透，不可拖动。</summary>
    public bool Locked { get; set; } = false;
    /// <summary>应用栏层级：true = 始终置顶；false = 贴合桌面底层。</summary>
    public bool DockTopmost { get; set; } = false;
    public bool AutoStart { get; set; } = false;

    /// <summary>双击桌面空白处隐藏/显示桌面图标。</summary>
    public bool DesktopIconToggle { get; set; } = true;
    /// <summary>桌面图标当前是否被 AuraDock 隐藏（异常退出后的兜底恢复用）。</summary>
    public bool DesktopIconsHidden { get; set; } = false;

    /// <summary>任务栏透明模式：Off / Clear / Acrylic / Dynamic。</summary>
    public string TaskbarMode { get; set; } = "Clear";

    /// <summary>点击按钮与开关时播放类似 iOS 风格的轻柔触感音效。</summary>
    public bool SoundFeedback { get; set; } = true;

    public DockSettings Dock { get; set; } = new();
    public ClockSettings Clock { get; set; } = new();
    public ShortVisualizerSettings ShortVisualizer { get; set; } = new();
    public LongVisualizerSettings LongVisualizer { get; set; } = new();
    public WallpaperSettings Wallpaper { get; set; } = new();
    public OptimizerSettings Optimizer { get; set; } = new();

    public Placement DockPlacement { get; set; } = new();
    public Placement ClockPlacement { get; set; } = new();
    public Placement ShortPlacement { get; set; } = new();
    public Placement LongPlacement { get; set; } = new();

    public List<DockItem>? Items { get; set; }

    public static AppConfig CreateDefault()
    {
        var c = new AppConfig();
        c.EnsureItems();
        return c;
    }

    public void EnsureItems()
    {
        Items ??= new List<DockItem>
        {
            new() { Name = "此电脑", Kind = DockItemKind.ThisPC },
            new() { Name = "回收站", Kind = DockItemKind.RecycleBin }
        };
    }
}

/// <summary>悬停特效的中文名与顺序（右键菜单 / 控制面板共用）。</summary>
public static class DockEffects
{
    public static readonly (DockHoverEffect Effect, string Name)[] All =
    {
        (DockHoverEffect.SpringBounce, "丝滑弹跳"),
        (DockHoverEffect.MacMagnify, "经典波浪放大"),
        (DockHoverEffect.JellySquash, "果冻 Q 弹"),
        (DockHoverEffect.FloatGlow, "悬浮霓虹光晕"),
        (DockHoverEffect.PlayfulTilt, "灵动微摇摆"),
        (DockHoverEffect.SubtleFocus, "极简轻呼吸")
    };

    public static string NameOf(DockHoverEffect effect)
    {
        foreach (var (e, name) in All)
            if (e == effect) return name;
        return All[0].Name;
    }

    public static DockHoverEffect Next(DockHoverEffect effect)
    {
        for (int i = 0; i < All.Length; i++)
            if (All[i].Effect == effect) return All[(i + 1) % All.Length].Effect;
        return All[0].Effect;
    }
}
