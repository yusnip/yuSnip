using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ScreenCaptureTool.Controls;
using ScreenCaptureTool.Core;
using ScreenCaptureTool.Core.Capture;
using ScreenCaptureTool.Core.Deps;
using ScreenCaptureTool.Core.Translation;
using ScreenCaptureTool.Services;
using ScreenCaptureTool.Utils;
using AvaloniaBitmap = Avalonia.Media.Imaging.Bitmap;
using AvaloniaPoint = Avalonia.Point;
using AvaloniaSize = Avalonia.Size;

namespace ScreenCaptureTool.Windows;

/// <summary>
/// 翻译窗口（v3）：全部使用 Workspace 主题 Token（零硬编码色值）。
/// - 有截图时提供「原图 / 翻译图」切换（按需本机合成并缓存）、缩放与复制图；
/// - 扁横条截图自动采用「上图下文」，常规图采用「左图右文」，纯文本自动收起图像区；
/// - 文本栏头直接展示 [分行 | 合并] + [双语] + [联动]（4 种正交组合零分档、零隐藏）；
/// - 窗口初始尺寸随图片宽高比与文本总量连续贴合。
/// </summary>
public partial class TranslationResultWindow : Window
{
    private const int MaxInputChars = 8000;
    private const double MinZoom = 0.15;
    private const double MaxZoom = 3.0;

    private readonly record struct AlignedLine(string Source, string Target, int[] OcrBoxIndices, int ParagraphIndex);

    private AppSettings _settings = new();
    private TranslationConfig _config = new();
    private string _engineName = string.Empty;
    private string _currentSourceLang = TranslationLanguage.Auto;
    private string _currentTargetLang = TranslationLanguage.ChineseSimplified;
    private string? _detectedSourceLang;

    // 图像与 OCR 数据
    private byte[]? _sourceImagePng;
    private byte[]? _translatedImagePng;
    private AvaloniaBitmap? _origAvaloniaBitmap;
    private AvaloniaBitmap? _translatedAvaloniaBitmap;
    private IReadOnlyList<OcrLineRegion>? _ocrLines;
    private List<OcrResultBox> _overlayBoxes = new();
    private bool _hasImage;
    private bool _imageOnTop;
    private bool _isWideStrip;
    private bool _isTallImage;
    private bool _showingTranslatedImage;
    private double _imgPixelW;
    private double _imgPixelH;
    private double _imgScale = 1.0;
    private double _imgPaneSize; // Top-Bottom 为像素高度，Left-Right 为像素宽度
    private bool _wantTranslatedImage;
    private bool _skipAutoPreGenOnOpen;
    private Task? _imgTranslateTask;
    private CancellationTokenSource? _imgTranslateCts;

    // 文本与翻译状态（分行与合并各自缓存，避免切换重翻或丢段落）
    private string _lineSourceText = string.Empty;
    private string _lineTargetText = string.Empty;
    private string _mergedSourceText = string.Empty;
    private string _mergedTargetText = string.Empty;
    private List<string> _mergedSourceParas = new();
    private List<string> _mergedTargetParas = new();
    private List<OcrNaturalFlow.OcrParagraphGroup> _paragraphGroups = new();
    private List<TranslatedUnit> _units = new();
    private bool _mergedSourceEdited;
    private IReadOnlyList<TranslationTextPair> _sentencePairs = Array.Empty<TranslationTextPair>();
    private List<AlignedLine> _alignedLines = new();
    private readonly List<Border> _biCards = new();
    private readonly List<TextBlock> _biTargetBlocks = new();
    private readonly List<Border> _sepSrcRows = new();
    private readonly List<Border> _sepTgtRows = new();
    private readonly List<TextBlock> _sepTargetBlocks = new();
    private readonly List<Border> _mergedParaCards = new();
    private readonly List<SelectableTextBlock> _mergedParaTargetBlocks = new();
    private readonly Dictionary<int, List<int>> _paraToUnitIndices = new();

    private CancellationTokenSource? _cts;
    private bool _loading;
    private bool _suppressLangEvents;
    private bool _suppressModeSync;
    private bool _suppressSourceChanged;

    private bool HasDistinctMergedText =>
        _overlayBoxes.Count > 0 && _mergedSourceParas.Count > 0 && _mergedSourceParas.Count < _overlayBoxes.Count;

    private bool CanUseLinkage =>
        _hasImage && (!_isMergedMode || (_isBilingual && !_mergedSourceEdited && _paragraphGroups.Count > 0));

    private string ActiveSourceText => _isMergedMode ? _mergedSourceText : _lineSourceText;
    private string ActiveTargetText => _isMergedMode ? _mergedTargetText : _lineTargetText;
    private bool _syncingSepScroll;
    private bool _syncingMergedScroll;
    private ScrollViewer? _activeSepScroll;
    private ScrollViewer? _activeMergedScroll;

    private int _hoverIndex = -1;
    private int _selectedIndex = -1;
    private bool _isMergedMode;
    private bool _isBilingual = true;
    private bool _isLinkage = true;

    // 分隔线拖拽
    private bool _splitterDragging;
    private double _splitterDragStart;
    private double _splitterDragStartSize;

    public TranslationResultWindow()
    {
        InitializeComponent();
        ApplyIcons();

        Closed += OnWindowClosed;
        Opened += OnWindowOpened;

        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel, true);
        BuildLanguageCombos();

