<p align="center">
    <img src="favicon.png" alt="WakeGuard Icon" width="128" />
</p>

<h1 align="center">WakeGuard</h1>

<p align="center">
    Intelligent sleep automation, persistent power-request overrides, hardware wake auditing, and Wake-on-LAN protection for Windows 11.
</p>

<p align="center">
    <a href="https://github.com/Daddysucc/WakeGuard/releases/latest"><img src="https://img.shields.io/github/v/release/Daddysucc/WakeGuard?style=flat-square&color=6C8CD5&label=Release" alt="Latest Release" /></a>
    <img src="https://img.shields.io/badge/Windows-11-0078D6?style=flat-square" alt="Windows 11" />
    <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-4CAF50?style=flat-square" alt="MIT License" /></a>
    <img src="https://img.shields.io/badge/Telemetry-None-2B3037?style=flat-square" alt="No Telemetry" />
</p>

<p align="center">
    <a href="#download">Download</a> ·
    <a href="#live-monitoring-and-persistent-overrides">Monitoring</a> ·
    <a href="#heuristic-auto-sleep">Heuristic Auto-Sleep</a> ·
    <a href="#keep-awake-and-auto-sleep-guard">Keep Awake &amp; Guard</a> ·
    <a href="#timeline-power-settings-and-wol-lock">Timeline &amp; Hardware</a> ·
    <a href="#how-it-compares">Comparison</a> ·
    <a href="#privacy">Privacy</a>
</p>

---

## Live Monitoring and Persistent Overrides

Windows hides why your PC refuses to turn off its screen or go to sleep behind ephemeral `powercfg /requests` output—and driver audio holds never tell you which app actually owns the sound stream. WakeGuard tracks everything live and keeps history clean.

- **Four-state tray indicator:** See at a glance whether the PC **Can sleep** (green), holds only **Ignored** requests covered by overrides (amber), is actively **Blocked** past timeout (red), or is **Paused** (gray).
- **Offenders-only history:** Normal transient holds appear live on the Dashboard without cluttering persistent history. Callers are archived only when overridden or when blocking past `timeout + grace buffer` (`60 s` default).
- **Duplicate-free `powercfg /requestsoverride`:** Add or toggle `DISPLAY`, `SYSTEM`, `AWAYMODE`, and `EXECUTION` overrides with exact Windows verification and a single persistent record per caller.
- **On-demand audio attribution & action toasts:** Whenever a `[DRIVER]` audio stream holds the PC awake, WakeGuard resolves active WASAPI render sessions and pops non-activating alerts with one-click **Block**, **Ignore Once**, or **Allow**.

---

## Heuristic Auto-Sleep

Adaptive sleep autopilot that learns what *idle* and *real work* actually look like on your machine—so background telemetry doesn't keep your PC awake all night, and long exports, calls, or games never get interrupted.

- **Dynamic quiet baselines & noise pruning:** Tracks rolling quiet baselines and active-work peaks across CPU, GPU, Disk I/O, and Network alongside your learned 24-hour active routine. Consistently chatty idle signals are automatically down-weighted or pruned with shadow recovery if real work resumes.
- **Automatic game detection:** Recognizes fullscreen and windowed games via Windows Game Bar and Steam, Epic, EA, Ubisoft, GOG, Riot, and Xbox libraries plus launcher process ancestry. Uses read-only kernel/Win32 queries (safe with anti-cheat), per-monitor occlusion checks, Alt-Tab grace, and an optional unattended game menu fallback.
- **Media, call & remote protection:** Respects audible audio playback, active camera/microphone sessions, video decode, and native Windows Remote Desktop (RDP) sessions.
- **Reversible stuck-hold & ghost-wake mitigations:** Detects stuck keep-awakes and repeat ghost-wakers, applies strictly finite-TTL temporary mitigations with automatic Re-Observation Probes (**Undo**, **Probe Now**, **Always Allow**), and shows a cancelable pre-sleep countdown before sleeping.

---

## Keep Awake and Auto-Sleep Guard

Mutually exclusive manual modes let you override sleep policy intentionally with zero mode conflicts.

- **Keep Awake:** Holds the system awake via `SetThreadExecutionState` (with optional display keep-awake and interactive shutdown/sign-out pause via `ShutdownBlockReasonCreate`), paired with `ANY` or `ALL` auto-release rules for timers, CPU load, network traffic, process exit, and battery level—plus Quick Power Actions (`Sleep`, `Hibernate`, `Lock`, `Turn Off Displays`, `Restart`, `Shut Down`).
- **Auto-Sleep Guard:** Enforces custom Keyboard/Mouse/XInput idle timers (hardened against cursor jitter) protected by WASAPI audio detection, fullscreen & layered game detection, RDP sessions, external power request checks, and optional temporary power plan switching.

