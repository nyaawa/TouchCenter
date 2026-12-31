# 触控中心 TouchCenter


> 触摸优先的 Windows 桌面控制中心 —— 从屏幕顶边轻轻一划，亮度、音量与音量合成器、媒体、网络、省电和常用工具都在手边。


> **⚠️ ARM64 用户请注意：本项目提供 ARM64（Windows on ARM）安装包与便携版，但开发者手头没有 ARM64 设备，ARM64 版本尚未在真机上实测，可能无法正常运行或存在未发现的问题。下载前请留意，遇到问题欢迎反馈。**

## 界面预览

| 控制中心效果 | 欢迎页与设置 |
| --- | --- |
| ![控制中心效果](preview-wallpaper.png) | ![欢迎页与设置](preview-over-window.png) |

## 简介

**触控中心（TouchCenter）** 是给触屏 Windows 设备用的「控制中心」小工具，适合二合一笔记本、触控平板、触屏一体机/掌机，也完全支持鼠标和键盘。

它平时只在**屏幕顶边**留一条几乎透明的细横线：轻点横条，或从屏幕顶边向下滑，就会在横条正下方拉出一块带柔和阴影的面板，把亮度、音量、媒体、Wi-Fi、蓝牙、省电、夜间模式、勿扰、截图、防误触和常用工具集中在一起，手指不用离开屏幕就能操作。

所有设置和日志只保存在本机，不需要账号；只有主动点击「检查更新」时才会访问一次 GitHub。

## 声明

- **AI 项目**：本项目是一个 AI 项目，代码主要由 AI 辅助编写与修改；按「现状」提供，不附带任何担保，使用风险自负。
- **严禁收费**：本项目仅供免费使用与学习交流。未经作者许可，**禁止以任何形式对本软件（含源码、安装包、便携版、修改版或衍生作品）收费、售卖、出租、倒卖、设置付费下载、捆绑付费销售或用于其他直接盈利目的**。
- **灵感来源**：项目灵感来源于 **TouchToys** 的控制面板部分，之后是自己动手搓的；本项目纯属个人心血来潮，也参考了 TouchToys 的一部分功能。
- **源码位置**：源码就在本仓库根目录（见下方「项目结构」），可免费查看、下载、修改，但请遵守 [LICENSE](LICENSE)。

## 主要功能

- **打开面板**：从顶边横条下滑或轻点、按自定义的全局快捷键（在 设置 → 基础设置 录制，默认未绑定，可分别设置「唤出面板 / 扬声器静音 / 麦克风静音」）、单击托盘图标，或在托盘右键选「显示控制中心」。
  - 下拉方式可在「设置 → 基础设置」切换：默认「白条下拉」（只在横条处下滑 / 轻点），也可改为「全局下拉」（从顶边任意位置下滑）。
  - 开启「全屏时隐藏控制中心」后，前台出现全屏窗口时自动隐藏横条和面板，退出全屏自动恢复（独占全屏受系统限制，横条可能仍显示在最上层）。
- **收起面板**：点面板外任意位置即可收起；在面板内容区向上滑、滚到末尾后继续上滑也会收起（带淡出上移动画）；操作面板里的功能后自动收起。
- **顶边横条**：点底栏圆形图钉解锁后，按住横条即可拖动（面板跟随，支持跨显示器），再点图钉固定；位置滑块、显示 / 隐藏、透明度、粗细、宽度在「设置 → 外观设置」。
- **截图**：
  - 点「截图」磁贴进入选区界面：悬停窗口单击截取该窗口，或按住拖动自由框选（选区可移动、可调长宽，✔ 保存 / ✖ 退出）；Esc 或右键取消。
  - 截图完成后顶边横条显示对应类型的徽标（全屏 / 区域·窗口）。
  - 按住顶边横条约 0.7 秒，或点「全屏截图」磁贴，直接全屏截图。
  - 截图保存到「图片\Screenshots」并复制到剪贴板，可沿用通知 / 图标提示开关；「指定应用」里给截图指定了程序时优先使用指定程序。
