using System.Text.Json;

namespace WindowsInjector;

/// <summary>
/// Persists the listener port across runs. Uses C:\ProgramData\SkeletonKey
/// when available so the SYSTEM service and user tray share one setting,
/// falling back to %APPDATA%\SkeletonKey in unprivileged portable mode.
/// </summary>
internal static class Settings
{
    private const int DefaultPort = 12653;

    private static string SharedFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "SkeletonKey",
        "settings.json");

    private static string UserFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "SkeletonKey",
        "settings.json");

    public static int LoadPort()
    {
        foreach (var path in new[] { SharedFilePath, UserFilePath })
        {
            if (TryReadPort(path, out var port))
            {
                return port;
            }
        }

        return DefaultPort;
    }

    public static void SavePort(int port)
    {
        var json = JsonSerializer.Serialize(new { port });
        // Try shared ProgramData first (works when SYSTEM or elevated, or if
        // ProgramData\SkeletonKey exists and is writable), then always mirror
        // to user AppData in non-SYSTEM contexts.
        TryWrite(SharedFilePath, json);
        if (!SecureDesktop.IsSystem())
        {
            TryWrite(UserFilePath, json);
        }
    }

    private static bool TryReadPort(string path, out int port)
    {
        port = DefaultPort;
        try
        {
            if (!File.Exists(path)) return false;
            using var stream = File.OpenRead(path);
            var document = JsonDocument.Parse(stream);
            if (document.RootElement.TryGetProperty("port", out var portElement)
                && portElement.TryGetInt32(out var parsed)
                && parsed is > 0 and <= 65535)
            {
                port = parsed;
                return true;
            }
        }
        catch
        {
            // Ignore unreadable/corrupt file and try fallback.
        }
        return false;
    }

    private static void TryWrite(string path, string content)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }
            File.WriteAllText(path, content);
        }
        catch
        {
            // Non-fatal; fallback path handles unprivileged mode.
        }
    }
}
