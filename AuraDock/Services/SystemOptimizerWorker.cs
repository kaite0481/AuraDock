using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using AuraDock.Models;

namespace AuraDock.Services;

/// <summary>按需提权后台工作进程（AuraDock.exe --optimize-worker &lt;pipeName&gt;），执行 HKLM、服务、计划任务与系统目录安全步骤。</summary>
public static class SystemOptimizerWorker
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static int RunFromArgs(string[] args)
    {
        if (args.Length < 2 || string.IsNullOrWhiteSpace(args[1]))
            return 2;

        string pipeName = args[1];
        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.None);
            pipe.Connect(10000);

            using var reader = new StreamReader(pipe, Utf8NoBom, false, 4096, leaveOpen: true);
            using var writer = new StreamWriter(pipe, Utf8NoBom, 4096, leaveOpen: true) { AutoFlush = true };

            void Send(OptimizerIpcMessage msg)
            {
                writer.WriteLine(JsonSerializer.Serialize(msg));
            }

            string? initLine = reader.ReadLine();
            if (string.IsNullOrWhiteSpace(initLine))
                return 3;

            var init = JsonSerializer.Deserialize<OptimizerIpcMessage>(initLine);
            if (init == null || !string.Equals(init.Type, "init", StringComparison.OrdinalIgnoreCase))
                return 4;

            if (string.Equals(init.Mode, "restore", StringComparison.OrdinalIgnoreCase))
            {
                RunRestore(init.RestoreEntries ?? new(), init.RestoreTasks ?? new(), Send);
            }
            else
            {
                int osBuild = init.OsBuild > 0 ? init.OsBuild : SystemOptimizerCatalog.DetectOs().BuildNumber;
                RunOptimize(osBuild, init.UserLocalAppData ?? "", Send);
            }

            Send(new OptimizerIpcMessage { Type = "complete", Success = true });
            pipe.WaitForPipeDrain();
            return 0;
        }
        catch
        {
            return 1;
        }
    }

    private static void RunOptimize(int osBuild, string userLocalAppData, Action<OptimizerIpcMessage> send)
    {
        var steps = SystemOptimizerCatalog.GetStepsForBuild(osBuild)
            .Where(s => s.RequiresAdmin)
            .ToList();

        foreach (var step in steps)
        {
            send(new OptimizerIpcMessage
            {
                Type = "step_start",
                StepId = step.Id,
                Title = step.Title
            });

            var sw = Stopwatch.StartNew();
            var (ok, detail, freed, backups, disabledTasks) = SystemOptimizerEngine.ExecuteStep(step, userLocalAppData);

            if (backups.Count > 0 || disabledTasks.Count > 0)
            {
                send(new OptimizerIpcMessage
                {
                    Type = "backup",
                    StepId = step.Id,
                    BackupEntries = backups.Count > 0 ? backups : null,
                    DisabledTasks = disabledTasks.Count > 0 ? disabledTasks : null
                });
            }

            int paceTarget = step.Kind is OptimizerStepKind.RegistryTweaks or OptimizerStepKind.DnsFlush ? 120 : 0;
            if (paceTarget > 0 && sw.ElapsedMilliseconds < paceTarget)
                Thread.Sleep(paceTarget - (int)sw.ElapsedMilliseconds);

            send(new OptimizerIpcMessage
            {
                Type = "step_done",
                StepId = step.Id,
                Title = step.Title,
                Success = ok,
                Detail = detail,
                FreedBytes = freed
            });
        }
    }

    private static void RunRestore(
        List<RegistryBackupEntry> entries,
        List<string> tasks,
        Action<OptimizerIpcMessage> send)
    {
        if (entries.Count > 0)
        {
            int batchSize = Math.Max(1, (int)Math.Ceiling(entries.Count / 5.0));
            int batchIndex = 0;

            for (int i = 0; i < entries.Count; i += batchSize)
            {
                batchIndex++;
                int end = Math.Min(entries.Count, i + batchSize);
                int count = end - i;
                string id = $"restore_sys_{batchIndex}";
                string title = $"还原系统级策略与服务设置（{end}/{entries.Count}）";

                send(new OptimizerIpcMessage
                {
                    Type = "step_start",
                    StepId = id,
                    Title = title
                });

                var sw = Stopwatch.StartNew();
                int failed = 0;
                string lastErr = "";
                for (int j = i; j < end; j++)
                {
                    var (ok, err) = SystemOptimizerEngine.RestoreRegistryEntry(entries[j]);
                    if (!ok)
                    {
                        failed++;
                        lastErr = err ?? "";
                    }
                }

                if (sw.ElapsedMilliseconds < 120)
                    Thread.Sleep(120 - (int)sw.ElapsedMilliseconds);

                send(new OptimizerIpcMessage
                {
                    Type = "step_done",
                    StepId = id,
                    Title = title,
                    Success = failed == 0,
                    Detail = failed == 0 ? $"已还原 {count} 项系统键值" : $"还原 {count - failed}/{count} 项（{lastErr}）"
                });
            }
        }

        if (tasks.Count > 0)
        {
            string id = "restore_tasks";
            string title = $"恢复遥测与体验改进计划任务（{tasks.Count} 项）";
            send(new OptimizerIpcMessage
            {
                Type = "step_start",
                StepId = id,
                Title = title
            });

            var (restored, failed) = SystemOptimizerEngine.RestoreScheduledTasks(tasks);
            send(new OptimizerIpcMessage
            {
                Type = "step_done",
                StepId = id,
                Title = title,
                Success = failed == 0,
                Detail = failed == 0 ? $"已恢复 {restored} 项任务" : $"恢复 {restored}/{tasks.Count} 项任务"
            });
        }
    }
}
