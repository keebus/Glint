using System.Runtime.InteropServices;

namespace Glint.Services;

internal interface IHotkeyListener : IDisposable
{
    event Action? Pressed;
    event Action? EscapePressed;
    bool ComputerUseArmed { get; set; }
    bool Registered { get; }
    void Start();
}

// Carbon routes registered hotkeys through Avalonia's existing macOS event loop.
internal sealed class MacHotkeyListener : IHotkeyListener
{
    private const string Carbon = "/System/Library/Frameworks/Carbon.framework/Carbon";
    private const uint KeyboardEventClass = 0x6B657962; // 'keyb'
    private const uint HotkeyPressed = 6;

    private EventHandler? _callback;
    private MacComputerUse.EscapeCallback? _escapeCallback;
    private IntPtr _handler;
    private IntPtr _hotkey;
    private bool _armed;

    public event Action? Pressed;
    public event Action? EscapePressed;
    public bool ComputerUseArmed
    {
        get => _armed;
        set
        {
            _armed = value;
            if (!value) return;
            _escapeCallback ??= () => EscapePressed?.Invoke();
            MacComputerUse.GlintArmEscape(_escapeCallback);
        }
    }
    public bool Registered => _hotkey != IntPtr.Zero;

    public void Start()
    {
        var target = GetApplicationEventTarget();
        _callback = (_, _, _) => { Pressed?.Invoke(); return 0; };
        var type = new EventType(KeyboardEventClass, HotkeyPressed);
        if (InstallEventHandler(target, _callback, 1, in type, IntPtr.Zero, out _handler) != 0)
            return;

        const uint keyG = 5;
        // Cmd+Ctrl+Shift+G (Carbon modifier bits: cmd 1<<20, ctrl 1<<12, shift 1<<9).
        const uint cmdControlShift = (1 << 20) | (1 << 12) | (1 << 9);
        if (RegisterEventHotKey(keyG, cmdControlShift, new EventType(0x474C4E54, 1), target, 0, out _hotkey) != 0)
            Dispose();
    }

    public void Dispose()
    {
        if (_hotkey != IntPtr.Zero) UnregisterEventHotKey(_hotkey);
        if (_handler != IntPtr.Zero) RemoveEventHandler(_handler);
        _hotkey = _handler = IntPtr.Zero;
        _callback = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct EventType(uint fourCC, uint number)
    {
        public readonly uint FourCC = fourCC;
        public readonly uint Number = number;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int EventHandler(IntPtr next, IntPtr evt, IntPtr data);

    [DllImport(Carbon)]
    private static extern IntPtr GetApplicationEventTarget();

    [DllImport(Carbon)]
    private static extern int InstallEventHandler(IntPtr target, EventHandler callback, uint count,
        in EventType type, IntPtr data, out IntPtr handler);

    [DllImport(Carbon)]
    private static extern int RegisterEventHotKey(uint key, uint modifiers, EventType id, IntPtr target,
        uint options, out IntPtr hotkey);

    [DllImport(Carbon)]
    private static extern int UnregisterEventHotKey(IntPtr hotkey);

    [DllImport(Carbon)]
    private static extern int RemoveEventHandler(IntPtr handler);
}
