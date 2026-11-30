# 0.6.1 — let the charger cut the power on its own

> This is the draft body for the GitHub Release (English). The Chinese one is [release-0.6.1.md](release-0.6.1.md).

One line: **scheduled shutdown**. Tell it to cut the outputs at a given moment instead of waiting around to unplug.
The per-port kind is written into the charger, so it works with the PC off; clock times and "all ports" are watched by
the tray app and need the PC awake. Three ways in — the handiest is **clicking a port name on the panel's control page**.

## What changed

### 1. Two paths; the only difference is who acts when the moment comes

| How you set it | Who executes | Works with the PC off? |
|---|---|---|
| One port, N minutes from now (15 / 30 / 60 / 120) | **The charger itself** (on-device countdown, PIID 9-12) | **Yes** |
| A clock time (today 22:30 / every day 23:00) or all ports | This PC (tray app writes PIID 16 on time) | The PC must be on |

The on-device countdown was **measured**: writing "1 minute" reads back counting down, hits zero at +62 s, and the port is
really off at +75 s, with Bluetooth irrelevant. So that path survives shutdown, sleep and leaving the house.

### 2. Three ways in

* Tray menu -> "Scheduled shutdown": 30 min / 1 hour / 2 hours / Custom... / cancel one rule
* **Click a port name on the panel's control page** (C1 / C3+A ...): the name turns green on hover, the menu is that
  port's own (15 / 30 / 60 / 120 min, cancel)
* "Custom..." opens a window: pick the device, the port, a duration or a clock time, and whether it repeats daily; a
  preview line at the bottom says plainly who will execute it

### 3. Oversleeping and disconnects are both handled

* The time base is the wall clock, not an uptime counter (which stops while the machine sleeps)
* A moment missed by up to **2 hours** runs once on wake and is logged; beyond 2 hours a one-shot rule is dropped with a
  balloon — no surprise power cut the next day
* Not connected at that moment retries every second for up to **5 minutes**, then gives up and says so
* Daily rules remember that they already ran today, so the grace window cannot fire repeatedly

### 4. Fixed "it worked but reported failure" on the port switch

Measured on real hardware with the new diagnostic `--port-switch-poll` (reads every 300 ms): **the SET does change the
state, but the GET right after it often returns the old value** — writing `0x00` reads back `0x0f`, writing `0x0f` reads
back `0x00`, and the new value shows up **1.2-2.4 s** later.

So the first cut of scheduled shutdown reported "the timer was not set" while the ports really did go off, and per-port
switches could show the same fake failure. Verification now waits a beat and retries (up to 4 times, succeeding as soon as
one read matches); both per-port and all-port switching go through it.

### 5. Two operator bugs fixed on the way

* A one-shot clock time **never expired** (once the date rolled over it recomputed "today 22:30"), so a machine that slept
  through it would fire the next day
* "Every day at this time" **could not trigger at all** at the exact minute

### Checks

* `--timer-selftest`: time operators / pending / catch-up / drop, purely in memory, passes
* `--timer-probe=2` end to end on real hardware: `[timer] run ... ok=True` on time, all four ports go to `state=0x00`
* `tools\check-ui.ps1 -StrictHash`: 27 hit rects, 121 taskbar placement rows, **18 rendered shots** (the timer window is
  new) compared pixel by pixel

## How to upgrade

* **Windows**: tray menu -> "Check for updates", or just overwrite `CuktechTray.exe`. The config is untouched; timer rules
  live in `settings.json`
* **macOS**: Windows-only changes this time, mac stays at **0.1.9**

## Files

| File | Size | What it is |
| --- | --- | --- |
| `CuktechTray-0.6.1-win.exe` | **11.0 MB** (11,565,056 bytes) | Windows: portable build + installer in one |
| `CuktechTray-0.1.9-mac.zip` | **1.7 MB** (1,716,742 bytes) | macOS: the 0.1.9 .app (CI repacks the zip for every tag, so the hash differs from the 0.6.0 one) |

## Checksums

```
file   CuktechTray-0.6.1-win.exe  (called CuktechTray.exe by the local build, same file)
size   11,565,056 bytes
ver    0.6.1.0
SHA256 90CFA2ED62BCC2555FED5B815B520313D6E28800BE43D3F9DE358568866417EA

file   CuktechTray-0.1.9-mac.zip    (unpacks to CuktechTray.app; same code as the 0.6.0 one, CI just repacked it)
size   1,716,742 bytes
SHA256 0A962BA0FE08B564FC6BC5887CFC92534DA1B09A3BFE78DD535DA00AC599C498
```

## Requirements

* Windows 10 2004 (build 19041) or newer, x64; no runtime needed (NativeAOT single file)
* macOS 13 or newer, Apple Silicon and Intel both fine (universal)
* Still the CUKTECH 10 GaN Charger Ultra plus Bluetooth (BLE), up to four of them

## Known

* Scheduled shutdown is new in this release: `--timer-probe` covered "all ports"; per-port switching uses the same mask,
  so the logic is identical but was not run port by port on hardware
* "All ports" turns all four switches off (`port_switch=0x00`); it is not a power cut, and restoring means flipping the
  switches on the control page
* The Windows exe is **not code signed**; the first run shows the blue SmartScreen box, click "More info -> Run anyway"
* The macOS .app is ad-hoc signed; the first launch needs "Open Anyway" under Privacy & Security

## Thanks

* [@linglu114](https://github.com/linglu114): the multi-device request in issue #8 (since 0.6.0)
* [@kairui1108](https://github.com/kairui1108): the two earliest projects that wrote down this charger's BLE protocol
* [@editwe](https://github.com/editwe), [@a1287448852](https://github.com/a1287448852) and everyone who filed issues or PRs
