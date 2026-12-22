<p align="center">
    <img src="favicon.png" alt="WakeGuard Icon" width="128" />
</p>

<h1 align="center">WakeGuard</h1>

<p align="center">
    Adaptive sleep autopilot, persistent power-request overrides, hardware wake auditing, and Wake-on-LAN protection for Windows 11.
</p>

<p align="center">
    <a href="https://github.com/Daddysucc/WakeGuard/releases/latest"><img src="https://img.shields.io/github/v/release/Daddysucc/WakeGuard?style=flat-square&color=6C8CD5&label=Release" alt="Latest Release" /></a>
    <img src="https://img.shields.io/badge/Windows-11-0078D6?style=flat-square" alt="Windows 11" />
    <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-4CAF50?style=flat-square" alt="MIT License" /></a>
    <img src="https://img.shields.io/badge/Telemetry-None-2B3037?style=flat-square" alt="No Telemetry" />
</p>

<p align="center">
    <a href="#download">Download</a> ·
    <a href="#heuristic-auto-sleep">Heuristic Auto-Sleep</a> ·
    <a href="#live-monitoring-and-persistent-overrides">Monitoring</a> ·
    <a href="#keep-awake-and-auto-sleep-guard">Keep Awake &amp; Guard</a> ·
    <a href="#timeline-power-settings-and-wol-lock">Timeline &amp; Hardware</a> ·
    <a href="#tray-and-interface">Tray &amp; UI</a> ·
    <a href="#how-it-compares">Comparison</a> ·
    <a href="#privacy">Privacy</a>
</p>

<p align="center">
    <em>Silent and hands-free by default: unsolicited toasts, pre-sleep countdown popups, and first-run wizards stay off unless enabled in Settings. WakeGuard learns your PC quietly in the background and stays out of your way until you open it.</em>
</p>

<p align="center">
    <img src="docs/screenshots/dashboard.png" alt="WakeGuard Dashboard showing the 24-hour sleep/wake activity chart, mode switcher, and live resource breakdown" width="800" />
    <br />
    <sub><em>Main dashboard: 24-hour activity and sleep timeline, quick mode controls, and live resource attribution.</em></sub>
</p>

---

## Heuristic Auto-Sleep

Adaptive sleep autopilot that learns what *idle* and *real work* actually look like on your machine—so background noise doesn't keep your PC awake all night, and long exports, calls, or games never get interrupted.

- **Context-aware baselines & noise pruning:** Tracks rolling quiet floors across CPU, GPU (`3D`, `Compute`, and `VideoEncode`), Disk I/O, and split Upload/Download Network—separated for AC vs. battery and docked vs. internal laptop displays—with floor-to-edge deadbands, burst bridging, post-job sleep snapping, and sensor-dropout freezing.
- **Activity-aware habits & behavioral recognition:** Smoothly detects concurrent activities (`Gaming`, `WatchingVideo`, `ListeningAudio`, `Creating`, `Call`, `Remote`, `Locked`) and learns from how you use apps (games, video players, remote-streaming hosts, and creative apps). Adapts cleanly to clean-exit vs. mid-task departures and isolates weekday vs. weekend break habits without cross-polluting counts.
- **Games, media, remote sessions & hardware vetoes:** Uses read-only metadata for Game Bar, Steam, Epic, EA, Ubisoft, GOG, Riot, and Xbox games (safe with anti-cheat, per-monitor occlusion checks, Alt-Tab grace, and unattended menu fallback); reads Windows media sessions (GSMTC) so paused browser tabs never block sleep; tracks RDP and remote streaming (Sunshine, Apollo, Vibepollo, Steam Remote Play, Moonlight, Parsec, GeForce NOW); respects Presentation Mode, active multi-user Windows sessions, and Windows Human Presence Sensors; gives Bluetooth audio prompt screen-off with extra sleep patience; and protects removable-drive writes, inbound SMB/media streams, print jobs, Explorer copies, and capped installers.
- **Modern Standby (S0ix), laptop protection & quick-wake patience:** Cooperates cleanly with Modern Standby (S0ix) and classic S3; triggers lid-closed rapid-drain or thermal ("hot-bag") emergency hibernate on battery-powered laptops; silently auto-seeds machine-archetype defaults (with an optional override in Settings); and adapts display patience passively when you wake the screen within 15 seconds without inflating sleep wait.
- **Clean credit, Learned From You & passive transparency:** Attributes helper and child processes (WebView, launcher helpers, compilers) to their owning app, treats VM/WSL/Docker hosts as unattended work, excludes generic OS host processes (`svchost`, `MsMpEng`, etc.) and WakeGuard itself from learning, routes learned adaptations through a cascading **Undo** ledger, and shows live structured decision reasons, 7-day outcomes, learning confidence, and **Background Work Score** inside the app.

