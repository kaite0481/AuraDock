<div align="center">
  <img src="assets/logo.png" alt="AuraDock Logo" width="110" />
  <h1>AuraDock</h1>
  <p><strong>A lightweight, glassmorphic Windows desktop customization suite &amp; cloud live wallpaper hub.</strong></p>
  <p>轻量级 Windows 桌面美化套件：悬浮 Dock 应用栏 · 手写花体时钟 · 双音频频谱 · 全透明任务栏 · 云端动态壁纸库</p>

  <p>
    <img src="https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20(x64)-0078D4?style=flat-square&logo=windows" alt="Platform" />
    <img src="https://img.shields.io/badge/.NET-8.0%20WPF-512BD4?style=flat-square&logo=dotnet" alt=".NET 8 WPF" />
    <img src="https://img.shields.io/badge/Installer-~2.5%20MB%20Single%20EXE-19D2F2?style=flat-square" alt="Installer Size" />
    <img src="https://img.shields.io/badge/License-GPL--3.0-BD30C7?style=flat-square" alt="License GPL-3.0" />
  </p>
</div>

---

## ✨ 功能亮点 · Features

| 模块 | 核心能力 |
| :--- | :--- |
| **🎨 智能 Dock 应用栏** | 支持桌面/资源管理器拖拽直加图标、实时窗口运行状态指示点、镜面倒影，内置 **6 种弹簧动效**（丝滑弹跳 / 经典波浪放大 / 果冻 Q 弹 / 悬浮霓虹光晕 / 灵动微摇摆 / 极简轻呼吸），支持置顶或贴合桌面底层。 |
| **🌌 云端动态壁纸库** | 控制中心左上角一键向左展开 **580px 壁纸抽屉**：内置国内直连云端视频壁纸源（Sucrose Store + Mixkit 备源）与中文搜索/分类筛选，点击即按需断点下载并在桌面底层流畅播放；亦支持导入本地 `.mp4 / .wmv / .mov / .jpg / .png / .webp`。 |
| **🎬 Win11 24H2/25H2 原生桌面引擎** | 针对 Windows 11 RaisedDesktop (`WS_EX_NOREDIRECTIONBITMAP`) 与经典 Win10 `WorkerW` 分别适配原生分层宿主窗口，基于 Media Foundation 硬解渲染、鼠标完全穿透、全屏/最大化应用自动暂停省资源、Explorer 重启自愈。 |
| **🕰️ 手写花体时钟 & 🔊 双音频律动** | 内置 Great Vibes / Alex Brush 手写英/中日期时钟；配备**短白色圆点音频条**与**长条紫青霓虹频谱**，共享单路 NAudio WASAPI 回路采集（双关闭时自动停采，零额外占用）。 |
| **🪟 任务栏透明 & 双击隐藏图标** | **双引擎自适应**：Win11 走内嵌便携版 TranslucentTB 的 TAP 注入（智能检测，避免无谓闪屏，支持一键刷新）；**Win10 走原生 `SetWindowCompositionAttribute` 合成，无需注入、不重启资源管理器**。两平台均支持关闭 / 全透明 / 毛玻璃 / 动态四档；支持桌面空白处双击隐藏/显示桌面图标（异常或正常退出自动恢复）。 |
| **🫧 仿 iOS 触感音效 & 像素萌宠打赏页** | 控制中心支持任务栏显示与最小化，操作配备 7~56ms 程序化合成为主的轻柔触感音效与弹簧回弹动效；顶部内置低调精致的「支持作者」弹窗与可戳动跳跃的像素萌宠乐园。 |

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
1. 前往本仓库右侧 **[Releases](../../releases)** 下载最新的 `AuraDockSetup_v4.4.0.exe`（仅约 **2.5 MB**，零多余捆绑）。
2. 双击运行安装：
   - 安装器基于 Windows 系统自带的 `.NET Framework 4.7.2` 编写，**全新系统可直接打开**。
   - 若本机尚未安装 `.NET 8 Desktop Runtime (x64)`，引导程序会通过国内直连高速线路自动下载并静默安装运行时，随后自动启动 AuraDock。
3. 支持随时再次运行安装器进行覆盖升级，或保留个人配置完成一键干净卸载（勾选「彻底清理」将连同本地壁纸缓存一并移除）。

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
│   ├── Services/                 # 音频频谱、窗口追踪、透明任务栏、云端目录/下载/播放引擎、触感音效
│   └── Views/                    # ControlPanel、Dock、Clock、AudioVisualizers、WallpaperHub、PixelPets
├── AuraDockInstaller/            # 单文件安装/卸载引导器 (.NET Framework 4.7.2, 约 2.5 MB)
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
