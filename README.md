<div align="center">
  <img src="assets/logo.png" alt="AuraDock Logo" width="110" />
  <h1>AuraDock</h1>
  <p><strong>A lightweight, glassmorphic Windows desktop customization suite &amp; cloud live wallpaper hub.</strong></p>
  <p>轻量级 Windows 桌面美化套件：悬浮 Dock 应用栏 · 手写花体时钟 · 双音频频谱 · 全透明任务栏 · 云端动态壁纸库</p>

  <p>
    <img src="https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20(x64)-0078D4?style=flat-square&logo=windows" alt="Platform" />
    <img src="https://img.shields.io/badge/.NET-8.0%20WPF-512BD4?style=flat-square&logo=dotnet" alt=".NET 8 WPF" />
    <img src="https://img.shields.io/badge/Installer-~3.8%20MB%20Single%20EXE-E37E4B?style=flat-square" alt="Installer Size" />
    <img src="https://img.shields.io/badge/License-GPL--3.0-BD30C7?style=flat-square" alt="License GPL-3.0" />
  </p>
</div>

---

## ✨ 功能亮点 · Features

| 模块 | 核心能力 |
| :--- | :--- |
| **🎨 智能 Dock 应用栏** | 支持桌面/资源管理器拖拽直加图标、实时窗口运行状态指示点、镜面倒影，内置 **6 种弹簧动效**（丝滑弹跳 / 经典波浪放大 / 果冻 Q 弹 / 悬浮霓虹光晕 / 灵动微摇摆 / 极简轻呼吸），支持置顶或贴合桌面底层。 |
| **🌌 云端动态壁纸库** | 控制中心左上角一键向左展开 **580px 壁纸抽屉**：内置 **8 线程 HTTP/1.1 分片并发加速** + 低速自动切换系统代理（国内直连提速 4~5×），支持接入国内 OSS/COS 高速目录 `catalog.json` / 镜像源跑满本地带宽，中文搜索与分类筛选，亦支持导入本地 `.mp4 / .wmv / .mov / .jpg / .png / .webp`。 |
| **🎬 Win10 / Win11 双平台桌面引擎** | 针对 Windows 11 RaisedDesktop (`WS_EX_NOREDIRECTIONBITMAP`) 与 **Win10 22H2 `WorkerW` 分层**深度适配，内置 **Windows Media Foundation** 硬件解码回落引擎（解决无第三方解码器下的 MP4 播放兼容性），严格锁定桌面最底层 Z 序、全屏自动暂停、Explorer 重启自愈。 |
| **🕰️ 手写花体时钟 & 🔊 双音频律动** | 内置 Great Vibes / Alex Brush 手写英/中日期时钟；配备**短白色圆点音频条**与**长条紫青霓虹频谱**，共享单路 NAudio WASAPI 回路采集（双关闭时自动停采，零额外占用）。 |
| **🪟 任务栏透明 & 双击隐藏图标** | **双引擎自适应**：Win11 走内嵌便携版 TranslucentTB 的 TAP 注入（智能检测，避免无谓闪屏，支持一键刷新）；**Win10 走原生 `SetWindowCompositionAttribute` 合成，无需注入、不重启资源管理器**。两平台均支持关闭 / 全透明 / 毛玻璃 / 动态四档；支持桌面空白处双击隐藏/显示桌面图标（异常或正常退出自动恢复）。 |
| **⚡ 一键系统优化（黑洞吞噬引擎）** | 原生 C# 复刻精选 **26 项**安全可回滚优化（零第三方可执行文件、零杀毒误报），自动识别 **Win10 / Win11** 分流应用专属策略；配备 **60fps 黑洞吞噬进度动画**、按需 UAC 提权执行器与 `NamedPipe` 实时日志；优化前自动保存基线快照支持一键还原，并内置加盐 `SHA-256` 独立密码门（仅优化功能受保护）。 |
| **🏺 暖白陶瓷美学 & 3D 极光星球** | 全套界面与安装器统一为温润暖白陶釉风格，配备 **8 枚**无黑框 3D 悬浮陶瓷功能小件、骨瓷底座 Dock，以及可鼠标 **360° 自由拖拽旋转、悬停注视、轻点互动**的 **60fps 极光陶瓷星球**。 |
| **🔄 应用内自动更新 & 📮 问题反馈** | 启动静默联网检测 GitHub 最新版本，支持国内镜像/代理多路由下载、`SHA-256` 校验与 `--auto-update` 无感升级；内置直达作者邮箱的问题反馈弹窗（自动附带脱敏环境摘要并兜底复制剪贴板）。 |
| **🫧 仿 iOS 触感音效 & 像素萌宠打赏页** | 控制中心支持任务栏显示与最小化，操作配备 7~56ms 程序化合成为主的轻柔触感音效与弹簧回弹动效；顶部内置低调精致的「支持作者」弹窗与可戳动跳跃的像素萌宠乐园，左上角图标连点 10 次还藏有小彩蛋。 |

