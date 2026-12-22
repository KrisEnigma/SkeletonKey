using System.Globalization;
using System.Windows.Forms;

namespace WindowsInjector;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        int? cliPortOverride = null;
        var startMinimized = false;
        var runService = false;
        var runWorker = false;
        var workerPipe = WorkerHost.DefaultPipeName;
        string? serviceAction = null;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "--minimized" or "-minimized" or "/minimized" or "--tray" or "-tray" or "/tray")
            {
                startMinimized = true;
            }
            else if (arg is "--service" or "-service" or "/service")
            {
                runService = true;
            }
            else if (arg is "--worker" or "-worker" or "/worker")
            {
                runWorker = true;
            }
            else if (arg is "--pipe" && i + 1 < args.Length)
            {
                workerPipe = args[++i];
            }
            else if (arg is "--install-service" or "-install-service" or "/install-service")
            {
                serviceAction = "install";
            }
            else if (arg is "--uninstall-service" or "-uninstall-service" or "/uninstall-service")
            {
                serviceAction = "uninstall";
            }
            else if (int.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPort))
            {
                cliPortOverride = parsedPort;
            }
        }

        // Headless SYSTEM service (Session 0) or session-local SYSTEM worker:
        // must NOT initialize WinForms / UI handles on the injection thread.
        if (runService)
        {
            return ServiceHost.Run(cliPortOverride);
        }

        if (runWorker)
        {
            return WorkerHost.Run(workerPipe);
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        if (serviceAction is not null)
        {
            RunServiceAction(serviceAction);
            return 0;
        }

        Application.Run(new TrayApplicationContext(cliPortOverride, startMinimized));
        return 0;
    }

    private static void RunServiceAction(string action)
    {
        if (!SecureDesktop.IsElevated())
        {
            ServiceInstaller.TryRelaunchElevated(action == "install" ? "--install-service" : "--uninstall-service");
            return;
        }

        try
        {
            if (action == "install")
            {
                ServiceInstaller.Install();
                MessageBox.Show(
                    "SkeletonKey UAC service installed and started.\n\n"
                    + "SkeletonKey can now click UAC prompts, drive elevated admin windows, "
                    + "and type on the Windows lock/logon screen.\n\n"
                    + "Keep the tray app running for clipboard sync and status.",
                    "SkeletonKey UAC Service",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
            else
            {
                ServiceInstaller.Uninstall();
                MessageBox.Show(
                    "SkeletonKey UAC service was removed.",
                    "SkeletonKey UAC Service",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "SkeletonKey UAC Service", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
