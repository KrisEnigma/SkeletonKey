using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;

namespace WindowsInjector;

/// <summary>
/// Low-level SendInput injector shared by both the standalone InputListener
/// and the SYSTEM session worker (for UAC / Winlogon / elevated windows).
/// Supports real PS/2 Set-1 hardware scancodes (KEYEVENTF_SCANCODE), virtual
/// keys (for media keys / legacy clients), Unicode text fallback, and mouse
/// events. Tracks held keys and mouse buttons so ReleaseAllHeld() guarantees
/// nothing stays stuck on capture-end or disconnect.
/// </summary>
internal sealed class InputInjector
{
    private const int WheelDelta = 120;
    private const int XButton1 = 1;
    private const int XButton2 = 2;
    private const uint MapvkVkToVsc = 0;

    private static readonly HashSet<ushort> ExtendedVirtualKeys = new()
    {
        0x21, 0x22, 0x23, 0x24, // Prior/Next/End/Home
        0x25, 0x26, 0x27, 0x28, // Left/Up/Right/Down
        0x2D, 0x2E,             // Insert/Delete
        0x5B, 0x5C,             // LWin/RWin
        0xA5                    // RMENU (AltGr)
    };

    private readonly HashSet<(ushort Scan, bool Extended)> heldScancodes = new();
    private readonly HashSet<ushort> heldVirtualKeys = new();
    private readonly HashSet<int> heldMouseButtons = new();

    public void InjectMouseMove(int dx, int dy)
    {
        SendMouseInput(dx, dy, 0, MouseEventFlags.Move);
    }

    public void InjectMouseButton(int buttonNumber, bool isDown)
    {
        if (isDown)
        {
            heldMouseButtons.Add(buttonNumber);
        }
        else
        {
            heldMouseButtons.Remove(buttonNumber);
        }

        switch (buttonNumber)
        {
            case 0:
                SendMouseInput(0, 0, 0, isDown ? MouseEventFlags.LeftDown : MouseEventFlags.LeftUp);
                break;
            case 1:
                SendMouseInput(0, 0, 0, isDown ? MouseEventFlags.RightDown : MouseEventFlags.RightUp);
                break;
            case 2:
                SendMouseInput(0, 0, 0, isDown ? MouseEventFlags.MiddleDown : MouseEventFlags.MiddleUp);
                break;
            case 3:
                SendMouseInput(0, 0, XButton1, isDown ? MouseEventFlags.XDown : MouseEventFlags.XUp);
                break;
            case 4:
                SendMouseInput(0, 0, XButton2, isDown ? MouseEventFlags.XDown : MouseEventFlags.XUp);
                break;
        }
    }

    public void InjectMouseScroll(int horizontal, int vertical)
    {
        InjectWheel(horizontal * WheelDelta, vertical * WheelDelta);
    }

    /// <summary>
    /// High-resolution wheel units already in SendInput mouseData form
    /// (120 = one notch). Used for Mac trackpad pixel / fractional-line
    /// scrolling so small gestures aren't quantized away.
    /// </summary>
    public void InjectMouseScrollPrecise(int horizontal, int vertical)
    {
        InjectWheel(horizontal, vertical);
    }

    /// <summary>
    /// Pinch-to-zoom as Ctrl+wheel. <paramref name="notches"/> is the number
    /// of WHEEL_DELTA (120) steps; browsers ignore sub-notch deltas.
    /// </summary>
    public void InjectPinchZoom(int notches)
    {
        if (notches == 0)
        {
            return;
        }

        var ctrlHeld = heldScancodes.Contains((0x1D, false)) || heldScancodes.Contains((0x1D, true));
        if (!ctrlHeld)
        {
            InjectScancode(0x1D, extended: false, isDown: true);
        }

        InjectWheel(horizontal: 0, vertical: notches * WheelDelta);

        if (!ctrlHeld)
        {
            InjectScancode(0x1D, extended: false, isDown: false);
        }
    }

    private void InjectWheel(int horizontal, int vertical)
    {
        if (vertical != 0)
        {
            SendMouseInput(0, 0, vertical, MouseEventFlags.Wheel);
        }

        if (horizontal != 0)
        {
            SendMouseInput(0, 0, horizontal, MouseEventFlags.HWheel);
        }
    }

