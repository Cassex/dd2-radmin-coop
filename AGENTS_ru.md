# AGENTS.md — Руководство для ИИ-агентов по репозиторию `dd2-radmin-coop`

Этот файл описывает архитектуру, команды сборки/тестирования, критические инварианты и проверенные технические особенности проекта **DD2 Radmin Co-op** — кооперативного мода на 2 игроков (2 + 2 героя) для **Darkest Dungeon II (`v2.04.85095`, Windows x64, Unity Mono)** на базе **BepInEx 5**, **HarmonyX** и **LiteNetLib**.

---

## 1. Карта проекта

```text
dd2-radmin-coop/
├── Dd2RadminCoop.sln
├── Directory.Build.props                      # Общие свойства MSBuild + DD2GameDir по умолчанию
├── patches.md                                 # История версий (v1.0.0..v1.2.0+) и блок «Запланированное»
├── src/
│   ├── Dd2RadminCoop.Core/                    # .NET Standard 2.1 — чистое ядро БЕЗ ссылок на Unity/BepInEx/игру
│   │   ├── Domain/                            # SessionRules (v2 инварианты), FirstWinsArbiter, TransitionCoordinator,
│   │   │                                      # DomainStateDigest, HeroOwnershipRegistry, ReadyBarrier
│   │   ├── Network/                           # CoopNetworkTransport (LiteNetLib, 4 канала, SessionEpoch), RadminLanDiscovery
│   │   ├── Protocol/                          # PacketProtocol.cs (бинарный протокол v17, PacketType, DTO)
│   │   ├── Serialization/                     # SaveArchiveBundler, SaveChunkAssembler, StateHasher (FNV-1a)
│   │   └── Voting/                            # VoteCoordinator (исторический/DTO VoteResolution для развилок)
│   ├── Dd2RadminCoop.Plugin/                  # .NET Standard 2.1 — тонкий статический Bootstrapper BepInEx 5
│   │   ├── Dd2RadminCoopPlugin.cs             # Загрузчик поколений, BootstrapperDriver, авто-watch hotreload.stamp
│   │   └── HotReloadLoader.cs                 # Загрузка Core+Runtime из byte[] и переименование через Mono.Cecil
│   └── Dd2RadminCoop.Runtime/                 # .NET Standard 2.1 — перезагружаемый рантайм и HarmonyX-патчи IronCrown.dll
│       ├── RuntimeEntryPoint.cs               # Точка входа для Bootstrapper (делегаты + carryover)
│       ├── Dd2RadminCoopRuntime.cs            # Оркестратор, жизненный цикл, маршрутизация пакетов, Watchdog, ForceSync, HotReload
│       ├── Config/PluginSettings.cs           # Конфиг BepInEx (com.dd2radmincoop.mod.cfg, вкл. РежимРазработчика)
│       ├── Sync/Core/                         # SaveSandboxPatch, DeterministicRngPatch, PauseSuppressionPatch,
│       │                                      # LoadingSafetyPatch, CleanSaveReloadController, DevQuickScenarioController,
│       │                                      # ProfileCheckpointCoordinator, SoftJsonResyncService, DomainSyncService, SceneTransitionController
│       ├── Sync/Campaign/                     # AltarAndCrossroadsSyncController (Алтарь + RefreshAltarUnlockedItemsUi, Перекрёсток)
│       ├── Sync/Road/                         # StagecoachAndRoadSyncController (дилижанс m_body+m_coachRigidbody, F7, PartyOrderSync)
│       ├── Sync/Combat/                       # CombatAndShrineSyncController (бой 2+2, RNG, TurnOrder, CombatSkillPreview, Святилище)
│       ├── Sync/Inn/                          # InnAndEconomySyncController (Трактир, Лавка, Тренер, Госпиталь, StoryChoicesSync, Embark fallback)
│       └── UI/                                # CoopUiController (F8/HUD/вкладка Разработчик для Хоста и Гостя), PartnerCursorOverlay, CoopInput
├── tests/
│   └── Dd2RadminCoop.Core.Tests/              # .NET 8.0 + xUnit — юнит- и UDP loopback-тесты ядра (14 тестов)
├── third_party/
│   └── LiteNetLib/                            # Встроенные исходники LiteNetLib (MIT)
└── tools/
    ├── deploy.ps1                             # Сборка Release + тесты + деплой Bootstrapper и runtime\ (-HotReload для горячей перезагрузки)
    └── launch_local_test.ps1                  # Локальный тест 2 окон рядом на 1 ПК (отключает single-instance в boot.config)
```

