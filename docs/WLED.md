# WLED controller

The TV drives a stock [WLED](https://kno.wled.ge) controller. WLED only displays: everything the
ESP32 firmware used to do now runs in the TV service.

```mermaid
flowchart LR
  CAP["TV service<br/><small>capture edge samples</small>"] --> PIPE["TV service<br/><small>layout · smoothing · saturation<br/>white balance · gamma · brightness</small>"]
  PIPE -- "DDP, UDP 4048<br/>RGB per LED, strip order" --> WLED["WLED controller"]
  PIPE -- "POST /json/state {on}" --> WLED
  UI["Launcher screens"] -- "message port<br/>(ControllerApi)" --> PIPE
```

## Set up WLED

1. Flash WLED and join it to the same network as the TV (WLED app or its web page).
2. In WLED **Config → LED Preferences**: set the LED type, data GPIO and **LED count**. The count
   must be at least the total of the TV's layout (top + right + bottom + left), or the end of the
   strip stays dark.
3. Leave **Config → Sync Interfaces → Realtime → Receive UDP realtime** on (the default) so WLED
   accepts DDP.
4. Use WLED's own brightness as the maximum (e.g. 255) and its current limiter (ABL) to protect the
   power supply. The TV's brightness slider scales the colors it sends.

## Set up the TV

- **Outputs → WLED controller**: on. The TV scans its /24 subnet for `GET /json/info` answering
  `"brand": "WLED"`. If it isn't found, type the controller's IP address in **Address** (empty =
  search again).
- **Outputs → Only use first WLED segment**: off by default. On, the TV switches only segment 0
  on and off (`{"seg":[{"id":0,"on":…}]}`; on also switches the controller on) instead of the whole
  controller. The colors sent are the same either way.
- **Outputs → When TV turns off / When TV goes blank**: independently choose **Restore previous
  state** or **Turn off WLED**. Defaults: restore when the TV enters standby; turn off when the
  output stays dark.
- **Strip layout**: LEDs per side, where the strip starts and its direction. The preview lights each
  side in its own color with LED 0 white, as before.
- **Home / Picture**: power, brightness, mode (picture or static color), style and color
  correction — all saved on the TV (`lights.json` in the service's data directory).

## How it behaves

- Frames are processed at the capture rate (~7 fps) and the LEDs are smoothed at 50 Hz, so fades
  stay smooth. A DDP frame is sent whenever the output changes, and at least once a second.
- The service polls the TV's local `http://<TV-IP>:8001/api/v2/` endpoint and reads
  `device.PowerState`. A confirmed `on` allows the configured **TV Blank** action after the output
  has stayed dark for 1.5 s. A confirmed `standby` applies the configured **TV Off** action instead,
  even if capture stopping also makes the output dark. If the endpoint is unavailable or its state
  is stale, Blank is not inferred from darkness alone; the error is reported in service status.
- When the TV first reports `on` after standby (or when the service starts while already on), the
  service reads and saves the WLED controller and segment-0 power states before changing WLED.
  The saved state is used when the TV next changes from `on` to `standby`; it is captured again
  for the next on-cycle. Service termination is not treated as a TV-off signal. The TV can suspend
  service execution around standby, so confirm the timing on the target TV.
- On standby, the last DDP frame fades linearly to black over about two seconds; streaming then
  stops and resumes with a fresh frame when the TV wakes. If the selected action restores a
  previously-on controller (or segment 0), WLED receives an off command followed by the restore/on
  command after the fade. The same restore sequence applies when the TV goes blank and **When TV
  goes blank** is set to **Restore previous state**.
- The service status keeps the `esp32` key for the controller output (now `"kind": "wled"`), so
  older tooling still reads it.

## Code

| File | What |
|------|------|
| `tv/service/WledOutput.cs` | Output thread: pipeline per LED, identify blink, layout preview, DDP, and configured blank/off power actions |
| `tv/service/LedPipeline.cs` | Port of the firmware's `StripLayout.h` and `ColorPipeline.h` |
| `tv/service/LightSettings.cs` | The settings, saved on the TV, in the ESP32 API's JSON names |
| `tv/service/ControllerApi.cs` | The launcher's settings requests over the message port |
| `tv/service/WledFinder.cs` | Finds WLED (subnet scan or a set address), reads `/json/info` |
| `tv/app/src/data/index.ts` | The launcher's controller client, routed to the service |

The project's own ESP32 firmware and its phone web app have been removed from the repository.

## What moved from the ESP32 to the TV

WLED only shows colors, so everything below used to live in the ESP32 firmware and now has to be
done (or kept) by the TV:

| Was on the ESP32 | Now on the TV | Status |
|------------------|---------------|--------|
| Settings storage (NVS): power, brightness, mode, color, style, correction | `LightSettings.cs` → `lights.json` | Done |
| HTTP settings API (`/config`, `/save/*`, `/status`, `/metrics`) used by the launcher | `ControllerApi.cs` over the message port, same JSON shape | Done |
| Strip layout: LEDs per side, start corner, direction (`StripLayout.h`) | `LedPipeline.cs` | Done |
| Color pipeline: smoothing, saturation, scene-cut detection, white balance, gamma (`ColorPipeline.h`) | `LedPipeline.cs` | Done |
| 50 Hz output loop, fade in/out, static color mode | `WledOutput.cs` | Done |
| Identify blink and layout calibration preview | `WledOutput.cs` | Done |
| mDNS discovery of the controller | `WledFinder.cs` (subnet scan of `/json/info`, or a typed address) | Done |
| UDP edge-sample receive | Replaced by DDP of finished LED colors (UDP 4048) | Done |
| Power limiting | WLED's own ABL current limiter | Configure in WLED |
| LED type, data pin, LED count | WLED LED Preferences | Configure in WLED |
| Firmware update over Wi-Fi | WLED's own OTA | Not the TV's job |
| Controller web app (settings page on the ESP32) | Launcher screens only | Dropped |
| Several controllers at once | One WLED controller | Not ported |

The protocol keeps the `esp32` names (`status.esp32`, `Esp32Config`, `backend.esp32(host)`) so the
screens and older tooling did not need to change; renaming them is a separate cleanup.

