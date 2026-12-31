# Changelog

## 1.3.4

A focused correctness release enforcing strict **most-recent-to-least-recent** timestamp ordering across every timestamped list in WakeGuard.

### Newest-First Timestamp Ordering
- **What Changed & Why → Recent & Learned Adjustments:** Kept `sleepStartUtc` strictly for selecting the daypart bucket while stamping `"Added extra patience for … breaks"` entries with the actual recording time (`nowUtc`). Explicitly sorted `GetRecentLearningChanges()` and `GetLearnedAdjustments()` by `AtUtc` descending (tie-breaking on insertion index descending) and kept the backing lists sorted ascending before cap-trimming across inserts, normalization, and restored snapshots so out-of-order timestamps never appear above newer entries or evict newer history.
- **What Changed & Why → Locked & Ignored:** Persisted `AlwaysAllowedAddedUtc` per key for newly pinned items (cleared on remove/reset), sorted `GetLockedOrIgnoredItemsFromBaseline()` by `LockedAtUtc` descending, and updated `LockedOrIgnoredRowViewModel` in place via `CollectionSync` so displayed timestamps always match sort order. Legacy `Always Allowed` pins saved without a timestamp now stay at `DateTimeOffset.MinValue` and render `"Earlier"` at the bottom instead of jumping to the top with `UtcNow`.
- **Active Temporary Mitigations:** Sorted active mitigations by `CreatedUtc` descending (then `ExpiresUtc` descending, then `MitigationId`) in both `SleepControlCoordinator.GetActiveTemporaryMitigations()` and all `HeuristicAutoSleepEvaluator` result paths covering **Heuristic → Activity & Locks** and **Blockers & Overrides**.
- **Change Log & Override Change History:** Defensively sorted `ChangeLogEntries` and `SelectedChangeLog` by `TimestampUtc` descending then `Id` descending to handle backward clock shifts while keeping `Revert All` strictly on execution `Id` order.

## 1.3.3

A focused usability and correctness release making **Restore** in **Heuristic → What Changed & Why → Locked & Ignored** truly reversible.

### True Reversible Restore
- **Snapshot & chronological return to `Recent`:** Undoing or ignoring an entry in *Recent* now persists an optional pre-undo snapshot of the removed `Recent` item(s), adjustment record(s), and prior learned state on the lock entry in `learned-profile.json`. Clicking **Restore** reverses the lock, restores the learned state, re-inserts the entry back into *Recent* in its exact original chronological position (respecting list caps and deduplication), and clears the consumed snapshot so profile size stays bounded.
- **Forward time-decay on delayed restores:** When restoring an item days or weeks later, WakeGuard applies the normal forward time-decay to `nowUtc` across signal trust, app care, patience timers, hibernate caution, learned app-activity counters, and wakelock posteriors instead of resurrecting stale un-decayed values.
- **Graceful fallback & zero live OS commands:** Legacy `v1.3.2` lock entries without a snapshot, manual *Game Ignore List* entries, and Blockers *Always Allow* pins continue to clear cleanly and resume fresh learning. **Restore** never triggers live `powercfg` or wake-disarm commands directly; *Change Log* now distinguishes restored prior learning from resumed fresh learning, and **Reset Learning** / **Reset Everything** clear all lock snapshots cleanly.

## 1.3.2

A major reliability, safety, and cross-PC portability release building on `1.3.1`, adding ghost-wake HID protection, clearer learned-trust cues, and fixes from a whole-program audit pass.

### Learned Trust & Ghost-Wake Safety
- **Normalized learned `Trust` column & plain-English activity cues:** Heuristic signal rows now display a normalized `Trust` value alongside plain-English live activity scaling explanations so it is clear how learned feedback is influencing sleep decisions.
- **HID/USB ghost-wake protection & 24-hour burst window:** Protected keyboards, mice, and other HID/USB input devices—plus the last remaining non-network wake device—from being automatically disarmed during ghost-wake mitigation, and moved burst tracking to a 24-hour window.

