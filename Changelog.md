# Changelog

## Unreleased

- WakeGuard now always starts with Administrator rights and no UAC prompt: the installer registers a `WakeGuard Launcher` task that opening WakeGuard uses to start elevated. Previously the app launched by the installer could run without Administrator rights, and every later start showed a UAC prompt.
- Heuristic Auto-Sleep no longer mistakes long unattended jobs (downloads, renders, backups) for idle noise: they used to be pruned after about 15 minutes and the PC slept about 22 minutes in. Only low-level chatter is pruned now.
- Stuck wakelocks are judged by the CPU and disk activity of the process that holds them, when it can be measured: a working process keeps its wakelock (up to 3 hours while you're away), and an idle one is treated as stuck even while other work keeps the machine busy.
- Temporary request overrides now keep and restore your own existing override for the same program instead of replacing and then deleting it; temporary wake disables re-arm the exact device that was disarmed; and a failed automatic revert is retried instead of forgotten.
- A mitigation probe no longer re-applies a mitigation because a program held its wakelock while you were using the PC.
- The Start with Windows task now runs WakeGuard at normal priority (it ran at below-normal CPU and low I/O priority).

## 1.0.1

- Added Windows Installer packages (`WakeGuard-Installer.win-x64.exe` and `WakeGuard-Installer.win-arm64.exe`) that install to `Program Files`, create a Start Menu shortcut and optional Desktop shortcut, register a Windows Installed Apps uninstaller, and clean up the Windows startup task on uninstall while keeping user history and settings intact.
- Added automatic silent installer handoff when updating installed copies from inside WakeGuard, while portable copies continue replacing themselves in place.

## 1.0.0

Initial public release of WakeGuard for Windows 11.

### Live Monitoring & Persistent Overrides
- Monitor live `powercfg /requests` holds across processes, drivers, and services with a 4-state Windows notification tray icon (`Can sleep`, `Ignored`, `Blocked`, `Paused`).
- Store persistent offenders-only history (`timeout + grace_buffer`) and apply duplicate-free `powercfg /requestsoverride` entries backed by read-back verification.
- Attribute generic audio `[DRIVER]` holds to active WASAPI render sessions on demand, with non-activating quick action toast alerts (`Block`, `Ignore Once`, `Allow`).

### Adaptive Sleep Control Modes
- **Heuristic Auto-Sleep:** Learns rolling quiet baselines and active-work highs across CPU, GPU, Disk I/O, and Network (plus an adaptive 24-hour routine), dynamically prunes noisy idle signals with shadow recovery, protects active media, calls, and games (Game Bar + Steam, Epic, GOG, EA, Ubisoft, Riot, and Xbox libraries with kernel path resolution, window occlusion checks, Alt-Tab grace, and unattended menu fallback), and catches stuck keep-awakes or repeat ghost-wakers using reversible finite-TTL mitigations.
- **Keep Awake:** Session `SetThreadExecutionState` holds with optional shutdown/sign-out pause and `ANY` / `ALL` auto-release rules (Timer, CPU, Network, Process exit, Battery) plus Quick Power Actions.
- **Auto-Sleep Guard:** Custom Keyboard/Mouse/XInput idle timers protected by WASAPI audio, fullscreen, layered game detection, RDP sessions, and optional power plan switching.

### Timeline, Power Settings, Safety & Updates
- Visualize daily sleep, quiet, active, and blocked intervals on the interactive 24-hour Dashboard chart and queryable Event Log Timeline with CSV export.
- Manage Windows power plans, wake-armed devices, and NIC Wake-on-LAN properties while keeping wired Ethernet Magic Packet and S5 Wake-on-LAN hard-locked.
- Inspect every managed mutation in the append-only Change Log, revert everything cleanly in reverse chronological order, import portable `seed.json` profiles, and update in-place via SHA-256-verified GitHub Releases.
