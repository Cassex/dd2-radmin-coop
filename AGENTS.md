# AGENTS.md — Руководство для ИИ-агентов по репозиторию `dd2-radmin-coop`

Этот файл описывает архитектуру, команды сборки/тестирования, критические инварианты и технические особенности проекта **DD2 Radmin Co-op** — кооперативного мода на 2 игроков (2 + 2 героя) для **Darkest Dungeon II (`v2.04.85095`, Windows x64, Unity Mono)** на базе **BepInEx 5**, **HarmonyX** и **LiteNetLib**.

---

## 1. Карта проекта

```text
dd2-radmin-coop/
├── Dd2RadminCoop.sln
├── Directory.Build.props                      # Общие свойства MSBuild + DD2GameDir по умолчанию
├── src/
│   ├── Dd2RadminCoop.Core/                    # .NET Standard 2.1 — чистое ядро БЕЗ ссылок на Unity/BepInEx/игру
│   │   ├── Domain/                            # SessionRules, HeroOwnershipRegistry, SpendApprovalQueue, ReadyBarrier
│   │   ├── Network/                           # CoopNetworkTransport (LiteNetLib), RadminLanDiscovery
│   │   ├── Protocol/                          # PacketProtocol.cs (бинарный протокол v2, PacketType, DTO)
│   │   ├── Serialization/                     # SaveArchiveBundler, SaveChunkAssembler, StateHasher (FNV-1a)
│   │   └── Voting/                            # VoteCoordinator (режим Хоста, голосование ЛКМ, монетка 50/50)
│   └── Dd2RadminCoop.Plugin/                  # .NET Standard 2.1 — плагин BepInEx 5 и HarmonyX-патчи IronCrown.dll
│       ├── Dd2RadminCoopPlugin.cs             # Оркестратор, жизненный цикл, маршрутизация пакетов, Watchdog
│       ├── Config/PluginSettings.cs           # Конфиг BepInEx (com.dd2radmincoop.mod.cfg)
│       ├── Sync/Core/                         # SaveSandboxPatch, DeterministicRngPatch, ProfileCheckpointCoordinator, SoftJsonResyncService
│       ├── Sync/Campaign/                     # AltarAndCrossroadsSyncController (Алтарь, Исповедь, Перекрёсток)
│       ├── Sync/Road/                         # StagecoachAndRoadSyncController (дилижанс 20 Гц, F7 руль, развилки)
│       ├── Sync/Combat/                       # CombatAndShrineSyncController (бой, сценарий/инициатива, Святилища)
│       ├── Sync/Inn/                          # InnAndEconomySyncController (Трактир, Лавка, Тренер, лут, Embark)
│       └── UI/                                # CoopUiController (F8/HUD), PingOverlayManager (ПКМ-пинги), CoopInput
├── tests/
│   └── Dd2RadminCoop.Core.Tests/              # .NET 8.0 + xUnit — юнит- и UDP loopback-тесты ядра
├── third_party/
│   └── LiteNetLib/                            # Встроенные исходники LiteNetLib v1.0.1-1 (MIT)
└── tools/
    └── deploy.ps1                             # Сборка Release + тесты + архивация старого Dd2Coop + копирование DLL
```

---

## 2. Команды сборки, тестирования и деплоя (Windows PowerShell)

Целевая среда разработки: Windows PowerShell 5.1+, `.NET 8 SDK`.

```powershell
# 1. Прогнать автотесты ядра (работает даже без установленной игры DD2):
dotnet test .\tests\Dd2RadminCoop.Core.Tests\Dd2RadminCoop.Core.Tests.csproj -c Release

# 2. Собрать всё решение (Core + Plugin + Tests), указав путь к Darkest Dungeon II v2.04.85095:
dotnet build .\Dd2RadminCoop.sln -c Release -p:DD2GameDir="<ПУТЬ_К_ИГРЕ>"

# 3. Полный цикл: сборка Release + xUnit-тесты + перенос старого Dd2Coop + копирование DLL в BepInEx\plugins\Dd2RadminCoop:
powershell -ExecutionPolicy Bypass -File .\tools\deploy.ps1 -GameDir "<ПУТЬ_К_ИГРЕ>"
```

