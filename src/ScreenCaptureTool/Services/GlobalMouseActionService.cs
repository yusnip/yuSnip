using System;
using System.Collections.Generic;
using System.Drawing;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using ScreenCaptureTool.Core;
using ScreenCaptureTool.Core.Actions;
using ScreenCaptureTool.Platform;

namespace ScreenCaptureTool.Services;

/// <summary>跨钩子线程和界面的单次鼠标操作；窗口准备期间也保留最后坐标及松手、取消状态。</summary>
public sealed class MouseActionGesture
{
    private readonly object _gate = new();
    private Point _position;
    private bool _released;
    private bool _cancelled;
    private bool _moved;
    private long _updatedTimestamp;
    private long _updateCount;
    public Point Start { get; }
    public long StartedTimestamp { get; } = Stopwatch.GetTimestamp();

    public MouseActionGesture(Point start) { Start = start; _position = start; _updatedTimestamp = StartedTimestamp; }

    public (Point Position, bool Released, bool Cancelled, bool Moved) Read()
    {
        lock (_gate) return (_position, _released, _cancelled, _moved);
    }

    /// <summary>同一锁内读取输入与时间，诊断只由 UI 消费；钩子里不写日志、不触碰控件。</summary>
    internal (Point Position, bool Released, bool Cancelled, bool Moved, long UpdatedTimestamp, long UpdateCount) ReadTimed()
    {
        lock (_gate) return (_position, _released, _cancelled, _moved, _updatedTimestamp, _updateCount);
    }

    internal void Update(Point position, bool released)
    {
        lock (_gate)
        {
            _position = position;
            _updatedTimestamp = Stopwatch.GetTimestamp();
            _updateCount++;
            _released |= released;
            _moved |= Math.Abs(position.X - Start.X) >= CaptureSession.DragThresholdPx
                || Math.Abs(position.Y - Start.Y) >= CaptureSession.DragThresholdPx;
        }
    }

    public void Cancel()
    {
        lock (_gate) _cancelled = true;
    }
}

/// <summary>
/// 在专用 Win32 消息泵监听组合鼠标和附加辅助键的键盘组合，共用原键消费与补发。
/// 钩子只读绑定快照和原生状态，不访问 Avalonia 控件；认领后配对处理按下／松开。
/// </summary>
internal sealed class GlobalMouseActionService : IDisposable
{
    private readonly MessageOnlyWindow _pump = new();
    private NativeMethods.LowLevelMouseProc _mouseProc;
    private int _mouseHookGeneration = 1;
    private int _mouseCallbackDepth;
    private readonly List<NativeMethods.LowLevelMouseProc> _mouseProcKeepAlive = [];
    private readonly record struct MouseHookEvent(IntPtr Message, int X, int Y, uint MouseData, uint Flags, uint Time, IntPtr Extra);
    private readonly List<MouseHookEvent> _activeMouseEvents = [];
    private readonly List<(IntPtr Hook, NativeMethods.LowLevelMouseProc Proc)> _retiredMouseHooks = [];
    private NativeMethods.LowLevelKeyboardProc _keyboardProc;
    private int _keyboardHookGeneration = 1;
    private int _keyboardCallbackDepth;
    private readonly List<NativeMethods.LowLevelKeyboardProc> _keyboardProcKeepAlive = [];
    private readonly List<KeyboardHookEvent> _activeKeyboardEvents = [];
    private readonly record struct KeyboardHookEvent(IntPtr Message, uint Key, uint Scan, uint Flags, uint Time, IntPtr Extra);
    private readonly List<(IntPtr Hook, NativeMethods.LowLevelKeyboardProc Proc)> _retiredKeyboardHooks = [];
    private readonly Action<ActionDefinition, MouseActionGesture?> _dispatch;
    private readonly Func<ActionDefinition, bool> _canStart;
    private readonly Func<ActionDefinition, bool> _canStartKeyboard;
    private readonly Func<IntPtr, bool>? _allowKeyboardInOwnWindow;
    private bool _recordingPaused;
    private readonly uint _processId = (uint)Environment.ProcessId;
    private IntPtr _allowedSettingsWindow;
    private IntPtr _allowedFloatingForegroundWindow;
    private ActionDefinition[] _bindings = Array.Empty<ActionDefinition>();
    private ActionDefinition[] _keyboardBindings = [];
    private readonly HashSet<uint> _keyboardOwnedKeys = [];
    private readonly HashSet<uint> _peerRestoredKeys = [];
    private readonly HashSet<uint> _restoredKeyboardOwnedKeys = [];
    private readonly HashSet<uint> _abandonedRestoreReleases = [];
    private long _abandonedRestoreAt;
    private readonly HashSet<uint> _rawReleasedOwnedKeys = [];
    private readonly HashSet<uint> _rawReleasedSharedKeys = [];
    private readonly Action<ActionDefinition> _dispatchKeyboard;
    private IntPtr _mouseHook;
    private IntPtr _keyboardHook;
    private ActionDefinition? _ownedAction;
    private MouseActionGesture? _gesture;
    private uint _menuMask;
    private bool _escapeOwned;
    private bool _disposed;
    private const uint PrefixReplayMessage = 0x8000 + 82;
    private const uint RefreshHooksMessage = 0x8000 + 83;
    private const uint PowerSuspendResumeMessage = 0x8000 + 84;
    private const int MousePrefixDragThresholdPx = 8;
    private readonly MousePrefixSession _prefix;
    private readonly HashSet<uint> _physicalKeys = [];
    private readonly Dictionary<uint, ActionMouseKey> _physicalKeyDetails = [];
    private readonly Dictionary<uint, long> _physicalKeyLastDownTick = [];
    private readonly HashSet<uint> _peerSwallowedModifiers = [];
    private readonly HashSet<uint> _peerObservedPrefixes = [];
    private readonly Dictionary<uint, long> _peerObservedLastDownTick = [];
    private readonly HashSet<uint> _peerObservedSawRepeat = [];
    private readonly HashSet<uint> _peerYieldedPrefixes = [];
    private readonly Dictionary<uint, long> _peerYieldedLastDownTick = [];
    private readonly HashSet<uint> _peerConsumedHeldPrefixes = [];
    private long _peerRemapSuppressUntilTick;
    private bool _peerRemapSuppressedNonModifier;
    private readonly HashSet<uint> _peerRemapSuppressedDownVks = [];
    private readonly HashSet<uint> _deferredPhysicalPrefixes = [];
    private readonly HashSet<uint> _typingRejectedKeys = [];
    private readonly HashSet<uint> _physicallyReleasedKeys = [];
    private bool _sessionNotificationRegistered;
    private IntPtr _powerNotifyHandle;
    private NativeMethods.DeviceNotifyCallbackRoutine? _powerNotifyDelegate;
    private long _lastTimerTick;
    private long _lastTimerUtcMs;
    private long _resumeRefreshAt1;
    private long _resumeRefreshAt2;
    private long _resumeRefreshExpireAt;
    private long _lastKeyboardHookTick;
    private long _lastHookOrderHealTick;
    private int _hookOrderHealStreak;
    private string? _pendingHookOrderHealReason;
    private uint _drainingHookUpVk;
    private long _kbPrefixLastDownTick;
    private bool _kbPrefixSawRepeat;
    private int _kbPrefixMaxRepeatGapMs;
    private bool _kbPrefixRepeatSuppressed;
    private int _kbRepeatDelayMs = 500;
    private int _kbRepeatIntervalMs = 33;
    private readonly Dictionary<uint, long> _deferredPrefixLastDownTick = [];
    private readonly HashSet<uint> _deferredPrefixSawRepeat = [];
    private readonly HashSet<uint> _deferredPrefixPassedToOs = [];
    private readonly HashSet<uint> _deferredPrefixRepeatSuppressed = [];
    private long _lastOwnCaptureEndedTick;
    internal Func<long>? TestTickSource { get; set; }
    internal Func<uint, bool>? TestAsyncKeyDown { get; set; }
    private MousePrefixNative.Context _prefixContext;
    private Point _mousePrefixStart;
    private MousePrefixNative.MouseContext _mousePrefixContext;
    private int _mousePrefixLostUpTicks;
    private readonly HashSet<uint> _passedPeerRestoredDowns = [];
    private volatile bool _ownCaptureActive;
    private bool _prefixTimer;
    private readonly nuint _testInputTag;
    private readonly Func<int, IntPtr, IntPtr, IntPtr>? _testKeyboardChain;
    private readonly Func<int, IntPtr, IntPtr, IntPtr>? _testMouseChain;
    private readonly Func<MousePrefixNative.Context>? _testReadContext;
    private readonly Func<MousePrefixNative.Context, bool>? _testCanReplay;
    private readonly Func<NativeMethods.INPUT[], uint>? _testSend;
    private bool _prefixHookFailed;
    private readonly SharedKeyboardInput _sharedKeyboard;
    private readonly KeyboardPeerStartupMonitor? _peerStartup;
    private long _lastRefreshWaitRequest, _lastRefreshWaitAt;
    private string? _lastRefreshWaitReason;
    private readonly HashSet<uint> _sharedReleases = [];
    private readonly HashSet<uint> _restoredReleases = [];
    private readonly HashSet<uint> _sharedConsumedKeys = [];
    private uint _sharedConsumedModifiers;
    private long _sharedConsumedAt;
    private bool _yieldedToPeer;
    private bool _peerClaimedPrefix;
    private bool _prefixFromPeerRestore;
    private readonly HashSet<ActionMouseButton> _mouseSharedReleases = [];
    private readonly HashSet<ActionMouseButton> _mouseRestoredReleases = [];
    private readonly Dictionary<ActionMouseButton, Point> _sharedMouseStart = [];
    private readonly HashSet<ActionMouseButton> _sharedMouseMoved = [];
    private readonly HashSet<ActionMouseButton> _rawReleasedSharedMouseButtons = [];
    private ActionMouseButton _sharedMouseConsumedButton;
    private long _sharedMouseConsumedAt;
    private bool _mousePeerClaimedPrefix;
    private bool _mouseYieldedToPeer;
    private bool _mousePrefixFromPeerRestore;
    private long _lastMouseHookTick;
    private Point _lastPolledCursor;
    private long _cursorMovedWithoutHookSince;
    private long _lastAutoRehookTick;
    private bool HasKeyboardMousePrefixBindings => Array.Exists(_bindings, action => action.MousePrefixKey.IsKeyboardKey);
    private bool HasMouseButtonPrefixBindings => Array.Exists(_bindings, action => action.MousePrefixKey.IsMouseButton);
    private bool HasNativeModifierMouseBindings => Array.Exists(_bindings, action => ActionMouseBinding.EffectiveModifiers(action) != 0);
    // 记录最近一次物理右键按下的屏幕坐标（供托盘菜单锚定避开跨进程转发延迟）
    private static long _lastPhysicalRightDownTick;
    private static long _lastPhysicalRightDownPacked;

    private static void RecordPhysicalRightDown(int x, int y)
    {
        long packed = ((long)(uint)y << 32) | (uint)x;
        Volatile.Write(ref _lastPhysicalRightDownPacked, packed);
        Volatile.Write(ref _lastPhysicalRightDownTick, Environment.TickCount64);
    }

    internal static bool TryGetRecentPhysicalRightDown(int maxAgeMs, out Point point)
    {
        long tick = Volatile.Read(ref _lastPhysicalRightDownTick);
        if (tick != 0 && Environment.TickCount64 - tick <= maxAgeMs)
        {
            long packed = Volatile.Read(ref _lastPhysicalRightDownPacked);
            point = new Point(unchecked((int)(packed & 0xFFFFFFFFL)), unchecked((int)(packed >> 32)));
            return true;
        }
        point = default;
        return false;
    }

    // Quicker 的恢复输入使用 0x2234 标记；只在当前实际组合附近处理，不接管普通模拟输入。
    private const nuint QuickerRestoreTag = 0x2234;

    public GlobalMouseActionService(Action<ActionDefinition, MouseActionGesture?> dispatch, Func<ActionDefinition, bool> canStart,
        nuint testInputTag = 0, Action<ActionDefinition>? dispatchKeyboard = null,
        Func<int, IntPtr, IntPtr, IntPtr>? testKeyboardChain = null,
        Func<ActionDefinition, bool>? canStartKeyboard = null, Func<IntPtr, bool>? allowKeyboardInOwnWindow = null,
        Func<MousePrefixNative.Context>? testReadContext = null,
        Func<MousePrefixNative.Context, bool>? testCanReplay = null,
        Func<NativeMethods.INPUT[], uint>? testSend = null,
        Func<int, IntPtr, IntPtr, IntPtr>? testMouseChain = null)
    {
        if ((testKeyboardChain != null || testMouseChain != null) && testInputTag == 0)
            throw new ArgumentException("后台钩子链夹具必须显式设置探针输入标记");
        if (testKeyboardChain == null && testMouseChain == null && (testReadContext != null || testCanReplay != null || testSend != null))
            throw new ArgumentException("测试上下文/发送夹具仅限后台钩子链探针使用");
        _dispatch = dispatch;
        _dispatchKeyboard = dispatchKeyboard ?? (action => dispatch(action, null));
        _canStart = canStart;
        _canStartKeyboard = canStartKeyboard ?? canStart;
        _allowKeyboardInOwnWindow = allowKeyboardInOwnWindow;
        // 仅友元探针显式使用标记输入；产品调用保持 0，一般外部注入不认领。
        _testInputTag = testInputTag;
        _testKeyboardChain = testKeyboardChain;
        _testMouseChain = testMouseChain;
        _testReadContext = testReadContext;
        _testCanReplay = testCanReplay;
        _testSend = testSend;
        if (testInputTag == 0) _peerStartup = new KeyboardPeerStartupMonitor();
        _mouseProc = CreateMouseProc(_mouseHookGeneration);
        _keyboardProc = CreateKeyboardProc(_keyboardHookGeneration);
        _pump.WaitForReady();
        if (_testInputTag == 0 && _testKeyboardChain == null && _testMouseChain == null)
        {
            try
            {
                _sessionNotificationRegistered = _pump.InvokeOnPumpThread(() =>
                    NativeMethods.WTSRegisterSessionNotification(_pump.Handle, NativeMethods.NOTIFY_FOR_THIS_SESSION));
            }
            catch { _sessionNotificationRegistered = false; }
            try
            {
                _powerNotifyDelegate = OnPowerSuspendResumeCallback;
                var parameters = new NativeMethods.DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
                {
                    Callback = Marshal.GetFunctionPointerForDelegate(_powerNotifyDelegate),
                    Context = IntPtr.Zero
                };
                uint status = NativeMethods.PowerRegisterSuspendResumeNotification(
                    NativeMethods.DEVICE_NOTIFY_CALLBACK, ref parameters, out _powerNotifyHandle);
                if (status != 0)
                {
                    _powerNotifyHandle = IntPtr.Zero;
                    AppLogger.Warn("电源休眠/恢复通知注册失败，错误码：" + status);
                }
            }
            catch (Exception ex)
            {
                _powerNotifyHandle = IntPtr.Zero;
                AppLogger.Warn("电源休眠/恢复通知注册异常：" + ex.Message);
            }
        }
        _sharedKeyboard = new SharedKeyboardInput(_pump.Handle, ObserveSharedKey, ObserveSharedMouseButton);
        _prefix = new MousePrefixSession(
            () => { if (!MousePrefixNative.PostMessage(_pump.Handle, PrefixReplayMessage, 0, 0))
                    _prefix!.Fail("引导键补发排队失败，停止本次入口"); },
            _testSend ?? MousePrefixNative.SendRestoringPointer,
            () => _prefix!.Key.IsMouseButton
                ? (_testMouseChain != null ? true : MousePrefixNative.ReadMouseContext(_mousePrefixStart.X, _mousePrefixStart.Y) == _mousePrefixContext)
                : ReadInputContext() == _prefixContext,
            reason => AppLogger.Warn(reason));
        _pump.MessageReceived += message =>
        {
            if (message.Message == PowerSuspendResumeMessage)
            {
                uint powerEvent = unchecked((uint)message.WParam.ToInt64());
                if (powerEvent == NativeMethods.PBT_APMSUSPEND)
                {
                    ResetStateForSystemTransition(reRegisterRawInput: false);
                }
                else if (powerEvent is NativeMethods.PBT_APMRESUMESUSPEND or NativeMethods.PBT_APMRESUMEAUTOMATIC)
                {
                    AppLogger.Info("收到系统电源恢复通知，正在复位引导键状态并安排监听刷新");
                    ResetStateForSystemTransition(reRegisterRawInput: true);
                    ScheduleSystemRecoveryHookRefresh("系统休眠/睡眠恢复");
                }
                return;
            }
            if (message.Message == WindowsMessages.WM_WTSSESSION_CHANGE)
            {
                int change = message.WParam.ToInt32();
                if (change == WindowsMessages.WTS_SESSION_LOCK)
                {
                    ResetStateForSystemTransition(reRegisterRawInput: false);
                }
                else if (change == WindowsMessages.WTS_SESSION_UNLOCK)
                {
                    AppLogger.Info("收到系统锁屏解锁通知，正在复位引导键状态并安排监听刷新");
                    ResetStateForSystemTransition(reRegisterRawInput: true);
                    ScheduleSystemRecoveryHookRefresh("系统锁屏解锁");
                }
            }
            if (message.Message == PrefixReplayMessage) { _prefix.Flush(); SyncHooks(); }
            if (message.Message == RefreshHooksMessage) SyncHooks();
            if (message.Message == 0x113 && message.WParam == new IntPtr(82))
            {
                if (_testInputTag == 0)
                {
                    long nowTickCheck = Environment.TickCount64;
                    long nowUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    if (_lastTimerTick != 0 && _lastTimerUtcMs != 0
                        && (nowTickCheck - _lastTimerTick >= 10_000 || Math.Abs(nowUtcMs - _lastTimerUtcMs) >= 10_000))
                    {
                        AppLogger.Info($"检测到系统时钟/定时器跳变（tickΔ={nowTickCheck - _lastTimerTick}ms, utcΔ={nowUtcMs - _lastTimerUtcMs}ms），按挂起恢复处理");
                        ResetStateForSystemTransition(reRegisterRawInput: true);
                        ScheduleSystemRecoveryHookRefresh("检测到系统挂起恢复");
                    }
                    _lastTimerTick = nowTickCheck;
                    _lastTimerUtcMs = nowUtcMs;
                }
                if (_testInputTag == 0 && (_peerSwallowedModifiers.Count != 0 || _physicalKeys.Count != 0
                    || _peerObservedPrefixes.Count != 0 || _peerYieldedPrefixes.Count != 0
                    || _peerConsumedHeldPrefixes.Count != 0 || _peerRemapSuppressedDownVks.Count != 0)
                    && NativeMethods.GetForegroundWindow() == IntPtr.Zero)
                {
                    _peerSwallowedModifiers.Clear();
                    ClearAllPeerObservedPrefixes();
                    ClearConsumedPeerRemapState();
                }
                if (_prefix.Key.IsMouseButton && _prefix.IsHeld && !_prefix.IsDraining && _ownedAction == null
                    && _testInputTag == 0 && (NativeMethods.GetAsyncKeyState((int)_prefix.Key.VirtualKey) & 0x8000) == 0)
                {
                    if (++_mousePrefixLostUpTicks >= 2)
                    {
                        _mousePrefixLostUpTicks = 0;
                        var lostButton = _prefix.Key.MouseButton;
                        if (_prefix.ReleaseLostMousePrefix(_prefix.Key.VirtualKey))
                        {
                            _mousePeerClaimedPrefix = false;
                            _mouseYieldedToPeer = false;
                            _mousePrefixFromPeerRestore = false;
                            _mouseSharedReleases.Remove(lostButton);
                            _rawReleasedSharedMouseButtons.Remove(lostButton);
                        }
                    }
                }
                else _mousePrefixLostUpTicks = 0;
                if (_sharedMouseConsumedButton != ActionMouseButton.None
                    && !_sharedKeyboard.MouseHeld.Contains(_sharedMouseConsumedButton)
                    && Stopwatch.GetElapsedTime(_sharedMouseConsumedAt).TotalMilliseconds >= 500)
                {
                    _sharedMouseConsumedButton = ActionMouseButton.None;
                    _mouseRestoredReleases.Clear();
                }
                _prefix.Tick();
                TryReleaseStaleKeyboardPrefix(checkFromMouseClick: false);
                // 钩子存活看门狗：鼠标物理位置持续移动但长时间零低级回调 → 疑似被系统静默卸载，自动重建一次。
                // 前台为管理员/高权限窗口或锁屏桌面时低级钩子本来就收不到回调，先跳过避免每 10 秒误报刷屏重建。
                if (_testInputTag == 0 && _mouseHook != IntPtr.Zero && !_recordingPaused)
                {
                    IntPtr fg = NativeMethods.GetForegroundWindow();
                    uint fgPid = 0;
                    if (fg != IntPtr.Zero) NativeMethods.GetWindowThreadProcessId(fg, out fgPid);
                    if (fg == IntPtr.Zero || (fgPid != 0 && fgPid != _processId && !MousePrefixNative.CanReplayProcess(fgPid)))
                    {
                        _cursorMovedWithoutHookSince = 0;
                    }
                    else
                    {
                        long nowTick = Environment.TickCount64;
                        if (MousePrefixNative.TryGetPhysicalCursorPos(out var cur))
                        {
                            long lastCallback = Volatile.Read(ref _lastMouseHookTick);
                            if (cur != _lastPolledCursor)
                            {
                                _lastPolledCursor = cur;
                                if (lastCallback != 0 && nowTick - lastCallback > 2500)
                                {
                                    if (_cursorMovedWithoutHookSince == 0)
                                        _cursorMovedWithoutHookSince = nowTick;
                                    else if (nowTick - _cursorMovedWithoutHookSince > 600
                                        && nowTick - _lastAutoRehookTick > 10_000
                                        && _mouseCallbackDepth == 0 && _keyboardCallbackDepth == 0)
                                    {
                                        _lastAutoRehookTick = nowTick;
                                        _cursorMovedWithoutHookSince = 0;
                                        AppLogger.Warn("检测到全局鼠标钩子疑似被系统静默卸载，自动重建监听");
                                        RefreshMouseHook("鼠标钩子看门狗重建");
                                        if (_keyboardHook != IntPtr.Zero) RefreshKeyboardHook("鼠标钩子看门狗重建");
                                    }
                                }
                                else
                                {
                                    _cursorMovedWithoutHookSince = 0;
                                }
                            }
                        }
                    }
                }
                SyncHooks();
            }
            if (message.Message == 0xFF) _sharedKeyboard.Read(message.LParam);
        };
    }