### Cross-PC & Non-English Windows Portability
- **Locale-independent overrides & PnP wake protection:** Added locale-independent Registry reading for wake-request overrides (falling back safely or failing closed when localized `powercfg` output is unrecognized), PnP class-GUID checks for localized HID/USB wake protection, Wake-on-LAN lock hardening, and broader non-English parsing in `powercfg /lastwake` and wake-timer scheduled task detection.

### Whole-Program Reliability, Telemetry & UI Hardening
- **Data-loss & storage protection:** Prevented transient `IOException` locks on `learned-profile.json` from overwriting the learned profile or legacy SQLite blob; moved `PRAGMA busy_timeout=5000` ahead of `PRAGMA journal_mode=WAL`; made backup imports run in a single SQLite transaction while stripping foreign active OS mitigations and corrupt legacy blobs; and cleared pending history/change-log queues and sleep-outcome snapshots on resets.
- **Shutdown, countdown & OS-revert safety:** Split `WM_QUERYENDSESSION` from confirmed `WM_ENDSESSION` so cancelled shutdowns or Restart Manager probes no longer exit WakeGuard; closed/cancelled open countdown and toast windows before service teardown; restored Auto-Sleep power plans on exit; prevented duplicate/post-dispose/mode-switch countdown races; added per-item exception resilience across temporary mitigation cleanup, startup reconcile, `Revert All` (including multi-instance drivers), and `shutdown.exe` actions; and enforced `_stateLock`/`_learnedGate` snapshotting on UI reads and copy-on-write settings updates.
- **Telemetry & heuristic guards:** Fixed `DISPLAYCONFIG_PATH_INFO` `targetAvailable` offset (`60` instead of `64`); stopped 1 Hz resource polling storms on closed-lid laptops during thermal PDH backoff; cleared stale split network rates and resource timestamps on zero/resume paths; sanitized non-finite GPU PDH and audio peak values; preserved last-known-good process snapshots on transient errors (holding Keep Awake Process-Exit rules when empty); and tightened forward clock-jump / post-suspend gap resets.
- **UI polish & `780×640` layout fixes:** Committed Keep Awake target process and time fields on `LostFocus`/`Enter` (with 12-hour locale roll-forward), widened the *Blockers & Overrides* status column so `D`/`S` badges never clip, promoted *Power Settings* and *Change Log* headers above `Technical Details` (with wrapping subtitle and right-aligned buttons), bounded the Dashboard plan chip at `780×640`, and replaced remaining raw jargon/CLI flags outside *Technical Details* with plain-English wording.

## 1.3.1

A focused maintenance and safety release hardening the **Heuristic Auto-Sleep** engine, enforcing mandatory cancelable warnings for destructive power actions, and adding opt-in AC power support for **Adaptive Hibernate**.

### Safety & Adaptive Hibernate
- **Mandatory cancelable countdowns for destructive actions:** Scheduled `Shut Down`, `Restart`, and `Log Off` actions now always show a cancelable warning countdown (with a 15-second minimum floor if warning time is set to `0s`), even when the optional pre-sleep countdown popup is turned off, and refuse to run unconfirmed if no countdown prompter is available. Removed the default-action binding from `"Do It Now"` and focused `"Cancel"` on open so a stray `Enter` or `Space` cancels destructive actions instead of executing them. Non-destructive `Sleep`, `Hibernate`, `Lock`, and `Turn Off Displays` remain silent by default.
- **Aligned completion-action choices:** Added `Shut Down PC` to `HeuristicViewModel.SleepActionChoices` to match `Games, Media & Presence`, and clarified the countdown toggle description in **Settings → General**.
- **Opt-in AC power support for Adaptive Hibernate:** Added an off-by-default sub-toggle (`Also hibernate on AC power for long absences`) under **Heuristic → Tuning** so desktops and plugged-in PCs—including Modern Standby (S0ix) laptops on AC—can optionally go straight to Hibernate for predicted long absences (saving power overnight without waking briefly from sleep, falling back cleanly to Sleep if Hibernate is disabled in Windows). Hibernate availability is now live-probed so runtime `powercfg -h on/off` changes take effect immediately.

