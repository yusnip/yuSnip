#nullable disable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ScreenCaptureTool.Core.Capture;
using ScreenCaptureTool.Platform;
using SkiaSharp;

namespace ScreenCaptureTool.Core.Capture
{
    /// <summary>macOS stub: Windows DXGI Desktop Duplication HDR capture is unavailable.</summary>
    public sealed class HdrScreenCapture : IDisposable
    {
        public static HdrScreenCapture? TryCreate(Rectangle bounds) => null;
        public bool TryCopyTo(nint destination, int stride) => false;
        public void Dispose() { }
    }

    /// <summary>macOS screen capturer using the native bridge (CGDisplayCreateImage fast path,
    /// ScreenCaptureKit fallback). Produces the same real CapturedFrame (GDI+ Bitmap backed by
    /// libgdiplus) as Windows. Writes pixels directly into the locked Bitmap (no managed copy).</summary>
    public sealed class ScreenCapturer : IScreenCapturer
    {
        public CapturedFrame CaptureVirtualScreen()
        {
            var rect = MacNative.GetVirtualScreenPixels();
            double scale = MacNative.GetPrimaryScale();
            int w = Math.Max(1, rect.Width);
            int h = Math.Max(1, rect.Height);
            var bmp = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            var data = bmp.LockBits(new System.Drawing.Rectangle(0, 0, w, h),
                System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                var err = new byte[256];
                int ok = MacNative.ysm_capture_screen_into(data.Scan0, data.Stride, out int cw, out int ch, err, err.Length);
                if (ok == 0)
                {
                    string msg = System.Text.Encoding.UTF8.GetString(err).TrimEnd('\0');
                    throw new InvalidOperationException("macOS screen capture failed: " + msg);
                }
            }
            finally { bmp.UnlockBits(data); }
            return new CapturedFrame(bmp, rect, scale);
        }

        public CapturedFrame CaptureVirtualScreen(bool includeCursor) => CaptureVirtualScreen();
    }
}

namespace ScreenCaptureTool.Core
{
    /// <summary>macOS clipboard service backed by NSPasteboard and SkiaSharp/GDI+ bitmaps.</summary>
    public static class ClipboardService
    {
        public static bool LastWritePreservedAlpha { get; private set; }
        private static readonly object Gate = new();

        public static Task<bool> SetImageAsync(Bitmap bitmap, bool preserveAlpha = false)
            => Task.Run(() => { SetImage(bitmap, preserveAlpha); return true; });
        public static Task<bool> SetImageAutoAlphaAsync(Bitmap bitmap)
            => Task.Run(() => { SetImageAutoAlpha(bitmap); return true; });
        public static void SetImage(Bitmap bitmap) => SetImage(bitmap, false);
        public static void SetImageAutoAlpha(Bitmap bitmap) => SetImage(bitmap, true);

        public static void SetImage(Bitmap bitmap, bool preserveAlpha)
        {
            if (bitmap == null) throw new ArgumentNullException(nameof(bitmap));
            byte[] png = EncodeBitmapToPng(bitmap);
            lock (Gate)
            {
                if (MacNative.ysm_clipboard_set_png(png, png.Length) == 0)
                    throw new InvalidOperationException("NSPasteboard PNG write failed");
                LastWritePreservedAlpha = preserveAlpha;
            }
        }

        public static void SetText(string text)
        {
            if (text == null) throw new ArgumentNullException(nameof(text));
            lock (Gate) { MacNative.ysm_clipboard_set_text(text); }
        }

        public static bool HasImageContent() => MacNative.ysm_clipboard_has_image() != 0;

        public static bool TryReadPinContent(out Bitmap image, out string text, out string formatsSummary)
        {
            image = TryGetImage();
            text = null;
            formatsSummary = "NSPasteboard";
            if (image != null) return true;
            text = TryGetText();
            if (!string.IsNullOrEmpty(text)) return true;
            return false;
        }

        public static Bitmap? TryGetImage()
        {
            byte[]? png = MacNative.GetClipboardPng();
            if (png == null || png.Length == 0) return null;
            return TryDecodeWithSkia(png) ?? TryDecodeEncodedImage(png);
        }

