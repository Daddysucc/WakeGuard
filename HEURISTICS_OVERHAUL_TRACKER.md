# WakeGuard Heuristics Overhaul Tracker

> **Single source of truth** for the 3-stage Heuristic Auto-Sleep overhaul. Leave `instructions3.md` untouched.

## Resume Header

| Field | Value |
| :--- | :--- |
| **Current Stage** | **Stage 4 Complete (Phases 4A–4D)** |
| **Status** | `Complete` |
| **Next Concrete Action** | None — Stages 1–4 are complete and verified. |
| **Verified Baselines** | Stage 1 (`ab60559`) · Stage 2 (`6d175fa`) · Stage 3 (`7e6b6ea`) · UI Polish Pass (`8f6d0a7`) · Phase 4B (`d95bde8`) · Phase 4C (`3dc6827`) |
| **Release Build** | `dotnet build -c Release -v:q` — **0 Warning(s), 0 Error(s)** |
| **Test Suite (`Release`)** | `WakeGuard.Tests`: **566 passed, 0 failed, 0 skipped** · `WakeGuard.App.Tests`: **112 passed, 0 failed, 0 skipped** · **Total: 678 passed, 0 failed** |
| **SQLite Schema Version** | `WakeGuardDatabase.CurrentSchemaVersion = 3` (`PRAGMA user_version = 3`) |
| **Learned Profile JSON Schema** | `HeuristicBaselineState.CurrentSchemaVersion = 3` (migrated from v2 via `SanitizeV2ToV3`) |
| **Theme Invariant** | `git diff -- src/WakeGuard.App/Styles/AfterglowTheme.axaml` — **empty (100% untouched)** |

---

## Pinned Invariants & Guardrails

