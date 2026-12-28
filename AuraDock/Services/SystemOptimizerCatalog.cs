using System.Runtime.InteropServices;
using AuraDock.Models;
using Microsoft.Win32;

namespace AuraDock.Services;

/// <summary>宿主机 Win10/Win11 自动识别与固定 26 项深度安全优化清单（对标 hellzerg/optimizer 精选常用项）。</summary>
public static class SystemOptimizerCatalog
{
    #region 系统版本检测

    [DllImport("ntdll.dll", SetLastError = true)]
    private static extern int RtlGetVersion(ref OSVERSIONINFOEXW versionInfo);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OSVERSIONINFOEXW
    {
        public int dwOSVersionInfoSize;
        public int dwMajorVersion;
        public int dwMinorVersion;
        public int dwBuildNumber;
        public int dwPlatformId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szCSDVersion;
        public ushort wServicePackMajor;
        public ushort wServicePackMinor;
        public ushort wSuiteMask;
        public byte wProductType;
        public byte wReserved;
    }

    public static SystemOsInfo DetectOs()
    {
        int build = 0;
        try
        {
            var info = new OSVERSIONINFOEXW { dwOSVersionInfoSize = Marshal.SizeOf<OSVERSIONINFOEXW>() };
            if (RtlGetVersion(ref info) == 0)
                build = info.dwBuildNumber;
        }
        catch { }

        if (build <= 0)
            build = Environment.OSVersion.Version.Build;

        bool isWin11 = build >= 22000;
        string displayVersion = "";
        string editionId = "";
        int ubr = 0;

        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var cv = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", false);
            if (cv != null)
            {
                string? dv = cv.GetValue("DisplayVersion") as string;
                if (string.IsNullOrWhiteSpace(dv))
                    dv = cv.GetValue("ReleaseId") as string;
                displayVersion = dv?.Trim() ?? "";
                editionId = cv.GetValue("EditionID") as string ?? "";
                if (cv.GetValue("UBR") is int u)
                    ubr = u;
            }
        }
        catch { }

        string edition = MapEditionName(editionId);
        string osShort = isWin11 ? "Win11" : "Win10";
        string osFull = isWin11 ? "Windows 11" : "Windows 10";
        string arch = Environment.Is64BitOperatingSystem ? "64位" : "32位";

        string shortBadge = string.IsNullOrWhiteSpace(displayVersion)
            ? osShort
            : $"{osShort} {displayVersion}";

        string verPart = string.IsNullOrWhiteSpace(displayVersion) ? "" : $" {displayVersion}";
        string edPart = string.IsNullOrWhiteSpace(edition) ? "" : $" {edition}";
        string buildPart = ubr > 0 ? $"{build}.{ubr}" : build.ToString();

