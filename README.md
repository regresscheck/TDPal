# TDPal

Quick settings for the **Acer Predator Atlas 8**: power limits, fans and an FPS cap in a panel you open with the Predator button. A lightweight alternative to PredatorSense.

## Features

- Acer's Quiet, Balanced, Turbo and Manual modes
- In Manual, sustained and boost power limits from 8 W
- CPU boost switch: turning turbo off saves several watts, most in light games
- Fans on Auto, Max or a fixed speed, with a temperature guard
- FPS cap (Intel driver limiter, DirectX 9 and 11 games) and an in-game FPS counter
- Battery charge limit switch: stop charging at 80 %, or charge fully before a trip
- Screen refresh rate switch: 60 Hz or the screen's highest rate
- Controller rumble strength and vibration type
- Controller and touch navigation; shows over borderless games
- The Predator button also wakes the screen when it is off (can be switched off)

## Install

Download `TDPal-<version>-setup.exe` from [Releases](https://github.com/regresscheck/TDPal/releases) and run it. Newer versions upgrade in place. Uninstall from Settings → Apps.

TDPal runs only on the Acer Predator Atlas 8. Releases are not code-signed yet, so Smart App Control may block the setup.

## What it changes on your PC

- Power mode, Manual's power limits and, if you switch them, the battery charge limit and the screen's refresh rate. These stay as you last set them.
- Fan speeds, the Intel driver's FPS cap and, with CPU boost off, "maximum processor state" in your Windows power plan. These are restored when TDPal exits or is uninstalled.
- Controller vibration settings, saved in the controller.
- Optional: a sign-in task that starts TDPal, and turning off Acer's service so the Predator button no longer opens PredatorSense. Both are undone on uninstall.

## Privacy

This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it.

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org). (Applied for; releases are unsigned until approved.)

- Only files built from this repository by GitHub Actions are signed.
- Committers, reviewers and approvers: [@regresscheck](https://github.com/regresscheck)

## Building

See [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md).

## License

[GPL-3.0-or-later](LICENSE). Not affiliated with Acer; Acer, Predator and PredatorSense are trademarks of Acer Inc. TDPal writes to your device's embedded controller and fan settings: use it at your own risk.
