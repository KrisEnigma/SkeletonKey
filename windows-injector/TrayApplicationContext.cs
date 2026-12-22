using System.Drawing;
using System.Text;
using System.Windows.Forms;

namespace WindowsInjector;

/// <summary>
/// Owns the tray icon, the settings window, clipboard bridging, and either:
/// - Service mode: connects to the running SYSTEM service (SkeletonKeyService)
///   over Named Pipe for full UAC / elevated window / lock-screen support; or
/// - Standalone mode: runs an in-process InputListener (portable double-click).
/// </summary>
internal sealed class TrayApplicationContext : ApplicationContext
{
    private readonly InputListener listener = new();
    private readonly ServiceTrayClient serviceClient = new();
    private readonly bool useServiceMode;
    private readonly NotifyIcon trayIcon;
    private readonly SettingsForm settingsForm;
    private readonly ToolStripMenuItem statusMenuItem;
    private readonly ToolStripMenuItem uacMenuItem;
    private readonly System.Windows.Forms.Timer clipboardTimer = new() { Interval = 300 };
    private string? suppressClipboardText;
    private string? lastSentClipboardText;
    private bool capturing;

    public TrayApplicationContext(int? cliPortOverride, bool startMinimized = false)
    {
        useServiceMode = ServiceInstaller.IsServiceRunning() || ServiceInstaller.IsServiceInstalled();

        settingsForm = new SettingsForm(ApplyPortChange);
        _ = settingsForm.Handle;

        statusMenuItem = new ToolStripMenuItem("Starting…") { Enabled = false };
        uacMenuItem = BuildUacMenuItem();
        var openItem = new ToolStripMenuItem("Open SkeletonKey", null, (_, _) => ShowSettings());
        var quitItem = new ToolStripMenuItem("Quit", null, (_, _) => ExitApplication());

        var menu = new ContextMenuStrip();
        menu.Items.Add(statusMenuItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(openItem);
        menu.Items.Add(uacMenuItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(quitItem);

        trayIcon = new NotifyIcon
        {
            Icon = TrayIcons.CreateBadged(Color.Red),
            Text = $"SkeletonKey {AppVersion.Display}",
            Visible = true,
            ContextMenuStrip = menu
        };
        trayIcon.DoubleClick += (_, _) => ShowSettings();

        clipboardTimer.Tick += (_, _) => PollClipboard();

        if (useServiceMode)
        {
            serviceClient.StateReceived += (listening, connected, isCapturing, port, error) =>
                RunOnUiThread(() => UpdateState(listening, connected, isCapturing, port, error));
            serviceClient.ServiceConnectionChanged += isConnected =>
                RunOnUiThread(() =>
                {
                    settingsForm.UpdateUacStatus(isConnected);
                    if (!isConnected)
                    {
                        UpdateState(false, false, false, serviceClient.Port, "Waiting for UAC service…");
                    }
                });
            serviceClient.ClipboardReceived += text =>
                RunOnUiThread(() => ApplyRemoteClipboard(text));
            serviceClient.ClipboardRequested += () =>
            {
                if (settingsForm.InvokeRequired)
                {
                    settingsForm.Invoke(new Action(FlushClipboardToMac));
                }
                else
                {
                    FlushClipboardToMac();
                }
            };

            settingsForm.UpdateUacStatus(true);
            serviceClient.Start();
            if (cliPortOverride is int p)
            {
                Settings.SavePort(p);
                serviceClient.RequestPortChange(p);
            }
        }
        else
        {
            listener.Listening += port =>
                RunOnUiThread(() => UpdateState(listening: true, connected: false, capturing: false, port: port));
            listener.ClientConnected += () =>
                RunOnUiThread(() => UpdateState(listening: true, connected: true, capturing: false, port: listener.Port));
            listener.ClientDisconnected += () =>
                RunOnUiThread(() => UpdateState(listening: true, connected: false, capturing: false, port: listener.Port));
            listener.CapturingChanged += isCapturing =>
                RunOnUiThread(() => UpdateState(listening: true, connected: true, capturing: isCapturing, port: listener.Port));
            listener.ClipboardReceived += text =>
                RunOnUiThread(() => ApplyRemoteClipboard(text));
            listener.ClipboardRequested += () =>
            {
                if (settingsForm.InvokeRequired)
                {
                    settingsForm.Invoke(new Action(FlushClipboardToMac));
                }
                else
                {
                    FlushClipboardToMac();
                }
            };
            listener.ErrorOccurred += message =>
                RunOnUiThread(() => UpdateState(listening: false, connected: false, capturing: false, port: listener.Port, error: message));

            settingsForm.UpdateUacStatus(false);
            var startPort = cliPortOverride ?? Settings.LoadPort();
            listener.Start(startPort);
        }

        if (startMinimized)
        {
            settingsForm.ShowInTaskbar = false;
        }
        else
        {
            settingsForm.Show();
        }
    }

    private ToolStripMenuItem BuildUacMenuItem()
    {
        var installed = ServiceInstaller.IsServiceInstalled();
        return new ToolStripMenuItem(
            installed ? "Uninstall UAC Service…" : "Install UAC Service…",
            null,
            (_, _) =>
            {
                var arg = installed ? "--uninstall-service" : "--install-service";
                if (ServiceInstaller.TryRelaunchElevated(arg))
                {
                    ExitApplication();
                }
            });
    }

    private void ApplyPortChange(int port)
    {
        if (useServiceMode)
        {
            serviceClient.RequestPortChange(port);
        }
        else
        {
            listener.Start(port);
        }
    }

    private void RunOnUiThread(Action action)
    {
        if (!settingsForm.IsDisposed)
        {
            settingsForm.BeginInvoke((MethodInvoker)(() => action()));
        }
    }

    private void UpdateState(bool listening, bool connected, bool capturing, int port, string? error = null)
    {
        var color = !listening ? Color.Red : capturing ? Color.LimeGreen : Color.Orange;
        var oldIcon = trayIcon.Icon;
        trayIcon.Icon = TrayIcons.CreateBadged(color);
        if (!ReferenceEquals(oldIcon, TrayIcons.AppIcon))
        {
            oldIcon?.Dispose();
        }

        var statusText = error
            ?? (capturing ? "Capturing" : connected ? "Connected (idle)" : listening ? $"Listening on {port}" : "Stopped");
        trayIcon.Text = $"SkeletonKey {AppVersion.Display}: {statusText}";
        statusMenuItem.Text = statusText;

        settingsForm.UpdateStatus(listening, port, connected, capturing, error);
        SetClipboardWatchEnabled(capturing);
    }

    private void SetClipboardWatchEnabled(bool enabled)
    {
        var wasCapturing = capturing;
        capturing = enabled;
        if (enabled)
        {
            if (!clipboardTimer.Enabled)
            {
                clipboardTimer.Start();
            }
            if (!wasCapturing)
            {
                PollClipboard(force: true);
            }
        }
        else
        {
            clipboardTimer.Stop();
        }
    }

    private void ApplyRemoteClipboard(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        try
        {
            suppressClipboardText = text;
            lastSentClipboardText = text;
            Clipboard.SetText(text, TextDataFormat.UnicodeText);
        }
        catch (Exception)
        {
            suppressClipboardText = null;
        }
    }

    private void FlushClipboardToMac()
    {
        PollClipboard(force: true);
    }

    private void PollClipboard() => PollClipboard(force: false);

    private void PollClipboard(bool force)
    {
        try
        {
            if (!Clipboard.ContainsText(TextDataFormat.UnicodeText) && !Clipboard.ContainsText())
            {
                return;
            }

            var text = Clipboard.ContainsText(TextDataFormat.UnicodeText)
                ? Clipboard.GetText(TextDataFormat.UnicodeText)
                : Clipboard.GetText();
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            if (!force && (text == suppressClipboardText || text == lastSentClipboardText))
            {
                return;
            }

            if (force && text == suppressClipboardText)
            {
                return;
            }

            if (Encoding.UTF8.GetByteCount(text) > InputListener.MaxClipboardUtf8Bytes)
            {
                return;
            }

            lastSentClipboardText = text;
            suppressClipboardText = null;
            if (useServiceMode)
            {
                serviceClient.SendClipboard(text);
            }
            else
            {
                listener.SendClipboard(text);
            }
        }
        catch (Exception)
        {
            // Clipboard busy / unavailable this tick.
        }
    }

    private void ShowSettings()
    {
        settingsForm.Present();
    }

    private void ExitApplication()
    {
        clipboardTimer.Stop();
        trayIcon.Visible = false;
        serviceClient.Stop();
        listener.Stop();
        Application.Exit();
    }
}
