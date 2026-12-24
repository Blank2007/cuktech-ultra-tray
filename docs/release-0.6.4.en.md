# 0.6.4 — the trailing `W` survives high DPI

> This is the draft for the GitHub Release body (Chinese original: [release-0.6.4.md](release-0.6.4.md)).

In one line: **fixes issue #13 — on high-scaling displays such as 175%, the taskbar watt readout dropped the trailing `W` once the value reached 10 W; font size is now computed in pixels and shrinks slightly when it would not fit, so `14.1W`, `48.0W` and long multi-device strings all render in full.**

## What changed

### 1. Taskbar watt readout dropped the `W` at 10 W and above (issue #13, high DPI)

- **Symptom**: in the 126×84 screenshots on [issue #13](https://github.com/Blank2007/cuktech-ultra-tray/issues/13) (Windows 11), `8.1W` rendered fine while `14.1` was missing its `W`.
- **Cause**: the taskbar number used a GDI+ point-unit font (`Segoe UI Bold 11pt × scale`) painted into a DIB memory bitmap sized in physical pixels.
  The bitmap inherited the screen DPI and GDI+ then multiplied the point size by DPI/96 again — at 175% scaling the text was enlarged twice:
  five-glyph `14.1W` measured 153.8 px against a 147 px-wide 84-dip widget, and when centered `NoWrap` text overflows GDI+ drops the **entire trailing glyph**,
  leaving `14.1`; four-glyph `8.1W` (127.2 px) still fit, which is why it looked like "the W only shows below 10 W".
- **Fix**:
  - taskbar digits now use a **pixel-unit font** (`GraphicsUnit.Pixel`, px = pt × scale × 96 / 72), the same route as the other AOT self-drawn text (`GdiText`), so GDI+ no longer scales it twice;
    the DIB bitmap gets `SetResolution(96, 96)` up front so layout is explicitly at 96 DPI
  - added a `FitFontPx` shrink-to-fit guard (2 px padding each side, 6 px minimum): narrow widths and long four-device strings (`12.3/12.3/12.3/…W`) shrink just enough to fit with the `W` intact
  - the same fix applied to the legacy WinForms 0.3.3 `TaskbarWidget.cs`
  - regression: new `--taskbar-selftest` (7 checks) wired into `tools\check-ui.ps1`; `--render-taskbar` gained `--render-watts=` / `--render-width=` / `--render-dpi=` to reproduce high-DPI rendering

### Verification

| Item | Command | Result |
| --- | --- | --- |
| Windows AOT build | `build.ps1 -Aot -Publish` | passed (only lld-link LNK4099 debug-info warnings) |
| Taskbar font self-check | `CuktechTray.exe --standalone --taskbar-selftest` | `rc=0`, all 7 checks pass (pixel font / 96 vs 168 dpi measure-and-ink parity / single device across 7 scales × 7 widths × 10 values without shrinking and still fitting / 5 multi-device strings fit / 175% `14.1W` and `8.1W` keep the W / long four-device string shrinks and keeps the W) |
| Timer self-test | `--standalone --timer-selftest` | `rc=0` |
| Multi-device / edge-dock self-test | `--standalone --multi-selftest` | `rc=0` |
| Install-dir self-test | `--standalone --install-selftest` | `rc=0`, 11 checks pass |
| Real-device self-test | `--standalone --selftest` | AOT checks pass; no charger plugged in on this machine, so the BLE connect sweep found no device (`rc=1`) |
| UI regression | `tools\check-ui.ps1 -StrictHash` | `UI CHECKS OK (27 hit rects, 121 placement rows, 23 shots, pixel hashes compared)` |
| 175% render repro | `--standalone --render-taskbar --render-watts=14.1 --render-scale=1.75 --render-dpi=168 --render-height=84` | the 147×84 image shows the full `14.1W` (W present) |
| CI (tag `v0.6.4`) | GitHub Actions | Windows and Linux runs green; macOS `core tests` and `build (universal)` (swift test / selftest / screenshots / packaging) passed, the `release asset` job stalled on the runner and was cancelled, and the zip was uploaded manually from the same run's `build` job artifact |

> Note: the local main display runs at 100%, so 175% was verified by simulating 168 DPI through `--render-taskbar` plus the ink checks in `--taskbar-selftest`;
> at 96 DPI everything except the version number in the About window is pixel-identical to the old baseline (the two chart shots already vary with the current time and are exempt from hash comparison).
> The real-device connect part was not run this round (no charger plugged in); this change does not touch the BLE stack.

## Upgrading

- **Windows**: tray right-click → "Check for updates", or simply replace `CuktechTray.exe`. Settings are kept (panel positions, taskbar digit position and width, timer rules, edge-ball preferences)
- **macOS**: unchanged in this release; the same Release still carries `CuktechTray-0.2.2-mac.zip`
- **Linux**: unchanged in this release; the same Release still carries `CuktechTray-0.1.0-linux-x64.tar.gz`

## Files

| File | Size | What it is |
| --- | --- | --- |
| `CuktechTray-0.6.4-win.exe` | **11.2 MB** (11,747,328 bytes) | Windows: portable + installer in one exe |
| `CuktechTray-0.2.2-mac.zip` | **1.88 MB** (1,968,505 bytes) | macOS: the 0.2.2 .app (universal, Apple Silicon and Intel) |
| `CuktechTray-0.1.0-linux-x64.tar.gz` | **39.3 MB** (41,221,553 bytes) | Linux: the 0.1.0 self-contained x64 bundle (no .NET needed) |

## Checksums

```
File   CuktechTray-0.6.4-win.exe  (local build is CuktechTray.exe, same file)
Size   11,747,328 bytes
Version 0.6.4.0
SHA256 1F6DED5863ECC2E61B2E762EEBC7A93248F6762A1668DB22E18CB255DE9080CF
```

```
File   CuktechTray-0.2.2-mac.zip
Size   1,968,505 bytes
SHA256 1A78EF2AB132B1BBD71DE39135D7B7E20462433863EAA5732D768D1F353C1E17

File   CuktechTray-0.1.0-linux-x64.tar.gz
Size   41,221,553 bytes
SHA256 3BA8703519AA66063B5729D4189A06F99638D0BF10357A7D477816B4B07A9B27
```

All three checksums were measured from the assets downloaded off the Release page.

> Note: the macOS zip is the artifact uploaded by the `build (universal)` job of this same tag build (`v0.6.4`, `macos.yml`) — that run's `release asset (mac zip)` job stalled on the runner for 24 minutes with no progress, so it was cancelled and the same artifact uploaded manually; the `build` stage's swift test, selftest, screenshots and packaging all passed.

## Requirements

- Windows 10 2004 (build 19041) or newer, x64; no runtime needed (NativeAOT single file)
- macOS 13 or newer, Apple Silicon or Intel (universal)
- Linux x64, glibc 2.31+ (Ubuntu 20.04 / Debian 11 or newer), BlueZ and a tray implementation
- Hardware: CUKTECH 10 GaN Charger Ultra + Bluetooth (BLE), up to four units

## Known

- The local main display runs at 100%, so this was not observed on a real 175% display: 175% was verified by simulating 168 DPI rendering plus ink self-checks. If it still misbehaves on 0.6.4, please post a screenshot and the scaling percentage on issue #13
- The Windows exe is **not code-signed**; the first run shows the blue "Windows protected your PC" prompt — click "More info → Run anyway"
- The macOS .app is ad-hoc signed; on first launch allow it under "Privacy & Security → Open Anyway"
- Known items from 0.6.3 are unchanged: the root cause of the vanishing panel is still unknown (it now self-heals and logs), and the edge ball does not apply to pinned panels

## Thanks

- [@asdfg889](https://github.com/asdfg889): the two screenshots and platform info in issue #13, which matched GDI+ truncation at 175% scaling
- [@kairui1108](https://github.com/kairui1108): the first two projects that documented the CUKTECH 10 Ultra BLE protocol
- [@editwe](https://github.com/editwe), [@linglu114](https://github.com/linglu114), [@a1287448852](https://github.com/a1287448852) and everyone who filed issues or PRs