1. **Theme & Live Data Protection**
   - `src/WakeGuard.App/Styles/AfterglowTheme.axaml` MUST remain 100% untouched (`git diff` empty).
   - `instructions3.md` and live files under `C:\ProgramData\WakeGuard\` remain untouched (read-only replay only).
2. **Mandatory Stage Gates**
   - Pause after **Stage 1 (Checkpoint 1)** and **Stage 2 (Checkpoint 2)** for user review of replay metrics and test counts before continuing.
3. **Stage 2 Anti-Drift Guardrails**
   - **Ambient-app cap:** Cap foreground-app effective weight relative to Time-of-Day/Day-of-Week (or discount high-entropy all-day apps such as `vivaldi`, `chrome`, `explorer`) so always-open browsers refine rather than overpower the 24h × 7d schedule.
   - **Bounded adaptive `lambda`:** Keep `lambda` inside safe per-sensitivity bounds and prevent consecutive unchallenged overnight sleeps from drifting daytime sensitivity too aggressive.
   - **Cold-start priors & variance floors:** Retain weak hardware-scaled priors (`1 / N_cores`, etc.) and minimum variance floors so fresh installs or sparse Work history never collapse or miss real jobs.
   - **Activity-gated `Creating`:** Never tag `Creating` or boost signal trust from an idle process name alone; require real activity or active build/render load corroboration.
   - **Profile hygiene / schema migration:** Add a deterministic migration/sanitizer (bumping `HeuristicBaselineState.CurrentSchemaVersion` cleanly as needed) so previously tainted `learned-profile.json` data (OS/tray daemons in `RecurringJobs`, WoW-inflated `Gpu.WorkP50`, `audiodg.exe`-skewed `MediaAway`) is cleaned automatically.
4. **Stage 3 UI & Explainability Rules**
   - Plain English only outside the collapsed-by-default `"Technical Details"` expander (no `E[R]`, `WorkP50`, `LocalEpisodes`, `MAD`, `lambda`, `alpha`/`beta`, `p_trust`, or raw wakelock IDs on the main view).
   - Preserve `SizeToContent="Manual"`, `MinWidth="780"`, `MinHeight="640"`, bounded `MaxHeight` + vertical `ScrollViewer`s on all new lists/feeds, zero horizontal clipping, and zero unsolicited popups/toasts.

---

## Stage 1: Live Operational Blockers + Unambiguous Math/Causal Fixes

**Status:** `[x]` Complete — verified at Checkpoint 1.

- [x] **Fix `TurnOffDisplays()` P/Invoke crash** — Added `EntryPoint = "PostMessageW"` on `[LibraryImport("user32.dll")]` in `src/WakeGuard.App/Services/WindowsSystemPowerController.cs` (`PostMessage`).
- [x] **Fix phantom Explorer copy hold & core-normalize installer CPU** — Updated `src/WakeGuard.App/Services/WindowsSystemHoldProvider.cs` (`SampleExplorerCopyDialog`, `HasVisibleUncloakedOperationStatusWindow`, `SampleExplorerReadWriteKBps`, `HasActiveExplorerCopyFromSignals`) to enumerate all `OperationStatusWindow` HWNDs requiring `IsWindowVisible`, `!IsIconic`, uncloaked (`DwmGetWindowAttribute(DWMWA_CLOAKED=14)`), and `explorer.exe` `ReadWrite` I/O `>= 64 KB/s` with 45s pause grace; normalized installer CPU threshold by logical core count (`Math.Clamp(24.0 / totalCores, 0.5, 6.0)`). Added 3m continuous zero-disk/zero-net defense-in-depth staleness cap `_explorerCopyZeroIoElapsed` in `src/WakeGuard.Core/Services/HeuristicAutoSleepEvaluator.cs`.
- [x] **Fix pre-resume suspend-gap / clock-jump race** — Added live `PeriodicTimer` `> 3m` gap wakeup check in `src/WakeGuard.App/Services/SleepControlService.cs` (`RunLoopAsync`). Added `_suspendedPendingResume` in `src/WakeGuard.Core/Services/HeuristicAutoSleepEvaluator.cs` (`NotifySystemSuspending`, `EvaluateCore`), clearing `_postWakeObs` and `_ghostWakeFastSleepActive` on suspend and resetting `elapsedSec = 1.0`, quiet timers, EMAs, and stale `_postWakeObs` on suspend/clock jumps instead of clamping to `3600s`.
- [x] **Fix alt-tabbed background game detection** — Added `_lastDetectedGameProcessName` / `_lastDetectedGameGpuQuietElapsed` and `TopGpuProcessName` 3D-dominant check (`>= 20%` 3D GPU, `< 15%` compute/encode/decode) in `src/WakeGuard.Core/Services/HeuristicAutoSleepEvaluator.cs` (`EvaluateCore`) so unfocused games past Alt-Tab grace remain `Gaming` and enter `UnattendedGameFallbackMinutes` instead of poisoning `Gpu.WorkP50`.
- [x] **Fix causal credit decay on absence feedback** — Added `MaxAbsenceCreditSeconds = 300.0`, `AbsenceQuietDecayTauSeconds = 300.0`, `AbsenceTrailingQuietNoPunishSeconds = 90.0`, `_absenceTrailingQuietSeconds`, and `_trailingQuietAtSleepSec` in `src/WakeGuard.Core/Services/HeuristicAutoSleepEvaluator.cs` (`EvaluateCore`, `NoteSleepExecuted`, `BeginPostWakeObservation`, `LearnFromPrematureActions`). Finished jobs (`>= 90s` trailing quiet) are not punished on clean sleeps (`cared: false`), and premature-sleep regret is scaled by recency envelope.
- [x] **Fix Hill saturation asymptote trap, threshold alignment & pruning blind spot** — Updated `ComputeHalfSaturationSpan` and `BuildSoftSignalScore` in `src/WakeGuard.Core/Services/HeuristicAutoSleepEvaluator.cs` to scale `K_1/2` by effective trust while preserving an asymptote `>= nominalWeight`, and aligned `ThresholdText` with `HoldThreshold`. Updated `ObserveQuietSample` in `src/WakeGuard.Core/Services/HeuristicBaselineTracker.cs` to respect `quietFloorMarginMultiplier` and fade `EarlyLearningTolerance` over the first 10 quiet minutes.
- [x] **Fix true P85 quantile updates** — Replaced asymmetric squared-loss expectile updates on `UpperP85` (`ObserveQuietSample`) and `WorkP85` (`ObserveWorkSample`) in `src/WakeGuard.Core/Services/HeuristicBaselineTracker.cs` with scale-invariant pinball/Robbins-Monro sign steps.
- [x] **Normalize `OwnerBusy` CPU threshold by logical core count** — Added `GetOwnerBusyCpuThreshold(int? logicalCores = null)` in `src/WakeGuard.Core/Services/HeuristicAutoSleepEvaluator.cs` and updated `GetOwnerBusy` and `src/WakeGuard.Core/Services/HeuristicContextRows.cs` (`InferRequestActivity`).
- [x] **Fix display patience counter-signal & dead code** — Added `CompleteCleanDisplayOffIfEligible` (`NoteSleepExecuted`) and clean `>= 60s` display-off `premature: false` decay (`LearnFromPrematureActions`) in `src/WakeGuard.Core/Services/HeuristicAutoSleepEvaluator.cs`. Removed dead `RecordRoutineDisplayRegret` from `src/WakeGuard.Core/Services/HeuristicBaselineTracker.cs`.
- [x] **Preserve overnight absences, extended sleep gaps & scoped calibration** — Updated `ObserveAwayTick` to survive minor wake/resume delays (`> 15m` drop gate, 5m return idle after long gap), extended `ObserveOfflineOrSleepGap` to `96h` when `isKnownSystemSuspend: true` (wired from `src/WakeGuard.Core/Services/SleepControlCoordinator.cs`), and scoped `CheckAwayCalibration` to 6-hour dayparts (`$"{away.Context}:{dayPart}"`) with partial `ActivityAwayHabits` decay in `src/WakeGuard.Core/Services/HeuristicBaselineTracker.cs`.
- [x] **Fix sustained absolute thermal emergency trigger** — Added `SustainedAbsoluteCeilingCelsius = 80.0` and `SustainedCeilingDuration = TimeSpan.FromSeconds(60)` check in `src/WakeGuard.Core/Services/HotBagThermalGuard.cs` (`Evaluate`) even when thermal rise `≈ 0°C`.
- [x] **Scope `IoAttribution` per-PID** — Replaced name-only tracking with `PidProcessKey(Pid, Name)` and 12-pass missed-PID eviction in `src/WakeGuard.Core/Services/IoAttribution.cs`, preserving backward-compatible `IsNotDisk(string)` and `NotDiskApps`.
- [x] **Pre-sleep resource refresh step-up** — Added `ResourceStepUpWindow` (30s) and `ShouldStepUp` in `src/WakeGuard.Core/Services/TickCadence.cs`, `PreSleepStepUpActive` in `src/WakeGuard.App/Services/WindowsSystemTelemetryProvider.cs`, and wired both in `src/WakeGuard.App/Services/SleepControlService.cs`.
- [x] **Audio isolation, dominant-share `MediaAway`, chronic silent drivers & resident daemons** — Filtered standalone/sub-audible `audiodg.exe` (`< 0.01` peak or when real client plays) in `WindowsSystemTelemetryProvider.cs` (`SampleAudibleAudioAndMicApps`) and `HeuristicAutoSleepEvaluator.cs` (`FilterStandaloneAudiodg`). Required dominant media share (`>= 50%` or `>= 15m`) on `PendingAwayEpisode` (`HasDominantMedia`) in `HeuristicBaselineTracker.cs`. Expanded `IsAudioDriverRequest` and evaluated `isConfirmedSilentAudio` prior to unrelated whole-system work checks with `SilentAudioRepeatOffenderCutoff` (2m) in `HeuristicAutoSleepEvaluator.cs`. Added `BackgroundProcessDutyRecord`, `ProcessDutyProfiles`, `ObserveProcessDuty`, and `IsAlwaysResidentDaemon` in `HeuristicBaselineTracker.cs`, gating `topWorkProcessHint`, `RecordJobStart` (`>= 2m` sustained), `PredictCaredJob`, `DescribeRecurringJobs`, and `_unattendedWorkDuration` (`Post-job snap`).
- [x] **Stage 1 regression tests & replay diagnostic** — Added `tests/WakeGuard.Tests/Stage1OperationalAndCausalFixesTests.cs`, `tests/WakeGuard.App.Tests/Stage1AppHoldFixesTests.cs`, and env-gated `tests/WakeGuard.Tests/LiveDecisionLogReplayDiagnosticTests.cs`.

---

## Stage 2: Unified Expected-Regret Stopping, Pooled Posteriors, Universal Adaptive Bayesian Wakelock Scoring & De-Hardcoding

**Status:** `[x]` Complete — verified at Checkpoint 2 (Stage 1 committed at `ab60559`).

### Core Decision Math & De-Hardcoding
- [x] Unify split break-prediction pipelines into one pooled Dirichlet posterior `BuildUnifiedAwayPosterior` (`S(tau | context)`) combining Activity Empirical-Bayes, 24h × 7d schedule + continuous hourly presence tilt, ambient-capped App residual, and single-pass `DepartureTransition` / bimodal walk-away tail mixture (`src/WakeGuard.Core/Services/HeuristicBaselineTracker.Stage2.cs`).
- [x] Replace ad-hoc wait blending with a single horizon-safe Expected-Regret stopping rule `SolveExpectedRegretStoppingTarget` (`E[R(T - t) | T > t] <= lambda`) for sleep, display-off, and de-hardcoded adaptive hibernate (`src/WakeGuard.Core/Services/HeuristicBaselineTracker.Stage2.cs`, `src/WakeGuard.Core/Services/HeuristicAutoSleepEvaluator.cs`).
- [x] Empirically benchmarked Bimodal Quiet-vs-Work Gaussian log-odds vs. hardware-scaled `K_1/2`-Hill scoring across `7,217` frozen away ticks (`Gpu: 0`, `Disk: 10`, `NetDown: 3`, `NetUp: 2`, `Cpu: 282` extra false holds under Bimodal); **kept hardware-scaled `K_1/2`-Hill** with Empirical-Bayes cold-start work priors (`GetColdStartWorkPrior`) and hardware-scaled variance floors (`GetHardwareScaledMinMad`).
- [x] Replaced rigid static checks/cutoffs with learned duration posteriors & behavioral inference: smooth shrinkage on `learnedMediaBreak` and behavioral `streamClientMinutes`, de-hardcoded `hibernateAfterHours = 3.0` via posterior median remaining + resume-regret, and behavioral idle-only maintenance fingerprinting (`ObserveCpuProcessContext`, `IsLearnedIdleMaintenance`).

### Universal Adaptive Bayesian Wakelock Scoring & Mitigation Integration
*(Replaced binary `1.00` + hardcoded 2m/30m/45m cutoffs across all wakelock types and caller classes)*
- [x] Modeled every `(caller_class, caller_id, scope)` tuple with `Score_wakelock = p_trust(caller, scope) * S_caller(t_silent)` (`WakelockPosteriorRecord`, `EvaluateWakelockScore`, `WakelockGapBuckets` in `src/WakeGuard.Core/Services/HeuristicBaselineTracker.cs` and `HeuristicBaselineTracker.Stage2.cs`).
- [x] **Scoped every Windows request type properly:**
  - [x] `SYSTEM`, `AWAYMODE`, and `EXECUTION` feed `WakelockRequestScope.SystemSleep` (`TemporaryRequestOverride` receives only `SYSTEM | AWAYMODE`; `EXECUTION`-only uses `SoftStuckRequest` with `MitigatedRequestFlags = None`).
  - [x] `DISPLAY` and `ACTIVELOCKSCREEN` feed `WakelockRequestScope.DisplayOnly` (**never blocking system sleep**; `TemporaryRequestOverride` receives `DISPLAY`; `ACTIVELOCKSCREEN`-only uses `SoftStuckRequest`).
  - [x] `PERFBOOST` is stripped/excluded before scoring completely.
- [x] **Class-aware, list-free corroboration (`ClassifyWakelockCorroboration`):**
  - [x] `PROCESS`: audio/capture/webcam, active visual/presentation (`DisplayOnly`), own process CPU/GPU/Disk/Net, or unmeasurable-owner whole-system fallback.
  - [x] `SERVICE`: own service CPU/Disk/Net or active `SafeIoHold` spooler/installer/SMB service.
  - [x] `DRIVER`: subsystem-scoped (audio → real client WASAPI excluding bare `audiodg.exe`; network/file-share `srvnet` → active transfer bytes `>= 64 KB/s`; storage/USB/generic → active disk/removable-write/capture).
  - [x] **Generic shared buckets (`Legacy Kernel Caller`):** 3-day decay half-life (vs. 30d specific) and `1.5x` regret `Alpha` recovery.
- [x] **Learned caller reliability (`p_trust = alpha / (alpha + beta)` zero-floor mapped):**
  - [x] Trained strictly on uncorroborated holds (`ActiveAudioMedia` hands off to media model without mutating `p_trust`; `ActiveComputeOrIo` bridges pauses without double-counting).
  - [x] `RecordWakelockWorkResumedAfterSilentGap`, `RecordWakelockSilentOverrideClean`, `RecordWakelockStuckVerdict`, `RecordWakelockUserRevert` (closed-form 2× survival inversion), and `RecordWakelockRegret` (`Alpha += 4.0`, `Beta *= 0.60`, capped `Beta <= 20.0`).
  - [x] Neutral prior `(1.5, 1.5)` converges chronic silent offenders to `0.00` (zero residual floor).
- [x] **Learned silent-gap survival (`S_caller(t_silent)`):** Empirical-Bayes blend of `SilentGapCounts` with cold-start 4th-order survival prior.
- [x] **Integration with overrides, mitigations & restarts:**
  - [x] Explicit manual overrides (`IsExplicitlyIgnored` / `IsExplicitlyAllowed`) bypass scoring first.
  - [x] Scoped `TemporaryMitigationRecord.RequestScope` + `FindMitigation` / `HasNonProbingActiveMitigation` integrate cleanly with reversible `requestsoverride` and exit teardown.
  - [x] Persisted `WakelockPosteriors` in `learned-profile.json` across restarts.
  - [x] Wired `LearnedAdjustmentKind.WakelockAutoIgnore` into `"Learned From You"` with sticky undo suppression (`AutoIgnoreSuppressedByUndo`) and OS override revert in `src/WakeGuard.Core/Services/SleepControlCoordinator.cs` (`UndoLearnedAdjustmentAsync`).

### Mandatory Stage 2 Guardrails & Checkpoint 2
- [x] Ambient-app weight cap (`GetAmbientAppDiscount`) in pooled Dirichlet posteriors (`vivaldi`, `chrome`, `explorer`).
- [x] Daypart-isolated bounded adaptive `lambda` (`AdaptiveLambdaOffsetByDaypart[4]`, `GetEffectiveSleepLambda`, `RecordSleepLambdaOutcome`).
- [x] Hardware-scaled cold-start work priors (`GetColdStartWorkPrior`) and variance floors (`GetHardwareScaledMinMad`).
- [x] Activity-gated `Creating` in `src/WakeGuard.Core/Services/ActivityClassifier.cs` + suppression honored in `GetLearnedActivityForApp`.
- [x] Deterministic `learned-profile.json` v2 → v3 migration/sanitizer (`HeuristicBaselineState.CurrentSchemaVersion = 3`, `SanitizeV2ToV3` in `src/WakeGuard.Core/Storage/UserLearnedProfileStore.cs`).
- [x] **Checkpoint 2:** Frozen apples-to-apples Stage 1 vs. Stage 2 replay (`10,042` entries / `102.56h`, Cold + Seeded + Explorer-Masked) + full solution tests (`662/662` passed, `0` warnings/errors); **paused for user review**.

---

## Stage 3: Plain-English Explainability & Learning Transparency in `HeuristicView`

**Status:** `[x]` Complete — verified (Stage 2 committed at `6d175fa`).

- [x] Add structured core explanation records (`HeuristicNarrativeSummary`, `WaitTimeFactor`, `WaitTimeReceipt`, `LearningChangeEvent`) populated directly during evaluation and learning updates (`src/WakeGuard.Core/Models/SleepControlModels.cs`, `src/WakeGuard.Core/Services/HeuristicAutoSleepEvaluator.Explainability.cs`, `src/WakeGuard.Core/Services/HeuristicAutoSleepEvaluator.cs`).
- [x] Persist bounded rolling feed `RecentLearningChanges` (last 45 events, auto-backfilled from `LearnedAdjustments`, stripped from portable exports in `UserLearnedProfileStore.ExportToJson`, local feed preserved on import) with inline Undo/Ignore handles backed by `LearnedAdjustmentKind` including sticky `WakelockAutoIgnore` undo (`src/WakeGuard.Core/Services/HeuristicBaselineTracker.cs`, `src/WakeGuard.Core/Services/HeuristicBaselineTracker.Stage2.cs`, `src/WakeGuard.Core/Storage/UserLearnedProfileStore.cs`, `src/WakeGuard.Core/Services/SleepControlConfigStore.cs`, `src/WakeGuard.Core/Services/SleepControlCoordinator.cs`, `src/WakeGuard.App/Services/SleepControlService.cs`).
- [x] Implement three plain-English sections in `src/WakeGuard.App/Views/HeuristicView.axaml` (via `src/WakeGuard.App/ViewModels/HeuristicViewModel.cs`):
  - [x] *"What's Driving WakeGuard Right Now"* (`DrivingNowCard`: Your activity / Background activity / Your routine).
  - [x] *"Why This Wait Time?"* (`WaitTimeReceiptCard`: bounded `WaitFactorsScrollViewer` `MaxHeight="220"` + display-off → sleep plan banner, keyed by full record content so live changes update immediately).
  - [x] *"What Changed & Why"* (`WhatChangedCard`: bounded `LearnedFromYouScrollViewer` `MaxHeight="260"` with inline Undo/Ignore controls).
- [x] **Active-Use & Plain-English Wakelock Transparency:**
  - [x] While actively using the PC ("not judged while you're using the PC"), display `—` (unjudged) and neutral status chip (`Unjudged`) for both `Wakelocks` (`ExternalSystemReq`) and `Screen` (`Ctx.Screen`) rows instead of `1.00` / `Holding` (`IsUnjudged` on `HeuristicSignalScore`, `HeuristicAutoSleepEvaluator.cs`, `HeuristicContextRows.cs`, `HeuristicViewModel.cs`).
  - [x] Emit plain-English explanations directly from each caller's class (`PROCESS`/`SERVICE`/`DRIVER`), request type (`SYSTEM`/`AWAYMODE`/`EXECUTION`/`DISPLAY`/`ACTIVELOCKSCREEN`), and track record in the live "Background activity" narrative and "What Changed & Why" feed, keeping raw `alpha`/`beta`, `p_trust`, `MAD`, `E[R]`, `lambda`, `LocalEpisodes`, and raw caller IDs inside the collapsed `"Technical Details"` expander (`SleepControlTechnicalDetailsFormatter.cs`).
- [x] Place all raw math/engineering telemetry (`BackgroundWorkScoreTitleBlock`, `DecisionReasonTextBlock`, `ExecutionStateBadge`, raw learning confidence, monospace diagnostics) inside a collapsed-by-default `"Technical Details"` `Expander` (`TechnicalDetailsExpander`).
- [x] Verified plain-English readability outside `"Technical Details"`, zero `AfterglowTheme.axaml` edits, `SizeToContent="Manual"`, `MinWidth="780"`, `MinHeight="640"`, bounded scroll containers, zero horizontal overflow at `780×640` & `1000×760` in Dark & Light themes, and zero unsolicited popups/toasts.
- [x] Added headless UI test `Stage3_PlainEnglishHeuristicView_HidesJargon_RendersUnjudgedRows_AndBoundsNarrowLayout` in `tests/WakeGuard.App.Tests/Phase1AUiStabilityTests.cs` + unit tests in `tests/WakeGuard.Tests/Stage3PlainEnglishExplainabilityTests.cs`.
- [x] Final `dotnet build -c Release` (**0 warnings, 0 errors**), full `dotnet test -c Release` (**667/667 passed**), and frozen Stage 3 replay verified **identical** to Stage 2 across all decision metrics.

---

## Stage 4: Full-App UX & Information Architecture Reorganization

**Status:** `[ ]` Phase 4A complete — **awaiting user review at Checkpoint 4A** (no `.cs` or `.axaml` edits in Phase 4A; UI polish baseline committed at `8f6d0a7`).

### Hard Preservation Invariants
- `src/WakeGuard.App/Styles/AfterglowTheme.axaml` and `instructions3.md` remain **100% untouched** (`git diff` empty).
- **Zero silently deleted features:** every existing control, diagnostic, and setting keeps an intentional, discoverable home.
- Preserve `SizeToContent="Manual"`, `MinWidth="780"`, `MinHeight="640"`, default-viewport fit on `MainWindow`, redesigned 24h hero graph, 38px non-virtualizing fixed-height `SignalRowsListBox`, fixed-width zero-jitter `InlineConfirmCoordinator` `Confirm?` buttons, `Cancel`-focused `DestructiveConfirmationDialog` / `WriteConfirmationDialog`, `Data & Reset` (`Reset Learning` + `Reset Everything` with OS teardown before wipe) in `General`, cross-view `Locked & Ignored` / `General` / `Blockers` / `Change Log` Undo sync, and `DisplayFormatHelper` formatting.

### Main Window vs. Settings Boundary
- **`MainWindow` (`DashboardView`) — "Glance & Act":** Keep strictly compact and viewport-fitting (`860×760`, down to `780×640`): header status + power plan chip, redesigned 24h hero graph + docked ribbon, mode switcher + quick Keep Awake chips + `Mode settings` / `Timeline` / `Blockers` links, and `Right now` compact summary bullets + live caller rows (single-line, `Override`/`Restore` inline). No configuration walls or duplicate diagnostics.
- **`SettingsWindow` — "Configure, Inspect & Manage":** Focused single-purpose pages with zero bloated monoliths, clear canonical ownership per concept, and progressive disclosure (`TechnicalDetailsExpander` collapsed by default).

### Before → After Navigation & Card Map

| Sidebar Group | Before | After | Key Change |
| :--- | :--- | :--- | :--- |
| Sleep modes | `Heuristic` (84 KB monolith) | `Heuristic` (**3 sub-tabs:** `Overview` · `Activity & Locks` · `Tuning`) | Splits narrative/wait-plan, live signals/mitigations/wakeups/tech details, and tuning controls; `Activity & Locks (N)` shows active temporary mitigation count when `> 0` |
| Sleep modes | `Keep Awake` | `Keep Awake` (unchanged) | Launch-behavior link continues pointing to `General` |
| Sleep modes | `Auto-Sleep Guard` (incl. `Windows System Shortcuts`) | `Auto-Sleep Guard` (shortcuts moved out) | Shared-policy link re-pointed to `Games, Media & Presence` |
| Manage | *(buried in `General`)* | **`Games, Media & Presence`** *(new `AppTab.PresenceMedia`, top of `Manage` above `Blockers & Overrides`)* | Keeps `Sleep modes` strictly to actual sleep modes; canonical home for shared Completion Action, Pre-sleep Warning, Mouse Jitter, Game Detection/Fallbacks/Allow & Ignore Lists (synced 1:1 with `Locked & Ignored`), Incoming Host (RDP/Sunshine/Parsec), and Outgoing Client (Moonlight) |
| Manage | `Blockers & Overrides` | `Blockers & Overrides` *(+ active-only Temp Mitigations card in 4D)* | Unified home for persistent overrides + active temporary mitigations + `Always Allowed` pins |
| Manage | `Power & Wake Devices` | `Power & Wake Devices` *(+ `Windows System Shortcuts` footer)* | Natural OS power utility home (`Power Options`, `Display Settings`, `Task Manager`) |
| History | `Timeline` | `Timeline` *(+ active-only Recent Unintended Wakeups strip in 4D)* | Unified sleep/wake history view |
| History | `Change Log` | `Change Log` (unchanged) | Remains append-only audit trail with inline `Undo` / `Restored` tracking |
| App | `General` (titled `"Settings"`, mixed with shared mode policy) | `General` (titled `"General"`, App & System only) | Appearance, Machine Profile, Updates, Monitoring & Notifications, On WakeGuard Launch, Start with Windows, Backups/Seed/Setup, and `Data & Reset` |

### Phase 4B — De-clutter `Heuristic` Monolith into 3 Focused Sub-Tabs (`Overview` · `Activity & Locks` · `Tuning`)
- **Files:** `src/WakeGuard.App/ViewModels/HeuristicViewModel.cs`, `src/WakeGuard.App/Views/HeuristicView.axaml`, `tests/WakeGuard.App.Tests/Phase1AUiStabilityTests.cs`.
- [x] Add compact segmented sub-tab bar (`Overview` · `Activity & Locks` · `Tuning`) to `HeuristicView` header alongside `Delay +15m` and live phase pill (default `Overview`). Show active count badge `Activity & Locks (N)` when temporary mitigations are active (`> 0`, plain `Activity & Locks` when `0`).
- [x] **Overview tab:** Hero status + 3-col plain-English summary strip + situational banners (confirm zero banner duplicates `Your routine`), `What's Driving WakeGuard Right Now`, and paired `Why This Wait Time?` + `What Changed & Why` (`Recent` | `Locked & Ignored (N)`).
- [x] **Activity & Locks tab:** Fixed-38px non-virtualizing `What WakeGuard Is Watching Right Now` (`SignalRowsListBox`), `Active / Probing Temporary Mitigations` (`Re-check Now`, fixed-width 2-step `Always Allow` / `Undo`, no-seconds multi-hour countdowns, clean empty state), `Recent Unintended Wakeups` (local timestamps, clean empty state), and collapsed-by-default `TechnicalDetailsExpander`.
- [x] **Tuning tab:** Balanced 2-column top-aligned cards — left `Sensitivity & Wait Policy`, right `Media & Stuck-Lock Policy` (media-left-playing + stuck-lock/ghost-wake thresholds/mitigation toggles) + compact `Shared Presence, Games & Remote` summary card.
- [x] Add/update headless UI tests in `Phase1AUiStabilityTests.cs` verifying all 3 sub-tabs switch cleanly, preserve 38px zero-jitter `SignalRowsListBox`, preserve fixed-width `InlineConfirmCoordinator` buttons, keep `TechnicalDetailsExpander` collapsed by default, and clip zero controls at `780×640` & `1000×760`.
- [x] **Exit criteria:** `AfterglowTheme.axaml` untouched, `dotnet build -c Release` (0 warnings, 0 errors), full `dotnet test -c Release` passing (**676/676**), clean local git commit.

