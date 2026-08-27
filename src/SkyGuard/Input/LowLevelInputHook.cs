using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using SkyGuard.Native;

namespace SkyGuard.Input;

public readonly record struct KeyEvent(int VirtualKey, bool IsDown);

/// <summary>
/// Global keyboard and mouse hooks that keep working while the game holds focus.
///
/// Mouse buttons are reported as their virtual-key codes (VK_MBUTTON, VK_XBUTTON1, VK_XBUTTON2),
/// so everything downstream — binding, matching, and the GetAsyncKeyState dead-man poll — treats a
/// side button exactly like a key. Only the middle and side buttons are reported: binding left or
/// right click would make the machine unusable, so they are never offered.
///
/// Two rules govern the design:
///
/// 1. <b>The callbacks must return almost immediately.</b> Windows silently evicts a hook whose
///    callback exceeds LowLevelHooksTimeout (300 ms by default) eleven times. So the callbacks only
///    push onto a queue — no locks, no allocation, no P/Invoke beyond CallNextHookEx. All real
///    work happens on the dispatch thread. This matters more for the mouse hook than the keyboard
///    one: it sees every single mouse move.
///
/// 2. <b>Eviction is silent, so assume it happens.</b> Both hooks are reinstalled periodically,
///    which is cheap and idempotent, and self-heals both the timeout eviction and a UIPI blackout.
///
/// Nothing is suppressed. The defaults are unbound in the game, so passing them through costs
/// nothing and keeps this class out of the business of deciding what the game may see.
/// </summary>
public sealed class LowLevelInputHook : IDisposable
{
    private static readonly TimeSpan ReinstallInterval = TimeSpan.FromSeconds(30);

    /// <summary>Mouse buttons that may be bound. Left and right are deliberately absent.</summary>
    public static readonly IReadOnlyList<int> BindableMouseButtons = new[]
    {
        NativeMethods.VK_MBUTTON,
        NativeMethods.VK_XBUTTON1,
        NativeMethods.VK_XBUTTON2,
    };

    public static bool IsMouseButton(int vk) =>
        vk == NativeMethods.VK_MBUTTON || vk == NativeMethods.VK_XBUTTON1 || vk == NativeMethods.VK_XBUTTON2;

    // Must stay referenced for the lifetime of the hooks: if a delegate is collected, the next
    // input event calls into freed memory and takes the process down.
    private readonly NativeMethods.HookProc _keyboardCallback;
    private readonly NativeMethods.HookProc _mouseCallback;

    private readonly ConcurrentQueue<KeyEvent> _queue = new();
    private readonly AutoResetEvent _pump = new(false);
    private readonly ManualResetEvent _shutdown = new(false);
    private readonly HashSet<int> _physicallyDown = new();
    private readonly Thread _hookThread;
    private readonly Thread _dispatchThread;

    private IntPtr _keyboardHook = IntPtr.Zero;
    private IntPtr _mouseHook = IntPtr.Zero;
    private uint _hookThreadId;
    private volatile bool _disposed;

    /// <summary>Raised on the dispatch thread, never on a hook thread.</summary>
    public event Action<KeyEvent>? KeyChanged;

    public event Action<string>? Log;

    /// <summary>Set while an effect is running to avoid reinstalling the hooks mid-effect.</summary>
    public volatile bool DeferReinstall;

    public bool IsInstalled => _keyboardHook != IntPtr.Zero;

    /// <summary>False when the mouse hook could not be installed; side buttons will not work.</summary>
    public bool IsMouseHookInstalled => _mouseHook != IntPtr.Zero;

    public LowLevelInputHook()
    {
        _keyboardCallback = KeyboardCallback;
        _mouseCallback = MouseCallback;

        _hookThread = new Thread(HookThreadMain)
        {
            IsBackground = true,
            Name = "SkyGuard.Hook",
            Priority = ThreadPriority.Highest,
        };
        _dispatchThread = new Thread(DispatchLoop)
        {
            IsBackground = true,
            Name = "SkyGuard.HookDispatch",
        };
        _hookThread.SetApartmentState(ApartmentState.STA);
        _hookThread.Start();
        _dispatchThread.Start();
    }

