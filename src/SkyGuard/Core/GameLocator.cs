using System.Diagnostics;
using System.Runtime.InteropServices;
using SkyGuard.Native;

namespace SkyGuard.Core;

public sealed record GameProcessInfo(int Pid, string Name, string? ExecutablePath, string WindowTitle)
{
    public override string ToString() =>
        string.IsNullOrEmpty(ExecutablePath) ? $"{Name}.exe (PID {Pid})" : $"{ExecutablePath} (PID {Pid})";
}

/// <summary>
/// Finds the running game.
///
/// Deliberately does NOT resolve the install directory from Steam's registry keys and library VDFs:
/// the game ships through several distributions (Steam, the NetEase China build, repacks) and is
/// commonly found outside any Steam library — one real install sits at <c>C:\FeverApps\sky\Sky.exe</c>.
/// Matching on the process name and confirming with a visible top-level window is both simpler and
/// more portable than any path heuristic.
/// </summary>
public static class GameLocator
{
    public static IReadOnlyList<GameProcessInfo> FindAll(IEnumerable<string> processNames)
    {
        var results = new List<GameProcessInfo>();
        var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in processNames)
        {
            string clean = name.Trim();
            if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                clean = clean[..^4];
            if (clean.Length > 0) wanted.Add(clean);
        }

        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (!wanted.Contains(process.ProcessName))
                {
                    process.Dispose();
                    continue;
                }

                results.Add(new GameProcessInfo(
                    process.Id,
                    process.ProcessName,
                    TryGetExecutablePath(process.Id),
                    SafeWindowTitle(process)));
            }
            catch
            {
                // Process vanished mid-enumeration, or is not queryable. Skip it.
            }
            finally
            {
                try { process.Dispose(); } catch { }
            }
        }

        // A window-owning instance is the actual game; helper processes are not.
        return results
            .OrderByDescending(r => !string.IsNullOrEmpty(r.WindowTitle))
            .ToList();
    }

    public static GameProcessInfo? Find(IEnumerable<string> processNames) => FindAll(processNames).FirstOrDefault();

    private static string SafeWindowTitle(Process process)
    {
        try { return process.MainWindowTitle ?? string.Empty; }
        catch { return string.Empty; }
    }

    /// <summary>
    /// Reads the image path using only PROCESS_QUERY_LIMITED_INFORMATION.
    /// <see cref="Process.MainModule"/> requires PROCESS_QUERY_INFORMATION, which an unelevated
    /// caller does not get against an elevated target — so it fails on exactly the machines where
    /// we most need the diagnostic.
    /// </summary>
    public static string? TryGetExecutablePath(int pid)
    {
        IntPtr h = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var buffer = new char[1024];
            uint size = (uint)buffer.Length;
            if (NativeMethods.QueryFullProcessImageNameW(h, 0, buffer, ref size))
                return new string(buffer, 0, (int)size);
            return null;
        }
        finally
        {
            NativeMethods.CloseHandle(h);
        }
    }

    /// <summary>
    /// True when we can obtain the rights the engine needs. Used for a pre-flight check so the user
    /// gets a real explanation instead of a failure at the moment a dragon is diving at them.
    /// </summary>
    public static bool CanControl(int pid, out string reason)
    {
        const uint access = NativeMethods.PROCESS_SET_INFORMATION
                          | NativeMethods.PROCESS_SUSPEND_RESUME
                          | NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION
                          | NativeMethods.SYNCHRONIZE;

        IntPtr h = NativeMethods.OpenProcess(access, false, pid);
        if (h != IntPtr.Zero)
        {
            NativeMethods.CloseHandle(h);
            reason = string.Empty;
            return true;
        }

        int err = Marshal.GetLastWin32Error();
        reason = err == NativeMethods.ERROR_ACCESS_DENIED
            ? "拒绝访问：游戏以更高权限运行。请以管理员身份重新启动 SkyGuard。"
            : $"无法打开游戏进程（错误码 {err}）。";
        return false;
    }

    /// <summary>
    /// Exclusive-fullscreen detection. Suspending a process that owns an exclusive swapchain can
    /// leave the display stuck on its last frame with no visible way out, so the UI warns first.
    /// </summary>
    public static bool IsExclusiveFullscreenActive()
    {
        try
        {
            if (NativeMethods.SHQueryUserNotificationState(out int state) == 0)
                return state == NativeMethods.QUNS_RUNNING_D3D_FULL_SCREEN;
        }
        catch { }
        return false;
    }
}
