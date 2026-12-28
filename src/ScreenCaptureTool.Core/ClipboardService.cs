#nullable disable

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using ScreenCaptureTool.Platform;
using SkiaSharp;

namespace ScreenCaptureTool.Core
{
    /// <summary>
    /// 剪贴板服务。阶段 2 改造自旧 <c>ScreenCaptureStandalone.ClipboardService</c>。
    ///
    /// 改造要点（去 WinForms）：
    /// - 旧实现用 <c>System.Windows.Forms.Clipboard.SetImage</c>，违反 D001（禁止 WinForms）；
    /// - 常用 32 位图直接构造 DIB；其余格式沿用 GDI+ BMP 编码器；
    /// - 真正的写入交给 <see cref="Win32Clipboard.SetClipboardFormats"/>，原生 Win32 API，
    ///   底层和 WinForms.Clipboard / WPF Clipboard 是同一套；
    /// - 重试策略下沉到 Platform，本类只负责格式转换。
    /// </summary>
    public static class ClipboardService
    {
        /// <summary>最后一次向剪贴板写入图片时是否声明保留了透明 Alpha 通道。</summary>
        public static bool LastWritePreservedAlpha { get; private set; }
        private static readonly SemaphoreSlim ImageWriteQueue = new(1, 1);
        private static readonly object CommitLock = new();
        private static long _writeRequest;
        private static uint _lastImageSequence;

        /// <summary>
        /// 后台准备并写入图片。调用方须独占位图、保持到 await 完成，不可并行绘制或释放。
        /// 返回 false 表示已被本进程更新的复制请求取代，调用方不应提示成功或回写旧截图记忆。
        /// </summary>
        public static Task<bool> SetImageAsync(Bitmap bitmap, bool preserveAlpha = false)
            => SetImageAsyncCore(bitmap, preserveAlpha);

        public static Task<bool> SetImageAutoAlphaAsync(Bitmap bitmap) => SetImageAsyncCore(bitmap, null);

        private static async Task<bool> SetImageAsyncCore(Bitmap bitmap, bool? preserveAlpha)
        {
            if (bitmap == null) throw new ArgumentNullException(nameof(bitmap));
            long request = Interlocked.Increment(ref _writeRequest);
            uint sequence = NativeMethods.GetClipboardSequenceNumber();
            await ImageWriteQueue.WaitAsync().ConfigureAwait(false);
            try
            {
                return await Task.Run(() =>
                {
                    if (Volatile.Read(ref _writeRequest) != request) return false;
                    return WriteImage(bitmap, preserveAlpha ?? HasSemiTransparentPixels(bitmap), request, sequence);
                }).ConfigureAwait(false);
            }
            finally { ImageWriteQueue.Release(); }
        }

        public static void SetImage(Bitmap bitmap)
        {
            SetImage(bitmap, preserveAlpha: false);
        }

        /// <summary>
        /// 按位图<b>实际内容</b>自动选择写入路径：含透明/半透明像素（烘焙阴影带、圆角、透明 PNG）
        /// 走保 alpha 三格式，全不透明走历史单 CF_DIB（逐字节一致）。网格抽样判定，一次性操作代价可忽略。
        /// 截图主链路（<c>CaptureSession</c>）仍显式传 preserveAlpha——那里手头就有效果参数，不必探测。
        /// </summary>
        public static void SetImageAutoAlpha(Bitmap bitmap)
        {
            SetImage(bitmap, preserveAlpha: HasSemiTransparentPixels(bitmap));
        }