**Важно:**
- В `Directory.Build.props` прописан локальный путь `DD2GameDir` по умолчанию (`D:\g\Darkest Dungeon II (2023)\Darkest Dungeon II`). При сборке на другой машине всегда передавайте `-p:DD2GameDir="..."`.
- `Dd2RadminCoop.Plugin.csproj` ссылается на сборки игры (`IronCrown.dll`, `UnityEngine.*`, `Newtonsoft.Json.dll`, `Unity.InputSystem.dll`) и загрузчика (`BepInEx.dll`, `0Harmony.dll`) с `<Private>false</Private>`.
- После изменений в `Core` обязательно запускайте `dotnet test`. После изменений в `Plugin` обязательно проверяйте сборку `Dd2RadminCoop.sln`.
- Не оставляйте старый мод `BepInEx\plugins\Dd2Coop` рядом с `Dd2RadminCoop` (конфликт Harmony-патчей, порта `26952` и клавиши `F8`).

---

## 3. Архитектурные правила и критические инварианты

### Разделение `Core` и `Plugin`
- **`Dd2RadminCoop.Core` НЕ ДОЛЖЕН ссылаться на `UnityEngine`, `BepInEx`, `0Harmony` или `IronCrown`.** Всю чистую логику (протокол, сериализацию, правила сессии, владение героями, голосования, очереди, сеть) держите в `Core`, чтобы её можно было покрывать `xUnit`-тестами на `.NET 8`.
- **`third_party/LiteNetLib`** компилируется напрямую в `Dd2RadminCoop.Core` (с `SIMULATE_NETWORK;LITENETLIB_UNSAFE` и `AllowUnsafeBlocks=true`). Не модифицируйте файлы внутри `third_party/LiteNetLib` без крайней необходимости.

### Жизненный цикл Unity и уничтожение `BepInEx_Manager`
- **Darkest Dungeon II уничтожает объект `BepInEx_Manager` при смене сцен.** Из-за перегрузки оператора `UnityEngine.Object.operator ==` проверка `CorePlugin == null` начинает возвращать `true`, хотя управляемый C#-объект плагина жив!
- **Всегда используйте `ReferenceEquals(CorePlugin, null)`** вместо `CorePlugin == null` (см. `CoopUiController.cs`).
- Не полагайтесь на `Dd2RadminCoopPlugin.Update()`. Покадровый тик (`CorePlugin.TickFrame()`) и `OnGUI()` ведёт `CoopUiController` на отдельном `GameObject("Dd2RadminCoop_Driver")` с `DontDestroyOnLoad` и `HideFlags.HideAndDontSave`, который пересоздаётся при необходимости через `EnsureUiDriver()` на `SceneManager.sceneLoaded`.

### Ввод и определение игрового режима
- **Используйте только `CoopInput` (`UI/CoopInput.cs`)** для чтения клавиш и мыши: DD2 использует новый **`Unity.InputSystem`**, и прямые вызовы legacy `UnityEngine.Input` не срабатывают или бросают исключения.
- Текущую сцену/режим игры определяйте через `ProfileCheckpointCoordinator.GetCurrentGameMode()` (читает `GameModeMgr.CurrentMode`).

### Безопасность песочницы сохранений Гостя (НЕ НАРУШАТЬ)
- `SaveSandboxPatch` перехватывает `SaveUtils.SAVE_PARENT_DIR` и перенаправляет `RunSaveLocation.DEFAULT` / `BACKUP` в `<Application.persistentDataPath>/Dd2RadminCoop/guest`.
- **Запрещено** распаковывать чекпоинты Хоста, если песочница Гостя (`SaveSandboxPatch.IsSandboxActive`) не активна.
- При любом выходе из сессии или обрыве связи на стороне Гостя обязательно вызывается `SaveSandboxPatch.DeactivateGuestSandboxAndRestorePersonalProfile()`, чтобы личные сохранения Гостя оставались нетронутыми.

