using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using VoiceInput.Windows.Hotkeys;

namespace VoiceInput.App;

internal sealed class GlobalHotkeyRegistration : IDisposable
{
    private const int HotkeyMessage = 0x0312;
    private const int LowLevelKeyboardHook = 13;
    private const int KeyDownMessage = 0x0100;
    private const int KeyUpMessage = 0x0101;
    private const int SystemKeyDownMessage = 0x0104;
    private const int SystemKeyUpMessage = 0x0105;
    private const uint QuitMessage = 0x0012;
    private const uint ReconcileHookMessage = 0x8001;
    private const uint ReinstallHookMessage = 0x8002;
    private const uint ModifierShift = 0x0004;
    private const uint ModifierControl = 0x0002;
    private const uint ModifierNoRepeat = 0x4000;
    private const uint VirtualKeySpace = 0x20;
    private const uint VirtualKeyK = 0x4B;
    private const int VirtualKeyEscape = 0x1B;
    private const uint InputKeyboard = 1;
    private const uint KeyEventKeyUp = 0x0002;
    private static readonly nint MessageOnlyWindow = new(-3);

    private readonly HwndSource source;
    private readonly LowLevelKeyboardProcedure hookProcedure;
    private readonly EscapeCancellationPolicy cancellationPolicy;
    private readonly DictationKeyPolicy dictationKeyPolicy;
    private readonly HotkeyAvailability availability;
    private readonly ManualResetEventSlim hookThreadReady = new(false);
    private readonly Thread hookThread;

    private uint hookThreadId;
    private nint keyboardHook;
    private bool dictationKeyEnabled;
    private bool cancellationActive;
    private int hookInstallError;
    private bool disposed;

    public GlobalHotkeyRegistration(Func<bool> canCancel, bool interceptDictationKey = true)
    {
        cancellationPolicy = new EscapeCancellationPolicy(canCancel);
        dictationKeyPolicy = new DictationKeyPolicy(
            IsKeyDownNow,
            static () => Stopwatch.GetElapsedTime(0),
            enabled: interceptDictationKey);
        dictationKeyEnabled = interceptDictationKey;
        hookProcedure = HookProcedure;

        var parameters = new HwndSourceParameters("VoiceInput.GlobalHotkey")
        {
            ParentWindow = MessageOnlyWindow,
            Width = 0,
            Height = 0,
            WindowStyle = 0,
        };

        source = new HwndSource(parameters);
        source.AddHook(WindowProcedure);

        // A hotkey taken by another program is reported, not fatal: the other one and the tray keep working.
        availability = HotkeyAvailability.RegisterAll(
            id => id switch
            {
                HotkeyAvailability.HoldHotkeyId => NativeMethods.RegisterHotKey(
                    source.Handle, id, ModifierControl | ModifierShift | ModifierNoRepeat, VirtualKeySpace),
                HotkeyAvailability.ToggleHotkeyId => NativeMethods.RegisterHotKey(
                    source.Handle, id, ModifierControl | ModifierShift | ModifierNoRepeat, VirtualKeyK),
                _ => throw new ArgumentOutOfRangeException(nameof(id)),
            },
            Marshal.GetLastWin32Error);

        // Dedicated message-pump thread for WH_KEYBOARD_LL: UI stalls or clipboard retries on the WPF thread
        // must never trigger Windows' LowLevelHooksTimeout and silently drop our hook.
        hookThread = new Thread(RunHookThread)
        {
            IsBackground = true,
            Name = "VoiceInput.KeyboardHook",
            Priority = ThreadPriority.AboveNormal,
        };
        hookThread.Start();
        hookThreadReady.Wait(TimeSpan.FromSeconds(2));

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
    }

    public event EventHandler? Activated;

    public event EventHandler? ToggleActivated;

    public event EventHandler? CancellationRequested;

    public bool HoldHotkeyAvailable => availability.HoldHotkeyAvailable;

    public bool ToggleHotkeyAvailable => availability.ToggleHotkeyAvailable;

    public int HoldHotkeyError => availability.HoldHotkeyError;

    public int ToggleHotkeyError => availability.ToggleHotkeyError;

    public bool DictationKeyHookAvailable => Volatile.Read(ref hookInstallError) == 0;

    public string? GetConflictMessage()
    {
        var baseMessage = availability.CreateConflictMessage();
        var hookError = Volatile.Read(ref hookInstallError);
        if (!Volatile.Read(ref dictationKeyEnabled) || hookError == 0)
        {
            return baseMessage;
        }

        const string hookWarning = "Не удалось включить перехват клавиши диктовки (Win + H).";
        return string.IsNullOrWhiteSpace(baseMessage) ? hookWarning : $"{baseMessage} {hookWarning}";
    }

