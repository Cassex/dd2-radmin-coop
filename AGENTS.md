# AGENTS.md — AI Agent Guide for the `dd2-radmin-coop` Repository

This file describes the architecture, build/test commands, critical invariants, and verified technical details of **DD2 Radmin Co-op** — a 2-player (2 + 2 heroes) cooperative mod for **Darkest Dungeon II (`v2.04.85095`, Windows x64, Unity Mono)** built on **BepInEx 5**, **HarmonyX**, and **LiteNetLib**.

---

## 1. Project Map

```text
dd2-radmin-coop/
├── Dd2RadminCoop.sln
├── Directory.Build.props                      # Shared MSBuild properties + default DD2GameDir
├── patches.md                                 # Version history (v1.0.0..v1.3.1+) and "Planned" section
├── src/
│   ├── Dd2RadminCoop.Core/                    # .NET Standard 2.1 — pure core with NO Unity/BepInEx/game references
│   │   ├── Domain/                            # SessionRules (v2 invariants), FirstWinsArbiter, TransitionCoordinator,
│   │   │                                      # DomainStateDigest, HeroOwnershipRegistry, ReadyBarrier
│   │   ├── Network/                           # CoopNetworkTransport (LiteNetLib, 4 channels, SessionEpoch), RadminLanDiscovery
│   │   ├── Protocol/                          # PacketProtocol.cs (binary protocol v17, PacketType, DTOs)
│   │   ├── Serialization/                     # SaveArchiveBundler, SaveChunkAssembler, StateHasher (FNV-1a)
│   │   └── Voting/                            # VoteCoordinator (historical/DTO VoteResolution for intersections)
│   ├── Dd2RadminCoop.Plugin/                  # .NET Standard 2.1 — thin static BepInEx 5 Bootstrapper
│   │   ├── Dd2RadminCoopPlugin.cs             # Generation loader, BootstrapperDriver, hotreload.stamp auto-watcher
│   │   └── HotReloadLoader.cs                 # Loads Core+Runtime from byte[] and renames assemblies via Mono.Cecil
│   └── Dd2RadminCoop.Runtime/                 # .NET Standard 2.1 — reloadable runtime and IronCrown.dll HarmonyX patches
│       ├── RuntimeEntryPoint.cs               # Entry point for Bootstrapper (delegates + carryover)
│       ├── Dd2RadminCoopRuntime.cs            # Orchestrator, lifecycle, packet routing, Watchdog, ForceSync, HotReload
│       ├── Config/PluginSettings.cs           # BepInEx config (com.dd2radmincoop.mod.cfg, incl. DeveloperMode)
│       ├── Sync/Core/                         # SaveSandboxPatch, DeterministicRngPatch, PauseSuppressionPatch,
│       │                                      # LoadingSafetyPatch, CleanSaveReloadController, DevQuickScenarioController,
│       │                                      # ProfileCheckpointCoordinator, SoftJsonResyncService, DomainSyncService, SceneTransitionController
│       ├── Sync/Campaign/                     # AltarAndCrossroadsSyncController (Altar + RefreshAltarUnlockedItemsUi, Crossroads)
│       ├── Sync/Road/                         # StagecoachAndRoadSyncController (stagecoach m_body+m_coachRigidbody, F7, PartyOrderSync)
│       ├── Sync/Combat/                       # CombatAndShrineSyncController (2+2 combat, RNG, TurnOrder, CombatSkillPreview, Shrine)
│       ├── Sync/Inn/                          # InnAndEconomySyncController (Inn, Store, Trainer, Hospital, StoryChoicesSync, Embark fallback)
│       └── UI/                                # CoopUiController (F8/HUD/Developer tab for Host and Guest), PartnerCursorOverlay, CoopInput
├── tests/
│   └── Dd2RadminCoop.Core.Tests/              # .NET 8.0 + xUnit — core unit and UDP loopback tests
├── third_party/
│   └── LiteNetLib/                            # Vendored LiteNetLib source (MIT)
└── tools/
    ├── deploy.ps1                             # Release build + tests + deploy Bootstrapper and runtime\ (-HotReload for hot reload)
    └── launch_local_test.ps1                  # Local 2-window side-by-side test on 1 PC (disables single-instance in boot.config)
```

