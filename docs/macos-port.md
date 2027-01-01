# macOS 平台支持

目标：在保留 Windows 现有实现的前提下，让 yuSnip 在 macOS 上构建并运行（macOS 11+，.NET 8）。

## 运行与打包（macOS）
- 开发直接运行（不生成 `.app`）：
  ```fish
  cd src/ScreenCaptureTool.Mac
  dotnet run
  ```
  程序以托盘方式运行（无 Dock 图标）。本机 .NET SDK 在 `~/.dotnet`，已通过 `fish_add_path "$HOME/.dotnet"` 加入 fish PATH；如果当前终端仍提示 `No .NET SDKs were found`，执行一次 `source ~/.config/fish/config.fish`。
  需要本机已安装 Homebrew `libgdiplus`（`brew install mono-libgdiplus`）；如果修改了 `src/native/macos/YuSnipMac.m`，先执行一次下面的 `.app` 打包命令（或手动 clang 重编 `libYuSnipMac.dylib`）再 `dotnet run`。
- 生成两个独立的 `.app`（不要 universal，ARM 与 Intel 分别一份，自包含 .NET 8，包含原生桥与 libgdiplus）：
  ```bash
  ./tools/build-macos.sh --release
  open dist/macos/arm64/yuSnip.app    # Apple Silicon
  open dist/macos/x64/yuSnip.app      # Intel
  ```
  两个包的应用名统一为 `yuSnip.app`，分别放在 `dist/macos/arm64/`（arm64）与 `dist/macos/x64/`（x86_64）目录下；两者都是标准 `.app` 布局（可执行文件在 `Contents/MacOS/yuSnip`，图标在 `Contents/Resources`，单文件发布，`Contents/MacOS` 只含已签名 Mach-O）。`--release` 可省略，省略时为 Debug 配置。
- 签名 / 公证 / 装订（Developer ID Application + `notaryprofile`）：
  ```bash
  ./tools/sign-notarize-macos.sh
  # 或构建后一步完成：
  ./tools/build-macos.sh --release --notarize
  ```
  脚本会分别对两个 `.app` 内所有 Mach-O 做 hardened runtime 签名、校验签名、提交 Apple 公证、staple 并 `spctl` 验证，最后生成按版本与架构区分的发布压缩包：`dist/macos/yuSnip-<version>-macos-arm64.aar`、`dist/macos/yuSnip-<version>-macos-x64.aar`（Apple Archive，`aa archive -D -a lzma -b 8m`，与 Quicker CE 同一压缩方式，体积比 zip 更小且系统双击即可解压；需要 zip 时用 `ARCHIVE_EXT=zip` 覆盖）。也可用 `APP_PATH=... ./tools/sign-notarize-macos.sh` 只处理指定包。

### 系统权限（屏幕录制 / 辅助功能）说明
- macOS TCC 用**代码签名要求**识别应用。此前未正式签名的构建（ad-hoc，权限记录为 cdhash）每次重新编译都会改变签名，系统就会把它当成新应用重新询问权限。
- 现在两个包都以 Developer ID 稳定签名（`identifier "top.yusnip.yuSnip"` + Team `GM63B4YUA7`，标准 `.app` 主可执行文件直接进入 `Contents/MacOS/yuSnip`，不再经过 universal launcher / 嵌套切片 exec）。从旧的未签名构建切换过来时，**需要最后一次重新授权**（旧记录绑定旧 cdhash）；之后同证书签名的更新会保留权限。
- 授权后若系统提示"退出并重新打开"，按提示重启一次即可让屏幕录制权限生效。测试时从终端直接运行二进制会继承终端/宿主进程的 TCC 权限，不能用来判断 `.app` 的权限状态；请用 Finder 双击或 `open dist/macos/arm64/yuSnip.app`（Intel 用 `x64/yuSnip.app`）验证。

## 阶段 0：可行性验证（已完成）
- [x] `.NET 10 SDK` 本机构建；Windows 主工程在 macOS 上使用 `EnableWindowsTargeting=true` 保持 0 错误；Mac 工程已降到 `net8.0`。
- [x] 验证 `System.Drawing.Common 6.0.0` + `EnableUnixSupport=true` + Homebrew `libgdiplus` 可在 macOS 运行原 GDI+ 位图/文字渲染。
- [x] ScreenCaptureKit、NSPasteboard、CGEventTap 热键闭环。

