using System;
using Avalonia.Media;

namespace ScreenCaptureTool.Windows;

/// <summary>
/// 各窗口（OCR 结果窗口及其浮窗、设置页等）共用的单色 SVG 图标几何。
/// 全部为 Material 轮廓风格，颜色一律由样式类绑定 Sct* 主题资源，禁止在代码中写死色值。
/// </summary>
public static class OcrIconGeometry
{
    /// <summary>关闭</summary>
    public const string Close = "M19 6.41L17.59 5 12 10.59 6.41 5 5 6.41 10.59 12 5 17.59 6.41 19 12 13.41 17.59 19 19 17.59 13.41 12 19 6.41z";

    /// <summary>复制</summary>
    public const string Copy = "M16 1H4c-1.1 0-2 .9-2 2v14h2V3h12V1zm3 4H8c-1.1 0-2 .9-2 2v14c0 1.1.9 2 2 2h11c1.1 0 2-.9 2-2V7c0-1.1-.9-2-2-2zm0 16H8V7h11v14z";

    /// <summary>重新识别 / 刷新</summary>
    public const string Refresh = "M17.65 6.35C16.2 4.9 14.21 4 12 4c-4.42 0-7.99 3.58-7.99 8s3.57 8 7.99 8c3.73 0 6.84-2.55 7.73-6h-2.08c-.82 2.33-3.04 4-5.65 4-3.31 0-6-2.69-6-6s2.69-6 6-6c1.66 0 3.14.69 4.22 1.78L13 11h7V4l-2.35 2.35z";

    /// <summary>导出 / 下载</summary>
    public const string Export = "M19 9h-4V3H9v6H5l7 7 7-7zM5 18v2h14v-2H5z";

    /// <summary>搜索 (Material search)：历史窗口搜索框框内左侧放大镜</summary>
    public const string Search = "M15.5 14h-.79l-.28-.27C15.41 12.59 16 11.11 16 9.5 16 5.91 13.09 3 9.5 3S3 5.91 3 9.5 5.91 16 9.5 16c1.61 0 3.09-.59 4.23-1.57l.27.28v.79l5 4.99L20.49 19l-4.99-5zm-6 0C7.01 14 5 11.99 5 9.5S7.01 5 9.5 5 14 7.01 14 9.5 11.99 14 9.5 14z";

    /// <summary>下拉三角小箭头</summary>
    public const string ArrowDown = "M7 10l5 5 5-5z";

    // —— 贴图右键「图像处理 / 大小 / 不透明度」（2026-09-29，Material 轮廓风格） ——

    /// <summary>图像处理（Material tune）</summary>
    public const string Tune = "M3 17v2h6v-2H3zM3 5v2h10V5H3zm10 16v-2h8v-2h-8v-2h-2v6h2zM7 9v2H3v2h4v2h2V9H7zm14 4v-2H11v2h10zm-6-4h2V7h4V5h-4V3h-2v6z";

    /// <summary>向右旋转 90°（Material rotate_right）</summary>
    public const string RotateRight = "M15.55 5.55L11 1v3.07C7.06 4.56 4 7.92 4 12s3.05 7.44 7 7.93v-2.02c-2.84-.48-5-2.94-5-5.91s2.16-5.43 5-5.91V10l4.55-4.45zM19.93 11c-.17-1.39-.72-2.73-1.62-3.89l-1.42 1.42c.54.75.88 1.6 1.02 2.47h2.02zM13 17.9v2.02c1.39-.17 2.74-.71 3.9-1.61l-1.44-1.44c-.75.54-1.59.89-2.46 1.03zm3.89-2.42l1.42 1.41c.9-1.16 1.45-2.5 1.62-3.89h-2.02c-.14.87-.48 1.72-1.02 2.48z";

    /// <summary>向左旋转 90°（Material rotate_left）</summary>
    public const string RotateLeft = "M7.11 8.53L5.7 7.11C4.8 8.27 4.24 9.61 4.07 11h2.02c.14-.87.49-1.72 1.02-2.47zM6.09 13H4.07c.17 1.39.72 2.73 1.62 3.89l1.41-1.42c-.52-.75-.87-1.59-1.01-2.47zm1.01 5.32c1.16.9 2.51 1.44 3.9 1.61V17.9c-.87-.15-1.71-.49-2.46-1.03L7.1 18.32zM13 4.07V1L8.45 5.55 13 10V6.09c2.84.48 5 2.94 5 5.91s-2.16 5.43-5 5.91v2.02c3.95-.49 7-3.85 7-7.93s-3.05-7.44-7-7.93z";

    /// <summary>水平翻转（Material flip：竖向中轴线＋左右两半）</summary>
    public const string FlipHorizontal = "M15 21h2v-2h-2v2zm4-12h2V7h-2v2zM3 5v14c0 1.1.9 2 2 2h4v-2H5V5h4V3H5c-1.1 0-2 .9-2 2zm16-2v2h2c0-1.1-.9-2-2-2zm-8 20h2V1h-2v22zm8-6h2v-2h-2v2zM15 5h2V3h-2v2zm4 8h2v-2h-2v2zm0 8c1.1 0 2-.9 2-2h-2v2z";

    /// <summary>垂直翻转（同一枚 flip 转置 90°：横向中轴线＋上下两半，x↔y 逐点对调）</summary>
    public const string FlipVertical = "M21 15v2h-2v-2h2zm-12 4v2H7v-2h2zM5 3h14c1.1 0 2 .9 2 2v4h-2V5H5v4H3V5c0 -1.1 .9 -2 2 -2zm-2 16h2v2c-1.1 0 -2 -.9 -2 -2zm20 -8v2H1v-2h22zm-6 8v2h-2v-2h2zM5 15v2H3v-2h2zm8 4v2h-2v-2h2zm8 0c0 1.1 -.9 2 -2 2v-2h2z";

    /// <summary>灰度化（Material filter_b_and_w）</summary>
    public const string Grayscale = "M19 3H5c-1.1 0-2 .9-2 2v14c0 1.1.9 2 2 2h14c1.1 0 2-.9 2-2V5c0-1.1-.9-2-2-2zm0 16l-7-8v8H5l7-8V5h7v14z";

    /// <summary>反色（Material invert_colors）</summary>
    public const string InvertColors = "M17.66 7.93L12 2.27 6.34 7.93c-3.12 3.12-3.12 8.19 0 11.31C7.9 20.8 9.95 21.58 12 21.58c2.05 0 4.1-.78 5.66-2.34 3.12-3.12 3.12-8.19 0-11.31zM12 19.59c-1.6 0-3.11-.62-4.24-1.76C6.62 16.69 6 15.19 6 13.59s.62-3.11 1.76-4.24L12 5.1v14.49z";

    /// <summary>亮度（Material brightness_6）</summary>
    public const string Brightness = "M20 15.31L23.31 12 20 8.69V4h-4.69L12 .69 8.69 4H4v4.69L.69 12 4 15.31V20h4.69L12 23.31 15.31 20H20v-4.69zM12 18V6c3.31 0 6 2.69 6 6s-2.69 6-6 6z";

    /// <summary>大小（Material aspect_ratio）</summary>
    public const string AspectRatio = "M19 12h-2v3h-3v2h5v-5zM7 9h3V7H5v5h2V9zm14-6H3c-1.1 0-2 .9-2 2v14c0 1.1.9 2 2 2h18c1.1 0 2-.9 2-2V5c0-1.1-.9-2-2-2zm0 16.01H3V4.99h18v14.02z";

    /// <summary>不透明度（Material opacity）</summary>
    public const string Opacity = "M17.66 8L12 2.35 6.34 8C4.78 9.56 4 11.64 4 13.64s.78 4.11 2.34 5.67 3.61 2.35 5.66 2.35 4.1-.79 5.66-2.35S20 15.64 20 13.64 19.22 9.55 17.66 8zM6 14c.01-2 .62-3.27 1.76-4.4L12 5.27l4.24 4.38C17.38 10.77 17.99 12 18 14H6z";

