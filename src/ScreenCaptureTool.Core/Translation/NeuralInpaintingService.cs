using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;
using ScreenCaptureTool.Core.Deps;
using SkiaSharp;

namespace ScreenCaptureTool.Core.Translation;

/// <summary>
/// 离线神经网络图片修复服务（内置轻量极速 MI-GAN 28MB 开箱即用；安装高精增强包 LaMa 88MB 后自动热切换）。
/// 支持 3 档短边归一化精细度（Fast 512 / Standard 1024 / Ultra 1536），
/// 确保同一内容图在 1× 与 4× 分辨率下耗时基本一致；
/// 内置鲁棒去离群纯色/渐变 2D 直出、宏观 ROI 去重、1:1 Atlas 拼图打包、边界/空间校色、局部颗粒还原与严格外羽化回贴，
/// 非文字区域 100% 保留原始高分辨率像素。
/// </summary>
public sealed class NeuralInpaintingService : IDisposable
{
    public static NeuralInpaintingService Instance { get; } = new();

    public const string ModelFileName = "inpainting_lama_2025jan.onnx";
    public const string BuiltinModelFileName = "inpainting_migan.onnx";
    public const int TileSize = 512;

    /// <summary>仅用于基准对比测试：置为 true 时跳过可选高精模型，强制走内置轻量模型。</summary>
    public static bool ForceBuiltinModelForTest { get; set; }

    private enum InpaintModelKind
    {
        Lama,
        MiGanRaw,
        MiGanPipeline,
    }

    private readonly object _syncLock = new();
    private readonly object _inferLock = new();
    private InferenceSession? _session;
    private string? _loadedModelPath;
    private string _imageInputName = "image";
    private string _maskInputName = "mask";
    private bool _singleFourChannelInput;
    private InpaintModelKind _modelKind = InpaintModelKind.Lama;
    private bool _disposed;
    private int _activeCalls;
    private int _lastIdleMinutes = 3;
    private Timer? _idleTimer;

    private NeuralInpaintingService() { }

    /// <summary>模型文件当前是否已在本地就绪（内置轻量模型或已安装高精增强包任一存在即就绪）。</summary>
    public bool IsModelAvailable => GetModelPath() != null;

    /// <summary>高精背景修复增强包是否已安装。</summary>
    public bool IsHighPrecisionInstalled => GetHighPrecisionModelPath() != null;

    /// <summary>获取可选高精背景修复模型路径；未安装返回 null。</summary>
    public static string? GetHighPrecisionModelPath()
    {
        try
        {
            string? depPath = DependencyManager.FilePath(DepIds.Inpaint, ModelFileName);
            if (!string.IsNullOrEmpty(depPath) && File.Exists(depPath))
                return depPath;

            string fallback = Path.Combine(AppSettings.SettingsDirectory, "inpaint", ModelFileName);
            if (File.Exists(fallback))
                return fallback;
        }
        catch { }
        return null;
    }

    /// <summary>获取随软件内置的默认轻量背景修复模型路径。</summary>
    public static string? GetBuiltinModelPath()
    {
        try
        {
            string baseDir = AppContext.BaseDirectory;
            string p1 = Path.Combine(baseDir, "models", BuiltinModelFileName);
            if (File.Exists(p1)) return p1;

            string p2 = Path.Combine(baseDir, "app", "models", BuiltinModelFileName);
            if (File.Exists(p2)) return p2;

            string p3 = Path.Combine(AppSettings.SettingsDirectory, "inpaint", BuiltinModelFileName);
            if (File.Exists(p3)) return p3;
        }
        catch { }
        return null;
    }

    /// <summary>获取当前生效的模型绝对路径（优先可选高精增强包，否则使用内置轻量模型）。</summary>
    public static string? GetModelPath()
    {
        if (!ForceBuiltinModelForTest)
        {
            string? hp = GetHighPrecisionModelPath();
            if (!string.IsNullOrEmpty(hp)) return hp;
        }
        return GetBuiltinModelPath();
    }

    /// <summary>卸载并释放已加载的 LaMa ONNX 会话（供卸载组件、空闲超时或退出时调用）。</summary>
    public void UnloadModels()
    {
        lock (_syncLock)
        {
            _idleTimer?.Dispose();
            _idleTimer = null;
            try { _session?.Dispose(); } catch { }
            _session = null;
            _loadedModelPath = null;
        }
    }

