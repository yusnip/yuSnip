#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ScreenCaptureTool.Core.Deps;

namespace ScreenCaptureTool.Core.Translation;

/// <summary>
/// 轻量本地翻译引擎（Mozilla Bergamot / Firefox 离线翻译引擎，intgemm 8-bit 量化，纯 CPU 毫秒级）。
/// 支持 <b>英语 ↔ 简体中文双向互译</b>（enzh v2.2 + zhen v2.1），零外部运行库依赖，空闲自动卸载并释放原生库。
/// </summary>
public sealed unsafe class BergamotService : IDisposable
{
    public static BergamotService Instance { get; } = new();

    public const string DllFileName = "bergamot.dll";
    public const string EnZhConfigFileName = "config.enzh.yml";
    public const string ZhEnConfigFileName = "config.zhen.yml";

    private static readonly string[] RequiredFiles =
    {
        DllFileName,
        EnZhConfigFileName,
        "model.enzh.intgemm.alphas.bin",
        "srcvocab.enzh.spm",
        "trgvocab.enzh.spm",
        "lex.50.50.enzh.s2t.bin",
        ZhEnConfigFileName,
        "model.zhen.intgemm.alphas.bin",
        "vocab.zhen.spm",
        "lex.50.50.zhen.s2t.bin",
    };

    private readonly object _lock = new();
    private IntPtr _lib;
    private delegate* unmanaged[Cdecl]<IntPtr*, int, IntPtr> _fnInit;
    private delegate* unmanaged[Cdecl]<IntPtr, void> _fnFree;
    private delegate* unmanaged[Cdecl]<IntPtr, IntPtr*, nuint, byte, IntPtr> _fnTranslateMulti;
    private delegate* unmanaged[Cdecl]<IntPtr, void> _fnFreeTranslations;
    private IntPtr _enZhHandle;
    private IntPtr _zhEnHandle;
    private string? _loadedDir;
    private int _activeCalls;
    private int _lastIdleMinutes = 3;
    private Timer? _idleTimer;
    private bool _disposed;

    private BergamotService() { }

    public bool IsModelAvailable => GetModelDir() != null;

    public static string? GetModelDir()
    {
        try
        {
            string? dll = DependencyManager.FilePath(DepIds.MtLite, DllFileName);
            if (!string.IsNullOrEmpty(dll))
            {
                string dir = Path.GetDirectoryName(dll)!;
                if (HasAllFiles(dir)) return dir;
            }

            string fallback = Path.Combine(AppSettings.SettingsDirectory, "mt-lite");
            if (HasAllFiles(fallback)) return fallback;
        }
        catch { }
        return null;
    }

    private static bool HasAllFiles(string dir)
    {
        if (!Directory.Exists(dir)) return false;
        foreach (string name in RequiredFiles)
            if (!File.Exists(Path.Combine(dir, name))) return false;
        return true;
    }

    /// <summary>判断是否属于 Mozilla Bergamot 支持的语言方向（en ↔ zh）。</summary>
    public static bool IsSupportedDirection(string sample, string sourceLang, string targetLang, out bool isZhToEn)
    {
        isZhToEn = false;
        string src = (sourceLang ?? "").Trim().ToLowerInvariant();
        string tgt = (targetLang ?? "").Trim().ToLowerInvariant();

        bool tgtZh = tgt is "zh" or "zh-cn" or "zh-chs" or "zh-hans" or "cht" or "zh-tw" or "zh-cht";
        bool tgtEn = tgt is "en" or "en-us" or "en-gb";
        if (!tgtZh && !tgtEn) return false;

        if (src is "ja" or "ko" or "fr" or "de" or "es" or "pt" or "ru" or "it" or "th" or "vi" or "ar" or "tr" or "id" or "ms")
            return false;

        // 拒绝明显日文假名 / 韩文谚文
        for (int i = 0; i < sample.Length; i++)
        {
            char c = sample[i];
            if ((c >= '\u3040' && c <= '\u30FF') || (c >= '\uAC00' && c <= '\uD7AF'))
                return false;
        }

        isZhToEn = tgtEn;
        if (src is "en" or "en-us" or "en-gb" && tgtZh) { isZhToEn = false; return true; }
        if (src is "zh" or "zh-cn" or "zh-chs" or "zh-hans" or "cht" or "zh-tw" or "zh-cht" && tgtEn) { isZhToEn = true; return true; }
        if (src is "auto" or "") return true;
        return false;
    }

