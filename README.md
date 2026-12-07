# TDPal

A small settings panel for the **Acer Predator Atlas 8**. Press the Predator button and it opens over whatever you're doing. I made it for my own Atlas because I wanted lower power limits than PredatorSense gives, and I use it instead of PredatorSense now.

![The TDPal panel open over a game](docs/images/panel-in-game.png)

## What it's good for

### Waking the screen

The power button on the Atlas 8 often doesn't bring the screen back once it has turned off. That's Acer's bug and hopefully they fix it. Until then, TDPal makes the Predator button wake the screen.

### Running at 8 W

PredatorSense won't go under 10 W. TDPal goes down to 8 W, one watt at a time.

There's also a CPU boost switch. Turning boost off drops power and heat a lot, and light games still run at the same frame rate.

Here's the same game at 61 FPS, first in Acer's Quiet mode and then at 8 W with boost off:

| Quiet | Manual, 8 W, CPU boost off |
|:---:|:---:|
| ![Quiet mode with CPU boost on](docs/images/quiet-boost-on.png) | ![Manual at 8 W with CPU boost off](docs/images/manual-8w-boost-off.png) |
| 17.3 W, 82 °C, 5 h 33 m left | 9.1 W, 39 °C, 9 h 14 m left |

That's a light 2D game. Heavy games need more watts than that to hold their frame rate. Also, Quiet had the fans stopped and Manual keeps them spinning slowly, which is part of the temperature gap.

### A panel that stays out of the way

It opens over the desktop and over games, and you can use it with the controller or by touch. When it's closed it barely does anything in the background.

What else is in there:

- Own settings per game: switch it on once and they apply whenever that game runs
- Docked with an Xbox controller (or DS4Windows)? Hold View + Menu to open the panel
- Brightness, volume, mic mute, sound output and the touch keyboard on the first tab
- Stick lights: any colour, and much dimmer than PredatorSense allows
- Back buttons as real buttons or keys: a gamepad button, a keyboard key (with Ctrl, Shift, Alt or Win), a media key or a mouse button, held for as long as M1 or M2 is
- Acer's Quiet, Balanced, Turbo and Manual modes
- Fan speed: Auto, Max or whatever you set
- FPS cap and an FPS counter
- Stop charging at 80 % to go easy on the battery
- 60 Hz / max refresh rate switch
- Rumble strength

## Install

1. Go to [Releases](https://github.com/regresscheck/TDPal/releases/latest).
2. Under Assets, download the file ending in `-setup.exe`.
3. Run it. Windows asks for admin rights, say yes.

Then press the Predator button.

Windows will probably warn you, because TDPal isn't signed. Certificates cost money and this is a free project. If you see "Windows protected your PC", click **More info** and then **Run anyway**. If Smart App Control blocks it, see the FAQ.

It only runs on the Atlas 8. To get rid of it, uninstall it like any other app in Settings → Apps.

## FAQ

### Does it replace PredatorSense?

Yes. PredatorSense stays installed though, and out of the box it still starts with Windows and opens on the Predator button. Acer's software also puts its own stick lights back every time you start the Atlas. Turn on "Disable PredatorSense" on the System tab to stop all that.

### Smart App Control blocked the install

Smart App Control blocks every app that isn't signed or already well known to Microsoft, and it has no "allow this one" button. The only way to install TDPal is to turn it off: **Windows Security → App & browser control → Smart App Control settings → Off**.

That turns the protection off for everything, not just TDPal, so think about whether you're fine with that. Recent Windows 11 versions let you turn it back on later, older ones wanted a Windows reset. [Microsoft's page about it](https://support.microsoft.com/windows/smart-app-control-faq-285ea03d-fa88-4d56-882e-6698afdb7003).

### The panel doesn't show up over my game

The game is in exclusive fullscreen. Switch it to borderless or windowed.

### The FPS cap doesn't do anything

It only works in DirectX 9 and 11 games.

### What does it change on my PC?

The installer shows the full list before it does anything. Fans, the FPS cap and CPU boost go back to normal when you exit or uninstall TDPal. Power mode, charge limit, refresh rate, rumble, stick lights and back buttons stay how you left them. It never connects to the internet.

### I want a feature / I found a bug

Open an [issue](https://github.com/regresscheck/TDPal/issues).

## License

[GPL-3.0-or-later](LICENSE). Not affiliated with Acer; Acer, Predator and PredatorSense are trademarks of Acer Inc. TDPal writes to your device's embedded controller and fan settings: use it at your own risk.
