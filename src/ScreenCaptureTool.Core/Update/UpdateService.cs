using System;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ScreenCaptureTool.Core.Update
{
    /// <summary>版本清单数据（与服务器 /yusnip/version.json 字段一一对应，NativeAOT 零反射手动解析）。</summary>
    public sealed class UpdateInfo
    {
        public string Name { get; set; } = "";
        public string Version { get; set; } = "";
        public int Build { get; set; }
        public string DownloadUrl { get; set; } = "";
        public string Sha256 { get; set; } = "";
        public string InstallerUrl { get; set; } = "";
        public string InstallerSha256 { get; set; } = "";
        public string PortableUrl { get; set; } = "";
        public string PortableSha256 { get; set; } = "";
        public string UpdatedAt { get; set; } = "";
        public string Changelog { get; set; } = "";
        public bool ForceUpdate { get; set; }
    }

    /// <summary>更新包形态。</summary>
    public enum UpdatePackageKind
    {
        LegacySingleExe,
        Installer,
        PortableZip
    }

    /// <summary>
    /// 自动更新服务：按构建时选定的发行渠道检查版本并流式下载安装包。
    /// 版本比较基于 build 号（major*10000 + minor*100 + patch），与服务端 deploy 脚本计算规则一致。
    /// </summary>
    public static class UpdateService
    {
        public const string VersionJsonUrl = ReleaseChannel.VersionManifest;

        private static readonly Lazy<string> _versionStr = new(GetVersionString);
        private static readonly Lazy<int> _buildNum = new(GetBuildNumber);

        /// <summary>当前程序版本（如 "1.0.0"）。</summary>
        public static string CurrentVersionStr => _versionStr.Value;

        /// <summary>当前程序 build 号（major*10000 + minor*100 + patch）。</summary>
        public static int CurrentBuildNum => _buildNum.Value;

        private static string GetVersionString()
        {
            try
            {
                var v = Assembly.GetEntryAssembly()?.GetName().Version;
                if (v != null) return v.Revision > 0
                    ? $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}"
                    : $"{v.Major}.{v.Minor}.{v.Build}";
            }
            catch { /* AOT/宿主异常时回退 0.0.0 */ }
            return "0.0.0";
        }

        private static int GetBuildNumber()
        {
            try
            {
                var v = Assembly.GetEntryAssembly()?.GetName().Version;
                if (v != null) return v.Major * 10000 + v.Minor * 100 + v.Build;
            }
            catch { }
            return 0;
        }

        /// <summary>服务器是否提供比当前更新的版本。</summary>
        public static bool HasNewer(UpdateInfo info) => info != null && info.Build > CurrentBuildNum;

        /// <summary>
        /// 拉取并解析服务器版本清单。网络失败/HTTP 非 2xx/JSON 非法时抛出异常（调用方决定是否静默）。
        /// </summary>
        public static async Task<UpdateInfo> CheckAsync(CancellationToken ct = default)
        {
            using var hc = ReleaseChannel.CreateClient(TimeSpan.FromSeconds(10));
            using var resp = await hc.GetAsync(VersionJsonUrl, ct);
            if (!resp.IsSuccessStatusCode)
            {
                throw new HttpRequestException("版本服务器返回 HTTP " + (int)resp.StatusCode);
            }
            string json = await resp.Content.ReadAsStringAsync(ct);
            return ParseInfo(json);
        }

        private static UpdateInfo ParseInfo(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var info = new UpdateInfo();
            if (root.TryGetProperty("name", out var p)) info.Name = p.GetString() ?? "";
            if (root.TryGetProperty("version", out p)) info.Version = p.GetString() ?? "";
            if (root.TryGetProperty("build", out p) && p.ValueKind == JsonValueKind.Number) info.Build = p.GetInt32();
            if (root.TryGetProperty("download_url", out p)) info.DownloadUrl = p.GetString() ?? "";
            if (root.TryGetProperty("sha256", out p)) info.Sha256 = p.GetString() ?? "";
            if (root.TryGetProperty("installer_url", out p)) info.InstallerUrl = p.GetString() ?? "";
            if (root.TryGetProperty("installer_sha256", out p)) info.InstallerSha256 = p.GetString() ?? "";
            if (root.TryGetProperty("portable_url", out p)) info.PortableUrl = p.GetString() ?? "";
            if (root.TryGetProperty("portable_sha256", out p)) info.PortableSha256 = p.GetString() ?? "";
            if (root.TryGetProperty("updated_at", out p)) info.UpdatedAt = p.GetString() ?? "";
            if (root.TryGetProperty("changelog", out p)) info.Changelog = p.GetString() ?? "";
            if (root.TryGetProperty("force_update", out p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                info.ForceUpdate = p.GetBoolean();
            }
            return info;
        }

        /// <summary>按当前运行形态选择对应的更新包地址、校验值与包类型。</summary>
        public static (string Url, string Sha256, UpdatePackageKind Kind) ResolvePackage(UpdateInfo info)
        {
            if (AppPaths.Edition == AppEdition.Installed && !string.IsNullOrWhiteSpace(info.InstallerUrl))
                return (info.InstallerUrl, info.InstallerSha256, UpdatePackageKind.Installer);
            if (AppPaths.Edition == AppEdition.Portable && !string.IsNullOrWhiteSpace(info.PortableUrl))
                return (info.PortableUrl, info.PortableSha256, UpdatePackageKind.PortableZip);
            return (info.DownloadUrl, info.Sha256, UpdatePackageKind.LegacySingleExe);
        }

        /// <summary>
        /// 流式下载安装包到目标路径，progress 汇报（已下载字节, 总字节或 -1）。
        /// </summary>
        public static Task DownloadAsync(
            UpdateInfo info, string destPath, IProgress<(long read, long total)>? progress,
            CancellationToken ct = default)
        {
            var pkg = ResolvePackage(info);
            return DownloadAsync(pkg.Url, pkg.Sha256, destPath, progress, ct);
        }

        /// <summary>按指定下载地址与可选 SHA-256 流式下载更新包。</summary>
        public static async Task DownloadAsync(
            string downloadUrl, string expectedSha256, string destPath, IProgress<(long read, long total)>? progress,
            CancellationToken ct = default)
        {
            string url = ReleaseChannel.UpdateDownload(downloadUrl);
            bool verifyHash = ReleaseChannel.IsGitHub || expectedSha256.Length > 0;
            if (verifyHash && (expectedSha256.Length != 64 || !expectedSha256.All(char.IsAsciiHexDigit)))
                throw new InvalidDataException("更新清单缺少有效的 SHA-256 校验值。");
            using var hc = ReleaseChannel.CreateClient(TimeSpan.FromMinutes(10));
            using var resp = await hc.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                throw new HttpRequestException("下载失败：服务器返回 HTTP " + (int)resp.StatusCode);
            }

            long total = resp.Content.Headers.ContentLength ?? -1;
            string dir = Path.GetDirectoryName(destPath) ?? "";
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            using var src = await resp.Content.ReadAsStreamAsync(ct);
            using var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
            using var hash = verifyHash ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
            byte[] buffer = new byte[81920];
            long readTotal = 0;
            int read;
            long lastReport = 0;
            while ((read = await src.ReadAsync(buffer, ct)) > 0)
            {
                await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                hash?.AppendData(buffer, 0, read);
                readTotal += read;
                if (progress != null && (readTotal - lastReport >= 512 * 1024 || readTotal == total))
                {
                    lastReport = readTotal;
                    progress.Report((readTotal, total));
                }
            }
            if (total >= 0 && readTotal != total)
                throw new InvalidDataException("更新下载未完成。");
            if (hash != null && !string.Equals(Convert.ToHexString(hash.GetHashAndReset()), expectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("更新文件的 SHA-256 校验失败。");
            progress?.Report((readTotal, total));
        }

        /// <summary>
        /// 启动完成后静默清理上一次应用内更新遗留在 %TEMP% 的安装包，彻底避免安装器拉起 cmd.exe 闪黑框。
        /// </summary>
        public static void CleanupOldTempUpdates()
        {
            try
            {
                string tmpDir = Path.GetTempPath();
                if (string.IsNullOrEmpty(tmpDir) || !Directory.Exists(tmpDir)) return;
                DateTime cutoff = DateTime.UtcNow.AddSeconds(-3);
                foreach (string file in Directory.EnumerateFiles(tmpDir, "yusnip_update_*.exe"))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) < cutoff)
                            File.Delete(file);
                    }
                    catch { /* 文件仍被占用时跳过，下次启动再清理 */ }
                }
            }
            catch { }
        }

        /// <summary>
        /// 下载更新并准备就绪（返回可直接交给 ApplyPreparedUpdate 的路径与包类型）。
        /// 供更新窗口与后台静默更新共用同一套下载、校验、解压逻辑。
        /// </summary>
        public static async Task<(string PreparedPath, UpdatePackageKind Kind)> DownloadAndPrepareAsync(
            UpdateInfo info, IProgress<(long read, long total)>? progress, CancellationToken ct = default)
        {
            var pkg = ResolvePackage(info);
            string ext = pkg.Kind == UpdatePackageKind.PortableZip ? ".zip" : ".exe";
            string launcherExe = AppPaths.LauncherExecutablePath;
            if (string.IsNullOrEmpty(launcherExe))
                throw new InvalidOperationException("无法定位当前程序路径。");

            string tmpPath = Path.Combine(Path.GetTempPath(), $"yusnip_update_{ReleaseChannel.Name}_{Guid.NewGuid():N}{ext}");
            bool keepTmpPath = false;
            try
            {
                await DownloadAsync(pkg.Url, pkg.Sha256, tmpPath, progress, ct);

                if (pkg.Kind == UpdatePackageKind.Installer)
                {
                    keepTmpPath = true;
                    return (tmpPath, UpdatePackageKind.Installer);
                }

                if (pkg.Kind == UpdatePackageKind.PortableZip)
                {
                    string stagingDir = Path.Combine(Path.GetTempPath(), $"yusnip_portable_stage_{Guid.NewGuid():N}");
                    Directory.CreateDirectory(stagingDir);
                    System.IO.Compression.ZipFile.ExtractToDirectory(tmpPath, stagingDir, overwriteFiles: true);
                    if (!File.Exists(Path.Combine(stagingDir, "yuSnip.exe"))
                        || !File.Exists(Path.Combine(stagingDir, "app", "yuSnip.Core.exe")))
                    {
                        try { Directory.Delete(stagingDir, recursive: true); } catch { }
                        throw new InvalidDataException("便携版更新包结构不完整。");
                    }
                    return (stagingDir, UpdatePackageKind.PortableZip);
                }

                string newExe = launcherExe + ".new";
                File.Copy(tmpPath, newExe, overwrite: true);
                return (newExe, UpdatePackageKind.LegacySingleExe);
            }
            finally
            {
                if (!keepTmpPath)
                {
                    try { File.Delete(tmpPath); } catch { }
                }
            }
        }

        /// <summary>
        /// 安装版静默原地升级并自动重启（不会弹多余向导）。
        /// </summary>
        public static void LaunchInstallerUpdate(string installerPath, string installDir)
        {
            string trimmedDir = installDir.TrimEnd('\\', '/');
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = installerPath,
                Arguments = $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /RELAUNCH /DIR=\"{trimmedDir}\"",
                UseShellExecute = true
            };
            System.Diagnostics.Process.Start(psi);
        }

        /// <summary>
        /// 便携版更新：等待当前进程退出后覆盖 yuSnip.exe 与 app\（保留 data\ 与 portable.flag），随后重启外层启动壳。
        /// </summary>
        public static void LaunchPortableReplace(string stagingDir, string installDir, string launcherExePath, int parentPid)
        {
            string Esc(string s) => s.Replace("'", "''");
            string srcExe = Esc(Path.Combine(stagingDir, "yuSnip.exe"));
            string dstExe = Esc(Path.Combine(installDir, "yuSnip.exe"));
            string srcApp = Esc(Path.Combine(stagingDir, "app"));
            string dstApp = Esc(Path.Combine(installDir, "app"));
            string escStaging = Esc(stagingDir);
            string escLauncher = Esc(launcherExePath);

            string psScript =
                $"$ErrorActionPreference='SilentlyContinue'; " +
                $"$p=Get-Process -Id {parentPid} -ErrorAction SilentlyContinue; " +
                $"if($p){{ $p.WaitForExit(15000) | Out-Null }}; " +
                $"Start-Sleep -Milliseconds 300; " +
                $"for($i=0; $i -lt 30; $i++){{ try {{ " +
                $"Copy-Item -LiteralPath '{srcExe}' -Destination '{dstExe}' -Force -ErrorAction Stop; " +
                $"if(Test-Path -LiteralPath '{dstApp}'){{ Remove-Item -LiteralPath '{dstApp}' -Recurse -Force -ErrorAction Stop }}; " +
                $"Copy-Item -LiteralPath '{srcApp}' -Destination '{dstApp}' -Recurse -Force -ErrorAction Stop; " +
                $"break }} catch {{ Start-Sleep -Milliseconds 500 }} }}; " +
                $"Remove-Item -LiteralPath '{escStaging}' -Recurse -Force -ErrorAction SilentlyContinue; " +
                $"Start-Process -FilePath '{escLauncher}'";

            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -Command \"" + psScript + "\"",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            System.Diagnostics.Process.Start(psi);
        }

        /// <summary>
        /// 下载完成后启动隐藏 PowerShell 等待本进程退出、将 .new 覆盖为正式 exe 并重启。
        /// </summary>
        public static void LaunchSelfReplace(string exePath)
        {
            string newExePath = exePath + ".new";
            string psScript =
                "Start-Sleep -Seconds 1; " +
                $"while (Test-Path '{newExePath}') {{ try {{ Move-Item -Path '{newExePath}' -Destination '{exePath}' -Force -ErrorAction Stop }} catch {{ Start-Sleep -Seconds 1 }} }}; " +
                $"Start-Process -FilePath '{exePath}'";

            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -Command \"" + psScript + "\"",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            System.Diagnostics.Process.Start(psi);
        }
    }
}
