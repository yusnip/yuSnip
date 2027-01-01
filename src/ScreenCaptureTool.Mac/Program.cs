using System;
using System.IO;
using System.Threading;
using Avalonia;
using ScreenCaptureTool.Core;

namespace ScreenCaptureTool;

internal static class Program
{
    private const string SingleInstanceMutexName = "yuSnip_SingleInstance_macOS";
    private static Mutex? _singleInstanceMutex;

    public static string? PendingScriptToRun;
    public static string? PendingActionToRun;
    public static bool IsRelayLaunch;
    public static bool IsAutostartLaunch;
    public static bool IsDeadminRelayLaunch;
    public const string ActionMessagePrefix = "action:";

    [STAThread]
    public static int Main(string[] args)
    {
        // dotnet run 的裸可执行没有 Info.plist/LSUIElement，默认按 Regular 应用启动：
        // Dock 会出现图标、Cmd+Tab 会有条目。这里在一切 Avalonia/AppKit 初始化前声明
        // Accessory 策略（菜单栏托盘状态项不受影响），行为与 .app bundle 一致。
        try { ScreenCaptureTool.Platform.MacNative.ysm_apply_accessory_policy_early(); } catch { }
        RegisterGlobalExceptionLogging();

        string? cmdAction = TryGetActionFromArgs(args);
        string? cmdScript = TryGetScriptFromArgs(args);

        // 先尝试投递给正在运行的主实例；成功则立即退出，不依赖单实例热路径。
        if (!string.IsNullOrEmpty(cmdAction) || !string.IsNullOrEmpty(cmdScript))
        {
            string message = !string.IsNullOrEmpty(cmdAction)
                ? ActionMessagePrefix + cmdAction
                : cmdScript!;
            if (MacCommandIpc.TrySend(message))
            {
                AppLogger.Info("Program.Main(macOS): 已转发命令给主实例: " + (cmdAction ?? "script"));
                return 0;
            }
        }

        bool createdNew;
        try
        {
            _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out createdNew);
            if (!createdNew && ElevationHelper.IsRestartRelayLaunch(args))
            {
                // 托盘「重新启动程序」的接力实例：旧实例正在退出、还持着单实例锁，等它释放（有界）
                try { createdNew = _singleInstanceMutex.WaitOne(TimeSpan.FromSeconds(5)); }
                catch { createdNew = false; }
                if (!createdNew) { _singleInstanceMutex.Dispose(); _singleInstanceMutex = null; }
            }
        }
        catch
        {
            createdNew = true;
            _singleInstanceMutex = null;
        }
        if (!createdNew)
        {
            return 2;
        }
        if (!string.IsNullOrEmpty(cmdAction)) PendingActionToRun = cmdAction;
        if (!string.IsNullOrEmpty(cmdScript)) PendingScriptToRun = cmdScript;

        var exitCode = 0;
        try
        {
            ScreenCaptureTool.Platform.Accessibility.AccessibilityHelper.LogHandler = msg => AppLogger.Warn("Accessibility: " + msg);
            ScreenCaptureTool.Platform.Accessibility.UIAutomationHelper.LogHandler = msg => AppLogger.Warn("UIAutomation: " + msg);
            AppLogger.Startup("Program.Main(macOS)");
            try { ScreenCaptureTool.Core.CloudSync.CloudConfigTransaction.Recover(AppSettings.SettingsDirectory); } catch { }
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            AppLogger.Shutdown("Program.Main normal exit");
        }
        catch (Exception ex)
        {
            AppLogger.Error("Program.Main 顶层异常", ex);
            exitCode = 1;
        }
        finally
        {
            try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
            try { _singleInstanceMutex?.Dispose(); } catch { }
            _singleInstanceMutex = null;
        }
        // 直接 _exit 跳过 atexit / __cxa_finalize：AppKit + .NET 宿主在本机退出清理阶段会
        // 在静态析构里抛 ObjC 异常并被 std::terminate 转成 SIGABRT（每次退出都产一条崩溃
        // 报告，重启接力时还会让 LaunchServices 误判旧实例仍在运行）。日志与互斥锁已在此
        // 之前释放完毕，跳过析构不影响任何持久化状态。
        try { Console.Out.Flush(); Console.Error.Flush(); } catch { }
        NativeExit(exitCode);
        return exitCode;
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "_exit")]
    private static extern void NativeExit(int status);

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new SkiaOptions { MaxGpuResourceSizeBytes = 256L * 1024 * 1024 })
            .WithInterFont()
            .LogToTrace();

    private static string? TryGetActionFromArgs(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if ((string.Equals(args[i], "-a", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(args[i], "--action", StringComparison.OrdinalIgnoreCase)) && i + 1 < args.Length)
                return args[i + 1];
        }
        return null;
    }

    private static string? TryGetScriptFromArgs(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "-r", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                return args[i + 1];
            if (string.Equals(args[i], "-f", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                string path = args[i + 1];
                try
                {
                    if (File.Exists(path)) return File.ReadAllText(path);
                    AppLogger.Warn("Program.Main(macOS): 脚本文件不存在: " + path);
                }
                catch (Exception ex)
                {
                    AppLogger.Error("Program.Main(macOS): 读取脚本文件失败: " + path, ex);
                }
            }
        }
        return null;
    }

    private static void RegisterGlobalExceptionLogging()
    {
        try
        {
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                if (e.ExceptionObject is Exception ex)
                    AppLogger.Error("AppDomain.UnhandledException，IsTerminating=" + e.IsTerminating, ex);
                else
                    AppLogger.Error("AppDomain.UnhandledException，" + (e.ExceptionObject?.ToString() ?? "null"));
            };
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                AppLogger.Error("TaskScheduler.UnobservedTaskException", e.Exception);
                e.SetObserved();
            };
        }
        catch (Exception ex)
        {
            AppLogger.Error("注册全局异常日志失败", ex);
        }
    }
}
