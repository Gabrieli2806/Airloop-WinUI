# Airloop for Dyson (DysonControl-WinUI)

Instructions for AI agents working in this repository. `README.md` is the
user-facing overview. Shared design rules for all of the owner's apps live in
`../CLAUDE.md`.

## What it is

A WinUI 3 desktop app (`DysonControl.Windows`, .NET 11, x64 only,
packaged as MSIX, built on the shared library `G2806.Common`) that controls Dyson fans and purifiers from the PC,
without the phone app. The look copies InputMapper (`../InputController-WinUI`):
Mica, NavigationView, 8 px cards, page titles with an accent tile, and the same
WinUI tray menu window and About card.

Pages: **Control** (hero card + Airflow / Air quality / Heating / Humidifier
tabs), **Automations** (rules per app), **PC events** (startup, shutdown,
sleep, wake, lock, unlock), **Devices** (sign-in and manual add), **Settings**.

**Naming.** The visible name is **Airloop** ("Airloop for Dyson"). The package
identity is `44733G2806.Airloop` (it replaced `G2806.DysonControl` on 2026-11-26).
Do not change it again: another identity installs a different app and loses the
settings and the saved credentials. The project and folder names, the settings folder
(`DysonControl`), the credential-locker entries (`DysonControl.Device`,
`DysonControl.Account`) and the startup task (`DysonControlStartup`) keep the old
name on purpose. Do not put
"Dyson" in the product name; use it only to describe compatibility, and keep the
"not affiliated" note in Settings → About.

## Status

- Verified on a real TP07 (`model TP7C`, topic `438K`, firmware
  `ECG2PF.07.03`): it connects **through Dyson's cloud** (its local broker refuses
  every connection), reads state and sensors, and commands reach the fan.
  Automations, PC events and the tray menu were confirmed working by the owner.
- Not verified: other models; whether "left/right" in the oscillation direction
  matches the real fan.
- Migrated to `G2806.Common` and .NET 11: window, single instance, theme, tray, settings
  file, log and About come from the library. The texts are in
  `Strings/<language>/Resources.resw`, in English and Spanish, through `x:Uid` and `Loc`.
  Test a translation with `--lang es` or `AIRLOOP_LANG=es`.
- Not tested by hand since the migration: the shutdown, sleep and lock rules, start with
  Windows, and the tray menu.
- Not done: MCP server (it would take the next free port of the MCP table in `../CLAUDE.md`),
  a license file.

## Rule: install after every change

```powershell
powershell -ExecutionPolicy Bypass -File install-dev.ps1
```

The script is a short wrapper around `Install-Dev.ps1` of the `G2806.Common` package. It
builds a signed Release MSIX with a certificate from the user's store, closes the running
app, installs and launches it (`-NoLaunch` leaves it closed). It edits no file: the
installed version is `<AppVersion>` plus a development counter (`x.y.z.N`), and
`Version` in `Package.appxmanifest` stays at `1.0.0.0`. A change is not done
until this succeeded; report the installed version. Docs-only changes do not
need it.

## Commands

| Task | Command |
| --- | --- |
| Build, install, launch | `powershell -ExecutionPolicy Bypass -File install-dev.ps1` |
| Fast compile check | `dotnet build DysonControl.Windows/DysonControl.Windows.csproj -c Debug -p:Platform=x64 -r win-x64 -p:GenerateAppxPackageOnBuild=false` |
| Page screenshots, off screen | `DysonControl.Windows.exe --ui-shot <folder> [--lang es]` (connects to no fan and runs no rule, so Control and Devices show no device) |
| Check the texts | `python ../tools/check-loc.py DysonControl-WinUI` |
| Regenerate icons | `npm install`, then `node generate_icons.js` (source: `Assets/dysoncontrol.svg`) |

Always build the project, never a solution, and pass both `Platform` and the
runtime identifier.

## Layout

```
DysonControl.Windows/
  Services/          DysonCloudClient, DysonConnection, DeviceManager,
                     AutomationService, DysonDiscovery, DysonCredentials,
                     SettingsService (over JsonSettingsStore)
  Services/Mqtt/     MiniMqttClient (MQTT 3.1.1/3.1), WebSocketByteStream
  Models/            DysonProduct (catalog + capabilities), DeviceState, SavedDevice, Automation
  Helpers/           PcEventsHook (shutdown, sleep, lock), AppIcons (as GCapture)
  Views/             one page per nav item, TrayMenuWindow, FanActionEditor, RuleRows
docs/                screenshots used by README.md
```

## How it talks to a Dyson