### Phase 4C — Extract `Games, Media & Presence` Tab, Slim `General` & Relocate System Shortcuts
- **Files:** `src/WakeGuard.App/Views/PresenceMediaView.axaml`, `src/WakeGuard.App/Views/PresenceMediaView.axaml.cs`, `src/WakeGuard.App/Views/SettingsView.axaml`, `src/WakeGuard.App/SettingsWindow.axaml`, `src/WakeGuard.App/ViewModels/MainWindowViewModel.cs`, `src/WakeGuard.App/ViewModels/HeuristicViewModel.cs`, `src/WakeGuard.App/ViewModels/AutoSleepViewModel.cs`, `src/WakeGuard.App/Views/HeuristicView.axaml`, `src/WakeGuard.App/Views/AutoSleepView.axaml`, `src/WakeGuard.App/Views/PowerSettingsView.axaml`, `src/WakeGuard.App/ViewModels/PowerSettingsViewModel.cs`, `src/WakeGuard.App/App.axaml.cs`, `tests/WakeGuard.App.Tests/Phase1AUiStabilityTests.cs`.
- [x] Add `AppTab.PresenceMedia` at the **top of the `Manage` sidebar group (above `Blockers & Overrides`)** in `SettingsWindow.axaml` (`Games, Media & Presence`) backed by a dedicated `PresenceMediaView.axaml` (bound to `SettingsViewModel` shared policy properties so zero settings drift), keeping `Sleep modes` strictly for actual sleep modes (`Heuristic`, `Keep Awake`, `Auto-Sleep Guard`).
- [x] Move `Presence, Games & Remote Streaming` (Completion Action, Pre-sleep Warning, Mouse Jitter, Layered Game Detection, Unattended Game Fallback, Alt-Tab Grace, Game Allowlist / Ignore List synced 1:1 with `Locked & Ignored` & `Change Log`, Incoming Host RDP/Sunshine/Parsec, Outgoing Client Moonlight) out of `SettingsView.axaml` into `PresenceMediaView.axaml`.
- [x] Slim `SettingsView.axaml` (`General`) strictly to App & System (fix page title `"Settings"` → `"General"`, keep Appearance, Machine Profile, Updates, Monitoring & Notifications, On WakeGuard Launch, Start with Windows, Backups/Seed/Setup, and `Data & Reset`).
- [x] Re-point `"Configure in General →"` links in `Heuristic → Tuning` and `Auto-Sleep Guard` to `"Configure in Games, Media & Presence →"` (opening `AppTab.PresenceMedia`); keep `Keep Awake`'s launch-behavior link pointing to `General`.
- [x] Relocate `Windows System Shortcuts` (`Power Options`, `Display Settings`, `Task Manager`) from `AutoSleepView.axaml` to the bottom of `PowerSettingsView.axaml` (`Power & Wake Devices`).
- [x] Add/update headless UI tests verifying `AppTab.PresenceMedia` navigation, Game Ignore List sync, `General` page title + `Data & Reset` intact, and zero clipping at `780×640`.
- [x] **Exit criteria:** `AfterglowTheme.axaml` untouched, `dotnet build -c Release` (0 warnings, 0 errors), full `dotnet test -c Release` passing (**677/677**), clean local git commit.

