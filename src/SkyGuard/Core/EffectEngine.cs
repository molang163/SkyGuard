using System.Diagnostics;
using SkyGuard.Native;

namespace SkyGuard.Core;

public enum EffectKind
{
    None = 0,
    Freeze = 1,
    SlowMotion = 2,
}

/// <summary>
/// Drives the two effects and owns every path that can end them.
///
/// Layered safety, weakest to strongest:
///   1. The worker's own <c>finally</c> resumes the game.
///   2. An independent watchdog thread force-resumes if the worker's heartbeat goes stale or its
///      deadline passes — it does not trust the worker to release itself.
///   3. On Windows 11 the kernel state-change object resumes the game if this process dies at all.
///   4. The guardian process covers the Windows 10 fallback, where (3) does not exist.
///
/// The hold key is polled with GetAsyncKeyState rather than tracked from key events, so a missed
/// key-up (alt-tab while holding, hook eviction, focus change) can never leave the game frozen.
///
/// Every subscriber callback is invoked defensively: a throwing Log or Changed handler must not be
/// able to kill the thread that is responsible for releasing the game.
/// </summary>
public sealed class EffectEngine : IDisposable
{
    /// <summary>
    /// Windows paints a "Not Responding" ghost window over an app that has not pumped messages for
    /// 5 s, measured from its last PeekMessage — so the real budget is slightly under that. The
    /// ghost window has a live close button, and a player who clicks it queues a close that fires
    /// the moment we resume, killing their session. Hence a hard ceiling well below 5 s.
    /// </summary>
    public const double AbsoluteMaxFreezeSeconds = 3.5;

    /// <summary>
    /// Lowered from 30 s once the real operating band turned out to be around 5%: at that setting
    /// the game runs at single-digit frame rates, and half a minute of that is not a usable state
    /// to be in — it is a state to get out of. Hold mode makes this a backstop rather than a normal
    /// path anyway.
    /// </summary>
    public const double AbsoluteMaxSlowMotionSeconds = 15.0;

    /// <summary>
    /// Lower bound on the slow-motion run fraction.
    ///
    /// Field testing found the collision-dodge effect only appears at or below about 5%, so the
    /// usable range sits entirely at the bottom of the scale and needs headroom underneath it.
    /// 1% of a 16 ms period is a 0.16 ms run window, which is still an order of magnitude above
    /// the ~15 µs suspend/resume syscall pair but well under the timer's resolution — see the
    /// self-test's --sweep mode for what is actually delivered down there.
    /// </summary>
    public const double MinRunFraction = 0.01;

    public const double MaxRunFraction = 0.95;

    /// <summary>
    /// Minimum gap between the end of one effect and the start of the next. Without it, holding a
    /// key through two back-to-back freezes could keep the game unresponsive across a combined
    /// window longer than the ghost threshold.
    /// </summary>
    private const double CooldownSeconds = 0.35;

    private const int VK_ESCAPE = 0x1B;
    private const double WatchdogTickSeconds = 0.010;
    private const double HeartbeatStaleSeconds = 0.300;

    private readonly ProcessSuspender _suspender;
    private readonly AppConfig _config;

    private readonly Thread _worker;
    private readonly Thread _watchdog;
    private readonly AutoResetEvent _requestSignal = new(false);
    private readonly ManualResetEvent _abortSignal = new(false);
    private readonly ManualResetEvent _shutdownSignal = new(false);
    private readonly object _requestGate = new();

    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private EffectKind _pendingKind;
    private int _pendingHoldVk;
    private bool _busy;
    private double _readyAtSeconds;
    private volatile int _activeKind;           // EffectKind as int, for lock-free reads
    private long _heartbeatTicks;
    private double _deadlineSeconds;
    private bool _watchdogFired;
    private volatile bool _disposed;

    public EffectKind ActiveKind => (EffectKind)_activeKind;

    /// <summary>Raised on the worker thread. Marshal to the UI thread before touching controls.</summary>
    public event Action<EffectKind>? Changed;

    public event Action<string>? Log;

