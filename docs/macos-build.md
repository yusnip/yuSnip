# macOS 构建说明

## 环境
- macOS 14+（ScreenCaptureKit），Apple Silicon（arm64）
- Xcode Command Line Tools（`clang`）
- .NET 10 SDK（`src/global.json`；脚本会优先使用 `~/.dotnet/dotnet`）
- `libgdiplus`（`brew install mono-libgdiplus`；`tools/build-macos.sh` 检测到缺失会自动安装并复制进 `.app`）

## 构建
```bash
./tools/build-macos.sh            # Debug
./tools/build-macos.sh --release  # Release
```
产物：`dist/macos/yuSnip.app`。首次运行需授予「屏幕录制」权限；全局热键（CGEventTap）还需要「辅助功能」权限（首次运行可勾选提示）。

## 当前实现
- **真实 Windows 应用源码复用**：`ScreenCaptureTool.Mac` 直接编译 `src/ScreenCaptureTool` 的完整 Axaml/业务代码（`App`、`CaptureWindow`、`SettingsWindow`、`StickerWindow`、工具栏、标注层、历史/日志等）以及 `LongScroll` 源码；不是独立重写的简化界面。
- **原生桥** `src/native/macos/YuSnipMac.m`：ScreenCaptureKit 按 Retina 物理像素采集（points × backingScaleFactor）、NSPasteboard PNG/文本/HTML、CGEventTap 全局热键、原生 NSStatusItem（Windows 风格自绘托盘菜单带图标/快捷键/阴影）、窗口层级/几何与安全区（刘海）内边距。
- **平台层** `ScreenCaptureTool.Platform.Mac`：完整 Win32 P/Invoke 兼容壳（窗口、剪贴板、输入、光标按物理像素换算）、`MonitorHelper` / `DpiHelper` / `WindowHelper` / `Win32Clipboard` 的 macOS 实现。
- **核心层** `ScreenCaptureTool.Core.Mac`：复用 Core 跨平台源码；`System.Drawing.Common 6.0.0` + `System.Drawing.EnableUnixSupport` + `libgdiplus` 让原有 GDI+ 位图/文字/合成代码直接运行；OpenCV 使用 macOS arm64 运行时包，ONNX Runtime 自带 osx-arm64 二进制。
- **高分屏与坐标**：截屏按 backing pixels 采集（如 1728×1117 点屏 → 3456×2234 像素），窗口坐标/位置在 `MacAware` 中统一做物理像素 ↔ 逻辑点换算；截图、贴图、设置窗口位置与选区工具栏居中/刘海避让均按此坐标处理。
- **字体**：UI 字体回退 `Microsoft YaHei UI, PingFang SC`，macOS 上中英文统一用 PingFang SC，修复中英文基线错位。

## 已知限制 / 未完成
- 管理员模式（Windows UAC 提权）不适用，设置页隐藏；开机自启已通过用户级 LaunchAgent 实现；应用内更新暂未适配 macOS（入口、自动检查与后台更新循环均已禁用）；Developer ID 签名、Apple 公证、staple 与 `.aar` 打包已完成（`tools/sign-notarize-macos.sh`）。