---

## 2. Build, Test, and Deploy Commands (Windows PowerShell)

Target development environment: **Windows PowerShell 5.1**, `.NET 8 SDK` (`C:\Program Files\dotnet\dotnet.exe`).

```powershell
# If dotnet is not in the current session PATH:
$env:PATH = "C:\Program Files\dotnet;" + $env:PATH

# 1. Run core automated tests (works even without DD2 installed):
dotnet test .\tests\Dd2RadminCoop.Core.Tests\Dd2RadminCoop.Core.Tests.csproj -c Release

# 2. Build the entire solution (Core + Plugin + Tests), pointing to Darkest Dungeon II v2.04.85095:
dotnet build .\Dd2RadminCoop.sln -c Release -p:DD2GameDir="<PATH_TO_GAME>"

# 3. Full cycle: Release build + xUnit tests + archive legacy Dd2Coop + copy Bootstrapper and runtime\ to BepInEx\plugins\Dd2RadminCoop:
powershell -ExecutionPolicy Bypass -File .\tools\deploy.ps1 -GameDir "<PATH_TO_GAME>"

# 3b. Hot reload (while DD2 windows are running with Developer Mode enabled in F8):
powershell -ExecutionPolicy Bypass -File .\tools\deploy.ps1 -HotReload -GameDir "<PATH_TO_GAME>"

# 4. Local 2-window side-by-side test (960x540) on one PC (backs up boot.config and removes single-instance=):
powershell -ExecutionPolicy Bypass -File .\tools\launch_local_test.ps1
# Restore original boot.config (single-instance):
powershell -ExecutionPolicy Bypass -File .\tools\launch_local_test.ps1 -RestoreSingleInstance
```

**Important:**
- `Directory.Build.props` specifies a local default `DD2GameDir` (`D:\g\Darkest Dungeon II (2023)\Darkest Dungeon II`). Always pass `-p:DD2GameDir="..."` when building on another machine.
- **`.ps1` script encoding:** ALL PowerShell scripts containing Russian text (`tools/*.ps1`) **must be saved in UTF-8 with BOM** (`UTF8Encoding($true)`), otherwise Windows PowerShell 5.1 reads them as `Windows-1251` and fails with `ParserError / MissingEndCurlyBrace`.
- Do not copy DLLs over a running `Darkest Dungeon II.exe` (causes a file-lock `IOException`), and never force-kill the user's game process without explicit consent.
- Do not leave the legacy `BepInEx\plugins\Dd2Coop` mod next to `Dd2RadminCoop` (conflicts on Harmony patches, port `26952`, and hotkey `F8`).
- After changes in `Core`, always run `dotnet test`. After changes in `Plugin`, always verify `Dd2RadminCoop.sln` builds with `0 warnings, 0 errors`.

---

## 3. Architectural Rules & Critical Invariants

### Separation of `Core` and `Plugin`
- **`Dd2RadminCoop.Core` MUST NOT reference `UnityEngine`, `BepInEx`, `0Harmony`, or `IronCrown`.** Keep all pure logic (protocol, serialization, session rules, `FirstWinsArbiter`, hero ownership, networking) in `Core` so it can be covered by `xUnit` tests on `.NET 8`.
- **`third_party/LiteNetLib`** is compiled directly into `Dd2RadminCoop.Core` (with `SIMULATE_NETWORK;LITENETLIB_UNSAFE` and `AllowUnsafeBlocks=true`). Do not modify files inside `third_party/LiteNetLib` unless strictly necessary.

