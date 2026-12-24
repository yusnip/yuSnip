using System;
using System.Drawing;

namespace ScreenCaptureTool.Core.Capture.Annotations;

/// <summary>
/// 「消除」（背景涂抹修复）图元。保存局部修复后的 BGRA32 补丁（直通 Alpha，掩膜外 A=0，边界羽化），
/// 坐标与 <see cref="BlurShape.Rect"/> 相同（截图为屏幕物理像素，贴图为内容像素）。
/// </summary>
public sealed class InpaintShape : AnnotationShape
{
    public InpaintShape(RectangleF rect, int patchWidth, int patchHeight, byte[] patchBgra, Guid id = default)
        : base(id)
    {
        if (patchWidth <= 0) throw new ArgumentOutOfRangeException(nameof(patchWidth));
        if (patchHeight <= 0) throw new ArgumentOutOfRangeException(nameof(patchHeight));
        if (patchBgra == null || patchBgra.Length != patchWidth * patchHeight * 4)
            throw new ArgumentException("修复补丁字节长度与尺寸不匹配。", nameof(patchBgra));

        Rect = Normalize(rect);
        PatchWidth = patchWidth;
        PatchHeight = patchHeight;
        PatchBgra = patchBgra;
    }

    public override AnnotationShapeKind Kind => AnnotationShapeKind.Inpaint;

    public RectangleF Rect { get; }

    public int PatchWidth { get; }

    public int PatchHeight { get; }

    /// <summary>直通（非预乘）BGRA32 字节数组，长度固定为 PatchWidth * PatchHeight * 4。</summary>
    public byte[] PatchBgra { get; }

    public override RectangleF Bounds => Rect;

    public InpaintShape WithRect(RectangleF rect) => new InpaintShape(rect, PatchWidth, PatchHeight, PatchBgra, Id);

    public override AnnotationShape Clone() => new InpaintShape(Rect, PatchWidth, PatchHeight, PatchBgra, Id);

    private static RectangleF Normalize(RectangleF rect)
    {
        float left = Math.Min(rect.Left, rect.Right);
        float top = Math.Min(rect.Top, rect.Bottom);
        float right = Math.Max(rect.Left, rect.Right);
        float bottom = Math.Max(rect.Top, rect.Bottom);
        return RectangleF.FromLTRB(left, top, right, bottom);
    }
}
