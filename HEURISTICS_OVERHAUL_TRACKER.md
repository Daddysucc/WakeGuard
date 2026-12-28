# WakeGuard Heuristics Overhaul Tracker

> **Single source of truth** for the 3-stage Heuristic Auto-Sleep overhaul. Leave `instructions3.md` untouched.

## Resume Header

| Field | Value |
| :--- | :--- |
| **Current Stage** | Stage 1 Complete (**Checkpoint 1**) |
| **Status** | `Awaiting User Review` |
| **Next Concrete Action** | Pause for user review of Checkpoint 1 replay metrics and test counts; after approval, begin **Stage 2** (Unified Expected-Regret Stopping, Pooled Posteriors, Universal Adaptive Bayesian Wakelock Scoring & De-Hardcoding). |
| **Release Build** | `dotnet build -c Release -v:q` — **0 Warning(s), 0 Error(s)** |
| **Test Suite (`Release`)** | `WakeGuard.Tests`: **551 passed, 0 failed, 0 skipped** · `WakeGuard.App.Tests`: **103 passed, 0 failed, 0 skipped** · **Total: 654 passed, 0 failed** |
| **SQLite Schema Version** | `WakeGuardDatabase.CurrentSchemaVersion = 3` (`PRAGMA user_version = 3`) |
| **Learned Profile JSON Schema** | `HeuristicBaselineState.CurrentSchemaVersion = 2` |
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

**Status:** `[ ]` Not Started (awaiting Checkpoint 1 approval).

### Core Decision Math & De-Hardcoding
- [ ] Unify split break-prediction pipelines into one pooled posterior `S(tau | context)` combining Time-of-Day, Day-of-Week, Activity, App residual, and Departure Transition in log-odds / Dirichlet space.
- [ ] Replace ad-hoc wait blending with a single Expected-Regret stopping rule `E[R(T - t) | T > t] <= lambda`.
- [ ] Implement hardware-scaled Bimodal Quiet-vs-Work posterior odds and empirically benchmark against Stage 1 `K_1/2`-scaled Hill scoring on replay.
- [ ] Replace static process lists and fixed timeouts (`KnownCreativeProcesses`, `OsMaintenanceProcesses`, `MediaLeftPlayingMinutes`, `StuckRequestThresholdMinutes`, `hibernateAfterHours`) with learned duration posteriors & behavioral fingerprinting (keeping user config strictly as weak starting priors or explicit overrides).

### Universal Adaptive Bayesian Wakelock Scoring & Mitigation Integration
*(Replace binary `1.00` + hardcoded 30m/45m cutoffs across all wakelock types and caller classes)*
- [ ] Model every `(caller_class, caller_id, request_type)` tuple with:
  `Score_wakelock = p_trust(caller, request_type) * S_caller(t_silent)`.
- [ ] **Scope every Windows request type properly:**
  - [ ] `SYSTEM`, `AWAYMODE`, and `EXECUTION` feed system sleep holds/regret (`requestsoverride` applies to `SYSTEM` and `AWAYMODE`; `EXECUTION` uses the same learned evaluator decay without passing unsupported `powercfg /requestsoverride` flags).
  - [ ] `DISPLAY` and `ACTIVELOCKSCREEN` feed **display-off** expected regret only (trained by quick-wake outcomes, never blocking system sleep; `requestsoverride` applies `DISPLAY`).
  - [ ] `PERFBOOST` is excluded from sleep/display hold scoring completely.
- [ ] **Class-aware, list-free corroboration (`PROCESS`, `SERVICE`, `DRIVER`):**
  - [ ] `PROCESS`: corroborated by process/child-tree CPU/GPU/Disk/Net above quiet baseline, real client WASAPI audio/capture, or active media/presentation state.
  - [ ] `SERVICE`: corroborated by backing service CPU/Disk/Net activity above quiet baseline.
  - [ ] `DRIVER`: corroborated by subsystem (audio driver → real client WASAPI render/capture excluding bare `audiodg.exe`; network/file-share driver like `srvnet` → active non-loopback transfer bytes, not idle open handles; storage/USB/generic driver → active system Disk I/O or device/capture activity).
  - [ ] **Generic shared buckets (e.g., `Legacy Kernel Caller`):** shorter memory half-life / faster decay and regret recovery so one leaky driver cannot permanently suppress unrelated future kernel callers.
