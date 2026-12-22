using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using ScreenCaptureTool.Platform;

namespace ScreenCaptureTool.Core.Capture
{
    /// <summary>
    /// 从当前 Windows 光标主题的 .cur / .ani 原始文件读取高清帧并预乘缩放，
    /// 避免 GetIconInfo 返回已被系统从 32px 放大/模糊过的中间位图，导致高分屏或放大指针后出现明显锯齿。
    /// </summary>
    internal static class HighDpiCursorLoader
    {
        private const int MaxCursorFileBytes = 8 * 1024 * 1024;
        private const int MaxCacheEntries = 32;
        private const int ColorDiffThreshold = 75;

        private static readonly (int Idc, string RegName)[] StandardCursors =
        {
            (32512, "Arrow"),
            (32513, "IBeam"),
            (32514, "Wait"),
            (32515, "Crosshair"),
            (32516, "UpArrow"),
            (32642, "SizeNWSE"),
            (32643, "SizeNESW"),
            (32644, "SizeWE"),
            (32645, "SizeNS"),
            (32646, "SizeAll"),
            (32648, "No"),
            (32649, "Hand"),
            (32650, "AppStarting"),
            (32651, "Help"),
            (32671, "Pin"),
            (32672, "Person"),
        };

        private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        private readonly record struct CacheKey(string Path, long LastWriteTicks, int TargetW, int TargetH);

        private sealed class CachedCursor
        {
            public required byte[] PremulPixels { get; init; }
            public required int Width { get; init; }
            public required int Height { get; init; }
            public required int HotX { get; init; }
            public required int HotY { get; init; }
            public required bool HasOpaqueStats { get; init; }
            public required double MeanR { get; init; }
            public required double MeanG { get; init; }
            public required double MeanB { get; init; }
        }

        private readonly record struct CurFrameCandidate(
            int Width,
            int Height,
            int HotX,
            int HotY,
            int Offset,
            int Length,
            bool IsPng);

        private static readonly object CacheLock = new();
        private static readonly Dictionary<CacheKey, CachedCursor> Cache = new();

        public static bool TryLoadHighDpiCursor(
            nint cursorHandle,
            Bitmap liveFallbackBmp,
            int targetW,
            int targetH,
            out Bitmap? bitmap,
            out int hotX,
            out int hotY)
        {
            bitmap = null;
            hotX = 0;
            hotY = 0;

            if (cursorHandle == 0 || liveFallbackBmp == null || targetW <= 0 || targetH <= 0)
                return false;

            try
            {
                string? regName = ResolveStandardCursorRegName(cursorHandle);
                if (regName == null)
                    return false;

                string? fullPath = ResolveCursorFilePath(regName);
                if (string.IsNullOrEmpty(fullPath))
                    return false;

                long lastWriteTicks = File.GetLastWriteTimeUtc(fullPath).Ticks;
                var key = new CacheKey(fullPath, lastWriteTicks, targetW, targetH);

                CachedCursor? cached;
                lock (CacheLock)
                {
                    Cache.TryGetValue(key, out cached);
                }

                if (cached == null)
                {
                    cached = LoadAndRasterize(fullPath, liveFallbackBmp.Width, targetW, targetH);
                    if (cached == null)
                        return false;

                    lock (CacheLock)
                    {
                        if (Cache.Count >= MaxCacheEntries)
                            Cache.Clear();
                        Cache[key] = cached;
                    }
                }

                // 视觉兼容性校验：若用户在「辅助功能 → 鼠标指针」改过自定义颜色（如高亮绿/紫），
                // 避免用原始主题色覆盖系统实时渲染的着色光标。
                if (cached.HasOpaqueStats && TryComputeOpaqueMeanRgb(liveFallbackBmp, out double liveR, out double liveG, out double liveB))
                {
                    double diff = Math.Abs(liveR - cached.MeanR)
                                + Math.Abs(liveG - cached.MeanG)
                                + Math.Abs(liveB - cached.MeanB);
                    if (diff > ColorDiffThreshold)
                        return false;
                }

                bitmap = MaterializeBitmap(cached.PremulPixels, cached.Width, cached.Height);
                hotX = cached.HotX;
                hotY = cached.HotY;
                return true;
            }
            catch
            {
                bitmap?.Dispose();
                bitmap = null;
                hotX = 0;
                hotY = 0;
                return false;
            }
        }

