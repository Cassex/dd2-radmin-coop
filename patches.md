# Version History & Roadmap — DD2 Radmin Co-op

Target game version: **Darkest Dungeon II `v2.04.85095`** (Windows x64, Unity Mono, BepInEx 5).

---

## Released Versions & Changes

### `v1.3.3` (protocol `v17`, smooth passenger stagecoach physics & jitter/low-FPS resilience)
- **Adaptive snapshot interpolation (`CoachMotionSmoother`):** added a pure-C# 32-snapshot ring buffer in `Dd2RadminCoop.Core/Domain/CoachMotionSmoother.cs` with an adaptive jitter buffer (`80–280 ms`), cubic Hermite spline position interpolation, shortest-arc quaternion `Slerp`, bounded damped extrapolation (`300 ms`), and an acceleration limiter (`30 m/s²` cruise/catch-up, `45 m/s²` active braking) so the dynamic wagon's `ConfigurableJoint` never receives sawtooth velocity spikes.
- **Compact `CoachTransformPacket` (protocol `v17`):** removed 28 unused `WagonPos`/`WagonRot` bytes per packet and added `SenderTime`, 3D `Velocity`, `SpeedRatio`, and `TurnRatio` (requires both players to update).
- **Low-latency & low-FPS safe transport (`CoopNetworkTransport`):** lowered `UpdateTime` from `15 ms` to `5 ms`, added immediate `_net.TriggerUpdate()` on coach sends, and routed incoming `CoachTransformStream` packets into a zero-allocation `DrainCoachPackets(...)` queue timestamped via `Stopwatch` so `FixedUpdate` catch-up bursts at low FPS keep moving smoothly.
- **Fixed `StagecoachAndRoadSyncController` execution order & wagon teleport:** moved driver telemetry into `FixedUpdate` (`25 Hz` moving / `5 Hz` parked), moved passenger teleport snaps before horse ground raycasts and camera updates, blended `m_body` height with horse terrain elevation on slopes, replaced vanilla `ResetWagon()` (`rb.MovePosition` impulse) with direct impulse-free `TeleportWagonSafely` (teleport threshold `> 18 m`, emergency detached-wagon recovery `> 7.5 m` with `1.5 s` cooldown), and added smooth clock resync after `DelaySyncLock`.
- **Verification:** `0` warnings, `0` errors, **28 / 28** core tests passing (including 7 new `CoachMotionSmootherTests` covering jitter, packet loss, low-FPS `FixedUpdate` bursts, hard stops, quaternion sign flips, teleports, and loopback `DrainCoachPackets`).

---

### `v1.3.2` (protocol `v16`, EN/RU runtime localization with English default)
- **Runtime localization system (`ModLoc`):** added lightweight `EN / RU` localization in `Dd2RadminCoop.Core/Localization/ModLoc.cs` (zero Unity dependencies) with **English (`EN`) as the default language**.
- **In-game toggle & config:** added `[Interface] Language = EN` in `com.dd2radmincoop.mod.cfg` and an instant **`[EN] [RU]`** switcher in the `F8` window (top tab bar and tab 2 settings) that updates the HUD, menu, partner cursor badge, and toasts live.
- **Full coverage:** localized all UI strings, overlays, toasts, and logs across `Core`, `Plugin` (standalone bootstrapper), and `Runtime` while preserving full backwards compatibility with existing config keys and the `v16` network protocol (EN and RU players can play together).
- **Toast filter & tests:** updated `ShouldAlwaysShowToast` to match errors and critical statuses in both languages, and added unit test `ModLoc_DefaultEnglish_SwitchesCleanlyAndParsesCodes`.
- **Verification:** `0` warnings, `0` errors, **21 / 21** core tests passing.

---

### `v1.3.1` (protocol `v16`, full security, netcode & stability audit)
- **Save sandbox & archive hardening:** deferred Guest sandbox deactivation strictly to `MAIN_MENU` under `SuppressDiskSaves`, preserved protection on game exit (`OnApplicationQuit`), atomic `.staging` unpacking with size/chunk/DOS-name limits and `IsSandboxActive` guard.
- **Host trust boundary & netcode:** random non-zero `SessionEpoch`, strict `peer == _partnerPeer` and `IsEpochAccepted` checks, rejection of unauthorized packets with `IsRequestToHost == false` and Host-only packets, authoritative hero ownership checks (Combat, Hospital, Trainer, Crossroads, Loadouts), Host-side Path change cost deduction, unified Altar arbiter keys, `SIO_UDP_CONNRESET` handling, and limits in `RadminLanDiscovery`.
- **Combat, Road, Inn, Altar & UI:** fixed enemy AI softlock under `IsDelaySyncLockActive`, preserved Host turn cache on combat reconnect, wave key collision protection and Shrine reconnect (`SyncShrineContext`), `Finalizer` for `SpawnActorBarkMethod` and Crossroads roster mutations, Cancel button on the chapter signature overlay, `Embark` blocked while waiting for the Guest to load, HUD locked under `DelaySyncLock`, auto-retry on save archive build failures, excluded `UnityEngine.Random` from `ComputeRngHash`.
- **Hot-Reload & code quality:** `ConcurrentDictionary` and atomic `hotreload.stamp`, reentrancy depth counters, texture/resource cleanup (`DisposeResources`), IMGUI mutations moved to `TickUi()`, explicit key mapping in `CoopInput`.
- **Verification:** `0` errors, `0` code warnings, **20 / 20** core tests passing.

---

