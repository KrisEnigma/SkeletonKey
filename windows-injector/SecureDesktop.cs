using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace WindowsInjector;

/// <summary>
/// Win32 helpers for secure-desktop switching (Default <-> Winlogon for UAC
/// consent.exe and lock/logon LogonUI.exe) and spawning the session-local
/// SYSTEM injector worker from the Session 0 service.
/// </summary>
internal static class SecureDesktop
{
    private const uint DesktopAccess =
        0x0001 | // DESKTOP_READOBJECTS
        0x0002 | // DESKTOP_CREATEWINDOW
        0x0004 | // DESKTOP_CREATEMENU
        0x0008 | // DESKTOP_HOOKCONTROL
        0x0040 | // DESKTOP_ENUMERATE
        0x0080 | // DESKTOP_WRITEOBJECTS
        0x0100 | // DESKTOP_SWITCHDESKTOP
        0x40000000; // GENERIC_WRITE

    private const int UoiName = 2;
    private const uint TokenAllAccess = 0x000F01FF;
    private const uint SePrivilegeEnabled = 0x00000002;
    private const int TokenSessionId = 12;
    private const int SecurityImpersonation = 2;
    private const int TokenPrimary = 1;
    private const uint CreateNewProcessGroup = 0x00000200;
    private const uint CreateNoWindow = 0x08000000;

    // Track the desktop handle we opened for this thread so we can close it
    // when switching away without ever closing the thread's initial handle.
    [ThreadStatic]
    private static IntPtr ownedDesktopHandle;

