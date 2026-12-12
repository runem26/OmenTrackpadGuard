# OmenTrackpadGuard

Software fix for the HP OMEN 16 touchpad lag, stutter, and freeze bug (`ELAN0751`).

## The problem

Many HP OMEN 16 laptops have a grounding/static issue on the touchpad. After using it for a bit, the cursor starts lagging, jumping around, or stops responding completely until you toggle the touchpad off and back on with `Fn+F11`.

The permanent hardware fix is opening the laptop to add grounding tape around the trackpad. If you don't want to open your laptop, this app runs in the background and automates the `Fn+F11` reset right after you lift your finger so static doesn't have time to build up.

## What it does

- Lives in the Windows system tray and runs a fast reset automatically right after you lift your finger.
- Detects mid-swipe freezes and recovers automatically; pressing `F9` forces an immediate manual reset anytime.
- Ignores USB and Bluetooth mice, pauses resets while you are typing, and waits longer after two-finger scrolling so gestures aren't cut off.
- Gives you a small tray window and a local page at `http://127.0.0.1:17510/` to tweak timing, change the hotkey, or check the reset log.

## Compatibility

- Windows 10 or Windows 11
- HP OMEN 16 with an `ELAN0751` touchpad

To check if you have this touchpad: open Device Manager, expand **Human Interface Devices**, open **I2C HID Device** > **Details** > **Hardware Ids**, and look for `ELAN0751`. Other touchpads won't be detected unless you change the device filter in `TouchpadHardwareEngine.cs`.

## Download (recommended)

1. Go to the [Releases](https://github.com/runem26/OmenTrackpadGuard/releases/latest) page and download `OmenTrackpadGuard-v*-win-x64.zip`.
2. Extract the zip (keep `OmenTrackpadGuard.exe` and the `wwwroot` folder together) and run `OmenTrackpadGuard.exe`.

No separate `.NET` install is needed — the release zip is self-contained and built automatically via [GitHub Actions](https://github.com/runem26/OmenTrackpadGuard/actions) on a clean Windows runner with a `SHA256SUMS.txt` checksum.

Because the `.exe` is not signed with a paid code-signing certificate, Windows SmartScreen may show *"Windows protected your PC"* on first launch (click **More info** > **Run anyway**, or build it yourself from source below).

## Build from source

1. Install the [.NET 7 SDK](https://dotnet.microsoft.com/download/dotnet/7.0).
2. Download or clone this repo, open PowerShell in the folder, and build:

```powershell
dotnet build -c Release
```

3. Run `Launch-OmenTrackpadGuard.bat` (opens the settings window) or `Start-SilentBackground.vbs` (starts quietly in the tray).

Closing or minimizing the window hides it to the tray. Autostart with Windows can be toggled from the tray icon menu or `http://127.0.0.1:17510/`.

To remove it: right-click the tray icon, uncheck **Start Automatically with Windows**, click **Quit**, and delete the folder.

## Safety and privacy

- No third-party dependencies or NuGet packages (standard .NET 7 only — see `OmenTrackpadGuard.csproj`), so you can inspect the few C# files and build it yourself.
- Completely offline. No internet requests, telemetry, or auto-updater. The optional web UI binds only to `127.0.0.1` on your machine.
- Does not require administrator rights and never touches drivers, BIOS, or Windows system files. It only saves `config.json` in its own folder and, if you turn on autostart, a standard user startup entry under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`.
- Does not log keystrokes. It listens to raw input only to pause resets while you type — on keyboard events it just records a timestamp (`_lastKeyboardTick` in `TouchpadHardwareEngine.cs`) and ignores what key was pressed.

## How it works (technical)

The app reads raw HID packets from the `ELAN0751` digitizer (`Col03`) and performs a Windows Precision Touchpad toggle (`Ctrl+Win+F24`) combined with direct I2C `Col04` feature-report recalibration (`ACPI\ELAN0751`), escalating reset hold duration if a static lockup persists. Because the root cause is hardware static/grounding, software can't clear static mid-drag while your finger stays down — lifting your finger briefly or pressing `F9` resets the sensor.
