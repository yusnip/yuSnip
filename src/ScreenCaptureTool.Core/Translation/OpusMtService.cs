#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using ScreenCaptureTool.Core.Deps;

namespace ScreenCaptureTool.Core.Translation;

/// <summary>
/// 轻量本地翻译引擎（Xenova/opus-mt-en-zh ONNX INT8，纯 C# SentencePiece Unigram 分词器，零额外运行库）。
/// <b>仅支持英语 → 中文</b>，不支持中译英或其他语言。
/// 内置防复读解码约束（禁用连续重复 token / 禁用重复 2-gram / 已见 token 惩罚 / 短句长度收紧）及空闲自动卸载。
/// </summary>
public sealed class OpusMtService : IDisposable
{
    public static OpusMtService Instance { get; } = new();

    public const string EncoderFileName = "encoder_model_int8.onnx";
    public const string DecoderFileName = "decoder_model_merged_int8.onnx";
    public const string VocabFileName = "vocab.json";
    public const string SourceSpmFileName = "source.spm";

    private const int EosTokenId = 0;
    private const int DecoderStartTokenId = 65000;
    private const int NumLayers = 6;
    private const int NumHeads = 8;
    private const int HeadDim = 64;

    private readonly object _lock = new();
    private InferenceSession? _encSession;
    private InferenceSession? _decSession;
    private Dictionary<string, int>? _vocab;
    private string[]? _idToPiece;
    private int _unkId = 1;
    private SpmUnigram? _spm;
    private string? _loadedDir;
    private int _activeCalls;
    private int _lastIdleMinutes = 2;
    private Timer? _idleTimer;
    private bool _disposed;

    private OpusMtService() { }

    public bool IsModelAvailable => GetModelDir() != null;

    public static string? GetModelDir()
    {
        try
        {
            string? enc = DependencyManager.FilePath(DepIds.MtLite, EncoderFileName);
            string? dec = DependencyManager.FilePath(DepIds.MtLite, DecoderFileName);
            string? voc = DependencyManager.FilePath(DepIds.MtLite, VocabFileName);
            string? spm = DependencyManager.FilePath(DepIds.MtLite, SourceSpmFileName);
            if (!string.IsNullOrEmpty(enc) && !string.IsNullOrEmpty(dec)
                && !string.IsNullOrEmpty(voc) && !string.IsNullOrEmpty(spm)
                && File.Exists(enc) && File.Exists(dec) && File.Exists(voc) && File.Exists(spm))
            {
                return Path.GetDirectoryName(enc)!;
            }

            string fallback = Path.Combine(AppSettings.SettingsDirectory, "mt-lite");
            if (File.Exists(Path.Combine(fallback, EncoderFileName))
                && File.Exists(Path.Combine(fallback, DecoderFileName))
                && File.Exists(Path.Combine(fallback, VocabFileName))
                && File.Exists(Path.Combine(fallback, SourceSpmFileName)))
            {
                return fallback;
            }
        }
        catch { }
        return null;
    }