        public static unsafe Bitmap? TryDecodeWithSkia(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 4) return null;
            try
            {
                using var data = SKData.CreateCopy(bytes);
                using var codec = SKCodec.Create(data);
                if (codec == null) return null;
                var info = codec.Info;
                if (info.Width <= 0 || info.Height <= 0 || (long)info.Width * info.Height > 100_000_000L) return null;
                var decodeInfo = new SKImageInfo(info.Width, info.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                using var skBmp = new SKBitmap(decodeInfo);
                var result = codec.GetPixels(decodeInfo, skBmp.GetPixels());
                if (result != SKCodecResult.Success && result != SKCodecResult.IncompleteInput) return null;
                var owned = new Bitmap(info.Width, info.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                var dst = owned.LockBits(new System.Drawing.Rectangle(0, 0, info.Width, info.Height),
                    System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                try
                {
                    byte* srcBase = (byte*)skBmp.GetPixels();
                    byte* dstBase = (byte*)dst.Scan0;
                    int rowBytes = Math.Min(skBmp.RowBytes, dst.Stride);
                    for (int y = 0; y < info.Height; y++)
                        Buffer.MemoryCopy(srcBase + (long)y * skBmp.RowBytes, dstBase + (long)y * dst.Stride, dst.Stride, rowBytes);
                }
                finally { owned.UnlockBits(dst); }
                return owned;
            }
            catch (Exception ex) { AppLogger.Warn("ClipboardService.TryDecodeWithSkia 失败：" + ex.Message); return null; }
        }

        public static Bitmap? TryDecodeEncodedImage(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 4) return null;
            try
            {
                using var ms = new MemoryStream(bytes);
                using var decoded = new Bitmap(ms);
                return DetachPixels(decoded);
            }
            catch { return TryDecodeWithSkia(bytes); }
        }

        public static Bitmap? TryDecodeDib(byte[] dib)
        {
            if (dib == null || dib.Length < 40) return null;
            try
            {
                using var ms = new MemoryStream();
                using (var bw = new BinaryWriter(ms, System.Text.Encoding.ASCII, leaveOpen: true))
                {
                    int headerSize = BitConverter.ToInt32(dib, 0);
                    int bpp = BitConverter.ToUInt16(dib, 14);
                    int compression = BitConverter.ToInt32(dib, 16);
                    int colors = BitConverter.ToInt32(dib, 32);
                    int palette = colors == 0 && bpp <= 8 ? (1 << bpp) * 4 : Math.Max(0, colors * 4);
                    int offset = 14 + headerSize + palette;
                    if (compression == 3 && headerSize == 40) offset += 12;
                    bw.Write((byte)'B'); bw.Write((byte)'M');
                    bw.Write(14 + dib.Length);
                    bw.Write(0);
                    bw.Write(offset);
                }
                ms.Write(dib, 0, dib.Length);
                ms.Position = 0;
                using var bmp = new Bitmap(ms);
                return DetachPixels(bmp);
            }
            catch (Exception ex) { AppLogger.Warn("ClipboardService.TryDecodeDib 失败：" + ex.Message); return null; }
        }

        public static Bitmap? TryDecodeDibV5(byte[] dibV5) => TryDecodeDib(dibV5);

        public static Bitmap? TryExtractImageFromHtml(string html) => null;

        public static Bitmap? TryLoadImageFile(string file)
        {
            try { return File.Exists(file) ? new Bitmap(file) : null; }
            catch { return null; }
        }

        public static Bitmap? TryGetImageFromClipboardFile() => null;

        public static Bitmap? DetachPixels(Bitmap source)
        {
            if (source == null) return null;
            return new Bitmap(source);
        }

        public static string? TryGetText() => MacNative.GetClipboardText();
        public static string? TryGetHtml() => MacNative.GetClipboardHtml();

        private static unsafe byte[] EncodeBitmapToPng(Bitmap bitmap)
        {
            int w = bitmap.Width, h = bitmap.Height;
            var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            using var sk = new SKBitmap(info);
            var data = bitmap.LockBits(new System.Drawing.Rectangle(0, 0, w, h),
                System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                byte* dstBase = (byte*)sk.GetPixels();
                byte* srcBase = (byte*)data.Scan0;
                int rowBytes = Math.Min(data.Stride, sk.RowBytes);
                for (int y = 0; y < h; y++)
                    Buffer.MemoryCopy(srcBase + (long)y * data.Stride, dstBase + (long)y * sk.RowBytes, sk.RowBytes, rowBytes);
            }
            finally { bitmap.UnlockBits(data); }
            using var image = SKImage.FromBitmap(sk);
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
            return encoded.ToArray();
        }
    }

    /// <summary>macOS global hotkey manager backed by CGEventTap (see YuSnipMac.m).</summary>
    public sealed class HotKeyManager : IDisposable
    {
        private const uint MOD_ALT = 0x0001, MOD_CONTROL = 0x0002, MOD_SHIFT = 0x0004, MOD_WIN = 0x0008;
        private const uint CarbonCmd = 256, CarbonShift = 512, CarbonOption = 2048, CarbonControl = 4096;

        private readonly Action _callback;
        private readonly int _hotKeyId;
        private uint _ref;
        private bool _disposed;
        private static bool _initialized;
        private static readonly Dictionary<int, HotKeyManager> Active = new();
        public int LastRegisterError { get; private set; }

        public HotKeyManager(Action callback, int hotKeyId = 0x5343, object? sharedWindow = null)
        {
            _callback = callback;
            _hotKeyId = hotKeyId;
            if (!_initialized)
            {
                _initialized = MacNative.InitHotKeys(id =>
                {
                    HotKeyManager? mgr;
                    lock (Active) Active.TryGetValue((int)id, out mgr);
                    AppLogger.Info("HotKeyManager macOS event tap fired id=" + id + " active=" + (mgr != null));
                    mgr?._callback?.Invoke();
                }) != 0;
                AppLogger.Info("HotKeyManager macOS event tap init=" + _initialized);
            }
        }