### Reliability, Threading & Persistence Hardening
- **Deadlock-free power-hold threading & shutdown-block affinity:** Moved `SetThreadExecutionState` onto a dedicated single non-UI worker thread with coalesced generation ordering so holds never block on the UI thread or leak onto ThreadPool threads, and enforced non-blocking, generation-guarded UI-thread affinity for `ShutdownBlockReasonCreate`/`Destroy`.
- **Coordinator locking, teardown & reset safety:** Added short-held state locking across mode/hold transitions and learned-state mutations/exports so switching to `Monitor Only` can never orphan a hold; gated `TickAsync` across **Reset Everything**; reverted active temporary OS mitigations and prior power plans during **Import State Backup** and factory reset; surfaced and retained failed temporary OS reverts across Undo, Always Allow, reload, and reset; and eliminated `_tickLock` disposal races and post-shutdown mitigation leaks.
- **Transient file-lock resilience:** Added bounded `IOException` retry/backoff to `UserLearnedProfileStore` so transient Defender/AV locks never overwrite the primary profile from stale `.bak`, misclassify locks as corruption, crash startup, or abort power actions.

### Heuristics Engine Audit & Performance
- **Learning & state-machine fixes:** Fixed compounding per-tick decay on adaptive sleep lambda offsets, capped `Beta` in clean silent-override updates so later objections recover trust, fixed `NoteSleepExecuted` running after `Reset` in Heuristic sleeps, fixed clean-sleep learning and backward clock-jump handling in `BeginPostWakeObservation`, preserved sticky `SuppressedKinds` during pruning and undo, decayed stale wakelock/app-kind records before restoring, and fixed DST/drift-guard handling in `ObserveOfflineOrSleepGap`.
- **Scoring, scoping & lifecycle fixes:** Prevented `DisplayOnly` mitigations from masking `SystemSleep` requests, prevented `Background` CPU processes and OS maintenance from zeroing unrelated VM/protected disk work, fixed audio/capture wakelock stalls after media/game fallbacks expire, clamped display-off targets below shortened sleep targets, fixed active-game decision labels and remote-streaming context classification, deduplicated Screen row counts, fixed `AlwaysAllow` mitigation GUID leaks, rolled back failed manual probes, cleared Keep Awake holds on Factory Reset, and hardened `UserLearnedProfileStore` recovery so `.bak` is never overwritten by a corrupt primary file.
- **Hot-path optimizations:** Precomputed log-bucket quadrature tables, switched wakelock remaining-time search from linear scan to binary search, eliminated per-tick `HourlyUsageProfile` allocations in routine/away blending, cached display wakelock horizons per tick, deduplicated wakelock description formatting, deferred unused explainability allocations, and skipped hidden-tray `TechnicalDetails` formatting when no UI window is open.

## 1.3.0

A major upgrade to **Heuristic Auto-Sleep**, a redesigned 24-hour activity dashboard, and a cleaner, more intuitive Settings layout with full undo/restore transparency.

### Smarter Heuristic Auto-Sleep
- **Unified adaptive sleep & display-off timing:** Wait times now adapt smoothly to your 24-hour / 7-day habits, foreground apps, and recent return patterns—cutting idle waste while avoiding premature sleeps.
- **Adaptive wakelock scoring:** WakeGuard now learns which apps, services, and drivers reliably hold real work versus which go silent and stall sleep, handling display-only locks separately from system sleep locks.
- **Better real-world detection:** Fixed phantom Windows Explorer copy holds, improved unfocused/alt-tabbed background game detection, isolated silent audio drivers, filtered always-resident background daemons, and hardened sleep/resume clock-jump handling.
- **Fixed display turn-off reliability:** Resolved a Windows `PostMessageW` issue preventing display-off actions from firing consistently.