### `v1.3.0` (protocol `v16`, v2 architecture: async tabs, `SessionEpoch`, `DomainSyncService`, `CombatSkillPreview`)
- **Async tabs & legacy v1 cleanup (`−2,072` lines vs `v1.2.13`):**
  - Completely removed `WindowTabSyncController`, `TabSyncCoordinator`, `PingOverlayManager`, `SpendApprovalQueue`, dead `FullSyncMode` / "Ready" button branches, and obsolete DTOs (`PingMarker`, `TabSwitch*`, `HostScreenStateSync`, `SpendApproval*`, `VoteOpened`, `VoteStateUpdated`).
  - `SessionRules.Normalize()` strictly enforces v2 rules: tabs are always independent, purchases/upgrades/intersections/global transitions are available to both players ("first wins" via `FirstWinsArbiter`).
  - The always-on partner cursor (`PartnerCursorOverlay`) takes over the entire live pointer role.
- **Reliable reconnect & self-healing:**
  - `SessionEpoch` in `HelloHandshake` and all network packets (stale packets are dropped automatically; Guest waits for `epoch != 0`).
  - Stale-peer replacement on fast reconnect instead of "Room is already full" + unified `ResetForNewSession()`.
  - `DomainStateDigest` + `DomainSyncService`: FNV-1a hash verification across 5 domains (`RngState`, `PartyState`, `EconomyAndInventory`, `MapAndRoadState`, `CombatState`) with automatic catch-up.
  - `TransitionCoordinator` + `SceneTransitionController` for global scene transitions.
- **Road stops, Inn, Altar & Combat (`2+2`):**
  - Auto-entry for the Guest into a loot/dialog road stop on reconnect when the Host is already inside (`TryTriggerEnterNodeInteractNow()`).
  - Syncing the *outcome* instead of the modal click: `CommonUiBhv.HideLoot()` fallback for `LootConfirmYes` and `EmbarkUiBhv.OnEmbark()` for `InnEmbarkConfirm`.
  - Authoritative `HERO_UPGRADE_POINTS` debounce (`0.15 s`) on the Host for mastery points.
  - Refresh of the open Altar "Recollection / Unlock" screen (`RefreshAltarUnlockedItemsUi()`).
  - `CombatSkillPreview` + `EventSkillSelectionChanged.Trigger(..., false, false)`: the owner's selected skill is visible to both players, partner skills are locked for non-owners, and with `AFK` enabled previews work for both players.
  - Short *"Waiting for partner to load into combat..."* overlay on the Host during entry (`MAIN_MENU -> COMBAT`) and mid-combat reconnect (`18 s` timeout, cancel button).
  - Tab "3. Developer" (`F8`) is accessible to the Guest again for manual `HotReload`.
- **Verification:** `0` warnings, `0` errors, **14 / 14** core tests passing, verified 22-minute run in 2 windows (`32 / 32 [MATCH]`, 2 combats, 3 reconnects, Inn, Altar).

---

### `v1.2.13` ("Show Log Toasts" checkbox in `F8` with toast filtering)
- **Local "Show Log Toasts" setting (`PluginSettings.ShowLogToasts`, `CoopUiController`):**
  - Added a checkbox in `F8` tab 2 (Local UI Settings) to show/hide routine log toasts, **disabled** by default (`Интерфейс` → `ОтображатьЛоги`).
  - When disabled, routine popup notifications are hidden (candle spending, purchases, tab/menu switches, sync/checkpoints, ForceSync, Hot Reload, cosmetics, presets, etc.). Unchecking immediately clears currently open routine toasts.
  - Errors/failures/version mismatches/disconnects/timeouts and critical gameplay statuses (Confession chapter signature, `AFK`, wheel handoff, hero request, end-run confirmation) are always displayed.

---

### `v1.2.12` (protocol `v11`, "Syncing with Companion" input lock on delay or desync)
- **Automatic input lock for both players (`PacketProtocol`, `CoopNetworkTransport`, `Dd2RadminCoopRuntime`, `CoopUiController`, `StagecoachAndRoadSyncController`):**
  - Added `SyncDelayLockState` packet (protocol `v11`) and `SecondsSinceLastPartnerSignal` metric in `CoopNetworkTransport`.
  - On prolonged network delay (ping ≥ 600 ms for > 2 s), missing partner response (≥ 3.5 s), or mode/scene desync, both players see a dimmed **"Syncing with Companion" ("Синхронизация с компаньоном")** overlay with the reason, and mouse/keyboard input (including stagecoach driving) is blocked.
  - Added a **Cancel Wait** button that clears the lock for both players simultaneously (with a 12 s cooldown).
  - Added the toggle **Lock input on delay or desync** (`PluginSettings.LockInputOnDelayOrDesync`) in `F8` tab 2.
- **Tests:** added round-trip test `ProtocolV11_SyncDelayLockPacket_RoundTrip` (12/12 core tests).

---

### `v1.2.11` (HUD & `F8` layout reorganization, chapter signature text tweak)
- **Live controls moved to the mini-HUD (`CoopUiController`):**
  - Added **⇄ Wheel (F7)** and **AFK** buttons (with yellow active-AFK highlight) to the mini-HUD.
  - Removed the duplicate Wheel (F7) button from the `DRIVING` status line.
  - Added `myAfk` and `isDriver` tracking to the HUD cache for instant updates.
- **Sync and Reload moved to `F8` (`CoopUiController`):**
  - Renamed tab `2` to **2. Heroes, Rules & Sync**.
  - Moved **⟳ Sync** and **⟳ Reload** buttons into `F8` with short descriptions of what each button does and when to use it.