        public bool Register(uint modifiers, uint virtualKey)
        {
            if (_disposed) return false;
            if (_ref != 0) Unregister();
            if (!Actions.ActionKeyboardBinding.IsValid(modifiers, virtualKey)
                || Actions.ActionKeyboardBinding.IsExtended(modifiers))
            {
                LastRegisterError = 1;
                return false;
            }
            if (!_initialized)
            {
                LastRegisterError = 2;
                return false;
            }
            uint? keyCode = MapVirtualKey(virtualKey);
            if (keyCode == null)
            {
                LastRegisterError = 3;
                return false;
            }
            uint carbonMods = 0;
            if ((modifiers & MOD_CONTROL) != 0) carbonMods |= CarbonCmd;       // Ctrl on Windows maps to Cmd on macOS
            if ((modifiers & MOD_ALT) != 0) carbonMods |= CarbonOption;
            if ((modifiers & MOD_SHIFT) != 0) carbonMods |= CarbonShift;
            if ((modifiers & MOD_WIN) != 0) carbonMods |= CarbonControl;
            lock (Active) Active[_hotKeyId] = this;
            int ok = MacNative.ysm_hotkey_register((uint)_hotKeyId, carbonMods, keyCode.Value, out uint outRef);
            if (ok == 0)
            {
                lock (Active) Active.Remove(_hotKeyId);
                LastRegisterError = 4;
                return false;
            }
            _ref = outRef;
            LastRegisterError = 0;
            AppLogger.Info($"HotKeyManager macOS registered id=0x{_hotKeyId:X} mods={modifiers} vk=0x{virtualKey:X} -> carbonMods={carbonMods} keycode={keyCode.Value}");
            return true;
        }

        public void Unregister()
        {
            if (_ref != 0)
            {
                MacNative.ysm_hotkey_unregister(_ref);
                _ref = 0;
            }
            lock (Active)
            {
                if (Active.TryGetValue(_hotKeyId, out var current) && ReferenceEquals(current, this))
                    Active.Remove(_hotKeyId);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Unregister();
        }

        private static uint? MapVirtualKey(uint vk)
        {
            if (vk >= 0x41 && vk <= 0x5A)
            {
                return vk switch
                {
                    0x41 => 0, 0x53 => 1, 0x44 => 2, 0x46 => 3, 0x48 => 4, 0x47 => 5, 0x5A => 6, 0x58 => 7,
                    0x43 => 8, 0x56 => 9, 0x42 => 11, 0x51 => 12, 0x57 => 13, 0x45 => 14, 0x52 => 15, 0x59 => 16,
                    0x54 => 17, 0x4F => 31, 0x55 => 32, 0x49 => 34, 0x50 => 35, 0x4C => 37, 0x4A => 38, 0x4B => 40,
                    0x4E => 45, 0x4D => 46,
                    _ => null,
                };
            }
            if (vk >= 0x30 && vk <= 0x39)
            {
                return vk switch
                {
                    0x31 => 18, 0x32 => 19, 0x33 => 20, 0x34 => 21, 0x36 => 22, 0x35 => 23, 0x39 => 25, 0x37 => 26,
                    0x38 => 28, 0x30 => 29, _ => null,
                };
            }
            if (vk >= 0x70 && vk <= 0x6F + 0x69)
            {
                return vk switch
                {
                    0x70 => 122, 0x71 => 120, 0x72 => 99, 0x73 => 118, 0x74 => 96, 0x75 => 97, 0x76 => 98, 0x77 => 100,
                    0x78 => 101, 0x79 => 109, 0x7A => 103, 0x7B => 111, 0x7C => 105, 0x7D => 107, 0x7E => 113,
                    _ => null,
                };
            }
            return vk switch
            {
                0x20 => 49, 0x09 => 48, 0x0D => 36, 0x1B => 53, 0x08 => 51, 0x2D => 117, 0x2E => 117, 0x24 => 115, 0x23 => 119,
                0x21 => 116, 0x22 => 121, 0x25 => 123, 0x26 => 126, 0x27 => 124, 0x28 => 125,
                0x6A => 67, 0x6B => 69, 0x6D => 78, 0x6F => 75, 0x6E => 65, 0x2C => 105,
                0xBA => 41, 0xBB => 24, 0xBC => 43, 0xBD => 27, 0xBE => 47, 0xBF => 44, 0xC0 => 50,
                0xDB => 33, 0xDC => 42, 0xDD => 30, 0xDE => 39, 0xE2 => 46,
                _ => null,
            };
        }
    }

    public enum RestartElevatedResult { Started, Declined, Failed }

    /// <summary>
    /// macOS 没有 UAC / 提权档位：管理员模式相关的接口一律"不支持"。保留可用的是
    /// <see cref="TryRestartSelf"/>（托盘「重新启动程序」）与启动标记的识别。
    /// </summary>
    public static class ElevationHelper
    {
        /// <summary>与 Windows 版同名标记：子实例带它进主入口后会等有界时间等本实例释放单实例锁。</summary>
        public const string RestartMarker = "-restart-relay";

