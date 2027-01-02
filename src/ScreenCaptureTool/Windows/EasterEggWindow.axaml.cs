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
        ActualThemeVariantChanged += (_, _) => UpdateRoundListUi();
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
        double availW = PixelCanvas.Bounds.Width > 200 ? PixelCanvas.Bounds.Width - BlindPixelCanvasControl.RulerSize : 560;
        double availH = PixelCanvas.Bounds.Height > 160 ? PixelCanvas.Bounds.Height - BlindPixelCanvasControl.RulerSize : 360;

        int maxW = Math.Clamp((int)(availW * 0.52), 140, 320);
        int maxH = Math.Clamp((int)(availH * 0.60), 100, 210);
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
        TxtPxAvg.Text = _roundScores.Count > 0 ? $"{(int)Math.Round(_roundScores.Average())} 分" : "—";
        TxtPxBest.Text = _sessionBestScore > 0 ? $"{_sessionBestScore} 分" : "—";
        UpdateRoundListUi();
    }

    private IBrush ResolveThemeBrush(string key, IBrush fallback)
    {
        if (this.TryFindResource(key, ActualThemeVariant, out var res) && res is IBrush b)
            return b;
        return fallback;
    }

    private void UpdateRoundListUi()
    {
        if (!_initialized) return;
        var borders = new[] { BdrRound1, BdrRound2, BdrRound3, BdrRound4, BdrRound5 };
        var labels = new[] { TxtRoundLabel1, TxtRoundLabel2, TxtRoundLabel3, TxtRoundLabel4, TxtRoundLabel5 };
        var scores = new[] { TxtRoundScore1, TxtRoundScore2, TxtRoundScore3, TxtRoundScore4, TxtRoundScore5 };

        var selectedBg = ResolveThemeBrush("SctWorkspaceSelectedBrush", Brushes.Transparent);
        var brandFg = ResolveThemeBrush("SctWorkspaceBrandTextBrush", Brushes.MediumSlateBlue);
        var cardBg = ResolveThemeBrush("SctCardFillBrush", Brushes.Transparent);
        var softBorder = ResolveThemeBrush("SctSoftBorderBrush", Brushes.Gray);
        var primaryFg = ResolveThemeBrush("SctTextPrimaryBrush", Brushes.Black);
        var secondaryFg = ResolveThemeBrush("SctTextSecondaryBrush", Brushes.DimGray);
        var mutedFg = ResolveThemeBrush("SctTextMutedBrush", Brushes.Gray);
        var goodFg = new SolidColorBrush(Color.Parse("#22C55E"));

        for (int i = 0; i < TotalRounds; i++)
        {
            int roundNum = i + 1;
            bool done = i < _roundScores.Count;
            bool current = !done && roundNum == _roundIndex;

            if (done)
            {
                int sc = _roundScores[i];
                borders[i].Background = cardBg;
                borders[i].BorderBrush = softBorder;
                labels[i].Foreground = primaryFg;
                labels[i].FontWeight = FontWeight.Normal;
                scores[i].Text = $"{sc} 分";
                scores[i].Foreground = sc >= 84 ? goodFg : primaryFg;
            }
            else if (current)
            {
                borders[i].Background = selectedBg;
                borders[i].BorderBrush = Brushes.Transparent;
                labels[i].Foreground = brandFg;
                labels[i].FontWeight = FontWeight.SemiBold;
                scores[i].Text = "进行中";
                scores[i].Foreground = brandFg;
            }
            else
            {
                borders[i].Background = Brushes.Transparent;
                borders[i].BorderBrush = Brushes.Transparent;
                labels[i].Foreground = secondaryFg;
                labels[i].FontWeight = FontWeight.Normal;
                scores[i].Text = "待挑战";
                scores[i].Foreground = mutedFg;
            }
        }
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
            var sumLabels = new[] { TxtSumR1, TxtSumR2, TxtSumR3, TxtSumR4, TxtSumR5 };
            for (int i = 0; i < sumLabels.Length; i++)
                sumLabels[i].Text = i < _roundScores.Count ? _roundScores[i].ToString(CultureInfo.InvariantCulture) : "—";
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
            UpdateHorizontalBars(0, 0, 0, 0, 0, hasData: false);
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
            UpdateHorizontalBars(shot, ai, ocr, trans, pin, hasData: true);
        }

        RenderQuote();
    }

    private void UpdateHorizontalBars(long shot, long ai, long ocr, long trans, long pin, bool hasData)
    {
        long max = Math.Max(1, new[] { shot, ai, ocr, trans, pin }.Max());
        SetBarRatio(BarGridShot, shot, max, hasData);
        SetBarRatio(BarGridAi, ai, max, hasData);
        SetBarRatio(BarGridOcr, ocr, max, hasData);
        SetBarRatio(BarGridTrans, trans, max, hasData);
        SetBarRatio(BarGridPin, pin, max, hasData);
    }

    private static void SetBarRatio(Grid grid, long value, long max, bool hasData)
    {
        var cols = grid.ColumnDefinitions;
        if (cols.Count < 2) return;
        double ratio = hasData ? (value <= 0 ? 0.0 : Math.Clamp(value / (double)max, 0.04, 1.0)) : 0.08;
        cols[0].Width = new GridLength(ratio, GridUnitType.Star);
        cols[1].Width = new GridLength(Math.Max(0.0, 1.0 - ratio), GridUnitType.Star);
        grid.Opacity = hasData ? 1.0 : 0.35;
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

            double scale = Math.Clamp(RenderScaling > 0 ? RenderScaling : 1.0, 1.0, 3.0);
            var pixelSize = new PixelSize(
                Math.Max(1, (int)Math.Ceiling(size.Width * scale)),
                Math.Max(1, (int)Math.Ceiling(size.Height * scale)));
            // Avalonia 11.2.8 Skia 后端在 RenderTargetBitmap 的 DPI != 96 时会设 _postTransform，
            // 子元素触发 ClipToBounds/RestoreCanvas 后会二次叠乘 _postTransform 导致内容被放大裁切。
            // 固定以 96 DPI 建目标并通过 VisualBrush 矢量缩放到目标物理像素，可彻底规避并在高分屏保持清晰。
            using var rtb = new RenderTargetBitmap(pixelSize, new Vector(96, 96));
            using (var ctx = rtb.CreateDrawingContext(clear: true))
            {
                var brush = new VisualBrush(CareerCardRoot)
                {
                    Stretch = Stretch.Fill,
                    SourceRect = new RelativeRect(0, 0, size.Width, size.Height, RelativeUnit.Absolute)
                };
                ctx.DrawRectangle(brush, null, new Rect(0, 0, pixelSize.Width, pixelSize.Height));
            }

            using var ms = new MemoryStream();
            rtb.Save(ms);
            ms.Position = 0;

            // 先用临时 Bitmap 解码，再克隆为独立位图脱离 MemoryStream 生命周期
            using var tempBmp = new System.Drawing.Bitmap(ms);
            var stickerBmp = new System.Drawing.Bitmap(tempBmp);

            var sticker = new StickerWindow(stickerBmp, preShowScaling: scale);
            sticker.Show();
            sticker.Activate();
            Avalonia.Threading.Dispatcher.UIThread.Post(
                sticker.CenterStickerOnWorkArea,
                Avalonia.Threading.DispatcherPriority.Loaded);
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
