# plan.md — Unverified Scenarios & Risks (Watch-List)

The main specification, v2 architecture (`v16`, already in `main`), and verified invariants have been moved to [AGENTS.md](AGENTS.md) and [README.md](README.md).
Only **unverified checks and risky areas** that need to be monitored remain here.

---

## 1. Unverified Checks in 2 DD2 Windows

- [ ] **Guest leaving the Inn (`InnEmbarkConfirm` fallback, `6dc05b2`):**
  The Guest clicks "Embark" → "Yes" when the Host does not have the confirmation dialog open — both should synchronously transition to `EMBARK` (without being pulled back by the watchdog).
- [ ] **Altar — "Recollection / Unlock" tab (`RefreshAltarUnlockedItemsUi`, `6dc05b2`):**
  The Host unlocks a new item while the Guest has the Recollection tab open — the item should appear immediately without reopening the tab.
- [ ] **Combat — blocking non-owner skills and previews during `AFK` (`6dc05b2`):**
  - A non-owner cannot click skill icons on the partner's hero.
  - With `AFK` enabled, both players can click skills and see previews on the partner's screen.
- [ ] **Shrine of Reflection:**
  Only the owner of the selected hero (or the AFK partner) plays the mini-game; the other observes and receives the resulting state slice.
- [ ] **Boss / multi-wave combat / Mountain:**
  Boss phases, summons, hero deaths, turn order, and the end screen.
- [ ] **Real Radmin VPN (80–200 ms ping, 2–5% packet loss):**
  Long region run, wheel handoff, road debris, stops, combat, and reconnect.
- [ ] **Preservation of the Guest's personal profile** after leaving and disconnecting.

---

## 2. Uncertain Areas & Technical Risks

1. **Four legacy v1 monoliths have not yet been rewritten from scratch:**
   - `InnAndEconomySyncController.cs` (~3,800 lines)
   - `AltarAndCrossroadsSyncController.cs` (~3,350 lines)
   - `CombatAndShrineSyncController.cs` (~1,690 lines)
   - `StagecoachAndRoadSyncController.cs` (~1,440 lines)
   - *Risk:* a change in one scenario may affect an adjacent one; refactor incrementally only when genuinely needed.
2. **Combat still runs 2 parallel simulations (not pure server-authoritative computation):**
   - Uses pre-skill/pre-turn RNG bundles (`s_Saved` + `s_Unsaved` + `UnityEngine.Random`), `BattleTurnOrder`, and `ACTION_SYNC`.
   - *Risk:* rare chained triggers (deaths, ripostes, summons, movements, bosses, stuck `ACTION_SYNC_IN` on an enemy turn) can cause drift, recovered via `SoftResync` / `ForceSync`.
3. **Very fast reconnect spam (`0.2 s`):**
   - A new `SESSION_RESET` may wipe an as-yet-unloaded checkpoint `cp#N` from the previous attempt.
4. **Rare modal dialogs outside `Loot` and `InnEmbark`:**
   - `LootConfirmYes` (`HideLoot`) and `InnEmbarkConfirm` (`OnEmbark`) already have final-action fallbacks; non-standard modals in `Story`, lairs, or region selection should be verified on first sighting.
5. **Brief flickering of mastery points / currency numbers before `runvalues` arrives:**
   - A `0.15 s` debounce on `HERO_UPGRADE_POINTS` is already added on the Host, but in some UI scenarios the Guest may still see an intermediate number for a fraction of a second.
6. **DD2 game updates:**
   - Any major `IronCrown.dll` patch (after `v2.04.85095`) will require checking Harmony hook signatures via `Mono.Cecil`.