        public static bool IsElevated() => false;
        public static bool IsRelayLaunch(string[] args) => false;
        public static bool IsAutostartLaunch(string[] args) => false;
        public static bool IsDeadminRelayLaunch(string[] args) => false;
        public static bool IsRestartRelayLaunch(string[] args) => HasMarker(args, RestartMarker);
        public static string[] StripLaunchMarkers(string[] args) => args;
        public static RestartElevatedResult TryRestartElevated(out string? error) { error = null; return RestartElevatedResult.Declined; }
        public static bool TryRestartDeElevated() => false;

        /// <summary>
        /// 同权限重启：派一个脱离本进程的 sh，等本进程退出（单实例锁释放）后再用 <c>open</c> 重新拉起 .app
        /// （经 LaunchServices 起步，与双击一致；直接跑 Contents/MacOS 里的二进制会绕过 .app 的 Info.plist 与 TCC 路径授权）。
        /// </summary>
        public static bool TryRestartSelf()
        {
            string? target = ResolveAppBundle();
            if (string.IsNullOrEmpty(target))
            {
                AppLogger.Warn("ElevationHelper.TryRestartSelf(macOS): 无法确定当前程序路径");
                return false;
            }
            try
            {
                bool isBundle = target.EndsWith(".app", StringComparison.OrdinalIgnoreCase);
                int pid = Environment.ProcessId;
                // 关键：用 ArgumentList 传参（不要把整段脚本二次拼进 Arguments 字符串——
                // .NET Unix 的参数分词不会像 shell 那样拼接相邻单引号，嵌套 ShellQuote
                // 会把命令拆坏，/bin/sh 静默退出 → 「重新启动程序」毫无反应）。
                // 脚本先等本进程真正退出（单实例锁释放、LaunchServices 不再认为 app 在运行），
                // 再用 open -n 拉起新实例；不再依赖固定 sleep，也不会被旧实例挡住。
                string script = isBundle
                    ? $"while kill -0 {pid} 2>/dev/null; do sleep 0.05; done; /usr/bin/open -n -a {ShellQuote(target)} --args {RestartMarker}"
                    : $"while kill -0 {pid} 2>/dev/null; do sleep 0.05; done; {ShellQuote(target)} {RestartMarker}";
                var psi = new System.Diagnostics.ProcessStartInfo("/bin/sh")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(script);
                using System.Diagnostics.Process? child = System.Diagnostics.Process.Start(psi);
                if (child == null)
                {
                    AppLogger.Warn("ElevationHelper.TryRestartSelf(macOS): 重启助手进程未创建");
                    return false;
                }
                AppLogger.Info("ElevationHelper.TryRestartSelf(macOS): 已安排重启 -> " + target);
                return true;
            }
            catch (Exception ex)
            {
                AppLogger.Error("ElevationHelper.TryRestartSelf(macOS) 失败", ex);
                return false;
            }
        }

        private static bool HasMarker(string[]? args, string marker)
        {
            if (args == null) return false;
            foreach (string arg in args)
                if (string.Equals(arg, marker, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>当前可执行文件所在的 .app 包路径（…/yuSnip.app）；不在包内（开发态直接跑二进制）则返回二进制路径。</summary>
        internal static string? ResolveAppBundle()
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return null;
            // Universal .app 里真实可执行文件在 Contents/MacOS/{arm64,x64}/yuSnip 下，
            // 向上走若干级找到 .app 包（兼容旧版 Contents/MacOS/yuSnip 布局）。
            for (var dir = new DirectoryInfo(Path.GetDirectoryName(exe) ?? ""); dir != null; dir = dir.Parent)
            {
                if (dir.Extension.Equals(".app", StringComparison.OrdinalIgnoreCase) && Directory.Exists(dir.FullName))
                    return dir.FullName;
            }
            return exe;
        }

        private static string ShellQuote(string s) => "'" + s.Replace("'", "'\\''") + "'";
    }

    /// <summary>
    /// macOS 的「开机启动」：在 ~/Library/LaunchAgents 放一个 RunAtLoad 的 Agent，用 <c>open -g</c> 后台拉起 .app。
    /// </summary>
    public static class StartupRegistry
    {
        public const string AgentLabel = "top.yusnip.yuSnip";
        private static readonly object ApplyLock = new();
        private static string AgentDirectory => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents");
        private static string AgentPath => Path.Combine(AgentDirectory, AgentLabel + ".plist");

        public static string AgentFilePath => AgentPath;

        public static bool IsEnabled()
        {
            try { return File.Exists(AgentPath); }
            catch { return false; }
        }

        public static bool Apply(bool enabled)
        {
            lock (ApplyLock)
            {
                try
                {
                    if (!enabled)
                    {
                        if (File.Exists(AgentPath)) File.Delete(AgentPath);
                        return true;
                    }
                    string? target = ElevationHelper.ResolveAppBundle();
                    if (string.IsNullOrEmpty(target) || (!File.Exists(target) && !Directory.Exists(target)))
                    {
                        AppLogger.Warn("StartupRegistry.Apply(macOS): 无法确定当前 yuSnip 应用路径");
                        return false;
                    }
                    target = Path.GetFullPath(target);
                    bool isBundle = target.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
                        && Directory.Exists(target);
                    string arguments = isBundle
                        ? "    <string>/usr/bin/open</string>\n    <string>-g</string>\n    <string>"
                            + SecurityElement.Escape(target) + "</string>\n"
                        : "    <string>" + SecurityElement.Escape(target) + "</string>\n";
                    string plist =
                        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
                        "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n" +
                        "<plist version=\"1.0\">\n<dict>\n" +
                        "  <key>Label</key><string>" + AgentLabel + "</string>\n" +
                        "  <key>ProgramArguments</key>\n  <array>\n" + arguments + "  </array>\n" +
                        "  <key>RunAtLoad</key><true/>\n" +
                        "  <key>KeepAlive</key><false/>\n" +
                        "  <key>LimitLoadToSessionType</key><string>Aqua</string>\n" +
                        "  <key>ProcessType</key><string>Interactive</string>\n" +
                        "</dict>\n</plist>\n";
                    Directory.CreateDirectory(AgentDirectory);
                    string tmp = AgentPath + ".tmp";
                    File.WriteAllText(tmp, plist);
                    try { File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead); } catch { }
                    File.Move(tmp, AgentPath, overwrite: true);
                    AppLogger.Info("StartupRegistry.Apply(macOS): 已写入登录启动 LaunchAgent=" + AgentPath + " target=" + target);
                    return true;
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("StartupRegistry.Apply(macOS) failed: " + ex.Message);
                    return false;
                }
            }
        }
    }