    /// <summary>释放 ONNX 会话与词表内存（卸载组件、空闲超时或退出时调用）。</summary>
    public void UnloadModels()
    {
        lock (_lock)
        {
            _idleTimer?.Dispose();
            _idleTimer = null;
            try { _encSession?.Dispose(); } catch { }
            try { _decSession?.Dispose(); } catch { }
            _encSession = null;
            _decSession = null;
            _vocab = null;
            _idToPiece = null;
            _spm = null;
            _loadedDir = null;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        UnloadModels();
    }

    public Task<TextTranslationResult> TranslateTextAsync(string text, int idleMinutes, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(text)) return TextTranslationResult.Ok(string.Empty);
            if (!IsModelAvailable)
                return TextTranslationResult.Fail("MODEL_NOT_INSTALLED", "尚未下载本地轻量翻译包（Opus-MT 英→中）");

            EnterCall(idleMinutes);
            try
            {
                EnsureLoaded();
                var lines = text.Replace("\r", "").Split('\n');
                var outLines = new string[lines.Length];
                for (int i = 0; i < lines.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    outLines[i] = string.IsNullOrWhiteSpace(lines[i]) ? "" : TranslateOne(lines[i].Trim());
                }
                return TextTranslationResult.Ok(string.Join('\n', outLines), "en");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLogger.Warn($"[本地翻译·轻量] 文本翻译异常：{ex.Message}");
                return TextTranslationResult.Fail("LOCAL_MT_ERROR", ex.Message);
            }
            finally
            {
                ExitCall();
            }
        }, ct);
    }

    public Task<TextSegmentsTranslationResult> TranslateBatchAsync(IReadOnlyList<string> segments, int idleMinutes, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            if (segments.Count == 0)
                return new TextSegmentsTranslationResult { Success = true, Translations = Array.Empty<string>() };
            if (!IsModelAvailable)
                return TextSegmentsTranslationResult.Fail("MODEL_NOT_INSTALLED", "尚未下载本地轻量翻译包（Opus-MT 英→中）");

            EnterCall(idleMinutes);
            try
            {
                EnsureLoaded();
                var outputs = new string[segments.Count];
                if (segments.Count >= 4)
                {
                    Parallel.For(0, segments.Count, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, i =>
                    {
                        outputs[i] = string.IsNullOrWhiteSpace(segments[i]) ? "" : TranslateOne(segments[i].Trim());
                    });
                }
                else
                {
                    for (int i = 0; i < segments.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        outputs[i] = string.IsNullOrWhiteSpace(segments[i]) ? "" : TranslateOne(segments[i].Trim());
                    }
                }
                return new TextSegmentsTranslationResult { Success = true, Translations = outputs };
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLogger.Warn($"[本地翻译·轻量] 批量翻译异常：{ex.Message}");
                return TextSegmentsTranslationResult.Fail("LOCAL_MT_ERROR", ex.Message);
            }
            finally
            {
                ExitCall();
            }
        }, ct);
    }

    private void EnsureLoaded()
    {
        string dir = GetModelDir() ?? throw new InvalidOperationException("尚未下载本地轻量翻译包（Opus-MT 英→中）");
        lock (_lock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(OpusMtService));
            if (_encSession != null && _decSession != null && string.Equals(_loadedDir, dir, StringComparison.OrdinalIgnoreCase))
                return;

            UnloadModels();

            var sw = Stopwatch.StartNew();
            // 零反射 JsonDocument 解析 vocab.json（NativeAOT 安全）
            var vocab = new Dictionary<string, int>(StringComparer.Ordinal);
            int maxId = 0;
            using (var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, VocabFileName), Encoding.UTF8)))
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    int id = prop.Value.GetInt32();
                    vocab[prop.Name] = id;
                    if (id > maxId) maxId = id;
                }
            }
            var idToPiece = new string[maxId + 1];
            foreach (var kv in vocab) idToPiece[kv.Value] = kv.Key;

            _spm = SpmUnigram.Load(Path.Combine(dir, SourceSpmFileName));
            _vocab = vocab;
            _idToPiece = idToPiece;
            _unkId = vocab.TryGetValue("<unk>", out int uid) ? uid : 1;

            var encOpts = new SessionOptions { IntraOpNumThreads = 2, GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL, LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR };
            var decOpts = new SessionOptions { IntraOpNumThreads = 2, GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL, LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR };
            _encSession = new InferenceSession(Path.Combine(dir, EncoderFileName), encOpts);
            _decSession = new InferenceSession(Path.Combine(dir, DecoderFileName), decOpts);
            _loadedDir = dir;
            sw.Stop();
            AppLogger.Info($"[本地翻译·轻量] Opus-MT INT8 会话就绪 耗时={sw.ElapsedMilliseconds}ms");
        }
    }

    private string TranslateOne(string text)
    {
        InferenceSession encSess, decSess;
        Dictionary<string, int> vocab;
        string[] idToPiece;
        SpmUnigram spm;
        int unkId;
        lock (_lock)
        {
            encSess = _encSession!;
            decSess = _decSession!;
            vocab = _vocab!;
            idToPiece = _idToPiece!;
            spm = _spm!;
            unkId = _unkId;
        }

        // 全大写短标题（如 PREFERENCES / AGENT / SYSTEM）在 SentencePiece 中易拆成单字母，转小写提升命中率
        string normInput = text.Length >= 3 && text.Any(char.IsLetter) && text.All(c => !char.IsLetter(c) || char.IsUpper(c))
            ? text.ToLowerInvariant()
            : text;

        var pieces = spm.EncodeToPieces(normInput);
        var inputIds = new long[pieces.Count + 1];
        for (int i = 0; i < pieces.Count; i++)
            inputIds[i] = vocab.TryGetValue(pieces[i], out int id) ? id : unkId;
        inputIds[^1] = EosTokenId;

        int seqLen = inputIds.Length;
        var attnMask = new long[seqLen];
        Array.Fill(attnMask, 1L);

        var encInputs = new List<NamedOnnxValue>(2)
        {
            NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(inputIds, new[] { 1, seqLen })),
            NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(attnMask, new[] { 1, seqLen })),
        };

        using var encOut = encSess.Run(encInputs);
        var hiddenTensor = encOut.First().AsTensor<float>();
        var hiddenClone = new DenseTensor<float>(hiddenTensor.ToArray(), new[] { 1, seqLen, hiddenTensor.Dimensions[2] });
        var attnMaskTensor = new DenseTensor<long>(attnMask, new[] { 1, seqLen });

        var emptyPast = new DenseTensor<float>(Array.Empty<float>(), new[] { 1, NumHeads, 0, HeadDim });
        var boolFalse = new DenseTensor<bool>(new[] { false }, new[] { 1 });
        var boolTrue = new DenseTensor<bool>(new[] { true }, new[] { 1 });

        var decPastK = new DenseTensor<float>[NumLayers];
        var decPastV = new DenseTensor<float>[NumLayers];
        var encPastK = new DenseTensor<float>[NumLayers];
        var encPastV = new DenseTensor<float>[NumLayers];

        int maxNewTokens = seqLen <= 4
            ? Math.Clamp(seqLen * 2 + 2, 4, 10)
            : Math.Clamp(seqLen * 3 + 6, 12, 96);

        int nextToken = DecoderStartTokenId;
        var generated = new List<int>(Math.Min(32, maxNewTokens));
        var seen = new HashSet<int>();
        var blockedBigrams = new HashSet<long>();

        for (int step = 0; step < maxNewTokens; step++)
        {
            bool useCache = step > 0;
            var decInputs = new List<NamedOnnxValue>(4 + NumLayers * 4)
            {
                NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(new long[] { nextToken }, new[] { 1, 1 })),
                NamedOnnxValue.CreateFromTensor("encoder_attention_mask", attnMaskTensor),
                NamedOnnxValue.CreateFromTensor("encoder_hidden_states", hiddenClone),
                NamedOnnxValue.CreateFromTensor("use_cache_branch", useCache ? boolTrue : boolFalse),
            };
            for (int l = 0; l < NumLayers; l++)
            {
                decInputs.Add(NamedOnnxValue.CreateFromTensor($"past_key_values.{l}.decoder.key", useCache ? decPastK[l] : emptyPast));
                decInputs.Add(NamedOnnxValue.CreateFromTensor($"past_key_values.{l}.decoder.value", useCache ? decPastV[l] : emptyPast));
                decInputs.Add(NamedOnnxValue.CreateFromTensor($"past_key_values.{l}.encoder.key", useCache ? encPastK[l] : emptyPast));
                decInputs.Add(NamedOnnxValue.CreateFromTensor($"past_key_values.{l}.encoder.value", useCache ? encPastV[l] : emptyPast));
            }

            using var decOut = decSess.Run(decInputs);
            Tensor<float>? logits = null;
            foreach (var o in decOut)
            {
                if (o.Name == "logits")
                {
                    logits = o.AsTensor<float>();
                }
                else if (o.Name.StartsWith("present.", StringComparison.Ordinal))
                {
                    var parts = o.Name.Split('.');
                    int l = int.Parse(parts[1]);
                    bool isDec = parts[2] == "decoder";
                    bool isKey = parts[3] == "key";
                    if (isDec)
                    {
                        var t = o.AsTensor<float>();
                        var clone = new DenseTensor<float>(t.ToArray(), t.Dimensions.ToArray());
                        if (isKey) decPastK[l] = clone; else decPastV[l] = clone;
                    }
                    else if (!useCache)
                    {
                        var t = o.AsTensor<float>();
                        var clone = new DenseTensor<float>(t.ToArray(), t.Dimensions.ToArray());
                        if (isKey) encPastK[l] = clone; else encPastV[l] = clone;
                    }
                }
            }

            int vocabLen = logits!.Dimensions[2];
            int prevTok = generated.Count > 0 ? generated[^1] : -1;
            int bestId = EosTokenId;
            float bestVal = float.NegativeInfinity;
            var dt = logits as DenseTensor<float>;
            var span = dt != null ? dt.Buffer.Span : default;

            for (int v = 0; v < vocabLen; v++)
            {
                if (v == DecoderStartTokenId) continue;
                if (v != EosTokenId)
                {
                    // 禁用连续重复 token 与重复 2-gram，彻底根治「常规常规常规」「系统系统」复读
                    if (v == prevTok) continue;
                    if (prevTok >= 0 && blockedBigrams.Contains(((long)prevTok << 32) | (uint)v)) continue;
                }

                float val = dt != null ? span[v] : logits[0, 0, v];
                if (v != EosTokenId && seen.Contains(v))
                    val = val > 0 ? val / 1.45f : val * 1.45f;
                // 短词（1~2 词 UI 标签）生成 1 个以上 token 后若 EOS 概率已接近，优先收束防胡扯
                if (v == EosTokenId && seqLen <= 4 && generated.Count >= 1)
                    val += 0.8f * generated.Count;

                if (val > bestVal) { bestVal = val; bestId = v; }
            }

            if (bestId == EosTokenId) break;
            if (prevTok >= 0) blockedBigrams.Add(((long)prevTok << 32) | (uint)bestId);
            seen.Add(bestId);
            generated.Add(bestId);
            nextToken = bestId;
        }

        var sb = new StringBuilder();
        foreach (int id in generated)
        {
            if (id < 0 || id >= idToPiece.Length) continue;
            string p = idToPiece[id];
            if (p == "</s>" || p == "<pad>" || p == "<unk>") continue;
            sb.Append(p);
        }
        return sb.ToString().Replace('\u2581', ' ').Trim();
    }

    private void EnterCall(int idleMinutes)
    {
        lock (_lock)
        {
            _lastIdleMinutes = Math.Clamp(idleMinutes, 0, 60);
            _activeCalls++;
            _idleTimer?.Dispose();
            _idleTimer = null;
        }
    }

    private void ExitCall()
    {
        bool unloadNow = false;
        lock (_lock)
        {
            if (_activeCalls > 0) _activeCalls--;
            if (_activeCalls == 0)
            {
                if (_lastIdleMinutes <= 0)
                    unloadNow = true;
                else
                {
                    _idleTimer?.Dispose();
                    _idleTimer = new Timer(_ =>
                    {
                        bool shouldUnload;
                        lock (_lock) shouldUnload = _activeCalls == 0 && _encSession != null;
                        if (shouldUnload) UnloadModels();
                    }, null, TimeSpan.FromMinutes(_lastIdleMinutes), Timeout.InfiniteTimeSpan);
                }
            }
        }
        if (unloadNow) UnloadModels();
    }

    /// <summary>极简纯 C# SentencePiece Unigram 模型解析器 + Viterbi 切词（零外部依赖，NativeAOT 安全）。</summary>
    private sealed class SpmUnigram
    {
        private readonly Dictionary<string, float> _scores = new(StringComparer.Ordinal);
        public int MaxPieceLen { get; private set; }

        public static SpmUnigram Load(string path)
        {
            var model = new SpmUnigram();
            byte[] data = File.ReadAllBytes(path);
            int pos = 0;
            while (pos < data.Length)
            {
                ulong tag = ReadVarint(data, ref pos);
                int field = (int)(tag >> 3);
                int wire = (int)(tag & 7);
                if (field == 1 && wire == 2)
                {
                    int len = (int)ReadVarint(data, ref pos);
                    ParsePiece(data, pos, pos + len, model);
                    pos += len;
                }
                else
                {
                    SkipField(data, ref pos, wire);
                }
            }
            return model;
        }

        private static void ParsePiece(byte[] data, int start, int end, SpmUnigram model)
        {
            int pos = start;
            string piece = "";
            float score = 0f;
            int type = 1;
            while (pos < end)
            {
                ulong tag = ReadVarint(data, ref pos);
                int field = (int)(tag >> 3);
                int wire = (int)(tag & 7);
                if (field == 1 && wire == 2)
                {
                    int len = (int)ReadVarint(data, ref pos);
                    piece = Encoding.UTF8.GetString(data, pos, len);
                    pos += len;
                }
                else if (field == 2 && wire == 5)
                {
                    score = BitConverter.ToSingle(data, pos);
                    pos += 4;
                }
                else if (field == 3 && wire == 0)
                {
                    type = (int)ReadVarint(data, ref pos);
                }
                else
                {
                    SkipField(data, ref pos, wire);
                }
            }
            if (type == 1 && piece.Length > 0)
            {
                model._scores[piece] = score;
                if (piece.Length > model.MaxPieceLen) model.MaxPieceLen = piece.Length;
            }
        }

        public List<string> EncodeToPieces(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return new();
            string norm = "\u2581" + string.Join(" ", raw.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Replace(' ', '\u2581');
            int n = norm.Length;
            var bestScore = new double[n + 1];
            var bestLen = new int[n + 1];
            Array.Fill(bestScore, double.NegativeInfinity);
            bestScore[0] = 0.0;

            for (int i = 0; i < n; i++)
            {
                if (double.IsNegativeInfinity(bestScore[i])) continue;
                int maxL = Math.Min(MaxPieceLen, n - i);
                bool matched = false;
                for (int l = 1; l <= maxL; l++)
                {
                    string sub = norm.Substring(i, l);
                    if (_scores.TryGetValue(sub, out float sc))
                    {
                        matched = true;
                        double cand = bestScore[i] + sc;
                        if (cand > bestScore[i + l])
                        {
                            bestScore[i + l] = cand;
                            bestLen[i + l] = l;
                        }
                    }
                }
                if (!matched || bestScore[i + 1] < bestScore[i] - 20.0)
                {
                    double cand = bestScore[i] - 10.0;
                    if (cand > bestScore[i + 1])
                    {
                        bestScore[i + 1] = cand;
                        bestLen[i + 1] = 1;
                    }
                }
            }

            var result = new List<string>();
            int cur = n;
            while (cur > 0)
            {
                int l = bestLen[cur];
                if (l <= 0) l = 1;
                result.Add(norm.Substring(cur - l, l));
                cur -= l;
            }
            result.Reverse();
            return result;
        }

        private static ulong ReadVarint(byte[] data, ref int pos)
        {
            ulong result = 0;
            int shift = 0;
            while (true)
            {
                byte b = data[pos++];
                result |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return result;
                shift += 7;
            }
        }

        private static void SkipField(byte[] data, ref int pos, int wire)
        {
            switch (wire)
            {
                case 0: ReadVarint(data, ref pos); break;
                case 1: pos += 8; break;
                case 2: int len = (int)ReadVarint(data, ref pos); pos += len; break;
                case 5: pos += 4; break;
                default: throw new InvalidDataException($"Unknown protobuf wire type {wire}");
            }
        }
    }
}