    /// <summary>编辑 / 画笔</summary>
    public const string Edit = "M3 17.25V21h3.75L17.81 9.94l-3.75-3.75L3 17.25zM20.71 7.04c.39-.39.39-1.02 0-1.41l-2.34-2.34c-.39-.39-1.02-.39-1.41 0l-1.83 1.83 3.75 3.75 1.83-1.83z";

    /// <summary>剪切 (剪刀)</summary>
    public const string Cut = "M9.64 7.64c.23-.5.36-1.05.36-1.64 0-2.21-1.79-4-4-4S2 3.79 2 6s1.79 4 4 4c.59 0 1.14-.13 1.64-.36L10 12l-2.36 2.36C7.14 14.13 6.59 14 6 14c-2.21 0-4 1.79-4 4s1.79 4 4 4 4-1.79 4-4c0-.59-.13-1.14-.36-1.64L12 14l7 7h3v-1L9.64 7.64zM6 8c-1.1 0-2-.9-2-2s.9-2 2-2 2 .9 2 2-.9 2-2 2zm0 12c-1.1 0-2-.9-2-2s.9-2 2-2 2 .9 2 2-.9 2-2 2zm6-7.5c-.28 0-.5-.22-.5-.5s.22-.5.5-.5.5.22.5.5-.22.5-.5.5zM19 3l-6 6 2 2 7-7V3h-3z";

    /// <summary>粘贴</summary>
    public const string Paste = "M19 2h-4.18C14.4 0.84 13.3 0 12 0c-1.3 0-2.4 0.84-2.82 2H5c-1.1 0-2 .9-2 2v16c0 1.1.9 2 2 2h14c1.1 0 2-.9 2-2V4c0-1.1-.9-2-2-2zm-7 0c.55 0 1 .45 1 1s-.45 1-1 1-1-.45-1-1 .45-1 1-1zm7 18H5V4h2v3h10V4h2v16z";

    /// <summary>删除 / 垃圾桶 (Material delete)</summary>
    public const string Delete = "M6 19c0 1.1.9 2 2 2h8c1.1 0 2-.9 2-2V7H6v12zM19 4h-3.5l-1-1h-5l-1 1H5v2h14V4z";

    /// <summary>橡皮擦 / 清除</summary>
    public const string Clear = "M15.14 3c-.26 0-.51.1-.71.29l-10.6 10.6c-.39.39-.39 1.02 0 1.41l3.54 3.54c.39.39 1.02.39 1.41 0l10.6-10.6c.39-.39.39-1.02 0-1.41L15.85 3.3c-.2-.2-.45-.3-.71-.3zm-1.06 4.95l1.41 1.41-6.36 6.36-1.41-1.41 6.36-6.36zM3.5 21h17v2h-17z";

    /// <summary>校对 / 勾选修正</summary>
    public const string Proof = "M9 16.17L4.83 12l-1.42 1.41L9 19 21 7l-1.41-1.41z";

    /// <summary>开始排版 (播放/运行)</summary>
    public const string Play = "M8 5v14l11-7z";

    /// <summary>润色 (星光 / Spark)</summary>
    public const string Spark = "M19 9l1.25-2.75L23 5l-2.75-1.25L19 1l-1.25 2.75L15 5l2.75 1.25L19 9zm-7.5.5L9 4 6.5 9.5 1 12l5.5 2.5L9 20l2.5-5.5L17 12l-5.5-2.5zM19 15l-1.25 2.75L15 19l2.75 1.25L19 23l1.25-2.75L23 19l-2.75-1.25L19 15z";

    /// <summary>图片占位</summary>
    public const string Image = "M21 19V5c0-1.1-.9-2-2-2H5c-1.1 0-2 .9-2 2v14c0 1.1.9 2 2 2h14c1.1 0 2-.9 2-2zM8.5 13.5l2.5 3.01L14.5 12l4.5 6H5l3.5-4.5z";

    /// <summary>双向联动</summary>
    public const string Link = "M3.9 12c0-1.71 1.39-3.1 3.1-3.1h4V7H7c-2.76 0-5 2.24-5 5s2.24 5 5 5h4v-1.9H7c-1.71 0-3.1-1.39-3.1-3.1zM8 13h8v-2H8v2zm9-6h-4v1.9h4c1.71 0 3.1 1.39 3.1 3.1s-1.39 3.1-3.1 3.1h-4V17h4c2.76 0 5-2.24 5-5s-2.24-5-5-5z";

    /// <summary>对照图层</summary>
    public const string Layers = "M11.99 18.54l-7.37-5.73L3 14.07l9 7 9-7-1.63-1.27-7.38 5.74zM12 16l7.36-5.73L21 9l-9-7-9 7 1.63 1.27L12 16z";

    /// <summary>对照查看 / 左右互换 (swap_horiz)：初始识别 ⇄ 修改后结果切换</summary>
    public const string SwapHorizontal = "M6.99 11L3 15l3.99 4v-3H14v-2H6.99v-3zM21 9l-3.99-4v3H10v2h7.01v3L21 13z";

    /// <summary>验证成功 (check_circle)</summary>
    public const string CheckCircle = "M12 2C6.48 2 2 6.48 2 12s4.48 10 10 10 10-4.48 10-10S17.52 2 12 2zm-2 15l-5-5 1.41-1.41L10 14.17l7.59-7.59L19 8l-9 9z";

    /// <summary>验证失败 / 错误提示 (error)</summary>
    public const string ErrorCircle = "M12 2C6.48 2 2 6.48 2 12s4.48 10 10 10 10-4.48 10-10S17.52 2 12 2zm1 15h-2v-2h2v2zm0-4h-2V7h2v6z";

    /// <summary>跳转外部平台 (open_in_new)</summary>
    public const string OpenInNew = "M19 19H5V5h7V3H5c-1.11 0-2 .9-2 2v14c0 1.1.89 2 2 2h14c1.1 0 2-.9 2-2v-7h-2v7zM14 3v2h3.59l-9.83 9.83 1.41 1.41L19 6.41V10h2V3h-7z";

    /// <summary>锁定 (lock)</summary>
    public const string Lock = "M18 8h-1V6c0-2.76-2.24-5-5-5S7 3.24 7 6v2H6c-1.1 0-2 .9-2 2v10c0 1.1.9 2 2 2h12c1.1 0 2-.9 2-2V10c0-1.1-.9-2-2-2zm-6 9c-1.1 0-2-.9-2-2s.9-2 2-2 2 .9 2 2-.9 2-2 2zm3.1-9H8.9V6c0-1.71 1.39-3.1 3.1-3.1 1.71 0 3.1 1.39 3.1 3.1v2z";

    /// <summary>鼠标穿透 (mouse)：设计稿图标矩阵 OcrIconGeometry.Mouse</summary>
    public const string Mouse = "M13 1.07V9h7c0-4.08-3.05-7.44-7-7.93zM4 15c0 4.42 3.58 8 8 8s8-3.58 8-8v-4H4v4zm7-13.93C7.05 1.56 4 4.92 4 9h7V1.07z";

    /// <summary>缩略图模式 (crop_free)：设计稿图标矩阵 OcrIconGeometry.CropFree</summary>
    public const string CropFree = "M5 16h3v3h2v-5H5v2zm3-8H5v2h5V5H8v3zm6 11h2v-3h3v-2h-5v5zm2-14v3h3v2h-5V5h2z";

    /// <summary>适配屏幕：四角向内的括号 + 居中实心内容块（"把整幅收进可视框"）。
    /// 与 <see cref="CropFree" /> 刻意区分——那个只有四角、中心是空的。</summary>
    public const string FitScreen = "M2 4h6v2H4v4H2V4zm14 0h6v6h-2V6h-4V4zM2 14h2v4h4v2H2v-6zm18 0h2v6h-6v-2h4v-4zM9 8.5h6c.83 0 1.5.67 1.5 1.5v4c0 .83-.67 1.5-1.5 1.5H9c-.83 0-1.5-.67-1.5-1.5V10c0-.83.67-1.5 1.5-1.5z";