---

## 2. Команды сборки, тестирования и деплоя (Windows PowerShell)

Целевая среда разработки: **Windows PowerShell 5.1**, `.NET 8 SDK` (`C:\Program Files\dotnet\dotnet.exe`).

```powershell
# Если dotnet не в PATH текущей сессии:
$env:PATH = "C:\Program Files\dotnet;" + $env:PATH

# 1. Прогнать автотесты ядра (работает даже без установленной игры DD2):
dotnet test .\tests\Dd2RadminCoop.Core.Tests\Dd2RadminCoop.Core.Tests.csproj -c Release

# 2. Собрать всё решение (Core + Plugin + Tests), указав путь к Darkest Dungeon II v2.04.85095:
dotnet build .\Dd2RadminCoop.sln -c Release -p:DD2GameDir="<ПУТЬ_К_ИГРЕ>"

# 3. Полный цикл: сборка Release + xUnit-тесты + перенос старого Dd2Coop + копирование Bootstrapper и runtime\ в BepInEx\plugins\Dd2RadminCoop:
powershell -ExecutionPolicy Bypass -File .\tools\deploy.ps1 -GameDir "<ПУТЬ_К_ИГРЕ>"

# 3b. Горячая перезагрузка (при запущенных окнах DD2 и включённом Режиме разработчика в F8):
powershell -ExecutionPolicy Bypass -File .\tools\deploy.ps1 -HotReload -GameDir "<ПУТЬ_К_ИГРЕ>"

# 4. Локальный тест 2 окон рядом (960x540) на одном ПК (бэкапит boot.config и убирает single-instance=):
powershell -ExecutionPolicy Bypass -File .\tools\launch_local_test.ps1
# Вернуть оригинальный boot.config (single-instance):
powershell -ExecutionPolicy Bypass -File .\tools\launch_local_test.ps1 -RestoreSingleInstance
```

**Важно:**
- В `Directory.Build.props` прописан локальный путь `DD2GameDir` по умолчанию (`D:\g\Darkest Dungeon II (2023)\Darkest Dungeon II`). При сборке на другой машине всегда передавайте `-p:DD2GameDir="..."`.
- **Кодировка `.ps1` скриптов:** ВСЕ PowerShell-скрипты с русским текстом (`tools/*.ps1`) **обязательно сохраняйте в UTF-8 с BOM** (`UTF8Encoding($true)`), иначе Windows PowerShell 5.1 читает их как `Windows-1251` и падает с `ParserError / MissingEndCurlyBrace`.
- Не копируйте DLL поверх запущенного `Darkest Dungeon II.exe` (вызовет `IOException` блокировки файла) и никогда не принудительно не убивайте процесс игры пользователя без явного согласия.
- Не оставляйте старый мод `BepInEx\plugins\Dd2Coop` рядом с `Dd2RadminCoop` (конфликт Harmony-патчей, порта `26952` и клавиши `F8`).
- После изменений в `Core` обязательно запускайте `dotnet test`. После изменений в `Plugin` обязательно проверяйте сборку `Dd2RadminCoop.sln` (`0 warnings, 0 errors`).

---

## 3. Архитектурные правила и критические инварианты

### Разделение `Core` и `Plugin`
- **`Dd2RadminCoop.Core` НЕ ДОЛЖЕН ссылаться на `UnityEngine`, `BepInEx`, `0Harmony` или `IronCrown`.** Всю чистую логику (протокол, сериализацию, правила сессии, `FirstWinsArbiter`, `TabSyncCoordinator`, владение героями, сеть) держите в `Core`, чтобы её можно было покрывать `xUnit`-тестами на `.NET 8`.
- **`third_party/LiteNetLib`** компилируется напрямую в `Dd2RadminCoop.Core` (с `SIMULATE_NETWORK;LITENETLIB_UNSAFE` и `AllowUnsafeBlocks=true`). Не модифицируйте файлы внутри `third_party/LiteNetLib` без крайней необходимости.

