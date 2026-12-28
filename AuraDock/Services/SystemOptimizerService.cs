using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AuraDock.Models;

namespace AuraDock.Services;

/// <summary>一键系统优化编排服务（密码门校验、预检、按需 UAC 提权工作进程、NamedPipe 实时流进度、基线备份与无损还原）。</summary>
public sealed class SystemOptimizerService
{
    public static SystemOptimizerService Instance { get; } = new();

    private const string AccessGateSalt = "AuraDock.Optimizer.Gate.v1:";
    private static readonly byte[] AccessGateDigest =
    {
        0x65, 0x51, 0x4A, 0xE1, 0xBB, 0x2F, 0xC3, 0x2A,
        0x96, 0xF8, 0x29, 0x66, 0x20, 0x09, 0x02, 0xD1,
        0xA9, 0xEB, 0x36, 0x73, 0x95, 0x5B, 0x19, 0xE5,
        0xFB, 0x2A, 0x47, 0x25, 0x62, 0x8E, 0x43, 0xB2
    };

    private static readonly byte[] EasterEggKey = { 0x5A, 0x3C, 0x71, 0x2F, 0x93, 0x4E, 0x1D, 0x86 };
    private static readonly byte[] EasterEggMask = { 0x3B, 0x0F, 0x41, 0x16, 0xA6, 0x7B, 0x2D, 0xB0, 0x68, 0x0A, 0x42 };

    /// <summary>连点左上角应用图标 10 次后解锁彩蛋弹窗中的优化密码（运行时 XOR 解码，源码无明文）。</summary>
    public static string RevealEasterEggPassword()
    {
        var raw = new byte[EasterEggMask.Length];
        for (int i = 0; i < raw.Length; i++)
            raw[i] = (byte)(EasterEggMask[i] ^ EasterEggKey[i % EasterEggKey.Length]);
        return Encoding.UTF8.GetString(raw);
    }

    /// <summary>校验一键系统优化功能专属访问密码（加盐 SHA-256 常量时间比对，不落明文密码）。</summary>
    public static bool VerifyAccessPassword(string? input)
    {
        if (string.IsNullOrEmpty(input)) return false;
        byte[] computed = SHA256.HashData(Encoding.UTF8.GetBytes(AccessGateSalt + input));
        return CryptographicOperations.FixedTimeEquals(computed, AccessGateDigest);
    }

    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public string BackupFilePath
    {
        get
        {
            var folder = App.Current?.ConfigStore?.Folder
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AuraDock");
            return Path.Combine(folder, "optimizer_backup.json");
        }
    }

    public static bool IsRunningAsAdministrator()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    public bool HasBackup()
    {
        var snap = LoadBackup();
        return snap != null && (snap.Entries.Count > 0 || snap.DisabledTasks.Count > 0);
    }

    public OptimizerBackupSnapshot? LoadBackup()
    {
        try
        {
            var path = BackupFilePath;
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<OptimizerBackupSnapshot>(File.ReadAllText(path), JsonOpts);
        }
        catch { return null; }
    }

    /// <summary>首次基线保护：同一注册表项永远只保留首次优化前的原始值，避免重复点击覆盖默认基线。</summary>
    public static List<RegistryBackupEntry> MergeBaselineEntries(
        IEnumerable<RegistryBackupEntry> existing,
        IEnumerable<RegistryBackupEntry> incoming)
    {
        var map = new Dictionary<string, RegistryBackupEntry>(StringComparer.OrdinalIgnoreCase);
        var ordered = new List<RegistryBackupEntry>();

        foreach (var e in existing)
        {
            if (map.TryAdd(e.KeyIdentity, e))
                ordered.Add(e);
        }

        foreach (var e in incoming)
        {
            if (map.TryAdd(e.KeyIdentity, e))
                ordered.Add(e);
        }

        return ordered;
    }

