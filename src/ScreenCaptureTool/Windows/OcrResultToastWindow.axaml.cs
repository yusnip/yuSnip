using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using ScreenCaptureTool.Core;
using ScreenCaptureTool.Core.Capture;
using ScreenCaptureTool.Platform;

namespace ScreenCaptureTool.Windows;

/// <summary>
/// 轻量结果提示窗口（OCR 静默复制 & 自定义动作「浮窗提示」共用）。
/// 支持鼠标悬停暂停、多方位弹出，以及可选的跨进程鼠标穿透模式：
/// 开启穿透后卡片主体挂 WS_EX_TRANSPARENT 不拦截点击，仅光标进入右上角操作按钮热区时
/// 动态解除穿透并暂停倒计时，支持直接点击「编辑 / 查看」。同时只保留一条提示。
/// </summary>
public partial class OcrResultToastWindow : Window
{
    /// <summary>设置缺失或异常时的兜底等待秒数（与 <see cref="AppSettings.OcrToastSeconds"/> 默认档位一致）。</summary>
    private const double DefaultAutoCloseSeconds = 5.0;

    /// <summary>卡片四周为投影预留的透明缓冲（DIP），须与 axaml 中 ShadowHost 的 Margin 一致。</summary>
    private const double ShadowPadDip = 26;

    /// <summary>首次布局前（SizeToContent 尚未算出高度）按三行预览估算的卡片高度，沿用改前取值以免位置漂移。</summary>
    private const double CardHeightFallbackDip = 140;

    /// <summary>紧凑单行提示（无正文预览）估算高度。</summary>
    private const double CompactCardHeightFallbackDip = 52;

    private static OcrResultToastWindow? _current;

    /// <summary>本次提示的实际等待秒数，进度条比例以此为分母。</summary>
    private double _autoCloseSeconds = DefaultAutoCloseSeconds;

    private DispatcherTimer _autoCloseTimer = new() { Interval = TimeSpan.FromMilliseconds(30) };
    private TimeSpan _autoCloseRemaining = TimeSpan.FromSeconds(DefaultAutoCloseSeconds);
    private DateTime _autoCloseDeadline;
    private bool _isAutoClosePaused;
    private ScaleTransform? _progressScale;

    private OcrResultData? _result;
    private System.Drawing.Bitmap? _bitmap;
    private double _elapsedSeconds;
    private Action? _customActionClick;
    private bool _hasPreviewText = true;
    private bool _hasActionButton = true;
    private string _positionMode = "BottomCenter";
    private bool _clickThrough;
    private bool _currentWin32ClickThrough;

    public OcrResultToastWindow()
    {
        InitializeComponent();
        _progressScale = this.FindControl<Border>("ProgressBar")?.RenderTransform as ScaleTransform;
        _autoCloseTimer.Tick += OnAutoCloseTimerTick;

        Opened += OnOpened;
        Closed += OnClosed;
    }