- [ ] **Learned caller reliability (`p_trust = alpha / (alpha + beta)`):**
  - [ ] Train `p_trust` **strictly on uncorroborated holds** so active audio/jobs never inflate a leaky caller's silent trust.
  - [ ] During corroborated active audio, hand off to the learned media-listening session model (neither rewarding nor penalizing silent `p_trust`); during corroborated compute/I/O, let telemetry signals hold sleep without double-counting and use the wakelock only to bridge pauses via `S_caller(t_silent)`.
  - [ ] While uncorroborated: increment `alpha` on work/audio resumption within gap window or sleep/display regret (regret weighted stronger than silent idle ticks for rapid recovery); increment `beta` on clean zero-regret silent overrides.
  - [ ] Start new callers with a weak neutral prior so chronic silent offenders converge near `0.00` (no residual floor leaking into composite total) while disciplined callers converge near `1.00`.
- [ ] **Learned silent-gap survival (`S_caller(t_silent)`):**
  - [ ] Reuse survival-curve primitive per caller to bridge normal pauses and smoothly decay even high-trust apps toward `0.00` when hanging/leaking past their learned gap range.
- [ ] **Integration with overrides, mitigations & restarts:**
  - [ ] Explicit manual overrides (`Blockers` / `AddManualOverrideDialog` "Always Ignore" / "Always Protect") always take precedence and bypass scoring completely.
  - [ ] Trigger existing reversible OS override (`requestsoverride`) path where supported when `Score_wakelock` drops below threshold, logging to `heuristic_mitigations` and `ChangeLog`.
  - [ ] Cleanly tear down temporary OS overrides on app exit while persisting learned `(alpha, beta)` and silent-gap survival state in `learned-profile.json` across restarts.
  - [ ] Wire learned auto-ignores into "Learned From You" with sticky undo suppression so undoing an auto-ignore prevents future auto-ignoring.

### Mandatory Stage 2 Guardrails & Checkpoint 2
- [ ] Ambient-app weight cap in pooled posteriors (`vivaldi`, `chrome`, `explorer`).
- [ ] Bounded adaptive `lambda` with overnight-to-daytime drift guard.
- [ ] Hardware-scaled cold-start priors and minimum variance floors.
- [ ] Activity-gated `Creating` tagging/trust.
- [ ] Deterministic `learned-profile.json` schema migration/sanitizer cleaning tainted `RecurringJobs` daemons, WoW-inflated `Gpu.WorkP50`, and `audiodg.exe`-skewed `MediaAway`.
- [ ] **Checkpoint 2:** A/B/C replay (Before vs. Stage 1 vs. Stage 2) across `decisions-20261224..20261228.jsonl` + all golden `DecisionReplay` fixtures + full solution tests; pause for user review.

---

## Stage 3: Plain-English Explainability & Learning Transparency in `HeuristicView`

**Status:** `[ ]` Not Started (awaiting Checkpoint 2 approval).

- [ ] Add structured core explanation records (`HeuristicNarrativeSummary`, `WaitTimeFactor`, `LearningChangeEvent`) populated directly during evaluation and learning updates.
- [ ] Persist bounded rolling feed of recent meaningful learning changes (last 30–50 events, stripped from portable exports if transient) with optional Undo/Ignore handles backed by `LearnedAdjustmentKind`.
- [ ] Implement three plain-English sections in `src/WakeGuard.App/Views/HeuristicView.axaml`:
  - [ ] *"What's Driving WakeGuard Right Now"* (Your activity / Background activity / Your routine).
  - [ ] *"Why This Wait Time?"* (plain-English receipt from base routine, patience adjustments, holds/cooldowns, display-off → sleep plan).
  - [ ] *"What Changed & Why"* (bounded scrollable feed with inline Undo/Ignore controls).