    public static bool IsSystem()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.IsWellKnown(WellKnownSidType.LocalSystemSid) == true;
    }

    public static bool IsElevated()
    {
        if (IsSystem())
        {
            return true;
        }
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static uint GetActiveConsoleSessionId() => WTSGetActiveConsoleSessionId();

    /// <summary>
    /// Attaches the calling thread to whichever desktop is currently receiving
    /// user input (Default, Winlogon for UAC/lock screen, etc.). Must be called
    /// on a thread that owns no windows or hooks, otherwise SetThreadDesktop
    /// returns ERROR_BUSY.
    /// </summary>
    public static bool EnsureInputDesktop(out string? desktopName)
    {
        desktopName = null;
        var inputDesk = OpenInputDesktop(0, false, DesktopAccess);
        if (inputDesk == IntPtr.Zero)
        {
            return false;
        }

        var inputName = GetDesktopName(inputDesk);
        desktopName = inputName;

        var currentDesk = GetThreadDesktop(GetCurrentThreadId());
        var currentName = GetDesktopName(currentDesk);

        if (!string.IsNullOrEmpty(inputName) &&
            string.Equals(currentName, inputName, StringComparison.OrdinalIgnoreCase))
        {
            CloseDesktop(inputDesk);
            return true;
        }

        if (SetThreadDesktop(inputDesk))
        {
            if (ownedDesktopHandle != IntPtr.Zero && ownedDesktopHandle != inputDesk)
            {
                CloseDesktop(ownedDesktopHandle);
            }
            ownedDesktopHandle = inputDesk;
            return true;
        }

        CloseDesktop(inputDesk);
        return false;
    }

    public static string? GetCurrentInputDesktopName()
    {
        var inputDesk = OpenInputDesktop(0, false, 0x0001); // DESKTOP_READOBJECTS
        if (inputDesk == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return GetDesktopName(inputDesk);
        }
        finally
        {
            CloseDesktop(inputDesk);
        }
    }

    private static string? GetDesktopName(IntPtr desktop)
    {
        if (desktop == IntPtr.Zero)
        {
            return null;
        }

        var buffer = new byte[512];
        if (!GetUserObjectInformationW(desktop, UoiName, buffer, (uint)buffer.Length, out var needed) || needed < 2)
        {
            return null;
        }

        var charCount = (int)(Math.Min(needed, (uint)buffer.Length) / 2);
        var text = Encoding.Unicode.GetString(buffer, 0, charCount * 2);
        var nul = text.IndexOf('\0');
        return nul >= 0 ? text[..nul] : text;
    }

    /// <summary>
    /// Spawns a child process as SYSTEM in the target interactive console
    /// session (e.g. Session 1). Must be called from a SYSTEM process (Session 0).
    /// Because the child has SYSTEM integrity in the console session's window
    /// station, its worker thread can OpenInputDesktop + SetThreadDesktop onto
    /// both Default (normal + elevated windows) and Winlogon (UAC consent.exe +
    /// LogonUI.exe lock/logon screen).
    /// </summary>
    public static int SpawnSystemWorkerInSession(string exePath, string arguments, uint sessionId)
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenAllAccess, out var ownToken))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "OpenProcessToken failed");
        }

        IntPtr workerToken = IntPtr.Zero;
        try
        {
            EnablePrivilege(ownToken, "SeTcbPrivilege");
            EnablePrivilege(ownToken, "SeAssignPrimaryTokenPrivilege");

            if (!DuplicateTokenEx(
                    ownToken,
                    TokenAllAccess,
                    IntPtr.Zero,
                    SecurityImpersonation,
                    TokenPrimary,
                    out workerToken))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "DuplicateTokenEx failed");
            }

            uint sid = sessionId;
            if (!SetTokenInformation(workerToken, TokenSessionId, ref sid, sizeof(uint)))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "SetTokenInformation(TokenSessionId) failed");
            }

            EnablePrivilege(workerToken, "SeDebugPrivilege");

            var si = new STARTUPINFOW
            {
                cb = Marshal.SizeOf<STARTUPINFOW>(),
                lpDesktop = @"winsta0\Default"
            };
            var commandLine = $"\"{exePath}\" {arguments}";
            var workDir = Path.GetDirectoryName(exePath) ?? Environment.SystemDirectory;

            if (!CreateProcessAsUserW(
                    workerToken,
                    null,
                    new StringBuilder(commandLine),
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    CreateNewProcessGroup | CreateNoWindow,
                    IntPtr.Zero,
                    workDir,
                    ref si,
                    out var pi))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateProcessAsUserW failed");
            }

            try
            {
                return (int)pi.dwProcessId;
            }
            finally
            {
                if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
                if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
            }
        }
        finally
        {
            if (workerToken != IntPtr.Zero) CloseHandle(workerToken);
            CloseHandle(ownToken);
        }
    }

    private static void EnablePrivilege(IntPtr token, string privilegeName)
    {
        if (!LookupPrivilegeValueW(null, privilegeName, out var luid))
        {
            return;
        }

        var tp = new TOKEN_PRIVILEGES
        {
            PrivilegeCount = 1,
            Luid = luid,
            Attributes = SePrivilegeEnabled
        };
        AdjustTokenPrivileges(token, false, ref tp, (uint)Marshal.SizeOf<TOKEN_PRIVILEGES>(), IntPtr.Zero, IntPtr.Zero);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public long Luid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public uint dwX;
        public uint dwY;
        public uint dwXSize;
        public uint dwYSize;
        public uint dwXCountChars;
        public uint dwYCountChars;
        public uint dwFillAttribute;
        public uint dwFlags;
        public ushort wShowWindow;
        public ushort cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetThreadDesktop(uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(IntPtr hDesktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr hDesktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetUserObjectInformationW(
        IntPtr hObj,
        int nIndex,
        byte[] pvInfo,
        uint nLength,
        out uint lpnLengthNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValueW(string? lpSystemName, string lpName, out long lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(
        IntPtr tokenHandle,
        bool disableAllPrivileges,
        ref TOKEN_PRIVILEGES newState,
        uint bufferLength,
        IntPtr previousState,
        IntPtr returnLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(
        IntPtr hExistingToken,
        uint dwDesiredAccess,
        IntPtr lpTokenAttributes,
        int impersonationLevel,
        int tokenType,
        out IntPtr phNewToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetTokenInformation(
        IntPtr tokenHandle,
        int tokenInformationClass,
        ref uint tokenInformation,
        uint tokenInformationLength);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUserW(
        IntPtr hToken,
        string? lpApplicationName,
        StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFOW lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);
}
