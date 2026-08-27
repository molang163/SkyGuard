using System.Collections.Concurrent;
using SkyGuard.Native;

namespace SkyGuard.Input;

public readonly record struct KeyEvent(int VirtualKey, bool IsDown);

/// <summary>
/// A WH_KEYBOARD_LL hook that works while the game holds focus.
///
/// Two rules govern the design:
///
/// 1. <b>The callback must return almost immediately.</b> Windows silently evicts a hook whose
///    callback exceeds LowLevelHooksTimeout (300 ms by default) eleven times. So the callback only
///    pushes onto a queue — no locks, no allocation, no P/Invoke beyond CallNextHookEx. All real
///    work happens on the dispatch thread.
///
/// 2. <b>Eviction is silent, so assume it happens.</b> The hook is reinstalled periodically, which
///    is cheap and idempotent, and self-heals both the timeout eviction and a UIPI blackout.
///
/// Keys are never suppressed. The defaults are unbound in the game, so passing them through costs
/// nothing and keeps this hook out of the business of deciding what the game may see.
/// </summary>
public sealed class LowLevelKeyboardHook : IDisposable
{
    private static readonly TimeSpan ReinstallInterval = TimeSpan.FromSeconds(30);

    // Must stay referenced for the lifetime of the hook: if the delegate is collected, the next
    // keystroke calls into freed memory and takes the process down.
    private readonly NativeMethods.HookProc _callback;

    private readonly ConcurrentQueue<KeyEvent> _queue = new();
    private readonly AutoResetEvent _pump = new(false);
    private readonly ManualResetEvent _shutdown = new(false);
    private readonly HashSet<int> _physicallyDown = new();
    private readonly Thread _hookThread;
    private readonly Thread _dispatchThread;

    private IntPtr _hook = IntPtr.Zero;
    private uint _hookThreadId;
    private volatile bool _disposed;

    /// <summary>Raised on the dispatch thread, never on the hook thread.</summary>
    public event Action<KeyEvent>? KeyChanged;

    public event Action<string>? Log;

    /// <summary>Set while an effect is running to avoid reinstalling the hook mid-effect.</summary>
    public volatile bool DeferReinstall;

    public bool IsInstalled => _hook != IntPtr.Zero;

    public LowLevelKeyboardHook()
    {
        _callback = HookCallback;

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

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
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
                int vk = System.Runtime.InteropServices.Marshal.ReadInt32(lParam);
                _queue.Enqueue(new KeyEvent(vk, isDown));
                _pump.Set();
            }
        }
        return NativeMethods.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private void HookThreadMain()
    {
        _hookThreadId = NativeMethods.GetCurrentThreadId();
        Install();

        var lastReinstall = DateTime.UtcNow;

        // A hook thread must pump messages or the callback is never delivered.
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
        if (_hook != IntPtr.Zero) return;
        _hook = NativeMethods.SetWindowsHookExW(
            NativeMethods.WH_KEYBOARD_LL, _callback, NativeMethods.GetModuleHandleW(null), 0);

        if (_hook == IntPtr.Zero)
            Log?.Invoke("键盘钩子安装失败，热键将无法工作。");
    }

    private void Uninstall()
    {
        if (_hook == IntPtr.Zero) return;
        NativeMethods.UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }

    private void Reinstall()
    {
        Uninstall();
        Install();
    }

    /// <summary>
    /// GetMessageW blocks, so the periodic reinstall above only runs when a message happens to
    /// arrive. This timer guarantees the hook thread wakes regularly regardless of activity.
    /// </summary>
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
                catch (Exception ex) { try { Log?.Invoke($"热键处理异常：{ex.Message}"); } catch { } }
            }

            if (DateTime.UtcNow >= nextPoke)
            {
                // Wake the hook thread so its reinstall check can run even on an idle keyboard.
                if (_hookThreadId != 0)
                    NativeMethods.PostThreadMessageW(_hookThreadId, 0x0000 /* WM_NULL */, IntPtr.Zero, IntPtr.Zero);
                nextPoke = DateTime.UtcNow + ReinstallInterval;
            }
        }
    }

    /// <summary>
    /// Drops keys from the down-set that are no longer physically held.
    ///
    /// The down-set exists to suppress auto-repeat, but it is built from hook events, and hook
    /// events go missing: the hook is reinstalled periodically, Windows can evict it, and UIPI can
    /// blank it while an elevated window has focus. A key whose WM_KEYUP was lost that way would
    /// stay in the set forever, and its next press would be swallowed as a repeat — silently
    /// disabling that hotkey until restart. GetAsyncKeyState reads the real hardware state, so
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
            // Synthesise the key-up that never arrived, so a hold-mode effect still ends promptly.
            try { KeyChanged?.Invoke(new KeyEvent(vk, false)); } catch { }
        }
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