### Phase 4D — Unified Power Locks & Wakeup Cross-Surfacing (Complete)
- **Files:** `src/WakeGuard.Core/Services/SleepControlCoordinator.cs`, `src/WakeGuard.App/Services/SleepControlService.cs`, `src/WakeGuard.App/Views/BlockersView.axaml`, `src/WakeGuard.App/Views/BlockersView.axaml.cs`, `src/WakeGuard.App/ViewModels/BlockersViewModel.cs`, `src/WakeGuard.App/Views/TimelineView.axaml`, `src/WakeGuard.App/ViewModels/TimelineViewModel.cs`, `src/WakeGuard.App/ViewModels/HeuristicViewModel.cs`, `src/WakeGuard.App/ViewModels/MainWindowViewModel.cs`, `src/WakeGuard.App/App.axaml.cs`, `tests/WakeGuard.App.Tests/Phase1AUiStabilityTests.cs`.
- [x] Add an active-only **Active Temporary Mitigations** card at the top of `BlockersView.axaml` (hidden when count is 0) with `Re-check Now`, fixed-width 2-step `Confirm?` `Always Allow` and `Undo` wired to `SleepControlService` and synced with `Heuristic`, `Locked & Ignored`, and `Change Log` (disarming on focus loss or tab switch).
- [x] Add a compact active-only **Recent Unintended Wakeups** strip on `TimelineView.axaml` (hidden when count is 0) formatted with `DisplayFormatHelper.FormatLocalTimestamp` and live ghost-wake data matching `Heuristic`.
- [x] Add headless UI tests verifying active-only visibility, zero-jitter inline confirm in `BlockersView`, tab-switch disarm, cross-view sync after `Always Allow` / `Undo`, and zero clipping at `780×640` on both `BlockersView` and `TimelineView`.
- [x] **Exit criteria:** `AfterglowTheme.axaml` untouched, `dotnet build -c Release` (0 warnings, 0 errors), full `dotnet test -c Release` passing (**678/678**), tracker updated, clean local git commit.

