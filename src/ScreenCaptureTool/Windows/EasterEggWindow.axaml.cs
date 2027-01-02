using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using ScreenCaptureTool.Core;
using ScreenCaptureTool.Core.History;
using ScreenCaptureTool.Core.Update;

namespace ScreenCaptureTool.Windows;

public partial class EasterEggWindow : Window
{
    private const int TotalRounds = 5;

    private static readonly string[] Quotes =
    [
        "今天也没少截屏吧？你的灵感硬盘正在默默鼓掌。",
        "能贴在桌面上的不止便利贴，还有刚抓住的那一瞬间。",
        "据不完全统计，连点 7 次版本号的人通常好奇心比较旺盛。",
        "好记性不如烂笔头，烂笔头不如 yuSnip 顺手一框。",
        "截图一时爽，贴图一直爽，记得偶尔伸个懒腰。",
        "像素是有温度的，尤其是被你认真圈起来的那几块。",
        "如果老板路过问你在看什么，就说在校验 UI 对齐精度。",
        "翻译、识字、贴图一条龙，你其实是键盘里的特种兵。",
        "感谢一路有你，这颗小彩蛋是留给认真探索者的悄悄话。",
        "别问为什么没有第 8 次点击，问就是怕版本号真生气。"
    ];

    private static int _sessionBestScore;

    private readonly Random _rng = new();
    private readonly List<int> _roundScores = new(TotalRounds);
    private int _roundIndex = 1;
    private int _quoteIndex;
    private bool _pixelStarted;
    private bool _initialized;

