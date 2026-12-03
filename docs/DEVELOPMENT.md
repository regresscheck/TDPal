# Development

## Build

```powershell
.\build.ps1                        # bin\TDPal.exe (C# compiler included with Windows, .NET Framework 4.8)
.\installer\build-installer.ps1    # also installer\Output\TDPal-<version>-setup.exe and .sha256 (needs Inno Setup 6)
.\update.ps1                       # as administrator: stop the running copy, rebuild, restart
```

The version comes from `VERSION`. Releases are built by GitHub Actions; see [RELEASING.md](RELEASING.md).

## Layout

- `src/`: the app. Panel rows are described in `src/PanelRows.cs`: a new setting is a new row (slider, choice, toggle, action, info, note), and the panel lays it out and handles input.
- `installer/`: Inno Setup script, the page shown before installing, and the build script.
- `.github/workflows/build.yml`: build on every push, draft release for `v*` tags.

## Hardware interfaces

| Feature | Interface |
|---|---|
| Mode, PL1, PL2 | Acer EC, HID feature report `0xA0` on `ACPI\1025174B` |
| Fans | WMI `AcerGamingFunction` (`SetGamingFanBehavior`, `SetGamingFanSpeed`) |
| CPU boost | Windows power plan, "maximum processor state" (`PROCTHROTTLEMAX` and its two per-class variants) through `powrprof.dll` |
| Charge limit | WMI `BatteryControl` (`GetBatteryHealthControlStatus`, `SetBatteryHealthControl`), function 1 "health mode" |
| FPS cap | Intel IGCL `ctlGetSet3DFeature` `FRAME_LIMIT` (global) in `ControlLib.dll` |
| Rumble | Controller vendor HID `0502:F901`, usage page `0xFFA0` |
| FPS counter | ETW: DXGI and D3D9 `Present_Start`, counted per process |
| Predator button | Controller `0502:F901` MI_02 Col04, input report `37 81 FF` |
| Game input: Block | Controller gamepad mode on the same vendor HID: `0x26` reads it, `0x24 <mode> <M-keys>` sets it (1 XInput, 4 Desktop) |
| Status header | RAPL energy counter, Acer `GetGamingSysInfo`, WMI `BatteryStatus` |

## Behaviour

- **Power limits** apply in Manual only. Limits written into a preset (tried with Quiet, whose fans can stop) are stored and read back by the EC but were measured not to be enforced, so TDPal leaves the presets alone. In Manual the fans start at about 42 °C whatever the fan setting.
- **CPU boost off** writes 99 % as the active power plan's maximum processor state (all three core classes, AC and battery), so the CPU stops using turbo frequencies; it works in every mode and does not limit the GPU. Measured in Quiet: all cores busy 45 W → 12.6 W; a light 2D game 12 W → 3 W and a 3D title scene 17 W → 14 W, both at an unchanged frame rate. Values below 99 % saved almost nothing more in games, so there is only a switch. The plan's "maximum processor frequency" is not used: something on the device rewrites it on AC within seconds. What each plan had before is kept in `settings.ini` (`cpu_max_<plan>_<n>`) and written back when boost is turned on.
- **Charge limit** (System tab) is the firmware's own setting: while it is on, charging stops at 80 %. The firmware keeps it across restarts, so TDPal stores nothing: it reads the state at start and each time the panel opens, writes only when the switch is used, and shows what the device reports afterwards. The row is hidden if the device does not offer the function. Exit and uninstall leave it alone. Measured on the charger at 80 %: off starts charging (60 W) within 10 s, on stops it within 5 s.
- **Drift check:** every ~6 s the EC's mode and Manual's limits are compared with the profile and re-applied if something else changed them (Acer's service does this). With CPU boost off the power plan is checked the same way.
- **Background work:** sensors (power, temperature, fan speed, battery) are read every 2 s only while the panel is open or the fans are on a custom speed (for the fan guard). With the screen off and no custom fan speed only the drift check runs, once a minute.
- **Fan guard:** with custom fan speeds, fans go to Auto at 65 °C on Acer's CPU sensor and back at 55 °C (or above 15 W CPU power when there is no temperature).
- **Limits:** PL1 8–40 W, PL2 at least PL1, up to 65 W.
- **Exit** sets fans to Auto, restores the FPS cap from before TDPal first ran and turns CPU boost back on; the power mode stays. Killing the process skips this; uninstalling still does it.
- **Predator button with the screen off:** the press only turns the screen on, like the power button; the panel stays closed. Windows offers no documented way to light the screen from Modern Standby other than an alarm notification, so this uses `NtPowerInformation` level 77 (display burst), found by testing. A burst alone lasts about 25 s, so a one-pixel mouse move (and back) follows once the screen is on; Windows then applies its normal screen timeout.
- **Game input while open** (System tab): XInput can't be withheld from a game, so there are three levels.
  - *Shared:* the panel never takes focus and the game gets every press too.
  - *Focus:* the panel takes the foreground while it is open and hands it back on close. Games that ignore the controller in the background stop reacting; some keep reading it, and exclusive-fullscreen games minimize.
  - *Block* (default): the controller is switched to its Desktop mode and the game keeps the foreground. The controller stays connected but reports nothing through XInput; the d-pad arrives as arrow keys, A as left click and B as right click, and every other button sends nothing. Low-level hooks swallow those keys and clicks, turn them back into button presses for the panel (`src/PadCapture.cs`), and the controller is switched back when the panel closes. LB / RB don't work then: the tab strip is a focus stop above the first row.
- Settings and `tdpal.log` are in `%LOCALAPPDATA%\TDPal`.
- `trace_input=1` in `settings.ini` (read at start) logs the window messages around touch and mouse drags.

## Command-line switches

Used by the installer. The exe always runs as administrator.

| Switch | What it does |
|---|---|
| `--exit` | Ask the running TDPal to exit normally; exit code 1 if it is still running after 20 s |
| `--cleanup` | `--exit`, remove the sign-in task, turn Acer's service back on if TDPal turned it off, reset fans, the FPS cap and CPU boost |
| `--startup on` / `off` | Create or remove the sign-in task |
| `--check-device` | Exit code 0 on an Acer Predator Atlas 8 |

## Known limits

- The panel doesn't show over exclusive fullscreen games, only borderless and windowed.
- "Game input while open": Focus minimizes exclusive-fullscreen games, pauses some others, and doesn't stop games that read the controller in the background. With Block only the d-pad, A and B work in the panel, the left stick moves the mouse pointer, and a game that reads the keyboard or mouse through raw input still sees those arrow keys and clicks.
- The FPS cap applies to DirectX 9 and 11 games only; the FPS counter doesn't see Vulkan or OpenGL.