    /// <summary>在 OCR 开始时异步预热 LaMa 会话，将冷加载耗时与 OCR / 聚类掩膜阶段并行重叠。</summary>
    public void PrewarmAsync(int idleMinutes)
    {
        if (!IsModelAvailable || _disposed) return;
        lock (_syncLock)
        {
            if (_session != null) return;
        }
        _ = Task.Run(() =>
        {
            try
            {
                GetOrCreateSession();
                TouchIdleUnload(idleMinutes);
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"[图片修复] LaMa 预热跳过：{ex.Message}");
            }
        });
    }

    /// <summary>按用户空闲策略计划背景修复会话释放（-1 = 常驻内存不自动释放，0 = 立即释放，&gt;0 = N 分钟后无使用则释放）。</summary>
    public void TouchIdleUnload(int idleMinutes)
    {
        bool unloadNow = false;
        lock (_syncLock)
        {
            _lastIdleMinutes = idleMinutes < 0 ? -1 : Math.Clamp(idleMinutes, 0, 60);
            if (_lastIdleMinutes < 0)
            {
                _idleTimer?.Dispose();
                _idleTimer = null;
                return;
            }
            if (_activeCalls > 0) return;
            if (_lastIdleMinutes == 0)
            {
                _idleTimer?.Dispose();
                _idleTimer = null;
                unloadNow = _session != null;
            }
            else if (!_disposed && _session != null)
            {
                ArmIdleTimerLocked(_lastIdleMinutes);
            }
        }
        if (unloadNow)
        {
            UnloadModels();
            AppLogger.Info("[图片修复] 用完即释，已释放背景修复模型内存");
        }
    }

    /// <summary>更新空闲释放策略；若当前无进行中的推理，立即生效（0 在后台线程释放避免卡顿 UI）。</summary>
    public void ApplyIdlePolicyIfIdle(int idleMinutes)
    {
        bool unloadNow = false;
        lock (_syncLock)
        {
            _lastIdleMinutes = idleMinutes < 0 ? -1 : Math.Clamp(idleMinutes, 0, 60);
            if (_activeCalls > 0) return;
            if (_lastIdleMinutes < 0)
            {
                _idleTimer?.Dispose();
                _idleTimer = null;
            }
            else if (_lastIdleMinutes == 0)
            {
                _idleTimer?.Dispose();
                _idleTimer = null;
                unloadNow = _session != null;
            }
            else if (!_disposed && _session != null)
            {
                ArmIdleTimerLocked(_lastIdleMinutes);
            }
        }
        if (unloadNow)
        {
            _ = Task.Run(() =>
            {
                bool shouldUnload;
                lock (_syncLock) shouldUnload = _activeCalls == 0 && _lastIdleMinutes == 0 && _session != null;
                if (shouldUnload)
                {
                    UnloadModels();
                    AppLogger.Info("[图片修复] 已按策略释放背景修复模型内存");
                }
            });
        }
    }

    private void ArmIdleTimerLocked(int idleMinutes)
    {
        _idleTimer?.Dispose();
        _idleTimer = new Timer(_ =>
        {
            bool shouldUnload;
            lock (_syncLock) shouldUnload = _activeCalls == 0 && _lastIdleMinutes > 0 && _session != null;
            if (!shouldUnload) return;
            UnloadModels();
            AppLogger.Info("[图片修复] 空闲超时已自动卸载释放内存");
        }, null, TimeSpan.FromMinutes(idleMinutes), Timeout.InfiniteTimeSpan);
    }

    private void EnterCall()
    {
        lock (_syncLock)
        {
            _activeCalls++;
            _idleTimer?.Dispose();
            _idleTimer = null;
        }
    }

    private void ExitCall()
    {
        bool unloadNow = false;
        int armMinutes = 0;
        lock (_syncLock)
        {
            if (_activeCalls > 0) _activeCalls--;
            if (_activeCalls == 0 && _session != null && !_disposed)
            {
                if (_lastIdleMinutes == 0)
                {
                    _idleTimer?.Dispose();
                    _idleTimer = null;
                    unloadNow = true;
                }
                else if (_lastIdleMinutes > 0)
                {
                    armMinutes = _lastIdleMinutes;
                    ArmIdleTimerLocked(armMinutes);
                }
            }
        }
        if (unloadNow)
        {
            UnloadModels();
            AppLogger.Info("[图片修复] 用完即释，已释放背景修复模型内存");
        }
    }

    public void Dispose()
    {
        lock (_syncLock)
        {
            if (_disposed) return;
            _disposed = true;
            _idleTimer?.Dispose();
            _idleTimer = null;
            try { _session?.Dispose(); } catch { }
            _session = null;
            _loadedModelPath = null;
        }
    }

    private InferenceSession GetOrCreateSession()
    {
        string path = GetModelPath() ?? throw new InvalidOperationException("图片修复模型未就绪（组件尚未下载）");
        lock (_syncLock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(NeuralInpaintingService));
            if (_session != null && string.Equals(_loadedModelPath, path, StringComparison.OrdinalIgnoreCase))
                return _session;

            try { _session?.Dispose(); } catch { }
            _session = null;

            var sw = Stopwatch.StartNew();
            // 内存带宽受限型任务：6 线程即可吃满双通道 DDR，避免超订 8 线程与 OCR / 本地翻译争抢 P 核
            int threads = Math.Clamp(Environment.ProcessorCount / 2, 4, 6);
            bool cacheHit = false;
            InferenceSession? session = null;

            var fi = new FileInfo(path);
            bool isLamaFile = string.Equals(fi.Name, ModelFileName, StringComparison.OrdinalIgnoreCase);
            string cachePrefix = isLamaFile ? "lama_opt_cpu" : "migan_opt_cpu";
            string cacheDir = Path.Combine(AppSettings.SettingsDirectory, "cache");
            string cachePath = Path.Combine(cacheDir, $"{cachePrefix}_{fi.Length}_{fi.LastWriteTimeUtc.Ticks}.onnx");

            if (File.Exists(cachePath) && new FileInfo(cachePath).Length > 10 * 1024 * 1024)
            {
                try
                {
                    var cachedOpt = new SessionOptions
                    {
                        IntraOpNumThreads = threads,
                        InterOpNumThreads = 1,
                        GraphOptimizationLevel = GraphOptimizationLevel.ORT_DISABLE_ALL,
                        EnableCpuMemArena = true,
                        EnableMemoryPattern = true,
                        LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
                    };
                    cachedOpt.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
                    cachedOpt.AddSessionConfigEntry("session.inter_op.allow_spinning", "0");
                    session = new InferenceSession(cachePath, cachedOpt);
                    cacheHit = true;
                }
                catch
                {
                    try { File.Delete(cachePath); } catch { }
                    session = null;
                }
            }

            if (session == null)
            {
                try { Directory.CreateDirectory(cacheDir); } catch { }
                string tmpCache = cachePath + ".tmp";
                var options = new SessionOptions
                {
                    IntraOpNumThreads = threads,
                    InterOpNumThreads = 1,
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                    EnableCpuMemArena = true,
                    EnableMemoryPattern = true,
                    LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
                };
                options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
                options.AddSessionConfigEntry("session.inter_op.allow_spinning", "0");
                if (Directory.Exists(cacheDir))
                {
                    try { if (File.Exists(tmpCache)) File.Delete(tmpCache); } catch { }
                    options.OptimizedModelFilePath = tmpCache;
                }
                session = new InferenceSession(path, options);
                try
                {
                    if (File.Exists(tmpCache) && new FileInfo(tmpCache).Length > 10 * 1024 * 1024)
                    {
                        File.Move(tmpCache, cachePath, overwrite: true);
                    }
                    else if (File.Exists(tmpCache))
                    {
                        File.Delete(tmpCache);
                    }
                }
                catch { }
            }

            var keys = session.InputMetadata.Keys.ToList();
            _singleFourChannelInput = false;
            _modelKind = InpaintModelKind.Lama;

            if (keys.Count == 1)
            {
                _imageInputName = keys[0];
                _maskInputName = keys[0];
                var meta0 = session.InputMetadata[_imageInputName];
                if (meta0.Dimensions.Length == 4 && meta0.Dimensions[1] == 4)
                {
                    _singleFourChannelInput = true;
                    _modelKind = InpaintModelKind.MiGanRaw;
                }
            }
            else
            {
                _imageInputName = keys.FirstOrDefault(k =>
                    k.Contains("img", StringComparison.OrdinalIgnoreCase) ||
                    k.Contains("image", StringComparison.OrdinalIgnoreCase)) ?? keys[0];
                _maskInputName = keys.FirstOrDefault(k =>
                    k.Contains("mask", StringComparison.OrdinalIgnoreCase)) ?? keys[1];

                var imgMeta = session.InputMetadata[_imageInputName];
                if (imgMeta.ElementType == typeof(byte))
                    _modelKind = InpaintModelKind.MiGanPipeline;
                else if (fi.Name.Contains("migan", StringComparison.OrdinalIgnoreCase))
                    _modelKind = InpaintModelKind.MiGanRaw;
            }

            _session = session;
            _loadedModelPath = path;
            sw.Stop();
            AppLogger.Info($"[图片修复] 会话就绪 模型={_modelKind}({fi.Name}) 后端=CPU 缓存={(cacheHit ? "命中" : "新建")} 线程={threads} 耗时={sw.ElapsedMilliseconds}ms");
            return session;
        }
    }

    /// <summary>将 GDI+ Bitmap 转为预乘 BGRA32 SKBitmap（供流式图片翻译复用）。</summary>
    public static SKBitmap CreateSkBitmapFromGdi(Bitmap sourceBitmap) => BitmapToPremulSkBitmap(sourceBitmap);

    /// <summary>
    /// 极速构建流式预览用「粗涂底图」：纯色/渐变块先走 Stage A 2D 平面直出（最终品质），
    /// 若仍有复杂背景块则仅用 512px 归一化 OpenCV Telea 快速填底（约 5–15ms），
    /// 非掩膜区 100% 保留原图清晰像素。若 <paramref name="allBlocksSmooth"/> 为 true，
    /// 返回的位图已达最终品质，调用方可完全跳过神经网络精修推理。
    /// </summary>
    public unsafe SKBitmap BuildCoarseBaseBitmap(Bitmap sourceBitmap, byte[] fullMask, IReadOnlyList<Rectangle> maskBoxes,
        out bool allBlocksSmooth)
    {
        if (sourceBitmap == null) throw new ArgumentNullException(nameof(sourceBitmap));
        int w = sourceBitmap.Width;
        int h = sourceBitmap.Height;
        var result = BitmapToPremulSkBitmap(sourceBitmap);
        if (maskBoxes == null || maskBoxes.Count == 0 || fullMask.Length != w * h)
        {
            allBlocksSmooth = true;
            return result;
        }

        try
        {
            using var nativeBgr = BitmapToBgrMat(sourceBitmap);
            using var nativeMask = new Mat(h, w, MatType.CV_8UC1);
            Marshal.Copy(fullMask, 0, nativeMask.Data, fullMask.Length);

            const int coarseCap = 512;
            int shortSide = Math.Min(w, h);
            double workScale = shortSide > coarseCap ? (double)coarseCap / shortSide : 1.0;
            bool needScale = workScale < 0.999;

            int workW = needScale ? Math.Max(16, (int)Math.Round(w * workScale)) : w;
            int workH = needScale ? Math.Max(16, (int)Math.Round(h * workScale)) : h;

            using var origWorkBgr = needScale ? new Mat() : nativeBgr.Clone();
            using var workMask = needScale ? new Mat() : nativeMask.Clone();
            if (needScale)
            {
                Cv2.Resize(nativeBgr, origWorkBgr, new OpenCvSharp.Size(workW, workH), 0, 0, InterpolationFlags.Area);
                Cv2.Resize(nativeMask, workMask, new OpenCvSharp.Size(workW, workH), 0, 0, InterpolationFlags.Nearest);
                if (workScale < 0.5)
                {
                    using var k3 = Cv2.GetStructuringElement(MorphShapes.Ellipse, new OpenCvSharp.Size(3, 3));
                    Cv2.Dilate(workMask, workMask, k3);
                }
            }

            var workBounds = new Rectangle(0, 0, workW, workH);
            var workBoxes = new List<Rectangle>(maskBoxes.Count);
            foreach (var raw in maskBoxes)
            {
                var scaled = needScale
                    ? new Rectangle(
                        (int)Math.Floor(raw.X * workScale),
                        (int)Math.Floor(raw.Y * workScale),
                        Math.Max(1, (int)Math.Ceiling(raw.Width * workScale)),
                        Math.Max(1, (int)Math.Ceiling(raw.Height * workScale)))
                    : raw;
                var clipped = Rectangle.Intersect(scaled, workBounds);
                if (clipped.Width > 0 && clipped.Height > 0)
                    workBoxes.Add(clipped);
            }
            if (workBoxes.Count == 0)
            {
                allBlocksSmooth = true;
                return result;
            }

            using var workResult = origWorkBgr.Clone();
            using var workSrc = origWorkBgr.Clone();
            using var remMask = workMask.Clone();

            int remainingCount = 0;
            foreach (var box in workBoxes)
            {
                if (!TryFillSmoothBackground(workResult, workSrc, remMask, box, isLightweightModel: true))
                    remainingCount++;
            }

            allBlocksSmooth = remainingCount == 0 || Cv2.CountNonZero(remMask) == 0;

            Mat finalWork;
            if (allBlocksSmooth)
            {
                // 全图均为纯色/平滑渐变：直接按原图分辨率执行 Stage A 直出，免去后续神经网络精修
                using var hiResult = nativeBgr.Clone();
                using var hiSrc = nativeBgr.Clone();
                using var hiMask = nativeMask.Clone();
                bool hiAllSmooth = true;
                foreach (var box in maskBoxes)
                {
                    var clipped = Rectangle.Intersect(box, new Rectangle(0, 0, w, h));
                    if (clipped.Width <= 0 || clipped.Height <= 0) continue;
                    if (!TryFillSmoothBackground(hiResult, hiSrc, hiMask, clipped, isLightweightModel: true))
                    {
                        hiAllSmooth = false;
                        break;
                    }
                }
                if (hiAllSmooth && Cv2.CountNonZero(hiMask) == 0)
                {
                    CompositeMatOntoSkBitmap(result, hiResult, nativeMask, kSize: 5, sigma: 1.3);
                    result.NotifyPixelsChanged();
                    return result;
                }
                allBlocksSmooth = false;
            }

            using (var teleaOut = new Mat())
            {
                Cv2.Inpaint(workSrc, remMask, teleaOut, 3.0, InpaintMethod.Telea);
                // 仅将未通过 Stage A 的区域覆盖进 workResult，已直出的纯色/渐变区保持零模糊锐利
                teleaOut.CopyTo(workResult, remMask);
            }
            finalWork = needScale ? new Mat() : workResult.Clone();
            using (finalWork)
            {
                if (needScale)
                    Cv2.Resize(workResult, finalWork, new OpenCvSharp.Size(w, h), 0, 0, InterpolationFlags.Linear);
                CompositeMatOntoSkBitmap(result, finalWork, nativeMask, kSize: 5, sigma: 1.3);
            }
            result.NotifyPixelsChanged();
            return result;
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[图片修复] 粗涂底图降级为原图：{ex.Message}");
            allBlocksSmooth = false;
            return result;
        }
    }

    private static unsafe void CompositeMatOntoSkBitmap(SKBitmap target, Mat nativeOutBgr, Mat nativeMask, int kSize, double sigma)
    {
        int w = target.Width, h = target.Height;
        using var featherMask = new Mat();
        Cv2.GaussianBlur(nativeMask, featherMask, new OpenCvSharp.Size(kSize, kSize), sigma);

        byte* inpaintBase = (byte*)nativeOutBgr.DataPointer;
        int inpaintStep = (int)nativeOutBgr.Step();
        byte* rawMaskBase = (byte*)nativeMask.DataPointer;
        int rawMaskStep = (int)nativeMask.Step();
        byte* alphaBase = (byte*)featherMask.DataPointer;
        int alphaStep = (int)featherMask.Step();
        byte* outBase = (byte*)target.GetPixels();
        int dstStride = target.RowBytes;

        for (int y = 0; y < h; y++)
        {
            byte* ipRow = inpaintBase + (long)y * inpaintStep;
            byte* rmRow = rawMaskBase + (long)y * rawMaskStep;
            byte* aRow = alphaBase + (long)y * alphaStep;
            byte* dstRow = outBase + (long)y * dstStride;

            for (int x = 0; x < w; x++)
            {
                byte rawA = rmRow[x];
                byte softA = aRow[x];
                if (rawA == 0 && softA == 0) continue;

                float alpha = rawA > 127 ? 1.0f : softA / 255.0f;
                int px = x * 4;
                byte dstA = dstRow[px + 3];
                if (dstA == 0) continue;

                float inv = 1.0f - alpha;
                byte nb = ipRow[x * 3 + 0];
                byte ng = ipRow[x * 3 + 1];
                byte nr = ipRow[x * 3 + 2];

                if (dstA < 255)
                {
                    float af = dstA / 255.0f;
                    dstRow[px + 0] = (byte)Math.Clamp(dstRow[px + 0] * inv + nb * af * alpha, 0f, 255f);
                    dstRow[px + 1] = (byte)Math.Clamp(dstRow[px + 1] * inv + ng * af * alpha, 0f, 255f);
                    dstRow[px + 2] = (byte)Math.Clamp(dstRow[px + 2] * inv + nr * af * alpha, 0f, 255f);
                }
                else
                {
                    dstRow[px + 0] = (byte)Math.Clamp(dstRow[px + 0] * inv + nb * alpha, 0f, 255f);
                    dstRow[px + 1] = (byte)Math.Clamp(dstRow[px + 1] * inv + ng * alpha, 0f, 255f);
                    dstRow[px + 2] = (byte)Math.Clamp(dstRow[px + 2] * inv + nr * alpha, 0f, 255f);
                }
            }
        }
    }

    /// <summary>
    /// 基于预读 <c>int[]</c> ARGB 像素执行短边归一化背景修复（无 GDI+ 锁竞争，可与 OCR REC 跨线程并行），
    /// 返回与原图同尺寸的 <c>CV_8UC3</c> BGR <see cref="Mat"/>（由调用方释放）；若无待修复框则返回 <c>null</c>。
    /// </summary>
    public unsafe Mat? InpaintToNativeBgr(
        int[] pixels, int w, int h, byte[] fullMask, IReadOnlyList<Rectangle> maskBoxes,
        InpaintQuality quality = InpaintQuality.Standard, CancellationToken ct = default)
    {
        if (pixels == null) throw new ArgumentNullException(nameof(pixels));
        if (fullMask.Length != w * h)
            throw new ArgumentException("掩膜尺寸与原图不匹配。", nameof(fullMask));
        if (maskBoxes == null || maskBoxes.Count == 0)
            return null;

        EnterCall();
        var sw = Stopwatch.StartNew();
        try
        {
            using var nativeBgr = PixelsToBgrMat(pixels, w, h);
            using var nativeMask = new Mat(h, w, MatType.CV_8UC1);
            Marshal.Copy(fullMask, 0, nativeMask.Data, fullMask.Length);

            // 1. 短边归一化工作画布（保证同一内容 1× 与 4× 耗时基本一致，且不压扁竖长图）
            int workShortCap = quality switch
            {
                InpaintQuality.Fast => 512,
                InpaintQuality.Ultra => 1536,
                _ => 1024,
            };
            int shortSide = Math.Min(w, h);
            double workScale = shortSide > workShortCap ? (double)workShortCap / shortSide : 1.0;
            bool needScale = workScale < 0.999;

            int workW = needScale ? Math.Max(16, (int)Math.Round(w * workScale)) : w;
            int workH = needScale ? Math.Max(16, (int)Math.Round(h * workScale)) : h;

            using var origWorkBgr = needScale ? new Mat() : nativeBgr.Clone();
            using var workMask = needScale ? new Mat() : nativeMask.Clone();
            if (needScale)
            {
                Cv2.Resize(nativeBgr, origWorkBgr, new OpenCvSharp.Size(workW, workH), 0, 0, InterpolationFlags.Area);
                Cv2.Resize(nativeMask, workMask, new OpenCvSharp.Size(workW, workH), 0, 0, InterpolationFlags.Nearest);
                if (workScale < 0.5)
                {
                    using var k3 = Cv2.GetStructuringElement(MorphShapes.Ellipse, new OpenCvSharp.Size(3, 3));
                    Cv2.Dilate(workMask, workMask, k3);
                }
            }

            var workBounds = new Rectangle(0, 0, workW, workH);
            var workBoxes = new List<Rectangle>(maskBoxes.Count);
            foreach (var raw in maskBoxes)
            {
                var scaled = needScale
                    ? new Rectangle(
                        (int)Math.Floor(raw.X * workScale),
                        (int)Math.Floor(raw.Y * workScale),
                        Math.Max(1, (int)Math.Ceiling(raw.Width * workScale)),
                        Math.Max(1, (int)Math.Ceiling(raw.Height * workScale)))
                    : raw;
                var clipped = Rectangle.Intersect(scaled, workBounds);
                if (clipped.Width > 0 && clipped.Height > 0)
                    workBoxes.Add(clipped);
            }
            if (workBoxes.Count == 0)
                return null;

            using var workResult = origWorkBgr.Clone();
            using var workSrc = origWorkBgr.Clone();
            using var lamaMask = workMask.Clone();

            // 2. Stage A：纯色/极平滑底面 2D 线性渐变直出（< 3ms，零脑补杂纹；轻量模型启用鲁棒去离群扩大纯色覆盖）
            bool isLightweight = ForceBuiltinModelForTest || !IsHighPrecisionInstalled;
            int smoothCount = 0;
            var remainingBoxes = new List<Rectangle>(workBoxes.Count);
            foreach (var box in workBoxes)
            {
                ct.ThrowIfCancellationRequested();
                if (TryFillSmoothBackground(workResult, workSrc, lamaMask, box, isLightweight))
                    smoothCount++;
                else
                    remainingBoxes.Add(box);
            }

            // 3. Stage B：自适应多尺度推理（仅在仍有非纯色区域时加载/调用会话）
            int macroCount = 0, atlasCount = 0;
            bool hasLama = remainingBoxes.Count > 0 && Cv2.CountNonZero(lamaMask) > 0;
            if (hasLama)
            {
                var session = GetOrCreateSession();
                isLightweight = _modelKind != InpaintModelKind.Lama;
                if (quality == InpaintQuality.Fast || (workW <= 768 && workH <= 768))
                {
                    ct.ThrowIfCancellationRequested();
                    var fullRoi = new Rect(0, 0, workW, workH);
                    using var macroOut = RunMacroPass(session, workSrc, lamaMask, fullRoi);
                    PasteMembersOnly(workResult, macroOut, lamaMask, fullRoi, remainingBoxes);
                    macroCount = 1;
                }
                else
                {
                    (macroCount, atlasCount) = RunAdaptiveMultiScale(session, workSrc, lamaMask, workResult, remainingBoxes, ct);
                }
            }

            // 4. Stage C：按档位执行空间校色、轻量模型颗粒锐度补偿、真实背景纹理移植（仅精修）与颗粒质感还原
            Mat finalWork;
            if (quality == InpaintQuality.Standard)
            {
                if (hasLama)
                {
                    using var colorMatched = ApplySpatialBoundaryColorMatchFast(origWorkBgr, workResult, lamaMask, workMask, 32.0 * workScale, 14f);
                    if (isLightweight)
                    {
                        using var clamped = ApplySoftGamutClampFast(origWorkBgr, colorMatched, lamaMask, workMask);
                        using var textured = ApplyRealTextureTransferFast(origWorkBgr, clamped, lamaMask, workMask, minTexStd: 1.8f);
                        finalWork = ApplyLocalGrainTransferFast(origWorkBgr, textured, lamaMask, workMask);
                    }
                    else
                    {
                        finalWork = colorMatched.Clone();
                    }
                }
                else
                {
                    finalWork = workResult.Clone();
                }
            }
            else if (quality == InpaintQuality.Ultra)
            {
                using var stageCBase = hasLama
                    ? ApplySpatialBoundaryColorMatchFast(origWorkBgr, workResult, lamaMask, workMask, 40.0 * workScale, 16f)
                    : workResult.Clone();
                using var textured = ApplyRealTextureTransferFast(origWorkBgr, stageCBase, workMask, workMask);
                finalWork = ApplyLocalGrainTransferFast(origWorkBgr, textured, workMask, workMask);
            }
            else
            {
                finalWork = workResult.Clone();
            }

            Mat nativeOut;
            using (finalWork)
            {
                nativeOut = needScale ? new Mat() : finalWork.Clone();
                if (needScale)
                    Cv2.Resize(finalWork, nativeOut, new OpenCvSharp.Size(w, h), 0, 0, InterpolationFlags.Cubic);
            }

            sw.Stop();
            AppLogger.Info($"[图片修复] 完成 档位={quality} 尺寸={w}x{h} 工作={workW}x{workH} Smooth={smoothCount} Macro={macroCount} Atlas={atlasCount} 耗时={sw.ElapsedMilliseconds}ms");
            return nativeOut;
        }
        finally
        {
            ExitCall();
        }
    }

    /// <summary>
    /// Stage D：将已修复的原生 BGR 背景按 <paramref name="finalFullMask"/> 外羽化合成为预乘 BGRA32 SKBitmap。
    /// 掩膜为 0 的区域（如 REC 后确认跳过保留的中文、网址、电话等）100% 原样保留原图像素。
    /// </summary>
    public unsafe SKBitmap CompositeNativeBgrToSkBitmap(
        int[] pixels, int w, int h, Mat? repairedNativeBgr, byte[] finalFullMask,
        InpaintQuality quality = InpaintQuality.Standard)
    {
        var result = PixelsToPremulSkBitmap(pixels, w, h);
        if (repairedNativeBgr == null || repairedNativeBgr.Empty() || finalFullMask.Length != w * h)
            return result;

        using var nativeMask = new Mat(h, w, MatType.CV_8UC1);
        Marshal.Copy(finalFullMask, 0, nativeMask.Data, finalFullMask.Length);

        int kSize = quality switch
        {
            InpaintQuality.Fast => 3,
            InpaintQuality.Ultra => 7,
            _ => 5,
        };
        double sigma = quality switch
        {
            InpaintQuality.Fast => 0.9,
            InpaintQuality.Ultra => 1.8,
            _ => 1.3,
        };
        CompositeMatOntoSkBitmap(result, repairedNativeBgr, nativeMask, kSize, sigma);
        result.NotifyPixelsChanged();
        return result;
    }

    /// <summary>
    /// 按指定 <paramref name="quality"/> 档位执行短边归一化背景修复，
    /// 返回与原图同尺寸的 <see cref="SKBitmap"/>（非掩膜区域逐像素原样保留）。
    /// </summary>
    public unsafe SKBitmap InpaintToSkBitmap(Bitmap sourceBitmap, byte[] fullMask, IReadOnlyList<Rectangle> maskBoxes,
        InpaintQuality quality = InpaintQuality.Standard, CancellationToken ct = default)
    {
        if (sourceBitmap == null) throw new ArgumentNullException(nameof(sourceBitmap));
        int w = sourceBitmap.Width;
        int h = sourceBitmap.Height;
        if (fullMask.Length != w * h)
            throw new ArgumentException("掩膜尺寸与原图不匹配。", nameof(fullMask));
        if (maskBoxes == null || maskBoxes.Count == 0)
            return BitmapToPremulSkBitmap(sourceBitmap);

        int[] pixels = ReadBitmapPixels(sourceBitmap);
        using var nativeOut = InpaintToNativeBgr(pixels, w, h, fullMask, maskBoxes, quality, ct);
        return CompositeNativeBgrToSkBitmap(pixels, w, h, nativeOut, fullMask, quality);
    }

    /// <summary>局部背景消除补丁结果（坐标为源图坐标系，像素为直通 BGRA32）。</summary>
    public sealed record InpaintPatchResult(
        Rectangle PatchRectInSource,
        int Width,
        int Height,
        byte[] PatchBgra);

    /// <summary>
    /// 对局部 ROI 位图执行背景修复（自动复用 Stage A 纯色渐变直出与 Stage B LaMa 归一化），
    /// 返回紧密裁剪且带柔和外羽化 Alpha 通道的 BGRA32 补丁。
    /// </summary>
    public unsafe InpaintPatchResult InpaintLocalRoi(
        Bitmap compositedRoi,
        Rectangle roiInSource,
        byte[] roiMask,
        Rectangle maskRectInRoi,
        InpaintQuality quality = InpaintQuality.Standard,
        CancellationToken ct = default,
        int edgeSoftness = 35)
    {
        if (compositedRoi == null) throw new ArgumentNullException(nameof(compositedRoi));
        int roiW = compositedRoi.Width;
        int roiH = compositedRoi.Height;
        if (roiMask.Length != roiW * roiH)
            throw new ArgumentException("ROI 掩膜尺寸与位图不匹配。", nameof(roiMask));

        var roiBounds = new Rectangle(0, 0, roiW, roiH);
        var clippedMaskBox = Rectangle.Intersect(maskRectInRoi, roiBounds);
        if (clippedMaskBox.Width <= 0 || clippedMaskBox.Height <= 0)
            throw new ArgumentException("ROI 掩膜区域为空。", nameof(maskRectInRoi));

        EnterCall();
        try
        {
        float s = Math.Clamp(edgeSoftness, 0, 100) / 100f;
        int expandR = (int)MathF.Round(s * 12f);

        byte[] inpaintMask;
        Rectangle expandedMaskBox;
        if (expandR > 0)
        {
            using var rawMat = new Mat(roiH, roiW, MatType.CV_8UC1);
            Marshal.Copy(roiMask, 0, rawMat.Data, roiMask.Length);
            int kSize = 2 * expandR + 1;
            using var kDil = Cv2.GetStructuringElement(MorphShapes.Ellipse, new OpenCvSharp.Size(kSize, kSize));
            using var dilMat = new Mat();
            Cv2.Dilate(rawMat, dilMat, kDil);
            inpaintMask = new byte[roiW * roiH];
            if (dilMat.IsContinuous())
                Marshal.Copy(dilMat.Data, inpaintMask, 0, inpaintMask.Length);
            else
            {
                using var cont = dilMat.Clone();
                Marshal.Copy(cont.Data, inpaintMask, 0, inpaintMask.Length);
            }
            expandedMaskBox = Rectangle.Intersect(Rectangle.Inflate(clippedMaskBox, expandR, expandR), roiBounds);
        }
        else
        {
            inpaintMask = roiMask;
            expandedMaskBox = clippedMaskBox;
        }

        using SKBitmap repaired = InpaintToSkBitmap(compositedRoi, inpaintMask, new[] { expandedMaskBox }, quality, ct);
        ct.ThrowIfCancellationRequested();

        int pad = 4 + expandR;
        var patchInRoi = Rectangle.Intersect(Rectangle.Inflate(clippedMaskBox, pad, pad), roiBounds);
        int pw = patchInRoi.Width;
        int ph = patchInRoi.Height;

        using var subMask = new Mat(ph, pw, MatType.CV_8UC1);
        byte* subPtr = (byte*)subMask.DataPointer;
        int subStep = (int)subMask.Step();
        for (int y = 0; y < ph; y++)
        {
            int sy = patchInRoi.Y + y;
            int srcRow = sy * roiW + patchInRoi.X;
            byte* dstRow = subPtr + (long)y * subStep;
            for (int x = 0; x < pw; x++)
                dstRow[x] = inpaintMask[srcRow + x];
        }

        // 复制边界后做距离变换，确保贴近屏幕边缘的涂抹依然保持 100% 不透明，不会在图边淡出
        const int borderPad = 24;
        using var paddedMask = new Mat();
        Cv2.CopyMakeBorder(subMask, paddedMask, borderPad, borderPad, borderPad, borderPad, BorderTypes.Replicate);
        using var distFull = new Mat();
        Cv2.DistanceTransform(paddedMask, distFull, DistanceTypes.L2, DistanceTransformMasks.Mask5);
        using var distMat = new Mat(distFull, new Rect(borderPad, borderPad, pw, ph));

        float transW = s <= 0.001f ? 1.8f : (2.0f + s * 18.0f);

        byte[] patchBgra = new byte[pw * ph * 4];
        byte* skBase = (byte*)repaired.GetPixels();
        int skStride = repaired.RowBytes;
        float* distPtr = (float*)distMat.DataPointer;
        int distStep = (int)(distMat.Step() / sizeof(float));

        for (int y = 0; y < ph; y++)
        {
            byte* skRow = skBase + (long)(patchInRoi.Y + y) * skStride;
            float* dRow = distPtr + (long)y * distStep;
            int dstRow = y * pw * 4;
            for (int x = 0; x < pw; x++)
            {
                float d = dRow[x];
                if (d <= 0f) continue;

                float t = Math.Clamp(d / transW, 0f, 1f);
                float smooth = t * t * (3f - 2f * t);
                byte a = (byte)Math.Clamp((int)MathF.Round(smooth * 255f), 0, 255);
                if (a == 0) continue;

                int skPx = (patchInRoi.X + x) * 4;
                byte sa = skRow[skPx + 3];
                byte b = skRow[skPx + 0];
                byte g = skRow[skPx + 1];
                byte r = skRow[skPx + 2];
                // SKBitmap 为预乘 BGRA；还原直通色彩供后续通用 Alpha 混合
                if (sa > 0 && sa < 255)
                {
                    b = (byte)Math.Clamp(b * 255 / sa, 0, 255);
                    g = (byte)Math.Clamp(g * 255 / sa, 0, 255);
                    r = (byte)Math.Clamp(r * 255 / sa, 0, 255);
                }
                int dstPx = dstRow + x * 4;
                patchBgra[dstPx + 0] = b;
                patchBgra[dstPx + 1] = g;
                patchBgra[dstPx + 2] = r;
                patchBgra[dstPx + 3] = a;
            }
        }

        var patchInSource = new Rectangle(roiInSource.X + patchInRoi.X, roiInSource.Y + patchInRoi.Y, pw, ph);
        return new InpaintPatchResult(patchInSource, pw, ph, patchBgra);
        }
        finally
        {
            ExitCall();
        }
    }

    private sealed record AtlasPlacement(Rectangle SrcRect, int AtlasX, int AtlasY, List<Rectangle> Members);

    private (int MacroCount, int AtlasCount) RunAdaptiveMultiScale(
        InferenceSession session, Mat workSrc, Mat lamaMask, Mat workResult, List<Rectangle> remainingBoxes, CancellationToken ct)
    {
        int w = workSrc.Cols, h = workSrc.Rows;
        var bounds = new Rectangle(0, 0, w, h);

        // 1. 语义空间聚类（间距 <= 20/24px）
        var clusters = new List<(Rectangle Rect, List<Rectangle> Members)>(remainingBoxes.Count);
        foreach (var r in remainingBoxes)
            clusters.Add((r, new List<Rectangle> { r }));

        bool merged = true;
        while (merged && clusters.Count > 1)
        {
            merged = false;
            for (int i = 0; i < clusters.Count; i++)
            {
                for (int j = i + 1; j < clusters.Count; j++)
                {
                    var expI = Rectangle.Inflate(clusters[i].Rect, 20, 24);
                    if (expI.IntersectsWith(clusters[j].Rect))
                    {
                        var u = Rectangle.Union(clusters[i].Rect, clusters[j].Rect);
                        clusters[i].Members.AddRange(clusters[j].Members);
                        clusters[i] = (u, clusters[i].Members);
                        clusters.RemoveAt(j);
                        merged = true;
                        break;
                    }
                }
                if (merged) break;
            }
        }

        // 2. 分流：巨型块走去重宏观上下文；中小块走 1:1 Atlas 拼图打包
        var macroByRoi = new Dictionary<Rect, List<Rectangle>>();
        var localPatches = new List<(Rectangle Crop, List<Rectangle> Members)>();

        foreach (var c in clusters)
        {
            if (c.Rect.Width > 420 || c.Rect.Height > 160)
            {
                var roi = ComputeMacroRoi(c.Rect, w, h, 2.2f);
                if (!macroByRoi.TryGetValue(roi, out var list))
                    macroByRoi[roi] = list = new List<Rectangle>();
                list.AddRange(c.Members);
            }
            else
            {
                const int ctxPad = 28;
                var crop = Rectangle.Intersect(Rectangle.Inflate(c.Rect, ctxPad, ctxPad), bounds);
                if (crop.Width <= 496 && crop.Height <= 496)
                {
                    localPatches.Add((crop, c.Members));
                }
                else
                {
                    var roi = ComputeMacroRoi(crop, w, h, 1.4f);
                    if (!macroByRoi.TryGetValue(roi, out var list))
                        macroByRoi[roi] = list = new List<Rectangle>();
                    list.AddRange(c.Members);
                }
            }
        }

        int macroCount = 0;
        foreach (var (roi, members) in macroByRoi)
        {
            ct.ThrowIfCancellationRequested();
            using var outRoi = RunMacroPass(session, workSrc, lamaMask, roi);
            PasteMembersOnly(workResult, outRoi, lamaMask, roi, members);
            macroCount++;
        }

        // 3. Shelf-pack 分散小块进共享 512×512 Atlas 画布
        int atlasCount = 0;
        if (localPatches.Count > 0)
        {
            localPatches.Sort((a, b) => b.Crop.Height.CompareTo(a.Crop.Height));
            const int gutter = 6;
            var bins = new List<List<AtlasPlacement>>();
            var curBin = new List<AtlasPlacement>();
            int curX = 0, curY = 0, shelfH = 0;

            foreach (var (crop, members) in localPatches)
            {
                if (curX > 0 && curX + crop.Width > TileSize)
                {
                    curX = 0;
                    curY += shelfH + gutter;
                    shelfH = 0;
                }
                if (curY + crop.Height > TileSize && curBin.Count > 0)
                {
                    bins.Add(curBin);
                    curBin = new List<AtlasPlacement>();
                    curX = 0; curY = 0; shelfH = 0;
                }
                curBin.Add(new AtlasPlacement(crop, curX, curY, members));
                curX += crop.Width + gutter;
                if (crop.Height > shelfH) shelfH = crop.Height;
            }
            if (curBin.Count > 0) bins.Add(curBin);

            foreach (var bin in bins)
            {
                ct.ThrowIfCancellationRequested();
                using var atlasImg = new Mat(TileSize, TileSize, MatType.CV_8UC3, new Scalar(128, 128, 128));
                using var atlasMsk = new Mat(TileSize, TileSize, MatType.CV_8UC1, Scalar.Black);
                foreach (var p in bin)
                {
                    var srcRoi = new Rect(p.SrcRect.X, p.SrcRect.Y, p.SrcRect.Width, p.SrcRect.Height);
                    var dstRoi = new Rect(p.AtlasX, p.AtlasY, p.SrcRect.Width, p.SrcRect.Height);
                    using (var si = new Mat(workSrc, srcRoi))
                    using (var di = new Mat(atlasImg, dstRoi))
                        si.CopyTo(di);
                    using (var sm = new Mat(lamaMask, srcRoi))
                    using (var dm = new Mat(atlasMsk, dstRoi))
                        sm.CopyTo(dm);
                }
                using var out512 = RunLamaTile(session, atlasImg, atlasMsk);
                foreach (var p in bin)
                {
                    var aRoi = new Rect(p.AtlasX, p.AtlasY, p.SrcRect.Width, p.SrcRect.Height);
                    var sRoi = new Rect(p.SrcRect.X, p.SrcRect.Y, p.SrcRect.Width, p.SrcRect.Height);
                    using var patchOut = new Mat(out512, aRoi);
                    PasteMembersOnly(workResult, patchOut, lamaMask, sRoi, p.Members);
                }
                atlasCount++;
            }
        }

        return (macroCount, atlasCount);
    }

    private static Rect ComputeMacroRoi(Rectangle rect, int w, int h, float factor)
    {
        int span = (int)(Math.Max(rect.Width, rect.Height) * factor);
        if (span >= Math.Min(w, h) * 0.75f)
            return new Rect(0, 0, w, h);
        int cx = rect.X + rect.Width / 2;
        int cy = rect.Y + rect.Height / 2;
        int x0 = Math.Clamp(cx - span / 2, 0, Math.Max(0, w - span));
        int y0 = Math.Clamp(cy - span / 2, 0, Math.Max(0, h - span));
        return new Rect(x0, y0, Math.Min(span, w - x0), Math.Min(span, h - y0));
    }

    private Mat RunMacroPass(InferenceSession session, Mat workSrc, Mat lamaMask, Rect roi)
    {
        using var srcRoi = new Mat(workSrc, roi);
        using var mskRoi = new Mat(lamaMask, roi);
        float scale = (float)TileSize / Math.Max(roi.Width, roi.Height);

        using var img512 = new Mat();
        using var msk512 = new Mat();
        Cv2.Resize(srcRoi, img512, new OpenCvSharp.Size(TileSize, TileSize), 0, 0, InterpolationFlags.Area);
        Cv2.Resize(mskRoi, msk512, new OpenCvSharp.Size(TileSize, TileSize), 0, 0, InterpolationFlags.Nearest);
        if (scale < 0.5f)
        {
            using var k3 = Cv2.GetStructuringElement(MorphShapes.Ellipse, new OpenCvSharp.Size(3, 3));
            Cv2.Dilate(msk512, msk512, k3);
        }
        using var out512 = RunLamaTile(session, img512, msk512);
        var outFull = new Mat();
        Cv2.Resize(out512, outFull, new OpenCvSharp.Size(roi.Width, roi.Height), 0, 0, InterpolationFlags.Cubic);
        return outFull;
    }

    private static unsafe void PasteMembersOnly(Mat dstBgr, Mat srcRoiOut, Mat fullMask, Rect roi, List<Rectangle> members)
    {
        using var own = new Mat(roi.Height, roi.Width, MatType.CV_8UC1, Scalar.Black);
        foreach (var m in members)
        {
            int mx0 = Math.Clamp(m.Left - 1 - roi.X, 0, roi.Width - 1);
            int my0 = Math.Clamp(m.Top - 1 - roi.Y, 0, roi.Height - 1);
            int mx1 = Math.Clamp(m.Right + 1 - roi.X, mx0, roi.Width);
            int my1 = Math.Clamp(m.Bottom + 1 - roi.Y, my0, roi.Height);
            if (mx1 > mx0 && my1 > my0)
                Cv2.Rectangle(own, new Rect(mx0, my0, mx1 - mx0, my1 - my0), Scalar.White, -1);
        }
        using var mskRoi = new Mat(fullMask, roi);
        Cv2.BitwiseAnd(own, mskRoi, own);

        byte* pOut = (byte*)srcRoiOut.DataPointer;
        int outStep = (int)srcRoiOut.Step();
        byte* pOwn = (byte*)own.DataPointer;
        int ownStep = (int)own.Step();
        byte* pDst = (byte*)dstBgr.DataPointer;
        int dstStep = (int)dstBgr.Step();

        for (int y = 0; y < roi.Height; y++)
        {
            byte* oRow = pOut + (long)y * outStep;
            byte* mRow = pOwn + (long)y * ownStep;
            byte* dRow = pDst + (long)(roi.Y + y) * dstStep;
            for (int x = 0; x < roi.Width; x++)
            {
                if (mRow[x] == 0) continue;
                int dx = (roi.X + x) * 3;
                dRow[dx + 0] = oRow[x * 3 + 0];
                dRow[dx + 1] = oRow[x * 3 + 1];
                dRow[dx + 2] = oRow[x * 3 + 2];
            }
        }
    }

    private static unsafe bool TryFillSmoothBackground(Mat dstBgr, Mat workSrc, Mat lamaMask, Rectangle box, bool isLightweightModel)
    {
        int w = workSrc.Cols, h = workSrc.Rows;
        byte* pSrc = (byte*)workSrc.DataPointer;
        int sStep = (int)workSrc.Step();
        byte* pMsk = (byte*)lamaMask.DataPointer;
        int mStep = (int)lamaMask.Step();
        byte* pDst = (byte*)dstBgr.DataPointer;
        int dStep = (int)dstBgr.Step();

        var pts = new List<(int x, int y, byte b, byte g, byte r)>(512);
        int maskCount = 0;

        void SampleRing(int pad, int kernelSize, out int sx0, out int sy0, out int sx1, out int sy1)
        {
            pts.Clear();
            maskCount = 0;
            sx0 = Math.Max(0, box.Left - pad);
            sy0 = Math.Max(0, box.Top - pad);
            sx1 = Math.Min(w, box.Right + pad);
            sy1 = Math.Min(h, box.Bottom + pad);
            int rw = sx1 - sx0;
            int rh = sy1 - sy0;

            using var localMask = new Mat(rh, rw, MatType.CV_8UC1, Scalar.Black);
            byte* pLoc = (byte*)localMask.DataPointer;
            int locStep = (int)localMask.Step();
            for (int y = 0; y < rh; y++)
            {
                int gy = sy0 + y;
                byte* mRow = pMsk + (long)gy * mStep;
                byte* lRow = pLoc + (long)y * locStep;
                for (int x = 0; x < rw; x++)
                {
                    int gx = sx0 + x;
                    if (mRow[gx] != 0)
                    {
                        lRow[x] = 255;
                        if (gx >= box.Left && gx < box.Right && gy >= box.Top && gy < box.Bottom)
                            maskCount++;
                    }
                }
            }

            using var kDil = Cv2.GetStructuringElement(MorphShapes.Ellipse, new OpenCvSharp.Size(kernelSize, kernelSize));
            using var dilated = new Mat();
            Cv2.Dilate(localMask, dilated, kDil);
            byte* pDil = (byte*)dilated.DataPointer;
            int dilStep = (int)dilated.Step();

            for (int y = 0; y < rh; y++)
            {
                int gy = sy0 + y;
                byte* mRow = pMsk + (long)gy * mStep;
                byte* dRow = pDil + (long)y * dilStep;
                byte* sRow = pSrc + (long)gy * sStep;
                for (int x = 0; x < rw; x++)
                {
                    int gx = sx0 + x;
                    if (dRow[x] != 0 && mRow[gx] == 0)
                    {
                        int px = gx * 3;
                        pts.Add((gx, gy, sRow[px + 0], sRow[px + 1], sRow[px + 2]));
                    }
                }
            }
        }

        // 紧贴实际掩膜外环 3px 采样（避免采到远处物体）；不足 40 像素再放宽至 5px
        SampleRing(3, 7, out int x0, out int y0, out int x1, out int y1);
        if (pts.Count < 40)
            SampleRing(5, 11, out x0, out y0, out x1, out y1);
        if (pts.Count < 40 || maskCount == 0) return false;

        double mB = 0, mG = 0, mR = 0;
        foreach (var p in pts) { mB += p.b; mG += p.g; mR += p.r; }
        mB /= pts.Count; mG /= pts.Count; mR /= pts.Count;

        double vB = 0, vG = 0, vR = 0;
        foreach (var p in pts)
        {
            vB += (p.b - mB) * (p.b - mB);
            vG += (p.g - mG) * (p.g - mG);
            vR += (p.r - mR) * (p.r - mR);
        }
        float maxStd = MathF.Max(
            MathF.Sqrt((float)(vB / pts.Count)),
            MathF.Max(MathF.Sqrt((float)(vG / pts.Count)), MathF.Sqrt((float)(vR / pts.Count))));
        float maxStdAllowed = isLightweightModel ? 32.0f : 26.0f;
        float cx = (x0 + x1) * 0.5f, cy = (y0 + y1) * 0.5f;
        float[] cA = new float[3], cB = new float[3], cD = new float[3];

        void FitPlane(IReadOnlyList<(int x, int y, byte b, byte g, byte r)> samplePts)
        {
            double sXX = 0, sYY = 0, sXY = 0, sX = 0, sY = 0;
            double[] sVal = new double[3], sXVal = new double[3], sYVal = new double[3];
            foreach (var p in samplePts)
            {
                double dx = p.x - cx, dy = p.y - cy;
                sXX += dx * dx; sYY += dy * dy; sXY += dx * dy; sX += dx; sY += dy;
                sVal[0] += p.b; sXVal[0] += dx * p.b; sYVal[0] += dy * p.b;
                sVal[1] += p.g; sXVal[1] += dx * p.g; sYVal[1] += dy * p.g;
                sVal[2] += p.r; sXVal[2] += dx * p.r; sYVal[2] += dy * p.r;
            }
            double nFit = samplePts.Count;
            for (int ch = 0; ch < 3; ch++)
            {
                if (Solve3x3(sXX, sXY, sX, sXY, sYY, sY, sX, sY, nFit, sXVal[ch], sYVal[ch], sVal[ch], out double a, out double b, out double d))
                { cA[ch] = (float)a; cB[ch] = (float)b; cD[ch] = (float)d; }
                else
                { cA[ch] = 0f; cB[ch] = 0f; cD[ch] = (float)(sVal[ch] / nFit); }
            }
        }

        if (maxStd <= 2.5f)
        {
            cD[0] = (float)mB; cD[1] = (float)mG; cD[2] = (float)mR;
        }
        else if (maxStd > maxStdAllowed)
        {
            // 主色聚类直出兜底：当外环 10%–30% 触及斜边/邻近图标/异色块导致全局方差偏大时，
            // 通过 16×16×16 量化找主色簇，并校验离群点空间集中度（严防纹理照片误判）
            Span<int> hist = stackalloc int[4096];
            hist.Clear();
            int modeBin = 0, modeCount = 0;
            for (int i = 0; i < pts.Count; i++)
            {
                var p = pts[i];
                int bin = ((p.r >> 4) << 8) | ((p.g >> 4) << 4) | (p.b >> 4);
                int cnt = ++hist[bin];
                if (cnt > modeCount) { modeCount = cnt; modeBin = bin; }
            }
            int mrb = (modeBin >> 8) & 0xF;
            int mgb = (modeBin >> 4) & 0xF;
            int mbb = modeBin & 0xF;

            double sB = 0, sG = 0, sR = 0;
            int seedCnt = 0;
            for (int i = 0; i < pts.Count; i++)
            {
                var p = pts[i];
                if (Math.Abs((p.r >> 4) - mrb) <= 1 && Math.Abs((p.g >> 4) - mgb) <= 1 && Math.Abs((p.b >> 4) - mbb) <= 1)
                {
                    sB += p.b; sG += p.g; sR += p.r;
                    seedCnt++;
                }
            }
            if (seedCnt < 24) return false;
            float seedB = (float)(sB / seedCnt), seedG = (float)(sG / seedCnt), seedR = (float)(sR / seedCnt);
            float clusterRadius = isLightweightModel ? 34f : 26f;
            float clusterRadiusSq = clusterRadius * clusterRadius;

            var clusterPts = new List<(int x, int y, byte b, byte g, byte r)>(pts.Count);
            Span<int> sideTotal = stackalloc int[4];
            Span<int> sideOutlier = stackalloc int[4];
            sideTotal.Clear();
            sideOutlier.Clear();
            float halfW = MathF.Max(1f, box.Width * 0.5f);
            float halfH = MathF.Max(1f, box.Height * 0.5f);

            for (int i = 0; i < pts.Count; i++)
            {
                var p = pts[i];
                float dx = p.x - cx, dy = p.y - cy;
                int side = MathF.Abs(dx) / halfW >= MathF.Abs(dy) / halfH
                    ? (dx < 0f ? 0 : 1)
                    : (dy < 0f ? 2 : 3);
                sideTotal[side]++;

                float db = p.b - seedB, dg = p.g - seedG, dr = p.r - seedR;
                if (db * db + dg * dg + dr * dr <= clusterRadiusSq)
                    clusterPts.Add(p);
                else
                    sideOutlier[side]++;
            }

            float inlierRatio = (float)clusterPts.Count / pts.Count;
            float minInlierRatio = isLightweightModel ? 0.70f : 0.80f;
            if (clusterPts.Count < 40 || inlierRatio < minInlierRatio)
                return false;

            int outlierSides = 0;
            for (int s = 0; s < 4; s++)
            {
                if (sideTotal[s] >= 8 && (float)sideOutlier[s] / sideTotal[s] >= 0.25f)
                    outlierSides++;
            }
            if (outlierSides >= 2 && inlierRatio < 0.84f)
                return false;

            FitPlane(clusterPts);
            if (clusterPts.Count >= 30)
            {
                var cErrs = new float[clusterPts.Count];
                bool cHasOut = false;
                for (int i = 0; i < clusterPts.Count; i++)
                {
                    var p = clusterPts[i];
                    float dx = p.x - cx, dy = p.y - cy;
                    float me = MathF.Max(
                        MathF.Abs(p.b - (cA[0] * dx + cB[0] * dy + cD[0])),
                        MathF.Max(
                            MathF.Abs(p.g - (cA[1] * dx + cB[1] * dy + cD[1])),
                            MathF.Abs(p.r - (cA[2] * dx + cB[2] * dy + cD[2]))));
                    cErrs[i] = me;
                    if (me > 10.0f) cHasOut = true;
                }
                if (cHasOut)
                {
                    var sorted = (float[])cErrs.Clone();
                    Array.Sort(sorted);
                    float cut = sorted[(int)(sorted.Length * 0.90)];
                    var trimmed = new List<(int x, int y, byte b, byte g, byte r)>(clusterPts.Count);
                    for (int i = 0; i < clusterPts.Count; i++)
                        if (cErrs[i] <= cut) trimmed.Add(clusterPts[i]);
                    if (trimmed.Count >= 24)
                    {
                        clusterPts = trimmed;
                        FitPlane(clusterPts);
                    }
                }
            }

            double cResB = 0, cResG = 0, cResR = 0;
            for (int i = 0; i < clusterPts.Count; i++)
            {
                var p = clusterPts[i];
                float dx = p.x - cx, dy = p.y - cy;
                float eb = p.b - (cA[0] * dx + cB[0] * dy + cD[0]);
                float eg = p.g - (cA[1] * dx + cB[1] * dy + cD[1]);
                float er = p.r - (cA[2] * dx + cB[2] * dy + cD[2]);
                cResB += eb * eb; cResG += eg * eg; cResR += er * er;
            }
            double cn = clusterPts.Count;
            float clusterPlaneMaxStd = MathF.Max(
                MathF.Sqrt((float)(cResB / cn)),
                MathF.Max(MathF.Sqrt((float)(cResG / cn)), MathF.Sqrt((float)(cResR / cn))));
            float clusterStdLimit = isLightweightModel ? 5.2f : 4.5f;
            if (clusterPlaneMaxStd > clusterStdLimit)
                return false;
        }
        else
        {
            FitPlane(pts);

            // 两遍鲁棒剔除离群点：剔除误差最大的 10% 采样（抗 JPEG 振铃/紧邻细边框渗色）后重拟合平面
            var errs = new float[pts.Count];
            bool hasOutlier = false;
            for (int i = 0; i < pts.Count; i++)
            {
                var p = pts[i];
                float dx = p.x - cx, dy = p.y - cy;
                float eb = MathF.Abs(p.b - (cA[0] * dx + cB[0] * dy + cD[0]));
                float eg = MathF.Abs(p.g - (cA[1] * dx + cB[1] * dy + cD[1]));
                float er = MathF.Abs(p.r - (cA[2] * dx + cB[2] * dy + cD[2]));
                float me = MathF.Max(eb, MathF.Max(eg, er));
                errs[i] = me;
                if (me > 12.0f) hasOutlier = true;
            }
            if (hasOutlier && pts.Count >= 30)
            {
                var sortedErrs = (float[])errs.Clone();
                Array.Sort(sortedErrs);
                float cut = sortedErrs[(int)(sortedErrs.Length * 0.90)];
                var inliers = new List<(int x, int y, byte b, byte g, byte r)>(pts.Count);
                for (int i = 0; i < pts.Count; i++)
                {
                    if (errs[i] <= cut) inliers.Add(pts[i]);
                }
                if (inliers.Count >= 24)
                    FitPlane(inliers);
            }

            // 以 2D 线性平面残差及离群率双重判定，确保柔和渐变/纯色底直出、跨物体或强纹理严格交给模型
            double resB = 0, resG = 0, resR = 0;
            int outlierCount = 0;
            foreach (var p in pts)
            {
                float dx = p.x - cx, dy = p.y - cy;
                float eb = p.b - (cA[0] * dx + cB[0] * dy + cD[0]);
                float eg = p.g - (cA[1] * dx + cB[1] * dy + cD[1]);
                float er = p.r - (cA[2] * dx + cB[2] * dy + cD[2]);
                resB += eb * eb;
                resG += eg * eg;
                resR += er * er;
                float maxErr = MathF.Max(MathF.Abs(eb), MathF.Max(MathF.Abs(eg), MathF.Abs(er)));
                if (maxErr > 14.0f) outlierCount++;
            }
            double n = pts.Count;
            float planeMaxStd = MathF.Max(
                MathF.Sqrt((float)(resB / n)),
                MathF.Max(MathF.Sqrt((float)(resG / n)), MathF.Sqrt((float)(resR / n))));
            float stdLimit = isLightweightModel ? 5.8f : 5.0f;
            float outlierLimit = isLightweightModel ? 0.08f : 0.03f;
            if (planeMaxStd > stdLimit || (float)outlierCount / pts.Count > outlierLimit)
                return false;
        }

        for (int y = box.Top; y < box.Bottom; y++)
        {
            for (int x = box.Left; x < box.Right; x++)
            {
                if (pMsk[y * mStep + x] == 0) continue;
                float dx = x - cx, dy = y - cy;
                byte nb = (byte)Math.Clamp(cA[0] * dx + cB[0] * dy + cD[0], 0f, 255f);
                byte ng = (byte)Math.Clamp(cA[1] * dx + cB[1] * dy + cD[1], 0f, 255f);
                byte nr = (byte)Math.Clamp(cA[2] * dx + cB[2] * dy + cD[2], 0f, 255f);
                int px = y * dStep + x * 3;
                pDst[px + 0] = nb; pDst[px + 1] = ng; pDst[px + 2] = nr;
                int sx = y * sStep + x * 3;
                pSrc[sx + 0] = nb; pSrc[sx + 1] = ng; pSrc[sx + 2] = nr;
                pMsk[y * mStep + x] = 0;
            }
        }
        return true;
    }

    private static bool Solve3x3(
        double a00, double a01, double a02,
        double a10, double a11, double a12,
        double a20, double a21, double a22,
        double b0, double b1, double b2,
        out double x0, out double x1, out double x2)
    {
        double det = a00 * (a11 * a22 - a12 * a21) - a01 * (a10 * a22 - a12 * a20) + a02 * (a10 * a21 - a11 * a20);
        if (Math.Abs(det) < 1e-6) { x0 = x1 = x2 = 0; return false; }
        double inv = 1.0 / det;
        x0 = (b0 * (a11 * a22 - a12 * a21) - a01 * (b1 * a22 - a12 * b2) + a02 * (b1 * a21 - a11 * b2)) * inv;
        x1 = (a00 * (b1 * a22 - a12 * b2) - b0 * (a10 * a22 - a12 * a20) + a02 * (a10 * b2 - b1 * a20)) * inv;
        x2 = (a00 * (a11 * b2 - b1 * a21) - a01 * (a10 * b2 - b1 * a20) + b0 * (a10 * a21 - a11 * a20)) * inv;
        return true;
    }

    private static unsafe Mat ApplySpatialBoundaryColorMatchFast(Mat origBgr, Mat repairedBgr, Mat targetMask, Mat excludeMask, double sigma, float maxShift)
    {
        int w = origBgr.Cols, h = origBgr.Rows;
        double safeSigma = Math.Max(4.0, sigma);

        // 归一化卷积：先在掩膜外精确估计紧贴边界的原图色值，避免把未消除文字/背景均值混入色差
        using var valid = new Mat(h, w, MatType.CV_32FC1, Scalar.All(0));
        using var origMasked = new Mat(h, w, MatType.CV_32FC3, Scalar.All(0));

        byte* pM = (byte*)targetMask.DataPointer;
        int mS = (int)targetMask.Step();
        byte* pExcl = (byte*)excludeMask.DataPointer;
        int exS = (int)excludeMask.Step();
        byte* pOrig = (byte*)origBgr.DataPointer;
        int origS = (int)origBgr.Step();
        byte* pRep = (byte*)repairedBgr.DataPointer;
        int repS = (int)repairedBgr.Step();
        float* pVal = (float*)valid.DataPointer;
        int valS = (int)(valid.Step() / sizeof(float));
        float* pOm = (float*)origMasked.DataPointer;
        int omS = (int)(origMasked.Step() / sizeof(float));

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                if (pExcl[y * exS + x] != 0) continue;
                pVal[y * valS + x] = 1.0f;
                int px = y * origS + x * 3;
                int ox = y * omS + x * 3;
                pOm[ox + 0] = pOrig[px + 0];
                pOm[ox + 1] = pOrig[px + 1];
                pOm[ox + 2] = pOrig[px + 2];
            }
        }

        using var origNum = new Mat();
        using var validDen = new Mat();
        Cv2.GaussianBlur(origMasked, origNum, new OpenCvSharp.Size(0, 0), 2.0);
        Cv2.GaussianBlur(valid, validDen, new OpenCvSharp.Size(0, 0), 2.0);

        using var kIn = Cv2.GetStructuringElement(MorphShapes.Ellipse, new OpenCvSharp.Size(5, 5));
        using var eroded = new Mat();
        Cv2.Erode(targetMask, eroded, kIn);

        using var delta = new Mat(h, w, MatType.CV_32FC3, Scalar.All(0));
        using var weight = new Mat(h, w, MatType.CV_32FC1, Scalar.All(0));

        byte* pEro = (byte*)eroded.DataPointer;
        int eS = (int)eroded.Step();
        float* pOn = (float*)origNum.DataPointer;
        int onS = (int)(origNum.Step() / sizeof(float));
        float* pVd = (float*)validDen.DataPointer;
        int vdS = (int)(validDen.Step() / sizeof(float));
        float* pD = (float*)delta.DataPointer;
        int dS = (int)(delta.Step() / sizeof(float));
        float* pW = (float*)weight.DataPointer;
        int wS = (int)(weight.Step() / sizeof(float));

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                if (pM[y * mS + x] == 0 || pEro[y * eS + x] != 0) continue;
                float vd = pVd[y * vdS + x];
                if (vd <= 0.12f) continue;

                float invVd = 1.0f / vd;
                int onx = y * onS + x * 3;
                int rx = y * repS + x * 3;
                int dx = y * dS + x * 3;
                pD[dx + 0] = Math.Clamp(pOn[onx + 0] * invVd - pRep[rx + 0], -maxShift, maxShift);
                pD[dx + 1] = Math.Clamp(pOn[onx + 1] * invVd - pRep[rx + 1], -maxShift, maxShift);
                pD[dx + 2] = Math.Clamp(pOn[onx + 2] * invVd - pRep[rx + 2], -maxShift, maxShift);
                pW[y * wS + x] = 1.0f;
            }
        }

        Mat shiftFull;
        if (Math.Max(w, h) > 640)
        {
            const double scale = 0.25;
            int sw = Math.Max(16, (int)Math.Round(w * scale));
            int sh = Math.Max(16, (int)Math.Round(h * scale));
            using var dSmall = new Mat();
            using var wSmall = new Mat();
            Cv2.Resize(delta, dSmall, new OpenCvSharp.Size(sw, sh), 0, 0, InterpolationFlags.Area);
            Cv2.Resize(weight, wSmall, new OpenCvSharp.Size(sw, sh), 0, 0, InterpolationFlags.Area);
            using var num = new Mat();
            using var den = new Mat();
            Cv2.GaussianBlur(dSmall, num, new OpenCvSharp.Size(0, 0), Math.Max(1.0, safeSigma * scale));
            Cv2.GaussianBlur(wSmall, den, new OpenCvSharp.Size(0, 0), Math.Max(1.0, safeSigma * scale));

            using var shiftSmall = new Mat(sh, sw, MatType.CV_32FC3, Scalar.All(0));
            float* pn = (float*)num.DataPointer;
            int ns = (int)(num.Step() / sizeof(float));
            float* pd = (float*)den.DataPointer;
            int ds = (int)(den.Step() / sizeof(float));
            float* ps = (float*)shiftSmall.DataPointer;
            int ss = (int)(shiftSmall.Step() / sizeof(float));
            for (int y = 0; y < sh; y++)
            {
                for (int x = 0; x < sw; x++)
                {
                    float dw = pd[y * ds + x];
                    if (dw < 1e-5f) continue;
                    float inv = 0.88f / dw;
                    ps[y * ss + x * 3 + 0] = Math.Clamp(pn[y * ns + x * 3 + 0] * inv, -maxShift, maxShift);
                    ps[y * ss + x * 3 + 1] = Math.Clamp(pn[y * ns + x * 3 + 1] * inv, -maxShift, maxShift);
                    ps[y * ss + x * 3 + 2] = Math.Clamp(pn[y * ns + x * 3 + 2] * inv, -maxShift, maxShift);
                }
            }
            shiftFull = new Mat();
            Cv2.Resize(shiftSmall, shiftFull, new OpenCvSharp.Size(w, h), 0, 0, InterpolationFlags.Linear);
        }
        else
        {
            using var num = new Mat();
            using var den = new Mat();
            Cv2.GaussianBlur(delta, num, new OpenCvSharp.Size(0, 0), safeSigma);
            Cv2.GaussianBlur(weight, den, new OpenCvSharp.Size(0, 0), safeSigma);
            shiftFull = new Mat(h, w, MatType.CV_32FC3, Scalar.All(0));
            float* pn = (float*)num.DataPointer;
            int ns = (int)(num.Step() / sizeof(float));
            float* pd = (float*)den.DataPointer;
            int ds = (int)(den.Step() / sizeof(float));
            float* ps = (float*)shiftFull.DataPointer;
            int ss = (int)(shiftFull.Step() / sizeof(float));
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    float dw = pd[y * ds + x];
                    if (dw < 1e-4f) continue;
                    float inv = 0.88f / dw;
                    ps[y * ss + x * 3 + 0] = Math.Clamp(pn[y * ns + x * 3 + 0] * inv, -maxShift, maxShift);
                    ps[y * ss + x * 3 + 1] = Math.Clamp(pn[y * ns + x * 3 + 1] * inv, -maxShift, maxShift);
                    ps[y * ss + x * 3 + 2] = Math.Clamp(pn[y * ns + x * 3 + 2] * inv, -maxShift, maxShift);
                }
            }
        }

        using (shiftFull)
        {
            var adjusted = repairedBgr.Clone();
            byte* pAdj = (byte*)adjusted.DataPointer;
            int aS = (int)adjusted.Step();
            float* pSh = (float*)shiftFull.DataPointer;
            int shS = (int)(shiftFull.Step() / sizeof(float));
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    if (pM[y * mS + x] == 0) continue;
                    int px = y * aS + x * 3;
                    pAdj[px + 0] = (byte)Math.Clamp(pAdj[px + 0] + pSh[y * shS + x * 3 + 0], 0f, 255f);
                    pAdj[px + 1] = (byte)Math.Clamp(pAdj[px + 1] + pSh[y * shS + x * 3 + 1], 0f, 255f);
                    pAdj[px + 2] = (byte)Math.Clamp(pAdj[px + 2] + pSh[y * shS + x * 3 + 2], 0f, 255f);
                }
            }
            return adjusted;
        }
    }

    /// <summary>
    /// 轻量模型防串色柔钳制：按连通域外环 6px 的 3%–97% 通道分位包络，
    /// 将孔洞内越界渗色（如白墙/衬衫蓝渗入紫块）柔和拉回邻域色域。
    /// </summary>
    private static unsafe Mat ApplySoftGamutClampFast(Mat origBgr, Mat repairedBgr, Mat targetMask, Mat excludeMask)
    {
        int w = origBgr.Cols, h = origBgr.Rows;
        var outBgr = repairedBgr.Clone();

        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        int numLabels = Cv2.ConnectedComponentsWithStats(targetMask, labels, stats, centroids, PixelConnectivity.Connectivity8);
        if (numLabels <= 1) return outBgr;

        using var kRing = Cv2.GetStructuringElement(MorphShapes.Ellipse, new OpenCvSharp.Size(13, 13));
        int* pLbl = (int*)labels.DataPointer;
        int lStep = (int)(labels.Step() / sizeof(int));
        byte* pExcl = (byte*)excludeMask.DataPointer;
        int exStep = (int)excludeMask.Step();
        byte* pOrig = (byte*)origBgr.DataPointer;
        int oStep = (int)origBgr.Step();
        byte* pOut = (byte*)outBgr.DataPointer;
        int outStep = (int)outBgr.Step();

        Span<int> histB = stackalloc int[256];
        Span<int> histG = stackalloc int[256];
        Span<int> histR = stackalloc int[256];

        static (int Lo, int Hi) QuantileRange(ReadOnlySpan<int> hist, int total)
        {
            int loTarget = Math.Max(1, (int)(total * 0.03f));
            int hiTarget = Math.Max(loTarget, (int)(total * 0.97f));
            int acc = 0, lo = 0, hi = 255;
            bool gotLo = false;
            for (int v = 0; v < 256; v++)
            {
                acc += hist[v];
                if (!gotLo && acc >= loTarget) { lo = v; gotLo = true; }
                if (acc >= hiTarget) { hi = v; break; }
            }
            return (lo, hi);
        }

        static byte SoftClamp(byte val, float minC, float maxC)
        {
            float v = val;
            if (v < minC) v = minC - (minC - v) * 0.25f;
            else if (v > maxC) v = maxC + (v - maxC) * 0.25f;
            return (byte)Math.Clamp(v, 0f, 255f);
        }

        for (int id = 1; id < numLabels; id++)
        {
            int bx = stats.At<int>(id, (int)ConnectedComponentsTypes.Left);
            int by = stats.At<int>(id, (int)ConnectedComponentsTypes.Top);
            int bw = stats.At<int>(id, (int)ConnectedComponentsTypes.Width);
            int bh = stats.At<int>(id, (int)ConnectedComponentsTypes.Height);

            int x0 = Math.Max(0, bx - 8), y0 = Math.Max(0, by - 8);
            int x1 = Math.Min(w, bx + bw + 8), y1 = Math.Min(h, by + bh + 8);
            int rw = x1 - x0, rh = y1 - y0;

            using var comp = new Mat(rh, rw, MatType.CV_8UC1, Scalar.Black);
            byte* pComp = (byte*)comp.DataPointer;
            int cStep = (int)comp.Step();
            for (int y = 0; y < rh; y++)
            {
                int gy = y0 + y;
                for (int x = 0; x < rw; x++)
                {
                    if (pLbl[gy * lStep + (x0 + x)] == id)
                        pComp[y * cStep + x] = 255;
                }
            }

            using var dil = new Mat();
            Cv2.Dilate(comp, dil, kRing);
            byte* pDil = (byte*)dil.DataPointer;
            int dStep = (int)dil.Step();

            histB.Clear();
            histG.Clear();
            histR.Clear();
            int ringCnt = 0;
            for (int y = 0; y < rh; y++)
            {
                int gy = y0 + y;
                for (int x = 0; x < rw; x++)
                {
                    int gx = x0 + x;
                    if (pDil[y * dStep + x] != 0 && pComp[y * cStep + x] == 0 && pExcl[gy * exStep + gx] == 0)
                    {
                        int op = gy * oStep + gx * 3;
                        histB[pOrig[op + 0]]++;
                        histG[pOrig[op + 1]]++;
                        histR[pOrig[op + 2]]++;
                        ringCnt++;
                    }
                }
            }
            if (ringCnt < 32) continue;

            var (loB, hiB) = QuantileRange(histB, ringCnt);
            var (loG, hiG) = QuantileRange(histG, ringCnt);
            var (loR, hiR) = QuantileRange(histR, ringCnt);
            float minB = MathF.Max(0f, loB - 8f), maxB = MathF.Min(255f, hiB + 8f);
            float minG = MathF.Max(0f, loG - 8f), maxG = MathF.Min(255f, hiG + 8f);
            float minR = MathF.Max(0f, loR - 8f), maxR = MathF.Min(255f, hiR + 8f);

            for (int y = 0; y < rh; y++)
            {
                int gy = y0 + y;
                for (int x = 0; x < rw; x++)
                {
                    if (pComp[y * cStep + x] == 0) continue;
                    int px = gy * outStep + (x0 + x) * 3;
                    pOut[px + 0] = SoftClamp(pOut[px + 0], minB, maxB);
                    pOut[px + 1] = SoftClamp(pOut[px + 1], minG, maxG);
                    pOut[px + 2] = SoftClamp(pOut[px + 2], minR, maxR);
                }
            }
        }
        return outBgr;
    }

    /// <summary>
    /// 仅精修档（或轻量模型纹理区）：从邻近无边缘、无掩膜的干净背景中提取多尺度真实肌理（原图 - 低频底色），
    /// 按底色匹配度以 50% 重叠 Hann 窗平铺回大洞，避免回归模型抹平墙面/纸纹/布纹质感。
    /// </summary>
    private static unsafe Mat ApplyRealTextureTransferFast(Mat origBgr, Mat repairedBgr, Mat targetMask, Mat excludeMask, float minTexStd = 0.45f)
    {
        int w = origBgr.Cols, h = origBgr.Rows;
        var outBgr = repairedBgr.Clone();

        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        int numLabels = Cv2.ConnectedComponentsWithStats(targetMask, labels, stats, centroids, PixelConnectivity.Connectivity8);
        if (numLabels <= 1) return outBgr;

        using var kExclDil = Cv2.GetStructuringElement(MorphShapes.Ellipse, new OpenCvSharp.Size(7, 7));
        using var kEdgeDil = Cv2.GetStructuringElement(MorphShapes.Ellipse, new OpenCvSharp.Size(15, 15));

        int* pLbl = (int*)labels.DataPointer;
        int lStep = (int)(labels.Step() / sizeof(int));
        byte* pExcl = (byte*)excludeMask.DataPointer;
        int exStep = (int)excludeMask.Step();
        byte* pOut = (byte*)outBgr.DataPointer;
        int outStep = (int)outBgr.Step();

        Span<int> topIdx = stackalloc int[8];
        Span<float> topScore = stackalloc float[8];
        var candidates = new List<(int sx, int sy, float b, float g, float r)>(256);

        uint rngState = 0x9E3779B9u;
        static uint NextRand(ref uint s)
        {
            s ^= s << 13;
            s ^= s >> 17;
            s ^= s << 5;
            return s;
        }

        static float Luma(byte* p, int px) => 0.299f * p[px + 2] + 0.587f * p[px + 1] + 0.114f * p[px];
        static float LumaF(float* p, int px) => 0.299f * p[px + 2] + 0.587f * p[px + 1] + 0.114f * p[px];

        for (int id = 1; id < numLabels; id++)
        {
            int bx = stats.At<int>(id, (int)ConnectedComponentsTypes.Left);
            int by = stats.At<int>(id, (int)ConnectedComponentsTypes.Top);
            int bw = stats.At<int>(id, (int)ConnectedComponentsTypes.Width);
            int bh = stats.At<int>(id, (int)ConnectedComponentsTypes.Height);
            int area = stats.At<int>(id, (int)ConnectedComponentsTypes.Area);
            if (bw < 24 || bh < 24 || area < 400) continue;

            int pad = Math.Clamp(Math.Max(bw, bh) / 2, 64, 144);
            int x0 = Math.Max(0, bx - pad), y0 = Math.Max(0, by - pad);
            int x1 = Math.Min(w, bx + bw + pad), y1 = Math.Min(h, by + bh + pad);
            int rw = x1 - x0, rh = y1 - y0;
            var roi = new Rect(x0, y0, rw, rh);
            int cbx = bx - x0, cby = by - y0;

            using var origRoi = new Mat(origBgr, roi);
            using var repRoi = new Mat(repairedBgr, roi);

            using var comp = new Mat(rh, rw, MatType.CV_8UC1, Scalar.Black);
            using var exclRoi = new Mat(rh, rw, MatType.CV_8UC1, Scalar.Black);
            byte* pComp = (byte*)comp.DataPointer;
            int cStep = (int)comp.Step();
            byte* pExR = (byte*)exclRoi.DataPointer;
            int exRStep = (int)exclRoi.Step();
            for (int y = 0; y < rh; y++)
            {
                int gy = y0 + y;
                for (int x = 0; x < rw; x++)
                {
                    int gx = x0 + x;
                    if (pLbl[gy * lStep + gx] == id) pComp[y * cStep + x] = 255;
                    if (pExcl[gy * exStep + gx] != 0) pExR[y * exRStep + x] = 255;
                }
            }

            using var dilExcl = new Mat();
            Cv2.Dilate(exclRoi, dilExcl, kExclDil);

            using var origSmooth = new Mat();
            Cv2.GaussianBlur(origRoi, origSmooth, new OpenCvSharp.Size(3, 3), 0.8);
            using var edgeMask = new Mat(rh, rw, MatType.CV_8UC1, Scalar.Black);
            byte* pOS = (byte*)origSmooth.DataPointer;
            int osStep = (int)origSmooth.Step();
            byte* pEdge = (byte*)edgeMask.DataPointer;
            int edStep = (int)edgeMask.Step();
            for (int y = 0; y < rh; y++)
            {
                for (int x = 0; x < rw; x++)
                {
                    if (x == 0 || y == 0 || x == rw - 1 || y == rh - 1)
                    {
                        pEdge[y * edStep + x] = 255;
                        continue;
                    }
                    float gxDiff = MathF.Abs(Luma(pOS, y * osStep + (x + 1) * 3) - Luma(pOS, y * osStep + (x - 1) * 3));
                    float gyDiff = MathF.Abs(Luma(pOS, (y + 1) * osStep + x * 3) - Luma(pOS, (y - 1) * osStep + x * 3));
                    if (gxDiff > 20f || gyDiff > 20f)
                        pEdge[y * edStep + x] = 255;
                }
            }

            using var dilEdge = new Mat();
            Cv2.Dilate(edgeMask, dilEdge, kEdgeDil);

            using var cleanMask = new Mat(rh, rw, MatType.CV_8UC1, Scalar.Black);
            byte* pDE = (byte*)dilExcl.DataPointer;
            int deStep = (int)dilExcl.Step();
            byte* pDG = (byte*)dilEdge.DataPointer;
            int dgStep = (int)dilEdge.Step();
            byte* pClean = (byte*)cleanMask.DataPointer;
            int clStep = (int)cleanMask.Step();
            for (int y = 0; y < rh; y++)
                for (int x = 0; x < rw; x++)
                    if (pDE[y * deStep + x] == 0 && pDG[y * dgStep + x] == 0)
                        pClean[y * clStep + x] = 1;

            using var origF = new Mat();
            using var repF = new Mat();
            origRoi.ConvertTo(origF, MatType.CV_32FC3);
            repRoi.ConvertTo(repF, MatType.CV_32FC3);

            using var origBaseF = new Mat();
            using var repBaseF = new Mat();
            Cv2.GaussianBlur(origF, origBaseF, new OpenCvSharp.Size(0, 0), 10.0);
            Cv2.GaussianBlur(repF, repBaseF, new OpenCvSharp.Size(0, 0), 10.0);

            float* pOF = (float*)origF.DataPointer;
            int ofStep = (int)(origF.Step() / sizeof(float));
            float* pOBF = (float*)origBaseF.DataPointer;
            int obfStep = (int)(origBaseF.Step() / sizeof(float));
            float* pRF = (float*)repF.DataPointer;
            int rfStep = (int)(repF.Step() / sizeof(float));
            float* pRBF = (float*)repBaseF.DataPointer;
            int rbfStep = (int)(repBaseF.Step() / sizeof(float));

            double origSum2 = 0, repSum2 = 0;
            int cleanCnt = 0, compCnt = 0;
            for (int y = 0; y < rh; y++)
            {
                for (int x = 0; x < rw; x++)
                {
                    if (pClean[y * clStep + x] != 0)
                    {
                        float l = LumaF(pOF, y * ofStep + x * 3) - LumaF(pOBF, y * obfStep + x * 3);
                        if (MathF.Abs(l) <= 15f)
                        {
                            origSum2 += l * l;
                            cleanCnt++;
                        }
                    }
                    else if (pComp[y * cStep + x] != 0)
                    {
                        float l = LumaF(pRF, y * rfStep + x * 3) - LumaF(pRBF, y * rbfStep + x * 3);
                        if (MathF.Abs(l) <= 15f)
                        {
                            repSum2 += l * l;
                            compCnt++;
                        }
                    }
                }
            }
            if (cleanCnt < 400 || compCnt < 200) continue;

            float origTexStd = MathF.Sqrt((float)(origSum2 / cleanCnt));
            float repTexStd = MathF.Sqrt((float)(repSum2 / compCnt));
            if (origTexStd <= minTexStd || repTexStd >= origTexStd * 0.88f) continue;

            using var integral = new Mat();
            Cv2.Integral(cleanMask, integral, MatType.CV_32SC1);
            int* pInt = (int*)integral.DataPointer;
            int iStep = (int)(integral.Step() / sizeof(int));

            void GatherCandidates(int ps)
            {
                candidates.Clear();
                int step = Math.Max(6, ps / 6);
                int minSum = ps * ps * 95 / 100;
                int half = ps / 2;
                for (int sy = 0; sy <= rh - ps; sy += step)
                {
                    for (int sx = 0; sx <= rw - ps; sx += step)
                    {
                        int sum = pInt[(sy + ps) * iStep + (sx + ps)]
                                - pInt[sy * iStep + (sx + ps)]
                                - pInt[(sy + ps) * iStep + sx]
                                + pInt[sy * iStep + sx];
                        if (sum >= minSum)
                        {
                            int bp = (sy + half) * obfStep + (sx + half) * 3;
                            candidates.Add((sx, sy, pOBF[bp + 0], pOBF[bp + 1], pOBF[bp + 2]));
                        }
                    }
                }
            }

            int patchSize = Math.Clamp(Math.Min(bw, bh) / 2, 32, 56) & ~1;
            GatherCandidates(patchSize);
            if (candidates.Count < 4)
            {
                patchSize = 24;
                GatherCandidates(patchSize);
                if (candidates.Count < 2) continue;
            }

            int stride = patchSize / 2;
            float[] hann = new float[patchSize];
            float invPs = 1.0f / patchSize;
            for (int i = 0; i < patchSize; i++)
            {
                float s = MathF.Sin(MathF.PI * (i + 0.5f) * invPs);
                hann[i] = s * s;
            }

            float[] acc = new float[bw * bh * 4];
            int prevChosenIdx = -1;
            const float maxColorDistSq = 36f * 36f;

            for (int ty = -stride; ty < bh; ty += stride)
            {
                for (int tx = -stride; tx < bw; tx += stride)
                {
                    int ly0 = Math.Max(0, ty), ly1 = Math.Min(bh, ty + patchSize);
                    int lx0 = Math.Max(0, tx), lx1 = Math.Min(bw, tx + patchSize);
                    bool hasComp = false;
                    for (int ly = ly0; ly < ly1 && !hasComp; ly++)
                    {
                        byte* cRow = pComp + (cby + ly) * cStep;
                        for (int lx = lx0; lx < lx1; lx++)
                        {
                            if (cRow[cbx + lx] != 0) { hasComp = true; break; }
                        }
                    }
                    if (!hasComp) continue;

                    int tcx = Math.Clamp(cbx + tx + stride, 0, rw - 1);
                    int tcy = Math.Clamp(cby + ty + stride, 0, rh - 1);
                    int rbp = tcy * rbfStep + tcx * 3;
                    float tb = pRBF[rbp + 0], tg = pRBF[rbp + 1], tr = pRBF[rbp + 2];

                    int topCount = 0;
                    for (int ci = 0; ci < candidates.Count; ci++)
                    {
                        var c = candidates[ci];
                        float db = c.b - tb, dg = c.g - tg, dr = c.r - tr;
                        float colSq = db * db + dg * dg + dr * dr;
                        if (colSq > maxColorDistSq) continue;
                        float ddx = (c.sx + stride) - tcx;
                        float ddy = (c.sy + stride) - tcy;
                        float score = colSq + 0.002f * (ddx * ddx + ddy * ddy);

                        if (topCount < 8)
                        {
                            int pos = topCount++;
                            while (pos > 0 && topScore[pos - 1] > score)
                            {
                                topScore[pos] = topScore[pos - 1];
                                topIdx[pos] = topIdx[pos - 1];
                                pos--;
                            }
                            topScore[pos] = score;
                            topIdx[pos] = ci;
                        }
                        else if (score < topScore[7])
                        {
                            int pos = 7;
                            while (pos > 0 && topScore[pos - 1] > score)
                            {
                                topScore[pos] = topScore[pos - 1];
                                topIdx[pos] = topIdx[pos - 1];
                                pos--;
                            }
                            topScore[pos] = score;
                            topIdx[pos] = ci;
                        }
                    }
                    if (topCount == 0) continue;

                    int pickSlot = (int)(NextRand(ref rngState) % (uint)topCount);
                    if (topCount >= 3 && topIdx[pickSlot] == prevChosenIdx)
                        pickSlot = (pickSlot + 1) % topCount;
                    int chosenIdx = topIdx[pickSlot];
                    prevChosenIdx = chosenIdx;
                    var chosen = candidates[chosenIdx];

                    for (int ly = ly0; ly < ly1; ly++)
                    {
                        int v = ly - ty;
                        float hv = hann[v];
                        int sy = chosen.sy + v;
                        float* oRow = pOF + sy * ofStep;
                        float* obRow = pOBF + sy * obfStep;
                        int accRow = ly * bw * 4;
                        for (int lx = lx0; lx < lx1; lx++)
                        {
                            int u = lx - tx;
                            float wgt = hv * hann[u];
                            int sx3 = (chosen.sx + u) * 3;
                            int ap = accRow + lx * 4;
                            acc[ap + 0] += Math.Clamp(oRow[sx3 + 0] - obRow[sx3 + 0], -28f, 28f) * wgt;
                            acc[ap + 1] += Math.Clamp(oRow[sx3 + 1] - obRow[sx3 + 1], -28f, 28f) * wgt;
                            acc[ap + 2] += Math.Clamp(oRow[sx3 + 2] - obRow[sx3 + 2], -28f, 28f) * wgt;
                            acc[ap + 3] += wgt;
                        }
                    }
                }
            }

            using var distMat = new Mat();
            Cv2.DistanceTransform(comp, distMat, DistanceTypes.L2, DistanceTransformMasks.Mask3);
            float* pDist = (float*)distMat.DataPointer;
            int distStep = (int)(distMat.Step() / sizeof(float));

            float blendW = Math.Clamp(1.0f - (repTexStd / MathF.Max(origTexStd, 0.5f)) * 0.7f, 0.35f, 0.92f);
            for (int ly = 0; ly < bh; ly++)
            {
                int ry = cby + ly;
                int gy = by + ly;
                byte* cRow = pComp + ry * cStep;
                float* dRow = pDist + ry * distStep;
                int accRow = ly * bw * 4;
                for (int lx = 0; lx < bw; lx++)
                {
                    int rx = cbx + lx;
                    if (cRow[rx] == 0) continue;
                    int ap = accRow + lx * 4;
                    float aw = acc[ap + 3];
                    if (aw <= 1e-4f) continue;

                    float distFade = Math.Clamp((dRow[rx] - 1.5f) / 10.0f, 0f, 1f);
                    if (distFade <= 0f) continue;

                    float edgeKeep = 1.0f;
                    if (rx > 0 && rx < rw - 1 && ry > 0 && ry < rh - 1)
                    {
                        float rGx = MathF.Abs(LumaF(pRF, ry * rfStep + (rx + 1) * 3) - LumaF(pRF, ry * rfStep + (rx - 1) * 3));
                        float rGy = MathF.Abs(LumaF(pRF, (ry + 1) * rfStep + rx * 3) - LumaF(pRF, (ry - 1) * rfStep + rx * 3));
                        edgeKeep = 1.0f - Math.Clamp((MathF.Max(rGx, rGy) - 10f) / 16f, 0f, 1f);
                        if (edgeKeep <= 0f) continue;
                    }

                    int rp = ry * rfStep + rx * 3;
                    int rbp = ry * rbfStep + rx * 3;
                    float lum = LumaF(pRF, rp);
                    float clipScale = Math.Clamp(MathF.Min(lum, 255f - lum) / 12f, 0f, 1f);
                    float alpha = blendW * distFade * edgeKeep * clipScale;
                    if (alpha <= 0f) continue;

                    float invAw = 1.0f / aw;
                    float invA = 1.0f - alpha;
                    int op = gy * outStep + (bx + lx) * 3;
                    pOut[op + 0] = (byte)Math.Clamp(pRBF[rbp + 0] + (pRF[rp + 0] - pRBF[rbp + 0]) * invA + acc[ap + 0] * invAw * alpha, 0f, 255f);
                    pOut[op + 1] = (byte)Math.Clamp(pRBF[rbp + 1] + (pRF[rp + 1] - pRBF[rbp + 1]) * invA + acc[ap + 1] * invAw * alpha, 0f, 255f);
                    pOut[op + 2] = (byte)Math.Clamp(pRBF[rbp + 2] + (pRF[rp + 2] - pRBF[rbp + 2]) * invA + acc[ap + 2] * invAw * alpha, 0f, 255f);
                }
            }
        }

        return outBgr;
    }

    private static unsafe Mat ApplyLocalGrainTransferFast(Mat origBgr, Mat repairedBgr, Mat targetMask, Mat excludeMask)
    {
        int w = origBgr.Cols, h = origBgr.Rows;
        var outBgr = repairedBgr.Clone();

        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        int numLabels = Cv2.ConnectedComponentsWithStats(targetMask, labels, stats, centroids, PixelConnectivity.Connectivity8);
        if (numLabels <= 1) return outBgr;

        using var kRing = Cv2.GetStructuringElement(MorphShapes.Ellipse, new OpenCvSharp.Size(49, 49));
        int* pLbl = (int*)labels.DataPointer;
        int lStep = (int)(labels.Step() / sizeof(int));
        byte* pExcl = (byte*)excludeMask.DataPointer;
        int exStep = (int)excludeMask.Step();
        byte* pOut = (byte*)outBgr.DataPointer;
        int outStep = (int)outBgr.Step();

        Span<int> origHist = stackalloc int[65];
        Span<int> repHist = stackalloc int[65];

        uint rngState = 0x13572468u;
        static float NextUniform(ref uint s)
        {
            s ^= s << 13;
            s ^= s >> 17;
            s ^= s << 5;
            return (s & 0x00FFFFFFu) * (1f / 16777216f);
        }

        static float Luma(byte* p, int px) => 0.299f * p[px + 2] + 0.587f * p[px + 1] + 0.114f * p[px];

        static float EstimateMadStd(ReadOnlySpan<int> hist, int total)
        {
            int acc = 0;
            for (int i = 0; i < hist.Length; i++)
            {
                acc += hist[i];
                if (acc * 2 >= total)
                    return 1.4826f * (i * 0.25f);
            }
            return 1.4826f * ((hist.Length - 1) * 0.25f);
        }

        for (int id = 1; id < numLabels; id++)
        {
            int bx = stats.At<int>(id, (int)ConnectedComponentsTypes.Left);
            int by = stats.At<int>(id, (int)ConnectedComponentsTypes.Top);
            int bw = stats.At<int>(id, (int)ConnectedComponentsTypes.Width);
            int bh = stats.At<int>(id, (int)ConnectedComponentsTypes.Height);
            int x0 = Math.Max(0, bx - 26), y0 = Math.Max(0, by - 26);
            int x1 = Math.Min(w, bx + bw + 26), y1 = Math.Min(h, by + bh + 26);
            int rw = x1 - x0, rh = y1 - y0;
            var roi = new Rect(x0, y0, rw, rh);

            using var origRoi = new Mat(origBgr, roi);
            using var repRoi = new Mat(repairedBgr, roi);
            using var origBlur = new Mat();
            Cv2.GaussianBlur(origRoi, origBlur, new OpenCvSharp.Size(3, 3), 0.8);
            using var repBlur = new Mat();
            Cv2.GaussianBlur(repRoi, repBlur, new OpenCvSharp.Size(3, 3), 0.8);

            using var comp = new Mat(rh, rw, MatType.CV_8UC1, Scalar.Black);
            byte* pComp = (byte*)comp.DataPointer;
            int cStep = (int)comp.Step();
            for (int y = 0; y < rh; y++)
                for (int x = 0; x < rw; x++)
                    if (pLbl[(y0 + y) * lStep + (x0 + x)] == id) pComp[y * cStep + x] = 255;

            using var dil = new Mat();
            Cv2.Dilate(comp, dil, kRing);
            byte* pDil = (byte*)dil.DataPointer;
            int dStep = (int)dil.Step();

            byte* pO = (byte*)origRoi.DataPointer;
            byte* pOB = (byte*)origBlur.DataPointer;
            int oS = (int)origRoi.Step();
            int oBS = (int)origBlur.Step();
            byte* pR = (byte*)repRoi.DataPointer;
            byte* pRB = (byte*)repBlur.DataPointer;
            int rS = (int)repRoi.Step();
            int rBS = (int)repBlur.Step();

            origHist.Clear();
            repHist.Clear();
            int oCnt = 0, rCnt = 0;
            for (int y = 0; y < rh; y++)
            {
                int gy = y0 + y;
                for (int x = 0; x < rw; x++)
                {
                    int gx = x0 + x;
                    if (pComp[y * cStep + x] != 0)
                    {
                        int px = y * rS + x * 3, bxP = y * rBS + x * 3;
                        float l = 0.299f * (pR[px + 2] - pRB[bxP + 2]) + 0.587f * (pR[px + 1] - pRB[bxP + 1]) + 0.114f * (pR[px] - pRB[bxP]);
                        repHist[Math.Clamp((int)(MathF.Abs(l) * 4f + 0.5f), 0, 64)]++;
                        rCnt++;
                    }
                    else if (pDil[y * dStep + x] != 0 && pExcl[gy * exStep + gx] == 0)
                    {
                        // 剔除强梯度边缘像素（锐利文字、UI 边框），防止污染平坦背景底噪估计
                        if (x > 0 && x < rw - 1 && y > 0 && y < rh - 1)
                        {
                            float gxDiff = MathF.Abs(Luma(pO, y * oS + (x + 1) * 3) - Luma(pO, y * oS + (x - 1) * 3));
                            float gyDiff = MathF.Abs(Luma(pO, (y + 1) * oS + x * 3) - Luma(pO, (y - 1) * oS + x * 3));
                            if (gxDiff > 28f || gyDiff > 28f) continue;
                        }
                        int px = y * oS + x * 3, bxP = y * oBS + x * 3;
                        float l = 0.299f * (pO[px + 2] - pOB[bxP + 2]) + 0.587f * (pO[px + 1] - pOB[bxP + 1]) + 0.114f * (pO[px] - pOB[bxP]);
                        origHist[Math.Clamp((int)(MathF.Abs(l) * 4f + 0.5f), 0, 64)]++;
                        oCnt++;
                    }
                }
            }
            if (oCnt < 40 || rCnt < 16) continue;
            float oStd = EstimateMadStd(origHist, oCnt);
            float rStd = EstimateMadStd(repHist, rCnt);
            if (oStd <= 1.2f || rStd >= oStd * 0.85f) continue;

            float addStd = MathF.Min(oStd - rStd, 4.5f);
            for (int y = 0; y < rh; y++)
            {
                int gy = y0 + y;
                for (int x = 0; x < rw; x++)
                {
                    if (pComp[y * cStep + x] == 0) continue;
                    int px = gy * outStep + (x0 + x) * 3;
                    float lum = Luma(pOut, px);
                    float clipScale = Math.Clamp(MathF.Min(lum, 255f - lum) / 12f, 0f, 1f);
                    float z = (NextUniform(ref rngState) + NextUniform(ref rngState) + NextUniform(ref rngState) - 1.5f) * 2.0f * addStd * clipScale;
                    pOut[px + 0] = (byte)Math.Clamp(pOut[px + 0] + z, 0f, 255f);
                    pOut[px + 1] = (byte)Math.Clamp(pOut[px + 1] + z, 0f, 255f);
                    pOut[px + 2] = (byte)Math.Clamp(pOut[px + 2] + z, 0f, 255f);
                }
            }
        }
        return outBgr;
    }

    private unsafe Mat RunLamaTile(InferenceSession session, Mat bgr512, Mat mask512)
    {
        if (_modelKind == InpaintModelKind.Lama)
            return RunSingleTileInference(session, bgr512, mask512);

        // MI-GAN 大孔洞两阶段由粗到细修复：仅在最大内接半径 >= 24px 时触发，常规小字零额外开销
        using var dist = new Mat();
        Cv2.DistanceTransform(mask512, dist, DistanceTypes.L2, DistanceTransformMasks.Mask3);
        Cv2.MinMaxLoc(dist, out _, out double maxDist);
        if (maxDist < 24.0)
            return RunSingleTileInference(session, bgr512, mask512);

        using var img256 = new Mat();
        using var msk256 = new Mat();
        Cv2.Resize(bgr512, img256, new OpenCvSharp.Size(256, 256), 0, 0, InterpolationFlags.Area);
        Cv2.Resize(mask512, msk256, new OpenCvSharp.Size(256, 256), 0, 0, InterpolationFlags.Nearest);

        using var coarseImg512 = new Mat();
        using var coarseMsk512 = new Mat();
        Cv2.CopyMakeBorder(img256, coarseImg512, 128, 128, 128, 128, BorderTypes.Reflect101);
        Cv2.CopyMakeBorder(msk256, coarseMsk512, 128, 128, 128, 128, BorderTypes.Constant, Scalar.Black);

        using var coarseFull = RunSingleTileInference(session, coarseImg512, coarseMsk512);
        using var coarseCrop = new Mat(coarseFull, new Rect(128, 128, 256, 256));
        using var coarseUp512 = new Mat();
        Cv2.Resize(coarseCrop, coarseUp512, new OpenCvSharp.Size(TileSize, TileSize), 0, 0, InterpolationFlags.Cubic);

        using var refinedImg = bgr512.Clone();
        using var refinedMask = mask512.Clone();
        float seedThreshold = (float)Math.Max(14.0, maxDist * 0.55);

        float* pDist = (float*)dist.DataPointer;
        int dStep = (int)(dist.Step() / sizeof(float));
        byte* pCoarse = (byte*)coarseUp512.DataPointer;
        int cStep = (int)coarseUp512.Step();
        byte* pRefImg = (byte*)refinedImg.DataPointer;
        int riStep = (int)refinedImg.Step();
        byte* pRefMsk = (byte*)refinedMask.DataPointer;
        int rmStep = (int)refinedMask.Step();

        for (int y = 0; y < TileSize; y++)
        {
            float* dRow = pDist + y * dStep;
            byte* cRow = pCoarse + y * cStep;
            byte* riRow = pRefImg + y * riStep;
            byte* rmRow = pRefMsk + y * rmStep;
            for (int x = 0; x < TileSize; x++)
            {
                if (dRow[x] >= seedThreshold)
                {
                    riRow[x * 3 + 0] = cRow[x * 3 + 0];
                    riRow[x * 3 + 1] = cRow[x * 3 + 1];
                    riRow[x * 3 + 2] = cRow[x * 3 + 2];
                    rmRow[x] = 0;
                }
            }
        }

        return RunSingleTileInference(session, refinedImg, refinedMask);
    }

    private unsafe Mat RunSingleTileInference(InferenceSession session, Mat bgr512, Mat mask512)
    {
        const int hw = TileSize * TileSize;
        byte* srcBase = (byte*)bgr512.DataPointer;
        int srcStep = (int)bgr512.Step();
        byte* mBase = (byte*)mask512.DataPointer;
        int mStep = (int)mask512.Step();

        if (_modelKind == InpaintModelKind.MiGanPipeline)
        {
            var imgTensorU8 = new DenseTensor<byte>(new[] { 1, 3, TileSize, TileSize });
            var maskTensorU8 = new DenseTensor<byte>(new[] { 1, 1, TileSize, TileSize });
            var iSpan = imgTensorU8.Buffer.Span;
            var mkSpan = maskTensorU8.Buffer.Span;
            for (int y = 0; y < TileSize; y++)
            {
                byte* sRow = srcBase + (long)y * srcStep;
                byte* mRow = mBase + (long)y * mStep;
                int rowOff = y * TileSize;
                for (int x = 0; x < TileSize; x++)
                {
                    iSpan[rowOff + x] = sRow[x * 3 + 2];          // R
                    iSpan[hw + rowOff + x] = sRow[x * 3 + 1];     // G
                    iSpan[2 * hw + rowOff + x] = sRow[x * 3 + 0]; // B
                    // MI-GAN pipeline v2 约定：255 = 已知背景，0 = 待修复孔洞
                    mkSpan[rowOff + x] = mRow[x] > 127 ? (byte)0 : (byte)255;
                }
            }

            var pInputs = new[]
            {
                NamedOnnxValue.CreateFromTensor(_imageInputName, imgTensorU8),
                NamedOnnxValue.CreateFromTensor(_maskInputName, maskTensorU8)
            };
            IDisposableReadOnlyCollection<DisposableNamedOnnxValue> pOutputs;
            lock (_inferLock)
                pOutputs = session.Run(pInputs);
            using var pScope = pOutputs;
            var pOut = pScope.First().AsTensor<byte>();
            var pSpan = pOut is DenseTensor<byte> pdt ? pdt.Buffer.Span : pOut.ToArray().AsSpan();

            var pBgr = new Mat(TileSize, TileSize, MatType.CV_8UC3);
            byte* pdBase = (byte*)pBgr.DataPointer;
            int pdStep = (int)pBgr.Step();
            for (int y = 0; y < TileSize; y++)
            {
                byte* dRow = pdBase + (long)y * pdStep;
                int rowOff = y * TileSize;
                for (int x = 0; x < TileSize; x++)
                {
                    dRow[x * 3 + 2] = pSpan[rowOff + x];
                    dRow[x * 3 + 1] = pSpan[hw + rowOff + x];
                    dRow[x * 3 + 0] = pSpan[2 * hw + rowOff + x];
                }
            }
            return pBgr;
        }

        if (_modelKind == InpaintModelKind.MiGanRaw)
        {
            const float inv1275 = 1f / 127.5f;
            IDisposableReadOnlyCollection<DisposableNamedOnnxValue> rOutputs;
            if (_singleFourChannelInput)
            {
                var t4 = new DenseTensor<float>(new[] { 1, 4, TileSize, TileSize });
                var span4 = t4.Buffer.Span;
                for (int y = 0; y < TileSize; y++)
                {
                    byte* sRow = srcBase + (long)y * srcStep;
                    byte* mRow = mBase + (long)y * mStep;
                    int rowOff = y * TileSize;
                    for (int x = 0; x < TileSize; x++)
                    {
                        float known = mRow[x] > 127 ? 0.0f : 1.0f;
                        span4[rowOff + x] = known - 0.5f;
                        span4[hw + rowOff + x] = (sRow[x * 3 + 2] * inv1275 - 1f) * known;
                        span4[2 * hw + rowOff + x] = (sRow[x * 3 + 1] * inv1275 - 1f) * known;
                        span4[3 * hw + rowOff + x] = (sRow[x * 3 + 0] * inv1275 - 1f) * known;
                    }
                }
                var rInputs = new[] { NamedOnnxValue.CreateFromTensor(_imageInputName, t4) };
                lock (_inferLock)
                    rOutputs = session.Run(rInputs);
            }
            else
            {
                var imgT = new DenseTensor<float>(new[] { 1, 3, TileSize, TileSize });
                var mskT = new DenseTensor<float>(new[] { 1, 1, TileSize, TileSize });
                var iSpan = imgT.Buffer.Span;
                var mkSpan = mskT.Buffer.Span;
                for (int y = 0; y < TileSize; y++)
                {
                    byte* sRow = srcBase + (long)y * srcStep;
                    byte* mRow = mBase + (long)y * mStep;
                    int rowOff = y * TileSize;
                    for (int x = 0; x < TileSize; x++)
                    {
                        float known = mRow[x] > 127 ? 0.0f : 1.0f;
                        iSpan[rowOff + x] = (sRow[x * 3 + 2] * inv1275 - 1f) * known;
                        iSpan[hw + rowOff + x] = (sRow[x * 3 + 1] * inv1275 - 1f) * known;
                        iSpan[2 * hw + rowOff + x] = (sRow[x * 3 + 0] * inv1275 - 1f) * known;
                        mkSpan[rowOff + x] = known;
                    }
                }
                var rInputs = new[]
                {
                    NamedOnnxValue.CreateFromTensor(_imageInputName, imgT),
                    NamedOnnxValue.CreateFromTensor(_maskInputName, mskT)
                };
                lock (_inferLock)
                    rOutputs = session.Run(rInputs);
            }
            using var rScope = rOutputs;
            var rOut = rScope.First().AsTensor<float>();
            var rSpan = rOut is DenseTensor<float> rdt ? rdt.Buffer.Span : rOut.ToArray().AsSpan();

            float rMin = 0f, rMax = 0f;
            for (int i = 0; i < rSpan.Length; i += 64)
            {
                float v = rSpan[i];
                if (v < rMin) rMin = v;
                if (v > rMax) rMax = v;
            }
            bool isNegOneToOne = rMin < -0.05f;
            float rScale = isNegOneToOne ? 127.5f : (rMax > 2.0f ? 1.0f : 255.0f);
            float rBias = isNegOneToOne ? 127.5f : 0f;

            var rBgr = new Mat(TileSize, TileSize, MatType.CV_8UC3);
            byte* rdBase = (byte*)rBgr.DataPointer;
            int rdStep = (int)rBgr.Step();
            for (int y = 0; y < TileSize; y++)
            {
                byte* dRow = rdBase + (long)y * rdStep;
                int rowOff = y * TileSize;
                for (int x = 0; x < TileSize; x++)
                {
                    dRow[x * 3 + 2] = (byte)Math.Clamp(rSpan[rowOff + x] * rScale + rBias, 0f, 255f);
                    dRow[x * 3 + 1] = (byte)Math.Clamp(rSpan[hw + rowOff + x] * rScale + rBias, 0f, 255f);
                    dRow[x * 3 + 0] = (byte)Math.Clamp(rSpan[2 * hw + rowOff + x] * rScale + rBias, 0f, 255f);
                }
            }
            return rBgr;
        }

        var imgTensor = new DenseTensor<float>(new[] { 1, 3, TileSize, TileSize });
        var maskTensor = new DenseTensor<float>(new[] { 1, 1, TileSize, TileSize });
        var imgSpan = imgTensor.Buffer.Span;
        var mSpan = maskTensor.Buffer.Span;
        const float inv255 = 1f / 255f;

        for (int y = 0; y < TileSize; y++)
        {
            byte* sRow = srcBase + (long)y * srcStep;
            byte* mRow = mBase + (long)y * mStep;
            int rowOff = y * TileSize;
            for (int x = 0; x < TileSize; x++)
            {
                imgSpan[rowOff + x] = sRow[x * 3 + 2] * inv255;          // R
                imgSpan[hw + rowOff + x] = sRow[x * 3 + 1] * inv255;     // G
                imgSpan[2 * hw + rowOff + x] = sRow[x * 3 + 0] * inv255; // B
                mSpan[rowOff + x] = mRow[x] > 127 ? 1.0f : 0.0f;
            }
        }

        var inputs = new[]
        {
            NamedOnnxValue.CreateFromTensor(_imageInputName, imgTensor),
            NamedOnnxValue.CreateFromTensor(_maskInputName, maskTensor)
        };

        IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs;
        lock (_inferLock)
            outputs = session.Run(inputs);
        using var outputsScope = outputs;
        var outTensor = outputsScope.First().AsTensor<float>();
        var outSpan = outTensor is DenseTensor<float> dt ? dt.Buffer.Span : outTensor.ToArray().AsSpan();

        float maxVal = 0f;
        for (int i = 0; i < outSpan.Length; i += 64)
            if (outSpan[i] > maxVal) maxVal = outSpan[i];
        float scale = maxVal > 2.0f ? 1.0f : 255.0f;

        var outBgr = new Mat(TileSize, TileSize, MatType.CV_8UC3);
        byte* dstBase = (byte*)outBgr.DataPointer;
        int dstStep = (int)outBgr.Step();

        for (int y = 0; y < TileSize; y++)
        {
            byte* dRow = dstBase + (long)y * dstStep;
            int rowOff = y * TileSize;
            for (int x = 0; x < TileSize; x++)
            {
                dRow[x * 3 + 2] = (byte)Math.Clamp(outSpan[rowOff + x] * scale, 0f, 255f);
                dRow[x * 3 + 1] = (byte)Math.Clamp(outSpan[hw + rowOff + x] * scale, 0f, 255f);
                dRow[x * 3 + 0] = (byte)Math.Clamp(outSpan[2 * hw + rowOff + x] * scale, 0f, 255f);
            }
        }

        return outBgr;
    }

    private static unsafe int[] ReadBitmapPixels(Bitmap src)
    {
        int w = src.Width, h = src.Height;
        int[] pixels = new int[w * h];
        var data = src.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            fixed (int* dstPtr = pixels)
            {
                byte* srcBase = (byte*)data.Scan0;
                int srcStride = data.Stride;
                int rowBytes = w * 4;
                for (int y = 0; y < h; y++)
                    Buffer.MemoryCopy(srcBase + (long)y * srcStride, (byte*)dstPtr + (long)y * rowBytes, rowBytes, rowBytes);
            }
        }
        finally { src.UnlockBits(data); }
        return pixels;
    }

    private static unsafe SKBitmap PixelsToPremulSkBitmap(int[] pixels, int w, int h)
    {
        var sk = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        byte* dstBase = (byte*)sk.GetPixels();
        int dstStride = sk.RowBytes;
        fixed (int* srcBase = pixels)
        {
            for (int y = 0; y < h; y++)
            {
                byte* s = (byte*)srcBase + (long)y * w * 4;
                byte* d = dstBase + (long)y * dstStride;
                for (int x = 0; x < w; x++)
                {
                    int px = x * 4;
                    byte a = s[px + 3];
                    if (a == 255)
                    {
                        d[px + 0] = s[px + 0];
                        d[px + 1] = s[px + 1];
                        d[px + 2] = s[px + 2];
                        d[px + 3] = 255;
                    }
                    else if (a == 0)
                    {
                        d[px + 0] = d[px + 1] = d[px + 2] = d[px + 3] = 0;
                    }
                    else
                    {
                        d[px + 0] = (byte)(s[px + 0] * a / 255);
                        d[px + 1] = (byte)(s[px + 1] * a / 255);
                        d[px + 2] = (byte)(s[px + 2] * a / 255);
                        d[px + 3] = a;
                    }
                }
            }
        }
        return sk;
    }

    private static unsafe Mat PixelsToBgrMat(int[] pixels, int w, int h)
    {
        var mat = new Mat(h, w, MatType.CV_8UC3);
        byte* dstBase = (byte*)mat.DataPointer;
        int dstStride = (int)mat.Step();
        fixed (int* srcBase = pixels)
        {
            for (int y = 0; y < h; y++)
            {
                byte* s = (byte*)srcBase + (long)y * w * 4;
                byte* d = dstBase + (long)y * dstStride;
                for (int x = 0; x < w; x++)
                {
                    d[x * 3 + 0] = s[x * 4 + 0];
                    d[x * 3 + 1] = s[x * 4 + 1];
                    d[x * 3 + 2] = s[x * 4 + 2];
                }
            }
        }
        return mat;
    }

    private static unsafe SKBitmap BitmapToPremulSkBitmap(Bitmap src)
    {
        int w = src.Width, h = src.Height;
        var sk = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        var data = src.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            byte* dstBase = (byte*)sk.GetPixels();
            int dstStride = sk.RowBytes;
            byte* srcBase = (byte*)data.Scan0;
            int srcStride = data.Stride;
            for (int y = 0; y < h; y++)
            {
                byte* s = srcBase + (long)y * srcStride;
                byte* d = dstBase + (long)y * dstStride;
                for (int x = 0; x < w; x++)
                {
                    int px = x * 4;
                    byte a = s[px + 3];
                    if (a == 255)
                    {
                        d[px + 0] = s[px + 0];
                        d[px + 1] = s[px + 1];
                        d[px + 2] = s[px + 2];
                        d[px + 3] = 255;
                    }
                    else if (a == 0)
                    {
                        d[px + 0] = d[px + 1] = d[px + 2] = d[px + 3] = 0;
                    }
                    else
                    {
                        d[px + 0] = (byte)(s[px + 0] * a / 255);
                        d[px + 1] = (byte)(s[px + 1] * a / 255);
                        d[px + 2] = (byte)(s[px + 2] * a / 255);
                        d[px + 3] = a;
                    }
                }
            }
        }
        finally { src.UnlockBits(data); }
        return sk;
    }

    private static unsafe Mat BitmapToBgrMat(Bitmap src)
    {
        int w = src.Width, h = src.Height;
        var mat = new Mat(h, w, MatType.CV_8UC3);
        var data = src.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            byte* srcBase = (byte*)data.Scan0;
            int srcStride = data.Stride;
            byte* dstBase = (byte*)mat.DataPointer;
            int dstStride = (int)mat.Step();
            for (int y = 0; y < h; y++)
            {
                byte* s = srcBase + (long)y * srcStride;
                byte* d = dstBase + (long)y * dstStride;
                for (int x = 0; x < w; x++)
                {
                    d[x * 3 + 0] = s[x * 4 + 0];
                    d[x * 3 + 1] = s[x * 4 + 1];
                    d[x * 3 + 2] = s[x * 4 + 2];
                }
            }
        }
        finally { src.UnlockBits(data); }
        return mat;
    }
}