---

## Replay Metrics Comparison (`decisions-20261224..20261228.jsonl`)

> **Note:** Frozen apples-to-apples baseline cutoff: `WAKEGUARD_REPLAY_MAX_UTC=2026-12-28T15:58:05.6214731+00:00` (`10,042` entries / `102.56h`). Stage 0 numbers reflect an earlier capture (`9,100` entries / `90.48h`). Stage 1 & Stage 2 share the exact same frozen entry count and sleep/wake simulation loop.

| Metric | Recorded Live (frozen) | Stage 1 Cold | Stage 1 Seeded | Stage 1 Cold (Exp. Masked) | Stage 1 Seeded (Exp. Masked) | Stage 2 Cold | Stage 2 Seeded | Stage 2 Cold (Exp. Masked) | Stage 2 Seeded (Exp. Masked) |
| :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Covered Hours | 102.56 h | 102.56 h | 102.56 h | 102.56 h | 102.56 h | 102.56 h | 102.56 h | 102.56 h | 102.56 h |
| Replay Ticks | 10,032 | 6,157 | 5,571 | 5,116 | 5,131 | 6,043 | 5,488 | 4,905 | 4,978 |
| **Sleeps** | 3 | **3** | **3** | **3** | **3** | **5** | **4** | **6** | **4** |
| **Premature Sleeps** | — | **0** | **0** | **0** | **0** | **0** | **0** | **1** *(note)* | **0** |
| Asleep Minutes | — | 687.56 m | 790.93 m | 871.33 m | 868.68 m | **2,452.29 m** | **1,249.36 m** | **2,653.11 m** | **1,339.41 m** |
| Work Hold Minutes | — | 432.95 m | 347.42 m | 131.09 m | 143.67 m | **431.20 m** | **348.25 m** | **127.52 m** | **143.94 m** |
| Awake While Away Minutes | — | 38.18 m | 27.22 m | 53.03 m | 50.95 m | **33.12 m** | **27.05 m** | **32.73 m** | **39.70 m** |
| Emergency Hibernates | — | 0 | 0 | 0 | 0 | 0 | 0 | 0 | 0 |
| `Gpu.WorkP50` | — | 20.55% | 22.42% | 20.44% | 22.42% | 20.72% | **13.18%** | 20.56% | **13.18%** |
| `Gpu.WorkSampleMinutes` | — | 30.00 m | 114.05 m | 30.37 m | 114.05 m | 29.13 m | **51.27 m** | 29.67 m | **51.27 m** |
| Normal / Media Away Episodes | — | 27.85 / 38.21 | 55.59 / 83.11 | 27.85 / 38.21 | 55.59 / 83.11 | 29.80 / 38.21 | **89.58 / 55.44** | 29.80 / 38.21 | **89.58 / 55.44** |
| `RecurringJobs` Count | — | **0** | 24 *(seeded)* | **0** | 24 *(seeded)* | **0** | **10** *(v3 sanitized)* | **0** | **10** *(v3 sanitized)* |
| `ExplorerCopyHold` (cont. ticks) | 6,101 | 1,993 | 1,494 | 358 | 358 | 1,993 | 1,494 | **356** | 358 |
| `WowBackgroundWork` (cont. ticks) | 473 *(unfocused)* | **0** | **0** | **0** | **0** | **0** | **0** | **0** | **0** |
| `WakelockBackgroundWork` (cont. ticks) | 789 *(all WL)* | 78 | 92 | 86 | 100 | **13** | **18** | **19** | **23** |
| `PostJobSnap` (cont. ticks) | 10 | 38 | 28 | 13 | 13 | 38 | 28 | 13 | 13 |

