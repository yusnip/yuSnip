using System;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using ScreenCaptureTool.Core;
using ScreenCaptureTool.Platform;

namespace ScreenCaptureTool.Services;

/// <summary>
/// 托盘右键菜单固定到所选显示器的任务栏角落（Issue #146）。
///
/// 背景：Avalonia 11.2.8 的 <c>TrayIconImpl.OnRightClicked()</c> 先把 <c>TrayPopupRoot.Position</c>
/// 设为光标位置再 <c>Show()</c>，而 <c>TrayPopupRoot.ArrangeCore()</c> 每次重排都会把当前
/// <c>Position</c> 重新当成锚点喂给 <c>ManagedPopupPositioner.Update</c>（且硬编码使用主屏缩放），
/// 导致菜单在多次重排、多屏异 DPI、图标偏左或「∧」折叠区点击时发生漂移。
///
/// 右键位置只决定显示器与缩放。每次 WM_WINDOWPOSCHANGING 都按工作区和菜单实际大小
/// 重新计算同一个边角，避免点击位置、菜单宽度或折叠区位置改变定位基准。
/// </summary>
internal static class TrayMenuPositioner
{
    private const double AnchorMarginDip = 8.0;

    private static readonly ConditionalWeakTable<Window, Win32Properties.CustomWndProcHookCallback> Attached = new();

    internal static void Attach(Window trayRoot)
    {
        if (Attached.TryGetValue(trayRoot, out _)) return;

        // 快照右键时刻所在的光标位置、显示器与工作区（物理像素）
        Rectangle monitor;
        Rectangle work;
        double scaling = 1.0;
        bool hasScreenScaling = false;

        bool hasCursor = NativeMethods.GetCursorPos(out NativeMethods.POINT pt);
        if (hasCursor)
        {
            (monitor, work) = MonitorHelper.GetMonitorAndWorkAreaForRegion(new Rectangle(pt.X, pt.Y, 1, 1));
        }
        else
        {
            monitor = MonitorHelper.GetPrimaryMonitor();
            (_, work) = MonitorHelper.GetMonitorAndWorkAreaForRegion(monitor);
        }

        try
        {
            if (hasCursor)
            {
                double? screenScaling = trayRoot.Screens?.ScreenFromPoint(new PixelPoint(pt.X, pt.Y))?.Scaling;
                if (screenScaling is > 0)
                {
                    scaling = screenScaling.Value;
                    hasScreenScaling = true;
                }
            }
        }
        catch
        {
            // NameProperty.Changed 极早期 Screens 可能尚未就绪，退回 DesktopScaling
        }

        if (!hasScreenScaling)
        {
            double desktopScaling = trayRoot.DesktopScaling;
            if (desktopScaling > 0) scaling = desktopScaling;
        }

        int marginPx = Math.Max(4, (int)Math.Round(AnchorMarginDip * scaling));

        Win32Properties.CustomWndProcHookCallback callback = (IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (msg != NativeMethods.WM_WINDOWPOSCHANGING || lParam == IntPtr.Zero)
                return IntPtr.Zero;

            try
            {
                var wp = Marshal.PtrToStructure<NativeMethods.WINDOWPOS>(lParam);
                if ((wp.flags & NativeMethods.SWP_HIDEWINDOW) != 0)
                    return IntPtr.Zero;

                int width;
                int height;
                bool hasCurrentRect = false;
                NativeMethods.RECT currentRect = default;

                if ((wp.flags & NativeMethods.SWP_NOSIZE) == 0 && wp.cx > 0 && wp.cy > 0)
                {
                    width = wp.cx;
                    height = wp.cy;
                }
                else
                {
                    hasCurrentRect = NativeMethods.GetWindowRect(hWnd, out currentRect);
                    if (!hasCurrentRect || currentRect.Width <= 0 || currentRect.Height <= 0)
                        return IntPtr.Zero;
                    width = currentRect.Width;
                    height = currentRect.Height;
                }

                var (targetX, targetY) = ComputeAnchoredPosition(monitor, work, width, height, marginPx);

                bool changingPosOrSize = (wp.flags & (NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE))
                    != (NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE);
                bool showing = (wp.flags & NativeMethods.SWP_SHOWWINDOW) != 0;

                if (!changingPosOrSize && !showing)
                {
                    if (!hasCurrentRect)
                        hasCurrentRect = NativeMethods.GetWindowRect(hWnd, out currentRect);
                    if (!hasCurrentRect || (currentRect.Left == targetX && currentRect.Top == targetY))
                        return IntPtr.Zero;
                }

                wp.x = targetX;
                wp.y = targetY;
                wp.flags &= ~NativeMethods.SWP_NOMOVE;
                Marshal.StructureToPtr(wp, lParam, fDeleteOld: false);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("TrayMenuPositioner: 定位修正失败: " + ex.Message);
            }

            return IntPtr.Zero;
        };

        try
        {
            Win32Properties.AddWndProcHookCallback(trayRoot, callback);
            Attached.Add(trayRoot, callback);
            trayRoot.Closed += (_, _) =>
            {
                try
                {
                    Win32Properties.RemoveWndProcHookCallback(trayRoot, callback);
                    Attached.Remove(trayRoot);
                }
                catch { }
            };
        }
        catch (Exception ex)
        {
            AppLogger.Warn("TrayMenuPositioner: 注册 WndProcHook 失败: " + ex.Message);
        }
    }

    /// <summary>物理像素坐标。顶部任务栏靠右上，左侧靠左下，其余靠右下。</summary>
    internal static (int X, int Y) ComputeAnchoredPosition(
        Rectangle monitor, Rectangle work, int menuWidth, int menuHeight, int marginPx)
    {
        if (work.Width <= 0 || work.Height <= 0) work = monitor;

        bool bottomBar = work.Bottom < monitor.Bottom;
        bool topBar = !bottomBar && work.Top > monitor.Top;
        bool leftBar = !bottomBar && !topBar && work.Left > monitor.Left && work.Right == monitor.Right;

        // 工作区较小时先收掉边距，尽量让菜单完整可见。
        int availableX = Math.Max(0, work.Width - menuWidth);
        int availableY = Math.Max(0, work.Height - menuHeight);
        int insetX = Math.Min(marginPx, availableX / 2);
        int insetY = Math.Min(marginPx, availableY / 2);
        return (work.Left + (leftBar ? insetX : availableX - insetX),
                work.Top + (topBar ? insetY : availableY - insetY));
    }
}
