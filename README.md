# FanControl.MoliEc

A [FanControl](https://github.com/Rem0o/FanControl.Releases) plugin for the **Acer Chromebox CXI5 (Google `Moli` / `Brask` board running MrChromebox Full UEFI BIOS)** that reads ChromeOS EC sensors and takes over fan speed control on Windows.

## Background

FanControl on Windows relies on LibreHardwareMonitor (LHM) to access hardware sensors. Although LHM already bundles the ChromeOS EC PawnIO module (`LpcCrOSEC.bin`), `Moli` is missing from its board allowlist, so the CXI5 cannot see EC temperatures or fan RPM, nor control the fan in FanControl.

This plugin loads the `LpcCrOSEC` module directly through the PawnIO driver (reusing the signed module embedded inside FanControl's own `LibreHardwareMonitorLib.dll` at runtime, with no extra binaries required), communicates with the ChromeOS EC, and registers temperature, RPM, and duty-cycle control sensors with FanControl.

## Features & Sensor List

| Type | Name | Sensor ID | Source / Protocol |
| :--- | :--- | :--- | :--- |
| Temperature | `EC SSD` | `moli-ec/ssd-temp` | EC memmap `0x00` (`°C = raw + 200 - 273`; values `>= 0xFC` are treated as invalid) |
| Temperature | `EC CPU VR` | `moli-ec/cpu-vr-temp` | EC memmap `0x01` |
| Temperature | `EC DIMM` | `moli-ec/dimm-temp` | EC memmap `0x02` |
| Fan Speed | `EC Fan` | `moli-ec/fan-rpm` | EC memmap `0x10-0x11` (little-endian `uint16`; `0xFFFF` = no fan, `0xFFFE` = stalled, reported as `0`) |
| Control | `EC Fan (duty)` | `moli-ec/fan-duty` | `EC_CMD_PWM_SET_FAN_DUTY (0x24 v0)`, `0–100%`; implements `IPluginControlSensor2` for automatic pairing with `EC Fan` |

### Restoring EC Automatic Fan Control (`Reset`)

In ChromeOS EC firmware (`common/fan.c`):
- Sending `duty = 0%` calls `set_enabled(fan, 0)` and disables the fan;
- Sending `EC_CMD_THERMAL_AUTO_FAN_CTRL (0x52 v0)` alone only re-sets the thermal control flag and does **not** re-enable the fan, which can leave it stuck stopped (`0xFFFE`) when returning from `0%` to automatic control.

To avoid this, the plugin's `Reset()` first sends `EC_CMD_PWM_SET_FAN_TARGET_RPM (0x21 v0, rpm = 1)` to trigger `set_enabled(fan, 1)` again, and immediately follows it with `0x52 v0` to hand control back to the EC's automatic thermal control loop.

## Requirements

- **Hardware**: Acer Chromebox CXI5 (Google `Moli`), MrChromebox Full UEFI BIOS
- **OS**: Windows 10 / 11 x64
- **Software**:
  - [FanControl](https://github.com/Rem0o/FanControl.Releases) (verified on v288 / .NET 10)
  - **PawnIO driver** (installed automatically by FanControl during setup or when low-level hardware monitoring is first enabled)
  - FanControl must run as Administrator or in `FanControl Service` mode (accessing `\\?\GLOBALROOT\Device\PawnIO` requires elevation)

## Installation

> **Note**: After downloading the `.dll` from GitHub, Windows may attach a Mark of the Web (`Zone.Identifier`). Right-click `FanControl.MoliEc.dll` → **Properties** → check **Unblock** → **OK** first, or FanControl will fail to load it.

Choose either method:

1. **Install via FanControl UI (Recommended)**
   - Open FanControl → Settings / Sensor Settings → Plugins → click **Install plugin**;
   - Select `FanControl.MoliEc.dll` from this repository;
   - Refresh sensors or restart FanControl.
2. **Manual Copy**
   - Copy `FanControl.MoliEc.dll` into FanControl's `Plugins\` folder (default: `C:\Program Files (x86)\FanControl\Plugins\`);
   - Restart FanControl.

> **Naming Rule**: When scanning plugins, FanControl enforces the `FanControl.<Name>.dll` filename format (it must start with `FanControl` and use three dot-separated segments). Do not rename the file arbitrarily.

## Building from Source

No Visual Studio or .NET SDK is required—you can build directly with the built-in Windows .NET Framework `csc.exe`:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

If FanControl is not installed in the default `C:\Program Files (x86)\FanControl` directory, pass the path explicitly:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1 -FanControlDir "D:\Tools\FanControl"
```

The build output is written directly to `FanControl.MoliEc.dll` in the current directory.

## Known Behavior & Notes

- **Duty cycle readout in auto mode**: The Moli EC does not implement `EC_CMD_PWM_GET_FAN_DUTY (0x27)` (it returns `-1`), so when manual control is off or after `Reset()`, the percentage readout for `EC Fan (duty)` is `null` (blank). This is expected; once manual control is enabled, it displays the currently applied duty cycle.
- **Waking from sleep / hibernation**: The ChromeOS EC automatically switches back to EC thermal control on `HOOK_CHIPSET_RESUME`. If your custom fan curve does not resume immediately after wake, enable refresh/delayed refresh on wake in FanControl settings.
- **Troubleshooting logs**: The plugin logs messages prefixed with `[MoliEc]` via `IPluginLogger` (including PawnIO open/load status and Win32 error codes), so you can inspect load issues directly in FanControl's log.
- **Other Chromebook / Chromebox models**: Other ChromeOS EC devices (such as some Brya / Brask family boards) that use the standard EC memmap should theoretically work as well, though the temperature sensor names (`SSD` / `CPU VR` / `DIMM`) and count in this plugin are hard-coded based on testing on `Moli`.

## Directory Structure

```text
FanControl.MoliEc/
├── MoliEcFanControl.cs    # Plugin source (single file, zero external NuGet dependencies)
├── FanControl.MoliEc.dll  # Prebuilt plugin DLL
├── build.ps1              # One-step local build script
├── .gitignore
├── LICENSE                # MIT License
└── README.md
```

## License

[MIT](LICENSE)