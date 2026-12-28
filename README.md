# DD2 Radmin Co-op

A **2-player (2 + 2 heroes)** cooperative mod for **Darkest Dungeon II (`v2.04.85095`)** built on **BepInEx 5**, **HarmonyX**, and **LiteNetLib (UDP)**. Designed for playing **Confessions (Expeditions)** together over **Radmin VPN (`26.x.x.x`)** or a regular LAN.

- **Current mod version:** `v1.3.3` (protocol `v17`)
- **Supported game version:** `Darkest Dungeon II v2.04.85095` (Windows, x64, Mono)
- **Repository & releases:** [github.com/Cassex/dd2-radmin-coop](https://github.com/Cassex/dd2-radmin-coop)
- **Russian documentation:** [README_ru.md](README_ru.md)

---

## Table of Contents

1. [Overview & Features](#overview--features)
2. [Tech Stack](#tech-stack)
3. [Architecture](#architecture)
4. [Installation Requirements](#installation-requirements)
5. [Installation Guide](#installation-guide)
6. [How to Play](#how-to-play)
7. [Licenses](#licenses)

---

## Overview & Features

**DD2 Radmin Co-op** turns the single-player *Darkest Dungeon II* campaign into a shared two-player experience. The Host acts as the authoritative server and stores profile progression, while the Guest connects over UDP inside an isolated save sandbox and controls two heroes of the party.

### Key Features

- **Radmin VPN room auto-discovery (`26.x.x.x`):** The Guest opens the menu with **`F8`**, sees the Host's room in the discovered rooms list, and joins in one click (manual IP connection is also available).
- **Isolated Guest save sandbox:** All Guest co-op data is redirected to `%USERPROFILE%\AppData\LocalLow\RedHook\Darkest Dungeon II\Dd2RadminCoop\guest`. The Guest's personal single-player profile is **never modified** and is safely restored on disconnect (including protection on game exit). All campaign progress (Candles of Hope, Altar, unlocked Shrine chapters) is stored on the Host.
- **Shared Altar of Hope & Crossroads start:** Shared spending of Candles of Hope at the Altar, dual-signature Confession selection (with a Cancel button), synchronized exit from the Altar, and **2 + 2** party slot assignment at the Crossroads (each player picks their 2 heroes, Paths, and 5 starting combat skills).
- **Synchronized stagecoach driving & wheel handoff (`F7`):** Stagecoach physics and road debris collection are simulated by the active driver and streamed to the passenger (`25 Hz` in `FixedUpdate` with adaptive snapshot interpolation and jitter buffer), while timer-based banter/stress drift is suppressed on the passenger. You can hand off or reclaim the wheel on the fly using **`F7`** or the button in the mini-HUD.
- **Combat `2 + 2`, Shrines of Reflection & `AFK` mode:**
  - Strict hero ownership binding by `ActorGuid` (preserved across any rank swaps).
  - Authoritative synchronization of combat scenarios (`CombatScenarioData`), turn order (`BattleTurnOrder`), and RNG from Host to Guest.
  - Real-time preview of the partner's selected skill (non-owners cannot click partner skills; with `AFK` enabled, previews work for both players).
  - In a Shrine of Reflection, the story chapter and mini-battle are played by the owner of the selected hero (Shrine context is preserved on reconnect).
  - **`AFK` mode** temporarily delegates control of your two heroes to your partner without interrupting the session (on disconnect, the Host also automatically gains control of all 4 heroes until the Guest returns).
- **Free actions in the Inn and on the road:** Both players can buy/sell items, spend Candles of Hope and mastery points, pick options at intersections and road events, and trigger `Embark`. On simultaneous clicks, first wins (ties go to the Host).
- **Live partner cursor:** Smooth cursor streaming (`~18 Hz` on a dedicated UDP channel) adapted across different screen resolutions with an open-tab badge next to the arrow. Can be hidden locally in `F8`.
- **Disabled `Esc` pause:** Opening the `Esc` menu in co-op does not pause time, stagecoach physics, or combat — you can freely adjust audio and graphics settings.
- **Smart reconnect (`SessionEpoch`), domain hashes & self-healing:**
  - Every connection receives a new random non-zero `SessionEpoch` (stale packets are dropped automatically).
  - FNV-1a hash checks across 5 domains (`RngState`, `PartyState`, `EconomyAndInventory`, `MapAndRoadState`, `CombatState`) with automatic catch-up via compressed JSON patches inside the current scene.
  - Combat entry/reconnect protection (partner-loading wait overlay with a Cancel button), auto-retry on save archive packaging failures, and Watchdog auto-catchup.
  - Automatic Guest entry into an active road stop (loot/dialog) on reconnect when the Host is already inside.
- **Personal data safety & Host authority:** Atomic `.staging` checkpoint unpacking with size/chunk limits, strict sender and hero-ownership validation on the Host, and network packet validation.

---

## Tech Stack

| Layer | Technologies & Libraries |
|---|---|
| **Language & Target Frameworks** | C# (`LangVersion: latest`), `.NET Standard 2.1` (`Core`, `Plugin`, `Runtime`), `.NET 8.0` (build & tests) |
| **Engine & Target Game Build** | Unity (Mono, Windows x64), `Darkest Dungeon II` (`IronCrown.dll`, `UnityEngine.*`, `Unity.InputSystem`, `Unity.TextMeshPro`) |
| **Modding Framework** | [BepInEx 5](https://github.com/BepInEx/BepInEx) (`5.4.23.x`, win_x64), [HarmonyX](https://github.com/BepInEx/HarmonyX) (`0Harmony.dll`) |
| **Network Transport** | [LiteNetLib](https://github.com/RevenantX/LiteNetLib) `v1.0.1-1` (UDP, 4 delivery channels; vendored in `third_party/LiteNetLib`) + UDP LAN/Radmin broadcast discovery |
| **Serialization & Sync** | `Newtonsoft.Json` (soft `JObject` patches), binary protocol `v17` (`NetDataWriter`/`NetDataReader`), chunked save archive transfer, FNV-1a state hashing |
| **UI & Input** | Unity `IMGUI` (`F8` window, mini-HUD, partner cursor, toasts, delay lock overlay) + `Unity.InputSystem` |
| **Testing & Deploy** | `xUnit`, `Microsoft.NET.Test.Sdk` (`28` core tests), PowerShell (`tools/deploy.ps1`, `-HotReload` support) |

---

## Architecture

The solution is split into three main modules: a pure `Core` with no Unity dependencies, a thin `Plugin` bootstrapper (BepInEx 5), and a reloadable `Runtime` containing HarmonyX patches for the game, plus a separate automated test project.

```mermaid
flowchart TD
    subgraph Client["Darkest Dungeon II (Unity Mono + BepInEx 5)"]
        Game["IronCrown.dll / Game Managers\n(SaveUtils, RandomContainer, CombatBhv, DrivingSimulationBhv, Inn)"]
        subgraph Plugin["Dd2RadminCoop.Plugin (Bootstrapper)"]
            Loader["Dd2RadminCoopPlugin + HotReloadLoader\n(loads Core+Runtime from memory via Mono.Cecil)"]
        end
        subgraph Runtime["Dd2RadminCoop.Runtime (.NET Standard 2.1)"]
            Orchestrator["Dd2RadminCoopRuntime\n(orchestrator, mode switches, Watchdog, DelaySyncLock)"]
            CoreSync["Sync/Core\nSaveSandboxPatch • DeterministicRngPatch • LoadingSafetyPatch\nProfileCheckpointCoordinator • SoftJsonResyncService • DomainSyncService"]
            StageSync["Sync/Campaign • Road • Combat • Inn\n(HarmonyX patches and stage controllers)"]
            UI["UI & Config\nCoopUiController (F8 / HUD) • PartnerCursorOverlay • CoopInput"]
        end
        subgraph Core["Dd2RadminCoop.Core (.NET Standard 2.1)"]
            Domain["Domain\nSessionRules • FirstWinsArbiter • TransitionCoordinator\nHeroOwnershipRegistry • DomainStateDigest"]
            Proto["Protocol & Serialization\nPacketProtocol v17 • SaveArchiveBundler • StateHasher"]
            Net["Network\nCoopNetworkTransport (LiteNetLib UDP: 26952)\nRadminLanDiscovery (UDP: 26953)"]
        end
    end

    Game <-->|"HarmonyX Prefix/Postfix/Finalizer & FieldRef"| CoreSync
    Game <-->|"HarmonyX patches and model calls"| StageSync
    Loader --> Orchestrator
    Orchestrator --> CoreSync
    Orchestrator --> StageSync
    Orchestrator --> UI
    Orchestrator <--> Domain
    Orchestrator <--> Net
    CoreSync --> Proto
    Net <-->|"Radmin VPN (26.x.x.x) / LAN\nUDP 26952 & 26953"| Peer["Second Player\n(Host ⇄ Guest)"]
```

### Networking & Synchronization Model

- **Host-Authoritative:** The Host owns the canonical campaign save, `SessionRules`, `FirstWinsArbiter`, combat scenarios (`CombatScenarioData`), and turn order (`BattleTurnOrder`).
- **4-channel UDP transport (`LiteNetLib`, port `26952`, protocol `v17` with `SessionEpoch`):**
  - Channel `0` (`ReliableOrdered`): combat, campaign, and Inn commands, scene transitions, domain hashes, rules, and JSON patches.
  - Channel `1` (`Sequenced`): high-frequency stagecoach position/rotation/velocity stream (`CoachTransformStream`, `25 Hz` moving / `5 Hz` parked, dedicated `FixedUpdate` queue).
  - Channel `2` (`BulkAndPings`): profile checkpoint archive chunks and `CombatSkillPreview` / service messages.
  - Channel `3` (`CursorSequenced`): live partner cursor telemetry (`CursorTelemetry`, `~18 Hz`).
- **Radmin VPN auto-discovery (port `26953`):** The Host broadcasts beacons every `1.5 s` prioritizing the `26.x.x.x` subnet interface; the Guest sends a probe when opening `F8` or clicking **Search ("Искать")**.
- **Two-tier desync protection:**
  1. **Prevention:** Deterministic `RandomContainer` streams seeded from the run seed (`DeterministicRngPatch`), `m_NextActorGuid` sync, and authoritative `CombatScenarioData`/`BattleTurnOrder` broadcasts.
  2. **Recovery:** FNV-1a hash verification across 5 domains (`DomainSyncService`) and digests (`SoftJsonResyncService`) → in-place soft JSON patch without leaving the scene; on critical divergence — automatic (Watchdog) or manual profile checkpoint transfer (`ProfileCheckpointCoordinator`).

### Repository Structure

```text
dd2-radmin-coop/
├── Dd2RadminCoop.sln
├── Directory.Build.props
├── patches.md
├── src/
│   ├── Dd2RadminCoop.Core/            # Pure networking and domain core (no Unity dependencies)
│   │   ├── Domain/                    # SessionRules, FirstWinsArbiter, TransitionCoordinator, HeroOwnershipRegistry, DomainStateDigest
│   │   ├── Network/                   # CoopNetworkTransport (LiteNetLib), RadminLanDiscovery
│   │   ├── Protocol/                  # PacketProtocol v17 (packet types and binary serialization)
│   │   └── Serialization/             # SaveArchiveBundler, SaveChunkAssembler, StateHasher (FNV-1a)
│   ├── Dd2RadminCoop.Plugin/          # Thin BepInEx 5 Bootstrapper and HotReloadLoader (Mono.Cecil)
│   └── Dd2RadminCoop.Runtime/         # Reloadable runtime and HarmonyX patches for IronCrown.dll
│       ├── Config/                    # PluginSettings (com.dd2radmincoop.mod.cfg)
│       ├── Sync/Core/                 # SaveSandboxPatch, DeterministicRngPatch, LoadingSafetyPatch, ProfileCheckpointCoordinator, SoftJsonResyncService, DomainSyncService
│       ├── Sync/Campaign/             # AltarAndCrossroadsSyncController
│       ├── Sync/Road/                 # StagecoachAndRoadSyncController
│       ├── Sync/Combat/               # CombatAndShrineSyncController
│       ├── Sync/Inn/                  # InnAndEconomySyncController
│       └── UI/                        # CoopUiController (F8 / HUD), PartnerCursorOverlay, CoopInput
├── tests/
│   └── Dd2RadminCoop.Core.Tests/      # Unit and UDP loopback tests (xUnit, .NET 8, 20 tests)
├── third_party/
│   └── LiteNetLib/                    # Vendored LiteNetLib v1.0.1-1 source (MIT)
└── tools/
    ├── deploy.ps1                     # Release build + tests + deploy Bootstrapper and runtime\ (-HotReload)
    └── launch_local_test.ps1          # Local 2-window side-by-side test on one PC
```

---

## Installation Requirements

Required on **both players'** PCs (Host and Guest):

| Requirement | Version / Details |
|---|---|
| **Game** | **Darkest Dungeon II `v2.04.85095`** (Windows, 64-bit, Mono). **Both players must run the exact same version** — check it in the game's main menu. |
| **OS** | Windows 10 / 11 (64-bit). |
| **Mod Loader** | **BepInEx `5.4.23.x` (`win_x64`)** — strictly branch 5.x (BepInEx 6 is not supported). |
| **Virtual Network** | **Radmin VPN** (both players in the same network with `26.x.x.x` addresses) or a shared LAN. |
| **Network & Firewall** | Inbound/outbound UDP traffic allowed for `Darkest Dungeon II.exe` on ports **`26952`** (game) and **`26953`** (room auto-discovery). |
| **Mod Version** | Both players must have the **exact same version** of `DD2 Radmin Co-op` installed. |
| **Building from source** *(optional)* | **.NET 8 SDK** (`dotnet --version`). Players installing a prebuilt release do not need the SDK. |

---

## Installation Guide

Both players perform the installation.

### Method 1. Manual Installation from Release (Recommended for Players)

#### Step 1. Install BepInEx 5 (if not already installed)

1. Download **`BepInEx_win_x64_5.4.23.x.zip`** from the [BepInEx Releases](https://github.com/BepInEx/BepInEx/releases) page (specifically **`win_x64`** version **`5.4.23.*`**).
2. Open the game root folder (where `Darkest Dungeon II.exe` is located).
3. Extract the archive next to `Darkest Dungeon II.exe` (`winhttp.dll`, `doorstop_config.ini`, and the `BepInEx` folder should appear).
4. Launch the game once to the main menu and close it — BepInEx will automatically create `BepInEx\plugins`, `BepInEx\config`, and `BepInEx\LogOutput.log`.

#### Step 2. Install DD2 Radmin Co-op

1. Download the latest **`DD2_Radmin_Coop_v*.zip`** archive from [Releases](https://github.com/Cassex/dd2-radmin-coop/releases/latest).
2. Extract the mod archive into the game root folder, merging/overwriting the `BepInEx` folder.
3. Verify the file structure looks like this:
   ```text
   <Game Folder>\
   ├── Darkest Dungeon II.exe
   ├── winhttp.dll
   ├── doorstop_config.ini
   └── BepInEx\
       ├── core\
       └── plugins\
           └── Dd2RadminCoop\
               ├── Dd2RadminCoop.Plugin.dll
               └── runtime\
                   ├── Dd2RadminCoop.Core.dll
                   └── Dd2RadminCoop.Runtime.dll
   ```

#### Step 3. Verify Launch & Windows Firewall

1. Launch `Darkest Dungeon II.exe`.
2. A **`DD2 Radmin Co-op`** badge should appear at the top of the screen, and pressing **`F8`** should open the mod window.
3. In `BepInEx\LogOutput.log`, you should see:
   ```text
   [Info   :DD2 Radmin Co-op] [Dd2RadminCoop] Loaded DD2 Radmin Co-op v1.3.3 (generation #1). Press F8 in-game to open the Radmin Co-op menu.
   ```
4. When hosting a room for the first time, Windows Firewall will prompt for `Darkest Dungeon II.exe` — check **Private networks and Public networks** and click **Allow access**.

---

### Method 2. Build from Source & Auto-Deploy (For Developers)

Requires **.NET 8 SDK** and **BepInEx 5** already extracted into the game folder:

```powershell
# 1. Clone the repository
git clone https://github.com/Cassex/dd2-radmin-coop.git
cd dd2-radmin-coop

# 2. Release build + xUnit tests + copy Bootstrapper and runtime\ into the game folder:
powershell -ExecutionPolicy Bypass -File .\tools\deploy.ps1 -GameDir "C:\Games\Darkest Dungeon II"

# 2b. Hot reload while DD2 windows are running (with Developer Mode enabled in F8):
powershell -ExecutionPolicy Bypass -File .\tools\deploy.ps1 -HotReload -GameDir "C:\Games\Darkest Dungeon II"

# Or run separately (build and test):
dotnet build .\Dd2RadminCoop.sln -c Release -p:DD2GameDir="C:\Games\Darkest Dungeon II"
dotnet test .\tests\Dd2RadminCoop.Core.Tests\Dd2RadminCoop.Core.Tests.csproj -c Release
```

---

## How to Play

### 1. Connecting via Radmin VPN

1. **Join a Radmin VPN network:** one player selects *Network → Create network*, the other selects *Network → Join network*. Both should show active `26.x.x.x` IP addresses.
2. Both players launch **Darkest Dungeon II (`v2.04.85095`)** and press **`F8`**.
3. On tab **1. Connection (Radmin VPN)**, each player enters their name.
4. The **Host** clicks **Create Room ("Создать комнату")**.
5. The **Guest** sees the Host's room in the *Discovered rooms in Radmin VPN* list (click **Search ("Искать")** if needed) and clicks **Join ("Войти")**. If broadcast discovery is blocked, enter the Host's `26.x.x.x` IP manually and click **Connect by IP ("Подключиться по IP")**.
6. The **Host** starts a new Expedition (entering the **Altar of Hope**) or clicks **Continue** — the Guest's game automatically activates the save sandbox, downloads the Host's checkpoint, and loads into the same scene.

### 2. Playing a Co-op Expedition

- **Altar of Hope & Crossroads:**
  - At the Altar, both players can spend Candles and choose a Confession (chapter signature with a Cancel button).
  - At the Crossroads, the 4 slots are split **2 + 2** (pairs can be reassigned in `F8 → tab 2`). Each player chooses their own heroes, Paths, and 5 starting skills.
- **Road & Stagecoach:**
  - By default, the Host drives the stagecoach. At any time either player can press **`F7`** (or click **⇄ Wheel (F7)** in the mini-HUD) to hand off or take the wheel.
  - At intersections and road events, either player can make the choice ("first wins").
- **Combat & Shrines of Reflection:**
  - The HUD shows whose turn it is. Each player controls strictly their 2 heroes (the selected skill is highlighted on the partner's screen too).
  - If you need to step away, click **`AFK`** in the mini-HUD — your partner can temporarily play your heroes.
- **Inn & Economy:**
  - Store purchases, inn item usage, Hospital services, equipment, and Mastery Trainer upgrades sync on the fly.
- **Ending the Session:**
  - Use **Disconnect ("Отключиться от сессии")** in the `F8` menu (or close the game) — the Guest's sandbox disables safely and personal single-player saves are restored.

### 3. Hotkeys, Controls & Settings

| Action / Element | Purpose |
|---|---|
| **`F8`** | Open / hide the `DD2 Radmin Co-op` window (connection, heroes & rules, sync, developer tab) |
| **`F7`** *(or "⇄ Wheel (F7)" in mini-HUD)* | Hand off / reclaim stagecoach driving |
| **`AFK` button** *(in mini-HUD)* | Temporarily delegate / reclaim control of your 2 heroes |
| **Sync / Reload buttons** *(in `F8 → tab 2`)* | Soft state alignment or full reload of the Host's checkpoint |
| **`BepInEx\config\com.dd2radmincoop.mod.cfg`** | Mod config: player name, last IP, UDP ports (`26952` / `26953`), hotkeys (`F8` / `F7`), timeout, HUD, cursor, logs, and developer mode |

### 4. Common Issues & Troubleshooting

- **Guest doesn't see the room in the Radmin VPN list:** verify both players are in the same Radmin VPN network (green status), Windows Firewall allows UDP ports `26952`/`26953` for `Darkest Dungeon II.exe`, or connect manually using the Host's `26.x.x.x` IP.
- **Minor HP, stress, or inventory mismatch:** open `F8 → tab 2` and click **Sync ("⟳ Синхронизация")**.
- **Guest stuck on a different screen/scene:** wait a few seconds (the built-in Watchdog will trigger) or click **Reload ("⟳ Перезагрузка")** in `F8`.
- **Mod doesn't open with `F8`:** check `BepInEx\LogOutput.log` to confirm `Darkest Dungeon II v2.04.85095`, 64-bit `BepInEx 5.4.23.x`, and that the mod files are in `BepInEx\plugins\Dd2RadminCoop\` (with the `runtime\` subfolder).

---

## Licenses

### Project Source Code

- **DD2 Radmin Co-op** — an open unofficial fan mod for *Darkest Dungeon II* ([github.com/Cassex/dd2-radmin-coop](https://github.com/Cassex/dd2-radmin-coop)).

### Third-Party Components & Dependencies

| Component | Purpose | License |
|---|---|---|
| [LiteNetLib](https://github.com/RevenantX/LiteNetLib) (`v1.0.1-1`) | UDP transport, vendored in source (`third_party/LiteNetLib`) | **MIT License** — see [third_party/LiteNetLib/LICENSE.txt](third_party/LiteNetLib/LICENSE.txt) (Copyright © 2025 Ruslan Pyrch) |
| [BepInEx 5](https://github.com/BepInEx/BepInEx) | External Unity Mono plugin loader (installed separately by the user) | **LGPL-2.1 License** |
| [HarmonyX](https://github.com/BepInEx/HarmonyX) | Runtime .NET method patching (bundled with BepInEx 5) | **MIT License** |
| [xUnit.net](https://github.com/xunit/xunit) / `Microsoft.NET.Test.Sdk` | Unit and integration tests (development only) | **Apache-2.0** / **MIT License** |

### Legal Disclaimer

> This is an unofficial fan project, not affiliated with or endorsed by **Red Hook Studios**. *Darkest Dungeon II* is a registered trademark of Red Hook Studios. Each player must own their own copy of the game to play together. **Radmin VPN** is third-party software (Famatech) and is not included with the mod.