    /// <summary>翻译 (translate)</summary>
    public const string Translate = "M12.87 15.07l-2.54-2.51.03-.03c1.74-1.94 2.98-4.17 3.71-6.53H17V4h-7V2H8v2H1v1.99h11.17C11.5 7.92 10.44 9.75 9 11.35 8.07 10.32 7.3 9.19 6.69 8h-2c.73 1.63 1.73 3.17 2.98 4.56l-5.09 5.02L4 19l5-5 3.11 3.11.76-2.04zM18.5 10h-2L12 22h2l1.12-3h4.75L21 22h2l-4.5-12zm-2.62 7l1.62-4.33L19.12 17h-3.24z";

    /// <summary>另存为 (save，设计稿取实底盘形)</summary>
    public const string Save = "M17 3H5c-1.11 0-2 .9-2 2v14c0 1.1.89 2 2 2h14c1.1 0 2-.9 2-2V7l-4-4zm-5 16c-1.66 0-3-1.34-3-3s1.34-3 3-3 3 1.34 3 3-1.34 3-3 3zm3-10H5V5h10v4z";

    /// <summary>智能抠图 (Material auto_fix_high)</summary>
    public const string Cutout = "M7.5 5.6L10 7 8.6 4.5 10 2 7.5 3.4 5 2l1.4 2.5L5 7zm12 9.8L17 14l1.4 2.5L17 19l2.5-1.4L22 19l-1.4-2.5L22 14zM22 2l-2.5 1.4L17 2l1.4 2.5L17 7l2.5-1.4L22 7l-1.4-2.5zm-7.63 5.29c-.39-.39-1.02-.39-1.41 0L1.29 18.96c-.39.39-.39 1.02 0 1.41l2.34 2.34c.39.39 1.02.39 1.41 0L16.7 11.05c.39-.39.39-1.02 0-1.41l-2.33-2.35zm-1.03 5.49l-1.06-1.06 7.07-7.07 1.06 1.06-7.07 7.07z";

    /// <summary>人像抠图 (Material person)</summary>
    public const string Portrait = "M12 12c2.21 0 4-1.79 4-4s-1.79-4-4-4-4 1.79-4 4 1.79 4 4 4zm0 2c-2.67 0-8 1.34-8 4v2h16v-2c0-2.66-5.33-4-8-4z";

    /// <summary>通用主体抠图 (Material category)</summary>
    public const string ObjectCutout = "M12 2l-5.5 9h11zM17.5 13c-2.49 0-4.5 2.01-4.5 4.5s2.01 4.5 4.5 4.5 4.5-2.01 4.5-4.5-2.01-4.5-4.5-4.5zM3 13.5h8v8H3z";

    /// <summary>恢复原图 / 撤销 (Material undo)</summary>
    public const string Restore = "M12.5 8c-2.65 0-5.05.99-6.9 2.6L2 7v9h9l-3.62-3.62c1.39-1.16 3.16-1.88 5.12-1.88 3.54 0 6.55 2.31 7.6 5.5l2.37-.78C21.08 11.03 17.15 8 12.5 8z";

    /// <summary>文档 (draft)：导出格式项与 Markdown 源码项共用</summary>
    public const string FileDoc = "M14 2H6c-1.1 0-1.99.9-1.99 2L4 20c0 1.1.89 2 1.99 2H18c1.1 0 2-.9 2-2V8l-6-6zm2 16H8v-2h8v2zm0-4H8v-2h8v2zm-3-5V3.5L18.5 9H13z";

    // ── OCR「清除 / 校对」算子图标（替代原 ␣ ¶ ∅ （） ① “” ，。 字符徽标：
    //    字符墨迹只占 em 框约六成，撑不满 16×16 图标槽，故一律换成几何图标）──

    /// <summary>清除空格 (mdi format-letter-spacing)：字距收紧</summary>
    public const string LetterSpacing = "M14.4 10.7H18.5L16.5 5.3L14.4 10.7M15.6 3H17.3L22 15H20.1L19.1 12.4H13.7L12.7 15H10.8L15.6 3M11.2 3H13.1L8.4 15H6.7L2 3H3.9L7.5 12.7M19 22V20H5V22L2 19L5 16V18H19V16L22 19L19 22Z";

    /// <summary>清除空白字符 (mdi format-line-spacing)：行距/空行折叠</summary>
    public const string LineSpacing = "M10,13H22V11H10M10,19H22V17H10M10,7H22V5H10M6,7H8.5L5,3.5L1.5,7H4V17H1.5L5,20.5L8.5,17H6V7Z";

    /// <summary>清除零宽字符 (mdi null)：空集 ∅，与算子原字符徽标同一语义</summary>
    public const string NullSet = "M12,2C13.85,2 15.55,2.78 16.9,4.1L18.6,1.93L20.18,3.16L18.2,5.68C19.33,7.41 20,9.6 20,12C20,17.5 16.42,22 12,22C10.15,22 8.45,21.22 7.1,19.9L5.4,22.07L3.82,20.84L5.8,18.32C4.67,16.59 4,14.4 4,12C4,6.5 7.58,2 12,2M12,4C8.69,4 6,7.58 6,12C6,13.73 6.41,15.33 7.11,16.64L15.67,5.67C14.66,4.62 13.38,4 12,4M12,20C15.31,20 18,16.42 18,12C18,10.27 17.59,8.67 16.89,7.36L8.33,18.33C9.34,19.38 10.62,20 12,20Z";

    /// <summary>清除括号内容 (mdi backspace-outline)：退格键 + 叉，整体删除</summary>
    public const string BackspaceKey = "M19,15.59L17.59,17L14,13.41L10.41,17L9,15.59L12.59,12L9,8.41L10.41,7L14,10.59L17.59,7L19,8.41L15.41,12L19,15.59M22,3A2,2 0 0,1 24,5V19A2,2 0 0,1 22,21H7C6.31,21 5.77,20.64 5.41,20.11L0,12L5.41,3.88C5.77,3.35 6.31,3 7,3H22M22,5H7L2.28,12L7,19H22V5Z";

    /// <summary>数字样式还原 (mdi numeric-1-box-outline)：框内数字，对应带圈/带括号数字</summary>
    public const string DigitBox = "M19,19H5V5H19M19,3H5A2,2 0 0,0 3,5V19A2,2 0 0,0 5,21H19A2,2 0 0,0 21,19V5A2,2 0 0,0 19,3M12,17H14V7H10V9H12";

    /// <summary>引号风格 (mdi format-quote-close)：双引号块</summary>
    public const string QuoteStyle = "M14,17H17L19,13V7H13V13H16M6,17H9L11,13V7H5V13H8L6,17Z";

    /// <summary>括号风格 (mdi code-parentheses)：圆括号对</summary>
    public const string ParenStyle = "M17.62,3C19.13,5.27 20,8.55 20,12C20,15.44 19.13,18.72 17.62,21L16,19.96C17.26,18.07 18,15.13 18,12C18,8.87 17.26,5.92 16,4.03L17.62,3M6.38,3L8,4.04C6.74,5.92 6,8.87 6,12C6,15.13 6.74,18.08 8,19.96L6.38,21C4.87,18.73 4,15.45 4,12C4,8.55 4.87,5.27 6.38,3Z";

    /// <summary>标点风格 (mdi comma-box-outline)：框内逗号，对应中英文标点互换</summary>
    public const string PunctuationBox = "M10,17L12,13H9V7H15V13L13,17H10M5,3H19A2,2 0 0,1 21,5V19A2,2 0 0,1 19,21H5A2,2 0 0,1 3,19V5A2,2 0 0,1 5,3M5,5V19H19V5H5Z";

    /// <summary>勾选 / 确认 (check)</summary>
    public const string Check = "M9 16.17L4.83 12l-1.42 1.41L9 19 21 7l-1.41-1.41z";

    /// <summary>文本选择 (text_fields / select_all)</summary>
    public const string TextSelect = "M2.5 4v3h5v12h3V7h5V4h-13zm19 5h-9v3h3v7h3v-7h3V9z";

