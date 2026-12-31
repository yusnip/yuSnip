using System.Text;
using System.Text.Json;
using ScreenCaptureTool.Core;
using ScreenCaptureTool.Core.Actions;
using ScreenCaptureTool.Core.Ai;
using ScreenCaptureTool.Core.Capture;
using ScreenCaptureTool.Core.Capture.Annotations;
using ScreenCaptureTool.Core.CloudSync;
using ScreenCaptureTool.Core.History;
using ScreenCaptureTool.Services;
using ScreenCaptureTool.Windows;
using Rectangle = System.Drawing.Rectangle;

internal static partial class Program
{
    private static void CheckWorkflows()
    {
        CheckTrayPlacement();
        CheckExports();
        CheckScreenshotSave();
        CheckReOcr();
        CheckHistoryFiles();
        CheckSettingsRecovery();
        CheckStreaming();
        CheckCachedTranslation();

        string message = @"D:\notes\new.png" + Environment.NewLine + "第二行";
        var step = ActionModuleRegistry.CreateStep("output.toast", [], 0)
            .WithParam("source", "Custom").WithParam("msg", message);
        string script = ActionModuleRegistry.BuildScript([step]);
        Check(ActionModuleRegistry.TryParseSteps(script, out var parsed) && parsed.Single().GetParam("msg", "") == message,
            "提示文案往返保留路径和换行");
    }

    private static void CheckScreenshotSave()
    {
        int writes = 0;
        var settings = new AppSettings { SaveDirectory = AppSettings.SettingsDirectory, FileNameTemplate = "fixed" };
        var session = new CaptureSession(settings, null, _ => throw new InvalidOperationException(), (image, _) =>
        {
            writes++;
            return Task.FromResult(image.Width > 0);
        });
        var bounds = new Rectangle(0, 0, 24, 24);
        using var frame = new CapturedFrame(new System.Drawing.Bitmap(24, 24), bounds, 1);
        string Save(bool copy)
        {
            settings.CopyToClipboardAfterSave = copy;
            var task = (Task<string?>)typeof(CaptureSession).GetMethod("SaveResultAsync", Instance)!
                .Invoke(session, [frame, bounds, new AnnotationDocument(), null, null])!;
            return task.GetAwaiter().GetResult()!;
        }
        string first = Save(false);
        Check(writes == 0 && File.Exists(first), "关闭保存后复制只写文件");
        string second = Save(true);
        Check(writes == 1 && first != second && File.Exists(second), "保存后只复制一次并保留同名截图");
        using var saved = new System.Drawing.Bitmap(second);
        Check(saved.Width >= bounds.Width, "保存的 PNG 回读成功");
    }

    private static void CheckReOcr()
    {
        var type = typeof(OcrWindow);
        var window = (OcrWindow)type.GetConstructors(Instance).Single()
            .Invoke(["first", new System.Drawing.Bitmap(16, 16), null, 0d]);
        try
        {
            var slow = new TaskCompletionSource<OcrResultData>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = window.RecognizeAgainAsync(false, "", async (input, _) =>
            {
                var data = await slow.Task;
                if (input.Width != 16) throw new Exception("识别任务未保留独立图像");
                return data;
            });
            type.GetMethod("SetContent", Instance)!.Invoke(window, ["second", new System.Drawing.Bitmap(32, 32), null, 0d]);
            slow.SetResult(new OcrResultData { Text = "stale" });
            async Task<bool> Complete() { await pending; return true; }
            Wait(Complete());
            var text = (List<string>)type.GetField("_initialLines", Instance)!.GetValue(window)!;
            Check(text.Single() == "second" && !(bool)type.GetField("_reOcrBusy", Instance)!.GetValue(window)!,
                "旧图识别结果不能覆盖新图");
        }
        finally { window.Close(); }
    }

    private static void CheckTrayPlacement()
    {
        Rectangle screen = new(-1920, -120, 1920, 1080);
        foreach (int width in new[] { 240, 360 })
        {
            Rectangle bottom = new(-1920, -120, 1920, 1040);
            var (x, y) = TrayMenuPositioner.ComputeAnchoredPosition(screen, bottom, width, 420, 12);
            Check(x + width == bottom.Right - 12 && y + 420 == bottom.Bottom - 12, "副屏菜单重排保持右下角");
            Check(TrayMenuPositioner.ComputeAnchoredPosition(screen, new(-1920, -80, 1920, 1040), width, 420, 8)
                == (-width - 8, -72), "顶部任务栏");
            Check(TrayMenuPositioner.ComputeAnchoredPosition(screen, new(-1870, -120, 1870, 1080), width, 420, 8)
                == (-1862, 532), "左侧任务栏");
        }
    }

