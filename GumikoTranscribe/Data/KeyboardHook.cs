using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using static GumikoTranscribe.Data.KeyboardInput;

namespace GumikoTranscribe.Data;

/// <summary>
/// A WH_KEYBOARD_LL hook. RegisterHotKey can't be used for hold-to-talk because it never reports the release.
/// Windows skips a low-level hook whose thread is slow to answer, and after a few misses removes it without
/// a word. So the hook has a thread of its own that does nothing else, the callback only flips a flag and
/// queues the event, and the hook is put back now and then in case Windows did remove it.
/// The thread also listens to raw input, which reports every key even when the hook was skipped or the key
/// swallowed, so a release the hook never saw still ends the hold.
/// </summary>
public sealed class KeyboardHook : IKeyboardHook, IDisposable
{
    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;
    private const uint LlkhfInjected = 0x10;
    private const uint WmQuit = 0x0012;
    private const uint WmTimer = 0x0113;
    private const uint WmInput = 0x00FF;
    private const uint RidInput = 0x10000003;
    private const uint RidevInputSink = 0x100;
    private const ushort RawKeyUp = 1;
    private static readonly IntPtr MessageOnly = new(-3);

    /// <summary>How often the hook is put back. A removed hook can't be told from a quiet keyboard.</summary>
    private static readonly TimeSpan ReinstallEvery = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long the hook gets to report a release that raw input saw, before the hold is ended without it.
    /// Longer than the 300 ms Windows waits for a hook.
    /// </summary>
    private static readonly TimeSpan ReleaseGrace = TimeSpan.FromMilliseconds(500);

    private readonly LowLevelKeyboardProc _callback;
    private readonly IAppLog? _log;
    private readonly object _lock = new();

    // Raised in order on one thread, away from the hook's, so a slow listener never holds up a key.
    private readonly BlockingCollection<Action> _events = new();
    private Thread? _thread;
    private uint _threadId;
    private HotKey _combo = HotKey.Default;
    private bool _paused;
    private bool _held;

    // Raw input saw the held key go up and the hook hasn't yet.
    private bool _releasePending;
    private bool _catchEscape;

    // Esc went down while caught, so its release is kept from other apps too.
    private bool _escapeHeld;

    public KeyboardHook(IAppLog? log = null)
    {
        _log = log;

        // Kept in a field: a delegate passed to native code must outlive the hook.
        _callback = OnKey;
    }

    public event Action? Pressed;

    public event Action? Released;

    public event Action? EscapePressed;

    public void Install()
    {
        if (_thread is not null)
        {
            return;
        }

        var installed = new TaskCompletionSource<Win32Exception?>();
        var thread = new Thread(() => Run(installed))
        {
            IsBackground = true,
            Name = "Keyboard hook",

            // Ahead of everything else in the app, so a busy computer doesn't make it miss Windows' deadline.
            Priority = ThreadPriority.Highest,
        };
        thread.Start();

        if (installed.Task.GetAwaiter().GetResult() is { } error)
        {
            throw error;
        }

        _thread = thread;
        new Thread(RaiseEvents) { IsBackground = true, Name = "Hotkey events" }.Start();
    }

    public void SetCombo(HotKey combo) => LetGo(() => _combo = combo);

    public void CatchEscape(bool on)
    {
        lock (_lock)
        {
            _catchEscape = on;
        }
    }

    public void Pause() => LetGo(() => _paused = true);

    public void Resume()
    {
        lock (_lock)
        {
            _paused = false;
        }
    }

