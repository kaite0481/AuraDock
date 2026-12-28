using Microsoft.Win32;

namespace AuraDock.Models;

/// <summary>宿主机操作系统版本信息（通过 RtlGetVersion + 注册表 64 位视图精确识别）。</summary>
public sealed class SystemOsInfo
{
    public bool IsWindows11 { get; init; }
    public bool IsWindows10 => !IsWindows11;
    public int BuildNumber { get; init; }
    public int Ubr { get; init; }
    public string DisplayVersion { get; init; } = "";
    public string Edition { get; init; } = "";
    public string Architecture { get; init; } = "64位";
    public string ShortBadge { get; init; } = "Windows";
    public string FullLabel { get; init; } = "Windows";
}

/// <summary>优化弹窗启动模式。</summary>
public enum OptimizerLaunchMode
{
    Optimize,
    Restore
}

/// <summary>步骤适用系统范围。</summary>
public enum OptimizerTargetOs
{
    All,
    Windows10Only,
    Windows11Only
}

/// <summary>优化步骤执行类型。</summary>
public enum OptimizerStepKind
{
    RegistryTweaks,
    ServiceTweaks,
    TelemetryTasksDisable,
    UserTempCleanup,
    DxThumbCleanup,
    SystemTempCleanup,
    WerCleanup,
    WindowsUpdateCacheCleanup,
    DnsFlush
}

/// <summary>单条注册表调整规格。</summary>
public sealed record RegistryTweakSpec(
    string Hive,
    string SubKey,
    string ValueName,
    RegistryValueKind Kind,
    object Value,
    bool OnlyIfSubKeyExists = false);

/// <summary>单个优化步骤定义（严格按用户态 / 管理员态分离）。</summary>
public sealed class OptimizerStepSpec
{
    public required string Id { get; init; }
    public required string Category { get; init; }
    public required string Title { get; init; }
    public required string Detail { get; init; }
    public OptimizerTargetOs TargetOs { get; init; } = OptimizerTargetOs.All;
    public bool RequiresAdmin { get; init; }
    public int EstimatedMs { get; init; } = 220;
    public bool NeedsExplorerRefresh { get; init; }
    public OptimizerStepKind Kind { get; init; } = OptimizerStepKind.RegistryTweaks;
    public List<RegistryTweakSpec> Tweaks { get; init; } = new();
    public List<string> ServiceNames { get; init; } = new();
    public List<string> ScheduledTaskPaths { get; init; } = new();
}

/// <summary>预检确认态的分类摘要卡片。</summary>
public sealed record OptimizerPreviewGroup(
    string IconGlyph,
    string Title,
    string Description,
    string AccentHex);

/// <summary>注册表原始值备份条目（保留精确类型与原先不存在的状态，支持无损还原）。</summary>
public sealed class RegistryBackupEntry
{
    public string Hive { get; set; } = "HKCU";
    public string SubKey { get; set; } = "";
    public string ValueName { get; set; } = "";
    public bool Existed { get; set; }
    public string ValueKind { get; set; } = "";
    public string? StringValue { get; set; }
    public int? IntValue { get; set; }
    public long? LongValue { get; set; }
    public string? BinaryBase64 { get; set; }
    public string[]? MultiStringValue { get; set; }

    public string KeyIdentity => $"{Hive}|{SubKey}|{ValueName}";
}

/// <summary>首次优化前保存的系统基线快照（optimizer_backup.json）。</summary>
public sealed class OptimizerBackupSnapshot
{
    public int Version { get; set; } = 2;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public string OsLabel { get; set; } = "";
    public List<RegistryBackupEntry> Entries { get; set; } = new();
    public List<string> DisabledTasks { get; set; } = new();
}

/// <summary>主进程与提权工作进程之间的换行分隔 JSON IPC 消息。</summary>
public sealed class OptimizerIpcMessage
{
    /// <summary>init | step_start | step_done | backup | complete | error</summary>
    public string Type { get; set; } = "";
    public string? Mode { get; set; }
    public string? UserLocalAppData { get; set; }
    public int OsBuild { get; set; }
    public string? StepId { get; set; }
    public string? Title { get; set; }
    public bool Success { get; set; } = true;
    public string? Detail { get; set; }
    public long FreedBytes { get; set; }
    public List<RegistryBackupEntry>? BackupEntries { get; set; }
    public List<RegistryBackupEntry>? RestoreEntries { get; set; }
    public List<string>? DisabledTasks { get; set; }
    public List<string>? RestoreTasks { get; set; }
}

/// <summary>UI 实时进度回报载荷。</summary>
public sealed class OptimizerUiProgress
{
    public int CompletedSteps { get; init; }
    public int TotalSteps { get; init; }
    public int CurrentStepIndex { get; init; }
    public string CurrentStepId { get; init; } = "";
    public string CurrentTitle { get; init; } = "";
    public string PhaseText { get; init; } = "";
    public double ProgressRatio { get; init; }
    public double EstimatedRemainingSeconds { get; init; }
    public long TotalFreedBytes { get; init; }
    public string? LogLine { get; init; }
    public bool LogSuccess { get; init; } = true;
    public long LogFreedBytes { get; init; }
}

/// <summary>单步执行日志项。</summary>
public sealed record OptimizerStepLog(
    string Title,
    bool Success,
    string Detail,
    long FreedBytes);

/// <summary>一次优化或还原任务的汇总结果。</summary>
public sealed class OptimizerRunResult
{
    public OptimizerLaunchMode Mode { get; init; }
    public bool Cancelled { get; init; }
    public bool CancelledByUac { get; init; }
    public bool Success { get; init; }
    public int StepsTotal { get; init; }
    public int StepsSucceeded { get; init; }
    public int StepsSkipped { get; init; }
    public long FreedBytes { get; init; }
    public double ElapsedSeconds { get; init; }
    public bool NeedsExplorerRefresh { get; init; }
    public string? ErrorMessage { get; init; }
    public List<OptimizerStepLog> Logs { get; init; } = new();
}

/// <summary>打开预检确认窗时的快速扫描结果。</summary>
public sealed class OptimizerPreScanResult
{
    public required SystemOsInfo OsInfo { get; init; }
    public long EstimatedJunkBytes { get; init; }
    public int StepCount { get; init; }
    public bool HasBackup { get; init; }
    public DateTime? BackupCreatedUtc { get; init; }
    public int BackupEntryCount { get; init; }
}