### Жизненный цикл Unity, Bootstrapper и уничтожение `BepInEx_Manager`
- **Darkest Dungeon II уничтожает объект `BepInEx_Manager` при смене сцен.** Из-за перегрузки `UnityEngine.Object.operator ==` проверка `CorePlugin == null` начинает возвращать `true`, хотя управляемый C#-объект жив.
- **Всегда используйте `ReferenceEquals(..., null)`** при проверках Unity-объектов (см. `BootstrapperDriver`, `CoopUiController.cs`, `PauseSuppressionPatch.cs`).
- Покадровый тик (`DriverUpdate()`) и `OnGUI()` ведёт `BootstrapperDriver` в тонком `Dd2RadminCoop.Plugin.dll` на отдельном `GameObject("Dd2RadminCoop_Driver")` с `DontDestroyOnLoad` и `HideFlags.HideAndDontSave`, пересоздаваемом через `EnsureDriver()` на `SceneManager.sceneLoaded`.
- **`Dd2RadminCoop.Plugin` не должен ссылаться на `Core` или `Runtime`:** обе DLL (`runtime\Dd2RadminCoop.Core.dll` и `runtime\Dd2RadminCoop.Runtime.dll`) загружаются из `byte[]` через `HotReloadLoader` с переименованием сборок через `Mono.Cecil` (`_hr{N}`). При hot-reload `HarmonyInstance.UnpatchSelf()` снимает все патчи, а состояние сессии и активная песочница Гостя переносятся через `carryover`-словарь.

### Ввод, Пауза и определение UI-контекста
- **Используйте только `CoopInput` (`UI/CoopInput.cs`)** (`Unity.InputSystem`), никогда legacy `UnityEngine.Input`.
- **Пауза `Esc` отключена в коопе:** `PauseSuppressionPatch` перехватывает `Assets.Code.Presentation.GameSpeedMgr.SetPauseActive(bool)` и блокирует `active = true`, когда `Net.IsPartnerConnected`.
- **Ложные срабатывания видимости UI:** `AcademicViewUiBhv` в бою всегда остаётся `activeInHierarchy == true` — проверяйте именно свойство `academic.IsActive`, а не `FindObjectOfType` + `activeInHierarchy`.
- Текущую сцену/режим игры определяйте через `ProfileCheckpointCoordinator.GetCurrentGameMode()`.

### Безопасность песочницы сохранений Гостя и защита загрузки (НЕ НАРУШАТЬ)
- `SaveSandboxPatch` перехватывает `SaveUtils.SAVE_PARENT_DIR` и перенаправляет `RunSaveLocation.DEFAULT` / `BACKUP` в `<Application.persistentDataPath>/Dd2RadminCoop/guest`.
- **Запрещено** распаковывать чекпоинты Хоста, если песочница Гостя (`SaveSandboxPatch.IsSandboxActive`) не активна. При любом выходе/обрыве у Гостя обязательно вызывается `SaveSandboxPatch.DeactivateGuestSandboxAndRestorePersonalProfile()`.
- **Ванильный баг `ValleyIntro` (`LoadingSafetyPatch`):** при загрузке сохранений из вступительной долины (где нет `doom_manager.json`) `RunValues.GetMaxValue(RunValueType.DOOM)` возвращает `float.MaxValue`, что при `RoundToInt` переполняется в `-2147483648` и роняет `DoomMeterWidgetBhv.UpdateMaxDoomObjects()` с `ArgumentOutOfRangeException` → бесконечная загрузка. Не удаляйте `LoadingSafetyPatch`!
- **Тайминг `SaveTransferLoadedAck` и троттлинг `ReturnToMainMenu`:**
  - Гость отправляет `SaveTransferLoadedAck` только **после** фактической загрузки в игровую сцену (`IsInPlayableCampaignMode(mode)`), а не в момент вызова `OnContinueGameType`.
  - В `ProfileCheckpointCoordinator` вызов `ReturnToMainMenuCleanly()` обязан быть затроттлен (`>= 3 с`) и должен закрывать активный `StoryBhv.EndStory()` (класс `Assets.Code.Story.StoryBhv` — `internal`, обращайтесь через `AccessTools.TypeByName` + `Traverse`).

