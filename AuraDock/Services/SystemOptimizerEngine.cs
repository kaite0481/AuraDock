using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AuraDock.Models;
using Microsoft.Win32;

namespace AuraDock.Services;

/// <summary>原生 C# 系统优化执行引擎（注册表备份/修改/还原、服务与计划任务精简、安全垃圾清理与 DNS 刷新）。</summary>
public static class SystemOptimizerEngine
{
    private static readonly TimeSpan ActiveFileGrace = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan PrefetchGrace = TimeSpan.FromDays(7);

    #region Native P/Invoke（DNS 与服务控制）

    [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache")]
    private static extern bool DnsFlushResolverCache();

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr scManager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr service, out SERVICE_STATUS status);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ControlService(IntPtr service, uint control, out SERVICE_STATUS status);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartServiceW(IntPtr service, int numServiceArgs, IntPtr serviceArgVectors);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const uint SERVICE_START = 0x0010;
    private const uint SERVICE_STOP = 0x0020;
    private const uint SERVICE_CONTROL_STOP = 1;
    private const uint SERVICE_STOPPED = 1;
    private const uint SERVICE_RUNNING = 4;

    #endregion

    #region 步骤调度

    public static (bool Success, string Detail, long FreedBytes, List<RegistryBackupEntry> Backups, List<string> DisabledTasks) ExecuteStep(
        OptimizerStepSpec step,
        string userLocalAppData)
    {
        var backups = new List<RegistryBackupEntry>();
        var disabledTasks = new List<string>();
        try
        {
            switch (step.Kind)
            {
                case OptimizerStepKind.RegistryTweaks:
                {
                    var (applied, skippedAbsent, failed, lastErr) = ApplyRegistryTweaks(step.Tweaks, backups);
                    if (applied == 0 && skippedAbsent > 0 && failed == 0)
                        return (true, "当前设备无相关组件，已安全跳过", 0, backups, disabledTasks);
                    if (applied == 0 && failed > 0)
                        return (false, $"写入受限（{lastErr}）", 0, backups, disabledTasks);
                    if (failed > 0)
                        return (true, $"已应用 {applied} 项（跳过 {failed} 项受保护键值）", 0, backups, disabledTasks);
                    return (true, $"已应用 {applied} 项策略", 0, backups, disabledTasks);
                }

                case OptimizerStepKind.ServiceTweaks:
                {
                    var (applied, skippedAbsent, failed, lastErr) = ApplyRegistryTweaks(step.Tweaks, backups);
                    int stopped = StopServicesGracefully(step.ServiceNames);
                    if (applied == 0 && skippedAbsent > 0 && failed == 0)
                        return (true, "相关服务不存在，已安全跳过", 0, backups, disabledTasks);
                    if (applied == 0 && failed > 0)
                        return (false, $"服务调整受限（{lastErr}）", 0, backups, disabledTasks);
                    string stopNote = stopped > 0 ? $"，已停止 {stopped} 个运行中服务" : "";
                    return (true, $"已禁用 {applied} 个冗余服务{stopNote}", 0, backups, disabledTasks);
                }

                case OptimizerStepKind.TelemetryTasksDisable:
                {
                    int disabledCount = DisableScheduledTasks(step.ScheduledTaskPaths, disabledTasks);
                    return (true,
                        disabledCount > 0 ? $"已禁用 {disabledCount} 项遥测计划任务" : "相关遥测任务均已禁用",
                        0, backups, disabledTasks);
                }

                case OptimizerStepKind.UserTempCleanup:
                {
                    long freed = 0;
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var dir in new[]
                    {
                        Path.GetTempPath(),
                        string.IsNullOrWhiteSpace(userLocalAppData) ? "" : Path.Combine(userLocalAppData, "Temp")
                    })
                    {
                        if (string.IsNullOrWhiteSpace(dir)) continue;
                        string norm = Path.GetFullPath(dir).TrimEnd('\\');
                        if (!seen.Add(norm)) continue;
                        freed += CleanDirectorySafe(norm, null, true, ActiveFileGrace);
                    }
                    return (true, freed > 0 ? $"释放 {SystemOptimizerCatalog.FormatBytes(freed)}" : "已非常干净", freed, backups, disabledTasks);
                }

                case OptimizerStepKind.DxThumbCleanup:
                {
                    long freed = 0;
                    if (!string.IsNullOrWhiteSpace(userLocalAppData))
                    {
                        freed += CleanDirectorySafe(Path.Combine(userLocalAppData, "D3DSCache"), null, true, ActiveFileGrace);
                        freed += CleanDirectorySafe(Path.Combine(userLocalAppData, "NVIDIA", "DXCache"), null, true, ActiveFileGrace);
                        freed += CleanDirectorySafe(Path.Combine(userLocalAppData, "NVIDIA", "GLCache"), null, true, ActiveFileGrace);
                        freed += CleanDirectorySafe(Path.Combine(userLocalAppData, "AMD", "DxCache"), null, true, ActiveFileGrace);
                        freed += CleanDirectorySafe(Path.Combine(userLocalAppData, "Intel", "ShaderCache"), null, true, ActiveFileGrace);
                        freed += CleanDirectorySafe(Path.Combine(userLocalAppData, "CrashDumps"), null, true, ActiveFileGrace);
                        freed += CleanDirectorySafe(
                            Path.Combine(userLocalAppData, "Microsoft", "Windows", "Explorer"),
                            "thumbcache_*.db",
                            false,
                            ActiveFileGrace);
                    }
                    return (true, freed > 0 ? $"释放 {SystemOptimizerCatalog.FormatBytes(freed)}" : "已非常干净", freed, backups, disabledTasks);
                }

                case OptimizerStepKind.SystemTempCleanup:
                {
                    string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                    long freed = CleanDirectorySafe(Path.Combine(winDir, "Temp"), null, true, ActiveFileGrace);
                    freed += CleanDirectorySafe(Path.Combine(winDir, "Prefetch"), "*.pf", false, PrefetchGrace);
                    return (true, freed > 0 ? $"释放 {SystemOptimizerCatalog.FormatBytes(freed)}" : "已非常干净", freed, backups, disabledTasks);
                }

                case OptimizerStepKind.WerCleanup:
                {
                    string progData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                    long freed = 0;
                    freed += CleanDirectorySafe(Path.Combine(progData, "Microsoft", "Windows", "WER", "ReportQueue"), null, true, ActiveFileGrace);
                    freed += CleanDirectorySafe(Path.Combine(progData, "Microsoft", "Windows", "WER", "ReportArchive"), null, true, ActiveFileGrace);
                    freed += CleanDirectorySafe(Path.Combine(progData, "Microsoft", "Windows", "WER", "Temp"), null, true, ActiveFileGrace);
                    if (!string.IsNullOrWhiteSpace(userLocalAppData))
                    {
                        freed += CleanDirectorySafe(Path.Combine(userLocalAppData, "Microsoft", "Windows", "WER", "ReportQueue"), null, true, ActiveFileGrace);
                        freed += CleanDirectorySafe(Path.Combine(userLocalAppData, "Microsoft", "Windows", "WER", "ReportArchive"), null, true, ActiveFileGrace);
                    }
                    return (true, freed > 0 ? $"释放 {SystemOptimizerCatalog.FormatBytes(freed)}" : "无残留错误报告", freed, backups, disabledTasks);
                }

                case OptimizerStepKind.WindowsUpdateCacheCleanup:
                {
                    long freed = CleanWindowsUpdateCache();
                    return (true, freed > 0 ? $"释放 {SystemOptimizerCatalog.FormatBytes(freed)}" : "无更新下载残留", freed, backups, disabledTasks);
                }

                case OptimizerStepKind.DnsFlush:
                {
                    bool ok = false;
                    try { ok = DnsFlushResolverCache(); } catch { }
                    return (ok, ok ? "DNS 缓存已刷新" : "DNS 刷新跳过", 0, backups, disabledTasks);
                }

                default:
                    return (true, "跳过未知步骤", 0, backups, disabledTasks);
            }
        }
        catch (Exception ex)
        {
            return (false, ex.Message, 0, backups, disabledTasks);
        }
    }

    #endregion

    #region 注册表读取 / 写入 / 还原

    private static RegistryKey OpenHive(string hive)
    {
        var h = string.Equals(hive, "HKLM", StringComparison.OrdinalIgnoreCase)
            ? RegistryHive.LocalMachine
            : RegistryHive.CurrentUser;
        return RegistryKey.OpenBaseKey(h, RegistryView.Registry64);
    }

    public static (int Applied, int SkippedAbsent, int Failed, string LastError) ApplyRegistryTweaks(
        IReadOnlyList<RegistryTweakSpec> tweaks,
        List<RegistryBackupEntry> backupsOut)
    {
        int applied = 0;
        int skippedAbsent = 0;
        int failed = 0;
        string lastErr = "";

        foreach (var t in tweaks)
        {
            try
            {
                using var root = OpenHive(t.Hive);
                using (var readKey = root.OpenSubKey(t.SubKey, false))
                {
                    if (t.OnlyIfSubKeyExists && readKey == null)
                    {
                        skippedAbsent++;
                        continue;
                    }
                    backupsOut.Add(CaptureBackupEntry(t.Hive, t.SubKey, t.ValueName, readKey));
                }

                using var writeKey = root.CreateSubKey(t.SubKey, true);
                if (writeKey == null)
                {
                    failed++;
                    lastErr = "无法打开注册表键";
                    continue;
                }

                writeKey.SetValue(t.ValueName, t.Value, t.Kind);
                applied++;
            }
            catch (Exception ex)
            {
                failed++;
                lastErr = ex.Message;
            }
        }

        return (applied, skippedAbsent, failed, lastErr);
    }

    private static RegistryBackupEntry CaptureBackupEntry(string hive, string subKey, string valueName, RegistryKey? key)
    {
        var entry = new RegistryBackupEntry
        {
            Hive = hive,
            SubKey = subKey,
            ValueName = valueName,
            Existed = false
        };

        if (key == null) return entry;

        object? raw = key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (raw == null) return entry;

        var kind = key.GetValueKind(valueName);
        entry.Existed = true;
        entry.ValueKind = kind.ToString();

        switch (kind)
        {
            case RegistryValueKind.DWord:
                entry.IntValue = Convert.ToInt32(raw);
                break;
            case RegistryValueKind.QWord:
                entry.LongValue = Convert.ToInt64(raw);
                break;
            case RegistryValueKind.Binary:
                if (raw is byte[] bytes)
                    entry.BinaryBase64 = Convert.ToBase64String(bytes);
                break;
            case RegistryValueKind.MultiString:
                if (raw is string[] arr)
                    entry.MultiStringValue = arr;
                break;
            default:
                entry.StringValue = raw.ToString();
                break;
        }

        return entry;
    }

    public static (bool Success, string? Error) RestoreRegistryEntry(RegistryBackupEntry entry)
    {
        try
        {
            using var root = OpenHive(entry.Hive);
            using var key = root.OpenSubKey(entry.SubKey, true);

            if (!entry.Existed)
            {
                if (key != null && key.GetValue(entry.ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) != null)
                    key.DeleteValue(entry.ValueName, false);
                return (true, null);
            }

            using var target = key ?? root.CreateSubKey(entry.SubKey, true);
            if (target == null)
                return (false, "无法打开注册表键");

            if (!Enum.TryParse<RegistryValueKind>(entry.ValueKind, out var kind))
                kind = RegistryValueKind.String;

            object value = kind switch
            {
                RegistryValueKind.DWord => entry.IntValue ?? 0,
                RegistryValueKind.QWord => entry.LongValue ?? 0L,
                RegistryValueKind.Binary => string.IsNullOrEmpty(entry.BinaryBase64)
                    ? Array.Empty<byte>()
                    : Convert.FromBase64String(entry.BinaryBase64),
                RegistryValueKind.MultiString => entry.MultiStringValue ?? Array.Empty<string>(),
                _ => entry.StringValue ?? ""
            };

            target.SetValue(entry.ValueName, value, kind);
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    #endregion

    #region 服务与计划任务精简/还原

    private static int StopServicesGracefully(IReadOnlyList<string> serviceNames)
    {
        if (serviceNames.Count == 0) return 0;
        int stopped = 0;
        IntPtr scm = IntPtr.Zero;
        try
        {
            scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero) return 0;

            foreach (var name in serviceNames)
            {
                IntPtr svc = IntPtr.Zero;
                try
                {
                    svc = OpenServiceW(scm, name, SERVICE_QUERY_STATUS | SERVICE_STOP);
                    if (svc == IntPtr.Zero) continue;
                    if (!QueryServiceStatus(svc, out var st) || st.dwCurrentState != SERVICE_RUNNING)
                        continue;

                    ControlService(svc, SERVICE_CONTROL_STOP, out _);
                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < 2000)
                    {
                        if (QueryServiceStatus(svc, out var cur) && cur.dwCurrentState == SERVICE_STOPPED)
                            break;
                        Thread.Sleep(120);
                    }
                    stopped++;
                }
                catch { }
                finally
                {
                    if (svc != IntPtr.Zero) CloseServiceHandle(svc);
                }
            }
        }
        catch { }
        finally
        {
            if (scm != IntPtr.Zero) CloseServiceHandle(scm);
        }

        return stopped;
    }

    private static (int ExitCode, string Output) RunSchTasks(string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "schtasks.exe"),
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p == null) return (-1, "");
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(3000))
            {
                try { p.Kill(); } catch { }
                return (-1, "");
            }
            string stdout = outTask.Wait(1000) ? outTask.Result : "";
            _ = errTask;
            return (p.ExitCode, stdout);
        }
        catch
        {
            return (-1, "");
        }
    }

    private static int DisableScheduledTasks(IReadOnlyList<string> taskPaths, List<string> disabledTasksOut)
    {
        int count = 0;
        foreach (var task in taskPaths)
        {
            try
            {
                var (qCode, qOut) = RunSchTasks($"/Query /TN \"{task}\" /FO CSV /NH");
                if (qCode != 0 || string.IsNullOrWhiteSpace(qOut)) continue;
                // 跳过已是 Disabled / 已禁用 的任务，确保还原时不会误启用用户原本关闭的任务
                if (qOut.Contains("Disabled", StringComparison.OrdinalIgnoreCase) ||
                    qOut.Contains("已禁用", StringComparison.OrdinalIgnoreCase))
                    continue;

                var (cCode, _) = RunSchTasks($"/Change /TN \"{task}\" /Disable");
                if (cCode == 0)
                {
                    disabledTasksOut.Add(task);
                    count++;
                }
            }
            catch { }
        }
        return count;
    }

    public static (int Restored, int Failed) RestoreScheduledTasks(IEnumerable<string> taskPaths)
    {
        int restored = 0;
        int failed = 0;
        foreach (var task in taskPaths)
        {
            try
            {
                var (code, _) = RunSchTasks($"/Change /TN \"{task}\" /Enable");
                if (code == 0) restored++;
                else failed++;
            }
            catch
            {
                failed++;
            }
        }
        return (restored, failed);
    }

    #endregion

    #region 安全文件清理与预扫描

    private static bool IsReparsePoint(FileSystemInfo fsi)
    {
        try { return (fsi.Attributes & FileAttributes.ReparsePoint) != 0; }
        catch { return true; }
    }

    public static long EstimateJunkBytes(string userTemp, string userLocalAppData, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        long total = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Scan(string path, string? pattern, bool recursive, TimeSpan? overrideAge = null)
        {
            if (ct.IsCancellationRequested || sw.ElapsedMilliseconds > 2500) return;
            if (string.IsNullOrWhiteSpace(path)) return;
            string norm;
            try { norm = Path.GetFullPath(path).TrimEnd('\\'); }
            catch { return; }
            if (!seen.Add(norm)) return;
            total += MeasureDirectorySafe(norm, pattern, recursive, overrideAge ?? ActiveFileGrace, sw, ct);
        }

        Scan(userTemp, null, true);
        if (!string.IsNullOrWhiteSpace(userLocalAppData))
        {
            Scan(Path.Combine(userLocalAppData, "Temp"), null, true);
            Scan(Path.Combine(userLocalAppData, "D3DSCache"), null, true);
            Scan(Path.Combine(userLocalAppData, "NVIDIA", "DXCache"), null, true);
            Scan(Path.Combine(userLocalAppData, "NVIDIA", "GLCache"), null, true);
            Scan(Path.Combine(userLocalAppData, "AMD", "DxCache"), null, true);
            Scan(Path.Combine(userLocalAppData, "Intel", "ShaderCache"), null, true);
            Scan(Path.Combine(userLocalAppData, "CrashDumps"), null, true);
            Scan(Path.Combine(userLocalAppData, "Microsoft", "Windows", "Explorer"), "thumbcache_*.db", false);
            Scan(Path.Combine(userLocalAppData, "Microsoft", "Windows", "WER", "ReportQueue"), null, true);
            Scan(Path.Combine(userLocalAppData, "Microsoft", "Windows", "WER", "ReportArchive"), null, true);
        }

        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string progData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        Scan(Path.Combine(winDir, "Temp"), null, true);
        Scan(Path.Combine(winDir, "Prefetch"), "*.pf", false, PrefetchGrace);
        Scan(Path.Combine(progData, "Microsoft", "Windows", "WER", "ReportQueue"), null, true);
        Scan(Path.Combine(progData, "Microsoft", "Windows", "WER", "ReportArchive"), null, true);
        Scan(Path.Combine(progData, "Microsoft", "Windows", "WER", "Temp"), null, true);
        Scan(Path.Combine(winDir, "SoftwareDistribution", "Download"), null, true);
        Scan(Path.Combine(winDir, "SoftwareDistribution", "DeliveryOptimization", "Cache"), null, true);

        return total;
    }

    private static long MeasureDirectorySafe(string rootDir, string? filePattern, bool recursive, TimeSpan minAge, Stopwatch sw, CancellationToken ct)
    {
        long bytes = 0;
        try
        {
            var rootInfo = new DirectoryInfo(rootDir);
            if (!rootInfo.Exists || IsReparsePoint(rootInfo)) return 0;

            var stack = new Stack<DirectoryInfo>();
            stack.Push(rootInfo);
            string pattern = string.IsNullOrEmpty(filePattern) ? "*" : filePattern;
            DateTime cutoff = DateTime.UtcNow - minAge;

            while (stack.Count > 0 && !ct.IsCancellationRequested && sw.ElapsedMilliseconds <= 2500)
            {
                var dir = stack.Pop();
                try
                {
                    foreach (var fi in dir.EnumerateFiles(pattern))
                    {
                        if (ct.IsCancellationRequested || sw.ElapsedMilliseconds > 2500) break;
                        try
                        {
                            if (IsReparsePoint(fi)) continue;
                            var latest = fi.LastWriteTimeUtc > fi.CreationTimeUtc ? fi.LastWriteTimeUtc : fi.CreationTimeUtc;
                            if (latest > cutoff) continue;
                            bytes += fi.Length;
                        }
                        catch { }
                    }
                }
                catch { }

                if (!recursive) continue;
                try
                {
                    foreach (var sub in dir.EnumerateDirectories())
                    {
                        if (!IsReparsePoint(sub))
                            stack.Push(sub);
                    }
                }
                catch { }
            }
        }
        catch { }

        return bytes;
    }

    public static long CleanDirectorySafe(string rootDir, string? filePattern, bool recursive, TimeSpan minAge)
    {
        long freed = 0;
        try
        {
            var rootInfo = new DirectoryInfo(rootDir);
            if (!rootInfo.Exists || IsReparsePoint(rootInfo)) return 0;

            var stack = new Stack<DirectoryInfo>();
            var dirsPostOrder = new List<DirectoryInfo>();
            stack.Push(rootInfo);
            string pattern = string.IsNullOrEmpty(filePattern) ? "*" : filePattern;
            DateTime cutoff = minAge > TimeSpan.Zero ? DateTime.UtcNow - minAge : DateTime.MaxValue;

            while (stack.Count > 0)
            {
                var dir = stack.Pop();
                if (!ReferenceEquals(dir, rootInfo))
                    dirsPostOrder.Add(dir);

                try
                {
                    foreach (var fi in dir.EnumerateFiles(pattern))
                    {
                        try
                        {
                            if (IsReparsePoint(fi)) continue;
                            if (minAge > TimeSpan.Zero)
                            {
                                var latest = fi.LastWriteTimeUtc > fi.CreationTimeUtc ? fi.LastWriteTimeUtc : fi.CreationTimeUtc;
                                if (latest > cutoff) continue;
                            }

                            long len = fi.Length;
                            if ((fi.Attributes & FileAttributes.ReadOnly) != 0)
                                fi.Attributes &= ~FileAttributes.ReadOnly;
                            fi.Delete();
                            freed += len;
                        }
                        catch { }
                    }
                }
                catch { }

                if (!recursive) continue;
                try
                {
                    foreach (var sub in dir.EnumerateDirectories())
                    {
                        if (!IsReparsePoint(sub))
                            stack.Push(sub);
                    }
                }
                catch { }
            }

            if (recursive)
            {
                for (int i = dirsPostOrder.Count - 1; i >= 0; i--)
                {
                    var d = dirsPostOrder[i];
                    try
                    {
                        if (d.Exists && !IsReparsePoint(d) && !d.EnumerateFileSystemInfos().Any())
                            d.Delete(false);
                    }
                    catch { }
                }
            }
        }
        catch { }

        return freed;
    }

    /// <summary>安全清理 Windows 更新与传递优化下载缓存（若 wuauserv 运行中则临时暂停，清理完毕立即恢复启动）。</summary>
    private static long CleanWindowsUpdateCache()
    {
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string dlDir = Path.Combine(winDir, @"SoftwareDistribution\Download");
        string doCacheDir = Path.Combine(winDir, @"SoftwareDistribution\DeliveryOptimization\Cache");
        if (!Directory.Exists(dlDir) && !Directory.Exists(doCacheDir)) return 0;

        IntPtr scm = IntPtr.Zero;
        IntPtr svc = IntPtr.Zero;
        bool wasRunning = false;

        try
        {
            scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
            if (scm != IntPtr.Zero)
            {
                svc = OpenServiceW(scm, "wuauserv", SERVICE_QUERY_STATUS | SERVICE_STOP | SERVICE_START);
                if (svc != IntPtr.Zero && QueryServiceStatus(svc, out var status) && status.dwCurrentState == SERVICE_RUNNING)
                {
                    wasRunning = true;
                    ControlService(svc, SERVICE_CONTROL_STOP, out _);
                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < 6000)
                    {
                        if (QueryServiceStatus(svc, out var st) && st.dwCurrentState == SERVICE_STOPPED)
                            break;
                        Thread.Sleep(200);
                    }
                }
            }

            long freed = 0;
            if (Directory.Exists(dlDir))
                freed += CleanDirectorySafe(dlDir, null, true, TimeSpan.Zero);
            if (Directory.Exists(doCacheDir))
                freed += CleanDirectorySafe(doCacheDir, null, true, TimeSpan.Zero);
            return freed;
        }
        finally
        {
            if (wasRunning && svc != IntPtr.Zero)
            {
                try { StartServiceW(svc, 0, IntPtr.Zero); } catch { }
            }
            if (svc != IntPtr.Zero) CloseServiceHandle(svc);
            if (scm != IntPtr.Zero) CloseServiceHandle(scm);
        }
    }

    #endregion

    #region 沙盒自检（--optimize-selftest，不改动真实系统设置）

    public static int RunSelfTest(string? logPath, string? passwordCandidate = null)
    {
        var sb = new StringBuilder();
        bool allOk = true;

        void Assert(bool cond, string label, string detail = "")
        {
            if (!cond) allOk = false;
            sb.AppendLine($"[{(cond ? "PASS" : "FAIL")}] {label}{(string.IsNullOrEmpty(detail) ? "" : " — " + detail)}");
        }

        string guid = Guid.NewGuid().ToString("N");
        string sandboxReg = $@"Software\AuraDock_OptimizerSelfTest_{guid}";
        string absentReg = $@"Software\AuraDock_OptimizerSelfTestAbsent_{guid}";
        string sandboxDir = Path.Combine(Path.GetTempPath(), $"AuraDock_OptSelfTest_{guid}");

        try
        {
            // 1. OS 识别与 26 步清单校验
            var os = SystemOptimizerCatalog.DetectOs();
            Assert(os.BuildNumber > 10000, "DetectOs BuildNumber", os.FullLabel);
            Assert(os.IsWindows11 == (os.BuildNumber >= 22000), "DetectOs Win11 flag", os.ShortBadge);

            var win11Steps = SystemOptimizerCatalog.GetStepsForBuild(26200);
            var win10Steps = SystemOptimizerCatalog.GetStepsForBuild(19045);
            Assert(win11Steps.Count == 26 && win11Steps.Any(s => s.Id == "win11_shell_user") && !win11Steps.Any(s => s.Id == "win10_shell_user"),
                "Win11 catalog selection", $"count={win11Steps.Count}");
            Assert(win10Steps.Count == 26 && win10Steps.Any(s => s.Id == "win10_shell_user") && !win10Steps.Any(s => s.Id == "win11_shell_user"),
                "Win10 catalog selection", $"count={win10Steps.Count}");

            // 2. 密码门与彩蛋解码一致性校验（拒绝错误密码；彩蛋返回值必须通过哈希校验）
            Assert(!SystemOptimizerService.VerifyAccessPassword(""), "Password rejects empty");
            Assert(!SystemOptimizerService.VerifyAccessPassword("123456"), "Password rejects wrong");
            Assert(SystemOptimizerService.VerifyAccessPassword(SystemOptimizerService.RevealEasterEggPassword()),
                "Easter egg reveals valid optimizer password");
            if (!string.IsNullOrEmpty(passwordCandidate))
                Assert(SystemOptimizerService.VerifyAccessPassword(passwordCandidate), "Password accepts configured key");

            // 3. 注册表备份 -> 修改 -> OnlyIfSubKeyExists 跳过 -> 校验 -> 无损还原（仅隔离沙盒键）
            using (var hku = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64))
            using (var k = hku.CreateSubKey(sandboxReg, true))
            {
                k.SetValue("ExistingInt", 42, RegistryValueKind.DWord);
                k.SetValue("ExistingStr", "hello", RegistryValueKind.String);
                k.SetValue("ExistingExp", "%SystemRoot%\\test", RegistryValueKind.ExpandString);
            }

            var tweaks = new List<RegistryTweakSpec>
            {
                new("HKCU", sandboxReg, "ExistingInt", RegistryValueKind.DWord, 0),
                new("HKCU", sandboxReg, "ExistingStr", RegistryValueKind.String, "modified"),
                new("HKCU", sandboxReg, "ExistingExp", RegistryValueKind.ExpandString, "%TEMP%\\x"),
                new("HKCU", sandboxReg, "NewStr", RegistryValueKind.String, "opt"),
                new("HKCU", sandboxReg, "MaxDword", RegistryValueKind.DWord, unchecked((int)0xFFFFFFFF)),
                new("HKCU", absentReg, "ShouldSkip", RegistryValueKind.DWord, 0, OnlyIfSubKeyExists: true)
            };

            var backups = new List<RegistryBackupEntry>();
            var (applied, skippedAbsent, failed, err) = ApplyRegistryTweaks(tweaks, backups);
            Assert(applied == 5 && skippedAbsent == 1 && failed == 0, "Sandbox ApplyRegistryTweaks + OnlyIfSubKeyExists",
                $"applied={applied}, skipped={skippedAbsent}, failed={failed}, err={err}");

            using (var hku = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64))
            {
                using var absent = hku.OpenSubKey(absentReg, false);
                Assert(absent == null, "OnlyIfSubKeyExists did not create absent key");

                using var k = hku.OpenSubKey(sandboxReg, false);
                Assert(k != null && (int)k.GetValue("ExistingInt")! == 0, "Applied ExistingInt == 0");
                Assert(k != null && (string)k.GetValue("NewStr")! == "opt", "Applied NewStr == opt");
                Assert(k != null && (int)k.GetValue("MaxDword")! == unchecked((int)0xFFFFFFFF), "Applied MaxDword == 0xFFFFFFFF");
            }

            string json = JsonSerializer.Serialize(backups);
            var restoredList = JsonSerializer.Deserialize<List<RegistryBackupEntry>>(json) ?? new();
            int restoreFail = 0;
            foreach (var b in restoredList)
            {
                var (ok, _) = RestoreRegistryEntry(b);
                if (!ok) restoreFail++;
            }
            Assert(restoreFail == 0, "Sandbox RestoreRegistryEntry", $"failures={restoreFail}");

            using (var hku = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64))
            using (var k = hku.OpenSubKey(sandboxReg, false))
            {
                Assert(k != null && (int)k.GetValue("ExistingInt")! == 42, "Restored ExistingInt == 42");
                Assert(k != null && (string)k.GetValue("ExistingStr")! == "hello", "Restored ExistingStr == hello");
                Assert(k != null && k.GetValueKind("ExistingExp") == RegistryValueKind.ExpandString
                    && (string)k.GetValue("ExistingExp", null, RegistryValueOptions.DoNotExpandEnvironmentNames)! == "%SystemRoot%\\test",
                    "Restored ExistingExp unexpanded");
                Assert(k != null && k.GetValue("NewStr") == null, "Restored deleted NewStr");
                Assert(k != null && k.GetValue("MaxDword") == null, "Restored deleted MaxDword");
            }

            // 4. 安全目录清理（保留新文件，删除旧文件与空子目录，不删根目录）
            Directory.CreateDirectory(Path.Combine(sandboxDir, "nested"));
            string old1 = Path.Combine(sandboxDir, "old_file.tmp");
            string old2 = Path.Combine(sandboxDir, "nested", "old2.tmp");
            string fresh = Path.Combine(sandboxDir, "fresh_file.tmp");
            File.WriteAllBytes(old1, new byte[1024]);
            File.WriteAllBytes(old2, new byte[512]);
            File.WriteAllBytes(fresh, new byte[256]);
            var twoHoursAgo = DateTime.UtcNow.AddHours(-2);
            File.SetCreationTimeUtc(old1, twoHoursAgo);
            File.SetLastWriteTimeUtc(old1, twoHoursAgo);
            File.SetCreationTimeUtc(old2, twoHoursAgo);
            File.SetLastWriteTimeUtc(old2, twoHoursAgo);

            long freed = CleanDirectorySafe(sandboxDir, null, true, ActiveFileGrace);
            Assert(freed == 1536, "CleanDirectorySafe exact freed bytes", $"freed={freed}");
            Assert(!File.Exists(old1) && !File.Exists(old2), "Old temp files removed");
            Assert(!Directory.Exists(Path.Combine(sandboxDir, "nested")), "Empty nested dir removed");
            Assert(File.Exists(fresh) && Directory.Exists(sandboxDir), "Fresh file & root dir preserved");

            // 5. 基线快照首次写入保护逻辑
            var merged = SystemOptimizerService.MergeBaselineEntries(
                new[] { new RegistryBackupEntry { Hive = "HKCU", SubKey = "A", ValueName = "V", Existed = true, IntValue = 1 } },
                new[]
                {
                    new RegistryBackupEntry { Hive = "HKCU", SubKey = "A", ValueName = "V", Existed = true, IntValue = 99 },
                    new RegistryBackupEntry { Hive = "HKCU", SubKey = "B", ValueName = "W", Existed = false }
                });
            Assert(merged.Count == 2 && merged.First(e => e.SubKey == "A").IntValue == 1, "Baseline merge keeps original value");
        }
        catch (Exception ex)
        {
            allOk = false;
            sb.AppendLine($"[FAIL] Exception: {ex}");
        }
        finally
        {
            try
            {
                using var hku = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
                hku.DeleteSubKeyTree(sandboxReg, false);
                hku.DeleteSubKeyTree(absentReg, false);
            }
            catch { }

            try
            {
                if (Directory.Exists(sandboxDir))
                    Directory.Delete(sandboxDir, true);
            }
            catch { }
        }

        string summary = $"OVERALL: {(allOk ? "PASS" : "FAIL")}\r\n{sb}";
        if (!string.IsNullOrWhiteSpace(logPath))
        {
            try
            {
                var dir = Path.GetDirectoryName(logPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(logPath, summary, Encoding.UTF8);
            }
            catch { }
        }

        return allOk ? 0 : 1;
    }

    #endregion
}
