# WakeGuard

**WakeGuard** is a Windows 11 desktop utility (`.NET 10` / **Avalonia UI**) for monitoring Windows power requests ("wakelocks"), catching display-off and idle-sleep failures past your active power plan timeout, persistently managing `powercfg /requestsoverride` entries without duplicates, inspecting daily sleep/wake timelines, and managing sleep-related power plan and hardware settings safely.

---

## Requirements & Running as Administrator

- **OS:** Windows 11 (x64) with `.NET 10` SDK / Desktop Runtime (`net10.0-windows`).
- **Administrator Privileges (`requireAdministrator`):** Modifying power request overrides (`powercfg /requestsoverride`), power schemes (`powercfg /setacvalueindex`), device wake permissions (`powercfg /devicedisablewake`), network adapter wake settings (`Set-NetAdapterAdvancedProperty`), and Task Scheduler registration all require an elevated Administrator token. `WakeGuard.App` embeds `app.manifest` requesting `requireAdministrator`.

---

## Building & Publishing a Release Build

Build and run all unit tests (zero live OS mutations occur during build or test):

```powershell
dotnet build WakeGuard.sln
dotnet test WakeGuard.sln
```

Publish a Release build before wiring up **Start with Windows** so Task Scheduler does not point at a temporary `bin\Debug` folder:

```powershell
dotnet publish src\WakeGuard.App\WakeGuard.App.csproj -c Release -r win-x64 --self-contained false -o C:\Program Files\WakeGuard
```

> **Important:** WakeGuard displays the exact target executable path inside the Onboarding wizard and **Settings & Change Log** before registering a scheduled task, and warns you whenever it detects a `bin\Debug` path.

---

## Lightweight Avalonia UI, Theme & System Tray Behavior

- **Minimal CPU/RAM Footprint:** `WakeGuard.App` uses Avalonia UI with `Win32CompositionMode.RedirectionSurface` and `Win32RenderingMode.Software`, `ShutdownMode.OnExplicitShutdown`, UI-timer suspension while minimized or hidden to tray, and on-demand-only query tabs so background idle overhead remains near zero.
- **Afterglow Visual Theme & Mica Backdrop:** Supports **System**, **Light**, and **Dark** theme variants (persisted in SQLite and switchable under **Settings & Change Log**) paired with Windows 11 Mica backdrop and `OffScreenMargin` maximized window padding.
- **Start with Windows (`--tray`):** Enabling **Start with Windows** registers a Task Scheduler logon task named **`WakeGuard`** configured with highest privileges, unlimited execution time (`PT0S`), and `--tray` (starts hidden in the native system tray). Launching `WakeGuard.App.exe` again signals the running instance via a single-instance named pipe to restore and activate.
- **Close to Tray:** When **Minimize to system tray** is enabled (default `ON`), closing (`X`) or minimizing hides the window to the tray icon so monitoring and sleep automation keep running. Use Tray → **Exit** for clean shutdown and execution-state release.

---

## Monitoring Model, Sleep Modes & Safety

- **Tray Icon Color States:**
  - **Green (`Can sleep`):** No active power requests are blocking display turn-off or idle sleep.
  - **Amber (`Ignored: N request(s)`):** Active power requests exist, but all are matched by Windows `powercfg /requestsoverride` entries.
  - **Red (`Blocked by ...`):** One or more unignored requests are keeping the display or system awake.
  - **Gray (`Paused`):** Monitoring is temporarily paused from the tray menu.
- **Offenders-Only History (`%ProgramData%\WakeGuard\wakeguard.db`):** Normal transient activity is shown live on the Dashboard without cluttering persistent history. Callers are saved to `request_entities` only when already overridden or remaining blocking past `timeout + grace_buffer` (`60 s` default).
- **Dashboard 24-Hour Cycle Overview:** Visualizes sleeping, quiet/display-off, active, and blocked intervals alongside transition guides and any detected post-wake spurious-wake markers (`SleepCycleChart`, clickable to jump to the full **Timeline**).
- **Sleep Control Modes (Mutually Exclusive, Manual Override Precedence):**
  - **Monitor Only:** Passive `powercfg` tracking and audit logging without active holds or forced sleep.
  - **Heuristic Auto-Sleep (Adaptive):** Learns rolling quiet baselines and active-work highs across CPU, GPU, Disk I/O, and Network (plus an adaptive 24-hour routine), dynamically down-weights/prunes noisy idle signals with shadow recovery, protects active media, webcam/microphone calls, video decode, native Windows RDP sessions, and games (via Game Bar + Steam/Epic/GOG/EA/Ubisoft/Riot/Xbox libraries and launcher process trees with window-occlusion checks, anti-cheat-safe kernel path lookup, Alt-Tab grace, and an **Unattended Game Menu Fallback**), catches stuck keep-awakes and repeat ghost-wakers using strictly reversible finite-TTL mitigations with automatic Re-Observation Probes (`Undo`, `Probe Now`, `Always Allow`), and shows a cancelable pre-sleep countdown once quiet.
  - **Keep Awake:** Temporary `SetThreadExecutionState` session holds (plus optional `ShutdownBlockReasonCreate` pause on interactive shutdown/sign-out) with Timer, CPU, Network, Process exit, and Battery auto-release rules (`ANY` or `ALL`), startup/wake options, and Quick Power Actions.
  - **Auto-Sleep Guard:** Custom Keyboard/Mouse/XInput idle timers (with `GetLastInputInfo`-primary + edge-triggered physical-key input hardening and jitter filtering) protected by WASAPI audio detection, fullscreen detection, layered game detection, native Windows RDP session protection, external power requests, and optional power plan switching.
- **On-Demand WASAPI Audio Attribution & In-App Toasts:** When `powercfg /requests` reports an active audio `[DRIVER]` request, WakeGuard resolves active WASAPI render sessions on demand. Elevated-safe bottom-right toast popups (`ShowActivated="False"`) provide one-click **Block**, **Ignore Once**, and **Allow** actions.

---

## Portable First-Run Seed Profiles (`seed.json`)

`WakeGuard` ships generic and machine-agnostic:

1. On first run (when `setup_completed` is not yet stored in SQLite), the **Onboarding & Discovery** wizard checks for an optional external seed file in order:
   1. `%ProgramData%\WakeGuard\seed.json`
   2. `seed.json` next to `WakeGuard.App.exe`
   3. Any `.json` file selected manually via **Load seed.json...**
2. When loaded, WakeGuard reconciles every override, managed power setting, and reference note against live Windows state (`Found`, `Missing`, `Drifted`) before importing—without auto-mutating `Missing` or `Drifted` items until you click **Re-apply**.
3. If no `seed.json` is present, WakeGuard scans existing `powercfg /requestsoverride` entries so you can choose which overrides to adopt as **Managed**.
4. See [seed.example.json](seed.example.json) for the schema (`seed.json` is gitignored).

---

## Ethernet Wake-on-LAN Hard Lock & Safety

- **Generic Ethernet WoL Protection (`WolLockGuard`):** Hard-locks `*WakeOnMagicPacket` on wired Ethernet adapters and `S5WakeOnLan` on any adapter across both Core services and the UI (`LOCKED`), while keeping `*WakeOnPattern` configurable.
- **Fast Startup & Hibernate Health Check (Read-Only):** Inspects `HiberbootEnabled` and `HibernateEnabled` on **Power Settings** and warns if either may block Wake-on-LAN from shutdown (`S5`).
- **Command Previews & Reversibility:** Every Windows mutation previews exact commands before execution, performs read-back verification, logs to the append-only `change_log` table, and supports **Revert All Managed Changes** in strict reverse chronological order.