## 阶段 1：真实应用移植与可用性修复（已完成/进行中）
- [x] 编译完整 Windows 应用 UI 源码（`App.axaml`/`CaptureWindow`/`SettingsWindow`/`StickerWindow`/工具栏/标注/历史等）与 `LongScroll`，输出真正的 `yuSnip`。
- [x] 原生 NSStatusItem + 自绘 Windows 风格托盘菜单（图标、快捷键列、圆角、阴影、与 Windows 相同的 16 项）。
- [x] Retina 物理像素采集 + 物理/逻辑坐标换算（`MacAware`），解决截图发虚、只截部分屏幕。
- [x] 截图快路径：`CGDisplayCreateImage` 直接 memcpy 到 GDI 位图，热键→遮罩交互耗时约 60–110ms；ScreenCaptureKit 仅作回退。长截图 macOS 实现（`MacLongScrollOverlay`）已接入。
- [x] 截图/长截图遮罩不抢前台焦点：遮罩窗口设为非激活（`_setPreventsActivation:` / `_setAvoidsActivation:` + `orderFrontRegardless`），键盘事件由事件 tap 转发给遮罩；前台窗口的红绿灯与焦点保持原样，鼠标拖选/Esc/工具快捷键正常。
- [x] 选区拖动跟手：新选区拖动时 `SelectionLayer.Region` 与参考线/放大镜/尺寸浮条在同一鼠标事件内直接更新，不再多等一帧 `RequestAnimationFrame`。
- [x] 设置窗口位置稳定居中；截图选区模式栏水平居中并避让 MacBook 刘海安全区；托盘菜单阴影不再裁切。
- [x] 中英文混排基线对齐修复（`Microsoft YaHei UI, PingFang SC` 字体回退）。
- [x] 标注、保存/另存为、贴图基础流程、截图历史/设置/日志窗口可打开；贴图预览音频使用 AVAudioPlayer shim。
- [x] 全局热键（CGEventTap 可拦截模式，热键不再泄漏给前台应用）、自动检测（CGWindowList + AX）、权限引导、重启与退出崩溃修复；OCR（Paddle/ONNX）验证可用；录屏走 ffmpeg（支持应用内下载 FFmpeg；macOS 13+ 通过 ScreenCaptureKit 录系统内录声音并与麦克风混音/双轨；macOS 12 及以下降级为画面/麦克风）；macOS 隐藏 Windows 专属功能（管理员模式、鼠标动作触发、本地离线翻译、依赖内置下载等）。
- [x] 快捷键平台化：动作热键录制修正 Avalonia Key → Win32 VK 映射与 Esc 取消；内置快捷键默认值、显示文案（⌘/⌥/⇧/⌃）、全局热键注册与冲突检测按平台转换（Windows 保持 Ctrl）。
  - macOS 默认：撤回 ⌘Z、重做 ⇧⌘Z、保存 ⌘S、另存 ⌘⇧S、复制 ⌘C、锁定 ⌘L、穿透 ⌘P/画布 ⌘X、翻译 ⌘T（避开系统 ⌘Q），动作全局热键为 ⌃⌘A / ⌃⌘O / ⌘⌥F 与 F3/F9/Shift+F3。
  - 固定手势同步改为 Command：⌘+点击/拖拽（替代 Ctrl+点击，避免 macOS 右键语义）、⌘+滚轮调透明度/序号/笔宽、设置与历史搜索 ⌘K/⌘F、翻译/OCR/贴图窗口复制与提交等；翻译窗口交换语言保留 Ctrl+S（避开 ⌘S=保存语义）。

## 已知限制
- 系统音频内录依赖 macOS 13.0 起才提供的 ScreenCaptureKit 音频采集 API（`SCStreamConfiguration.capturesAudio`、`SCStreamOutputTypeAudio` 等，SDK 标注 `API_AVAILABLE(macos(13.0))`）；macOS 12 只能录屏幕/麦克风，应用会明确提示该路降级。
- 本地离线翻译（Bergamot/llama）与 Windows 专属触发器在 macOS 隐藏；长截图/OCR 等模型资源不内嵌，按需配置/下载。
- 构建 x64 包时本机需有 x86_64 的 `mono-libgdiplus`（Intel Homebrew `/usr/local` 下的 `mono-libgdiplus` 与 `libexif`）；arm64 包使用 `/opt/homebrew/lib/libgdiplus.dylib`。

## 阶段 2/3：发布
- [x] 依赖打包：arm64 / x64 libgdiplus 及其 dylibs 重写为 `@loader_path` 可重定位；FFmpeg 可应用内下载（SHA-256 校验）或使用系统/自定义路径。
- [x] 双架构自包含 `.app`（arm64 / x64，macOS 11+，net8.0）。
- [x] Developer ID 签名 + Apple 公证 + staple + spctl 脚本（`tools/sign-notarize-macos.sh`）。
- [x] LaunchAgent 开机启动：设置页「开机启动」写入 `~/Library/LaunchAgents/top.yusnip.yuSnip.plist`（`RunAtLoad` + `/usr/bin/open -g` 后台拉起当前 `.app`），关闭时删除该文件。
- [ ] 应用内自动更新策略按 macOS 适配（暂不做：macOS 版已禁用应用内更新入口、自动检查与后台更新循环，仅保留手动下载 Releases）。
