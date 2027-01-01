<img src="../assets/yusnip-logo.png" alt="yuSnip logo" width="72" height="72">

# yuSnip

**Take a screenshot, draw a circle, write a line. Leave your ideas on the image.**

[简体中文](README.md) · **English**

yuSnip is a free, open-source screenshot, pinning and screen recording tool for Windows and macOS, built from a designer's perspective. It is for people who use screenshots to write tutorials, document bugs or keep a design reference in view. After selecting an area, you can annotate it, extract its text, record it or pin the result for further work. Developers can build the application from source or integrate capture, OCR and pinning into their own workflows.

[Download yuSnip](https://github.com/yusnip/yuSnip/releases/latest) · [Official website](https://yusnip.top/) · **[User guide (Chinese)](USER_GUIDE.md)** · [Changelog](../更新记录.txt) · [Build from source](#build-from-source) · [Report an issue](https://github.com/yusnip/yuSnip/issues)

Supports Windows 10 version 2004 (build 19041) or later and Windows 11 on x64.
Supports macOS 11 or later.

Download the matching release from GitHub Releases:

### Windows users

Download the installer `yuSnip-<version>-Setup.exe` or portable package `yuSnip-<version>-Portable.zip` (both include the lightweight native launcher `yuSnip.exe`).

### macOS users

macOS builds are currently published as Pre-releases and do not appear on the “latest” release page. Open [GitHub Releases](https://github.com/yusnip/yuSnip/releases), then find the entry with “macOS 版” in the release list on the left side of the page (for example `yuSnip v1.7.8（macOS 版）`, tag `v1.7.8-macos`) to download the matching `.aar` archive.

Download the latest `.aar` archive (Apple Archive: smaller than zip and opens directly with a double-click in Finder). Choose `yuSnip-<version>-macos-arm64.aar` for Apple Silicon and `yuSnip-<version>-macos-x64.aar` for Intel.

After extracting `yuSnip.app` with a Finder double-click, **do not open it yet**. Grant permissions first, because yuSnip needs a restart for them to take effect. Open System Settings → Privacy & Security, enable the permissions below (names may vary by macOS version), then drag `yuSnip.app` into each list:

1. Screen Recording / Screen & System Audio Recording (required for screenshots and related core features)
2. Accessibility / Input Monitoring / System & App Protection (required for global shortcuts and related triggers)

  👉 In newer macOS 27 releases, Apple renamed this to “System & App Protection”. Click +, click “Override System Protection” at the lower left, then click “Allow” on each item in the dialog and click “Allow System & App Protection Override” at the lower left. (Each item seems to require its own click on “Allow”; yuSnip may not use every listed permission.)

## About the macOS branch

The features and UI are built from the Windows branch, and versions are kept in sync with Windows. The macOS branch pulls the latest changes from the main branch as appropriate and migrates them case by case (for example, a fix for a Windows-only bug does not need to be migrated). As a result, macOS release version numbers may skip; simply download the latest available version.

macOS 11 and later are supported. System audio capture uses ScreenCaptureKit's audio capture API and requires macOS 13.0 or later; on macOS 12 and earlier yuSnip falls back to screen/microphone recording and shows a notice.

## Interface and interaction

### Capture interface

The magnifier follows the cursor as you frame the image. Once you select an area, its size, corners, border and shadow controls stay by the selection. Annotation tools sit along its lower edge, close to the image you are working on.

<details>
<summary>Show the capture demo (GIF, about 22 MB)</summary>

![yuSnip capture demo showing the magnifier, area selection and annotation toolbar](../assets/showcase/capture-interface.gif)

</details>

### Settings interface

The overview and toolbar editor share the same navigation, search and muted violet palette. Select either image to see it at full size.

| Overview | Toolbars and styles |
| --- | --- |
| [![yuSnip settings overview with weather, usage trends and component status](../assets/showcase/settings-overview.png)](../assets/showcase/settings-overview.png) | [![yuSnip toolbar editor with a layout preview, groups and available tools](../assets/showcase/settings-toolbar.png)](../assets/showcase/settings-toolbar.png) |
| Usage trends and component status are visible as soon as you open settings. | The preview, groups and available tools each have a place, so you can see the current layout as you rearrange it. |

[Settings reference](USER_GUIDE.md#sec-13)

## Quick start

On Windows, download and run `yuSnip.exe`, then look for yuSnip in the system tray at the lower right. Right-click the tray icon for capture, history and settings. On macOS, double-click `yuSnip.app` and find the yuSnip icon in the menu bar at the upper right: left-click starts a capture directly, while right-click or Control-click opens the menu. First try capturing a reference image, adding an arrow, then choosing Copy or Pin.

| Action | Windows default shortcut | macOS default shortcut |
| --- | --- | --- |
| Start an area capture | `Ctrl+Alt+A` | `⌃⌘A` |
| Pin an image or text from the clipboard | `F3` | `F3` |
| Capture and recognize text | `Ctrl+Alt+O` | `⌃⌘O` |
| Translate a captured area and pin the result | `Ctrl+Alt+F` | `⌘⌥F` |
| Show or hide all pins | `Shift+F3` | `Shift+F3` |
| Start / finish recording | `F9` | `F9` |

Change bindings under Settings → Shortcuts and Actions (「快捷键与动作」). On Windows you can also bind capture to `PrtSc` on its own; on macOS you can rebind another key in Settings. The first time you use OCR, background removal, local translation, inpainting or some recording features, Windows users can install optional components under Settings → Runtime Components (「依赖运行」) or select an existing FFmpeg folder. macOS also supports in-app FFmpeg downloads and selecting a local FFmpeg folder (Windows-only capabilities such as local offline translation are hidden on macOS). On macOS, enable Settings → General → Launch at Login (「开机启动」) to start yuSnip in the background after login through a user LaunchAgent without a terminal window; in-app updates are not yet available on macOS—download new versions from GitHub Releases. [Quick-start guide](USER_GUIDE.md#sec-01) · [Troubleshooting](USER_GUIDE.md#sec-15)

## What you can do with yuSnip

### Finish your annotations before sending a screenshot

Snap to a window or an interface element such as a button, or outline an irregular shape with the pen. The magnifier and one-pixel keyboard adjustments help with thin edges, and you can restore a previous selection when capturing the same area again.

Add arrows and step numbers for a walkthrough, highlight details with the Highlighter (chisel/rectangle/circle tips and OCR smart text snapping) or a spotlight, and obscure sensitive areas with mosaic/blur (including freehand brush) or the LaMa-powered Erase mode. Capture also supports multi-QR-code scanning (`Shift+Q`) and toggling mouse cursor inclusion (`` ` ``). Existing annotations can be selected, moved and undone. Copy, save or pin the finished result. [Capture](USER_GUIDE.md#sec-02) · [Annotation](USER_GUIDE.md#sec-03)

### Capture a long page or a wide table from the middle

Capture tall web pages vertically or wide spreadsheets and timelines horizontally. Scroll manually or automatically and watch the stitched preview grow. If you start in the middle, you can extend both ends or trim away what you captured in excess. yuSnip tries to keep one copy of repeated fixed areas such as headers or sidebars. Copy, save or pin the finished image. [Scrolling capture](USER_GUIDE.md#sec-09)

### Keep a reference on screen and continue working with it

Pin screenshots, clipboard content and images from history above other windows. Lower a pin's opacity and enable click-through (Windows default `Ctrl+P`, macOS default `⌘P`) to compare a design while interacting with the window beneath it. Select a pin and press `Space` to annotate it later (the same on both platforms). Several images can share one canvas (Windows default `Ctrl+X`, macOS default `⌘X`) while remaining independently movable and scalable. Open pins can be restored after a normal restart. [Pins and the multi-image canvas](USER_GUIDE.md#sec-05)

### Copy words directly from an image or edit a full page of text

Hold `Alt` (on macOS, `Option` / `⌥`) and drag across the words you need on a pinned image, or right-click Translate to toggle the pin in-place between original and translated images. For a full page, the OCR window uses a consistent side-by-side layout, adds low-contrast Enhanced Recognition, and lets you reorder lines, fix mistakes and export the result. OCR, background removal and LaMa inpainting run locally after their components are installed. [OCR](USER_GUIDE.md#sec-06) · [Background removal](USER_GUIDE.md#sec-matting)

### Record the steps that trigger a problem

Record just the area you need to demonstrate. Pause and resume a take, show clicks and keystrokes, or annotate while recording. System and microphone audio can be controlled independently (system audio capture on macOS requires 13.0 or later), and MP4 can keep separate tracks for editing. Preview the recording, then export MP4 or GIF. [Recording and export](USER_GUIDE.md#sec-record)

### Give a repeated workflow its own shortcut

Arrange the toolbars for capture, pinning, scrolling capture and recording. Custom actions can add a wait step before capture, turn off the border for an individual screenshot, or pick a dedicated translation engine (plus a built-in silent selection translation preset). With capture history enabled, customize collection scope, storage limits and folder, then search by time or recognized text. Silent background auto-updates are available on Windows; in-app updates are not yet available on macOS. Per-module model idle unload policies (including Resident) are also configurable.

Translation includes Microsoft Translation out of the box, optional local offline packs (Mozilla Bergamot Lite / Hunyuan Hy-MT3 Pro), AI model translation, and Baidu / Youdao APIs. Image translation defaults to local composition with progressive replacement (cloud APIs remain optional for Baidu/Youdao). The redesigned translation workbench keeps a consistent side-by-side layout with Edit / Translation / Compare views, in-window engine comparison, and remembered view mode and window size; the mini popup can also be set to Disabled to open the full workbench directly. Translation, AI and cloud sync send relevant content to the service you configure when used. [Shortcuts and actions](USER_GUIDE.md#sec-11) · [Capture history](USER_GUIDE.md#sec-10) · [Translation](USER_GUIDE.md#sec-07)

## Build from source

yuSnip uses the .NET 10 SDK and Avalonia.

### Windows build

Download or clone this repository, install the .NET 10 SDK on Windows x64 and run the public build script from the repository root. [build.ps1](../build.ps1) · [SDK version](../src/global.json)

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

The development build goes to `dist/debug/`. Start `yuSnip.exe` from that folder with its dependency files alongside it. For NativeAOT, install the Desktop development with C++ workload and the Windows SDK using Visual Studio or Build Tools, then append `-NativeAot` to the command. The output goes to `dist/win-x64/`.

### macOS build

Requires macOS 11 or later, Xcode Command Line Tools, the .NET SDK, and Homebrew `mono-libgdiplus` (`brew install mono-libgdiplus`; building the x64 package also requires an x86_64 `mono-libgdiplus`). From the repository root run:

```bash
./tools/build-macos.sh --release
open dist/macos/arm64/yuSnip.app   # Apple Silicon
open dist/macos/x64/yuSnip.app     # Intel
```

The output consists of two separate standard `.app` bundles: `dist/macos/arm64/yuSnip.app` and `dist/macos/x64/yuSnip.app`. To sign with Developer ID, notarize with Apple, staple the ticket and create `.aar` release archives, run `./tools/build-macos.sh --release --notarize` or `./tools/sign-notarize-macos.sh` on its own. The release archives are written to `dist/macos/yuSnip-<version>-macos-arm64.aar` and `dist/macos/yuSnip-<version>-macos-x64.aar`. See [macOS platform support](macos-port.md) for details.

### Source layout

| Project | Where to start |
| --- | --- |
| [ScreenCaptureTool](../src/ScreenCaptureTool/) | Desktop application, windows and interactions |
| [ScreenCaptureTool.Core](../src/ScreenCaptureTool.Core/) | Capture processing, OCR, background removal, recording and core features |
| [ScreenCaptureTool.LongScroll](../src/ScreenCaptureTool.LongScroll/) | Scrolling capture, stitching and preview |
| [ScreenCaptureTool.Platform](../src/ScreenCaptureTool.Platform/) | Windows APIs and platform interop |
| [ScreenCaptureTool.Ocr](../src/ScreenCaptureTool.Ocr/) | Optional Windows OCR verification project |
| [ScreenCaptureTool.Mac](../src/ScreenCaptureTool.Mac/) | macOS application entry point, menu bar tray and platform adaptation |
| [ScreenCaptureTool.Core.Mac](../src/ScreenCaptureTool.Core.Mac/) | macOS recording, capture and core compatibility implementation |
| [ScreenCaptureTool.Platform.Mac](../src/ScreenCaptureTool.Platform.Mac/) | macOS native API wrappers and platform compatibility layer |
| [YuSnipMac.m](../src/native/macos/YuSnipMac.m) | AppKit / ScreenCaptureKit native bridge |

Open [ScreenCaptureTool.sln](../src/ScreenCaptureTool.sln) to browse the solution; for macOS build scripts and notes see [macos-port.md](macos-port.md).

### Call yuSnip from a script

The command line can trigger a configured action. This example starts the action named 「区域截图」 (Area Capture). Use the exact name in your action list, or copy the command from the action editor. [Scripting and automation](USER_GUIDE.md#sec-12)

Windows:

```powershell
.\yuSnip.exe -a "区域截图"
```

macOS (if the app is already running, the action is forwarded to the running instance over inter-process communication; if not, the action launches the app and runs the action):

```bash
/Applications/yuSnip.app/Contents/MacOS/yuSnip -a "区域截图"
```

## Feedback and contributions

Bug reports, feature requests and pull requests are welcome. Redact private information before sharing screenshots or logs. [Open an issue](https://github.com/yusnip/yuSnip/issues/new/choose) · [Contributing](CONTRIBUTING.md) · [Private security reporting](SECURITY.md)

[Usage statistics and privacy (Chinese)](USER_GUIDE.md#sec-13-h6)

### Contributors

Thanks to everyone who has contributed code and ideas to yuSnip:

<a href="https://github.com/yusnip/yuSnip/graphs/contributors">
  <img src="https://contrib.rocks/image?repo=yusnip/yuSnip" alt="yuSnip contributors" />
</a>

## Technology stack and acknowledgments

| Feature | Main components |
| --- | --- |
| Desktop UI | **.NET 10, Avalonia UI, and SkiaSharp** provide the runtime, UI framework, and graphics rendering. |
| Offline OCR | **ONNX Runtime** runs **PaddleOCR PP-OCRv6 small** text detection and recognition models locally. |
| Background removal | **U²-NetP** segments general subjects, and **MODNet** handles portrait matting. |
| Inpainting & Erase | **LaMa** powers local image-translation background repair and the mosaic Erase mode (downloaded on demand). |
| Offline translation | **Mozilla Bergamot** (Lite pack, ZH↔EN) and **Hunyuan Hy-MT3** (Pro pack, 102 languages), downloaded on demand. |
| Scrolling capture | **OpenCV / OpenCvSharp** match scrolling frames and stitch them together. |
| Screen recording and export | On Windows, **Windows Media Foundation** is the default recording backend, with **FFmpeg** powering an optional recording backend, animated WebP export, and some transcoding; on macOS, **FFmpeg** works with **ScreenCaptureKit** (system audio capture requires macOS 13+). |

## Code signing policy

Free code signing provided by [SignPath.io](https://signpath.io/), certificate by [SignPath Foundation](https://signpath.org/).

- **Signing and build provenance**: Public Windows releases of yuSnip are built from this public GitHub repository on GitHub-hosted Actions runners and submitted to SignPath for signing; local builds from unpublished source are not signed. Public macOS releases are signed with Developer ID, notarized by Apple and stapled before distribution (see `tools/sign-notarize-macos.sh`).
- **Team roles**:
  - **Author / Reviewer / Approver**: Repository maintainer (北京林或西 / `@linhuoxi`). All public releases require explicit maintainer review and approval before signing.
- **Privacy policy**: yuSnip is a local-first desktop screenshot, OCR, and screen recording application. It does not collect telemetry or upload screenshots by default; network requests occur only when the user explicitly invokes online translation, configured AI models, cloud sync, on-demand runtime component downloads, or update checks.

## License

yuSnip is maintained by 北京林或西. Its own source code is available under the MIT License, which allows use, modification and redistribution, including commercial use, with the copyright and license notices retained. Third-party libraries, models and components keep their own licenses. [MIT License](../LICENSE) · [Third-party licenses](../src/ScreenCaptureTool/Assets/ThirdParty/)

## Support yuSnip

If yuSnip has become part of your daily routine for capturing, marking up or extracting text from screenshots, you're welcome to buy me a coffee. Your support helps me refine the interface and fix bugs. yuSnip is free to use, and donations are optional.

**Support via WeChat** · Scan the code below in WeChat. Click the image to view it at full size.

<a href="../src/ScreenCaptureTool/Assets/WeChatAppreciation.jpg"><img src="../src/ScreenCaptureTool/Assets/WeChatAppreciation.jpg" alt="WeChat appreciation code for the creator of yuSnip" width="220"></a>
