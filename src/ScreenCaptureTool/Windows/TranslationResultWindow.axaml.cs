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
using Avalonia.VisualTree;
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

    private sealed record EngineSnapshot(
        List<TranslatedUnit> Units,
        string LineSourceText,
        string LineTargetText,
        string MergedSourceText,
        string MergedTargetText,
        string? DetectedSourceLang,
        byte[]? TranslatedImagePng,
        IReadOnlyList<RenderedTextBlockRect> TranslatedBlocks);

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
    private Avalonia.Media.Imaging.WriteableBitmap? _progressiveImageBitmap;
    private IReadOnlyList<OcrLineRegion>? _ocrLines;
    private List<OcrResultBox> _overlayBoxes = new();
    private IReadOnlyList<RenderedTextBlockRect> _translatedBlocks = Array.Empty<RenderedTextBlockRect>();
    private List<OcrResultBox> _translatedOverlayBoxes = new();
    private Dictionary<int, int[]> _paraTranslatedBoxIndices = new();
    private Dictionary<int, int[]> _unitTranslatedBoxIndices = new();
    private bool _hasImage;
    private bool _imageOnTop;
    private bool _isWideStrip;
    private bool _isTallImage;
    private bool _showingTranslatedImage;
    private double _imgPixelW;
    private double _imgPixelH;
    private double _imgScale = 1.0;
    private bool _imgAutoFit = true;
    private double _splitRatio = 0.44; // 左图右文默认 44%，上图下文默认 36%
    private bool _wantTranslatedImage;
    private bool _skipAutoPreGenOnOpen;
    private Task? _imgTranslateTask;
    private CancellationTokenSource? _imgTranslateCts;
    private bool _enhancedOcr;
    private bool _ocrReRunning;
    private IReadOnlyList<OcrLineRegion>? _normalOcrLinesCache;
    private IReadOnlyList<OcrLineRegion>? _enhancedOcrLinesCache;
    private CancellationTokenSource? _enhanceOcrCts;

    // 图像拖拽平移与纯 GPU 矩阵变换缩放（零布局重排、零滚轮冲突、零闪烁）
    private readonly Avalonia.Media.MatrixTransform _imgTransform = new();
    private bool _imgPanning;
    private bool _imgPanCaptured;
    private AvaloniaPoint _imgPanStart;
    private double _imgPanX;
    private double _imgPanY;
    private double _imgPanStartX;
    private double _imgPanStartY;
    private double _imgTargetScale = 1.0;
    private double _imgTargetPanX;
    private double _imgTargetPanY;
    private bool _zoomAnimUseAnchor;
    private DispatcherTimer? _zoomAnimTimer;
    private DispatcherTimer? _veilAnimTimer;
    private DispatcherTimer? _imgFadeTimer;
    private bool _veilActive;
    private bool _veilFinishing;
    private bool _veilHasProgressive;
    private double _veilSweepProgress;
    private double _veilPulsePhase;
    private double _veilDoneRatio;
    private double _veilFinishProgress;
    private double _veilHeadProgress;
    private double _veilTargetHeadProgress;
    private long _veilLastTickMs;
    private long _crossfadeStartMs;
    private double _crossfadeDurationMs;
    private Avalonia.Media.Imaging.Bitmap? _crossfadeTarget;
    private bool _crossfadeCommitToPreview;
    private double _zoomAnchorImgX;
    private double _zoomAnchorImgY;
    private double _zoomAnchorViewX;
    private double _zoomAnchorViewY;
    private DispatcherTimer? _editDebounceTimer;
    private const string RestoreWindowIconPath = "M5 9h10v10H5V9zm2 2v6h6v-6H7zm2-6h10v10h-2V7H9V5z";

    private enum TextViewMode { Reading, Compare, Edit }

    // 文本与翻译状态（一次语义翻译，3 个清晰视角零延迟切换）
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
    private readonly List<Border> _readingBlocks = new();
    private readonly List<SelectableTextBlock> _readingTargetBlocks = new();
    private readonly List<Border> _compareRows = new();
    private readonly List<SelectableTextBlock> _compareTargetBlocks = new();
    private readonly Dictionary<int, List<int>> _paraToUnitIndices = new();

    private CancellationTokenSource? _cts;
    private bool _loading;
    private bool _suppressLangEvents;
    private bool _suppressEngineEvents;
    private bool _autoRefreshTranslatedImageAfterText;
    private bool _suppressModeSync;
    private bool _suppressSourceChanged;
    private readonly Dictionary<(string EngineKey, string SrcLang, string TgtLang), EngineSnapshot> _engineCache = new();

    private bool HasDistinctMergedText =>
        _overlayBoxes.Count > 0 && _mergedSourceParas.Count > 0 && _mergedSourceParas.Count < _overlayBoxes.Count;

    // 有截图且处于「译文 / 对照」视角时静默常开图文联动（无需额外按钮）
    private bool CanUseLinkage =>
        _hasImage && !_mergedSourceEdited && (_viewMode == TextViewMode.Reading || _viewMode == TextViewMode.Compare);

    private string ActiveSourceText => _viewMode == TextViewMode.Compare ? _lineSourceText : _mergedSourceText;
    private string ActiveTargetText => _viewMode == TextViewMode.Compare ? _lineTargetText : _mergedTargetText;
    private bool _syncingMergedScroll;
    private ScrollViewer? _activeMergedScroll;

    private int _hoverIndex = -1;
    private int _selectedIndex = -1;
    private TextViewMode _viewMode = TextViewMode.Edit;
    private bool _windowOpened;
    private double _lastNormalWidth;
    private double _lastNormalHeight;
    private bool _userResizedWindow;

    private static TextViewMode ParseSavedViewMode(string? raw)
    {
        if (string.Equals(raw, "Reading", StringComparison.OrdinalIgnoreCase)) return TextViewMode.Reading;
        if (string.Equals(raw, "Compare", StringComparison.OrdinalIgnoreCase)) return TextViewMode.Compare;
        return TextViewMode.Edit;
    }

    private static string FormatSavedViewMode(TextViewMode mode) => mode switch
    {
        TextViewMode.Reading => "Reading",
        TextViewMode.Compare => "Compare",
        _ => "Edit",
    };

    // 分隔线拖拽
    private bool _splitterDragging;
    private double _splitterDragStart;
    private double _splitterDragStartRatio;

    public TranslationResultWindow()
    {
        InitializeComponent();
        ApplyIcons();

        Closed += OnWindowClosed;
        Opened += OnWindowOpened;

        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel, true);
        BuildLanguageCombos();
        BuildEngineCombo();

        HighlightOverlay.BoxHoverChanged += OnOverlayBoxHoverChanged;
        HighlightOverlay.BoxClicked += OnOverlayBoxClicked;
        ImgPaperFrame.RenderTransform = _imgTransform;
        ImgCanvasHost.SizeChanged += (_, _) =>
        {
            if (!_hasImage) return;
            if (_imgAutoFit) FitImage();
            else
            {
                ClampPan(_imgScale, ref _imgPanX, ref _imgPanY);
                ApplyImgTransform();
            }
        };
        SizeChanged += (_, _) => UpdateResponsiveLayoutForWidth();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty || e.Property == OffScreenMarginProperty)
                UpdateMaximizeChrome();
        };
    }

    private void UpdateMaximizeChrome()
    {
        bool isMax = WindowState == WindowState.Maximized;
        RootGrid.Margin = isMax ? OffScreenMargin : new Thickness(0);
        ToolTip.SetTip(BtnMaximize, isMax ? "还原" : "最大化");
        IconMaximize.Data = StreamGeometry.Parse(isMax ? RestoreWindowIconPath : TranslateIconGeometry.Maximize);
        if (_hasImage && _imgAutoFit)
            Dispatcher.UIThread.Post(() => FitImage(), DispatcherPriority.Render);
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
        win._viewMode = TextViewMode.Edit;
        win.SyncViewModeTabs();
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
        win._normalOcrLinesCache = result.OcrLines;
        win.BtnEnhanceOcr.IsChecked = false;
        win.LoadSourceImageIfPresent();

        win._lineSourceText = result.SourceText ?? string.Empty;
        win._sentencePairs = result.Pairs;

        // 优先直接接管迷你窗已完成的一次性语义单元结果（0ms 秒开，绝不重翻！）
        if (result.Units is { Count: > 0 })
        {
            win._units = result.Units.ToList();
            win.SyncViewsFromUnits();
            win._viewMode = win._hasImage ? ParseSavedViewMode(AppSettings.Current.TranslationResultViewMode) : TextViewMode.Edit;
            win.SyncViewModeTabs();
            win.ApplyDefaultTranslatedImageMode();

            win.SetMergedSourceTextQuiet(win._mergedSourceText);
            win.TxtTarget.Text = win._mergedTargetText;
            win.ApplyAdaptiveLayoutAndSize();
            win.RebuildViews();
            win.UpdateEmptyState();

            bool hasPending = win._units.Any(u => string.IsNullOrWhiteSpace(u.Target));
            if (hasPending)
            {
                win._skipAutoPreGenOnOpen = true;
                if (win._hasImage && win._translatedAvaloniaBitmap == null)
                {
                    win._autoRefreshTranslatedImageAfterText = true;
                    win.BeginVeilSweep("正在感知版面…");
                }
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
                win.SaveCurrentToEngineCache();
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

        win._viewMode = win._hasImage ? ParseSavedViewMode(AppSettings.Current.TranslationResultViewMode) : TextViewMode.Edit;
        win.SyncViewModeTabs();
        win.ApplyDefaultTranslatedImageMode();

        win.SetMergedSourceTextQuiet(win._mergedSourceText);
        win.TxtTarget.Text = win._mergedTargetText;

        win.ApplyAdaptiveLayoutAndSize();
        win.RebuildViews();
        win.UpdateEmptyState();

        if (string.IsNullOrEmpty(win.ActiveTargetText))
        {
            win._skipAutoPreGenOnOpen = true;
            if (win._hasImage && win._translatedAvaloniaBitmap == null)
            {
                win._autoRefreshTranslatedImageAfterText = true;
                win.BeginVeilSweep("正在感知版面…");
            }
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
        SyncEngineCombo();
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
        IconEmpty.Data = StreamGeometry.Parse(TranslateIconGeometry.Document);
    }

    private void ApplyDefaultTranslatedImageMode()
    {
        if (!_hasImage) return;
        _wantTranslatedImage = true;
        _suppressImgEvents = true;
        try
        {
            RadImgOriginal.IsChecked = false;
            RadImgTranslated.IsChecked = true;
        }
        finally
        {
            _suppressImgEvents = false;
        }

        if (_translatedAvaloniaBitmap != null)
        {
            _showingTranslatedImage = true;
            StopVeilAndReset(commitFinalIfReady: false);
            ImgPreview.Source = _translatedAvaloniaBitmap;
            SyncOverlayBoxesForCurrentImageMode();
        }
        else
        {
            _showingTranslatedImage = false;
            ImgPreview.Source = _origAvaloniaBitmap;
            SyncOverlayBoxesForCurrentImageMode();
        }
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

        RebuildOverlayBoxesFromOcrLines();

        if (_hasImage)
        {
            ImgContainer.Width = _imgPixelW;
            ImgContainer.Height = _imgPixelH;
            HighlightOverlay.Scale = 1.0;
        }
        ImgPreview.Source = _origAvaloniaBitmap;
    }

    private void RebuildOverlayBoxesFromOcrLines()
    {
        _overlayBoxes.Clear();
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
    }

    private async void OnEnhanceOcrClick(object? sender, RoutedEventArgs e)
    {
        if (_sourceImagePng == null || _ocrReRunning)
        {
            BtnEnhanceOcr.IsChecked = _enhancedOcr;
            return;
        }

        bool targetEnhanced = BtnEnhanceOcr.IsChecked == true;
        bool wasShowingTranslatedImg = _showingTranslatedImage || _wantTranslatedImage;

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        _imgTranslateCts?.Cancel();
        _imgTranslateCts?.Dispose();
        _imgTranslateCts = null;
        _imgTranslateTask = null;
        _autoRefreshTranslatedImageAfterText = false;

        _enhanceOcrCts?.Cancel();
        _enhanceOcrCts?.Dispose();
        var localCts = new CancellationTokenSource();
        _enhanceOcrCts = localCts;

        _ocrReRunning = true;
        BtnEnhanceOcr.IsEnabled = false;
        StatusDot.Classes.Set("busy", true);
        SetStatus(targetEnhanced ? "正在增强识别…" : "正在恢复标准识别…");

        try
        {
            List<OcrLineRegion>? lines = null;
            if (targetEnhanced && _enhancedOcrLinesCache != null)
            {
                lines = _enhancedOcrLinesCache.ToList();
            }
            else if (!targetEnhanced && _normalOcrLinesCache != null)
            {
                lines = _normalOcrLinesCache.ToList();
            }
            else
            {
                byte[] png = _sourceImagePng;
                lines = await Task.Run(async () =>
                {
                    using var ms = new MemoryStream(png);
                    using var bmp = new Bitmap(ms);
                    return await CaptureSession.GetSharedOcrService()
                        .ExtractLinesWithBoxesAsync(bmp, onDetCompleted: null, enhancedContrast: targetEnhanced)
                        .ConfigureAwait(false);
                });
            }

            if (localCts.IsCancellationRequested || !ReferenceEquals(localCts, _enhanceOcrCts))
                return;

            if (targetEnhanced) _enhancedOcrLinesCache = lines;
            else _normalOcrLinesCache = lines;

            _enhancedOcr = targetEnhanced;
            _ocrLines = lines;
            RebuildOverlayBoxesFromOcrLines();

            _lineSourceText = TranslationFlow.JoinOcrLines(lines);
            _lineTargetText = string.Empty;
            _mergedTargetText = string.Empty;
            _mergedTargetParas.Clear();
            _units.Clear();
            _sentencePairs = Array.Empty<TranslationTextPair>();
            _mergedSourceEdited = false;
            _engineCache.Clear();

            InvalidateTranslatedImageCache(preserveTranslatedTab: wasShowingTranslatedImg);
            RebuildAlignedLines();
            RebuildMergedSourceFromCurrent();
            SetMergedSourceTextQuiet(_mergedSourceText);
            TxtTarget.Text = string.Empty;
            RebuildViews();
            UpdateEmptyState();

            if (string.IsNullOrWhiteSpace(_lineSourceText))
            {
                StatusDot.Classes.Set("busy", false);
                SetStatus("未识别到文字", isWarning: true);
                return;
            }

            if (wasShowingTranslatedImg && _hasImage)
            {
                _autoRefreshTranslatedImageAfterText = true;
                _wantTranslatedImage = true;
                BeginVeilSweep("正在感知版面…");
            }

            _ = DoTranslateAsync();
        }
        catch (Exception ex)
        {
            if (!localCts.IsCancellationRequested && ReferenceEquals(localCts, _enhanceOcrCts))
            {
                StatusDot.Classes.Set("busy", false);
                SetStatus("识别失败：" + ex.Message, isWarning: true);
                AppLogger.Warn("TranslationResultWindow: 增强识别失败: " + ex.Message);
            }
        }
        finally
        {
            if (ReferenceEquals(localCts, _enhanceOcrCts))
            {
                _ocrReRunning = false;
                BtnEnhanceOcr.IsEnabled = true;
                BtnEnhanceOcr.IsChecked = _enhancedOcr;
            }
        }
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        EnsureWindowSizeWithinScreen();
        _lastNormalWidth = Math.Round(Width);
        _lastNormalHeight = Math.Round(Height);
        _windowOpened = true;
        if (_hasImage)
        {
            Dispatcher.UIThread.Post(() => FitImage(), DispatcherPriority.Loaded);
            if (!_skipAutoPreGenOnOpen && _wantTranslatedImage && _translatedAvaloniaBitmap == null)
                _ = EnsureTranslatedImageTaskAsync(interactive: true);
            else if (!_skipAutoPreGenOnOpen)
                StartPreGenerateTranslatedImageIfEligible();
        }
        UpdateStatusHint();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (_userResizedWindow && _lastNormalWidth >= MinWidth && _lastNormalHeight >= MinHeight)
        {
            AppSettings.Current.TranslationResultWindowWidth = _lastNormalWidth;
            AppSettings.Current.TranslationResultWindowHeight = _lastNormalHeight;
            _settings.TranslationResultWindowWidth = _lastNormalWidth;
            _settings.TranslationResultWindowHeight = _lastNormalHeight;
            try { AppSettings.Current.Save(); } catch { }
        }

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;

        _imgTranslateCts?.Cancel();
        _imgTranslateCts?.Dispose();
        _imgTranslateCts = null;

        _enhanceOcrCts?.Cancel();
        _enhanceOcrCts?.Dispose();
        _enhanceOcrCts = null;

        _zoomAnimTimer?.Stop();
        _zoomAnimTimer = null;

        StopVeilAndReset(commitFinalIfReady: false);
        _veilAnimTimer = null;
        _imgFadeTimer?.Stop();
        _imgFadeTimer = null;

        _editDebounceTimer?.Stop();
        _editDebounceTimer = null;

        _engineCache.Clear();

        ImgPreview.Source = null;
        _origAvaloniaBitmap?.Dispose();
        _origAvaloniaBitmap = null;
        _translatedAvaloniaBitmap?.Dispose();
        _translatedAvaloniaBitmap = null;
        _progressiveImageBitmap?.Dispose();
        _progressiveImageBitmap = null;
    }

    // ── 自适应布局与连续贴合尺寸（零硬分档） ──────────────────

    private void ApplyAdaptiveLayoutAndSize()
    {
        ImgPane.IsVisible = _hasImage;
        MainSplitter.IsVisible = _hasImage;
        TextPaneHead.IsVisible = _hasImage;
        HighlightOverlay.LinkageEnabled = CanUseLinkage;

        // 扁横条判据去 DPI 化（纯粹按宽高比）；超长竖图按适宽顶部对齐展示
        double aspect = _imgPixelH > 0 ? _imgPixelW / _imgPixelH : 1.0;
        _isWideStrip = _hasImage && aspect >= 2.2;
        _isTallImage = _hasImage && aspect <= 0.4;
        _imageOnTop = _isWideStrip || (_hasImage && Bounds.Width > 0 && Bounds.Width < 680);

        var (waW, waH) = GetActiveWorkAreaDip();
        double maxW = Math.Max(MinWidth, waW - 40);
        double maxH = Math.Max(MinHeight, waH - 40);

        if (!_hasImage)
        {
            double targetW = Math.Clamp(waW * 0.46, 720, 1040);
            double targetH = Math.Clamp(waH * 0.60, 480, 720);
            Width = Math.Round(Math.Min(targetW, maxW));
            Height = Math.Round(Math.Min(targetH, maxH));
        }
        else if (_imageOnTop)
        {
            double targetW = Math.Clamp(Math.Max(_imgPixelW + 100, waW * 0.56), 820, 1280);
            double targetH = Math.Clamp(waH * 0.66, 520, 800);
            double stripH = Math.Clamp(_imgPixelH + 84, 140, 240);
            _splitRatio = Math.Clamp(stripH / Math.Max(1, targetH - 106), 0.24, 0.48);
            Width = Math.Round(Math.Min(targetW, maxW));
            Height = Math.Round(Math.Min(targetH, maxH));
        }
        else
        {
            double targetW = Math.Clamp(waW * 0.62, 920, 1440);
            double targetH = Math.Clamp(waH * 0.72, 580, 920);
            _splitRatio = aspect < 0.85 ? 0.42 : 0.46;
            Width = Math.Round(Math.Min(targetW, maxW));
            Height = Math.Round(Math.Min(targetH, maxH));
        }

        double savedW = AppSettings.Current.TranslationResultWindowWidth;
        double savedH = AppSettings.Current.TranslationResultWindowHeight;
        if (savedW >= MinWidth && savedH >= MinHeight)
        {
            Width = Math.Round(Math.Min(savedW, maxW));
            Height = Math.Round(Math.Min(savedH, maxH));
            if (_hasImage && !_isWideStrip)
            {
                _imageOnTop = Width < 680;
                _splitRatio = _imageOnTop ? 0.36 : 0.44;
            }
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
            double r = Math.Clamp(_splitRatio, 0.20, 0.58);
            BodyGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            BodyGrid.RowDefinitions.Add(new RowDefinition(r, GridUnitType.Star));
            BodyGrid.RowDefinitions.Add(new RowDefinition(1, GridUnitType.Pixel));
            BodyGrid.RowDefinitions.Add(new RowDefinition(1.0 - r, GridUnitType.Star));
            Place(ImgPane, 0, 0);
            Place(MainSplitter, 0, 1);
            Place(TextPane, 0, 2);
            MainSplitter.Cursor = new Cursor(StandardCursorType.SizeNorthSouth);
            MainSplitter.Width = double.NaN;
            MainSplitter.Height = 9;
            MainSplitter.Margin = new Thickness(0, -4);
            MainSplitter.HorizontalAlignment = HorizontalAlignment.Stretch;
            MainSplitter.VerticalAlignment = VerticalAlignment.Center;
            MainSplitterLine.Height = 1;
            MainSplitterLine.Width = double.NaN;
            MainSplitterLine.HorizontalAlignment = HorizontalAlignment.Stretch;
            MainSplitterLine.VerticalAlignment = VerticalAlignment.Center;
            MainSplitterBar.Width = 24;
            MainSplitterBar.Height = 3;
        }
        else
        {
            double r = Math.Clamp(_splitRatio, 0.24, 0.68);
            BodyGrid.RowDefinitions.Add(new RowDefinition(GridLength.Star));
            BodyGrid.ColumnDefinitions.Add(new ColumnDefinition(r, GridUnitType.Star));
            BodyGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Pixel));
            BodyGrid.ColumnDefinitions.Add(new ColumnDefinition(1.0 - r, GridUnitType.Star));
            Place(ImgPane, 0, 0);
            Place(MainSplitter, 1, 0);
            Place(TextPane, 2, 0);
            MainSplitter.Cursor = new Cursor(StandardCursorType.SizeWestEast);
            MainSplitter.Width = 9;
            MainSplitter.Height = double.NaN;
            MainSplitter.Margin = new Thickness(-4, 0);
            MainSplitter.HorizontalAlignment = HorizontalAlignment.Center;
            MainSplitter.VerticalAlignment = VerticalAlignment.Stretch;
            MainSplitterLine.Width = 1;
            MainSplitterLine.Height = double.NaN;
            MainSplitterLine.HorizontalAlignment = HorizontalAlignment.Center;
            MainSplitterLine.VerticalAlignment = VerticalAlignment.Stretch;
            MainSplitterBar.Width = 3;
            MainSplitterBar.Height = 24;
        }
    }

    private void UpdateResponsiveLayoutForWidth()
    {
        double w = Bounds.Width;
        if (w <= 0) return;
        TxtAppTitle.IsVisible = w >= 860;

        if (_windowOpened && WindowState == WindowState.Normal && Bounds.Width >= MinWidth && Bounds.Height >= MinHeight)
        {
            double bw = Math.Round(Bounds.Width);
            double bh = Math.Round(Bounds.Height);
            if (Math.Abs(bw - _lastNormalWidth) >= 2 || Math.Abs(bh - _lastNormalHeight) >= 2)
            {
                _lastNormalWidth = bw;
                _lastNormalHeight = bh;
                _userResizedWindow = true;
            }
        }

        if (!_hasImage || _isWideStrip) return;

        // 40px 滞回防抖：窄窗 < 680 折叠为上图下文，拉宽 >= 720 恢复左图右文
        bool shouldTop = _imageOnTop ? w < 720 : w < 680;
        if (shouldTop == _imageOnTop) return;

        _imageOnTop = shouldTop;
        _splitRatio = shouldTop ? 0.36 : 0.44;
        ApplyBodyGridOrientation();
        ApplySubPaneOrientations();
        if (_imgAutoFit)
            Dispatcher.UIThread.Post(() => FitImage(), DispatcherPriority.Render);
    }

    private void ApplySubPaneOrientations()
    {
        double estTextW = _hasImage && !_imageOnTop ? Width * (1.0 - _splitRatio) : Width;
        double availW = TextContentHost.Bounds.Width > 0 ? TextContentHost.Bounds.Width : estTextW;
        bool editSideBySide = availW >= 580 || (_imageOnTop && availW >= 520) || (!_hasImage && availW >= 520);
        ApplySplitGrid(EditSplitGrid, EditSrcPane, EditDivider, EditTgtPane, editSideBySide);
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

    private (double WaW, double WaH) GetActiveWorkAreaDip()
    {
        try
        {
            Avalonia.Platform.Screen? screen = null;
            if (ScreenCaptureTool.Platform.NativeMethods.GetCursorPos(out var pt))
                screen = Screens.ScreenFromPoint(new PixelPoint(pt.X, pt.Y));
            screen ??= Screens.Primary ?? Screens.All.FirstOrDefault();
            if (screen != null)
            {
                double scale = screen.Scaling > 0 ? screen.Scaling : 1.0;
                double waW = screen.WorkingArea.Width / scale;
                double waH = screen.WorkingArea.Height / scale;
                if (waW > 0 && waH > 0)
                    return (waW, waH);
            }
        }
        catch { }
        return (1920, 1040);
    }

    private void EnsureWindowSizeWithinScreen()
    {
        try
        {
            var (waW, waH) = GetActiveWorkAreaDip();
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
        _readingBlocks.Clear();
        _readingTargetBlocks.Clear();
        _compareRows.Clear();
        _compareTargetBlocks.Clear();
        ReadingHost.Children.Clear();
        CompareHost.Children.Clear();

        // ① 译文（纯净阅读面，无厚重卡片套壳，悬停自动定位原图）
        var pairs = _units.Count > 0 && !_mergedSourceEdited
            ? _mergedSourceParas.Select((s, idx) => (Source: s, Target: idx < _mergedTargetParas.Count ? _mergedTargetParas[idx] : string.Empty)).ToList()
            : AlignParagraphs(_mergedSourceText, _mergedTargetText);
        for (int i = 0; i < pairs.Count; i++)
        {
            var block = BuildReadingBlock(i, pairs[i].Source, pairs[i].Target, out var tgtTb);
            _readingBlocks.Add(block);
            _readingTargetBlocks.Add(tgtTb);
            ReadingHost.Children.Add(block);
        }

        // ② 对照（紧凑发丝线双语清单，零白洞）
        for (int i = 0; i < _alignedLines.Count; i++)
        {
            var row = BuildCompareRow(i, _alignedLines[i], isLast: i == _alignedLines.Count - 1, out var tgtTb);
            _compareRows.Add(row);
            _compareTargetBlocks.Add(tgtTb);
            CompareHost.Children.Add(row);
        }

        ApplySubPaneOrientations();
        UpdateLabels();
        UpdateCopyButtonText();
        UpdateVisibleTextView();
        if (_hasImage)
            SyncOverlayBoxesForCurrentImageMode();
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

    private Border BuildReadingBlock(int index, string src, string tgt, out SelectableTextBlock tgtTextBlock)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var tgtTb = new SelectableTextBlock
        {
            Text = string.IsNullOrEmpty(tgt) ? "…" : tgt,
            FontSize = 15,
            LineHeight = 25,
            FontWeight = FontWeight.Normal,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 760,
            HorizontalAlignment = HorizontalAlignment.Left,
            SelectionBrush = this.TryFindResource("SctBadgeBgBrush", out var sb) ? sb as IBrush : null,
        };
        tgtTb.Bind(SelectableTextBlock.ForegroundProperty, this.GetResourceObservable("SctTextPrimaryBrush"));
        Grid.SetColumn(tgtTb, 0);
        grid.Children.Add(tgtTb);
        tgtTextBlock = tgtTb;

        var copyBtn = new Button
        {
            Classes = { "trGhost", "trBlockCopy" },
            Content = "复制",
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(12, 0, 0, 0),
        };
        ToolTip.SetTip(copyBtn, "复制本段译文");
        copyBtn.Click += (_, _) =>
        {
            string? liveTgt = index < _readingTargetBlocks.Count ? _readingTargetBlocks[index].Text : tgt;
            CopyWithStatus(liveTgt, "已复制本段译文");
        };
        Grid.SetColumn(copyBtn, 1);
        grid.Children.Add(copyBtn);

        var menu = new ContextMenu();
        var miCopyTgt = new MenuItem { Header = "复制本段译文" };
        miCopyTgt.Click += (_, _) =>
        {
            string? liveTgt = index < _readingTargetBlocks.Count ? _readingTargetBlocks[index].Text : tgt;
            CopyWithStatus(liveTgt, "已复制本段译文");
        };
        var miCopySrc = new MenuItem { Header = "复制本段原文" };
        miCopySrc.Click += (_, _) => CopyWithStatus(src, "已复制本段原文");
        var miEdit = new MenuItem { Header = "在「编辑原文」中修改" };
        miEdit.Click += (_, _) => JumpToEditAndSelect(src);
        menu.Items.Add(miCopyTgt);
        menu.Items.Add(miCopySrc);
        menu.Items.Add(new Separator());
        menu.Items.Add(miEdit);

        var block = new Border
        {
            Classes = { "trReadBlock" },
            Child = grid,
            ContextMenu = menu,
        };
        if (!_mergedSourceEdited && _hasImage && index < _paragraphGroups.Count && _paragraphGroups[index].BoxIndices.Length > 0)
            WireLinkedParagraphEvents(block, index);
        return block;
    }

    private Border BuildCompareRow(int idx, AlignedLine line, bool isLast, out SelectableTextBlock tgtTextBlock)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("28,*,Auto"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        var idxTb = new TextBlock
        {
            Text = $"{idx + 1:D2}",
            FontSize = 11,
            FontWeight = FontWeight.Medium,
            Margin = new Thickness(0, 3, 8, 0),
            VerticalAlignment = VerticalAlignment.Top,
        };
        idxTb.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("SctTextTertiaryBrush"));
        Grid.SetColumn(idxTb, 0);
        grid.Children.Add(idxTb);

        var stack = new StackPanel
        {
            Spacing = 6,
            MaxWidth = 760,
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        var srcTb = new SelectableTextBlock
        {
            Text = line.Source,
            FontSize = 12,
            LineHeight = 18,
            FontWeight = FontWeight.Normal,
            TextWrapping = TextWrapping.Wrap,
            SelectionBrush = this.TryFindResource("SctBadgeBgBrush", out var sb1) ? sb1 as IBrush : null,
        };
        srcTb.Bind(SelectableTextBlock.ForegroundProperty, this.GetResourceObservable("SctTextMutedBrush"));
        var srcQuoteBorder = new Border
        {
            BorderThickness = new Thickness(2, 0, 0, 0),
            Padding = new Thickness(8, 1, 0, 1),
            Child = srcTb,
        };
        srcQuoteBorder.Bind(Border.BorderBrushProperty, this.GetResourceObservable("SctBorderBrush"));

        var tgtTb = new SelectableTextBlock
        {
            Text = string.IsNullOrEmpty(line.Target) ? "…" : line.Target,
            FontSize = 15,
            LineHeight = 24,
            FontWeight = FontWeight.Medium,
            TextWrapping = TextWrapping.Wrap,
            SelectionBrush = this.TryFindResource("SctBadgeBgBrush", out var sb2) ? sb2 as IBrush : null,
        };
        tgtTb.Bind(SelectableTextBlock.ForegroundProperty, this.GetResourceObservable("SctTextPrimaryBrush"));
        stack.Children.Add(srcQuoteBorder);
        stack.Children.Add(tgtTb);
        Grid.SetColumn(stack, 1);
        grid.Children.Add(stack);
        tgtTextBlock = tgtTb;

        var copyBtn = new Button
        {
            Classes = { "trGhost", "trBlockCopy" },
            Content = "复制",
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(12, 0, 0, 0),
        };
        ToolTip.SetTip(copyBtn, "复制此条译文");
        copyBtn.Click += (_, _) =>
        {
            string? liveTgt = idx < _compareTargetBlocks.Count ? _compareTargetBlocks[idx].Text : line.Target;
            CopyWithStatus(liveTgt, "已复制该条译文");
        };
        Grid.SetColumn(copyBtn, 2);
        grid.Children.Add(copyBtn);

        var row = new Border
        {
            Classes = { "trCompareRow" },
            BorderThickness = isLast ? new Thickness(0) : new Thickness(0, 0, 0, 1),
            Child = grid,
            ContextMenu = BuildLineContextMenu(idx, line),
        };
        WireLinkedItemEvents(row, idx);
        return row;
    }

    private void JumpToEditAndSelect(string snippet)
    {
        _viewMode = TextViewMode.Edit;
        SyncViewModeTabs();
        SetMergedSourceTextQuiet(_mergedSourceText);
        TxtTarget.Text = _mergedTargetText;
        UpdateLinkageEnabledState();
        ApplyHighlightClasses();
        UpdateCopyButtonText();
        UpdateVisibleTextView();
        UpdateStatusHint();

        Dispatcher.UIThread.Post(() =>
        {
            TxtSource.Focus();
            if (!string.IsNullOrEmpty(snippet))
            {
                int pos = _mergedSourceText.IndexOf(snippet, StringComparison.Ordinal);
                if (pos >= 0)
                {
                    TxtSource.SelectionStart = pos;
                    TxtSource.SelectionEnd = pos + snippet.Length;
                    TxtSource.CaretIndex = pos + snippet.Length;
                }
            }
        }, DispatcherPriority.Input);
    }

    private void WireLinkedParagraphEvents(Border card, int paraIdx)
    {
        bool pressCandidate = false;
        AvaloniaPoint pressPos = default;

        card.PointerEntered += (_, _) =>
        {
            if (_viewMode != TextViewMode.Reading || !CanUseLinkage) return;
            _hoverIndex = paraIdx;
            HighlightOverlay.SetHoverIndices(GetActiveBoxIndicesForParagraph(paraIdx));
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
            if (_viewMode != TextViewMode.Reading || !CanUseLinkage) return;
            _selectedIndex = _selectedIndex == paraIdx ? -1 : paraIdx;
            var boxes = _selectedIndex >= 0 ? GetActiveBoxIndicesForParagraph(paraIdx) : null;
            HighlightOverlay.SetSelectedIndices(boxes);
            if (boxes is { Length: > 0 }) ScrollImageToBoxes(boxes);
            ApplyHighlightClasses();
        }, RoutingStrategies.Bubble, true);
    }

    private ContextMenu BuildLineContextMenu(int idx, AlignedLine line)
    {
        var menu = new ContextMenu();
        var copyTgt = new MenuItem { Header = "复制译文" };
        copyTgt.Click += (_, _) =>
        {
            string? liveTgt = idx < _compareTargetBlocks.Count ? _compareTargetBlocks[idx].Text : line.Target;
            CopyWithStatus(liveTgt, "已复制该条译文");
        };
        var copySrc = new MenuItem { Header = "复制原文" };
        copySrc.Click += (_, _) => CopyWithStatus(line.Source, "已复制该条原文");
        var copyBoth = new MenuItem { Header = "复制双语" };
        copyBoth.Click += (_, _) =>
        {
            string? liveTgt = idx < _compareTargetBlocks.Count ? _compareTargetBlocks[idx].Text : line.Target;
            CopyWithStatus($"{line.Source}\n{liveTgt}", "已复制该组双语");
        };
        var editItem = new MenuItem { Header = "在「编辑原文」中修改" };
        editItem.Click += (_, _) => JumpToEditAndSelect(line.Source);
        menu.Items.Add(copyTgt);
        menu.Items.Add(copySrc);
        menu.Items.Add(copyBoth);
        menu.Items.Add(new Separator());
        menu.Items.Add(editItem);
        return menu;
    }

    private void WireLinkedItemEvents(Border item, int lineIdx)
    {
        bool pressCandidate = false;
        AvaloniaPoint pressPos = default;

        item.PointerEntered += (_, _) =>
        {
            if (_viewMode != TextViewMode.Compare || !CanUseLinkage) return;
            _hoverIndex = lineIdx;
            var boxes = GetActiveBoxIndicesForUnit(lineIdx);
            HighlightOverlay.SetHoverIndices(boxes.Length > 0 ? boxes : null);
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
        item.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(item).Properties.IsLeftButtonPressed) return;
            if (e.Source is Button) return;
            pressCandidate = true;
            pressPos = e.GetPosition(item);
        }, RoutingStrategies.Bubble, true);
        item.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (!pressCandidate) return;
            pressCandidate = false;
            var pos = e.GetPosition(item);
            if (Math.Abs(pos.X - pressPos.X) > 5.0 || Math.Abs(pos.Y - pressPos.Y) > 5.0) return;
            if (e.Source is Button) return;
            if (_viewMode != TextViewMode.Compare || !CanUseLinkage) return;
            _selectedIndex = _selectedIndex == lineIdx ? -1 : lineIdx;
            var boxes = _selectedIndex >= 0 ? GetActiveBoxIndicesForUnit(lineIdx) : Array.Empty<int>();
            if (boxes.Length > 0)
            {
                HighlightOverlay.SetSelectedIndices(boxes);
                ScrollImageToBoxes(boxes);
            }
            else
            {
                HighlightOverlay.SetSelectedIndices(null);
            }
            ApplyHighlightClasses();
        }, RoutingStrategies.Bubble, true);
    }

    private IReadOnlyList<OcrResultBox> GetActiveOverlayBoxes()
        => _showingTranslatedImage && _translatedOverlayBoxes.Count > 0 ? _translatedOverlayBoxes : _overlayBoxes;

    private int[] GetActiveBoxIndicesForParagraph(int paraIdx)
    {
        if (paraIdx < 0 || paraIdx >= _paragraphGroups.Count) return Array.Empty<int>();
        if (_showingTranslatedImage && _translatedOverlayBoxes.Count > 0
            && _paraTranslatedBoxIndices.TryGetValue(paraIdx, out var tBoxes) && tBoxes.Length > 0)
            return tBoxes;
        return _paragraphGroups[paraIdx].BoxIndices;
    }

    private int[] GetActiveBoxIndicesForUnit(int unitIdx)
    {
        if (unitIdx < 0 || unitIdx >= _alignedLines.Count) return Array.Empty<int>();
        if (_showingTranslatedImage && _translatedOverlayBoxes.Count > 0
            && _unitTranslatedBoxIndices.TryGetValue(unitIdx, out var tBoxes) && tBoxes.Length > 0)
            return tBoxes;
        return _alignedLines[unitIdx].OcrBoxIndices;
    }

    private void RebuildTranslatedOverlayMapping()
    {
        _translatedOverlayBoxes.Clear();
        _paraTranslatedBoxIndices.Clear();
        _unitTranslatedBoxIndices.Clear();

        if (_translatedBlocks == null || _translatedBlocks.Count == 0)
            return;

        static OcrResultBox MakeBox(RectangleF r, string text, int idx, PointF[]? poly) => new()
        {
            Text = text,
            Bounds = poly is { Length: >= 3 } ? OrientedGeometry.PolygonBounds(poly) : r,
            Score = 1.0f,
            LineIndex = idx,
            Polygon = poly is { Length: >= 3 }
                ? poly
                : new[]
                {
                    new PointF(r.Left, r.Top),
                    new PointF(r.Right, r.Top),
                    new PointF(r.Right, r.Bottom),
                    new PointF(r.Left, r.Bottom),
                },
        };

        var blockLineOffsets = new Dictionary<int, (int Start, int Count)>();
        for (int bi = 0; bi < _translatedBlocks.Count; bi++)
        {
            var tb = _translatedBlocks[bi];
            int start = _translatedOverlayBoxes.Count;
            var rects = tb.LineRects is { Length: > 0 } ? tb.LineRects : new[] { tb.Bounds };
            for (int k = 0; k < rects.Length; k++)
            {
                PointF[]? poly = tb.LinePolygons != null && k < tb.LinePolygons.Length
                    ? tb.LinePolygons[k]
                    : (rects.Length == 1 && tb.BoundsPolygon is { Length: >= 3 } ? tb.BoundsPolygon : null);
                _translatedOverlayBoxes.Add(MakeBox(rects[k], tb.RenderedText, _translatedOverlayBoxes.Count, poly));
            }
            blockLineOffsets[bi] = (start, rects.Length);
        }

        for (int pIdx = 0; pIdx < _paragraphGroups.Count; pIdx++)
        {
            var srcSet = new HashSet<int>(_paragraphGroups[pIdx].BoxIndices);
            var matchedLines = new List<int>();

            for (int bi = 0; bi < _translatedBlocks.Count; bi++)
            {
                var tb = _translatedBlocks[bi];
                if (tb.SourceLineIndices.Any(idx => srcSet.Contains(idx)) && blockLineOffsets.TryGetValue(bi, out var span))
                {
                    for (int k = 0; k < span.Count; k++)
                        matchedLines.Add(span.Start + k);
                }
            }

            if (matchedLines.Count > 0)
            {
                matchedLines.Sort();
                _paraTranslatedBoxIndices[pIdx] = matchedLines.ToArray();
            }
        }

        // 建立「语义单元 ↔ 所有相交翻译块」双向映射，避免单单元跨多块时只高亮最大重叠块而漏框
        var unitBlocks = new List<int>[_alignedLines.Count];
        var blockUnits = new Dictionary<int, List<int>>();
        for (int uIdx = 0; uIdx < _alignedLines.Count; uIdx++)
        {
            var uSet = new HashSet<int>(_alignedLines[uIdx].OcrBoxIndices);
            var hitBlocks = new List<int>();
            for (int bi = 0; bi < _translatedBlocks.Count; bi++)
            {
                if (_translatedBlocks[bi].SourceLineIndices.Any(idx => uSet.Contains(idx)))
                {
                    hitBlocks.Add(bi);
                    if (!blockUnits.TryGetValue(bi, out var list))
                    {
                        list = new List<int>();
                        blockUnits[bi] = list;
                    }
                    list.Add(uIdx);
                }
            }
            unitBlocks[uIdx] = hitBlocks;
        }

        for (int uIdx = 0; uIdx < _alignedLines.Count; uIdx++)
        {
            var mappedSet = new SortedSet<int>();
            foreach (int bi in unitBlocks[uIdx])
            {
                if (!blockLineOffsets.TryGetValue(bi, out var bSpan) || bSpan.Count <= 0)
                    continue;

                var members = blockUnits[bi];
                if (members.Count <= 1)
                {
                    for (int k = 0; k < bSpan.Count; k++)
                        mappedSet.Add(bSpan.Start + k);
                }
                else
                {
                    int totalLen = Math.Max(1, members.Sum(idx => Math.Max(1, _alignedLines[idx].Target.Length)));
                    int acc = 0;
                    foreach (int mIdx in members)
                    {
                        int len = Math.Max(1, _alignedLines[mIdx].Target.Length);
                        double f0 = acc / (double)totalLen;
                        double f1 = (acc + len) / (double)totalLen;
                        acc += len;
                        if (mIdx != uIdx) continue;

                        int l0 = Math.Clamp((int)Math.Floor(f0 * bSpan.Count), 0, bSpan.Count - 1);
                        int l1 = Math.Clamp((int)Math.Ceiling(f1 * bSpan.Count) - 1, l0, bSpan.Count - 1);
                        for (int k = l0; k <= l1; k++)
                            mappedSet.Add(bSpan.Start + k);
                        break;
                    }
                }
            }

            if (mappedSet.Count > 0)
            {
                _unitTranslatedBoxIndices[uIdx] = mappedSet.ToArray();
            }
            else if (_paraTranslatedBoxIndices.TryGetValue(_alignedLines[uIdx].ParagraphIndex, out var pFallback))
            {
                _unitTranslatedBoxIndices[uIdx] = pFallback;
            }
        }
    }

    private void SyncOverlayBoxesForCurrentImageMode()
    {
        bool groupAsParagraph = _viewMode == TextViewMode.Reading;
        HighlightOverlay.MergeMultiBoxAsGroupFrame = groupAsParagraph;
        var activeBoxes = GetActiveOverlayBoxes();
        HighlightOverlay.SetBoxes(activeBoxes.Count > 0 ? activeBoxes : null);
        HighlightOverlay.Scale = 1.0;
        HighlightOverlay.LinkageEnabled = CanUseLinkage;
        HighlightOverlay.IsVisible = true;

        if (_selectedIndex >= 0)
        {
            var sel = groupAsParagraph ? GetActiveBoxIndicesForParagraph(_selectedIndex) : GetActiveBoxIndicesForUnit(_selectedIndex);
            HighlightOverlay.SetSelectedIndices(sel.Length > 0 ? sel : null);
        }
        if (_hoverIndex >= 0)
        {
            var hov = groupAsParagraph ? GetActiveBoxIndicesForParagraph(_hoverIndex) : GetActiveBoxIndicesForUnit(_hoverIndex);
            HighlightOverlay.SetHoverIndices(hov.Length > 0 ? hov : null);
        }
    }

    private void ScrollImageToBoxes(int[] boxIndices)
    {
        var activeBoxes = GetActiveOverlayBoxes();
        if (!_hasImage || boxIndices == null || boxIndices.Length == 0 || activeBoxes.Count == 0) return;
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        bool any = false;
        foreach (int bIdx in boxIndices)
        {
            if (bIdx < 0 || bIdx >= activeBoxes.Count) continue;
            var b = activeBoxes[bIdx].Bounds;
            minX = Math.Min(minX, b.Left);
            minY = Math.Min(minY, b.Top);
            maxX = Math.Max(maxX, b.Right);
            maxY = Math.Max(maxY, b.Bottom);
            any = true;
        }
        if (!any) return;

        double vpW = ImgCanvasHost.Bounds.Width;
        double vpH = ImgCanvasHost.Bounds.Height;
        if (vpW <= 10 || vpH <= 10) return;

        double cx = (minX + maxX) * 0.5;
        double cy = (minY + maxY) * 0.5;
        double screenX = cx * _imgScale + _imgPanX;
        double screenY = cy * _imgScale + _imgPanY;
        if (screenX >= 16 && screenX <= vpW - 16 && screenY >= 16 && screenY <= vpH - 16)
            return;

        _zoomAnimTimer?.Stop();
        _imgPanX = vpW * 0.5 - cx * _imgScale;
        _imgPanY = vpH * 0.5 - cy * _imgScale;
        ClampPan(_imgScale, ref _imgPanX, ref _imgPanY);
        ApplyImgTransform();
    }

    private void ApplyHighlightClasses()
    {
        bool paraHighlight = _viewMode == TextViewMode.Reading && CanUseLinkage;
        bool lineHighlight = _viewMode == TextViewMode.Compare && CanUseLinkage;
        for (int i = 0; i < _readingBlocks.Count; i++)
        {
            _readingBlocks[i].Classes.Set("linked", paraHighlight && i == _hoverIndex);
            _readingBlocks[i].Classes.Set("selected", paraHighlight && i == _selectedIndex);
        }
        for (int i = 0; i < _compareRows.Count; i++)
        {
            _compareRows[i].Classes.Set("linked", lineHighlight && i == _hoverIndex);
            _compareRows[i].Classes.Set("selected", lineHighlight && i == _selectedIndex);
        }
    }

    private void OnOverlayBoxHoverChanged(int boxIdx)
    {
        if (!CanUseLinkage) return;
        if (_viewMode == TextViewMode.Reading)
        {
            int pIdx = FindParagraphIndexByActiveBox(boxIdx);
            _hoverIndex = pIdx;
            HighlightOverlay.SetHoverIndices(pIdx >= 0 ? GetActiveBoxIndicesForParagraph(pIdx) : null);
            ApplyHighlightClasses();
            return;
        }
        if (_viewMode == TextViewMode.Compare)
        {
            _hoverIndex = FindUnitIndexByActiveBox(boxIdx);
            HighlightOverlay.SetHoverIndices(_hoverIndex >= 0 ? GetActiveBoxIndicesForUnit(_hoverIndex) : null);
            ApplyHighlightClasses();
        }
    }

    private void OnOverlayBoxClicked(int boxIdx)
    {
        if (!CanUseLinkage) return;
        if (_viewMode == TextViewMode.Reading)
        {
            int pIdx = FindParagraphIndexByActiveBox(boxIdx);
            if (pIdx < 0) return;
            _selectedIndex = pIdx;
            HighlightOverlay.SetSelectedIndices(GetActiveBoxIndicesForParagraph(pIdx));
            ApplyHighlightClasses();
            ScrollLineIntoView(pIdx);
            return;
        }
        if (_viewMode == TextViewMode.Compare)
        {
            int lineIdx = FindUnitIndexByActiveBox(boxIdx);
            if (lineIdx < 0) return;
            _selectedIndex = lineIdx;
            HighlightOverlay.SetSelectedIndices(GetActiveBoxIndicesForUnit(lineIdx));
            ApplyHighlightClasses();
            ScrollLineIntoView(lineIdx);
        }
    }

    private int FindParagraphIndexByActiveBox(int boxIdx)
    {
        if (boxIdx < 0) return -1;
        for (int pIdx = 0; pIdx < _paragraphGroups.Count; pIdx++)
        {
            if (Array.IndexOf(GetActiveBoxIndicesForParagraph(pIdx), boxIdx) >= 0)
                return pIdx;
        }
        return -1;
    }

    private int FindUnitIndexByActiveBox(int boxIdx)
    {
        if (boxIdx < 0) return -1;
        for (int uIdx = 0; uIdx < _alignedLines.Count; uIdx++)
        {
            if (Array.IndexOf(GetActiveBoxIndicesForUnit(uIdx), boxIdx) >= 0)
                return uIdx;
        }
        return -1;
    }

    private void ScrollLineIntoView(int lineIdx)
    {
        if (_viewMode == TextViewMode.Reading && lineIdx >= 0 && lineIdx < _readingBlocks.Count)
            _readingBlocks[lineIdx].BringIntoView();
        else if (_viewMode == TextViewMode.Compare && lineIdx >= 0 && lineIdx < _compareRows.Count)
            _compareRows[lineIdx].BringIntoView();
    }

    private void OnTextContentHostSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        ApplySubPaneOrientations();
    }

    private void UpdateVisibleTextView()
    {
        string activeSrc = ActiveSourceText;
        bool empty = string.IsNullOrWhiteSpace(activeSrc);
        bool showSkeleton = _loading && !empty && !HasAnyVisibleTranslation() && _viewMode != TextViewMode.Edit;

        EmptyPanel.IsVisible = empty && _viewMode != TextViewMode.Edit;
        SkeletonPanel.IsVisible = showSkeleton;
        ReadingScroll.IsVisible = !empty && !showSkeleton && _viewMode == TextViewMode.Reading;
        CompareScroll.IsVisible = !empty && !showSkeleton && _viewMode == TextViewMode.Compare;
        EditSplitGrid.IsVisible = _viewMode == TextViewMode.Edit;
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
        HighlightOverlay.LinkageEnabled = canLink;
        if (!canLink)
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
        InpaintIdleUnloadMinutes = _config.InpaintIdleUnloadMinutes,
        AiProtocol = _config.AiProtocol,
        AiBaseUrl = _config.AiBaseUrl,
        AiApiKey = _config.AiApiKey,
        AiModel = _config.AiModel,
        AiConfigName = _config.AiConfigName,
        AiDisableThinking = _config.AiDisableThinking,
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
            TranslationProvider.Ai => true,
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

    private void InvalidateTranslatedImageCache(bool preserveTranslatedTab = false)
    {
        _imgTranslateCts?.Cancel();
        _imgTranslateCts?.Dispose();
        _imgTranslateCts = null;
        _imgTranslateTask = null;
        _translatedImagePng = null;
        _translatedBlocks = Array.Empty<RenderedTextBlockRect>();
        _translatedOverlayBoxes.Clear();
        _paraTranslatedBoxIndices.Clear();
        _unitTranslatedBoxIndices.Clear();
        if (ReferenceEquals(ImgPreview.Source, _progressiveImageBitmap))
            ImgPreview.Source = _origAvaloniaBitmap;
        if (ReferenceEquals(ImgRevealOverlay.Source, _progressiveImageBitmap))
            ImgRevealOverlay.Source = null;
        if (ReferenceEquals(_crossfadeTarget, _progressiveImageBitmap))
        {
            _imgFadeTimer?.Stop();
            _crossfadeTarget = null;
        }
        _progressiveImageBitmap?.Dispose();
        _progressiveImageBitmap = null;
        _translatedAvaloniaBitmap?.Dispose();
        _translatedAvaloniaBitmap = null;
        TxtImgHeaderHint.IsVisible = false;
        if (preserveTranslatedTab)
        {
            _showingTranslatedImage = false;
            _wantTranslatedImage = true;
            ImgPreview.Source = _origAvaloniaBitmap;
            BeginVeilSweep("正在感知版面…");
            SyncOverlayBoxesForCurrentImageMode();
        }
        else
        {
            StopVeilAndReset(commitFinalIfReady: false);
            if (_showingTranslatedImage)
            {
                _wantTranslatedImage = false;
                RevertImgModeToOriginal();
            }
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
            StopVeilAndReset(commitFinalIfReady: false);
            _imgFadeTimer?.Stop();
            _crossfadeTarget = null;
            ImgPreview.Source = _origAvaloniaBitmap;
            SyncOverlayBoxesForCurrentImageMode();
            return;
        }

        _wantTranslatedImage = true;
        if (_translatedAvaloniaBitmap != null)
        {
            _showingTranslatedImage = true;
            StopVeilAndReset(commitFinalIfReady: false);
            StartImageCrossfade(_translatedAvaloniaBitmap, 180.0, commitToPreview: true);
            SyncOverlayBoxesForCurrentImageMode();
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
                StopVeilAndReset(commitFinalIfReady: false);
                ImgPreview.Source = _translatedAvaloniaBitmap;
                SyncOverlayBoxesForCurrentImageMode();
            }
            return Task.CompletedTask;
        }

        if (_imgTranslateTask != null && !_imgTranslateTask.IsCompleted)
        {
            if (interactive)
            {
                _wantTranslatedImage = true;
                BeginVeilSweep("正在翻译…");
                TxtImgHeaderHint.IsVisible = false;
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
        string cacheEngineKey = GetEngineKey(activeCfg);
        string cacheSrcLang = _currentSourceLang;
        string cacheTgtLang = _currentTargetLang;
        byte[] png = _sourceImagePng;
        var precomputedOcr = _ocrLines;

        if (interactive)
        {
            _wantTranslatedImage = true;
            BeginVeilSweep("正在感知版面…");
            TxtImgHeaderHint.IsVisible = false;
        }
        else
        {
            TxtImgHeaderHint.Text = "· 翻译图准备中…";
            TxtImgHeaderHint.IsVisible = true;
        }

        _imgTranslateTask = RunTranslateImageInternalAsync(activeCfg, cacheEngineKey, cacheSrcLang, cacheTgtLang, png, precomputedOcr, localCts, ct);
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
        string cacheEngineKey,
        string cacheSrcLang,
        string cacheTgtLang,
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
                new TranslationService(activeCfg), png, null, null, ct, precomputedOcr, cachedTranslations, cachedParagraphs,
                onProgressiveFrame: frame => ApplyProgressiveImageFrame(frame, localCts));
            if (ct.IsCancellationRequested || !ReferenceEquals(localCts, _imgTranslateCts)) return;

            if (res.Success && res.ImageBytes is { Length: > 0 } bytes)
            {
                _translatedImagePng = bytes;
                _translatedBlocks = res.RenderedBlocks ?? Array.Empty<RenderedTextBlockRect>();
                UpdateEngineCacheImage(cacheEngineKey, cacheSrcLang, cacheTgtLang, bytes, _translatedBlocks);
                RebuildTranslatedOverlayMapping();
                using var ms = new MemoryStream(bytes);
                _translatedAvaloniaBitmap?.Dispose();
                _translatedAvaloniaBitmap = new AvaloniaBitmap(ms);
                TxtImgHeaderHint.IsVisible = false;
                if (_wantTranslatedImage)
                {
                    SetStatus($"翻译图已生成 · {res.ElapsedMs / 1000.0:F1}s");
                    if (_veilActive)
                    {
                        FinishVeilWithFinalBitmap(_translatedAvaloniaBitmap);
                    }
                    else
                    {
                        _showingTranslatedImage = true;
                        StartImageCrossfade(_translatedAvaloniaBitmap, 240.0, commitToPreview: true);
                        SyncOverlayBoxesForCurrentImageMode();
                    }
                }
                else
                {
                    if (ReferenceEquals(ImgPreview.Source, _progressiveImageBitmap))
                        ImgPreview.Source = _origAvaloniaBitmap;
                    if (ReferenceEquals(ImgRevealOverlay.Source, _progressiveImageBitmap))
                        ImgRevealOverlay.Source = null;
                    if (ReferenceEquals(_crossfadeTarget, _progressiveImageBitmap))
                    {
                        _imgFadeTimer?.Stop();
                        _crossfadeTarget = null;
                    }
                    _progressiveImageBitmap?.Dispose();
                    _progressiveImageBitmap = null;
                }
            }
            else if (_wantTranslatedImage)
            {
                SetStatus($"生成翻译图失败：{res.UserMessage}", isWarning: true);
                StopVeilAndReset(commitFinalIfReady: false);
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
            {
                StopVeilAndReset(commitFinalIfReady: false);
                RevertImgModeToOriginal();
            }
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(localCts, _imgTranslateCts)) return;
            if (_wantTranslatedImage)
            {
                SetStatus($"生成翻译图失败：{ex.Message}", isWarning: true);
                StopVeilAndReset(commitFinalIfReady: false);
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
                if (!_veilFinishing)
                    StopVeilAndReset(commitFinalIfReady: false);
                TxtImgHeaderHint.IsVisible = false;
            }
        }
    }

    private unsafe void ApplyProgressiveImageFrame(ProgressiveImageFrame frame, CancellationTokenSource localCts)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(localCts, _imgTranslateCts) || localCts.IsCancellationRequested) return;
            if (!_hasImage || frame.Width <= 0 || frame.Height <= 0) return;
            if (_veilFinishing) return;

            if (_progressiveImageBitmap == null
                || _progressiveImageBitmap.PixelSize.Width != frame.Width
                || _progressiveImageBitmap.PixelSize.Height != frame.Height)
            {
                if (ReferenceEquals(ImgPreview.Source, _progressiveImageBitmap))
                    ImgPreview.Source = _origAvaloniaBitmap;
                if (ReferenceEquals(ImgRevealOverlay.Source, _progressiveImageBitmap))
                    ImgRevealOverlay.Source = null;
                if (ReferenceEquals(_crossfadeTarget, _progressiveImageBitmap))
                {
                    _imgFadeTimer?.Stop();
                    _crossfadeTarget = null;
                }
                _progressiveImageBitmap?.Dispose();
                _progressiveImageBitmap = new Avalonia.Media.Imaging.WriteableBitmap(
                    new PixelSize(frame.Width, frame.Height),
                    new Avalonia.Vector(96, 96),
                    Avalonia.Platform.PixelFormat.Bgra8888,
                    Avalonia.Platform.AlphaFormat.Premul);
            }

            using (var fb = _progressiveImageBitmap.Lock())
            {
                int copyBytes = Math.Min(frame.RowBytes, fb.RowBytes);
                int rows = Math.Min(frame.Height, fb.Size.Height);
                byte* dstBase = (byte*)fb.Address;
                fixed (byte* srcBase = frame.Bgra32Premul)
                {
                    for (int y = 0; y < rows; y++)
                    {
                        Buffer.MemoryCopy(
                            srcBase + (long)y * frame.RowBytes,
                            dstBase + (long)y * fb.RowBytes,
                            fb.RowBytes,
                            copyBytes);
                    }
                }
            }

            if (_wantTranslatedImage)
            {
                TxtImgHeaderHint.IsVisible = false;
                if (!_veilActive)
                    BeginVeilSweep("正在翻译…");

                if (!_veilHasProgressive)
                {
                    _veilHasProgressive = true;
                    StartImageCrossfade(_progressiveImageBitmap, 200.0, commitToPreview: true);
                }
                else
                {
                    if (ReferenceEquals(ImgPreview.Source, _progressiveImageBitmap))
                        ImgPreview.InvalidateVisual();
                    if (ReferenceEquals(ImgRevealOverlay.Source, _progressiveImageBitmap))
                        ImgRevealOverlay.InvalidateVisual();
                }

                double ratio = frame.TotalBlockCount > 0
                    ? Math.Clamp((double)frame.TranslatedBlockCount / frame.TotalBlockCount, 0.0, 1.0)
                    : 0.5;
                _veilDoneRatio = frame.IsRefinedBase ? 1.0 : ratio;
                _veilTargetHeadProgress = frame.IsRefinedBase ? 0.94 : (0.18 + ratio * 0.72);
                TxtImgPillStatus.Text = frame.TranslatedBlockCount < frame.TotalBlockCount
                    ? $"正在翻译 · {frame.TranslatedBlockCount}/{frame.TotalBlockCount}"
                    : (!frame.IsRefinedBase ? "背景精修中…" : "即将完成…");
                ImgStatusPill.IsVisible = true;
            }
        });
    }

    private void BeginVeilSweep(string pillText)
    {
        if (!_hasImage || !_wantTranslatedImage) return;
        _imgFadeTimer?.Stop();
        _crossfadeTarget = null;
        ImgRevealOverlay.Source = null;
        ImgRevealOverlay.Opacity = 1.0;
        ImgRevealOverlay.IsVisible = false;

        if (!ReferenceEquals(ImgPreview.Source, _origAvaloniaBitmap))
            ImgPreview.Source = _origAvaloniaBitmap;

        _veilActive = true;
        _veilFinishing = false;
        _veilHasProgressive = false;
        _veilSweepProgress = 0.0;
        _veilDoneRatio = 0.0;
        _veilFinishProgress = 0.0;
        _veilHeadProgress = 0.0;
        _veilTargetHeadProgress = 0.16;
        _veilLastTickMs = Environment.TickCount64;

        TranslationVeilOverlay.SetSourceBoxes(_overlayBoxes);
        TranslationVeilOverlay.IsVisible = true;
        TranslationVeilOverlay.Update(
            active: true,
            sweepProgress: 0.0,
            pulsePhase: _veilPulsePhase,
            doneRatio: 0.0,
            isFinishing: false,
            finishProgress: 0.0,
            viewScale: _imgScale);

        ImgPaperFrame.Classes.Set("translating", true);
        ImgHeadProgressTrack.IsVisible = true;
        TxtImgPillStatus.Text = pillText;
        ImgStatusPill.IsVisible = true;

        if (_veilAnimTimer == null)
        {
            _veilAnimTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _veilAnimTimer.Tick += OnVeilAnimTick;
        }
        if (!_veilAnimTimer.IsEnabled)
            _veilAnimTimer.Start();
    }

    private void FinishVeilWithFinalBitmap(AvaloniaBitmap finalBitmap)
    {
        _veilActive = true;
        _veilFinishing = true;
        _veilFinishProgress = 0.0;
        _veilDoneRatio = 1.0;
        _veilTargetHeadProgress = 1.0;
        _veilLastTickMs = Environment.TickCount64;
        TxtImgPillStatus.Text = "背景精修融合…";
        ImgStatusPill.IsVisible = true;

        // 280ms 纯 GPU 透明度交叉溶解最终精修图（完成瞬间提交主图并安全销毁渐进位图）
        StartImageCrossfade(finalBitmap, 280.0, commitToPreview: true);

        if (_veilAnimTimer == null)
        {
            _veilAnimTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _veilAnimTimer.Tick += OnVeilAnimTick;
        }
        if (!_veilAnimTimer.IsEnabled)
            _veilAnimTimer.Start();
    }

    private void StopVeilAndReset(bool commitFinalIfReady = false)
    {
        _veilAnimTimer?.Stop();
        _veilActive = false;
        _veilFinishing = false;
        _veilHasProgressive = false;

        _imgFadeTimer?.Stop();
        _crossfadeTarget = null;
        ImgRevealOverlay.Source = null;
        ImgRevealOverlay.Opacity = 1.0;
        ImgRevealOverlay.IsVisible = false;

        TranslationVeilOverlay.Update(
            active: false,
            sweepProgress: 0.0,
            pulsePhase: 0.0,
            doneRatio: 0.0,
            isFinishing: false,
            finishProgress: 0.0,
            viewScale: _imgScale);
        TranslationVeilOverlay.IsVisible = false;

        ImgPaperFrame.Classes.Set("translating", false);
        ImgHeadProgressTrack.IsVisible = false;
        ImgHeadProgressFill.Width = 0;
        ImgStatusPill.IsVisible = false;

        if (commitFinalIfReady && _wantTranslatedImage && _translatedAvaloniaBitmap != null)
        {
            ImgPreview.Source = _translatedAvaloniaBitmap;
            _showingTranslatedImage = true;
            SyncOverlayBoxesForCurrentImageMode();
        }

        DisposeProgressiveBitmapIfUnused();
    }

    private void DisposeProgressiveBitmapIfUnused()
    {
        if (_progressiveImageBitmap != null
            && !ReferenceEquals(ImgPreview.Source, _progressiveImageBitmap)
            && !ReferenceEquals(ImgRevealOverlay.Source, _progressiveImageBitmap)
            && !ReferenceEquals(_crossfadeTarget, _progressiveImageBitmap))
        {
            _progressiveImageBitmap.Dispose();
            _progressiveImageBitmap = null;
        }
    }

    private void OnVeilAnimTick(object? sender, EventArgs e)
    {
        if (!_veilActive)
        {
            _veilAnimTimer?.Stop();
            return;
        }

        long now = Environment.TickCount64;
        double dt = Math.Clamp((double)(now - _veilLastTickMs), 4.0, 50.0);
        _veilLastTickMs = now;

        _veilPulsePhase += dt * 0.0032;
        ImgPillDot.Opacity = 0.58 + 0.42 * (0.5 + 0.5 * Math.Sin(_veilPulsePhase * 1.3));

        // 顶部 2px 进度条平滑推进
        double headLerp = 1.0 - Math.Exp(-dt * 0.009);
        _veilHeadProgress += (_veilTargetHeadProgress - _veilHeadProgress) * headLerp;
        double trackW = ImgHeadProgressTrack.Bounds.Width;
        if (trackW > 0)
            ImgHeadProgressFill.Width = Math.Clamp(_veilHeadProgress, 0.0, 1.0) * trackW;

        if (_veilFinishing)
        {
            // 单次 520ms 柔和收尾光带，结束后安静退场
            _veilFinishProgress = Math.Min(1.0, _veilFinishProgress + dt / 520.0);
        }
        else
        {
            // 恒速 2.1s 循环扫光：绝不因模型推理快慢而卡停
            _veilSweepProgress = (_veilSweepProgress + dt / 2100.0) % 1.0;
        }

        TranslationVeilOverlay.Update(
            active: true,
            sweepProgress: _veilSweepProgress,
            pulsePhase: _veilPulsePhase,
            doneRatio: _veilDoneRatio,
            isFinishing: _veilFinishing,
            finishProgress: _veilFinishProgress,
            viewScale: _imgScale);

        if (_veilFinishing && _veilFinishProgress >= 1.0)
        {
            StopVeilAndReset(commitFinalIfReady: true);
        }
    }

    private void StartImageCrossfade(Avalonia.Media.Imaging.Bitmap targetBitmap, double durationMs, bool commitToPreview)
    {
        _imgFadeTimer?.Stop();
        _crossfadeTarget = targetBitmap;
        _crossfadeDurationMs = Math.Max(80.0, durationMs);
        _crossfadeCommitToPreview = commitToPreview;
        _crossfadeStartMs = Environment.TickCount64;

        ImgRevealOverlay.Source = targetBitmap;
        ImgRevealOverlay.Opacity = 0.0;
        ImgRevealOverlay.IsVisible = true;

        if (_imgFadeTimer == null)
        {
            _imgFadeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _imgFadeTimer.Tick += (_, _) =>
            {
                var target = _crossfadeTarget;
                if (target == null)
                {
                    _imgFadeTimer?.Stop();
                    return;
                }

                double t = Math.Clamp((Environment.TickCount64 - _crossfadeStartMs) / _crossfadeDurationMs, 0.0, 1.0);
                // ease-out cubic
                double eased = 1.0 - Math.Pow(1.0 - t, 3.0);
                ImgRevealOverlay.Opacity = eased;

                if (t >= 1.0)
                {
                    _imgFadeTimer?.Stop();
                    _crossfadeTarget = null;
                    if (_crossfadeCommitToPreview && _wantTranslatedImage)
                    {
                        ImgPreview.Source = target;
                        if (ReferenceEquals(target, _translatedAvaloniaBitmap))
                        {
                            _showingTranslatedImage = true;
                            SyncOverlayBoxesForCurrentImageMode();
                        }
                    }
                    ImgRevealOverlay.Source = null;
                    ImgRevealOverlay.Opacity = 1.0;
                    ImgRevealOverlay.IsVisible = false;
                    DisposeProgressiveBitmapIfUnused();
                }
            };
        }
        _imgFadeTimer.Start();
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
        SyncOverlayBoxesForCurrentImageMode();
    }

    private bool _suppressImgEvents;

    private double ComputeFitScale()
    {
        if (!_hasImage || _imgPixelW <= 0 || _imgPixelH <= 0) return 1.0;
        double estW = _imageOnTop ? Width : Width * _splitRatio;
        double estH = _imageOnTop ? Height * _splitRatio : Height - 108;
        double vw = ImgCanvasHost.Bounds.Width > 40 ? ImgCanvasHost.Bounds.Width - 42 : Math.Max(120, estW - 42);
        double vh = ImgCanvasHost.Bounds.Height > 40 ? ImgCanvasHost.Bounds.Height - 42 : Math.Max(120, estH - 108);
        if (vw <= 10 || vh <= 10) return 1.0;

        // 超长竖图按适宽顶部对齐展示，普通图适应整图；自动适应上限锁定 1.0（只缩小不模糊放大）
        double fit = _isTallImage
            ? vw / _imgPixelW
            : Math.Min(vw / _imgPixelW, vh / _imgPixelH);
        return Math.Clamp(Math.Min(fit, 1.0), MinZoom, 1.0);
    }

    private void ClampPan(double scale, ref double panX, ref double panY)
    {
        if (!_hasImage) return;
        const double pad = 20.0;
        double vpW = ImgCanvasHost.Bounds.Width;
        double vpH = ImgCanvasHost.Bounds.Height;
        if (vpW <= 1 || vpH <= 1) return;

        double sw = _imgPixelW * scale;
        double sh = _imgPixelH * scale;
        panX = sw + pad * 2 <= vpW
            ? (vpW - sw) * 0.5
            : Math.Clamp(panX, vpW - sw - pad, pad);
        panY = sh + pad * 2 <= vpH
            ? (vpH - sh) * 0.5
            : Math.Clamp(panY, vpH - sh - pad, pad);
    }

    private void ApplyImgTransform()
    {
        if (!_hasImage) return;
        _imgTransform.Matrix = new Avalonia.Matrix(_imgScale, 0, 0, _imgScale, _imgPanX, _imgPanY);
        if (TxtZoomPct != null) TxtZoomPct.Text = $"{Math.Round(_imgScale * 100)}%";
        UpdateZoomFitToggleUi();
    }

    private void FitImage(bool showHud = false)
    {
        _zoomAnimTimer?.Stop();
        _imgAutoFit = true;
        double fit = ComputeFitScale();
        _imgScale = _imgTargetScale = fit;

        double vpW = ImgCanvasHost.Bounds.Width;
        double vpH = ImgCanvasHost.Bounds.Height;
        if (vpW > 1 && vpH > 1)
        {
            _imgPanX = (vpW - _imgPixelW * fit) * 0.5;
            _imgPanY = _isTallImage ? 20.0 : (vpH - _imgPixelH * fit) * 0.5;
            ClampPan(fit, ref _imgPanX, ref _imgPanY);
        }
        ApplyImgTransform();
    }

    private void AnimateToFit()
    {
        if (!_hasImage) return;
        _imgAutoFit = true;
        _zoomAnimUseAnchor = false;
        double fit = ComputeFitScale();
        _imgTargetScale = fit;

        double vpW = ImgCanvasHost.Bounds.Width;
        double vpH = ImgCanvasHost.Bounds.Height;
        _imgTargetPanX = (vpW - _imgPixelW * fit) * 0.5;
        _imgTargetPanY = _isTallImage ? 20.0 : (vpH - _imgPixelH * fit) * 0.5;
        ClampPan(fit, ref _imgTargetPanX, ref _imgTargetPanY);
        EnsureZoomAnimTimer();
    }

    private void AnimateZoomCentered(double targetScale)
    {
        if (!_hasImage) return;
        double vpW = ImgCanvasHost.Bounds.Width;
        double vpH = ImgCanvasHost.Bounds.Height;
        double cx = vpW * 0.5;
        double cy = vpH * 0.5;
        _zoomAnchorViewX = cx;
        _zoomAnchorViewY = cy;
        _zoomAnchorImgX = (cx - _imgPanX) / Math.Max(0.01, _imgScale);
        _zoomAnchorImgY = (cy - _imgPanY) / Math.Max(0.01, _imgScale);
        _imgTargetScale = Math.Clamp(targetScale, MinZoom, MaxZoom);
        _zoomAnimUseAnchor = true;
        EnsureZoomAnimTimer();
    }

    private void EnsureZoomAnimTimer()
    {
        if (_zoomAnimTimer == null)
        {
            _zoomAnimTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _zoomAnimTimer.Tick += OnZoomAnimTick;
        }
        if (!_zoomAnimTimer.IsEnabled)
            _zoomAnimTimer.Start();
    }

    private void UpdateZoomFitToggleUi()
    {
        if (BtnZoomFitToggle == null || IconZoomOneToOne == null || IconZoomFit == null) return;
        bool isOneToOne = !_imgAutoFit && Math.Abs(_imgScale - 1.0) < 0.015;
        IconZoomOneToOne.IsVisible = !isOneToOne;
        IconZoomFit.IsVisible = isOneToOne;
        ToolTip.SetTip(BtnZoomFitToggle, isOneToOne ? "适应窗口 (Ctrl+0)" : "原始大小 (100%)");
    }

    private void OnZoomAnimTick(object? sender, EventArgs e)
    {
        if (!_hasImage)
        {
            _zoomAnimTimer?.Stop();
            return;
        }

        const double ease = 0.34;
        double sDiff = _imgTargetScale - _imgScale;
        _imgScale = Math.Abs(sDiff) < 0.0012 ? _imgTargetScale : _imgScale + sDiff * ease;

        bool done;
        if (_zoomAnimUseAnchor)
        {
            _imgPanX = _zoomAnchorViewX - _zoomAnchorImgX * _imgScale;
            _imgPanY = _zoomAnchorViewY - _zoomAnchorImgY * _imgScale;
            ClampPan(_imgScale, ref _imgPanX, ref _imgPanY);
            done = Math.Abs(_imgTargetScale - _imgScale) < 0.0012;
        }
        else
        {
            double xDiff = _imgTargetPanX - _imgPanX;
            double yDiff = _imgTargetPanY - _imgPanY;
            _imgPanX = Math.Abs(xDiff) < 0.4 ? _imgTargetPanX : _imgPanX + xDiff * ease;
            _imgPanY = Math.Abs(yDiff) < 0.4 ? _imgTargetPanY : _imgPanY + yDiff * ease;
            ClampPan(_imgScale, ref _imgPanX, ref _imgPanY);
            done = Math.Abs(_imgTargetScale - _imgScale) < 0.0012
                && Math.Abs(_imgTargetPanX - _imgPanX) < 0.4
                && Math.Abs(_imgTargetPanY - _imgPanY) < 0.4;
        }

        ApplyImgTransform();
        if (done) _zoomAnimTimer?.Stop();
    }

    private void OnZoomOutClick(object? sender, RoutedEventArgs e)
    {
        if (!_hasImage) return;
        _imgAutoFit = false;
        double baseScale = _zoomAnimTimer?.IsEnabled == true ? _imgTargetScale : _imgScale;
        AnimateZoomCentered(baseScale / 1.2);
    }

    private void OnZoomInClick(object? sender, RoutedEventArgs e)
    {
        if (!_hasImage) return;
        _imgAutoFit = false;
        double baseScale = _zoomAnimTimer?.IsEnabled == true ? _imgTargetScale : _imgScale;
        AnimateZoomCentered(baseScale * 1.2);
    }

    private void OnZoomFitToggleClick(object? sender, RoutedEventArgs e)
    {
        if (!_hasImage) return;
        bool isOneToOne = !_imgAutoFit && Math.Abs(_imgScale - 1.0) < 0.015;
        if (isOneToOne)
            AnimateToFit();
        else
        {
            _imgAutoFit = false;
            AnimateZoomCentered(1.0);
        }
    }

    private void OnImgCanvasDoubleTapped(object? sender, TappedEventArgs e) => AnimateToFit();

    private void OnImgCanvasWheel(object? sender, PointerWheelEventArgs e)
    {
        if (!_hasImage) return;
        if (Math.Abs(e.Delta.Y) < 1e-6) return;

        // 超长竖图：直接滚轮浏览，Ctrl+滚轮缩放；常规图：直接滚轮缩放
        if (_isTallImage && !e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            _zoomAnimTimer?.Stop();
            _imgPanY += e.Delta.Y * 72.0;
            ClampPan(_imgScale, ref _imgPanX, ref _imgPanY);
            ApplyImgTransform();
            e.Handled = true;
            return;
        }

        double factor = Math.Pow(1.14, e.Delta.Y);
        var cursor = e.GetPosition(ImgCanvasHost);
        bool animRunning = _zoomAnimTimer?.IsEnabled == true && _zoomAnimUseAnchor;
        if (!animRunning
            || Math.Abs(cursor.X - _zoomAnchorViewX) > 4.0
            || Math.Abs(cursor.Y - _zoomAnchorViewY) > 4.0)
        {
            _zoomAnchorViewX = cursor.X;
            _zoomAnchorViewY = cursor.Y;
            _zoomAnchorImgX = (cursor.X - _imgPanX) / Math.Max(0.01, _imgScale);
            _zoomAnchorImgY = (cursor.Y - _imgPanY) / Math.Max(0.01, _imgScale);
        }

        double baseTarget = animRunning ? _imgTargetScale : _imgScale;
        _imgTargetScale = Math.Clamp(baseTarget * factor, MinZoom, MaxZoom);
        _imgAutoFit = false;
        _zoomAnimUseAnchor = true;
        EnsureZoomAnimTimer();
        e.Handled = true;
    }

    private void OnImgCanvasPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_hasImage || !e.GetCurrentPoint(ImgCanvasHost).Properties.IsLeftButtonPressed) return;
        _zoomAnimTimer?.Stop();
        _imgPanning = true;
        _imgPanCaptured = false;
        _imgPanStart = e.GetPosition(ImgCanvasHost);
        _imgPanStartX = _imgPanX;
        _imgPanStartY = _imgPanY;
    }

    private void OnImgCanvasPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_imgPanning) return;
        if (!e.GetCurrentPoint(ImgCanvasHost).Properties.IsLeftButtonPressed)
        {
            EndImgPan(e.Pointer);
            return;
        }
        var cur = e.GetPosition(ImgCanvasHost);
        var delta = cur - _imgPanStart;
        if (Math.Abs(delta.X) > 4 || Math.Abs(delta.Y) > 4)
        {
            if (!_imgPanCaptured)
            {
                _imgPanCaptured = true;
                e.Pointer.Capture(ImgCanvasHost);
            }
            ImgCanvasHost.Cursor = new Cursor(StandardCursorType.SizeAll);
            _imgPanX = _imgPanStartX + delta.X;
            _imgPanY = _imgPanStartY + delta.Y;
            ClampPan(_imgScale, ref _imgPanX, ref _imgPanY);
            ApplyImgTransform();
            e.Handled = true;
        }
    }

    private void OnImgCanvasPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_imgPanning) return;
        EndImgPan(e.Pointer);
    }

    private void OnImgCanvasPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _imgPanning = false;
        _imgPanCaptured = false;
        ImgCanvasHost.Cursor = Cursor.Default;
    }

    private void EndImgPan(IPointer pointer)
    {
        _imgPanning = false;
        if (_imgPanCaptured && ReferenceEquals(pointer.Captured, ImgCanvasHost))
            pointer.Capture(null);
        _imgPanCaptured = false;
        ImgCanvasHost.Cursor = Cursor.Default;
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

    // ── 分隔线比例拖拽（双击复位） ────────────────────────────────────────────

    private void OnMainSplitterPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_hasImage || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _splitterDragging = true;
        var pt = e.GetPosition(BodyGrid);
        _splitterDragStart = _imageOnTop ? pt.Y : pt.X;
        _splitterDragStartRatio = _splitRatio;
        SetSplitterAccent(active: true);
        e.Pointer.Capture(MainSplitter);
        e.Handled = true;
    }

    private void OnMainSplitterMoved(object? sender, PointerEventArgs e)
    {
        if (!_splitterDragging) return;
        var pt = e.GetPosition(BodyGrid);
        double total = (_imageOnTop ? BodyGrid.Bounds.Height : BodyGrid.Bounds.Width) - 1.0;
        if (total < 120) return;

        double delta = (_imageOnTop ? pt.Y : pt.X) - _splitterDragStart;
        double deltaRatio = delta / total;
        if (_imageOnTop && BodyGrid.RowDefinitions.Count == 3)
        {
            _splitRatio = Math.Clamp(_splitterDragStartRatio + deltaRatio, 0.20, 0.58);
            BodyGrid.RowDefinitions[0].Height = new GridLength(_splitRatio, GridUnitType.Star);
            BodyGrid.RowDefinitions[2].Height = new GridLength(1.0 - _splitRatio, GridUnitType.Star);
        }
        else if (!_imageOnTop && BodyGrid.ColumnDefinitions.Count == 3)
        {
            _splitRatio = Math.Clamp(_splitterDragStartRatio + deltaRatio, 0.24, 0.68);
            BodyGrid.ColumnDefinitions[0].Width = new GridLength(_splitRatio, GridUnitType.Star);
            BodyGrid.ColumnDefinitions[2].Width = new GridLength(1.0 - _splitRatio, GridUnitType.Star);
        }

        if (_imgAutoFit)
            FitImage();
    }

    private void OnMainSplitterReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_splitterDragging) return;
        _splitterDragging = false;
        if (ReferenceEquals(e.Pointer.Captured, MainSplitter)) e.Pointer.Capture(null);
        SetSplitterAccent(active: false);
        ApplySubPaneOrientations();
        if (_imgAutoFit) FitImage();
    }

    private void OnMainSplitterDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (!_hasImage) return;
        _splitRatio = _imageOnTop ? 0.36 : 0.44;
        ApplyBodyGridOrientation();
        ApplySubPaneOrientations();
        FitImage(showHud: true);
    }

    private void OnMainSplitterEntered(object? sender, PointerEventArgs e) => SetSplitterAccent(active: true);
    private void OnMainSplitterExited(object? sender, PointerEventArgs e)
    {
        if (!_splitterDragging) SetSplitterAccent(active: false);
    }

    private void SetSplitterAccent(bool active)
    {
        string key = active ? "SctAccentBrush" : "SctBorderBrush";
        MainSplitterLine.Bind(Avalonia.Controls.Shapes.Shape.FillProperty, this.GetResourceObservable(key));
        MainSplitterBar.Bind(Avalonia.Controls.Shapes.Shape.FillProperty, this.GetResourceObservable(key));
        if (_imageOnTop)
        {
            MainSplitterLine.Height = active ? 2 : 1;
            MainSplitterBar.Width = active ? 40 : 24;
            MainSplitterBar.Height = active ? 4 : 3;
        }
        else
        {
            MainSplitterLine.Width = active ? 2 : 1;
            MainSplitterBar.Width = active ? 4 : 3;
            MainSplitterBar.Height = active ? 40 : 24;
        }
    }

    // ── 文本栏头视角切换（译文 / 对照 / 编辑原文） ─────────────────────────

    private void SyncViewModeTabs()
    {
        _suppressModeSync = true;
        try
        {
            if (RadViewReading != null) RadViewReading.IsChecked = _viewMode == TextViewMode.Reading;
            if (RadViewCompare != null) RadViewCompare.IsChecked = _viewMode == TextViewMode.Compare;
            if (RadViewEdit != null) RadViewEdit.IsChecked = _viewMode == TextViewMode.Edit;
        }
        finally
        {
            _suppressModeSync = false;
        }
    }

    private void OnViewModeChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressModeSync || RadViewReading == null || RadViewCompare == null || RadViewEdit == null) return;
        TextViewMode next = RadViewEdit.IsChecked == true
            ? TextViewMode.Edit
            : RadViewCompare.IsChecked == true
                ? TextViewMode.Compare
                : TextViewMode.Reading;
        if (next == _viewMode) return;

        _viewMode = next;
        if (_hasImage)
        {
            string modeName = FormatSavedViewMode(_viewMode);
            if (!string.Equals(AppSettings.Current.TranslationResultViewMode, modeName, StringComparison.Ordinal))
            {
                AppSettings.Current.TranslationResultViewMode = modeName;
                _settings.TranslationResultViewMode = modeName;
                try { AppSettings.Current.Save(); } catch { }
            }
        }
        _hoverIndex = -1;
        _selectedIndex = -1;
        HighlightOverlay.SetHoverIndices(null);
        HighlightOverlay.SetSelectedIndices(null);

        if (_viewMode == TextViewMode.Edit)
        {
            SetMergedSourceTextQuiet(_mergedSourceText);
            TxtTarget.Text = _mergedTargetText;
        }

        UpdateLinkageEnabledState();
        SyncOverlayBoxesForCurrentImageMode();
        ApplyHighlightClasses();
        UpdateCopyButtonText();
        UpdateLabels();
        UpdateVisibleTextView();
        UpdateStatusHint();
    }

    private void UpdateCopyButtonText()
    {
        if (BtnCopy != null)
        {
            BtnCopy.Content = "复制译文";
            ToolTip.SetTip(BtnCopy, "复制全部译文（Ctrl+Shift+C）");
        }
        if (BtnCopySource != null)
        {
            BtnCopySource.Content = "复制原文";
            ToolTip.SetTip(BtnCopySource, "复制全部原文");
        }
    }

    // ── 同步滚动 ──────────────────────────────────────────────

    private void OnMergedSrcEntered(object? sender, PointerEventArgs e) => _activeMergedScroll = SrcScroll;
    private void OnMergedTgtEntered(object? sender, PointerEventArgs e) => _activeMergedScroll = TgtScroll;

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

    // ── 引擎切换与窗口内 A/B 瞬时缓存 ──────────────────────────

    private void BuildEngineCombo()
    {
        _suppressEngineEvents = true;
        CmbEngine.Items.Clear();

        var live = AppSettings.Current;
        bool proReady = LocalMtProWorker.Instance.IsModelAvailable || DependencyManager.IsReady(DepIds.MtPro);
        bool liteReady = BergamotService.Instance.IsModelAvailable || DependencyManager.IsReady(DepIds.MtLite);
        bool baiduOk = !string.IsNullOrWhiteSpace(live.BaiduAppId) && !string.IsNullOrWhiteSpace(live.BaiduSecretKey);
        bool youdaoOk = !string.IsNullOrWhiteSpace(live.YoudaoAppId) && !string.IsNullOrWhiteSpace(live.YoudaoSecretKey);

        ComboBoxItem MakeItem(string tag, string label, bool enabled, string tip)
        {
            var item = new ComboBoxItem { Tag = tag, Content = label, IsEnabled = enabled };
            ToolTip.SetTip(item, tip);
            return item;
        }

        CmbEngine.Items.Add(MakeItem("Bing", "微软翻译", true,
            "免配置国内直连，支持百余语种，对残缺或混合外文容错强"));
        var (aiCfg, aiModel) = live.ResolveTranslateAiTarget();
        bool aiOk = aiCfg != null && !string.IsNullOrWhiteSpace(aiCfg.BaseUrl) && !string.IsNullOrWhiteSpace(aiModel);
        CmbEngine.Items.Add(MakeItem("Ai", aiOk ? $"AI · {aiModel}" : "AI 模型（未配置）", aiOk,
            aiOk
                ? $"使用「AI 模型」配置：{aiCfg!.Name} / {aiModel}（{(live.TranslateAiDisableThinking ? "已关闭思考" : "已开启思考")}）"
                : "请先在「设置 → AI 模型」中配置可用的服务商与模型"));
        CmbEngine.Items.Add(MakeItem("LocalPro", "混元 Hy-MT3", true,
            proReady ? "本地高精离线模型（已就绪，102 语种）" : "本地高精离线模型（102 语种，首次切换按需下载）"));
        CmbEngine.Items.Add(MakeItem("LocalLite", "Mozilla Bergamot", true,
            liteReady ? "本地轻量离线模型（已就绪，中英双向）" : "本地轻量离线模型（中英双向，首次切换按需下载）"));
        CmbEngine.Items.Add(MakeItem("Baidu", baiduOk ? "百度翻译 API" : "百度翻译 API（未配置）", baiduOk,
            baiduOk ? "使用已配置的百度翻译 API" : "请先在「设置 → OCR 与翻译」填写百度 API 密钥"));
        CmbEngine.Items.Add(MakeItem("Youdao", youdaoOk ? "有道智云 API" : "有道智云 API（未配置）", youdaoOk,
            youdaoOk ? "使用已配置的有道智云 API" : "请先在「设置 → OCR 与翻译」填写有道 API 密钥"));

        _suppressEngineEvents = false;
    }

    private static string GetEngineKey(TranslationConfig cfg) => cfg.Provider switch
    {
        TranslationProvider.Bing => "Bing",
        TranslationProvider.Ai => "Ai",
        TranslationProvider.Local => cfg.LocalTier == LocalMtTier.Lite ? "LocalLite" : "LocalPro",
        TranslationProvider.Baidu => "Baidu",
        TranslationProvider.Youdao => "Youdao",
        _ => "Bing",
    };

    private void SyncEngineCombo()
    {
        _suppressEngineEvents = true;
        string key = GetEngineKey(_config);
        int found = 0;
        for (int i = 0; i < CmbEngine.Items.Count; i++)
        {
            if (CmbEngine.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag?.ToString(), key, StringComparison.OrdinalIgnoreCase))
            {
                found = i;
                break;
            }
        }
        CmbEngine.SelectedIndex = found;
        _suppressEngineEvents = false;
    }

    private void ApplyEngineKeyToConfig(string key)
    {
        var live = AppSettings.Current;
        switch (key)
        {
            case "Ai":
                var (aiCfg, aiModel) = live.ResolveTranslateAiTarget();
                _config.Provider = TranslationProvider.Ai;
                _config.AppId = string.Empty;
                _config.SecretKey = string.Empty;
                _config.AiProtocol = aiCfg != null ? aiCfg.GetProtocolType() : Core.Ai.AiProtocolType.OpenAI;
                _config.AiBaseUrl = aiCfg != null ? (aiCfg.BaseUrl ?? string.Empty) : string.Empty;
                _config.AiApiKey = aiCfg != null ? aiCfg.GetEffectiveApiKey() : string.Empty;
                _config.AiModel = aiModel ?? string.Empty;
                _config.AiConfigName = aiCfg != null ? (aiCfg.Name ?? string.Empty) : string.Empty;
                _config.AiDisableThinking = live.TranslateAiDisableThinking;
                _config.TimeoutMs = Math.Max(30_000, (aiCfg != null && aiCfg.TimeoutSeconds > 0 ? aiCfg.TimeoutSeconds : 60) * 1000);
                break;
            case "LocalPro":
                _config.Provider = TranslationProvider.Local;
                _config.LocalTier = LocalMtTier.Pro;
                _config.AppId = string.Empty;
                _config.SecretKey = string.Empty;
                break;
            case "LocalLite":
                _config.Provider = TranslationProvider.Local;
                _config.LocalTier = LocalMtTier.Lite;
                _config.AppId = string.Empty;
                _config.SecretKey = string.Empty;
                break;
            case "Baidu":
                _config.Provider = TranslationProvider.Baidu;
                _config.AppId = live.BaiduAppId ?? string.Empty;
                _config.SecretKey = live.BaiduSecretKey ?? string.Empty;
                break;
            case "Youdao":
                _config.Provider = TranslationProvider.Youdao;
                _config.AppId = live.YoudaoAppId ?? string.Empty;
                _config.SecretKey = live.YoudaoSecretKey ?? string.Empty;
                break;
            default:
                _config.Provider = TranslationProvider.Bing;
                _config.AppId = string.Empty;
                _config.SecretKey = string.Empty;
                break;
        }
        _config.InpaintQuality = AppSettings.ParseTranslateInpaintQuality(live.TranslateInpaintQuality);
        _config.UseCloudImageTranslation = live.TranslateUseCloudImageApi;
        _config.LocalIdleUnloadMinutes = live.TranslateLocalIdleMinutes;
        _config.SecondaryTargetLanguage = live.TranslateSecondaryTargetLanguage;

        _engineName = TranslationFlow.GetEngineName(_config);
        TxtStatusEngine.Text = _engineName;
        StatusEngineBadge.IsVisible = !string.IsNullOrEmpty(_engineName);
    }

    private void SaveCurrentToEngineCache()
    {
        if (_loading || _mergedSourceEdited) return;
        bool hasCompleteUnits = _units.Count > 0 && _units.All(u => !string.IsNullOrWhiteSpace(u.Target));
        bool hasMerged = !string.IsNullOrWhiteSpace(_mergedTargetText);
        if (!hasCompleteUnits && !hasMerged) return;

        var cacheKey = (GetEngineKey(_config), _currentSourceLang, _currentTargetLang);
        _engineCache[cacheKey] = new EngineSnapshot(
            _units.ToList(),
            _lineSourceText,
            _lineTargetText,
            _mergedSourceText,
            _mergedTargetText,
            _detectedSourceLang,
            _translatedImagePng,
            _translatedBlocks);
    }

    private void UpdateEngineCacheImage(
        string engineKey,
        string srcLang,
        string tgtLang,
        byte[] imageBytes,
        IReadOnlyList<RenderedTextBlockRect> blocks)
    {
        var cacheKey = (engineKey, srcLang, tgtLang);
        if (_engineCache.TryGetValue(cacheKey, out var existing))
        {
            _engineCache[cacheKey] = existing with
            {
                TranslatedImagePng = imageBytes,
                TranslatedBlocks = blocks,
            };
        }
        else if (string.Equals(engineKey, GetEngineKey(_config), StringComparison.Ordinal)
                 && string.Equals(srcLang, _currentSourceLang, StringComparison.Ordinal)
                 && string.Equals(tgtLang, _currentTargetLang, StringComparison.Ordinal))
        {
            SaveCurrentToEngineCache();
        }
    }

    private void OnEngineChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressEngineEvents) return;
        if (CmbEngine.SelectedItem is not ComboBoxItem item || !item.IsEnabled) return;
        string newKey = item.Tag?.ToString() ?? "Bing";
        if (string.Equals(newKey, GetEngineKey(_config), StringComparison.Ordinal)) return;

        bool wasShowingTranslatedImg = _showingTranslatedImage || _wantTranslatedImage;
        SaveCurrentToEngineCache();

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        _imgTranslateCts?.Cancel();
        _imgTranslateCts?.Dispose();
        _imgTranslateCts = null;
        _imgTranslateTask = null;
        _autoRefreshTranslatedImageAfterText = false;

        ApplyEngineKeyToConfig(newKey);

        if (_engineCache.TryGetValue((newKey, _currentSourceLang, _currentTargetLang), out var snap))
        {
            RestoreSnapshot(snap, wasShowingTranslatedImg);
            return;
        }

        InvalidateTranslatedImageCache(preserveTranslatedTab: wasShowingTranslatedImg);
        if (wasShowingTranslatedImg && _hasImage && _sourceImagePng != null)
        {
            _autoRefreshTranslatedImageAfterText = true;
            _wantTranslatedImage = true;
            BeginVeilSweep("正在感知版面…");
        }

        for (int k = 0; k < _units.Count; k++)
            _units[k] = _units[k] with { Target = string.Empty };
        _mergedTargetText = string.Empty;
        _lineTargetText = string.Empty;
        _mergedTargetParas.Clear();

        _ = DoTranslateAsync();
    }

    private void OnTextTranslationSucceededForImage()
    {
        SaveCurrentToEngineCache();
        if (_autoRefreshTranslatedImageAfterText)
        {
            _autoRefreshTranslatedImageAfterText = false;
            if (_hasImage && _sourceImagePng != null)
                _ = EnsureTranslatedImageTaskAsync(interactive: true);
            else
                StopVeilAndReset(commitFinalIfReady: false);
        }
        else
        {
            StartPreGenerateTranslatedImageIfEligible();
        }
    }

    private void AbortPendingTranslatedImageRefreshIfNeeded()
    {
        if (!_autoRefreshTranslatedImageAfterText) return;
        _autoRefreshTranslatedImageAfterText = false;
        StopVeilAndReset(commitFinalIfReady: false);
        RevertImgModeToOriginal();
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

    private void RestoreSnapshot(EngineSnapshot snap, bool wasShowingTranslatedImg)
    {
        _loading = false;
        StatusDot.Classes.Set("busy", false);

        _units = snap.Units.ToList();
        _lineSourceText = snap.LineSourceText;
        _lineTargetText = snap.LineTargetText;
        _mergedSourceText = snap.MergedSourceText;
        _mergedTargetText = snap.MergedTargetText;
        _detectedSourceLang = snap.DetectedSourceLang;
        if (_units.Count > 0)
            SyncViewsFromUnits();
        else
        {
            SyncMergedTargetParagraphs();
            RebuildAlignedLines();
        }
        SetMergedSourceTextQuiet(_mergedSourceText);
        TxtTarget.Text = _mergedTargetText;
        SyncLanguageCombos();
        RebuildViews();

        _translatedAvaloniaBitmap?.Dispose();
        _translatedAvaloniaBitmap = null;
        _translatedImagePng = snap.TranslatedImagePng;
        _translatedBlocks = snap.TranslatedBlocks ?? Array.Empty<RenderedTextBlockRect>();
        RebuildTranslatedOverlayMapping();
        if (_translatedImagePng is { Length: > 0 })
        {
            try
            {
                using var ms = new MemoryStream(_translatedImagePng);
                _translatedAvaloniaBitmap = new AvaloniaBitmap(ms);
            }
            catch { }
        }

        if (wasShowingTranslatedImg)
        {
            if (_translatedAvaloniaBitmap != null)
            {
                _wantTranslatedImage = true;
                _showingTranslatedImage = true;
                StopVeilAndReset(commitFinalIfReady: false);
                ImgPreview.Source = _translatedAvaloniaBitmap;
                SyncOverlayBoxesForCurrentImageMode();
                SetStatus($"已切换至 {_engineName}");
            }
            else
            {
                _wantTranslatedImage = true;
                _showingTranslatedImage = false;
                ImgPreview.Source = _origAvaloniaBitmap;
                SyncOverlayBoxesForCurrentImageMode();
                _ = EnsureTranslatedImageTaskAsync(interactive: true);
                SetStatus($"已切换至 {_engineName} · 正在生成翻译图…");
            }
        }
        else
        {
            StopVeilAndReset(commitFinalIfReady: false);
            ImgPreview.Source = _origAvaloniaBitmap;
            _showingTranslatedImage = false;
            SyncOverlayBoxesForCurrentImageMode();
            if (_translatedAvaloniaBitmap == null)
                StartPreGenerateTranslatedImageIfEligible();
            SetStatus($"已切换至 {_engineName}");
        }
    }

    private void OnSourceLangChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressLangEvents) return;
        if (CmbSourceLang.SelectedItem is ComboBoxItem item)
        {
            string next = item.Tag?.ToString() ?? TranslationLanguage.Auto;
            if (string.Equals(next, _currentSourceLang, StringComparison.OrdinalIgnoreCase)) return;
            TriggerLanguageChangeTranslate(next, _currentTargetLang);
        }
    }

    private void OnTargetLangChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressLangEvents) return;
        if (CmbTargetLang.SelectedItem is ComboBoxItem item)
        {
            string next = item.Tag?.ToString() ?? TranslationLanguage.ChineseSimplified;
            if (string.Equals(next, _currentTargetLang, StringComparison.OrdinalIgnoreCase)) return;
            TriggerLanguageChangeTranslate(_currentSourceLang, next);
        }
    }

    private void TriggerLanguageChangeTranslate(string nextSrc, string nextTgt)
    {
        _editDebounceTimer?.Stop();
        bool wasImg = _showingTranslatedImage || _wantTranslatedImage;
        SaveCurrentToEngineCache();
        _currentSourceLang = nextSrc;
        _currentTargetLang = nextTgt;
        SyncLanguageCombos();

        if (_engineCache.TryGetValue((GetEngineKey(_config), _currentSourceLang, _currentTargetLang), out var cached))
        {
            RestoreSnapshot(cached, wasImg);
            return;
        }

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        ClearInactiveTranslationCache();
        InvalidateTranslatedImageCache(preserveTranslatedTab: wasImg);
        if (wasImg && _hasImage && _sourceImagePng != null)
        {
            _autoRefreshTranslatedImageAfterText = true;
            _wantTranslatedImage = true;
            BeginVeilSweep("正在感知版面…");
        }
        for (int k = 0; k < _units.Count; k++)
            _units[k] = _units[k] with { Target = string.Empty };
        _mergedTargetText = string.Empty;
        _lineTargetText = string.Empty;
        _mergedTargetParas.Clear();
        _ = DoTranslateAsync();
    }

    private void ClearInactiveTranslationCache()
    {
        if (_viewMode != TextViewMode.Compare)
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
        _editDebounceTimer?.Stop();
        bool wasImg = _showingTranslatedImage || _wantTranslatedImage;
        _currentSourceLang = newSource;
        _currentTargetLang = newTarget;
        _engineCache.Clear();
        _units.Clear();
        InvalidateTranslatedImageCache(preserveTranslatedTab: wasImg);
        if (wasImg && _hasImage && _sourceImagePng != null)
        {
            _autoRefreshTranslatedImageAfterText = true;
            _wantTranslatedImage = true;
            BeginVeilSweep("正在感知版面…");
        }
        SyncLanguageCombos();

        if (_viewMode != TextViewMode.Compare)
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

    private Task DoTranslateAsync()
    {
        _editDebounceTimer?.Stop();
        return TranslateAsync(new TranslationService(_config));
    }

    private void UpdateUnitTranslationInPlace(int unitIdx, string targetText)
    {
        if (unitIdx < 0 || unitIdx >= _units.Count) return;
        _units[unitIdx] = _units[unitIdx] with { Target = targetText };
        string display = string.IsNullOrEmpty(targetText) ? "…" : targetText;

        if (unitIdx < _compareTargetBlocks.Count)
            _compareTargetBlocks[unitIdx].Text = display;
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
            int visualParaIdx = 0;
            foreach (var key in _paraToUnitIndices.Keys)
            {
                if (key == pIdx) break;
                visualParaIdx++;
            }
            if (visualParaIdx < _readingTargetBlocks.Count)
                _readingTargetBlocks[visualParaIdx].Text = string.IsNullOrEmpty(mergedPara) ? "…" : mergedPara;
            if (visualParaIdx < _mergedTargetParas.Count)
                _mergedTargetParas[visualParaIdx] = mergedPara;
        }
    }

    private static bool IsCjkEnd(char c) =>
        (c >= '\u4E00' && c <= '\u9FFF') || c is '。' or '！' or '？' or '；' or '，' or '”' or '’' or '）';

    internal async Task TranslateAsync(TranslationService translator)
    {
        bool forMerged = _viewMode != TextViewMode.Compare;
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

        SetLoading(true);
        var sw = Stopwatch.StartNew();

        try
        {
            if (_config.Provider == TranslationProvider.Local)
            {
                string depId = _config.LocalTier == LocalMtTier.Lite ? DepIds.MtLite : DepIds.MtPro;
                if (!DependencyManager.IsLocalMtBundleReady(depId))
                {
                    if (!await DependencyGate.EnsureLocalMtBundleAsync(depId).ConfigureAwait(false))
                    {
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            if (ct.IsCancellationRequested) return;
                            SetLoading(false);
                            AbortPendingTranslatedImageRefreshIfNeeded();
                            SetStatus("已取消模型下载", true);
                        });
                        return;
                    }
                }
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
                                    if (ct.IsCancellationRequested || _mergedSourceEdited || !_loading) return;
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
                            _loading = false;
                            OnTextTranslationSucceededForImage();
                        }
                        else
                        {
                            AppLogger.Warn($"TranslationResultWindow SSE 失败: code={sseRes.ErrorCode} msg={sseRes.ErrorMessage}");
                            AbortPendingTranslatedImageRefreshIfNeeded();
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
                        if (ct.IsCancellationRequested || _mergedSourceEdited || !_loading) return;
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
                        _loading = false;
                        OnTextTranslationSucceededForImage();
                    }
                    else
                    {
                        AppLogger.Warn($"TranslationResultWindow 分段翻译未完成: success={segRes.Success} errCode={segRes.ErrorCode ?? "-"} got={segRes.Translations?.Count ?? 0} expected={pendingIndices.Count} totalUnits={totalUnits} liveUnits={_units.Count} msg={segRes.ErrorMessage ?? "-"}");
                        AbortPendingTranslatedImageRefreshIfNeeded();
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
                    _loading = false;
                    OnTextTranslationSucceededForImage();
                }
                else
                {
                    AbortPendingTranslatedImageRefreshIfNeeded();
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
                if (!ct.IsCancellationRequested)
                {
                    AbortPendingTranslatedImageRefreshIfNeeded();
                    SetStatus("翻译失败：" + ex.Message, true);
                }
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
            TxtHint.Text = "Ctrl+Enter 翻译";
        else if (_viewMode == TextViewMode.Edit)
            TxtHint.Text = "修改原文自动翻译 · Ctrl+Enter 立即翻译";
        else if (_isTallImage)
            TxtHint.Text = "滚轮浏览 · Ctrl+滚轮缩放 · 双击适应";
        else
            TxtHint.Text = "滚轮缩放 · 拖拽平移 · 悬停文本自动定位";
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
        _engineCache.Clear();
        _mergedSourceText = newText;
        _mergedSourceParas = SplitParagraphs(_mergedSourceText).ToList();
        _mergedSourceEdited = true;
        _units.Clear();
        if (!HasDistinctMergedText)
            _lineSourceText = _mergedSourceText;
        UpdateLinkageEnabledState();
        UpdateLabels();
        UpdateVisibleTextView();

        if (string.IsNullOrWhiteSpace(newText))
        {
            _editDebounceTimer?.Stop();
            return;
        }
        if (_editDebounceTimer == null)
        {
            _editDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(650) };
            _editDebounceTimer.Tick += (_, _) =>
            {
                _editDebounceTimer?.Stop();
                if (!string.IsNullOrWhiteSpace(_mergedSourceText))
                    _ = DoTranslateAsync();
            };
        }
        _editDebounceTimer.Stop();
        _editDebounceTimer.Start();
    }

    // ── 复制、设置与标题栏交互 ──────────────────────────────────

    private void OnCopySourceClick(object? sender, RoutedEventArgs e)
    {
        if (_viewMode == TextViewMode.Edit && !string.IsNullOrEmpty(TxtSource.SelectedText))
        {
            CopyWithStatus(TxtSource.SelectedText, "已复制选中原文");
            return;
        }
        CopyWithStatus(_mergedSourceText, "原文已复制到剪贴板");
    }

    private void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        if (_viewMode == TextViewMode.Edit && !string.IsNullOrEmpty(TxtTarget.SelectedText))
        {
            CopyWithStatus(TxtTarget.SelectedText, "已复制选中译文");
            return;
        }
        CopyWithStatus(_mergedTargetText, "译文已复制到剪贴板");
    }

    private void OnSettingsClick(object? sender, RoutedEventArgs e)
    {
        if (Avalonia.Application.Current is App app)
            app.OpenSettingsTranslate();
    }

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
        if (e.Source is Visual v && IsInsideInteractiveTitleControl(v)) return;
        if (e.ClickCount == 2) { ToggleMaximize(); return; }
        try { BeginMoveDrag(e); } catch { }
    }

    private static bool IsInsideInteractiveTitleControl(Visual visual)
    {
        for (Visual? cur = visual; cur != null; cur = cur.GetVisualParent())
        {
            if (cur is Button or ComboBox or TextBox or Avalonia.Controls.Primitives.Popup)
                return true;
            if (cur is Window) break;
        }
        return false;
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
        if (_hasImage && ctrl && (e.Key is Key.OemPlus or Key.Add)) { e.Handled = true; OnZoomInClick(null, new RoutedEventArgs()); return; }
        if (_hasImage && ctrl && (e.Key is Key.OemMinus or Key.Subtract)) { e.Handled = true; OnZoomOutClick(null, new RoutedEventArgs()); return; }
        if (_hasImage && ctrl && (e.Key is Key.D0 or Key.NumPad0)) { e.Handled = true; AnimateToFit(); return; }
        if (e.Key == Key.Escape)
        {
            if (CmbSourceLang.IsDropDownOpen || CmbTargetLang.IsDropDownOpen) return;
            e.Handled = true;
            if (_loading) _cts?.Cancel();
            else Close();
        }
    }
}