    // ── 划词浮条图标族（2026-09-29 重做）─────────────────────────────────────────────
    //    浮条整条改抄 §7.5 截图工具栏配方后，条内图标必须换到截图那一族的**描边件**
    //    （全局 `Path.icon`：16 元素盒 + Uniform + 线宽 1.8 + 圆头圆角），原来那批
    //    Material 实心件（Fill 上色）与描边件同排混装就是"不是一套"的观感来源。
    //    🔴 每条几何的紧包围盒都写成 x、y 双向 4–20（16×16 方件）：Uniform 的缩放系数
    //    ＝ min(盒÷墨)，且缩放后的墨**钉在元素盒左上角**（Shape 没有对齐属性），
    //    非方件必然整体偏左上——见 <see cref="KeyMouseFrame"/> 那段机制说明。
    //    直笔（水平／垂直）中心一律走整数格，压在 .5 上会摊成 0.4/1.0/0.4 三像素。

    /// <summary>下拉尖角（描边 V 形，8×8 元素盒 + Stretch=None）：与截图参数条上那枚同源。</summary>
    public const string CaretDown = "M0,2 L4,6 L8,2";

    /// <summary>剪切（描边剪刀）：左两枚指环（各 r3）＋ 两条过 pivot 交叉到右上的刃。</summary>
    public const string CutIcon =
          "M 4 7 A 3 3 0 1 1 10 7 A 3 3 0 1 1 4 7 Z"
        + " M 4 17 A 3 3 0 1 1 10 17 A 3 3 0 1 1 4 17 Z"
        + " M 9 9 L 20 20 M 9 15 L 20 5";

    /// <summary>粘贴（描边剪贴板）：r3 家族圆角框（左上开口让位给夹子）＋ 顶部那一枚夹。</summary>
    public const string PasteIcon =
          "M 11 6 H 7 A 3 3 0 0 0 4 9 V 17 A 3 3 0 0 0 7 20 H 17 A 3 3 0 0 0 20 17 V 9 A 3 3 0 0 0 17 6 H 13"
        + " M 9 6 V 5 A 1 1 0 0 1 10 4 H 14 A 1 1 0 0 1 15 5 V 6";

    /// <summary>清除（描边橡皮擦）：斜置的橡皮块＋块内那道分缝＋底下被擦过的一条基线。</summary>
    public const string ClearIcon =
          "M 4 14 L 14 4 L 20 10 L 13 18 Z M 10 8 L 16 14 M 8 20 H 20";

    /// <summary>校对（描边勾）：两笔走满 4–20 的深勾，浅勾在这个尺寸下会被读成一道斜线。</summary>
    public const string ProofIcon = "M 4 10 L 10 20 L 20 4";

    /// <summary>翻译（描边「文A」＋对角双角括号）：2026-09-30 起逐字复用截图工具栏那枚
    /// （<see cref="ScreenCaptureTool.Core.ToolbarRegistry.TranslateIconPath"/>，单一来源），
    /// 替换原单字形「文」——原件撇捺两笔交叉（M14 11 L6 20 × M10 11 L18 20），16px 下读作「✕」不成「文」。</summary>
    public const string TranslateIcon = ScreenCaptureTool.Core.ToolbarRegistry.TranslateIconPath;

    // ── 贴图划词的三档装饰（2026-09-30 第二版＝设计稿「方案甲：双行文本＋装饰基线」）──
    //    旧版「A 字形」骨架与截图工具栏「文本」工具图标（同为 A）撞形，三枚并排读作
    //    「字体格式」而非「划词标注」，故整体换成「两行文字＋底部装饰基线」：上行＝段落
    //    上下文、下行＝被标记的文字（y 4 与 12 两行），装饰落在基线位——与屏上真实效果同构。
    //    🔴 三枚描边件的紧包围盒仍逐字 4–20（16×16 方件）：Uniform 缩放系数恒 1.0、零平移
    //    （机制说明见 <see cref="KeyMouseFrame"/> 那段）。波浪由 4 段半径 2 的半圆弧交替上凸/
    //    下凹生成，波谷恰触 y=20 把盒子钉满、波峰 y=16 在盒内（🔴 不能用 Q/T 贝塞尔写，
    //    否则 Avalonia 的 Geometry.Bounds 会丢掉两行文字、盒子塌成 16x4——详见 MarkWaveIcon）。
    //    直笔中心一律整数格（y 4/12/20）。
    //    荧光＝描边骨架＋实心带双 Path（XAML 里 <c>Path.icon iconFill</c> 叠放）：
    //    基线那笔（y 20）与实心带（y 16–20）同色叠成一枚「重底」，与虚线/波浪的细线拉开
    //    「重—断—波」节奏；实心带靠开头两条零面积子图钉盒（描边件挂钉盒会被描成实线，
    //    实心件无此虞，同 <see cref="RestartFill"/> 的写法）。

    /// <summary>荧光（描边件＝两行文字＋基线）。</summary>
    public const string MarkHlIcon = "M 4 4 H 20 M 4 12 H 20 M 4 20 H 20";

    /// <summary>荧光（实心件，挂 <c>Path.icon iconFill</c>）：基线上那枚两端圆头的实心带＝荧光笔划过。</summary>
    public const string MarkHlBar =
          "M 4 4 H 20 M 20 4 V 20"
        + " M 6 16 H 18 A 2 2 0 0 1 18 20 H 6 A 2 2 0 0 1 6 16 Z";

    /// <summary>虚线：两行文字＋基线上断成三段的线（段 4.2、空 2.7，整数中心 20）。</summary>
    public const string MarkDashIcon = "M 4 4 H 20 M 4 12 H 20 M 4 20 H 8.2 M 10.9 20 H 14.1 M 16.8 20 H 20";

    /// <summary>
    /// 波浪线：两行文字＋基线上等幅波（中心线 y=18，波峰 16、波谷 20 钉满盒子）。
    /// 🔴 这条波**必须**用 A 弧写、不能照抄设计稿原文的 Q/T 贝塞尔：Avalonia 解析 Q/T/C 无误
    /// （T 的反射控制点语义与 SVG 等价，展开成显式 Q 后像素级零差异），但 <see cref="Geometry.Bounds"/>
    /// 在几何含贝塞尔段时**只返回含贝塞尔那个图元的包围盒、丢掉其余纯直线图元**——实测
    /// 「两行 H ＋ Q/T 波」Bounds=(4,16) 16x4，而设计稿 SVG getBBox=(4,4) 16x16。
    /// Path.icon 的 Uniform 以 Bounds 为基准缩放、缩放后的墨又钉在元素盒左上角，于是 16px 图标
    /// 塌成「只剩一条波浪顶在框顶、两行文字被推出框外」。改用 4 段半径 2 的半圆弧交替上凸/下凹
    /// （A 弧不触发该缺陷，Bounds 恢复 (4,4) 16x16 方件），峰谷 x 仍是 6/10/14/18、极值仍是
    /// 16/20、过零点仍是 x=4/8/12/16/20 上的 y=18，与设计稿逐点一致。
    /// 取证工程见 02_构建工具/自测/IconWaveProbe（同批实测：虚线全直线、荧光用 A 弧，均不受影响）。
    /// </summary>
    public const string MarkWaveIcon =
          "M 4 4 H 20 M 4 12 H 20"
        + " M 4 18 A 2 2 0 0 1 8 18 A 2 2 0 0 0 12 18 A 2 2 0 0 1 16 18 A 2 2 0 0 0 20 18";

    // ── 任务栏托盘菜单图标（设计稿 §场景二，逐字取自稿内 SVG；托盘条目只能收位图，见 Rasterize）──
    /// <summary>截图：左右对向尖括号（稿内原形，框选语义）</summary>
    public const string TrayCapture = "M9.4 16.6L4.8 12l4.6-4.6L8 6l-6 6 6 6 1.4-1.4zm5.2 0l4.6-4.6-4.6-4.6L16 6l6 6-6 6-1.4-1.4z";

    /// <summary>贴图：方框 (crop_square)</summary>
    public const string TraySticker = "M19 3H5c-1.1 0-2 .9-2 2v14c0 1.1.9 2 2 2h14c1.1 0 2-.9 2-2V5c0-1.1-.9-2-2-2zm0 16H5V5h14v14z";

