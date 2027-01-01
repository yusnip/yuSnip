using System;
using System.Collections.Generic;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ScreenCaptureTool.Core;
using ScreenCaptureTool.Core.Capture;
using ScreenCaptureTool.Services;
using DrawingRectangle = System.Drawing.Rectangle;

namespace ScreenCaptureTool.Windows;

public partial class CaptureWindow
{
    private static readonly IBrush QrBoxBorderBrush = new SolidColorBrush(Color.Parse("#8E93FF"));
    private static readonly IBrush QrBoxHoverBorderBrush = Brushes.White;
    private static readonly IBrush QrBoxFillBrush = new SolidColorBrush(Color.FromArgb(0x14, 0x79, 0x7E, 0xFE));
    private static readonly IBrush QrBoxHoverFillBrush = new SolidColorBrush(Color.FromArgb(0x33, 0x79, 0x7E, 0xFE));
    private static readonly IBrush QrLinkBrush = new SolidColorBrush(Color.Parse("#797EFE"));
    private static readonly IBrush QrStatusOkBrush = new SolidColorBrush(Color.Parse("#1F7A38"));
    private static readonly IBrush QrStatusOkDarkBrush = new SolidColorBrush(Color.Parse("#34D399"));
    private static readonly IBrush QrBadgeBgBrush = new SolidColorBrush(Color.Parse("#797EFE"));

    private DispatcherTimer? _qrHideTimer;
    private DispatcherTimer? _qrStatusTimer;
    private QrScanResult? _activeQrResult;
    private int _activeQrIndex;
    private int _qrTotalCount;
    private string? _pressedQrLinkUrl;
    private Point _pressedQrLinkPos;
    private bool _qrContentHandlersAttached;
    private bool _pointerInQrBox;
    private bool _pointerInQrBubble;

    /// <summary>在遮罩上绘制识别到的二维码高亮框，悬停时弹出气泡。</summary>
    public void ShowQrScanResults(IReadOnlyList<QrScanResult> results, DrawingRectangle selectionScreenRect, bool autoOpenBubble = true)
    {
        ClearQrResults();
        if (results == null || results.Count == 0) return;

        _qrTotalCount = results.Count;
        double scale = SafeScaling;
        var virt = ScreenOrigin;

        Border? firstBox = null;
        QrScanResult? firstResult = null;

        for (int i = 0; i < results.Count; i++)
        {
            var item = results[i];
            int idx = i;
            double left = (selectionScreenRect.X - virt.X + item.Bounds.X) / scale;
            double top = (selectionScreenRect.Y - virt.Y + item.Bounds.Y) / scale;
            double width = Math.Max(20, item.Bounds.Width / scale);
            double height = Math.Max(20, item.Bounds.Height / scale);

            var box = new Border
            {
                Width = width,
                Height = height,
                CornerRadius = new CornerRadius(6),
                BorderBrush = QrBoxBorderBrush,
                BorderThickness = new Thickness(1.5),
                Background = QrBoxFillBrush,
                Cursor = new Cursor(StandardCursorType.Hand),
                Tag = item,
            };

            box.PointerEntered += (_, _) =>
            {
                _pointerInQrBox = true;
                StopQrHideTimer();
                box.Background = QrBoxHoverFillBrush;
                box.BorderBrush = QrBoxHoverBorderBrush;
                ShowQrBubble(box, item, idx);
            };
            box.PointerExited += (_, _) =>
            {
                _pointerInQrBox = false;
                box.Background = QrBoxFillBrush;
                box.BorderBrush = QrBoxBorderBrush;
                ScheduleQrHide();
            };

            Canvas.SetLeft(box, left);
            Canvas.SetTop(box, top);
            QrOverlayLayer.Children.Add(box);

            if (results.Count > 1)
            {
                var badge = new Border
                {
                    MinWidth = 16,
                    Height = 16,
                    CornerRadius = new CornerRadius(8),
                    Background = QrBadgeBgBrush,
                    Padding = new Thickness(4, 0),
                    IsHitTestVisible = false,
                    Child = new TextBlock
                    {
                        Text = (idx + 1).ToString(),
                        FontSize = 10,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = Brushes.White,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                };
                Canvas.SetLeft(badge, Math.Max(0, left - 6));
                Canvas.SetTop(badge, Math.Max(0, top - 6));
                QrOverlayLayer.Children.Add(badge);
            }

            firstBox ??= box;
            firstResult ??= item;
        }

        if (autoOpenBubble && firstBox != null && firstResult != null)
        {
            ShowQrBubble(firstBox, firstResult, 0);
        }
    }

    public void ClearQrResults()
    {
        StopQrHideTimer();
        _qrStatusTimer?.Stop();
        _pointerInQrBox = false;
        _pointerInQrBubble = false;
        _activeQrResult = null;
        _activeQrIndex = 0;
        _qrTotalCount = 0;
        _pressedQrLinkUrl = null;
        QrOverlayLayer.Children.Clear();
        QrBubble.IsVisible = false;
        QrBubbleCaret.IsVisible = false;
    }

    private void EnsureQrContentHandlers()
    {
        if (_qrContentHandlersAttached) return;
        _qrContentHandlersAttached = true;

        // SelectableTextBlock 在 PointerPressed 时会把指针捕获到自身，导致 PointerReleased 不再落到子级 TextBlock；
        // 因此在 TxtQrContent 自身的 Tunnel 阶段接住松手事件，位移 < 5px 视为点击跳转，否则放行划选。
        TxtQrContent.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            if (string.IsNullOrEmpty(_pressedQrLinkUrl)) return;
            string url = _pressedQrLinkUrl;
            _pressedQrLinkUrl = null;
            Point relPos = e.GetPosition(TxtQrContent);
            if (Math.Abs(relPos.X - _pressedQrLinkPos.X) < 5 && Math.Abs(relPos.Y - _pressedQrLinkPos.Y) < 5)
            {
                e.Handled = true;
                OpenQrUrlAndMaybeExit(url);
            }
        }, RoutingStrategies.Tunnel);