    public static class ScheduledTaskService
    {
        public static bool EnsureRegistered() => false;
        public static bool IsRegistered() => false;
        public static bool Remove() => false;
    }

    public static class AutostartCoordinator
    {
        /// <summary>macOS 没有管理员档位，自启载体只有 LaunchAgent 一种。</summary>
        public static bool Apply(AppSettings settings)
            => settings != null && StartupRegistry.Apply(settings.RunOnStartup);
    }

    public enum AppEdition { Installed, Portable, LegacySingleFile, Development }
    public static class AppPaths
    {
        public static string InstallDirectory => AppContext.BaseDirectory;
        public static string LauncherExecutablePath => Environment.ProcessPath ?? "";
        public static bool IsPortable => false;
        public static bool IsDirectoryLayout => false;
        public static AppEdition Edition => AppEdition.Development;
        public static string EditionDisplayName => "macOS 版";
    }
}

namespace ScreenCaptureTool.Core.Capture.AutoDetect
{
    public sealed class AutoDetectController : IDisposable
    {
        public event Action<Rectangle?>? HighlightChanged;
        public Rectangle? CurrentHighlight { get; private set; }
        private volatile bool _paused;
        public bool IsPaused { get => _paused; set { _paused = value; if (value) Interlocked.Increment(ref _dwellVersion); } }
        public DetectMode Mode { get; set; }
        public int ElementDwellMs { get; set; } = 10;
        public double ElementDwellDeadbandPx { get; set; } = 20;
        public IntPtr IgnoredWindow { get; set; }
        public WindowDetector WindowDetector { get; } = new();
        private readonly ElementDetector _elementDetector = new();
        private Rectangle[]? _elementChain;
        private int _chainIndex;
        private readonly object _dwellGate = new();
        private Timer? _dwellTimer;
        private Point _pendingPoint;
        private int _dwellVersion;
        private int _dwellProcessedVersion;
        private long _lastAutoWindowTick;
        private bool _disposed;
        public AutoDetectController(WindowDetector? windowDetector = null, FastMsaaWorker? worker = null)
        {
            if (windowDetector != null) WindowDetector = windowDetector;
            GC.KeepAlive(worker);
        }
        public void PrewarmElementSnapshots(Point p) { }
        public bool IsCursorWindowKnownSlow(Point p) => false;
        public void MarkCursorWindowSlow(Point p) { }
        public void PrefetchInitialHighlight(Point p, bool allowElementDetect)
        {
            if (IsPaused || _disposed) return;
            switch (Mode)
            {
                case DetectMode.Window:
                case DetectMode.Auto:
                    SetHighlight(WindowDetector.DetectWindowAt(p));
                    break;
                case DetectMode.Element:
                    if (!allowElementDetect) break;
                    var chain = _elementDetector.DetectElementHierarchyAt(p, IgnoredWindow);
                    if (chain != null && chain.Length > 0)
                    {
                        _elementChain = chain;
                        _chainIndex = 0;
                        SetHighlight(chain[0]);
                    }
                    break;
            }
        }
        public void Start() { }
        public void Stop()
        {
            lock (_dwellGate) { Interlocked.Increment(ref _dwellVersion); }
        }