### Unity Lifecycle, Bootstrapper, and `BepInEx_Manager` Destruction
- **Darkest Dungeon II destroys the `BepInEx_Manager` object on scene transitions.** Due to `UnityEngine.Object.operator ==` overloading, `CorePlugin == null` starts returning `true` even though the managed C# object is still alive.
- **Always use `ReferenceEquals(..., null)`** when checking Unity objects (see `BootstrapperDriver`, `CoopUiController.cs`, `PauseSuppressionPatch.cs`).
- Per-frame ticking (`DriverUpdate()`) and `OnGUI()` are driven by `BootstrapperDriver` in the thin `Dd2RadminCoop.Plugin.dll` on a dedicated `GameObject("Dd2RadminCoop_Driver")` with `DontDestroyOnLoad` and `HideFlags.HideAndDontSave`, recreated via `EnsureDriver()` on `SceneManager.sceneLoaded`.
- **`Dd2RadminCoop.Plugin` must not reference `Core` or `Runtime`:** both DLLs (`runtime\Dd2RadminCoop.Core.dll` and `runtime\Dd2RadminCoop.Runtime.dll`) are loaded from `byte[]` via `HotReloadLoader` with assembly renaming via `Mono.Cecil` (`_hr{N}`). On hot reload, `HarmonyInstance.UnpatchSelf()` removes all patches, and session state plus the active Guest sandbox are carried over via the `carryover` dictionary.

### Input, Pause, and UI Context Detection
- **Use only `CoopInput` (`UI/CoopInput.cs`)** (`Unity.InputSystem`), never legacy `UnityEngine.Input`.
- **`Esc` pause is disabled in co-op:** `PauseSuppressionPatch` intercepts `Assets.Code.Presentation.GameSpeedMgr.SetPauseActive(bool)` and blocks `active = true` when `Net.IsPartnerConnected`.
- **False-positive UI visibility:** `AcademicViewUiBhv` always stays `activeInHierarchy == true` in combat — check the `academic.IsActive` property specifically, not `FindObjectOfType` + `activeInHierarchy`.
- Determine the current scene/game mode via `ProfileCheckpointCoordinator.GetCurrentGameMode()`.

### Guest Save Sandbox Safety & Loading Protection (DO NOT VIOLATE)
- `SaveSandboxPatch` intercepts `SaveUtils.SAVE_PARENT_DIR` and redirects `RunSaveLocation.DEFAULT` / `BACKUP` to `<Application.persistentDataPath>/Dd2RadminCoop/guest`.
- **Never** unpack Host checkpoints unless the Guest sandbox (`SaveSandboxPatch.IsSandboxActive`) is active. On any disconnect/exit, the Guest must call `SaveSandboxPatch.DeactivateGuestSandboxAndRestorePersonalProfile()`.
- **Vanilla `ValleyIntro` bug (`LoadingSafetyPatch`):** when loading saves from the intro valley (where `doom_manager.json` is absent), `RunValues.GetMaxValue(RunValueType.DOOM)` returns `float.MaxValue`, which overflows to `-2147483648` on `RoundToInt` and crashes `DoomMeterWidgetBhv.UpdateMaxDoomObjects()` with `ArgumentOutOfRangeException` → infinite loading screen. Do not remove `LoadingSafetyPatch`!
- **`SaveTransferLoadedAck` timing and `ReturnToMainMenu` throttling:**
  - The Guest sends `SaveTransferLoadedAck` only **after** actually loading into a playable scene (`IsInPlayableCampaignMode(mode)`), not when `OnContinueGameType` is invoked.
  - In `ProfileCheckpointCoordinator`, `ReturnToMainMenuCleanly()` must be throttled (`>= 3 s`) and must close any active `StoryBhv.EndStory()` (class `Assets.Code.Story.StoryBhv` is `internal`; access via `AccessTools.TypeByName` + `Traverse`).

