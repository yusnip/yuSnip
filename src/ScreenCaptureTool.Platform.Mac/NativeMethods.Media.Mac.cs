using System.Runtime.InteropServices;
using ScreenCaptureTool.Platform;

namespace ScreenCaptureTool.Platform;

public static partial class NativeMethods
{
    // Media Foundation 使用裸 COM 指针，避免 NativeAOT 的内置 COM 封送。
    public static int MFStartup(uint version, uint flags) {  return default!; }
    public static int MFShutdown() {  return default!; }
    public static int MFCreateAttributes(out nint attributes, uint initialSize) { attributes = default!; return default!; }
    public static int MFCreateMediaType(out nint mediaType) { mediaType = default!; return default!; }
    public static int MFCreateSample(out nint sample) { sample = default!; return default!; }
    public static int MFCreateMemoryBuffer(uint size, out nint buffer) { buffer = default!; return default!; }
    public static int MFCreateSinkWriterFromURL(string url, nint byteStream, nint attributes, out nint writer) { writer = default!; return default!; }
    public static int MFCreateSourceReaderFromURL(string url, nint attributes, out nint reader) { reader = default!; return default!; }
    public static int MediaCoInitializeEx(nint reserved, uint flags) {  return default!; }
    public static void MediaCoUninitialize() {  }
    public static bool StretchBlt(nint dest, int x, int y, int width, int height,
        nint source, int sourceX, int sourceY, int sourceWidth, int sourceHeight, int rop) {  return default!; }
    public static int SetStretchBltMode(nint dc, int mode) {  return default!; }
    public static bool GetCursorInfo(ref RecordingCursorInfo info) {  return default!; }
    public static nint LoadCursorW(nint hInstance, nint lpCursorName) {  return default!; }
    public static bool GetIconInfo(nint icon, out RecordingIconInfo info) { info = default!; return default!; }
    public static bool DrawIconEx(nint dc, int x, int y, nint icon, int width, int height,
        uint step, nint brush, uint flags) {  return default!; }
    public static nint CopyIcon(nint hIcon) {  return default!; }
    public static bool DestroyIcon(nint hIcon) {  return default!; }
    public static int GetBitmapObject(nint hgdiobj, int cbBuffer, out GdiBitmap lpvObject) { lpvObject = default!; return default!; }
    public static int GetDIBits(nint hdc, nint hbmp, uint uStartScan, uint cScanLines,
        [Out] byte[]? lpvBits, ref BITMAPINFO lpbi, uint uUsage) {  return default!; }
    public static int GetSystemMetricsForDpi(int nIndex, uint dpi) { return GetSystemMetrics(nIndex); }
    public static nint MonitorFromPoint(POINT pt, uint dwFlags) { return IntPtr.Zero; }
    public static int GetDpiForMonitor(nint hmonitor, int dpiType, out uint dpiX, out uint dpiY) { uint dpi = (uint)(96.0 * DpiHelper.GetSystemScale()); dpiX = dpi; dpiY = dpi; return 0; }

    public const int SM_CXCURSOR = 13;
    public const int SM_CYCURSOR = 14;
    public const uint MONITOR_DEFAULTTONEAREST = 2;
    public const int MDT_EFFECTIVE_DPI = 0;

    [StructLayout(LayoutKind.Sequential)]
    public struct GdiBitmap
    {
        public int Type;
        public int Width;
        public int Height;
        public int WidthBytes;
        public ushort Planes;
        public ushort BitsPixel;
        public nint Bits;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct RecordingCursorInfo
    {
        public uint Size, Flags;
        public nint Cursor;
        public int X, Y;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct RecordingIconInfo
    {
        public int IsIcon;
        public uint HotspotX, HotspotY;
        public nint Mask, Color;
    }
}