    /// <summary>
    /// 显示贴图 · 开启态 (visibility)：贴图当前可见。
    /// 该项**不使用勾选列**（已按用户要求去掉 `ToggleType`）——`NativeMenuItem` 不暴露 `Classes`，
    /// 挂不上贴图右键菜单那套 `MenuItem.on`，故开关态改由「图标几何切换 + 品牌紫」表达，
    /// 语义与贴图「文本可选择」一致：开启即图标染 `SctAccentBrush`。
    /// </summary>
    public const string TrayShowStickers = "M12 4.5C7 4.5 2.73 7.61 1 12c1.73 4.39 6 7.5 11 7.5s9.27-3.11 11-7.5c-1.73-4.39-6-7.5-11-7.5zM12 17c-2.76 0-5-2.24-5-5s2.24-5 5-5 5 2.24 5 5-2.24 5-5 5zm0-8c-1.66 0-3 1.34-3 3s1.34 3 3 3 3-1.34 3-3-1.34-3-3-3z";

    /// <summary>
    /// 显示贴图 · 关闭态 (visibility_off)：贴图当前已隐藏，图标走常规弱灰。
    /// 与 `SettingsWindow.axaml` 密码框的 `Path.eyeOffIcon` 同一份 Material 几何。
    /// </summary>
    public const string TrayHideStickers = "M12 7c2.76 0 5 2.24 5 5 0 .65-.13 1.26-.36 1.83l2.92 2.92c1.51-1.26 2.7-2.89 3.43-4.75-1.73-4.39-6-7.5-11-7.5-1.4 0-2.74.25-3.98.7l2.16 2.16C10.74 7.13 11.35 7 12 7zM2 4.27l2.28 2.28.46.46C3.08 8.3 1.78 10.02 1 12c1.73 4.39 6 7.5 11 7.5 1.55 0 3.03-.3 4.38-.84l.42.42L19.73 22 21 20.73 3.27 3 2 4.27zM7.53 9.8l1.55 1.55c-.05.21-.08.43-.08.65 0 1.66 1.34 3 3 3 .22 0 .44-.03.65-.08l1.55 1.55c-.67.33-1.41.53-2.2.53-2.76 0-5-2.24-5-5 0-.79.2-1.53.53-2.2z";

    /// <summary>
    /// 截图历史：带回拨箭头的时钟 (Material history)。
    /// ⚠ `TrayGeometryFor` 里本项的判定**必须写在「截图」之前**，否则会被「截图」前缀抢走
    /// （与「显示贴图」vs「贴图」同一个坑）。
    /// </summary>
    public const string TrayHistory = "M13 3c-4.97 0-9 4.03-9 9H1l3.89 3.89.07.14L8.9 12H6c0-3.87 3.13-7 7-7s7 3.13 7 7-3.13 7-7 7c-1.93 0-3.68-.79-4.94-2.06l-1.42 1.42C8.27 19.99 10.51 21 13 21c4.97 0 9-4.03 9-9s-4.03-9-9-9zm-1 5v5l4.28 2.54.72-1.21-3.5-2.08V8H12z";

    /// <summary>保存目录：文件夹 (folder)</summary>
    public const string TraySaveDir = "M20 6h-8l-2-2H4c-1.1 0-1.99.9-1.99 2L2 18c0 1.1.9 2 2 2h16c1.1 0 2-.9 2-2V8c0-1.1-.9-2-2-2zm0 12H4V8h16v10z";

    /// <summary>使用统计：柱状统计图 (Material bar_chart)</summary>
    public const string TrayStats = "M4 9h4v11H4zm12 4h4v7h-4zm-6-9h4v16h-4z";

    /// <summary>主题颜色：调色板 (palette)</summary>
    public const string TrayPalette = "M12 3c-4.97 0-9 4.03-9 9s4.03 9 9 9c.83 0 1.5-.67 1.5-1.5 0-.39-.15-.74-.39-1.01-.23-.26-.38-.61-.38-.99 0-.83.67-1.5 1.5-1.5H16c2.76 0 5-2.24 5-5 0-4.42-4.03-8-9-8zm-5.5 9c-.83 0-1.5-.67-1.5-1.5S5.67 9 6.5 9 8 9.67 8 10.5 7.33 12 6.5 12zm3-4C8.67 8 8 7.33 8 6.5S8.67 5 9.5 5s1.5.67 1.5 1.5S10.33 8 9.5 8zm5 0c-.83 0-1.5-.67-1.5-1.5S13.67 5 14.5 5s1.5.67 1.5 1.5S15.33 8 14.5 8zm3 4c-.83 0-1.5-.67-1.5-1.5S16.67 9 17.5 9s1.5.67 1.5 1.5-.67 1.5-1.5 1.5z";

    /// <summary>设置：齿轮 (settings)</summary>
    public const string TraySettings = "M19.14 12.94c.04-.3.06-.61.06-.94 0-.32-.02-.64-.07-.94l2.03-1.58c.18-.14.23-.41.12-.61l-1.92-3.32c-.12-.22-.37-.29-.59-.22l-2.39.96c-.5-.38-1.03-.7-1.62-.94l-.36-2.54c-.04-.24-.24-.41-.48-.41h-3.84c-.24 0-.43.17-.47.41l-.36 2.54c-.59.24-1.13.57-1.62.94l-2.39-.96c-.22-.08-.47 0-.59.22L2.74 8.87c-.12.21-.08.47.12.61l2.03 1.58c-.05.3-.09.63-.09.94s.02.64.07.94l-2.03 1.58c-.18.14-.23.41-.12.61l1.92 3.32c.12.22.37.29.59.22l2.39-.96c.5.38 1.03.7 1.62.94l.36 2.54c.05.24.24.41.48.41h3.84c.24 0 .44-.17.47-.41l.36-2.54c.59-.24 1.13-.56 1.62-.94l2.39.96c.22.08.47 0 .59-.22l1.92-3.32c.12-.22.07-.47-.12-.61l-2.01-1.58zM12 15.6c-1.98 0-3.6-1.62-3.6-3.6s1.62-3.6 3.6-3.6 3.6 1.62 3.6 3.6-1.62 3.6-3.6 3.6z";

    /// <summary>
    /// 管理员模式 (shield)：Windows 经典 UAC 四象限微槽 Fluent 盾牌。
    /// 外部轮廓遵循 Fluent 圆角微弧流线，内部刻入经典的十字微槽（Cross Slit），
    /// 将盾面精细划分出四象限徽纹，并带中央内角微圆角倒角，具高辨识度的 Windows 管理员特质。
    /// 开启态与未开启态采用完全相同的四象限盾牌几何，仅通过颜色区分：
    /// 开启态为品牌紫（SctAccentBrush），未开启态为弱灰（SctMenuIconBrush）。
    /// </summary>
    public const string TrayAdmin = "M11.3 2.3l-6.2 2.4c-.65.25-1.1.88-1.1 1.6V10.8h6.5c.44 0 .8-.36.8-.8V2.3zM12.7 2.3l6.2 2.4c.65.25 1.1.88 1.1 1.6V10.8h-6.5c-.44 0-.8-.36-.8-.8V2.3zM4 12.2v.2c0 5.1 3.4 8.8 7.3 10.2V13c0-.44-.36-.8-.8-.8H4zM20 12.2v.2c0 5.1-3.4 8.8-7.3 10.2V13c0-.44.36-.8.8-.8H20z";

    /// <summary>管理员模式（已开启态，保持与 TrayAdmin 一致的四象限盾几何）。</summary>
    public const string TrayAdminOn = TrayAdmin;

    /// <summary>重新启动程序：环形箭头 (Material refresh)</summary>
    public const string TrayRestart = "M17.65 6.35C16.2 4.9 14.21 4 12 4c-4.42 0-7.99 3.58-7.99 8s3.57 8 7.99 8c3.73 0 6.84-2.55 7.73-6h-2.08c-.82 2.33-3.04 4-5.65 4-3.31 0-6-2.69-6-6s2.69-6 6-6c1.66 0 3.14.69 4.22 1.78L13 11h7V4l-2.35 2.35z";

