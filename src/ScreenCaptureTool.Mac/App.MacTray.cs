using System;
using System.Collections.Generic;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using ShapePath = Avalonia.Controls.Shapes.Path;
using Path = System.IO.Path;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ScreenCaptureTool.Core;
using ScreenCaptureTool.Core.Actions;
using ScreenCaptureTool.Platform;

namespace ScreenCaptureTool;

public partial class App
{
    private const int MacTrayCardWidth = 232;
    private const int MacTrayShadowPad = 24;
    private const int MacTrayShadowTop = 20;
    private const int MacTrayShadowBottom = 28;
    private Window? _macTrayPopup;
    private long _macTrayOpenedTick;

    private void InitializeMacTray()
    {
        try
        {
            try { TrayIcon.GetIcons(this)?.Clear(); } catch { }
            string iconPath = Path.Combine(AppContext.BaseDirectory, "tray_icon.png");
            if (!File.Exists(iconPath))
            {
                // .app 包：Contents/MacOS 只能放已签名的 Mach-O，托盘图标等资源放在 Contents/Resources。
                string resPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Resources", "tray_icon.png"));
                if (File.Exists(resPath)) iconPath = resPath;
            }
            int ok = MacNative.InitStatusItem(OnMacStatusItemClicked, iconPath);
            // 状态项窗口此刻尚未布局（frame 恒为 0,0），坐标只在弹菜单时现查（ShowMacTrayPopup）
            AppLogger.Info($"MacTray: native status item init={ok} icon={File.Exists(iconPath)}");
        }
        catch (Exception ex)
        {
            AppLogger.Error("MacTray: 初始化失败", ex);
        }
    }

    private void OnMacStatusItemClicked(int button)
    {
        AppLogger.Info("MacTray: status item clicked button=" + button);
        Dispatcher.UIThread.Post(() =>
        {
            if (button == 2)
            {
                ToggleMacTrayPopup();
            }
            else
            {
                if (_macTrayPopup != null) { CloseMacTrayPopup(); return; }
                _ = RunCaptureAsync(allowAsyncExport: true);
            }
        });
    }

    private void ToggleMacTrayPopup()
    {
        if (_macTrayPopup != null) { CloseMacTrayPopup(); return; }
        ShowMacTrayPopup();
    }

    private void CloseMacTrayPopup()
    {
        var popup = _macTrayPopup;
        _macTrayPopup = null;
        try { popup?.Close(); } catch { }
    }