---

## 📸 界面预览 · Screenshots

<div align="center">
  <table>
    <tr>
      <td align="center" width="38%">
        <img src="assets/control-center.png" alt="AuraDock Control Center" /><br />
        <sub><b>控制中心</b>（任务栏常驻 · 仿 iOS 轻柔触感）</sub>
      </td>
      <td align="center" width="62%">
        <img src="assets/wallpaper-hub.png" alt="Cloud Live Wallpaper Sidebar" /><br />
        <sub><b>左侧云端动态壁纸库</b>（1,661+ 精选推荐 · 按需下载播放）</sub>
      </td>
    </tr>
  </table>
  <br />
  <img src="assets/support-pets.png" alt="Support Author Pixel Pet Playground" width="360" /><br />
  <sub><b>「支持作者」专属弹窗 &amp; 互动像素小宠物乐园</b>（戳一下会蹦跳比心）</sub>
</div>

---

## 🚀 安装与使用 · Quick Start

### 方式一：直接下载单文件安装器（推荐普通用户）
1. 前往本仓库右侧 **[Releases](../../releases)** 下载最新的 `AuraDockSetup_v4.6.0.exe`（仅约 **3.8 MB**，零多余捆绑）。
2. 双击运行安装：
   - 安装器基于 Windows 系统自带的 `.NET Framework 4.7.2` 编写，**全新系统可直接打开**。
   - 若本机尚未安装 `.NET 8 Desktop Runtime (x64)`，引导程序会优先通过微软中国边缘 CDN（**6 线程并发国内直连，无需梯子实测 ~4 MB/s**）自动下载并静默安装运行时，随后自动启动 AuraDock。
3. 支持随时再次运行安装器进行覆盖升级，或保留个人配置完成一键干净卸载（勾选「彻底清理」将连同本地壁纸缓存一并移除）。

### 国内高速壁纸源与安装器分发指南（零 VPN 跑满宽带）
- **安装器免梯分发**：仓库内置 `.github/workflows/release-and-mirror.yml`，在 GitHub Tag 发布的同时可按需同步至国内 Gitee Release（配置 `GITEE_TOKEN` Secret 与 `GITEE_REPO` Variable 即可）。
- **国内 CDN 壁纸源（10–50 MB/s）**：运行仓库脚本一键精选并下载轻量 1080p MP4 壁纸生成 `catalog.json`：
  ```powershell
  powershell -ExecutionPolicy Bypass -File .\tools\sync_cn_wallpapers.ps1 -PublicBaseUrl "https://你的CDN域名/auradock-wallpapers"
  ```
  将生成的 `cn_wallpapers_pack` 上传至腾讯云 COS / 阿里云 OSS / 七牛云后，在 AuraDock 壁纸库右上角点击 🌐 **「壁纸源设置」** 填入 `catalog.json` 地址即可全局免梯高速下载。

### 🆕 v4.6.0 更新亮点
- **全面升级「暖白陶釉陶瓷美学」**：弃用旧版暗黑风，将控制中心、左侧动态壁纸库、一键系统优化、更新/反馈/彩蛋/支持作者弹窗、全局右键菜单及单文件安装器全部统一为温润米白陶釉风格；新增 **8 枚**纯透明无黑框 3D 悬浮陶瓷功能小件与默认开启的「温润骨瓷底座」Dock。
- **60fps 可交互 3D 极光陶瓷星球**：在控制中心与安装器中自研纯原生 WPF 射线球体 + 3D 倾斜窑变瓷环控件，支持鼠标按住 **360° 自由拖拽旋转**、松手惯性滑行、悬停目光跟随眨眼与轻点弹性涟漪互动（收起托盘后后台 0 CPU 占用）。
- **无边框满幅「白瓷三珠」主图标 & 四处完全统一**：升级 7 帧原生 DIB+PNG 混合格式 `app.ico`（`16~64px` 无损位图 + `128/256px` PNG），去掉外圈留白与灰黑阴影边；同步窗口 `WM_SETICON` 并刷新 Shell 图标缓存，使桌面快捷方式、任务栏、溢出托盘与安装器图标大小与造型完全一致。
- **Win11 任务栏变黑自动检测与自愈**：修复 Win11 下退出时误调 Win10 `RestoreSystemAccent()` 破坏合成层的问题，并新增约 1.5ms 的真实任务栏画面像素自检——升级或切换系统主题/分辨率后若检测到任务栏黑不溜秋，将自动刷新一次任务栏恢复透明。
- **应用内 GitHub 自动更新**：启动 4.5 秒后静默检查新版本（控制中心红点与托盘菜单提醒），支持直连 / 代理 / 国内加速镜像多路由下载、`SHA-256` 校验与 `--auto-update` 一键覆盖升级。
- **问题反馈弹窗 & 10 连击小彩蛋**：新增直达作者邮箱（`3556771439@qq.com`）的双通道问题反馈弹窗（自动复制内容 + 唤起邮件客户端 + QQ 邮箱网页版 / GitHub Issues 兜底）；连续点击控制中心左上角主图标 10 次即可解锁隐藏彩蛋。