    /// <summary>
    /// Injects a real PS/2 Set-1 hardware scancode press or release via
    /// KEYEVENTF_SCANCODE. Works natively in games, DirectInput, RawInput,
    /// shortcuts, UAC prompts, and normal typing using Windows' active layout.
    /// </summary>
    public void InjectScancode(ushort scancode, bool extended, bool isDown)
    {
        var key = (scancode, extended);
        if (isDown)
        {
            heldScancodes.Add(key);
        }
        else
        {
            heldScancodes.Remove(key);
        }

        var flags = KeyEventFlags.Scancode | (isDown ? (KeyEventFlags)0 : KeyEventFlags.KeyUp);
        if (extended)
        {
            flags |= KeyEventFlags.ExtendedKey;
        }

        var input = new INPUT
        {
            Type = InputType.Keyboard,
            Data = new InputUnion
            {
                Keyboard = new KEYBDINPUT
                {
                    WVk = 0,
                    WScan = scancode,
                    DwFlags = (uint)flags,
                    Time = 0,
                    DwExtraInfo = IntPtr.Zero
                }
            }
        };

        SendInputChecked(new[] { input });
    }

    /// <summary>
    /// Injects a virtual-key press/release (used for media keys that have no
    /// Set-1 scancode, and for backwards compatibility with older clients).
    /// Also fills WScan via MapVirtualKeyW when available so apps inspecting
    /// the hardware scancode still see it.
    /// </summary>
    public void InjectVirtualKey(ushort virtualKey, bool isDown)
    {
        if (isDown)
        {
            heldVirtualKeys.Add(virtualKey);
        }
        else
        {
            heldVirtualKeys.Remove(virtualKey);
        }

        var flags = isDown ? (KeyEventFlags)0 : KeyEventFlags.KeyUp;
        if (ExtendedVirtualKeys.Contains(virtualKey))
        {
            flags |= KeyEventFlags.ExtendedKey;
        }

        var mappedScan = (ushort)(MapVirtualKeyW(virtualKey, MapvkVkToVsc) & 0xFF);
        var input = new INPUT
        {
            Type = InputType.Keyboard,
            Data = new InputUnion
            {
                Keyboard = new KEYBDINPUT
                {
                    WVk = virtualKey,
                    WScan = mappedScan,
                    DwFlags = (uint)flags,
                    Time = 0,
                    DwExtraInfo = IntPtr.Zero
                }
            }
        };

        SendInputChecked(new[] { input });
    }

