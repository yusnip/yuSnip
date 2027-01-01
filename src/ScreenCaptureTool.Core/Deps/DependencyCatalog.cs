using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ScreenCaptureTool.Core.Deps
{
    /// <summary>外置按需运行的依赖 id，与服务器 deps.json 的 id 字段一一对应。</summary>
    public static class DepIds
    {
        public const string Ocr = "ocr";
        public const string Matting = "matting";
        public const string Ffmpeg = "ffmpeg";
        public const string Inpaint = "inpaint";
        public const string MtLite = "mt-lite";
        public const string MtPro = "mt-pro";
    }

    /// <summary>单个依赖的生命周期状态。UI 侧只按此枚举出文案，不自行推断。</summary>
    public enum DepState
    {
        /// <summary>未落盘（含"清单里还没有这个依赖"）。</summary>
        Absent,
        /// <summary>已排进单飞队列，还没轮到。</summary>
        Queued,
        /// <summary>正在下载（含"正在取清单"这段不确定进度）。</summary>
        Downloading,
        /// <summary>正在校验与解包落位。</summary>
        Verifying,
        /// <summary>已就绪。</summary>
        Ready,
        /// <summary>失败，Error 里是外因文案。</summary>
        Failed,
    }

    /// <summary>包内单文件描述：文件名／体积／SHA-256。文件级哈希是"收编"能成立的前提。</summary>
    public sealed class DepFileDef
    {
        public string Name { get; init; } = "";
        public string ArchiveEntry { get; init; } = "";
        public long Size { get; init; }
        public string Sha256 { get; init; } = "";
    }

    /// <summary>一个依赖包（zip）的描述。</summary>
    public sealed class DepPackageDef
    {
        public string Id { get; init; } = "";
        public string Version { get; init; } = "";
        public string FileName { get; init; } = "";
        public string DownloadUrl { get; init; } = "";
        public long Size { get; init; }
        public string Sha256 { get; init; } = "";
        public IReadOnlyList<DepFileDef> Files { get; init; } = Array.Empty<DepFileDef>();

        /// <summary>落盘目录名：依赖版本随包内容走，同版本不重下。</summary>
        public string DirName => Id + Path.DirectorySeparatorChar + Version;
    }

    /// <summary>服务器清单。零反射手动解析（NativeAOT 口径，同 UpdateService）。</summary>
    public sealed class DepManifest
    {
        public int Schema { get; private init; }
        public string Generated { get; private init; } = "";
        public IReadOnlyList<DepPackageDef> Packages { get; private init; } = Array.Empty<DepPackageDef>();

        internal static DepManifest FromPackages(int schema, string generated, IReadOnlyList<DepPackageDef> packages)
            => new() { Schema = schema, Generated = generated, Packages = packages };

        public DepPackageDef? Find(string id)
        {
            foreach (var p in Packages)
                if (string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) return p;
            return null;
        }

        /// <summary>解析清单；结构不合法（缺 id／version／files）时返回 false，调用方沿用旧缓存。</summary>
        public static bool TryParse(string json, out DepManifest? manifest)
        {
            manifest = null;
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return false;

                int schema = 0;
                if (root.TryGetProperty("schema", out var sp) && sp.ValueKind == JsonValueKind.Number)
                    schema = sp.GetInt32();
                if (schema != 1) return false;

                if (!root.TryGetProperty("deps", out var deps) || deps.ValueKind != JsonValueKind.Array)
                    return false;

                string generated = "";
                if (root.TryGetProperty("generated", out var gp)) generated = gp.GetString() ?? "";

                var list = new List<DepPackageDef>();
                foreach (var pe in deps.EnumerateArray())
                {
                    if (pe.ValueKind != JsonValueKind.Object) continue;
                    string id = Str(pe, "id"), ver = Str(pe, "version"), file = Str(pe, "file");
                    string sha = Str(pe, "sha256");
                    if (!IsFileName(id) || !IsFileName(ver) || !IsFileName(file) || sha.Length == 0) continue;
                    if (!pe.TryGetProperty("files", out var fe) || fe.ValueKind != JsonValueKind.Array) continue;

                    var files = new List<DepFileDef>();
                    foreach (var f in fe.EnumerateArray())
                    {
                        if (f.ValueKind != JsonValueKind.Object) continue;
                        string name = Str(f, "name"), fsha = Str(f, "sha256");
                        if (!IsFileName(name) || fsha.Length == 0) continue;
                        var entry = Str(f, "archive_entry");
                        files.Add(new DepFileDef { Name = name, ArchiveEntry = entry.Length == 0 ? name : entry,
                            Size = Num(f, "size"), Sha256 = fsha });
                    }
                    if (files.Count == 0) continue;

                    list.Add(new DepPackageDef
                    {
                        Id = id, Version = ver, FileName = file,
                        DownloadUrl = Str(pe, "download_url"), Size = Num(pe, "size"), Sha256 = sha, Files = files,
                    });
                }
                if (list.Count == 0) return false;

#if MACOS
                list = NormalizeMacPackages(list);
#endif
                if (list.Count == 0) return false;

                manifest = new DepManifest { Schema = schema, Generated = generated, Packages = list };
                return true;
            }
            catch { return false; }
        }

        private static string Str(JsonElement e, string prop) =>
            e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "") : "";

        private static long Num(JsonElement e, string prop) =>
            e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;

        private static bool IsFileName(string name) =>
            name.Length > 0 && name is not "." and not ".."
            && !name.EndsWith('.') && !name.EndsWith(' ')
            && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

