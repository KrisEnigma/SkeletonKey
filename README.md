<p align="center">
  <img src="assets/MenuBarIcon.png" alt="SkeletonKey" width="128">
</p>

# SkeletonKey

Share a Mac keyboard and mouse with a Windows PC on your desk. The PC runs a
small listener; the Mac connects out. No installer, no account, no inbound
holes on the Mac. Handy when the work laptop won't let you install a real
KVM or remote-desktop agent.

## Quick start

```bash
sh build-mac-app.sh
# -> build/SkeletonKey.app
```

```powershell
powershell -ExecutionPolicy Bypass -File build-windows-app.ps1
# -> windows-injector\publish\SkeletonKey.exe
```

1. Run `SkeletonKey.exe` on the PC (listens on `12653` by default).
2. Open `SkeletonKey.app` on the Mac. Grant **Accessibility** and **Input
   Monitoring**. Input Monitoring has no prompt; turn it on under Privacy &
   Security if keys don't forward.
3. Set **Endpoint** to `pc-hostname-or-ip:12653`, then **Start Forwarding**
   (or **⌘⌥K**).

While forwarding, Mac input drives the PC. Stop with the same button or
hotkey. Status colors: orange = idle / connecting, green = active, red =
error.

## Day to day

| | |
| --- | --- |
| Hotkey | Default **⌘⌥K**. Unlock the row to record a new combo (needs ⌘ ⌥ ⌃ or ⇧). |
| ⌘ as Ctrl | Enable **Invert ⌘ and ⌃** for Mac-style copy/paste on Windows. |
| Keypresses | Sends real PS/2 Set-1 hardware scancodes by default (games, key-hold, Alt+letter, media keys). Enable **Use Mac layout for typing** if your Mac and Windows keyboard layouts differ. |
| Mouse / Scroll | Adjust **Mouse speed** (`0.4×`–`2.5×`) or **Invert scroll direction** in the Mac window. |
| Clipboard | Plain text both ways while forwarding; flushed on Start/Stop. |
| Remote PC | `ngrok tcp 12653`, then point the Mac at the ngrok `host:port`. |
| Windows tray | Close hides to tray. Port is under Edit / Apply. |
| UAC / Admin / Lock screen | Run `powershell -ExecutionPolicy Bypass -File install-service.ps1` as Administrator (or tray → **Install UAC Service…**). Runs a SYSTEM service that switches seamlessly onto the Winlogon secure desktop for UAC prompts (`consent.exe`), elevated admin apps, and the Windows lock/logon screen (`LogonUI.exe`). |
| Login (tray) | Shortcut target: `"...\SkeletonKey.exe" --minimized` (auto-installed by `install-service.ps1`). |

## Limits

- UAC / Lock screen without service: if you run `SkeletonKey.exe` standalone without installing the UAC service, Windows blocks `SendInput` to elevated apps and the Winlogon secure desktop. Install the service once to lift this limit.
- Anti-cheat games: hardware scancodes work in standard games (WASD, key-hold, etc.), though kernel anti-cheats that block all `SendInput` injection may still ignore software input.
- No Mission Control / brightness keys (Volume, Mute, Play/Pause, Next, Previous are forwarded).
- Unauthenticated TCP. Use a LAN or a tunnel you trust; don't expose the port.

## Build notes

Mac builds use a stable local **SkeletonKey Dev** cert so TCC grants survive
rebuilds. Windows day-to-day: `dotnet run --project .\windows-injector`.
