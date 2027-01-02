using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ScreenCaptureTool;
using ScreenCaptureTool.Core;
using ScreenCaptureTool.Core.Actions;
using ScreenCaptureTool.Core.Capture;
using ScreenCaptureTool.Core.Capture.Annotations;
using ScreenCaptureTool.Core.Capture.AutoDetect;
using ScreenCaptureTool.Core.Recording;
using ScreenCaptureTool.Services;
using ScreenCaptureTool.Windows;

// dotnet run --project tools/RecordingControlChecks -p:Platform=x64
// 使用真实功能入口和无屏幕窗口，录制器在内存中替代；不抓屏、不注册全局输入、不读取用户配置。
internal static class Program
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
    private static int checks;

    [STAThread]
    private static int Main()
    {
        try
        {
            string output = Path.GetFullPath("log/recording-control-checks");
            AppSettings.SetIsolatedDirectoryForTests(Path.Combine(output, "settings-" + Guid.NewGuid().ToString("N")));
            AppBuilder.Configure<RecordingCheckApp>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia().SetupWithoutStarting();
            CheckSettings(output);
            CheckCaptureActions((App)Application.Current!);
            CheckMousePrefixSystemRecovery();
            Console.WriteLine($"PASS: {checks} assertions; isolated settings, headless UI, in-memory recorder.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static void CheckSettings(string output)
    {
        Directory.CreateDirectory(AppSettings.SettingsDirectory);
        File.WriteAllLines(Path.Combine(AppSettings.SettingsDirectory, "shortcuts.ini"),
            [$"shortcut\trecord.toggle\t{(int)KeyModifiers.Control}\t{(int)Key.F6}",
             $"shortcut\trecord.pause\t0\t{(int)Key.F7}"]);
        var shortcuts = BuiltinShortcutsStore.Load();
        Check(shortcuts.All(x => x.Id != "record.toggle"), "旧独立启停绑定不再加载");
        Check(shortcuts.Single(x => x.Id == "record.pause").Key == Key.F7, "其他自定义录屏键保留");
        BuiltinShortcutsStore.Save(shortcuts);
        Check(!File.ReadAllText(Path.Combine(AppSettings.SettingsDirectory, "shortcuts.ini")).Contains("record.toggle"),
            "保存时清理旧启停覆盖项");
        foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            Application.Current!.RequestedThemeVariant = theme;
            var window = new SettingsWindow(false, SettingsPage.Actions, false);
            try
            {
                typeof(SettingsWindow).GetMethod("LoadBuiltinShortcutsDraft", Instance)!.Invoke(window, null);
                window.Show(); Pump();
                window.FindControl<RadioButton>("RadActionTabRecord")!.IsChecked = true;
                Pump();
                var panel = window.FindControl<StackPanel>("RecordShortcutGroupPanel")!;
                Check(panel.GetVisualDescendants().OfType<Control>()
                    .Count(x => x.Tag is string id && id.StartsWith("record.")) == 5, "录屏页仅保留五个会话控制键");
                Check(!panel.GetVisualDescendants().OfType<TextBlock>().Any(x => x.Text == "快速启停录屏"),
                    "录屏页移除独立启停设置项");
                Check(window.FindControl<StackPanel>("PnlViewRecord")!.GetVisualDescendants().OfType<TextBlock>()
                    .Any(x => x.Text?.Contains("支持快捷键、命令行等入口") == true), "录屏页展示统一功能说明");
                using var image = window.CaptureRenderedFrame() ?? throw new Exception("设置页渲染失败");
                image.Save(Path.Combine(output, $"record-settings-{theme}.png"));
            }
            finally { window.Close(); Pump(); }
        }
    }

    private static void CheckCaptureActions(App app)
    {
        foreach (string script in new[] { "yuSnip.screenShot();", "yuSnip.screenShotAndEdit();",
            "yuSnip.SCREENSHOT();", "yuSnip.screenShot('');", "yuSnip.screenShot('radius=0');" })
            Check(App.IsPlainCaptureAction(new ActionDefinition { Script = script }), "识别普通区域截图及其别名与参数");
        foreach (string script in new[] { "yuSnip.screenShot('Ocr');", "yuSnip.screenShot('Translate');",
            "yuSnip.screenShot('Copy');", "yuSnip.screenShot('Save');", "yuSnip.screenShot('Pin');",
            "yuSnip.captureImage('原图');", "yuSnip.screenRecord();",
            "yuSnip.wait(0);\nyuSnip.screenShot();", "yuSnip.screenShot();\nyuSnip.pinFromClipboard();", "invalid" })
            Check(!App.IsPlainCaptureAction(new ActionDefinition { Script = script }), "处理动作和多步骤流程不被识别为启停");

        var capture = new ActionDefinition { Id = "custom.capture", Name = "我的区域截图", Enabled = true,
            Script = "yuSnip.screenShot();" }; // 故意不绑定快捷键，模拟仅使用命令的用户。
        var other = new ActionDefinition { Id = "other", Script = "yuSnip.screenShot('Ocr');" };
        Set(app, "_actions", new List<ActionDefinition> { capture });
        Set(app, "_plainCaptureActionIds", new[] { capture.Id });
        var settings = AppSettings.Current;
        settings.MigrateToolbarLayout(); settings.MigrateClearAllAnnotationsToolbar();
        var window = new CaptureWindow();
        window.PreLayoutVirtualScreen(new System.Drawing.Rectangle(0, 0, 800, 600), 1);
        window.ApplyAnnotationDefaults(settings);
        var session = new CaptureSession(settings);
        var selection = new SelectionState();
        var document = new AnnotationDocument();
        using var detect = new AutoDetectController { Mode = DetectMode.None, IsPaused = true };
        var wire = typeof(CaptureSession).GetMethod("WireUpInteractions", Instance)!;
        wire.Invoke(session, [window, detect, selection, document, new AnnotationHistory(document), null,
            Activator.CreateInstance(wire.GetParameters()[6].ParameterType)!]);
        Set(session, "_activeWindow", window);
        Set(app, "_activeSession", session); Set(app, "_captureRunning", true);
        window.Show(); Pump();
        try
        {
            Check(!session.CanHandleRecordingAction && !session.TryHandleRecordingAction(), "普通截图态不接管录屏");
            Check(!app.CanDispatchAction(capture), "普通截图态仍阻止重复触发");
            window.SetActiveTool("Record");
            Check(app.CanDispatchAction(capture) && !app.CanDispatchAction(other), "录屏选择态仅放行普通截图动作");
            Check(Wait(app.RunCaptureAsync()) && !RecordFlow.IsBusy, "选区未就绪时保留原有校验，不启动录制");
            int starts = 0;
            Set(session, "_startRecordFromSelection", (Action)(() => starts++));
            void Starts(Action action, string message)
            {
                int before = starts; action(); Pump(); Check(starts == before + 1, message);
            }
            Starts(() => Check(Wait(app.RunCaptureAsync()), "公共入口处理成功"), "公共区域截图入口启动录制");
            Starts(() => app.RunActionById(capture.Id), "快捷键动作分发启动录制");
            Starts(() => app.RunAction(capture.Name), "命令行按名称调用未绑定快捷键的动作也能启动");
            Starts(() => app.RunAction(capture.Id), "命令行按 ID 调用也能启动");
            foreach (string script in new[] { "yuSnip.screenShot();", "yuSnip.screenShotAndEdit();",
                "yuSnip.screenShot('');", "yuSnip.screenShot('radius=0');" })
                Starts(() => Check(Wait(app.RunScriptAsync(script)), "单独截图脚本成功"), "直接脚本调用共用启停入口");
            int previous = starts;
            foreach (string script in new[] { other.Script, "yuSnip.screenShot('Copy');",
                "yuSnip.screenShot();\nyuSnip.pinFromClipboard();", "yuSnip.wait(0);\nyuSnip.screenShot();" })
                Check(!Wait(app.RunScriptAsync(script)) && starts == previous, "忙碌时处理动作和多步骤脚本不转为启停");
            Check(!Wait(app.RunCaptureAsync("Workflow", capturedImage: (_, _) => throw new Exception("不应产图")))
                && starts == previous, "流程截图不转为启停");
            Set(session, "_recordPreparing", true);
            Check(Wait(app.RunCaptureAsync()) && starts == previous, "依赖准备期间重复调用不会重复启动");
            Set(session, "_recordPreparing", false);
            Set(app, "_hotkeysSuspended", true);
            app.RunActionById(capture.Id); Pump();
            Check(!app.CanDispatchAction(capture) && starts == previous, "快捷键录入时阻止排队的热键回调");
            Starts(() => app.RunAction(capture.Name), "暂停快捷键不影响命令直接调用功能");
            Set(app, "_hotkeysSuspended", false);
            window.SetActiveTool("Brush");
            Check(!session.CanHandleRecordingAction && !Wait(app.RunCaptureAsync()), "切换工具立即退出启停行为");
            window.SetActiveTool("Record"); window.Hide();
            Check(!Wait(app.RunCaptureAsync()), "隐藏的待录窗口不启动录制");
            window.Show(); Pump();
            CheckRecordingFinish(app, session, window, capture);
        }
        finally
        {
            ((Action)typeof(CaptureSession).GetField("_detachRecordAction", Instance)!.GetValue(session)!)();
            Set(app, "_activeSession", null); Set(app, "_captureRunning", false); Set(app, "_hotkeysSuspended", false);
            window.Close(); Pump();
        }
        Check(app.CanDispatchAction(other), "会话结束后恢复普通动作分发");
    }

    private static void CheckRecordingFinish(App app, CaptureSession session, CaptureWindow window, ActionDefinition capture)
    {
        string[] names = ["<IsBusy>k__BackingField", "<IsRecording>k__BackingField", "<IsPaused>k__BackingField",
            "_countdownPhase", "_stopRequested", "_session", "_overlay"];
        var fields = names.Select(name => typeof(RecordFlow).GetField(name, Static)!).ToArray();
        var original = fields.Select(field => field.GetValue(null)).ToArray();
        void State(string name, object? value) => fields[Array.IndexOf(names, name)].SetValue(null, value);
        var overlay = new RecordOverlayWindow();
        var recording = new FakeRecordingSession();
        int cancelled = 0;
        overlay.CountdownCancelRequested += (_, _) => cancelled++;
        try
        {
            State("<IsBusy>k__BackingField", true); State("_countdownPhase", true); State("_overlay", overlay);
            Set(session, "_recordStarting", true); window.Hide();
            Check(Wait(app.RunScriptAsync("yuSnip.screenShot();")), "倒计时接受区域截图调用"); Pump();
            Check(cancelled == 1, "倒计时调用复用取消事件");
            State("_countdownPhase", false); State("_overlay", null); State("_session", recording);
            State("<IsRecording>k__BackingField", true); window.Close(); Pump();
            foreach (bool paused in new[] { false, true })
            {
                State("_stopRequested", false); State("<IsPaused>k__BackingField", paused);
                recording.IsPaused = paused;
                int before = recording.Stops;
                app.RunAction(capture.Name);
                app.RunActionById(capture.Id);
                Check(Wait(app.RunScriptAsync("yuSnip.screenShot();")), "录制或暂停时命令和脚本可完成录制");
                Pump();
                Check(SpinWait.SpinUntil(() => recording.Stops > before, 2000) && recording.Stops == before + 1,
                    "截图窗口关闭后仍可完成录制，连续请求只停止引擎一次");
            }
        }
        finally
        {
            Pump();
            for (int i = 0; i < fields.Length; i++) fields[i].SetValue(null, original[i]);
            overlay.Close(); Pump();
        }
    }

    private static void CheckMousePrefixSystemRecovery()
    {
        const nuint tag = 0x55AA1234;
        var ctx = new MousePrefixNative.Context((nint)0x1001, (nint)0x1002, 1234, (nint)0x0409);
        int dispatched = 0;
        var now = 10_000L;
        var downKeys = new HashSet<uint>();
        var dragAction = new ActionDefinition
        {
            Id = "test.prefix.drag",
            Name = "测试引导键拖动",
            Enabled = true,
            Script = "yuSnip.screenShot();",
            MouseButton = ActionMouseButton.Left,
            MouseTrigger = ActionMouseTrigger.Drag,
            MousePrefixKey = new ActionMouseKey(0x14, 0x3A, false), // CapsLock
        };
        using var service = new GlobalMouseActionService(
            dispatch: (_, _) => dispatched++,
            canStart: _ => true,
            testInputTag: tag,
            testKeyboardChain: (_, _, _) => 0,
            testReadContext: () => ctx,
            testCanReplay: _ => true,
            testSend: inputs => (uint)inputs.Length,
            testMouseChain: (_, _, _) => 0);
        service.TestTickSource = () => now;
        service.TestAsyncKeyDown = vk => downKeys.Contains(vk);
        service.Configure([dragAction]);

        // 1) 模拟休眠/锁屏前残留普通脏键（A）、_yieldedToPeer 以及卡住的引导键，系统恢复复位后应立刻恢复触发。
        service.TestObserveSharedKey(new ActionMouseKey(0x41, 0x1E, false), up: false); // A 键未松开
        service.TestSetYieldedToPeer(true);
        SendTestKey(service, tag, 0x14, 0x3A, up: false);
        Check(service.TestPrefixNeedsHook, "恢复前引导键处于待处理状态");

        service.TestSimulateSystemTransition(isResume: true);
        Check(!service.TestPrefixNeedsHook, "系统过渡复位清空卡住的引导键周期");
        Check(service.TestRawHeldCount == 0, "系统过渡复位清空残留 Raw Input 按住键");

        // 复位后按下 CapsLock + 左键拖动应正常触发
        downKeys.Add(0x14);
        SendTestKey(service, tag, 0x14, 0x3A, up: false);
        SendTestMouse(service, tag, 0x0201, 100, 100);
        Check(dispatched == 1, "系统恢复复位后引导键+左键拖动立即恢复可触发");
        SendTestMouse(service, tag, 0x0202, 120, 120);
        downKeys.Remove(0x14);
        SendTestKey(service, tag, 0x14, 0x3A, up: true);

        // 2) 模拟普通键漏收 KEYUP（物理已松开），幽灵脏键经看门狗超时后自动回收，不再阻挡引导键。
        service.TestObserveSharedKey(new ActionMouseKey(0x42, 0x30, false), up: false); // B 键漏收 KEYUP
        service.TestSetRawHeldLastDownTick(0x42, now);
        Check(service.TestRawHeldCount == 1, "模拟 B 键漏收 KEYUP 后仍在 Raw Held 中");
        now += 5000;
        Check(service.TestTickPrefixWatchdog(), "超时幽灵脏键被看门狗回收");
        Check(service.TestRawHeldCount == 0, "看门狗回收后 Raw Held 归零");

        downKeys.Add(0x14);
        SendTestKey(service, tag, 0x14, 0x3A, up: false);
        SendTestMouse(service, tag, 0x0201, 200, 200);
        Check(dispatched == 2, "幽灵脏键回收后引导键+左键拖动正常触发");
        SendTestMouse(service, tag, 0x0202, 220, 220);
        downKeys.Remove(0x14);
        SendTestKey(service, tag, 0x14, 0x3A, up: true);
    }

    private static nint SendTestKey(GlobalMouseActionService service, nuint tag, uint vk, uint scan, bool up)
    {
        var data = new ScreenCaptureTool.Platform.NativeMethods.KBDLLHOOKSTRUCT
        {
            vkCode = vk,
            scanCode = scan,
            flags = 0x10,
            time = (uint)Environment.TickCount64,
            dwExtraInfo = (nint)tag,
        };
        nint ptr = System.Runtime.InteropServices.Marshal.AllocHGlobal(
            System.Runtime.InteropServices.Marshal.SizeOf<ScreenCaptureTool.Platform.NativeMethods.KBDLLHOOKSTRUCT>());
        try
        {
            System.Runtime.InteropServices.Marshal.StructureToPtr(data, ptr, false);
            return service.TestKeyboardHook(0, up ? 0x101 : 0x100, ptr);
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FreeHGlobal(ptr);
        }
    }

    private static nint SendTestMouse(GlobalMouseActionService service, nuint tag, int msg, int x, int y)
    {
        var data = new ScreenCaptureTool.Platform.NativeMethods.MSLLHOOKSTRUCT
        {
            pt = new ScreenCaptureTool.Platform.NativeMethods.POINT { X = x, Y = y },
            mouseData = 0,
            flags = 0x01,
            time = (uint)Environment.TickCount64,
            dwExtraInfo = (nint)tag,
        };
        nint ptr = System.Runtime.InteropServices.Marshal.AllocHGlobal(
            System.Runtime.InteropServices.Marshal.SizeOf<ScreenCaptureTool.Platform.NativeMethods.MSLLHOOKSTRUCT>());
        try
        {
            System.Runtime.InteropServices.Marshal.StructureToPtr(data, ptr, false);
            return service.TestMouseHook(0, msg, ptr);
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FreeHGlobal(ptr);
        }
    }

    private static void Set(object target, string name, object? value)
        => ((target is App ? typeof(App) : target.GetType()).GetField(name, Instance)
            ?? throw new MissingFieldException(name)).SetValue(target, value);
    private static bool Wait(Task<bool> task)
    {
        var timeout = System.Diagnostics.Stopwatch.StartNew();
        while (!task.IsCompleted && timeout.ElapsedMilliseconds < 3000) { Pump(); Thread.Sleep(1); }
        if (!task.IsCompleted) throw new TimeoutException("功能入口未完成");
        return task.GetAwaiter().GetResult();
    }
    private static void Pump() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(2); }
    private static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
        checks++;
    }

    private sealed class FakeRecordingSession : IRecordingSession
    {
        private int stops;
        public int Stops => Volatile.Read(ref stops);
        public event Action<TimeSpan>? ProgressChanged { add { } remove { } }
        public event Action<bool>? PauseStateChanged { add { } remove { } }
        public event Action<DegradeReason, string?>? Degraded { add { } remove { } }
        public event Action<string, TimeSpan>? Completed { add { } remove { } }
        public event Action<string>? Failed { add { } remove { } }
        public bool IsRecording => true;
        public bool IsPaused { get; set; }
        public RecordEngine Engine => RecordEngine.Windows;
        public string MasterMp4Path => "";
        public (int W, int H) MasterSizePx => (800, 600);
        public bool Start(out string? error) { error = null; return true; }
        public void Pause() { }
        public void Resume() { }
        public void AutoPause() { }
        public void Stop() => Interlocked.Increment(ref stops);
        public void Abort() { }
        public TimeSpan Elapsed() => TimeSpan.Zero;
        public void Dispose() { }
    }
}

public sealed class RecordingCheckApp : App
{
    public override void OnFrameworkInitializationCompleted() { }
}