    /// <summary>界面线程同步已打开的设置窗口句柄；钩子线程只读原生句柄，不访问控件。</summary>
    public void SetSettingsWindow(IntPtr window)
    {
        Interlocked.Exchange(ref _allowedSettingsWindow, window);
        if (_disposed || _testKeyboardChain != null || _testMouseChain != null) return;
        MousePrefixNative.PostMessage(_pump.Handle, RefreshHooksMessage, 0, 0);
    }

    /// <summary>登记允许在其前台时从窗口外部发起全局鼠标动作的结果浮窗（如翻译极简浮窗）。</summary>
    public void SetFloatingForegroundWindow(IntPtr window)
    {
        Interlocked.Exchange(ref _allowedFloatingForegroundWindow, window);
    }

    /// <summary>仅当当前登记的浮窗句柄与 <paramref name="window"/> 一致时才清空，避免旧窗关闭误清新窗。</summary>
    public void ClearFloatingForegroundWindow(IntPtr window)
    {
        if (window == IntPtr.Zero) return;
        Interlocked.CompareExchange(ref _allowedFloatingForegroundWindow, IntPtr.Zero, window);
    }

    /// <summary>截图会话即将创建/显示遮罩前立即停用 Raw Input 键盘监听，避免本进程前台导致 WH_KEYBOARD_LL 丢失 KEYUP。</summary>
    public void NotifyOwnCaptureStarted()
    {
        _ownCaptureActive = true;
        if (_disposed || _testKeyboardChain != null || _testMouseChain != null) return;
        try
        {
            _pump.InvokeOnPumpThread(() =>
            {
                RefreshSharedInput();
                return true;
            }, timeoutMs: 150);
        }
        catch
        {
            MousePrefixNative.PostMessage(_pump.Handle, RefreshHooksMessage, 0, 0);
        }
    }

    /// <summary>截图等本进程前台窗口关闭后立即唤醒消息泵刷新 Raw Input 监听，避免等待 100ms 定时器。</summary>
    public void NotifyOwnWindowClosed()
    {
        Volatile.Write(ref _lastOwnCaptureEndedTick, NowTick());
        _ownCaptureActive = false;
        if (_disposed || _testKeyboardChain != null || _testMouseChain != null) return;
        MousePrefixNative.PostMessage(_pump.Handle, RefreshHooksMessage, 0, 0);
    }

    private void DiscardOrReplayPendingPrefix()
    {
        bool peerOwned = _prefix.Key.IsMouseButton
            ? _mousePeerClaimedPrefix
            : (_peerClaimedPrefix && !_prefixFromPeerRestore);
        if (peerOwned && _prefix.HasPending) _prefix.Consume();
        else _prefix.Replay();
    }

    // 暂停识别但保留监听位置，避免每次录制后重新挂钩改变第三方软件的优先顺序。
    public void SetRecordingPaused(bool paused) => _pump.InvokeOnPumpThread(() =>
    {
        _recordingPaused = paused;
        if (paused)
        {
            _gesture?.Cancel();
            DiscardOrReplayPendingPrefix();
            _sharedKeyboard.Pending.Clear();
            _sharedMouseStart.Clear();
            _sharedMouseMoved.Clear();
        }
        RefreshSharedInput();
        return true;
    });

    private bool CanStart(ActionDefinition action) => !_recordingPaused && _canStart(action);
    private bool CanStartKeyboard(ActionDefinition action) => !_recordingPaused && _canStartKeyboard(action);
    private bool HasMouseSharedTail => _mouseRestoredReleases.Count != 0
        || _mouseSharedReleases.Count != 0
        || (_sharedMouseConsumedButton != ActionMouseButton.None
            && (Stopwatch.GetElapsedTime(_sharedMouseConsumedAt).TotalMilliseconds < 500
                || _sharedKeyboard.MouseHeld.Contains(_sharedMouseConsumedButton)));

    private void RefreshSharedInput()
    {
        NativeMethods.GetWindowThreadProcessId(NativeMethods.GetForegroundWindow(), out uint foregroundProcess);
        // 本进程前台同时注册 Raw Input 会使低级键盘钩子失去回调，录制与设置操作必须先停用。
        // 切换监听不重新安装钩子，保持与第三方软件的钩子顺序。
        _sharedKeyboard.Configure(!_recordingPaused && !_ownCaptureActive && foregroundProcess != _processId && _testInputTag == 0
            && (_keyboardBindings.Length != 0 || HasKeyboardMousePrefixBindings || HasNativeModifierMouseBindings || HasSharedTail));
        _sharedKeyboard.ConfigureMouse(!_recordingPaused && _testInputTag == 0
            && (HasMouseButtonPrefixBindings || HasMouseSharedTail));
    }

    public void Configure(IReadOnlyList<ActionDefinition> actions)
    {
        var bindings = new List<ActionDefinition>();
        var keyboardBindings = new List<ActionDefinition>();
        foreach (var action in actions)
        {
            if (!action.Enabled || !action.HasHotKey || !ActionKeyboardBinding.IsExtended(action.HotKeyModifiers)
                || !ActionKeyboardBinding.IsValid(action.HotKeyModifiers, action.HotKeyVirtualKey)) continue;
            if (System.Linq.Enumerable.Any(actions, other => other.Enabled && other.HasHotKey
                && !ActionKeyboardBinding.IsExtended(other.HotKeyModifiers)
                && ActionKeyboardBinding.Conflicts(action.HotKeyModifiers, action.HotKeyVirtualKey,
                    other.HotKeyModifiers, other.HotKeyVirtualKey)))
            { AppLogger.Warn("附加辅助键与已有键盘热键冲突，跳过动作「" + action.Name + "」"); continue; }
            if (keyboardBindings.Exists(other => other.HotKeyModifiers == action.HotKeyModifiers
                && other.HotKeyVirtualKey == action.HotKeyVirtualKey)) continue;
            keyboardBindings.Add(action.Clone());
        }
        foreach (var action in actions)
        {
            if (!action.Enabled || !ActionMouseBinding.IsSupported(action)) continue;
            if (action.MousePrefixKey.IsKeyboardKey && System.Linq.Enumerable.Any(actions, other => other.Enabled && other.HasHotKey
                && other.HotKeyVirtualKey == action.MousePrefixKey.VirtualKey && other.HotKeyModifiers == ActionMouseBinding.EffectiveModifiers(action)))
            { AppLogger.Warn("引导键与动作热键冲突，跳过鼠标入口「" + action.Name + "」"); continue; }
            if (bindings.Exists(other => ActionMouseBinding.Conflicts(other, action)))
            {
                AppLogger.Warn("全局鼠标组合重复，跳过动作「" + action.Name + "」");
                continue;
            }
            bindings.Add(action.Clone());
        }
        _pump.InvokeOnPumpThread(() =>
        {
            _gesture?.Cancel();
            DiscardOrReplayPendingPrefix();
            _prefix.ResetFailure();
            _prefixHookFailed = false;
            _bindings = bindings.ToArray();
            _keyboardBindings = keyboardBindings.ToArray();
            _peerStartup?.Configure(_keyboardBindings.Length != 0 || HasKeyboardMousePrefixBindings || HasNativeModifierMouseBindings || HasMouseButtonPrefixBindings);
            _sharedKeyboard.Pending.Clear();
            _sharedMouseStart.Clear();
            _sharedMouseMoved.Clear();
            _mousePeerClaimedPrefix = false;
            _mouseYieldedToPeer = false;
            _mousePrefixFromPeerRestore = false;
            _peerSwallowedModifiers.Clear();
            ClearAllPeerObservedPrefixes();
            ClearConsumedPeerRemapState();
            _hookOrderHealStreak = 0;
            _lastHookOrderHealTick = 0;
            _pendingHookOrderHealReason = null;
            if (!_prefix.NeedsHook) ResetKeyboardPrefixTracking();
            ClearAllDeferredPrefixTracking();
            SyncHooks();
            return true;
        });
    }

