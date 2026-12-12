# OmenTrackpadGuard

Small Windows tray utility for HP OMEN 16 laptops with the `ELAN0751` I2C Precision Touchpad.

These pads commonly build up static/grounding drift that makes the cursor lag, jump, or freeze until you toggle the touchpad off and back on (`Fn+F11`). This tool watches raw HID input from the `ELAN0751` digitizer and automatically triggers a reset (`Ctrl+Win+F24` + direct I2C `Col04` recalibration) right after you lift your finger, plus a watchdog if the sensor stalls mid-swipe.

## Requirements

- Windows 10 or 11
- HP OMEN 16 with an `ELAN0751` I2C touchpad
- [.NET 7 SDK](https://dotnet.microsoft.com/download/dotnet/7.0) to build (or .NET 7 Desktop Runtime to run a built binary)

## Build and run

```powershell
dotnet build -c Release
dotnet run -c Release
```

Once built, you can also start it with `Launch-OmenTrackpadGuard.bat` or silently in the background via `Start-SilentBackground.vbs`.

## Usage

- Runs from the system tray; closing or minimizing the control window hides it to the tray.
- Open the tray menu or go to `http://127.0.0.1:17510/` for live telemetry, timing settings, and reset logs.
- Press `F9` (configurable) to force an immediate touchpad reset.
- External USB/Bluetooth mice are ignored. Resets pause while typing and wait longer after multi-finger gestures so scrolling isn't interrupted.
- Settings are saved to `config.json` next to the executable. Windows autostart can be toggled from the tray menu or web UI.

## Notes

- Targets `ELAN0751` HID collections (`Col03`/`Col04`) and `ACPI\ELAN0751`. Other hardware will not be detected unless you change the device filter in `TouchpadHardwareEngine.cs`.
- This is a software workaround for a hardware grounding/ESD issue.
