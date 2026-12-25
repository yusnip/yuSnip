namespace ScreenCaptureTool.Core.Capture.Annotations;

/// <summary>画笔子模式：普通画笔 / 荧光笔（正片叠底高亮）。</summary>
public enum BrushKind
{
    /// <summary>普通画笔：常规源覆盖合成，支持线型与速度笔锋。</summary>
    Pen = 0,

    /// <summary>荧光笔：正片叠底高亮合成，固定实线、等宽无笔锋。</summary>
    Highlighter = 1,
}
