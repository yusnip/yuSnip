<img src="../assets/yusnip-logo.png" alt="yuSnip 标志" width="72" height="72">

# yuSnip

**截一张图，画一个圈，写一句话——把想法留在画面上。**

**简体中文** · [English](README.en.md)

yuSnip 是一款从设计师视角打磨的免费开源 Windows + macOS 截图、贴图与录屏工具。它适合经常用截图写教程、记录问题或对照设计稿的人。框选之后，你可以直接标注、取字、录屏，也可以把结果钉在屏幕上接着用。开发者可以从源码构建，或把截图、OCR 和贴图接进自己的自动化流程。

[下载 yuSnip](https://github.com/yusnip/yuSnip/releases/latest) · [官方网站](https://yusnip.top/) · **[用户文档](USER_GUIDE.md)** · [更新记录](../更新记录.txt) · [源码构建](#从源码构建) · [问题反馈](https://github.com/yusnip/yuSnip/issues)

支持 Windows 10 版本 2004（内部版本 19041）及以上和 Windows 11 x64。
支持 macOS 11 及以上。

在 GitHub Release 中可下载对应的版本：

### Windows 用户

Windows 用户可下载安装版 `yuSnip-<version>-Setup.exe` 或便携版 `yuSnip-<version>-Portable.zip`（均内置轻量原生启动壳 `yuSnip.exe`）。

### macOS 用户

macOS 版目前以 Pre-release 形式发布，不会出现在「最新正式版」页面。请点击 [GitHub Releases](https://github.com/yusnip/yuSnip/releases)，在页面左侧的版本列表里找到带有「macOS 版」字样的条目（例如 `yuSnip v1.7.8（macOS 版）`，标签 `v1.7.8-macos`），即可下载对应的 `.aar` 压缩包。

macOS 用户可下载最新的 `.aar` 压缩包（Apple Archive，体积比 zip 更小，访达直接双击即可解压）：M 系列芯片选择 `yuSnip-<version>-macos-arm64.aar`，Intel 芯片选择 `yuSnip-<version>-macos-x64.aar`。

macOS 用户下载完压缩包后，访达双击解压得到 `yuSnip.app`，**建议先不打开**，先在设置里给好权限再打开，因为权限给好以后要重启软件才能生效。请在「系统设置...」→「隐私与安全性」里，给下面这些权限（部分系统版本名字可能会不一样），打开权限，然后把 `yuSnip.app` 拖进去：

1. 屏幕录制 / 录屏与系统录音（用于截图等核心功能）
2. 辅助功能 / 设备控制和数据访问 / 系统与 App 保护覆盖 （用于全局快捷键触发等触发类能力）

  👉 在比较新的 macOS 27 版本中，🍎 将名字改为了「系统与 App 保护覆盖」，点击 + 号，点击左下角的「覆盖系统保护」，随后在弹出的页面里，逐个点击「好」，然后点击左下角的「允许系统与 App 保护覆盖」。（提示：这个似乎只能每个点「好」才可以完成，软件本身并不一定会用到每个权限）

## macOS 分支介绍

功能和 UI 完全基于 Windows 分支做，版本和 Windows 分支的版本完全同步，macOS 分支会根据情况从 main 分支拉取最新代码，然后视情况完成迁移（例如主分支修的是 Windows 专属 bug，那么显然不需要迁移），所以 macOS 发布的版本会跳跃，用户在下载版本的时候，找到最新的版本号下载即可。

macOS 11 及以上均可安装。系统内录声音使用 ScreenCaptureKit 的音频采集能力，需要 macOS 13.0 及以上；在 macOS 12 及以下会自动降级为仅录画面/麦克风并给出提示。


## 界面与交互

### 截图界面

框选时，放大镜跟着光标走。选区确认后，尺寸、圆角、描边和阴影就在框边调，标注工具紧贴选区下沿，方便一边看画面一边操作。

<details>
<summary>展开截图操作演示（GIF，约 22 MB）</summary>

![yuSnip 截图界面演示，展示放大镜、框选和选区旁的工具栏](../assets/showcase/capture-interface.gif)

</details>

### 设置界面

概览和工具栏编辑用同一套侧栏导航、搜索和紫灰配色。点图可看完整尺寸。

| 概览 | 工具栏与样式 |
| --- | --- |
| [![yuSnip 设置概览，含天气、使用趋势和组件状态](../assets/showcase/settings-overview.png)](../assets/showcase/settings-overview.png) | [![yuSnip 工具栏与样式设置，含工具栏预览、分组和工具池](../assets/showcase/settings-toolbar.png)](../assets/showcase/settings-toolbar.png) |
| 使用趋势和组件状态集中在一页，打开设置就能看到。 | 预览、分组和工具池分开排列，拖动调整时能对照当前布局。 |

[查看设置说明](USER_GUIDE.md#sec-13)

## 快速上手

Windows 下载并运行 `yuSnip.exe` 后，在任务栏右下角的系统托盘找到 yuSnip；右键托盘图标可进入截图、历史记录和设置。macOS 双击运行 `yuSnip.app` 后，在屏幕右上角菜单栏找到 yuSnip 图标（左键直接开始截图，右键或 Control+点击打开菜单）。第一次可以截一张参考图，画个箭头，再选「复制」或「贴图」。

| 操作 | Windows 默认快捷键 | macOS 默认快捷键 |
| --- | --- | --- |
| 区域截图 | `Ctrl+Alt+A` | `⌃⌘A` |
| 把剪贴板图片或文字贴到屏幕上 | `F3` | `F3` |
| 截图并识别文字 | `Ctrl+Alt+O` | `⌃⌘O` |
| 截图翻译并贴到屏幕上 | `Ctrl+Alt+F` | `⌘⌥F` |
| 显示或隐藏全部贴图 | `Shift+F3` | `Shift+F3` |
| 开始 / 取消录制 | `F9` | `F9` |

快捷键可在「设置 → 快捷键与动作」修改；Windows 上也可以单独绑定 `PrtSc` 触发截图，macOS 可在设置中改绑其他按键。第一次用 OCR、抠图、本地翻译、背景修复或部分录屏功能时，Windows 可在「设置 → 依赖运行」安装所需组件，或选择本机已有的 FFmpeg 目录；macOS 也支持应用内下载 FFmpeg 并在设置中选择本机目录（本地离线翻译等 Windows 专属能力在 macOS 隐藏）。macOS 可在「设置 → 基本 → 开机启动」开启登录后自动在后台启动（写入用户级 LaunchAgent，不弹出终端窗口）；应用内更新暂未适配 macOS，请从 GitHub Releases 下载新版。 [快速入门](USER_GUIDE.md#sec-01) · [常见问题](USER_GUIDE.md#sec-15)

## 使用场景

### 截图后直接做完标注

截一个弹窗或按钮时，可以让选框吸附到窗口或界面元素。遇到不规则轮廓，可以用钢笔圈出；需要对齐细边时，可以用放大镜和方向键逐像素调整。反复截同一处，还可以恢复上次选区的位置和大小。

做教程时，在图上画箭头、加步骤序号，用荧光笔或聚光灯标出当前区域（荧光笔支持斜切 / 矩形 / 圆形笔形与 OCR 智能选字高亮）；做工单配图时，用马赛克、模糊（支持自由画笔）或「消除」模式（LaMa 离线背景修复）处理画面杂物与敏感信息。截图内还支持 `Shift+Q` 扫码和 `` ` `` 切换鼠标光标入画。已有标注可以回选、移动和撤销。成品可以直接复制、保存或贴图。 [截图](USER_GUIDE.md#sec-02) · [标注](USER_GUIDE.md#sec-03)

### 横向和纵向长截图都能从中间开始

竖向可截网页和长列表，横向可截宽表格或时间线。手动或自动滚动时，可以边截边看全景预览。起点选在中间，可以向两头补齐；内容截多了，可以裁掉首尾。遇到反复出现的页眉或侧栏，拼接会尝试在成图里只保留一份。长图完成后也可以直接贴到屏幕上。 [长截图](USER_GUIDE.md#sec-09)

### 把参考图留在屏幕上继续用

截图、剪贴板内容和历史图片都能贴在其他窗口上方。对照设计稿时，可以降低不透明度并打开鼠标穿透（Windows 默认 `Ctrl+P`，macOS 默认 `⌘P`），直接操作下方窗口。需要补说明时，选中贴图按 `Space` 进入标注（两平台相同）。还可以把多张图片合到同一画布（Windows 默认 `Ctrl+X`，macOS 默认 `⌘X`），各自移动和缩放，适合并排放改动前后的画面。正常退出后重新打开 yuSnip，活跃贴图可以随会话恢复。 [贴图与画布](USER_GUIDE.md#sec-05)

### 在图片上选字，也能整理整页识别结果

图片贴在桌面上时，按住 `Alt`（macOS 为 `Option` / `⌥`）拖选，就能只复制想要的几字；右键「翻译」可原地替换为译文图，再次点击一键切换原图与译文。处理整页截图时，OCR 窗口采用固定左右分栏对照原图，支持低对比度「增强识别」、调整行顺序、改错字、清理多余字符，再复制或导出文本。人像和通用抠图也在本机处理，结果可以带透明背景继续贴图或复制。 [OCR](USER_GUIDE.md#sec-06) · [智能抠图](USER_GUIDE.md#sec-matting)

### 录下一个问题是怎么发生的

框住需要演示的区域再录屏，可以暂停和继续，也可以显示鼠标点击效果、按键提示，或在录制过程中加标注。系统声音和麦克风可以独立控制（macOS 系统内录需要 13.0 及以上），MP4 可保留分离音轨供后期剪辑。结束后先预览，再导出 MP4 或 GIF。 [录屏与导出](USER_GUIDE.md#sec-record)

### 把高频操作做成一个快捷动作

可以分别调整截图、贴图、长截图和录屏的工具栏。自定义动作可以先等待再截图、为单次截图关闭描边，或为单个动作单独指定翻译引擎（也内置划词静默翻译预设）。截图历史支持收集范围、存储上限与目录设置，并按时间或识别文字检索。模型空闲释放内存可按模块独立设置（含「常驻」）；Windows 版支持「后台更新」静默自动更新，macOS 版暂不支持应用内更新。

翻译默认内置「微软翻译」开箱即用，也支持本地离线双档模型（Mozilla Bergamot 轻量包 / 混元 Hy-MT3 高精包）、AI 模型以及百度 / 有道 API。图片翻译默认走本机合成与流式逐块替换（百度 / 有道可选云端原厂）；翻译结果工作台采用固定左右分栏（编辑 / 译文 / 对照三视图、窗内切换引擎对比、记忆视图与尺寸），极简浮窗也可在位置选项中设为「关闭」直接打开大窗。翻译、AI 和云同步属于按需使用的联网功能，相关内容会按你的配置发送给所选服务。 [快捷键与动作](USER_GUIDE.md#sec-11) · [截图历史](USER_GUIDE.md#sec-10) · [翻译](USER_GUIDE.md#sec-07)

## 从源码构建

项目使用 .NET 10 SDK 与 Avalonia。

### Windows 构建

下载或克隆仓库后，在 Windows x64 安装 .NET 10 SDK，从仓库根目录执行。 [build.ps1](../build.ps1) · [SDK 版本](../src/global.json)

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

开发构建输出到 `dist/debug/`。从该目录启动 `yuSnip.exe`，并保留同目录的依赖文件。需要 NativeAOT 时，先安装 Visual Studio 或 Build Tools 的「使用 C++ 的桌面开发」工作负载和 Windows SDK，再在命令末尾加 `-NativeAot`。输出在 `dist/win-x64/`。

### macOS 构建

需要 macOS 11 及以上、Xcode Command Line Tools、.NET SDK，以及 Homebrew 的 `mono-libgdiplus`（`brew install mono-libgdiplus`；构建 x64 包还需要 x86_64 的 `mono-libgdiplus`）。在仓库根目录执行：

```bash
./tools/build-macos.sh --release
open dist/macos/arm64/yuSnip.app   # Apple Silicon
open dist/macos/x64/yuSnip.app     # Intel
```

输出为两个独立架构的标准 `.app`：`dist/macos/arm64/yuSnip.app` 与 `dist/macos/x64/yuSnip.app`。需要 Developer ID 签名、Apple 公证、staple 并生成 `.aar` 发布包时执行 `./tools/build-macos.sh --release --notarize`，或单独执行 `./tools/sign-notarize-macos.sh`；发布包输出为 `dist/macos/yuSnip-<version>-macos-arm64.aar` 与 `dist/macos/yuSnip-<version>-macos-x64.aar`。详见 [macOS 平台支持](macos-port.md)。

### 源码导航

| 项目 | 从这里找什么 |
| --- | --- |
| [ScreenCaptureTool](../src/ScreenCaptureTool/) | 桌面应用、窗口与交互 |
| [ScreenCaptureTool.Core](../src/ScreenCaptureTool.Core/) | 截图处理、OCR、抠图、录屏和其他核心功能 |
| [ScreenCaptureTool.LongScroll](../src/ScreenCaptureTool.LongScroll/) | 长截图采集、拼接和预览 |
| [ScreenCaptureTool.Platform](../src/ScreenCaptureTool.Platform/) | Windows API 与平台互操作 |
| [ScreenCaptureTool.Ocr](../src/ScreenCaptureTool.Ocr/) | 可选的 Windows OCR 验证入口 |
| [ScreenCaptureTool.Mac](../src/ScreenCaptureTool.Mac/) | macOS 应用入口、菜单栏托盘与平台适配 |
| [ScreenCaptureTool.Core.Mac](../src/ScreenCaptureTool.Core.Mac/) | macOS 录屏、截图与核心能力兼容实现 |
| [ScreenCaptureTool.Platform.Mac](../src/ScreenCaptureTool.Platform.Mac/) | macOS 原生 API 封装与平台兼容层 |
| [YuSnipMac.m](../src/native/macos/YuSnipMac.m) | AppKit / ScreenCaptureKit 原生桥 |

完整解决方案位于 [ScreenCaptureTool.sln](../src/ScreenCaptureTool.sln)；macOS 构建脚本与说明见 [macos-port.md](macos-port.md)。

### 在脚本中调用

可以从命令行触发已配置的动作。下面的命令启动名为「区域截图」的动作，动作名称须与本机列表一致。也可以从动作编辑器复制对应命令。 [脚本与自动化](USER_GUIDE.md#sec-12)

Windows：

```powershell
.\yuSnip.exe -a "区域截图"
```

macOS（应用已启动时会通过进程间通信把动作转发给正在运行的实例；未启动时会启动应用并执行该动作）：

```bash
/Applications/yuSnip.app/Contents/MacOS/yuSnip -a "区域截图"
```

## 反馈与贡献

欢迎反馈问题、建议功能或提交 Pull Request。分享截图或日志前请遮盖私人信息。 [提交反馈](https://github.com/yusnip/yuSnip/issues/new/choose) · [贡献指南](CONTRIBUTING.md) · [私密安全报告](SECURITY.md)

[使用统计与隐私](USER_GUIDE.md#sec-13-h6)

### 贡献者

感谢所有为 yuSnip 贡献代码与想法的开发者：

<a href="https://github.com/yusnip/yuSnip/graphs/contributors">
  <img src="https://contrib.rocks/image?repo=yusnip/yuSnip" alt="yuSnip 贡献者列表" />
</a>

## 技术栈与第三方致谢

| 用途 | 主要组件 |
| --- | --- |
| 桌面界面 | **.NET 10、Avalonia UI、SkiaSharp** 提供运行环境、界面框架和图形渲染。 |
| 离线 OCR | **PaddleOCR PP-OCRv6 small** 的检测和识别模型由 **ONNX Runtime** 在本机运行。 |
| 智能抠图 | **U²-NetP** 用于通用主体分割，**MODNet** 用于人像抠图。 |
| 背景修复与消除 | **LaMa** 用于图片翻译背景修复与马赛克「消除」模式（按需下载）。 |
| 本地离线翻译 | **Mozilla Bergamot**（轻量包，中英互译）与 **混元 Hy-MT3**（高精包，102 语种），均按需下载。 |
| 长截图 | **OpenCV / OpenCvSharp** 用于匹配滚动帧和拼接长图。 |
| 录屏与导出 | Windows 默认优先使用 **Windows Media Foundation**，**FFmpeg** 用于可选录屏引擎、WebP 动图导出和部分转码；macOS 使用 **FFmpeg** 配合 **ScreenCaptureKit**（macOS 13+ 支持系统内录声音）。 |

## Code signing policy

Free code signing provided by [SignPath.io](https://signpath.io/), certificate by [SignPath Foundation](https://signpath.org/).

- **代码签名与构建来源**：Windows 正式版通过 GitHub Actions（GitHub 官方托管运行器）从本公开仓库自动构建并提交 SignPath 签名，不接受未公开源码的本地构建包签名；macOS 正式版使用 Developer ID 签名并提交 Apple 公证、staple 后分发（脚本见 `tools/sign-notarize-macos.sh`）。
- **团队角色（Roles）**：
  - **Author / Reviewer / Approver**：仓库维护者（北京林或西 / `@linhuoxi`）。所有正式发布均须经维护者复核提交并在 SignPath 平台批准后签发。
- **隐私声明（Privacy Policy）**：yuSnip 为本地优先的桌面截图、OCR 与录屏工具，默认不收集或上传任何遥测数据与截图内容；仅在用户主动触发在线翻译、自定义 AI 模型、云同步、按需下载运行组件或检查更新时发起对应网络请求。

## 开源许可

yuSnip 由北京林或西维护。自有源码采用 MIT 许可，可使用、修改、分发和商用，分发时须保留版权与许可声明。第三方库、模型和组件各自遵循其许可。 [MIT 许可证](../LICENSE) · [第三方许可](../src/ScreenCaptureTool/Assets/ThirdParty/)

## 支持 yuSnip

如果 yuSnip 已经成了你日常截图、标注或提取文字的顺手工具，欢迎请我喝杯咖啡。你的赞赏支持我继续打磨界面和交互、修复问题。yuSnip 免费使用，赞赏随心。

**微信赞赏** · 用微信「扫一扫」识别下方赞赏码。点击图片可查看原图。

<a href="../src/ScreenCaptureTool/Assets/WeChatAppreciation.jpg"><img src="../src/ScreenCaptureTool/Assets/WeChatAppreciation.jpg" alt="yuSnip 作者的微信赞赏码" width="220"></a>