### HarmonyX-патчи и защита от бесконечной рекурсии
- Каждый синхронизирующий контроллер (`AltarAndCrossroadsSyncController`, `StagecoachAndRoadSyncController`, `CombatAndShrineSyncController`, `InnAndEconomySyncController`) при применении входящего сетевого пакета обязан выставлять флаг-гарду (`_applyingRemote`, `_applyingForkDecision`, `_forcingRoadEvent`, `_bypassScenarioPrefix` и т.п. в блоке `try / finally`), чтобы Harmony-патч не отправил это же действие обратно по сети.
- Для частых обращений к приватным полям `IronCrown.dll` используйте `AccessTools.FieldRefAccess<T, F>(...)`. Перед вызовом `harmony.Patch(...)` проверяйте `MethodInfo != null`.
- Не угадывайте имена методов и полей `IronCrown.dll` — проверяйте существующие контроллеры или рефлексию целевой сборки `v2.04.85095`.

### Детерминизм, бой, дилижанс и ресинк
- **RNG:** `DeterministicRngPatch` патчит `RandomContainer.LoadStateForIdentifier`, инициализируя новые потоки от `MapMgrBhv.m_seed` и `identifierContainer.GetIdentifier()`, а также синхронизирует `LibraryActors.m_NextActorGuid`.
- **Бой:** Хост авторитетно рассылает `CombatScenarioData` (`PacketType.CombatScenarioSync`) и `BattleTurnOrder` (`PacketType.CombatTurnOrderSync`). Владение героями привязано к `ActorGuid` в `HeroOwnershipRegistry`, а не к текущему ряду в бою.
- **Дилижанс:** физику и трансформ считает активный водитель (стрим `20 Гц` по каналу `ChannelCoachSequenced` в `FixedUpdate`), у пассажира подавлен `DrivingSimulationBhv.m_updateBanter`. Передача руля (`F7`) синхронизируется через `SessionRules.DriverPeerId`.
- **Ресинк:** избегайте принудительного выхода в главное меню при мелких расхождениях — сначала используйте `SoftJsonResyncService` (хэш-дайджесты → сжатый `JObject`-патч на месте). Полный чекпоинт (`ProfileCheckpointCoordinator`) используется при входе в сессию, срабатывании Watchdog при рассинхроне сцен или ручной перезаливке Хостом.

### Сетевой протокол (`PacketProtocol.cs`)
- Каналы LiteNetLib (`ProtocolConstants.TotalChannels = 3`):
  - `0` (`ChannelReliableOrdered`) — команды геймплея, правила, голосования, барьер готовности, мягкий JSON-ресинк.
  - `1` (`ChannelCoachSequenced`) — координаты дилижанса (`CoachTransformStream`).
  - `2` (`ChannelBulkAndPings`) — чанки сейвов и ПКМ-пинги.
- При добавлении/изменении пакета соблюдайте строгую симметрию `Write`/`Read`, обрабатывайте новый `PacketType` в `Dd2RadminCoopPlugin.OnPacketReceived`, обновляйте `ProtocolConstants.ProtocolVersion` при несовместимых изменениях формата и добавляйте тест в `CoreCoopMechanicsTests.cs`.

---

## 4. Соглашения по коду, версиям и локализации

- **Свойства C#:** `LangVersion: latest`, `Nullable: disable`, `ImplicitUsings: disable`, `Deterministic: true`.
- **Язык:**
  - Имена типов, методов, переменных, пространств имён и технические комментарии в коде — на **английском**.
  - Пользовательский интерфейс (`CoopUiController`, `PingOverlayManager`), тосты, описания настроек `PluginSettings`, ключевые логи и `README.md` — на **русском**.
- **Синхронизация версий:** при релизе новой версии обновляйте номер версии синхронно в:
  1. `src/Dd2RadminCoop.Core/Dd2RadminCoop.Core.csproj` (`<Version>`)
  2. `src/Dd2RadminCoop.Plugin/Dd2RadminCoop.Plugin.csproj` (`<Version>`)
  3. `src/Dd2RadminCoop.Plugin/Dd2RadminCoopPlugin.cs` (`PluginVersion`)
  4. `README.md`
- **Конфиг и порты по умолчанию:** `BepInEx\config\com.dd2radmincoop.mod.cfg`, UDP `26952` (игра) и UDP `26953` (автопоиск Radmin `26.x.x.x`). Не меняйте `PluginGuid` (`com.dd2radmincoop.mod`) и порты по умолчанию без веской причины.