---

## Files Touched (Stage 1)

**Modified:**
- `src/WakeGuard.App/Services/WindowsSystemPowerController.cs` — `EntryPoint = "PostMessageW"` on `PostMessage` `[LibraryImport]`.
- `src/WakeGuard.App/Services/WindowsSystemHoldProvider.cs` — Visible+uncloaked `OperationStatusWindow` + `explorer.exe` `ReadWrite` I/O corroboration & 45s grace; core-normalized installer CPU threshold; `HasActiveExplorerCopyFromSignals`.
- `src/WakeGuard.App/Services/WindowsSystemTelemetryProvider.cs` — `PreSleepStepUpActive` fast resource polling; standalone/sub-audible `audiodg.exe` filtering.
- `src/WakeGuard.App/Services/SleepControlService.cs` — `PeriodicTimer` `> 3m` suspend wakeup check; wires `TickCadence.ShouldStepUp` to `PreSleepStepUpActive`.
- `src/WakeGuard.Core/Services/TickCadence.cs` — `ResourceStepUpWindow` (30s) and `ShouldStepUp`.
- `src/WakeGuard.Core/Services/SleepControlCoordinator.cs` — Passes `isKnownSystemSuspend` into `ObserveOfflineOrSleepGap`.
- `src/WakeGuard.Core/Services/HotBagThermalGuard.cs` — Sustained `>= 80°C` (`>= 60s`) thermal ceiling trigger with `0°C` rise.
- `src/WakeGuard.Core/Services/IoAttribution.cs` — Per-PID `(Pid, Name)` tracking with 12-pass missed-PID eviction.
- `src/WakeGuard.Core/Services/HeuristicContextRows.cs` — Uses `GetOwnerBusyCpuThreshold()`.
- `src/WakeGuard.Core/Services/HeuristicBaselineTracker.cs` — `BackgroundProcessDutyRecord`, `ProcessDutyProfiles`, `ObserveProcessDuty`, `IsAlwaysResidentDaemon`, dominant-share `HasDominantMedia`, true P85 pinball sign steps, closed `[HoldPoint, learnCeiling]` blind spot, removed `RecordRoutineDisplayRegret`, 96h known-suspend gap limit, overnight `PendingAway` preservation, daypart-scoped `CheckAwayCalibration`.
- `src/WakeGuard.Core/Services/HeuristicAutoSleepEvaluator.cs` — 3m zero-I/O Explorer copy staleness cap, `_suspendedPendingResume` suspend/clock-jump guard, unfocused 3D background game recognition, causal absence credit decay & trailing-quiet gating, Hill `K_1/2` trust scaling & threshold alignment, `GetOwnerBusyCpuThreshold`, clean display-off `premature: false` decay, `FilterStandaloneAudiodg`, silent audio driver evaluation before unrelated work + 2m repeat-offender cutoff, daemon-filtered `topWorkProcessHint` / `RecurringJobs` / `Post-job snap`.

