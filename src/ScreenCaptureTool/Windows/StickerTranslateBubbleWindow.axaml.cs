using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using ScreenCaptureTool.Core;
using ScreenCaptureTool.Services;

namespace ScreenCaptureTool.Windows;

/// <summary>
/// 贴图划词翻译的独立不激活气泡窗（<c>WS_EX_NOACTIVATE</c>）：
/// 脱离贴图窗口边界独立浮起，解决小尺寸/窄矮贴图下译文气泡被窗体裁切的问题，
/// 且滚轮可直接滚动长译文而不误触发贴图缩放。
/// </summary>
public partial class StickerTranslateBubbleWindow : Window
{
    public const double HostPadLeftDip = 18;
    public const double HostPadTopDip = 14;
    public const double MaxCardWidthDip = 340;
    public const double MaxScrollHeightDip = 180;

    private string _currentText = "";
    private string _metaLabel = "";
    private bool _canCopy;
    private int _copyFeedbackVersion;
    private PixelRect _cardScreenRect;
    private IntPtr _subclassedHwnd;

    public event Action? BubblePointerEntered;
    public event Action? BubblePointerExited;
    public event Action? CloseMarkRequested;

    public StickerTranslateBubbleWindow()
    {
        InitializeComponent();
        Opened += (_, _) => EnsureNoActivateStyle();
        Closing += (_, _) => ReleaseHitTestSubclass();
        Closed += (_, _) => ReleaseHitTestSubclass();
    }

    public void SetCardScreenRect(PixelRect rect) => _cardScreenRect = rect;

    public bool ContainsScreenPoint(int x, int y)
        => IsVisible && _cardScreenRect.Width > 0 && _cardScreenRect.Height > 0
           && x >= _cardScreenRect.X && x <= _cardScreenRect.Right
           && y >= _cardScreenRect.Y && y <= _cardScreenRect.Bottom;

    public void EnsureNoActivateStyle()
    {
        try
        {
            IntPtr hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (hwnd == IntPtr.Zero) return;
            ScreenCaptureTool.Platform.WindowHelper.MakeToolWindowNoActivate(hwnd, transparent: false);
            // 仅可见卡片区域响应命中，周围 18/14/18/22 透明阴影区全部 HTTRANSPARENT 穿透，
            // 防止顶部阴影区覆盖贴图上的紫点导致 PointerExited → 180ms 隐藏 → PointerEntered 死循环闪烁。
            if (ScreenCaptureTool.Platform.WindowHelper.MakeSelectiveHitTestTransparent(hwnd, IsScreenPointInCard))
            {
                _subclassedHwnd = hwnd;
            }
        }
        catch { }
    }

    private bool IsScreenPointInCard(int x, int y)
        => _cardScreenRect.Width > 0 && _cardScreenRect.Height > 0
           && x >= _cardScreenRect.X && x <= _cardScreenRect.Right
           && y >= _cardScreenRect.Y && y <= _cardScreenRect.Bottom;

    private void ReleaseHitTestSubclass()
    {
        if (_subclassedHwnd != IntPtr.Zero)
        {
            ScreenCaptureTool.Platform.WindowHelper.ReleaseSelectiveHitTestTransparent(_subclassedHwnd);
            _subclassedHwnd = IntPtr.Zero;
        }
    }

    public void SyncTheme(ThemeVariant? variant)
    {
        if (variant != null && RequestedThemeVariant != variant)
        {
            RequestedThemeVariant = variant;
        }
    }

    public void SetContent(bool busy, string text, bool isError, string metaText, bool resetScroll)
    {
        _currentText = text ?? "";
        _metaLabel = metaText ?? "";
        _canCopy = !busy && !isError && !string.IsNullOrEmpty(_currentText);
        _copyFeedbackVersion++;

        TranslateLoadingRow.IsVisible = busy;
        TranslateBubbleScroll.IsVisible = !busy;
        TranslateMetaRow.IsVisible = !busy && !isError;

        if (!busy)
        {
            TranslateBubbleText.Text = _currentText;
            TranslateBubbleText.Classes.Set("translationBarError", isError);
            TranslateMetaText.Text = _metaLabel;
            if (resetScroll) TranslateBubbleScroll.Offset = default;
        }
    }

    public Size MeasureCard(double maxWidthDip, double maxScrollHeightDip)
    {
        double clampedW = Math.Clamp(maxWidthDip, 140, MaxCardWidthDip);
        BubbleCard.MaxWidth = clampedW;
        TranslateBubbleText.MaxWidth = Math.Max(80, clampedW - 26);
        TranslateBubbleScroll.MaxHeight = Math.Clamp(maxScrollHeightDip, 60, MaxScrollHeightDip);
        return LayoutMetrics.MeasureNow(BubbleCard);
    }

    public void ApplyCaret(double caretLeftDip, double cardHeightDip, bool bubbleAbove)
    {
        BubbleCaret.Margin = new Thickness(caretLeftDip, bubbleAbove ? cardHeightDip - 4.5 : -4.5, 0, 0);
        BubbleCaret.BorderThickness = bubbleAbove ? new Thickness(0, 0, 1, 1) : new Thickness(1, 1, 0, 0);
    }

    private void OnHostPointerEntered(object? sender, PointerEventArgs e) => BubblePointerEntered?.Invoke();

    private void OnHostPointerExited(object? sender, PointerEventArgs e) => BubblePointerExited?.Invoke();

    private async void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (!_canCopy) return;
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard == null) return;
            await clipboard.SetTextAsync(_currentText);
            int ver = ++_copyFeedbackVersion;
            TranslateMetaText.Text = "已复制";
            await Task.Delay(1200);
            if (_copyFeedbackVersion == ver) TranslateMetaText.Text = _metaLabel;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("划词译文复制失败: " + ex.Message);
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        CloseMarkRequested?.Invoke();
    }
}
