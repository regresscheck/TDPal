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
| CPU boost | Windows power plan, "maximum processor state" (`PROCTHROTTLEMAX` and its two per-class variants) and, when boost is on, "processor performance boost mode" (`PERFBOOSTMODE`) through `powrprof.dll` |
| Charge limit | WMI `BatteryControl` (`GetBatteryHealthControlStatus`, `SetBatteryHealthControl`), function 1 "health mode" |
| Refresh rate | `EnumDisplaySettings` / `ChangeDisplaySettingsEx` (`CDS_UPDATEREGISTRY`) on the primary display |
| FPS cap | Intel IGCL `ctlGetSet3DFeature` `FRAME_LIMIT` (global) in `ControlLib.dll` |
| Rumble, stick lights, back buttons | Controller vendor HID `0502:F901`, usage page `0xFFA0`: its stored profile (`src/PadVibration.cs`) |
| Brightness | WMI `WmiMonitorBrightness` / `WmiMonitorBrightnessMethods` |
| Volume, mute, mic mute, sound output | Core Audio (`IMMDeviceEnumerator`, `IAudioEndpointVolume`), output switch through `IPolicyConfig` |
| Touch keyboard | `ITipInvocation` (TabTip.exe), falling back to `osk.exe` |
| FPS counter | ETW: DXGI and D3D9 `Present_Start`, counted per process |
| Predator button | Controller `0502:F901` MI_02 Col04, input report `37 81 FF` |
| Other controllers | XInput `XInputGetState`; `XInputGetCapabilitiesEx` (`xinput1_4` ordinal 108, undocumented) for the USB IDs that tell the built-in one apart |
| Presses while open: Panel only | Controller gamepad mode on the same vendor HID: `0x26` reads it, `0x24 <mode> <M-keys>` sets it (1 XInput, 4 Desktop) |
| Status header | RAPL energy counter, Acer `GetGamingSysInfo`, WMI `BatteryStatus` |

## Behaviour