    public void Dispose()
    {
        if (_thread is { } thread)
        {
            _thread = null;

            // Ends the hook thread's message loop, which takes the hook out on its way.
            PostThreadMessage(_threadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
            thread.Join(TimeSpan.FromSeconds(1));
        }
    }

    /// <summary>The hook thread: installs the hook, then pumps the messages Windows delivers the keys with.</summary>
    private void Run(TaskCompletionSource<Win32Exception?> installed)
    {
        var hook = SetWindowsHookEx(WhKeyboardLl, _callback, GetModuleHandle(null), 0);

        if (hook == IntPtr.Zero)
        {
            installed.SetResult(new Win32Exception(Marshal.GetLastWin32Error(), "Could not install the keyboard hook."));
            return;
        }

        _threadId = GetCurrentThreadId();
        var timer = SetTimer(IntPtr.Zero, IntPtr.Zero, (uint)ReinstallEvery.TotalMilliseconds, IntPtr.Zero);
        var window = ListenToRawInput();
        var releaseTimer = IntPtr.Zero;
        installed.SetResult(null);

        while (GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
        {
            if (message.Id == WmInput)
            {
                if (SawRelease(message.LParam))
                {
                    // Not ended right away: the hook usually reports the same release a moment later.
                    StopTimer(ref releaseTimer);
                    releaseTimer = SetTimer(IntPtr.Zero, IntPtr.Zero, (uint)ReleaseGrace.TotalMilliseconds, IntPtr.Zero);
                }

                DefWindowProc(message.Window, message.Id, message.WParam, message.LParam);
            }
            else if (message.Id == WmTimer && message.WParam == releaseTimer)
            {
                StopTimer(ref releaseTimer);
                EndMissedRelease();
            }
            else if (message.Id == WmTimer && message.WParam == timer && !IsHolding())
            {
                hook = Reinstall(hook);
            }
        }

        KillTimer(IntPtr.Zero, timer);
        StopTimer(ref releaseTimer);
        UnhookWindowsHookEx(hook);

        if (window != IntPtr.Zero)
        {
            DestroyWindow(window);
        }
    }

    /// <summary>
    /// Asks for every key press as raw input, sent to a hidden window of this thread. Returns the window,
    /// or zero when it can't be set up: the hook works without it.
    /// </summary>
    private IntPtr ListenToRawInput()
    {
        var window = CreateWindowEx(0, "Static", null, 0, 0, 0, 0, 0, MessageOnly, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

        if (window == IntPtr.Zero)
        {
            _log?.Write("Raw keyboard input is not available: could not create its window");
            return IntPtr.Zero;
        }

        // Usage page 1, usage 6: keyboards. The sink flag delivers the keys while other apps have the focus.
        var keyboards = new RawInputDevice { UsagePage = 1, Usage = 6, Flags = RidevInputSink, Target = window };

        if (!RegisterRawInputDevices([keyboards], 1, (uint)Marshal.SizeOf<RawInputDevice>()))
        {
            _log?.Write("Raw keyboard input is not available: could not register for it");
        }

        return window;
    }

    /// <summary>True when the raw input is a real keyboard letting go of the held key.</summary>
    private bool SawRelease(IntPtr rawInput)
    {
        var size = (uint)Marshal.SizeOf<RawKeyboardInput>();

        if (GetRawInputData(rawInput, RidInput, out var input, ref size, (uint)Marshal.SizeOf<RawInputHeader>()) == uint.MaxValue)
        {
            return false;
        }

        // Injected keys have no device. The hook ignores them too.
        if (input.Header.Device == IntPtr.Zero || (input.Flags & RawKeyUp) == 0)
        {
            return false;
        }

        lock (_lock)
        {
            if (!_held || input.VirtualKey != _combo.VirtualKey)
            {
                return false;
            }

            _releasePending = true;

            return true;
        }
    }

    /// <summary>Ends a hold whose release raw input saw and the hook never reported.</summary>
    private void EndMissedRelease()
    {
        lock (_lock)
        {
            if (!_held || !_releasePending)
            {
                return;
            }

            _held = false;
            _releasePending = false;
        }

        _log?.Write("The hotkey's release was missed, so the hold was ended without it");
        Raise(Released);
    }

    private static void StopTimer(ref IntPtr timer)
    {
        if (timer != IntPtr.Zero)
        {
            KillTimer(IntPtr.Zero, timer);
            timer = IntPtr.Zero;
        }
    }

    /// <summary>
    /// Puts a new hook in before taking the old one out, so no key slips past. Keys only arrive while
    /// this thread pumps messages, so none can reach both.
    /// </summary>
    private IntPtr Reinstall(IntPtr hook)
    {
        var fresh = SetWindowsHookEx(WhKeyboardLl, _callback, GetModuleHandle(null), 0);

        if (fresh == IntPtr.Zero)
        {
            return hook;
        }

        UnhookWindowsHookEx(hook);

        return fresh;
    }

    private bool IsHolding()
    {
        lock (_lock)
        {
            return _held || _escapeHeld;
        }
    }

    private void RaiseEvents()
    {
        foreach (var handler in _events.GetConsumingEnumerable())
        {
            handler();
        }
    }

    /// <summary>Applies the change and, if the combo was held, reports it released so no recording is left running.</summary>
    private void LetGo(Action change)
    {
        bool wasHeld;

        lock (_lock)
        {
            wasHeld = _held;
            _held = false;
            change();
        }

        if (wasHeld)
        {
            Raise(Released);
        }
    }

    private IntPtr OnKey(int code, IntPtr message, IntPtr data)
    {
        if (code >= 0 && Handle((int)message, Marshal.PtrToStructure<KbdLlHookStruct>(data)))
        {
            // Swallow the key so the focused app doesn't also get it.
            return 1;
        }

        return CallNextHookEx(IntPtr.Zero, code, message, data);
    }

    private bool Handle(int message, KbdLlHookStruct key)
    {
        Action? raise = null;
        var swallow = false;
        var mask = false;

        var down = message is WmKeyDown or WmSysKeyDown;
        var up = message is WmKeyUp or WmSysKeyUp;

        lock (_lock)
        {
            // Injected keys include our own mask key and, later, the paste we send.
            if (_paused || (key.Flags & LlkhfInjected) != 0)
            {
                return false;
            }

            if (key.VkCode == VkEscape && key.VkCode != _combo.VirtualKey)
            {
                return HandleEscape(down, up);
            }

            if (key.VkCode != _combo.VirtualKey)
            {
                return false;
            }

            // The hook saw the key itself, so there is nothing for raw input to make up for.
            _releasePending = false;

            if (down && _held)
            {
                // Auto-repeat while held. Swallowed even when not consuming, so holding "<" to talk types one "<", not a row.
                swallow = true;
            }
            else if (down && CurrentModifiers() == _combo.Modifiers)
            {
                _held = true;
                swallow = _combo.Consume;

                // Only needed when the app saw Alt or Win go down without the key that followed.
                mask = _combo.Consume && (_combo.Modifiers & (HotKeyModifiers.Alt | HotKeyModifiers.Win)) != 0;
                raise = Pressed;
            }
            else if (up && _held)
            {
                _held = false;
                swallow = _combo.Consume;
                raise = Released;
            }
        }

        if (mask)
        {
            // Sent so that letting go of Alt or Win alone doesn't open a menu or Start.
            Press(VkUnassigned);
        }

        Raise(raise);

        return swallow;
    }

    /// <summary>Called under the lock. True to keep the key from other apps.</summary>
    private bool HandleEscape(bool down, bool up)
    {
        if (down && _catchEscape)
        {
            // Raised once per press, not for each auto-repeat.
            if (!_escapeHeld)
            {
                _escapeHeld = true;
                Raise(EscapePressed);
            }

            return true;
        }

        if (up && _escapeHeld)
        {
            _escapeHeld = false;

            return true;
        }

        return false;
    }

    private void Raise(Action? handler)
    {
        if (handler is not null)
        {
            _events.Add(handler);
        }
    }

    private static HotKeyModifiers CurrentModifiers()
    {
        var modifiers = HotKeyModifiers.None;

        if (IsDown(VkControl))
        {
            modifiers |= HotKeyModifiers.Ctrl;
        }

        if (IsDown(VkMenu))
        {
            modifiers |= HotKeyModifiers.Alt;
        }

        if (IsDown(VkShift))
        {
            modifiers |= HotKeyModifiers.Shift;
        }

        if (IsDown(VkLWin) || IsDown(VkRWin))
        {
            modifiers |= HotKeyModifiers.Win;
        }

        return modifiers;
    }

    private delegate IntPtr LowLevelKeyboardProc(int code, IntPtr message, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public int VkCode;
        public int ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputDevice
    {
        public ushort UsagePage;
        public ushort Usage;
        public uint Flags;
        public IntPtr Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputHeader
    {
        public uint Type;
        public uint Size;
        public IntPtr Device;
        public IntPtr WParam;
    }

    /// <summary>A RAWINPUT holding a keyboard event.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct RawKeyboardInput
    {
        public RawInputHeader Header;
        public ushort MakeCode;
        public ushort Flags;
        public ushort Reserved;
        public ushort VirtualKey;
        public uint Message;
        public uint ExtraInformation;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public IntPtr Window;
        public uint Id;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int X;
        public int Y;
        public uint Private;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int hookId, LowLevelKeyboardProc callback, IntPtr module, uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern int GetMessage(out Message message, IntPtr window, uint first, uint last);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint threadId, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr SetTimer(IntPtr window, IntPtr id, uint milliseconds, IntPtr callback);

    [DllImport("user32.dll")]
    private static extern bool KillTimer(IntPtr window, IntPtr id);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(
        uint exStyle, string className, string? name, uint style, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool RegisterRawInputDevices(RawInputDevice[] devices, uint count, uint size);

    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(IntPtr rawInput, uint command, out RawKeyboardInput data, ref uint size, uint headerSize);
}