    /// <summary>退出：exit_to_app（危险项，取色走 SctDangerBrush）</summary>
    public const string TrayExit = "M10.09 15.59L11.5 17l5-5-5-5-1.41 1.41L12.67 11H3v2h9.67l-2.58 2.59zM19 3H5c-1.11 0-2 .9-2 2v4h2V5h14v14H5v-4H3v4c0 1.1.89 2 2 2h14c1.1 0 2-.9 2-2V5c0-1.1-.9-2-2-2z";

    /// <summary>运行日志：文稿清单 (Material article)</summary>
    public const string TrayLog = "M19 3H5c-1.1 0-2 .9-2 2v14c0 1.1.9 2 2 2h14c1.1 0 2-.9 2-2V5c0-1.1-.9-2-2-2zm-5 14H7v-2h7v2zm3-4H7v-2h10v2zm0-4H7V7h10v2z";

    /// <summary>检查更新：向上圆圈箭头 (Material arrow_circle_up outline)</summary>
    public const string TrayUpdate = "M12 20c-4.41 0-8-3.59-8-8s3.59-8 8-8 8 3.59 8 8-3.59 8-8 8m0 2c5.52 0 10-4.48 10-10S17.52 2 12 2 2 6.48 2 12s4.48 10 10 10m-1-10v4h2v-4h3l-4-4-4 4h3z";

    // ===== 录屏参数条两枚（2026-09-21 图标稿拍板落地，走全局 Path.icon / Path.iconFill）=====

    /// <summary>声音（钮名 2026-09-22 由「录音来源」改短）＝喇叭（描边改良档：喉部与锥体并成一笔闭合折线，两道声波弧以 (12,12) 严格共心）。
    /// 2026-09-22 第三轮整条按 16/14.6 绕 (12,12) 放大：屏上尺寸一分不变，但紧包围盒长边从 14.6 钉到 16，
    /// 落笔从 1.97 回到全局那档 1.8（放大前各坐标见 git 那一版；共心关系随半径同比例放大而保留）。</summary>
    public const string AudioSource =
        "M3.45,9.81 H6.96 L12,5.42 V18.58 L6.96,14.19 H3.45 Z"
        + " M14.85,9.27 A3.95,3.95 0 0 1 14.85,14.73 M17.48,6.95 A7.45,7.45 0 0 1 17.48,17.05";

    // 录屏工具钮的几何**不在这里**：它在 Core 的 ToolbarRegistry.RecordIconPath（截图工具栏与设置页
    // "工具栏"编辑器共用那一份；Core 不引用主程序工程，故方向只能反过来）。2026-09-22 收口前是两处各一份。

    /// <summary>键鼠操作·键盘外框（描边件）：右下角开口的键盘，右下那一角让位给 <see cref="KeyMouseCursor"/>。
    /// <para>🔴 2026-09-24 第二版：**墨区自身必须是 16×16 的方件**。首版按用户给的 <c>Qwen_svg_20260922_5g2hiykdp.svg</c>
    /// 1:1 烘坐标，紧包围盒是 <c>18.066 × 11.223</c> 的扁件（墨高只有同排喇叭 13.16 的 85%、比方件少 30%），
    /// 用户直观感受是"跟其他 icon 比太扁、显得小、格格不入"。首版当年的补救是把元素盒从 16 抬到 18 档
    /// （全局 <c>Path.keymouse</c>）——那只放大盒子、不改几何，扁比例原样保留，等于没治。
    /// 本轮重画几何本身：三排键（3＋3＋2）＋空格撑到 y 12.4、指针探到 y 15.8 ⇒ 合并墨区 16×16 与同排逐枚等高，
    /// 元素盒随之回到全局 <c>Path.icon</c> 的 16 档，本族专属的 <c>Path.keymouse</c> 那一档已删除。</para>
    /// <para>🔴 **本族三件的坐标空间就是 0..16，不是同排别的图标那套 4..20**：走 <c>Stretch="None"</c> 后
    /// 几何单位 1:1 落在元素盒**左上角**，故"填满 16 盒"只能靠坐标自己写到 0..16。照抄别家的 4..20 会整体偏右下 4 DIP。
    /// 为什么必须 None：Avalonia 11.2.8 的 <c>Shape</c> 根本没有 <c>AlignmentX/AlignmentY</c>（实测属性清单只有
    /// Fill/Stretch/Stroke/DashArray/DashOffset/StrokeJoin/StrokeCap/StrokeThickness 八项），而 Uniform 的换算是
    /// <c>translate(-几何紧包围盒.Position) · scale(s)</c> ⇒ 缩放后的墨**钉在元素盒左上角**，非正方形图标必偏高
    /// (元素高 − 墨高)/2。本件首版墨高 8.966 时实测偏高 3.5 DIP（150% 屏上 5.5 px），喇叭墨高 13.16 偏高 1.4 DIP，
    /// 同一个病根。走 None 后几何坐标自己就是落位，居中在数据里一次烘死。</para>
    /// <para>圆角半径写 <c>3</c> 是**本排家族值**（马赛克／长截图／文字识别／翻译的圆角矩形一律 <c>A 3 3 0 0 1</c>）；
    /// 首版是 1.231 且用 <c>c</c> 贝塞尔手绘圆角，既偏档又与同排不同笔。</para>
    /// <para>🔴 **不许挂零面积钉盒子图**（首版每条路径开头那两条 <c>M4,7.517 H20 M20,7.517 V16.483</c> 已删）：
    /// 那是 Uniform 时代为了把三件钉到同一正方形盒才使的把戏，None 下包围盒根本不参与摆位、留着只会误导；
    /// 而它在**描边件**上更不是"不可见"——会被描成两条真实的 1.8 线段（§6.9 那条红线仍然有效）。
    /// 描边粗细取全局那档 1.8。</para>
    /// <para>连通域 11 件（外框＋9 键＋指针）逐件独立不粘连：指针与外框两条断头的最近距离 ≥3.2 DIP，
    /// 不再重演首版"开口被指针填满、两件糊成一团读不出指针形状"那个毛病。</para></summary>
    public const string KeyMouseFrame =
          "M 6.5,16 H 3 A 3,3 0 0 1 0,13 V 3 A 3,3 0 0 1 3,0 H 13 A 3,3 0 0 1 16,3 V 8";