        /// <summary>
        /// 指针移动：Window 模式同步走 CGWindowList（轻量）；Element/Auto 走吞噬延迟（ElementDwellMs），
        /// 停稳后在后台线程调用 AX API，避免每次 mouse move 都在 UI 线程同步等跨进程 Accessibility IPC。
        /// </summary>
        public void NotifyPointerMoved(Point p)
        {
            if (IsPaused || _disposed) return;
            try
            {
                if (Mode == DetectMode.Window)
                {
                    SetHighlight(WindowDetector.DetectWindowAt(p));
                    return;
                }
                if (Mode == DetectMode.None) return;
                if (Mode == DetectMode.Auto)
                {
                    // Auto：先给窗口级反馈（16ms 节流，避免每个鼠标事件都全量枚举 CGWindowList），
                    // 停稳后再升级为元素级。
                    long now = Environment.TickCount64;
                    if (now - _lastAutoWindowTick >= 16)
                    {
                        _lastAutoWindowTick = now;
                        SetHighlight(WindowDetector.DetectWindowAt(p));
                    }
                }
                lock (_dwellGate)
                {
                    _pendingPoint = p;
                    int ver = Interlocked.Increment(ref _dwellVersion);
                    if (_dwellTimer == null)
                        _dwellTimer = new Timer(_ => OnDwellElapsed(), null, Timeout.Infinite, Timeout.Infinite);
                    int due = Math.Clamp(ElementDwellMs, 1, 100);
                    _dwellTimer.Change(due, Timeout.Infinite);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("AutoDetectController(macOS).NotifyPointerMoved: " + ex.Message);
            }
        }

        private void OnDwellElapsed()
        {
            if (IsPaused || _disposed) return;
            Point p; int ver;
            lock (_dwellGate)
            {
                ver = _dwellVersion;
                if (ver == _dwellProcessedVersion) return;
                _dwellProcessedVersion = ver;
                p = _pendingPoint;
            }
            try
            {
                var mode = Mode;
                if (mode == DetectMode.None) return;
                var chain = _elementDetector.DetectElementHierarchyAt(p, IgnoredWindow);
                if (IsPaused || _disposed) return;
                if (chain != null && chain.Length > 0)
                {
                    _elementChain = chain;
                    _chainIndex = 0;
                    SetHighlight(chain[0]);
                }
                else if (mode == DetectMode.Auto)
                {
                    SetHighlight(WindowDetector.DetectWindowAt(p));
                }
                else
                {
                    _elementChain = null;
                    _chainIndex = 0;
                    SetHighlight(null);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("AutoDetectController(macOS).OnDwellElapsed: " + ex.Message);
            }
        }

        /// <summary>+/- 手动切换元素层级（链内上下移动）。</summary>
        public void ChangeHighlightLevel(int delta)
        {
            if (_elementChain == null || _elementChain.Length == 0) return;
            int next = Math.Clamp(_chainIndex + delta, 0, _elementChain.Length - 1);
            if (next == _chainIndex) return;
            _chainIndex = next;
            SetHighlight(_elementChain[_chainIndex]);
        }

        private void SetHighlight(Rectangle? rect)
        {
            CurrentHighlight = rect;
            try { HighlightChanged?.Invoke(rect); } catch { /* 订阅方异常不影响检测循环 */ }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            lock (_dwellGate)
            {
                try { _dwellTimer?.Dispose(); } catch { }
                _dwellTimer = null;
            }
        }
    }

    public sealed class ElementDetector
    {
        public Action? WarmupCompleted { get; set; }
        public void InitializeSession(IntPtr ignored) { }
        public void ClearSession() { }

        /// <summary>元素级检测：走原生 AX API（ysm_element_at_point）取光标下 UI 元素链（深→浅）。</summary>
        public Rectangle[]? DetectElementHierarchyAt(Point p, IntPtr ignored)
        {
            try
            {
                var (px, py) = MacNative.PixelsToPoints(p.X, p.Y);
                var rects = new double[24 * 4];
                int n = MacNative.ysm_element_at_point(px, py, rects, 24);
                if (n <= 0) return null;
                var chain = new Rectangle[n];
                for (int i = 0; i < n; i++)
                {
                    var (x1, y1) = MacNative.PointsToPixels(rects[i * 4], rects[i * 4 + 1]);
                    var (x2, y2) = MacNative.PointsToPixels(rects[i * 4] + rects[i * 4 + 2], rects[i * 4 + 1] + rects[i * 4 + 3]);
                    chain[i] = Rectangle.FromLTRB((int)Math.Round(x1), (int)Math.Round(y1), (int)Math.Round(x2), (int)Math.Round(y2));
                }
                return chain;
            }
            catch { return null; }
        }
        public void PrewarmSnapshots(Point p) { }
        public static bool IsKnownSlowWindow(IntPtr hwnd) => false;
        public static void MarkSlowWindow(IntPtr hwnd) { }
        public static IntPtr FindCursorWindowHwnd(Point p) => IntPtr.Zero;
    }

    public sealed class WindowDetector
    {
        public ISet<IntPtr> ExcludedHwnds { get; } = new HashSet<IntPtr>();

        /// <summary>窗口级检测：走原生 CGWindowList（ysm_window_at_point）。伪句柄 + 最近命中矩形桥接。</summary>
        public Rectangle? DetectWindowAt(Point p)
        {
            Rectangle bounds = Platform.WindowHelper.GetWindowBounds(Platform.WindowHelper.GetTopLevelWindowFromPoint(p));
            return bounds.IsEmpty ? null : bounds;
        }
        public void RefreshWindowSnapshot() { }
    }

    public sealed class ChildWindowDetector
    {
        public IntPtr IgnoredWindow { get; set; }
        public Rectangle? DetectChildWindowAt(Point p, Rectangle? parent) => null;
    }
}

namespace ScreenCaptureTool.Core.Recording
{
    public enum DegradeReason { MicLost, SystemAudioLost, DiskLow, ScreenLocked, CaptureStalled, EngineFallback }