    /// <summary>
    /// Types exact UTF-16 code units via KEYEVENTF_UNICODE (optional Mac-layout
    /// typing mode). Down+up are sent together on key-down so Qt apps (e.g.
    /// Telegram) don't mangle characters.
    /// </summary>
    public void InjectUnicodeText(string hexCodeUnits, bool isDown)
    {
        if (!isDown)
        {
            return;
        }

        var codeUnits = hexCodeUnits.Split(',', StringSplitOptions.RemoveEmptyEntries);
        var inputs = new INPUT[codeUnits.Length * 2];

        for (var i = 0; i < codeUnits.Length; i++)
        {
            var codeUnit = ushort.Parse(codeUnits[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            inputs[i * 2] = new INPUT
            {
                Type = InputType.Keyboard,
                Data = new InputUnion
                {
                    Keyboard = new KEYBDINPUT
                    {
                        WVk = 0,
                        WScan = codeUnit,
                        DwFlags = (uint)KeyEventFlags.Unicode,
                        Time = 0,
                        DwExtraInfo = IntPtr.Zero
                    }
                }
            };
            inputs[i * 2 + 1] = new INPUT
            {
                Type = InputType.Keyboard,
                Data = new InputUnion
                {
                    Keyboard = new KEYBDINPUT
                    {
                        WVk = 0,
                        WScan = codeUnit,
                        DwFlags = (uint)(KeyEventFlags.Unicode | KeyEventFlags.KeyUp),
                        Time = 0,
                        DwExtraInfo = IntPtr.Zero
                    }
                }
            };
        }

        SendInputChecked(inputs);
    }

    /// <summary>
    /// Releases every scancode, virtual key, and mouse button currently held.
    /// Called on capture-off and client disconnect so nothing stays stuck.
    /// </summary>
    public void ReleaseAllHeld()
    {
        var scancodes = heldScancodes.ToArray();
        heldScancodes.Clear();
        foreach (var (scan, ext) in scancodes)
        {
            try { InjectScancode(scan, ext, isDown: false); } catch { /* best-effort */ }
        }

        var vks = heldVirtualKeys.ToArray();
        heldVirtualKeys.Clear();
        foreach (var vk in vks)
        {
            try { InjectVirtualKey(vk, isDown: false); } catch { /* best-effort */ }
        }

        var buttons = heldMouseButtons.ToArray();
        heldMouseButtons.Clear();
        foreach (var btn in buttons)
        {
            try { InjectMouseButton(btn, isDown: false); } catch { /* best-effort */ }
        }
    }

    /// <summary>
    /// Executes one protocol input line (move, button, scroll, scrollpx, zoom,
    /// sc, vk, text, release-all). Returns true if handled.
    /// </summary>
    public bool ExecuteCommand(string command, string rest)
    {
        switch (command)
        {
            case "move":
            {
                var parts = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length >= 2)
                {
                    InjectMouseMove(
                        int.Parse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture),
                        int.Parse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture));
                }
                return true;
            }
            case "button":
            {
                var parts = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length >= 2)
                {
                    InjectMouseButton(
                        int.Parse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture),
                        parts[1].Equals("down", StringComparison.OrdinalIgnoreCase));
                }
                return true;
            }
            case "scroll":
            {
                var parts = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length >= 2)
                {
                    InjectMouseScroll(
                        int.Parse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture),
                        int.Parse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture));
                }
                return true;
            }
            case "scrollpx":
            {
                var parts = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length >= 2)
                {
                    InjectMouseScrollPrecise(
                        int.Parse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture),
                        int.Parse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture));
                }
                return true;
            }
            case "zoom":
            {
                var parts = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length >= 1)
                {
                    InjectPinchZoom(
                        int.Parse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture));
                }
                return true;
            }
            case "sc":
            {
                var parts = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length >= 3)
                {
                    var scan = ushort.Parse(parts[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    var extended = parts[1] == "1";
                    var isDown = parts[2].Equals("down", StringComparison.OrdinalIgnoreCase);
                    InjectScancode(scan, extended, isDown);
                }
                return true;
            }
            case "vk":
            {
                var parts = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length >= 2)
                {
                    InjectVirtualKey(
                        ushort.Parse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture),
                        parts[1].Equals("down", StringComparison.OrdinalIgnoreCase));
                }
                return true;
            }
            case "text":
            {
                var parts = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length >= 2)
                {
                    InjectUnicodeText(parts[0], parts[1].Equals("down", StringComparison.OrdinalIgnoreCase));
                }
                return true;
            }
            case "release-all":
                ReleaseAllHeld();
                return true;
            default:
                return false;
        }
    }

    private void SendMouseInput(int dx, int dy, int mouseData, MouseEventFlags flags)
    {
        var input = new INPUT
        {
            Type = InputType.Mouse,
            Data = new InputUnion
            {
                Mouse = new MOUSEINPUT
                {
                    Dx = dx,
                    Dy = dy,
                    MouseData = mouseData,
                    DwFlags = (int)flags,
                    Time = 0,
                    DwExtraInfo = IntPtr.Zero
                }
            }
        };

        SendInputChecked(new[] { input });
    }

    private static void SendInputChecked(INPUT[] inputs)
    {
        if (inputs.Length == 0)
        {
            return;
        }

        var size = Marshal.SizeOf<INPUT>();
        var sent = SendInput((uint)inputs.Length, inputs, size);
        if (sent == 0)
        {
            // When the active input desktop switches (Default <-> Winlogon for
            // UAC consent.exe or lock/logon LogonUI.exe), SendInput on the old
            // desktop returns 0. Attach this thread to the current input desktop
            // and retry once; steady-state calls pay zero extra syscall cost.
            if (SecureDesktop.EnsureInputDesktop(out _))
            {
                sent = SendInput((uint)inputs.Length, inputs, size);
            }
        }

        if (sent == 0)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    [Flags]
    private enum MouseEventFlags
    {
        Move = 0x0001,
        LeftDown = 0x0002,
        LeftUp = 0x0004,
        RightDown = 0x0008,
        RightUp = 0x0010,
        MiddleDown = 0x0020,
        MiddleUp = 0x0040,
        XDown = 0x0080,
        XUp = 0x0100,
        Wheel = 0x0800,
        HWheel = 0x1000
    }

    [Flags]
    private enum KeyEventFlags : uint
    {
        ExtendedKey = 0x0001,
        KeyUp = 0x0002,
        Unicode = 0x0004,
        Scancode = 0x0008
    }

    private enum InputType
    {
        Mouse = 0,
        Keyboard = 1
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public InputType Type;
        public InputUnion Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public MOUSEINPUT Mouse;

        [FieldOffset(0)]
        public KEYBDINPUT Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int Dx;
        public int Dy;
        public int MouseData;
        public int DwFlags;
        public int Time;
        public IntPtr DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort WVk;
        public ushort WScan;
        public uint DwFlags;
        public int Time;
        public IntPtr DwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint uCode, uint uMapType);
}