    /// <summary>键鼠操作·键位（实心件，挂 <c>Path.icon iconFill</c>）：三排圆角矩形键 ＋ 一横空格，
    /// 单枚 2.4 × 1.6 DIP、圆角 0.4、列距 3.8、行距 2.8；第三排只两枚、空格也只半宽——
    /// 右下角那一片是留给 <see cref="KeyMouseCursor"/> 的，键位铺满就会和指针糊在一起。
    /// 与 <see cref="KeyMouseFrame"/> 同处 0..16 坐标空间，使用前提（必须 <c>Stretch="None"</c>）见其说明。
    /// 分成多条 Path 是**必须**的：外框走描边、键位走填充，同一条上两种上色互相污染（整条会被描边再加粗一圈）。</summary>
    public const string KeyMouseKeys =
          "M 2.6,2.4 H 4.2 A 0.4,0.4 0 0 1 4.6,2.8 V 3.6 A 0.4,0.4 0 0 1 4.2,4 H 2.6 A 0.4,0.4 0 0 1 2.2,3.6 V 2.8 A 0.4,0.4 0 0 1 2.6,2.4 Z"
        + " M 6.4,2.4 H 8 A 0.4,0.4 0 0 1 8.4,2.8 V 3.6 A 0.4,0.4 0 0 1 8,4 H 6.4 A 0.4,0.4 0 0 1 6,3.6 V 2.8 A 0.4,0.4 0 0 1 6.4,2.4 Z"
        + " M 10.2,2.4 H 11.8 A 0.4,0.4 0 0 1 12.2,2.8 V 3.6 A 0.4,0.4 0 0 1 11.8,4 H 10.2 A 0.4,0.4 0 0 1 9.8,3.6 V 2.8 A 0.4,0.4 0 0 1 10.2,2.4 Z"
        + " M 2.6,5.2 H 4.2 A 0.4,0.4 0 0 1 4.6,5.6 V 6.4 A 0.4,0.4 0 0 1 4.2,6.8 H 2.6 A 0.4,0.4 0 0 1 2.2,6.4 V 5.6 A 0.4,0.4 0 0 1 2.6,5.2 Z"
        + " M 6.4,5.2 H 8 A 0.4,0.4 0 0 1 8.4,5.6 V 6.4 A 0.4,0.4 0 0 1 8,6.8 H 6.4 A 0.4,0.4 0 0 1 6,6.4 V 5.6 A 0.4,0.4 0 0 1 6.4,5.2 Z"
        + " M 10.2,5.2 H 11.8 A 0.4,0.4 0 0 1 12.2,5.6 V 6.4 A 0.4,0.4 0 0 1 11.8,6.8 H 10.2 A 0.4,0.4 0 0 1 9.8,6.4 V 5.6 A 0.4,0.4 0 0 1 10.2,5.2 Z"
        + " M 2.6,8 H 4.2 A 0.4,0.4 0 0 1 4.6,8.4 V 9.2 A 0.4,0.4 0 0 1 4.2,9.6 H 2.6 A 0.4,0.4 0 0 1 2.2,9.2 V 8.4 A 0.4,0.4 0 0 1 2.6,8 Z"
        + " M 6.4,8 H 8 A 0.4,0.4 0 0 1 8.4,8.4 V 9.2 A 0.4,0.4 0 0 1 8,9.6 H 6.4 A 0.4,0.4 0 0 1 6,9.2 V 8.4 A 0.4,0.4 0 0 1 6.4,8 Z"
        + " M 2.6,10.8 H 7 A 0.4,0.4 0 0 1 7.4,11.2 V 12 A 0.4,0.4 0 0 1 7,12.4 H 2.6 A 0.4,0.4 0 0 1 2.2,12 V 11.2 A 0.4,0.4 0 0 1 2.6,10.8 Z";

    /// <summary>键鼠操作·指针（实心件，挂 <c>Path.icon iconFill</c>）：标准箭头轮廓七点折线，
    /// 尖在左上 (9.6,8.15)、尾探向右下，占满外框让出的那一角（墨区 x 9.6–15、y 8.15–15.8）。
    /// 首版搬的是稿上那枚斜向长尾曲线剪影，实测在 16 DIP 下读不出指针、只成一团墨，故换成箭头折线。
    /// 使用前提（必须 <c>Stretch="None"</c>、坐标空间 0..16）见 <see cref="KeyMouseFrame"/>。</summary>
    public const string KeyMouseCursor =
          "M 9.6,8.15 L 9.6,15.125 L 11.4,13.55 L 12.525,15.8 L 13.65,15.215 L 12.525,13.1 L 15,12.875 Z";

    /// <summary>截图参数条·显示鼠标光标（16×16 坐标空间，<c>Stretch="None"</c>）：
    /// 尖在左上 (4.2, 2.2)、尾向右下 (10.6, 12.9)，与 <c>Path.icon</c> 1.6–1.8 线宽圆角风格一致。</summary>
    public const string CaptureCursorPointer =
          "M 4.2,2.2 L 4.2,12.6 L 6.9,10.0 L 8.9,13.8 L 10.6,12.9 L 8.6,9.2 L 12.2,9.0 Z";

    /// <summary>重新录制（录屏控制条·描边件）：整圈 r8 走满 4–20、开口挪到**左上斜角**（185°→225° 的大弧），
    /// 行进端装实心三角箭头指向左下＝逆时针"转回去"，圆心一枚实心点＝"再来一段录制"。
    /// <para>旧件（<c>M20,12 A8,8 0 1 1 14,4.3 M20,4.5 V9 H15.5</c>）实测三处毛病：右上角那道直角折头与环之间
    /// 口子太大，环不再闭合，16 DIP 下整个读成"一个带缺口的 C/G"；与通用"刷新"同形，读不出"录制"；
    /// 盒 16×16 而描边墨区撑满，比同排喇叭（14×13.2）显重。</para>
    /// <para>另外两版已渲染否决：双弧＋两枚箭头读成"同步/循环"、两枚箭头互相抢注意力；
    /// 环内一短竖**明确读成电源键 ⏻**，语义完全错。</para>
    /// <para>环自身墨区即 16×16 ⇒ 挂 0 条钉盒子图（描边件挂钉盒会被描成实线，见 <see cref="KeyMouseFrame"/> 那条红线）。</para></summary>
    public const string RestartStroke = "M4.03,11.303 A8,8 0 1 0 6.343,6.343";

    /// <summary>重新录制（录屏控制条·实心件，挂 <c>Path.icon iconFill</c>）：圆心录制点 r2.5（与环内沿净空 ≥1.2，
    /// 16 DIP 下不粘）＋ 装在环行进端（225°）的实心三角箭头。开头两条零面积子图把盒钉到与
    /// <see cref="RestartStroke"/> 逐字一致（4–20 × 4–20）；两者都必须同盒，否则 Uniform 各按自身墨区缩放、
    /// 环与点就错开了。实心件与描边件同挂 16 盒（本件的盒即描边件的盒，不取 §6.9 那档 17.8——
    /// 17.8 是给**独立**实心件与描边件同带用的，这里两件套叠在同一格里，盒必须一致）。</summary>
    public const string RestartFill =
        "M4,4 H20 M20,4 V20"
        + " M12,12 m-2.5,0 a2.5,2.5 0 1 0 5,0 a2.5,2.5 0 1 0 -5,0"
        + " M4.08,8.606 L7.545,7.545 L5.141,5.141 Z";

    // ===== 录屏描边件成套（2026-09-22 第三轮：从预览窗／控制条／遮罩的内联散落归位，§6.9）=====
    // 🔴 先把机制钉死（Avalonia 11.2.8 源码 Shape.ArrangeOverride / CalculateSizeAndTransform 逐行读过）：
    //    `Stretch=Uniform` 的缩放系数 = min(盒宽÷墨宽, 盒高÷墨高)，只按**几何紧包围盒**算，
    //    而这条缩放是烘焙进几何的 MatrixTransform；描边用的是独立的 Pen，`StrokeThickness` 是最终 DIP、
    //    **不随这个缩放变**（源码注释原话：拿含线宽的 GetRenderBounds 去算 "isn't correct"）。
    //    ⇒ 凡挂 `Path.icon` 的件落笔一律 1.8 DIP，粗细本来就没有"飘"这一说（设计规范 §6.9 的离屏实测同此）。
    //    那长边还要不要钉 16？要，但理由不是"线宽"，是下面这两条真会变的量：
    //    ① 墨迹被放大的倍率：长边 12 的几何要 ×1.33 才铺满 16 盒，长边 19 的要 ×0.84。倍率不同 ⇒
    //       各件内部的留白、圆角、笔画间距被按不同倍数拉扯，而同排线宽恒 1.8 ⇒ 并看就是"不是一套"。
    //       钉成长边 16 = 缩放系数恒 1.0 = 写下的坐标就是屏上 DIP，圆角 1.5 就是 1.5。
    //    ② 直线件的中心坐标落在 .5 上会糊：1.8 描边以 x=7.5 为中心 ⇒ 覆盖 6.6–8.4，摊到三个像素上是
    //       0.4/1.0/0.4（看着像一根硬线带两圈毛边）；以 x=7 为中心 ⇒ 覆盖 6.1–7.9，摊到两个像素 0.9/0.9
    //       （看着就是一档干净的线）。故凡水平／垂直的直笔一律走整数中心，斜笔不受这条影响。
    //    实心件另按 §6.9 取 17.8 盒：描边件外沿＝墨迹 16＋线宽 1.8＝17.8，实心件没有描边要与之同带只能把盒子撑到 17.8。
    //    改任何一条坐标前先重算这条的包围盒长边与直笔中心。