        TxtQrContent.AddHandler(InputElement.PointerCaptureLostEvent, (_, _) =>
        {
            _pressedQrLinkUrl = null;
        }, RoutingStrategies.Tunnel);
    }

    private void ShowQrBubble(Border box, QrScanResult result, int index)
    {
        EnsureQrContentHandlers();
        _activeQrResult = result;
        _activeQrIndex = index;
        _pressedQrLinkUrl = null;
        ResetQrStatusLabel();

        var inlines = TxtQrContent.Inlines;
        inlines?.Clear();

        foreach (var seg in QrCodeService.ParseSegments(result.Text))
        {
            if (string.IsNullOrEmpty(seg.Url))
            {
                inlines?.Add(new Run(seg.Text));
            }
            else
            {
                string targetUrl = seg.Url;
                var linkText = new TextBlock
                {
                    Text = seg.Text,
                    FontSize = 13,
                    Foreground = QrLinkBrush,
                    TextDecorations = TextDecorations.Underline,
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Background = Brushes.Transparent,
                };
                ToolTip.SetTip(linkText, targetUrl);

                linkText.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
                {
                    if (!e.GetCurrentPoint(linkText).Properties.IsLeftButtonPressed) return;
                    _pressedQrLinkUrl = targetUrl;
                    _pressedQrLinkPos = e.GetPosition(TxtQrContent);
                }, RoutingStrategies.Tunnel);

                inlines?.Add(new InlineUIContainer(linkText) { BaselineAlignment = BaselineAlignment.Baseline });
            }
        }

        QrBubble.IsVisible = true;
        Size bubbleSize = LayoutMetrics.MeasureNow(QrBubble);

        double boxLeft = Canvas.GetLeft(box);
        double boxTop = Canvas.GetTop(box);
        double boxCenterX = boxLeft + box.Width / 2;
        double canvasW = OverlayCanvas.Bounds.Width > 0 ? OverlayCanvas.Bounds.Width : Width;
        double canvasH = OverlayCanvas.Bounds.Height > 0 ? OverlayCanvas.Bounds.Height : Height;

        double bubbleLeft = Math.Clamp(boxCenterX - bubbleSize.Width / 2, 12, Math.Max(12, canvasW - bubbleSize.Width - 12));
        bool placeBelow = (boxTop + box.Height + 10 + bubbleSize.Height) <= canvasH - 12;
        double bubbleTop = placeBelow
            ? boxTop + box.Height + 8
            : Math.Max(12, boxTop - bubbleSize.Height - 8);

        Canvas.SetLeft(QrBubble, bubbleLeft);
        Canvas.SetTop(QrBubble, bubbleTop);

        double caretX = Math.Clamp(boxCenterX - 4.5, bubbleLeft + 10, bubbleLeft + bubbleSize.Width - 19);
        double caretY = placeBelow ? bubbleTop - 4.5 : bubbleTop + bubbleSize.Height - 4.5;
        Canvas.SetLeft(QrBubbleCaret, caretX);
        Canvas.SetTop(QrBubbleCaret, caretY);
        QrBubbleCaret.BorderThickness = placeBelow ? new Thickness(1, 1, 0, 0) : new Thickness(0, 0, 1, 1);
        QrBubbleCaret.IsVisible = true;
    }

    private void ResetQrStatusLabel()
    {
        _qrStatusTimer?.Stop();
        QrStatusIcon.IsVisible = true;
        TxtQrStatus.ClearValue(TextBlock.ForegroundProperty);
        TxtQrStatus.Text = _qrTotalCount > 1 ? $"二维码 · {_activeQrIndex + 1}/{_qrTotalCount}" : "二维码";
    }

    private void OnQrBubblePointerEntered(object? sender, PointerEventArgs e)
    {
        _pointerInQrBubble = true;
        StopQrHideTimer();
    }

    private void OnQrBubblePointerExited(object? sender, PointerEventArgs e)
    {
        _pointerInQrBubble = false;
        ScheduleQrHide();
    }

    private void ScheduleQrHide()
    {
        if (_pointerInQrBox || _pointerInQrBubble) return;
        _qrHideTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _qrHideTimer.Tick -= OnQrHideTimerTick;
        _qrHideTimer.Tick += OnQrHideTimerTick;
        _qrHideTimer.Stop();
        _qrHideTimer.Start();
    }

    private void StopQrHideTimer() => _qrHideTimer?.Stop();

    private void OnQrHideTimerTick(object? sender, EventArgs e)
    {
        _qrHideTimer?.Stop();
        if (_pointerInQrBox || _pointerInQrBubble) return;
        QrBubble.IsVisible = false;
        QrBubbleCaret.IsVisible = false;
    }

    private void OnQrCopyClick(object? sender, RoutedEventArgs e)
    {
        if (_activeQrResult == null) return;
        string text = string.IsNullOrEmpty(TxtQrContent.SelectedText) ? _activeQrResult.Text : TxtQrContent.SelectedText;
        if (!string.IsNullOrEmpty(text))
        {
            ClipboardService.SetText(text);
            if (AppSettings.Current.QrExitCaptureOnAction)
            {
                StickerToastWindow.Show("已复制二维码内容");
                CancelRequested?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                ShowQrInlineStatus("✓ 已复制");
                StickerToastWindow.Show("已复制二维码内容");
            }
        }
    }

    private void OnQrClearClick(object? sender, RoutedEventArgs e) => ClearQrResults();

    private void OpenQrUrlAndMaybeExit(string url)
    {
        OpenQrUrl(url);
        if (AppSettings.Current.QrExitCaptureOnAction)
        {
            CancelRequested?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            ShowQrInlineStatus("✓ 已在后台打开");
            StickerToastWindow.Show("已在后台打开链接（完成或按 Esc 退出截图后查看）");
        }
    }

    private void ShowQrInlineStatus(string message)
    {
        QrStatusIcon.IsVisible = false;
        bool isDark = ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
        TxtQrStatus.Foreground = isDark ? QrStatusOkDarkBrush : QrStatusOkBrush;
        TxtQrStatus.Text = message;
        _qrStatusTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.2) };
        _qrStatusTimer.Tick -= OnQrStatusTimerTick;
        _qrStatusTimer.Tick += OnQrStatusTimerTick;
        _qrStatusTimer.Stop();
        _qrStatusTimer.Start();
    }

    private void OnQrStatusTimerTick(object? sender, EventArgs e) => ResetQrStatusLabel();

    private static void OpenQrUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLogger.Warn("CaptureWindow.OpenQrUrl: 打开链接失败：" + ex.Message);
        }
    }
}