### Redesigned UI & Information Architecture
- **Sleeker 24-hour hero graph & compact dashboard:** Quiet recessed sleep bands, single smooth activity curve, docked state ribbon, clearer `"Keeps awake"` threshold indicator, and full fit inside the default launch window.
- **Reorganized `Heuristic` view:** Split into three focused tabs — **Overview** (plain-English explanation of what's driving WakeGuard and why), **Activity & Locks** (jitter-free live telemetry, active mitigations, unintended wakeups, and collapsible Technical Details), and **Tuning**.
- **New `Games, Media & Presence` page:** Extracted shared completion actions, game detection/filter lists, and remote streaming rules (RDP, Sunshine, Parsec, Moonlight) into their own top-level page under **Manage**, slimming **General** down to app & system settings.
- **Unified history & blockers:** Active temporary mitigations now surface directly in **Blockers & Overrides**, recent unintended wakeups appear in **Sleep Timeline**, and Windows System Shortcuts moved to **Power & Wake Devices**.

### Reversibility, Safety & Polish
- **Every `Undo`, `Ignore`, and `Always Allow` is now visible & reversible:** Review and restore any locked rule from **Locked & Ignored**, **Games, Media & Presence**, **Blockers & Overrides**, or directly inline in **Change Log**.
- **Safer confirmations & resets:** Added zero-jitter inline 2-step `Confirm?` buttons for reversible actions, moved **Reset Learning** into **General → Data & Reset**, and added **Reset Everything** (which safely reverts WakeGuard-applied Windows overrides before clearing local data).
- **App-wide readability sweep:** Standardized local timestamps, proper singular/plural counts, plain-English hold status badges, and humanized `Change Log` descriptions.

## 1.2.1

- **Locked, non-shifting data tables:** Replaced auto-expanding horizontal scroll containers with a finite-width table viewport across *Signal Health & Dynamic Pruning*, *Sleep Timeline*, *Blockers & Overrides*, *Power & Wake Devices*, *Change Log*, *Dashboard*, and *Setup Wizard*, preventing unintended horizontal table scrolling and row-by-row column shifting when live text updates or long paths/names appear. *Signal Health & Dynamic Pruning* data columns are now right-aligned with clean multi-line wrapping and ellipsis truncation.
- **Unified table styling and Light/Dark theme consistency:** Standardized shared table header/row padding, hover and selection states, dynamic theme-variant accent brushes (meeting WCAG AA contrast in both Light and Dark modes), dynamic alert/toast foreground styling, and theme-reactive *Sleep Timeline* bar gridlines across solid and Windows 11 Mica backdrops.

## 1.2.0

- **Smarter, spike-resistant Heuristic Auto-Sleep:** Per-signal activity and Background Work Score now use a bounded `[0.00, 1.00]` scale with rolling-median spike filtering, continuity checks that separate brief background bursts from sustained downloads, builds, renders, and GPU jobs, and hysteresis thresholds that prevent hold/release chatter. Learned quiet baselines, 24-hour routines, and 7-day outcomes stay strictly isolated from policy and sensitivity edits, remain stable across DisplayPort/HDMI sleep hotplugs, and defer temporary override expiry probes while you're away overnight—cleaning up any pending temporary overrides automatically on return, shutdown, or next startup.
- **Accurate Dashboard, Sleep Timeline & Blocker tracking:** The Dashboard header pill now highlights your active WakeGuard mode, profile, and effective quiet target (with the Windows power plan shown secondarily), while status badges clearly distinguish `Holding Sleep`, `Keeping Screen On`, `Overridden`, `Temp Overridden`, and `Allowed` so active screen-only requests stay green while you're at the PC. Sleep Timeline accurately closes and clips violation and screen-off spans across Modern Standby (`S0ix`), classic `S3` sleep, hibernate, power loss, cold boots, and DST transitions, and *Blockers & Overrides* tracks live `Last Seen` timestamps separately from timeout violations.
- **Lower background CPU, disk, and process-spawn overhead:** Tray evaluation adapts dynamically (`1 s` while open or during countdowns, `3 s`–`10 s` in the tray) with hidden-window UI updates suspended until restored; unchanged snapshot rows are coalesced in SQLite; routine process checks share a single cached system snapshot; and power plan enumeration, override reads, NIC wake inspection, and PnP wake-device parent names now run in-process via native Windows Registry, `PowrProf`, and `CfgMgr32` APIs instead of spawning background `powershell.exe` or `powercfg` processes.
- **Simplified settings, cleaner Change Log & broader Windows portability:** Consolidated shared completion action, warning countdown, mouse jitter, game, and remote-streaming policies (clearly separating *Incoming Host* vs. *Outgoing Client* timers) along with a single *On WakeGuard Launch* startup setting under *Settings › General*. *Change Log* now records only real Windows OS changes, power actions, temporary OS mitigations, and explicit user setting edits; localized non-English `powercfg` output, non-admin portable fallback (`%ProgramData%` to `%LocalAppData%`), USB UPS desktop battery reporting, and disabled-hibernate (`powercfg -h off`) guards work reliably across any Windows 11 PC; and stale *Keep Awake* target dates and tight table/banner layouts are polished.

## 1.1.1

- **Hardware-first machine archetype detection:** WakeGuard now classifies your PC using ACPI platform role, SMBIOS chassis type, Windows product type, display topology, and name-free DXGI/WDDM/D3D12 discrete-GPU detection instead of GPU brand strings or loose process substrings. Desktops with a discrete GPU stay on *Desktop / Gaming Workstation* even with a USB UPS attached, when launching with monitors asleep or over RDP, or while running game-streaming hosts (Sunshine, Apollo) and SMB file shares; upgrading users on `Auto` automatically heal from prior misdetection, and desktop display-off patience starts at 8 minutes to match Conservative mode.
- **Start with Windows enabled by default on fresh installs:** The installer now checks *Start WakeGuard with Windows* by default on fresh installs (`--install-startup-task`), preserves your existing choice and refreshes the executable path on in-place upgrades (`--install-startup-task --if-exists`), keeps silent in-app updates quiet in the tray (`--tray`), and cleanly removes the scheduled task on uninstall (`--uninstall-startup-task`) even if the database is unavailable.
- **Safe I/O hold startup fix:** Ordered Safe I/O hold initialization ahead of slow PDH counter setup at startup.

## 1.1.0

- **Hands-free by default & stable window layout:** Unsolicited offender toasts, auto-popping first-run onboarding, background UAC/error popups, and automatic pre-sleep countdown popups are now off by default (opt-in in Settings), and all windows and dialogs use fixed manual sizing with scrollable tables so the window never resizes or jumps unexpectedly.
- **Smarter, cleaner learning:** Pre-departure activity no longer leaks into sleep feedback; blame is split proportionally across concurrent apps and signals; generic Windows host processes (`svchost`, `MsMpEng`, etc.) and WakeGuard itself are excluded from learned habits and App Care; VM/WSL/Docker hosts are recognized as unattended work; gaming and attended load no longer skew unattended work baselines; and weekday/weekend break counts stay isolated from each other.
- **Better hardware & media awareness:** Per-engine GPU tracking (`3D`, `Compute`, `VideoEncode`), split upload/download network scoring, floor-to-edge deadbands for noisy idle CPUs, unattended job burst-bridging and post-job sleep snapping, Windows GSMTC support (so paused browser media tabs never block sleep), parent-process attribution (rolling WebView, launcher helper, and compiler children up to the owning app), Presentation Mode and multi-user session vetoes, Bluetooth audio patience (letting the screen turn off promptly while audio plays), and Safe I/O / capped installer holds.
- **Activity-aware habits & presence:** Multi-label activity detection (`Gaming`, `WatchingVideo`, `ListeningAudio`, `Creating`, `Call`, `Remote`, `Locked`) with per-flag smoothing, improved behavioral app recognition (games, video players, streaming hosts, and creative apps) with undoable entries in *Learned From You*, opportunistic Windows Human Presence Sensor support, and clean-exit vs. mid-task departure awareness.
- **Modern Standby (S0ix), Hot-Bag protection & portable profiles:** First-class Modern Standby (S0ix) cooperation, passive quick-wake display patience (returning within 15s of a screen-off adjusts display patience without inflating sleep wait), lid-closed rapid-drain and thermal emergency hibernate for laptops, silent machine-archetype auto-seeding (with an optional override in Settings), per-user learned-profile JSON storage with portable export/import and 90-day stale-entry pruning, and sensor-dropout baseline freezing.
- **Clearer in-app status:** Structured live decision reasons in the Heuristic status banner and Technical Details, a passive 7-day outcomes and learning confidence summary, and clearer *Background Work Score* labeling.

## 1.0.8

- Game streaming no longer keeps PCs awake after it's over. On the PC being streamed, once a stream ends and nobody has touched it for 5 minutes (setting on the Heuristic and Auto-Sleep pages, 0 = off), a game or fullscreen app left on screen stops keeping it awake, as if it were behind the lock screen. Sunshine, Apollo and Vibepollo are now followed through their own log of clients connecting and disconnecting, so a still desktop counts as streaming and a disconnect shows at once.
- Steam Remote Play is recognised on both ends, from Steam's streaming log, so game downloads are never mistaken for a stream.
- A stream left open with no input, say on a TV or handheld that can't let the PC go by itself, stops keeping it awake after 2 hours (new setting, 0 = hold while connected). Sound playing through the stream still keeps it awake as media does.
- On the PC showing a stream: Moonlight, Steam Remote Play, Remote Desktop, GeForce NOW, VNC viewers, and Parsec, AnyDesk, RustDesk or TeamViewer when viewing, stop keeping the PC awake after 60 minutes with no input (setting, 0 = off). Apps no list knows are recognised by how they stream (cloud gaming in a browser, for example).
- WakeGuard uses far less of your PC. While you're away it uses about a tenth of the CPU it did, and it writes a fraction as much to disk. Windows now tells it when audio and the webcam change instead of it asking every few seconds. It checks every 5 seconds while you're away and every 30 seconds while you're using the PC. Wakelocks are scanned every 2 minutes while you're using it, and the busiest apps are read from one system snapshot instead of opening every process. What it has learned is saved hourly and on every sleep, restart and shutdown, instead of every minute.
- The decision log is now off by default for new installs, as it writes to disk all day. If you turned it on before, it stays on until you turn it off on the Heuristic page.
- Fixed: network traffic was counted several times over on PCs where Windows lists the network filter layers as adapters of their own (four times on a typical PC). Downloads and streams are now judged on their real rate, and "which app is using the network" works as intended.
- Fixed: what WakeGuard had learned in the last hour could be lost when Windows shut down or restarted.

## 1.0.7

- New: a "Learned From You" list on the Heuristic page. It shows what your reactions to sleeps and screen-offs taught WakeGuard: trusting a signal more or less, apps whose work you care about (or don't), and extra waits before sleep, screen-off or cutting off media left playing. Each entry has an Undo button that puts back how WakeGuard behaved before. Later changes to the same thing are undone with it, since they built on it.
- Network and disk activity are now credited to the right app. Only apps with live network connections can be "using the network", so a video in your browser shows the browser, not a background service. An app whose reads and writes are far faster than your disk could possibly manage is no longer counted as disk activity (graphics driver helpers, for example).
- A silent audio wakelock (common with Realtek audio drivers) is judged stuck sooner. If it sat there with nothing playing while you were still at the PC, that time now counts, so after you leave it gets at least 3 more minutes instead of a full 10. Wakelocks you've vouched for keep the longer wait.
- WakeGuard checks less often while nothing is happening: empty controller slots, remote-streaming apps that aren't running, and GPU/disk counters while the PC is quiet. Its own CPU use drops by roughly a third.
- Fixed: some changes in signal trust (for example ×1.10 to ×1.20) weren't reported.

## 1.0.6

- What Heuristic learns from your reactions to sleeps now fades as it's meant to. When you cancel a sleep, or leave the PC asleep without objecting, WakeGuard adjusts how much it trusts CPU, GPU, network and disk activity. Those lessons were supposed to fade back to neutral over about two months, but a lesson only faded the next time that signal got new feedback. Now it fades steadily over time.
- Credit and blame are now shared by how busy each signal actually was. Before, every signal that was busy around a sleep moved by the same amount. Now the busiest one moves by the full step and the others by a share that matches their activity, so a barely busy signal no longer counts the same as the one that was really working.

## 1.0.5

- Apps now show by the name they give themselves, read from the program's own file: for example "Microsoft Edge" instead of "msedge", and "Visual Studio Code" instead of "Code". This works for any app on any PC. Before, names came from a short built-in list, and every other app showed by its program name.
- When an app keeps the PC awake without saying why, WakeGuard now also guesses what kind of program it is from its description: a media player, browser, backup or file sync tool, downloader, installer or updater, encoder, recorder, security scan, script, chat app or background service.
- Video playing in a window now counts for any player or browser whose description says that's what it is, not only ones on the built-in list.
- The awake-history chart is smoothed. Its line shows the trend instead of every minute's ups and downs, and a faint band behind it shows the real highs and lows, so short spikes still show. Hovering shows the exact score at that minute and the average around it. Smoothing never runs across a sleep or a gap.

## 1.0.4

WakeGuard now tells you plainly what's keeping your PC awake, why, and when it will sleep. You can see it on the dashboard, in the window title and in the tray tooltip, without opening Heuristic's details.

- New: the dashboard has a "what's happening" list. In Heuristic mode it covers:
  - whether you're at the PC
  - media, calls, the screen, games, remote sessions, Allowed apps and scheduled jobs
  - wakelocks, and any work keeping the PC busy
  - when the screen turns off and when the PC sleeps
  - temporary fixes, unexpected wake-ups, low battery, and what it's still learning

  The other modes show their own summary: Keep Awake (timer and rules), Auto-Sleep and Monitor Only.
- The window title and tray tooltip now give a one-line summary, for example "Working — CPU (45.0%, HandBrake)", "In use — Media: Spotify" or "Quiet — sleep in 14 min".
- Signal Health has new rows for media, calls, the screen, games, remote sessions, Allowed apps and scheduled jobs. Each row says which app, what it's doing, whether it's keeping the PC awake, and how long until it stops counting. The "Power Request" row is now "Wakelocks" and describes each wakelock in the same way. The CPU, GPU, network and disk rows now name the app behind the load, and the network row shows download and upload speeds.
- When an app or driver doesn't tell Windows why it's keeping the PC awake, WakeGuard works it out from what it can see, for example:
  - playing sound or video
  - in a call, a game, or streaming this PC
  - downloading, or busy with CPU or disk
  - a script, an installer or a Windows service
  - possibly left over by an app that didn't release it
- The "Right now" table shows apps and drivers by the names people know them by, for example "Microsoft Edge (msedge.exe)" and "Audio output (Legacy Kernel Caller)". Fixed: some columns in this table were misaligned.
- Fixed: after you postponed sleep, or while it waited for a scheduled job, the time left before sleep could be shown as shorter than it was.
- Fixed: a recurring job could be shown starting about 15 minutes earlier than it usually does.
- Fixed: a video playing in a browser window could be missed if Windows reported the browser's name with ".exe".

## 1.0.3

Heuristic Auto-Sleep now learns far more of how you use your PC, and keeps adapting as your habits change, without asking you anything. Almost all of it is learned from when you come back, from whether you return right after the screen goes off or the PC sleeps, and from what runs while you're away.

- Fixed: the dashboard and settings could stop updating after a few minutes.
- The fixed 20-minute warm-up is gone. WakeGuard learns your routine for each time of day, for weekdays and weekends, and for each day of the week. A day runs from 4 AM to 4 AM, so a late night counts as the day before. Each day also borrows a little from neighbouring days of the same kind.
- Learns how long your breaks usually last, by time of day and situation: normal, locked, a game open, or media playing. It also learns per app left on screen. It sleeps once you're unlikely to be back soon, and turns the displays off on the same basis.
- Learns which background apps you care about. If you come back soon after WakeGuard sleeps the PC while an app was working, that app keeps the PC awake next time. Apps that keep working through sleeps you never come back for stop holding it awake.
- Downloads, uploads and disk work are attributed to the app doing them, so a download you care about holds the PC awake and a background sync doesn't.
- Recurring jobs: an app that starts working at the same time every day, week or month is learned. If it's one you care about, sleep waits until it has had its chance to run.
- Recognises games, video players and game-streaming hosts from how they behave, not only from built-in lists. Remote streaming hosts (Sunshine, Apollo, Parsec, NVIDIA GameStream, Virtual Desktop, Chrome Remote Desktop, Splashtop, RustDesk, AnyDesk, TeamViewer and VNC, plus ones it learns) now keeps the PC awake like a Remote Desktop session.
- Adapts faster when your habits change, including a change on just one weekday, and re-learns your break lengths when they shift.
- On battery, when you'll probably be away for hours, it hibernates instead of sleeping. If you come back soon after a hibernate, it becomes more careful about choosing it.
- Media left playing: audio or video that has played for 4 hours with no keyboard, mouse or controller input no longer keeps the PC awake. Autoplay or a stream nobody is watching won't keep it up all night. The limit adapts to how long you usually leave media playing, and grows each time you cancel a sleep it caused. Calls, remote sessions and apps you've allowed still keep the PC awake. You can turn it off in Heuristic settings.
- Signals that often turn out to matter when you come back count for more, and ones that don't count for less.
- Heuristic's technical details now include a report of what it has learned: your routine, break lengths, apps by how you use them, and recurring jobs.
- New: a decision log of what Heuristic saw and decided, used to measure and tune its judgement. It's kept only on this PC (in `%ProgramData%\WakeGuard\decision-log`) for 14 days, 150 MB at most, and can be turned off in Heuristic settings.
- The awake-history chart compresses values above the hold threshold, so busy periods no longer flatten the rest of the chart.

## 1.0.2

- WakeGuard now always starts with Administrator rights and no UAC prompt: the installer registers a `WakeGuard Launcher` task that opening WakeGuard uses to start elevated. Previously the app launched by the installer could run without Administrator rights, and every later start showed a UAC prompt.
- Heuristic Auto-Sleep no longer mistakes long unattended jobs (downloads, renders, backups) for idle noise: they used to be pruned after about 15 minutes and the PC slept about 22 minutes in. Only low-level chatter is pruned now.
- Stuck wakelocks are judged by the CPU and disk activity of the process that holds them, when it can be measured: a working process keeps its wakelock (up to 3 hours while you're away), and an idle one is treated as stuck even while other work keeps the machine busy.
- Temporary request overrides now keep and restore your own existing override for the same program instead of replacing and then deleting it; temporary wake disables re-arm the exact device that was disarmed; and a failed automatic revert is retried instead of forgotten.
- A mitigation probe no longer re-applies a mitigation because a program held its wakelock while you were using the PC.
- The Start with Windows task now runs WakeGuard at normal priority (it ran at below-normal CPU and low I/O priority).
- New compact dashboard window with an awake-history chart (awake, quiet, gaming, screen off, asleep) and a separate Settings window. Fixed flickering tooltips.
- New installs now start in Heuristic Auto-Sleep (Conservative) with temporary system mitigations on. Stuck wakelocks are judged after 30 minutes (45 for display wakelocks), down from 45 and 60. Existing settings are not changed.
- A wakelock that's waiting to be judged no longer restarts the quiet window: the PC sleeps as soon as it's released or judged stuck. Programs that keep getting stuck are judged faster, and ones you've vouched for (by undoing a mitigation) get more time; repeat offenders are mitigated for longer each time.
- Learns from premature actions: if you're back within 5 minutes of WakeGuard sleeping the PC, or within 45 seconds of it turning the displays off, it waits longer this session and adjusts the learned routine for that hour.
- Locking the PC shortens the wait before sleep; a game left running behind the lock screen no longer keeps the PC awake for the full fallback time; presentation mode keeps the PC awake; a silent microphone or webcam stops holding it awake after 15 minutes; low battery no longer overrides audio, calls or real use.
- New option: Follow my Windows sleep and screen timers. WakeGuard then starts from your power plan's times and still adapts them.
- Repeat ghost wakes caused by a scheduled task's wake timer are now tracked per task, and the task is temporarily stopped from waking the PC (where Windows allows it).
- Settings changes are now recorded in the change log.
- Wakelock alert toasts in Heuristic mode only appear for wakelocks WakeGuard has judged stuck. Keyboards are never disarmed as wake devices.
- Fixed: on battery, WakeGuard read the plugged-in sleep and display timeouts.
- Uninstalling now reverts any temporary system changes WakeGuard made.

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