- **Power limits** apply in Manual only. Limits written into a preset (tried with Quiet, whose fans can stop) are stored and read back by the EC but were measured not to be enforced, so TDPal leaves the presets alone. In Manual the fans start at about 42 °C whatever the fan setting.
- **Own settings per game:** one profile, Default, is in force unless a running app has its own settings. With an app in front the profile chip at the top left becomes a choice of two, "Default" and the app's name (tap one; with the controller go up from the tab strip, then left / right or A). Choosing the app makes a copy of Default for it (`profiles\game-<process name>.ini`), and from then on mode, power limits, CPU boost, fans and the FPS cap are saved there while it is in force. An app is known by its process name, looked up from the foreground window on the 2 s tick and when the panel opens. Its settings come into force when it is in front and stay until it exits or another app with own settings comes to the front; alt-tabbing to something without own settings changes nothing, so the EC and the power plan are not rewritten on every focus change. Choosing Default again puts Default back and keeps the file (`own=0`), so choosing the app later brings its earlier values back. If another game with own settings is still running behind an app without them, the left half of the chip shows that game's name, since its settings are the ones in force. Everything else in the panel is shared; the section headers say "Saved to <name>" (blue while a game's settings are in force) or "All games". Windows' own shell processes are never offered, and UWP apps hosted by `ApplicationFrameHost` are not recognised.
- **CPU boost off** writes 99 % as the active power plan's maximum processor state (all three core classes, AC and battery), so the CPU stops using turbo frequencies; it works in every mode and does not limit the GPU. Measured in Quiet: all cores busy 45 W → 12.6 W; a light 2D game 12 W → 3 W and a 3D title scene 17 W → 14 W, both at an unchanged frame rate. Values below 99 % saved almost nothing more in games, so there is only a switch. The plan's "maximum processor frequency" is not used: something on the device rewrites it on AC within seconds. What each plan had before is kept in `settings.ini` (`cpu_max_<plan>_<n>`) and written back when boost is turned on.
- **CPU boost on** also checks the active plan's boost mode: 0 (disabled) keeps the CPU at its base speed even at 100 % maximum state. Other tuning tools set it and can leave it behind when removed, so TDPal writes 2 (Aggressive, the Balanced plan's default) in its place, on AC and battery, and logs it. Other modes are left alone, and the 0 is not put back on exit.
- **Charge limit** (System tab) is the firmware's own setting: while it is on, charging stops at 80 %. The firmware keeps it across restarts, so TDPal stores nothing: it reads the state at start and each time the panel opens, writes only when the switch is used, and shows what the device reports afterwards. The row is hidden if the device does not offer the function. Exit and uninstall leave it alone. Measured on the charger at 80 %: off starts charging (60 W) within 10 s, on stops it within 5 s.
- **Rumble** is saved in the controller, not by TDPal: it is read at start and each time the panel opens and written only when a slider or the type is changed. `tdpal.log` notes each write and any value that something else changed (Acer's software keeps a strength setting of its own).
- **Stick lights** (Controller tab) are saved in the controller too. Brightness goes from 0 (off) to 100 in finer steps at the dim end than Acer offers (Acer's lowest is 25). A change is written to the controller's memory at once, so the lights follow a slider drag, and saved to its flash once the changes stop for 1.5 s. Choosing a colour replaces an effect set in PredatorSense with that one colour; brightness alone keeps the effect.
- **Back buttons** (Controller tab): M1 is the right back button as the Atlas is held, M2 the left. Each can act as a gamepad button, a keyboard key (optionally held with Ctrl, Shift, Alt and Win), a media key or a mouse button, held for as long as the back button is held; or play the macro set in PredatorSense, or do nothing. A key with modifiers uses the record's five key slots, modifiers first: the controller presses them together. The choice is written to the button's record in the controller's profile and saved to flash, so it works without TDPal; the macro itself is never changed, so "Acer macro" brings it back. The choices open as a grid over the tabs and the list (`RowType.Choice`), with Gamepad, Keyboard, Media and Mouse pages; keyboard groups fold so that one is open at a time.
- **Screen and sound** (Quick tab): brightness, volume and the buttons below them use Windows' own settings, so TDPal stores none of them and changes made elsewhere show up in the panel.
- **Refresh rate** (Display tab) is Windows' own display setting, the one in Settings > Display > Advanced display: TDPal stores nothing and never puts it back. The row offers 60 Hz and the highest rate Windows lists for the current resolution (the Atlas 8's screen lists 48, 60, 75, 100 and 120 Hz), plus the current rate if it is another one. The FPS cap's range goes up to the highest rate, whichever is in use.
- **Grey text** is only there to say what a control does or where it stops working, never to describe what the panel is doing. A switch row can carry a fixed description under its label (`Row.Hint`), the same whether it is on or off; `Row.Sub` on a switch is for errors and is drawn red in place of On / Off. Notes are one short sentence without a full stop, and a button in a note is written `{A}` and drawn as a key cap like the ones in the footer.
- **Drift check:** every ~6 s the EC's mode and Manual's limits are compared with the profile and re-applied if something else changed them (Acer's service does this). The power plan is checked the same way: the maximum state with CPU boost off, the boost mode with it on.
- **Size on screen:** the panel and the FPS counter are sized from the primary screen's size in pixels (`Native.ScreenScale`), not from Windows' display scale, so the panel is always the full height and 46 % of the width on the Atlas 8, at any scale or resolution (1920×1200 gives the same size as 200 % did). TDPal is per-monitor DPI aware (`app.manifest`), so Windows never stretches it; a change of scale, resolution or taskbar while the panel is open places it again.
- **Drawing:** the panel is drawn with GDI+ into its own back buffer (a 32-bit DIB) and copied to the window with `BitBlt`; a scroll step redraws and copies only the list. WinForms' double buffering is off: it allocated a window-sized bitmap for every repaint and cost three times the drawing itself. With CPU boost off (1.9 GHz), at 200 % scaling: a scroll step 10 ms → 2 ms, a full repaint 9 ms → 5 ms.
- **Touch** is read from pointer messages (`WM_POINTERDOWN` / `UPDATE` / `UP`), not from the mouse messages Windows makes of a touch. With the low-level mouse hook of "Panel only" in place those mouse messages reached the panel about 320 ms late in one drag out of five (measured: 10 of 48 drags; with pointer input 0 of 64). The likely reason: the hook runs on the panel's own thread, which at that moment is inside Windows turning the touch into a mouse press, so Windows waits for its hook timeout. A finger acts when it lifts without having moved 8 pt (a tap), so a scroll or a slider drag can start on any row; a mouse press still acts at once.
- **Background work:** sensors (power, temperature, fan speed, battery) are read every 2 s only while the panel is open or the fans are on a custom speed (for the fan guard). The reads are WMI calls of 10–40 ms, so they run on a worker thread and the fan guard decides when the values are in. With the screen off and no custom fan speed only the drift check runs, once a minute.
- **Fan guard:** with custom fan speeds, fans go to Auto at 65 °C on Acer's CPU sensor and back at 55 °C (or above 15 W CPU power when there is no temperature).
- **Limits:** PL1 8–40 W, PL2 at least PL1, up to 65 W.
- **Exit** sets fans to Auto, restores the FPS cap from before TDPal first ran and turns CPU boost back on; the power mode stays. Killing the process skips this; uninstalling still does it.
- **Predator button with the screen off:** the press only turns the screen on, like the power button; the panel stays closed. "Wake screen with Predator button" on the System tab turns this off (`wake_on_button` in `settings.ini`). Windows offers no documented way to light the screen from Modern Standby other than an alarm notification, so this uses `NtPowerInformation` level 77 (display burst), found by testing. A burst alone lasts about 25 s, so a one-pixel mouse move (and back) follows once the screen is on; Windows then applies its normal screen timeout.
- **Other controllers** (System tab, "Open from another controller"): an Xbox controller, or the virtual one of DS4Windows or Steam Input, has no Predator button, so holding View + Menu (or L3 + R3) on it for 0.7 s opens or closes the panel (`src/PadWatcher.cs`). The built-in controller is left out (it reports `0502:F901`). It is on by default (`open_other_pad`, `open_combo` in `settings.ini`), and the Device section says whether another controller is connected. The panel reads every connected controller. Opened this way with "Panel only", it takes focus instead, since the built-in controller's Desktop mode does nothing about another one. Cost, measured on the Atlas 8: a read of an empty XInput slot takes ~3 M CPU cycles (~1 ms), so slots are looked up only at start, when Windows broadcasts a device change, when the screen comes on and when the panel opens. Only connected other controllers are read, 5 times a second, by a thread that sleeps in between (~2 M cycles a second in all; the same from a window timer cost twice that), and only while the screen is on. With no other controller nothing is read.
- **Presses while this panel is open** (System tab): XInput can't be withheld from a game, so there are three levels.
  - *Game too:* the panel never takes focus and the game gets every press too.
  - *Take focus:* the panel takes the foreground while it is open and hands it back on close. Games that ignore the controller in the background stop reacting; some keep reading it, and exclusive-fullscreen games minimize.
  - *Panel only* (default): the controller is switched to its Desktop mode and the game keeps the foreground. The controller stays connected but reports nothing through XInput; the d-pad arrives as arrow keys, A as left click and B as right click, and every other button sends nothing. Low-level hooks swallow those keys and clicks, turn them back into button presses for the panel (`src/PadCapture.cs`), and the controller is switched back when the panel closes. LB / RB don't work then: the tab strip is a focus stop above the first row.
- Settings and `tdpal.log` are in `%LOCALAPPDATA%\TDPal`.
- `trace_input=1` in `settings.ini` (read at start) logs the window messages around touch and mouse drags.

## Command-line switches

Used by the installer. The exe always runs as administrator.

| Switch | What it does |
|---|---|
| `--exit` | Ask the running TDPal to exit normally; exit code 1 if it is still running after 20 s |
| `--cleanup` | `--exit`, remove the sign-in task, turn back on what "Disable PredatorSense" turned off (Acer's central and lighting services, PredatorSense's sign-in task), reset fans, the FPS cap and CPU boost |
| `--startup on` / `off` | Create or remove the sign-in task |
| `--check-device` | Exit code 0 on an Acer Predator Atlas 8 |

## Known limits

- The panel doesn't show over exclusive fullscreen games, only borderless and windowed.
- "Presses while this panel is open": Take focus minimizes exclusive-fullscreen games, pauses some others, and doesn't stop games that read the controller in the background. With Panel only, just the d-pad, A and B work in the panel, the left stick moves the mouse pointer, and a game that reads the keyboard or mouse through raw input still sees those arrow keys and clicks.
- Other controllers: only XInput ones (Xbox, or a DualSense / DualShock through DS4Windows or Steam Input). The game still sees the combination and every press made in the panel with them.
- The FPS cap applies to DirectX 9 and 11 games only; the FPS counter doesn't see Vulkan or OpenGL.