    private void SyncHooks()
    {
        // 显式后台链夹具只运行回调状态机，不注册系统监听或计时器；产品从不设置此出口。
        if (_testKeyboardChain != null || _testMouseChain != null) return;
        if (_abandonedRestoreReleases.Count != 0 && Stopwatch.GetElapsedTime(_abandonedRestoreAt).TotalMilliseconds >= 500)
            _abandonedRestoreReleases.Clear();
        bool sharedTail = HasSharedTail;
        bool mouseTail = HasMouseSharedTail;
        if (!sharedTail) { _sharedConsumedModifiers = 0; _sharedConsumedKeys.Clear(); }
        if (!mouseTail) _sharedMouseConsumedButton = ActionMouseButton.None;
        RefreshSharedInput();
        // 正在认领的一次按下必须吃到对应松开后才卸钩，防止落到底下程序形成孤立松手。
        // Alt/Win 与 Esc 的键盘收尾也必须配对完成，不能随配置移除提前卸掉。
        if (!sharedTail && !mouseTail && _bindings.Length == 0 && _keyboardBindings.Length == 0 && _keyboardOwnedKeys.Count == 0 && _restoredKeyboardOwnedKeys.Count == 0
            && _ownedAction == null && _menuMask == 0 && !_escapeOwned && !_prefix.NeedsHook)
        {
            Unhook();
            return;
        }
        if (_mouseHook == IntPtr.Zero)
        {
            _mouseHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _mouseProc,
                NativeMethods.GetModuleHandle(null), 0);
            if (_mouseHook == IntPtr.Zero)
            {
                AppLogger.Warn("全局鼠标钩子安装失败，错误码：" + Marshal.GetLastWin32Error());
                return;
            }
        }
        // 旧绑定空闲仍只观察鼠标；存在附加键盘键、键盘引导键或原生辅助键鼠标绑定时预先挂键盘钩子。
        // 新配置移除后等待原键／补发／手势配对收尾，再摘除相关钩子。
        bool needsKeyboardMonitor = _keyboardBindings.Length != 0 || HasKeyboardMousePrefixBindings || HasNativeModifierMouseBindings;
        bool keyboardPrefixConfigured = needsKeyboardMonitor
            && !_prefix.Disabled && !_prefixHookFailed;
        bool mousePrefixConfigured = HasMouseButtonPrefixBindings && !_prefix.Disabled;
        if (keyboardPrefixConfigured && !EnsureGestureKeyboardHook()) { _prefixHookFailed = true; keyboardPrefixConfigured = false; }
        long startupRequest = _peerStartup?.ReadyRequest(Environment.TickCount64) ?? 0;
        if (startupRequest != 0)
        {
            bool wantKeyboardRefresh = needsKeyboardMonitor;
            bool wantMouseRefresh = _mouseHook != IntPtr.Zero && _bindings.Length != 0;
            string? blocker = wantKeyboardRefresh ? KeyboardRefreshBlocker() : null;
            if (blocker == null && wantMouseRefresh) blocker = MouseRefreshBlocker();
            if (blocker == null)
            {
                // 一次新实例只尝试一次；失败保留旧监听，不在计时器上反复重挂。
                _hookOrderHealStreak = 0;
                _lastHookOrderHealTick = 0;
                _pendingHookOrderHealReason = null;
                if (wantKeyboardRefresh) RefreshKeyboardHook("检测到 Quicker 新实例");
                if (wantMouseRefresh) RefreshMouseHook("检测到 Quicker 新实例");
                _peerStartup!.Complete(startupRequest);
            }
            else if (startupRequest != _lastRefreshWaitRequest || blocker != _lastRefreshWaitReason
                && Stopwatch.GetElapsedTime(_lastRefreshWaitAt).TotalSeconds >= 2)
            {
                // 只记录等待类别，不记录按键；相同原因不重复刷日志。
                AppLogger.Info("检测到 Quicker 新实例，等待刷新监听：" + blocker);
                _lastRefreshWaitRequest = startupRequest; _lastRefreshWaitReason = blocker;
                _lastRefreshWaitAt = Stopwatch.GetTimestamp();
            }
        }
        long nowRefreshTick = Environment.TickCount64;
        if (_resumeRefreshAt1 != 0 || _resumeRefreshAt2 != 0)
        {
            if (_resumeRefreshExpireAt != 0 && nowRefreshTick > _resumeRefreshExpireAt)
            {
                _resumeRefreshAt1 = 0;
                _resumeRefreshAt2 = 0;
                _resumeRefreshExpireAt = 0;
            }
            else
            {
                bool stage1Due = _resumeRefreshAt1 != 0 && nowRefreshTick >= _resumeRefreshAt1;
                bool stage2Due = _resumeRefreshAt1 == 0 && _resumeRefreshAt2 != 0 && nowRefreshTick >= _resumeRefreshAt2;
                if (stage1Due || stage2Due)
                {
                    bool wantKeyboardRefresh = needsKeyboardMonitor && _keyboardHook != IntPtr.Zero;
                    bool wantMouseRefresh = _mouseHook != IntPtr.Zero && _bindings.Length != 0;
                    string? blocker = wantKeyboardRefresh ? KeyboardRefreshBlocker() : null;
                    if (blocker == null && wantMouseRefresh) blocker = MouseRefreshBlocker();
                    if (blocker == null)
                    {
                        string reason = stage1Due ? "系统恢复首次刷新" : "系统恢复二次兜底刷新";
                        if (wantKeyboardRefresh) RefreshKeyboardHook(reason);
                        if (wantMouseRefresh) RefreshMouseHook(reason);
                        if (stage1Due) _resumeRefreshAt1 = 0;
                        else { _resumeRefreshAt2 = 0; _resumeRefreshExpireAt = 0; }
                    }
                }
            }
        }
        if (_pendingHookOrderHealReason != null)
        {
            bool wantKeyboardRefresh = needsKeyboardMonitor && _keyboardHook != IntPtr.Zero;
            bool wantMouseRefresh = _mouseHook != IntPtr.Zero && _bindings.Length != 0;
            string? blocker = wantKeyboardRefresh ? KeyboardRefreshBlocker() : null;
            if (blocker == null && wantMouseRefresh) blocker = MouseRefreshBlocker();
            if (blocker == null)
            {
                string healReason = _pendingHookOrderHealReason;
                _pendingHookOrderHealReason = null;
                if (wantKeyboardRefresh) RefreshKeyboardHook(healReason);
                if (wantMouseRefresh) RefreshMouseHook(healReason);
                _lastHookOrderHealTick = nowRefreshTick;
                _hookOrderHealStreak++;
            }
        }
        bool needsTimer = keyboardPrefixConfigured || mousePrefixConfigured || _prefix.NeedsHook || sharedTail || mouseTail
            || _peerSwallowedModifiers.Count != 0 || _peerObservedPrefixes.Count != 0 || _peerYieldedPrefixes.Count != 0
            || HasPeerRemapTail || _resumeRefreshAt1 != 0 || _resumeRefreshAt2 != 0 || _pendingHookOrderHealReason != null;
        if (needsTimer && !_prefixTimer)
        {
            _prefixTimer = MousePrefixNative.SetTimer(_pump.Handle, 82, 100, 0) != 0;
            if (!_prefixTimer) { _prefix.Fail("引导键收尾计时器创建失败，暂停新入口"); keyboardPrefixConfigured = false; mousePrefixConfigured = false; }
        }
        if (!needsTimer && _prefixTimer) { MousePrefixNative.KillTimer(_pump.Handle, 82); _prefixTimer = false; }
        bool prefixNeedsKeyboardHook = _prefix.NeedsHook && _prefix.Key.IsKeyboardKey;
        if (!sharedTail && !keyboardPrefixConfigured && !prefixNeedsKeyboardHook && _keyboardOwnedKeys.Count == 0 && _restoredKeyboardOwnedKeys.Count == 0
            && _ownedAction == null && _menuMask == 0 && !_escapeOwned && _keyboardHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }
    }

    private bool EnsureGestureKeyboardHook()
    {
        if (_keyboardHook != IntPtr.Zero) return true;
        if (_testKeyboardChain != null || _testMouseChain != null) return true;
        _physicalKeys.Clear();
        _physicalKeyDetails.Clear();
        _peerSwallowedModifiers.Clear();
        ClearAllPeerObservedPrefixes();
        ClearConsumedPeerRemapState();
        ClearAllDeferredPrefixTracking();
        ResetKeyboardPrefixTracking();
        _typingRejectedKeys.Clear();
        _physicallyReleasedKeys.Clear();
        _passedPeerRestoredDowns.Clear();
        _peerRestoredKeys.Clear();
        for (uint vk = 8; vk < 255; vk++)
            if (vk is not (0x10 or 0x11 or 0x12)
                && (NativeMethods.GetAsyncKeyState((int)vk) & 0x8000) != 0)
            {
                _physicalKeys.Add(vk);
                _physicalKeyDetails[vk] = new ActionMouseKey(vk, 0, false);
            }
        _keyboardHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _keyboardProc,
            NativeMethods.GetModuleHandle(null), 0);
        if (_keyboardHook != IntPtr.Zero) return true;
        AppLogger.Warn("全局鼠标取消键监听安装失败，本次组合透传，错误码：" + Marshal.GetLastWin32Error());
        return false;
    }

    private bool HasKeyboardRefreshInput => _prefix.NeedsHook || HasSharedTail
        || _ownedAction != null || _gesture != null || _menuMask != 0 || _escapeOwned
        || _physicalKeys.Count != 0 || _peerSwallowedModifiers.Count != 0
        || _peerObservedPrefixes.Count != 0 || _peerYieldedPrefixes.Count != 0 || HasPeerRemapTail || _peerRestoredKeys.Count != 0
        || _keyboardOwnedKeys.Count != 0 || _restoredKeyboardOwnedKeys.Count != 0
        || _sharedReleases.Count != 0 || _sharedKeyboard.Held.Count != 0 || _sharedKeyboard.Pending.Count != 0;

    private string? KeyboardRefreshBlocker()
    {
        if (_recordingPaused) return "正在录制快捷键";
        if (_prefixHookFailed || _prefix.Disabled) return "当前输入恢复已暂停";
        if (_keyboardHook == IntPtr.Zero || (_keyboardBindings.Length == 0 && !HasKeyboardMousePrefixBindings && !HasNativeModifierMouseBindings)) return "附加键盘监听尚未启用";
        // 保留整份输入状态的替换不能等待可能已被第三方吞掉的松开；只避开正在交付的回调。
        if (_keyboardCallbackDepth != 0) return "正在交付键盘事件";
        nint foreground = NativeMethods.GetForegroundWindow();
        NativeMethods.GetWindowThreadProcessId(foreground, out uint foregroundProcess);
        // 录制入口在创建录制器之前同步暂停；普通设置根窗口沿用既有允许边界。
        if (_testInputTag == 0 && IsBlockedOwnWindowForProcess(foreground, foregroundProcess)) return "软件内部交互窗口";
        return null;
    }

    private bool RefreshKeyboardHook(string reason)
    {
        bool activeInput = HasKeyboardRefreshInput;
        int generation = unchecked(_keyboardHookGeneration + 1);
        var replacementProc = CreateKeyboardProc(generation);
        var replacement = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, replacementProc,
            NativeMethods.GetModuleHandle(null), 0);
        if (replacement == IntPtr.Zero)
        {
            AppLogger.Warn($"{reason}：刷新键盘监听失败，保留原监听，错误码：" + Marshal.GetLastWin32Error());
            return false;
        }
        var previous = _keyboardHook;
        var previousProc = _keyboardProc;
        _keyboardHookGeneration = generation;
        _keyboardProc = replacementProc;
        _keyboardHook = replacement;
        // 旧委托保活到服务结束，覆盖卸载后仍在途的原生回调。
        _keyboardProcKeepAlive.Add(previousProc);
        if (previous != IntPtr.Zero && !NativeMethods.UnhookWindowsHookEx(previous))
            _retiredKeyboardHooks.Add((previous, previousProc));
        GC.KeepAlive(previousProc);
        // 不清空候选、物理／恢复按住、主键认领、回放确认或对方认领标记，后续松开由新监听继续处理。
        AppLogger.Info($"{reason}：已刷新一次键盘监听" + (activeInput ? "（保留在途输入）" : ""));
        return true;
    }

    private unsafe NativeMethods.LowLevelKeyboardProc CreateKeyboardProc(int generation) => (code, message, pointer) =>
    {
        if (code < 0 || _disposed) return NextKeyboardHook(code, message, pointer);
        NativeMethods.KBDLLHOOKSTRUCT data = *(NativeMethods.KBDLLHOOKSTRUCT*)pointer;
        var current = new KeyboardHookEvent(message, data.vkCode, data.scanCode, data.flags, data.time, data.dwExtraInfo);
        // 只略过当前调用链中由新代处理过的同一事件；旧代独立迟到的松开仍必须更新状态。
        if (generation != _keyboardHookGeneration && _activeKeyboardEvents.Contains(current))
            return NextKeyboardHook(code, message, pointer);
        _activeKeyboardEvents.Add(current);
        try { return KeyboardCallback(code, message, pointer); }
        finally { _activeKeyboardEvents.RemoveAt(_activeKeyboardEvents.Count - 1); }
    };

    private string? MouseRefreshBlocker()
    {
        if (_recordingPaused) return "正在录制快捷键";
        if (_prefix.Disabled) return "当前输入恢复已暂停";
        if (_mouseHook == IntPtr.Zero || _bindings.Length == 0) return "鼠标监听尚未启用";
        if (_mouseCallbackDepth != 0) return "正在交付鼠标事件";
        nint foreground = NativeMethods.GetForegroundWindow();
        NativeMethods.GetWindowThreadProcessId(foreground, out uint foregroundProcess);
        if (_testInputTag == 0 && IsBlockedOwnWindowForProcess(foreground, foregroundProcess)) return "软件内部交互窗口";
        return null;
    }

    private bool RefreshMouseHook(string reason)
    {
        bool activeInput = _prefix.NeedsHook && _prefix.Key.IsMouseButton || _ownedAction != null || _gesture != null
            || _mouseSharedReleases.Count != 0 || _mouseRestoredReleases.Count != 0;
        int generation = unchecked(_mouseHookGeneration + 1);
        var replacementProc = CreateMouseProc(generation);
        var replacement = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, replacementProc,
            NativeMethods.GetModuleHandle(null), 0);
        if (replacement == IntPtr.Zero)
        {
            AppLogger.Warn($"{reason}：刷新鼠标监听失败，保留原监听，错误码：" + Marshal.GetLastWin32Error());
            return false;
        }
        var previous = _mouseHook;
        var previousProc = _mouseProc;
        _mouseHookGeneration = generation;
        _mouseProc = replacementProc;
        _mouseHook = replacement;
        _mouseProcKeepAlive.Add(previousProc);
        if (previous != IntPtr.Zero && !NativeMethods.UnhookWindowsHookEx(previous))
            _retiredMouseHooks.Add((previous, previousProc));
        GC.KeepAlive(previousProc);
        AppLogger.Info($"{reason}：已刷新一次鼠标监听" + (activeInput ? "（保留在途输入）" : ""));
        return true;
    }

    private unsafe NativeMethods.LowLevelMouseProc CreateMouseProc(int generation) => (code, message, pointer) =>
    {
        if (code < 0 || _disposed) return NextMouseHook(code, message, pointer);
        if ((int)message != 0x0200)
        {
            NativeMethods.MSLLHOOKSTRUCT data = *(NativeMethods.MSLLHOOKSTRUCT*)pointer;
            var current = new MouseHookEvent(message, data.pt.X, data.pt.Y, data.mouseData, data.flags, data.time, data.dwExtraInfo);
            if (generation != _mouseHookGeneration && _activeMouseEvents.Contains(current))
                return NextMouseHook(code, message, pointer);
            _activeMouseEvents.Add(current);
            try { return MouseCallback(code, message, pointer); }
            finally { _activeMouseEvents.RemoveAt(_activeMouseEvents.Count - 1); }
        }
        return MouseCallback(code, message, pointer);
    };

    private IntPtr NextMouseHook(int code, IntPtr message, IntPtr data) =>
        _testMouseChain?.Invoke(code, message, data) ?? NativeMethods.CallNextHookEx(_mouseHook, code, message, data);

    private void Unhook()
    {
        if (_mouseHook != IntPtr.Zero) NativeMethods.UnhookWindowsHookEx(_mouseHook);
        if (_keyboardHook != IntPtr.Zero) NativeMethods.UnhookWindowsHookEx(_keyboardHook);
        for (int i = _retiredMouseHooks.Count - 1; i >= 0; i--)
            if (NativeMethods.UnhookWindowsHookEx(_retiredMouseHooks[i].Hook)) _retiredMouseHooks.RemoveAt(i);
        for (int i = _retiredKeyboardHooks.Count - 1; i >= 0; i--)
            if (NativeMethods.UnhookWindowsHookEx(_retiredKeyboardHooks[i].Hook)) _retiredKeyboardHooks.RemoveAt(i);
        _mouseHook = _keyboardHook = IntPtr.Zero;
        _menuMask = 0;
        _escapeOwned = false;
        _passedPeerRestoredDowns.Clear();
        _physicallyReleasedKeys.Clear();
        _peerSwallowedModifiers.Clear();
        ClearAllPeerObservedPrefixes();
        ClearConsumedPeerRemapState();
        ClearAllDeferredPrefixTracking();
        ResetKeyboardPrefixTracking();
        if (_prefixTimer) { MousePrefixNative.KillTimer(_pump.Handle, 82); _prefixTimer = false; }
    }

    private IntPtr MouseCallback(int code, IntPtr wParam, IntPtr lParam)
    {
        _mouseCallbackDepth++;
        Volatile.Write(ref _lastMouseHookTick, Environment.TickCount64);
        _cursorMovedWithoutHookSince = 0;
        try { return ProcessMouseCallback(code, wParam, lParam); }
        finally { _mouseCallbackDepth--; }
    }

    private unsafe IntPtr ProcessMouseCallback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code < 0) return NextMouseHook(code, wParam, lParam);
        int message = (int)wParam;
        // 未认领手势且未跟踪鼠标引导键／共享按下拖动时的高频移动只透传，不读取结构、按键状态或绑定目录。
        bool trackingMousePrefixDrag = _prefix.HasPending && _prefix.Key.IsMouseButton;
        bool trackingSharedMouseMove = _sharedMouseStart.Count != 0 && _sharedMouseMoved.Count < _sharedMouseStart.Count;
        if (message == 0x0200 && _gesture == null && !trackingMousePrefixDrag && !trackingSharedMouseMove)
            return NextMouseHook(code, wParam, lParam);
        try
        {
            NativeMethods.MSLLHOOKSTRUCT data = *(NativeMethods.MSLLHOOKSTRUCT*)lParam;
            if (_testInputTag != 0 && (nuint)data.dwExtraInfo != _testInputTag && (nuint)data.dwExtraInfo != _prefix.ReplayTag
                && (nuint)data.dwExtraInfo != QuickerRestoreTag)
                return NextMouseHook(code, wParam, lParam);
            if ((nuint)data.dwExtraInfo == _prefix.ReplayTag)
            {
                if (message != 0x0200)
                {
                    bool release = message is 0x202 or 0x205 or 0x208 or 0x20C;
                    if (!_prefix.ObserveReplay(release)) return new IntPtr(1);
                }
                return NextMouseHook(code, wParam, lParam);
            }
            bool restored = message != 0x0200 && (nuint)data.dwExtraInfo == QuickerRestoreTag
                && (HasMouseButtonPrefixBindings || HasMouseSharedTail || _mousePrefixFromPeerRestore || _mousePeerClaimedPrefix);
            if (message != 0x0200) _sharedKeyboard.Drain(data.time);
            bool injected = (data.flags & NativeMethods.LLMHF_INJECTED) != 0;
            if (injected && !restored && (_testInputTag == 0 || (nuint)data.dwExtraInfo != _testInputTag))
                return NextMouseHook(code, wParam, lParam);
            var point = new Point(data.pt.X, data.pt.Y);
            if (message == 0x0204 && _testInputTag == 0 && !injected)
                RecordPhysicalRightDown(point.X, point.Y);
            if (message == 0x0200)
            {
                if (_gesture != null)
                    _gesture.Update(point, false);
                else if (trackingMousePrefixDrag
                    && (Math.Abs(point.X - _mousePrefixStart.X) >= MousePrefixDragThresholdPx
                        || Math.Abs(point.Y - _mousePrefixStart.Y) >= MousePrefixDragThresholdPx))
                {
                    if (_mousePeerClaimedPrefix)
                    {
                        _prefix.Consume();
                        _mouseYieldedToPeer = true;
                    }
                    else
                    {
                        _prefix.ReplayOnDrag();
                    }
                    SyncHooks();
                }
                if (trackingSharedMouseMove)
                {
                    foreach (var pair in _sharedMouseStart)
                    {
                        if (!_sharedMouseMoved.Contains(pair.Key)
                            && (Math.Abs(point.X - pair.Value.X) >= MousePrefixDragThresholdPx
                                || Math.Abs(point.Y - pair.Value.Y) >= MousePrefixDragThresholdPx))
                            _sharedMouseMoved.Add(pair.Key);
                    }
                }
                return NextMouseHook(code, wParam, lParam);
            }

            var (button, down) = DecodeButton(message, data.mouseData);
            if (restored && button != ActionMouseButton.None)
            {
                if (SuppressPeerMouseRestore(button, !down))
                {
                    return new IntPtr(1);
                }
                if (!down && _mousePrefixFromPeerRestore && _prefix.Key.IsMouseButton && _prefix.Key.MouseButton == button)
                {
                    var restoreUpKey = ActionMouseKey.FromMouseButton(button);
                    if (MousePrefixNative.Mouse(message, data) is var upInput && upInput.U.mi.dwFlags != 0
                        && _prefix.MouseButton(restoreUpKey, true, upInput))
                    {
                        if (!_prefix.NeedsHook) _mousePrefixFromPeerRestore = false;
                        SyncHooks();
                        return new IntPtr(1);
                    }
                }
                if (!down) return NextMouseHook(code, wParam, lParam);
                if (_mouseYieldedToPeer) return NextMouseHook(code, wParam, lParam);
                var restoreKey = ActionMouseKey.FromMouseButton(button);
                if (!_prefix.Disabled && !_prefix.NeedsHook && _ownedAction == null
                    && _sharedKeyboard.MouseHeld.Contains(button)
                    && !_sharedMouseMoved.Contains(button)
                    && (_testMouseChain != null || (NativeMethods.GetAsyncKeyState((int)restoreKey.VirtualKey) & 0x8000) != 0)
                    && MousePrefixNative.Mouse(message, data) is var restoreInput && restoreInput.U.mi.dwFlags != 0
                    && TryBeginMousePrefix(button, restoreKey, point, restoreInput, fromPeerRestore: true, code, wParam, lParam))
                { SyncHooks(); return new IntPtr(1); }
                return NextMouseHook(code, wParam, lParam);
            }

            bool sharedRelease = !down && button != ActionMouseButton.None
                && (_mouseSharedReleases.Remove(button) || _rawReleasedSharedMouseButtons.Remove(button));
            if (_ownedAction != null)
            {
                if (button == _ownedAction.MouseButton)
                {
                    if (!down)
                    {
                        var action = _ownedAction;
                        var gesture = _gesture!;
                        gesture.Update(point, true);
                        var state = gesture.Read();
                        _ownedAction = null;
                        _gesture = null;
                        if (_sharedConsumedKeys.Count != 0 || _sharedConsumedModifiers != 0)
                            _sharedConsumedAt = Stopwatch.GetTimestamp();
                        // 点击在松手才执行；等待期间焦点／录制状态变了就作废，但已认领的松手仍配对拦截。
                        if (action.MouseTrigger == ActionMouseTrigger.Click && !state.Cancelled && !state.Moved
                            && CanStart(action) && !IsBlockedOwnForegroundWindow(NativeMethods.GetForegroundWindow())
                            && !IsBlockedOwnWindow(NativeMethods.WindowFromPoint(
                                new NativeMethods.POINT_INT { X = data.pt.X, Y = data.pt.Y })))
                            _dispatch(action, null);
                        if (sharedRelease) NextMouseHook(code, wParam, lParam);
                        SyncHooks();
                    }
                    return new IntPtr(1);
                }
            }
            else if (button != ActionMouseButton.None && down)
            {
                uint osModifiers = ReadOsModifiers();
                Span<uint> peerModifierVks = stackalloc uint[8];
                uint peerModifiers = ReadPeerHeldModifiers(peerModifierVks, out int peerModifierVkCount);
                uint modifiers = osModifiers | peerModifiers;
                foreach (var action in _bindings)
                {
                    if (action.MousePrefixKey.IsMouseButton && _mouseYieldedToPeer) continue;
                    if (action.MousePrefixKey.IsKeyboardKey && _yieldedToPeer) continue;
                    uint effective = modifiers & ~action.MousePrefixKey.ModifierMask;
                    if (action.MouseButton != button || ActionMouseBinding.EffectiveModifiers(action) != effective || !CanStart(action)) continue;
                    bool fromSharedRaw = false;
                    uint matchedVk = 0;
                    if (action.MousePrefixKey.IsMouseButton)
                    {
                        if (!_prefix.CanClaim(action.MousePrefixKey)) continue;
                    }
                    else if (action.MousePrefixKey.IsKeyboardKey)
                    {
                        if (!TryClaimMousePrefix(action.MousePrefixKey, out fromSharedRaw, out matchedVk)) continue;
                    }
                    else if (_prefix.HasPending || _prefix.IsDraining || _prefix.IsConsumed) continue;
                    uint heldExtended = _prefix.HeldModifiers | (_sharedKeyboard.Modifiers & ActionKeyboardBinding.ExtendedMask);
                    if ((heldExtended & ActionKeyboardBinding.ExtendedMask
                        & ~ActionKeyboardBinding.ModifierOf(action.MousePrefixKey.VirtualKey)) != 0) continue;
                    IntPtr foreground = NativeMethods.GetForegroundWindow();
                    if (IsBlockedOwnForegroundWindow(foreground)) break;
                    IntPtr hitWindow = NativeMethods.WindowFromPoint(new NativeMethods.POINT_INT { X = data.pt.X, Y = data.pt.Y });
                    if (IsBlockedOwnWindow(hitWindow)) break;
                    // 已有另一个鼠标键按下时属于原窗口的操作，不在拖动中途抢走新按键（排除当前绑定自身的鼠标引导键）。
                    if (HasOtherButtonDown(button, action.MousePrefixKey.MouseButton) || !EnsureGestureKeyboardHook()) break;
                    _ownedAction = action;
                    if (action.MousePrefixKey.IsMouseButton)
                    {
                        _prefix.Consume();
                    }
                    else if (action.MousePrefixKey.IsKeyboardKey)
                    {
                        if (fromSharedRaw)
                        {
                            RememberSharedKeyConsumption(matchedVk);
                            if (_peerObservedPrefixes.Contains(matchedVk))
                                _peerObservedLastDownTick[matchedVk] = NowTick();
                            if (_peerObservedPrefixes.Contains(matchedVk)
                                || (!_physicalKeys.Contains(matchedVk) && _sharedKeyboard.Held.Contains(matchedVk)))
                                _peerConsumedHeldPrefixes.Add(matchedVk);
                        }
                        else
                        {
                            _prefix.Consume();
                            if (_peerClaimedPrefix && !_prefixFromPeerRestore)
                                RememberSharedKeyConsumption(matchedVk);
                        }
                    }
                    _gesture = new MouseActionGesture(point);
                    ApplyModifierConsumption(action, osModifiers, peerModifierVks[..peerModifierVkCount]);
                    if (action.MousePrefixKey.IsMouseButton && _mousePeerClaimedPrefix)
                    {
                        RememberSharedMouseConsumption(action.MousePrefixKey.MouseButton);
                        NextMouseHook(code, wParam, lParam);
                        _mouseSharedReleases.Add(button);
                    }
                    if (action.MouseTrigger == ActionMouseTrigger.Drag) _dispatch(action, _gesture);
                    return new IntPtr(1);
                }
                if (!_prefix.NeedsHook && !_mouseYieldedToPeer
                    && TrySharedMouseCombination(button, point, modifiers, osModifiers, peerModifierVks[..peerModifierVkCount]))
                    return new IntPtr(1);
            }
            if (button != ActionMouseButton.None && MousePrefixNative.Mouse(message, data) is var buttonInput && buttonInput.U.mi.dwFlags != 0)
            {
                if (down && _peerObservedPrefixes.Count != 0 && !Array.Exists(_bindings, b =>
                    b.MouseButton == button && b.MousePrefixKey.IsKeyboardKey
                    && _peerObservedPrefixes.Contains(b.MousePrefixKey.VirtualKey)))
                    YieldPeerObservedPrefixes();
                if (down && _peerClaimedPrefix && !_prefixFromPeerRestore && _prefix.Key.IsKeyboardKey && _prefix.HasPending)
                {
                    nint peerResult = NextMouseHook(code, wParam, lParam);
                    _prefix.Consume();
                    ClearSharedKeyConsumption(_prefix.Key.VirtualKey);
                    _yieldedToPeer = true;
                    SyncHooks();
                    return peerResult;
                }
                var prefixKey = ActionMouseKey.FromMouseButton(button);
                if (_mousePeerClaimedPrefix && _prefix.Key.IsMouseButton)
                {
                    if (prefixKey.Matches(_prefix.Key) && !down)
                    {
                        bool wasConsumed = _prefix.IsConsumed && !_mouseYieldedToPeer;
                        if (_prefix.HasPending) _prefix.Consume();
                        _prefix.MouseButton(prefixKey, true, buttonInput);
                        if (wasConsumed) RememberSharedMouseConsumption(button);
                        _mousePeerClaimedPrefix = false;
                        _mouseYieldedToPeer = false;
                        _mousePrefixFromPeerRestore = false;
                        if (sharedRelease) NextMouseHook(code, wParam, lParam);
                        SyncHooks();
                        return new IntPtr(1);
                    }
                    if (down && _prefix.HasPending && !prefixKey.Matches(_prefix.Key))
                    {
                        nint peerResult = NextMouseHook(code, wParam, lParam);
                        _prefix.Consume();
                        _mouseYieldedToPeer = true;
                        SyncHooks();
                        return peerResult;
                    }
                }
                if (_prefix.MouseButton(prefixKey, !down, buttonInput))
                {
                    if (sharedRelease) NextMouseHook(code, wParam, lParam);
                    SyncHooks();
                    return new IntPtr(1);
                }
                if (!down && button == _sharedMouseConsumedButton && _mouseRestoredReleases.Remove(button))
                    return new IntPtr(1);
                if (down && !_prefix.Disabled && !_prefix.NeedsHook && _ownedAction == null
                    && TryBeginMousePrefix(button, prefixKey, point, buttonInput, fromPeerRestore: false, code, wParam, lParam))
                { SyncHooks(); return new IntPtr(1); }
            }
            else if (message is 0x20A or 0x20E)
            {
                YieldPeerObservedPrefixes();
                if (_prefix.HasPending && _prefix.Key.IsMouseButton && _mousePeerClaimedPrefix)
                {
                    nint peerResult = NextMouseHook(code, wParam, lParam);
                    _prefix.Consume();
                    _mouseYieldedToPeer = true;
                    SyncHooks();
                    return peerResult;
                }
                if (_prefix.HasPending && _prefix.Key.IsKeyboardKey
                    && _peerClaimedPrefix && !_prefixFromPeerRestore)
                {
                    nint peerResult = NextMouseHook(code, wParam, lParam);
                    _prefix.Consume();
                    ClearSharedKeyConsumption(_prefix.Key.VirtualKey);
                    _yieldedToPeer = true;
                    SyncHooks();
                    return peerResult;
                }
                if (MousePrefixNative.Mouse(message, data) is var delayedWheel && delayedWheel.U.mi.dwFlags != 0
                    && _prefix.Mouse(delayedWheel))
                { SyncHooks(); return new IntPtr(1); }
            }
            else if (message is not 0x200 && MousePrefixNative.Mouse(message, data) is var delayed && delayed.U.mi.dwFlags != 0
                && _prefix.Mouse(delayed))
            { SyncHooks(); return new IntPtr(1); }
        }
        catch (Exception ex)
        {
            _gesture?.Cancel();
            AppLogger.Warn("全局鼠标处理失败：" + ex.Message);
        }
        return NextMouseHook(code, wParam, lParam);
    }

    internal bool IsBlockedOwnWindow(IntPtr window)
    {
        NativeMethods.GetWindowThreadProcessId(window, out uint process);
        return IsBlockedOwnWindowForProcess(window, process);
    }

    internal bool IsBlockedOwnForegroundWindow(IntPtr window)
    {
        NativeMethods.GetWindowThreadProcessId(window, out uint process);
        if (process != _processId) return false;
        if (!IsBlockedOwnWindowForProcess(window, process)) return false;

        IntPtr floating = Volatile.Read(ref _allowedFloatingForegroundWindow);
        return floating == IntPtr.Zero
            || (window != floating && NativeMethods.GetAncestor(window, NativeMethods.GA_ROOT) != floating);
    }

    private bool IsBlockedKeyboardWindow(IntPtr window) => IsBlockedOwnWindow(window)
        && _allowKeyboardInOwnWindow?.Invoke(window) != true;

    private bool IsBlockedOwnWindowForProcess(IntPtr window, uint process)
    {
        if (process != _processId) return false;

        // 设置页允许使用已保存的组合；只归并子窗口，不沿 owner 链放行动作编辑等独立窗口。
        IntPtr settings = Volatile.Read(ref _allowedSettingsWindow);
        return settings == IntPtr.Zero
            || (window != settings && NativeMethods.GetAncestor(window, NativeMethods.GA_ROOT) != settings);
    }

    private IntPtr KeyboardCallback(int code, IntPtr wParam, IntPtr lParam)
    {
        _keyboardCallbackDepth++;
        Volatile.Write(ref _lastKeyboardHookTick, Environment.TickCount64);
        try { return ProcessKeyboardCallback(code, wParam, lParam); }
        finally { _keyboardCallbackDepth--; }
    }

    private unsafe IntPtr ProcessKeyboardCallback(int code, IntPtr wParam, IntPtr lParam)
    {
        bool addedDeferredPrefix = false;
        uint deferredPrefixVk = 0;
        bool isRestored = false;
        try
        {
        if (code >= 0)
        {
            NativeMethods.KBDLLHOOKSTRUCT data = *(NativeMethods.KBDLLHOOKSTRUCT*)lParam;
            if (_testKeyboardChain == null && _testInputTag != 0 && (nuint)data.dwExtraInfo != _testInputTag && (nuint)data.dwExtraInfo != _prefix.ReplayTag
                && (nuint)data.dwExtraInfo != QuickerRestoreTag)
                return NextKeyboardHook(code, wParam, lParam);
            if ((nuint)data.dwExtraInfo == _prefix.ReplayTag)
            {
                if (!_prefix.ObserveReplay(((int)wParam) is 0x101 or 0x105)) return new IntPtr(1);
                return NextKeyboardHook(code, wParam, lParam);
            }
            bool isForeignInjected = (data.flags & 0x10) != 0
                && (_testInputTag == 0 || (nuint)data.dwExtraInfo != _testInputTag)
                && (nuint)data.dwExtraInfo != SelectedTextGrabber.OwnInputTag
                && (nuint)data.dwExtraInfo != QuickerRestoreTag
                && data.vkCode != 0xE8;
            if (isForeignInjected && SuppressConsumedPeerRemap(data.vkCode, ((int)wParam) is 0x101 or 0x105))
                return new IntPtr(1);
            bool restored = (_keyboardBindings.Length != 0 || HasKeyboardMousePrefixBindings || HasNativeModifierMouseBindings || HasSharedTail || _peerRestoredKeys.Count != 0
                || _restoredKeyboardOwnedKeys.Count != 0 || _passedPeerRestoredDowns.Count != 0) && (nuint)data.dwExtraInfo == QuickerRestoreTag;
            isRestored = restored;
            // 当前真实松开在补读 Raw Input 前标记，避免把同一事件误判成钩子漏收。
            bool physicalUpPreDrain = !restored
                && ((data.flags & 0x10) == 0 || _testInputTag != 0 && (nuint)data.dwExtraInfo == _testInputTag)
                && ((int)wParam) is 0x101 or 0x105;
            if (physicalUpPreDrain)
            {
                if (_peerConsumedHeldPrefixes.Remove(data.vkCode))
                    BeginConsumedPeerRemapSuppression();
                _physicalKeys.Remove(data.vkCode);
                _physicalKeyDetails.Remove(data.vkCode);
                _physicalKeyLastDownTick.Remove(data.vkCode);
                _peerSwallowedModifiers.Remove(data.vkCode);
                ClearPeerObservedPrefix(data.vkCode);
                ClearDeferredPrefixTracking(data.vkCode);
                _typingRejectedKeys.Remove(data.vkCode);
                _physicallyReleasedKeys.Add(data.vkCode);
            }
            if (!restored && ((data.flags & 0x10) == 0 || _testInputTag != 0 && (nuint)data.dwExtraInfo == _testInputTag)
                && ((int)wParam) is 0x100 or 0x104) _sharedKeyboard.SeenByHook.Add(data.vkCode);
            uint previousDrainingUpVk = _drainingHookUpVk;
            if (physicalUpPreDrain) _drainingHookUpVk = data.vkCode;
            try { _sharedKeyboard.Drain(data.time); }
            finally { _drainingHookUpVk = previousDrainingUpVk; }
            if (restored && ((int)wParam is 0x101 or 0x105)
                && !IsPeerPrefixActivelyHeld(data.vkCode, NowTick())
                && (!_physicalKeys.Contains(data.vkCode)
                    || (_peerObservedLastDownTick.TryGetValue(data.vkCode, out long lastObservedTick)
                        && NowTick() - lastObservedTick >= 150)))
                ClearPeerObservedPrefix(data.vkCode);
            bool passedPeerRestoreUp = restored && ((int)wParam) is 0x101 or 0x105
                && _passedPeerRestoredDowns.Remove(data.vkCode);
            if (restored && !passedPeerRestoreUp && SuppressPeerRestore(data.vkCode, ((int)wParam) is 0x101 or 0x105)) return new IntPtr(1);
            if (restored && !passedPeerRestoreUp && ((int)wParam) is 0x101 or 0x105
                && (_keyboardOwnedKeys.Contains(data.vkCode) || !_prefixFromPeerRestore && _physicalKeys.Contains(data.vkCode)
                    && _prefix.IsKeyHeld(data.vkCode)))
            {
                // 上一恢复周期的迟到松开不能结束当前物理按下。
                _peerRestoredKeys.Remove(data.vkCode); _restoredKeyboardOwnedKeys.Remove(data.vkCode);
                return new IntPtr(1);
            }
            if (restored && _yieldedToPeer) return NextKeyboardHook(code, wParam, lParam);
            if ((data.flags & 0x10) == 0 || restored || (_testInputTag != 0 && (nuint)data.dwExtraInfo == _testInputTag))
            {
                int message = (int)wParam;
                bool down = message is 0x100 or 0x104;
                bool up = message is 0x101 or 0x105;
                if (!down && !up) return NextKeyboardHook(code, wParam, lParam);
                var key = MousePrefixNative.Key(data);
                var sourceKeys = restored ? _peerRestoredKeys : _physicalKeys;
                bool fresh = down && sourceKeys.Add(data.vkCode);
                if (down && !restored)
                {
                    _physicallyReleasedKeys.Remove(data.vkCode);
                    _physicalKeyDetails[data.vkCode] = key;
                    _physicalKeyLastDownTick[data.vkCode] = NowTick();
                    if (fresh)
                    {
                        _peerRemapSuppressUntilTick = 0;
                        _peerRemapSuppressedNonModifier = false;
                        NoteOtherPhysicalKeyDown(data.vkCode);
                    }
                    else
                    {
                        RecordKeyboardPrefixDown(data.vkCode, isRepeat: true);
                        if (_peerConsumedHeldPrefixes.Contains(data.vkCode))
                            return new IntPtr(1);
                    }
                }
                if (fresh && !restored)
                {
                    if (IsSharedConsumedKey(data.vkCode)) ClearSharedKeyConsumption(data.vkCode);
                    _rawReleasedOwnedKeys.Remove(data.vkCode); _rawReleasedSharedKeys.Remove(data.vkCode);
                }
                if (up)
                {
                    _peerSwallowedModifiers.Remove(data.vkCode);
                    sourceKeys.Remove(data.vkCode);
                    if (!restored)
                    {
                        if (_peerConsumedHeldPrefixes.Remove(data.vkCode))
                            BeginConsumedPeerRemapSuppression();
                        ClearPeerObservedPrefix(data.vkCode);
                        _physicallyReleasedKeys.Add(data.vkCode);
                        _physicalKeyDetails.Remove(data.vkCode);
                        _physicalKeyLastDownTick.Remove(data.vkCode);
                        ClearDeferredPrefixTracking(data.vkCode);
                        _typingRejectedKeys.Remove(data.vkCode);
                    }
                }
                if (!restored && up) _peerRestoredKeys.Remove(data.vkCode);
                if (!restored && fresh && (ActionKeyboardBinding.ModifierOf(data.vkCode) & ActionKeyboardBinding.NativeMask) == 0)
                    AbandonInterruptedRestore();
                if (down && !restored) _sharedKeyboard.SeenByHook.Add(data.vkCode);
                bool sharedRelease = up && (_sharedReleases.Remove(data.vkCode)
                    || !restored && _rawReleasedSharedKeys.Remove(data.vkCode));
                bool peerOwnedPendingKeyboardRelease = up && !restored && _prefix.HasPending
                    && _peerClaimedPrefix && !_prefixFromPeerRestore
                    && _prefix.Key.IsKeyboardKey && _prefix.IsKeyHeld(key.VirtualKey);
                if (peerOwnedPendingKeyboardRelease)
                {
                    // 必须在将松开交给下游（NextKeyboardHook）之前先结束本方待补发周期并清理共享消费态，
                    // 否则下游（如 Quicker）在钩子回调内同步 SendInput(0x2234) 恢复原键重入本回调时，
                    // SuppressPeerRestore 会因本方仍在持有/已消费该键而把单按恢复整对吞掉。
                    ClearSharedKeyConsumption(key.VirtualKey);
                    _prefix.Consume();
                    _prefix.Keyboard(key, true, MousePrefixNative.Keyboard(data, true));
                    if (!_prefix.NeedsHook)
                    {
                        ResetKeyboardPrefixTracking();
                        _peerClaimedPrefix = false;
                        _prefixFromPeerRestore = false;
                    }
                    _menuMask &= ~(ActionKeyboardBinding.ModifierOf(key.VirtualKey) & 9);
                }
                if ((sharedRelease || up && !restored) && IsSharedConsumedKey(data.vkCode))
                    _sharedConsumedAt = Stopwatch.GetTimestamp();
                nint sharedReleaseResult = sharedRelease ? NextKeyboardHook(code, wParam, lParam) : 0;
                if (sharedRelease && _sharedReleases.Count == 0) _yieldedToPeer = false;
                if (peerOwnedPendingKeyboardRelease)
                {
                    SyncHooks();
                    return new IntPtr(1);
                }
                if (!restored && up && _rawReleasedOwnedKeys.Remove(data.vkCode)) return new IntPtr(1);
                // 已认领的主键独立配对，先松引导键也不能把主键松开漏给前台。
                if (!restored && up && _restoredKeyboardOwnedKeys.Remove(data.vkCode))
                { _keyboardOwnedKeys.Remove(data.vkCode); SyncHooks(); return new IntPtr(1); }
                var ownedKeys = restored ? _restoredKeyboardOwnedKeys : _keyboardOwnedKeys;
                if (ownedKeys.Contains(data.vkCode))
                {
                    if (up) { ownedKeys.Remove(data.vkCode); SyncHooks(); }
                    return new IntPtr(1);
                }
                if (fresh && TryKeyboardCombination(key, data))
                    return ActionKeyboardBinding.ModifierOf(key.VirtualKey) != 0
                        ? ObservePrefixChain(code, wParam, lParam, key.VirtualKey) : new IntPtr(1);
                if (!restored && fresh && TrySharedKeyboardCombination(key.VirtualKey)) return new IntPtr(1);
                // Ctrl／Shift／Alt 也可能是对方组合的主键；本方未匹配时须交付当次真实按下，不能改走延迟补发。
                if (fresh && down && TryYieldPrefix(code, wParam, lParam, out nint yielded)) return yielded;
                bool wasPending = _prefix.HasPending;
                uint pendingPrefixVk = _prefix.Key.VirtualKey;
                if (_prefix.Keyboard(key, up, MousePrefixNative.Keyboard(data, up)))
                {
                    if (wasPending && _prefix.IsDraining && _peerClaimedPrefix && !_prefixFromPeerRestore && pendingPrefixVk != 0)
                        RememberSharedKeyConsumption(pendingPrefixVk);
                    if (!_prefix.NeedsHook)
                    {
                        ResetKeyboardPrefixTracking();
                        _peerClaimedPrefix = false;
                        _prefixFromPeerRestore = false;
                    }
                    if (up) _menuMask &= ~(ActionKeyboardBinding.ModifierOf(key.VirtualKey) & 9);
                    SyncHooks(); return new IntPtr(1);
                }
                if (fresh && !_prefix.Disabled && !_prefix.NeedsHook && _ownedAction == null)
                {
                    if (TryBeginKeyboardPrefix(key, data)) return ObservePrefixChain(code, wParam, lParam, key.VirtualKey);
                    if (!restored)
                    {
                        uint modifiers = ReadModifiers() & ~key.ModifierMask;
                        bool matchedMousePrefix = false;
                        bool canStartActivePrefix = false;
                        bool canDeferPrefix = false;
                        MousePrefixNative.Context activeContext = default;
                        foreach (var binding in _bindings)
                        {
                            if (!binding.MousePrefixKey.IsKeyboardKey || !binding.MousePrefixKey.Matches(key)
                                || ActionMouseBinding.EffectiveModifiers(binding) != modifiers) continue;
                            // 连续打字中另一个普通键未松开时不接管，也不延迟认领；系统快捷键的后键也不会变成鼠标引导。
                            bool otherKeyHeld = HasOtherNormalPhysicalKey(data.vkCode);
                            if (otherKeyHeld || HasOtherButtonDown(ActionMouseButton.None))
                            {
                                _typingRejectedKeys.Add(data.vkCode);
                                matchedMousePrefix = false;
                                canStartActivePrefix = false;
                                canDeferPrefix = false;
                                break;
                            }
                            matchedMousePrefix = true;
                            if (!CanStart(binding))
                            {
                                canDeferPrefix = true;
                                continue;
                            }
                            var context = ReadInputContext();
                            if (IsBlockedOwnForegroundWindow(context.Foreground) || !CanReplayContext(context))
                            {
                                canDeferPrefix = true;
                                break;
                            }
                            activeContext = context;
                            canStartActivePrefix = true;
                            break;
                        }
                        if (matchedMousePrefix)
                        {
                            // 先问下游（如 Quicker）：如果同行接管了该键，本方进入纯被动观察模式，
                            // 不调用 _prefix.Begin，不拦截按下／松开，彻底消除双钩子竞争导致的单击失灵。
                            nint peerResult = NextKeyboardHook(code, wParam, lParam);
                            if ((ActionKeyboardBinding.ModifierOf(data.vkCode) & ActionKeyboardBinding.NativeMask) != 0)
                            {
                                if (peerResult != IntPtr.Zero) _peerSwallowedModifiers.Add(data.vkCode);
                                else _peerSwallowedModifiers.Remove(data.vkCode);
                            }
                            if (peerResult != IntPtr.Zero)
                            {
                                _peerYieldedPrefixes.Remove(data.vkCode);
                                _peerYieldedLastDownTick.Remove(data.vkCode);
                                _peerObservedPrefixes.Add(data.vkCode);
                                _peerObservedLastDownTick[data.vkCode] = NowTick();
                                _peerObservedSawRepeat.Remove(data.vkCode);
                                if (_testInputTag == 0)
                                    MousePrefixNative.ReadKeyboardRepeatTiming(out _kbRepeatDelayMs, out _kbRepeatIntervalMs);
                                return peerResult;
                            }
                            if (canStartActivePrefix)
                            {
                                _prefixContext = activeContext;
                                _peerClaimedPrefix = false;
                                _prefixFromPeerRestore = false;
                                ClearSharedKeyConsumption(key.VirtualKey);
                                if (_prefix.Begin(key, MousePrefixNative.Keyboard(data, false)))
                                {
                                    BeginKeyboardPrefixTracking(key.VirtualKey);
                                    return new IntPtr(1);
                                }
                            }
                            else if (canDeferPrefix)
                            {
                                _deferredPhysicalPrefixes.Add(data.vkCode);
                                _deferredPrefixLastDownTick[data.vkCode] = NowTick();
                                _deferredPrefixSawRepeat.Remove(data.vkCode);
                                _deferredPrefixRepeatSuppressed.Remove(data.vkCode);
                                _deferredPrefixPassedToOs.Add(data.vkCode);
                            }
                            return IntPtr.Zero;
                        }
                    }
                }
                if (data.vkCode == 0x1B && (down && _gesture != null || up && _escapeOwned))
                {
                    if (down) { _escapeOwned = true; _gesture?.Cancel(); }
                    if (up) { _escapeOwned = false; SyncHooks(); }
                    return new IntPtr(1);
                }
                uint menu = data.vkCode is 0x5B or 0x5C ? 8u : data.vkCode is 0x12 or 0xA4 or 0xA5 ? 1u : 0;
                if (up && (_menuMask & menu) != 0)
                {
                    MaskSystemMenu();
                    _menuMask &= ~menu;
                    SyncHooks();
                }
                if (sharedRelease) return sharedReleaseResult;
            }
        }
        }
        catch (Exception ex) { _gesture?.Cancel(); _prefix.Fail("引导键处理异常：" + ex.Message); }
        if (code >= 0 && ((int)wParam) is 0x100 or 0x104)
        {
            NativeMethods.KBDLLHOOKSTRUCT tail = *(NativeMethods.KBDLLHOOKSTRUCT*)lParam;
            if ((nuint)tail.dwExtraInfo == QuickerRestoreTag)
                _passedPeerRestoredDowns.Add(tail.vkCode);
        }
        nint nextResult = NextKeyboardHook(code, wParam, lParam);
        if (code >= 0 && !isRestored && ((int)wParam is 0x100 or 0x104))
        {
            NativeMethods.KBDLLHOOKSTRUCT tail = *(NativeMethods.KBDLLHOOKSTRUCT*)lParam;
            if (((tail.flags & 0x10) == 0 || (_testInputTag != 0 && (nuint)tail.dwExtraInfo == _testInputTag))
                && (ActionKeyboardBinding.ModifierOf(tail.vkCode) & ActionKeyboardBinding.NativeMask) != 0)
            {
                if (nextResult != IntPtr.Zero) _peerSwallowedModifiers.Add(tail.vkCode);
                else _peerSwallowedModifiers.Remove(tail.vkCode);
            }
        }
        if (addedDeferredPrefix && nextResult == IntPtr.Zero)
            _deferredPrefixPassedToOs.Add(deferredPrefixVk);
        return nextResult;
    }

    private MousePrefixNative.Context ReadInputContext() => _testReadContext?.Invoke() ?? MousePrefixNative.ReadContext();
    private bool CanReplayContext(MousePrefixNative.Context context) => _testCanReplay?.Invoke(context) ?? MousePrefixNative.CanReplay(context);

    // 产品始终调用原生后续钩子；后台夹具仅替换该出口，不安装钩子或生成系统按键。
    private IntPtr NextKeyboardHook(int code, IntPtr message, IntPtr data) =>
        _testKeyboardChain?.Invoke(code, message, data) ?? NativeMethods.CallNextHookEx(_keyboardHook, code, message, data);

    private uint PhysicalModifiers()
    {
        uint modifiers = 0;
        foreach (uint held in _physicalKeys) modifiers |= ActionKeyboardBinding.ModifierOf(held);
        return modifiers;
    }

    private uint KeyboardModifiers(bool restored)
    {
        uint modifiers = PhysicalModifiers();
        if (restored)
            foreach (uint key in _peerRestoredKeys) modifiers |= ActionKeyboardBinding.ModifierOf(key);
        return modifiers;
    }

    private void AbandonInterruptedRestore()
    {
        if (!_prefixFromPeerRestore || _prefix.IsDraining || !_prefix.IsConsumed && !_prefix.HasPending) return;
        // 恢复流不是物理按住状态。新物理普通键到达时不能沿用其漏收的辅助键松开。
        foreach (uint key in _peerRestoredKeys)
        {
            if (_prefix.ReleaseUnobservedKey(key) || _restoredKeyboardOwnedKeys.Contains(key))
                _abandonedRestoreReleases.Add(key);
            _sharedReleases.Remove(key);
        }
        if (_abandonedRestoreReleases.Count != 0) _abandonedRestoreAt = Stopwatch.GetTimestamp();
        _peerRestoredKeys.Clear();
        _restoredKeyboardOwnedKeys.Clear();
        if (!_prefix.NeedsHook) _prefixFromPeerRestore = false;
    }

    private bool TryBeginKeyboardPrefix(ActionMouseKey key, NativeMethods.KBDLLHOOKSTRUCT data)
    {
        uint bit = ActionKeyboardBinding.ModifierOf(key.VirtualKey) & ActionKeyboardBinding.ExtendedMask;
        if (bit == 0 || HasOtherButtonDown(ActionMouseButton.None)) return false;
        foreach (uint held in _physicalKeys)
            if (held != key.VirtualKey && (ActionKeyboardBinding.ModifierOf(held) & ActionKeyboardBinding.NativeMask) == 0) return false;
        uint modifiers = KeyboardModifiers((nuint)data.dwExtraInfo == QuickerRestoreTag);
        if (!Array.Exists(_keyboardBindings, action => (action.HotKeyModifiers & bit) != 0
            && (modifiers & ~action.HotKeyModifiers) == 0 && CanStartKeyboard(action))) return false;
        var context = ReadInputContext();
        if (IsBlockedKeyboardWindow(context.Foreground) || !CanReplayContext(context)) return false;
        _prefixContext = context;
        _peerClaimedPrefix = false;
        _prefixFromPeerRestore = (nuint)data.dwExtraInfo == QuickerRestoreTag;
        _sharedConsumedModifiers = 0;
        if (!_prefix.Begin(key, MousePrefixNative.Keyboard(data, false))) return false;
        BeginKeyboardPrefixTracking(key.VirtualKey);
        return true;
    }

    private bool TryKeyboardCombination(ActionMouseKey key, NativeMethods.KBDLLHOOKSTRUCT data)
    {
        if (_ownedAction != null || !_prefix.CanClaimKeyboard
            || (_prefix.HeldModifiers & ActionKeyboardBinding.ExtendedMask) == 0
            || IsBlockedKeyboardWindow(_prefixContext.Foreground)
            || ReadInputContext() != _prefixContext) return false;
        bool restored = (nuint)data.dwExtraInfo == QuickerRestoreTag;
        uint modifiers = KeyboardModifiers(restored);
        uint bit = ActionKeyboardBinding.ModifierOf(key.VirtualKey);
        if (bit != 0)
        {
            // 辅助键可连续叠加，原生修饰键后按时也与引导键一起暂存／消费。
            if (Array.Exists(_keyboardBindings, action => (modifiers & ~action.HotKeyModifiers) == 0 && CanStartKeyboard(action)))
            {
                return _prefix.AddModifier(key, MousePrefixNative.Keyboard(data, false));
            }
            return false;
        }
        uint ownedExtended = _prefix.HeldModifiers & ActionKeyboardBinding.ExtendedMask;
        if ((modifiers & ActionKeyboardBinding.ExtendedMask) != ownedExtended) return false;
        foreach (uint held in _physicalKeys)
            if (held != key.VirtualKey && ActionKeyboardBinding.ModifierOf(held) == 0) return false;
        foreach (var action in _keyboardBindings)
        {
            if (action.HotKeyVirtualKey != key.VirtualKey || action.HotKeyModifiers != modifiers || !CanStartKeyboard(action)) continue;
            _prefix.Consume();
            _sharedKeyboard.Handled.Add(key.VirtualKey);
            // 对方恢复流本身就是本次组合的来源，不能把它再当作本方物理周期的重复补发。
            // 否则 500ms 收尾会吞掉下一次合法恢复组合，快速连按只触发第一轮。
            if (_peerClaimedPrefix && !_prefixFromPeerRestore) RememberSharedConsumption(modifiers);
            (restored ? _restoredKeyboardOwnedKeys : _keyboardOwnedKeys).Add(key.VirtualKey);
            _menuMask |= modifiers & 9;
            if ((modifiers & 9) != 0) MaskSystemMenu();
            _dispatchKeyboard(action);
            return true;
        }
        return false;
    }

    private bool TryYieldPrefix(int code, nint message, nint current, out nint result)
    {
        result = 0;
        bool isExtended = (_prefix.HeldModifiers & ActionKeyboardBinding.ExtendedMask) != 0;
        if (!_prefix.HasPending || _prefix.IsDraining || _sharedReleases.Count == 0
            || (!isExtended && !_peerClaimedPrefix)) return false;
        bool peerOwnedKeyboard = _peerClaimedPrefix && !_prefixFromPeerRestore && _prefix.Key.IsKeyboardKey;
        if (!peerOwnedKeyboard && ReadInputContext() != _prefixContext) return false;
        result = NextKeyboardHook(code, message, current);
        if (!peerOwnedKeyboard && result == 0) return false;
        uint prefixVk = _prefix.Key.VirtualKey;
        _prefix.Consume();
        ClearSharedKeyConsumption(prefixVk);
        _yieldedToPeer = true;
        return true;
    }

    private unsafe nint ObservePrefixChain(int code, nint message, nint data, uint key)
    {
        // 对方观察真实的辅助键；最后仍由本回调阻止它直接输入到前台。
        // 不能在后续主键回调里换 lParam 补前导键：跨线程钩子会继续收到当次主键。
        nint next = NextKeyboardHook(code, message, data);
        bool peerClaimed = next != 0 || (nuint)((NativeMethods.KBDLLHOOKSTRUCT*)data)->dwExtraInfo == QuickerRestoreTag;
        _peerClaimedPrefix |= peerClaimed;
        _sharedReleases.Add(key);
        return new IntPtr(1);
    }

    private bool TrySharedKeyboardCombination(uint key)
    {
        if (_prefix.NeedsHook || (_sharedKeyboard.Modifiers & ActionKeyboardBinding.ExtendedMask) == 0
            || IsBlockedKeyboardWindow(NativeMethods.GetForegroundWindow())) return false;
        uint modifiers = _sharedKeyboard.Modifiers | (PhysicalModifiers() & ActionKeyboardBinding.NativeMask);
        foreach (var action in _keyboardBindings)
        {
            if (action.HotKeyVirtualKey != key || action.HotKeyModifiers != modifiers || !CanStartKeyboard(action)) continue;
            _keyboardOwnedKeys.Add(key); _sharedKeyboard.Handled.Add(key);
            RememberSharedConsumption(modifiers);
            _dispatchKeyboard(action);
            return true;
        }
        return false;
    }

    private bool HasOtherNormalPhysicalKey(uint excludeVk)
    {
        foreach (uint held in _physicalKeys)
            if (held != excludeVk && new ActionMouseKey(held, 0, false).ModifierMask == 0)
                return true;
        return false;
    }

    private bool TryClaimMousePrefix(ActionMouseKey prefix, out bool fromSharedRaw, out uint matchedVk)
    {
        TryReleaseStaleKeyboardPrefix(checkFromMouseClick: true);
        if (_prefix.CanClaim(prefix))
        {
            fromSharedRaw = false;
            matchedVk = _prefix.Key.VirtualKey;
            return true;
        }
        if (!_prefix.NeedsHook && !_prefix.Disabled && _peerObservedPrefixes.Count != 0)
        {
            foreach (uint vk in _peerObservedPrefixes)
            {
                if (_physicalKeys.Contains(vk)
                    && !_physicallyReleasedKeys.Contains(vk)
                    && _physicalKeyDetails.TryGetValue(vk, out var physKey)
                    && prefix.Matches(physKey)
                    && !HasOtherNormalPhysicalKey(vk))
                {
                    fromSharedRaw = true;
                    matchedVk = vk;
                    return true;
                }
            }
        }
        if (!_prefix.NeedsHook && !_prefix.Disabled && _deferredPhysicalPrefixes.Count != 0)
        {
            foreach (uint vk in _deferredPhysicalPrefixes)
            {
                if (_physicalKeys.Contains(vk)
                    && _physicalKeyDetails.TryGetValue(vk, out var physKey)
                    && prefix.Matches(physKey)
                    && !HasOtherNormalPhysicalKey(vk))
                {
                    fromSharedRaw = true;
                    matchedVk = vk;
                    return true;
                }
            }
        }
        if (!_prefix.NeedsHook
            && _sharedKeyboard.TryMatchHeldKey(prefix, out matchedVk)
            && !_physicalKeys.Contains(matchedVk)
            && !_peerYieldedPrefixes.Contains(matchedVk)
            && !_sharedKeyboard.HasOtherNormalHeldKey(matchedVk))
        {
            fromSharedRaw = true;
            return true;
        }
        if (_testInputTag == 0 && !_prefix.NeedsHook && !_prefix.Disabled && prefix.IsKeyboardKey
            && !_typingRejectedKeys.Contains(prefix.VirtualKey)
            && !_physicallyReleasedKeys.Contains(prefix.VirtualKey)
            && !_peerYieldedPrefixes.Contains(prefix.VirtualKey)
            && IsAsyncKeyDown(prefix.VirtualKey)
            && (!_physicalKeyDetails.TryGetValue(prefix.VirtualKey, out var heldDetail) || prefix.Matches(heldDetail)))
        {
            bool otherNormalHeld = _sharedKeyboard.HasOtherNormalHeldKey(prefix.VirtualKey)
                || HasOtherNormalPhysicalKey(prefix.VirtualKey);
            if (!otherNormalHeld)
            {
                fromSharedRaw = true;
                matchedVk = prefix.VirtualKey;
                return true;
            }
        }
        fromSharedRaw = false;
        matchedVk = 0;
        return false;
    }

    private long NowTick() => TestTickSource?.Invoke() ?? Environment.TickCount64;

    private bool IsAsyncKeyDown(uint vk)
        => TestAsyncKeyDown != null
            ? TestAsyncKeyDown(vk)
            : (_testInputTag == 0 && (NativeMethods.GetAsyncKeyState((int)vk) & 0x8000) != 0);

    private void BeginKeyboardPrefixTracking(uint vk)
    {
        if (_testInputTag == 0)
            MousePrefixNative.ReadKeyboardRepeatTiming(out _kbRepeatDelayMs, out _kbRepeatIntervalMs);
        _kbPrefixLastDownTick = NowTick();
        _kbPrefixSawRepeat = false;
        _kbPrefixMaxRepeatGapMs = 0;
        _kbPrefixRepeatSuppressed = false;
    }

    private void ResetKeyboardPrefixTracking()
    {
        _kbPrefixLastDownTick = 0;
        _kbPrefixSawRepeat = false;
        _kbPrefixMaxRepeatGapMs = 0;
        _kbPrefixRepeatSuppressed = false;
    }

    private void ClearDeferredPrefixTracking(uint vk)
    {
        _deferredPhysicalPrefixes.Remove(vk);
        _deferredPrefixLastDownTick.Remove(vk);
        _deferredPrefixSawRepeat.Remove(vk);
        _deferredPrefixPassedToOs.Remove(vk);
        _deferredPrefixRepeatSuppressed.Remove(vk);
    }

    private void ClearPeerObservedPrefix(uint vk)
    {
        _peerObservedPrefixes.Remove(vk);
        _peerObservedLastDownTick.Remove(vk);
        _peerObservedSawRepeat.Remove(vk);
        _peerYieldedPrefixes.Remove(vk);
        _peerYieldedLastDownTick.Remove(vk);
    }

    private void ClearAllPeerObservedPrefixes()
    {
        _peerObservedPrefixes.Clear();
        _peerObservedLastDownTick.Clear();
        _peerObservedSawRepeat.Clear();
        _peerYieldedPrefixes.Clear();
        _peerYieldedLastDownTick.Clear();
    }

    private void YieldPeerObservedPrefixes(uint? excludeVk = null)
    {
        if (_peerObservedPrefixes.Count == 0) return;
        long now = NowTick();
        List<uint>? moved = null;
        foreach (uint vk in _peerObservedPrefixes)
        {
            if (excludeVk.HasValue && vk == excludeVk.Value) continue;
            moved ??= [];
            moved.Add(vk);
        }
        if (moved == null) return;
        foreach (uint vk in moved)
        {
            _peerObservedPrefixes.Remove(vk);
            _peerObservedLastDownTick.Remove(vk);
            _peerObservedSawRepeat.Remove(vk);
            _peerYieldedPrefixes.Add(vk);
            _peerYieldedLastDownTick[vk] = now;
            ClearSharedKeyConsumption(vk);
        }
    }

    private void MarkHeldMatchingPrefixesYielded(uint excludeVk)
    {
        long now = NowTick();
        foreach (uint heldVk in _sharedKeyboard.Held)
        {
            if (heldVk == excludeVk) continue;
            if (!_sharedKeyboard.HeldKeys.TryGetValue(heldVk, out var heldKey)) continue;
            if (!Array.Exists(_bindings, b => b.MousePrefixKey.IsKeyboardKey && b.MousePrefixKey.Matches(heldKey))) continue;
            _peerYieldedPrefixes.Add(heldVk);
            _peerYieldedLastDownTick[heldVk] = now;
        }
    }

    private void BeginConsumedPeerRemapSuppression()
    {
        _peerRemapSuppressUntilTick = NowTick() + 260;
        _peerRemapSuppressedNonModifier = false;
    }

    private void ClearConsumedPeerRemapState()
    {
        _peerConsumedHeldPrefixes.Clear();
        _peerRemapSuppressUntilTick = 0;
        _peerRemapSuppressedNonModifier = false;
        _peerRemapSuppressedDownVks.Clear();
    }

    private bool IsPeerRemapWindowActive => _peerRemapSuppressUntilTick != 0 && NowTick() <= _peerRemapSuppressUntilTick;

    private bool HasPeerRemapTail => _peerConsumedHeldPrefixes.Count != 0
        || _peerRemapSuppressedDownVks.Count != 0
        || IsPeerRemapWindowActive;

    private bool IsPeerPrefixActivelyHeld(uint vk, long now)
    {
        if (_physicallyReleasedKeys.Contains(vk)) return false;
        if (IsAsyncKeyDown(vk)) return true;
        if (_sharedKeyboard.IsKeyboardRegistered && _sharedKeyboard.Held.Contains(vk)) return true;
        if (_physicalKeys.Contains(vk)
            && _peerObservedSawRepeat.Contains(vk)
            && _peerObservedLastDownTick.TryGetValue(vk, out long lastDown)
            && now - lastDown < 150)
            return true;
        return false;
    }

    private bool SuppressConsumedPeerRemap(uint vk, bool up)
    {
        if (up)
        {
            if (!_peerRemapSuppressedDownVks.Remove(vk)) return false;
            if (_peerRemapSuppressedDownVks.Count == 0 && _peerRemapSuppressedNonModifier)
            {
                _peerRemapSuppressUntilTick = 0;
                _peerRemapSuppressedNonModifier = false;
            }
            return true;
        }
        long now = NowTick();
        bool inWindow = _peerRemapSuppressUntilTick != 0 && now <= _peerRemapSuppressUntilTick;
        bool lostUpWithActiveConsumed = !inWindow && _ownedAction == null && _peerConsumedHeldPrefixes.Count != 0;
        if (!inWindow && !lostUpWithActiveConsumed) return false;
        if (lostUpWithActiveConsumed)
        {
            foreach (uint consumedVk in _peerConsumedHeldPrefixes)
            {
                if (IsPeerPrefixActivelyHeld(consumedVk, now))
                    return false;
            }
            foreach (uint consumedVk in _peerConsumedHeldPrefixes)
            {
                ClearPeerObservedPrefix(consumedVk);
                _physicalKeys.Remove(consumedVk);
                _physicalKeyDetails.Remove(consumedVk);
                _peerSwallowedModifiers.Remove(consumedVk);
                _sharedKeyboard.Held.Remove(consumedVk);
                _sharedKeyboard.HeldKeys.Remove(consumedVk);
                ClearSharedKeyConsumption(consumedVk);
            }
            _peerConsumedHeldPrefixes.Clear();
            _peerRemapSuppressUntilTick = now + 260;
            _peerRemapSuppressedNonModifier = false;
        }
        _peerRemapSuppressedDownVks.Add(vk);
        if ((ActionKeyboardBinding.ModifierOf(vk) & ActionKeyboardBinding.NativeMask) == 0 || vk is 0x5B or 0x5C)
            _peerRemapSuppressedNonModifier = true;
        return true;
    }

    private void ClearAllDeferredPrefixTracking()
    {
        _deferredPhysicalPrefixes.Clear();
        _deferredPrefixLastDownTick.Clear();
        _deferredPrefixSawRepeat.Clear();
        _deferredPrefixPassedToOs.Clear();
        _deferredPrefixRepeatSuppressed.Clear();
    }

    private void RecordKeyboardPrefixDown(uint vk, bool isRepeat)
    {
        long now = NowTick();
        if (_prefix.IsHeld && _prefix.Key.IsKeyboardKey && _prefix.Key.VirtualKey == vk)
        {
            if (_kbPrefixSawRepeat && _kbPrefixLastDownTick != 0 && now >= _kbPrefixLastDownTick)
            {
                int gap = (int)Math.Min(now - _kbPrefixLastDownTick, 5000);
                if (gap > _kbPrefixMaxRepeatGapMs) _kbPrefixMaxRepeatGapMs = gap;
            }
            if (isRepeat)
            {
                _kbPrefixSawRepeat = true;
                _kbPrefixRepeatSuppressed = false;
            }
            _kbPrefixLastDownTick = now;
        }
        if (_deferredPhysicalPrefixes.Contains(vk))
        {
            if (isRepeat)
            {
                _deferredPrefixSawRepeat.Add(vk);
                _deferredPrefixRepeatSuppressed.Remove(vk);
            }
            _deferredPrefixLastDownTick[vk] = now;
        }
        if (_peerObservedPrefixes.Contains(vk))
        {
            if (isRepeat) _peerObservedSawRepeat.Add(vk);
            _peerObservedLastDownTick[vk] = now;
        }
        if (_peerYieldedPrefixes.Contains(vk))
        {
            _peerYieldedLastDownTick[vk] = now;
        }
    }

    private void NoteOtherPhysicalKeyDown(uint vk)
    {
        if (_prefix.IsHeld && _prefix.Key.IsKeyboardKey && _prefix.Key.VirtualKey != vk)
            _kbPrefixRepeatSuppressed = true;
        if (_deferredPhysicalPrefixes.Count != 0)
        {
            foreach (uint other in _deferredPhysicalPrefixes)
                if (other != vk) _deferredPrefixRepeatSuppressed.Add(other);
        }
        YieldPeerObservedPrefixes(excludeVk: vk);
        if (_sharedKeyboard.Held.Count != 0 && new ActionMouseKey(vk, 0, false).ModifierMask == 0)
            MarkHeldMatchingPrefixesYielded(vk);
    }

    private int KeyboardPrefixStaleThresholdMs(bool sawRepeat, int maxObservedGapMs)
    {
        if (sawRepeat)
        {
            int baseMs = maxObservedGapMs > 0
                ? maxObservedGapMs * 3 + 100
                : _kbRepeatIntervalMs * 4;
            return Math.Clamp(baseMs, 350, 1500);
        }
        return Math.Clamp(_kbRepeatDelayMs + _kbRepeatIntervalMs * 3 + 450, 900, 2600);
    }

    private bool TryReleaseStaleKeyboardPrefix(bool checkFromMouseClick)
    {
        if (_testInputTag != 0 && TestTickSource == null && TestAsyncKeyDown == null)
            return false;
        if (_ownedAction != null || _ownCaptureActive)
            return false;
        long now = NowTick();
        if (!checkFromMouseClick)
        {
            long endedTick = Volatile.Read(ref _lastOwnCaptureEndedTick);
            if (endedTick != 0 && now - endedTick < 250)
                return false;
        }

        bool releasedAny = false;
        bool allowStaleRelease = _prefix.IsConsumed || !_peerClaimedPrefix || _prefixFromPeerRestore;
        if (allowStaleRelease && _prefix.Key.IsKeyboardKey && _prefix.IsHeld && !_prefix.IsDraining
            && !_kbPrefixRepeatSuppressed && _kbPrefixLastDownTick != 0)
        {
            uint vk = _prefix.Key.VirtualKey;
            bool rawHeld = _sharedKeyboard.IsKeyboardRegistered && _sharedKeyboard.Held.Contains(vk);
            bool isNativeMod = (ActionKeyboardBinding.ModifierOf(vk) & ActionKeyboardBinding.NativeMask) != 0;
            bool rawProtects = isNativeMod && rawHeld;
            if (!rawProtects && (!IsAsyncKeyDown(vk) || _physicallyReleasedKeys.Contains(vk))
                && now - _kbPrefixLastDownTick >= KeyboardPrefixStaleThresholdMs(_kbPrefixSawRepeat, _kbPrefixMaxRepeatGapMs)
                && _prefix.ReleaseLostKeyboardPrefix(vk))
            {
                _physicalKeys.Remove(vk);
                _physicalKeyDetails.Remove(vk);
                ClearDeferredPrefixTracking(vk);
                _typingRejectedKeys.Remove(vk);
                _sharedReleases.Remove(vk);
                _rawReleasedSharedKeys.Remove(vk);
                _rawReleasedOwnedKeys.Remove(vk);
                _sharedKeyboard.Held.Remove(vk);
                _sharedKeyboard.HeldKeys.Remove(vk);
                _menuMask &= ~(ActionKeyboardBinding.ModifierOf(vk) & 9);
                if (!_prefix.NeedsHook)
                {
                    ResetKeyboardPrefixTracking();
                    _peerClaimedPrefix = false;
                    _prefixFromPeerRestore = false;
                    if (_sharedReleases.Count == 0) _yieldedToPeer = false;
                }
                releasedAny = true;
            }
        }

        if (_deferredPhysicalPrefixes.Count != 0)
        {
            List<uint>? staleDeferred = null;
            foreach (uint vk in _deferredPhysicalPrefixes)
            {
                bool rawHeld = _sharedKeyboard.IsKeyboardRegistered && _sharedKeyboard.Held.Contains(vk);
                bool isNativeMod = (ActionKeyboardBinding.ModifierOf(vk) & ActionKeyboardBinding.NativeMask) != 0;
                bool rawProtects = isNativeMod && rawHeld;
                if (IsAsyncKeyDown(vk)) continue;
                bool passedAndUp = _deferredPrefixPassedToOs.Contains(vk);
                bool heartbeatStale = !rawProtects && !_deferredPrefixRepeatSuppressed.Contains(vk)
                    && _deferredPrefixLastDownTick.TryGetValue(vk, out long lastDown)
                    && now - lastDown >= KeyboardPrefixStaleThresholdMs(_deferredPrefixSawRepeat.Contains(vk), 0);
                if (passedAndUp || heartbeatStale)
                {
                    staleDeferred ??= [];
                    staleDeferred.Add(vk);
                }
            }
            if (staleDeferred != null)
            {
                foreach (uint vk in staleDeferred)
                {
                    ClearDeferredPrefixTracking(vk);
                    _physicalKeys.Remove(vk);
                    _physicalKeyDetails.Remove(vk);
                    _typingRejectedKeys.Remove(vk);
                    _sharedKeyboard.Held.Remove(vk);
                    _sharedKeyboard.HeldKeys.Remove(vk);
                    AppLogger.Warn("延迟键盘引导键松开事件缺失：已自动结束当前引导周期");
                }
                releasedAny = true;
            }
        }

        if (_peerObservedPrefixes.Count != 0)
        {
            List<uint>? staleObserved = null;
            foreach (uint vk in _peerObservedPrefixes)
            {
                bool rawHeld = _sharedKeyboard.IsKeyboardRegistered && _sharedKeyboard.Held.Contains(vk);
                bool isNativeMod = (ActionKeyboardBinding.ModifierOf(vk) & ActionKeyboardBinding.NativeMask) != 0;
                if (IsAsyncKeyDown(vk) || (isNativeMod && rawHeld)) continue;
                long lastDown = _peerObservedLastDownTick.TryGetValue(vk, out long t) ? t : 0;
                int threshold = _peerObservedSawRepeat.Contains(vk)
                    ? Math.Max(KeyboardPrefixStaleThresholdMs(true, 0), 800)
                    : KeyboardPrefixStaleThresholdMs(false, 0);
                if (lastDown != 0 && now - lastDown >= threshold)
                {
                    staleObserved ??= [];
                    staleObserved.Add(vk);
                }
            }
            if (staleObserved != null)
            {
                foreach (uint vk in staleObserved)
                {
                    ClearPeerObservedPrefix(vk);
                    _peerConsumedHeldPrefixes.Remove(vk);
                    _physicalKeys.Remove(vk);
                    _physicalKeyDetails.Remove(vk);
                    _typingRejectedKeys.Remove(vk);
                    _sharedKeyboard.Held.Remove(vk);
                    _sharedKeyboard.HeldKeys.Remove(vk);
                }
                releasedAny = true;
            }
        }

        if (_peerYieldedPrefixes.Count != 0)
        {
            List<uint>? staleYielded = null;
            foreach (uint vk in _peerYieldedPrefixes)
            {
                if (IsAsyncKeyDown(vk)) continue;
                long lastDown = _peerYieldedLastDownTick.TryGetValue(vk, out long t) ? t : 0;
                if (lastDown == 0 || now - lastDown >= KeyboardPrefixStaleThresholdMs(false, 0))
                {
                    staleYielded ??= [];
                    staleYielded.Add(vk);
                }
            }
            if (staleYielded != null)
            {
                foreach (uint vk in staleYielded)
                {
                    ClearPeerObservedPrefix(vk);
                    _physicalKeys.Remove(vk);
                    _physicalKeyDetails.Remove(vk);
                    _physicalKeyLastDownTick.Remove(vk);
                    _typingRejectedKeys.Remove(vk);
                }
                releasedAny = true;
            }
        }

        // 幽灵脏键回收：系统休眠/锁屏/抢焦点等异常路径漏收 KEYUP 时，超时且物理已松开的普通键不再长期阻挡引导键。
        long ghostThresholdMs = Math.Max(KeyboardPrefixStaleThresholdMs(false, 0) + 1500, 4000);
        if (_sharedKeyboard.Held.Count != 0)
        {
            List<uint>? staleRawHeld = null;
            foreach (uint vk in _sharedKeyboard.Held)
            {
                if (IsAsyncKeyDown(vk)) continue;
                long lastDown = _sharedKeyboard.HeldLastDownTick.TryGetValue(vk, out long t) ? t : 0;
                if (lastDown != 0 && now - lastDown >= ghostThresholdMs)
                {
                    staleRawHeld ??= [];
                    staleRawHeld.Add(vk);
                }
            }
            if (staleRawHeld != null)
            {
                foreach (uint vk in staleRawHeld)
                {
                    _sharedKeyboard.Held.Remove(vk);
                    _sharedKeyboard.HeldKeys.Remove(vk);
                    _sharedKeyboard.HeldLastDownTick.Remove(vk);
                    _sharedKeyboard.SeenByHook.Remove(vk);
                }
                releasedAny = true;
            }
        }
        if (_physicalKeys.Count != 0)
        {
            List<uint>? stalePhysical = null;
            foreach (uint vk in _physicalKeys)
            {
                if ((_prefix.IsHeld && _prefix.IsKeyHeld(vk))
                    || _peerObservedPrefixes.Contains(vk)
                    || _deferredPhysicalPrefixes.Contains(vk)
                    || _keyboardOwnedKeys.Contains(vk)
                    || _peerConsumedHeldPrefixes.Contains(vk)) continue;
                if (IsAsyncKeyDown(vk)) continue;
                long lastDown = _physicalKeyLastDownTick.TryGetValue(vk, out long t) ? t : 0;
                if (lastDown != 0 && now - lastDown >= ghostThresholdMs)
                {
                    stalePhysical ??= [];
                    stalePhysical.Add(vk);
                }
            }
            if (stalePhysical != null)
            {
                foreach (uint vk in stalePhysical)
                {
                    _physicalKeys.Remove(vk);
                    _physicalKeyDetails.Remove(vk);
                    _physicalKeyLastDownTick.Remove(vk);
                    _peerSwallowedModifiers.Remove(vk);
                    _typingRejectedKeys.Remove(vk);
                }
                releasedAny = true;
            }
        }

        return releasedAny;
    }

    private void ObserveSharedKey(ActionMouseKey mouseKey, bool up)
    {
        uint key = mouseKey.VirtualKey;
        if (!up)
        {
            _physicallyReleasedKeys.Remove(key);
            bool isRawRepeat = _sharedKeyboard.Held.Contains(key);
            bool isAlreadyTracked = isRawRepeat || _physicalKeys.Contains(key);
            if (_prefix.IsHeld && _prefix.Key.IsKeyboardKey)
            {
                if (_prefix.Key.VirtualKey == key)
                {
                    if (isRawRepeat) RecordKeyboardPrefixDown(key, isRepeat: true);
                }
                else if (!isAlreadyTracked) NoteOtherPhysicalKeyDown(key);
            }
            if (_deferredPhysicalPrefixes.Contains(key) && isRawRepeat)
                RecordKeyboardPrefixDown(key, isRepeat: true);
            if ((_peerObservedPrefixes.Contains(key) || _peerYieldedPrefixes.Contains(key)) && isRawRepeat)
                RecordKeyboardPrefixDown(key, isRepeat: true);
            if (!isAlreadyTracked && mouseKey.ModifierMask == 0)
            {
                YieldPeerObservedPrefixes(excludeVk: key);
                MarkHeldMatchingPrefixesYielded(key);
            }
            if ((ActionKeyboardBinding.ModifierOf(key) & ActionKeyboardBinding.ExtendedMask) != 0
                && (_sharedKeyboard.Modifiers & ActionKeyboardBinding.ExtendedMask) == 0
                && !_physicalKeys.Contains(key))
                _sharedConsumedModifiers = 0;
            if (!isAlreadyTracked && IsSharedConsumedKey(key))
                ClearSharedKeyConsumption(key);
            _sharedKeyboard.HeldKeys[key] = mouseKey;
            _sharedKeyboard.HeldLastDownTick[key] = NowTick();
            if (!_sharedKeyboard.Held.Add(key)) return;
            uint modifiers = _sharedKeyboard.Modifiers;
            foreach (var action in _keyboardBindings)
                if (action.HotKeyVirtualKey == key && action.HotKeyModifiers == modifiers && CanStartKeyboard(action))
                {
                    var context = ReadInputContext();
                    if (context != default && !IsBlockedKeyboardWindow(context.Foreground))
                        _sharedKeyboard.Pending[key] = (action, context);
                    break;
                }
            return;
        }
        _sharedKeyboard.Held.Remove(key);
        _sharedKeyboard.HeldKeys.Remove(key);
        _sharedKeyboard.HeldLastDownTick.Remove(key);
        _peerSwallowedModifiers.Remove(key);
        ClearPeerObservedPrefix(key);
        _physicallyReleasedKeys.Add(key);
        if (key != _drainingHookUpVk && _peerConsumedHeldPrefixes.Remove(key))
            BeginConsumedPeerRemapSuppression();
        bool wasPhysical = _physicalKeys.Remove(key);
        if (key != _drainingHookUpVk && (wasPhysical || _prefix.IsKeyHeld(key)))
        {
            _physicalKeyDetails.Remove(key);
            _physicalKeyLastDownTick.Remove(key);
            ClearDeferredPrefixTracking(key);
            _typingRejectedKeys.Remove(key);
            // 对方先吞了松开时，Raw Input 仍须清掉本方物理状态、主键认领和辅助键周期。
            bool owned = _keyboardOwnedKeys.Remove(key);
            bool prefixOwned = _prefix.ReleaseUnobservedKey(key);
            if (!_prefix.NeedsHook)
            {
                ResetKeyboardPrefixTracking();
                _peerClaimedPrefix = false;
                _prefixFromPeerRestore = false;
            }
            // 原始输入已确认松开时不能永久保留活动共享认领；真实松开迟到仍须交给下游一次。
            if (_sharedReleases.Remove(key))
            {
                _rawReleasedSharedKeys.Add(key);
                if (_sharedReleases.Count == 0) _yieldedToPeer = false;
            }
            if (owned || prefixOwned) _rawReleasedOwnedKeys.Add(key);
            _menuMask &= ~(ActionKeyboardBinding.ModifierOf(key) & 9);
        }
        if (IsSharedConsumedKey(key))
            _sharedConsumedAt = Stopwatch.GetTimestamp();
        bool handled = _sharedKeyboard.Handled.Remove(key);
        bool seen = _sharedKeyboard.SeenByHook.Remove(key);
        CheckKeyboardHookHealthOnRawKeyUp(mouseKey, seen, wasPhysical);
        if (!_sharedKeyboard.Pending.Remove(key, out var pending) || handled || seen
            || !Array.Exists(_keyboardBindings, action => action.Id == pending.Action.Id
                && action.HotKeyModifiers == pending.Action.HotKeyModifiers && action.HotKeyVirtualKey == key)
            || !CanStartKeyboard(pending.Action) || pending.Context == default || IsBlockedKeyboardWindow(pending.Context.Foreground)
            || pending.Context != ReadInputContext()) return;
        // 外部钩子连主键也认领时，从物理按下／松开恢复一次动作，不通过模拟按键触发自身。
        RememberSharedConsumption(pending.Action.HotKeyModifiers);
        _dispatchKeyboard(pending.Action);
    }

    private void RememberSharedConsumption(uint modifiers)
    {
        _sharedConsumedModifiers = modifiers;
        _sharedConsumedAt = Stopwatch.GetTimestamp();
    }

    private void RememberSharedKeyConsumption(uint virtualKey)
    {
        if (virtualKey == 0) return;
        _sharedConsumedKeys.Add(virtualKey);
        uint modBit = ActionKeyboardBinding.ModifierOf(virtualKey) & ActionKeyboardBinding.ExtendedMask;
        if (modBit != 0) _sharedConsumedModifiers |= modBit;
        _sharedConsumedAt = Stopwatch.GetTimestamp();
    }

    private void ClearSharedKeyConsumption(uint virtualKey)
    {
        if (virtualKey == 0) return;
        _sharedConsumedKeys.Remove(virtualKey);
        uint modBit = ActionKeyboardBinding.ModifierOf(virtualKey) & ActionKeyboardBinding.ExtendedMask;
        if (modBit != 0) _sharedConsumedModifiers &= ~modBit;
    }

    private bool IsSharedConsumedKey(uint virtualKey)
        => _sharedConsumedKeys.Contains(virtualKey)
        || (ActionKeyboardBinding.ModifierOf(virtualKey) & _sharedConsumedModifiers & ActionKeyboardBinding.ExtendedMask) != 0;

    private bool HasHeldConsumedKey()
    {
        if (_ownedAction != null && _sharedConsumedKeys.Count != 0)
            return true;
        if ((_sharedKeyboard.Modifiers & _sharedConsumedModifiers & ActionKeyboardBinding.ExtendedMask) != 0)
            return true;
        foreach (uint vk in _sharedConsumedKeys)
        {
            if (_physicalKeys.Contains(vk) || _sharedKeyboard.Held.Contains(vk)) return true;
            if (!_physicallyReleasedKeys.Contains(vk) && IsAsyncKeyDown(vk)) return true;
        }
        if ((_sharedConsumedModifiers & ActionKeyboardBinding.CapsLock) != 0 && !_physicallyReleasedKeys.Contains(0x14) && IsAsyncKeyDown(0x14)) return true;
        if ((_sharedConsumedModifiers & ActionKeyboardBinding.Tab) != 0 && !_physicallyReleasedKeys.Contains(0x09) && IsAsyncKeyDown(0x09)) return true;
        if ((_sharedConsumedModifiers & ActionKeyboardBinding.Space) != 0 && !_physicallyReleasedKeys.Contains(0x20) && IsAsyncKeyDown(0x20)) return true;
        return false;
    }

    private bool HasSharedTail => _restoredReleases.Count != 0
        || HasPeerRemapTail
        || _abandonedRestoreReleases.Count != 0 && Stopwatch.GetElapsedTime(_abandonedRestoreAt).TotalMilliseconds < 500
        || (_sharedConsumedModifiers != 0 || _sharedConsumedKeys.Count != 0)
        && (Stopwatch.GetElapsedTime(_sharedConsumedAt).TotalMilliseconds < 500 || HasHeldConsumedKey());

    private bool SuppressPeerRestore(uint key, bool up)
    {
        if (up && _abandonedRestoreReleases.Remove(key)) return true;
        if (!up) _abandonedRestoreReleases.Remove(key);
        if (up && _restoredReleases.Remove(key))
        {
            if (!IsPeerPrefixActivelyHeld(key, NowTick()))
            {
                ClearPeerObservedPrefix(key);
                _physicalKeys.Remove(key);
                _physicalKeyDetails.Remove(key);
                _peerSwallowedModifiers.Remove(key);
                _sharedKeyboard.Held.Remove(key);
                _sharedKeyboard.HeldKeys.Remove(key);
                ClearSharedKeyConsumption(key);
                if (_restoredReleases.Count == 0 && !HasHeldConsumedKey())
                {
                    _sharedConsumedModifiers = 0;
                    _sharedConsumedKeys.Clear();
                }
            }
            return true;
        }
        // 原辅助键仍由本方暂存／补发时，不能再接一份对方的单按恢复。
        if (!up && !_yieldedToPeer && _peerClaimedPrefix && _prefix.NeedsHook
            && _prefix.IsKeyHeld(key))
        { _restoredReleases.Add(key); return true; }
        if (up || Stopwatch.GetElapsedTime(_sharedConsumedAt).TotalMilliseconds > 500
            && !HasHeldConsumedKey()) return false;
        if (!IsSharedConsumedKey(key)
            && !Array.Exists(_keyboardBindings, action => action.HotKeyVirtualKey == key && action.HotKeyModifiers == _sharedConsumedModifiers)) return false;
        _restoredReleases.Add(key);
        return true;
    }

    private static void MaskSystemMenu()
    {
        // 辅助键已经传给系统，补一对无操作键标记组合已被使用；不吞辅助键松开以免逻辑粘键。
        var input = new NativeMethods.INPUT { type = NativeMethods.INPUT_KEYBOARD };
        input.U.ki.wVk = 0xE8;
        NativeMethods.SendInput(1, ref input, Marshal.SizeOf<NativeMethods.INPUT>());
        input.U.ki.dwFlags = NativeMethods.KEYEVENTF_KEYUP;
        NativeMethods.SendInput(1, ref input, Marshal.SizeOf<NativeMethods.INPUT>());
    }

    private uint OnPowerSuspendResumeCallback(IntPtr context, uint type, IntPtr setting)
    {
        if (!_disposed && (type == NativeMethods.PBT_APMSUSPEND
            || type == NativeMethods.PBT_APMRESUMESUSPEND
            || type == NativeMethods.PBT_APMRESUMEAUTOMATIC))
        {
            MousePrefixNative.PostMessage(_pump.Handle, PowerSuspendResumeMessage, (nint)type, 0);
        }
        return 0;
    }

    private void ScheduleSystemRecoveryHookRefresh(string reason)
    {
        if (_testInputTag != 0 || _testKeyboardChain != null || _testMouseChain != null) return;
        long now = Environment.TickCount64;
        _resumeRefreshAt1 = now + 1800;
        _resumeRefreshAt2 = now + 5500;
        _resumeRefreshExpireAt = now + 30_000;
        _hookOrderHealStreak = 0;
        _lastHookOrderHealTick = 0;
        _pendingHookOrderHealReason = null;
        if (!_prefixTimer)
        {
            _prefixTimer = MousePrefixNative.SetTimer(_pump.Handle, 82, 100, 0) != 0;
        }
        AppLogger.Debug($"{reason}：已安排两段监听刷新（+1.8s / +5.5s）");
    }

    private void ResetStateForSystemTransition(bool reRegisterRawInput)
    {
        _gesture?.Cancel();
        _ownedAction = null;
        _gesture = null;
        _prefix.ForceResetForSystemTransition();
        _prefixHookFailed = false;
        ClearTransientKeyboardState();
        _yieldedToPeer = false;
        _peerClaimedPrefix = false;
        _prefixFromPeerRestore = false;
        _sharedReleases.Clear();
        _restoredReleases.Clear();
        _sharedConsumedKeys.Clear();
        _sharedConsumedModifiers = 0;
        _abandonedRestoreReleases.Clear();
        _keyboardOwnedKeys.Clear();
        _restoredKeyboardOwnedKeys.Clear();
        _peerRestoredKeys.Clear();
        _rawReleasedOwnedKeys.Clear();
        _rawReleasedSharedKeys.Clear();
        _passedPeerRestoredDowns.Clear();
        _menuMask = 0;
        _escapeOwned = false;
        _mouseYieldedToPeer = false;
        _mousePeerClaimedPrefix = false;
        _mousePrefixFromPeerRestore = false;
        _mouseSharedReleases.Clear();
        _mouseRestoredReleases.Clear();
        _sharedMouseStart.Clear();
        _sharedMouseMoved.Clear();
        _rawReleasedSharedMouseButtons.Clear();
        _sharedMouseConsumedButton = ActionMouseButton.None;
        _mousePrefixLostUpTicks = 0;
        ResetKeyboardPrefixTracking();
        _sharedKeyboard.ClearTransientState();
        _hookOrderHealStreak = 0;
        _lastHookOrderHealTick = 0;
        if (reRegisterRawInput && _testInputTag == 0 && _testKeyboardChain == null && _testMouseChain == null)
        {
            _sharedKeyboard.ForceReRegister();
            SyncHooks();
        }
    }

    private bool IsTrackedBindingKeyboardKey(ActionMouseKey key)
    {
        uint modBit = ActionKeyboardBinding.ModifierOf(key.VirtualKey);
        foreach (var binding in _bindings)
        {
            if (binding.MousePrefixKey.IsKeyboardKey && binding.MousePrefixKey.Matches(key))
                return true;
            if (modBit != 0 && (ActionMouseBinding.EffectiveModifiers(binding) & modBit) != 0)
                return true;
        }
        if (modBit != 0)
        {
            foreach (var kb in _keyboardBindings)
            {
                if ((kb.HotKeyModifiers & modBit) != 0)
                    return true;
            }
        }
        return false;
    }

    private void CheckKeyboardHookHealthOnRawKeyUp(ActionMouseKey mouseKey, bool seenByHook, bool wasPhysical)
    {
        if (_testInputTag != 0 || _testKeyboardChain != null || _testMouseChain != null) return;
        if (_keyboardHook == IntPtr.Zero || _recordingPaused || _ownCaptureActive || _prefix.Disabled) return;
        if (seenByHook || wasPhysical || _pendingHookOrderHealReason != null) return;
        long now = Environment.TickCount64;
        long ownEndedTick = Volatile.Read(ref _lastOwnCaptureEndedTick);
        if (ownEndedTick != 0 && now - ownEndedTick < 500) return;
        if (_sharedKeyboard.RegisteredAtTick != 0 && now - _sharedKeyboard.RegisteredAtTick < 300) return;
        IntPtr fg = NativeMethods.GetForegroundWindow();
        if (fg == IntPtr.Zero) return;
        NativeMethods.GetWindowThreadProcessId(fg, out uint fgPid);
        if (fgPid == 0 || fgPid == _processId || !MousePrefixNative.CanReplayProcess(fgPid)) return;

        long lastKbTick = Volatile.Read(ref _lastKeyboardHookTick);
        bool isTracked = IsTrackedBindingKeyboardKey(mouseKey);
        bool longSilent = lastKbTick != 0 && now - lastKbTick > 2500;
        if (!isTracked && !longSilent) return;

        if (_lastHookOrderHealTick != 0 && now - _lastHookOrderHealTick > 60_000)
            _hookOrderHealStreak = 0;
        if (_hookOrderHealStreak >= 3) return;
        long cooldownMs = _hookOrderHealStreak switch { 0 => 5000, 1 => 15_000, _ => 45_000 };
        if (_lastHookOrderHealTick != 0 && now - _lastHookOrderHealTick < cooldownMs) return;

        _pendingHookOrderHealReason = isTracked
            ? "检测到键盘引导/修饰键疑似被上游截断，自动恢复监听顺序"
            : "检测到键盘低级钩子长时间无回调，自动重建监听";
        MousePrefixNative.PostMessage(_pump.Handle, RefreshHooksMessage, 0, 0);
    }

    private void ClearTransientKeyboardState()
    {
        _physicalKeys.Clear();
        _physicalKeyDetails.Clear();
        _physicalKeyLastDownTick.Clear();
        _peerSwallowedModifiers.Clear();
        ClearAllPeerObservedPrefixes();
        ClearConsumedPeerRemapState();
        _typingRejectedKeys.Clear();
        _physicallyReleasedKeys.Clear();
        ClearAllDeferredPrefixTracking();
        _sharedKeyboard.Held.Clear();
        _sharedKeyboard.HeldKeys.Clear();
        _sharedKeyboard.HeldLastDownTick.Clear();
        _sharedKeyboard.SeenByHook.Clear();
    }

    private uint ReadOsModifiers()
    {
        bool Down(uint key) => IsAsyncKeyDown(key);
        return (Down(0x10) ? 4u : 0) | (Down(0x11) ? 2u : 0) | (Down(0x12) ? 1u : 0)
            | (Down(0x5B) || Down(0x5C) ? 8u : 0);
    }

    private uint ReadPeerHeldModifiers(Span<uint> peerVks, out int peerVkCount)
    {
        uint peerModifiers = 0;
        peerVkCount = 0;
        if (_peerSwallowedModifiers.Count != 0)
        {
            foreach (uint vk in _peerSwallowedModifiers)
            {
                if (_physicallyReleasedKeys.Contains(vk)) continue;
                uint bit = ActionKeyboardBinding.ModifierOf(vk) & ActionKeyboardBinding.NativeMask;
                if (bit == 0) continue;
                peerModifiers |= bit;
                if (peerVkCount < peerVks.Length) peerVks[peerVkCount++] = vk;
            }
        }
        if (_sharedKeyboard.Held.Count != 0)
        {
            foreach (uint vk in _sharedKeyboard.Held)
            {
                if (_physicallyReleasedKeys.Contains(vk)
                    || _sharedKeyboard.SeenByHook.Contains(vk)
                    || _physicalKeys.Contains(vk)
                    || _peerSwallowedModifiers.Contains(vk)) continue;
                uint bit = ActionKeyboardBinding.ModifierOf(vk) & ActionKeyboardBinding.NativeMask;
                if (bit == 0) continue;
                peerModifiers |= bit;
                if (peerVkCount < peerVks.Length) peerVks[peerVkCount++] = vk;
            }
        }
        return peerModifiers;
    }

    private uint ReadModifiers()
    {
        Span<uint> unused = stackalloc uint[8];
        return ReadOsModifiers() | ReadPeerHeldModifiers(unused, out _);
    }

    private void ApplyModifierConsumption(ActionDefinition action, uint osModifiers, ReadOnlySpan<uint> peerModifierVks)
    {
        uint actionModifiers = ActionMouseBinding.EffectiveModifiers(action);
        if (actionModifiers != 0 && peerModifierVks.Length != 0)
        {
            foreach (uint vk in peerModifierVks)
            {
                if ((ActionKeyboardBinding.ModifierOf(vk) & actionModifiers) != 0 && !IsAsyncKeyDown(vk))
                {
                    RememberSharedKeyConsumption(vk);
                    _peerConsumedHeldPrefixes.Add(vk);
                }
            }
        }
        uint osMenuMods = osModifiers & 9;
        _menuMask |= osMenuMods;
        if (osMenuMods != 0) MaskSystemMenu();
    }

    private void ObserveSharedMouseButton(ActionMouseButton button, bool up)
    {
        if (!up)
        {
            if (_sharedMouseConsumedButton == button && !_sharedKeyboard.MouseHeld.Contains(button))
                _sharedMouseConsumedButton = ActionMouseButton.None;
            if (!_sharedKeyboard.MouseHeld.Add(button)) return;
            if (MousePrefixNative.TryGetPhysicalCursorPos(out var pt)) _sharedMouseStart[button] = pt;
            else _sharedMouseStart.Remove(button);
            _sharedMouseMoved.Remove(button);
            _rawReleasedSharedMouseButtons.Remove(button);
            return;
        }
        _sharedKeyboard.MouseHeld.Remove(button);
        _sharedMouseStart.Remove(button);
        _sharedMouseMoved.Remove(button);
        if (_sharedMouseConsumedButton == button)
            _sharedMouseConsumedAt = Stopwatch.GetTimestamp();
        if (_mouseSharedReleases.Remove(button))
        {
            _rawReleasedSharedMouseButtons.Add(button);
        }
    }

    private void RememberSharedMouseConsumption(ActionMouseButton button)
    {
        _sharedMouseConsumedButton = button;
        _sharedMouseConsumedAt = Stopwatch.GetTimestamp();
    }

    private bool SuppressPeerMouseRestore(ActionMouseButton button, bool up)
    {
        if (up && _mouseRestoredReleases.Remove(button))
        {
            if (_mouseRestoredReleases.Count == 0 && !_sharedKeyboard.MouseHeld.Contains(_sharedMouseConsumedButton))
                _sharedMouseConsumedButton = ActionMouseButton.None;
            return true;
        }
        if (!up && !_mouseYieldedToPeer && _mousePeerClaimedPrefix && _prefix.NeedsHook
            && _prefix.Key.IsMouseButton && _prefix.Key.MouseButton == button)
        {
            _mouseRestoredReleases.Add(button);
            return true;
        }
        if (up || button != _sharedMouseConsumedButton) return false;
        if (Stopwatch.GetElapsedTime(_sharedMouseConsumedAt).TotalMilliseconds > 500
            && !_sharedKeyboard.MouseHeld.Contains(button))
            return false;
        _mouseRestoredReleases.Add(button);
        return true;
    }

    private bool TrySharedMouseCombination(ActionMouseButton button, Point point, uint modifiers,
        uint osModifiers, ReadOnlySpan<uint> peerModifierVks)
    {
        foreach (var action in _bindings)
        {
            if (action.MouseButton != button || !action.MousePrefixKey.IsMouseButton
                || ActionMouseBinding.EffectiveModifiers(action) != modifiers || !CanStart(action)) continue;
            var prefixButton = action.MousePrefixKey.MouseButton;
            bool heldInRaw = _sharedKeyboard.MouseHeld.Contains(prefixButton);
            bool rawAvailable = _sharedKeyboard.IsMouseRegistered;
            if (!heldInRaw && !(_testMouseChain == null && !rawAvailable)) continue;
            if (_sharedMouseMoved.Contains(prefixButton)) continue;
            if (_testMouseChain == null && (NativeMethods.GetAsyncKeyState((int)action.MousePrefixKey.VirtualKey) & 0x8000) == 0) continue;
            if (_sharedMouseStart.TryGetValue(prefixButton, out var startPt)
                && (Math.Abs(point.X - startPt.X) >= MousePrefixDragThresholdPx
                    || Math.Abs(point.Y - startPt.Y) >= MousePrefixDragThresholdPx)) continue;
            IntPtr foreground = NativeMethods.GetForegroundWindow();
            if (IsBlockedOwnForegroundWindow(foreground)) break;
            IntPtr hitWindow = NativeMethods.WindowFromPoint(new NativeMethods.POINT_INT { X = point.X, Y = point.Y });
            if (IsBlockedOwnWindow(hitWindow)) break;
            if (HasOtherButtonDown(button, prefixButton) || !EnsureGestureKeyboardHook()) break;
            _ownedAction = action;
            _gesture = new MouseActionGesture(point);
            RememberSharedMouseConsumption(prefixButton);
            ApplyModifierConsumption(action, osModifiers, peerModifierVks);
            if (action.MouseTrigger == ActionMouseTrigger.Drag) _dispatch(action, _gesture);
            return true;
        }
        return false;
    }

    private bool TryBeginMousePrefix(ActionMouseButton button, ActionMouseKey prefixKey, Point point,
        NativeMethods.INPUT input, bool fromPeerRestore, int code, IntPtr wParam, IntPtr lParam)
    {
        uint modifiers = ReadModifiers();
        if (!Array.Exists(_bindings, binding => binding.MousePrefixKey.IsMouseButton
            && binding.MousePrefixKey.MouseButton == button
            && ActionMouseBinding.EffectiveModifiers(binding) == modifiers
            && CanStart(binding))) return false;
        if (HasOtherButtonDown(button)) return false;
        if (IsBlockedOwnForegroundWindow(NativeMethods.GetForegroundWindow())) return false;
        if (IsBlockedOwnWindow(NativeMethods.WindowFromPoint(new NativeMethods.POINT_INT { X = point.X, Y = point.Y }))) return false;
        if (_testMouseChain == null)
        {
            if (MousePrefixNative.IsInMenuOrMoveSize()) return false;
            var context = MousePrefixNative.ReadMouseContext(point.X, point.Y);
            if (context == default || !MousePrefixNative.CanReplayProcess(context.ProcessId)) return false;
            _mousePrefixContext = context;
        }
        else
        {
            _mousePrefixContext = new MousePrefixNative.MouseContext(0x10001, 1234);
        }
        _mousePrefixStart = point;
        _mousePrefixLostUpTicks = 0;
        if (!_prefix.Begin(prefixKey, input)) return false;
        _prefixFromPeerRestore = false;
        _mousePrefixFromPeerRestore = fromPeerRestore;
        _mouseYieldedToPeer = false;
        if (fromPeerRestore)
        {
            _mousePeerClaimedPrefix = false;
        }
        else
        {
            nint peerNext = NextMouseHook(code, wParam, lParam);
            _mousePeerClaimedPrefix = peerNext != 0;
            if (_mousePeerClaimedPrefix) _mouseSharedReleases.Add(button);
        }
        return true;
    }

    private static bool HasOtherButtonDown(ActionMouseButton button, ActionMouseButton allowedPrefix = ActionMouseButton.None)
    {
        bool Down(int key) => (NativeMethods.GetAsyncKeyState(key) & 0x8000) != 0;
        return (button != ActionMouseButton.Left && allowedPrefix != ActionMouseButton.Left && Down(0x01))
            || (button != ActionMouseButton.Right && allowedPrefix != ActionMouseButton.Right && Down(0x02))
            || (button != ActionMouseButton.Middle && allowedPrefix != ActionMouseButton.Middle && Down(0x04))
            || (button != ActionMouseButton.X1 && allowedPrefix != ActionMouseButton.X1 && Down(0x05))
            || (button != ActionMouseButton.X2 && allowedPrefix != ActionMouseButton.X2 && Down(0x06));
    }

    internal static (ActionMouseButton Button, bool Down) DecodeButton(int message, uint data) => message switch
    {
        0x0201 => (ActionMouseButton.Left, true), 0x0202 => (ActionMouseButton.Left, false),
        0x0204 => (ActionMouseButton.Right, true), 0x0205 => (ActionMouseButton.Right, false),
        0x0207 => (ActionMouseButton.Middle, true), 0x0208 => (ActionMouseButton.Middle, false),
        0x020B => ((data >> 16) switch { 1 => ActionMouseButton.X1, 2 => ActionMouseButton.X2, _ => ActionMouseButton.None }, true),
        0x020C => ((data >> 16) switch { 1 => ActionMouseButton.X1, 2 => ActionMouseButton.X2, _ => ActionMouseButton.None }, false),
        _ => (ActionMouseButton.None, false),
    };

    internal IntPtr TestKeyboardHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (_testInputTag == 0) throw new InvalidOperationException("仅限探针测试模式调用");
        return _pump.InvokeOnPumpThread(() => _keyboardProc(code, wParam, lParam));
    }

    internal IntPtr TestMouseHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (_testInputTag == 0) throw new InvalidOperationException("仅限探针测试模式调用");
        return _pump.InvokeOnPumpThread(() => _mouseProc(code, wParam, lParam));
    }

    internal void TestObserveSharedKey(ActionMouseKey key, bool up)
    {
        if (_testInputTag == 0) throw new InvalidOperationException("仅限探针测试模式调用");
        _pump.InvokeOnPumpThread(() => { ObserveSharedKey(key, up); return true; });
    }

    internal void TestObserveSharedMouseButton(ActionMouseButton button, bool up)
    {
        if (_testInputTag == 0) throw new InvalidOperationException("仅限探针测试模式调用");
        _pump.InvokeOnPumpThread(() => { ObserveSharedMouseButton(button, up); return true; });
    }

    internal bool TestTickPrefixWatchdog()
    {
        if (_testInputTag == 0) throw new InvalidOperationException("仅限探针测试模式调用");
        return _pump.InvokeOnPumpThread(() => TryReleaseStaleKeyboardPrefix(checkFromMouseClick: false));
    }

    internal bool TestPrefixNeedsHook
    {
        get
        {
            if (_testInputTag == 0) throw new InvalidOperationException("仅限探针测试模式调用");
            return _pump.InvokeOnPumpThread(() => _prefix.NeedsHook);
        }
    }

    internal void TestSimulateSystemTransition(bool isResume)
    {
        if (_testInputTag == 0) throw new InvalidOperationException("仅限探针测试模式调用");
        _pump.InvokeOnPumpThread(() => { ResetStateForSystemTransition(reRegisterRawInput: isResume); return true; });
    }

    internal void TestSetRawHeldLastDownTick(uint vk, long tick)
    {
        if (_testInputTag == 0) throw new InvalidOperationException("仅限探针测试模式调用");
        _pump.InvokeOnPumpThread(() => { _sharedKeyboard.HeldLastDownTick[vk] = tick; return true; });
    }

    internal int TestRawHeldCount
    {
        get
        {
            if (_testInputTag == 0) throw new InvalidOperationException("仅限探针测试模式调用");
            return _pump.InvokeOnPumpThread(() => _sharedKeyboard.Held.Count);
        }
    }

    internal void TestSetYieldedToPeer(bool yielded)
    {
        if (_testInputTag == 0) throw new InvalidOperationException("仅限探针测试模式调用");
        _pump.InvokeOnPumpThread(() => { _yieldedToPeer = yielded; return true; });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _peerStartup?.Dispose();
        if (_powerNotifyHandle != IntPtr.Zero)
        {
            try { NativeMethods.PowerUnregisterSuspendResumeNotification(_powerNotifyHandle); } catch { }
            _powerNotifyHandle = IntPtr.Zero;
        }
        GC.KeepAlive(_powerNotifyDelegate);
        _pump.InvokeOnPumpThread(() =>
        {
            if (_sessionNotificationRegistered)
            {
                _sessionNotificationRegistered = false;
                try { NativeMethods.WTSUnRegisterSessionNotification(_pump.Handle); } catch { }
            }
            _gesture?.Cancel();
            DiscardOrReplayPendingPrefix();
            _prefix.Flush();
            _sharedKeyboard.Dispose();
            Unhook();
            return true;
        });
        _pump.Dispose();
    }
}
