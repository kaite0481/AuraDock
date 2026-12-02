using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Threading;
using AuraDock.Models;

namespace AuraDock.Services;

/// <summary>配置读写：优先便携模式（exe 同目录），不可写时回落到 %AppData%\AuraDock。</summary>
public class ConfigService
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly DispatcherTimer _debounce;
    private AppConfig? _pending;

    public string Folder { get; }
    public string FilePath { get; }
    public bool Portable { get; }

    public ConfigService()
    {
        Portable = TryGetPortableFolder(out var portableDir);
        Folder = portableDir;
        FilePath = Path.Combine(Folder, "config.json");

        _debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            if (_pending != null) SaveNow(_pending);
        };
    }

    private static bool TryGetPortableFolder(out string folder)
    {
        try
        {
            var dir = AppContext.BaseDirectory;
            var probe = Path.Combine(dir, ".auradock_write_test");
            File.WriteAllText(probe, "1");
            File.Delete(probe);
            folder = dir;
            return true;
        }
        catch
        {
            folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AuraDock");
            return false;
        }
    }

    public AppConfig Load()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOpts);
                if (cfg != null)
                {
                    cfg.EnsureItems();
                    return cfg;
                }
            }
        }
        catch
        {
            try
            {
                if (File.Exists(FilePath))
                    File.Copy(FilePath, FilePath + ".broken", true);
            }
            catch { /* ignore */ }
        }

        var def = AppConfig.CreateDefault();
        return def;
    }

    /// <summary>防抖保存（拖动结束后高频调用也只写一次盘）。</summary>
    public void Save(AppConfig cfg)
    {
        _pending = cfg;
        _debounce.Stop();
        _debounce.Start();
    }

    public void SaveNow(AppConfig cfg)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(cfg, JsonOpts));
            File.Copy(tmp, FilePath, true);
            File.Delete(tmp);
        }
        catch { /* 配置写失败不影响运行 */ }
    }

    public string IconCacheFolder
    {
        get
        {
            var dir = Path.Combine(Folder, "icon_cache");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }
}
