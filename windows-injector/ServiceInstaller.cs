using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Windows.Forms;

namespace WindowsInjector;

/// <summary>
/// Installs or uninstalls the SkeletonKey SYSTEM boot service
/// ("SkeletonKeyService") and copies SkeletonKey.exe into a locked
/// C:\ProgramData\SkeletonKey directory so SYSTEM never executes from a
/// user-writable folder.
/// </summary>
internal static class ServiceInstaller
{
    public const string ServiceTaskName = "SkeletonKeyService";
    public const string TrayTaskName = "SkeletonKeyTray";
    public static string InstallDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "SkeletonKey");
    public static string InstalledExePath => Path.Combine(InstallDir, "SkeletonKey.exe");

    public static bool IsServiceInstalled()
    {
        try
        {
            using var proc = Process.Start(NewProcess("schtasks", $"/Query /TN \"{ServiceTaskName}\""));
            if (proc is null) return false;
            proc.WaitForExit(4000);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsServiceRunning()
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", ServiceHost.TrayPipeName, PipeDirection.InOut);
            pipe.Connect(timeout: 250);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryRelaunchElevated(string argument)
    {
        try
        {
            var exe = Environment.ProcessPath ?? Application.ExecutablePath;
            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = argument,
                UseShellExecute = true,
                Verb = "runas"
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void Install()
    {
        Directory.CreateDirectory(InstallDir);

        // Stop any running service first so we can overwrite the binary cleanly.
        RunBestEffort("schtasks", $"/End /TN \"{ServiceTaskName}\"");
        Thread.Sleep(500);

        var sourceExe = Environment.ProcessPath ?? Application.ExecutablePath;
        if (!string.Equals(Path.GetFullPath(sourceExe), Path.GetFullPath(InstalledExePath), StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(sourceExe, InstalledExePath, overwrite: true);
        }

        // Lock down C:\ProgramData\SkeletonKey and the executable so only
        // SYSTEM and Administrators can modify it (standard users can read/exec).
        RunChecked("icacls", $"\"{InstallDir}\" /grant:r \"SYSTEM:(OI)(CI)F\" \"Administrators:(OI)(CI)F\" \"Users:(OI)(CI)RX\" /inheritance:r", "icacls directory");

        // Ensure current port is saved to ProgramData settings.
        var port = Settings.LoadPort();
        Settings.SavePort(port);

        // Register the SYSTEM boot task via PowerShell ScheduledTasks cmdlets
        // (schtasks /xml rejects ServiceAccount).
        var escapedExe = InstalledExePath.Replace("'", "''");
        var escapedDir = InstallDir.Replace("'", "''");
        var ps = $@"
$ErrorActionPreference = 'Stop'
$action = New-ScheduledTaskAction -Execute '{escapedExe}' -Argument '--service' -WorkingDirectory '{escapedDir}'
$trigger = New-ScheduledTaskTrigger -AtStartup
$principal = New-ScheduledTaskPrincipal -UserId 'S-1-5-18' -LogonType ServiceAccount -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Seconds 0) -RestartInterval (New-TimeSpan -Minutes 1) -RestartCount 999
Register-ScheduledTask -TaskName '{ServiceTaskName}' -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force -Description 'SkeletonKey SYSTEM input service (supports elevated windows, UAC prompts, and lock/logon screen).' | Out-Null
Start-ScheduledTask -TaskName '{ServiceTaskName}'
";
        RunPowerShell(ps, "Register SkeletonKeyService");
    }

    public static void Uninstall()
    {
        RunBestEffort("schtasks", $"/End /TN \"{ServiceTaskName}\"");
        Thread.Sleep(400);
        RunBestEffort("schtasks", $"/Delete /TN \"{ServiceTaskName}\" /F");
        RunBestEffort("schtasks", $"/Delete /TN \"{TrayTaskName}\" /F");
    }

    private static void RunPowerShell(string script, string label)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        RunChecked("powershell.exe", $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}", label);
    }

    private static void RunChecked(string fileName, string arguments, string label)
    {
        using var proc = Process.Start(NewProcess(fileName, arguments))
            ?? throw new InvalidOperationException($"{label}: failed to start {fileName}.");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(20000);
        if (proc.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            throw new InvalidOperationException($"{label} failed: {detail.Trim()}");
        }
    }

    private static void RunBestEffort(string fileName, string arguments)
    {
        try
        {
            using var proc = Process.Start(NewProcess(fileName, arguments));
            proc?.WaitForExit(5000);
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    private static ProcessStartInfo NewProcess(string fileName, string arguments) => new()
    {
        FileName = fileName,
        Arguments = arguments,
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true
    };
}