        /// <summary>位图是否实际含有透明/半透明像素（而非仅仅像素格式带 alpha 通道）。网格抽样 + 边缘一圈，发现即返回。</summary>
        private static bool HasSemiTransparentPixels(Bitmap bitmap)
        {
            if (bitmap == null || !Image.IsAlphaPixelFormat(bitmap.PixelFormat)) return false;
            try
            {
                int stepX = Math.Max(1, bitmap.Width / 64);
                int stepY = Math.Max(1, bitmap.Height / 64);
                for (int y = 0; y < bitmap.Height; y += stepY)
                {
                    for (int x = 0; x < bitmap.Width; x += stepX)
                    {
                        if (bitmap.GetPixel(x, y).A < 250) return true;
                    }
                }
                int w = bitmap.Width - 1, h = bitmap.Height - 1;
                for (int x = 0; x <= w; x += stepX)
                {
                    if (bitmap.GetPixel(x, 0).A < 250 || bitmap.GetPixel(x, h).A < 250) return true;
                }
                for (int y = 0; y <= h; y += stepY)
                {
                    if (bitmap.GetPixel(0, y).A < 250 || bitmap.GetPixel(w, y).A < 250) return true;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("ClipboardService.HasSemiTransparentPixels 检测失败，按不透明处理: " + ex.Message);
            }
            return false;
        }

        /// <summary>
        /// 写入剪贴板。
        ///
        /// <paramref name="preserveAlpha"/> 为 false 时行为与历史完全一致：只写 CF_DIB。
        /// 为 true 时（圆角截图，四角是透明像素）改为一次原子写三种格式：
        /// - CF_DIB：兜底给只认老格式的程序，内容与旧实现逐字节相同；
        /// - CF_DIBV5：用 BI_BITFIELDS + alpha 掩码显式声明 32 位里的高字节是 alpha，
        ///   Photoshop 这类走 GDI 的程序据此才不会把四角填黑；
        /// - 已注册格式 "PNG"：Office、浏览器、多数聊天软件优先取它，天然带透明通道。
        /// 三者描述的是同一张图，接收方挑自己认识的那个，故附加不会影响既有粘贴目标。
        /// </summary>
        /// <param name="preserveAlpha">位图是否含有效透明像素（圆角/投影产生的透明边）。</param>
        public static void SetImage(Bitmap bitmap, bool preserveAlpha)
        {
            if (bitmap == null) throw new ArgumentNullException(nameof(bitmap));
            WriteImage(bitmap, preserveAlpha, Interlocked.Increment(ref _writeRequest));
        }

        private static bool WriteImage(Bitmap bitmap, bool preserveAlpha, long request, uint? requestedSequence = null)
        {
            using (PerformanceTimer.Measure("ClipboardService.SetImage"))
            {
                byte[] dib = ConvertBitmapToDib(bitmap);
                try
                {
                    var entries = new List<Win32Clipboard.ClipboardFormatEntry>
                    {
                        new() { Format = NativeMethods.CF_DIB, Data = dib }
                    };
                    if (preserveAlpha)
                    {
                        entries.Add(new() { Format = NativeMethods.CF_DIBV5, Data = ConvertBitmapToDibV5(bitmap) });
                        byte[] png = ConvertBitmapToPng(bitmap);
                        if (png.Length > 0) entries.Add(new() { Name = "PNG", Data = png });
                    }
                    lock (CommitLock)
                    {
                        if (Volatile.Read(ref _writeRequest) != request) return false;
                        uint? published = Win32Clipboard.SetClipboardFormats(entries, () =>
                        {
                            // 打开后、清空前再判定：编码／退避期间别的程序或文件复制可能已更新剪贴板。
                            if (Volatile.Read(ref _writeRequest) != request) return false;
                            uint current = NativeMethods.GetClipboardSequenceNumber();
                            return !requestedSequence.HasValue || current == requestedSequence.Value || current == _lastImageSequence;
                        });
                        if (!published.HasValue) return false;
                        _lastImageSequence = published.Value;
                        LastWritePreservedAlpha = preserveAlpha;
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    AppLogger.Error("ClipboardService.SetImage 失败。", ex);
                    throw;
                }
            }
        }

        /// <summary>BITMAPFILEHEADER 字节数固定为 14 字节。</summary>
        private const int BmpFileHeaderSize = 14;

        /// <summary>BITMAPV5HEADER 字节数：40（BITMAPINFOHEADER）+ 4×4 掩码 + 4 色彩空间 + 36 端点 + 4×6 其余。</summary>
        private const int BitmapV5HeaderSize = 124;

        /// <summary>BI_BITFIELDS：颜色分量由掩码指定，32 位图靠它宣告 alpha。</summary>
        private const int BiBitfields = 3;

        public static void SetText(string text)
        {
            using (PerformanceTimer.Measure("ClipboardService.SetText"))
            {
                if (text == null) throw new ArgumentNullException(nameof(text));

                try
                {
                    lock (CommitLock)
                    {
                        Interlocked.Increment(ref _writeRequest);
                        Win32Clipboard.SetText(text);
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Error("ClipboardService.SetText 失败。", ex);
                    throw;
                }
            }
        }

        private static readonly string[] EncodedImageFormats =
        {
            "PNG", "image/png", "image/webp", "image/jpeg", "JFIF", "GIF", "image/gif", "image/bmp",
        };

        /// <summary>无锁探测剪贴板是否含有常见图片或文件列表格式。</summary>
        public static bool HasImageContent() => Win32Clipboard.HasLikelyImageFormat();

        /// <summary>
        /// 单次打开剪贴板读取贴图内容（文件列表 &gt; 编码图片格式 &gt; DIBV5 &gt; DIB &gt; HTML 图片 &gt; 文本）。
        /// </summary>
        public static bool TryReadPinContent(out Bitmap image, out string text, out string formatsSummary)
        {
            image = null;
            text = null;
            formatsSummary = null;

            using (PerformanceTimer.Measure("ClipboardService.TryReadPinContent"))
            {
                var snap = Win32Clipboard.TryReadPinSnapshot();
                if (snap == null)
                {
                    formatsSummary = "OpenClipboard 失败";
                    return false;
                }

                // 1. 图片文件优先（资源管理器复制图片文件时附带的小 CF_DIB 不能遮蔽原图）
                if (snap.FileDropList != null)
                {
                    foreach (var file in snap.FileDropList)
                    {
                        var loaded = TryLoadImageFile(file);
                        if (loaded != null)
                        {
                            image = loaded;
                            return true;
                        }
                    }
                }

                // 2. 编码图片格式（PNG / image/png / image/webp / image/jpeg / JFIF / GIF 等）
                if (snap.EncodedImageBytes != null)
                {
                    var decoded = TryDecodeEncodedImage(snap.EncodedImageBytes);
                    if (decoded != null)
                    {
                        image = decoded;
                        return true;
                    }
                    AppLogger.Warn("ClipboardService.TryReadPinContent: 编码图片解码失败 format=" + (snap.EncodedImageFormat ?? "?"));
                }

                // 3. CF_DIBV5（32bpp 带 Alpha 快路径；其余布局回落 DibToBitmap）
                if (snap.DibV5Bytes != null)
                {
                    var v5Bmp = TryDecodeDibV5(snap.DibV5Bytes);
                    if (v5Bmp != null)
                    {
                        image = v5Bmp;
                        return true;
                    }
                }

                // 4. CF_DIB（含 BI_BITFIELDS 12 字节掩码偏移修正）
                if (snap.DibBytes != null)
                {
                    try
                    {
                        var dibBmp = TryDecodeDib(snap.DibBytes);
                        if (dibBmp != null)
                        {
                            image = dibBmp;
                            return true;
                        }
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("ClipboardService.TryReadPinContent: DIB → Bitmap 失败：" + ex.Message);
                    }
                }

                // 若前面有编码格式解码失败导致未继续读 DIB/DIBV5，此处补一次兜底
                if (snap.EncodedImageBytes != null)
                {
                    byte[] v5 = Win32Clipboard.TryGetDibV5();
                    if (v5 != null && v5.Length >= 4)
                    {
                        var v5Bmp = TryDecodeDibV5(v5);
                        if (v5Bmp != null) { image = v5Bmp; return true; }
                    }
                    byte[] dib = Win32Clipboard.TryGetDib();
                    if (dib != null && dib.Length >= 4)
                    {
                        var dibBmp = TryDecodeDib(dib);
                        if (dibBmp != null) { image = dibBmp; return true; }
                    }
                }

                // 5. HTML Format 内嵌本地图片或 base64 data URI（不发起网络请求）
                if (!string.IsNullOrEmpty(snap.Html))
                {
                    var htmlBmp = TryExtractImageFromHtml(snap.Html);
                    if (htmlBmp != null)
                    {
                        image = htmlBmp;
                        return true;
                    }
                }

                // 6. 纯文本
                if (!string.IsNullOrEmpty(snap.Text))
                {
                    text = snap.Text;
                    return true;
                }

                formatsSummary = snap.AvailableFormatsSummary ?? Win32Clipboard.DescribeAvailableFormats();
                return false;
            }
        }

        /// <summary>
        /// 尝试从剪贴板读取图片并构造 <see cref="Bitmap"/>。
        /// 优先级：编码图片格式（PNG/WebP/JPEG/GIF 等） &gt; CF_DIBV5 &gt; CF_DIB &gt; HTML 本地/base64 图片。
        /// </summary>
        public static Bitmap TryGetImage()
        {
            using (PerformanceTimer.Measure("ClipboardService.TryGetImage"))
            {
                // 1. 注册编码图片格式（最高优先级，天然保留 Alpha 与现代格式）
                for (int i = 0; i < EncodedImageFormats.Length; i++)
                {
                    try
                    {
                        string fmtName = EncodedImageFormats[i];
                        byte[] bytes = Win32Clipboard.TryGetRegisteredFormatBytes(fmtName);
                        if (bytes != null && bytes.Length > 0)
                        {
                            var bmp = TryDecodeEncodedImage(bytes);
                            if (bmp != null) return bmp;
                            AppLogger.Warn($"ClipboardService.TryGetImage: 格式 {fmtName} 解码失败");
                        }
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("ClipboardService.TryGetImage: 编码格式解码异常：" + ex.Message);
                    }
                }

                // 2. CF_DIBV5（32bpp BI_BITFIELDS 快路径，其他布局回落 DibToBitmap）
                try
                {
                    byte[] dibV5 = Win32Clipboard.TryGetDibV5();
                    if (dibV5 != null && dibV5.Length >= BitmapV5HeaderSize)
                    {
                        var v5Bmp = TryDecodeDibV5(dibV5);
                        if (v5Bmp != null) return v5Bmp;
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("ClipboardService.TryGetImage: DIBV5 解码异常：" + ex.Message);
                }

                // 3. CF_DIB 兜底（含 BI_BITFIELDS 12 字节掩码偏移修正）
                byte[] dib = Win32Clipboard.TryGetDib();
                if (dib != null && dib.Length >= 4)
                {
                    try
                    {
                        var dibBmp = TryDecodeDib(dib);
                        if (dibBmp != null) return dibBmp;
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("ClipboardService.TryGetImage: DIB → Bitmap 失败：" + ex.Message);
                    }
                }

                // 4. HTML Format 内嵌图片兜底（仅本地 file:// 与 base64 data:image）
                try
                {
                    string html = Win32Clipboard.TryGetHtml();
                    if (!string.IsNullOrEmpty(html))
                    {
                        var htmlBmp = TryExtractImageFromHtml(html);
                        if (htmlBmp != null) return htmlBmp;
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("ClipboardService.TryGetImage: HTML 图片提取异常：" + ex.Message);
                }

                return null;
            }
        }

        /// <summary>使用 SkiaSharp 解码图片字节（覆盖 WebP、CMYK JPG、现代 PNG/ICO 等 GDI+ 不支持的格式）。</summary>
        public static unsafe Bitmap TryDecodeWithSkia(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 4) return null;
            try
            {
                using var data = SKData.CreateCopy(bytes);
                if (data == null) return null;
                using var codec = SKCodec.Create(data);
                if (codec == null) return null;

                var info = codec.Info;
                if (info.Width <= 0 || info.Height <= 0 || (long)info.Width * info.Height > 100_000_000L)
                    return null;

                var decodeInfo = new SKImageInfo(info.Width, info.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                using var skBmp = new SKBitmap(decodeInfo);
                var result = codec.GetPixels(decodeInfo, skBmp.GetPixels());
                if (result != SKCodecResult.Success && result != SKCodecResult.IncompleteInput)
                    return null;

                var owned = new Bitmap(info.Width, info.Height, PixelFormat.Format32bppArgb);
                var dst = owned.LockBits(new Rectangle(0, 0, info.Width, info.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                try
                {
                    byte* srcBase = (byte*)skBmp.GetPixels();
                    byte* dstBase = (byte*)dst.Scan0;
                    int rowBytes = Math.Min(skBmp.RowBytes, dst.Stride);
                    for (int y = 0; y < info.Height; y++)
                    {
                        Buffer.MemoryCopy(
                            srcBase + (long)y * skBmp.RowBytes,
                            dstBase + (long)y * dst.Stride,
                            dst.Stride,
                            rowBytes);
                    }
                }
                finally
                {
                    owned.UnlockBits(dst);
                }
                return owned;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("ClipboardService.TryDecodeWithSkia 失败：" + ex.Message);
                return null;
            }
        }

        /// <summary>解码编码图片字节：优先 GDI+（无损搬运像素），失败自动回退 SkiaSharp。</summary>
        public static Bitmap TryDecodeEncodedImage(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 4) return null;
            try
            {
                using var ms = new MemoryStream(bytes);
                using var decoded = new Bitmap(ms);
                return DetachPixels(decoded);
            }
            catch
            {
                return TryDecodeWithSkia(bytes);
            }
        }

        /// <summary>解码 CF_DIB / CF_DIBV5 字节（供剪贴板读取与单元测试共用）。</summary>
        public static Bitmap TryDecodeDib(byte[] dib)
        {
            if (dib == null || dib.Length < 4) return null;
            try
            {
                return DibToBitmap(dib);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("ClipboardService.TryDecodeDib 失败：" + ex.Message);
                return null;
            }
        }

        /// <summary>解码 CF_DIBV5：32bpp BI_BITFIELDS 带 Alpha 掩码走快路径，其余布局回落 DibToBitmap。</summary>
        public static Bitmap TryDecodeDibV5(byte[] dibV5)
        {
            if (dibV5 == null || dibV5.Length < 40) return null;
            try
            {
                uint headerSize = BitConverter.ToUInt32(dibV5, 0);
                if (headerSize >= BitmapV5HeaderSize && dibV5.Length >= BitmapV5HeaderSize)
                {
                    int w = BitConverter.ToInt32(dibV5, 4);
                    int h = BitConverter.ToInt32(dibV5, 8);
                    ushort bitCount = BitConverter.ToUInt16(dibV5, 14);
                    uint compression = BitConverter.ToUInt32(dibV5, 16);
                    uint alphaMask = BitConverter.ToUInt32(dibV5, 52);

                    if (bitCount == 32 && compression == BiBitfields && alphaMask == 0xFF000000)
                    {
                        bool bottomUp = h > 0;
                        int absH = Math.Abs(h);
                        if (w > 0 && absH > 0)
                        {
                            int rowBytes = w * 4;
                            int pixelOffset = (int)headerSize;
                            if (dibV5.Length >= pixelOffset + (long)rowBytes * absH)
                            {
                                var bmp = new Bitmap(w, absH, PixelFormat.Format32bppArgb);
                                BitmapData data = bmp.LockBits(new Rectangle(0, 0, w, absH), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                                try
                                {
                                    for (int y = 0; y < absH; y++)
                                    {
                                        int targetY = bottomUp ? (absH - 1 - y) : y;
                                        IntPtr destRow = data.Scan0 + targetY * data.Stride;
                                        Marshal.Copy(dibV5, pixelOffset + y * rowBytes, destRow, rowBytes);
                                    }
                                }
                                finally
                                {
                                    bmp.UnlockBits(data);
                                }
                                return bmp;
                            }
                        }
                    }
                }

                return TryDecodeDib(dibV5);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("ClipboardService.TryDecodeDibV5 失败：" + ex.Message);
                return null;
            }
        }

        /// <summary>从 HTML Format 中提取首个本地 file:// 或 base64 data:image 图片（绝不发起网络请求）。</summary>
        public static Bitmap TryExtractImageFromHtml(string html)
        {
            if (string.IsNullOrEmpty(html)) return null;
            int searchPos = 0;
            while (searchPos < html.Length)
            {
                int imgIdx = html.IndexOf("<img", searchPos, StringComparison.OrdinalIgnoreCase);
                if (imgIdx < 0) break;
                int tagEnd = html.IndexOf('>', imgIdx + 4);
                if (tagEnd < 0) break;
                searchPos = tagEnd + 1;

                string tag = html.Substring(imgIdx, tagEnd - imgIdx + 1);
                string src = ExtractSrcAttribute(tag);
                if (string.IsNullOrWhiteSpace(src)) continue;
                src = src.Trim();

                if (src.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || src.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (src.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                {
                    int b64Idx = src.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase);
                    if (b64Idx < 0) continue;
                    string b64 = src.Substring(b64Idx + 8);
                    // 粗略长度限制（<= 32MB 原始图片）
                    if (b64.Length == 0 || b64.Length > 45_000_000) continue;
                    try
                    {
                        byte[] raw = Convert.FromBase64String(b64);
                        var decoded = TryDecodeEncodedImage(raw);
                        if (decoded != null) return decoded;
                    }
                    catch { }
                    continue;
                }

                string localPath = null;
                if (src.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
                {
                    if (Uri.TryCreate(src, UriKind.Absolute, out var uri) && uri.IsFile)
                        localPath = uri.LocalPath;
                    else
                    {
                        string stripped = src.Substring(7).TrimStart('/');
                        try { localPath = Uri.UnescapeDataString(stripped).Replace('/', Path.DirectorySeparatorChar); }
                        catch { localPath = stripped.Replace('/', Path.DirectorySeparatorChar); }
                    }
                }
                else if (src.Length >= 3 && char.IsLetter(src[0]) && src[1] == ':' && (src[2] == '\\' || src[2] == '/'))
                {
                    localPath = src.Replace('/', Path.DirectorySeparatorChar);
                }

                if (!string.IsNullOrEmpty(localPath))
                {
                    var loaded = TryLoadImageFile(localPath);
                    if (loaded != null) return loaded;
                }
            }
            return null;
        }

        private static string ExtractSrcAttribute(string imgTag)
        {
            int pos = 0;
            while (pos < imgTag.Length)
            {
                int idx = imgTag.IndexOf("src", pos, StringComparison.OrdinalIgnoreCase);
                if (idx < 0) return null;
                pos = idx + 3;
                if (idx > 0 && (char.IsLetterOrDigit(imgTag[idx - 1]) || imgTag[idx - 1] == '-' || imgTag[idx - 1] == '_'))
                    continue;
                int cur = pos;
                while (cur < imgTag.Length && char.IsWhiteSpace(imgTag[cur])) cur++;
                if (cur >= imgTag.Length || imgTag[cur] != '=') continue;
                cur++;
                while (cur < imgTag.Length && char.IsWhiteSpace(imgTag[cur])) cur++;
                if (cur >= imgTag.Length) return null;

                char quote = imgTag[cur];
                if (quote == '"' || quote == '\'')
                {
                    int end = imgTag.IndexOf(quote, cur + 1);
                    if (end < 0) return null;
                    return imgTag.Substring(cur + 1, end - cur - 1);
                }
                else
                {
                    int end = cur;
                    while (end < imgTag.Length && !char.IsWhiteSpace(imgTag[end]) && imgTag[end] != '>' && imgTag[end] != '/')
                        end++;
                    return imgTag.Substring(cur, end - cur);
                }
            }
            return null;
        }

        private static readonly string[] ImageFileExtensions =
        {
            ".png", ".jpg", ".jpeg", ".jfif", ".bmp", ".gif", ".ico", ".tif", ".tiff", ".webp", ".wbmp",
        };

        /// <summary>安全加载本地图片文件并当场物化像素（WebP 直走 SkiaSharp，其他格式 GDI+ 失败自动回退 SkiaSharp）。</summary>
        public static Bitmap TryLoadImageFile(string file)
        {
            if (string.IsNullOrEmpty(file)) return null;
            string ext = Path.GetExtension(file)?.ToLowerInvariant() ?? string.Empty;
            if (Array.IndexOf(ImageFileExtensions, ext) < 0) return null;
            if (!File.Exists(file)) return null;

            if (ext is ".webp" or ".wbmp")
            {
                try
                {
                    var bmp = TryDecodeWithSkia(File.ReadAllBytes(file));
                    if (bmp != null)
                        AppLogger.Info($"ClipboardService.TryLoadImageFile: Skia 文件贴图 {file}（{bmp.Width}x{bmp.Height}）");
                    return bmp;
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("ClipboardService.TryLoadImageFile: Skia 加载失败 " + file + "：" + ex.Message);
                    return null;
                }
            }

            try
            {
                // 当场物化像素，防止 GDI+ 延迟解码时原文件已被删/覆盖造成访问违例
                using var fileBacked = new Bitmap(file);
                var bmp = DetachPixels(fileBacked);
                AppLogger.Info($"ClipboardService.TryLoadImageFile: 文件贴图 {file}（{bmp.Width}x{bmp.Height}）");
                return bmp;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("ClipboardService.TryLoadImageFile: GDI+ 加载失败，尝试 SkiaSharp 回退 " + file + "：" + ex.Message);
                try
                {
                    return TryDecodeWithSkia(File.ReadAllBytes(file));
                }
                catch (Exception skEx)
                {
                    AppLogger.Warn("ClipboardService.TryLoadImageFile: SkiaSharp 回退失败 " + file + "：" + skEx.Message);
                    return null;
                }
            }
        }

        /// <summary>
        /// 剪贴板为"复制的图片文件"（如资源管理器 Ctrl+C 文件）时，加载文件列表中的首个图片为 Bitmap。
        /// 非文件剪贴板、列表中无图片文件或加载失败（如系统不支持的格式）返回 null。
        /// </summary>
        public static Bitmap TryGetImageFromClipboardFile()
        {
            using (PerformanceTimer.Measure("ClipboardService.TryGetImageFromClipboardFile"))
            {
                var files = Win32Clipboard.TryGetFileDropList();
                if (files == null) return null;

                foreach (var file in files)
                {
                    var bmp = TryLoadImageFile(file);
                    if (bmp != null) return bmp;
                }
                return null;
            }
        }

        /// <summary>
        /// 把文件/流支撑的位图当场解码，并整块搬进一张自持存储的新位图后返回。
        /// 逐字节拷贝 GDI+ 已解码好的预乘缓冲，因此像素与直接读文件完全一致（不像
        /// new Bitmap(img)/DrawImage 会再做一次预乘往返而让半透明像素每通道漂移 ±1）。
        /// </summary>
        public static Bitmap DetachPixels(Bitmap source)
        {
            int w = source.Width, h = source.Height;
            var full = new Rectangle(0, 0, w, h);
            var owned = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            BitmapData src = source.LockBits(full, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            BitmapData dst = owned.LockBits(full, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                int rowBytes = Math.Min(src.Stride, dst.Stride);
                byte[] row = new byte[rowBytes];
                for (int y = 0; y < h; y++)
                {
                    System.Runtime.InteropServices.Marshal.Copy(
                        IntPtr.Add(src.Scan0, y * src.Stride), row, 0, rowBytes);
                    System.Runtime.InteropServices.Marshal.Copy(
                        row, 0, IntPtr.Add(dst.Scan0, y * dst.Stride), rowBytes);
                }
            }
            finally
            {
                source.UnlockBits(src);
                owned.UnlockBits(dst);
            }
            return owned;
        }

        /// <summary>尝试从剪贴板读取文本。无文本返回 null。</summary>
        public static string TryGetText()
        {
            using (PerformanceTimer.Measure("ClipboardService.TryGetText"))
            {
                return Win32Clipboard.TryGetText();
            }
        }

        /// <summary>尝试从剪贴板读取 HTML 文本。无 HTML 返回 null。</summary>
        public static string TryGetHtml()
        {
            using (PerformanceTimer.Measure("ClipboardService.TryGetHtml"))
            {
                return Win32Clipboard.TryGetHtml();
            }
        }

        /// <summary>
        /// 把 CF_DIB 数据（BITMAPINFOHEADER + 像素）拼回完整 BMP 流并构造 Bitmap。
        /// </summary>
        private static Bitmap DibToBitmap(byte[] dib)
        {
            // BITMAPINFOHEADER 的 biSize 在前 4 字节。
            uint headerSize = BitConverter.ToUInt32(dib, 0);
            int pixelOffset = (int)headerSize; // 兜底：标准 BITMAPINFOHEADER
            // 处理 BITMAPINFOHEADER(40) + BI_BITFIELDS(12B)/BI_ALPHABITFIELDS(16B) 与调色板偏移
            if (headerSize >= 40 && dib.Length >= 36)
            {
                uint compression = BitConverter.ToUInt32(dib, 16);
                int bitCount = BitConverter.ToUInt16(dib, 14);
                uint clrUsed = BitConverter.ToUInt32(dib, 32);
                int paletteColors = clrUsed > 0 ? (int)clrUsed
                    : (bitCount <= 8 ? (1 << bitCount) : 0);
                int maskBytes = headerSize == 40
                    ? (compression == BiBitfields ? 12 : (compression == 6u ? 16 : 0))
                    : 0;
                pixelOffset = (int)headerSize + maskBytes + paletteColors * 4;
            }
            if (pixelOffset <= 0 || pixelOffset >= dib.Length)
                throw new InvalidOperationException("DIB 像素偏移无效：" + pixelOffset);

            byte[] bmp = new byte[BmpFileHeaderSize + dib.Length];
            // BITMAPFILEHEADER
            bmp[0] = (byte)'B'; bmp[1] = (byte)'M';
            WriteUInt32LittleEndian(bmp, 2, (uint)bmp.Length);
            WriteUInt32LittleEndian(bmp, 6, 0u);                                   // reserved
            WriteUInt32LittleEndian(bmp, 10, (uint)(BmpFileHeaderSize + pixelOffset)); // bfOffBits
            Buffer.BlockCopy(dib, 0, bmp, BmpFileHeaderSize, dib.Length);

            try
            {
                using (var ms = new MemoryStream(bmp))
                using (var decoded = new Bitmap(ms))
                {
                    return DetachPixels(decoded);
                }
            }
            catch
            {
                return TryDecodeWithSkia(bmp);
            }
        }

        private static void WriteUInt32LittleEndian(byte[] buf, int offset, uint value)
        {
            buf[offset] = (byte)(value & 0xFF);
            buf[offset + 1] = (byte)((value >> 8) & 0xFF);
            buf[offset + 2] = (byte)((value >> 16) & 0xFF);
            buf[offset + 3] = (byte)((value >> 24) & 0xFF);
        }

        private static byte[] ConvertBitmapToDib(Bitmap bitmap)
        {
            if (bitmap.PixelFormat is PixelFormat.Format32bppArgb or PixelFormat.Format32bppRgb)
            {
                int imageSize = checked(bitmap.Width * 4 * bitmap.Height);
                byte[] dib = new byte[checked(40 + imageSize)];
                WriteUInt32LittleEndian(dib, 0, 40);
                WriteUInt32LittleEndian(dib, 4, (uint)bitmap.Width);
                WriteUInt32LittleEndian(dib, 8, (uint)bitmap.Height);
                WriteUInt16LittleEndian(dib, 12, 1);
                WriteUInt16LittleEndian(dib, 14, 32);
                // BI_RGB 的 SizeImage 允许为 0，与原 BMP 编码器头保持一致。
                WriteUInt32LittleEndian(dib, 24, DotsPerMeter(bitmap.HorizontalResolution));
                WriteUInt32LittleEndian(dib, 28, DotsPerMeter(bitmap.VerticalResolution));
                CopyBottomUpRows(bitmap, bitmap.PixelFormat, dib, 40);
                return dib;
            }
            using (MemoryStream ms = new MemoryStream())
            {
                bitmap.Save(ms, ImageFormat.Bmp);
                if (ms.Length <= BmpFileHeaderSize)
                {
                    throw new InvalidOperationException("Bitmap 序列化失败，BMP 数据过短。");
                }

                int dibLen = checked((int)ms.Length - BmpFileHeaderSize);
                byte[] dib = new byte[dibLen];
                Buffer.BlockCopy(ms.GetBuffer(), BmpFileHeaderSize, dib, 0, dibLen);
                return dib;
            }
        }

        private static uint DotsPerMeter(float dpi) => float.IsFinite(dpi) && dpi > 0 ? checked((uint)Math.Round(dpi / 0.0254)) : 0;

        private static void CopyBottomUpRows(Bitmap bitmap, PixelFormat format, byte[] destination, int offset)
        {
            var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.ReadOnly, format);
            try
            {
                int row = checked(bitmap.Width * 4);
                for (int y = 0; y < bitmap.Height; y++)
                    Marshal.Copy(data.Scan0 + (bitmap.Height - 1 - y) * data.Stride, destination, offset + y * row, row);
            }
            finally { bitmap.UnlockBits(data); }
        }

        /// <summary>
        /// 手工拼装 CF_DIBV5 数据：124 字节 <c>BITMAPV5HEADER</c> + 32 位 BGRA 像素。
        ///
        /// 不能沿用 <see cref="ConvertBitmapToDib"/> 的 BMP 字节：GDI+ 的 BMP 编码器写的是
        /// 40 字节头 + BI_RGB，而 BI_RGB 的 32 位图按规范"高字节不使用"，接收方有权忽略 alpha，
        /// 四角就被填成黑色。只有换成 BI_BITFIELDS 并把 alpha 掩码写进头里，才是明确宣告
        /// "这一字节是 alpha"。像素本身两种头完全一致，所以直接 LockBits 取原始 BGRA 即可。
        /// </summary>
        private static byte[] ConvertBitmapToDibV5(Bitmap bitmap)
        {
            int w = bitmap.Width;
            int h = bitmap.Height;
            if (w <= 0 || h <= 0) throw new InvalidOperationException("位图尺寸为空，无法构造 DIBV5。");

            using (var converted = bitmap.PixelFormat == PixelFormat.Format32bppArgb ? null
                : bitmap.Clone(new Rectangle(0, 0, w, h), PixelFormat.Format32bppArgb))
            {
                var argb = converted ?? bitmap;
                // DIBV5 是紧凑的 32 位行；源位图可能有额外行距，不能把源 padding 写进成品。
                int stride = checked(w * 4);
                int imageSize = checked(stride * h);
                byte[] buf = new byte[checked(BitmapV5HeaderSize + imageSize)];

                WriteUInt32LittleEndian(buf, 0, (uint)BitmapV5HeaderSize);   // bV5Size
                WriteUInt32LittleEndian(buf, 4, (uint)w);                   // bV5Width
                WriteUInt32LittleEndian(buf, 8, (uint)h);                   // bV5Height（正＝自下而上）
                WriteUInt16LittleEndian(buf, 12, 1);                        // bV5Planes
                WriteUInt16LittleEndian(buf, 14, 32);                       // bV5BitCount
                WriteUInt32LittleEndian(buf, 16, (uint)BiBitfields);        // bV5Compression
                WriteUInt32LittleEndian(buf, 20, (uint)imageSize);          // bV5SizeImage
                WriteUInt32LittleEndian(buf, 40, 0x00FF0000);               // bV5RedMask
                WriteUInt32LittleEndian(buf, 44, 0x0000FF00);               // bV5GreenMask
                WriteUInt32LittleEndian(buf, 48, 0x000000FF);               // bV5BlueMask
                WriteUInt32LittleEndian(buf, 52, 0xFF000000);               // bV5AlphaMask
                WriteUInt32LittleEndian(buf, 56, 0x53524742);               // bV5CSType = LCS_sRGB
                WriteUInt32LittleEndian(buf, 108, 0x00000008);              // bV5Intent = LCS_GM_IMAGES
                // 其余字段（分辨率/调色板/端点/gamma/profile/reserved）留 0。

                // Scan0 是逻辑首行，Scan0 + y * Stride 是原图第 y 行，带符号行距也必须保留。
                // 正 bV5Height 要求成品首行是原图底行；不能把 Stride 正号当作 DIB 自下而上。
                // CF_DIB 的 BMP 编码器和 PNG 编码器各自处理行序，只有手拼的 V5 在此倒序写行。
                CopyBottomUpRows(argb, PixelFormat.Format32bppArgb, buf, BitmapV5HeaderSize);
                return buf;
            }
        }

        /// <summary>把位图编成 PNG 字节（已注册格式 "PNG" 用）。失败返回空数组，调用方据此跳过该格式。</summary>
        private static byte[] ConvertBitmapToPng(Bitmap bitmap)
        {
            try
            {
                using (MemoryStream ms = new MemoryStream())
                {
                    bitmap.Save(ms, ImageFormat.Png);
                    return ms.ToArray();
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("ClipboardService.ConvertBitmapToPng 失败，跳过 PNG 格式：" + ex.Message);
                return Array.Empty<byte>();
            }
        }

        private static void WriteUInt16LittleEndian(byte[] buf, int offset, ushort value)
        {
            buf[offset] = (byte)(value & 0xFF);
            buf[offset + 1] = (byte)((value >> 8) & 0xFF);
        }
    }
}