- **Confession chapter signature text (`AltarAndCrossroadsSyncController`):**
  - Refined the toast and banner phrasing for signing the chapter.

---

### `v1.2.10` (protocol `v10`, Host screen auto-catchup on connect, Hospital fix & vector cursor)
- **Host screen auto-catchup `HostScreenStateSync` (`PacketProtocol`, `WindowTabSyncController`, `Dd2RadminCoopRuntime`, protocol `v10`):**
  - Added a unified snapshot of the Host's current screen (`HostScreenStatePacket`) and step-by-step async catch-up on the Guest after `SaveTransferLoadedAck`, `ForceSync`, and hot-reload reconnect (`BroadcastHostSceneCatchupToGuest`).
  - **Road (`DRIVING`):** auto-entry into active nodes (`Hospital`, `DrivingStore`, `Story`, `Loot`, `BossSelect`) with the exact Hospital tab and hero selected, plus fallback restart for stuck `TileNodeBhv` and direct opening of loot/Confession selection windows.
  - **Altar / Crossroads / Inn / Combat:** syncs open `SubScreenCollectionBhv` tab, Crossroads preview hero and panels, Trainer hero and Path panel, open character sheet (+ section and skill loadout window), Inventory, Stagecoach, and active post-combat loot window.
  - **Fixed connect & Watchdog weak spots:** checkpoints are queued even if the Guest connects during Host `LOADING`/`UNDETERMINED`; added safeguard against Guest getting stuck in `MAIN_MENU` (> 8 s).
- **Fixed `Triggered` deadlock in Guest sandbox `map.json` (`ProfileCheckpointCoordinator`):**
  - When unpacking a `DRIVING` checkpoint in the Guest sandbox, all `"Triggered"` entries in `RowData.nodeTrig` are reset to `"None"` (Host saves untouched) so DD2 properly activates the current road node on the Guest.
- **Fixed Hospital init & tab sync (`WindowTabSyncController`):**
  - Allowed skipping auto-init `PartyBrowserBhv.OnBrowse` calls in `PartyBrowsePrefix` while a sync barrier is active, and added target-screen readiness checks in `HospitalHero`/`TrainerHero` handlers (eliminated placeholders `actor_hp_value`, `minor_heal_amt`, `full_heal_cost` and wrong portraits).
  - Added `SuppressNestedHookPrefix` on `HospitalScreenBhv.InitUI` and intercepted clicks on Hospital tabs (`OnHealingOpen`, `OnQuirksOpen`, `OnStoreOpen` → `TabSwitchScope.HospitalSubTab`).
- **Vector partner cursor (`PartnerCursorOverlay`):**
  - Replaced ASCII-art cursor with a `32×32` `4×4`-supersampled vector arrow (`SignedDistanceToPolygon`), rendered 1:1 with `FilterMode.Point` and a thin light outer rim for clear visibility on dark backgrounds.
- **Tests:** added round-trip test `ProtocolV10_HostScreenStateStoryCombatRngActionAndDevPackets_RoundTrip` (11/11 core tests).

---

### `v1.2.9` (protocol `v9`, free mode without tab mirroring, loadouts, loot, barks, coach skins & Collect Hope dialog)
- **Free mode (`FullSyncMode = false`) & simplified settings (`SessionRules`, `CoopUiController`, `WindowTabSyncController`):**
  - Merged `SyncInnAndCrossroadsTabs` into `FullSyncMode`; removed the legacy barrier/Ready button (`ShouldShowReadyBarrier() == false`).
  - In free mode, both players independently navigate any Altar, Crossroads, and Inn tabs, buy items, heal, upgrade skills, make choices, and embark (`CanTriggerKeyDecision` and `CanTriggerEmbark` open to both).
  - Added headless sync (applying directly to the data model when the partner has a different tab open) for Altar purchases (`ApplyRemoteAltarItemPurchaseHeadless`), Store (`ApplyRemoteStoreBuyHeadless`), Hospital (`ExecuteHospitalServiceHeadless`), and Trainer commits (`ApplyRemoteTrainerCommit`).
  - In full sync mode, added skill loadout window sync (`ToggleSkillLoadoutScreen` / `CloseSkillLoadoutScreen`), deferred window closing under active barrier (`FlushDeferredCloseIfReady`), Crossroads preview hero sync (`CrossroadsSelectPreviewHero`), and proper Path panel auto-close handling.
- **Hero & party loadout sync (`AltarAndCrossroadsSyncController`, protocol `v9`):**
  - Added Host-authoritative sync of saved skill loadouts (`ActorLoadout`) and party loadouts (`PartyLoadout`) persisted to the Host profile (`loadout_<profile>.json`): create, delete, rename, and apply (`SyncLoadoutsSnapshot`, `LoadoutMutationRequest`), plus explicit roster visual slot clearing on hero removal (`ClearRosterSlotWithVisual`).
- **Partner gear protection, coach skins & inventory fixes (`InnAndEconomySyncController`, `SoftJsonResyncService`):**
  - Partner-equipped trinkets, combat items, and cosmetics are protected from accidental edits (respecting `AFK`), while shared pack, Inn food/items, stagecoach, Store, Hospital, and hero reordering remain available to both.
  - Added stagecoach skin sync (`SelectNextStageCoachSkin` / `SelectPreviousStageCoachSkin` → `ApplyStageCoachSkinById`) and stagecoach rename sync (`SetStageCoachName`).
  - Fixed corruption of locked stagecoach upgrade slots and combat slots during soft resync (excluded `MarkForRepopulate` on `InventoryItemContainerStageCoachUpgradeBhv` and `CombatInventoryItemContainerBhv`), added overfill (`CheckOverfill`) and slot count (`InventorySlotCountBhv`) updates, and broadcast the final authoritative snapshot when merging a `peer-gear` patch on the Host.