### v2 Architecture (active in `main`, protocol `v17`) — MANDATORY RULES
- **Tabs and UI windows are always asynchronous:** `WindowTabSyncController`, `TabSyncCoordinator`, `SpendApprovalQueue`, `PingOverlayManager`, and the `FullSyncMode` checkbox have been **removed**. `SessionRules.Normalize()` enforces async mode. Only **values** are synchronized via `Intent → Host validates (FirstWinsArbiter) → StateSlice / RunValues`.
- **Pings are removed:** the role of live pointer is fulfilled by the **always-on partner cursor** (`PartnerCursorOverlay`).
- **Visually synchronized in real time:**
  1. Stagecoach driving (`25 Hz` `FixedUpdate` stream + `CoachMotionSmoother` adaptive jitter buffer, kinematic `m_body`) and hit road debris.
  2. Scene transitions and road stops (`SceneTransitionController` / `TransitionCoordinator`); global transitions (`Embark`, chapter selection, leaving Altar/Crossroads) can be triggered by **either player** ("first wins"). If the Host is already inside a stop (loot/dialog), the Guest automatically enters the node on reconnect (`TryTriggerEnterNodeInteractNow()`).
  3. Combat (`2+2` by `ActorGuid` + `AFK` delegation): all animations, statuses, tokens, turn order; the owner's **selected skill** is displayed to both players (`CombatSkillPreview` + `EventSkillSelectionChanged.Trigger(..., false, false)`). A non-owner cannot select skills on the partner's hero; with `AFK` enabled, previews work for both players.
- **Free spending and choices:**
  - Currencies and mastery points (`HERO_UPGRADE_POINTS` with a `0.15 s` debounce on the Host) are spent **freely by both players** ("first wins").
  - Intersections and road events: **first click wins**; on a tie, the Host wins.
  - Shrine of Reflection: played **only by the hero's owner** (or AFK partner); the other observes.
- **Self-healing and reconnect:**
  - On every connection the Host issues a new `SessionEpoch` in `HelloHandshake` (the Guest does not send packets or trigger `PartnerConnected` until receiving `epoch != 0`).
  - Stale-peer replacement on fast reconnect (same name/IP or old peer silent `>= 2 s`) instead of "Room is already full".
  - Unified `ResetForNewSession()` resets all coordinators, arbiter, queues, and `DelayLock`.
  - When the Guest enters/reconnects into `COMBAT` (including `MAIN_MENU -> COMBAT`), the Host enables the lock *"Waiting for partner to load into combat..."* (`18 s` timeout, cancel button).
  - FNV-1a hash verification across 5 domains (`RngState`, `PartyState`, `EconomyAndInventory`, `MapAndRoadState`, `CombatState`) in `DomainSyncService` (use `ReadCurrentRunSeed()`, not `ActiveRunSeed`, for `MapAndRoadState`).
- **Proven Unity co-op modding patterns (Nitrox / RimWorld MP / HKMP):**
  1. **Thin Harmony adapters:** patches translate "game method → network intent/event" without mixing networking logic into UI.
  2. **No optimistic local currency/mastery deductions on the Guest:** only the Host mutates, then broadcasts the authoritative value (`RunValues` / `StateSlice`).
  3. **Sync the *outcome*, not the modal click:** if an "Are you sure?" dialog is not open on the receiver, close/execute the underlying action directly (`CommonUiBhv.HideLoot()`, `EmbarkUiBhv.OnEmbark()`) rather than silently dropping the command.
- **Tab "3. Developer" (`F8`):** accessible to both Host and Guest (for manual `HotReload`); Host-only dev scenarios/saves inside the tab are hidden from the Guest.
- **Unverified and risky areas:** see [plan.md](plan.md).