    private static void CheckExports()
    {
        var settings = new AppSettings { SaveDirectory = AppSettings.SettingsDirectory, FileNameTemplate = "图_{yyyy}_{MM}_{dd}" };
        string png = CaptureSession.ResolveActionSavePath(settings, ".png");
        Check(!png.Contains('{') && png.EndsWith(".png"), "分段日期命名");
        foreach (string path in new[] { png, Path.ChangeExtension(png, ".mp4") })
        {
            File.WriteAllText(path, "original");
            using (var failed = new PendingExport(path)) File.WriteAllText(failed.TemporaryPath, "partial");
            Check(File.ReadAllText(path) == "original", "未完成的导出不能破坏旧文件");
            using var output = new PendingExport(path);
            File.WriteAllText(output.TemporaryPath, "new");
            string result = output.Commit();
            Check(path != result && File.ReadAllText(path) == "original" && File.ReadAllText(result) == "new",
                "同名快存和格式变更保留两份成品");
        }
    }

    private static void CheckHistoryFiles()
    {
        string root = Path.Combine(AppSettings.SettingsDirectory, "history-test");
        var settings = AppSettings.Current;
        settings.CaptureHistoryDirectory = root;
        settings.CaptureHistoryMode = "On";
        settings.CaptureHistoryFileNameTemplate = "same";
        settings.CaptureHistoryMaxCount = 20;
        settings.CaptureHistoryIncludeScreenshots = settings.CaptureHistoryIncludeStickers = true;
        CaptureHistoryStore.InvalidateDirectoryCache();
        using var bitmap = new System.Drawing.Bitmap(8, 8);
        string Add(CaptureHistorySource source)
        {
            string id = CaptureHistoryStore.TryRecord(bitmap, source, null, settings)
                ?? throw new Exception("未创建历史");
            if (!SpinWait.SpinUntil(() => CaptureHistoryStore.LoadAll().Any(i => i.Id == id), 5000))
                throw new Exception("后台历史写入超时");
            return id;
        }
        string shot = Add(CaptureHistorySource.Save);
        string sticker = Add(CaptureHistorySource.Sticker);
        string stickerPath = CaptureHistoryStore.ResolveExistingImagePath(sticker)!;
        Check(CaptureHistoryStore.Delete(shot) && File.Exists(stickerPath), "删除截图保留同名贴图");
        string next = Add(CaptureHistorySource.Save);
        for (int i = 0; i < 19; i++) Add(CaptureHistorySource.Save);
        Check(!File.Exists(stickerPath) && File.Exists(CaptureHistoryStore.ResolveExistingImagePath(next))
            && CaptureHistoryStore.LoadAll().Count == 20, "自动清理贴图保留同名截图");

        string conflict = Directory.CreateDirectory(root + "-conflict").FullName;
        string index = Path.Combine(conflict, "index.ini");
        File.WriteAllText(index, "existing");
        Check(CaptureHistoryStore.MigrateDirectory(root, conflict).FailedFiles > 0 && File.ReadAllText(index) == "existing"
            && CaptureHistoryStore.LoadAll().Count == 20, "已存在索引时保留两端");
        string collision = Directory.CreateDirectory(root + "-collision").FullName;
        string existing = Path.Combine(collision, "ocr_tried.txt");
        File.WriteAllText(existing, "existing");
        File.WriteAllText(Path.Combine(root, "ocr_tried.txt"), "incoming");
        Check(CaptureHistoryStore.MigrateDirectory(root, collision).FailedFiles > 0 &&
            File.ReadAllText(existing) == "existing" && Directory.GetFiles(collision, "*", SearchOption.AllDirectories).Length == 1 &&
            CaptureHistoryStore.LoadAll().Count == 20, "中途遇同名文件撤回本轮副本");
        Check(CaptureHistoryStore.MigrateDirectory(root, Path.Combine(root, "nested")).FailedFiles > 0, "拒绝嵌套迁移");
        string destination = root + "-new";
        Check(CaptureHistoryStore.MigrateDirectory(root, destination).FailedFiles == 0, "迁移到新目录");
        settings.CaptureHistoryDirectory = destination;
        CaptureHistoryStore.InvalidateDirectoryCache();
        Check(CaptureHistoryStore.LoadAll().Count == 20, "迁移后重新读取索引和图片");
    }

