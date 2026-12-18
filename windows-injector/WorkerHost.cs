using System.IO.Pipes;
using System.Text;

namespace WindowsInjector;

/// <summary>
/// Headless session-local SYSTEM input worker spawned by ServiceHost in the
/// active console session (e.g. Session 1). Because this process runs as
/// NT AUTHORITY\SYSTEM in the console session's window station and its
/// injection thread owns no windows or hooks, SecureDesktop.EnsureInputDesktop
/// can switch seamlessly between Default (normal + elevated admin windows) and
/// Winlogon (UAC consent.exe prompts + LogonUI.exe lock/logon screen).
/// </summary>
internal static class WorkerHost
{
    public const string DefaultPipeName = "SkeletonKeyWorker";

    public static int Run(string pipeName)
    {
        var injector = new InputInjector();
        // Attach to whichever desktop is currently active right away so the
        // very first command after boot/lock/UAC lands immediately.
        SecureDesktop.EnsureInputDesktop(out _);

        while (true)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.In, PipeOptions.None);
                pipe.Connect(timeout: 5000);

                using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: true);
                while (pipe.IsConnected)
                {
                    var line = reader.ReadLine();
                    if (line is null)
                    {
                        break;
                    }

                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    if (line == "quit")
                    {
                        injector.ReleaseAllHeld();
                        return 0;
                    }

                    var space = line.IndexOf(' ');
                    var command = space < 0 ? line : line[..space];
                    var rest = space < 0 ? "" : line[(space + 1)..].TrimStart();

                    try
                    {
                        injector.ExecuteCommand(command, rest);
                    }
                    catch
                    {
                        // Non-fatal: e.g. brief desktop transition frame.
                    }
                }

                injector.ReleaseAllHeld();
            }
            catch
            {
                injector.ReleaseAllHeld();
                // If the parent service exited, wait briefly and retry; the
                // service supervises our lifetime and kills stale workers on
                // console session switches.
                Thread.Sleep(250);
            }
        }
    }
}
