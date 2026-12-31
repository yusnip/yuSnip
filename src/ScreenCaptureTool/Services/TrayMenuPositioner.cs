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
/// 托盘右键菜单原位稳锚定位（Issue #146）。
///
/// 背景：Avalonia 11.2.8 的 <c>TrayIconImpl.OnRightClicked()</c> 先把 <c>TrayPopupRoot.Position</c>
/// 设为光标位置再 <c>Show()</c>，而 <c>TrayPopupRoot.ArrangeCore()</c> 每次重排都会把当前
/// <c>Position</c> 重新当成锚点喂给 <c>ManagedPopupPositioner.Update</c>（且硬编码使用主屏缩放），
/// 导致菜单在多次重排、多屏异 DPI、图标偏左或「∧」折叠区点击时发生漂移。
///
/// 这里在右键瞬间快照光标物理坐标与目标屏真实工作区/缩放，通过公开的
/// <see cref="Win32Properties.AddWndProcHookCallback"/> 拦截 <c>WM_WINDOWPOSCHANGING</c>，
/// 在窗口落屏前把本次弹出锁死在贴近点击位置的一次性稳锚点上：
/// 既跟手又零漂移、零闪跳、零私有反射、NativeAOT 安全。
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

        bool hasCursor = TryResolveAnchorCursor(out System.Drawing.Point anchorPt);
        System.Drawing.Point? anchorCursor = hasCursor ? anchorPt : null;
        if (hasCursor)
        {
            (monitor, work) = MonitorHelper.GetMonitorAndWorkAreaForRegion(new Rectangle(anchorPt.X, anchorPt.Y, 1, 1));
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
                double? screenScaling = trayRoot.Screens?.ScreenFromPoint(new PixelPoint(anchorPt.X, anchorPt.Y))?.Scaling;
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

                var (targetX, targetY) = ComputeAnchoredPosition(monitor, work, anchorCursor, width, height, marginPx);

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

    /// <summary>
    /// 优先取右键物理按下瞬间的坐标（避免 MyDockFinder 转发与快速移鼠导致菜单跟随新光标），
    /// 其次取当前消息产生时刻坐标，最后才回退到实时 GetCursorPos。
    /// </summary>
    private static bool TryResolveAnchorCursor(out System.Drawing.Point pt)
    {
        if (GlobalMouseActionService.TryGetRecentPhysicalRightDown(600, out var rdown)
            && MonitorHelper.GetMonitorInfoAtPoint(rdown.X, rdown.Y).HasValue)
        {
            pt = rdown;
            return true;
        }
        if (NativeMethods.TryGetFreshMessagePos(out var msgPt, maxAgeMs: 250)
            && MonitorHelper.GetMonitorInfoAtPoint(msgPt.X, msgPt.Y).HasValue)
        {
            pt = new System.Drawing.Point(msgPt.X, msgPt.Y);
            return true;
        }
        if (NativeMethods.GetCursorPos(out var curPt))
        {
            pt = new System.Drawing.Point(curPt.X, curPt.Y);
            return true;
        }
        pt = default;
        return false;
    }

    /// <summary>
    /// 按右键快照光标、目标显示器及工作区计算原位稳锚坐标（物理像素）。
    /// - 有光标：贴近任务栏或折叠区点击点弹出，靠工作区边缘自动贴齐，不溢出；
    /// - 无光标（兜底）：回退到任务栏托盘角（顶部→右上、左侧→左下、其余→右下）。
    /// </summary>
    internal static (int X, int Y) ComputeAnchoredPosition(
        Rectangle monitor,
        Rectangle work,
        System.Drawing.Point? cursor,
        int menuWidth,
        int menuHeight,
        int marginPx)
    {
        if (work.Width <= 0 || work.Height <= 0)
            work = monitor;

        int x;
        int y;

        if (!cursor.HasValue)
        {
            bool bottomBar = monitor.Bottom - work.Bottom > 0;
            bool topBar = work.Top - monitor.Top > 0;
            bool leftBar = work.Left - monitor.Left > 0;
            bool rightBar = monitor.Right - work.Right > 0;

            if (topBar && !bottomBar)
            {
                x = work.Right - menuWidth - marginPx;
                y = work.Top + marginPx;
            }
            else if (leftBar && !rightBar && !bottomBar)
            {
                x = work.Left + marginPx;
                y = work.Bottom - menuHeight - marginPx;
            }
            else
            {
                x = work.Right - menuWidth - marginPx;
                y = work.Bottom - menuHeight - marginPx;
            }
        }
        else
        {
            System.Drawing.Point pt = cursor.Value;

            if (pt.Y >= work.Bottom)
            {
                // 底部任务栏：菜单底边紧贴任务栏上方（不受图标内上下点击像素波动影响）
                y = work.Bottom - menuHeight - marginPx;
            }
            else if (pt.Y < work.Top)
            {
                // 顶部任务栏：菜单顶边紧贴任务栏下方
                y = work.Top + marginPx;
            }
            else
            {
                // 工作区内部（如 Windows 11「∧」折叠托盘区或自动隐藏任务栏）：优先向上展开
                int aboveY = pt.Y - menuHeight - marginPx;
                y = aboveY >= work.Top + marginPx ? aboveY : pt.Y + marginPx;
            }

            if (pt.X < work.Left)
            {
                // 左侧任务栏：紧贴任务栏右侧
                x = work.Left + marginPx;
            }
            else if (pt.X >= work.Right)
            {
                // 右侧任务栏：紧贴任务栏左侧
                x = work.Right - menuWidth - marginPx;
            }
            else
            {
                // 以点击点水平居中，后续由安全钳制自然贴紧工作区左右边缘
                x = pt.X - menuWidth / 2;
            }
        }

        int minX = work.Left + marginPx;
        int maxX = Math.Max(minX, work.Right - menuWidth - marginPx);
        int minY = work.Top + marginPx;
        int maxY = Math.Max(minY, work.Bottom - menuHeight - marginPx);

        return (Math.Clamp(x, minX, maxX), Math.Clamp(y, minY, maxY));
    }
}
