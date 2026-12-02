using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AuraDock.Models;

namespace AuraDock.Services;

/// <summary>Shell 互操作：解析快捷方式、提取高清图标、启动程序、回收站状态。</summary>
public static class ShellInteropService
{
    #region Win32

    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_OPENICON = 0x000000001;
    private const uint SHGFI_PIDL = 0x000000008;
    private const uint SHGFI_LARGEICON = 0x000000000;
    private const uint SHGFI_SYSICONINDEX = 0x000004000;
    private const int SHIL_LARGE = 0x0;
    private const int SHIL_EXTRALARGE = 0x2;
    private const int SHIL_JUMBO = 0x4;
    private const int ILD_TRANSPARENT = 0x1;

    private static readonly Guid IID_IImageList = new("46EB5926-582E-4017-9FDF-E8998DAA0950");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHSTOCKICONINFO
    {
        public uint cbSize;
        public IntPtr hIcon;
        public int iSysImageIndex;
        public int iIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szPath;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHGetFileInfoW")]
    private static extern IntPtr SHGetFileInfoPidl(IntPtr pidl, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string pszName, IntPtr pbc, out IntPtr ppidl, uint sfgaoIn, out uint psfgaoOut);

    [DllImport("shell32.dll", EntryPoint = "#727")]
    private static extern int SHGetImageList(int iImageList, ref Guid riid, out IImageList ppv);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetStockIconInfo(int siid, uint uFlags, ref SHSTOCKICONINFO psii);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint PrivateExtractIcons(string szFileName, int nIconIndex, int cxIcon, int cyIcon,
        IntPtr[] phicon, uint[] piconid, uint nIcons, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    [ComImport, Guid("46EB5926-582E-4017-9FDF-E8998DAA0950"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IImageList
    {
        [PreserveSig] int Add(IntPtr hbmImage, IntPtr hbmMask, ref int pi);
        [PreserveSig] int ReplaceIcon(int i, IntPtr hicon, ref int pi);
        [PreserveSig] int SetOverlayImage(int iImage, int iOverlay);
        [PreserveSig] int Replace(int i, IntPtr hbmImage, IntPtr hbmMask);
        [PreserveSig] int AddMasked(IntPtr hbmImage, int crMask, ref int pi);
        [PreserveSig] int Draw(IntPtr pimldp);
        [PreserveSig] int Remove(int i);
        [PreserveSig] int GetIcon(int i, int flags, ref IntPtr picon);
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLinkCom { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string? pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }

    #endregion

    public const string ThisPcPath = "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}";
    public const string RecycleBinPath = "::{645FF040-5081-101B-9F08-00AA002F954E}";

    #region 条目创建

    public static DockItem CreateFromPath(string path)
    {
        var item = new DockItem { SourcePath = path, Name = Path.GetFileNameWithoutExtension(path) };

        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".lnk")
        {
            var (target, args, workDir, _) = ResolveShortcut(path);
            item.Target = target;
            item.Arguments = args;
            item.WorkingDirectory = workDir;
            item.Kind = Directory.Exists(target) ? DockItemKind.Folder : DockItemKind.Application;
            if (string.IsNullOrWhiteSpace(item.Name)) item.Name = Path.GetFileName(path);
        }
        else if (ext == ".url")
        {
            item.Target = ReadUrlFile(path) ?? path;
            item.Kind = DockItemKind.File;
        }
        else if (Directory.Exists(path))
        {
            item.Target = path;
            item.Kind = DockItemKind.Folder;
            item.Name = new DirectoryInfo(path).Name;
        }
        else
        {
            item.Target = path;
            item.Kind = ext == ".exe" ? DockItemKind.Application : DockItemKind.File;
            if (item.Kind == DockItemKind.File) item.Name = Path.GetFileName(path);
        }

        if (string.IsNullOrWhiteSpace(item.Name)) item.Name = Path.GetFileName(path);
        return item;
    }

    private static (string target, string args, string workDir, string iconLocation) ResolveShortcut(string lnkPath)
    {
        try
        {
            var link = (IShellLinkW)new ShellLinkCom();
            ((IPersistFile)link).Load(lnkPath, 0);

            var sb = new StringBuilder(1024);
            link.GetPath(sb, sb.Capacity, IntPtr.Zero, 4 /* SLGP_RAWPATH */);
            var target = Environment.ExpandEnvironmentVariables(sb.ToString());

            sb.Clear();
            link.GetArguments(sb, sb.Capacity);
            var args = sb.ToString();

            sb.Clear();
            link.GetWorkingDirectory(sb, sb.Capacity);
            var workDir = Environment.ExpandEnvironmentVariables(sb.ToString());

            sb.Clear();
            link.GetIconLocation(sb, sb.Capacity, out var iconIndex);
            var iconPath = Environment.ExpandEnvironmentVariables(sb.ToString());
            var iconLoc = iconPath.Length > 0 ? $"{iconPath}|{iconIndex}" : "";

            return (target, args, workDir, iconLoc);
        }
        catch
        {
            return ("", "", "", "");
        }
    }

    private static string? ReadUrlFile(string path)
    {
        try
        {
            foreach (var line in File.ReadAllLines(path))
            {
                if (line.StartsWith("URL=", StringComparison.OrdinalIgnoreCase))
                    return line[4..].Trim();
            }
        }
        catch { }
        return null;
    }

    #endregion

    #region 图标

    /// <summary>取高清图标（优先 256px Jumbo，失败回落到 48px），并写入缓存。</summary>
    public static ImageSource? GetIcon(DockItem item, string cacheFolder)
    {
        try
        {
            var key = "v4|128|" + (item.IsSpecial ? item.Kind.ToString() : item.SourcePath + "|" + SafeLastWrite(item.SourcePath));
            var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..16];
            var cachePath = Path.Combine(cacheFolder, hash + ".png");

            if (File.Exists(cachePath))
            {
                var cached = LoadPng(cachePath);
                if (cached != null) return cached;
            }

            var source = item.IsSpecial
                ? (item.Kind == DockItemKind.ThisPC
                    ? (ExtractNamespaceIcon(ThisPcPath, false) ?? ExtractStockIcon(180))
                    : (ExtractNamespaceIcon(RecycleBinPath, false) ?? ExtractStockIcon(22)))
                : ExtractFileIcon(item.SourcePath);

            if (source == null && !item.IsSpecial && !string.IsNullOrEmpty(item.Target))
                source = ExtractFileIcon(item.Target);

            if (source != null)
            {
                SavePng(source, cachePath);
                item.IconCache = Path.GetFileName(cachePath);
            }
            return source;
        }
        catch
        {
            return null;
        }
    }

    public static ImageSource? GetRecycleBinIcon(bool full)
    {
        return ExtractNamespaceIcon(RecycleBinPath, full) ?? ExtractStockIcon(full ? 23 : 22);
    }

    private static long SafeLastWrite(string path)
    {
        try { return File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : 0; }
        catch { return 0; }
    }

    private static ImageSource? ExtractStockIcon(int siid)
    {
        var info = new SHSTOCKICONINFO { cbSize = (uint)Marshal.SizeOf<SHSTOCKICONINFO>() };
        if (SHGetStockIconInfo(siid, SHGFI_SYSICONINDEX, ref info) != 0) return null;
        return FromImageList(info.iSysImageIndex);
    }

    /// <summary>用 Shell 命名空间解析名（::{CLSID}）取真实图标，比 SHGetStockIconInfo 的枚举值更可靠。</summary>
    private static ImageSource? ExtractNamespaceIcon(string parsingName, bool openIcon)
    {
        IntPtr pidl = IntPtr.Zero;
        try
        {
            if (SHParseDisplayName(parsingName, IntPtr.Zero, out pidl, 0, out _) != 0 || pidl == IntPtr.Zero)
                return null;

            var sfi = new SHFILEINFO();
            uint flags = SHGFI_SYSICONINDEX | SHGFI_PIDL | (openIcon ? SHGFI_OPENICON : 0);
            var res = SHGetFileInfoPidl(pidl, 0, ref sfi, (uint)Marshal.SizeOf<SHFILEINFO>(), flags);
            if (res == IntPtr.Zero) return null;
            return FromImageList(sfi.iIcon);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (pidl != IntPtr.Zero) Marshal.FreeCoTaskMem(pidl);
        }
    }

    private static ImageSource? ExtractFileIcon(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;

        // .lnk 若指定了自定义图标，优先按图标位置提取
        if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            var (_, _, _, iconLoc) = ResolveShortcut(path);
            if (!string.IsNullOrEmpty(iconLoc))
            {
                var parts = iconLoc.Split('|');
                var iconPath = parts[0];
                var idx = parts.Length > 1 && int.TryParse(parts[1], out var i) ? i : 0;
                var ico = ExtractIconFromFile(iconPath, idx);
                if (ico != null) return ico;
            }
        }

        try
        {
            var sfi = new SHFILEINFO();
            var res = SHGetFileInfo(path, 0, ref sfi, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_SYSICONINDEX);
            if (res != IntPtr.Zero) return FromImageList(sfi.iIcon);
        }
        catch { }

        return null;
    }

    private static ImageSource? ExtractIconFromFile(string file, int index)
    {
        try
        {
            var h = new IntPtr[1];
            var ids = new uint[1];
            var n = PrivateExtractIcons(file, index, 256, 256, h, ids, 1, 0);
            if (n > 0 && h[0] != IntPtr.Zero)
            {
                var bmp = Imaging.CreateBitmapSourceFromHIcon(h[0], Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                bmp.Freeze();
                DestroyIcon(h[0]);
                return bmp;
            }
        }
        catch { }
        return null;
    }

    private static ImageSource? FromImageList(int index)
    {
        foreach (var size in new[] { SHIL_JUMBO, SHIL_EXTRALARGE, SHIL_LARGE })
        {
            IImageList? list = null;
            try
            {
                var iid = IID_IImageList;
                if (SHGetImageList(size, ref iid, out list) != 0 || list == null) continue;

                var hIcon = IntPtr.Zero;
                if (list.GetIcon(index, ILD_TRANSPARENT, ref hIcon) != 0 || hIcon == IntPtr.Zero) continue;

                var bmp = Imaging.CreateBitmapSourceFromHIcon(hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                bmp.Freeze();
                DestroyIcon(hIcon);

                // Windows 10/11 的 SHIL_JUMBO 对无 256px 源图标的老程序会把 48px 图标塞在左上角、其余透明；
                // 检测到这种“左上角缩成一小块”时自动回落到 SHIL_EXTRALARGE，避免图标小且偏斜。
                if (size == SHIL_JUMBO && IsTinyTopLeftIcon(bmp))
                    continue;

                return bmp;
            }
            catch { }
            finally
            {
                if (list != null) Marshal.ReleaseComObject(list);
            }
        }
        return null;
    }

    /// <summary>检测 256px Jumbo 位图是否只有左上角小区域有像素（其余右下区域全透明）。</summary>
    private static bool IsTinyTopLeftIcon(BitmapSource bmp)
    {
        try
        {
            int w = bmp.PixelWidth, h = bmp.PixelHeight;
            if (w < 128 || h < 128) return false;

            var formatted = bmp.Format == PixelFormats.Bgra32
                ? bmp
                : new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);

            int stride = w * 4;
            var pixels = new byte[stride * h];
            formatted.CopyPixels(pixels, stride, 0);

            // 检查 x >= w/2 或 y >= h/2 的区域是否存在任意非透明像素
            int halfX = w / 2, halfY = h / 2;
            for (int y = 0; y < h; y += 2)
            {
                int row = y * stride;
                int startX = y < halfY ? halfX : 0;
                for (int x = startX; x < w; x += 2)
                {
                    if (pixels[row + x * 4 + 3] > 12)
                        return false;
                }
            }
            return true;
        }
        catch { return false; }
    }

    private static BitmapSource? LoadPng(string path)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri(path, UriKind.Absolute);
            image.DecodePixelWidth = IconCacheSize;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch { return null; }
    }

    /// <summary>图标缓存边长：屏幕最大渲染约 100px，128 足够锐利且位图内存只有 256 的 1/4。</summary>
    private const int IconCacheSize = 128;

    private static void SavePng(ImageSource source, string path)
    {
        try
        {
            if (source is not BitmapSource bitmap) return;

            BitmapSource target = bitmap;
            if (bitmap.PixelWidth > IconCacheSize)
            {
                double scale = IconCacheSize / (double)bitmap.PixelWidth;
                target = new TransformedBitmap(bitmap, new ScaleTransform(scale, scale));
                target.Freeze();
            }

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(target));
            using var fs = File.Create(path);
            encoder.Save(fs);
        }
        catch { }
    }

    #endregion

    #region 启动 / 回收站

    public static void Launch(DockItem item, bool asAdmin = false)
    {
        try
        {
            if (item.Kind == DockItemKind.ThisPC)
            {
                Process.Start(new ProcessStartInfo("explorer.exe", "shell:MyComputerFolder") { UseShellExecute = true });
                return;
            }
            if (item.Kind == DockItemKind.RecycleBin)
            {
                Process.Start(new ProcessStartInfo("explorer.exe", "shell:RecycleBinFolder") { UseShellExecute = true });
                return;
            }

            var fileName = !string.IsNullOrEmpty(item.SourcePath) && File.Exists(item.SourcePath)
                ? item.SourcePath
                : item.Target;

            if (string.IsNullOrEmpty(fileName)) return;

            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = true,
                WorkingDirectory = string.IsNullOrEmpty(item.WorkingDirectory)
                    ? (Directory.Exists(item.Target) ? item.Target : Path.GetDirectoryName(fileName) ?? "")
                    : item.WorkingDirectory
            };

            // 快捷方式本身交给 shell 执行；需要管理员时用解析出的真实目标
            if (asAdmin)
            {
                if (!string.IsNullOrEmpty(item.Target) && File.Exists(item.Target))
                {
                    psi.FileName = item.Target;
                    psi.Arguments = item.Arguments;
                }
                psi.Verb = "runas";
            }
            else if (!fileName.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                psi.Arguments = item.Arguments;
            }

            Process.Start(psi);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法启动「{item.Name}」\n{ex.Message}", "AuraDock", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    public static void OpenFileLocation(DockItem item)
    {
        try
        {
            if (item.Kind == DockItemKind.ThisPC)
            {
                Process.Start(new ProcessStartInfo("explorer.exe", "shell:MyComputerFolder") { UseShellExecute = true });
                return;
            }
            if (item.Kind == DockItemKind.RecycleBin)
            {
                Process.Start(new ProcessStartInfo("explorer.exe", "shell:RecycleBinFolder") { UseShellExecute = true });
                return;
            }

            var path = !string.IsNullOrEmpty(item.SourcePath) && File.Exists(item.SourcePath) ? item.SourcePath : item.Target;
            if (string.IsNullOrEmpty(path)) return;

            if (Directory.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
            else
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch { }
    }

    public static long GetRecycleBinItemCount()
    {
        try
        {
            var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
            return SHQueryRecycleBin(null, ref info) == 0 ? info.i64NumItems : 0;
        }
        catch { return 0; }
    }

    public static void EmptyRecycleBin()
    {
        try { SHEmptyRecycleBin(IntPtr.Zero, null, 1 | 2 | 4); }
        catch { }
    }

    #endregion
}