    private void SaveBaselineBackup(
        IEnumerable<RegistryBackupEntry> newEntries,
        IEnumerable<string> newDisabledTasks,
        string osLabel)
    {
        try
        {
            var existing = LoadBackup();
            var merged = MergeBaselineEntries(existing?.Entries ?? new List<RegistryBackupEntry>(), newEntries);
            var tasks = (existing?.DisabledTasks ?? new List<string>())
                .Concat(newDisabledTasks)
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (merged.Count == 0 && tasks.Count == 0) return;

            var snap = new OptimizerBackupSnapshot
            {
                Version = 2,
                CreatedAtUtc = existing?.CreatedAtUtc ?? DateTime.UtcNow,
                OsLabel = !string.IsNullOrWhiteSpace(existing?.OsLabel) ? existing.OsLabel : osLabel,
                Entries = merged,
                DisabledTasks = tasks
            };

            var path = BackupFilePath;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(snap, JsonOpts), Utf8NoBom);
            File.Copy(tmp, path, true);
            File.Delete(tmp);
        }
        catch { }
    }

    private void DeleteBackup()
    {
        try
        {
            var path = BackupFilePath;
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    public Task<OptimizerPreScanResult> PreScanAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var os = SystemOptimizerCatalog.DetectOs();
            var steps = SystemOptimizerCatalog.GetStepsForOs(os);
            long junk = SystemOptimizerEngine.EstimateJunkBytes(
                Path.GetTempPath(),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                ct);
            var backup = LoadBackup();

            return new OptimizerPreScanResult
            {
                OsInfo = os,
                EstimatedJunkBytes = junk,
                StepCount = steps.Count,
                HasBackup = backup != null && backup.Entries.Count > 0,
                BackupCreatedUtc = backup?.CreatedAtUtc,
                BackupEntryCount = backup?.Entries.Count ?? 0
            };
        }, ct);
    }

    #region 一键优化流程

    public async Task<OptimizerRunResult> RunOptimizeAsync(IProgress<OptimizerUiProgress> progress, CancellationToken ct = default)
    {
        var os = SystemOptimizerCatalog.DetectOs();
        var steps = SystemOptimizerCatalog.GetStepsForOs(os);
        var userSteps = steps.Where(s => !s.RequiresAdmin).ToList();
        var adminSteps = steps.Where(s => s.RequiresAdmin).ToList();
        int totalSteps = steps.Count;
        string userLocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        double totalWeight = steps.Sum(s => (double)Math.Max(120, s.EstimatedMs));
        var stepWeightById = steps.ToDictionary(s => s.Id, s => (double)Math.Max(120, s.EstimatedMs));

        bool isAdmin = IsRunningAsAdministrator();
        NamedPipeServerStream? pipe = null;
        Process? workerProc = null;

        // 先获取 UAC 授权（若用户点取消则直接返回，绝不做任何局部改动）
        if (!isAdmin)
        {
            var (ok, createdPipe, proc, uacCancelled, err) = await StartElevatedWorkerAsync(ct);
            if (!ok)
            {
                return new OptimizerRunResult
                {
                    Mode = OptimizerLaunchMode.Optimize,
                    Cancelled = true,
                    CancelledByUac = uacCancelled,
                    Success = false,
                    StepsTotal = totalSteps,
                    ErrorMessage = err
                };
            }
            pipe = createdPipe;
            workerProc = proc;
        }

        var swTotal = Stopwatch.StartNew();
        var logs = new List<OptimizerStepLog>();
        var collectedBackups = new List<RegistryBackupEntry>();
        var collectedTasks = new List<string>();
        int completed = 0;
        int succeeded = 0;
        int skipped = 0;
        long totalFreed = 0;
        double completedWeight = 0;
        bool needsExplorer = false;
        string? fatalError = null;

        double CalcRemainingSeconds(double doneWeight)
        {
            double remainWeight = Math.Max(0, totalWeight - doneWeight);
            if (remainWeight <= 0) return 0;
            double msPerWeight = doneWeight > 200
                ? Math.Clamp(swTotal.Elapsed.TotalMilliseconds / doneWeight, 0.75, 4.0)
                : 1.0;
            return Math.Max(0.4, (remainWeight * msPerWeight) / 1000.0);
        }

        try
        {
            return await Task.Run(async () =>
            {
                // 若使用提权子进程，先初始化流，待用户态步骤完成后再发送 init 以避免后台缓冲抢跑
                StreamReader? reader = null;
                StreamWriter? writer = null;
                if (pipe != null)
                {
                    reader = new StreamReader(pipe, Utf8NoBom, false, 4096, leaveOpen: true);
                    writer = new StreamWriter(pipe, Utf8NoBom, 4096, leaveOpen: true) { AutoFlush = true };
                }

                // 1) 执行用户态步骤
                foreach (var step in userSteps)
                {
                    ct.ThrowIfCancellationRequested();
                    double w = Math.Max(120, step.EstimatedMs);

                    progress.Report(new OptimizerUiProgress
                    {
                        CompletedSteps = completed,
                        TotalSteps = totalSteps,
                        CurrentStepIndex = completed + 1,
                        CurrentStepId = step.Id,
                        CurrentTitle = step.Title,
                        PhaseText = "正在优化",
                        ProgressRatio = completedWeight / totalWeight,
                        EstimatedRemainingSeconds = CalcRemainingSeconds(completedWeight),
                        TotalFreedBytes = totalFreed
                    });

                    var stepSw = Stopwatch.StartNew();
                    var (ok, detail, freed, backups, disabledTasks) = SystemOptimizerEngine.ExecuteStep(step, userLocalAppData);
                    if (backups.Count > 0) collectedBackups.AddRange(backups);
                    if (disabledTasks.Count > 0) collectedTasks.AddRange(disabledTasks);

                    int paceTarget = step.Kind == OptimizerStepKind.RegistryTweaks ? 120 : 0;
                    if (paceTarget > 0 && stepSw.ElapsedMilliseconds < paceTarget)
                        await Task.Delay(paceTarget - (int)stepSw.ElapsedMilliseconds, ct);

                    completed++;
                    completedWeight += w;
                    totalFreed += freed;
                    if (ok)
                    {
                        succeeded++;
                        if (step.NeedsExplorerRefresh) needsExplorer = true;
                    }
                    else
                    {
                        skipped++;
                    }

                    var log = new OptimizerStepLog(step.Title, ok, detail, freed);
                    logs.Add(log);

                    progress.Report(new OptimizerUiProgress
                    {
                        CompletedSteps = completed,
                        TotalSteps = totalSteps,
                        CurrentStepIndex = completed,
                        CurrentStepId = step.Id,
                        CurrentTitle = step.Title,
                        PhaseText = "正在优化",
                        ProgressRatio = Math.Min(0.99, completedWeight / totalWeight),
                        EstimatedRemainingSeconds = CalcRemainingSeconds(completedWeight),
                        TotalFreedBytes = totalFreed,
                        LogLine = $"{step.Title} · {detail}",
                        LogSuccess = ok,
                        LogFreedBytes = freed
                    });
                }

                // 2) 执行管理员态步骤（直接本进程 或 读取提权子进程管道流）
                if (isAdmin)
                {
                    foreach (var step in adminSteps)
                    {
                        ct.ThrowIfCancellationRequested();
                        double w = Math.Max(120, step.EstimatedMs);

                        progress.Report(new OptimizerUiProgress
                        {
                            CompletedSteps = completed,
                            TotalSteps = totalSteps,
                            CurrentStepIndex = completed + 1,
                            CurrentStepId = step.Id,
                            CurrentTitle = step.Title,
                            PhaseText = "正在优化系统项",
                            ProgressRatio = completedWeight / totalWeight,
                            EstimatedRemainingSeconds = CalcRemainingSeconds(completedWeight),
                            TotalFreedBytes = totalFreed
                        });

                        var stepSw = Stopwatch.StartNew();
                        var (ok, detail, freed, backups, disabledTasks) = SystemOptimizerEngine.ExecuteStep(step, userLocalAppData);
                        if (backups.Count > 0) collectedBackups.AddRange(backups);
                        if (disabledTasks.Count > 0) collectedTasks.AddRange(disabledTasks);

                        int paceTarget = step.Kind is OptimizerStepKind.RegistryTweaks or OptimizerStepKind.DnsFlush ? 120 : 0;
                        if (paceTarget > 0 && stepSw.ElapsedMilliseconds < paceTarget)
                            await Task.Delay(paceTarget - (int)stepSw.ElapsedMilliseconds, ct);

                        completed++;
                        completedWeight += w;
                        totalFreed += freed;
                        if (ok)
                        {
                            succeeded++;
                            if (step.NeedsExplorerRefresh) needsExplorer = true;
                        }
                        else
                        {
                            skipped++;
                        }

                        var log = new OptimizerStepLog(step.Title, ok, detail, freed);
                        logs.Add(log);

                        progress.Report(new OptimizerUiProgress
                        {
                            CompletedSteps = completed,
                            TotalSteps = totalSteps,
                            CurrentStepIndex = completed,
                            CurrentStepId = step.Id,
                            CurrentTitle = step.Title,
                            PhaseText = "正在优化系统项",
                            ProgressRatio = Math.Min(0.99, completedWeight / totalWeight),
                            EstimatedRemainingSeconds = CalcRemainingSeconds(completedWeight),
                            TotalFreedBytes = totalFreed,
                            LogLine = $"{step.Title} · {detail}",
                            LogSuccess = ok,
                            LogFreedBytes = freed
                        });
                    }
                }
                else if (reader != null && writer != null)
                {
                    var initMsg = new OptimizerIpcMessage
                    {
                        Type = "init",
                        Mode = "optimize",
                        UserLocalAppData = userLocalAppData,
                        OsBuild = os.BuildNumber
                    };
                    await writer.WriteLineAsync(JsonSerializer.Serialize(initMsg));

                    var adminStepMap = adminSteps.ToDictionary(s => s.Id);
                    while (true)
                    {
                        string? line = await reader.ReadLineAsync(ct);
                        if (line == null) break;
                        var msg = JsonSerializer.Deserialize<OptimizerIpcMessage>(line);
                        if (msg == null) continue;

                        if (msg.Type == "step_start")
                        {
                            progress.Report(new OptimizerUiProgress
                            {
                                CompletedSteps = completed,
                                TotalSteps = totalSteps,
                                CurrentStepIndex = Math.Min(totalSteps, completed + 1),
                                CurrentStepId = msg.StepId ?? "",
                                CurrentTitle = msg.Title ?? "正在应用系统优化",
                                PhaseText = "正在优化系统项",
                                ProgressRatio = Math.Min(0.98, completedWeight / totalWeight),
                                EstimatedRemainingSeconds = CalcRemainingSeconds(completedWeight),
                                TotalFreedBytes = totalFreed
                            });
                        }
                        else if (msg.Type == "backup")
                        {
                            if (msg.BackupEntries != null) collectedBackups.AddRange(msg.BackupEntries);
                            if (msg.DisabledTasks != null) collectedTasks.AddRange(msg.DisabledTasks);
                        }
                        else if (msg.Type == "step_done")
                        {
                            double w = msg.StepId != null && stepWeightById.TryGetValue(msg.StepId, out var wt) ? wt : 220;
                            completed++;
                            completedWeight += w;
                            totalFreed += msg.FreedBytes;

                            if (msg.Success)
                            {
                                succeeded++;
                                if (msg.StepId != null && adminStepMap.TryGetValue(msg.StepId, out var sp) && sp.NeedsExplorerRefresh)
                                    needsExplorer = true;
                            }
                            else
                            {
                                skipped++;
                            }

                            string title = msg.Title ?? "系统优化项";
                            string detail = msg.Detail ?? "";
                            logs.Add(new OptimizerStepLog(title, msg.Success, detail, msg.FreedBytes));

                            progress.Report(new OptimizerUiProgress
                            {
                                CompletedSteps = completed,
                                TotalSteps = totalSteps,
                                CurrentStepIndex = completed,
                                CurrentStepId = msg.StepId ?? "",
                                CurrentTitle = title,
                                PhaseText = "正在优化系统项",
                                ProgressRatio = Math.Min(0.99, completedWeight / totalWeight),
                                EstimatedRemainingSeconds = CalcRemainingSeconds(completedWeight),
                                TotalFreedBytes = totalFreed,
                                LogLine = string.IsNullOrEmpty(detail) ? title : $"{title} · {detail}",
                                LogSuccess = msg.Success,
                                LogFreedBytes = msg.FreedBytes
                            });
                        }
                        else if (msg.Type == "error")
                        {
                            fatalError = msg.Detail ?? "系统优化工作进程出现异常";
                            break;
                        }
                        else if (msg.Type == "complete")
                        {
                            break;
                        }
                    }
                }

                // 保存首次基线备份（不覆盖已有原始值）
                SaveBaselineBackup(collectedBackups, collectedTasks, os.ShortBadge);

                // 更新配置中的最近优化记录
                try
                {
                    var app = App.Current;
                    if (app?.Config != null && app.ConfigStore != null)
                    {
                        app.Config.Optimizer.LastOptimizedUtc = DateTime.UtcNow;
                        app.Config.Optimizer.LastOptimizedCount = succeeded;
                        app.Config.Optimizer.LastFreedBytes = totalFreed;
                        app.Config.Optimizer.LastOsLabel = os.ShortBadge;
                        app.ConfigStore.SaveNow(app.Config);
                    }
                }
                catch { }

                progress.Report(new OptimizerUiProgress
                {
                    CompletedSteps = totalSteps,
                    TotalSteps = totalSteps,
                    CurrentStepIndex = totalSteps,
                    CurrentStepId = "done",
                    CurrentTitle = "全部优化已完成",
                    PhaseText = "已完成",
                    ProgressRatio = 1.0,
                    EstimatedRemainingSeconds = 0,
                    TotalFreedBytes = totalFreed
                });

                swTotal.Stop();
                return new OptimizerRunResult
                {
                    Mode = OptimizerLaunchMode.Optimize,
                    Cancelled = false,
                    Success = fatalError == null,
                    StepsTotal = totalSteps,
                    StepsSucceeded = succeeded,
                    StepsSkipped = skipped,
                    FreedBytes = totalFreed,
                    ElapsedSeconds = Math.Max(0.1, swTotal.Elapsed.TotalSeconds),
                    NeedsExplorerRefresh = needsExplorer,
                    ErrorMessage = fatalError,
                    Logs = logs
                };
            }, ct);
        }
        finally
        {
            CleanupWorker(pipe, workerProc);
        }
    }

    #endregion

    #region 一键还原默认流程

    public async Task<OptimizerRunResult> RunRestoreAsync(IProgress<OptimizerUiProgress> progress, CancellationToken ct = default)
    {
        var snap = LoadBackup();
        if (snap == null || (snap.Entries.Count == 0 && snap.DisabledTasks.Count == 0))
        {
            return new OptimizerRunResult
            {
                Mode = OptimizerLaunchMode.Restore,
                Cancelled = false,
                Success = false,
                ErrorMessage = "未找到可还原的优化前备份快照。"
            };
        }

        var hkcuEntries = snap.Entries.Where(e => string.Equals(e.Hive, "HKCU", StringComparison.OrdinalIgnoreCase)).ToList();
        var hklmEntries = snap.Entries.Where(e => string.Equals(e.Hive, "HKLM", StringComparison.OrdinalIgnoreCase)).ToList();
        var restoreTasks = snap.DisabledTasks.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        int userBatches = hkcuEntries.Count > 0 ? Math.Min(4, Math.Max(1, (int)Math.Ceiling(hkcuEntries.Count / 8.0))) : 0;
        int sysBatches = hklmEntries.Count > 0 ? Math.Min(5, Math.Max(1, (int)Math.Ceiling(hklmEntries.Count / 8.0))) : 0;
        int taskBatches = restoreTasks.Count > 0 ? 1 : 0;
        int totalBatches = Math.Max(1, userBatches + sysBatches + taskBatches);

        bool isAdmin = IsRunningAsAdministrator();
        NamedPipeServerStream? pipe = null;
        Process? workerProc = null;

        if ((hklmEntries.Count > 0 || restoreTasks.Count > 0) && !isAdmin)
        {
            var (ok, createdPipe, proc, uacCancelled, err) = await StartElevatedWorkerAsync(ct);
            if (!ok)
            {
                return new OptimizerRunResult
                {
                    Mode = OptimizerLaunchMode.Restore,
                    Cancelled = true,
                    CancelledByUac = uacCancelled,
                    Success = false,
                    StepsTotal = totalBatches,
                    ErrorMessage = err
                };
            }
            pipe = createdPipe;
            workerProc = proc;
        }

        var sw = Stopwatch.StartNew();
        var logs = new List<OptimizerStepLog>();
        int done = 0;
        int succeeded = 0;
        int skipped = 0;
        bool allClean = true;

        try
        {
            return await Task.Run(async () =>
            {
                StreamReader? reader = null;
                StreamWriter? writer = null;
                if (pipe != null)
                {
                    reader = new StreamReader(pipe, Utf8NoBom, false, 4096, leaveOpen: true);
                    writer = new StreamWriter(pipe, Utf8NoBom, 4096, leaveOpen: true) { AutoFlush = true };
                }

                // 还原 HKCU
                if (hkcuEntries.Count > 0)
                {
                    int batchSize = Math.Max(1, (int)Math.Ceiling(hkcuEntries.Count / (double)userBatches));
                    int idx = 0;
                    for (int i = 0; i < hkcuEntries.Count; i += batchSize)
                    {
                        idx++;
                        int end = Math.Min(hkcuEntries.Count, i + batchSize);
                        string title = $"还原当前用户桌面与个性化设置（{end}/{hkcuEntries.Count}）";

                        progress.Report(new OptimizerUiProgress
                        {
                            CompletedSteps = done,
                            TotalSteps = totalBatches,
                            CurrentStepIndex = done + 1,
                            CurrentStepId = $"restore_user_{idx}",
                            CurrentTitle = title,
                            PhaseText = "正在还原",
                            ProgressRatio = done / (double)totalBatches,
                            EstimatedRemainingSeconds = Math.Max(0.4, (totalBatches - done) * 0.25)
                        });

                        var bsw = Stopwatch.StartNew();
                        int failCount = 0;
                        for (int j = i; j < end; j++)
                        {
                            var (ok, _) = SystemOptimizerEngine.RestoreRegistryEntry(hkcuEntries[j]);
                            if (!ok) failCount++;
                        }
                        if (bsw.ElapsedMilliseconds < 150)
                            await Task.Delay(150 - (int)bsw.ElapsedMilliseconds, ct);

                        done++;
                        bool okBatch = failCount == 0;
                        if (okBatch) succeeded++; else { skipped++; allClean = false; }
                        string detail = okBatch ? $"已还原 {end - i} 项" : $"部分跳过 {failCount} 项";
                        logs.Add(new OptimizerStepLog(title, okBatch, detail, 0));

                        progress.Report(new OptimizerUiProgress
                        {
                            CompletedSteps = done,
                            TotalSteps = totalBatches,
                            CurrentStepIndex = done,
                            CurrentStepId = $"restore_user_{idx}",
                            CurrentTitle = title,
                            PhaseText = "正在还原",
                            ProgressRatio = Math.Min(0.99, done / (double)totalBatches),
                            EstimatedRemainingSeconds = Math.Max(0.2, (totalBatches - done) * 0.25),
                            LogLine = $"{title} · {detail}",
                            LogSuccess = okBatch
                        });
                    }
                }

                // 还原 HKLM 与已禁用的遥测计划任务
                if (hklmEntries.Count > 0 || restoreTasks.Count > 0)
                {
                    if (isAdmin)
                    {
                        if (hklmEntries.Count > 0)
                        {
                            int batchSize = Math.Max(1, (int)Math.Ceiling(hklmEntries.Count / (double)Math.Max(1, sysBatches)));
                            int idx = 0;
                            for (int i = 0; i < hklmEntries.Count; i += batchSize)
                            {
                                idx++;
                                int end = Math.Min(hklmEntries.Count, i + batchSize);
                                string title = $"还原系统级策略与服务设置（{end}/{hklmEntries.Count}）";
                                var bsw = Stopwatch.StartNew();
                                int failCount = 0;
                                for (int j = i; j < end; j++)
                                {
                                    var (ok, _) = SystemOptimizerEngine.RestoreRegistryEntry(hklmEntries[j]);
                                    if (!ok) failCount++;
                                }
                                if (bsw.ElapsedMilliseconds < 120)
                                    await Task.Delay(120 - (int)bsw.ElapsedMilliseconds, ct);

                                done++;
                                bool okBatch = failCount == 0;
                                if (okBatch) succeeded++; else { skipped++; allClean = false; }
                                string detail = okBatch ? $"已还原 {end - i} 项" : $"部分跳过 {failCount} 项";
                                logs.Add(new OptimizerStepLog(title, okBatch, detail, 0));

                                progress.Report(new OptimizerUiProgress
                                {
                                    CompletedSteps = done,
                                    TotalSteps = totalBatches,
                                    CurrentStepIndex = done,
                                    CurrentStepId = $"restore_sys_{idx}",
                                    CurrentTitle = title,
                                    PhaseText = "正在还原系统项",
                                    ProgressRatio = Math.Min(0.99, done / (double)totalBatches),
                                    EstimatedRemainingSeconds = Math.Max(0.2, (totalBatches - done) * 0.25),
                                    LogLine = $"{title} · {detail}",
                                    LogSuccess = okBatch
                                });
                            }
                        }

                        if (restoreTasks.Count > 0)
                        {
                            string title = $"恢复遥测与体验改进计划任务（{restoreTasks.Count} 项）";
                            var (restored, failCount) = SystemOptimizerEngine.RestoreScheduledTasks(restoreTasks);
                            done++;
                            bool okBatch = failCount == 0;
                            if (okBatch) succeeded++; else { skipped++; allClean = false; }
                            string detail = okBatch ? $"已恢复 {restored} 项任务" : $"恢复 {restored}/{restoreTasks.Count} 项任务";
                            logs.Add(new OptimizerStepLog(title, okBatch, detail, 0));

                            progress.Report(new OptimizerUiProgress
                            {
                                CompletedSteps = done,
                                TotalSteps = totalBatches,
                                CurrentStepIndex = done,
                                CurrentStepId = "restore_tasks",
                                CurrentTitle = title,
                                PhaseText = "正在还原系统项",
                                ProgressRatio = Math.Min(0.99, done / (double)totalBatches),
                                EstimatedRemainingSeconds = 0.2,
                                LogLine = $"{title} · {detail}",
                                LogSuccess = okBatch
                            });
                        }
                    }
                    else if (reader != null && writer != null)
                    {
                        var initMsg = new OptimizerIpcMessage
                        {
                            Type = "init",
                            Mode = "restore",
                            RestoreEntries = hklmEntries,
                            RestoreTasks = restoreTasks
                        };
                        await writer.WriteLineAsync(JsonSerializer.Serialize(initMsg));

                        while (true)
                        {
                            string? line = await reader.ReadLineAsync(ct);
                            if (line == null) break;
                            var msg = JsonSerializer.Deserialize<OptimizerIpcMessage>(line);
                            if (msg == null) continue;

                            if (msg.Type == "step_start")
                            {
                                progress.Report(new OptimizerUiProgress
                                {
                                    CompletedSteps = done,
                                    TotalSteps = totalBatches,
                                    CurrentStepIndex = Math.Min(totalBatches, done + 1),
                                    CurrentStepId = msg.StepId ?? "",
                                    CurrentTitle = msg.Title ?? "正在还原系统设置",
                                    PhaseText = "正在还原系统项",
                                    ProgressRatio = Math.Min(0.98, done / (double)totalBatches),
                                    EstimatedRemainingSeconds = Math.Max(0.2, (totalBatches - done) * 0.25)
                                });
                            }
                            else if (msg.Type == "step_done")
                            {
                                done++;
                                if (msg.Success) succeeded++; else { skipped++; allClean = false; }
                                string title = msg.Title ?? "系统设置还原";
                                string detail = msg.Detail ?? "";
                                logs.Add(new OptimizerStepLog(title, msg.Success, detail, 0));
                                progress.Report(new OptimizerUiProgress
                                {
                                    CompletedSteps = done,
                                    TotalSteps = totalBatches,
                                    CurrentStepIndex = done,
                                    CurrentStepId = msg.StepId ?? "",
                                    CurrentTitle = title,
                                    PhaseText = "正在还原系统项",
                                    ProgressRatio = Math.Min(0.99, done / (double)totalBatches),
                                    EstimatedRemainingSeconds = Math.Max(0.1, (totalBatches - done) * 0.25),
                                    LogLine = string.IsNullOrEmpty(detail) ? title : $"{title} · {detail}",
                                    LogSuccess = msg.Success
                                });
                            }
                            else if (msg.Type is "complete" or "error")
                            {
                                if (msg.Type == "error") allClean = false;
                                break;
                            }
                        }
                    }
                }

                if (allClean)
                {
                    DeleteBackup();
                    try
                    {
                        var app = App.Current;
                        if (app?.Config != null && app.ConfigStore != null)
                        {
                            app.Config.Optimizer.LastOptimizedUtc = null;
                            app.Config.Optimizer.LastOptimizedCount = 0;
                            app.Config.Optimizer.LastFreedBytes = 0;
                            app.ConfigStore.SaveNow(app.Config);
                        }
                    }
                    catch { }
                }

                progress.Report(new OptimizerUiProgress
                {
                    CompletedSteps = totalBatches,
                    TotalSteps = totalBatches,
                    CurrentStepIndex = totalBatches,
                    CurrentStepId = "done",
                    CurrentTitle = "已还原系统默认设置",
                    PhaseText = "已完成",
                    ProgressRatio = 1.0,
                    EstimatedRemainingSeconds = 0
                });

                sw.Stop();
                return new OptimizerRunResult
                {
                    Mode = OptimizerLaunchMode.Restore,
                    Success = allClean,
                    StepsTotal = totalBatches,
                    StepsSucceeded = succeeded,
                    StepsSkipped = skipped,
                    ElapsedSeconds = Math.Max(0.1, sw.Elapsed.TotalSeconds),
                    NeedsExplorerRefresh = true,
                    Logs = logs
                };
            }, ct);
        }
        finally
        {
            CleanupWorker(pipe, workerProc);
        }
    }

    #endregion

    #region 提权管道通信

    private static async Task<(bool Ok, NamedPipeServerStream? Pipe, Process? Proc, bool UacCancelled, string? Error)>
        StartElevatedWorkerAsync(CancellationToken ct)
    {
        string pipeName = $"AuraDockOpt_{Guid.NewGuid():N}";
        NamedPipeServerStream? pipe = null;
        Process? proc = null;

        try
        {
            var pipeSecurity = new PipeSecurity();
            var currentUser = WindowsIdentity.GetCurrent().User;
            if (currentUser != null)
            {
                pipeSecurity.AddAccessRule(new PipeAccessRule(
                    currentUser, PipeAccessRights.ReadWrite, AccessControlType.Allow));
            }
            var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            pipeSecurity.AddAccessRule(new PipeAccessRule(
                adminsSid, PipeAccessRights.ReadWrite, AccessControlType.Allow));

            pipe = NamedPipeServerStreamAcl.Create(
                pipeName,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                65536,
                65536,
                pipeSecurity);

            string? exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
            {
                CleanupWorker(pipe, null);
                return (false, null, null, false, "未找到 AuraDock 可执行文件路径。");
            }

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = $"--optimize-worker {pipeName}",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };

            try
            {
                proc = Process.Start(psi);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                CleanupWorker(pipe, null);
                return (false, null, null, true, "已取消管理员授权，未对系统做任何更改。");
            }

            if (proc == null)
            {
                CleanupWorker(pipe, null);
                return (false, null, null, false, "未能启动提权优化工作进程。");
            }

            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(25));
            var waitTask = pipe.WaitForConnectionAsync(connectCts.Token);

            while (!waitTask.IsCompleted)
            {
                if (proc.HasExited)
                {
                    CleanupWorker(pipe, proc);
                    return (false, null, null, false, $"优化工作进程提前退出（代码 {proc.ExitCode}）。");
                }
                await Task.WhenAny(waitTask, Task.Delay(120, connectCts.Token));
            }

            await waitTask;
            return (true, pipe, proc, false, null);
        }
        catch (OperationCanceledException)
        {
            CleanupWorker(pipe, proc);
            return (false, null, null, false, "等待提权工作进程连接超时。");
        }
        catch (Exception ex)
        {
            CleanupWorker(pipe, proc);
            return (false, null, null, false, ex.Message);
        }
    }

    private static void CleanupWorker(NamedPipeServerStream? pipe, Process? proc)
    {
        try { pipe?.Dispose(); } catch { }
        try { proc?.Dispose(); } catch { }
    }

    #endregion
}
