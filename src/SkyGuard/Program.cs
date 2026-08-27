using SkyGuard.Core;
using SkyGuard.UI;

namespace SkyGuard;

internal static class Program
{
    private static Mutex? _singleInstance;

    /// <summary>
    /// Set by the main form so that any unexpected termination path can still release the game.
    /// Static because the exception handlers below may run when the object graph is already torn down.
    /// </summary>
    internal static Action? EmergencyResume;

    [STAThread]
    private static int Main(string[] args)
    {
        // The guardian is the same executable relaunched with a flag; it must never show UI.
        if (args.Length > 0 && args[0] == Guardian.ArgumentName)
            return Guardian.Run(args);

        // A Global\ mutex can throw before any handler or window exists — most often
        // UnauthorizedAccessException when another session already owns the name. Failing to take
        // it is not a reason to refuse to start.
        try
        {
            _singleInstance = new Mutex(true, @"Global\SkyGuard.SingleInstance", out bool isFirst);
            if (!isFirst)
            {
                MessageBox.Show("SkyGuard 已经在运行了。", "SkyGuard",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }
        }
        catch (Exception)
        {
            _singleInstance = null;
        }

        // Every abnormal exit must still resume the game. These handlers are deliberately
        // redundant with the engine's own finally blocks and with the kernel dead-man switch.
        AppDomain.CurrentDomain.UnhandledException += (_, _) => SafeEmergencyResume();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => SafeEmergencyResume();
        Application.ThreadException += (_, e) =>
        {
            SafeEmergencyResume();
            MessageBox.Show($"发生未处理的错误，游戏已恢复运行。\n\n{e.Exception}",
                "SkyGuard", MessageBoxButtons.OK, MessageBoxIcon.Error);
        };
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
        return 0;
    }

    private static void SafeEmergencyResume()
    {
        try { EmergencyResume?.Invoke(); } catch { }
    }
}
