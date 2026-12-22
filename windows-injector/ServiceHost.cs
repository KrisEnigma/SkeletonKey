using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Windows.Forms;

namespace WindowsInjector;

/// <summary>
/// Boot-time Session 0 SYSTEM service (--service). Owns the Mac TCP listener,
/// spawns and supervises the session-local SYSTEM input worker in the active
/// console session (so SendInput reaches normal windows, elevated admin
/// windows, UAC consent.exe prompts, and the LogonUI.exe lock/logon screen),
/// and exposes a local Named Pipe (SkeletonKeyTray) so the user's tray UI can
/// show live status, edit the port, and bridge the user's clipboard.
/// </summary>
internal sealed class ServiceHost
{
    public const string TrayPipeName = "SkeletonKeyTray";
    private const string WorkerPipeName = WorkerHost.DefaultPipeName;

    private readonly object tcpGate = new();
    private readonly object tcpWriteGate = new();
    private readonly object workerGate = new();
    private readonly object trayGate = new();

    private TcpListener? tcpListener;
    private CancellationTokenSource? listenerCts;
    private TcpClient? activeMacClient;

    private StreamWriter? workerWriter;
    private StreamWriter? trayWriter;

    private int port;
    private volatile bool listening;
    private volatile bool connected;
    private volatile bool capturing;
    private string? lastError;

    private int? workerPid;
    private uint workerSessionId = 0xFFFFFFFF;

    public static int Run(int? cliPortOverride)
    {
        var host = new ServiceHost();
        host.Start(cliPortOverride ?? Settings.LoadPort());
        Thread.Sleep(Timeout.Infinite);
        return 0;
    }

    private void Start(int initialPort)
    {
        Task.Run(WorkerPipeLoop);
        Task.Run(WorkerSupervisorLoop);
        Task.Run(TrayPipeLoop);
        StartTcpListener(initialPort);
    }

    private void StartTcpListener(int newPort)
    {
        lock (tcpGate)
        {
            listenerCts?.Cancel();
            listenerCts = null;
            try { tcpListener?.Stop(); } catch { }
            tcpListener = null;

            port = newPort;
            var cts = new CancellationTokenSource();
            listenerCts = cts;

            try
            {
                var server = new TcpListener(IPAddress.Any, newPort);
                server.Start();
                tcpListener = server;
                listening = true;
                lastError = null;
                BroadcastStateToTray();
                Task.Run(() => AcceptLoop(server, cts.Token));
            }
            catch (Exception ex)
            {
                listening = false;
                lastError = $"Couldn't listen on port {newPort}: {ex.Message}";
                BroadcastStateToTray();
            }
        }
    }

    private void AcceptLoop(TcpListener server, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = server.AcceptTcpClient();
            }
            catch
            {
                break;
            }