    /// <summary>
    /// 显示（或替换现有）OCR 静默复制提示。需在 UI 线程调用。
    /// </summary>
    public static void Show(OcrResultData result, System.Drawing.Bitmap? bitmap, double elapsedSeconds)
    {
        try
        {
            _current?.Close();

            var settings = AppSettings.Load();
            string positionMode = AppSettings.NormalizeOcrToastPosition(settings.OcrToastPosition);
            if (positionMode == "None")
            {
                // 静默复制已完成；关闭提示时仍须释放转交给本入口的位图。
                bitmap?.Dispose();
                return;
            }
            int toastSeconds = AppSettings.NormalizeOcrToastSeconds(settings.OcrToastSeconds);

            var toast = new OcrResultToastWindow
            {
                _result = result,
                _bitmap = bitmap,
                _elapsedSeconds = elapsedSeconds,
                _positionMode = positionMode,
                _autoCloseSeconds = toastSeconds,
                _clickThrough = settings.OcrToastClickThrough,
                _hasPreviewText = true,
                _hasActionButton = true,
            };

            toast.TxtTitle.Text = "OCR 文本已复制到剪贴板";
            toast.TxtActionBadge.Text = "编辑";
            toast.ActionBadge.IsVisible = true;
            toast.HairlineDivider.IsVisible = true;
            toast.TxtPreview.IsVisible = true;

            string preview = (result.Text ?? string.Empty).Trim();
            const int maxPreview = 400;
            toast.TxtPreview.Text = preview.Length > maxPreview
                ? preview[..maxPreview] + "…"
                : preview;

            toast.PositionAtScreen(positionMode);
            _current = toast;
            toast.Show();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("OcrResultToastWindow.Show 失败：" + ex.Message);
            try { bitmap?.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// 显示自定义动作「浮窗提示」卡片。需在 UI 线程调用。
    /// 若传入了 <paramref name="actionLabel"/> 与 <paramref name="onActionClick"/>，右上角展示对应按钮。
    /// </summary>
    public static void ShowCustomToast(
        string title,
        string? previewText,
        string? positionOverride = null,
        int? secondsOverride = null,
        bool? clickThroughOverride = null,
        string? actionLabel = null,
        Action? onActionClick = null)
    {
        try
        {
            _current?.Close();

            var settings = AppSettings.Load();
            string positionMode;
            if (!string.IsNullOrWhiteSpace(positionOverride)
                && !string.Equals(positionOverride, "default", StringComparison.OrdinalIgnoreCase))
            {
                positionMode = AppSettings.NormalizeOcrToastPosition(positionOverride);
            }
            else
            {
                positionMode = AppSettings.NormalizeOcrToastPosition(settings.OcrToastPosition);
            }
            // 用户显式添加了「浮窗提示」步骤时，不因全局设为「无」而静默吞掉
            if (positionMode == "None") positionMode = "BottomCenter";

            int toastSeconds = secondsOverride is > 0
                ? Math.Clamp(secondsOverride.Value, 1, 30)
                : AppSettings.NormalizeOcrToastSeconds(settings.OcrToastSeconds);

            bool clickThrough = clickThroughOverride ?? settings.OcrToastClickThrough;
            string trimmedPreview = (previewText ?? string.Empty).Trim();
            bool hasPreview = trimmedPreview.Length > 0;
            bool hasAction = !string.IsNullOrWhiteSpace(actionLabel) && onActionClick != null;

            var toast = new OcrResultToastWindow
            {
                _positionMode = positionMode,
                _autoCloseSeconds = toastSeconds,
                _clickThrough = clickThrough,
                _hasPreviewText = hasPreview,
                _hasActionButton = hasAction,
                _customActionClick = hasAction ? onActionClick : null,
            };

            toast.TxtTitle.Text = string.IsNullOrWhiteSpace(title) ? "操作完成" : title.Trim();
            toast.ActionBadge.IsVisible = hasAction;
            if (hasAction) toast.TxtActionBadge.Text = actionLabel!;

            toast.HairlineDivider.IsVisible = hasPreview;
            toast.TxtPreview.IsVisible = hasPreview;
            if (hasPreview)
            {
                const int maxPreview = 400;
                toast.TxtPreview.Text = trimmedPreview.Length > maxPreview
                    ? trimmedPreview[..maxPreview] + "…"
                    : trimmedPreview;
            }

            toast.PositionAtScreen(positionMode);
            _current = toast;
            toast.Show();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("OcrResultToastWindow.ShowCustomToast 失败：" + ex.Message);
        }
    }

    /// <summary>纯函数判定光标物理坐标是否落入操作按钮热区（含容错边距）。</summary>
    internal static bool IsPointInActionHotzone(PixelPoint cursor, PixelPoint topLeft, PixelPoint bottomRight, int padPx = 4)
        => cursor.X >= topLeft.X - padPx && cursor.X <= bottomRight.X + padPx
        && cursor.Y >= topLeft.Y - padPx && cursor.Y <= bottomRight.Y + padPx;

    private void TriggerPrimaryAction()
    {
        _autoCloseTimer.Stop();
        var result = _result;
        var bitmap = _bitmap;
        var customClick = _customActionClick;
        _result = null;
        _bitmap = null; // 所有权转移，Closed 不再释放
        _customActionClick = null;
        Close();
        if (result != null)
        {
            OcrWindow.ShowResult(result, bitmap, _elapsedSeconds);
        }
        else if (customClick != null)
        {
            try { bitmap?.Dispose(); } catch { }
            customClick.Invoke();
        }
        else
        {
            try { bitmap?.Dispose(); } catch { }
        }
    }

    /// <summary>点击右上角操作按钮（编辑 / 查看）。</summary>
    private void OnActionBadgePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_hasActionButton) return;
        e.Handled = true;
        TriggerPrimaryAction();
    }

    /// <summary>非穿透模式下点击整卡触发主操作；穿透模式下忽略卡片主体点击。</summary>
    private void OnRootPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_clickThrough || !_hasActionButton) return;
        e.Handled = true;
        TriggerPrimaryAction();
    }

    /// <summary>鼠标悬停进入卡片：非穿透模式下暂停倒计时。</summary>
    private void OnRootPointerEntered(object? sender, PointerEventArgs e)
    {
        if (_clickThrough) return;
        PauseAutoClose();
    }

    /// <summary>鼠标移出卡片：非穿透模式下恢复倒计时。</summary>
    private void OnRootPointerExited(object? sender, PointerEventArgs e)
    {
        if (_clickThrough) return;
        ResumeAutoClose();
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        PositionAtScreen(_positionMode);
        if (_clickThrough)
        {
            RootCard.Cursor = Cursor.Default;
            ApplyWin32ClickThrough(true);
        }
        else
        {
            RootCard.Cursor = _hasActionButton ? new Cursor(StandardCursorType.Hand) : Cursor.Default;
        }
        if (_progressScale != null) _progressScale.ScaleX = 1.0;
        StartAutoClose(TimeSpan.FromSeconds(_autoCloseSeconds));
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _autoCloseTimer.Stop();
        if (ReferenceEquals(_current, this))
        {
            _current = null;
        }
        // 未点击（超时/被替换）：释放暂存的位图
        try { _bitmap?.Dispose(); } catch { }
        _bitmap = null;
        _result = null;
        _customActionClick = null;
    }

    private void ApplyWin32ClickThrough(bool passThrough)
    {
        if (_currentWin32ClickThrough == passThrough) return;
        IntPtr hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero) return;
        long ex = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        long next = passThrough
            ? (ex | NativeMethods.WS_EX_TRANSPARENT)
            : (ex & ~NativeMethods.WS_EX_TRANSPARENT);
        if (next != ex)
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(next));
        _currentWin32ClickThrough = passThrough;
    }

    private void UpdateClickThroughHotzone()
    {
        if (!_clickThrough) return;
        if (!_hasActionButton || ActionBadge == null || !ActionBadge.IsVisible
            || ActionBadge.Bounds.Width <= 0 || ActionBadge.Bounds.Height <= 0)
        {
            ApplyWin32ClickThrough(true);
            return;
        }

        if (!NativeMethods.GetCursorPos(out var pt))
        {
            ApplyWin32ClickThrough(true);
            ActionBadge.Classes.Set("hovered", false);
            ResumeAutoClose();
            return;
        }

        var topLeft = MacAware.PointToScreenPx(ActionBadge, new Point(0, 0));
        var bottomRight = MacAware.PointToScreenPx(ActionBadge, new Point(ActionBadge.Bounds.Width, ActionBadge.Bounds.Height));
        bool inHotzone = IsPointInActionHotzone(new PixelPoint(pt.X, pt.Y), topLeft, bottomRight, padPx: 4);

        if (inHotzone)
        {
            ApplyWin32ClickThrough(false);
            ActionBadge.Classes.Set("hovered", true);
            PauseAutoClose();
        }
        else
        {
            ApplyWin32ClickThrough(true);
            ActionBadge.Classes.Set("hovered", false);
            ResumeAutoClose();
        }
    }

    private void StartAutoClose(TimeSpan delay)
    {
        _isAutoClosePaused = false;
        _autoCloseRemaining = delay;
        _autoCloseDeadline = DateTime.Now.Add(delay);
        _autoCloseTimer.Start();
    }

    private void PauseAutoClose()
    {
        if (_isAutoClosePaused) return;
        TimeSpan remaining = _autoCloseDeadline - DateTime.Now;
        _autoCloseRemaining = remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        _isAutoClosePaused = true;
    }

    private void ResumeAutoClose()
    {
        if (!_isAutoClosePaused) return;
        if (_autoCloseRemaining <= TimeSpan.Zero)
        {
            _autoCloseRemaining = TimeSpan.FromMilliseconds(500);
        }
        _autoCloseDeadline = DateTime.Now.Add(_autoCloseRemaining);
        _isAutoClosePaused = false;
    }

    private void OnAutoCloseTimerTick(object? sender, EventArgs e)
    {
        UpdateClickThroughHotzone();
        if (_isAutoClosePaused) return;

        if (_progressScale != null && _autoCloseSeconds > 0)
        {
            var remaining = _autoCloseDeadline - DateTime.Now;
            _progressScale.ScaleX = Math.Max(0, remaining.TotalMilliseconds / (_autoCloseSeconds * 1000));
        }

        if (DateTime.Now < _autoCloseDeadline) return;
        _autoCloseTimer.Stop();
        Close();
    }

    /// <summary>
    /// 根据设定的位置模式（TopCenter、BottomCenter、TopRight、BottomRight）
    /// 将窗口定位在目标显示器工作区。
    /// </summary>
    private void PositionAtScreen(string positionMode)
    {
        try
        {
            PixelPoint cursorPt = new PixelPoint(0, 0);
            if (NativeMethods.GetCursorPos(out var pt))
            {
                cursorPt = new PixelPoint(pt.X, pt.Y);
            }

            var screen = MacAware.ScreenFromPhysicalPoint(this, cursorPt) ?? Screens.Primary;
            PixelRect area;
            if (screen != null)
            {
                area = MacAware.WorkingAreaPx(screen);
                if (area.Width <= 0 || area.Height <= 0)
                {
                    area = MacAware.ScreenBoundsPx(screen);
                }
            }
            else
            {
                area = new PixelRect(0, 0, 1920, 1080);
            }

            double scale = MacAware.ScreenScaling(screen, MacAware.EffectiveScaling(this) > 0 ? MacAware.EffectiveScaling(this) : 1.0);

            double fallbackHeight = _hasPreviewText ? CardHeightFallbackDip : CompactCardHeightFallbackDip;
            // 只有"看得见的卡片"参与贴边排版；窗口比卡片四周各多出一段投影缓冲，定位时要扣回来
            double cardWidth = Math.Max(1, (Bounds.Width > 0 ? Bounds.Width : Width) - ShadowPadDip * 2);
            double cardHeight = Math.Max(1, (Bounds.Height > 0 ? Bounds.Height : fallbackHeight + ShadowPadDip * 2) - ShadowPadDip * 2);

            int pixelWidth = (int)Math.Round(cardWidth * scale);
            int pixelHeight = (int)Math.Round(cardHeight * scale);
            int pixelPad = (int)Math.Round(ShadowPadDip * scale);

            const int marginPhysical = 40;

            int cardX;
            int cardY;

            switch (AppSettings.NormalizeOcrToastPosition(positionMode))
            {
                case "TopCenter":
                    cardX = area.X + Math.Max(0, (area.Width - pixelWidth) / 2);
                    cardY = area.Y + marginPhysical;
                    break;

                case "TopRight":
                    cardX = area.X + Math.Max(0, area.Width - pixelWidth - marginPhysical);
                    cardY = area.Y + marginPhysical;
                    break;

                case "BottomRight":
                    cardX = area.X + Math.Max(0, area.Width - pixelWidth - marginPhysical);
                    cardY = area.Y + Math.Max(0, area.Height - pixelHeight - marginPhysical);
                    break;

                case "BottomCenter":
                default:
                    cardX = area.X + Math.Max(0, (area.Width - pixelWidth) / 2);
                    cardY = area.Y + Math.Max(0, area.Height - pixelHeight - marginPhysical);
                    break;
            }

            Position = MacAware.ToWindowPosition(cardX - pixelPad, cardY - pixelPad);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("OcrResultToastWindow.PositionAtScreen 定位异常：" + ex.Message);
        }
    }
}
