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
/// 离线神经网络图片修复服务（LaMa 2025jan ONNX）。
/// 采用局部 512×512 聚类 Tile + Reflect101 边界镜像 + 掩膜羽化回贴，
/// 仅修改文字笔画掩膜内像素，非文字区域保持 100% 原画质无损。
/// </summary>
public sealed class NeuralInpaintingService : IDisposable
{
    public static NeuralInpaintingService Instance { get; } = new();

    public const string ModelFileName = "inpainting_lama_2025jan.onnx";
    public const int TileSize = 512;
    private const int SingleTileMaxSpan = 768;
    private const int MergeMaxSpan = 640;

    private readonly object _syncLock = new();
    private InferenceSession? _session;
    private string? _loadedModelPath;
    private string _imageInputName = "image";
    private string _maskInputName = "mask";
    private bool _disposed;

    private NeuralInpaintingService() { }

    /// <summary>模型文件当前是否已在本地就绪（支持按需组件目录及旧版手动目录回退）。</summary>
    public bool IsModelAvailable => GetModelPath() != null;

    /// <summary>获取模型绝对路径；未安装返回 null。</summary>
    public static string? GetModelPath()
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

    /// <summary>卸载并释放已加载的 LaMa ONNX 会话（供卸载组件或退出时调用）。</summary>
    public void UnloadModels()
    {
        lock (_syncLock)
        {
            try { _session?.Dispose(); } catch { }
            _session = null;
            _loadedModelPath = null;
        }
    }

    public void Dispose()
    {
        lock (_syncLock)
        {
            if (_disposed) return;
            _disposed = true;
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
            int threads = Math.Clamp(Environment.ProcessorCount / 2, 4, 8);
            var options = new SessionOptions
            {
                IntraOpNumThreads = threads,
                InterOpNumThreads = 1,
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_BASIC,
                EnableCpuMemArena = true,
                EnableMemoryPattern = true,
                LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
            };

            var session = new InferenceSession(path, options);
            var keys = session.InputMetadata.Keys.ToList();
            _imageInputName = keys.FirstOrDefault(k =>
                k.Contains("img", StringComparison.OrdinalIgnoreCase) ||
                k.Contains("image", StringComparison.OrdinalIgnoreCase)) ?? keys[0];
            _maskInputName = keys.FirstOrDefault(k =>
                k.Contains("mask", StringComparison.OrdinalIgnoreCase)) ?? keys[1];

            _session = session;
            _loadedModelPath = path;
            sw.Stop();
            AppLogger.Info($"[图片修复] LaMa 会话就绪 线程={threads} 耗时={sw.ElapsedMilliseconds}ms");
            return session;
        }
    }

