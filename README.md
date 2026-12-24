# Airloop for Dyson

Control your Dyson fan or purifier from Windows, no phone needed. Airloop is a small
native WinUI 3 app: power, speed, oscillation, night mode and live air quality, plus
automations that react to what you do on the PC.

![Airloop controlling a Dyson Purifier Cool](docs/control.png)

> Airloop is an independent project. It is not affiliated with or endorsed by Dyson.
> Dyson is a trademark of Dyson Technology Limited.

## Features

- **Control**: power, auto mode, speed 1–10, front or back airflow, night mode,
  sleep timer, continuous monitoring, and heating or humidifier controls on models that have them.
- **Oscillation, your way**: presets (45°, 90°, 180°, 350°), Breeze, or any sweep
  between 5° and 355° with 1° steps for direction and width, drawn as you change it.
- **Air quality**: PM2.5, PM10, VOC, NO₂, formaldehyde, temperature and humidity,
  each graded good / fair / poor, plus filter life.
- **App automations**: pick an app (from the ones open, with their icons, or any
  `.exe`). When it opens, the fan changes (for example speed 7 with oscillation);
  when it closes, the fan goes back to how it was, turns off, or stays.
- **PC events**: turn the fan on or off when Windows starts, the PC shuts down,
  sleeps, wakes, locks or unlocks. Each one is optional and customisable.
- **Tray menu**: power, speed, auto, oscillation, night mode and a pause switch for
  automations, one click away in the notification area.
- **Local first, cloud when needed**: Airloop talks to the fan over MQTT on your
  network. Some recent firmware refuses local connections; for those it switches
  to Dyson's own cloud connection automatically.
- **Private**: device passwords and the account token are kept in the Windows
  credential locker. Your Dyson password is never stored.

| Automations | PC events |
| --- | --- |
| ![App automations](docs/automations.png) | ![PC events](docs/pc-events.png) |

## Supported devices

Wi-Fi Dyson fans and purifiers that use the Dyson Link / MyDyson app:

| Family | Examples | Topic code |
| --- | --- | --- |
| Pure Cool / Purifier Cool | TP04, TP07, TP09, TP10, TP11, DP04 | 438, 438E, 438K, 438M, 520 |
| Pure Hot+Cool / Purifier Hot+Cool | HP04, HP07, HP09 | 527, 527E, 527K, 527M |
| Pure Humidify+Cool | PH01–PH04 | 358, 358E, 358K, 358M |
| Purifier Big+Quiet | BP02, BP03, BP04 | 664 |
| Pure Cool Link (older) | TP02, DP01, HP02 | 475, 469, 455 |

Tested on a Purifier Cool TP07. Other models follow the same protocol but have not
been tried yet. Robot vacuums and lights are not supported.

## Getting started

1. Install and open Airloop.
2. Go to **Devices → Add from your Dyson account**, enter your email and country,
   and press **Email me a code**.
3. Enter your Dyson password and the code from the email. Your devices are added and
   Airloop finds them on your network (or uses the cloud if the fan requires it).
4. Optional: turn on **Settings → Start with Windows** so PC events and automations
   run in the background.

Older models with a Wi-Fi sticker can also be added by hand (**Devices → Add by hand**)
with the Wi-Fi name and password printed on the machine.

## Building from source

Requirements: Windows 10 2004 or later, the .NET 11 SDK, and the `G2806.Common` package
in `../packages` (the shared library of the G2806 apps; it brings the Windows App SDK).

```powershell
# Fast compile check
dotnet build DysonControl.Windows/DysonControl.Windows.csproj -c Debug -p:Platform=x64 -r win-x64 -p:GenerateAppxPackageOnBuild=false

# Build a signed MSIX with a local test certificate, install it and launch it
powershell -ExecutionPolicy Bypass -File install-dev.ps1
```

The first `install-dev.ps1` run creates a self-signed certificate and asks once (UAC)
to trust it. Icons are generated from `Assets/dysoncontrol.svg` with
`npm install` and `node generate_icons.js`.

## How it works

- **Sign-in, once**: Airloop uses Dyson's app API (the same one the phone app uses)
  to read each device's local MQTT credentials. The flow and endpoints follow the
  community work in [libdyson-neon](https://github.com/libdyson-wg/libdyson-neon),
  [opendyson](https://github.com/libdyson-wg/opendyson) and the
  [appapi spec](https://github.com/libdyson-wg/appapi).
- **Local control**: MQTT 3.1.1 on port 1883, found on the network with mDNS
  (`_dyson_mqtt._tcp`).
- **Cloud fallback**: for firmware that refuses local clients, MQTT over a secure
  WebSocket to Dyson's AWS IoT endpoint, as [hass-dyson](https://github.com/cmgrayb/hass-dyson) does.
- The MQTT client, mDNS discovery and WebSocket transport are built in, so the
  package needs no third-party network library.

Notes for contributors and AI agents are in [AGENTS.md](AGENTS.md).

## Limitations

- Oscillation rotation speed cannot be changed: Dyson does not expose it.
- Startup, shutdown and sleep rules only run while Airloop is running (start it with Windows).