        private static string? ResolveStandardCursorRegName(nint cursorHandle)
        {
            foreach (var entry in StandardCursors)
            {
                if (NativeMethods.LoadCursorW(0, entry.Idc) == cursorHandle)
                    return entry.RegName;
            }
            return null;
        }

        private static string? ResolveCursorFilePath(string regName)
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Cursors");
            if (key?.GetValue(regName) is not string raw || string.IsNullOrWhiteSpace(raw))
                return null;

            string expanded = Environment.ExpandEnvironmentVariables(raw.Trim());
            return File.Exists(expanded) ? expanded : null;
        }

        private static CachedCursor? LoadAndRasterize(string fullPath, int liveFallbackWidth, int targetW, int targetH)
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists || info.Length <= 0 || info.Length > MaxCursorFileBytes)
                return null;

            byte[] fileBytes = File.ReadAllBytes(fullPath);
            byte[]? curBytes = ExtractCurBytes(fileBytes);
            if (curBytes == null || curBytes.Length < 6)
                return null;

            // ICONDIR: reserved(2)==0, type(2)==2(cursor), count(2)>=1
            ushort reserved = ReadUInt16LE(curBytes, 0);
            ushort type = ReadUInt16LE(curBytes, 2);
            ushort count = ReadUInt16LE(curBytes, 4);
            if (reserved != 0 || type != 2 || count == 0)
                return null;

            if (6 + count * 16 > curBytes.Length)
                return null;

            var candidates = new List<CurFrameCandidate>(count);
            for (int i = 0; i < count; i++)
            {
                int entryOff = 6 + i * 16;
                int w = curBytes[entryOff] == 0 ? 256 : curBytes[entryOff];
                int h = curBytes[entryOff + 1] == 0 ? 256 : curBytes[entryOff + 1];
                int entryHotX = ReadUInt16LE(curBytes, entryOff + 4);
                int entryHotY = ReadUInt16LE(curBytes, entryOff + 6);
                uint bytesInRes = ReadUInt32LE(curBytes, entryOff + 8);
                uint imageOffset = ReadUInt32LE(curBytes, entryOff + 12);

                if (bytesInRes == 0 || imageOffset > (uint)curBytes.Length || bytesInRes > (uint)curBytes.Length - imageOffset)
                    continue;

                int off = (int)imageOffset;
                int len = (int)bytesInRes;

                if (StartsWithPng(curBytes, off, len))
                {
                    candidates.Add(new CurFrameCandidate(w, h, entryHotX, entryHotY, off, len, IsPng: true));
                    continue;
                }

                if (len < 40) continue;
                uint biSize = ReadUInt32LE(curBytes, off);
                ushort biBitCount = ReadUInt16LE(curBytes, off + 14);
                uint biCompression = ReadUInt32LE(curBytes, off + 16);
                if (biSize >= 40 && biCompression == 0 && biBitCount == 32)
                {
                    candidates.Add(new CurFrameCandidate(w, h, entryHotX, entryHotY, off, len, IsPng: false));
                }
            }

            if (candidates.Count == 0)
                return null;

            if (!TrySelectBestFrame(candidates, liveFallbackWidth, targetW, targetH, out var chosen))
                return null;

            using Bitmap? decoded = chosen.IsPng
                ? DecodePngToPremulBitmap(curBytes, chosen.Offset, chosen.Length)
                : DecodeDib32ToPremulBitmap(curBytes, chosen.Offset, chosen.Length, chosen.Width, chosen.Height);
            if (decoded == null)
                return null;

            int frameW = decoded.Width;
            int frameH = decoded.Height;
            int scaledHotX = (int)Math.Round(chosen.HotX * (double)targetW / frameW);
            int scaledHotY = (int)Math.Round(chosen.HotY * (double)targetH / frameH);

            Bitmap finalBmp;
            bool ownsFinal = false;
            if (frameW != targetW || frameH != targetH)
            {
                finalBmp = ScreenCapturer.ResampleCursorHighQuality(decoded, targetW, targetH);
                ownsFinal = true;
            }
            else
            {
                finalBmp = decoded;
            }

            try
            {
                byte[] pixels = CopyPremulPixels(finalBmp);
                bool hasStats = TryComputeOpaqueMeanRgb(pixels, out double meanR, out double meanG, out double meanB);
                return new CachedCursor
                {
                    PremulPixels = pixels,
                    Width = finalBmp.Width,
                    Height = finalBmp.Height,
                    HotX = scaledHotX,
                    HotY = scaledHotY,
                    HasOpaqueStats = hasStats,
                    MeanR = meanR,
                    MeanG = meanG,
                    MeanB = meanB,
                };
            }
            finally
            {
                if (ownsFinal)
                    finalBmp.Dispose();
            }
        }

        private static bool TrySelectBestFrame(
            List<CurFrameCandidate> candidates,
            int liveFallbackWidth,
            int targetW,
            int targetH,
            out CurFrameCandidate best)
        {
            // 1) 精确匹配目标尺寸
            foreach (var c in candidates)
            {
                if (c.Width == targetW && c.Height == targetH)
                {
                    best = c;
                    return true;
                }
            }

            // 2) 不小于目标尺寸的最小帧（优先下采样，例如 96×96 → 72×72）
            bool foundLarger = false;
            CurFrameCandidate bestLarger = default;
            int bestLargerArea = int.MaxValue;
            foreach (var c in candidates)
            {
                if (c.Width >= targetW && c.Height >= targetH)
                {
                    int area = c.Width * c.Height;
                    if (!foundLarger || area < bestLargerArea)
                    {
                        foundLarger = true;
                        bestLarger = c;
                        bestLargerArea = area;
                    }
                }
            }
            if (foundLarger)
            {
                best = bestLarger;
                return true;
            }

            // 3) 严格高于 GetIconInfo 回退尺寸的最大帧
            bool foundBetter = false;
            CurFrameCandidate bestBetter = default;
            int bestBetterArea = -1;
            foreach (var c in candidates)
            {
                if (c.Width > liveFallbackWidth)
                {
                    int area = c.Width * c.Height;
                    if (!foundBetter || area > bestBetterArea)
                    {
                        foundBetter = true;
                        bestBetter = c;
                        bestBetterArea = area;
                    }
                }
            }
            if (foundBetter)
            {
                best = bestBetter;
                return true;
            }

            best = default;
            return false;
        }

        private static byte[]? ExtractCurBytes(byte[] fileBytes)
        {
            if (fileBytes.Length >= 12 && MatchFourCC(fileBytes, 0, "RIFF") && MatchFourCC(fileBytes, 8, "ACON"))
            {
                int pos = 12;
                int limit = fileBytes.Length;
                while (pos + 8 <= limit)
                {
                    uint chunkSize = ReadUInt32LE(fileBytes, pos + 4);
                    int dataStart = pos + 8;
                    if (chunkSize > (uint)(limit - dataStart))
                        break;

                    if (MatchFourCC(fileBytes, pos, "LIST") && chunkSize >= 4 && MatchFourCC(fileBytes, dataStart, "fram"))
                    {
                        int subPos = dataStart + 4;
                        int listEnd = dataStart + (int)chunkSize;
                        while (subPos + 8 <= listEnd)
                        {
                            uint subSize = ReadUInt32LE(fileBytes, subPos + 4);
                            int subDataStart = subPos + 8;
                            if (subSize > (uint)(listEnd - subDataStart))
                                break;

                            if (MatchFourCC(fileBytes, subPos, "icon") && subSize > 0)
                            {
                                var slice = new byte[subSize];
                                Buffer.BlockCopy(fileBytes, subDataStart, slice, 0, (int)subSize);
                                return slice;
                            }

                            int subStep = 8 + (int)subSize + ((int)subSize & 1);
                            if (subStep <= 0) break;
                            subPos += subStep;
                        }
                    }

                    int step = 8 + (int)chunkSize + ((int)chunkSize & 1);
                    if (step <= 0) break;
                    pos += step;
                }
                return null;
            }

            return fileBytes;
        }

        private static Bitmap? DecodePngToPremulBitmap(byte[] curBytes, int offset, int length)
        {
            using var ms = new MemoryStream(curBytes, offset, length, writable: false);
            using var loaded = new Bitmap(ms);
            int w = loaded.Width;
            int h = loaded.Height;
            if (w <= 0 || h <= 0) return null;

            var dst = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            var srcData = loaded.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            var dstData = dst.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            try
            {
                int rowBytes = w * 4;
                byte[] row = new byte[rowBytes];
                for (int y = 0; y < h; y++)
                {
                    Marshal.Copy(IntPtr.Add(srcData.Scan0, y * srcData.Stride), row, 0, rowBytes);
                    Marshal.Copy(row, 0, IntPtr.Add(dstData.Scan0, y * dstData.Stride), rowBytes);
                }
            }
            finally
            {
                loaded.UnlockBits(srcData);
                dst.UnlockBits(dstData);
            }
            return dst;
        }

        private static Bitmap? DecodeDib32ToPremulBitmap(byte[] curBytes, int offset, int length, int entryW, int entryH)
        {
            uint biSize = ReadUInt32LE(curBytes, offset);
            int biW = ReadInt32LE(curBytes, offset + 4);
            int biH = ReadInt32LE(curBytes, offset + 8);
            int w = biW > 0 ? biW : entryW;
            int h = biH != 0 ? Math.Abs(biH) / 2 : entryH;
            if (w <= 0 || h <= 0 || w != entryW || h != entryH)
                return null;

            bool bottomUp = biH > 0;
            int xorStart = offset + (int)biSize;
            int xorStride = w * 4;
            int xorSize = xorStride * h;
            if (xorStart < offset || xorStart + xorSize > offset + length)
                return null;

            byte[] bgra = new byte[xorSize];
            bool hasAlpha = false;
            for (int y = 0; y < h; y++)
            {
                int srcRow = bottomUp ? (h - 1 - y) : y;
                int srcOff = xorStart + srcRow * xorStride;
                int dstOff = y * xorStride;
                Buffer.BlockCopy(curBytes, srcOff, bgra, dstOff, xorStride);
                if (!hasAlpha)
                {
                    for (int x = 3; x < xorStride; x += 4)
                    {
                        if (bgra[dstOff + x] != 0)
                        {
                            hasAlpha = true;
                            break;
                        }
                    }
                }
            }

            if (!hasAlpha)
            {
                int andStart = xorStart + xorSize;
                int andStride = ((w + 31) / 32) * 4;
                int andSize = andStride * h;
                if (andStart + andSize <= offset + length)
                {
                    for (int y = 0; y < h; y++)
                    {
                        int srcRow = bottomUp ? (h - 1 - y) : y;
                        int maskRowOff = andStart + srcRow * andStride;
                        int dstRowOff = y * xorStride;
                        for (int x = 0; x < w; x++)
                        {
                            bool transparent = ((curBytes[maskRowOff + (x >> 3)] >> (7 - (x & 7))) & 1) != 0;
                            bgra[dstRowOff + x * 4 + 3] = transparent ? (byte)0 : (byte)255;
                        }
                    }
                }
            }

            // 预乘 Alpha，供后续 HighQualityBicubic 缩放与 Avalonia/GDI+ 合成使用
            PremultiplyBgraInPlace(bgra);

            return MaterializeBitmap(bgra, w, h);
        }

        internal static void PremultiplyBgraInPlace(byte[] bgra)
        {
            for (int i = 0; i < bgra.Length; i += 4)
            {
                int a = bgra[i + 3];
                if (a == 0)
                {
                    bgra[i] = 0;
                    bgra[i + 1] = 0;
                    bgra[i + 2] = 0;
                }
                else if (a < 255)
                {
                    bgra[i] = (byte)((bgra[i] * a + 127) / 255);
                    bgra[i + 1] = (byte)((bgra[i + 1] * a + 127) / 255);
                    bgra[i + 2] = (byte)((bgra[i + 2] * a + 127) / 255);
                }
            }
        }

        private static byte[] CopyPremulPixels(Bitmap bmp)
        {
            int w = bmp.Width;
            int h = bmp.Height;
            int rowBytes = w * 4;
            byte[] pixels = new byte[rowBytes * h];
            BitmapData data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                for (int y = 0; y < h; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), pixels, y * rowBytes, rowBytes);
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }
            return pixels;
        }

        private static Bitmap MaterializeBitmap(byte[] premulPixels, int width, int height)
        {
            var bmp = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
            BitmapData data = bmp.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            try
            {
                int rowBytes = width * 4;
                for (int y = 0; y < height; y++)
                {
                    Marshal.Copy(premulPixels, y * rowBytes, IntPtr.Add(data.Scan0, y * data.Stride), rowBytes);
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }
            return bmp;
        }

        private static bool TryComputeOpaqueMeanRgb(Bitmap bmp, out double meanR, out double meanG, out double meanB)
        {
            byte[] pixels = CopyPremulPixels(bmp);
            return TryComputeOpaqueMeanRgb(pixels, out meanR, out meanG, out meanB);
        }

        private static bool TryComputeOpaqueMeanRgb(byte[] premulPixels, out double meanR, out double meanG, out double meanB)
        {
            double sumR = 0, sumG = 0, sumB = 0;
            int count = 0;
            for (int i = 0; i < premulPixels.Length; i += 4)
            {
                int a = premulPixels[i + 3];
                if (a < 128) continue;
                // 反预乘还原视觉 RGB，避免半透明边缘偏移均值
                sumB += premulPixels[i] * 255.0 / a;
                sumG += premulPixels[i + 1] * 255.0 / a;
                sumR += premulPixels[i + 2] * 255.0 / a;
                count++;
            }
            if (count == 0)
            {
                meanR = meanG = meanB = 0;
                return false;
            }
            meanR = sumR / count;
            meanG = sumG / count;
            meanB = sumB / count;
            return true;
        }

        private static bool StartsWithPng(byte[] data, int offset, int length)
        {
            if (length < PngSignature.Length) return false;
            for (int i = 0; i < PngSignature.Length; i++)
            {
                if (data[offset + i] != PngSignature[i]) return false;
            }
            return true;
        }

        private static bool MatchFourCC(byte[] data, int offset, string fourCC)
        {
            return data[offset] == (byte)fourCC[0]
                && data[offset + 1] == (byte)fourCC[1]
                && data[offset + 2] == (byte)fourCC[2]
                && data[offset + 3] == (byte)fourCC[3];
        }

        private static ushort ReadUInt16LE(byte[] data, int offset) =>
            (ushort)(data[offset] | (data[offset + 1] << 8));

        private static uint ReadUInt32LE(byte[] data, int offset) =>
            (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));

        private static int ReadInt32LE(byte[] data, int offset) =>
            unchecked((int)ReadUInt32LE(data, offset));
    }
}