---

## Timeline, Power Settings and WoL Lock

Full visibility into why your PC woke up, which device armed it, and what Windows changed behind your back.

- **24-hour cycle chart & Sleep Timeline:** Scrub daily Sleep, Quiet, Active, and Blocked states directly on the Dashboard or drill into Windows Event Log entries (`Kernel-Power`, `Power-Troubleshooter`, `User32`, plan changes, and violation spans) with CSV export.
- **Power plans & wake-armed hardware:** Inspect and adjust Display, Sleep, Away Mode, and Wake Timers across AC/DC plans, toggle wake permissions on hardware devices, and adjust NIC wake properties (`*WakeOnPattern`, `Wake on Magic Packet`, etc.).
- **Ethernet Wake-on-LAN hard lock (`WolLockGuard`):** Hard-locks `*WakeOnMagicPacket` on wired Ethernet adapters and `S5WakeOnLan` across all adapters so automated actions and `Revert All` can never break remote wake—plus read-only Fast Startup & Hibernate health diagnostics.
- **Command previews, Change Log & `seed.json`:** Every OS write previews exact commands before execution, verifies state on read-back, logs to an append-only audit trail, supports reverse-order **Revert All Managed Changes**, and reconciles portable `seed.json` profiles cleanly on first run.

---

## Tray and Interface

- **Native Windows 11 appearance:** Crisp dark and light themes rendered on a Windows 11 Mica backdrop (`System`, `Light`, or `Dark` mode).
- **Minimal idle footprint:** Built on Avalonia UI with `Win32CompositionMode.RedirectionSurface` and software rendering, suspended UI timers while hidden in the tray, and on-demand hardware queries.
- **Start with Windows (`--tray`) & single-instance:** Registers an elevated Task Scheduler logon task starting silently in the tray; launching again activates the running window cleanly.
- **Automatic in-app updates:** Checks GitHub Releases on your chosen schedule (`Daily`, `Weekly`, `Every two weeks`, or manual only), shows release notes, verifies SHA-256 checksums, swaps the executable in place, and restarts seamlessly.

---

## How It Compares

| | Windows Power Options | PowerToys Awake | `powercfg` CLI | WakeGuard |
|---|---|---|---|---|
| **Blockers & overrides** | Hidden | — | Manual commands, ephemeral `/requests` view | Live dashboard, offenders-only SQLite history, WASAPI audio attribution & persistent overrides |
| **Keep Awake rules** | — | Manual timer or indefinite hold | — | Session holds + Timer, CPU, Network, Process & Battery `ANY` / `ALL` auto-release rules |
| **Adaptive auto-sleep** | Fixed idle timer only | — | Fixed timeouts only | Self-learning baselines, noise pruning, 24h routine, game/RDP/call holds & ghost-wake probing |
| **Sleep/wake diagnostics** | Event Viewer (raw XML) | — | Separate `/lastwake`, `/sleepstudy` dumps | Unified 24-hour chart & filterable Event Log Timeline with CSV export |
| **Hardware & WoL safety** | Buried Device Manager tabs | — | Raw `/devicedisablewake` flags | Safe NIC/device tables, **Ethernet WoL Hard Lock**, command previews & reverse-order **Revert All** |
| **UI & updates** | Classic Control Panel / Settings | Fluent mini utility | Console only | Open source (MIT); Windows 11 Mica UI, low idle footprint & SHA-256-verified auto-updates |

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
dotnet publish src/WakeGuard.App/WakeGuard.App.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:Version=1.0.1 -o publish/win-x64
```

Outputs a standalone `WakeGuard.App.exe` to `publish/win-x64/`.

---

## Privacy

WakeGuard collects no personal data, has no analytics, and runs with zero telemetry. Settings, blocker history, learned heuristic baselines, and the audit Change Log stay locally on your machine in `%ProgramData%\WakeGuard\wakeguard.db`.

Network requests are made **only** for optional GitHub update checks and downloads (weekly by default; set to **Never** under **Settings → Updates** to run 100% offline):

- **GitHub API** (`api.github.com`): checks the latest stable release version and SHA-256 asset digests (`https://api.github.com/repos/Daddysucc/WakeGuard/releases/latest`).
- **GitHub Raw Content** (`raw.githubusercontent.com`): fetches `Changelog.md` for the available version to display What's New release notes.
- **GitHub Releases** (`github.com`): downloads the verified executable binary only when you explicitly click **Update & Restart**.

---

## License

MIT License — see [LICENSE](LICENSE).
