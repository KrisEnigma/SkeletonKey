using System.Net;
using System.Net.Sockets;
using System.Text;

namespace WindowsInjector;

/// <summary>
/// Standalone TCP listener used when SkeletonKey runs without the SYSTEM
/// service installed. Delegates all SendInput calls to InputInjector (supporting
/// real hardware scancodes, virtual keys, Unicode fallback, and stuck-key
/// release on capture-off or disconnect).
/// </summary>
internal sealed class InputListener
{
    private readonly object gate = new();
    private readonly object writeGate = new();
    private readonly InputInjector injector = new();
    private TcpListener? tcpListener;
    private CancellationTokenSource? cts;
    private NetworkStream? activeStream;
    private TcpClient? activeClient;
    private volatile bool capturing;

    public const int MaxClipboardUtf8Bytes = 512 * 1024;

    public int Port { get; private set; }

    public event Action<int>? Listening;
    public event Action? ClientConnected;
    public event Action? ClientDisconnected;
    public event Action<bool>? CapturingChanged;
    public event Action<string>? ClipboardReceived;
    /// <summary>Mac asked for the PC clipboard right now (Stop handoff).</summary>
    public event Action? ClipboardRequested;
    public event Action<string>? StatusMessage;
    public event Action<string>? ErrorOccurred;

    public void Start(int port)
    {
        lock (gate)
        {
            StopLocked();

            Port = port;
            var localCts = new CancellationTokenSource();
            cts = localCts;

            TcpListener server;
            try
            {
                server = new TcpListener(IPAddress.Any, port);
                server.Start();
            }
            catch (Exception ex)
            {
                ErrorOccurred?.Invoke($"Couldn't listen on port {port}: {ex.Message}");
                return;
            }

            tcpListener = server;
            Listening?.Invoke(port);
            Task.Run(() => AcceptLoop(server, localCts.Token));
        }
    }

    public void Stop()
    {
        lock (gate)
        {
            StopLocked();
        }
    }

    private void StopLocked()
    {
        cts?.Cancel();
        cts = null;
        try
        {
            tcpListener?.Stop();
        }
        catch
        {
            // Listener may already be stopped/disposed.
        }
        tcpListener = null;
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
                capturing = false;
                ClientConnected?.Invoke();
                StatusMessage?.Invoke("Client connected");

                try
                {
                    HandleClient(client, token);
                }
                catch (Exception ex)
                {
                    StatusMessage?.Invoke($"Connection error: {ex.Message}");
                }
                finally
                {
                    capturing = false;
                    injector.ReleaseAllHeld();
                    lock (writeGate)
                    {
                        activeStream = null;
                        activeClient = null;
                    }
                    ClientDisconnected?.Invoke();
                    StatusMessage?.Invoke("Client disconnected");
                }
            }
        }
    }

    private void HandleClient(TcpClient client, CancellationToken token)
    {
        var stream = client.GetStream();
        lock (writeGate)
        {
            activeClient = client;
            activeStream = stream;
        }

        var buffer = new byte[8192];
        var pending = new MemoryStream();

        try
        {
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
                        HandleLine(line);
                    }
                    else
                    {
                        pending.WriteByte(b);
                        if (pending.Length > MaxClipboardUtf8Bytes * 2)
                        {
                            pending.SetLength(0);
                            StatusMessage?.Invoke("clipboard: discarded oversized inbound line");
                        }
                    }
                }
            }
        }
        finally
        {
            lock (writeGate)
            {
                if (ReferenceEquals(activeStream, stream))
                {
                    activeStream = null;
                    activeClient = null;
                }
            }
        }
    }

    public void SendClipboard(string text)
    {
        if (string.IsNullOrEmpty(text)) return;

        var utf8 = Encoding.UTF8.GetBytes(text);
        if (utf8.Length > MaxClipboardUtf8Bytes)
        {
            StatusMessage?.Invoke($"clipboard: skipped oversized local paste ({utf8.Length} bytes)");
            return;
        }

        var line = "clipboard " + Convert.ToBase64String(utf8) + "\n";
        SendRaw(Encoding.UTF8.GetBytes(line));
        StatusMessage?.Invoke($"clipboard: sent {utf8.Length} bytes to Mac");
    }

    private void SendRaw(byte[] payload)
    {
        lock (writeGate)
        {
            var client = activeClient;
            if (client is null || !client.Connected)
            {
                StatusMessage?.Invoke("clipboard: send skipped (no client)");
                return;
            }

            try
            {
                client.Client.Send(payload, SocketFlags.None);
            }
            catch (Exception ex)
            {
                StatusMessage?.Invoke($"clipboard send error: {ex.Message}");
            }
        }
    }

    private void HandleLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;

        var space = line.IndexOf(' ');
        var command = space < 0 ? line : line[..space];
        var rest = space < 0 ? "" : line[(space + 1)..].TrimStart();

        try
        {
            switch (command)
            {
                case "capturing":
                {
                    var parts = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (parts.Length >= 1)
                    {
                        capturing = parts[0].Equals("on", StringComparison.OrdinalIgnoreCase);
                        if (!capturing)
                        {
                            injector.ReleaseAllHeld();
                        }
                        CapturingChanged?.Invoke(capturing);
                    }
                    break;
                }
                case "clipboard-request":
                    ClipboardRequested?.Invoke();
                    break;
                case "clipboard":
                    if (!string.IsNullOrEmpty(rest))
                    {
                        HandleClipboardCommand(rest);
                    }
                    break;
                case "heartbeat":
                    break;
                default:
                    if (capturing && injector.ExecuteCommand(command, rest))
                    {
                        break;
                    }
                    if (!capturing && command is "move" or "button" or "scroll" or "scrollpx" or "zoom" or "sc" or "vk" or "text")
                    {
                        break;
                    }
                    StatusMessage?.Invoke($"Unhandled command: {command}");
                    break;
            }
        }
        catch (Exception ex)
        {
            StatusMessage?.Invoke($"Injection error: {ex.Message}");
        }
    }

    private void HandleClipboardCommand(string encoded)
    {
        byte[] payload;
        try
        {
            payload = Convert.FromBase64String(encoded);
        }
        catch (FormatException)
        {
            StatusMessage?.Invoke("clipboard: ignored invalid payload");
            return;
        }

        if (payload.Length == 0 || payload.Length > MaxClipboardUtf8Bytes)
        {
            StatusMessage?.Invoke("clipboard: ignored empty/oversized payload");
            return;
        }

        string text;
        try
        {
            text = Encoding.UTF8.GetString(payload);
        }
        catch (DecoderFallbackException)
        {
            StatusMessage?.Invoke("clipboard: ignored non-utf8 payload");
            return;
        }

        ClipboardReceived?.Invoke(text);
    }
}