        return new SystemOsInfo
        {
            IsWindows11 = isWin11,
            BuildNumber = build,
            Ubr = ubr,
            DisplayVersion = displayVersion,
            Edition = edition,
            Architecture = arch,
            ShortBadge = shortBadge,
            FullLabel = $"{osFull}{edPart}{verPart} · Build {buildPart} · {arch}"
        };
    }

    private static string MapEditionName(string editionId)
    {
        return editionId.ToLowerInvariant() switch
        {
            "professional" or "professionaln" => "专业版",
            "core" or "coren" or "corecountryspecific" or "coresinglelanguage" => "家庭版",
            "enterprise" or "enterprisen" => "企业版",
            "enterprises" or "enterprisesn" or "iotenterprises" => "LTSC",
            "education" or "educationn" => "教育版",
            "professionalworkstation" => "专业工作站版",
            _ => ""
        };
    }

    #endregion

    #region 预览分类卡片

    public static IReadOnlyList<OptimizerPreviewGroup> GetPreviewGroups(SystemOsInfo os)
    {
        string osDesc = os.IsWindows11
            ? "精简小组件、贴纸、Copilot 与搜索热点；\n停用 DiagTrack 等冗余服务与遥测计划任务"
            : "精简资讯和兴趣、Cortana、人脉与马上开会；\n停用 DiagTrack 等冗余服务与遥测计划任务";

        string osTitle = os.IsWindows11
            ? "Win11 专属精简 · 服务与更新策略"
            : "Win10 专属精简 · 服务与更新策略";

        return new[]
        {
            new OptimizerPreviewGroup(
                "\uE945",
                "性能提速与游戏网络调度",
                "启用长路径、NTFS 优化、GPU 硬件加速与 TCP 调优；\n关闭 GameDVR、Edge/Chrome 后台与网络节流",
                "#19D2F2"),
            new OptimizerPreviewGroup(
                "\uE72E",
                "隐私净化与多应用去遥测",
                "屏蔽系统广告、锁屏推广、云剪贴板与墨迹收集；\n关闭 Office / VS / NVIDIA 诊断遥测上报",
                "#BD30C7"),
            new OptimizerPreviewGroup(
                "\uE770",
                osTitle,
                osDesc,
                "#6384DE"),
            new OptimizerPreviewGroup(
                "\uE74D",
                "深度安全垃圾与缓存清理",
                "清理临时文件、着色器与缩略图缓存、旧预读取、\nWER 报告、更新与传递优化残留及 DNS 缓存",
                "#34D399")
        };
    }

    #endregion

    #region 优化步骤定义（26 步：10 用户态 + 16 管理员态）

    public static List<OptimizerStepSpec> GetStepsForOs(SystemOsInfo os) => GetStepsForBuild(os.BuildNumber);

    public static List<OptimizerStepSpec> GetStepsForBuild(int buildNumber)
    {
        bool isWin11 = buildNumber >= 22000;
        var list = new List<OptimizerStepSpec>(26)
        {
            // ── 用户态 10 步（HKCU & 当前用户目录，始终命中真实桌面用户） ──
            new()
            {
                Id = "speed_startup_delay",
                Category = "提速",
                Title = "消除开机启动与菜单显示延迟",
                Detail = "缩短启动等待、菜单弹出与无响应回收时间",
                RequiresAdmin = false,
                EstimatedMs = 180,
                Tweaks =
                {
                    Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Serialize", "StartupDelayInMSec", 0),
                    Str("HKCU", @"Control Panel\Desktop", "MenuShowDelay", "80"),
                    Str("HKCU", @"Control Panel\Desktop", "AutoEndTasks", "1"),
                    Str("HKCU", @"Control Panel\Desktop", "HungAppTimeout", "2000"),
                    Str("HKCU", @"Control Panel\Desktop", "WaitToKillAppTimeout", "3000"),
                    Str("HKCU", @"Control Panel\Desktop", "LowLevelHooksTimeout", "2000")
                }
            },
            new()
            {
                Id = "speed_explorer_ui",
                Category = "提速",
                Title = "优化资源管理器与窗口交互响应",
                Detail = "禁用快捷方式追踪、低空间弹窗与抖动最小化",
                RequiresAdmin = false,
                EstimatedMs = 180,
                NeedsExplorerRefresh = true,
                Tweaks =
                {
                    Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoLowDiskSpaceChecks", 1),
                    Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "LinkResolveIgnoreLinkInfo", 1),
                    Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoResolveSearch", 1),
                    Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoResolveTrack", 1),
                    Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoInternetOpenWith", 1),
                    Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "DisallowShaking", 1),
                    Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "LaunchTo", 1)
                }
            },
            new()
            {
                Id = "speed_gamedvr_user",
                Category = "提速",
                Title = "关闭 GameDVR 录屏并启用自动游戏模式",
                Detail = "降低显卡/内存开销，优化全屏游戏兼容帧率",
                RequiresAdmin = false,
                EstimatedMs = 180,
                Tweaks =
                {
                    Dword("HKCU", @"System\GameConfigStore", "GameDVR_Enabled", 0),
                    Dword("HKCU", @"System\GameConfigStore", "GameDVR_FSEBehaviorMode", 2),
                    Dword("HKCU", @"System\GameConfigStore", "GameDVR_HonorUserFSEBehaviorMode", 1),
                    Dword("HKCU", @"System\GameConfigStore", "GameDVR_DXGIHonorFSEWindowsCompatible", 1),
                    Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0),
                    Dword("HKCU", @"Software\Microsoft\GameBar", "AllowAutoGameMode", 1),
                    Dword("HKCU", @"Software\Microsoft\GameBar", "AutoGameModeEnabled", 1),
                    Dword("HKCU", @"Software\Microsoft\GameBar", "UseNexusForGameBarEnabled", 0),
                    Dword("HKCU", @"Software\Microsoft\GameBar", "ShowStartupPanel", 0)
                }
            },
            new()
            {
                Id = "speed_background_apps",
                Category = "提速",
                Title = "限制非必要 UWP 应用后台常驻",
                Detail = "减少闲置唤醒与后台内存占用",
                RequiresAdmin = false,
                EstimatedMs = 160,
                Tweaks =
                {
                    Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications", "GlobalUserDisabled", 1),
                    Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Search", "BackgroundAppGlobalToggle", 0)
                }
            },
            new()
            {
                Id = "privacy_ads_user",
                Category = "隐私",
                Title = "关闭系统广告、锁屏建议与静默推广",
                Detail = "清理广告 ID、推荐应用与资源管理器横幅",
                RequiresAdmin = false,
                EstimatedMs = 200,
                NeedsExplorerRefresh = true,
                Tweaks =
                {
                    Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", 0),
                    Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338387Enabled", 0),
                    Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338388Enabled", 0),
                    Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338389Enabled", 0),
                    Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-353694Enabled", 0),
                    Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-353696Enabled", 0),
                    Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-310093Enabled", 0),
                    Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SoftLandingEnabled", 0),
                    Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SilentInstalledAppsEnabled", 0),
                    Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "RotatingLockScreenOverlayEnabled", 0),
                    Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SystemPaneSuggestionsEnabled", 0),
                    Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "ContentDeliveryAllowed", 0),
                    Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "OemPreInstalledAppsEnabled", 0),
                    Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "PreInstalledAppsEnabled", 0),
                    Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ShowSyncProviderNotifications", 0),
                    Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Privacy", "TailoredExperiencesWithDiagnosticDataEnabled", 0),
                    Dword("HKCU", @"Software\Microsoft\Siuf\Rules", "NumberOfSIUFInPeriod", 0)
                }
            },
            new()
            {
                Id = "privacy_input_ink_user",
                Category = "隐私",
                Title = "关闭输入墨迹收集与云剪贴板同步",
                Detail = "阻止按键/联系人上传，保留本地 Win+V 历史",
                RequiresAdmin = false,
                EstimatedMs = 180,
                Tweaks =
                {
                    Dword("HKCU", @"Software\Microsoft\InputPersonalization", "RestrictImplicitInkCollection", 1),
                    Dword("HKCU", @"Software\Microsoft\InputPersonalization", "RestrictImplicitTextCollection", 1),
                    Dword("HKCU", @"Software\Microsoft\InputPersonalization\TrainedDataStore", "HarvestContacts", 0),
                    Dword("HKCU", @"Software\Microsoft\Personalization\Settings", "AcceptedPrivacyPolicy", 0),
                    Dword("HKCU", @"Software\Microsoft\Input\TIPC", "Enabled", 0),
                    Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "Start_TrackProgs", 0),
                    Dword("HKCU", @"Software\Microsoft\Clipboard", "EnableCloudClipboard", 0)
                }
            },
            new()
            {
                Id = "privacy_office_apps_user",
                Category = "隐私",
                Title = "关闭 Office 与 Visual Studio 遥测",
                Detail = "停止办公与开发套件诊断日志后台上报",
                RequiresAdmin = false,
                EstimatedMs = 180,
                Tweaks =
                {
                    Dword("HKCU", @"Software\Microsoft\Office\Common\ClientTelemetry", "DisableTelemetry", 1),
                    Dword("HKCU", @"Software\Microsoft\Office\16.0\Common", "sendcustomerdata", 0),
                    Dword("HKCU", @"Software\Microsoft\Office\16.0\Common", "qmenable", 0),
                    Dword("HKCU", @"Software\Microsoft\Office\16.0\Common\Feedback", "Enabled", 0),
                    Dword("HKCU", @"Software\Microsoft\VisualStudio\Telemetry", "TurnOffSwitch", 1),
                    Dword("HKCU", @"Software\Policies\Microsoft\VisualStudio\Feedback", "DisableFeedbackDialog", 1),
                    Dword("HKCU", @"Software\Policies\Microsoft\VisualStudio\Feedback", "DisableEmailInput", 1)
                }
            },
            isWin11
                ? new OptimizerStepSpec
                {
                    Id = "win11_shell_user",
                    Category = "Win11",
                    Title = "Win11 专属 · 精简小组件、聊天与 Copilot",
                    Detail = "关闭任务栏小组件/聊天/推荐与搜索热点",
                    TargetOs = OptimizerTargetOs.Windows11Only,
                    RequiresAdmin = false,
                    EstimatedMs = 200,
                    NeedsExplorerRefresh = true,
                    Tweaks =
                    {
                        Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarDa", 0),
                        Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarMn", 0),
                        Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ShowCopilotButton", 0),
                        Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "Start_IrisRecommendations", 0),
                        Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "Start_AccountNotifications", 0),
                        Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\SearchSettings", "IsDynamicSearchBoxEnabled", 0),
                        Dword("HKCU", @"Software\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1)
                    }
                }
                : new OptimizerStepSpec
                {
                    Id = "win10_shell_user",
                    Category = "Win10",
                    Title = "Win10 专属 · 精简资讯兴趣、人脉与马上开会",
                    Detail = "关闭任务栏资讯流、人脉按钮与必应搜索",
                    TargetOs = OptimizerTargetOs.Windows10Only,
                    RequiresAdmin = false,
                    EstimatedMs = 200,
                    NeedsExplorerRefresh = true,
                    Tweaks =
                    {
                        Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Feeds", "ShellFeedsTaskbarViewMode", 2),
                        Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Feeds", "IsFeedsAvailable", 0),
                        Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\People", "PeopleBand", 0),
                        Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "HideSCAMeetNow", 1),
                        Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\SearchSettings", "IsDynamicSearchBoxEnabled", 0),
                        Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Search", "BingSearchEnabled", 0),
                        Dword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Search", "CortanaConsent", 0)
                    }
                },
            new()
            {
                Id = "clean_user_temp",
                Category = "清理",
                Title = "清理当前用户临时文件（%TEMP%）",
                Detail = "跳过正在占用的文件，绝不触碰个人文档",
                RequiresAdmin = false,
                EstimatedMs = 420,
                Kind = OptimizerStepKind.UserTempCleanup
            },
            new()
            {
                Id = "clean_dx_thumb_cache",
                Category = "清理",
                Title = "清理着色器、缩略图与用户崩溃转储",
                Detail = "清理 DX/GL 着色器、thumbcache 与 CrashDumps",
                RequiresAdmin = false,
                EstimatedMs = 380,
                Kind = OptimizerStepKind.DxThumbCleanup
            },

            // ── 管理员态 16 步（HKLM、服务、计划任务与系统目录） ──
            new()
            {
                Id = "speed_filesystem_ntfs",
                Category = "提速",
                Title = "启用长路径与 NTFS 访问时间戳优化",
                Detail = "解除 260 字符限制并减少无谓磁盘写入",
                RequiresAdmin = true,
                EstimatedMs = 180,
                Tweaks =
                {
                    Dword("HKLM", @"SYSTEM\CurrentControlSet\Control\FileSystem", "LongPathsEnabled", 1),
                    Dword("HKLM", @"SYSTEM\CurrentControlSet\Control\FileSystem", "NtfsDisableLastAccessUpdate", unchecked((int)0x80000001)),
                    Dword("HKLM", @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", "ClearPageFileAtShutdown", 0),
                    Str("HKLM", @"SYSTEM\CurrentControlSet\Control", "WaitToKillServiceTimeout", "3000")
                }
            },
            new()
            {
                Id = "speed_network_mm",
                Category = "提速",
                Title = "解除多媒体网络节流与游戏优先级调度",
                Detail = "提升前台游戏 GPU/CPU 调度并禁用系统录屏",
                RequiresAdmin = true,
                EstimatedMs = 190,
                Tweaks =
                {
                    Dword("HKLM", @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "NetworkThrottlingIndex", unchecked((int)0xFFFFFFFF)),
                    Dword("HKLM", @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "SystemResponsiveness", 10),
                    Dword("HKLM", @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games", "GPU Priority", 8),
                    Dword("HKLM", @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games", "Priority", 6),
                    Str("HKLM", @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games", "Scheduling Category", "High"),
                    Str("HKLM", @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games", "SFIO Priority", "High"),
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\GameDVR", "AllowGameDVR", 0)
                }
            },
            new()
            {
                Id = "speed_tcp_network",
                Category = "提速",
                Title = "优化 TCP/IP 连接复用与带宽保留",
                Detail = "释放 QoS 保留带宽并加快高并发端口回收",
                RequiresAdmin = true,
                EstimatedMs = 180,
                Tweaks =
                {
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Psched", "NonBestEffortLimit", 0),
                    Dword("HKLM", @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", "DefaultTTL", 64),
                    Dword("HKLM", @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", "Tcp1323Opts", 1),
                    Dword("HKLM", @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", "MaxUserPort", 65534),
                    Dword("HKLM", @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", "TcpTimedWaitDelay", 30)
                }
            },
            new()
            {
                Id = "speed_gpu_hw_sched",
                Category = "提速",
                Title = "启用硬件加速 GPU 调度与前台优先",
                Detail = "降低渲染延迟并优先响应当前活跃窗口",
                RequiresAdmin = true,
                EstimatedMs = 170,
                Tweaks =
                {
                    Dword("HKLM", @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", 2),
                    Dword("HKLM", @"SYSTEM\CurrentControlSet\Control\PriorityControl", "Win32PrioritySeparation", 38)
                }
            },
            new()
            {
                Id = "speed_browsers_bg",
                Category = "提速",
                Title = "关闭 Edge 与 Chrome 后台常驻与遥测",
                Detail = "退出后彻底释放内存并屏蔽侧边栏/购物推广",
                RequiresAdmin = true,
                EstimatedMs = 190,
                Tweaks =
                {
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Edge", "StartupBoostEnabled", 0),
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Edge", "BackgroundModeEnabled", 0),
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Edge", "HubsSidebarEnabled", 0),
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Edge", "EdgeShoppingAssistantEnabled", 0),
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Edge", "DiagnosticData", 0),
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Edge", "PersonalizationReportingEnabled", 0),
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Edge", "UserFeedbackAllowed", 0),
                    Dword("HKLM", @"SOFTWARE\Policies\Google\Chrome", "BackgroundModeEnabled", 0),
                    Dword("HKLM", @"SOFTWARE\Policies\Google\Chrome", "MetricsReportingEnabled", 0),
                    Dword("HKLM", @"SOFTWARE\Policies\Google\Chrome", "UrlKeyedAnonymizedDataCollectionEnabled", 0)
                }
            },
            new()
            {
                Id = "privacy_telemetry_sys",
                Category = "隐私",
                Title = "关闭系统遥测、兼容清单与活动上报",
                Detail = "降低后台磁盘读写与持续诊断网络上传",
                RequiresAdmin = true,
                EstimatedMs = 200,
                Tweaks =
                {
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 0),
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "DoNotShowFeedbackNotifications", 1),
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "MaxTelemetryAllowed", 0),
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\System", "EnableActivityFeed", 0),
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\System", "PublishUserActivities", 0),
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\System", "UploadUserActivities", 0),
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\CloudContent", "DisableWindowsConsumerFeatures", 1),
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\CloudContent", "DisableSoftLanding", 1),
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\CloudContent", "DisableTailoredExperiencesWithDiagnosticData", 1),
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\AdvertisingInfo", "DisabledByGroupPolicy", 1),
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\SQMClient\Windows", "CEIPEnable", 0),
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "AITEnable", 0),
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableInventory", 1),
                    Dword("HKLM", @"SOFTWARE\Microsoft\Windows\Windows Error Reporting", "Disabled", 1)
                }
            },
            new()
            {
                Id = "privacy_ink_location",
                Category = "隐私",
                Title = "关闭 Windows Ink 工作区与位置脚本",
                Detail = "减少后台云端优化内容与非必要定位调用",
                RequiresAdmin = true,
                EstimatedMs = 170,
                Tweaks =
                {
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\WindowsInkWorkspace", "AllowWindowsInkWorkspace", 0),
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\WindowsInkWorkspace", "AllowSuggestedAppsInWindowsInkWorkspace", 0),
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\LocationAndSensors", "DisableLocationScripting", 1),
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\CloudContent", "DisableCloudOptimizedContent", 1)
                }
            },
            new()
            {
                Id = "privacy_nvidia_telemetry",
                Category = "隐私",
                Title = "关闭 NVIDIA 显卡驱动遥测（存在时生效）",
                Detail = "非 NVIDIA 设备将自动安全跳过，不留残留",
                RequiresAdmin = true,
                EstimatedMs = 170,
                Tweaks =
                {
                    Dword("HKLM", @"SOFTWARE\NVIDIA Corporation\NvControlPanel2\Client", "OptInOrOutPreference", 0, onlyIfExists: true),
                    Dword("HKLM", @"SOFTWARE\NVIDIA Corporation\Global\FTS", "EnableRID44231", 0, onlyIfExists: true),
                    Dword("HKLM", @"SOFTWARE\NVIDIA Corporation\Global\FTS", "EnableRID64640", 0, onlyIfExists: true),
                    Dword("HKLM", @"SOFTWARE\NVIDIA Corporation\Global\FTS", "EnableRID66610", 0, onlyIfExists: true),
                    Dword("HKLM", @"SYSTEM\CurrentControlSet\Services\nvlddmkm\Global\Startup", "SendTelemetryData", 0, onlyIfExists: true)
                }
            },
            new()
            {
                Id = "services_diag_trim",
                Category = "服务",
                Title = "精简冗余诊断与零售演示后台服务",
                Detail = "仅调整 DiagTrack/dmwappush/RetailDemo 等安全项",
                RequiresAdmin = true,
                EstimatedMs = 320,
                Kind = OptimizerStepKind.ServiceTweaks,
                ServiceNames = { "DiagTrack", "dmwappushservice", "RetailDemo", "MapsBroker", "WerSvc" },
                Tweaks =
                {
                    Dword("HKLM", @"SYSTEM\CurrentControlSet\Services\DiagTrack", "Start", 4, onlyIfExists: true),
                    Dword("HKLM", @"SYSTEM\CurrentControlSet\Services\dmwappushservice", "Start", 4, onlyIfExists: true),
                    Dword("HKLM", @"SYSTEM\CurrentControlSet\Services\RetailDemo", "Start", 4, onlyIfExists: true),
                    Dword("HKLM", @"SYSTEM\CurrentControlSet\Services\MapsBroker", "Start", 4, onlyIfExists: true),
                    Dword("HKLM", @"SYSTEM\CurrentControlSet\Services\WerSvc", "Start", 4, onlyIfExists: true)
                }
            },
            new()
            {
                Id = "tasks_telemetry_trim",
                Category = "任务",
                Title = "禁用系统遥测与体验改进计划任务",
                Detail = "阻止后台周期性唤醒扫描与诊断上传",
                RequiresAdmin = true,
                EstimatedMs = 520,
                Kind = OptimizerStepKind.TelemetryTasksDisable,
                ScheduledTaskPaths =
                {
                    @"\Microsoft\Windows\Application Experience\Microsoft Compatibility Appraiser",
                    @"\Microsoft\Windows\Application Experience\Microsoft Compatibility Appraiser Exp",
                    @"\Microsoft\Windows\Application Experience\ProgramDataUpdater",
                    @"\Microsoft\Windows\Autochk\Proxy",
                    @"\Microsoft\Windows\Customer Experience Improvement Program\Consolidator",
                    @"\Microsoft\Windows\Customer Experience Improvement Program\UsbCeip",
                    @"\Microsoft\Windows\DiskDiagnostic\Microsoft-Windows-DiskDiagnosticDataCollector",
                    @"\Microsoft\Windows\Feedback\Siuf\DmClient",
                    @"\Microsoft\Windows\Feedback\Siuf\DmClientOnScenarioDownload"
                }
            },
            isWin11
                ? new OptimizerStepSpec
                {
                    Id = "win11_policy_sys",
                    Category = "Win11",
                    Title = "Win11 专属 · 关闭小组件 WebView2、AI 与贴纸",
                    Detail = "阻止后台常驻小组件与桌面贴纸/动态搜索",
                    TargetOs = OptimizerTargetOs.Windows11Only,
                    RequiresAdmin = true,
                    EstimatedMs = 190,
                    NeedsExplorerRefresh = true,
                    Tweaks =
                    {
                        Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests", 0),
                        Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1),
                        Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis", 1),
                        Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "EnableDynamicContentInWSB", 0),
                        Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions", 1),
                        Dword("HKLM", @"SOFTWARE\Microsoft\PolicyManager\current\device\Stickers", "EnableStickers", 0)
                    }
                }
                : new OptimizerStepSpec
                {
                    Id = "win10_policy_sys",
                    Category = "Win10",
                    Title = "Win10 专属 · 关闭 Cortana 与资讯流策略",
                    Detail = "阻止后台语音助手与网页搜索建议",
                    TargetOs = OptimizerTargetOs.Windows10Only,
                    RequiresAdmin = true,
                    EstimatedMs = 190,
                    NeedsExplorerRefresh = true,
                    Tweaks =
                    {
                        Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "AllowCortana", 0),
                        Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "DisableWebSearch", 1),
                        Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "ConnectedSearchUseWeb", 0),
                        Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Windows Feeds", "EnableFeeds", 0),
                        Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions", 1)
                    }
                },
            new()
            {
                Id = "wu_policy_optimize",
                Category = "更新",
                Title = "优化 Windows 更新策略（手动通知 · 禁 P2P）",
                Detail = "禁止工作时段自动重启与后台 P2P 上传带宽",
                RequiresAdmin = true,
                EstimatedMs = 180,
                Tweaks =
                {
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization", "DODownloadMode", 0),
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", "NoAutoRebootWithLoggedOnUsers", 1),
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", "AUOptions", 2),
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", "NoAutoUpdate", 0),
                    Dword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate", "ExcludeWUDriversInQualityUpdate", 1)
                }
            },
            new()
            {
                Id = "clean_system_temp",
                Category = "清理",
                Title = "清理系统临时目录与陈旧预读取缓存",
                Detail = "清理 Windows\\Temp 及超过 7 天的旧 Prefetch",
                RequiresAdmin = true,
                EstimatedMs = 420,
                Kind = OptimizerStepKind.SystemTempCleanup
            },
            new()
            {
                Id = "clean_wer_logs",
                Category = "清理",
                Title = "清理 Windows 错误报告与崩溃缓存",
                Detail = "移除系统级与用户级历史 WER 报告残留",
                RequiresAdmin = true,
                EstimatedMs = 320,
                Kind = OptimizerStepKind.WerCleanup
            },
            new()
            {
                Id = "clean_wu_cache",
                Category = "清理",
                Title = "清理更新下载与传递优化残留缓存",
                Detail = "安全清空 SoftwareDistribution 下载残留",
                RequiresAdmin = true,
                EstimatedMs = 780,
                Kind = OptimizerStepKind.WindowsUpdateCacheCleanup
            },
            new()
            {
                Id = "flush_dns_and_trim",
                Category = "整理",
                Title = "刷新系统 DNS 解析缓存",
                Detail = "清理过期域名缓存，加快网页连接",
                RequiresAdmin = true,
                EstimatedMs = 200,
                Kind = OptimizerStepKind.DnsFlush
            }
        };

        return list;
    }

    private static RegistryTweakSpec Dword(string hive, string subKey, string valueName, int value, bool onlyIfExists = false)
        => new(hive, subKey, valueName, RegistryValueKind.DWord, value, onlyIfExists);

    private static RegistryTweakSpec Str(string hive, string subKey, string valueName, string value, bool onlyIfExists = false)
        => new(hive, subKey, valueName, RegistryValueKind.String, value, onlyIfExists);

    #endregion

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:0.0} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:0.0} MB";
        double gb = mb / 1024.0;
        return $"{gb:0.00} GB";
    }
}
