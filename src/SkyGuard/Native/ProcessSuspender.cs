using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SkyGuard.Native;

public sealed class SuspenderException : Exception
{
    public bool IsAccessDenied { get; }

    public SuspenderException(string message, bool accessDenied = false) : base(message)
        => IsAccessDenied = accessDenied;
}

/// <summary>
/// Owns the suspension of a single target process.
///
/// Two mechanisms, preferred order:
///
/// 1. <b>Process state-change object</b> (Windows 11). The suspension is owned by a kernel object.
///    If this app dies for <i>any</i> reason — crash, Task Manager kill, power of a hung thread —
///    the kernel destroys the object and resumes the target automatically. This removes the worst
///    failure mode of a tool like this: leaving the game frozen forever.
///
/// 2. <b>NtSuspendProcess</b> (universal fallback). No kernel auto-release, so callers must pair
///    this with the out-of-process guardian. Suspend counts nest per-thread, which is why
///    <see cref="ForceResume"/> hammers resume rather than calling it once.
///
/// Suspend/Resume are idempotent and reference-free by design: the instance tracks a single
/// boolean, so a double-suspend can never strand the game behind an unbalanced count.
/// </summary>
public sealed class ProcessSuspender : IDisposable
{
    private const int ForceResumeAttempts = 16;

    private readonly object _gate = new();
    private IntPtr _hProcess;
    private IntPtr _hStateChange;
    private bool _suspended;
    private bool _disposed;
    private bool _ecoApplied;

    public int Pid { get; }
    public DateTime StartTime { get; }
    public string ProcessName { get; }

    /// <summary>True when the kernel will auto-resume the target if this app dies.</summary>
    public bool HasKernelDeadMan => _hStateChange != IntPtr.Zero;

    public bool IsSuspended { get { lock (_gate) return _suspended; } }

    private ProcessSuspender(int pid, DateTime startTime, string name, IntPtr hProcess, IntPtr hStateChange)
    {
        Pid = pid;
        StartTime = startTime;
        ProcessName = name;
        _hProcess = hProcess;
        _hStateChange = hStateChange;
    }

    public static ProcessSuspender Open(Process process)
    {
        // Snapshot identity up front. PID reuse is real: if the game restarts, a stale PID could
        // otherwise point us at an unrelated process and we would suspend that instead.
        int pid = process.Id;
        DateTime startTime;
        string name;
        try
        {
            startTime = process.StartTime;
            name = process.ProcessName;
        }
        catch (Exception ex)
        {
            throw new SuspenderException($"无法读取进程信息 (PID {pid}): {ex.Message}");
        }

        const uint access = NativeMethods.PROCESS_SET_INFORMATION
                          | NativeMethods.PROCESS_SUSPEND_RESUME
                          | NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION
                          | NativeMethods.SYNCHRONIZE;

        IntPtr hProcess = NativeMethods.OpenProcess(access, false, pid);
        if (hProcess == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            if (err == NativeMethods.ERROR_ACCESS_DENIED)
            {
                throw new SuspenderException(
                    "无法获取游戏进程的控制权限（拒绝访问）。\n\n" +
                    "通常是因为游戏以管理员身份运行，而 SkyGuard 没有。\n" +
                    "请右键 SkyGuard.exe → 以管理员身份运行。",
                    accessDenied: true);
            }
            throw new SuspenderException($"OpenProcess 失败：{new Win32Exception(err).Message} (错误码 {err})");
        }

        // Try for the Windows 11 kernel dead-man switch. Failure is not fatal — it just means we
        // fall back to NtSuspendProcess and lean harder on the guardian process.
        IntPtr hStateChange = IntPtr.Zero;
        try
        {
            int status = NativeMethods.NtCreateProcessStateChange(
                out IntPtr sc, NativeMethods.PROCESS_STATE_CHANGE_STATE, IntPtr.Zero, hProcess, 0);
            if (status == NativeMethods.STATUS_SUCCESS && sc != IntPtr.Zero)
                hStateChange = sc;
        }
        catch (EntryPointNotFoundException)
        {
            // Windows 10 and older: the export does not exist.
        }
        catch (DllNotFoundException)
        {
        }

        return new ProcessSuspender(pid, startTime, name, hProcess, hStateChange);
    }

    /// <summary>
    /// Confirms the handle still refers to the process we opened. Guards against PID reuse after a
    /// game restart and against acting on a process that has already exited.
    /// </summary>
    public bool IsAlive
    {
        get
        {
            lock (_gate)
            {
                if (_disposed || _hProcess == IntPtr.Zero) return false;
                if (!NativeMethods.GetExitCodeProcess(_hProcess, out uint code)) return false;
                return code == NativeMethods.STILL_ACTIVE;
            }
        }
    }

    public void Suspend()
    {
        lock (_gate)
        {
            if (_disposed || _suspended) return;
            int status = SuspendCore();
            if (status != NativeMethods.STATUS_SUCCESS)
                throw new SuspenderException($"挂起失败，NTSTATUS 0x{status:X8}");
            _suspended = true;
        }
    }

    public void Resume()
    {
        lock (_gate)
        {
            if (_disposed || !_suspended) return;
            ResumeCore();
            _suspended = false;
        }
    }