**Added:**
- `tests/WakeGuard.Tests/Stage1OperationalAndCausalFixesTests.cs`
- `tests/WakeGuard.App.Tests/Stage1AppHoldFixesTests.cs`
- `tests/WakeGuard.Tests/LiveDecisionLogReplayDiagnosticTests.cs` (env-gated no-op when `WAKEGUARD_REPLAY_OUTPUT` is unset)
- `HEURISTICS_OVERHAUL_TRACKER.md`

---

## Decisions & Open Issues Log

- **Decision (Suspend-gap guard vs. legacy synthetic unit tests):** Kept strict `> 180s` wakeup detection in live `SleepControlService.RunLoopAsync`, and gated `EvaluateCore` on `(_suspendedPendingResume && rawDeltaSec > 180.0) || (_postWakeObs is not null && rawDeltaSec > 180.0) || rawDeltaSec > 7200.0` so real S3/S4 resume races are always caught without breaking legacy unit tests that synthetically advance `Evaluate()` by 5–64m without suspending.
- **Open Issue (Historical `ExplorerCopyHold` ticks in replay JSONL):** Historical `decisions-20261224..20261225.jsonl` snapshots bake `SafeIoHold.HasActiveExplorerFileCopy: true` directly into the recorded telemetry. Background disk writes `>= 0.25 MB/s` periodically reset the evaluator's 3m zero-I/O staleness cap during replay (`6,101` → `5,299` ticks). In live runtime, the fixed `WindowsSystemHoldProvider.SampleExplorerCopyDialog()` eliminates hidden/cloaked `OperationStatusWindow` holds directly.
- **Open Issue (Tainted live `learned-profile.json`):** Seeded replay still carries 24 legacy `RecurringJobs` entries (`svchost:17`, `hass.agent:14`, `blitz:12`, etc.) and pre-inflated `Gpu.WorkP50` / `MediaAway` counts from before Stage 1 (unlike Cold replay, which dropped `RecurringJobs` from `15` → `1`). Addressed directly by Stage 2's deterministic profile sanitizer/migration.
- **Open Issue (`PostJobSnap` count in replay):** Once phantom `ExplorerCopyHold` released in Stage 1 replay, `Post-job snap` became reachable (`167` Cold / `306` Seeded ticks, attributed as `"unknown"` when only daemons were active). Verify exact duration/snapping calibration under Stage 2's unified stopping rule.
- **Decision (Stage 2 signal scorer — `K_1/2`-Hill vs. Bimodal Gaussian log-odds):** Benchmarked across `7,217` frozen away ticks (`Gpu`: 0 diff, `Disk`: 10 diff, `NetDown`: 3 diff, `NetUp`: 2 diff, `Cpu`: 282 extra holds under Bimodal Gaussian due to wider Work variance `sd_w` triggering on moderate background chatter). Kept hardware-scaled `K_1/2`-Hill scoring with Empirical-Bayes cold-start work priors (`1 / N_cores`) and variance floors.
- **Note (1 premature sleep in `ColdExplorerMasked` only):** With zero prior profile history and masked Explorer copies, Stage 2 Cold fired 6 sleeps (+1 premature on a brief return right after an earlier aggressive cold `CleanExit` sleep). Seeded (v2 → v3 sanitized) and unmasked Cold both achieved **0 premature sleeps** with +58% to +257% more sleep minutes.
- **Stage 2 Files Added/Modified:** `src/WakeGuard.Core/Services/HeuristicBaselineTracker.Stage2.cs` (new), `tests/WakeGuard.Tests/Stage2BayesianDecisionAndWakelockTests.cs` (new), `src/WakeGuard.Core/Models/SleepControlModels.cs`, `src/WakeGuard.Core/Services/ActivityClassifier.cs`, `src/WakeGuard.Core/Services/HeuristicBaselineTracker.cs`, `src/WakeGuard.Core/Services/HeuristicAutoSleepEvaluator.cs`, `src/WakeGuard.Core/Services/HeuristicContextRows.cs`, `src/WakeGuard.Core/Services/SleepControlCoordinator.cs`, `src/WakeGuard.Core/Storage/UserLearnedProfileStore.cs`, `tests/WakeGuard.Tests/HeuristicMitigationAndGhostWakeTests.cs`.
- **Stage 3 Replay Verification:** `stage3_frozen_replay.json` vs. `stage2_frozen_replay.json` (`WAKEGUARD_REPLAY_MAX_UTC=2026-12-28T15:58:05.6214731+00:00`, `10,042` entries / `102.56h`) produced **0 metric differences** across all 4 modes (only `CapturedUtc` differed).
- **Stage 3 Files Added/Modified:** `src/WakeGuard.Core/Services/HeuristicAutoSleepEvaluator.Explainability.cs` (new), `tests/WakeGuard.Tests/Stage3PlainEnglishExplainabilityTests.cs` (new), `src/WakeGuard.Core/Models/SleepControlModels.cs`, `src/WakeGuard.Core/Services/HeuristicBaselineTracker.cs`, `src/WakeGuard.Core/Services/HeuristicBaselineTracker.Stage2.cs`, `src/WakeGuard.Core/Services/HeuristicAutoSleepEvaluator.cs`, `src/WakeGuard.Core/Services/HeuristicContextRows.cs`, `src/WakeGuard.Core/Services/SleepControlTechnicalDetailsFormatter.cs`, `src/WakeGuard.Core/Services/SleepControlConfigStore.cs`, `src/WakeGuard.Core/Services/SleepControlCoordinator.cs`, `src/WakeGuard.Core/Storage/UserLearnedProfileStore.cs`, `src/WakeGuard.App/Services/SleepControlService.cs`, `src/WakeGuard.App/ViewModels/HeuristicViewModel.cs`, `src/WakeGuard.App/Views/HeuristicView.axaml`, `tests/WakeGuard.App.Tests/Phase1AUiStabilityTests.cs`.
- **Open Issue (`IsAudioDriverRequest` caller type):** Preserved `r.IsSilentAudioDriverRequest || (r.CallerType == CallerType.Driver && ...)` so callers explicitly flagged `IsSilentAudioDriverRequest` are handled consistently even when `CallerType` defaults to `Process` in test fixtures.