- **Collect Hope confirmation & loot sync (`InnAndEconomySyncController`):**
  - Added a mutual confirmation dialog for the Inn's Collect Hope button (`SubScreenInnEndRunBhv.OnEndRun` + `DrawCollectHopeDialogOnGui`) — ending the run requires both players' agreement.
  - Added Host-authoritative sync of dropped loot (`CommonUiBhv.ShowLoot` → `ApplyRemoteLootWindow`) and RNG/inventory alignment before entering road nodes.
- **Road bark & narration panel sync (`StagecoachAndRoadSyncController`, `PacketType.RoadBarkSync`, protocol `v9`):**
  - Added `RoadBarkSync` for Host-authoritative syncing of hero road barks and exact banter text variants (`Localization.NextRandomStringsIndex`), suppressing desynced local barks on the Guest.
  - Added road narration panel sync (`TriggerNarrationPanelBhv.Execute`).
- **Combat auto-self skills (`CombatAndShrineSyncController`):**
  - Intercepted `ActorInstance.SetSelectedSkill` for skills with `m_IsAutoSelectSelfTarget` (e.g. `pass_heal`) with owner checks and removal of redundant `EventSelectActor.Trigger` on the remote side.
- **Tests:** updated `SessionRules_FullSyncMode_RoundTripAndPermissions` and `ProtocolV9_StoryChoicesCombatRngActionSyncAndDevPackets_RoundTrip` (11/11 core tests).

---

### `v1.2.8` (protocol `v8`, gothic cursor, Radiant Flame/Stygian options, dual chapter signature, character sheet tabs & full Crossroads audit)
- **Darkest Dungeon II-styled partner cursor (`PartnerCursorOverlay`, protocol `v8`):**
  - Redrew the procedural `32×32` forged gothic arrow with ink outline, shadow, faceted bevel, guard, and gem (aged brass for Host, ghostly steel for Guest) and a dark parchment badge with double border and rivets.
  - Added window focus tracking (`Application.isFocused`) to `CursorTelemetryPacket.IsWindowFocused`: when the partner alt-tabs out, `[unfocused]` is shown next to their cursor.
  - Added context badges for Girth/Flame options, Path, and Party Loadouts.
- **Flexible Inn, Crossroads & character sheet tab sync (`WindowTabSyncController`, `CoopUiController`, `SessionRules`):**
  - Added the `SyncInnAndCrossroadsTabs` toggle in `F8` tab 2 (enabled by default).
  - In full sync mode, synced all 5 character sheet sections (`CharacterSheetTabBhv.HandleButtonClick` and `CharacterSheetUiBhv.MoveToTab`: Skills, Relationships, Quirks, Memories, Cosmetics), plus Crossroads Path and Party Loadout panels (`TogglePathSelectionPanel` / `TogglePartyLoadoutPanel`). On the road (`DRIVING`), windows remain local.
- **Altar Options tab sync (`AltarAndCrossroadsSyncController`):**
  - Intercepted `OptionsItemBhv.OnOptionsToggle` for all 6 modifiers in `OptionsValue.OptionGroup.ALTAR`, plus automatic full-snapshot broadcast from the Host when entering the Altar, opening the tab, loading a checkpoint, or forcing sync.
- **Dual-signature Confession chapter selection (`BossSelectWidgetBhv`):**
  - Chapter selection (`OnBossSelect`) is synced between players.
  - When the first player signs (`OnConfirm`), their input is locked by a **"Waiting for companion's signature"** overlay naming the chosen chapter; the second player sees the highlighted chapter and a banner prompt. Once signed by both, both synchronously play the signature animation and embark.
- **Full Crossroads & hero Path change audit/fixes (`AltarAndCrossroadsSyncController`, `InnAndEconomySyncController`):**
  - Fixed hero Path switching at the Crossroads (`HeroSelectBhv.SetSelectedActorPath`, applied strictly by `ActorGuid` with UI and rank pips refresh) and open character sheet refresh when changing Path at the Inn Trainer.
  - Fixed random name roll (`HeroSelectBhv.RollNewActorName`), name input (`m_textInput`), **hero skin (`ActorSkinId`)** sync along with palettes and weapons, hero reset button (`LibraryActors.ResetActor`), and full state sync when loading hero/party loadouts (`CrossroadsSyncHeroState`: path, 5 skills, name, cosmetics).
  - Removed false locking of skill/loadout editing at the Crossroads for heroes not yet placed in the 4 party slots.
- **UI & docs cleanup:** removed all outdated references to RMB pings.

---

### `v1.2.7` (protocol `v7`, fix for stagecoach wheels & armor desync)
- **Eliminated double deduction of wheels and armor on the Guest (`InnAndEconomySyncController`, `StagecoachAndRoadSyncController`):**
  - Increased the `runvalues-*` patch send debounce in `RunValuesSetValuePostfix` from `0.15 s` to `0.55 s` so the Guest's `RoadEventBhv.RunInteractionSequence` coroutine finishes before the authoritative `SetValue` arrives; blocked spurious broadcasts during scene transitions (`GameModeMgr.IsChangingState()`).
  - Blocked `RoadEventBhv.OnTriggerEnter` on the passenger (except intersections) so the passenger's physical stagecoach doesn't increment `m_collisionCount` or self-trigger obstacles.
  - Added `GetTriggerState() == TriggerState.None` filter and `<= 30 m` distance limit in `OnRoadEventPacketReceived` for all road events (not just intersections).
