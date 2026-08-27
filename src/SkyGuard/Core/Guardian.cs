using System.Diagnostics;
using System.Globalization;
using SkyGuard.Native;

namespace SkyGuard.Core;

/// <summary>
/// Out-of-process dead-man switch.
///
/// A watchdog *thread* dies with the process that owns it, so it cannot help if the app crashes,
/// is killed from Task Manager, or is terminated by the OS while the game is suspended. This spawns
/// a detached copy of ourselves that does exactly one thing: block until the parent handle
/// signals — i.e. until the parent exits, however it exits — then force-resume the game and clear
/// any power throttling we applied.
///
/// On Windows 11 the kernel state-change object already covers the suspension, so the guardian is
/// only launched when that path is unavailable.
/// </summary>
public static class Guardian
{
    public const string ArgumentName = "--guardian";

    /// <summary>
    /// Starts the guardian. Returns null on failure — callers MUST treat that as "no dead-man
    /// switch" and say so, rather than assuming protection they do not have.
    /// </summary>
    public static Process? Launch(int gamePid, long gameStartTicks, int parentPid, out string error)
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe))
            {
                error = "无法确定自身可执行文件路径";
                return null;
            }

            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            psi.ArgumentList.Add(ArgumentName);
            psi.ArgumentList.Add(gamePid.ToString(CultureInfo.InvariantCulture));
            psi.ArgumentList.Add(parentPid.ToString(CultureInfo.InvariantCulture));
            psi.ArgumentList.Add(gameStartTicks.ToString(CultureInfo.InvariantCulture));

            var process = Process.Start(psi);
            if (process == null)
            {
                error = "Process.Start 返回 null";
                return null;
            }

            error = string.Empty;
            return process;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    /// <summary>Entry point for the guardian instance. Blocks until the parent exits, then rescues.</summary>
    public static int Run(string[] args)
    {
        if (args.Length < 3
            || !int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int gamePid)
            || !int.TryParse(args[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parentPid))
        {
            return 1;
        }

        long gameStartTicks = 0;
        if (args.Length >= 4)
            long.TryParse(args[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out gameStartTicks);

        IntPtr parent = NativeMethods.OpenProcess(NativeMethods.SYNCHRONIZE, false, parentPid);
        if (parent == IntPtr.Zero)
        {
            // The parent already went away. Rescue immediately rather than exiting.
            ProcessSuspender.ForceResumeByPid(gamePid, gameStartTicks);
            return 0;
        }

        try
        {
            NativeMethods.WaitForSingleObject(parent, 0xFFFFFFFF /* INFINITE */);
        }
        finally
        {
            NativeMethods.CloseHandle(parent);
        }

        // The parent is gone. Whether it exited cleanly or crashed mid-freeze, resuming a running
        // process is a harmless no-op, so this is unconditional.
        ProcessSuspender.ForceResumeByPid(gamePid, gameStartTicks);
        return 0;
    }
}