<p align="center">
    <img src="docs/screenshots/heuristic-auto-sleep.jpg" alt="WakeGuard Heuristic Auto-Sleep panel showing learned baseline, background work score, sensitivity policy, and game and remote desktop awareness" width="860" />
    <br />
    <sub><em>Heuristic Auto-Sleep: learned quiet baseline, live Background Work Score, 7-day outcomes, and game/media/remote session policies.</em></sub>
</p>

<p align="center">
    <img src="docs/screenshots/heuristic-auto-sleep-signals.jpg" alt="WakeGuard Heuristic Auto-Sleep lower panel showing Signal Health and Dynamic Pruning table, Stuck Keep-Awakes and Ghost Wakes mitigations, Learned From You undo ledger, and Technical Details" width="860" />
    <br />
    <sub><em>Heuristic Auto-Sleep (continued): Signal Health &amp; Dynamic Pruning, stuck-hold and ghost-wake mitigations, Learned From You undo ledger, and live Technical Details.</em></sub>
</p>

---

## Live Monitoring and Persistent Overrides

Windows hides why your PC refuses to turn off its screen or go to sleep behind ephemeral `powercfg /requests` output—and driver audio holds never tell you which app actually owns the sound stream. WakeGuard tracks everything live and keeps history clean.

- **Four-state tray indicator:** See at a glance whether the PC **Can sleep** (green), holds only **Ignored** requests covered by overrides (amber), is actively **Blocked** past timeout (red), or is **Paused** (gray).
- **Offenders-only history & plain-English dashboard:** Normal transient holds appear live in the **What's happening** summary without cluttering persistent history. Callers are archived only when overridden or when blocking past `timeout + grace buffer` (`60 s` default).
- **Duplicate-free `powercfg /requestsoverride`:** Add or toggle `DISPLAY`, `SYSTEM`, `AWAYMODE`, and `EXECUTION` overrides with exact Windows verification and a single persistent record per caller.
- **On-demand audio attribution & reversible stuck-hold mitigations:** Whenever a `[DRIVER]` audio stream holds the PC awake, WakeGuard resolves active WASAPI render sessions passively (with optional quick-action toast alerts in Settings). Stuck keep-awakes and repeat ghost-wakers receive strictly finite-TTL temporary mitigations with automatic Re-Observation Probes (**Undo**, **Probe Now**, **Always Allow**).

---

## Keep Awake and Auto-Sleep Guard

Mutually exclusive manual modes let you override sleep policy intentionally with zero mode conflicts.

- **Keep Awake:** Holds the system awake via `SetThreadExecutionState` (with optional display keep-awake and interactive shutdown/sign-out pause via `ShutdownBlockReasonCreate`), paired with `ANY` or `ALL` auto-release rules for timers, CPU load, network traffic, process exit, and battery level—plus Quick Power Actions (`Sleep`, `Hibernate`, `Lock`, `Turn Off Displays`, `Restart`, `Shut Down`).
- **Auto-Sleep Guard:** Enforces custom Keyboard/Mouse/XInput idle timers (hardened against cursor jitter) protected by WASAPI audio detection, fullscreen & layered game detection, RDP/streaming sessions, external power request checks, and optional temporary power plan switching.

---

## Timeline, Power Settings and WoL Lock

Full visibility into why your PC woke up, which device armed it, and what Windows changed behind your back.

- **24-hour cycle chart & Sleep Timeline:** Scrub daily Sleep, Quiet, Active, and Blocked states directly on the smoothed Dashboard chart or drill into Windows Event Log entries (`Kernel-Power`, `Power-Troubleshooter`, `User32`, plan changes, and violation spans) with CSV export.
- **Power plans & wake-armed hardware:** Inspect and adjust Display, Sleep, Away Mode, and Wake Timers across AC/DC plans, toggle wake permissions on hardware devices, and adjust NIC wake properties (`*WakeOnPattern`, `Wake on Magic Packet`, etc.).
- **Ethernet Wake-on-LAN hard lock (`WolLockGuard`):** Hard-locks `*WakeOnMagicPacket` on wired Ethernet adapters and `S5WakeOnLan` across all adapters so automated actions and `Revert All` can never break remote wake—plus read-only Fast Startup & Hibernate health diagnostics.
- **Command previews, Change Log & portable profiles:** Every OS write previews exact commands before execution, verifies state on read-back, logs to an append-only audit trail, supports reverse-order **Revert All Managed Changes**, and supports portable `seed.json` and per-user learned-profile JSON export/import.

---

## Tray and Interface