- **Fixed max recalculation & UI display for wheels and armor (`SoftJsonResyncService`):**
  - After `StageCoach.LoadFromJson`, `RunValues.UpdateCachedRunStatMinMaxValues()` is called before applying `runValues` so stagecoach items giving `+1` max wheels/armor aren't clamped to a stale maximum; keys now use `RunValueType.GetName()`.
  - Fixed the `StageCoachUiStatsBhv.UpdateStats(bool)` call (passes `false` instead of `null`, which previously failed silently and left wheel/armor pips stale).

---

### `v1.2.6` (protocol `v7`, enhanced "⟳ Sync" and "⟳ Reload" buttons)
- **Enhanced "⟳ Sync" button (soft resync without loading):**
  - Force-releases stuck tab barriers (`WindowTabSyncController.ForceUnstickAndReleaseBarrier`) and Guest combat wait timers (`CombatAndShrineSyncController.ClearStuckWaitBarriers`) when clicked by either player.
  - Forces party order sync (`PartyOrderSync`) and instant stagecoach hard-snap (`ForceCoachSyncAndSnap`: immediate coordinate send from driver, phantom velocity zeroing, and exact `m_body` + `ResetWagon()` snap on passenger).
  - Collects **all active** `RunValues` from `RunValues.m_Values` (instead of 6 hardcoded keys) and expands open UI refreshes after applying the patch: Hospital (`HospitalScreenBhv`), Store (`StoreUiBhv`), and combat HUD (`BattleInfoUiBhv.RefreshActorInfos` / `QueryTurnOrder` / `RefreshTurnOrderPortraits`).
- **Enhanced "⟳ Reload" button (fast Guest reload with full safeguards):**
  - Force-resets stuck transfer states (`RequestHostCheckpointTransfer(..., force: true)`), tab barriers, arbiter, and queues before sending a fresh Host save.
  - Reliable Guest return to main menu via `CleanSaveReloadController.ExitToMainMenuWithoutSavingStatic` (closes `StoryBhv`, clears `ScreenStackBhv`, stops `NarrationMgr`, `MapMgrBhv.ClearGame()`) — open modals, loot, and dialogs no longer block the transition.
  - Added protective timeouts (20 s for Host save prep, 28 s for Guest checkpoint load) and full auto-catchup after `SaveTransferLoadedAck` (releases tab barrier, `SessionRules`, `2 + 2` ownership, `PartyOrderSync`, soft JSON patch, and current scene context including coach snap).

---

### `v1.2.5` (protocol `v7`, combat desync fixes, enemy AI sync & multi-wave fights)
- **Exact `BattleStateMachine` barriers BEFORE `SetState(...)` (`CombatAndShrineSyncController`):**
  - In Guest `BsmUpdatePrefix`, barriers now check `m_NextStateQueue.Peek()` before calling `SetState` / `OnEnterState` / `EventBattleStateChanged.Trigger`:
    - Before `BEFORE_TURN` (start of a new round), the Guest waits for `CombatTurnOrderSync` for `round + 1` so Host `BattleTurnOrder` and RNG apply before `EventBattleStartRound.Trigger`.
    - Before `START_TURN`, the Guest applies Host `CombatTurnRngSync` before start-of-turn DoT, quirk, token, trinket, and buff ticks.
- **Authoritative sync of every combat action (`PacketType.CombatActionSync`, protocol `v7`):**
  - Before `IN_TURN_CALCULATE` (`PreCalculate`), the Host sends the exact `SkillId`, `TargetGuid`, `NextActorGuid`, turn action index (supporting free actions / Combat Items), and a `RandomContainer` + `UnityEngine.Random.state` snapshot. If local enemy AI on the Guest picked a different skill or target, it is forced to match the Host.
  - Before `IN_TURN_PERFORM` (`PrePerform`), the Host sends the final RNG snapshot and `NextActorGuid` right before `ApplySkillStartEffects()` and `FinalizeResults()` — damage, crits, dodges, resists, tokens, and summons match 1:1.
  - Added protection against enemy AI stalling on the Guest in `IN_TURN_SELECT` (> 0.35 s wait when `PreCalculate` has already arrived).
- **Reliable Lair wave detector (`CombatAndShrineSyncController`):**
  - Wave changes are now detected by round reset or complete enemy roster replacement (0 overlapping GUIDs) instead of `min(enemyGuid)`, eliminating false resets when individual enemies/corpses die.
  - On an actual wave change, `_lastAppliedTurnOrderRound` is properly reset (keeping already-arrived packets for the new wave), and the combat digest tag is now a stable `combat-w{waveIndex}-r{round}-t{turn}`.
- **Tests:** updated `ProtocolV7_StoryChoicesCombatRngActionSyncAndDevPackets_RoundTrip` (11/11 core tests).

---

### `v1.2.4` (protocol `v6`, reworked 2 + 2 hero ownership by `ActorGuid`)
- **Authoritative strict 2 + 2 hero assignment by `ActorGuid` (`HeroOwnershipRegistry`, `Dd2RadminCoopRuntime`):**
  - Replaced slot-number binding with `ReconcileWithParty`: ownership stays attached to the specific hero across any rank swaps, checkpoint transfers, and reloads.
  - When a hero dies and a replacement arrives at the Inn, the new hero is automatically assigned to whichever player is down to 1 hero (restoring 2 + 2 balance).
  - Added strict 2 + 2 validation (`TrySetGuestHeroes`), quick pair swap (`TrySwapAllOwners`), and config persistence (`НазначениеГероев`) across restarts.