            using (client)
            {
                client.NoDelay = true;
                connected = true;
                capturing = false;
                BroadcastStateToTray();

                try
                {
                    HandleMacClient(client, token);
                }
                catch
                {
                    // Connection dropped; clean up below.
                }
                finally
                {
                    capturing = false;
                    connected = false;
                    SendToWorker("release-all");
                    lock (tcpWriteGate)
                    {
                        if (ReferenceEquals(activeMacClient, client))
                        {
                            activeMacClient = null;
                        }
                    }
                    BroadcastStateToTray();
                }
            }
        }
    }

    private void HandleMacClient(TcpClient client, CancellationToken token)
    {
        var stream = client.GetStream();
        lock (tcpWriteGate)
        {
            activeMacClient = client;
        }

        var buffer = new byte[8192];
        var pending = new MemoryStream();

        while (!token.IsCancellationRequested)
        {
            int read;
            try
            {
                read = stream.Read(buffer, 0, buffer.Length);
            }
            catch
            {
                break;
            }

            if (read <= 0)
            {
                break;
            }

            for (var i = 0; i < read; i++)
            {
                var b = buffer[i];
                if (b == (byte)'\n')
                {
                    var lineBytes = pending.ToArray();
                    pending.SetLength(0);
                    if (lineBytes.Length == 0) continue;

                    var length = lineBytes.Length;
                    if (lineBytes[length - 1] == (byte)'\r') length--;

                    var line = Encoding.UTF8.GetString(lineBytes, 0, length);
                    HandleMacLine(line);
                }
                else
                {
                    pending.WriteByte(b);
                    if (pending.Length > InputListener.MaxClipboardUtf8Bytes * 2)
                    {
                        pending.SetLength(0);
                    }
                }
            }
        }
    }

    private void HandleMacLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        var space = line.IndexOf(' ');
        var command = space < 0 ? line : line[..space];
        var rest = space < 0 ? "" : line[(space + 1)..].TrimStart();

        switch (command)
        {
            case "capturing":
            {
                var parts = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length >= 1)
                {
                    var next = parts[0].Equals("on", StringComparison.OrdinalIgnoreCase);
                    capturing = next;
                    if (!next)
                    {
                        SendToWorker("release-all");
                    }
                    BroadcastStateToTray();
                }
                break;
            }
            case "clipboard":
            case "clipboard-request":
                SendToTray(line);
                break;
            case "move":
            case "button":
            case "scroll":
            case "scrollpx":
            case "zoom":
            case "sc":
            case "vk":
            case "text":
                if (capturing)
                {
                    SendToWorker(line);
                }
                break;
            case "heartbeat":
                break;
        }
    }

    private void SendToMac(string line)
    {
        var payload = Encoding.UTF8.GetBytes(line + "\n");
        lock (tcpWriteGate)
        {
            var client = activeMacClient;
            if (client is null || !client.Connected)
            {
                return;
            }
            try
            {
                client.Client.Send(payload, SocketFlags.None);
            }
            catch
            {
                // Mac disconnected mid-send.
            }
        }
    }

    // --- Worker pipe & console-session supervisor ---------------------------

    private void WorkerPipeLoop()
    {
        while (true)
        {
            try
            {
                var security = new PipeSecurity();
                security.AddAccessRule(new PipeAccessRule(
                    new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                    PipeAccessRights.FullControl,
                    AccessControlType.Allow));
                security.AddAccessRule(new PipeAccessRule(
                    new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                    PipeAccessRights.FullControl,
                    AccessControlType.Allow));

                using var pipe = NamedPipeServerStreamAcl.Create(
                    WorkerPipeName,
                    PipeDirection.Out,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.None,
                    inBufferSize: 4096,
                    outBufferSize: 65536,
                    security);

                pipe.WaitForConnection();
                using var writer = new StreamWriter(pipe, Encoding.UTF8, bufferSize: 4096, leaveOpen: true)
                {
                    AutoFlush = true
                };

                lock (workerGate)
                {
                    workerWriter = writer;
                }

                // Wait until the worker disconnects (session change or crash).
                while (pipe.IsConnected)
                {
                    Thread.Sleep(500);
                }
            }
            catch
            {
                Thread.Sleep(250);
            }
            finally
            {
                lock (workerGate)
                {
                    workerWriter = null;
                }
            }
        }
    }

    private void SendToWorker(string line)
    {
        lock (workerGate)
        {
            if (workerWriter is null)
            {
                return;
            }
            try
            {
                workerWriter.WriteLine(line);
            }
            catch
            {
                workerWriter = null;
            }
        }
    }

    private void WorkerSupervisorLoop()
    {
        var exePath = Environment.ProcessPath ?? Application.ExecutablePath;
        while (true)
        {
            try
            {
                var activeSession = SecureDesktop.GetActiveConsoleSessionId();
                if (activeSession != 0xFFFFFFFF)
                {
                    var needsSpawn = false;
                    if (workerPid is null || workerSessionId != activeSession)
                    {
                        needsSpawn = true;
                    }
                    else
                    {
                        try
                        {
                            using var proc = Process.GetProcessById(workerPid.Value);
                            if (proc.HasExited)
                            {
                                needsSpawn = true;
                            }
                        }
                        catch
                        {
                            needsSpawn = true;
                        }
                    }

                    if (needsSpawn)
                    {
                        TerminateWorkerIfRunning();
                        workerPid = SecureDesktop.SpawnSystemWorkerInSession(
                            exePath,
                            $"--worker --pipe {WorkerPipeName}",
                            activeSession);
                        workerSessionId = activeSession;
                    }
                }
            }
            catch
            {
                // Transient error during boot / session transition; retry next tick.
            }

            Thread.Sleep(500);
        }
    }

    private void TerminateWorkerIfRunning()
    {
        if (workerPid is not int pid)
        {
            return;
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Already exited.
        }
        finally
        {
            workerPid = null;
        }
    }

    // --- Tray UI IPC pipe (status + clipboard + port edit) ------------------

    private void TrayPipeLoop()
    {
        while (true)
        {
            try
            {
                var security = new PipeSecurity();
                security.AddAccessRule(new PipeAccessRule(
                    new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                    PipeAccessRights.FullControl,
                    AccessControlType.Allow));
                security.AddAccessRule(new PipeAccessRule(
                    new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                    PipeAccessRights.FullControl,
                    AccessControlType.Allow));
                security.AddAccessRule(new PipeAccessRule(
                    new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                    PipeAccessRights.ReadWrite,
                    AccessControlType.Allow));

                using var pipe = NamedPipeServerStreamAcl.Create(
                    TrayPipeName,
                    PipeDirection.InOut,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    inBufferSize: 65536,
                    outBufferSize: 65536,
                    security);

                pipe.WaitForConnection();

                using var writer = new StreamWriter(pipe, Encoding.UTF8, bufferSize: 4096, leaveOpen: true)
                {
                    AutoFlush = true
                };
                using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: true);

                lock (trayGate)
                {
                    trayWriter = writer;
                }

                BroadcastStateToTray();

                while (pipe.IsConnected)
                {
                    var line = reader.ReadLine();
                    if (line is null)
                    {
                        break;
                    }
                    HandleTrayLine(line);
                }
            }
            catch
            {
                Thread.Sleep(250);
            }
            finally
            {
                lock (trayGate)
                {
                    trayWriter = null;
                }
            }
        }
    }

    private void HandleTrayLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        var space = line.IndexOf(' ');
        var command = space < 0 ? line : line[..space];
        var rest = space < 0 ? "" : line[(space + 1)..].TrimStart();

        switch (command)
        {
            case "clipboard":
                if (!string.IsNullOrEmpty(rest))
                {
                    SendToMac($"clipboard {rest}");
                }
                break;
            case "set-port":
                if (int.TryParse(rest, out var newPort) && newPort is > 0 and <= 65535)
                {
                    Settings.SavePort(newPort);
                    StartTcpListener(newPort);
                }
                break;
        }
    }

    private void BroadcastStateToTray()
    {
        var err = string.IsNullOrEmpty(lastError)
            ? ""
            : Convert.ToBase64String(Encoding.UTF8.GetBytes(lastError));
        SendToTray($"state {(listening ? 1 : 0)} {(connected ? 1 : 0)} {(capturing ? 1 : 0)} {port} {err}");
    }

    private void SendToTray(string line)
    {
        lock (trayGate)
        {
            if (trayWriter is null)
            {
                return;
            }
            try
            {
                trayWriter.WriteLine(line);
            }
            catch
            {
                trayWriter = null;
            }
        }
    }
}
