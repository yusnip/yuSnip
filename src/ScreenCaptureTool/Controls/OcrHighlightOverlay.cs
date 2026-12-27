using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Rendering;
using ScreenCaptureTool.Core.Capture;
using ScreenCaptureTool.Core.Translation;

namespace ScreenCaptureTool.Controls;

/// <summary>
/// OCR 文本多边形高亮控件：叠加在原图上方，按 RapidOCR 4 顶点多边形绘制各识别框的可交互高亮。
/// - 缩放自适应：Polygon 为原图像素坐标，渲染/命中时乘 <see cref="Scale"/>（由 OcrWindow.ApplyScale 同步设置）；
/// - 状态分层（优先级）：选中（品牌紫实底描边）＞ 悬停（品牌紫半透明）＞ 已改（编辑橙）＞ 低置信度（警告红虚线）；
///   常规无状态框不绘制（原图纯净），仅 LinkageEnabled 时响应悬停；
/// - 命中检测：点在多边形内（射线法），指针坐标 / Scale 还原到原图像素空间；
/// - 交互：PointerPressed 不拦截（让 CanvasHost 冒泡启动平移候选）；PointerReleased 时
///   位移小于阈值且命中判定为点击 → 触发 <see cref="BoxClicked"/>（与拖拽平移互不干扰）。
/// - 命中测试：实现 <see cref="ICustomHitTest"/> 按识别框多边形精确命中——
///   Avalonia 组合渲染器默认「无绘制内容的控件不可命中」，而本控件常规无状态框不绘制（空 DrawList），
///   若不接管命中判定，鼠标悬停原图时事件全部落到下层 Image，悬停/点击联动将完全失效
///   （仅在恰好存在低置信度/已改等绘制内容时短暂可用，形成时好时坏的假象）。
/// </summary>
public sealed class OcrHighlightOverlay : Control, ICustomHitTest
{
    // 原型配色（与 OcrWindow/OcrLineItem 保持一致）
    private static readonly IBrush BrushAccent = new SolidColorBrush(Color.FromRgb(66, 25, 242));             // #4219F2
    private static readonly IBrush BrushAccentLine = new SolidColorBrush(Color.FromArgb(140, 66, 25, 242));    // rgba(66,25,242,.55)
    private static readonly IBrush BrushAccentSoft = new SolidColorBrush(Color.FromArgb(36, 66, 25, 242));    // rgba(66,25,242,.14) 点击选中
    private static readonly IBrush BrushAccentHoverSoft = new SolidColorBrush(Color.FromArgb(16, 66, 25, 242)); // rgba(66,25,242,.06) 仅悬浮（轻于选中，区分点击/未点击）
    private static readonly IBrush BrushEdit = new SolidColorBrush(Color.FromRgb(232, 134, 43));             // #E8862B
    private static readonly IBrush BrushEditSoft = new SolidColorBrush(Color.FromArgb(30, 232, 134, 43));    // rgba(232,134,43,.12)
    private static readonly IBrush BrushWarn = new SolidColorBrush(Color.FromArgb(170, 214, 79, 79));        // 低置信度警告红

    private static readonly DashStyle WarnDash = new DashStyle([3, 2], 0);
    private static readonly Cursor CursorHand = new(StandardCursorType.Hand);

    /// <summary>低置信度阈值（低于此值绘制警告虚线框）。</summary>
    private const float LowScoreThreshold = 0.6f;

    /// <summary>按下→松开位移超过该值视为拖拽平移而非点击。</summary>
    private const double ClickMoveThreshold = 5.0;

    private IReadOnlyList<OcrResultBox>? _boxes;
    private HashSet<int>? _editedIndices;
    private HashSet<int>? _hoverIndices;
    private HashSet<int>? _selectedIndices;
    private int _hoverIndex = -1;
    private int _selectedIndex = -1;
    private bool _linkageEnabled = true;
    private bool _pressCandidate;
    private Point _pressPos;

    /// <summary>显示缩放比例（原图像素 → 控件本地坐标）。</summary>
    public double Scale { get; set; } = 1.0;

    /// <summary>合并模式下将多框高亮绘制为 1 个干净的整段圆角外框（默认 false，不影响 OcrWindow 逐行模式）。</summary>
    public bool MergeMultiBoxAsGroupFrame { get; set; }

    /// <summary>悬停命中的框索引（-1 = 无）。</summary>
    public int HoverIndex
    {
        get => _hoverIndex;
        set
        {
            if (_hoverIndex == value) return;
            _hoverIndex = value;
            InvalidateVisual();
        }
    }

