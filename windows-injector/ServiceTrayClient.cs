using System.IO.Pipes;
using System.Text;

namespace WindowsInjector;

/// <summary>
/// Connects the user-session tray UI to the running SkeletonKey SYSTEM service
/// over the SkeletonKeyTray Named Pipe. Receives live status + remote clipboard
/// pushes and forwards local clipboard pushes + port edits back to the service.
/// </summary>
internal sealed class ServiceTrayClient
{
    private readonly object writeGate = new();
    private CancellationTokenSource? cts;
    private StreamWriter? writer;

    public int Port { get; private set; } = Settings.LoadPort();
    public bool ConnectedToService { get; private set; }

    public event Action<bool, bool, bool, int, string?>? StateReceived;
    public event Action<string>? ClipboardReceived;
    public event Action? ClipboardRequested;
    public event Action<bool>? ServiceConnectionChanged;

    public void Start()
    {
        Stop();
        var localCts = new CancellationTokenSource();
        cts = localCts;
        Task.Run(() => PipeLoop(localCts.Token));
    }

    public void Stop()
    {
        cts?.Cancel();
        cts = null;
        lock (writeGate)
        {
            writer = null;
        }
    }

    public void RequestPortChange(int port)
    {
        Port = port;
        SendLine($"set-port {port}");
    }

    public void SendClipboard(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var utf8 = Encoding.UTF8.GetBytes(text);
        if (utf8.Length > InputListener.MaxClipboardUtf8Bytes) return;
        SendLine("clipboard " + Convert.ToBase64String(utf8));
    }

    private void SendLine(string line)
    {
        lock (writeGate)
        {
            if (writer is null) return;
            try
            {
                writer.WriteLine(line);
            }
            catch
            {
                writer = null;
            }
        }
    }

    private void PipeLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", ServiceHost.TrayPipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                pipe.Connect(timeout: 1500);

                using var localWriter = new StreamWriter(pipe, Encoding.UTF8, bufferSize: 4096, leaveOpen: true)
                {
                    AutoFlush = true
                };
                using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: true);

                lock (writeGate)
                {
                    writer = localWriter;
                }

                ConnectedToService = true;
                ServiceConnectionChanged?.Invoke(true);

                while (!token.IsCancellationRequested && pipe.IsConnected)
                {
                    var line = reader.ReadLine();
                    if (line is null) break;
                    HandleLine(line);
                }
            }
            catch
            {
                // Service restarting or not yet ready.
            }
            finally
            {
                lock (writeGate)
                {
                    writer = null;
                }
                if (ConnectedToService)
                {
                    ConnectedToService = false;
                    ServiceConnectionChanged?.Invoke(false);
                }
            }

            if (!token.IsCancellationRequested)
            {
                Thread.Sleep(500);
            }
        }
    }

    private void HandleLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        var space = line.IndexOf(' ');
        var command = space < 0 ? line : line[..space];
        var rest = space < 0 ? "" : line[(space + 1)..].TrimStart();

        switch (command)
        {
            case "state":
            {
                var parts = rest.Split(' ', 5);
                if (parts.Length >= 4)
                {
                    var listening = parts[0] == "1";
                    var connected = parts[1] == "1";
                    var capturing = parts[2] == "1";
                    if (int.TryParse(parts[3], out var p) && p > 0)
                    {
                        Port = p;
                    }
                    string? error = null;
                    if (parts.Length >= 5 && !string.IsNullOrEmpty(parts[4]))
                    {
                        try { error = Encoding.UTF8.GetString(Convert.FromBase64String(parts[4])); } catch { }
                    }
                    StateReceived?.Invoke(listening, connected, capturing, Port, error);
                }
                break;
            }
            case "clipboard":
            {
                if (!string.IsNullOrEmpty(rest))
                {
                    try
                    {
                        var payload = Convert.FromBase64String(rest);
                        if (payload.Length > 0 && payload.Length <= InputListener.MaxClipboardUtf8Bytes)
                        {
                            ClipboardReceived?.Invoke(Encoding.UTF8.GetString(payload));
                        }
                    }
                    catch { }
                }
                break;
            }
            case "clipboard-request":
                ClipboardRequested?.Invoke();
                break;
        }
    }
}