### Архитектура v2 (действует в `main`, протокол `v17`) — ОБЯЗАТЕЛЬНЫЕ ПРАВИЛА
- **Вкладки и UI-окна всегда асинхронны:** `WindowTabSyncController`, `TabSyncCoordinator`, `SpendApprovalQueue`, `PingOverlayManager` и чекбокс `FullSyncMode` **удалены**. `SessionRules.Normalize()` принудительно закрепляет асинхронный режим. Синхронизируются только **значения** через `Intent → Host validates (FirstWinsArbiter) → StateSlice / RunValues`.
- **Пинги удалены:** роль живого указателя выполняет **постоянно отображаемый курсор напарника** (`PartnerCursorOverlay`).
- **Визуально в реальном времени синхронизируются:**
  1. Поездка на дилижансе (поток `25 Гц` из `FixedUpdate` + адаптивный джиттер-буфер `CoachMotionSmoother`, кинематический `m_body`) и сбитый дорожный мусор.
  2. Переходы сцен и дорожные остановки (`SceneTransitionController` / `TransitionCoordinator`); глобальные переходы (`Embark`, выбор главы, выход из Алтаря/Перекрёстка) может запускать **любой игрок** («первый успел»). Если Хост уже внутри остановки (лут/диалог), Гость после реконнекта автоматически входит в узел (`TryTriggerEnterNodeInteractNow()`).
  3. Бой (`2+2` по `ActorGuid` + `AFK`-делегация): все анимации, статусы, токены, порядок ходов; **выбранный навык** персонажа владельца отображается у обоих (`CombatSkillPreview` + `EventSkillSelectionChanged.Trigger(..., false, false)`). Не-владелец не может выбирать навыки чужого героя; при включённом `AFK` превью работает для обоих игроков.
- **Свободные траты и выборы:**
  - Валюты и очки мастерства (`HERO_UPGRADE_POINTS` с дебаунсом `0.15 с` на Хосте) тратят **оба свободно** («первый успел»).
  - Развилки и дорожные события: **первый клик решает**; при одновременном клике побеждает Хост.
  - Святилище Размышлений: играет **только владелец героя** (или AFK-напарник), второй наблюдает.
- **Самовосстановление и реконнект:**
  - На каждое подключение Хост выдаёт новый `SessionEpoch` в `HelloHandshake` (Гость не отправляет пакеты и не триггерит `PartnerConnected` до получения `epoch != 0`).
  - Замещение подвисшего пира при быстром реконнекте (совпадает имя/IP либо старый пир молчит `>= 2 с`) вместо «Комната уже занята».
  - Единый `ResetForNewSession()` сбрасывает все координаторы, арбитр, очереди и `DelayLock`.
  - При входе/реконнекте Гостя в `COMBAT` (в т.ч. `MAIN_MENU -> COMBAT`) на Хосте включается замок *«Ожидание загрузки напарника в бой...»* (таймаут `18 с`, кнопка отмены).
  - Сверка FNV-1a хешей 5 доменов (`RngState`, `PartyState`, `EconomyAndInventory`, `MapAndRoadState`, `CombatState`) в `DomainSyncService` (используйте `ReadCurrentRunSeed()`, а не `ActiveRunSeed`, для `MapAndRoadState`).
- **Проверенные паттерны кооп-моддинга Unity (Nitrox / RimWorld MP / HKMP):**
  1. **Тонкие Harmony-адаптеры:** патчи переводят «метод игры → сетевое намерение/событие», не смешивая логику сети с UI.
  2. **Никаких оптимистичных локальных списаний валют/очков мастерства на Госте:** мутирует только Хост, затем рассылается авторитетное значение (`RunValues` / `StateSlice`).
  3. **Синхронизировать *итог*, а не клик по модалке:** если подтверждающее окно «Вы уверены?» не открыто у получателя, закрывать/выполнять базовое действие напрямую (`CommonUiBhv.HideLoot()`, `EmbarkUiBhv.OnEmbark()`), а не тихо пропускать команду.
- **Вкладка «3. Разработчик» (`F8`):** доступна и Хосту, и Гостю (для ручного `HotReload`); хостовые dev-сценарии/сейвы внутри вкладки скрыты для Гостя.
- **Непроверенные и рискованные места:** см. [plan.md](plan.md).