### Critical `IronCrown.dll` (`v2.04.85095`) Gotchas — Verified Pitfalls
1. **`RandomContainer` (`s_Saved` and `s_Unsaved`):**
   - `RandomContainer.SaveToJson()` is a **static** method that saves **ONLY `s_Saved`** (ignoring `s_Unsaved`, which is used in combat calculations!).
   - `RandomContainer.LoadFromJson(jObj, true)` (`copyInitialMapToRandom = true`) **overwrites `m_randomMap` with an empty `m_initialRandomMap`** (`[DontSerializeToJsonAttribute]`)!
   - **Correct approach** (see `SoftJsonResyncService.CaptureRandomContainersJson` / `ApplyRandomContainersJson`): call `SaveCurrentState()` on both `s_Saved` and `s_Unsaved`, serialize **both** via `JsonSerializationUtils.PerFieldToJson`, apply via `JsonSerializationUtils.PerFieldApplyTo`, reset `m_currentStateIdentifierContainer = null`, and sync fields `s0..s3` of `UnityEngine.Random.state`.
2. **Combat (`CombatAndShrineSyncController`):**
   - **`SetCombatScenarioPrefix` MUST check `if (isLoad) return true;`** — when loading a combat checkpoint, the scenario is already in the save; deferring it causes a `NullReferenceException` in `GameTypeMgr.OnGameModeEnterStart` and breaks the Guest's scene.
   - Attach `RngBundleCompressed` in the **Prefix** of `EventSkillTargetSelected.Trigger` (BEFORE damage/crit/debuff calculation), broadcast `CombatTurnRngSync` on entry to `START_TURN`, and place the Guest's `BattleTurnOrder` wait barrier on `(cur == BattleState.BEFORE_TURN || cur == BattleState.START_TURN)`.
3. **Stagecoach (`StageCoachVehicleControlBhv`):**
   - DD2 has two `Rigidbody` components: `m_body` (root `StageCoachVehicleControlBhv.transform` — **horses + camera anchor**, **strictly `isKinematic = true`**!) and `m_coachRigidbody` (accessed via lazy getter `vehicle.VehicleRigidbody` — **dynamic wagon behind**, connected by a Joint).
   - **NEVER set `m_body.isKinematic = false`!** `m_body` has no ground support collider — disabling kinematics causes gravity to immediately drop the horses and camera through the floor (~640 m → `Horses are too far away from coach, resetting coach`), halting the stagecoach.
   - `SetInputBlockingControlReason(string)` sets **only the tooltip text** (`m_noInputReasonLocKey`) and does not disable controls. Passenger input is actually blocked via a Postfix patch on `StageCoachVehicleControlBhv.get_IsPlayerInputEnabled` (`__result = false`) + zeroing `m_state.SetSpeed(0f) / SetTurnSpeed(0f)` in `FixedUpdate` Prefix.
   - **Do not return `false` from `FixedUpdate()` on the passenger** (otherwise horse tilt and road-following camera calculations freeze). Let `FixedUpdate()` run, move the kinematic `m_body` (and on teleport/drift `vehicle.VehicleRigidbody`) in `Postfix`, and forward `GetSpeedRatio()` / `GetTurnSpeedRatio()` to `HorseBhv.SetSpeedRatio` / `SetTurnSpdRatio`.
4. **Crossroads (`HeroSelectBhv`):**
   - Besides `SetHeroSelection`, always intercept `SwapActorGuidsAtRosterIndexes` (drag-and-drop), `AddToFirstPossibleSlot`, `ClearRosterIndex`, and `ClearRosterSlotWithActorGuid`, broadcasting a full 4-slot `CrossroadsFullRosterSync` snapshot.
5. **Road Events (`StoryCalculation` / `StoryStateMachine`):**
   - `StoryCalculation.GenerateStoryChoices` has 2 overloads — patch explicitly with `Type.EmptyTypes` (`GenerateStoryChoices()`).
   - Sync the `m_StoryChoices` dictionary (`LibraryStoryChoice.LibraryStoryChoiceInstance.TryGetLibraryElement(id, out def)`) via `StoryChoicesSync` before the Guest leaves `StoryState.START`, so both screens show identical heroes/choices (`Hoverable == true`).