    public interface IRecordingSession : IDisposable
    {
        event Action<TimeSpan>? ProgressChanged;
        event Action<bool>? PauseStateChanged;
        event Action<DegradeReason, string?>? Degraded;
        event Action<string, TimeSpan>? Completed;
        event Action<string>? Failed;
        bool IsRecording { get; }
        bool IsPaused { get; }
        RecordEngine Engine { get; }
        string MasterMp4Path { get; }
        (int W, int H) MasterSizePx { get; }
        bool Start(out string? error);
        void Pause();
        void Resume();
        void AutoPause();
        void Stop();
        void Abort();
        TimeSpan Elapsed();
    }

    public static class RecordingSessionFactory
    {
        public static IRecordingSession Create(RecordingOptions options) => new MacRecordingSession(options);
    }
}


namespace ScreenCaptureTool.Core.Translation
{
    /// <summary>macOS stub for local llama.cpp translation worker (Windows executable + Job Object).</summary>
    public sealed class LocalMtProWorker : IDisposable
    {
        public static LocalMtProWorker Instance { get; } = new();
        public const string ServerExeName = "llama-server";
        public bool IsModelAvailable => false;
        public bool IsRunning => false;
        public static (string ServerExe, string ModelPath, string WorkDir)? GetRuntimePaths() => null;
        public void PrewarmAsync(int idleMinutes, CancellationToken ct = default) { }
        public void Stop() { }
        public void ApplyIdlePolicyIfIdle(int idleMinutes) { }
        public Task<TextTranslationResult> TranslateTextAsync(string text, string sourceLang, string targetLang, int idleMinutes, CancellationToken ct = default)
            => Task.FromResult(TextTranslationResult.Fail("NOT_SUPPORTED", "macOS 本地翻译尚未实现"));
        public Task<TextTranslationResult> TranslateTextStreamAsync(string text, string sourceLang, string targetLang, int idleMinutes, Action<string> onDelta, CancellationToken ct = default)
        => TranslateTextAsync(text, sourceLang, targetLang, idleMinutes, ct);
        public Task<TextSegmentsTranslationResult> TranslateBatchAsync(IReadOnlyList<string> segments, string sourceLang, string targetLang, int idleMinutes,
            CancellationToken ct = default, Action<int, string>? onUnitCompleted = null)
            => Task.FromResult(TextSegmentsTranslationResult.Fail("NOT_SUPPORTED", "macOS 本地翻译尚未实现"));
        public void Dispose() { }
    }

    /// <summary>macOS stub for Windows-only bergamot.dll offline translation.</summary>
    public sealed class BergamotService : IDisposable
    {
        public static BergamotService Instance { get; } = new();
        public const string DllFileName = "bergamot.dll";
        public bool IsModelAvailable => false;
        public static string? GetModelDir() => null;
        public static bool IsSupportedDirection(string sample, string sourceLang, string targetLang, out bool isZhToEn) { isZhToEn = false; return false; }
        public void UnloadModels() { }
        public void ApplyIdlePolicyIfIdle(int idleMinutes) { }
        public Task<TextTranslationResult> TranslateTextAsync(string text, string sourceLang, string targetLang, int idleMinutes, CancellationToken ct = default)
            => Task.FromResult(TextTranslationResult.Fail("NOT_SUPPORTED", "macOS 本地翻译尚未实现"));
        public Task<TextSegmentsTranslationResult> TranslateBatchAsync(IReadOnlyList<string> segments, string sourceLang, string targetLang, int idleMinutes,
            CancellationToken ct = default, Action<int, string>? onUnitCompleted = null)
            => Task.FromResult(TextSegmentsTranslationResult.Fail("NOT_SUPPORTED", "macOS 本地翻译尚未实现"));
        public void Dispose() { }
    }
}

namespace ScreenCaptureTool.Core.Recording
{
    public sealed class WindowsMediaReader : IDisposable
    {
        public WindowsMediaReader(string path, bool audio = false, int audioOrdinal = 0)
            => throw new NotSupportedException("WindowsMediaReader 仅支持 Windows");
        public ClipInfo Info { get; } = new();
        public void Seek(double seconds) { }
        public bool Read(Action<nint, int, long> consume) => false;
        public bool ReadVideo(byte[] destination, out double seconds) { seconds = 0; return false; }
        public void Dispose() { }
    }