- **Native Windows 11 appearance:** Crisp dark and light themes rendered on a Windows 11 Mica backdrop (`System`, `Light`, or `Dark` mode) inside fixed-size windows with scrollable tables that never jump around.
- **Minimal idle footprint:** Built on Avalonia UI with `Win32CompositionMode.RedirectionSurface`, event-driven audio/webcam watches, adaptive tick cadence (`1 s` while visible, `3 s`–`10 s` in the tray), single-snapshot process reads, and suspended UI timers while hidden in the tray.
- **Start with Windows (`--tray`) & single-instance:** Registers an elevated Task Scheduler logon task starting silently in the tray; launching again activates the running window cleanly.
- **Automatic in-app updates:** Checks GitHub Releases on your chosen schedule (`Daily`, `Weekly`, `Every two weeks`, or manual only), shows release notes, verifies SHA-256 checksums, swaps the executable or runs the silent installer in place, and restarts seamlessly.

---

## How It Compares

| | Windows Power Options | PowerToys Awake | `powercfg` CLI | WakeGuard |
|---|---|---|---|---|
| **Blockers & overrides** | Hidden | — | Manual commands, ephemeral `/requests` view | Live dashboard, offenders-only SQLite history, WASAPI audio attribution & persistent overrides |
| **Keep Awake rules** | — | Manual timer or indefinite hold | — | Session holds + Timer, CPU, Network, Process & Battery `ANY` / `ALL` auto-release rules |
| **Adaptive auto-sleep** | Fixed idle timer only | — | Fixed timeouts only | Context-split baselines, GPU Compute/Encode, GSMTC/Presence/Presentation/Multi-User vetoes, S0ix & Hot-Bag guard |
| **Sleep/wake diagnostics** | Event Viewer (raw XML) | — | Separate `/lastwake`, `/sleepstudy` dumps | Unified 24-hour chart, live DecisionReason, 7-day outcomes & filterable Event Log Timeline with CSV export |
| **Hardware & WoL safety** | Buried Device Manager tabs | — | Raw `/devicedisablewake` flags | Safe NIC/device tables, **Ethernet WoL Hard Lock**, command previews & reverse-order **Revert All** |
| **UI & updates** | Classic Control Panel / Settings | Fluent mini utility | Console only | Open source (MIT); silent-by-default Windows 11 Mica UI, cascading **Undo** & SHA-256-verified auto-updates |

---

## Download

Get the latest Windows 11 build from the [Releases](https://github.com/Daddysucc/WakeGuard/releases/latest) page:

| Package | File (`x64`) | Notes |
|---|---|---|
| **Installer** *(Recommended)* | `WakeGuard-Installer.win-x64.exe` | Installs to `Program Files` with a Start Menu shortcut, Windows uninstaller, and automatic silent in-app updates. |
| **Portable** | `WakeGuard.win-x64.exe` | Self-contained single-file executable. No install required; updates itself in place. |

Also built for `win-arm64` (`WakeGuard-Installer.win-arm64.exe` and `WakeGuard.win-arm64.exe`).

> [!NOTE]
> WakeGuard always runs with Administrator rights, because reading/writing `powercfg` overrides, power schemes, device wake flags, NIC wake properties, and elevated startup tasks requires them. The installer registers a `WakeGuard Launcher` Task Scheduler task (highest privileges, your account), so opening WakeGuard starts it elevated without a UAC prompt each time. Portable copies ask through UAC instead, since a no-prompt elevated task must point at an executable only administrators can replace.
>
> Releases are currently unsigned, so Windows SmartScreen may prompt on first launch: click **More info** → **Run anyway**.

---

## Building from Source

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download) on Windows 11:

```powershell
dotnet build WakeGuard.sln -c Release
dotnet test WakeGuard.sln -c Release --no-build
```

To publish a standalone single-file executable:

```powershell
dotnet publish src/WakeGuard.App/WakeGuard.App.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:Version=1.2.1 -o publish/win-x64
```

Outputs a standalone `WakeGuard.App.exe` to `publish/win-x64/`.

---

## Privacy

WakeGuard collects no personal data, has no analytics, and runs with zero telemetry. Settings, blocker history, and the audit Change Log stay locally in `%ProgramData%\WakeGuard\wakeguard.db`, per-user learned profiles stay in `%ProgramData%\WakeGuard\Profiles\<SID>\learned-profile.json` (with automatic `%LocalAppData%` fallback when `%ProgramData%` is read-only), and the optional decision log (off by default) stays locally in `%ProgramData%\WakeGuard\decision-log`.

Network requests are made **only** for optional GitHub update checks and downloads (weekly by default; set to **Never** under **Settings › Updates** to run 100% offline):

- **GitHub API** (`api.github.com`): checks the latest stable release version and SHA-256 asset digests (`https://api.github.com/repos/Daddysucc/WakeGuard/releases/latest`).
- **GitHub Raw Content** (`raw.githubusercontent.com`): fetches `Changelog.md` for the available version to display What's New release notes.
- **GitHub Releases** (`github.com`): downloads the verified executable binary only when you explicitly click **Update & Restart**.

---

## License

MIT License — see [LICENSE](LICENSE).
