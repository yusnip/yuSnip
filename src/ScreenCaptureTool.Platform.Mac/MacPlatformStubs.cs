using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace ScreenCaptureTool.Platform
{
    /// <summary>macOS no-op stand-in for Windows MessageOnlyWindow.</summary>
    public readonly struct WindowMessage
    {
        public readonly IntPtr Hwnd;
        public readonly uint Message;
        public readonly IntPtr WParam;
        public readonly IntPtr LParam;
        public WindowMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
        { Hwnd = hwnd; Message = message; WParam = wParam; LParam = lParam; }
    }

    public sealed class MessageOnlyWindow : IDisposable
    {
        public event Action<WindowMessage>? MessageReceived;
        public IntPtr Handle => IntPtr.Zero;
        public T InvokeOnPumpThread<T>(Func<T> func, int timeoutMs = 3000) => func();
        public void WaitForReady(int timeoutMs = 3000) { }
        public bool PostMessage(uint msg, IntPtr wParam, IntPtr lParam) => false;
        public void Dispose() { }
    }
}

namespace ScreenCaptureTool.Platform.Accessibility
{
    public static class AccessibilityHelper
    {
        public static Action<string>? LogHandler { get; set; }
    }
    public static class UIAutomationHelper
    {
        public static Action<string>? LogHandler { get; set; }
    }
    public interface IAccessible { }
}

namespace ScreenCaptureTool.Platform.Audio
{
    public enum WasapiStreamKind { SystemLoopback, Microphone }
    public sealed class WasapiDualCapture : IDisposable
    {
        public event Action<WasapiStreamKind>? DeviceLost;
        public string? LastStartError => "macOS audio capture not implemented";
        public bool StartStream(WasapiStreamKind kind) => false;
        public void SuspendAll() { }
        public void ResumeAll() { }
        public void Dispose() { }
    }
    public sealed class AudioMixerFeed : IDisposable
    {
        public AudioMixerFeed(WasapiDualCapture capture, bool system, bool mic, float micVolume) { }
        public void Reset() { }
        public void Dispose() { }
    }
}

namespace ScreenCaptureTool.Platform.Media
{
    public sealed class MediaFoundationContext : IDisposable { public void Dispose() { } }
    public static class WindowsGifWriter
    {
        public static void Write(IReadOnlyList<byte[]> frames, int width, int height, int delayCs, Stream output)
            => throw new NotSupportedException("WindowsGifWriter is Windows-only");
    }
}
