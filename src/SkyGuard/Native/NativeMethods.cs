using System.Runtime.InteropServices;

namespace SkyGuard.Native;

/// <summary>
/// Raw P/Invoke surface. Nothing in here makes policy decisions — see <see cref="ProcessSuspender"/>
/// for the safe wrapper that everything else in the app is expected to use.
/// </summary>
internal static class NativeMethods
{
    // ---------------------------------------------------------------- process access rights

    public const uint PROCESS_TERMINATE = 0x0001;
    public const uint PROCESS_SET_INFORMATION = 0x0200;
    public const uint PROCESS_QUERY_INFORMATION = 0x0400;
    public const uint PROCESS_SUSPEND_RESUME = 0x0800;
    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    public const uint SYNCHRONIZE = 0x00100000;

    /// <summary>DesiredAccess for the process state-change object itself.</summary>
    public const uint PROCESS_STATE_CHANGE_STATE = 0x0001;

    public const int ERROR_ACCESS_DENIED = 5;

    // ---------------------------------------------------------------- kernel32

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    public const uint WAIT_OBJECT_0 = 0x0;
    public const uint WAIT_TIMEOUT = 0x102;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, char[] exeName, ref uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

    public const uint STILL_ACTIVE = 259;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr GetModuleHandleW(string? moduleName);

    [DllImport("kernel32.dll")]
    public static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetThreadPriority(IntPtr thread, int priority);

    public const int THREAD_PRIORITY_LOWEST = -2;
    public const int THREAD_PRIORITY_BELOW_NORMAL = -1;
    public const int THREAD_PRIORITY_NORMAL = 0;
    public const int THREAD_PRIORITY_ABOVE_NORMAL = 1;
    public const int THREAD_PRIORITY_HIGHEST = 2;
    public const int THREAD_PRIORITY_TIME_CRITICAL = 15;

    // ---------------------------------------------------------------- EcoQoS (Win10 2004+)

    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    public const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1;
    public const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;

    /// <summary>PROCESS_INFORMATION_CLASS.ProcessPowerThrottling</summary>
    public const int ProcessPowerThrottling = 4;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetProcessInformation(IntPtr process, int informationClass, ref PROCESS_POWER_THROTTLING_STATE information, uint informationSize);

    // ---------------------------------------------------------------- ntdll

    public const int STATUS_SUCCESS = 0;

    [DllImport("ntdll.dll")]
    public static extern int NtSuspendProcess(IntPtr process);

    [DllImport("ntdll.dll")]
    public static extern int NtResumeProcess(IntPtr process);

    /// <summary>
    /// Windows 11+. Creates a kernel object that owns the suspension. When the handle is closed —
    /// including when our process dies for any reason — the kernel undoes the suspension.
    /// This is the dead-man switch that makes a hard freeze safe.
    /// </summary>
    [DllImport("ntdll.dll")]
    public static extern int NtCreateProcessStateChange(
        out IntPtr stateChangeHandle,
        uint desiredAccess,
        IntPtr objectAttributes,
        IntPtr processHandle,
        // ULONG64, not ULONG — this matches the real signature.
        //
        // Measured on Windows 11 26100: the routine validates only the LOW 32 bits of Reserved.
        // Passing 1 fails with STATUS_INVALID_PARAMETER, but 0xDEADBEEF00000000 succeeds. So the
        // 32-bit declaration this replaced was not actually a live defect — the marshaller writes
        // our zero into the low half, and whatever stack residue lands in the ignored high half
        // does no harm (20000 calls through the wrong declaration produced zero failures).
        // Declared correctly anyway, so the call stays right if that validation ever tightens.
        ulong reserved);

    [DllImport("ntdll.dll")]
    public static extern int NtChangeProcessState(
        IntPtr stateChangeHandle,
        IntPtr processHandle,
        int stateChangeType,
        IntPtr extendedInformation,
        IntPtr extendedInformationLength,
        ulong reserved);

    /// <summary>PROCESS_STATE_CHANGE_TYPE</summary>
    public const int ProcessStateChangeSuspend = 0;
    public const int ProcessStateChangeResume = 1;

    // ---------------------------------------------------------------- winmm timer resolution

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    public static extern uint TimeBeginPeriod(uint ms);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    public static extern uint TimeEndPeriod(uint ms);

    // ---------------------------------------------------------------- user32: hooks & input

    public const int WH_KEYBOARD_LL = 13;
    public const int WH_MOUSE_LL = 14;
    public const int HC_ACTION = 0;

    public const int WM_KEYDOWN = 0x0100;
    public const int WM_KEYUP = 0x0101;
    public const int WM_SYSKEYDOWN = 0x0104;
    public const int WM_SYSKEYUP = 0x0105;
    public const int WM_HOTKEY = 0x0312;
    public const int WM_QUIT = 0x0012;

    public const int WM_MBUTTONDOWN = 0x0207;
    public const int WM_MBUTTONUP = 0x0208;
    public const int WM_XBUTTONDOWN = 0x020B;
    public const int WM_XBUTTONUP = 0x020C;

    /// <summary>
    /// Byte offset of MSLLHOOKSTRUCT.mouseData: it follows POINT pt, which is two LONGs.
    /// Read directly rather than marshalling the struct — this runs inside the hook timeout.
    /// </summary>
    public const int MSLLHOOKSTRUCT_MouseDataOffset = 8;

    /// <summary>Values found in the high word of MSLLHOOKSTRUCT.mouseData for an X button.</summary>
    public const int XBUTTON1 = 0x0001;
    public const int XBUTTON2 = 0x0002;

    // Mouse buttons have virtual-key codes, so GetAsyncKeyState polls them exactly like keys and
    // the hold-mode dead-man switch needs no special case.
    public const int VK_MBUTTON = 0x04;
    public const int VK_XBUTTON1 = 0x05;
    public const int VK_XBUTTON2 = 0x06;

    [StructLayout(LayoutKind.Sequential)]
    public struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    public delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr SetWindowsHookExW(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    public struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("user32.dll")]
    public static extern int GetMessageW(out MSG msg, IntPtr hWnd, uint msgFilterMin, uint msgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll")]
    public static extern IntPtr DispatchMessageW(ref MSG msg);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool PostThreadMessageW(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    public static extern uint GetCurrentThreadId();

    /// <summary>
    /// Reads the *physical* key state, independent of any per-thread input queue. This is what the
    /// dead-man switch polls; a missed WM_KEYUP can never desync it.
    /// </summary>
    [DllImport("user32.dll")]
    public static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int processId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public const uint MOD_ALT = 0x0001;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_SHIFT = 0x0004;
    public const uint MOD_WIN = 0x0008;
    public const uint MOD_NOREPEAT = 0x4000;

    // ---------------------------------------------------------------- shell: fullscreen detection

    [DllImport("shell32.dll")]
    public static extern int SHQueryUserNotificationState(out int state);

    /// <summary>QUNS_RUNNING_D3D_FULL_SCREEN — a freeze here can leave the display stuck.</summary>
    public const int QUNS_RUNNING_D3D_FULL_SCREEN = 3;
}