    /// <summary>暂停（两竖）：控制条与预览窗此前各画各的（两竖间距一份 9、一份 6 个单位，缩放后 9.6 与 6.9），
    /// 同一件事两种画法就是漂移。现统一取控制条那一档（间距 9）。
    /// ⚠ 两竖中心走整数（x 7 与 16，不是 7.5 与 16.5）：1.8 描边压在 .5 上会摊成 0.4/1.0/0.4 三像素，
    /// 读起来就是"这根比旁边那根糊"。y 走满 4–20＝长边 16 ⇒ 缩放系数 1.0；实心档 <see cref="Play"/>
    /// 的 17.8 盒纵向也是 17.8，同一格两种状态切换时外沿不跳。</summary>
    public const string Pause = "M 7 4 L 7 20 M 16 4 L 16 20";

    /// <summary>关闭（描边 X）：不用 Material 那枚实心 <see cref="Close"/>，实心件要与描边件同带得按 §6.9
    /// 另配 17.8 盒子，钉黑条上两种混排反而更容易对不齐。旧写法 12×12（x、y 均 6–18）被 Uniform 放大 1.33 倍
    /// 才铺满 16 盒——线宽仍是 1.8，但留白与笔画间距被单独拉大一档，与同排长边 16 的几枚不成一套，故改成走满 4–20。</summary>
    public const string CloseStroke = "M 4 4 L 20 20 M 20 4 L 4 20";

    /// <summary>放弃／删除（描边垃圾桶）：实心档 <see cref="Delete"/> 是同义的 Material 件，
    /// 墨量压不过同条的描边钮，故录屏这一路用描边版。旧写法长边 14（x、y 均 5–19）⇒ 整条被放大 1.14 倍，
    /// 现按 16/14 绕中心 (12,12) 放大后重排＝屏上尺寸一分不变；提手两竖与桶内两道沟的中心都收进整数格
    /// （9.5/14.5 → 10/14，16.5 → 16），理由同 <see cref="Pause"/> 那条。</summary>
    public const string TrashStroke =
        "M 4 7 H 20 M 10 7 V 4 H 14 V 7 M 6.5 7 L 7.7 20 H 16.3 L 17.5 7 M 10 11 V 16 M 14 11 V 16";

    /// <summary>最小化（Material remove 那枚实心横条）：实心件，走 <c>Path Fill</c> 上色（与
    /// <see cref="SaveAsIcon"/> 同款写法），不是 <c>Classes="icon"</c>。2026-09-29 从翻译结果窗的私有
    /// 常量上收到这一处，两窗共用一份。⚠ 包围盒中心必须落在 24 视框的 12 上，否则缩放后不居中。</summary>
    public const string Minimize = "M5 11h14v2H5z";

    /// <summary>快速保存（描边：箭头落入托盘槽）。🔴 2026-09-22 起此值与截图工具栏 BtnQuickSave
    /// **逐字同一份**（用户实报："保存用截图工具栏的快速保存按钮跟 icon，另存为也是，请直接复用"）——
    /// 此前预览窗用一枚"微调版"（箭羽 7.5/16.5、托盘圆角 1.5），与截图侧那枚同义不同形，
    /// 16 DIP 下肉眼可辨，正是"冗余与割裂感"的一处。收编后两窗同引本常量，单一来源。
    /// 上色与盒子走截图侧同款写法：Classes="icon"（16 盒＋Uniform＋描边 1.8）。</summary>
    public const string QuickSaveIcon = ScreenCaptureTool.Core.ToolbarRegistry.QuickSaveIcon;

    /// <summary>另存为（Material 软盘，实心 Fill 上色）。🔴 2026-09-22 起与截图工具栏 BtnSaveAs
    /// 逐字同一份（理由同 <see cref="QuickSaveIcon"/>）——此前预览窗自造了一枚描边文件夹，
    /// 与截图侧的实心软盘同义不同形。⚠ 上色方式与截图侧完全一致：**Fill 上色**（SctIconBrush）、
    /// Stretch=Uniform、Width/Height=16、无描边——不是 Classes="icon"（描边件），两窗写法必须同款。</summary>
    public const string SaveAsIcon =
        "M15,9H5V5H15M12,19A3,3 0 0,1 9,16A3,3 0 0,1 12,13A3,3 0 0,1 15,16A3,3 0 0,1 12,19M17,3H5C3.89,3 3,3.9 3,5V19A2,2 0 0,0 5,21H19A2,2 0 0,0 21,19V7L17,3Z";

    /// <summary>复制到剪贴板（描边两页错叠）：前页整圈 4–14 × 10–20，后页只画**露出来的那一段**
    /// （10–20 × 4–14，两端正好停在前页的边上＝被压住的样子）。两页合起来长边 16 ⇒ 缩放系数 1.0，
    /// 直笔中心全在整数格。旧写法长边 13.5、后页只剩一截 3 单位的孤钩，整条读不出"两页"，看着像个缺角的方框。</summary>
    public const string CopyOutline =
        "M 4 11.5 A 1.5 1.5 0 0 1 5.5 10 H 12.5 A 1.5 1.5 0 0 1 14 11.5 V 18.5 A 1.5 1.5 0 0 1 12.5 20 H 5.5 A 1.5 1.5 0 0 1 4 18.5 Z"
        + " M 10 10 V 5.5 A 1.5 1.5 0 0 1 11.5 4 H 18.5 A 1.5 1.5 0 0 1 20 5.5 V 12.5 A 1.5 1.5 0 0 1 18.5 14 H 14";

    /// <summary>警示三角（三角轮廓＋感叹号）：录屏遮罩徽标上的降级提醒。感叹号下那一点画成 0.2 高的短横，
    /// 因为纯圆点在这个尺寸下会被抗锯齿糊掉。长边钉 16（底 4–20），高 15 让三角形不显呆；
    /// 徽标那一格把盒子收到 13（行高只有 22），线宽仍走全局那档 1.8——小盒子里 1.8 相对偏重是刻意的，
    /// 原先这里自写 1.6 与全软件那一档差 0.2，同条并排看就是"这根细一点"，已收回全局。</summary>
    public const string WarnTriangle = "M 12 4 L 20 19 L 4 19 Z M 12 10 L 12 14.5 M 12 17.2 L 12 17.4";

    // ⚠ 这里曾有一个 Rasterize(几何 → 16 DIP 位图) 方法，供托盘 NativeMenuItem.Icon 使用，
    // 已随「托盘图标改用 Path 矢量」整体删除（无任何调用方）。不要再加回来：
    // 位图那条路是「托盘图标显示不全」连查四轮的根源——框架在
    // NativeMenuBarPresenter.CreateContainerForNativeItem 里把位图包成 `new Image { Source = i }`，
    // 不带任何尺寸约束，位图按自身尺寸参与布局、超出图标槽位即被裁掉右下角；
    // 而那个 Image 位于 MenuItem.Icon 属性内、由模板 PART_IconPresenter 承载，
    // 样式选择器（含 /template/ 与全局 Image）都够不到它。
    // 正解是 MenuItem.Icon 的类型为 object?，直接放 CreateIcon(...) 造的 Path 即可，
    // 与贴图右键菜单同一套实现，见 App.axaml.cs 的 HookTrayMenuIconFixer()。

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, StreamGeometry> GeometryCache =
        new(System.StringComparer.Ordinal);

    /// <summary>获取并缓存解析后的矢量几何，避免每次弹出菜单重复解析 SVG 路径。</summary>
    public static StreamGeometry GetOrParseGeometry(string geometry)
        => GeometryCache.GetOrAdd(geometry, static g => StreamGeometry.Parse(g));

    /// <summary>按几何字符串创建单色图标（颜色由样式类承担）。</summary>
    public static Avalonia.Controls.Shapes.Path CreateIcon(string geometry, string styleClass = "sctIcon")
    {
        return new Avalonia.Controls.Shapes.Path
        {
            Classes = { styleClass },
            Data = GetOrParseGeometry(geometry)
        };
    }
}