- **Hero selector panel with portraits in `F8` (`HeroPortraitCache`, `CoopUiController`):**
  - Tab **2. Heroes, Rules & AFK** shows the current party heroes (Crossroads, road, Inn, combat) with avatars from `ResourceDatabaseActors`, localized class name, hero name, and rank.
  - **Host:** reassign any heroes between Host and Guest (with a draft state applied instantly when exactly 2 heroes are selected for the Guest) + **⇄ Swap Pairs** button.
  - **Guest:** view current assignment and click **Request Hero** to notify the Host.
  - Removed old slot presets and slot numbers from the HUD.
- **Free Crossroads routed through the Host (`AltarAndCrossroadsSyncController`):**
  - Removed rigid Crossroads slot locks: heroes can be freely added, removed, randomized (`OnRandomCompositionButton`), loaded from presets (`SetPartyLoadout`), and reordered. All Guest mutations go authoritatively through the Host.
  - Removed `AssignFromPartyOrder` calls in `ProfileCheckpointCoordinator`, `CombatAndShrineSyncController`, and `InnAndEconomySyncController` that previously overwrote `ActorGuid` bindings.
- **Tests:** added unit test `HeroOwnershipRegistry_StrictTwoPlusTwo_SurvivesReorderingDeathsAndReplacements` (11/11 core tests).

---

### `v1.2.3` (protocol `v6`, major campaign, combat, Inn & HUD sync fix pack)
Comprehensive desync fixes following a full Expedition run to the Mountain boss and paired Host/Guest log analysis:

- **Combat, multi-wave Lair & RNG protection (`CombatAndShrineSyncController`, `SoftJsonResyncService`):**
  - Added enemy wave signature to combat digest tags (`combat-e{enemySig}-r{round}-t{turn}`), eliminating false digest hits from prior fights/waves; wave changes reset `_lastAppliedTurnOrderRound` while preserving queued packets for the new wave.
  - Combat soft patches (`combat-*`) no longer overwrite `RandomContainer` outside `BattleState.IN_TURN_SELECT` (fixed enemy AI skill selection drift entering `START_TURN`).
  - Fixed turn order bar refresh (`BattleInfoUiBhv.QueryTurnOrder` + `RefreshTurnOrderPortraits`) and inventory hash (`ItemInstance.GetItemDefinition()?.m_id` and `GetQty()` — cleared startup HarmonyX warnings).
- **Inn food & Max HP growth bug fix (`SoftJsonResyncService`, `InnAndEconomySyncController`):**
  - Fixed duplicated stagecoach/trinket/memory equipment stats on repeated `LoadFromJson` (cleared `m_DataContainer` before `PostLoadFromJson` and preserved `m_Hp`/`m_PreviousHpMax` after `RefreshStats()`, added `BuffContainer` to digest).
  - Added authoritative sync of Inn rest/food items (`RestWidgetBhv.LockStagedItem`) with pre-RNG from the Host.
- **Skills, Trainer, Paths & hero ownership (`AltarAndCrossroadsSyncController`, `InnAndEconomySyncController`):**
  - Blocked modifying skills, loadouts, Paths, and upgrades on partner heroes across all modes; fixed bidirectional Guest→Host skill equip sync and button UI updates.
  - Synced mastery point spending (`UpgradeSkillButton.UpgradeSkill`), Reset button (`InnUpgradeSkillsBhv.OnResetPressed`), and Path changes (`PurchasePathChange`).
- **Relationships, wheel/armor durability, names & cosmetics (`InnAndEconomySyncController`, `SoftJsonResyncService`):**
  - Added `AffinityManager` sync, `pre-embark-sync` before leaving the Inn, and relationship button sync (`EmbarkRelationshipBtnBhv.OnRelationshipButtonPressed`).
  - Fixed `TrackedRunValueKeys` (`stage_coach_wheels`, `stage_coach_armor`, `hero_upgrade_points`, `torch`, `doom`, `escalation`) and added wheel/armor repair sync (`RunValueTransactionButtonBhv.OnClick`) plus `RunValues.SetValue` tracking.
  - Added hero rename (`EventHeroNameChanged`), stagecoach rename (`StageCoachConfigUiBhv.OnEditNameComplete`), and hero cosmetics (palettes and weapon kits via `EventActorChangedCosmetics`) sync.
- **Mountain boss victory, candle tally & road intersections (`InnAndEconomySyncController`, `StagecoachAndRoadSyncController`):**
  - Synced the Continue button after defeating the Mountain boss and during candle tallying (`GameOverScreenWidgetBhv`, `DoomResetScreenWidgetBhv`, `TorchCompletionWidgetBhv`), skipping the ending cinematic (`VideoPlayerControllerBhv.OnEndCinematic`), and abandoning a run (`AbandonRun`).
  - Fixed road intersection sync (`TriggerIntersectionBhv`, queuing choices until icons spawn, and active-intersection catchup).
- **Tab barrier & UI (`WindowTabSyncController`, `CoopUiController`, `PluginSettings`):**
  - Eliminated false `TAB_DROP_BARRIER` events on auto-selecting the first hero when opening an Inn screen and on auto-closing windows during embark (`InnEmbarkConfirm`).
  - Completely hid and locked the Developer tab for the Guest.
  - Made the mini-HUD draggable and collapsible with saved position/state (`HudCollapsed`, `HudPosX`, `HudPosY`).

---