    public sealed class WindowsFramePump : IRecordingFramePump
    {
        public WindowsFramePump(string path, ClipInfo info, Action<string>? log = null)
            => throw new NotSupportedException("WindowsFramePump 仅支持 Windows");
        public void Start(double at) { }
        public void Seek(double at) { }
        public Task<ShowFrame?> ReadUpToAsync(double due, CancellationToken ct) => Task.FromResult<ShowFrame?>(null);
        public double NextDue(double now) => now;
        public void Dispose() { }
    }

    public static class FfmpegProcess
    {
        public static void InvalidateDdaCache() { }
        public static object DdaOutputs(string exe, bool force = false) => new List<object>();
        public static void AttachToJob(System.Diagnostics.Process process) { }

        public static bool RunProbe(string exe, string args, out string output, int timeoutMs = 4000, bool requireSuccess = false)
        {
            output = "";
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo(exe, args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                };
                using var p = System.Diagnostics.Process.Start(psi);
                if (p == null) return false;
                long startedAt = Environment.TickCount64;
                var stdout = p.StandardOutput.ReadToEndAsync();
                var stderr = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(true); } catch { }
                    try { p.WaitForExit(150); } catch { }
                    return false;
                }
                int remain = Math.Max(0, timeoutMs - (int)(Environment.TickCount64 - startedAt));
                if (!Task.WaitAll(new Task[] { stdout, stderr }, remain + 250))
                {
                    try { p.Kill(true); } catch { }
                    try { p.WaitForExit(150); } catch { }
                    return false;
                }
                if (requireSuccess && p.ExitCode != 0) return false;
                string so = stdout.Result, se = stderr.Result;
                output = (requireSuccess && so.Length > 0) || se.Length == 0 ? so : se;
                if (output.Length == 0) output = so;
                return true;
            }
            catch { return false; }
        }

        public static double ProbeDurationSeconds(string ffmpeg, string media)
        {
            if (!RunProbe(ffmpeg, "-hide_banner -i \"" + media + "\"", out string output, 6000))
                return 0;
            var m = System.Text.RegularExpressions.Regex.Match(output, @"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)");
            if (!m.Success) return 0;
            return int.Parse(m.Groups[1].Value) * 3600
                 + int.Parse(m.Groups[2].Value) * 60
                 + double.Parse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    public static class WindowsGifExporter
    {
        public static Task<string?> ExportAsync(string masterPath, string destPath, bool burnProgressBar,
            int fps, IProgress<double>? progress = null, CancellationToken ct = default)
            => Task.FromResult<string?>("GIF 导出在 macOS 上通过 FFmpeg 完成");
    }

    /// <summary>macOS audio playback via AVAudioPlayer (replaces winmm waveOut for video sticker previews).</summary>
    public sealed class WaveOutAudioPlayer : IDisposable
    {
        private readonly string _media;
        private IntPtr _handle;
        private double _volume = 1.0;
        public WaveOutAudioPlayer(string ffmpeg, string media, Action<string>? log = null, bool useWindowsDecoder = false)
        {
            _media = media ?? "";
        }
        public int Rate => 48000;
        public int Channels => 2;
        public string LastError { get; private set; } = "";
        public bool Available => _handle != IntPtr.Zero;
        public bool Eof => !Available;
        public int Underruns => 0;
        public long WrittenFrames => 0;
        public event Action? Finished;
        public bool Open()
        {
            if (_handle != IntPtr.Zero) return true;
            try
            {
                if (string.IsNullOrEmpty(_media) || !File.Exists(_media)) { LastError = "媒体文件不存在"; return false; }
                _handle = MacNative.ysm_audio_open(_media);
                if (_handle == IntPtr.Zero) { LastError = "AVAudioPlayer 无法打开该媒体音轨"; return false; }
                MacNative.ysm_audio_set_volume(_handle, (float)_volume);
                return true;
            }
            catch (Exception ex) { LastError = ex.Message; return false; }
        }
        public void SetVolume(double v)
        {
            _volume = Math.Clamp(v, 0.0, 1.0);
            if (_handle != IntPtr.Zero) MacNative.ysm_audio_set_volume(_handle, (float)_volume);
        }
        public void Seek(double at)
        {
            if (_handle != IntPtr.Zero) MacNative.ysm_audio_seek(_handle, at);
        }
        public void Start()
        {
            if (_handle != IntPtr.Zero) MacNative.ysm_audio_play(_handle);
        }
        public void Pause()
        {
            if (_handle != IntPtr.Zero) MacNative.ysm_audio_pause(_handle);
        }
        public void Stop()
        {
            if (_handle != IntPtr.Zero) MacNative.ysm_audio_stop(_handle);
        }
        public double Clock()
        {
            try { return _handle != IntPtr.Zero ? MacNative.ysm_audio_clock(_handle) : 0; }
            catch { return 0; }
        }
        public void Dispose()
        {
            if (_handle != IntPtr.Zero) { try { MacNative.ysm_audio_close(_handle); } catch { } _handle = IntPtr.Zero; }
            GC.KeepAlive(Finished);
        }
    }
}
