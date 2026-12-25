namespace ScreenCaptureTool.Core.Capture.Annotations;

/// <summary>荧光笔笔尖形态：斜头矩形（右手 \ 方向微倾 8°，默认）/ 圆形（保留）/ 直角矩形（新增）。</summary>
public enum HighlighterTipShape
{
    /// <summary>斜头矩形：右手自然握笔的 \ 方向（左上→右下）微倾 8° 平行四边形笔尖。</summary>
    Chisel = 0,

    /// <summary>圆形：传统圆头胶囊笔尖。</summary>
    Round = 1,

    /// <summary>直角矩形：0° 纯直角矩形笔尖。</summary>
    Rect = 2,
}