### `v1.2.2` (protocol `v6`, major FPS, memory & micro-freeze optimization)
Deep performance optimization of runtime, networking core, and IMGUI interface (no protocol or gameplay logic changes):

- **Eliminated continuous full-scene scans (`FindObjectOfType`):**
  - In `PartnerCursorOverlay.DetectLocalUiContext()`, `CharacterSheet`, `Inventory`, and `StageCoach` are now read in `O(1)` via `CommonUiBhv.Instance`; remaining screens are reference-cached with a retry cooldown (instead of 11–13 `FindObjectOfType` calls every 160 ms); partner badge text is cached.
  - Cached `StageCoachVehicleControlBhv` and `DrivingSimulationBhv` in `StagecoachAndRoadSyncController.Tick()` (removed 2 per-frame `FindObjectOfType` calls in the heaviest 3D road scene).
  - Cached `Type`, `MethodInfo`, and `StoryBhv` instance in `InnAndEconomySyncController.IsStoryCurrentlyRunning()`, throttled to 4 Hz in `Tick()` (eliminated per-frame `AppDomain` assembly scanning during road events).
- **Reworked corner HUD (`CoopUiController.DrawHudCorner`):** removed `GUILayout` from the always-visible HUD (switched to fixed `GUI.Box`/`GUI.Label`/`GUI.Button`), added string caching (≤ 4 Hz or on state change), and skipped unused `OnGUI` events.
- **Eliminated periodic Win32 micro-freezes & redundant polling:**
  - Radmin IP refresh (`NetworkInterface.GetAllNetworkInterfaces()`) now runs only while the connection tab in `F8` is open, and broadcast addresses in `RadminLanDiscovery` are cached for 25 s.
  - Disabled `RadminLanDiscovery.Poll()` during an active session (`IsPartnerConnected`) and stopped allocating `_rooms.ToArray()` every frame.
- **Reduced GC pressure & reflection overhead:**
  - `CoopNetworkTransport` reuses `NetDataWriter`/`NetDataReader` buffers and queues structs instead of per-packet delegate closures (~38 pkt/s); `OnNetworkLatencyUpdate` updates `volatile int` directly.
  - Added `KeyCode → Key` cache in `CoopInput.WasKeyPressedThisFrame()` (removed per-frame `ToString()` + `Enum.TryParse`).
  - Cached `FieldRefAccess`, `MethodInfo`, and `FieldInfo` in `SoftJsonResyncService`; removed per-frame `round:turn` string keys in `CombatAndShrineSyncController`.
  - Verbose `CoopDiagLog` diagnostics (re-serializing RNG, per-field JSON diffs, disk `AutoFlush`) are now active **only when Developer Mode is enabled** in `F8` (zero overhead during normal play).
  - Optimized `HotReloadLoader.ReadCurrentStampSignature()` (checks mtime before re-reading the file).
- **Fixed memory & resource leaks:** removed an unused unsubscribed `EventManager.AddListener<EventIntersectionCalculatedChoices>` in `StagecoachAndRoadSyncController`; added `Texture2D` cleanup in `PartnerCursorOverlay.DisposeResources()` and `WindowTabSyncController.DisposeResources()` on Hot Reload / exit.

---

### `v1.2.1` (protocol `v4`, 2-window testing fix release)
Critical fixes for combat sync, road events, Crossroads, save loading, and stagecoach physics:

- **Infinite loading screen protection (`LoadingSafetyPatch`):** intercepted `DoomMeterWidgetBhv.Init / UpdateMaxDoomObjects` to fix the vanilla `float.MaxValue → int.MinValue` overflow when loading saves from `ValleyIntro` (where `doom_manager.json` is missing); moved `SaveTransferLoadedAck` sending until the Guest scene actually finishes loading.
- **Bit-exact combat RNG sync:** fixed `RandomContainer` serialization — now calls `SaveCurrentState()` and syncs **both** containers (`s_Saved` and `s_Unsaved` via `PerFieldToJson`/`PerFieldApplyTo` without wiping `m_randomMap`) plus `UnityEngine.Random.state`. Every `CombatCommandPacket` carries pre-skill RNG; `CombatTurnRngSync` is sent before each enemy turn; the `BattleTurnOrder` barrier fires on `BEFORE_TURN || START_TURN`.
- **Crossroads (`HeroSelectBhv`):** intercepted `SwapActorGuidsAtRosterIndexes`, `AddToFirstPossibleSlot`, `ClearRosterIndex`, and `ClearRosterSlotWithActorGuid` — blocked moving/removing in partner slots and added the full 4-slot `CrossroadsFullRosterSync` snapshot.
- **Road events / Assistance encounters (`StoryChoicesSync`):** Host broadcasts the exact `StoryCalculation.m_StoryChoices` dictionary + RNG; Guest waits for it in `StoryState.START` before opening the choice UI; choices are matched by `ActorGuid` with a pending queue.
- **Stagecoach (`StageCoachVehicleControlBhv`):** preserved kinematic mode on root `m_body` (fixed horses/camera falling through the ground and driver getting stuck), blocked passenger input via `get_IsPlayerInputEnabled` + zeroing `m_state` speed, and kept `FixedUpdate()` active while syncing `m_body`, `VehicleRigidbody`, and horse animations (`HorseBhv.SetSpeedRatio` / `SetTurnSpdRatio`) in `Postfix`.
- **HUD force-sync & safe combat resync:** added **⟳ Sync** and **⟳ Save Resync** buttons directly in the HUD (Host and Guest), fixed `SetCombatScenarioPrefix` (`if (isLoad) return true;`, eliminated crash loading combat checkpoints), added `ReturnToMainMenu` throttling and `StoryBhv.EndStory()` closing.
- **Cursor & local test:** fixed `AcademicViewUiBhv.IsActive` detection (removed stuck `[Inspect]` badge in combat); added [tools/launch_local_test.ps1](tools/launch_local_test.ps1) for running 2 DD2 windows side-by-side on one PC.