#if MACOS
        /// <summary>
        /// macOS 与 Windows 的运行时二进制架构不同：ffmpeg.exe / bergamot.dll 都是 Windows PE。
        /// 这里把平台专属包统一成逻辑 id（ffmpeg / mt-lite / mt-pro），丢弃 Windows PE 包；
        /// 清单没有提供 macOS 版 FFmpeg 时补上内置的官方静态包，保证「软件内下载」开箱可用。
        /// </summary>
        private static List<DepPackageDef> NormalizeMacPackages(List<DepPackageDef> source)
        {
            string arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture
                == System.Runtime.InteropServices.Architecture.X64 ? "x64" : "arm64";
            string macFfmpegId = "ffmpeg-macos-" + arch;
            var result = new List<DepPackageDef>();
            bool hasFfmpeg = false;
            foreach (var p in source)
            {
                string id = p.Id;
                if (string.Equals(id, DepIds.Ffmpeg, StringComparison.OrdinalIgnoreCase)) continue; // Windows ffmpeg.exe
                if (string.Equals(id, "ffmpeg-macos-arm64", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(id, "ffmpeg-macos-x64", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.Equals(id, macFfmpegId, StringComparison.OrdinalIgnoreCase)) continue;
                    result.Add(CloneWithId(p, DepIds.Ffmpeg));
                    hasFfmpeg = true;
                    continue;
                }
                if (string.Equals(id, DepIds.MtLite, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(id, DepIds.MtPro, StringComparison.OrdinalIgnoreCase)) continue; // Windows translate binaries
                if (string.Equals(id, DepIds.MtLite + "-macos", StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(CloneWithId(p, DepIds.MtLite));
                    continue;
                }
                if (string.Equals(id, DepIds.MtPro + "-macos", StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(CloneWithId(p, DepIds.MtPro));
                    continue;
                }
                result.Add(p);
            }
            if (!hasFfmpeg)
            {
                var builtin = MacBuiltinFfmpeg();
                if (builtin != null) result.Add(builtin);
            }
            return result;
        }

        private static DepPackageDef CloneWithId(DepPackageDef p, string id) => new()
        {
            Id = id, Version = p.Version, FileName = p.FileName, DownloadUrl = p.DownloadUrl,
            Size = p.Size, Sha256 = p.Sha256, Files = p.Files,
        };

        /// <summary>内置 macOS FFmpeg 静态构建（ffmpeg-static b6.1.1，支持 avfoundation / libx264 / aac）。</summary>
        internal static DepPackageDef? MacBuiltinFfmpeg()
        {
            bool arm = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture
                != System.Runtime.InteropServices.Architecture.X64;
            if (arm)
            {
                return new DepPackageDef
                {
                    Id = DepIds.Ffmpeg,
                    Version = "6.1.1",
                    FileName = "ffmpeg-macos-arm64-6.1.1.gz",
                    DownloadUrl = "https://github.com/eugeneware/ffmpeg-static/releases/download/b6.1.1/ffmpeg-darwin-arm64.gz",
                    Size = 19246198,
                    Sha256 = "8923876afa8db5585022d7860ec7e589af192f441c56793971276d450ed3bbfa",
                    Files = new[]
                    {
                        new DepFileDef
                        {
                            Name = "ffmpeg",
                            Size = 45568216,
                            Sha256 = "a90e3db6a3fd35f6074b013f948b1aa45b31c6375489d39e572bea3f18336584",
                        },
                    },
                };
            }
            return new DepPackageDef
            {
                Id = DepIds.Ffmpeg,
                Version = "6.1.1",
                FileName = "ffmpeg-macos-x64-6.1.1.gz",
                DownloadUrl = "https://github.com/eugeneware/ffmpeg-static/releases/download/b6.1.1/ffmpeg-darwin-x64.gz",
                Size = 25296431,
                Sha256 = "929b375c1182d956c51f7ac25e0b2b0411fb01f6f407aa15c9758efeb4242106",
                Files = new[]
                {
                    new DepFileDef
                    {
                        Name = "ffmpeg",
                        Size = 78862176,
                        Sha256 = "ebdddc936f61e14049a2d4b549a412b8a40deeff6540e58a9f2a2da9e6b18894",
                    },
                },
            };
        }
#endif
    }

    /// <summary>已就绪登记（deps.lock.json）里的一条。</summary>
    internal sealed class DepLockEntry
    {
        public string Version = "";
        public string PackageSha256 = "";
        public string Source = "";     // download / adoption / redownload
        public DateTime VerifiedAtUtc;
    }

    /// <summary>
    /// 依赖目录布局与本地真值：清单缓存、落盘目录、就绪登记、文件哈希校验。
    /// 只做"是不是它"的判断，不做任何下载与 UI。
    /// </summary>
    public static class DependencyCatalog
    {
        public static string RootDir => Path.Combine(AppSettings.SettingsDirectory, "deps");
#if MACOS
        /// <summary>网络不可用、还没有缓存清单时的最小清单：至少保证 FFmpeg 可在软件内下载。</summary>
        internal static DepManifest? CreateBuiltinMacManifest()
        {
            var pkg = DepManifest.MacBuiltinFfmpeg();
            if (pkg == null) return null;
            return DepManifest.FromPackages(1, "", new[] { pkg });
        }
#endif
        private static string ManifestCachePath => Path.Combine(RootDir, ReleaseChannel.IsGitHub ? "deps-github.json" : "deps.json");
        private static string LockPath => Path.Combine(RootDir, "deps.lock.json");
        public static string DownloadDir => Path.Combine(RootDir, ReleaseChannel.IsGitHub ? "_download-github" : "_download");

        /// <summary>旧「一键下载 FFmpeg」的落位处，收编的 FFmpeg 来源；与 deps 目录并存。</summary>
        public static string LegacyFfmpegDir => Path.Combine(AppSettings.SettingsDirectory, "ffmpeg");

        /// <summary>包落盘目录（不含就绪判断）。</summary>
        public static string PackageDir(DepPackageDef p) => Path.Combine(RootDir, p.DirName);

        public static string FilePath(DepPackageDef p, string name) => Path.Combine(PackageDir(p), name);

        /// <summary>当前清单缓存；无缓存或解析失败返回 null。</summary>
        public static DepManifest? LoadCachedManifest()
        {
            try
            {
                if (!File.Exists(ManifestCachePath)) return null;
                return DepManifest.TryParse(File.ReadAllText(ManifestCachePath), out var m) ? m : null;
            }
            catch { return null; }
        }

        public static void SaveManifestCache(string json)
        {
            Directory.CreateDirectory(RootDir);
            File.WriteAllText(ManifestCachePath, json, new UTF8Encoding(false));
        }

        // ================= 就绪登记 =================

        private static readonly object LockIoSync = new();

        internal static Dictionary<string, DepLockEntry> LoadLock()
        {
            lock (LockIoSync) return LoadLockNoLock();
        }

        public static void WriteLock(string id, DepPackageDef p, string source)
        {
            lock (LockIoSync)
            {
                var dict = LoadLockNoLock();
                dict[id] = new DepLockEntry
                {
                    Version = p.Version,
                    PackageSha256 = p.Sha256,
                    Source = source,
                    VerifiedAtUtc = DateTime.UtcNow,
                };
                SaveLockNoLock(dict);
            }
        }

        /// <summary>抹掉一条就绪登记（卸载用）；没有这条登记时什么都不做。</summary>
        public static void RemoveLock(string id)
        {
            lock (LockIoSync)
            {
                var dict = LoadLockNoLock();
                if (!dict.Remove(id)) return;
                SaveLockNoLock(dict);
            }
        }

        private static void SaveLockNoLock(Dictionary<string, DepLockEntry> dict)
        {
            byte[] bytes;
            using (var ms = new MemoryStream())
            {
                using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
                {
                    w.WriteStartObject();
                    w.WriteNumber("schema", 1);
                    w.WriteString("updatedAtUtc", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                    w.WriteStartObject("packages");
                    foreach (var kv in dict)
                    {
                        w.WriteStartObject(kv.Key);
                        w.WriteString("version", kv.Value.Version);
                        w.WriteString("sha256", kv.Value.PackageSha256);
                        w.WriteString("source", kv.Value.Source);
                        w.WriteString("verifiedUtc", kv.Value.VerifiedAtUtc.ToString("O", CultureInfo.InvariantCulture));
                        w.WriteEndObject();
                    }
                    w.WriteEndObject();
                    w.WriteEndObject();
                }
                bytes = ms.ToArray();
            }
            Directory.CreateDirectory(RootDir);
            File.WriteAllBytes(LockPath, bytes);
        }

        private static Dictionary<string, DepLockEntry> LoadLockNoLock()
        {
            // 调用方（LoadLock / WriteLock / RemoveLock）已持锁，这里不再重复
            var dict = new Dictionary<string, DepLockEntry>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(LockPath)) return dict;
                using var doc = JsonDocument.Parse(File.ReadAllText(LockPath));
                if (!doc.RootElement.TryGetProperty("packages", out var pk) ||
                    pk.ValueKind != JsonValueKind.Object) return dict;
                foreach (var e in pk.EnumerateObject())
                {
                    if (e.Value.ValueKind != JsonValueKind.Object) continue;
                    var entry = new DepLockEntry
                    {
                        Version = ReadStr(e.Value, "version"),
                        PackageSha256 = ReadStr(e.Value, "sha256"),
                        Source = ReadStr(e.Value, "source"),
                    };
                    if (DateTime.TryParse(ReadStr(e.Value, "verifiedUtc"), CultureInfo.InvariantCulture,
                            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t))
                        entry.VerifiedAtUtc = t;
                    dict[e.Name] = entry;
                }
            }
            catch { /* 登记损坏＝全部按未就绪重算，不影响功能正确性 */ }
            return dict;
        }

        private static string ReadStr(JsonElement e, string prop) =>
            e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "") : "";

        // ================= 校验 =================

        /// <summary>
        /// 廉价就绪判断：登记在案 ＋ 版本与包哈希对得上 ＋ 每个文件存在且体积吻合。
        /// 全量 SHA-256 只在落盘那一刻与"重新下载"时跑，日常启动不重算 100 MB。
        /// </summary>
        internal static bool IsReady(DepManifest manifest, Dictionary<string, DepLockEntry> lockDict, DepPackageDef p)
        {
            if (!lockDict.TryGetValue(p.Id, out var entry)) return false;
            if (!string.Equals(entry.Version, p.Version, StringComparison.Ordinal)) return false;
            if (!string.Equals(entry.PackageSha256, p.Sha256, StringComparison.OrdinalIgnoreCase)) return false;
            return AllFilesPresentWithSize(p);
        }

        public static bool AllFilesPresentWithSize(DepPackageDef p)
        {
            foreach (var f in p.Files)
            {
                try
                {
                    var fi = new FileInfo(FilePath(p, f.Name));
                    if (!fi.Exists || fi.Length != f.Size) return false;
                }
                catch { return false; }
            }
            return true;
        }

        /// <summary>逐文件全量哈希比对（下载／收编落位后跑一次）。</summary>
        public static bool VerifyFilesByHash(DepPackageDef p)
        {
            foreach (var f in p.Files)
            {
                if (!string.Equals(Sha256File(FilePath(p, f.Name)), f.Sha256, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }

        /// <summary>算文件 SHA-256 小写十六进制；读不到返回空串。</summary>
        public static string Sha256File(string path)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
                var hash = SHA256.HashData(fs);
                return Convert.ToHexString(hash).ToLowerInvariant();
            }
            catch { return ""; }
        }
    }
}