- **顶部开关**：Wi-Fi、蓝牙（带网络 / 设备抽屉，可输入密码、唤起触控键盘）、移动热点、飞行模式、省电模式、单击打开、夜间模式、勿扰（专注助手）。夜间模式与勿扰点击切换并同步状态，右键打开对应的 Windows 设置页。省电模式：Windows 11 切换节电模式；Windows 10 只在「节电模式（电池叶子）」与「更好的性能」两挡之间切换，仅处于节电模式时方块高亮，手动选其他挡位时不接管，插电时无法开启节电模式。亮度 / 音量滑块支持按住圆点立即拖动、轻点轨道设值，竖向滑动会让给面板手势。
- **亮度、音量与音频**：亮度滑块；音量滑块与左侧静音按钮；点音量条右侧箭头打开「音量合成器」，按应用单独调节音量或静音，「刷新」手动更新会话列表，「全部静音」再次点击恢复静音前各会话的状态；音量条最右侧按钮静音麦克风；「音频设备」磁贴切换扬声器、耳机和麦克风。
- **媒体、时钟与电量**：显示当前播放的媒体信息，支持上一曲 / 播放暂停 / 下一曲；时钟下方显示电池电量（没有电池自动隐藏）。
- **防误触**：开启后手指或触控笔点不到最大化、全屏、右上角贴靠窗口的关闭按钮；物理鼠标不受影响，可随时关闭。
  
## 系统要求

- Windows 10（1903 及以上）/ Windows 11，提供 **x64** 与 **ARM64** 版本（请下载与系统架构对应的安装包或便携版；不提供 x86 32 位版本）。
- **ARM64 版本未在 ARM64 设备上实测**（开发者没有 ARM64 设备）；x64 版本在 Windows 10 22H2 触屏设备上实测，Windows 11 未实测。
- 不需要单独安装 .NET，不需要管理员权限。
- 触屏设备体验最佳；鼠标、键盘同样可用。

## 下载与安装

最新版本和更新说明请在 **GitHub Releases** 查看和下载：

**https://github.com/nyaawa/TouchCenter/releases/latest**

- **安装版（推荐）**：下载 `TouchCenterSetup-<版本>-x64.exe`（或 `-arm64.exe`），默认安装到 `%LOCALAPPDATA%\Programs\TouchCenter`，按用户安装，不需要管理员权限；可在 Windows「设置 → 应用」里卸载（卸载时默认保留设置和日志）。
- **便携版**：下载 `TouchCenter-<版本>-portable-x64.zip`（或 `-arm64.zip`），解压到一个固定的文件夹（不要直接在压缩包里运行），双击 `TouchCenter.exe` 即可；退出程序并删除 `TouchCenter.exe` 即卸载。
- 每个 Release 里都附有各架构的安装版、便携版和对应的 SHA-256 校验值；安装包和程序未做代码签名，首次运行如出现 SmartScreen 提示，点「更多信息 → 仍要运行」即可。

## 从源码构建

源码使用 C# / WPF（.NET 8）编写，界面为原生 Windows 窗口，无第三方 UI 框架。

**环境要求**