    public EffectEngine(ProcessSuspender suspender, AppConfig config)
    {
        _suspender = suspender;
        _config = config;

        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "SkyGuard.Effect",
            Priority = ThreadPriority.Highest,
        };
        _watchdog = new Thread(WatchdogLoop)
        {
            IsBackground = true,
            Name = "SkyGuard.Watchdog",
            Priority = ThreadPriority.AboveNormal,
        };
        _worker.Start();
        _watchdog.Start();
    }

    /// <summary>
    /// Asks for an effect. Single-flight: the busy flag is claimed under the same lock that
    /// publishes the request, so two hotkey presses arriving on different threads cannot both get
    /// through and stack a second suspension.
    /// </summary>
    /// <param name="holdVirtualKey">
    /// Virtual-key code to poll as the dead-man switch, or 0 for tap mode (duration-bounded only).
    /// </param>
    /// <returns>False when the request was declined, so callers do not track state for it.</returns>
    public bool Request(EffectKind kind, int holdVirtualKey)
    {
        if (_disposed || kind == EffectKind.None) return false;
        lock (_requestGate)
        {
            if (_busy || _pendingKind != EffectKind.None) return false;
            if (PrecisionTimer.Now(_clock) < _readyAtSeconds) return false;

            _busy = true;
            _pendingKind = kind;
            _pendingHoldVk = holdVirtualKey;

            // Cleared here, not on the worker: resetting after the worker dequeues would discard a
            // Stop or PanicResume issued in the gap between this call and the worker waking up.
            _abortSignal.Reset();
        }
        _requestSignal.Set();
        return true;
    }

    public void Stop(string reason = "")
    {
        if (!string.IsNullOrEmpty(reason) && _activeKind != (int)EffectKind.None)
            Emit($"结束：{reason}");
        try { _abortSignal.Set(); } catch (ObjectDisposedException) { }
    }

    /// <summary>Unconditional rescue. Safe to call at any time, from any thread, and never throws.</summary>
    public void PanicResume()
    {
        // Release first. Signalling is bookkeeping; if the event has already been disposed, the
        // resume must still happen.
        try { _suspender.ForceResume(); } catch { }
        try { _suspender.SetEcoQoS(false); } catch { }
        try { _abortSignal.Set(); } catch (ObjectDisposedException) { }
    }

    // ------------------------------------------------------------------ worker

    private void WorkerLoop()
    {
        NativeMethods.SetThreadPriority(NativeMethods.GetCurrentThread(), NativeMethods.THREAD_PRIORITY_TIME_CRITICAL);

        var handles = new WaitHandle[] { _requestSignal, _shutdownSignal };
        while (!_disposed)
        {
            int signalled;
            try { signalled = WaitHandle.WaitAny(handles); }
            catch (ObjectDisposedException) { return; }
            if (signalled == 1 || _disposed) return;

            EffectKind kind;
            int holdVk;
            lock (_requestGate)
            {
                kind = _pendingKind;
                holdVk = _pendingHoldVk;
                _pendingKind = EffectKind.None;
                _pendingHoldVk = 0;
            }

            if (kind == EffectKind.None)
            {
                lock (_requestGate) _busy = false;
                continue;
            }

            RunEffect(kind, holdVk);
        }
    }

    private void RunEffect(EffectKind kind, int holdVk)
    {
        bool ecoApplied = false;
        bool timerHeld = false;

        try
        {
            if (!_suspender.IsAlive)
            {
                Emit("游戏进程已退出，忽略本次触发。");
                return;
            }

            double maxSeconds = kind == EffectKind.Freeze
                ? Math.Min(_config.FreezeMaxSeconds, AbsoluteMaxFreezeSeconds)
                : Math.Min(_config.SlowMotionMaxSeconds, AbsoluteMaxSlowMotionSeconds);

            double start = PrecisionTimer.Now(_clock);
            Volatile.Write(ref _deadlineSeconds, start + maxSeconds);
            Beat();

            _activeKind = (int)kind;
            RaiseChanged(kind);

            PrecisionTimer.Acquire();
            timerHeld = true;

            if (kind == EffectKind.SlowMotion && _config.UseEcoQoS)
            {
                _suspender.SetEcoQoS(true);
                ecoApplied = true;
            }

            if (kind == EffectKind.Freeze)
                RunFreeze(holdVk, start, maxSeconds);
            else
                RunSlowMotion(holdVk, start, maxSeconds);
        }
        catch (Exception ex)
        {
            Emit($"效果异常：{ex.Message}");
        }
        finally
        {
            // The PWM loop drops this thread's priority for each run window; make sure an
            // unexpected exit cannot leave it parked there.
            NativeMethods.SetThreadPriority(NativeMethods.GetCurrentThread(), NativeMethods.THREAD_PRIORITY_TIME_CRITICAL);

            try { _suspender.ForceResume(); } catch { }
            if (ecoApplied)
            {
                try { _suspender.SetEcoQoS(false); } catch { }
            }
            if (timerHeld) PrecisionTimer.Release();

            _activeKind = (int)EffectKind.None;
            Beat();

            lock (_requestGate)
            {
                _busy = false;
                _readyAtSeconds = PrecisionTimer.Now(_clock) + CooldownSeconds;
                _watchdogFired = false;
            }

            RaiseChanged(EffectKind.None);
        }
    }

    private void RunFreeze(int holdVk, double start, double maxSeconds)
    {
        _suspender.Suspend();
        double deadline = start + maxSeconds;

        while (true)
        {
            Beat();
            if (PrecisionTimer.Now(_clock) >= deadline)
            {
                Emit($"到达时长上限 {maxSeconds:0.0}s，自动恢复。");
                return;
            }
            if (ShouldRelease(holdVk, out string reason))
            {
                Emit($"结束：{reason}");
                return;
            }
            // Short waits keep the release latency low without busy-waiting through the freeze.
            if (_abortSignal.WaitOne(8)) return;
        }
    }

    private void RunSlowMotion(int holdVk, double start, double maxSeconds)
    {
        double period = Math.Clamp(_config.SlowMotionPeriodMs, 8.0, 50.0) / 1000.0;
        double runFraction = Math.Clamp(_config.SlowMotionRunFraction, MinRunFraction, MaxRunFraction);
        double onSeconds = period * runFraction;
        double offSeconds = period - onSeconds;
        double deadline = start + maxSeconds;

        double cursor = PrecisionTimer.Now(_clock);

        while (true)
        {
            Beat();
            if (PrecisionTimer.Now(_clock) >= deadline)
            {
                Emit($"到达时长上限 {maxSeconds:0.0}s，自动恢复。");
                return;
            }
            if (ShouldRelease(holdVk, out string reason))
            {
                Emit($"结束：{reason}");
                return;
            }

            // Run window. The wait yields instead of burning: at the fractions this tool actually
            // operates at, the window is under a millisecond and falls entirely in the spin path,
            // so a tight spin here competes with the process we just resumed.
            //
            // Priority is deliberately NOT lowered for the window. That was tried and it is worse:
            // a demoted worker cannot get scheduled again in time to re-suspend, so the target
            // overruns its window and delivery lands far *above* the requested fraction. The
            // thread must stay high-priority to be punctual; it just must not spend the window
            // spinning.
            _suspender.Resume();
            cursor += onSeconds;
            PrecisionTimer.SleepUntil(_clock, cursor, _abortSignal, yieldToOthers: true);
            if (_abortSignal.WaitOne(0)) return;

            Beat();

            // Suspend window. Every individual suspension here is a few tens of milliseconds, two
            // orders of magnitude below the ghost-window threshold, so slow motion can safely run
            // far longer than a hard freeze. Nothing to starve here, so precision wins.
            _suspender.Suspend();
            cursor += offSeconds;
            PrecisionTimer.SleepUntil(_clock, cursor, _abortSignal);
            if (_abortSignal.WaitOne(0)) return;

            // If we fell far behind (machine hitched, thread descheduled), resynchronise rather
            // than trying to catch up with a burst of zero-length windows.
            double drift = PrecisionTimer.Now(_clock) - cursor;
            if (drift > period) cursor = PrecisionTimer.Now(_clock);
        }
    }

    /// <summary>
    /// Every reason the effect must end, other than its own deadline. Any one of these is
    /// sufficient — they are deliberately redundant.
    /// </summary>
    private bool ShouldRelease(int holdVk, out string reason)
    {
        if (_abortSignal.WaitOne(0)) { reason = "收到停止请求"; return true; }

        if (!_suspender.IsAlive) { reason = "游戏进程已退出"; return true; }

        if (_config.PanicOnEscape && (NativeMethods.GetAsyncKeyState(VK_ESCAPE) & 0x8000) != 0)
        {
            reason = "按下了 Esc";
            return true;
        }

        if (holdVk != 0 && (NativeMethods.GetAsyncKeyState(holdVk) & 0x8000) == 0)
        {
            reason = "松开了按键";
            return true;
        }

        if (_config.ReleaseWhenGameLosesFocus)
        {
            IntPtr fg = NativeMethods.GetForegroundWindow();
            if (fg != IntPtr.Zero)
            {
                NativeMethods.GetWindowThreadProcessId(fg, out int fgPid);
                // While the game is suspended it stops repainting but keeps foreground ownership,
                // so this only trips on a genuine alt-tab away.
                if (fgPid != 0 && fgPid != _suspender.Pid)
                {
                    reason = "切换到了其他窗口";
                    return true;
                }
            }
        }

        reason = string.Empty;
        return false;
    }

    private void Beat() => Volatile.Write(ref _heartbeatTicks, _clock.ElapsedTicks);

    private void Emit(string message)
    {
        try { Log?.Invoke(message); } catch { }
    }

    private void RaiseChanged(EffectKind kind)
    {
        try { Changed?.Invoke(kind); } catch { }
    }

    // ------------------------------------------------------------------ watchdog

    /// <summary>
    /// Independent release authority. It assumes the worker may be wedged and acts on its own
    /// clock, so a bug or a stall in the PWM loop still cannot leave the game suspended.
    ///
    /// Latched: once it fires for an effect it does not fire again until that effect clears,
    /// otherwise a genuinely wedged worker would have it rescuing — and logging — at 100 Hz.
    /// </summary>
    private void WatchdogLoop()
    {
        while (!_disposed)
        {
            try
            {
                if (_shutdownSignal.WaitOne((int)(WatchdogTickSeconds * 1000))) return;
            }
            catch (ObjectDisposedException) { return; }

            if (_activeKind == (int)EffectKind.None) continue;

            bool alreadyFired;
            lock (_requestGate) alreadyFired = _watchdogFired;
            if (alreadyFired) continue;

            double now = PrecisionTimer.Now(_clock);
            double deadline = Volatile.Read(ref _deadlineSeconds);
            double lastBeat = Volatile.Read(ref _heartbeatTicks) * PrecisionTimer.TicksToSeconds;

            bool overdue = now > deadline + 0.25;
            bool stalled = now - lastBeat > HeartbeatStaleSeconds;
            if (!overdue && !stalled) continue;

            lock (_requestGate) _watchdogFired = true;

            // Rescue first, report second. A throwing log subscriber must not be able to abort the
            // one thread whose job is to unfreeze the game.
            try { _abortSignal.Set(); } catch { }
            try { _suspender.ForceResume(); } catch { }
            try { _suspender.SetEcoQoS(false); } catch { }

            Emit(overdue
                ? "看门狗：超过截止时间，强制恢复。"
                : "看门狗：效果线程无响应，强制恢复。");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _abortSignal.Set(); } catch { }
        try { _shutdownSignal.Set(); } catch { }
        try { _requestSignal.Set(); } catch { }

        try { _suspender.ForceResume(); } catch { }
        try { _suspender.SetEcoQoS(false); } catch { }

        _worker.Join(TimeSpan.FromSeconds(2));
        _watchdog.Join(TimeSpan.FromSeconds(2));

        PrecisionTimer.ForceRelease();

        // Resume once more after the threads are known to be gone: if a join timed out, the worker
        // could have suspended again between our resume above and its own exit.
        try { _suspender.ForceResume(); } catch { }

        _requestSignal.Dispose();
        _abortSignal.Dispose();
        _shutdownSignal.Dispose();
    }
}
