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
| FPS cap | Intel IGCL `ctlGetSet3DFeature` `FRAME_LIMIT` (global) in `ControlLib.dll` |
| Rumble | Controller vendor HID `0502:F901`, usage page `0xFFA0` |
| FPS counter | ETW: DXGI and D3D9 `Present_Start`, counted per process |
| Predator button | Controller `0502:F901` MI_02 Col04, input report `37 81 FF` |
| Game input: Block | Controller gamepad mode on the same vendor HID: `0x26` reads it, `0x24 <mode> <M-keys>` sets it (1 XInput, 4 Desktop) |
| Status header | RAPL energy counter, Acer `GetGamingSysInfo`, WMI `BatteryStatus` |

## Behaviour

- **Power limits** apply in Manual only. Limits written into a preset (tried with Quiet, whose fans can stop) are stored and read back by the EC but were measured not to be enforced, so TDPal leaves the presets alone. In Manual the fans start at about 42 °C whatever the fan setting.
- **Drift check:** every ~6 s the EC's mode and Manual's limits are compared with the profile and re-applied if something else changed them (Acer's service does this).
- **Fan guard:** with custom fan speeds, fans go to Auto at 65 °C on Acer's CPU sensor and back at 55 °C (or above 15 W CPU power when there is no temperature).
- **Limits:** PL1 8–40 W, PL2 at least PL1, up to 65 W.
- **Exit** sets fans to Auto and restores the FPS cap from before TDPal first ran; the power mode stays. Killing the process skips this; uninstalling still does it.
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
| `--cleanup` | `--exit`, remove the sign-in task, turn Acer's service back on if TDPal turned it off, reset fans and the FPS cap |
| `--startup on` / `off` | Create or remove the sign-in task |
| `--check-device` | Exit code 0 on an Acer Predator Atlas 8 |

## Known limits

- The panel doesn't show over exclusive fullscreen games, only borderless and windowed.
- "Game input while open": Focus minimizes exclusive-fullscreen games, pauses some others, and doesn't stop games that read the controller in the background. With Block only the d-pad, A and B work in the panel, the left stick moves the mouse pointer, and a game that reads the keyboard or mouse through raw input still sees those arrow keys and clicks.
- The FPS cap applies to DirectX 9 and 11 games only; the FPS counter doesn't see Vulkan or OpenGL.