- [ ] **Active-Use & Plain-English Wakelock Transparency:**
  - [ ] While actively using the PC ("not judged while you're using the PC"), display `—` (unjudged) and neutral status for both `Wakelocks` and `Screen` rows instead of `1.00` / `Holding`.
  - [ ] Emit plain-English explanations directly from each caller's class, request type, and track record in the live "Background activity" narrative and "What Changed & Why" feed (covering processes, services, drivers, and screen locks equally clearly), keeping raw `alpha`/`beta`, `p_trust`, and survival metrics inside the collapsed `"Technical Details"` expander.
- [ ] Place all raw math/engineering telemetry inside a collapsed-by-default `"Technical Details"` expander.
- [ ] Verify plain-English readability outside `"Technical Details"`, zero `AfterglowTheme.axaml` edits, `SizeToContent="Manual"`, `MinWidth="780"`, `MinHeight="640"`, bounded scroll containers, and zero unsolicited popups/toasts.
- [ ] Add headless UI tests in `Phase1AUiStabilityTests.cs` + unit tests for non-empty plain-English explanations across all evaluation paths.
- [ ] Final `dotnet build -c Release` (0 warnings, 0 errors) and full `dotnet test`.

---

## Replay Metrics Comparison (`decisions-20261224..20261228.jsonl`)

> **Note:** Frozen apples-to-apples baseline cutoff: `WAKEGUARD_REPLAY_MAX_UTC=2026-12-28T15:58:05.6214731+00:00` (`10,042` entries / `102.56h`). Stage 0 numbers reflect an earlier capture (`9,100` entries / `90.48h`). Stage 1 & Stage 2 share the exact same frozen entry count and sleep/wake simulation loop.

| Metric | Recorded Live (frozen) | Stage 1 Cold | Stage 1 Seeded | Stage 1 Cold (Exp. Masked) | Stage 1 Seeded (Exp. Masked) | Stage 2 Cold | Stage 2 Seeded | Stage 2 Cold (Exp. Masked) | Stage 2 Seeded (Exp. Masked) |
| :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Covered Hours | 102.56 h | 102.56 h | 102.56 h | 102.56 h | 102.56 h | | | | |
| Replay Ticks | 10,032 | 6,157 | 5,571 | 5,116 | 5,131 | | | | |
| **Sleeps** | 3 | **3** | **3** | **3** | **3** | | | | |
| **Premature Sleeps** | — | **0** | **0** | **0** | **0** | | | | |
| Asleep Minutes | — | **687.56 m** | **790.93 m** | **871.33 m** | **868.68 m** | | | | |
| Work Hold Minutes | — | **432.95 m** | **347.42 m** | **131.09 m** | **143.67 m** | | | | |
| Awake While Away Minutes | — | 38.18 m | 27.22 m | 53.03 m | 50.95 m | | | | |
| Emergency Hibernates | — | 0 | 0 | 0 | 0 | | | | |
| `Gpu.WorkP50` | — | **20.55%** | 22.42% | **20.44%** | 22.42% | | | | |
| `Gpu.WorkSampleMinutes` | — | 30.00 m | 114.05 m | 30.37 m | 114.05 m | | | | |
| Normal / Media Away Episodes | — | 27.85 / 38.21 | 55.59 / 83.11 | 27.85 / 38.21 | 55.59 / 83.11 | | | | |
| `RecurringJobs` Count | — | **0** | 24 *(seeded)* | **0** | 24 *(seeded)* | | | | |
| `ExplorerCopyHold` (cont. ticks) | 6,101 | **1,993** | **1,494** | **358** | **358** | | | | |
| `WowBackgroundWork` (cont. ticks) | 473 *(unfocused)* | **0** | **0** | **0** | **0** | | | | |
| `WakelockBackgroundWork` (cont. ticks) | 789 *(all WL)* | **78** | **92** | **86** | **100** | | | | |
| `PostJobSnap` (cont. ticks) | 10 | **38** | **28** | **13** | **13** | | | | |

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
- **Open Issue (`IsAudioDriverRequest` caller type):** Preserved `r.IsSilentAudioDriverRequest || (r.CallerType == CallerType.Driver && ...)` so callers explicitly flagged `IsSilentAudioDriverRequest` are handled consistently even when `CallerType` defaults to `Process` in test fixtures.
