<img src="../assets/yusnip-logo.png" alt="yuSnip 标志" width="72" height="72">

# yuSnip

**截一张图，画一个圈，写一句话——把想法留在画面上。**

**简体中文** · [English](README.en.md)

yuSnip 是一款从设计师视角打磨的免费开源 Windows / macOS 截图、贴图与录屏工具。它适合经常用截图写教程、记录问题或对照设计稿的人。框选之后，你可以直接标注、取字、录屏，也可以把结果钉在屏幕上接着用。开发者可以从源码构建，或把截图、OCR 和贴图接进自己的自动化流程。

[下载 yuSnip](https://yusnip.top/download.html) · [官方网站](https://yusnip.top/) · **[用户文档](USER_GUIDE.md)** · [更新记录](../更新记录.txt) · [源码构建](#从源码构建) · [问题反馈](https://github.com/yusnip/yuSnip/issues)

支持 Windows 10 版本 2004（内部版本 19041）及以上和 Windows 11 x64，以及 macOS 11 及以上（Apple Silicon 与 Intel，macOS 版由 [@Darcy-C](https://github.com/Darcy-C) 独立维护）。

### Windows 用户

从 [官网下载页](https://yusnip.top/download.html) 或 [GitHub Releases（最新正式版）](https://github.com/yusnip/yuSnip/releases/latest) 的「Assets」中下载安装版 `yuSnip-<version>-Setup.exe` 或便携版 `yuSnip-<version>-Portable.zip`（均内置轻量原生启动壳 `yuSnip.exe`）。

### macOS 用户

- **官网国内高速下载**：[https://yusnip.top/download.html#macos](https://yusnip.top/download.html#macos)（由服务器自动巡航同步自 GitHub Releases）
- **GitHub Releases**：[https://github.com/yusnip/yuSnip/releases](https://github.com/yusnip/yuSnip/releases)（macOS 版以 Pre-release 形式发布，不占用 Windows 最新正式版入口，在版本列表中查找带 `-macos` 标签的条目，例如 `v1.7.8-macos`）

选择与你机型对应的 `.aar` 压缩包（Apple Archive，访达直接双击即可解压得到 `yuSnip.app`）：

- **Apple Silicon（M 系列芯片）**：`yuSnip-<version>-macos-arm64.aar`
- **Intel 芯片**：`yuSnip-<version>-macos-x64.aar`

**首次运行权限设置**：解压得到 `yuSnip.app` 后，建议先在「系统设置 → 隐私与安全性」授予以下权限再启动应用（若启动后授权，按提示重启一次 yuSnip 即可生效）：

1. **屏幕录制 / 录屏与系统录音**（用于截图等核心功能）
2. **辅助功能 / 设备控制和数据访问 / 系统与 App 保护覆盖**（用于全局快捷键等触发能力）

macOS 版已使用 Developer ID 签名并经 Apple 公证，后续同证书版本更新无需重复授权。录屏系统内录声音使用 ScreenCaptureKit，需要 macOS 13.0 及以上；macOS 12 及以下会自动降级为仅录画面 / 麦克风并提示。

**分支与版本说明**：`main` 分支维护 Windows 版，`macos` 分支由 [@Darcy-C](https://github.com/Darcy-C) 独立维护。macOS 版功能与 UI 跟随主线按需同步，遇到仅影响 Windows 的提交会跳过，也可能包含 macOS 单平台修补版本（如 `1.7.8.1`），下载最新版本即可。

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

下载并运行 `yuSnip.exe` 后，在任务栏右下角的系统托盘找到 yuSnip。右键托盘图标可进入截图、历史记录和设置。第一次可以截一张参考图，画个箭头，再选「复制」或「贴图」。

| 默认快捷键 | 操作 |
| --- | --- |
| `Ctrl+Alt+A` | 区域截图 |
| `F3` | 把剪贴板图片或文字贴到屏幕上 |
| `Ctrl+Alt+O` | 截图并识别文字 |
| `Ctrl+Alt+F` | 截图翻译并贴到屏幕上 |
| `Shift+F3` | 显示或隐藏全部贴图 |

快捷键可在「设置 → 快捷键与动作」修改，也可以单独用 `PrtSc` 触发截图。第一次用 OCR、抠图、本地翻译、背景修复或部分录屏功能时，可在「设置 → 依赖运行」安装所需组件，或选择本机已有的 FFmpeg 目录。 [快速入门](USER_GUIDE.md#sec-01) · [常见问题](USER_GUIDE.md#sec-15)

## 使用场景

### 截图后直接做完标注

截一个弹窗或按钮时，可以让选框吸附到窗口或界面元素。遇到不规则轮廓，可以用钢笔圈出；需要对齐细边时，可以用放大镜和方向键逐像素调整。反复截同一处，还可以恢复上次选区的位置和大小。

做教程时，在图上画箭头、加步骤序号，用荧光笔或聚光灯标出当前区域（荧光笔支持斜切 / 矩形 / 圆形笔形与 OCR 智能选字高亮）；做工单配图时，用马赛克、模糊（支持自由画笔）或「消除」模式（LaMa 离线背景修复）处理画面杂物与敏感信息。截图内还支持 `Shift+Q` 扫码和 `` ` `` 切换鼠标光标入画。已有标注可以回选、移动和撤销。成品可以直接复制、保存或贴图。 [截图](USER_GUIDE.md#sec-02) · [标注](USER_GUIDE.md#sec-03)

### 横向和纵向长截图都能从中间开始

竖向可截网页和长列表，横向可截宽表格或时间线。手动或自动滚动时，可以边截边看全景预览。起点选在中间，可以向两头补齐；内容截多了，可以裁掉首尾。遇到反复出现的页眉或侧栏，拼接会尝试在成图里只保留一份。长图完成后也可以直接贴到屏幕上。 [长截图](USER_GUIDE.md#sec-09)

### 把参考图留在屏幕上继续用

截图、剪贴板内容和历史图片都能贴在其他窗口上方。对照设计稿时，可以降低不透明度并打开鼠标穿透，直接操作下方窗口。需要补说明时，选中贴图按 `Space` 进入标注。还可以把多张图片合到同一画布，各自移动和缩放，适合并排放改动前后的画面。正常退出后重新打开 yuSnip，活跃贴图可以随会话恢复。 [贴图与画布](USER_GUIDE.md#sec-05)

### 在图片上选字，也能整理整页识别结果

图片贴在桌面上时，按住 `Alt` 拖选，就能只复制想要的几字；右键「翻译」可原地替换为译文图，再次点击一键切换原图与译文。处理整页截图时，OCR 窗口采用固定左右分栏对照原图，支持低对比度「增强识别」、调整行顺序、改错字、清理多余字符，再复制或导出文本。人像和通用抠图也在本机处理，结果可以带透明背景继续贴图或复制。 [OCR](USER_GUIDE.md#sec-06) · [智能抠图](USER_GUIDE.md#sec-matting)

### 录下一个问题是怎么发生的

框住需要演示的区域再录屏，可以暂停和继续，也可以显示鼠标点击效果、按键提示，或在录制过程中加标注。系统声音和麦克风可以独立控制，MP4 可保留分离音轨供后期剪辑。结束后先预览，再导出 MP4 或 GIF。 [录屏与导出](USER_GUIDE.md#sec-record)

### 把高频操作做成一个快捷动作

可以分别调整截图、贴图、长截图和录屏的工具栏。自定义动作可以先等待再截图、为单次截图关闭描边，或为单个动作单独指定翻译引擎（也内置划词静默翻译预设）。开了截图历史后，可以自由勾选收集范围、配置保留上限与目录，并按时间或图里的文字找回旧截图。软件支持「后台更新」静默自动更新，模型空闲释放内存可按模块独立设置（含「常驻」）。

翻译默认内置「微软翻译」开箱即用，也支持本地离线双档模型（Mozilla Bergamot 轻量包 / 混元 Hy-MT3 高精包）、AI 模型以及百度 / 有道 API。图片翻译默认走本机合成与流式逐块替换（百度 / 有道可选云端原厂）；翻译结果工作台采用固定左右分栏（编辑 / 译文 / 对照三视图、窗内切换引擎对比、记忆视图与尺寸），极简浮窗也可在位置选项中设为「关闭」直接打开大窗。翻译、AI 和云同步属于按需使用的联网功能，相关内容会按你的配置发送给所选服务。 [快捷键与动作](USER_GUIDE.md#sec-11) · [截图历史](USER_GUIDE.md#sec-10) · [翻译](USER_GUIDE.md#sec-07)

## 从源码构建

项目使用 .NET 10 与 Avalonia。下载或克隆仓库后，在 Windows x64 安装 .NET 10 SDK，从仓库根目录执行。 [build.ps1](../build.ps1) · [SDK 版本](../src/global.json)

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

开发构建输出到 `dist/debug/`。从该目录启动 `yuSnip.exe`，并保留同目录的依赖文件。需要 NativeAOT 时，先安装 Visual Studio 或 Build Tools 的「使用 C++ 的桌面开发」工作负载和 Windows SDK，再在命令末尾加 `-NativeAot`。输出在 `dist/win-x64/`。

### 源码导航

| 项目 | 从这里找什么 |
| --- | --- |
| [ScreenCaptureTool](../src/ScreenCaptureTool/) | 桌面应用、窗口与交互 |
| [ScreenCaptureTool.Core](../src/ScreenCaptureTool.Core/) | 截图处理、OCR、抠图、录屏和其他核心功能 |
| [ScreenCaptureTool.LongScroll](../src/ScreenCaptureTool.LongScroll/) | 长截图采集、拼接和预览 |
| [ScreenCaptureTool.Platform](../src/ScreenCaptureTool.Platform/) | Windows API 与平台互操作 |
| [ScreenCaptureTool.Ocr](../src/ScreenCaptureTool.Ocr/) | 可选的 Windows OCR 验证入口 |

完整解决方案位于 [ScreenCaptureTool.sln](../src/ScreenCaptureTool.sln)。

### 在脚本中调用

可以从命令行触发已配置的动作。下面的命令启动名为「区域截图」的动作，动作名称须与本机列表一致。也可以从动作编辑器复制对应命令。 [脚本与自动化](USER_GUIDE.md#sec-12)

```powershell
.\yuSnip.exe -a "区域截图"
```

## 反馈与贡献

欢迎反馈问题、建议功能或提交 Pull Request。分享截图或日志前请遮盖私人信息。 [提交反馈](https://github.com/yusnip/yuSnip/issues/new/choose) · [贡献指南](CONTRIBUTING.md) · [私密安全报告](SECURITY.md)

[使用统计与隐私](USER_GUIDE.md#sec-13-h6)

### 贡献者

感谢所有为 yuSnip 贡献代码与想法的开发者：

<p>
  <a href="https://github.com/Darcy-C">
    <img src="https://github.com/Darcy-C.png?size=96" width="48" height="48" alt="Darcy-C" />
  </a>
  <br />
  macOS 版本由 <a href="https://github.com/Darcy-C"><strong>@Darcy-C</strong></a> 独立移植与维护。
</p>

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
| 录屏与导出 | 默认优先使用 **Windows Media Foundation**，**FFmpeg** 用于可选录屏引擎、WebP 动图导出和部分转码。 |

## Code signing policy

Free code signing provided by [SignPath.io](https://signpath.io/), certificate by [SignPath Foundation](https://signpath.org/).

- **代码签名与构建来源**：yuSnip 公开正式版通过 GitHub Actions（GitHub 官方托管运行器）从本公开仓库自动构建并提交签名，不接受未公开源码的本地构建包签名。
- **团队角色（Roles）**：
  - **Author / Reviewer / Approver**：仓库维护者（北京林或西 / `@linhuoxi`）。所有正式发布均须经维护者复核提交并在 SignPath 平台批准后签发。
- **macOS 分支签名**：`macos` 分支发布的 macOS 安装包由 macOS 版维护者 [@Darcy-C](https://github.com/Darcy-C) 使用其 Apple Developer ID 签名并完成 Apple 公证。
- **隐私声明（Privacy Policy）**：yuSnip 为本地优先的桌面截图、OCR 与录屏工具，默认不收集或上传任何遥测数据与截图内容；仅在用户主动触发在线翻译、自定义 AI 模型、云同步、按需下载运行组件或检查更新时发起对应网络请求。

## 开源许可

yuSnip 由北京林或西维护。自有源码采用 MIT 许可，可使用、修改、分发和商用，分发时须保留版权与许可声明。第三方库、模型和组件各自遵循其许可。 [MIT 许可证](../LICENSE) · [第三方许可](../src/ScreenCaptureTool/Assets/ThirdParty/)

## 支持 yuSnip

如果 yuSnip 已经成了你日常截图、标注或提取文字的顺手工具，欢迎请我喝杯咖啡。你的赞赏支持我继续打磨界面和交互、修复问题。yuSnip 免费使用，赞赏随心。

**微信赞赏** · 用微信「扫一扫」识别下方赞赏码。点击图片可查看原图。

<a href="../src/ScreenCaptureTool/Assets/WeChatAppreciation.jpg"><img src="../src/ScreenCaptureTool/Assets/WeChatAppreciation.jpg" alt="yuSnip 作者的微信赞赏码" width="220"></a>