    private static void CheckSettingsRecovery()
    {
        var settings = AppSettings.Current;
        settings.MattingResultDestination = AppSettings.MattingResultSticker;
        settings.RecSaveDirectory = @"D:\local-recording";
        settings.Save();
        Check(AppSettings.Load().MattingResultDestination == AppSettings.MattingResultSticker, "抠图去向保存回读");
        string path = AppSettings.SettingsPath;
        string before = File.ReadAllText(path);
        var backup = CloudConfigHelper.ExportToJson();
        Check(CloudConfigHelper.ImportFromJson(backup).Ok, "本机生成的 v2 备份可恢复");
        before = File.ReadAllText(path);
        AppSettings fallback;
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            fallback = AppSettings.Load();
        fallback.ThemeMode = "浅色";
        fallback.Save();
        Check(File.ReadAllText(path) == before, "读取失败的实例不能覆盖配置");
        string remote = "ThemeMode=暗色\nCaptureHistoryDirectory=D:\\remote\nRecSaveDirectory=D:\\remote\n";
        string ini = Convert.ToBase64String(Encoding.UTF8.GetBytes(remote));
        string broken = JsonSerializer.Serialize(new { ini, version = 2, actions = "bad!" });
        Check(!CloudConfigHelper.ImportFromJson(broken).Ok && File.ReadAllText(path) == before, "损坏附带段不提交主配置");
        var snapshot = new CloudSnapshot([remote, "", "", ""], false);
        string directory = AppSettings.SettingsDirectory;
        try
        {
            CloudConfigTransaction.Apply(directory, snapshot, CloudSnapshot.Capture(directory, false).Hash,
                i => { if (i == 1) throw new IOException("simulated"); });
            Check(false, "模拟的写入中断必须上报");
        }
        catch (IOException ex) when (ex.Message == "simulated")
        {
            Check(File.ReadAllText(path) == before, "写入到第二段失败时回滚主配置");
        }
        var merged = CloudSnapshot.ParseSettings(snapshot.MergeLocal(AppSettings.SettingsDirectory)[0]);
        Check(merged["CaptureHistoryDirectory"] == settings.CaptureHistoryDirectory &&
            merged["RecSaveDirectory"] == settings.RecSaveDirectory, "自动同步保留本机路径");
        Check(CloudConfigHelper.ImportFromJson(JsonSerializer.Serialize(new { ini, version = 1 })).Ok, "旧版备份可恢复");
        var restored = CloudSnapshot.ParseSettings(File.ReadAllText(path));
        Check(restored["CaptureHistoryDirectory"] == settings.CaptureHistoryDirectory &&
            restored["RecSaveDirectory"] == settings.RecSaveDirectory && restored["ThemeMode"] == "暗色", "手动恢复保留本机路径");
    }

    private static void CheckStreaming()
    {
        const string delta = "data:{\"choices\":[{\"delta\":{\"content\":\"OK\"}}]}\n";
        static string Read(string input, bool claude = false)
        {
            string text = "";
            AiVisionService.ReadStreamAsync(new StringReader(input), claude, s => text += s, null, default)
                .GetAwaiter().GetResult();
            return text;
        }
        Check(Read(delta + "data: [DONE]\n") == "OK", "完整 OpenAI 响应");
        Check(Read("data: {\"type\":\"content_block_delta\",\"delta\":{\"text\":\"OK\"}}\ndata: {\"type\":\"message_stop\"}", true) == "OK",
            "完整 Claude 响应");
        try { Read(delta); Check(false, "中断响应不能算成功"); }
        catch (EndOfStreamException) { Check(true, "识别中断"); }
        try { Read(delta + "data: {\"error\":{\"message\":\"error\"}}\n"); Check(false, "错误响应不能算成功"); }
        catch (HttpRequestException) { Check(true, "识别服务错误"); }
    }

    private static void CheckCachedTranslation()
    {
        var window = new TranslationResultWindow();
        try
        {
            var type = window.GetType();
            void Set(string name, object value) => type.GetField(name, Instance)!.SetValue(window, value);
            object Get(string name) => type.GetField(name, Instance)!.GetValue(window)!;
            Set("_mergedTargetText", "cached");
            type.GetMethod("SaveCurrentToEngineCache", Instance)!.Invoke(window, null);
            string target = (string)Get("_currentTargetLang");
            Set("_currentTargetLang", "ja");
            Set("_loading", true);
            using var slow = new CancellationTokenSource();
            var token = slow.Token;
            Set("_cts", slow);
            type.GetMethod("TriggerLanguageChangeTranslate", Instance)!.Invoke(window, [Get("_currentSourceLang"), target]);
            Check(token.IsCancellationRequested && !(bool)Get("_loading") && (string)Get("_mergedTargetText") == "cached",
                "返回已缓存语言取消上次请求");
        }
        finally { window.Close(); }
    }
}