    public EasterEggWindow()
    {
        InitializeComponent();
        _initialized = true;
        _quoteIndex = _rng.Next(Quotes.Length);

        PixelCanvas.RoundCompleted += OnPixelRoundCompleted;
        RenderQuote();

        Opened += (_, _) =>
        {
            StartPixelGame();
            ConfettiOverlay.Burst();
        };
        Closed += (_, _) =>
        {
            ConfettiOverlay.Stop();
            PixelCanvas.StopAnimations();
        };
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        }, RoutingStrategies.Tunnel);
    }

    public void TriggerCelebration()
    {
        ConfettiOverlay.Burst();
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.ClickCount == 1)
            BeginMoveDrag(e);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    private void OnFireConfettiClick(object? sender, RoutedEventArgs e) => ConfettiOverlay.Burst();

    private void OnModeChanged(object? sender, RoutedEventArgs e)
    {
        if (!_initialized || PanelBlindPixel == null || PanelCareerCard == null) return;
        bool isPixel = RadModeBlindPixel.IsChecked == true;
        PanelBlindPixel.IsVisible = isPixel;
        PanelCareerCard.IsVisible = !isPixel;
        if (!isPixel)
        {
            LoadCareerCardData();
        }
        else if (!_pixelStarted)
        {
            StartPixelGame();
        }
    }

    // ==================== 盲猜像素逻辑 ====================

    private void StartPixelGame()
    {
        _pixelStarted = true;
        _roundIndex = 1;
        _roundScores.Clear();
        PnlPxSummary.IsVisible = false;
        BdgPxLastScore.IsVisible = false;
        BtnPxNext.IsVisible = false;
        TxtPxFeedback.Text = "在画布上按住左键拖拽选框，松手揭晓真实宽高与目标虚线框对比。";
        RollNextTarget();
        UpdatePixelHeader();
    }

    private void RollNextTarget()
    {
        double availW = PixelCanvas.Bounds.Width > 200 ? PixelCanvas.Bounds.Width : 780;
        double availH = PixelCanvas.Bounds.Height > 160 ? PixelCanvas.Bounds.Height : 330;

        int maxW = Math.Clamp((int)(availW * 0.52), 140, 320);
        int maxH = Math.Clamp((int)(availH * 0.62), 100, 210);
        int minW = Math.Min(120, maxW);
        int minH = Math.Min(80, maxH);

        int tw = RoundTo10(_rng.Next(minW, maxW + 1));
        int th = RoundTo10(_rng.Next(minH, maxH + 1));
        PixelCanvas.StartRound(tw, th);
        TxtPxTarget.Text = $"{tw} × {th} px";
    }

    private static int RoundTo10(int value) => Math.Max(40, (int)Math.Round(value / 10.0) * 10);

    private void UpdatePixelHeader()
    {
        TxtPxRound.Text = $"第 {Math.Min(_roundIndex, TotalRounds)} / {TotalRounds} 轮";
        TxtPxAvg.Text = _roundScores.Count > 0 ? $"{(int)Math.Round(_roundScores.Average())} 分" : "—";
        TxtPxBest.Text = _sessionBestScore > 0 ? $"{_sessionBestScore} 分" : "—";
    }

    private void OnPixelRoundCompleted(BlindPixelRoundResult result)
    {
        _roundScores.Add(result.Score);
        int dw = result.ActualWidth - result.TargetWidth;
        int dh = result.ActualHeight - result.TargetHeight;
        static string FmtDelta(int d) => d == 0 ? "±0" : (d > 0 ? $"+{d}" : d.ToString(CultureInfo.InvariantCulture));

        TxtPxFeedback.Text = $"实测 {result.ActualWidth} × {result.ActualHeight} px（误差 宽 {FmtDelta(dw)} / 高 {FmtDelta(dh)} px）· {result.RankTitle}";
        TxtPxLastScore.Text = $"{result.Score} 分";
        BdgPxLastScore.IsVisible = true;
        BtnPxNext.Content = _roundIndex >= TotalRounds ? "查看总评" : "下一轮";
        BtnPxNext.IsVisible = true;
        UpdatePixelHeader();
    }

    private void OnPxOptionChanged(object? sender, RoutedEventArgs e)
    {
        if (!_initialized || PixelCanvas == null) return;
        PixelCanvas.ShowGrid = ChkPxGrid.IsChecked == true;
        PixelCanvas.RainbowMode = ChkPxRainbow.IsChecked == true;
    }

    private void OnPxRestartClick(object? sender, RoutedEventArgs e) => StartPixelGame();

    private void OnPxNextClick(object? sender, RoutedEventArgs e)
    {
        if (_roundIndex >= TotalRounds)
        {
            int avg = _roundScores.Count > 0 ? (int)Math.Round(_roundScores.Average()) : 0;
            var (rankTitle, rankComment) = BlindPixelCanvasControl.RankOf(avg);
            if (avg > _sessionBestScore)
            {
                _sessionBestScore = avg;
                ConfettiOverlay.Burst();
            }

            TxtSumScore.Text = avg.ToString(CultureInfo.InvariantCulture);
            TxtSumRank.Text = rankTitle;
            TxtSumComment.Text = rankComment;
            TxtSumBreakdown.Text = "各轮得分：" + string.Join("  ·  ", _roundScores.Select((s, i) => $"R{i + 1}: {s}"));
            PnlPxSummary.IsVisible = true;
            UpdatePixelHeader();
            return;
        }

        _roundIndex++;
        BdgPxLastScore.IsVisible = false;
        BtnPxNext.IsVisible = false;
        TxtPxFeedback.Text = "保持手感，继续盲拉下一组目标尺寸。";
        RollNextTarget();
        UpdatePixelHeader();
    }

    private async void OnPxCopySummaryClick(object? sender, RoutedEventArgs e)
    {
        if (_roundScores.Count == 0) return;
        int avg = (int)Math.Round(_roundScores.Average());
        var (rankTitle, _) = BlindPixelCanvasControl.RankOf(avg);
        string text = $"我在 yuSnip「盲猜像素」5 轮挑战拿到 {avg} 分（{rankTitle}）：{string.Join(" / ", _roundScores)}";
        try
        {
            if (Clipboard is not { } clipboard)
            {
                TxtPxFeedback.Text = "剪贴板暂不可用。";
                return;
            }
            await clipboard.SetTextAsync(text);
            TxtPxFeedback.Text = "战绩已复制到剪贴板，快去群里晒一晒。";
        }
        catch (Exception ex)
        {
            AppLogger.Warn("盲猜像素战绩复制失败：" + ex.Message);
            TxtPxFeedback.Text = "复制失败，请稍后重试。";
        }
    }

    // ==================== 生涯纪念卡逻辑 ====================

    private void LoadCareerCardData()
    {
        long shot = UsageStatistics.ScreenshotCount;
        long pin = UsageStatistics.StickerCount;
        long ocr = UsageStatistics.OcrCount;
        long trans = UsageStatistics.TranslateCount;
        long ai = UsageStatistics.AiChatCount;
        long total = UsageStatistics.TotalCount;

        TxtStatShot.Text = shot.ToString("N0", CultureInfo.InvariantCulture);
        TxtStatPin.Text = pin.ToString("N0", CultureInfo.InvariantCulture);
        TxtStatOcr.Text = ocr.ToString("N0", CultureInfo.InvariantCulture);
        TxtStatTrans.Text = trans.ToString("N0", CultureInfo.InvariantCulture);
        TxtStatAi.Text = ai.ToString("N0", CultureInfo.InvariantCulture);
        TxtStatTotal.Text = total.ToString("N0", CultureInfo.InvariantCulture);

        int days = ComputeCompanionDays();
        TxtCardDays.Text = $"{days} 天";
        TxtCardVersion.Text = "v" + UpdateService.CurrentVersionStr;

        var (peakDay, peakCount, latestNight) = ComputeScreenshotHighlights();
        TxtPeakDay.Text = peakDay.HasValue && peakCount > 0
            ? $"{peakDay.Value:yyyy-MM-dd} · {peakCount} 次"
            : "暂无记录";
        TxtLatestNight.Text = latestNight.HasValue
            ? $"{latestNight.Value:yyyy-MM-dd} · {latestNight.Value:HH:mm}"
            : "暂无记录";

        if (total <= 0)
        {
            TxtCardTitle.Text = "初遇萌新";
            TxtCardBadge.Text = "NEW";
            TxtCardDominant.Text = "主力技能：虚位以待";
            UpdateRatioColumns(1, 1, 1, 1, 1);
        }
        else
        {
            var items = new (string Title, string Badge, string Name, long Count)[]
            {
                ("瞬息捕手", "SSR", "截图", shot),
                ("桌面钉子户", "SR+", "贴图", pin),
                ("文字收割机", "SSR", "OCR", ocr),
                ("跨语种特工", "UR", "翻译", trans),
                ("赛博问诊师", "UR", "AI 对话", ai)
            };
            var top = items.OrderByDescending(x => x.Count).First();
            int pct = (int)Math.Round(top.Count * 100.0 / Math.Max(1, total));
            TxtCardTitle.Text = top.Title;
            TxtCardBadge.Text = top.Badge;
            TxtCardDominant.Text = $"主力技能：{top.Name}占比 {pct}%";
            UpdateRatioColumns(shot, ai, ocr, trans, pin);
        }

        RenderQuote();
    }

    private void UpdateRatioColumns(long shot, long ai, long ocr, long trans, long pin)
    {
        var cols = StatRatioGrid.ColumnDefinitions;
        if (cols.Count < 5) return;
        cols[0].Width = new GridLength(shot, GridUnitType.Star);
        cols[1].Width = new GridLength(ai, GridUnitType.Star);
        cols[2].Width = new GridLength(ocr, GridUnitType.Star);
        cols[3].Width = new GridLength(trans, GridUnitType.Star);
        cols[4].Width = new GridLength(pin, GridUnitType.Star);
    }

    private static (DateTime? PeakDay, long PeakCount, DateTime? LatestNight) ComputeScreenshotHighlights()
    {
        var dayCounts = new Dictionary<DateTime, long>();
        DateTime? peakDay = UsageStatistics.PeakScreenshotDate;
        long peakCount = UsageStatistics.PeakScreenshotCount;
        DateTime? latestNight = UsageStatistics.LatestScreenshotAt;

        try
        {
            foreach (var day in UsageStatistics.GetRecentDays(90))
            {
                if (day.Screenshot > 0)
                {
                    dayCounts[day.Date.Date] = day.Screenshot;
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("读取近 90 天统计失败：" + ex.Message);
        }

        try
        {
            var historyCounts = new Dictionary<DateTime, long>();
            foreach (var item in CaptureHistoryStore.LoadAll())
            {
                var dt = item.CapturedAt;
                if (dt.Year < 2020) continue;

                var d = dt.Date;
                historyCounts[d] = historyCounts.TryGetValue(d, out long c) ? c + 1 : 1;

                if (!latestNight.HasValue ||
                    UsageStatistics.GetNightOrderSeconds(dt) > UsageStatistics.GetNightOrderSeconds(latestNight.Value) ||
                    (UsageStatistics.GetNightOrderSeconds(dt) == UsageStatistics.GetNightOrderSeconds(latestNight.Value) && dt > latestNight.Value))
                {
                    latestNight = dt;
                }
            }

            foreach (var kv in historyCounts)
            {
                if (!dayCounts.TryGetValue(kv.Key, out long existing) || kv.Value > existing)
                {
                    dayCounts[kv.Key] = kv.Value;
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("读取截图历史极值失败：" + ex.Message);
        }

        foreach (var kv in dayCounts)
        {
            if (kv.Value > peakCount || (kv.Value == peakCount && (!peakDay.HasValue || kv.Key > peakDay.Value)))
            {
                peakCount = kv.Value;
                peakDay = kv.Key;
            }
        }

        if (peakCount <= 0) peakDay = null;
        return (peakDay, peakCount, latestNight);
    }

    private static int ComputeCompanionDays()
    {
        DateTime earliest = DateTime.Today;
        try
        {
            foreach (var day in UsageStatistics.GetRecentDays(90))
            {
                if (day.Total > 0 && day.Date.Date < earliest)
                {
                    earliest = day.Date.Date;
                }
            }
            if (File.Exists(UsageStatistics.StatsPath))
            {
                var d = File.GetCreationTime(UsageStatistics.StatsPath).Date;
                if (d.Year >= 2020 && d < earliest) earliest = d;
            }
            if (File.Exists(AppSettings.SettingsPath))
            {
                var d = File.GetCreationTime(AppSettings.SettingsPath).Date;
                if (d.Year >= 2020 && d < earliest) earliest = d;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("计算陪伴天数失败：" + ex.Message);
        }
        int days = (DateTime.Today - earliest).Days + 1;
        return Math.Max(1, days);
    }

    private void RenderQuote()
    {
        TxtQuote.Text = Quotes[_quoteIndex];
        TxtQuoteIndex.Text = $"{_quoteIndex + 1} / {Quotes.Length}";
    }

    private void OnNextQuoteClick(object? sender, RoutedEventArgs e)
    {
        _quoteIndex = (_quoteIndex + 1) % Quotes.Length;
        RenderQuote();
    }

    private void OnQuoteCardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _quoteIndex = (_quoteIndex + 1) % Quotes.Length;
        RenderQuote();
        e.Handled = true;
    }

    private async void OnCopyCardTextClick(object? sender, RoutedEventArgs e)
    {
        string text =
            $"【yuSnip 生涯纪念卡 · v{UpdateService.CurrentVersionStr}】\n" +
            $"称号：{TxtCardTitle.Text}（{TxtCardBadge.Text}） · 已陪伴 {TxtCardDays.Text}\n" +
            $"截图 {TxtStatShot.Text} · 贴图 {TxtStatPin.Text} · OCR {TxtStatOcr.Text} · 翻译 {TxtStatTrans.Text} · AI 对话 {TxtStatAi.Text}（合计 {TxtStatTotal.Text}）\n" +
            $"截图最多：{TxtPeakDay.Text} · 截图最晚：{TxtLatestNight.Text}\n" +
            $"今日灵感签：{TxtQuote.Text}";
        try
        {
            if (Clipboard is not { } clipboard)
            {
                TxtCardStatus.Text = "剪贴板暂不可用。";
                return;
            }
            await clipboard.SetTextAsync(text);
            TxtCardStatus.Text = "已复制纪念卡文案。";
        }
        catch (Exception ex)
        {
            AppLogger.Warn("纪念卡文案复制失败：" + ex.Message);
            TxtCardStatus.Text = "复制失败，请稍后重试。";
        }
    }

    private void OnPinCareerCardClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            CareerCardRoot.UpdateLayout();
            var size = CareerCardRoot.Bounds.Size;
            if (size.Width < 10 || size.Height < 10)
            {
                TxtCardStatus.Text = "卡片尚未完成排版，请稍后再试。";
                return;
            }

            double scale = Math.Clamp(RenderScaling > 0 ? RenderScaling * 1.25 : 1.5, 1.0, 2.5);
            var pixelSize = new PixelSize(
                (int)Math.Ceiling(size.Width * scale),
                (int)Math.Ceiling(size.Height * scale));
            using var rtb = new RenderTargetBitmap(pixelSize, new Vector(96 * scale, 96 * scale));
            rtb.Render(CareerCardRoot);

            using var ms = new MemoryStream();
            rtb.Save(ms);
            ms.Position = 0;

            // 先用临时 Bitmap 解码，再克隆为独立位图脱离 MemoryStream 生命周期
            using var tempBmp = new System.Drawing.Bitmap(ms);
            var stickerBmp = new System.Drawing.Bitmap(tempBmp);

            var sticker = new StickerWindow(stickerBmp);
            sticker.CenterStickerOnWorkArea();
            sticker.Show();
            sticker.Activate();
            StickerFocusManager.SetFocus(sticker);

            ConfettiOverlay.Burst();
            TxtCardStatus.Text = "已把生涯纪念卡钉到桌面，可自由拖动或滚轮缩放。";
        }
        catch (Exception ex)
        {
            AppLogger.Warn("钉出纪念卡贴图失败：" + ex.Message);
            TxtCardStatus.Text = "钉到桌面失败：" + ex.Message;
        }
    }
}