    private IntPtr KeyboardCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode == NativeMethods.HC_ACTION)
        {
            int msg = (int)wParam;
            bool isDown = msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN;
            bool isUp = msg == NativeMethods.WM_KEYUP || msg == NativeMethods.WM_SYSKEYUP;
            if (isDown || isUp)
            {
                // vkCode is the first DWORD of KBDLLHOOKSTRUCT. Reading it directly avoids the
                // reflection-based marshalling and the allocation that PtrToStructure<T> performs
                // on every single keystroke — this callback runs inside LowLevelHooksTimeout, and
                // exceeding it eleven times gets the hook silently evicted.
                int vk = Marshal.ReadInt32(lParam);
                _queue.Enqueue(new KeyEvent(vk, isDown));
                _pump.Set();
            }
        }
        return NativeMethods.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private IntPtr MouseCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        // This runs for every mouse move, so the uninteresting path must be as close to free as
        // possible: one comparison against the message id and nothing else.
        if (nCode == NativeMethods.HC_ACTION)
        {
            int msg = (int)wParam;
            switch (msg)
            {
                case NativeMethods.WM_XBUTTONDOWN:
                case NativeMethods.WM_XBUTTONUP:
                {
                    // The button index lives in the high word of mouseData.
                    int mouseData = Marshal.ReadInt32(lParam, NativeMethods.MSLLHOOKSTRUCT_MouseDataOffset);
                    int which = (mouseData >> 16) & 0xFFFF;
                    int vk = which == NativeMethods.XBUTTON2
                        ? NativeMethods.VK_XBUTTON2
                        : NativeMethods.VK_XBUTTON1;
                    _queue.Enqueue(new KeyEvent(vk, msg == NativeMethods.WM_XBUTTONDOWN));
                    _pump.Set();
                    break;
                }
                case NativeMethods.WM_MBUTTONDOWN:
                case NativeMethods.WM_MBUTTONUP:
                    _queue.Enqueue(new KeyEvent(NativeMethods.VK_MBUTTON, msg == NativeMethods.WM_MBUTTONDOWN));
                    _pump.Set();
                    break;
            }
        }
        return NativeMethods.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private void HookThreadMain()
    {
        _hookThreadId = NativeMethods.GetCurrentThreadId();
        Install();

        var lastReinstall = DateTime.UtcNow;

        // A hook thread must pump messages or the callbacks are never delivered.
        while (!_disposed)
        {
            int result = NativeMethods.GetMessageW(out NativeMethods.MSG msg, IntPtr.Zero, 0, 0);
            if (result <= 0) break;
            NativeMethods.TranslateMessage(ref msg);
            NativeMethods.DispatchMessageW(ref msg);

            if (!DeferReinstall && DateTime.UtcNow - lastReinstall > ReinstallInterval)
            {
                Reinstall();
                lastReinstall = DateTime.UtcNow;
            }
        }

        Uninstall();
    }

    private void Install()
    {
        IntPtr module = NativeMethods.GetModuleHandleW(null);

        if (_keyboardHook == IntPtr.Zero)
        {
            _keyboardHook = NativeMethods.SetWindowsHookExW(
                NativeMethods.WH_KEYBOARD_LL, _keyboardCallback, module, 0);
            if (_keyboardHook == IntPtr.Zero)
                Emit("键盘钩子安装失败，快捷键将无法工作。");
        }

        if (_mouseHook == IntPtr.Zero)
        {
            _mouseHook = NativeMethods.SetWindowsHookExW(
                NativeMethods.WH_MOUSE_LL, _mouseCallback, module, 0);
            if (_mouseHook == IntPtr.Zero)
                Emit("鼠标钩子安装失败，鼠标侧键将无法使用（键盘快捷键不受影响）。");
        }
    }

    private void Uninstall()
    {
        if (_keyboardHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }
        if (_mouseHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
    }

    private void Reinstall()
    {
        Uninstall();
        Install();
    }

    private void DispatchLoop()
    {
        var handles = new WaitHandle[] { _pump, _shutdown };
        var nextPoke = DateTime.UtcNow + ReinstallInterval;

        while (!_disposed)
        {
            int signalled = WaitHandle.WaitAny(handles, 1000);
            if (signalled == 1) return;

            ReconcileDownSet();

            while (_queue.TryDequeue(out KeyEvent evt))
            {
                // Key auto-repeat delivers a stream of WM_KEYDOWN with no intervening WM_KEYUP, and
                // KBDLLHOOKSTRUCT carries no repeat flag — so dedupe against our own down-set.
                if (evt.IsDown)
                {
                    if (!_physicallyDown.Add(evt.VirtualKey)) continue;
                }
                else
                {
                    _physicallyDown.Remove(evt.VirtualKey);
                }

                try { KeyChanged?.Invoke(evt); }
                catch (Exception ex) { Emit($"热键处理异常：{ex.Message}"); }
            }

            if (DateTime.UtcNow >= nextPoke)
            {
                // GetMessageW blocks, so the hook thread's periodic reinstall check only runs when
                // a message happens to arrive. Poke it so the check runs on an idle machine too.
                if (_hookThreadId != 0)
                    NativeMethods.PostThreadMessageW(_hookThreadId, 0x0000 /* WM_NULL */, IntPtr.Zero, IntPtr.Zero);
                nextPoke = DateTime.UtcNow + ReinstallInterval;
            }
        }
    }

    /// <summary>
    /// Drops entries from the down-set that are no longer physically held.
    ///
    /// The down-set exists to suppress auto-repeat, but it is built from hook events, and hook
    /// events go missing: the hooks are reinstalled periodically, Windows can evict them, and UIPI
    /// can blank them while an elevated window has focus. A button whose release was lost that way
    /// would stay in the set forever, and its next press would be swallowed as a repeat — silently
    /// disabling that binding until restart. GetAsyncKeyState reads the real hardware state, so
    /// this can always recover.
    /// </summary>
    private void ReconcileDownSet()
    {
        if (_physicallyDown.Count == 0) return;
        List<int>? stale = null;
        foreach (int vk in _physicallyDown)
        {
            if ((NativeMethods.GetAsyncKeyState(vk) & 0x8000) == 0)
                (stale ??= new List<int>()).Add(vk);
        }
        if (stale == null) return;
        foreach (int vk in stale)
        {
            _physicallyDown.Remove(vk);
            // Synthesise the release that never arrived, so a hold-mode effect still ends promptly.
            try { KeyChanged?.Invoke(new KeyEvent(vk, false)); } catch { }
        }
    }

    private void Emit(string message)
    {
        try { Log?.Invoke(message); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _shutdown.Set();
        _pump.Set();

        if (_hookThreadId != 0)
            NativeMethods.PostThreadMessageW(_hookThreadId, NativeMethods.WM_QUIT, IntPtr.Zero, IntPtr.Zero);

        _hookThread.Join(TimeSpan.FromSeconds(2));
        _dispatchThread.Join(TimeSpan.FromSeconds(2));

        _pump.Dispose();
        _shutdown.Dispose();
    }
}