- Windows 10 1903+ 或 Windows 11（x64 或 ARM64）
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- 可选：[Inno Setup 6](https://jrsoftware.org/isdl.php)（仅生成安装包时需要）

**直接编译运行**

```powershell
dotnet build .\TouchCenter.csproj -c Debug
dotnet run --project .\TouchCenter.csproj
```

**一键打包（自包含单文件 + 便携版 zip + 安装包）**

```powershell
powershell -ExecutionPolicy Bypass -File .\build_release.ps1
# 或双击 build_release.cmd
```

产物位于 `publish\`（x64 / ARM64 自包含 exe）和 `dist\`（便携版 zip 与安装包）。脚本会自动查找 `dotnet` 与 `ISCC.exe`，也可以用环境变量 `DOTNET_ROOT` / `ISCC_EXE` 显式指定。安装包使用仓库内 `installer\Languages\ChineseSimplified.isl`。

**仅重新编译安装包**（先保证 `publish\x64\TouchCenter.exe` 与 `publish\arm64\TouchCenter.exe` 已存在）：

```powershell
ISCC.exe /DMyArch=x64 installer\TouchCenter.iss
ISCC.exe /DMyArch=arm64 installer\TouchCenter.iss
```

> 注意：`build_release.ps1` 会覆盖 `publish\` 与 `dist\` 下的同名产物；打包前请先从托盘退出正在运行的触控中心。

## 项目结构

| 路径 | 内容 |
|---|---|
| `App.xaml(.cs)` | 程序入口、单实例、托盘与全局协调 |
| `EdgeHotZoneWindow.cs` | 顶边横条与面板窗口（滑动唤出 / 收起、关闭动画） |
| `MainWindow.xaml(.cs)` | 控制中心面板（磁贴、滑块、音量合成器、快捷启动等） |
| `SettingsWindow.xaml(.cs)` | 设置窗口（欢迎、基础设置、指定应用、外观、关于） |
| `RegionCaptureWindow.cs`、`QrScannerWindow.*` | 区域 / 窗口截图选区、扫码窗口 |
| `TrayHost.cs` | 系统托盘图标与菜单 |
| `Services\` | 电源、音量、网络、蓝牙、亮度、媒体、快捷键、截图、设置、本地化等服务 |
| `Interop\` | Win32、WNF、触控原始输入等系统互操作 |
| `Assets\` | 应用与托盘图标 |
| `installer\` | Inno Setup 安装脚本与中文语言文件 |

## 第三方组件与说明

- [ZXing.Net](https://github.com/micjahn/ZXing.Net)（Apache-2.0）：二维码解码。
- [System.Management](https://www.nuget.org/packages/System.Management)（MIT）：系统管理查询。
- 夜间模式、勿扰（专注助手）、蓝牙开关、省电模式（Windows 10 节电模式）等通过 Windows 未公开或未文档化接口实现，不同 Windows 版本或策略下行为可能不同；失败时程序会给出提示或改为打开对应系统设置页。
- 安装包的中文语言文件 `installer\Languages\ChineseSimplified.isl` 来自 Inno Setup 社区翻译（见文件头部说明）。
- 本项目与 Microsoft 无关；Windows 是 Microsoft 的商标。

## 数据位置

| 内容 | 位置 |
|---|---|
| 设置 | `%APPDATA%\TouchCenter\settings.json` |
| 日志 | `%LOCALAPPDATA%\TouchCenter\app.log` |
| 开机自启（可选） | `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 下的 `TouchCenter` 值 |

## 已知限制

- Windows 11 未在本机实测；ARM64 版本已提供，但未在 ARM64 设备上实测。
- 仅提供 x64 与 ARM64 版本（不提供 x86 32 位）。
- 开启「全屏时隐藏控制中心」后，独占全屏（独享显示模式）受 Windows 限制，横条可能仍显示在最上层。
- 「夜间模式」与「勿扰」通过系统接口切换，个别 Windows 版本或策略下可能提示不支持或切换失败，此时右键磁贴可直接打开对应设置页。
- 触控键盘依赖 Windows 自带的 TabTip（平板输入）；被精简或禁用平板输入的系统可能无法唤起。
- 自包含单文件首次启动会把运行库释放到临时目录，第一次打开稍慢，属正常现象。
- 「检查更新」访问 GitHub 公开接口，网络较慢或受限时会提示检查失败，不影响其它功能。
- 旋转锁定依赖设备本身支持自动旋转。

## 许可证

本项目源码公开，采用 [TouchCenter 非商业许可（禁止收费）](LICENSE)：可免费使用、复制、修改与再分发，但**严禁任何形式的收费 / 售卖**，转载请注明出处。