    /// <summary>
    /// Unconditional best-effort resume. Never throws, ignores tracked state, and repeats because
    /// NtSuspendProcess counts nest per-thread. Extra resumes on a running process are no-ops.
    /// Every abnormal exit path funnels through here.
    /// </summary>
    public void ForceResume()
    {
        lock (_gate)
        {
            if (_hProcess == IntPtr.Zero) return;
            for (int i = 0; i < ForceResumeAttempts; i++)
            {
                try { ResumeCore(); } catch { /* deliberately swallowed: this is the last line of defence */ }
            }
            _suspended = false;
        }
    }

    private int SuspendCore()
    {
        if (_hStateChange != IntPtr.Zero)
        {
            return NativeMethods.NtChangeProcessState(
                _hStateChange, _hProcess, NativeMethods.ProcessStateChangeSuspend, IntPtr.Zero, IntPtr.Zero, 0);
        }
        return NativeMethods.NtSuspendProcess(_hProcess);
    }

    private void ResumeCore()
    {
        if (_hStateChange != IntPtr.Zero)
        {
            NativeMethods.NtChangeProcessState(
                _hStateChange, _hProcess, NativeMethods.ProcessStateChangeResume, IntPtr.Zero, IntPtr.Zero, 0);
            return;
        }
        NativeMethods.NtResumeProcess(_hProcess);
    }

    /// <summary>
    /// Windows "Efficiency mode". A free, hitch-free base slowdown that costs nothing to layer under
    /// the PWM loop. Fully reversible.
    /// </summary>
    public void SetEcoQoS(bool enabled)
    {
        lock (_gate)
        {
            if (_disposed || _hProcess == IntPtr.Zero) return;
            var state = new NativeMethods.PROCESS_POWER_THROTTLING_STATE
            {
                Version = NativeMethods.PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                ControlMask = enabled ? NativeMethods.PROCESS_POWER_THROTTLING_EXECUTION_SPEED : 0,
                StateMask = enabled ? NativeMethods.PROCESS_POWER_THROTTLING_EXECUTION_SPEED : 0,
            };
            NativeMethods.SetProcessInformation(
                _hProcess, NativeMethods.ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf(state));
            _ecoApplied = enabled;
        }
    }

    /// <summary>
    /// Emergency rescue for a process this instance does not own — used by the guardian and by the
    /// panic button when the normal object graph is not trustworthy.
    ///
    /// <paramref name="expectedStartTimeUtcTicks"/> guards against PID reuse: by the time a
    /// guardian runs, the game may have exited and an unrelated process may hold its PID. Resuming
    /// a stranger is usually harmless, but clearing its EcoQoS state is not, so identity is
    /// checked when the caller can supply it.
    /// </summary>
    public static void ForceResumeByPid(int pid, long expectedStartTimeUtcTicks = 0)
    {
        if (expectedStartTimeUtcTicks != 0 && !MatchesStartTime(pid, expectedStartTimeUtcTicks))
            return;

        const uint access = NativeMethods.PROCESS_SUSPEND_RESUME | NativeMethods.PROCESS_SET_INFORMATION;

        // Ask for the rights needed to also clear EcoQoS, but fall back to resume-only rather than
        // giving up the rescue entirely.
        IntPtr h = NativeMethods.OpenProcess(access, false, pid);
        bool canSetInformation = h != IntPtr.Zero;
        if (h == IntPtr.Zero)
            h = NativeMethods.OpenProcess(NativeMethods.PROCESS_SUSPEND_RESUME, false, pid);
        if (h == IntPtr.Zero) return;

        try
        {
            for (int i = 0; i < ForceResumeAttempts; i++)
                NativeMethods.NtResumeProcess(h);

            // Nothing in the kernel undoes power throttling when we die, so a crash while slow
            // motion was active would otherwise leave the game permanently in efficiency mode.
            if (canSetInformation)
            {
                var state = new NativeMethods.PROCESS_POWER_THROTTLING_STATE
                {
                    Version = NativeMethods.PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                    ControlMask = 0,
                    StateMask = 0,
                };
                NativeMethods.SetProcessInformation(
                    h, NativeMethods.ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf(state));
            }
        }
        finally
        {
            NativeMethods.CloseHandle(h);
        }
    }

    private static bool MatchesStartTime(int pid, long expectedTicks)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.StartTime.ToUniversalTime().Ticks == expectedTicks;
        }
        catch
        {
            return false;
        }
    }

    public long StartTimeUtcTicks => StartTime.ToUniversalTime().Ticks;

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;

            // Order matters. Resume before releasing anything, restore EcoQoS, then close the
            // state-change handle (which would itself resume, but we do not rely on that).
            if (_hProcess != IntPtr.Zero)
            {
                for (int i = 0; i < ForceResumeAttempts; i++)
                {
                    try { ResumeCore(); } catch { }
                }
                _suspended = false;

                if (_ecoApplied)
                {
                    try
                    {
                        var state = new NativeMethods.PROCESS_POWER_THROTTLING_STATE
                        {
                            Version = NativeMethods.PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                            ControlMask = 0,
                            StateMask = 0,
                        };
                        NativeMethods.SetProcessInformation(
                            _hProcess, NativeMethods.ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf(state));
                    }
                    catch { }
                    _ecoApplied = false;
                }
            }

            if (_hStateChange != IntPtr.Zero)
            {
                NativeMethods.CloseHandle(_hStateChange);
                _hStateChange = IntPtr.Zero;
            }
            if (_hProcess != IntPtr.Zero)
            {
                NativeMethods.CloseHandle(_hProcess);
                _hProcess = IntPtr.Zero;
            }
        }
    }
}