    private Border MakeTrayRow(string header, string? geometry, string? gesture, Action action, string colorKey, Action? onHover)
    {
        var hover = ResolveThemeBrush("SctButtonHoverBrush");
        var iconBrush = ResolveThemeBrush(colorKey) ?? ResolveThemeBrush("SctMenuIconBrush");
        var textBrush = ResolveThemeBrush("SctTextPrimaryBrush") ?? Brushes.Black;
        var row = new Border
        {
            Height = 34,
            Padding = new Thickness(10, 0),
            CornerRadius = new CornerRadius(8),
            Background = Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("24,*,Auto") };
        if (!string.IsNullOrEmpty(geometry))
        {
            var path = new ShapePath
            {
                Data = ScreenCaptureTool.Windows.OcrIconGeometry.GetOrParseGeometry(geometry),
                Width = 16,
                Height = 16,
                Stretch = Stretch.Uniform,
                Fill = iconBrush,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            grid.Children.Add(path);
        }
        var text = new TextBlock
        {
            Text = header,
            FontSize = 13,
            Foreground = textBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        if (!string.IsNullOrEmpty(gesture))
        {
            var g = new TextBlock
            {
                Text = gesture,
                FontSize = 12,
                Foreground = ResolveThemeBrush("SctTextMutedBrush") ?? textBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(16, 0, 2, 0),
            };
            Grid.SetColumn(g, 2);
            grid.Children.Add(g);
        }
        row.Child = grid;
        row.PointerEntered += (_, _) => { if (hover != null) row.Background = hover; };
        row.PointerExited += (_, _) => row.Background = Brushes.Transparent;
        row.PointerReleased += (_, e) =>
        {
            if (e.GetCurrentPoint(row).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonReleased) return;
            e.Handled = true;
            CloseMacTrayPopup();
            Dispatcher.UIThread.Post(action);
        };
        return row;
    }

    private static string FormatMacGesture(uint modifiers, uint virtualKey)
    {
        var parts = new List<string>();
        if ((modifiers & 0x0008) != 0) parts.Add("⌃");
        if ((modifiers & 0x0002) != 0) parts.Add("⌘");
        if ((modifiers & 0x0001) != 0) parts.Add("⌥");
        if ((modifiers & 0x0004) != 0) parts.Add("⇧");
        string key = virtualKey switch
        {
            >= 0x41 and <= 0x5A => ((char)virtualKey).ToString(),
            >= 0x30 and <= 0x39 => ((char)virtualKey).ToString(),
            >= 0x70 and <= 0x7B => "F" + (virtualKey - 0x6F),
            _ => virtualKey.ToString("X"),
        };
        parts.Add(key);
        return string.Concat(parts);
    }

    private static string TrayGestureFor(string actionId, string fallback)
    {
        try
        {
            foreach (var a in ActionsStore.Load())
                if (a.Id == actionId && a.HasHotKey)
                    return FormatMacGesture(a.HotKeyModifiers, a.HotKeyVirtualKey);
        }
        catch { }
        return fallback;
    }

    private void ShowMacTrayPopup()
    {
        try
        {
            var popup = new Window
            {
                Title = "yuSnip",
                SystemDecorations = SystemDecorations.None,
                ShowInTaskbar = false,
                Topmost = true,
                CanResize = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Background = Brushes.Transparent,
                TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent },
                SizeToContent = SizeToContent.Height,
                Width = MacTrayCardWidth + MacTrayShadowPad * 2,
                Focusable = true,
            };
            popup.Styles.Add(new ScreenCaptureTool.Themes.WorkspaceTray());
            popup.Deactivated += (_, _) =>
            {
                if (Environment.TickCount64 - _macTrayOpenedTick > 180)
                    CloseMacTrayPopup();
            };
            popup.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape) { CloseMacTrayPopup(); e.Handled = true; }
            };

            var items = new StackPanel { Spacing = 1 };
            void Sep()
            {
                items.Children.Add(new Border
                {
                    Height = 1,
                    Margin = new Thickness(8, 5),
                    Background = ResolveThemeBrush("SctMenuSeparatorBrush") ?? Brushes.Gray,
                });
            }
            void Item(string header, string geometry, string? gesture, Action action, string colorKey = "SctMenuIconBrush")
                => items.Children.Add(MakeTrayRow(header, geometry, gesture, action, colorKey, null));

            string captureGesture = TrayGestureFor("builtin.capture", "⌃⌘A");
            string pinGesture = TrayGestureFor("builtin.pin", "F3");
            Item("截图", ScreenCaptureTool.Windows.OcrIconGeometry.TrayCapture, captureGesture,
                () => _ = RunCaptureAsync(allowAsyncExport: true));
            Item("贴图", ScreenCaptureTool.Windows.OcrIconGeometry.TraySticker, pinGesture, () => OnMenuStickerClick(this, EventArgs.Empty));
            Sep();
            Item("显示贴图",
                _stickersHidden ? ScreenCaptureTool.Windows.OcrIconGeometry.TrayHideStickers : ScreenCaptureTool.Windows.OcrIconGeometry.TrayShowStickers,
                null, () => OnMenuToggleStickersVisibilityClick(this, EventArgs.Empty),
                _stickersHidden ? "SctMenuIconBrush" : "SctAccentBrush");
            Item("截图历史", ScreenCaptureTool.Windows.OcrIconGeometry.TrayHistory, null, () => OnMenuCaptureHistoryClick(this, EventArgs.Empty));
            Sep();
            Item("保存目录", ScreenCaptureTool.Windows.OcrIconGeometry.TraySaveDir, null, () => OnMenuOpenSaveDirClick(this, EventArgs.Empty));
            Item("使用统计", ScreenCaptureTool.Windows.OcrIconGeometry.TrayStats, null, () => OnMenuUsageStatsClick(this, EventArgs.Empty));
            Item("主题颜色", ScreenCaptureTool.Windows.OcrIconGeometry.TrayPalette, null, () => OnMenuToggleThemeClick(this, EventArgs.Empty));
            Item("设置...", ScreenCaptureTool.Windows.OcrIconGeometry.TraySettings, null, () => OnMenuSettingsClick(this, EventArgs.Empty));
            Item("运行日志...", ScreenCaptureTool.Windows.OcrIconGeometry.TrayLog, null, () => OnMenuLogClick(this, EventArgs.Empty));
            // macOS 版暂不支持应用内更新：托盘不显示「检查更新」入口
            Item("重新启动程序", ScreenCaptureTool.Windows.OcrIconGeometry.TrayRestart, null, () => OnMenuRestartClick(this, EventArgs.Empty));
            Sep();
            Item("退出", ScreenCaptureTool.Windows.OcrIconGeometry.TrayExit, null, () => OnMenuExitClick(this, EventArgs.Empty), "SctDangerBrush");

            var card = new Border
            {
                Width = MacTrayCardWidth,
                Margin = new Thickness(MacTrayShadowPad, MacTrayShadowTop, MacTrayShadowPad, MacTrayShadowBottom),
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = ResolveThemeBrush("SctMenuBackgroundBrush") ?? Brushes.White,
                BorderBrush = ResolveThemeBrush("SctMenuBorderBrush") ?? Brushes.Gray,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(6),
                BoxShadow = new BoxShadows(new BoxShadow { Blur = 28, OffsetY = 8, Color = Color.FromArgb(70, 0, 0, 0) }),
                Child = items,
            };
            popup.Content = card;

            double cardX = 8, cardY = 44;
            int rectOk = MacNative.ysm_status_item_get_rect(out double sx, out double sy, out double sw, out double sh);
            AppLogger.Info($"MacTray: status rect ok={rectOk} rect=({sx},{sy},{sw},{sh})");
            if (rectOk != 0)
            {
                cardX = sx + sw - MacTrayCardWidth;
                cardY = sy + sh + 4;
                var primary = popup.Screens?.Primary;
                if (primary != null)
                {
                    double minX = 8;
                    double maxX = primary.WorkingArea.Width - MacTrayCardWidth - 8;
                    if (cardX < minX) cardX = minX;
                    if (cardX > maxX) cardX = maxX;
                }
            }
            popup.Position = new PixelPoint(
                (int)Math.Round(cardX - MacTrayShadowPad),
                (int)Math.Round(cardY - MacTrayShadowTop));
            _macTrayPopup = popup;
            _macTrayOpenedTick = Environment.TickCount64;
            popup.Closed += (_, _) => { if (ReferenceEquals(_macTrayPopup, popup)) _macTrayPopup = null; };
            MacNative.ysm_activate_app();
            popup.Show();
            popup.Activate();
            Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_macTrayPopup, popup)) return;
                popup.Activate();
                try
                {
                    var hwnd = popup.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                    if (hwnd != IntPtr.Zero) MacNative.ysm_window_set_level(hwnd, WindowHelper.TopmostWindowLevel);
                }
                catch { }
            }, DispatcherPriority.Background);
        }
        catch (Exception ex)
        {
            AppLogger.Error("MacTray: 显示托盘菜单失败", ex);
        }
    }
}