    /// <summary>释放原生模型句柄与 bergamot.dll（卸载组件、空闲超时或退出时调用）。</summary>
    public void UnloadModels()
    {
        lock (_lock)
        {
            _idleTimer?.Dispose();
            _idleTimer = null;
            if (_fnFree != null)
            {
                if (_enZhHandle != IntPtr.Zero) { try { _fnFree(_enZhHandle); } catch { } _enZhHandle = IntPtr.Zero; }
                if (_zhEnHandle != IntPtr.Zero) { try { _fnFree(_zhEnHandle); } catch { } _zhEnHandle = IntPtr.Zero; }
            }
            _fnInit = null;
            _fnFree = null;
            _fnTranslateMulti = null;
            _fnFreeTranslations = null;
            if (_lib != IntPtr.Zero)
            {
                try { NativeLibrary.Free(_lib); } catch { }
                _lib = IntPtr.Zero;
            }
            _loadedDir = null;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        UnloadModels();
    }

    public Task<TextTranslationResult> TranslateTextAsync(
        string text, string sourceLang, string targetLang, int idleMinutes, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(text)) return TextTranslationResult.Ok(string.Empty);
            if (!IsModelAvailable)
                return TextTranslationResult.Fail("MODEL_NOT_INSTALLED", "尚未下载轻量离线包（Mozilla Bergamot）");
            if (!IsSupportedDirection(text, sourceLang, targetLang, out bool zhToEn))
                return TextTranslationResult.Fail("UNSUPPORTED_LANGUAGE",
                    "Mozilla Bergamot 轻量包仅支持中英双向互译。请切换「腾讯混元 Hy-MT3（102 语种）」或微软翻译。");

            EnterCall(idleMinutes);
            try
            {
                var lines = text.Replace("\r", "").Split('\n');
                var nonEmptyIdx = new List<int>(lines.Length);
                var inputs = new List<string>(lines.Length);
                for (int i = 0; i < lines.Length; i++)
                {
                    if (!string.IsNullOrWhiteSpace(lines[i]))
                    {
                        nonEmptyIdx.Add(i);
                        inputs.Add(lines[i].Trim());
                    }
                }
                if (inputs.Count == 0) return TextTranslationResult.Ok(string.Empty);

                string[] translated = TranslateCore(inputs.ToArray(), zhToEn);
                var outLines = new string[lines.Length];
                Array.Fill(outLines, string.Empty);
                for (int i = 0; i < nonEmptyIdx.Count; i++)
                    outLines[nonEmptyIdx[i]] = translated[i];

                return TextTranslationResult.Ok(string.Join('\n', outLines), zhToEn ? "zh" : "en");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLogger.Warn($"[本地翻译·Bergamot] 文本翻译异常：{ex.Message}");
                return TextTranslationResult.Fail("LOCAL_MT_ERROR", ex.Message);
            }
            finally
            {
                ExitCall();
            }
        }, ct);
    }

    public Task<TextSegmentsTranslationResult> TranslateBatchAsync(
        IReadOnlyList<string> segments, string sourceLang, string targetLang, int idleMinutes, CancellationToken ct = default,
        Action<int, string>? onUnitCompleted = null)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (segments.Count == 0)
                return new TextSegmentsTranslationResult { Success = true, Translations = Array.Empty<string>() };
            if (!IsModelAvailable)
                return TextSegmentsTranslationResult.Fail("MODEL_NOT_INSTALLED", "尚未下载轻量离线包（Mozilla Bergamot）");
            string sample = string.Join(' ', segments);
            if (!IsSupportedDirection(sample, sourceLang, targetLang, out bool zhToEn))
                return TextSegmentsTranslationResult.Fail("UNSUPPORTED_LANGUAGE",
                    "Mozilla Bergamot 轻量包仅支持中英双向互译。请切换「腾讯混元 Hy-MT3（102 语种）」或微软翻译。");

            EnterCall(idleMinutes);
            try
            {
                const int chunkSize = 12;
                var outputs = new string[segments.Count];
                for (int start = 0; start < segments.Count; start += chunkSize)
                {
                    ct.ThrowIfCancellationRequested();
                    int len = Math.Min(chunkSize, segments.Count - start);
                    var inputs = new string[len];
                    for (int k = 0; k < len; k++)
                        inputs[k] = string.IsNullOrWhiteSpace(segments[start + k]) ? "" : segments[start + k].Trim();

                    string[] chunkOut = TranslateCore(inputs, zhToEn);
                    for (int k = 0; k < len; k++)
                    {
                        outputs[start + k] = chunkOut[k];
                        onUnitCompleted?.Invoke(start + k, chunkOut[k]);
                    }
                }
                return new TextSegmentsTranslationResult { Success = true, Translations = outputs };
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLogger.Warn($"[本地翻译·Bergamot] 批量翻译异常：{ex.Message}");
                return TextSegmentsTranslationResult.Fail("LOCAL_MT_ERROR", ex.Message);
            }
            finally
            {
                ExitCall();
            }
        }, ct);
    }

    private string[] TranslateCore(string[] inputs, bool zhToEn)
    {
        lock (_lock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(BergamotService));
            EnsureLibraryAndHandleLocked(zhToEn);
            IntPtr handle = zhToEn ? _zhEnHandle : _enZhHandle;
            if (handle == IntPtr.Zero) throw new InvalidOperationException("Bergamot 模型句柄未初始化");

            var ptrs = new IntPtr[inputs.Length];
            try
            {
                for (int i = 0; i < inputs.Length; i++)
                    ptrs[i] = AllocUtf8(inputs[i]);

                fixed (IntPtr* pp = ptrs)
                {
                    IntPtr res = _fnTranslateMulti(handle, pp, (nuint)inputs.Length, 0);
                    if (res == IntPtr.Zero)
                        throw new InvalidOperationException("Bergamot 翻译返回空结果");
                    try
                    {
                        var output = new string[inputs.Length];
                        IntPtr* outArr = (IntPtr*)res;
                        for (int i = 0; i < inputs.Length; i++)
                            output[i] = string.IsNullOrEmpty(inputs[i]) ? "" : (Marshal.PtrToStringUTF8(outArr[i]) ?? "");
                        return output;
                    }
                    finally
                    {
                        _fnFreeTranslations(res);
                    }
                }
            }
            finally
            {
                for (int i = 0; i < ptrs.Length; i++)
                    if (ptrs[i] != IntPtr.Zero) Marshal.FreeHGlobal(ptrs[i]);
            }
        }
    }

    private void EnsureLibraryAndHandleLocked(bool zhToEn)
    {
        string dir = GetModelDir() ?? throw new FileNotFoundException("未找到 Mozilla Bergamot 模型文件");
        if (!string.Equals(_loadedDir, dir, StringComparison.OrdinalIgnoreCase))
        {
            UnloadModels();
            string dllPath = Path.Combine(dir, DllFileName);
            _lib = NativeLibrary.Load(dllPath);
            _fnInit = (delegate* unmanaged[Cdecl]<IntPtr*, int, IntPtr>)NativeLibrary.GetExport(_lib, "translator_initialize");
            _fnFree = (delegate* unmanaged[Cdecl]<IntPtr, void>)NativeLibrary.GetExport(_lib, "translator_free");
            _fnTranslateMulti = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr*, nuint, byte, IntPtr>)NativeLibrary.GetExport(_lib, "translator_translate_multiple");
            _fnFreeTranslations = (delegate* unmanaged[Cdecl]<IntPtr, void>)NativeLibrary.GetExport(_lib, "translator_free_translations");
            _loadedDir = dir;
        }

        if (zhToEn && _zhEnHandle == IntPtr.Zero)
        {
            IntPtr cfg = AllocUtf8(Path.Combine(dir, ZhEnConfigFileName));
            try { _zhEnHandle = _fnInit(&cfg, 1); }
            finally { Marshal.FreeHGlobal(cfg); }
            if (_zhEnHandle == IntPtr.Zero)
                throw new InvalidOperationException("初始化 Mozilla Bergamot (zh→en) 失败");
            AppLogger.Info("[本地翻译·Bergamot] 已加载 zh→en 模型");
        }
        else if (!zhToEn && _enZhHandle == IntPtr.Zero)
        {
            IntPtr cfg = AllocUtf8(Path.Combine(dir, EnZhConfigFileName));
            try { _enZhHandle = _fnInit(&cfg, 1); }
            finally { Marshal.FreeHGlobal(cfg); }
            if (_enZhHandle == IntPtr.Zero)
                throw new InvalidOperationException("初始化 Mozilla Bergamot (en→zh) 失败");
            AppLogger.Info("[本地翻译·Bergamot] 已加载 en→zh 模型");
        }
    }

    private static IntPtr AllocUtf8(string s)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(s);
        IntPtr p = Marshal.AllocHGlobal(bytes.Length + 1);
        Marshal.Copy(bytes, 0, p, bytes.Length);
        Marshal.WriteByte(p, bytes.Length, 0);
        return p;
    }

    private void EnterCall(int idleMinutes)
    {
        lock (_lock)
        {
            _activeCalls++;
            _lastIdleMinutes = idleMinutes;
            _idleTimer?.Dispose();
            _idleTimer = null;
        }
    }

    /// <summary>更新空闲释放策略；若当前空闲立即生效（0 在后台卸载释放内存，&gt;0 重置计时器，&lt;0 保持常驻）。</summary>
    public void ApplyIdlePolicyIfIdle(int idleMinutes)
    {
        bool unloadNow = false;
        lock (_lock)
        {
            _lastIdleMinutes = idleMinutes < 0 ? -1 : Math.Clamp(idleMinutes, 0, 60);
            if (_activeCalls > 0) return;
            bool loaded = _enZhHandle != IntPtr.Zero || _zhEnHandle != IntPtr.Zero;
            if (_lastIdleMinutes < 0)
            {
                _idleTimer?.Dispose();
                _idleTimer = null;
            }
            else if (_lastIdleMinutes == 0)
            {
                _idleTimer?.Dispose();
                _idleTimer = null;
                unloadNow = loaded;
            }
            else if (loaded)
            {
                _idleTimer?.Dispose();
                _idleTimer = new Timer(_ =>
                {
                    bool shouldUnload;
                    lock (_lock) shouldUnload = _activeCalls == 0 && _lastIdleMinutes > 0;
                    if (shouldUnload)
                    {
                        UnloadModels();
                        AppLogger.Info($"[本地翻译·Bergamot] 空闲 {_lastIdleMinutes} 分钟，已释放内存与原生库");
                    }
                }, null, TimeSpan.FromMinutes(_lastIdleMinutes), Timeout.InfiniteTimeSpan);
            }
        }
        if (unloadNow)
        {
            _ = Task.Run(() =>
            {
                bool shouldUnload;
                lock (_lock) shouldUnload = _activeCalls == 0 && _lastIdleMinutes == 0 && (_enZhHandle != IntPtr.Zero || _zhEnHandle != IntPtr.Zero);
                if (shouldUnload)
                {
                    UnloadModels();
                    AppLogger.Info("[本地翻译·Bergamot] 已按策略释放内存与原生库");
                }
            });
        }
    }

    private void ExitCall()
    {
        bool unloadNow = false;
        lock (_lock)
        {
            if (_activeCalls > 0) _activeCalls--;
            if (_activeCalls == 0 && (_enZhHandle != IntPtr.Zero || _zhEnHandle != IntPtr.Zero))
            {
                if (_lastIdleMinutes == 0)
                    unloadNow = true;
                else if (_lastIdleMinutes > 0)
                {
                    _idleTimer?.Dispose();
                    _idleTimer = new Timer(_ =>
                    {
                        bool shouldUnload;
                        lock (_lock) shouldUnload = _activeCalls == 0;
                        if (shouldUnload)
                        {
                            UnloadModels();
                            AppLogger.Info($"[本地翻译·Bergamot] 空闲 {_lastIdleMinutes} 分钟，已释放内存与原生库");
                        }
                    }, null, TimeSpan.FromMinutes(_lastIdleMinutes), Timeout.InfiniteTimeSpan);
                }
            }
        }
        if (unloadNow)
        {
            UnloadModels();
            AppLogger.Info("[本地翻译·Bergamot] 用完即释，已释放内存与原生库");
        }
    }
}