### Критические тонкости `IronCrown.dll` (`v2.04.85095`) — проверенные грабли
1. **`RandomContainer` (`s_Saved` и `s_Unsaved`):**
   - `RandomContainer.SaveToJson()` — **статический** метод, который сохраняет **ТОЛЬКО `s_Saved`** (игнорируя `s_Unsaved`, используемый в боевых расчётах!).
   - `RandomContainer.LoadFromJson(jObj, true)` (`copyInitialMapToRandom = true`) **затирает `m_randomMap` пустым `m_initialRandomMap`** (`[DontSerializeToJsonAttribute]`)!
   - **Правильный способ** (см. `SoftJsonResyncService.CaptureRandomContainersJson` / `ApplyRandomContainersJson`): вызвать `SaveCurrentState()` на `s_Saved` и `s_Unsaved`, сериализовать **оба** через `JsonSerializationUtils.PerFieldToJson`, применить через `JsonSerializationUtils.PerFieldApplyTo`, сбросить `m_currentStateIdentifierContainer = null` и синхронизировать поля `s0..s3` структуры `UnityEngine.Random.state`.
2. **Бой (`CombatAndShrineSyncController`):**
   - **`SetCombatScenarioPrefix` ОБЯЗАН проверять `if (isLoad) return true;`** — при загрузке боевого чекпоинта сценарий уже лежит в сейве; его откладывание вызывает `NullReferenceException` в `GameTypeMgr.OnGameModeEnterStart` и ломает сцену Гостя.
   - Прикрепляйте `RngBundleCompressed` в **Prefix** `EventSkillTargetSelected.Trigger` (ДО расчёта урона/крита/дебаффов), рассылайте `CombatTurnRngSync` на входе в `START_TURN` и ставьте барьер ожидания `BattleTurnOrder` у Гостя на `(cur == BattleState.BEFORE_TURN || cur == BattleState.START_TURN)`.