        HighlightOverlay.BoxHoverChanged += OnOverlayBoxHoverChanged;
        HighlightOverlay.BoxClicked += OnOverlayBoxClicked;
        ImgCanvasHost.SizeChanged += (_, _) =>
        {
            if (_hasImage && Math.Abs(_imgScale - ComputeFitScale()) < 0.01)
                FitImage();
        };
        SizeChanged += (_, _) => UpdateResponsiveLayoutForWidth();
    }

    // ── 工厂方法 ──────────────────────────────────────────────

    /// <summary>用已有原文打开（剪贴板翻译 / 贴图文本翻译），打开后自动翻译。</summary>
    public static TranslationResultWindow ForText(string text, AppSettings settings)
    {
        var win = new TranslationResultWindow();
        win.SetupCommon(settings);
        win._lineSourceText = text ?? string.Empty;
        win.RebuildMergedSourceFromCurrent();
        win.SetMergedSourceTextQuiet(win._mergedSourceText);

        var (_, effTgt, switched, _) = LanguageDetector.ResolveLanguages(
            text, win._currentSourceLang, win._currentTargetLang, win._config.SecondaryTargetLanguage);
        if (switched)
        {
            win._currentTargetLang = effTgt;
            win.SyncLanguageCombos();
        }

        win.RebuildAlignedLines();
        win.ApplyAdaptiveLayoutAndSize();
        win.RebuildViews();
        win.UpdateEmptyState();
        _ = win.DoTranslateAsync();
        return win;
    }

    /// <summary>
    /// 用浮窗或工作流已有的结果打开（保留原图、OCR 框与句对），避免重复请求。
    /// </summary>
    public static TranslationResultWindow FromResult(TranslationResult result, AppSettings settings)
    {
        var win = new TranslationResultWindow();
        win.SetupCommon(settings);

        if (!string.IsNullOrEmpty(result.SourceLanguage)) win._currentSourceLang = result.SourceLanguage;
        if (!string.IsNullOrEmpty(result.TargetLanguage)) win._currentTargetLang = result.TargetLanguage;
        win._detectedSourceLang = result.DetectedSourceLanguage;

        win._sourceImagePng = result.SourceImagePng;
        win._translatedImagePng = result.TranslatedImagePng;
        win._ocrLines = result.OcrLines;
        win.LoadSourceImageIfPresent();

        win._lineSourceText = result.SourceText ?? string.Empty;
        win._sentencePairs = result.Pairs;

        // 优先直接接管迷你窗已完成的一次性语义单元结果（0ms 秒开，绝不重翻！）
        if (result.Units is { Count: > 0 })
        {
            win._units = result.Units.ToList();
            win.SyncViewsFromUnits();

            bool shouldDefaultMerged = win.HasDistinctMergedText
                && win._overlayBoxes.Count >= 6
                && win._overlayBoxes.Count >= win._mergedSourceParas.Count * 2
                && win.ComputeAverageSourceLength() >= 35;

            if (shouldDefaultMerged)
            {
                win._isMergedMode = true;
                win._suppressModeSync = true;
                win.RadModeMerged.IsChecked = true;
                win.RadModeLines.IsChecked = false;
                win._suppressModeSync = false;
            }

            win.SetMergedSourceTextQuiet(win._mergedSourceText);
            win.TxtTarget.Text = win._mergedTargetText;
            win.ApplyAdaptiveLayoutAndSize();
            win.RebuildViews();
            win.UpdateEmptyState();

            bool hasPending = win._units.Any(u => string.IsNullOrWhiteSpace(u.Target));
            if (hasPending)
            {
                win._skipAutoPreGenOnOpen = true;
                int doneInit = win._units.Count(u => !string.IsNullOrWhiteSpace(u.Target));
                win.SetStatus($"正在续翻剩余 {win._units.Count - doneInit}/{win._units.Count} 句…");
                _ = win.DoTranslateAsync();
            }
            else
            {
                win._skipAutoPreGenOnOpen = false;
                win.SetStatus(result.ElapsedSeconds > 0
                    ? $"翻译完成 · {result.ElapsedSeconds:F1}s"
                    : "翻译完成");
            }
            return win;
        }

        string rawTarget = result.TargetText ?? string.Empty;
        string[] srcLines = SplitLines(win._lineSourceText);
        string[] tgtLines = SplitLines(rawTarget);
        bool lineAligned = srcLines.Length <= 1 || srcLines.Length == tgtLines.Length;

        if (!lineAligned && !string.IsNullOrEmpty(rawTarget))
        {
            win._lineTargetText = string.Empty;
            win._sentencePairs = Array.Empty<TranslationTextPair>();
        }
        else
        {
            win._lineTargetText = rawTarget;
        }

        win.SyncLanguageCombos();
        win.RebuildAlignedLines();
        win.RebuildMergedSourceFromCurrent();

        // 长文章/多行段落自动以「合并」打开（如 Passage 2：28 物理行 → 5 自然段）
        bool fallbackDefaultMerged = win.HasDistinctMergedText
            && win._overlayBoxes.Count >= 6
            && win._overlayBoxes.Count >= win._mergedSourceParas.Count * 2
            && win.ComputeAverageSourceLength() >= 35;

        if (fallbackDefaultMerged)
        {
            win._isMergedMode = true;
            win._suppressModeSync = true;
            win.RadModeMerged.IsChecked = true;
            win.RadModeLines.IsChecked = false;
            win._suppressModeSync = false;
        }

        win.SetMergedSourceTextQuiet(win._mergedSourceText);
        win.TxtTarget.Text = win._mergedTargetText;

        win.ApplyAdaptiveLayoutAndSize();
        win.RebuildViews();
        win.UpdateEmptyState();

        if (fallbackDefaultMerged || string.IsNullOrEmpty(win.ActiveTargetText))
        {
            win._skipAutoPreGenOnOpen = true;
            if (fallbackDefaultMerged)
                win.SetStatus("正在合并段落并翻译…");
            _ = win.DoTranslateAsync();
        }
        else
        {
            win._skipAutoPreGenOnOpen = false;
            win.SetStatus(result.ElapsedSeconds > 0
                ? $"翻译完成 · {result.ElapsedSeconds:F1}s"
                : "翻译完成");
        }

        return win;
    }

    // ── 初始化 ────────────────────────────────────────────────

    private void SetupCommon(AppSettings settings)
    {
        _settings = settings;
        _config = settings.ToTranslationConfig();
        _currentSourceLang = _config.SourceLanguage;
        _currentTargetLang = _config.TargetLanguage;
        _engineName = TranslationFlow.GetEngineName(_config);

        if (!string.IsNullOrEmpty(_engineName))
        {
            TxtStatusEngine.Text = _engineName;
            StatusEngineBadge.IsVisible = true;
        }

        SyncLanguageCombos();
        UpdateCopyButtonText();
    }

    private void ApplyIcons()
    {
        IconTitle.Data = StreamGeometry.Parse(TranslateIconGeometry.Translate);
        IconMinimize.Data = StreamGeometry.Parse(WorkspaceIconGeometry.Minimize);
        IconMaximize.Data = StreamGeometry.Parse(TranslateIconGeometry.Maximize);
        IconClose.Data = StreamGeometry.Parse(WorkspaceIconGeometry.Close);
        IconSwap.Data = StreamGeometry.Parse(TranslateIconGeometry.Swap);
        IconStatusEngineSpark.Data = StreamGeometry.Parse(TranslateIconGeometry.Spark);
        IconRefresh.Data = StreamGeometry.Parse(TranslateIconGeometry.Refresh);
        IconEmpty.Data = StreamGeometry.Parse(TranslateIconGeometry.Document);
    }

    private void LoadSourceImageIfPresent()
    {
        _hasImage = false;
        _overlayBoxes.Clear();
        _origAvaloniaBitmap?.Dispose();
        _origAvaloniaBitmap = null;
        _translatedAvaloniaBitmap?.Dispose();
        _translatedAvaloniaBitmap = null;

        if (_sourceImagePng == null || _sourceImagePng.Length == 0)
        {
            HighlightOverlay.SetBoxes(null);
            return;
        }

        try
        {
            using var ms = new MemoryStream(_sourceImagePng);
            _origAvaloniaBitmap = new AvaloniaBitmap(ms);
            _imgPixelW = _origAvaloniaBitmap.PixelSize.Width;
            _imgPixelH = _origAvaloniaBitmap.PixelSize.Height;
            _hasImage = _imgPixelW > 0 && _imgPixelH > 0;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("TranslationResultWindow: 解码原图失败: " + ex.Message);
            _origAvaloniaBitmap?.Dispose();
            _origAvaloniaBitmap = null;
            _hasImage = false;
        }

        if (_translatedImagePng != null && _translatedImagePng.Length > 0)
        {
            try
            {
                using var ms = new MemoryStream(_translatedImagePng);
                _translatedAvaloniaBitmap = new AvaloniaBitmap(ms);
            }
            catch { }
        }

        if (_hasImage && _ocrLines != null)
        {
            for (int i = 0; i < _ocrLines.Count; i++)
            {
                var line = _ocrLines[i];
                var poly = line.Polygon is { Length: >= 3 }
                    ? line.Polygon
                    : new[]
                    {
                        new PointF(line.Bounds.Left, line.Bounds.Top),
                        new PointF(line.Bounds.Right, line.Bounds.Top),
                        new PointF(line.Bounds.Right, line.Bounds.Bottom),
                        new PointF(line.Bounds.Left, line.Bounds.Bottom),
                    };
                _overlayBoxes.Add(new OcrResultBox
                {
                    Text = line.Text,
                    Polygon = poly,
                    Bounds = line.Bounds,
                    Score = line.Score,
                    CharX = line.CharX,
                    LineIndex = i,
                });
            }
            HighlightOverlay.SetBoxes(_overlayBoxes);
        }
        else
        {
            HighlightOverlay.SetBoxes(null);
        }

        ImgPreview.Source = _origAvaloniaBitmap;
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        EnsureWindowSizeWithinScreen();
        if (_hasImage)
        {
            Dispatcher.UIThread.Post(FitImage, DispatcherPriority.Loaded);
            if (!_skipAutoPreGenOnOpen)
                StartPreGenerateTranslatedImageIfEligible();
        }
        UpdateBilingualColumns();
        UpdateStatusHint();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;

        _imgTranslateCts?.Cancel();
        _imgTranslateCts?.Dispose();
        _imgTranslateCts = null;

        ImgPreview.Source = null;
        _origAvaloniaBitmap?.Dispose();
        _origAvaloniaBitmap = null;
        _translatedAvaloniaBitmap?.Dispose();
        _translatedAvaloniaBitmap = null;
    }

    // ── 自适应布局与连续贴合尺寸（零硬分档） ──────────────────

    private void ApplyAdaptiveLayoutAndSize()
    {
        TxtSceneBadge.Text = _hasImage ? "截图翻译" : "文本翻译";
        ImgPane.IsVisible = _hasImage;
        MainSplitter.IsVisible = _hasImage;
        TglLinkage.IsVisible = _hasImage;
        HighlightOverlay.LinkageEnabled = CanUseLinkage && _isLinkage;

        // 扁横条判据去 DPI 化（纯粹按宽高比）；超长竖图按适宽顶部对齐展示
        double aspect = _imgPixelH > 0 ? _imgPixelW / _imgPixelH : 1.0;
        _isWideStrip = _hasImage && aspect >= 2.2;
        _isTallImage = _hasImage && aspect <= 0.4;
        _imageOnTop = _isWideStrip || (_hasImage && Bounds.Width > 0 && Bounds.Width < 680);

        int lineCount = Math.Max(1, _alignedLines.Count);
        double avgSrcLen = ComputeAverageSourceLength();
        int totalChars = _lineSourceText.Length;

        if (!_hasImage)
        {
            double targetW = Math.Clamp(580 + Math.Min(totalChars, 600) * 0.42, 600, 860);
            double targetH = Math.Clamp(340 + lineCount * 24, 390, 580);
            Width = Math.Round(targetW);
            Height = Math.Round(targetH);
        }
        else if (_imageOnTop)
        {
            double targetW = Math.Clamp(Math.Max(_imgPixelW + 100, avgSrcLen < 20 ? 600 : 720), 600, 960);
            double stripH = Math.Clamp(_imgPixelH + 84, 126, 210);
            double textRows = avgSrcLen < 20 ? Math.Ceiling(lineCount / 2.5) : lineCount;
            double textH = Math.Clamp(textRows * 50 + 96, 250, 420);
            _imgPaneSize = stripH;
            Width = Math.Round(targetW);
            Height = Math.Round(Math.Clamp(80 + 25 + 6 + stripH + textH, 420, 650));
        }
        else
        {
            double imgColW = Math.Clamp(260 + Math.Min(_imgPixelW, 560) * 0.30, 290, 440);
            double txtColW = Math.Clamp(360 + Math.Min(avgSrcLen, 50) * 3.6 + (aspect < 0.9 ? 40 : 0), 380, 560);
            _imgPaneSize = Math.Round(imgColW);
            Width = Math.Round(Math.Clamp(imgColW + txtColW + 6, 720, 1040));
            Height = Math.Round(Math.Clamp(Math.Max(420.0, 310.0 + Math.Min(lineCount, 12) * 28.0), 440.0, 680.0));
        }

        ApplyBodyGridOrientation();
        ApplySubPaneOrientations();
        UpdateLinkageEnabledState();
    }

    private void ApplyBodyGridOrientation()
    {
        BodyGrid.ColumnDefinitions.Clear();
        BodyGrid.RowDefinitions.Clear();

        if (!_hasImage)
        {
            BodyGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            BodyGrid.RowDefinitions.Add(new RowDefinition(GridLength.Star));
            Place(TextPane, 0, 0);
            return;
        }

        if (_imageOnTop)
        {
            BodyGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            BodyGrid.RowDefinitions.Add(new RowDefinition(Math.Clamp(_imgPaneSize, 112, 260), GridUnitType.Pixel));
            BodyGrid.RowDefinitions.Add(new RowDefinition(6, GridUnitType.Pixel));
            BodyGrid.RowDefinitions.Add(new RowDefinition(GridLength.Star));
            Place(ImgPane, 0, 0);
            Place(MainSplitter, 0, 1);
            Place(TextPane, 0, 2);
            MainSplitter.Cursor = new Cursor(StandardCursorType.SizeNorthSouth);
            MainSplitterBar.Width = 32;
            MainSplitterBar.Height = 2;
        }
        else
        {
            BodyGrid.RowDefinitions.Add(new RowDefinition(GridLength.Star));
            BodyGrid.ColumnDefinitions.Add(new ColumnDefinition(Math.Clamp(_imgPaneSize, 240, 640), GridUnitType.Pixel));
            BodyGrid.ColumnDefinitions.Add(new ColumnDefinition(6, GridUnitType.Pixel));
            BodyGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            Place(ImgPane, 0, 0);
            Place(MainSplitter, 1, 0);
            Place(TextPane, 2, 0);
            MainSplitter.Cursor = new Cursor(StandardCursorType.SizeWestEast);
            MainSplitterBar.Width = 2;
            MainSplitterBar.Height = 28;
        }
    }

    private void UpdateResponsiveLayoutForWidth()
    {
        if (!_hasImage || _isWideStrip) return;
        double w = Bounds.Width;
        if (w <= 0) return;

        // 40px 滞回防抖：窄窗 < 680 折叠为上图下文，拉宽 >= 720 恢复左图右文
        bool shouldTop = _imageOnTop ? w < 720 : w < 680;
        if (shouldTop == _imageOnTop) return;

        _imageOnTop = shouldTop;
        _imgPaneSize = shouldTop ? Math.Clamp(Bounds.Height * 0.34, 140, 240) : Math.Clamp(w * 0.42, 260, 440);
        ApplyBodyGridOrientation();
        ApplySubPaneOrientations();
        Dispatcher.UIThread.Post(FitImage, DispatcherPriority.Render);
    }

    private void ApplySubPaneOrientations()
    {
        double availW = TextContentHost.Bounds.Width > 0 ? TextContentHost.Bounds.Width : (Width - (_hasImage && !_imageOnTop ? _imgPaneSize : 0));
        double avgSrcLen = ComputeAverageSourceLength();
        bool sepSideBySide = availW >= 460 && (avgSrcLen < 24 || _imageOnTop || !_hasImage);
        ApplySplitGrid(SeparatedLinesGrid, SepSrcPane, SepLinesDivider, SepTgtPane, sepSideBySide);

        bool mergedSideBySide = availW >= 620 || (_imageOnTop && availW >= 540) || (!_hasImage && availW >= 520);
        ApplySplitGrid(MergedSeparatedGrid, MergedSrcPane, MergedDivider, MergedTgtPane, mergedSideBySide);
    }

    private static void ApplySplitGrid(Grid grid, Control src, Avalonia.Controls.Shapes.Rectangle divider, Control tgt, bool sideBySide)
    {
        grid.ColumnDefinitions.Clear();
        grid.RowDefinitions.Clear();
        if (sideBySide)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Pixel));
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Star));
            Place(src, 0, 0);
            Place(divider, 1, 0);
            Place(tgt, 2, 0);
            divider.Width = 1;
            divider.Height = double.NaN;
        }
        else
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Star));
            grid.RowDefinitions.Add(new RowDefinition(1, GridUnitType.Pixel));
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Star));
            Place(src, 0, 0);
            Place(divider, 0, 1);
            Place(tgt, 0, 2);
            divider.Height = 1;
            divider.Width = double.NaN;
        }
    }

    private static void Place(Control child, int col, int row)
    {
        Grid.SetColumn(child, col);
        Grid.SetRow(child, row);
    }

    private void EnsureWindowSizeWithinScreen()
    {
        try
        {
            var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
            if (screen == null) return;
            double scale = screen.Scaling > 0 ? screen.Scaling : 1.0;
            double waW = screen.WorkingArea.Width / scale;
            double waH = screen.WorkingArea.Height / scale;
            if (waW <= 0 || waH <= 0) return;

            if (Width > waW - 40) Width = Math.Max(MinWidth, waW - 40);
            if (Height > waH - 40) Height = Math.Max(MinHeight, waH - 40);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("TranslationResultWindow.EnsureWindowSizeWithinScreen: " + ex.Message);
        }
    }

    // ── 对齐行构建与视图渲染 ──────────────────────────────────

    private void SyncViewsFromUnits()
    {
        _alignedLines.Clear();
        _paragraphGroups.Clear();
        _mergedSourceParas.Clear();
        _mergedTargetParas.Clear();
        _paraToUnitIndices.Clear();
        _mergedSourceEdited = false;

        if (_units.Count == 0)
        {
            _mergedSourceText = _lineSourceText;
            _mergedTargetText = _lineTargetText;
            return;
        }

        for (int i = 0; i < _units.Count; i++)
        {
            var u = _units[i];
            _alignedLines.Add(new AlignedLine(u.Source, u.Target, u.BoxIndices ?? Array.Empty<int>(), u.ParagraphIndex));
            if (!_paraToUnitIndices.TryGetValue(u.ParagraphIndex, out var list))
            {
                list = new List<int>();
                _paraToUnitIndices[u.ParagraphIndex] = list;
            }
            list.Add(i);
        }

        var grouped = TranslationResult.GroupUnitsIntoParagraphs(_units);
        foreach (var (src, tgt, boxes) in grouped)
        {
            _paragraphGroups.Add(new OcrNaturalFlow.OcrParagraphGroup(src, boxes));
            _mergedSourceParas.Add(src);
            _mergedTargetParas.Add(tgt);
        }

        _lineSourceText = string.Join("\n", _units.Select(u => u.Source));
        _lineTargetText = string.Join("\n", _units.Select(u => u.Target));
        _mergedSourceText = string.Join("\n\n", _mergedSourceParas);
        _mergedTargetText = string.Join("\n\n", _mergedTargetParas);
    }

    private void RebuildUnitsFromOcrIfAvailable()
    {
        _units.Clear();
        if (_overlayBoxes.Count > 0)
        {
            var sem = OcrNaturalFlow.BuildSemanticUnits(_overlayBoxes);
            foreach (var u in sem)
                _units.Add(new TranslatedUnit(u.Text, string.Empty, u.ParagraphIndex, u.BoxIndices));
        }
        else
        {
            var paras = SplitParagraphs(_lineSourceText);
            for (int i = 0; i < paras.Length; i++)
                _units.Add(new TranslatedUnit(paras[i], string.Empty, i, Array.Empty<int>()));
        }
    }

    private void RebuildMergedSourceFromCurrent()
    {
        if (_overlayBoxes.Count > 0)
        {
            _paragraphGroups = OcrNaturalFlow.FormatNaturalParagraphGroups(_overlayBoxes);
            _mergedSourceParas = _paragraphGroups.Select(g => g.Text).ToList();
        }
        else
        {
            _paragraphGroups.Clear();
            _mergedSourceParas = SplitParagraphs(_lineSourceText).ToList();
        }
        _mergedSourceEdited = false;

        _mergedSourceText = _mergedSourceParas.Count > 0
            ? string.Join("\n\n", _mergedSourceParas)
            : _lineSourceText;

        if (!HasDistinctMergedText)
        {
            _mergedTargetText = _lineTargetText;
            SyncMergedTargetParagraphs();
        }
        else
        {
            _mergedTargetText = string.Empty;
            _mergedTargetParas.Clear();
        }
    }

    private void SyncMergedTargetParagraphs()
    {
        _mergedTargetParas = AlignParagraphs(_mergedSourceText, _mergedTargetText)
            .Select(p => p.Target)
            .ToList();
    }

    private void RebuildAlignedLines()
    {
        _alignedLines.Clear();
        if (_units.Count > 0)
        {
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                _alignedLines.Add(new AlignedLine(u.Source, u.Target, u.BoxIndices ?? Array.Empty<int>(), u.ParagraphIndex));
            }
            return;
        }

        string[] srcLines = SplitLines(_lineSourceText);
        string[] tgtLines = SplitLines(_lineTargetText);
        bool matchOcr = _ocrLines != null && _ocrLines.Count > 0 && _ocrLines.Count == srcLines.Length;

        if (srcLines.Length > 0 && srcLines.Length == tgtLines.Length)
        {
            for (int i = 0; i < srcLines.Length; i++)
                _alignedLines.Add(new AlignedLine(srcLines[i], tgtLines[i], matchOcr ? new[] { i } : Array.Empty<int>(), i));
            return;
        }

        if (_sentencePairs.Count > 0)
        {
            for (int i = 0; i < _sentencePairs.Count; i++)
            {
                var p = _sentencePairs[i];
                string s = SafeSlice(_lineSourceText, p.SourceStart, p.SourceLength).Trim();
                string t = SafeSlice(_lineTargetText, p.TargetStart, p.TargetLength).Trim();
                if (string.IsNullOrEmpty(s) && string.IsNullOrEmpty(t)) continue;
                int boxIdx = -1;
                if (_ocrLines != null && _ocrLines.Count > 0)
                    boxIdx = FindMatchingOcrBoxIndex(s);
                _alignedLines.Add(new AlignedLine(s, t, boxIdx >= 0 ? new[] { boxIdx } : Array.Empty<int>(), i));
            }
            if (_alignedLines.Count > 0) return;
        }

        int max = Math.Max(srcLines.Length, tgtLines.Length);
        for (int i = 0; i < max; i++)
        {
            string s = i < srcLines.Length ? srcLines[i] : string.Empty;
            string t = i < tgtLines.Length ? tgtLines[i] : string.Empty;
            _alignedLines.Add(new AlignedLine(s, t, matchOcr && i < _ocrLines!.Count ? new[] { i } : Array.Empty<int>(), i));
        }
    }

    private int FindMatchingOcrBoxIndex(string line)
    {
        if (_ocrLines == null || string.IsNullOrWhiteSpace(line)) return -1;
        for (int i = 0; i < _ocrLines.Count; i++)
        {
            if (string.Equals(_ocrLines[i].Text.Trim(), line, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    private static string[] SplitLines(string? text)
    {
        if (string.IsNullOrEmpty(text)) return Array.Empty<string>();
        return text.Replace("\r\n", "\n").Replace('\r', '\n')
            .Split('\n', StringSplitOptions.None)
            .Select(s => s.TrimEnd())
            .Where((s, idx) => !string.IsNullOrWhiteSpace(s))
            .ToArray();
    }

    private static string SafeSlice(string text, int start, int length)
    {
        if (string.IsNullOrEmpty(text) || length <= 0 || start < 0 || start >= text.Length) return string.Empty;
        return text.Substring(start, Math.Min(length, text.Length - start));
    }

    private double ComputeAverageSourceLength()
    {
        if (_alignedLines.Count == 0) return _lineSourceText.Length;
        return _alignedLines.Average(l => l.Source.Length);
    }

    private void RebuildViews()
    {
        _biCards.Clear();
        _biTargetBlocks.Clear();
        _sepSrcRows.Clear();
        _sepTgtRows.Clear();
        _sepTargetBlocks.Clear();
        _mergedParaCards.Clear();
        _mergedParaTargetBlocks.Clear();
        BilingualGrid.Children.Clear();
        SepSrcList.Children.Clear();
        SepTgtList.Children.Clear();
        MergedBilingualHost.Children.Clear();

        // ① 分行/逐句 + 双语 开（严格上原文 / 下译文）
        for (int i = 0; i < _alignedLines.Count; i++)
        {
            int idx = i;
            var line = _alignedLines[i];

            var stack = new StackPanel { Spacing = 2 };
            var srcTb = new TextBlock
            {
                Text = line.Source,
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
            };
            srcTb.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("SctTextMutedBrush"));
            var tgtTb = new TextBlock
            {
                Text = string.IsNullOrEmpty(line.Target) ? "…" : line.Target,
                FontSize = 13,
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap,
            };
            tgtTb.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("SctTextPrimaryBrush"));
            stack.Children.Add(srcTb);
            stack.Children.Add(tgtTb);

            var card = new Border
            {
                Classes = { "trCard" },
                Margin = new Thickness(0, 0, 6, 6),
                Child = stack,
                ContextMenu = BuildLineContextMenu(line),
            };
            WireLinkedItemEvents(card, idx, line);
            _biCards.Add(card);
            _biTargetBlocks.Add(tgtTb);
            BilingualGrid.Children.Add(card);
        }

        // ② 分行/逐句 + 双语 关（左原文 | 右译文，或长句上/下）
        for (int i = 0; i < _alignedLines.Count; i++)
        {
            int idx = i;
            var line = _alignedLines[i];
            var srcRow = BuildSeparatedLineRow(idx, line.Source, isSource: true, line, out _);
            var tgtRow = BuildSeparatedLineRow(idx, string.IsNullOrEmpty(line.Target) ? "…" : line.Target, isSource: false, line, out var tgtTb);
            _sepSrcRows.Add(srcRow);
            _sepTgtRows.Add(tgtRow);
            _sepTargetBlocks.Add(tgtTb);
            SepSrcList.Children.Add(srcRow);
            SepTgtList.Children.Add(tgtRow);
        }

        // ④ 合并 + 双语 开：按自然段成对阅读卡片（左侧引用竖线 + 舒适行高 + 单段复制 + 整段图文联动）
        var pairs = _units.Count > 0 && !_mergedSourceEdited
            ? _mergedSourceParas.Select((s, idx) => (Source: s, Target: idx < _mergedTargetParas.Count ? _mergedTargetParas[idx] : string.Empty)).ToList()
            : AlignParagraphs(_mergedSourceText, _mergedTargetText);
        int pTotal = pairs.Count;
        for (int i = 0; i < pTotal; i++)
        {
            var pCard = BuildMergedParagraphCard(i, pTotal, pairs[i].Source, pairs[i].Target, out var paraTgtTb);
            _mergedParaCards.Add(pCard);
            _mergedParaTargetBlocks.Add(paraTgtTb);
            MergedBilingualHost.Children.Add(pCard);
        }

        UpdateBilingualColumns();
        ApplySubPaneOrientations();
        UpdateLabels();
        UpdateVisibleTextView();
        ApplyHighlightClasses();
    }

    private static List<(string Source, string Target)> AlignParagraphs(string? srcText, string? tgtText)
    {
        var result = new List<(string, string)>();
        string[] srcParas = SplitParagraphsSmart(srcText, preferDoubleNewline: true);
        string[] tgtParas = SplitParagraphsSmart(tgtText, preferDoubleNewline: true);

        if (srcParas.Length > 1 && tgtParas.Length != srcParas.Length && !string.IsNullOrEmpty(tgtText))
        {
            string[] tgtSingle = SplitParagraphsSmart(tgtText, preferDoubleNewline: false);
            if (tgtSingle.Length == srcParas.Length)
                tgtParas = tgtSingle;
        }
        else if (tgtParas.Length > 1 && srcParas.Length != tgtParas.Length && !string.IsNullOrEmpty(srcText))
        {
            string[] srcSingle = SplitParagraphsSmart(srcText, preferDoubleNewline: false);
            if (srcSingle.Length == tgtParas.Length)
                srcParas = srcSingle;
        }

        int count = Math.Max(srcParas.Length, tgtParas.Length);
        if (count == 0) return result;

        for (int i = 0; i < count; i++)
        {
            string s = i < srcParas.Length ? srcParas[i] : string.Empty;
            string t = i < tgtParas.Length ? tgtParas[i] : string.Empty;
            if (s.Length > 0 || t.Length > 0)
                result.Add((s, t));
        }
        return result;
    }

    private static string[] SplitParagraphsSmart(string? text, bool preferDoubleNewline)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<string>();
        string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (preferDoubleNewline)
        {
            var dbl = normalized.Split(new[] { "\n\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim())
                .Where(p => p.Length > 0)
                .ToArray();
            if (dbl.Length > 1) return dbl;
        }
        var single = normalized.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .Where(p => p.Length > 0)
            .ToArray();
        return single.Length > 0 ? single : new[] { normalized };
    }

    private static string[] SplitParagraphs(string? text) => SplitParagraphsSmart(text, preferDoubleNewline: true);

    private Border BuildMergedParagraphCard(int index, int totalCount, string src, string tgt, out SelectableTextBlock tgtTextBlock)
    {
        var stack = new StackPanel { Spacing = 8 };

        if (totalCount > 1)
        {
            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            var label = new TextBlock
            {
                Text = $"第 {index + 1} 段",
                FontSize = 11,
                FontWeight = FontWeight.Medium,
                VerticalAlignment = VerticalAlignment.Center,
            };
            label.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("SctTextMutedBrush"));
            var copyBtn = new Button
            {
                Classes = { "trGhost" },
                Content = "复制本段",
            };
            ToolTip.SetTip(copyBtn, "复制这一段的原文与译文");
            copyBtn.Click += (_, _) =>
                CopyWithStatus(string.IsNullOrEmpty(tgt) ? src : $"{src}\n{tgt}", $"已复制第 {index + 1} 段双语");
            Grid.SetColumn(label, 0);
            Grid.SetColumn(copyBtn, 1);
            header.Children.Add(label);
            header.Children.Add(copyBtn);
            stack.Children.Add(header);
        }

        if (!string.IsNullOrEmpty(src))
        {
            var srcTb = new SelectableTextBlock
            {
                Text = src,
                FontSize = 12.5,
                LineHeight = 21,
                TextWrapping = TextWrapping.Wrap,
            };
            srcTb.Bind(SelectableTextBlock.ForegroundProperty, this.GetResourceObservable("SctTextMutedBrush"));

            var quoteBar = new Border
            {
                BorderThickness = new Thickness(2.5, 0, 0, 0),
                Padding = new Thickness(10, 2, 0, 2),
                Child = srcTb,
            };
            quoteBar.Bind(Border.BorderBrushProperty, this.GetResourceObservable("SctBorderBrush"));
            stack.Children.Add(quoteBar);
        }

        var tgtTb = new SelectableTextBlock
        {
            Text = string.IsNullOrEmpty(tgt) ? "…" : tgt,
            FontSize = 14,
            LineHeight = 25,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0),
        };
        tgtTb.Bind(SelectableTextBlock.ForegroundProperty, this.GetResourceObservable("SctTextPrimaryBrush"));
        stack.Children.Add(tgtTb);
        tgtTextBlock = tgtTb;

        var card = new Border
        {
            Classes = { "trParaCard" },
            Child = stack,
        };
        if (!_mergedSourceEdited && _hasImage && index < _paragraphGroups.Count && _paragraphGroups[index].BoxIndices.Length > 0)
        {
            WireLinkedParagraphEvents(card, index, _paragraphGroups[index].BoxIndices);
        }
        return card;
    }

    private void WireLinkedParagraphEvents(Border card, int paraIdx, int[] boxIndices)
    {
        bool pressCandidate = false;
        AvaloniaPoint pressPos = default;

        card.PointerEntered += (_, _) =>
        {
            if (!_isMergedMode || !_isBilingual || !CanUseLinkage || !_isLinkage) return;
            _hoverIndex = paraIdx;
            HighlightOverlay.SetHoverIndices(boxIndices);
            ApplyHighlightClasses();
        };
        card.PointerExited += (_, _) =>
        {
            if (_hoverIndex == paraIdx)
            {
                _hoverIndex = -1;
                HighlightOverlay.SetHoverIndices(null);
                ApplyHighlightClasses();
            }
        };
        card.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(card).Properties.IsLeftButtonPressed) return;
            if (e.Source is Button) return;
            pressCandidate = true;
            pressPos = e.GetPosition(card);
        }, RoutingStrategies.Bubble, true);
        card.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (!pressCandidate) return;
            pressCandidate = false;
            var pos = e.GetPosition(card);
            if (Math.Abs(pos.X - pressPos.X) > 5.0 || Math.Abs(pos.Y - pressPos.Y) > 5.0) return;
            if (e.Source is Button) return;
            if (!_isMergedMode || !_isBilingual || !CanUseLinkage || !_isLinkage) return;
            _selectedIndex = _selectedIndex == paraIdx ? -1 : paraIdx;
            HighlightOverlay.SetSelectedIndices(_selectedIndex >= 0 ? boxIndices : null);
            if (_selectedIndex >= 0) ScrollImageToBoxes(boxIndices);
            ApplyHighlightClasses();
        }, RoutingStrategies.Bubble, true);
    }

    private Border BuildSeparatedLineRow(int idx, string text, bool isSource, AlignedLine line, out TextBlock bodyTextBlock)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("18,*") };
        var num = new TextBlock
        {
            Text = (idx + 1).ToString(),
            FontSize = 10.5,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0),
        };
        num.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("SctTextMutedBrush"));
        var body = new TextBlock
        {
            Text = text,
            FontSize = 12.5,
            LineHeight = 19,
            TextWrapping = TextWrapping.Wrap,
        };
        body.Bind(TextBlock.ForegroundProperty,
            this.GetResourceObservable(isSource ? "SctTextSecondaryBrush" : "SctTextPrimaryBrush"));
        Grid.SetColumn(num, 0);
        Grid.SetColumn(body, 1);
        grid.Children.Add(num);
        grid.Children.Add(body);
        bodyTextBlock = body;

        var row = new Border
        {
            Classes = { "trLineRow" },
            Child = grid,
            ContextMenu = BuildLineContextMenu(line),
        };
        WireLinkedItemEvents(row, idx, line);
        return row;
    }

    private ContextMenu BuildLineContextMenu(AlignedLine line)
    {
        var menu = new ContextMenu();
        var copyTgt = new MenuItem { Header = "复制译文" };
        copyTgt.Click += (_, _) => CopyWithStatus(line.Target, "已复制该行译文");
        var copySrc = new MenuItem { Header = "复制原文" };
        copySrc.Click += (_, _) => CopyWithStatus(line.Source, "已复制该行原文");
        var copyBoth = new MenuItem { Header = "复制双语" };
        copyBoth.Click += (_, _) => CopyWithStatus($"{line.Source}\n{line.Target}", "已复制该组双语");
        menu.Items.Add(copyTgt);
        menu.Items.Add(copySrc);
        menu.Items.Add(copyBoth);
        return menu;
    }

    private void WireLinkedItemEvents(Border item, int lineIdx, AlignedLine line)
    {
        item.PointerEntered += (_, _) =>
        {
            _hoverIndex = lineIdx;
            if (CanUseLinkage && _isLinkage && !_isMergedMode)
                HighlightOverlay.SetHoverIndices(line.OcrBoxIndices.Length > 0 ? line.OcrBoxIndices : null);
            ApplyHighlightClasses();
        };
        item.PointerExited += (_, _) =>
        {
            if (_hoverIndex == lineIdx)
            {
                _hoverIndex = -1;
                HighlightOverlay.SetHoverIndices(null);
                ApplyHighlightClasses();
            }
        };
        item.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(item).Properties.IsLeftButtonPressed) return;
            _selectedIndex = _selectedIndex == lineIdx ? -1 : lineIdx;
            if (CanUseLinkage && _isLinkage && !_isMergedMode)
            {
                if (_selectedIndex >= 0 && line.OcrBoxIndices.Length > 0)
                {
                    HighlightOverlay.SetSelectedIndices(line.OcrBoxIndices);
                    ScrollImageToBoxes(line.OcrBoxIndices);
                }
                else
                {
                    HighlightOverlay.SetSelectedIndices(null);
                }
            }
            ApplyHighlightClasses();
        };
    }

    private void ScrollImageToBoxes(int[] boxIndices)
    {
        if (!_hasImage || boxIndices == null || boxIndices.Length == 0 || _overlayBoxes.Count == 0) return;
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        bool any = false;
        foreach (int bIdx in boxIndices)
        {
            if (bIdx < 0 || bIdx >= _overlayBoxes.Count) continue;
            var b = _overlayBoxes[bIdx].Bounds;
            minX = Math.Min(minX, b.Left);
            minY = Math.Min(minY, b.Top);
            maxX = Math.Max(maxX, b.Right);
            maxY = Math.Max(maxY, b.Bottom);
            any = true;
        }
        if (!any) return;

        double scale = _imgScale > 0 ? _imgScale : 1.0;
        double vpW = ImgScroll.Viewport.Width;
        double vpH = ImgScroll.Viewport.Height;
        if (vpW <= 10 || vpH <= 10) return;

        double rTop = minY * scale;
        double rBot = maxY * scale;
        double rLeft = minX * scale;
        double rRight = maxX * scale;
        double curY = ImgScroll.Offset.Y;
        double curX = ImgScroll.Offset.X;

        double targetY = curY;
        if (rTop < curY + 12 || rBot > curY + vpH - 12)
            targetY = Math.Max(0, (rTop + rBot) * 0.5 - vpH * 0.5);

        double targetX = curX;
        if (rLeft < curX + 12 || rRight > curX + vpW - 12)
            targetX = Math.Max(0, (rLeft + rRight) * 0.5 - vpW * 0.5);

        double maxOffX = Math.Max(0, ImgScroll.Extent.Width - vpW);
        double maxOffY = Math.Max(0, ImgScroll.Extent.Height - vpH);
        ImgScroll.Offset = new Vector(Math.Clamp(targetX, 0, maxOffX), Math.Clamp(targetY, 0, maxOffY));
    }

    private void ApplyHighlightClasses()
    {
        bool lineHighlight = !_isMergedMode;
        bool paraHighlight = _isMergedMode && _isBilingual;
        for (int i = 0; i < _biCards.Count; i++)
        {
            _biCards[i].Classes.Set("linked", lineHighlight && i == _hoverIndex);
            _biCards[i].Classes.Set("selected", lineHighlight && i == _selectedIndex);
        }
        for (int i = 0; i < _sepSrcRows.Count; i++)
        {
            _sepSrcRows[i].Classes.Set("linked", lineHighlight && i == _hoverIndex);
            _sepSrcRows[i].Classes.Set("selected", lineHighlight && i == _selectedIndex);
        }
        for (int i = 0; i < _sepTgtRows.Count; i++)
        {
            _sepTgtRows[i].Classes.Set("linked", lineHighlight && i == _hoverIndex);
            _sepTgtRows[i].Classes.Set("selected", lineHighlight && i == _selectedIndex);
        }
        for (int i = 0; i < _mergedParaCards.Count; i++)
        {
            _mergedParaCards[i].Classes.Set("linked", paraHighlight && i == _hoverIndex);
            _mergedParaCards[i].Classes.Set("selected", paraHighlight && i == _selectedIndex);
        }
    }

    private void OnOverlayBoxHoverChanged(int boxIdx)
    {
        if (!CanUseLinkage || !_isLinkage) return;
        if (_isMergedMode && _isBilingual)
        {
            int pIdx = boxIdx >= 0
                ? _paragraphGroups.FindIndex(g => Array.IndexOf(g.BoxIndices, boxIdx) >= 0)
                : -1;
            _hoverIndex = pIdx;
            HighlightOverlay.SetHoverIndices(pIdx >= 0 ? _paragraphGroups[pIdx].BoxIndices : null);
            ApplyHighlightClasses();
            return;
        }
        _hoverIndex = boxIdx >= 0 ? _alignedLines.FindIndex(l => Array.IndexOf(l.OcrBoxIndices, boxIdx) >= 0) : -1;
        HighlightOverlay.SetHoverIndices(_hoverIndex >= 0 ? _alignedLines[_hoverIndex].OcrBoxIndices : null);
        ApplyHighlightClasses();
    }

    private void OnOverlayBoxClicked(int boxIdx)
    {
        if (!CanUseLinkage || !_isLinkage) return;
        if (_isMergedMode && _isBilingual)
        {
            int pIdx = _paragraphGroups.FindIndex(g => Array.IndexOf(g.BoxIndices, boxIdx) >= 0);
            if (pIdx < 0) return;
            _selectedIndex = pIdx;
            HighlightOverlay.SetSelectedIndices(_paragraphGroups[pIdx].BoxIndices);
            ApplyHighlightClasses();
            ScrollLineIntoView(pIdx);
            return;
        }
        int lineIdx = _alignedLines.FindIndex(l => Array.IndexOf(l.OcrBoxIndices, boxIdx) >= 0);
        if (lineIdx < 0) return;
        _selectedIndex = lineIdx;
        HighlightOverlay.SetSelectedIndices(_alignedLines[lineIdx].OcrBoxIndices);
        ApplyHighlightClasses();
        ScrollLineIntoView(lineIdx);
    }

    private void ScrollLineIntoView(int lineIdx)
    {
        if (_isMergedMode && _isBilingual && lineIdx >= 0 && lineIdx < _mergedParaCards.Count)
            _mergedParaCards[lineIdx].BringIntoView();
        else if (!_isMergedMode && _isBilingual && lineIdx >= 0 && lineIdx < _biCards.Count)
            _biCards[lineIdx].BringIntoView();
        else if (!_isMergedMode && !_isBilingual && lineIdx >= 0 && lineIdx < _sepTgtRows.Count)
        {
            _sepSrcRows[lineIdx].BringIntoView();
            _sepTgtRows[lineIdx].BringIntoView();
        }
    }

    private void UpdateBilingualColumns()
    {
        int cols = 1;
        if (_alignedLines.Count > 0 && ComputeAverageSourceLength() < 20)
        {
            double availW = TextContentHost.Bounds.Width > 0 ? TextContentHost.Bounds.Width - 20 : 480;
            cols = Math.Clamp((int)(availW / 185.0), 1, 3);
        }
        BilingualGrid.Columns = cols;
        var cardMargin = cols == 1 ? new Thickness(0, 0, 0, 7) : new Thickness(0, 0, 6, 6);
        for (int i = 0; i < _biCards.Count; i++)
            _biCards[i].Margin = cardMargin;
    }

    private void OnTextContentHostSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        UpdateBilingualColumns();
        ApplySubPaneOrientations();
    }

    private void UpdateVisibleTextView()
    {
        string activeSrc = ActiveSourceText;
        bool empty = string.IsNullOrWhiteSpace(activeSrc);
        bool showSkeleton = _loading && !empty && !HasAnyVisibleTranslation();

        EmptyPanel.IsVisible = empty;
        SkeletonPanel.IsVisible = showSkeleton;
        BilingualScroll.IsVisible = !empty && !showSkeleton && !_isMergedMode && _isBilingual;
        SeparatedLinesGrid.IsVisible = !empty && !showSkeleton && !_isMergedMode && !_isBilingual;
        MergedSeparatedGrid.IsVisible = !empty && !showSkeleton && _isMergedMode && !_isBilingual;
        MergedBilingualScroll.IsVisible = !empty && !showSkeleton && _isMergedMode && _isBilingual;

        BtnReTranslate.IsEnabled = !empty && !_loading && activeSrc.Length <= MaxInputChars;
    }

    private bool HasAnyVisibleTranslation()
    {
        if (_units.Any(u => !string.IsNullOrWhiteSpace(u.Target))) return true;
        return !string.IsNullOrWhiteSpace(ActiveTargetText);
    }

    private void UpdateEmptyState() => UpdateVisibleTextView();

    private void UpdateLinkageEnabledState()
    {
        bool canLink = CanUseLinkage;
        TglLinkage.IsEnabled = canLink;
        HighlightOverlay.LinkageEnabled = canLink && _isLinkage;
        if (!HighlightOverlay.LinkageEnabled)
        {
            HighlightOverlay.SetHoverIndices(null);
            HighlightOverlay.SetSelectedIndices(null);
        }
    }

    // ── 图像区交互（原图 / 翻译图 / 后台预生成 / 缩放 / 复制） ─────────────

    private TranslationConfig BuildActiveTranslationConfig() => new()
    {
        Provider = _config.Provider,
        AppId = _config.AppId,
        SecretKey = _config.SecretKey,
        SourceLanguage = _currentSourceLang,
        TargetLanguage = _currentTargetLang,
        SecondaryTargetLanguage = _config.SecondaryTargetLanguage,
        Mode = _config.Mode,
        UseCloudImageTranslation = _config.UseCloudImageTranslation,
        InpaintQuality = _config.InpaintQuality,
        LocalTier = _config.LocalTier,
        LocalIdleUnloadMinutes = _config.LocalIdleUnloadMinutes,
        TimeoutMs = _config.TimeoutMs,
    };

    private bool CanAutoPreGenerateTranslatedImage()
    {
        if (!_hasImage || _sourceImagePng == null || _translatedImagePng != null || !_config.IsValid)
            return false;
        if (!DependencyManager.IsReady(DepIds.Ocr) || !NeuralInpaintingService.Instance.IsModelAvailable)
            return false;
        return _config.Provider switch
        {
            TranslationProvider.Local => DependencyManager.IsLocalMtBundleReady(
                _config.LocalTier == LocalMtTier.Lite ? DepIds.MtLite : DepIds.MtPro),
            TranslationProvider.Bing => true,
            TranslationProvider.Baidu or TranslationProvider.Youdao => !_config.UseCloudImageTranslation,
            _ => false,
        };
    }

    private void StartPreGenerateTranslatedImageIfEligible()
    {
        if (!CanAutoPreGenerateTranslatedImage()) return;
        if (_imgTranslateTask != null && !_imgTranslateTask.IsCompleted) return;
        _ = EnsureTranslatedImageTaskAsync(interactive: false);
    }

    private void InvalidateTranslatedImageCache()
    {
        _imgTranslateCts?.Cancel();
        _imgTranslateCts?.Dispose();
        _imgTranslateCts = null;
        _imgTranslateTask = null;
        _translatedImagePng = null;
        _translatedAvaloniaBitmap?.Dispose();
        _translatedAvaloniaBitmap = null;
        ImgTranslatingOverlay.IsVisible = false;
        TxtImgFooterHint.IsVisible = false;
        if (_showingTranslatedImage)
        {
            _wantTranslatedImage = false;
            RevertImgModeToOriginal();
        }
    }

    private void OnImgModeChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressImgEvents || !_hasImage) return;
        bool wantTranslated = RadImgTranslated.IsChecked == true;
        if (!wantTranslated)
        {
            _wantTranslatedImage = false;
            _showingTranslatedImage = false;
            ImgTranslatingOverlay.IsVisible = false;
            ImgPreview.Source = _origAvaloniaBitmap;
            HighlightOverlay.IsVisible = true;
            return;
        }

        _wantTranslatedImage = true;
        if (_translatedAvaloniaBitmap != null)
        {
            _showingTranslatedImage = true;
            ImgTranslatingOverlay.IsVisible = false;
            ImgPreview.Source = _translatedAvaloniaBitmap;
            HighlightOverlay.IsVisible = true;
            return;
        }

        if (_sourceImagePng == null) return;
        _ = EnsureTranslatedImageTaskAsync(interactive: true);
    }

    private Task EnsureTranslatedImageTaskAsync(bool interactive)
    {
        if (_translatedAvaloniaBitmap != null)
        {
            if (_wantTranslatedImage)
            {
                _showingTranslatedImage = true;
                ImgTranslatingOverlay.IsVisible = false;
                ImgPreview.Source = _translatedAvaloniaBitmap;
                HighlightOverlay.IsVisible = true;
            }
            return Task.CompletedTask;
        }

        if (_imgTranslateTask != null && !_imgTranslateTask.IsCompleted)
        {
            if (interactive)
            {
                _wantTranslatedImage = true;
                ImgTranslatingOverlay.IsVisible = true;
                TxtImgFooterHint.IsVisible = false;
            }
            return _imgTranslateTask;
        }

        if (_sourceImagePng == null) return Task.CompletedTask;

        _imgTranslateCts?.Cancel();
        _imgTranslateCts?.Dispose();
        var localCts = new CancellationTokenSource();
        _imgTranslateCts = localCts;
        var ct = localCts.Token;
        var activeCfg = BuildActiveTranslationConfig();
        byte[] png = _sourceImagePng;
        var precomputedOcr = _ocrLines;

        if (interactive)
        {
            _wantTranslatedImage = true;
            ImgTranslatingOverlay.IsVisible = true;
            TxtImgFooterHint.IsVisible = false;
        }
        else
        {
            TxtImgFooterHint.Text = "翻译图准备中…";
            TxtImgFooterHint.IsVisible = true;
        }

        _imgTranslateTask = RunTranslateImageInternalAsync(activeCfg, png, precomputedOcr, localCts, ct);
        return _imgTranslateTask;
    }

    private Dictionary<string, string>? BuildPrecomputedTranslationCache()
    {
        if (_units.Count == 0 && _mergedSourceParas.Count == 0) return null;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var u in _units)
        {
            if (!string.IsNullOrWhiteSpace(u.Source) && !string.IsNullOrWhiteSpace(u.Target))
                map[u.Source.Trim()] = u.Target.Trim();
        }
        for (int i = 0; i < Math.Min(_mergedSourceParas.Count, _mergedTargetParas.Count); i++)
        {
            string s = _mergedSourceParas[i];
            string t = _mergedTargetParas[i];
            if (!string.IsNullOrWhiteSpace(s) && !string.IsNullOrWhiteSpace(t))
                map[s.Trim()] = t.Trim();
        }
        return map.Count > 0 ? map : null;
    }

    private List<PrecomputedImageParagraph>? BuildPrecomputedImageParagraphs()
    {
        if (_units.Count == 0) return null;
        var grouped = TranslationResult.GroupUnitsIntoParagraphs(_units);
        var list = new List<PrecomputedImageParagraph>(grouped.Count);
        foreach (var (src, tgt, boxes) in grouped)
        {
            if (!string.IsNullOrWhiteSpace(tgt) && boxes is { Length: > 0 })
                list.Add(new PrecomputedImageParagraph(src, tgt, boxes));
        }
        return list.Count > 0 ? list : null;
    }

    private async Task RunTranslateImageInternalAsync(
        TranslationConfig activeCfg,
        byte[] png,
        IReadOnlyList<OcrLineRegion>? precomputedOcr,
        CancellationTokenSource localCts,
        CancellationToken ct)
    {
        try
        {
            var cachedTranslations = BuildPrecomputedTranslationCache();
            var cachedParagraphs = BuildPrecomputedImageParagraphs();
            var res = await TranslationFlow.TranslateImageAsync(
                new TranslationService(activeCfg), png, null, null, ct, precomputedOcr, cachedTranslations, cachedParagraphs);
            if (ct.IsCancellationRequested || !ReferenceEquals(localCts, _imgTranslateCts)) return;

            if (res.Success && res.ImageBytes is { Length: > 0 } bytes)
            {
                _translatedImagePng = bytes;
                using var ms = new MemoryStream(bytes);
                _translatedAvaloniaBitmap?.Dispose();
                _translatedAvaloniaBitmap = new AvaloniaBitmap(ms);
                TxtImgFooterHint.IsVisible = false;
                if (_wantTranslatedImage)
                {
                    _showingTranslatedImage = true;
                    ImgPreview.Source = _translatedAvaloniaBitmap;
                    HighlightOverlay.IsVisible = true;
                    SetStatus($"翻译图已生成 · {res.ElapsedMs / 1000.0:F1}s");
                }
            }
            else if (_wantTranslatedImage)
            {
                SetStatus($"生成翻译图失败：{res.UserMessage}", isWarning: true);
                RevertImgModeToOriginal();
            }
            else
            {
                AppLogger.Warn($"TranslationResultWindow: 后台预生成翻译图跳过: {res.UserMessage}");
            }
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(localCts, _imgTranslateCts) && _wantTranslatedImage)
                RevertImgModeToOriginal();
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(localCts, _imgTranslateCts)) return;
            if (_wantTranslatedImage)
            {
                SetStatus($"生成翻译图失败：{ex.Message}", isWarning: true);
                RevertImgModeToOriginal();
            }
            else
            {
                AppLogger.Warn("TranslationResultWindow: 后台预生成翻译图异常: " + ex.Message);
            }
        }
        finally
        {
            if (ReferenceEquals(localCts, _imgTranslateCts))
            {
                ImgTranslatingOverlay.IsVisible = false;
                TxtImgFooterHint.IsVisible = false;
            }
        }
    }

    private void RevertImgModeToOriginal()
    {
        _wantTranslatedImage = false;
        _suppressImgEvents = true;
        RadImgOriginal.IsChecked = true;
        RadImgTranslated.IsChecked = false;
        _suppressImgEvents = false;
        _showingTranslatedImage = false;
        ImgPreview.Source = _origAvaloniaBitmap;
        HighlightOverlay.IsVisible = true;
    }

    private bool _suppressImgEvents;

    private double ComputeFitScale()
    {
        if (!_hasImage || _imgPixelW <= 0 || _imgPixelH <= 0) return 1.0;
        double vw = ImgCanvasHost.Bounds.Width > 32 ? ImgCanvasHost.Bounds.Width - 28 : (_imageOnTop ? Width - 40 : _imgPaneSize - 28);
        double vh = ImgCanvasHost.Bounds.Height > 32 ? ImgCanvasHost.Bounds.Height - 28 : (_imageOnTop ? _imgPaneSize - 64 : Height - 160);
        if (vw <= 10 || vh <= 10) return 1.0;

        // 超长竖图按适宽顶部对齐展示，普通图适应整图；自动适应上限锁定 1.0（只缩小不模糊放大）
        double fit = _isTallImage
            ? vw / _imgPixelW
            : Math.Min(vw / _imgPixelW, vh / _imgPixelH);
        return Math.Clamp(Math.Min(fit, 1.0), MinZoom, 1.0);
    }

    private void FitImage()
    {
        ImgContainer.VerticalAlignment = _isTallImage ? VerticalAlignment.Top : VerticalAlignment.Center;
        ApplyImageScale(ComputeFitScale());
    }

    private void ApplyImageScale(double scale)
    {
        if (!_hasImage) return;
        _imgScale = Math.Clamp(scale, MinZoom, MaxZoom);
        double w = Math.Max(1, _imgPixelW * _imgScale);
        double h = Math.Max(1, _imgPixelH * _imgScale);
        ImgContainer.Width = w;
        ImgContainer.Height = h;
        HighlightOverlay.Scale = _imgScale;
        TxtZoom.Text = $"{Math.Round(_imgScale * 100)}%";
    }

    private void OnZoomInClick(object? sender, RoutedEventArgs e) => ApplyImageScale(_imgScale * 1.2);
    private void OnZoomOutClick(object? sender, RoutedEventArgs e) => ApplyImageScale(_imgScale / 1.2);
    private void OnZoomFitClick(object? sender, RoutedEventArgs e) => FitImage();
    private void OnImgCanvasDoubleTapped(object? sender, TappedEventArgs e) => FitImage();

    private void OnImgCanvasWheel(object? sender, PointerWheelEventArgs e)
    {
        if (!_hasImage || !e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
        if (Math.Abs(e.Delta.Y) < 1e-6) return;
        ApplyImageScale(_imgScale * (e.Delta.Y > 0 ? 1.15 : 1.0 / 1.15));
        e.Handled = true;
    }

    private async void OnCopyImageClick(object? sender, RoutedEventArgs e)
    {
        byte[]? bytes = _showingTranslatedImage ? _translatedImagePng : _sourceImagePng;
        if (bytes == null || bytes.Length == 0) return;
        try
        {
            using var ms = new MemoryStream(bytes);
            using var gdi = new Bitmap(ms);
            if (await ClipboardService.SetImageAutoAlphaAsync(gdi))
                SetStatus(_showingTranslatedImage ? "翻译图已复制到剪贴板" : "原图已复制到剪贴板");
        }
        catch (Exception ex)
        {
            SetStatus("复制图片失败：" + ex.Message, isWarning: true);
        }
    }

    // ── 分隔线拖拽 ────────────────────────────────────────────

    private void OnMainSplitterPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_hasImage || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _splitterDragging = true;
        var pt = e.GetPosition(this);
        _splitterDragStart = _imageOnTop ? pt.Y : pt.X;
        _splitterDragStartSize = _imageOnTop
            ? (BodyGrid.RowDefinitions.Count == 3 ? BodyGrid.RowDefinitions[0].Height.Value : _imgPaneSize)
            : (BodyGrid.ColumnDefinitions.Count == 3 ? BodyGrid.ColumnDefinitions[0].Width.Value : _imgPaneSize);
        e.Pointer.Capture(MainSplitter);
        e.Handled = true;
    }

    private void OnMainSplitterMoved(object? sender, PointerEventArgs e)
    {
        if (!_splitterDragging) return;
        var pt = e.GetPosition(this);
        double delta = (_imageOnTop ? pt.Y : pt.X) - _splitterDragStart;
        if (_imageOnTop && BodyGrid.RowDefinitions.Count == 3)
        {
            _imgPaneSize = Math.Clamp(_splitterDragStartSize + delta, 112, 260);
            BodyGrid.RowDefinitions[0].Height = new GridLength(_imgPaneSize);
        }
        else if (!_imageOnTop && BodyGrid.ColumnDefinitions.Count == 3)
        {
            double maxW = Math.Max(260, Bounds.Width - 280);
            _imgPaneSize = Math.Clamp(_splitterDragStartSize + delta, 240, maxW);
            BodyGrid.ColumnDefinitions[0].Width = new GridLength(_imgPaneSize);
        }
    }

    private void OnMainSplitterReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_splitterDragging) return;
        _splitterDragging = false;
        if (ReferenceEquals(e.Pointer.Captured, MainSplitter)) e.Pointer.Capture(null);
        FitImage();
    }

    private void OnMainSplitterEntered(object? sender, PointerEventArgs e)
    {
        if (_imageOnTop) { MainSplitterBar.Width = 44; MainSplitterBar.Height = 3; }
        else { MainSplitterBar.Width = 3; MainSplitterBar.Height = 40; }
    }

    private void OnMainSplitterExited(object? sender, PointerEventArgs e)
    {
        if (_imageOnTop) { MainSplitterBar.Width = 32; MainSplitterBar.Height = 2; }
        else { MainSplitterBar.Width = 2; MainSplitterBar.Height = 28; }
    }

    // ── 文本栏头开关事件 ──────────────────────────────────────

    private void OnTextModeChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressModeSync || RadModeLines == null || RadModeMerged == null) return;
        bool wantMerged = RadModeMerged.IsChecked == true;
        if (wantMerged == _isMergedMode) return;
        _isMergedMode = wantMerged;
        _hoverIndex = -1;
        _selectedIndex = -1;
        HighlightOverlay.SetHoverIndices(null);
        HighlightOverlay.SetSelectedIndices(null);

        if (_isMergedMode)
        {
            SetMergedSourceTextQuiet(_mergedSourceText);
            TxtTarget.Text = _mergedTargetText;
            // 有语义单元缓存时 0ms 瞬切，绝不重翻！
            if (_units.Count == 0 && HasDistinctMergedText && string.IsNullOrEmpty(_mergedTargetText) && !string.IsNullOrWhiteSpace(_mergedSourceText))
            {
                SetStatus("正在合并段落并翻译…");
                _ = DoTranslateAsync();
            }
        }
        else if (_units.Count == 0 && string.IsNullOrEmpty(_lineTargetText) && !string.IsNullOrWhiteSpace(_lineSourceText))
        {
            _ = DoTranslateAsync();
        }

        UpdateLinkageEnabledState();
        ApplyHighlightClasses();
        UpdateLabels();
        UpdateVisibleTextView();
        UpdateStatusHint();
    }

    private void OnBilingualChanged(object? sender, RoutedEventArgs e)
    {
        if (TglBilingual == null) return;
        _isBilingual = TglBilingual.IsChecked == true;
        _hoverIndex = -1;
        _selectedIndex = -1;
        HighlightOverlay.SetHoverIndices(null);
        HighlightOverlay.SetSelectedIndices(null);
        UpdateLinkageEnabledState();
        ApplyHighlightClasses();
        UpdateCopyButtonText();
        UpdateVisibleTextView();
        UpdateStatusHint();
    }

    private void OnLinkageChanged(object? sender, RoutedEventArgs e)
    {
        if (TglLinkage == null) return;
        _isLinkage = TglLinkage.IsChecked == true;
        UpdateLinkageEnabledState();
        if (!_isLinkage)
        {
            _hoverIndex = -1;
            _selectedIndex = -1;
            ApplyHighlightClasses();
        }
        UpdateStatusHint();
    }

    private void UpdateCopyButtonText()
    {
        if (BtnCopy != null)
            BtnCopy.Content = _isBilingual ? "复制双语" : "复制译文";
    }

    // ── 同步滚动 ──────────────────────────────────────────────

    private void OnSepSrcEntered(object? sender, PointerEventArgs e) => _activeSepScroll = SepSrcScroll;
    private void OnSepTgtEntered(object? sender, PointerEventArgs e) => _activeSepScroll = SepTgtScroll;
    private void OnMergedSrcEntered(object? sender, PointerEventArgs e) => _activeMergedScroll = SrcScroll;
    private void OnMergedTgtEntered(object? sender, PointerEventArgs e) => _activeMergedScroll = TgtScroll;

    private void OnSepSrcScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_syncingSepScroll || (_activeSepScroll != null && _activeSepScroll != SepSrcScroll)) return;
        SyncScroll(SepSrcScroll, SepTgtScroll, ref _syncingSepScroll);
    }

    private void OnSepTgtScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_syncingSepScroll || (_activeSepScroll != null && _activeSepScroll != SepTgtScroll)) return;
        SyncScroll(SepTgtScroll, SepSrcScroll, ref _syncingSepScroll);
    }

    private void OnMergedSrcScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_syncingMergedScroll || (_activeMergedScroll != null && _activeMergedScroll != SrcScroll)) return;
        SyncScroll(SrcScroll, TgtScroll, ref _syncingMergedScroll);
    }

    private void OnMergedTgtScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_syncingMergedScroll || (_activeMergedScroll != null && _activeMergedScroll != TgtScroll)) return;
        SyncScroll(TgtScroll, SrcScroll, ref _syncingMergedScroll);
    }

    private static void SyncScroll(ScrollViewer from, ScrollViewer to, ref bool guard)
    {
        double fromMax = from.Extent.Height - from.Viewport.Height;
        double toMax = to.Extent.Height - to.Viewport.Height;
        if (fromMax <= 0.5 || toMax <= 0.5) return;
        double ratio = Math.Clamp(from.Offset.Y / fromMax, 0, 1);
        guard = true;
        try { to.Offset = new Vector(to.Offset.X, ratio * toMax); }
        finally { guard = false; }
    }

    // ── 语言下拉 ──────────────────────────────────────────────

    private void BuildLanguageCombos()
    {
        _suppressLangEvents = true;
        foreach (var (name, code) in TranslationLanguage.SupportedSourceLanguages)
            CmbSourceLang.Items.Add(new ComboBoxItem { Content = name, Tag = code });
        foreach (var (name, code) in TranslationLanguage.SupportedTargetLanguages)
            CmbTargetLang.Items.Add(new ComboBoxItem { Content = name, Tag = code });
        _suppressLangEvents = false;
    }

    private void SyncLanguageCombos()
    {
        _suppressLangEvents = true;
        CmbSourceLang.SelectedIndex = IndexOfLanguage(CmbSourceLang, _currentSourceLang);
        CmbTargetLang.SelectedIndex = IndexOfLanguage(CmbTargetLang, _currentTargetLang);
        _suppressLangEvents = false;
        UpdateLabels();
    }

    private void UpdateLabels()
    {
        string sourceLang = _currentSourceLang == TranslationLanguage.Auto && _detectedSourceLang != null
            ? "检测到" + TranslationLanguage.GetDetectedLanguageDisplayName(_detectedSourceLang)
            : TranslationLanguage.GetDisplayName(_currentSourceLang);
        string targetLang = TranslationLanguage.GetDisplayName(_currentTargetLang);

        int mergedSrcLen = _mergedSourceText.Length;
        int mergedTgtLen = _mergedTargetText.Length;
        int paraCount = Math.Max(_mergedSourceParas.Count, _mergedTargetParas.Count);
        TxtSourceLab.Text = mergedSrcLen > 0
            ? (paraCount > 1 ? $"原文 · {sourceLang} · {paraCount} 段 / {mergedSrcLen} 字" : $"原文 · {sourceLang} · {mergedSrcLen} 字")
            : $"原文 · {sourceLang}";
        TxtTargetLab.Text = mergedTgtLen > 0
            ? (paraCount > 1 ? $"译文 · {targetLang} · {paraCount} 段 / {mergedTgtLen} 字" : $"译文 · {targetLang} · {mergedTgtLen} 字")
            : $"译文 · {targetLang}";
        TxtSepSrcLab.Text = _alignedLines.Count > 0 ? $"原文 · {sourceLang} · {_alignedLines.Count} 行" : $"原文 · {sourceLang}";
        TxtSepTgtLab.Text = _alignedLines.Count > 0 ? $"译文 · {targetLang} · {_alignedLines.Count} 行" : $"译文 · {targetLang}";
    }

    private static int IndexOfLanguage(ComboBox combo, string code)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag?.ToString(), code, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return 0;
    }

    private void OnSourceLangChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressLangEvents) return;
        if (CmbSourceLang.SelectedItem is ComboBoxItem item)
        {
            _currentSourceLang = item.Tag?.ToString() ?? TranslationLanguage.Auto;
            ClearInactiveTranslationCache();
            InvalidateTranslatedImageCache();
            SyncLanguageCombos();
            _ = DoTranslateAsync();
        }
    }

    private void OnTargetLangChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressLangEvents) return;
        if (CmbTargetLang.SelectedItem is ComboBoxItem item)
        {
            _currentTargetLang = item.Tag?.ToString() ?? TranslationLanguage.ChineseSimplified;
            ClearInactiveTranslationCache();
            InvalidateTranslatedImageCache();
            SyncLanguageCombos();
            _ = DoTranslateAsync();
        }
    }

    private void ClearInactiveTranslationCache()
    {
        if (_isMergedMode)
        {
            _lineTargetText = string.Empty;
            _sentencePairs = Array.Empty<TranslationTextPair>();
        }
        else
        {
            _mergedTargetText = string.Empty;
            _mergedTargetParas.Clear();
        }
    }

    private void OnSwapClick(object? sender, RoutedEventArgs e)
    {
        string newSource = _currentTargetLang;
        string newTarget = _currentSourceLang;
        if (newTarget == TranslationLanguage.Auto)
        {
            newTarget = !string.IsNullOrEmpty(_detectedSourceLang)
                ? TranslateDetectedToInternal(_detectedSourceLang)
                : TranslationLanguage.ChineseSimplified;
        }
        _currentSourceLang = newSource;
        _currentTargetLang = newTarget;
        _units.Clear();
        InvalidateTranslatedImageCache();
        SyncLanguageCombos();

        if (_isMergedMode)
        {
            string oldSrc = _mergedSourceText;
            _mergedSourceText = _mergedTargetText;
            _mergedTargetText = oldSrc;
            _mergedSourceParas = SplitParagraphs(_mergedSourceText).ToList();
            SyncMergedTargetParagraphs();
            SetMergedSourceTextQuiet(_mergedSourceText);
            TxtTarget.Text = _mergedTargetText;
        }
        else
        {
            string oldSrc = _lineSourceText;
            _lineSourceText = _lineTargetText;
            _lineTargetText = oldSrc;
            RebuildAlignedLines();
            RebuildMergedSourceFromCurrent();
            SetMergedSourceTextQuiet(_mergedSourceText);
            TxtTarget.Text = _mergedTargetText;
        }
        RebuildViews();

        if (!string.IsNullOrWhiteSpace(ActiveSourceText))
            _ = DoTranslateAsync();
    }

    private static string TranslateDetectedToInternal(string detected)
    {
        string code = detected.Trim();
        if (code.Contains('-')) code = code.Split('-')[0];
        foreach (var (_, internalCode) in TranslationLanguage.SupportedTargetLanguages)
        {
            if (string.Equals(code, internalCode, StringComparison.OrdinalIgnoreCase))
                return internalCode;
        }
        return code switch
        {
            "jp" => TranslationLanguage.Japanese,
            "kor" => TranslationLanguage.Korean,
            "fra" => TranslationLanguage.French,
            "spa" => TranslationLanguage.Spanish,
            "may" => TranslationLanguage.Malay,
            "vie" => TranslationLanguage.Vietnamese,
            "ara" => TranslationLanguage.Arabic,
            "cht" => TranslationLanguage.ChineseTraditional,
            _ => TranslationLanguage.English,
        };
    }

    // ── 翻译执行 ──────────────────────────────────────────────

    private Task DoTranslateAsync() => TranslateAsync(new TranslationService(_config));

    private void UpdateUnitTranslationInPlace(int unitIdx, string targetText)
    {
        if (unitIdx < 0 || unitIdx >= _units.Count) return;
        _units[unitIdx] = _units[unitIdx] with { Target = targetText };
        string display = string.IsNullOrEmpty(targetText) ? "…" : targetText;

        if (unitIdx < _biTargetBlocks.Count)
            _biTargetBlocks[unitIdx].Text = display;
        if (unitIdx < _sepTargetBlocks.Count)
            _sepTargetBlocks[unitIdx].Text = display;
        if (unitIdx < _alignedLines.Count)
            _alignedLines[unitIdx] = _alignedLines[unitIdx] with { Target = targetText };

        int pIdx = _units[unitIdx].ParagraphIndex;
        if (_paraToUnitIndices.TryGetValue(pIdx, out var members))
        {
            var sb = new System.Text.StringBuilder();
            foreach (int m in members)
            {
                string t = _units[m].Target;
                if (string.IsNullOrWhiteSpace(t)) continue;
                if (sb.Length > 0 && !IsCjkEnd(sb[^1]) && !IsCjkEnd(t[0]))
                    sb.Append(' ');
                sb.Append(t.Trim());
            }
            string mergedPara = sb.ToString();
            // 段落索引在 _paraToUnitIndices 按插入序与 _mergedParaTargetBlocks 一一对应
            int visualParaIdx = 0;
            foreach (var key in _paraToUnitIndices.Keys)
            {
                if (key == pIdx) break;
                visualParaIdx++;
            }
            if (visualParaIdx < _mergedParaTargetBlocks.Count)
                _mergedParaTargetBlocks[visualParaIdx].Text = string.IsNullOrEmpty(mergedPara) ? "…" : mergedPara;
            if (visualParaIdx < _mergedTargetParas.Count)
                _mergedTargetParas[visualParaIdx] = mergedPara;
        }
    }

    private static bool IsCjkEnd(char c) =>
        (c >= '\u4E00' && c <= '\u9FFF') || c is '。' or '！' or '？' or '；' or '，' or '”' or '’' or '）';

    internal async Task TranslateAsync(TranslationService translator)
    {
        bool forMerged = _isMergedMode;
        string text = ActiveSourceText;
        if (string.IsNullOrWhiteSpace(text))
        {
            SetStatus("");
            return;
        }
        if (text.Length > MaxInputChars)
        {
            SetStatus($"原文超出 {MaxInputChars} 字符上限，请精简后再翻译", true);
            return;
        }
        if (!_config.IsValid)
        {
            SetStatus("请在设置中开启翻译服务，或配置百度/有道 API 密钥", true);
            return;
        }

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        string sourceLang = _currentSourceLang;
        string targetLang = _currentTargetLang;

        // 在进入任何 await 之前（仍在 UI 线程）完成单元初始化并拍下不可变快照，杜绝跨线程读写竞态
        bool isManualEdited = _mergedSourceEdited;
        List<TranslatedUnit>? requestUnits = null;
        if (!isManualEdited)
        {
            if (_units.Count == 0)
                RebuildUnitsFromOcrIfAvailable();
            if (_units.Count >= 1)
                requestUnits = _units.ToList();
        }

        TxtReTranslateLabel.Text = "重新翻译";
        SetLoading(true);
        var sw = Stopwatch.StartNew();

        try
        {
            if (_config.Provider == TranslationProvider.Local)
            {
                if (!await DependencyGate.EnsureLocalMtAsync(AppSettings.Current).ConfigureAwait(false))
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (ct.IsCancellationRequested || text != (forMerged ? _mergedSourceText : _lineSourceText)) return;
                        SetLoading(false);
                        SetStatus("已取消模型下载", true);
                    });
                    return;
                }
                _config = AppSettings.Current.ToTranslationConfig();
                translator = new TranslationService(_config);
            }

            var (detSrc, detTgt, _, _) = LanguageDetector.ResolveLanguages(
                text, sourceLang, targetLang, _config.SecondaryTargetLanguage);
            string effSrc = sourceLang == TranslationLanguage.Auto ? detSrc : sourceLang;
            string effTgt = sourceLang == TranslationLanguage.Auto ? detTgt : targetLang;

            // 单次语义单元流式翻译：无论当前在「分行/逐句」还是「合并」，一次翻完、局部 O(1) 就地更新！
            if (!isManualEdited && requestUnits is { Count: >= 1 })
            {
                // 单段超长纯文本且为混元 Hy-MT3 → 真 SSE 逐字流式吐字
                if (requestUnits.Count == 1 && requestUnits[0].Source.Length > 260
                    && _config.Provider == TranslationProvider.Local
                    && _config.LocalTier == LocalMtTier.Pro
                    && LocalMtProWorker.Instance.IsModelAvailable)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (ct.IsCancellationRequested || _mergedSourceEdited) return;
                        SyncViewsFromUnits();
                        RebuildViews();
                        _loading = true;
                        SkeletonPanel.IsVisible = false;
                        UpdateVisibleTextView();
                    });

                    var sseBuf = new System.Text.StringBuilder();
                    int sseQueued = 0;
                    var sseRes = await LocalMtProWorker.Instance.TranslateTextStreamAsync(
                        requestUnits[0].Source, effSrc, effTgt, _config.LocalIdleUnloadMinutes, delta =>
                        {
                            sseBuf.Append(delta);
                            if (Interlocked.Exchange(ref sseQueued, 1) == 0)
                            {
                                Dispatcher.UIThread.Post(() =>
                                {
                                    Interlocked.Exchange(ref sseQueued, 0);
                                    if (ct.IsCancellationRequested || _mergedSourceEdited) return;
                                    string cur = sseBuf.ToString();
                                    UpdateUnitTranslationInPlace(0, cur);
                                    TxtTarget.Text = cur;
                                    SetStatus($"流式翻译中 · {cur.Length} 字");
                                }, DispatcherPriority.Background);
                            }
                        }, ct).ConfigureAwait(false);
                    sw.Stop();

                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (ct.IsCancellationRequested || _mergedSourceEdited) return;
                        if (sseRes.Success)
                        {
                            UsageStatistics.RecordTranslate();
                            if (_units.Count > 0)
                                _units[0] = _units[0] with { Target = sseRes.TranslatedText ?? string.Empty };
                            _detectedSourceLang = sseRes.DetectedSourceLanguage ?? effSrc;
                            SyncViewsFromUnits();
                            RebuildViews();
                            SetStatus($"翻译完成 · {sw.Elapsed.TotalSeconds:F1}s");
                            StartPreGenerateTranslatedImageIfEligible();
                        }
                        else
                        {
                            AppLogger.Warn($"TranslationResultWindow SSE 失败: code={sseRes.ErrorCode} msg={sseRes.ErrorMessage}");
                            SetStatus($"翻译失败：{sseRes.ErrorMessage}", true);
                        }
                    });
                    return;
                }

                // 若部分单元已有译文（如从迷你窗中途升级），只续翻未完成条目；否则全量翻译
                var pendingIndices = new List<int>(requestUnits.Count);
                for (int k = 0; k < requestUnits.Count; k++)
                {
                    if (string.IsNullOrWhiteSpace(requestUnits[k].Target))
                        pendingIndices.Add(k);
                }
                bool resumePartial = pendingIndices.Count > 0 && pendingIndices.Count < requestUnits.Count;
                if (!resumePartial)
                {
                    pendingIndices.Clear();
                    for (int k = 0; k < requestUnits.Count; k++)
                        pendingIndices.Add(k);
                }

                var pendingSources = pendingIndices.Select(idx => requestUnits[idx].Source).ToArray();
                int totalUnits = requestUnits.Count;
                int alreadyDone = totalUnits - pendingIndices.Count;

                // 预建占位卡片（续翻时保留已有译文），流式到达时 O(1) 就地更新 TextBlock，绝不重建视图
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (ct.IsCancellationRequested || _mergedSourceEdited) return;
                    if (!resumePartial)
                    {
                        for (int k = 0; k < _units.Count; k++)
                            _units[k] = _units[k] with { Target = string.Empty };
                    }
                    SyncViewsFromUnits();
                    RebuildViews();
                    SetStatus($"翻译中 · {alreadyDone}/{totalUnits}");
                });

                int doneNew = 0;
                var segRes = await translator.TranslateSegmentsAsync(pendingSources, effSrc, effTgt, ct, (pIdx, uText) =>
                {
                    if (pIdx < 0 || pIdx >= pendingIndices.Count) return;
                    int origIdx = pendingIndices[pIdx];
                    int done = alreadyDone + Interlocked.Increment(ref doneNew);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (ct.IsCancellationRequested || _mergedSourceEdited) return;
                        if (SkeletonPanel.IsVisible)
                        {
                            SkeletonPanel.IsVisible = false;
                            UpdateVisibleTextView();
                        }
                        UpdateUnitTranslationInPlace(origIdx, uText);
                        SetStatus($"翻译中 · {done}/{totalUnits}");
                    }, DispatcherPriority.Background);
                }).ConfigureAwait(false);
                sw.Stop();

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (ct.IsCancellationRequested || _mergedSourceEdited) return;
                    if (segRes.Success && segRes.Translations.Count == pendingIndices.Count)
                    {
                        UsageStatistics.RecordTranslate();
                        for (int k = 0; k < pendingIndices.Count; k++)
                        {
                            int origIdx = pendingIndices[k];
                            if (origIdx < _units.Count)
                                _units[origIdx] = _units[origIdx] with { Target = segRes.Translations[k] };
                        }
                        _detectedSourceLang = effSrc;
                        SyncViewsFromUnits();
                        TxtTarget.Text = _mergedTargetText;
                        SyncLanguageCombos();
                        UpdateLabels();
                        SetStatus($"翻译完成 · {sw.Elapsed.TotalSeconds:F1}s");
                        StartPreGenerateTranslatedImageIfEligible();
                    }
                    else
                    {
                        AppLogger.Warn($"TranslationResultWindow 分段翻译未完成: success={segRes.Success} errCode={segRes.ErrorCode ?? "-"} got={segRes.Translations?.Count ?? 0} expected={pendingIndices.Count} totalUnits={totalUnits} liveUnits={_units.Count} msg={segRes.ErrorMessage ?? "-"}");
                        SetStatus($"翻译失败：{segRes.ErrorMessage ?? "分段翻译条数不匹配"}", true);
                    }
                });
                return;
            }

            // 手动编辑原文后的自由翻译路径
            var docRes = await translator.TranslateDocumentAsync(text, effSrc, effTgt, null, ct).ConfigureAwait(false);
            sw.Stop();

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested || text != (forMerged ? _mergedSourceText : _lineSourceText)) return;
                if (docRes.Success)
                {
                    UsageStatistics.RecordTranslate();
                    string finalTranslated = docRes.TranslatedText ?? string.Empty;
                    _detectedSourceLang = docRes.DetectedSourceLanguage;
                    _mergedTargetText = finalTranslated;
                    SyncMergedTargetParagraphs();
                    TxtTarget.Text = _mergedTargetText;
                    _lineTargetText = finalTranslated;
                    _sentencePairs = docRes.Pairs;
                    RebuildAlignedLines();
                    SyncLanguageCombos();
                    RebuildViews();
                    SetStatus($"翻译完成 · {sw.Elapsed.TotalSeconds:F1}s");
                    StartPreGenerateTranslatedImageIfEligible();
                }
                else
                {
                    SetStatus($"翻译失败：{docRes.ErrorMessage}", true);
                }
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Error("TranslationResultWindow.TranslateAsync 异常", ex);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!ct.IsCancellationRequested) SetStatus("翻译失败：" + ex.Message, true);
            });
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!ct.IsCancellationRequested)
                {
                    SetLoading(false);
                    UpdateStatusHint();
                }
            });
        }
    }

    private void SetLoading(bool loading)
    {
        _loading = loading;
        StatusDot.Classes.Set("busy", loading);
        if (loading) SetStatus("翻译中…");
        UpdateVisibleTextView();
    }

    private void SetStatus(string text, bool isWarning = false)
    {
        TxtStatus.Text = text;
        TxtStatus.Classes.Set("warn", isWarning);
    }

    private void UpdateStatusHint()
    {
        if (!_hasImage)
            TxtHint.Text = _isMergedMode ? "Ctrl+Enter 翻译" : "纯文本紧凑视图";
        else if (_imageOnTop)
            TxtHint.Text = "扁横条自动上图下文 · Ctrl+滚轮缩放";
        else if (_isMergedMode && _isBilingual && CanUseLinkage)
            TxtHint.Text = "悬停段落卡片联动图像 · Ctrl+滚轮缩放";
        else
            TxtHint.Text = _isMergedMode ? "合并模式 · Ctrl+Enter 翻译" : "Ctrl+滚轮缩放 · 点击行定位图像";
    }

    private void SetMergedSourceTextQuiet(string text)
    {
        _suppressSourceChanged = true;
        try { TxtSource.Text = text; }
        finally { _suppressSourceChanged = false; }
    }

    private void OnSourceTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_suppressSourceChanged) return;
        string newText = TxtSource.Text ?? string.Empty;
        // Avalonia 11 的 TextBox.TextChanged 存在异步派发：拦截程序赋值后下一帧补发的等价事件，避免误清空 _units 与关闭联动
        if (string.Equals(newText, _mergedSourceText, StringComparison.Ordinal)) return;

        _cts?.Cancel();
        _mergedSourceText = newText;
        _mergedSourceParas = SplitParagraphs(_mergedSourceText).ToList();
        _mergedSourceEdited = true;
        _units.Clear();
        TxtReTranslateLabel.Text = "翻译";
        if (!HasDistinctMergedText)
            _lineSourceText = _mergedSourceText;
        UpdateLinkageEnabledState();
        UpdateLabels();
        UpdateVisibleTextView();
    }

    // ── 复制与标题栏交互 ──────────────────────────────────────

    private void OnReTranslateClick(object? sender, RoutedEventArgs e)
    {
        InvalidateTranslatedImageCache();
        _ = DoTranslateAsync();
    }

    private void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        if (_isMergedMode && !_isBilingual && !string.IsNullOrEmpty(TxtTarget.SelectedText))
        {
            CopyWithStatus(TxtTarget.SelectedText, "已复制选中译文");
            return;
        }
        if (_isBilingual)
        {
            string combined = _isMergedMode
                ? string.Join("\n\n", AlignParagraphs(_mergedSourceText, _mergedTargetText).Select(p => $"{p.Source}\n{p.Target}"))
                : string.Join("\n\n", _alignedLines.Select(l => $"{l.Source}\n{l.Target}"));
            CopyWithStatus(combined, "双语内容已复制到剪贴板");
        }
        else
        {
            CopyWithStatus(ActiveTargetText, "译文已复制到剪贴板");
        }
    }

    private void OnCopySourceClick(object? sender, RoutedEventArgs e) =>
        CopyWithStatus(ActiveSourceText, "原文已复制到剪贴板");

    private void CopyWithStatus(string? text, string message)
    {
        if (string.IsNullOrEmpty(text)) return;
        ClipboardService.SetText(text);
        SetStatus(message);
    }

    private void OnPinClick(object? sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        BtnPin.Classes.Set("pinned", Topmost);
        IconPin.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty,
            this.GetResourceObservable(Topmost ? "SctAccentBrush" : "SctTextMutedBrush"));
        SetStatus(Topmost ? "窗口已置顶" : "已取消置顶");
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2) { ToggleMaximize(); return; }
        try { BeginMoveDrag(e); } catch { }
    }

    private void OnMinimizeClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnMaximizeClick(object? sender, RoutedEventArgs e) => ToggleMaximize();
    private void ToggleMaximize() => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        if (ctrl && e.Key == Key.Enter) { e.Handled = true; _ = DoTranslateAsync(); return; }
        if (ctrl && !shift && e.Key == Key.S) { e.Handled = true; OnSwapClick(null, new RoutedEventArgs()); return; }
        if (ctrl && shift && e.Key == Key.C) { e.Handled = true; OnCopyClick(null, new RoutedEventArgs()); return; }
        if (ctrl && !shift && e.Key == Key.R) { e.Handled = true; _ = DoTranslateAsync(); return; }
        if (e.Key == Key.Escape)
        {
            if (CmbSourceLang.IsDropDownOpen || CmbTargetLang.IsDropDownOpen) return;
            e.Handled = true;
            if (_loading) _cts?.Cancel();
            else Close();
        }
    }
}