### 🆕 v4.5.0 更新亮点
- **全新「一键系统优化」（黑洞吞噬引擎）**：控制中心顶部新增独立入口，自动通过 `RtlGetVersion` 识别 Win10 / Win11 宿主机并匹配专属 **26 项**安全可回滚优化策略（性能/游戏调度、NTFS/TCP 调优、Edge/Chrome/Office/VS/NVIDIA 遥测净化、冗余诊断服务与计划任务精简、Windows 更新手动通知/禁 P2P/禁自动重启、深度临时/着色器/更新残留与 DNS 清理）。
- **60fps 黑洞吞噬动画 & 专属密码门**：点击后进入独立加盐 `SHA-256` 密码验证 → 预检确认 → 双层吸积盘黑洞吞噬实时动画（含动态剩余时间、累计释放空间与微日志）→ 战果报告与可选刷新资源管理器；首次优化前自动保存系统基线快照（`optimizer_backup.json`），支持随时一键无损还原。
- **主程序保持普通权限（`asInvoker`）**：不破坏桌面图标拖放到 Dock 的交互体验，系统级优化通过 ACL 受控 `NamedPipe` + 按需 UAC 提权工作进程执行，取消授权即零改动退出。

### 🆕 v4.4.3 更新亮点
- **Windows 10 22H2 全面兼容性修复**：新增 Media Foundation 视频壁纸硬解回落渲染器（`MfVideoPlayer`），修复无额外解码器时黑屏问题；修复 Win10 经典 `WorkerW` 下桌面组件 Z 序被壁纸覆盖的问题；控制面板新增 768p 屏幕工作区自适应边界。
- **.NET 8 运行时国内直连提速 100×**：安装器切换微软中国边缘 CDN + 6 线程分片下载（免 VPN 实测 ~4.0 MB/s）。
- **壁纸库 8 线程 HTTP/1.1 并发 + 国内源接入**：突破默认 HTTP/2 单连接限速，新增系统代理低速自动故障转移与图形化国内 CDN 目录配置面板。

### 方式二：从源码编译构建 · Build from Source

**环境要求**
- Windows 10 (1809+) / Windows 11 (x64)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（建议 8.0.x）

> **任务栏透明实现说明**：Win11 22000+ 的任务栏是 XAML 岛，需借助 TranslucentTB 的 TAP 注入；Win10 的任务栏是传统 Win32 窗口，直接调用 `SetWindowCompositionAttribute` 即可，无需注入、无需重启 explorer。程序通过 `RtlGetVersion` 读取真实 Build 号自动分流。

**一键编译并打包单文件安装器**
```powershell
git clone https://github.com/kaite0481/AuraDock.git
cd AuraDock
powershell -ExecutionPolicy Bypass -File .\build.ps1
```
编译完成后，单文件安装器将生成在 `dist\AuraDockSetup.exe`。你也可以直接用 Visual Studio / Rider 打开根目录的 `AuraDock.sln` 进行开发调试。

---

## 📁 目录结构 · Project Structure

```text
AuraDock/
├── AuraDock/                     # 主程序 (.NET 8 WPF, win-x64)
│   ├── Assets/                   # 图标、花体字体、内置便携 TranslucentTB、支持页面素材
│   ├── Models/                   # AppConfig、DockItem、WallpaperModels
│   ├── Services/                 # 音频频谱、窗口追踪、透明任务栏、Media Foundation 视频引擎、多线程壁纸下载
│   └── Views/                    # ControlPanel、Dock、Clock、AudioVisualizers、WallpaperHub、PixelPets
├── AuraDockInstaller/            # 单文件安装/卸载引导器 (.NET Framework 4.7.2)
├── tools/                        # 国内 CDN 精选壁纸同步打包脚本 (sync_cn_wallpapers.ps1)
├── assets/                       # README 展示截图与图标
├── AuraDock.sln                  # 解决方案文件
├── build.ps1                     # 一键编译主程序 + 打包安装器脚本
└── LICENSE                       # GNU General Public License v3.0
```

---

## 🙏 开源致谢 · Acknowledgments

- **[TranslucentTB](https://github.com/TranslucentTB/TranslucentTB)** (`GPL-3.0`) — 提供底层 Windows 任务栏透明注入支持。
- **[Sucrose Wallpaper Engine](https://github.com/Taiizor/Sucrose)** (`GPL-3.0`) & **Mixkit** — 为云端免费动态壁纸库提供高质量公共内容索引。
- **[NAudio](https://github.com/naudio/NAudio)** (`MIT`) — 提供低延迟 WASAPI 系统音频回路采集能力。

---

## 📄 开源协议 · License

本项目遵循 **[GNU General Public License v3.0](LICENSE)** 开源协议发布。