- **Account sign-in** (`DysonCloudClient`): `GET /v1/provisioningservice/application/Android/version`
  → `POST /v3/userregistration/email/userstatus` → `.../email/auth` (emails a
  code) → `.../email/verify` (Bearer token) → `GET /v3/manifest` (fallback
  `/v2/provisioningservice/manifest`). Header `User-Agent: android client`. In v3
  the credential is `connectedConfiguration.mqtt.localBrokerCredentials` and the
  topic root `mqttRootTopicLevel` (community spec: `libdyson-wg/appapi`,
  `openapi.yaml`). It is AES-256-CBC, key bytes 1..32, zero IV; its
  `apPasswordHash` is the MQTT password. The account token is saved in the
  credential locker (`DysonControl.Account`) for the cloud route.
- **Local** (`DysonConnection`, `MiniMqttClient`): MQTT 3.1.1 on port 1883,
  username = serial. Subscribe `{root}/{serial}/status/current`, publish
  `{root}/{serial}/command`. `{root}` includes the variant (438K, 527E…).
- **The Dyson broker handles reconnects badly.** It keeps the previous session
  for ~90 s and closes new connections without a CONNACK meanwhile (also when
  the password is wrong). Hence a stable client id (`sha256(serial)[..23]`), one
  retry with a random id, 2 min between attempts after a reset, and no TCP probes
  before the real CONNECT.
- **Cloud fallback** (`ConnectCloudAsync`): some firmware resets *every* TCP
  connection on 1883 ~30 ms after accepting it. Then: `POST /v2/authorize/iot-credentials`
  with body `{"Serial": …}` (capital S: `JsonContent.Create` camel-cases it and
  Dyson answers 400) → MQTT over `wss://{Endpoint}/mqtt` (subprotocol `mqtt`,
  headers `{TokenKey}: {TokenValue}`, `X-Amz-CustomAuthorizer-Name`,
  `X-Amz-CustomAuthorizer-Signature`, client id `ClientId`, no username or
  password), same topics. Tries 3.1.1, then 3.1. After a local refusal it stays
  on the cloud for 30 min.
- **Oscillation**: any range `osal`/`osau` 5°–355° (180° = front, ≥30° wide: the TP07
  silently ignores narrower ranges and keeps the old one,
  `ancp: CUST`), presets, and Breeze (`ancp: BRZE`, newer firmware). Rotation
  speed is not part of the protocol.

## Automations

- `AutomationService` polls process names every 2 s. App rules stack per fan:
  the state before the first rule is saved, the newest running rule wins, and
  when the last one ends the fan is restored, turned off or left as is.
  Editing a rule releases and re-applies the running ones.
- PC events come from the main window's hook in `Helpers/PcEventsHook.cs`:
  `WM_QUERYENDSESSION`/`WM_ENDSESSION` (+ `ShutdownBlockReasonCreate`),
  `WM_POWERBROADCAST` (+ `RegisterSuspendResumeNotification`, for modern
  standby), `WM_WTSSESSION_CHANGE`. Shutdown, sleep and lock wait a few seconds
  for the command to go out; startup, wake and unlock wait for the connection.
  Startup only fires when the app was launched by its startup task.

## Conventions

- Events from `DysonConnection` and `AutomationService` arrive on background
  threads; UI updates go through `UiThread.Post`. Pages are recreated on every
  navigation: subscribe in `Loaded`, unsubscribe in `Unloaded`.
- Pages set `_updating` while filling controls from device state, so toggles do
  not echo back as commands. Slider handlers can fire during XAML load (Minimum
  coerces the value): guard against named elements still being null.
- Sliders that send commands (speed, oscillation direction and width) send on
  `ValueChanged` with a ~450 ms debounce, never on `PointerCaptureLost`: a click on
  the track moves the value without capturing the pointer, so nothing was sent and
  the next state update snapped the slider back. While a slider is being adjusted,
  state updates do not move it.
- Which controls a model shows comes from `Models/DysonProduct.cs`.
- Secrets never go in `settings.json` (`%LOCALAPPDATA%\DysonControl`, written
  atomically; an unreadable file is moved to `.corrupt`). Errors swallowed to
  keep the window up are written to `app.log` next to it.
- Packages: only `G2806.Common` (it brings the Windows App SDK), the Windows SDK build
  tools and `System.Drawing.Common` (app icons).
  MQTT, mDNS and the WebSocket stream are in-house to keep the package small.
- Do not drive the installed app with synthetic clicks: it controls the owner's
  real fan. Navigating between pages is fine.
- Comments explain why, in full sentences.

## Git

Commit only when asked. Commit messages follow the style `feat: ...`, `fix: ...`.