---

### `v1.2.0` (protocol `v3`, commit `3b60173`)
Major UI sync, cursor tracking, and pause suppression update:

- **Full Sync Mode (`FullSyncMode`, on by default, toggled by Host in `F8`):**
  - Bidirectional sync of Altar of Hope and Inn tabs (`SubScreenCollectionBhv`, `StoreUiBhv`, `HospitalScreenBhv`, `InnUpgradeSkillsBhv`), Hospital subtabs, and hero browsing (`PartyBrowserBhv.OnBrowse`) via load barrier (`TabSyncCoordinator`: `tabSeq` + partner ACK, Host wins ties, `3.0 s` safety timeout).
  - Replaced popup voting and mandatory Ready buttons with instant background `first wins` arbitration via the Host (`FirstWinsArbiter`): both players buy items, heal at the Hospital, decide events/lairs/intersections, and click Embark.
  - **When `FullSyncMode` is disabled in `F8`:** tabs become independent (no load barrier), key decisions and `Embark` revert to the Host, while purchases and intersection routing remain open to both (`first wins`).
  - On the road (`DRIVING`), local windows (Map `M`, Hero `C`, Inventory `I`, Stagecoach `Q`) are **not mirrored**, while all data mutations sync.
- **Partner cursor tracking (`PartnerCursorOverlay`):**
  - Dedicated 4th UDP channel `ChannelCursorSequenced` (`~18 Hz`), coordinate normalization across resolutions (`2560×1440` ↔ `1920×1080`), procedural arrow with player name and open-tab badge.
  - Remains semi-transparent with an open-tab icon over local road windows (`M`/`C`/`I`/`Q`) and menus (`Esc`/`F8`); local visibility toggle in `F8`.
- **Disabled `Esc` pause (`PauseSuppressionPatch`):**
  - Intercepts `GameSpeedMgr.SetPauseActive(bool)` — the `Esc` menu no longer freezes time, stagecoach, or combat in co-op.
- **Free hero reordering, Hospital & gear:**
  - On the road (`DRIVING`) and in the Inn, either player can reorder heroes (`HeroRibbonContainerBhv` → `PartyOrderSync`); combat control stays strictly `2 + 2`.
  - Added sync for all Hospital services (`HospitalScreenBhv`: minor/full heal, disease cure, quirk lock/remove) and bidirectional Guest gear sync (`BroadcastPeerGearPatch`).

---

### `v1.1.0` (protocol `v2`, commit `db135f6`)
Major fix pack following the first live Radmin VPN test:

- **Combat & RNG:** added authoritative sync for enemy compositions (`CombatScenarioSync` via `GameTypeMgr.SetCombatScenario`) and turn order (`CombatTurnOrderSync` via `BattleTurnOrder.RollTurnOrder`); fixed `DeterministicRngPatch` (`identifierContainer.GetIdentifier()` + `ForceSetNextActorGuid`).
- **Stagecoach & wheel `F7`:** reworked `StageCoachVehicleControlBhv.FixedUpdate` interception and wheel handoff via `SessionRules.DriverPeerId`.
- **Altar of Hope & auto-catchup:** added Altar exit sync (`AltarOfHopeUiBhv.OnEmbark` / `ExitAltar` → `AltarConfirmEmbark`) and a 5-second Watchdog (`ModeAndSceneStatus`) that automatically sends a checkpoint if the Guest gets stuck on the previous scene.
- **UI & Input (commits `50f8206`, `b070647`):** migrated to `Unity.InputSystem` (`CoopInput`), guarded against `BepInEx_Manager` destruction via `ReferenceEquals(CorePlugin, null)`, opaque `IMGUI` backgrounds.

---

### `v1.0.0` (protocol `v1`, commit `d91cf7b`)
First complete from-scratch implementation of **DD2 Radmin Co-op** (full replacement for legacy `Dd2Coop 0.1.0` from Nexus #286):

- Pure `Dd2RadminCoop.Core` (`netstandard2.1`, vendored `LiteNetLib`, `xUnit` tests with UDP loopback and lag/loss simulation).
- Radmin VPN subnet auto-discovery (`26.x.x.x`, UDP `26953`) and manual IP connect (UDP `26952`).
- Isolated Guest save sandbox (`SaveSandboxPatch`) with automatic personal profile restoration.
- Shared Altar of Hope, Crossroads (`2 + 2` heroes by `ActorGuid`), stagecoach driving (`20 Hz`) with passenger banter drift disabled, combat, Shrines of Reflection, `AFK` mode, Inn/Store/Trainer, in-place soft JSON resync, universal RMB pings, and Russian `F8` UI.

---

## Planned

1. Connection quality and stability test utility for full sync mode.
2. Refine the ready-check feature for the alternate mode (`FullSyncMode = OFF`).
3. Support additional game modes (beyond base Confessions / Expeditions).
4. Improve the hero ownership selection UI (Crossroads / slot reassignment).
5. Improve stagecoach movement (smoother turns, road debris and visual effects sync).
6. Alternate mode in Inn/Trainer/Hospital: independent hero browsing and independent tabs (each player concurrently views and configures their 2 heroes without forced screen mirroring).
7. Customizable keybindings for all mod buttons.