    /// <summary>选中的框索引（-1 = 无；由右侧卡片选中联动驱动）。</summary>
    public int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            if (_selectedIndex == value) return;
            _selectedIndex = value;
            InvalidateVisual();
        }
    }

    /// <summary>设置多框悬停高亮索引集合（null 或空表示清空；不触发 BoxHoverChanged 事件）。</summary>
    public void SetHoverIndices(IReadOnlyCollection<int>? indices)
    {
        if (indices == null || indices.Count == 0)
        {
            if (_hoverIndices == null && _hoverIndex == -1) return;
            _hoverIndices = null;
            _hoverIndex = -1;
        }
        else
        {
            _hoverIndices = new HashSet<int>(indices);
            _hoverIndex = -1;
        }
        InvalidateVisual();
    }

    /// <summary>设置多框选中高亮索引集合（null 或空表示清空）。</summary>
    public void SetSelectedIndices(IReadOnlyCollection<int>? indices)
    {
        if (indices == null || indices.Count == 0)
        {
            if (_selectedIndices == null && _selectedIndex == -1) return;
            _selectedIndices = null;
            _selectedIndex = -1;
        }
        else
        {
            _selectedIndices = new HashSet<int>(indices);
            _selectedIndex = -1;
        }
        InvalidateVisual();
    }

    /// <summary>联动高亮开关（关闭时不绘制悬停态且不响应命中交互）。</summary>
    public bool LinkageEnabled
    {
        get => _linkageEnabled;
        set
        {
            if (_linkageEnabled == value) return;
            _linkageEnabled = value;
            if (!value)
            {
                _hoverIndices = null;
                HoverIndex = -1;
            }
            InvalidateVisual();
        }
    }

    /// <summary>悬停框变化（参数为框索引，-1 = 离开）。</summary>
    public event Action<int>? BoxHoverChanged;

    /// <summary>点击框（参数为框索引；仅在未拖拽平移时触发）。</summary>
    public event Action<int>? BoxClicked;

    /// <summary>设置识别框列表（新 OCR 内容到达时整体替换，并复位交互状态）。</summary>
    public void SetBoxes(IReadOnlyList<OcrResultBox>? boxes)
    {
        _boxes = boxes;
        _editedIndices = null;
        _hoverIndices = null;
        _selectedIndices = null;
        _hoverIndex = -1;
        _selectedIndex = -1;
        InvalidateVisual();
        // [OcrHover] 临时排查：boxes 送达快照（悬停完全无日志时区分「事件未到达」与「无识别框」）
        if (ScreenCaptureTool.Core.AppLogger.DetailedLoggingEnabled)
            ScreenCaptureTool.Core.AppLogger.Debug($"[OcrHover] SetBoxes count={boxes?.Count ?? 0}");
    }

    /// <summary>设置已改行的高亮索引集合（null = 清空；编辑橙整块点亮）。</summary>
    public void SetEditedIndices(HashSet<int>? indices)
    {
        _editedIndices = indices;
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_boxes is not { Count: > 0 }) return;

        int hit = HitTestIndex(e.GetPosition(this));
        if (hit != _hoverIndex)
        {
            _hoverIndex = hit;
            if (_linkageEnabled) BoxHoverChanged?.Invoke(hit);
            InvalidateVisual();
            // [OcrHover] 临时排查：悬停命中变化（无任何日志=事件未到达本控件；hit 恒 -1=Scale/命中测试错位）
            if (ScreenCaptureTool.Core.AppLogger.DetailedLoggingEnabled)
            {
                var pos = e.GetPosition(this);
                ScreenCaptureTool.Core.AppLogger.Debug(
                    $"[OcrHover] overlay悬停变化 hit={hit} boxes={_boxes.Count} scale={Scale:0.###} pos=({pos.X:0},{pos.Y:0}) linkage={_linkageEnabled} size=({Bounds.Width:0}x{Bounds.Height:0})");
            }
        }
        Cursor = hit >= 0 && _linkageEnabled ? CursorHand : Cursor.Default;
        e.Handled = false;   // 不拦截，滚动平移手势继续冒泡
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        // 不设置 Handled：让 CanvasHost 冒泡收到 Pressed 启动平移候选（拖拽平移依赖此路径）
        _pressCandidate = true;
        _pressPos = e.GetPosition(this);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_pressCandidate) return;
        _pressCandidate = false;

        // 位移超过阈值 = 拖拽平移，不算点击
        var pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _pressPos.X) > ClickMoveThreshold ||
            Math.Abs(pos.Y - _pressPos.Y) > ClickMoveThreshold) return;

        int hit = HitTestIndex(pos);
        if (hit >= 0)
        {
            if (_linkageEnabled)
            {
                BoxClicked?.Invoke(hit);
                e.Handled = true;
            }
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hoverIndex != -1 || _hoverIndices != null)
        {
            _hoverIndex = -1;
            _hoverIndices = null;
            if (_linkageEnabled) BoxHoverChanged?.Invoke(-1);
            InvalidateVisual();
        }
        Cursor = Cursor.Default;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_boxes is not { Count: > 0 }) return;
        double scale = Scale > 0 ? Scale : 1.0;

        if (MergeMultiBoxAsGroupFrame)
        {
            if (_selectedIndices is { Count: > 0 })
                DrawGroupFrame(context, _selectedIndices, scale, isSelected: true);
            if (_linkageEnabled && _hoverIndices is { Count: > 0 } && !SetsEqual(_hoverIndices, _selectedIndices))
                DrawGroupFrame(context, _hoverIndices, scale, isSelected: false);

            for (int i = 0; i < _boxes.Count; i++)
            {
                var box = _boxes[i];
                if (box.Polygon is not { Length: >= 3 }) continue;
                bool edited = _editedIndices != null && _editedIndices.Contains(i);
                bool lowScore = box.Score < LowScoreThreshold;
                if (!edited && !lowScore) continue;
                DrawSinglePolygon(context, box.Polygon, scale, selected: false, hovered: false, edited, lowScore);
            }
            return;
        }

        for (int i = 0; i < _boxes.Count; i++)
        {
            var box = _boxes[i];
            if (box.Polygon is not { Length: >= 3 }) continue;

            bool selected = i == _selectedIndex || (_selectedIndices != null && _selectedIndices.Contains(i));
            bool hovered = (i == _hoverIndex || (_hoverIndices != null && _hoverIndices.Contains(i))) && _linkageEnabled;
            bool edited = _editedIndices != null && _editedIndices.Contains(i);
            bool lowScore = box.Score < LowScoreThreshold;

            // 常规无状态框不绘制（原图纯净）；状态优先级：选中 > 悬停 > 已改 > 低置信度
            if (!selected && !hovered && !edited && !lowScore) continue;

            DrawSinglePolygon(context, box.Polygon, scale, selected, hovered, edited, lowScore);
        }
    }

    private static bool SetsEqual(HashSet<int> a, HashSet<int>? b)
        => b != null && a.Count == b.Count && a.SetEquals(b);

    private void DrawGroupFrame(DrawingContext context, HashSet<int> indices, double scale, bool isSelected)
    {
        if (_boxes is not { Count: > 0 }) return;
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        double sumX = 0, sumY = 0;
        int ptCount = 0;
        double weightSum = 0, weightedAngSum = 0;
        float minAng = float.MaxValue, maxAng = float.MinValue;
        bool any = false;

        foreach (int idx in indices)
        {
            if (idx < 0 || idx >= _boxes.Count) continue;
            var poly = _boxes[idx].Polygon;
            if (poly is not { Length: >= 3 }) continue;
            float ang = OrientedGeometry.EstimateRawAngleDeg(poly, isVertical: false);
            var (pw, _) = OrientedGeometry.MeasurePolygonSize(poly, _boxes[idx].Bounds, isVertical: false);
            double w = Math.Max(1.0, pw);
            weightSum += w;
            weightedAngSum += ang * w;
            if (ang < minAng) minAng = ang;
            if (ang > maxAng) maxAng = ang;

            for (int k = 0; k < poly.Length; k++)
            {
                double x = poly[k].X * scale;
                double y = poly[k].Y * scale;
                if (x < minX) minX = x;
                if (y < minY) minY = y;
                if (x > maxX) maxX = x;
                if (y > maxY) maxY = y;
                sumX += x;
                sumY += y;
                ptCount++;
                any = true;
            }
        }
        if (!any) return;

        double padX = Math.Clamp(4.0, 2.0, 6.0);
        double padY = Math.Clamp(3.0, 2.0, 5.0);
        double radius = Math.Clamp(6.0 * scale, 3.0, 8.0);
        var fill = isSelected ? BrushAccentSoft : BrushAccentHoverSoft;
        var pen = isSelected ? new Pen(BrushAccent, 1.8) : new Pen(BrushAccentLine, 1.4);

        float avgAngle = weightSum > 0 ? (float)(weightedAngSum / weightSum) : 0f;
        if (MathF.Abs(avgAngle) >= OrientedGeometry.MinTiltAngleDeg && maxAng - minAng <= 8f && ptCount > 0)
        {
            double cx = sumX / ptCount;
            double cy = sumY / ptCount;
            double rad = avgAngle * (Math.PI / 180.0);
            double cos = Math.Cos(-rad), sin = Math.Sin(-rad);
            double minU = double.MaxValue, maxU = double.MinValue;
            double minV = double.MaxValue, maxV = double.MinValue;

            foreach (int idx in indices)
            {
                if (idx < 0 || idx >= _boxes.Count) continue;
                var poly = _boxes[idx].Polygon;
                if (poly is not { Length: >= 3 }) continue;
                for (int k = 0; k < poly.Length; k++)
                {
                    double dx = poly[k].X * scale - cx;
                    double dy = poly[k].Y * scale - cy;
                    double u = dx * cos - dy * sin;
                    double v = dx * sin + dy * cos;
                    if (u < minU) minU = u;
                    if (u > maxU) maxU = u;
                    if (v < minV) minV = v;
                    if (v > maxV) maxV = v;
                }
            }

            var localRect = new Rect(
                cx + minU - padX,
                cy + minV - padY,
                Math.Max(2, (maxU - minU) + padX * 2),
                Math.Max(2, (maxV - minV) + padY * 2));
            var xf = Matrix.CreateTranslation(-cx, -cy) * Matrix.CreateRotation(rad) * Matrix.CreateTranslation(cx, cy);
            using (context.PushTransform(xf))
                context.DrawRectangle(fill, pen, localRect, radius, radius);
            return;
        }

        double maxW = Bounds.Width > 0 ? Bounds.Width : maxX + padX;
        double maxH = Bounds.Height > 0 ? Bounds.Height : maxY + padY;
        double left = Math.Max(0.5, minX - padX);
        double top = Math.Max(0.5, minY - padY);
        double right = Math.Min(Math.Max(left + 2, maxW - 0.5), maxX + padX);
        double bottom = Math.Min(Math.Max(top + 2, maxH - 0.5), maxY + padY);
        var rect = new Rect(left, top, Math.Max(2, right - left), Math.Max(2, bottom - top));

        context.DrawRectangle(fill, pen, rect, radius, radius);
    }

    private static void DrawSinglePolygon(DrawingContext context, System.Drawing.PointF[] poly, double scale,
        bool selected, bool hovered, bool edited, bool lowScore)
    {
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.SetFillRule(FillRule.EvenOdd);
            ctx.BeginFigure(new Point(poly[0].X * scale, poly[0].Y * scale), true);
            for (int k = 1; k < poly.Length; k++)
                ctx.LineTo(new Point(poly[k].X * scale, poly[k].Y * scale));
            ctx.EndFigure(true);
        }

        if (selected)
        {
            context.DrawGeometry(BrushAccentSoft, new Pen(BrushAccent, 2.0), geo);
        }
        else if (hovered)
        {
            context.DrawGeometry(BrushAccentHoverSoft, new Pen(BrushAccentLine, 1.5), geo);
        }
        else if (edited)
        {
            context.DrawGeometry(BrushEditSoft, new Pen(BrushEdit, 1.5), geo);
        }
        else
        {
            context.DrawGeometry(null, new Pen(BrushWarn, 1.2) { DashStyle = WarnDash }, geo);
        }
    }

    /// <summary>
    /// ICustomHitTest 接口实现：按识别框多边形精确命中（射线法）。
    /// 渲染器命中测试树遍历时传入的 point 已换算为本控件本地坐标（TryTransformTo 结果），
    /// 直接复用多边形命中索引判定；返回 false 的区域（非文字框）事件穿透到下层 Image。
    /// </summary>
    bool ICustomHitTest.HitTest(Point point) => HitTestIndex(point) >= 0;

    /// <summary>点在多边形内测试（射线法）：控件本地坐标还原到原图像素空间后判定。</summary>
    private int HitTestIndex(Point localPos)
    {
        if (_boxes is not { Count: > 0 }) return -1;
        double scale = Scale > 0 ? Scale : 1.0;
        double px = localPos.X / scale, py = localPos.Y / scale;

        // 逆序遍历：后绘制的框在上层，优先命中
        for (int i = _boxes.Count - 1; i >= 0; i--)
        {
            var poly = _boxes[i].Polygon;
            if (poly is not { Length: >= 3 }) continue;
            if (IsPointInPolygon(px, py, poly)) return i;
        }

        // 合并模式下增加 ±6px（原图像素）旋转局部包围盒容差，防止划过段内行间距闪烁且不误命中倾斜框外空白角
        if (MergeMultiBoxAsGroupFrame)
        {
            const float pad = 6f;
            for (int i = _boxes.Count - 1; i >= 0; i--)
            {
                var box = _boxes[i];
                float ang = OrientedGeometry.EstimateRawAngleDeg(box.Polygon, isVertical: false);
                if (OrientedGeometry.IsPointInRotatedRect((float)px, (float)py, box.Polygon, box.Bounds, ang, pad))
                    return i;
            }
        }
        return -1;
    }

    private static bool IsPointInPolygon(double x, double y, System.Drawing.PointF[] poly)
    {
        bool inside = false;
        int n = poly.Length;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            double xi = poly[i].X, yi = poly[i].Y;
            double xj = poly[j].X, yj = poly[j].Y;

            if ((yi > y) != (yj > y) &&
                x < (xj - xi) * (y - yi) / (yj - yi) + xi)
            {
                inside = !inside;
            }
        }
        return inside;
    }
}
