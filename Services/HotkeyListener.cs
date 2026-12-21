using System.Runtime.InteropServices;

namespace Glint.Services;

/// <summary>
/// Registers a global hotkey (Ctrl+Alt+Shift+G) on a dedicated thread using a
/// message-only window, and hosts a low-level keyboard hook on the same
/// thread for the computer-use Esc interrupt. Fires <see cref="Pressed"/> /
/// <see cref="EscapePressed"/> on the listener thread; callers should marshal
/// to the UI thread themselves.
/// </summary>
public sealed class HotkeyListener : IHotkeyListener
{
    private const int HotkeyId = 0x97;
    private const string ClassName = "GlintHotkeyWindow";
    private static readonly IntPtr HWND_MESSAGE = new(-3);

    private readonly ManualResetEventSlim _registered = new(false);
    private Thread? _thread;
    private volatile int _threadId; // listener thread id (set by Run); 0 until started
    private IntPtr _hwnd;
    private volatile bool _stopped;
    private bool _computerUseArmed; // accessed only via Volatile.Read/Write below

    // Root reference so the delegate is not collected by the GC.
    private NativeMethods.WndProcDelegate? _wndProcRef;
    private NativeMethods.LowLevelKeyboardProc? _hookProcRef;
    private IntPtr _hook;

    public event Action? Pressed;

    /// <summary>
    /// Raised when a real-keyboard Esc arrives while <see cref="ComputerUseArmed"/>
    /// (the key is swallowed — Esc is Glint's interrupt then). Raised on the
    /// listener thread; callers marshal to the UI thread themselves.
    /// </summary>
    public event Action? EscapePressed;

    /// <summary>
    /// True while Glint is in computer use: a non-injected Esc press then
    /// interrupts (fires <see cref="EscapePressed"/>). Written by the UI
    /// thread, read by the hook callback on the listener thread.
    /// </summary>
    public bool ComputerUseArmed
    {
        get => Volatile.Read(ref _computerUseArmed);
        set => Volatile.Write(ref _computerUseArmed, value);
    }

    /// <summary>True when RegisterHotKey succeeded.</summary>
    public bool Registered { get; private set; }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "Glint.Hotkey" };
        _thread.Start();
        _registered.Wait(TimeSpan.FromSeconds(3));
    }

    private void Run()
    {
        _threadId = (int)NativeMethods.GetCurrentThreadId();
        var hInstance = NativeMethods.GetModuleHandle(null);

        // Esc interrupt for computer use: a low-level keyboard hook. It only
        // needs this thread to pump messages — installed before anything else
        // so it survives a hotkey-registration conflict, and removed when the
        // loop below exits (unhook must happen on the installing thread).
        _hookProcRef = KeyboardHook;
        _hook = NativeMethods.SetWindowsHookExW(
            NativeMethods.WH_KEYBOARD_LL, _hookProcRef, hInstance, 0);

        var wc = new NativeMethods.WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEX>(),
            lpfnWndProc = _wndProcRef = WndProc,
            hInstance = hInstance,
            lpszClassName = ClassName,
        };
        NativeMethods.RegisterClassExW(ref wc);

        _hwnd = NativeMethods.CreateWindowExW(
            0, ClassName, "", 0, 0, 0, 0, 0,
            HWND_MESSAGE, IntPtr.Zero, hInstance, IntPtr.Zero);

        if (_hwnd != IntPtr.Zero)
            Registered = NativeMethods.RegisterHotKey(
                _hwnd, HotkeyId,
                NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_SHIFT | NativeMethods.MOD_NOREPEAT,
                NativeMethods.VK_G);

        _registered.Set();

        while (!_stopped)
        {
            if (NativeMethods.GetMessageW(out var msg, IntPtr.Zero, 0, 0) <= 0)
                break;

            if (msg.message == NativeMethods.WM_HOTKEY && msg.wParam.ToInt32() == HotkeyId)
                Pressed?.Invoke();
            else if (msg.message == NativeMethods.WM_QUIT_APP)
                break;
            else
            {
                NativeMethods.TranslateMessage(ref msg);
                NativeMethods.DispatchMessageW(ref msg);
            }
        }

        // Cleanup happens on the owning thread (unregister/destroy must run
        // where the window lives), whether the loop ended via WM_QUIT_APP or
        // an error — and whether or not the window was ever created.
        if (_hook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
        if (_hwnd != IntPtr.Zero)
        {
            NativeMethods.UnregisterHotKey(_hwnd, HotkeyId);
            NativeMethods.DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
    }

    private static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        => NativeMethods.DefWindowProcW(hWnd, msg, wParam, lParam);

    // WH_KEYBOARD_LL runs on this thread whenever it pumps messages. The
    // injected-input filter is what makes the interrupt "the user, from the
    // keyboard": keys the agent injects with the computer tool (Esc included)
    // carry LLKHF_INJECTED and pass straight through to the app being driven,
    // so the agent can still press Esc there without shutting Glint down.
    private IntPtr KeyboardHook(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode == NativeMethods.HC_ACTION && ComputerUseArmed &&
            wParam.ToInt32() == NativeMethods.WM_KEYDOWN)
        {
            var info = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
            if (info.vkCode == NativeMethods.VK_ESCAPE &&
                (info.flags & (NativeMethods.LLKHF_INJECTED | NativeMethods.LLKHF_LOWER_IL_INJECTED)) == 0)
            {
                EscapePressed?.Invoke();
                return (IntPtr)1; // swallow: while armed, Esc is Glint's stop button
            }
        }
        return NativeMethods.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        _stopped = true;
        // WM_QUIT via the thread queue: this works even when the message window
        // could not be created (the thread still pumps messages for the
        // keyboard hook), and the listener thread does its own unhook/destroy.
        int tid = _threadId;
        if (tid != 0)
            NativeMethods.PostThreadMessage((uint)tid, NativeMethods.WM_QUIT_APP, IntPtr.Zero, IntPtr.Zero);
        try { _thread?.Join(1000); } catch { /* best effort */ }
    }
}