    public void SetDictationKeyInterception(bool enabled)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        Volatile.Write(ref dictationKeyEnabled, enabled);
        dictationKeyPolicy.Enabled = enabled;
        PostHookThread(ReconcileHookMessage);
    }

    public void EnableCancellation()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationPolicy.BeginSession();
        Volatile.Write(ref cancellationActive, true);
        PostHookThread(ReconcileHookMessage);
    }

    public void DisableCancellation()
    {
        cancellationPolicy.EndSession();
        Volatile.Write(ref cancellationActive, false);
        PostHookThread(ReconcileHookMessage);
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        cancellationPolicy.EndSession();
        Volatile.Write(ref cancellationActive, false);
        Volatile.Write(ref dictationKeyEnabled, false);
        dictationKeyPolicy.Enabled = false;

        var threadId = Volatile.Read(ref hookThreadId);
        if (threadId != 0)
        {
            NativeMethods.PostThreadMessage(threadId, QuitMessage, nint.Zero, nint.Zero);
            hookThread.Join(TimeSpan.FromMilliseconds(500));
        }

        hookThreadReady.Dispose();

        if (availability.ToggleHotkeyAvailable)
        {
            NativeMethods.UnregisterHotKey(source.Handle, HotkeyAvailability.ToggleHotkeyId);
        }

        if (availability.HoldHotkeyAvailable)
        {
            NativeMethods.UnregisterHotKey(source.Handle, HotkeyAvailability.HoldHotkeyId);
        }

        source.RemoveHook(WindowProcedure);
        source.Dispose();
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (!disposed && e.Mode == PowerModes.Resume)
        {
            dictationKeyPolicy.Reset();
            PostHookThread(ReinstallHookMessage);
        }
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (!disposed && e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect)
        {
            dictationKeyPolicy.Reset();
            PostHookThread(ReinstallHookMessage);
        }
    }

    private void RunHookThread()
    {
        // Force creation of the thread message queue and install the hook (if enabled) before signalling readiness.
        _ = NativeMethods.PeekMessage(out _, nint.Zero, 0, 0, 0);
        Volatile.Write(ref hookThreadId, NativeMethods.GetCurrentThreadId());
        ReconcileHookOnThread(forceReinstall: false);
        hookThreadReady.Set();

        while (NativeMethods.GetMessage(out var message, nint.Zero, 0, 0) > 0)
        {
            if (message.Message == ReconcileHookMessage)
            {
                ReconcileHookOnThread(forceReinstall: false);
            }
            else if (message.Message == ReinstallHookMessage)
            {
                ReconcileHookOnThread(forceReinstall: true);
            }
            else
            {
                NativeMethods.TranslateMessage(ref message);
                NativeMethods.DispatchMessage(ref message);
            }
        }

        UninstallHookOnThread();
    }

    private void ReconcileHookOnThread(bool forceReinstall)
    {
        var wantHook = !disposed && (Volatile.Read(ref dictationKeyEnabled) || Volatile.Read(ref cancellationActive));
        if (forceReinstall && keyboardHook != nint.Zero)
        {
            UninstallHookOnThread();
        }

        if (wantHook)
        {
            if (keyboardHook == nint.Zero)
            {
                keyboardHook = NativeMethods.SetWindowsHookEx(
                    LowLevelKeyboardHook,
                    hookProcedure,
                    nint.Zero,
                    0);
                Volatile.Write(ref hookInstallError, keyboardHook == nint.Zero ? Marshal.GetLastWin32Error() : 0);
            }
        }
        else if (keyboardHook != nint.Zero)
        {
            UninstallHookOnThread();
            Volatile.Write(ref hookInstallError, 0);
        }
    }

    private void UninstallHookOnThread()
    {
        if (keyboardHook == nint.Zero)
        {
            return;
        }

        NativeMethods.UnhookWindowsHookEx(keyboardHook);
        keyboardHook = nint.Zero;
    }

    private void PostHookThread(uint message)
    {
        var threadId = Volatile.Read(ref hookThreadId);
        if (threadId != 0)
        {
            NativeMethods.PostThreadMessage(threadId, message, nint.Zero, nint.Zero);
        }
    }

    private nint WindowProcedure(
        nint windowHandle,
        int message,
        nint wordParameter,
        nint longParameter,
        ref bool handled)
    {
        if (message == HotkeyMessage && wordParameter == HotkeyAvailability.HoldHotkeyId)
        {
            handled = true;
            Activated?.Invoke(this, EventArgs.Empty);
        }
        else if (message == HotkeyMessage && wordParameter == HotkeyAvailability.ToggleHotkeyId)
        {
            handled = true;
            ToggleActivated?.Invoke(this, EventArgs.Empty);
        }

        return nint.Zero;
    }

    // Runs on the dedicated hook thread: answer in microseconds, post any work to the WPF dispatcher.
    private nint HookProcedure(int code, nint wordParameter, nint longParameter)
    {
        if (code >= 0)
        {
            var message = (int)wordParameter;
            var isKeyDown = message is KeyDownMessage or SystemKeyDownMessage;
            var isKeyUp = message is KeyUpMessage or SystemKeyUpMessage;

            if (isKeyDown || isKeyUp)
            {
                var info = Marshal.PtrToStructure<KeyboardHookStruct>(longParameter);
                var virtualKey = (int)info.VirtualKeyCode;

                if (info.ExtraInfo == DictationKeyPolicy.MaskKeyExtraInfo)
                {
                    return NativeMethods.CallNextHookEx(keyboardHook, code, wordParameter, longParameter);
                }

                if (isKeyDown && virtualKey == VirtualKeyEscape && Volatile.Read(ref cancellationActive))
                {
                    var cancelDecision = cancellationPolicy.Decide();
                    if (cancelDecision.Kind != EscapeDecisionKind.PassThrough)
                    {
                        if (cancelDecision.Kind == EscapeDecisionKind.QueueCancellation)
                        {
                            QueueCancellation(cancelDecision.Generation);
                        }

                        return 1;
                    }
                }

                var dictationDecision = dictationKeyPolicy.HandleKeyEvent(virtualKey, isKeyDown, info.ExtraInfo);
                if (dictationDecision != DictationKeyDecision.PassThrough)
                {
                    if (dictationDecision == DictationKeyDecision.SwallowAndTriggerWithMask)
                    {
                        SendStartMenuMaskKey();
                        QueueDictationToggle();
                    }

                    return 1;
                }
            }
        }

        return NativeMethods.CallNextHookEx(keyboardHook, code, wordParameter, longParameter);
    }

    private static bool IsKeyDownNow(int virtualKey) =>
        (NativeMethods.GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    // Telling Windows shell that a harmless unassigned key ran during the Win chord stops the Start Menu
    // from popping up when Win is released after swallowing H.
    private static void SendStartMenuMaskKey()
    {
        var inputs = new[]
        {
            new Input
            {
                Type = InputKeyboard,
                Union = new InputUnion
                {
                    Keyboard = new KeyboardInput
                    {
                        VirtualKey = DictationKeyPolicy.MaskVirtualKey,
                        Flags = 0,
                        ExtraInfo = DictationKeyPolicy.MaskKeyExtraInfo,
                    },
                },
            },
            new Input
            {
                Type = InputKeyboard,
                Union = new InputUnion
                {
                    Keyboard = new KeyboardInput
                    {
                        VirtualKey = DictationKeyPolicy.MaskVirtualKey,
                        Flags = KeyEventKeyUp,
                        ExtraInfo = DictationKeyPolicy.MaskKeyExtraInfo,
                    },
                },
            },
        };

        _ = NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
    }

    private void QueueDictationToggle()
    {
        var dispatcher = source.Dispatcher;
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            return;
        }

        try
        {
            dispatcher
                .BeginInvoke(
                    DispatcherPriority.Send,
                    () =>
                    {
                        if (!disposed)
                        {
                            ToggleActivated?.Invoke(this, EventArgs.Empty);
                        }
                    })
                .Task.ContinueWith(
                    static completed => completed.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void QueueCancellation(long generation)
    {
        var dispatcher = source.Dispatcher;
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            return;
        }

        try
        {
            dispatcher
                .BeginInvoke(
                    DispatcherPriority.Send,
                    () =>
                    {
                        if (cancellationPolicy.TryConsumeQueuedCancellation(generation))
                        {
                            CancellationRequested?.Invoke(this, EventArgs.Empty);
                        }
                    })
                .Task.ContinueWith(
                    static completed => completed.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
        }
        catch (InvalidOperationException)
        {
            // The dispatcher shut down between the check and the call.
        }
    }

    private delegate nint LowLevelKeyboardProcedure(int code, nint wordParameter, nint longParameter);

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardHookStruct
    {
        public uint VirtualKeyCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public nint WindowHandle;
        public uint Message;
        public nuint WordParameter;
        public nint LongParameter;
        public uint Time;
        public NativePoint Point;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public MouseInput Mouse;

        [FieldOffset(0)]
        public KeyboardInput Keyboard;

        [FieldOffset(0)]
        public HardwareInput Hardware;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HardwareInput
    {
        public uint Message;
        public ushort ParameterLow;
        public ushort ParameterHigh;
    }

    private static class NativeMethods
    {
        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool RegisterHotKey(
            nint windowHandle,
            int id,
            uint modifiers,
            uint virtualKey);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UnregisterHotKey(nint windowHandle, int id);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern nint SetWindowsHookEx(
            int hookId,
            LowLevelKeyboardProcedure procedure,
            nint moduleHandle,
            uint threadId);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UnhookWindowsHookEx(nint hookHandle);

        [DllImport("user32.dll")]
        public static extern nint CallNextHookEx(
            nint hookHandle,
            int code,
            nint wordParameter,
            nint longParameter);

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int virtualKey);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint SendInput(
            uint inputCount,
            [In] Input[] inputs,
            int inputSize);

        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PostThreadMessage(uint threadId, uint message, nint wordParameter, nint longParameter);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PeekMessage(out NativeMessage message, nint windowHandle, uint minFilter, uint maxFilter, uint removeMessage);

        [DllImport("user32.dll")]
        public static extern int GetMessage(out NativeMessage message, nint windowHandle, uint minFilter, uint maxFilter);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool TranslateMessage(ref NativeMessage message);

        [DllImport("user32.dll")]
        public static extern nint DispatchMessage(ref NativeMessage message);
    }
}
