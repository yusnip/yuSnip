using System;

namespace ScreenCaptureTool.Platform
{
    /// <summary>
    /// macOS stand-ins for the Windows-only desktop helpers. The shared application code
    /// compiles against these signatures; features that only exist on Windows degrade
    /// gracefully instead of touching Win32 entry points.
    /// </summary>
    public enum SelectedTextGrabStatus
    {
        GrabbedText,
        NothingChanged,
        ChangedNotText,
        BlockedForeground,
        BlockedElevation,
        Failed,
    }

    public sealed class SelectedTextGrabResult
    {
        public SelectedTextGrabStatus Status { get; set; } = SelectedTextGrabStatus.Failed;
        public string? Text { get; set; }
        public string? Html { get; set; }
        public bool ClipboardRestored { get; set; }
        public string? UserHint { get; set; }
        public string Detail { get; set; } = string.Empty;
    }

    public static class SelectedTextGrabber
    {
        public static SelectedTextGrabResult Grab()
            => new() { Status = SelectedTextGrabStatus.Failed, Detail = "Selected-text grab is Windows-only" };
    }

    public sealed class SessionNotification : IDisposable
    {
        public event Action? SessionLocked;
        public event Action? SessionUnlocked;
        public bool IsRegistered => false;
        public void Dispose() { }
    }
}

namespace ScreenCaptureTool.Platform.Media
{
    public static class MediaFoundation
    {
        public const uint HardwareTransforms = 1, DisableThrottling = 2;
        public static readonly Guid Video = default, Audio = default, H264 = default, Rgb32 = default, Aac = default, Pcm = default;
        public const uint Bitrate = 0, FrameSize = 0, FrameRate = 0, PixelAspect = 0, Interlace = 0, Stride = 0, Channels = 0, SampleRate = 0, BytesPerSecond = 0, BitsPerSample = 0, AacPayload = 0, AacProfile = 0;
        public static ulong Pair(uint a, uint b) => ((ulong)b << 32) | a;
    }
}
