using System;
using System.Diagnostics;
using System.IO;

namespace ScreenCaptureTool.Core
{
    /// <summary>运行形态：安装版 / 便携版 / 旧版单文件 / 开发版。</summary>
    public enum AppEdition
    {
        Installed,
        Portable,
        LegacySingleFile,
        Development
    }

    /// <summary>
    /// 统一程序路径与分发形态判定。
    /// 在多文件目录架构（yuSnip.exe + app\yuSnip.Core.exe）下，开机自启、计划任务与
    /// 提权/降权接力都应指向外层启动壳 yuSnip.exe，而不是内部主程序 app\yuSnip.Core.exe。
    /// </summary>
    public static class AppPaths
    {
        private static readonly Lazy<string> _launcherExe = new(ResolveLauncherExecutablePath);
        private static readonly Lazy<bool> _isDirectoryLayout = new(DetectDirectoryLayout);

        /// <summary>当前进程实际对应的可执行文件路径（旧单文件/开发版为自身，目录版为外层 yuSnip.exe）。</summary>
        public static string LauncherExecutablePath => _launcherExe.Value;

        /// <summary>程序根目录（外层 yuSnip.exe 所在目录）。</summary>
        public static string InstallDirectory =>
            Path.GetDirectoryName(LauncherExecutablePath) ?? AppContext.BaseDirectory;

        /// <summary>当前进程是否运行在 app\yuSnip.Core.exe + 上级 yuSnip.exe 目录布局下。</summary>
        public static bool IsDirectoryLayout => _isDirectoryLayout.Value;

        /// <summary>是否为便携模式（根目录存在 portable.flag 或 portable.txt）。</summary>
        public static bool IsPortable
        {
            get
            {
                try
                {
                    string dir = InstallDirectory;
                    return File.Exists(Path.Combine(dir, "portable.flag"))
                        || File.Exists(Path.Combine(dir, "portable.txt"));
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>当前运行形态。</summary>
        public static AppEdition Edition
        {
            get
            {
                if (IsPortable) return AppEdition.Portable;
                if (IsDirectoryLayout) return AppEdition.Installed;
                try
                {
                    if (File.Exists(Path.Combine(AppContext.BaseDirectory, "yuSnip.dll")))
                        return AppEdition.Development;
                    // macOS 单文件 .app：可执行文件在 Contents/MacOS，上级 Contents/Info.plist 表明是标准应用包。
                    if (OperatingSystem.IsMacOS())
                    {
                        DirectoryInfo? macosDir = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                        if (string.Equals(macosDir.Name, "MacOS", StringComparison.Ordinal)
                            && macosDir.Parent is { Name: "Contents" } contents
                            && File.Exists(Path.Combine(contents.FullName, "Info.plist")))
                            return AppEdition.Installed;
                    }
                }
                catch { }
                return AppEdition.LegacySingleFile;
            }
        }

        /// <summary>面向界面展示的简短形态名称。</summary>
        public static string EditionDisplayName => Edition switch
        {
            AppEdition.Portable => "便携版",
            AppEdition.Installed => "安装版",
            AppEdition.Development => "开发版",
            _ => "单文件版",
        };

        private static string? GetCurrentProcessExePath()
        {
            try
            {
                string? p = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(p)) return p;
            }
            catch { }

            try
            {
                string? p = Process.GetCurrentProcess().MainModule?.FileName;
                if (!string.IsNullOrEmpty(p)) return p;
            }
            catch { }

            return null;
        }

        private static bool DetectDirectoryLayout()
        {
            try
            {
                string? currentExe = GetCurrentProcessExePath();
                if (string.IsNullOrEmpty(currentExe)) return false;

                string? currentDir = Path.GetDirectoryName(currentExe);
                if (string.IsNullOrEmpty(currentDir)) return false;

                string dirName = Path.GetFileName(currentDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (!string.Equals(dirName, "app", StringComparison.OrdinalIgnoreCase)) return false;

                string? parentDir = Path.GetDirectoryName(currentDir);
                if (string.IsNullOrEmpty(parentDir)) return false;

                return File.Exists(Path.Combine(parentDir, "yuSnip.exe"));
            }
            catch
            {
                return false;
            }
        }

        private static string ResolveLauncherExecutablePath()
        {
            string? currentExe = GetCurrentProcessExePath();
            if (string.IsNullOrEmpty(currentExe)) return string.Empty;

            try
            {
                if (DetectDirectoryLayout())
                {
                    string? currentDir = Path.GetDirectoryName(currentExe);
                    string? parentDir = currentDir != null ? Path.GetDirectoryName(currentDir) : null;
                    if (!string.IsNullOrEmpty(parentDir))
                    {
                        string launcher = Path.Combine(parentDir, "yuSnip.exe");
                        if (File.Exists(launcher)) return Path.GetFullPath(launcher);
                    }
                }
            }
            catch { }

            return currentExe;
        }
    }
}