    /// <summary>
    /// 对 <paramref name="fullMask"/> 标出的文字笔画区域执行局部 512×512 聚类 LaMa 修复，
    /// 返回与原图同尺寸的 <see cref="SKBitmap"/>（非掩膜区域逐像素原样保留）。
    /// </summary>
    public unsafe SKBitmap InpaintToSkBitmap(Bitmap sourceBitmap, byte[] fullMask, IReadOnlyList<Rectangle> maskBoxes,
        CancellationToken ct = default)
    {
        if (sourceBitmap == null) throw new ArgumentNullException(nameof(sourceBitmap));
        int w = sourceBitmap.Width;
        int h = sourceBitmap.Height;
        if (fullMask.Length != w * h)
            throw new ArgumentException("掩膜尺寸与原图不匹配。", nameof(fullMask));

        var result = BitmapToPremulSkBitmap(sourceBitmap);
        if (maskBoxes == null || maskBoxes.Count == 0)
            return result;

        var sw = Stopwatch.StartNew();
        try
        {
            var tiles = BuildClusters(maskBoxes, w, h);
            if (tiles.Count == 0)
                return result;

            var session = GetOrCreateSession();

            using var srcBgr = BitmapToBgrMat(sourceBitmap);
            using var maskMat = new Mat(h, w, MatType.CV_8UC1);
            Marshal.Copy(fullMask, 0, maskMat.Data, fullMask.Length);

            IntPtr dstPtr = result.GetPixels();
            int dstStride = result.RowBytes;

            for (int ti = 0; ti < tiles.Count; ti++)
            {
                ct.ThrowIfCancellationRequested();
                var clusterObj = tiles[ti];
                Rectangle cluster = clusterObj.Rect;
                if (cluster.Width <= 0 || cluster.Height <= 0) continue;

                // 计算实际推理裁剪框：≤512 时居中扩展至 512×512 获取最大上下文；>512 时等比下采样。
                bool scaled = cluster.Width > TileSize || cluster.Height > TileSize;
                int cropX, cropY, cropW, cropH;
                if (!scaled)
                {
                    cropW = TileSize;
                    cropH = TileSize;
                    cropX = cluster.X + (cluster.Width - TileSize) / 2;
                    cropY = cluster.Y + (cluster.Height - TileSize) / 2;
                    // 若整图该维度足够 512，尽量平移回图内，减少镜像填充。
                    if (w >= TileSize) cropX = Math.Clamp(cropX, 0, w - TileSize);
                    if (h >= TileSize) cropY = Math.Clamp(cropY, 0, h - TileSize);
                }
                else
                {
                    cropX = cluster.X;
                    cropY = cluster.Y;
                    cropW = cluster.Width;
                    cropH = cluster.Height;
                }

                // 源图区域 + Reflect101 越界填充
                int validL = Math.Max(0, cropX);
                int validT = Math.Max(0, cropY);
                int validR = Math.Min(w, cropX + cropW);
                int validB = Math.Min(h, cropY + cropH);
                if (validR <= validL || validB <= validT) continue;

                var validRect = new Rect(validL, validT, validR - validL, validB - validT);
                int padL = validL - cropX;
                int padT = validT - cropY;
                int padR = (cropX + cropW) - validR;
                int padB = (cropY + cropH) - validB;

                using var srcRoi = new Mat(srcBgr, validRect);
                using var maskRoi = new Mat(maskMat, validRect);
                using var tileBgr = (padL > 0 || padT > 0 || padR > 0 || padB > 0)
                    ? new Mat()
                    : srcRoi.Clone();
                using var tileMask = (padL > 0 || padT > 0 || padR > 0 || padB > 0)
                    ? new Mat()
                    : maskRoi.Clone();

                if (padL > 0 || padT > 0 || padR > 0 || padB > 0)
                {
                    Cv2.CopyMakeBorder(srcRoi, tileBgr, padT, padB, padL, padR, BorderTypes.Reflect101);
                    Cv2.CopyMakeBorder(maskRoi, tileMask, padT, padB, padL, padR, BorderTypes.Constant, Scalar.Black);
                }

                if (Cv2.CountNonZero(tileMask) == 0) continue;

                using var inputBgr = scaled ? new Mat() : tileBgr.Clone();
                using var inputMask = scaled ? new Mat() : tileMask.Clone();
                if (scaled)
                {
                    Cv2.Resize(tileBgr, inputBgr, new OpenCvSharp.Size(TileSize, TileSize), 0, 0, InterpolationFlags.Area);
                    Cv2.Resize(tileMask, inputMask, new OpenCvSharp.Size(TileSize, TileSize), 0, 0, InterpolationFlags.Nearest);
                }

                using var outBgr512 = RunLamaTile(session, inputBgr, inputMask);
                using var outBgr = scaled ? new Mat() : outBgr512.Clone();
                if (scaled)
                {
                    Cv2.Resize(outBgr512, outBgr, new OpenCvSharp.Size(cropW, cropH), 0, 0, InterpolationFlags.Cubic);
                }

                // 构建本 Tile 独占归属掩膜（仅允许回贴属于当前 cluster.Members 的像素，彻底消除跨 Tile 硬接缝）
                using var ownMask = new Mat(tileMask.Rows, tileMask.Cols, MatType.CV_8UC1, Scalar.Black);
                foreach (var mem in clusterObj.Members)
                {
                    int mx0 = Math.Clamp(mem.Left - 1 - cropX, 0, ownMask.Cols - 1);
                    int my0 = Math.Clamp(mem.Top - 1 - cropY, 0, ownMask.Rows - 1);
                    int mx1 = Math.Clamp(mem.Right + 1 - cropX, mx0, ownMask.Cols);
                    int my1 = Math.Clamp(mem.Bottom + 1 - cropY, my0, ownMask.Rows);
                    if (mx1 > mx0 && my1 > my0)
                        Cv2.Rectangle(ownMask, new Rect(mx0, my0, mx1 - mx0, my1 - my0), Scalar.White, -1);
                }
                Cv2.BitwiseAnd(ownMask, tileMask, ownMask);

                // 轻度羽化回贴：仅对本 Tile 归属掩膜覆盖及其 1~2px 过渡边写入，非文字区域与邻 Tile 像素原样不动。
                using var featherMask = new Mat();
                Cv2.GaussianBlur(ownMask, featherMask, new OpenCvSharp.Size(3, 3), 0.9);

                byte* inpaintBase = (byte*)outBgr.DataPointer;
                int inpaintStep = (int)outBgr.Step();
                byte* alphaBase = (byte*)featherMask.DataPointer;
                int alphaStep = (int)featherMask.Step();
                byte* rawMaskBase = (byte*)ownMask.DataPointer;
                int rawMaskStep = (int)ownMask.Step();
                byte* outBase = (byte*)dstPtr;

                for (int y = validT; y < validB; y++)
                {
                    int ty = y - cropY;
                    byte* ipRow = inpaintBase + (long)ty * inpaintStep;
                    byte* aRow = alphaBase + (long)ty * alphaStep;
                    byte* rmRow = rawMaskBase + (long)ty * rawMaskStep;
                    byte* dstRow = outBase + (long)y * dstStride;

                    for (int x = validL; x < validR; x++)
                    {
                        int tx = x - cropX;
                        byte rawA = rmRow[tx];
                        byte softA = aRow[tx];
                        if (rawA == 0 && softA == 0) continue;

                        float alpha = rawA > 127 ? 1.0f : softA / 255.0f;
                        int px = x * 4;
                        byte dstA = dstRow[px + 3];
                        if (dstA == 0) continue;

                        // BGRA Premul 混合：保持原始 Alpha 不变（不破坏透明贴图边缘）
                        float inv = 1.0f - alpha;
                        byte nb = ipRow[tx * 3 + 0];
                        byte ng = ipRow[tx * 3 + 1];
                        byte nr = ipRow[tx * 3 + 2];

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

            result.NotifyPixelsChanged();
            sw.Stop();
            AppLogger.Info($"[图片修复] 完成 尺寸={w}x{h} 文本块={maskBoxes.Count} Tile数={tiles.Count} 耗时={sw.ElapsedMilliseconds}ms");
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private unsafe Mat RunLamaTile(InferenceSession session, Mat bgr512, Mat mask512)
    {
        const int hw = TileSize * TileSize;
        var imgTensor = new DenseTensor<float>(new[] { 1, 3, TileSize, TileSize });
        var maskTensor = new DenseTensor<float>(new[] { 1, 1, TileSize, TileSize });
        var imgSpan = imgTensor.Buffer.Span;
        var mSpan = maskTensor.Buffer.Span;

        byte* srcBase = (byte*)bgr512.DataPointer;
        int srcStep = (int)bgr512.Step();
        byte* mBase = (byte*)mask512.DataPointer;
        int mStep = (int)mask512.Step();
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

        using var outputs = session.Run(inputs);
        var outTensor = outputs.First().AsTensor<float>();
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

    private sealed class TileCluster
    {
        public Rectangle Rect;
        public List<Rectangle> Members = new();
    }

    private static List<TileCluster> BuildClusters(IReadOnlyList<Rectangle> maskBoxes, int imgW, int imgH)
    {
        var bounds = new Rectangle(0, 0, imgW, imgH);
        var validMembers = new List<Rectangle>(maskBoxes.Count);
        Rectangle allUnion = Rectangle.Empty;

        foreach (var raw in maskBoxes)
        {
            var r = Rectangle.Intersect(raw, bounds);
            if (r.Width <= 0 || r.Height <= 0) continue;
            validMembers.Add(r);
            allUnion = allUnion.IsEmpty ? r : Rectangle.Union(allUnion, r);
        }

        if (validMembers.Count == 0)
            return new List<TileCluster>();

        // 整体文字跨度 <= 768px 时合并为单个 Tile 一次推理，彻底消除跨 Tile 硬接缝并显著提速
        var globalRect = Rectangle.Intersect(Rectangle.Inflate(allUnion, 48, 48), bounds);
        if (globalRect.Width <= SingleTileMaxSpan && globalRect.Height <= SingleTileMaxSpan)
        {
            var singleRect = (imgW <= SingleTileMaxSpan && imgH <= SingleTileMaxSpan) ? bounds : globalRect;
            return new List<TileCluster> { new() { Rect = singleRect, Members = validMembers } };
        }

        var clusters = new List<TileCluster>(validMembers.Count);
        foreach (var r in validMembers)
        {
            int pad = Math.Clamp(Math.Max(r.Width, r.Height) / 3, 24, 56);
            var padded = Rectangle.Intersect(Rectangle.Inflate(r, pad, pad), bounds);
            if (padded.Width <= 0 || padded.Height <= 0) continue;
            clusters.Add(new TileCluster { Rect = padded, Members = new List<Rectangle> { r } });
        }

        // 空间最佳拟合合并：每轮挑选合并后包围盒仍可放入 MergeMaxSpan 且面积最小的一对。
        while (clusters.Count > 1)
        {
            int bestI = -1, bestJ = -1;
            long bestArea = long.MaxValue;
            Rectangle bestUnion = Rectangle.Empty;

            for (int i = 0; i < clusters.Count; i++)
            {
                for (int j = i + 1; j < clusters.Count; j++)
                {
                    var u = Rectangle.Union(clusters[i].Rect, clusters[j].Rect);
                    if (u.Width <= MergeMaxSpan && u.Height <= MergeMaxSpan)
                    {
                        long area = (long)u.Width * u.Height;
                        if (area < bestArea)
                        {
                            bestArea = area;
                            bestI = i;
                            bestJ = j;
                            bestUnion = u;
                        }
                    }
                }
            }

            if (bestI < 0) break;
            clusters[bestI].Rect = bestUnion;
            clusters[bestI].Members.AddRange(clusters[bestJ].Members);
            clusters.RemoveAt(bestJ);
        }

        return clusters;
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