3. **Дилижанс (`StageCoachVehicleControlBhv`):**
   - В DD2 два `Rigidbody`: `m_body` (корень `StageCoachVehicleControlBhv.transform` — **лошади + якорь камеры**, **строго `isKinematic = true`**!) и `m_coachRigidbody` (доступно через ленивый геттер `vehicle.VehicleRigidbody` — **динамическая повозка сзади**, связанная Joint'ом).
   - **НИКОГДА не выставляйте `m_body.isKinematic = false`!** У `m_body` нет коллайдера опоры под землю — при отключении кинематики гравитация мгновенно роняет лошадей и камеру сквозь пол (~640 м → `Horses are too far away from coach, resetting coach`), и дилижанс перестаёт ехать.
   - `SetInputBlockingControlReason(string)` задаёт **только текст тултипа** (`m_noInputReasonLocKey`) и не отключает управление. Реально ввод пассажира блокируется Postfix-патчем на `StageCoachVehicleControlBhv.get_IsPlayerInputEnabled` (`__result = false`) + обнулением `m_state.SetSpeed(0f) / SetTurnSpeed(0f)` в `FixedUpdate` Prefix.
   - **Нельзя возвращать `false` из `FixedUpdate()` у пассажира** (иначе замирают наклон лошадей и расчёт камеры вдоль дороги). Оставляйте `FixedUpdate()` работать, двигайте кинематический `m_body` (и при телепорте/дрейфе `vehicle.VehicleRigidbody`) в `Postfix`, и передавайте `GetSpeedRatio()` / `GetTurnSpeedRatio()` в `HorseBhv.SetSpeedRatio` / `SetTurnSpdRatio`.
4. **Перекрёсток (`HeroSelectBhv`):**
   - Помимо `SetHeroSelection` обязательно перехватывайте `SwapActorGuidsAtRosterIndexes` (перетаскивание), `AddToFirstPossibleSlot`, `ClearRosterIndex` и `ClearRosterSlotWithActorGuid`, рассылая полный 4-слотовый снимок `CrossroadsFullRosterSync`.
5. **События в пути (`StoryCalculation` / `StoryStateMachine`):**
   - `StoryCalculation.GenerateStoryChoices` имеет 2 перегрузки — патчите явно `Type.EmptyTypes` (`GenerateStoryChoices()`).
   - Синхронизируйте словарь `m_StoryChoices` (`LibraryStoryChoice.LibraryStoryChoiceInstance.TryGetLibraryElement(id, out def)`) через `StoryChoicesSync` до выхода Гостя из `StoryState.START`, чтобы на обоих экранах были одинаковые герои/выборы (`Hoverable == true`).
6. **HarmonyX-патчи и рекурсия:**
   - Всегда используйте флаги-гарды (`_applyingRemote`, `_applyingForkDecision`, `_applyingPartyOrder`, `_forcingRoadEvent`, `_bypassScenarioPrefix` в `try / finally`) и `AccessTools.FieldRefAccess<T, F>` для частых полей. Никогда не угадывайте имена в `IronCrown.dll` — проверяйте их через `Mono.Cecil`.

### Сетевой протокол (`PacketProtocol.cs`, `ProtocolVersion = 17`)
- Каналы LiteNetLib (`ProtocolConstants.TotalChannels = 4`):
  - `0` (`ChannelReliableOrdered`) — геймплейные команды, `SessionRules`, `SceneTransition*`, `DomainDigestReport` / `DomainResyncRequest`, `StoryChoicesSync`, `PartyOrderSync`, `HospitalServiceCommand`, `Combat*`, мягкий JSON-ресинк, `ForceSyncRequest`, `SyncDelayLockState`, `DevCleanReloadNotice`, `DevTriggerEvent`.
  - `1` (`ChannelCoachSequenced`) — координаты и скорость дилижанса (`CoachTransformStream`, `25 Гц` в движении / `5 Гц` на стоянке, дренируется в `FixedUpdate` через `DrainCoachPackets`).
  - `2` (`ChannelBulkAndPings`) — чанки архивов чекпоинтов профиля и `CombatSkillPreview` (визуал выбранного навыка в бою).
  - `3` (`ChannelCursorSequenced`) — телеметрия указателя напарника (`CursorTelemetry`, `~18 Гц`, отдельный `Sequenced`-канал, чтобы не сбрасывать пакеты дилижанса).
- Все пакеты (кроме `HelloHandshake`) автоматически несут `SessionEpoch` в `CoopNetworkTransport.SendInternal`.
- При изменении формата пакетов соблюдайте строгую симметрию `Write`/`Read`, поднимайте `ProtocolConstants.ProtocolVersion`, обрабатывайте новый `PacketType` в `Dd2RadminCoopRuntime.OnPacketReceived` и добавляйте тест в `CoreCoopMechanicsTests.cs`.

---

## 4. Соглашения по коду, версиям и локализации

- **Свойства C#:** `LangVersion: latest`, `Nullable: disable`, `ImplicitUsings: disable`, `Deterministic: true`.
- **Язык:**
  - Имена типов, методов, переменных, пространств имён и технические комментарии в коде — на **английском**.
  - Пользовательский интерфейс (`CoopUiController`, `PartnerCursorOverlay`), тосты, описания настроек `PluginSettings`, ключевые логи, `README.md` и `patches.md` — на **русском**.
- **Синхронизация версий:** при релизе новой версии обновляйте номер версии синхронно в:
  1. `src/Dd2RadminCoop.Core/Dd2RadminCoop.Core.csproj` (`<Version>`)
  2. `src/Dd2RadminCoop.Plugin/Dd2RadminCoop.Plugin.csproj` (`<Version>`)
  3. `src/Dd2RadminCoop.Runtime/Dd2RadminCoop.Runtime.csproj` (`<Version>`)
  4. `src/Dd2RadminCoop.Plugin/Dd2RadminCoopPlugin.cs` и `src/Dd2RadminCoop.Runtime/Dd2RadminCoopRuntime.cs` (`PluginVersion`)
  5. `README.md` и `patches.md`
- **Конфиг и порты по умолчанию:** `BepInEx\config\com.dd2radmincoop.mod.cfg`, UDP `26952` (игра) и UDP `26953` (автопоиск Radmin `26.x.x.x`). Не меняйте `PluginGuid` (`com.dd2radmincoop.mod`) и порты по умолчанию без веской причины.