6. **HarmonyX Patches & Recursion:**
   - Always use guard flags (`_applyingRemote`, `_applyingForkDecision`, `_applyingPartyOrder`, `_forcingRoadEvent`, `_bypassScenarioPrefix` in `try / finally`) and `AccessTools.FieldRefAccess<T, F>` for hot fields. Never guess names in `IronCrown.dll` — verify them with `Mono.Cecil`.

### Network Protocol (`PacketProtocol.cs`, `ProtocolVersion = 17`)
- LiteNetLib channels (`ProtocolConstants.TotalChannels = 4`):
  - `0` (`ChannelReliableOrdered`) — gameplay commands, `SessionRules`, `SceneTransition*`, `DomainDigestReport` / `DomainResyncRequest`, `StoryChoicesSync`, `PartyOrderSync`, `HospitalServiceCommand`, `Combat*`, soft JSON resync, `ForceSyncRequest`, `SyncDelayLockState`, `DevCleanReloadNotice`, `DevTriggerEvent`.
  - `1` (`ChannelCoachSequenced`) — stagecoach coordinates/velocity (`CoachTransformStream`, `25 Hz` moving / `5 Hz` parked, drained in `FixedUpdate` via `DrainCoachPackets`).
  - `2` (`ChannelBulkAndPings`) — profile checkpoint archive chunks and `CombatSkillPreview` (visual of the selected combat skill).
  - `3` (`ChannelCursorSequenced`) — partner pointer telemetry (`CursorTelemetry`, `~18 Hz`, separate `Sequenced` channel so it does not drop stagecoach packets).
- All packets (except `HelloHandshake`) automatically carry `SessionEpoch` in `CoopNetworkTransport.SendInternal`.
- When changing packet formats, maintain strict `Write`/`Read` symmetry, bump `ProtocolConstants.ProtocolVersion`, handle the new `PacketType` in `Dd2RadminCoopRuntime.OnPacketReceived`, and add a test in `CoreCoopMechanicsTests.cs`.

---

## 4. Code, Versioning, and Localization Conventions

- **C# properties:** `LangVersion: latest`, `Nullable: disable`, `ImplicitUsings: disable`, `Deterministic: true`.
- **Language:**
  - Type, method, variable, and namespace names plus technical code comments — in **English**.
  - User interface (`CoopUiController`, `PartnerCursorOverlay`), toasts, `PluginSettings` descriptions, key logs — in **Russian**.
  - Documentation files: English versions without suffix (`README.md`, `AGENTS.md`, `patches.md`, `plan.md`); Russian versions with `_ru` suffix (`README_ru.md`, `AGENTS_ru.md`, `patches_ru.md`, `plan_ru.md`).
- **Version synchronization:** when releasing a new version, update the version number synchronously in:
  1. `src/Dd2RadminCoop.Core/Dd2RadminCoop.Core.csproj` (`<Version>`)
  2. `src/Dd2RadminCoop.Plugin/Dd2RadminCoop.Plugin.csproj` (`<Version>`)
  3. `src/Dd2RadminCoop.Runtime/Dd2RadminCoop.Runtime.csproj` (`<Version>`)
  4. `src/Dd2RadminCoop.Plugin/Dd2RadminCoopPlugin.cs` and `src/Dd2RadminCoop.Runtime/Dd2RadminCoopRuntime.cs` (`PluginVersion`)
  5. `README.md`, `README_ru.md`, `patches.md`, and `patches_ru.md`
- **Default config and ports:** `BepInEx\config\com.dd2radmincoop.mod.cfg`, UDP `26952` (game) and UDP `26953` (Radmin `26.x.x.x` auto-discovery). Do not change `PluginGuid` (`com.dd2radmincoop.mod`) or default ports without a strong reason.
