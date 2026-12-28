# DD2 Radmin Co-op

Кооперативный мод на **2 игроков (2 + 2 героя)** для **Darkest Dungeon II (`v2.04.85095`)** на базе **BepInEx 5**, **HarmonyX** и **LiteNetLib (UDP)**. Предназначен для совместного прохождения режима **Экспедиций (Confessions)** через виртуальную локальную сеть **Radmin VPN (`26.x.x.x`)** или обычную LAN.

- **Актуальная версия мода:** `v1.3.3` (протокол `v17`)
- **Поддерживаемая версия игры:** `Darkest Dungeon II v2.04.85095` (Windows, x64, Mono)
- **Репозиторий и релизы:** [github.com/Cassex/dd2-radmin-coop](https://github.com/Cassex/dd2-radmin-coop)

---

## Оглавление

1. [Описание и возможности](#описание-и-возможности)
2. [Технологический стек](#технологический-стек)
3. [Архитектура](#архитектура)
4. [Требования к установке](#требования-к-установке)
5. [Инструкция по установке](#инструкция-по-установке)
6. [Инструкция к игре](#инструкция-к-игре)
7. [Лицензии](#лицензии)

---

## Описание и возможности

**DD2 Radmin Co-op** превращает одиночную кампанию *Darkest Dungeon II* в совместную игру для двоих. Хост выступает авторитетным сервером и хранит прогресс профиля, а Гость подключается по UDP в изолированной песочнице сохранений и управляет двумя собственными героями отряда.

### Ключевые возможности

- **Автопоиск комнат в Radmin VPN (`26.x.x.x`):** Гость открывает меню по **`F8`**, видит комнату Хоста в списке найденных комнат и подключается в один клик (также доступно ручное подключение по IP-адресу).
- **Изолированная песочница сохранений Гостя:** все кооп-данные Гостя перенаправляются в `%USERPROFILE%\AppData\LocalLow\RedHook\Darkest Dungeon II\Dd2RadminCoop\guest`. Личный одиночный профиль Гостя **не изменяется** и безопасно восстанавливается при выходе из сессии (включая защиту при закрытии игры). Весь прогресс кампании (Свечи Надежды, Алтарь, открытые главы Святилищ) хранится у Хоста.
- **Совместный старт с Алтаря Надежды и Перекрёстка:** общая трата Свечей Надежды на Алтаре, выбор Исповеди с двойной подписью (с кнопкой «Отмена»), синхронный выход с Алтаря и распределение 4 слотов отряда **2 + 2** на Перекрёстке (каждый выбирает своих 2 героев, их Пути и 5 стартовых боевых навыков).
- **Синхронное вождение дилижанса и передача руля (`F7`):** физику дилижанса и сбор дорожного мусора рассчитывает активный водитель с трансляцией координат и скорости пассажиру (`25 Гц` в `FixedUpdate` с адаптивным буфером интерполяции), при этом у пассажира подавлен таймерный дрейф реплик/стресса. Передавать и возвращать руль можно на лету клавишей **`F7`** или кнопкой в мини-HUD.
- **Бой `2 + 2`, Святилища Размышлений и режим `AFK`:**
  - Строгая привязка героев к владельцам по `ActorGuid` (сохраняется при любых перестановках рядов).
  - Авторитетная синхронизация сценария боя (`CombatScenarioData`), порядка ходов (`BattleTurnOrder`) и RNG от Хоста к Гостю.
  - Превью выбранного навыка союзника в реальном времени (не-владелец нажимать чужие навыки не может; при включённом `AFK` превью работает для обоих игроков).
  - В Святилище Размышлений сюжетную главу и мини-бой проходит владелец выбранного героя (контекст Святилища сохраняется при реконнекте).
  - Режим **`AFK`** позволяет временно передать управление своими двумя героями напарнику без прерывания сессии (при обрыве связи Хост также автоматически получает контроль над всеми 4 героями до возвращения Гостя).
- **Свободные действия в Трактире и в пути:** оба игрока могут покупать/продавать предметы, тратить Свечи Надежды и очки мастерства, выбирать варианты на развилках и в дорожных событиях, а также запускать выезд (`Embark`). При одновременном клике побеждает первый (при ничьей — Хост).
- **Живой курсор напарника:** плавная трансляция курсора (`~18 Гц` по отдельному UDP-каналу) с адаптацией под разные разрешения экрана и бейджем открытой вкладки рядом со стрелкой. Можно скрыть локально в `F8`.
- **Отключение паузы по `Esc`:** открытие меню `Esc` в кооперативе не останавливает время, физику дилижанса и бой — можно спокойно менять настройки звука и графики.
- **Умный реконнект (`SessionEpoch`), доменные хеши и самовосстановление:**
  - Каждое подключение получает новый случайный ненулевой `SessionEpoch` (устаревшие пакеты отбрасываются автоматически).
  - Сверка FNV-1a хешей 5 доменов (`RngState`, `PartyState`, `EconomyAndInventory`, `MapAndRoadState`, `CombatState`) с авто-догоном через сжатые JSON-патчи прямо внутри текущей сцены.
  - Защита входа/реконнекта в бой (оверлей ожидания загрузки напарника с кнопкой отмены), автоповтор при сбое сборки архива сейва и Watchdog-автодогон.
  - Автоматический вход Гостя в открытую дорожную остановку (лут/диалог) при реконнекте, когда Хост уже внутри.
- **Защита личных данных и авторитет Хоста:** атомарная `.staging`-распаковка чекпоинтов с лимитами размеров и чанков, строгая проверка отправителя и владения героями на Хосте, валидация сетевых пакетов.

---

## Технологический стек

| Слой | Технологии и библиотеки |
|---|---|
| **Язык и целевые платформы** | C# (`LangVersion: latest`), `.NET Standard 2.1` (`Core`, `Plugin`, `Runtime`), `.NET 8.0` (сборка и тесты) |
| **Движок и целевая сборка игры** | Unity (Mono, Windows x64), `Darkest Dungeon II` (`IronCrown.dll`, `UnityEngine.*`, `Unity.InputSystem`, `Unity.TextMeshPro`) |
| **Фреймворк моддинга** | [BepInEx 5](https://github.com/BepInEx/BepInEx) (`5.4.23.x`, win_x64), [HarmonyX](https://github.com/BepInEx/HarmonyX) (`0Harmony.dll`) |
| **Сетевой транспорт** | [LiteNetLib](https://github.com/RevenantX/LiteNetLib) `v1.0.1-1` (UDP, 4 канала доставки; встроен из исходников в `third_party/LiteNetLib`) + UDP LAN/Radmin broadcast discovery |
| **Сериализация и синхронизация** | `Newtonsoft.Json` (мягкие `JObject`-патчи), бинарный протокол `v17` (`NetDataWriter`/`NetDataReader`), чанковая пересылка архивов сейвов, FNV-1a хэширование состояния |
| **Интерфейс и ввод** | Unity `IMGUI` (окно `F8`, мини-HUD, указатель напарника, тосты, оверлей блокировки при задержке) + `Unity.InputSystem` |
| **Тестирование и деплой** | `xUnit`, `Microsoft.NET.Test.Sdk` (`28` тестов ядра), PowerShell (`tools/deploy.ps1`, поддержка `-HotReload`) |

---

## Архитектура

Решение разделено на три основных модуля: чистое ядро `Core` без зависимостей от Unity, тонкий загрузчик `Plugin` (BepInEx 5) и перезагружаемый рантайм `Runtime` с HarmonyX-патчами игры, плюс отдельный проект автотестов.

```mermaid
flowchart TD
    subgraph Client["Darkest Dungeon II (Unity Mono + BepInEx 5)"]
        Game["IronCrown.dll / Игровые менеджеры\n(SaveUtils, RandomContainer, CombatBhv, DrivingSimulationBhv, Inn)"]
        subgraph Plugin["Dd2RadminCoop.Plugin (Bootstrapper)"]
            Loader["Dd2RadminCoopPlugin + HotReloadLoader\n(загрузка Core+Runtime из памяти через Mono.Cecil)"]
        end
        subgraph Runtime["Dd2RadminCoop.Runtime (.NET Standard 2.1)"]
            Orchestrator["Dd2RadminCoopRuntime\n(оркестратор, смена режимов, Watchdog, DelaySyncLock)"]
            CoreSync["Sync/Core\nSaveSandboxPatch • DeterministicRngPatch • LoadingSafetyPatch\nProfileCheckpointCoordinator • SoftJsonResyncService • DomainSyncService"]
            StageSync["Sync/Campaign • Road • Combat • Inn\n(HarmonyX-патчи и контроллеры этапов)"]
            UI["UI & Config\nCoopUiController (F8 / HUD) • PartnerCursorOverlay • CoopInput"]
        end
        subgraph Core["Dd2RadminCoop.Core (.NET Standard 2.1)"]
            Domain["Domain\nSessionRules • FirstWinsArbiter • TransitionCoordinator\nHeroOwnershipRegistry • DomainStateDigest"]
            Proto["Protocol & Serialization\nPacketProtocol v17 • SaveArchiveBundler • StateHasher"]
            Net["Network\nCoopNetworkTransport (LiteNetLib UDP: 26952)\nRadminLanDiscovery (UDP: 26953)"]
        end
    end

    Game <-->|"HarmonyX Prefix/Postfix/Finalizer & FieldRef"| CoreSync
    Game <-->|"HarmonyX патчи и вызовы модели"| StageSync
    Loader --> Orchestrator
    Orchestrator --> CoreSync
    Orchestrator --> StageSync
    Orchestrator --> UI
    Orchestrator <--> Domain
    Orchestrator <--> Net
    CoreSync --> Proto
    Net <-->|"Radmin VPN (26.x.x.x) / LAN\nUDP 26952 & 26953"| Peer["Второй игрок\n(Хост ⇄ Гость)"]
```

### Сетевая и синхронизационная модель

- **Авторитетный Хост (Host-Authoritative):** Хост владеет эталонным сохранением кампании, правилами сессии (`SessionRules`), арбитром `FirstWinsArbiter`, сценариями боя (`CombatScenarioData`) и порядком ходов (`BattleTurnOrder`).
- **4-канальный UDP-транспорт (`LiteNetLib`, порт `26952`, протокол `v17` с `SessionEpoch`):**
  - Канал `0` (`ReliableOrdered`): команды боя, кампании, Трактира, переходы сцен, доменные хеши, правила и JSON-патчи.
  - Канал `1` (`Sequenced`): высокочастотный стрим положения/поворота/скорости дилижанса (`CoachTransformStream`, `25 Гц` в движении / `5 Гц` на стоянке, выделенная очередь `FixedUpdate`).
  - Канал `2` (`BulkAndPings`): чанки архивов чекпоинтов профиля и пинги/служебные сообщения.
  - Канал `3` (`CursorSequenced`): телеметрия живого указателя напарника (`CursorTelemetry`, `~18 Гц`).
- **Автопоиск Radmin VPN (порт `26953`):** Хост рассылает маячки раз в `1.5 с` с приоритетом интерфейса подсети `26.x.x.x`; Гость отправляет probe-запрос при открытии меню `F8` или по кнопке **«Искать»**.
- **Двухуровневая защита от рассинхрона:**
  1. **Профилактика:** детерминированные потоки `RandomContainer` от сида забега (`DeterministicRngPatch`), синхронизация `m_NextActorGuid` и авторитетная рассылка `CombatScenarioData`/`BattleTurnOrder`.
  2. **Восстановление:** сверка FNV-1a хешей 5 доменов (`DomainSyncService`) и дайджестов (`SoftJsonResyncService`) → мягкий JSON-патч на месте без выхода из сцены; при критическом расхождении — автоматическая (Watchdog) или ручная пересылка чекпоинта профиля (`ProfileCheckpointCoordinator`).

### Структура репозитория

```text
dd2-radmin-coop/
├── Dd2RadminCoop.sln
├── Directory.Build.props
├── patches.md
├── src/
│   ├── Dd2RadminCoop.Core/            # Чистое сетевое и доменное ядро (без зависимостей от Unity)
│   │   ├── Domain/                    # SessionRules, FirstWinsArbiter, TransitionCoordinator, HeroOwnershipRegistry, DomainStateDigest
│   │   ├── Network/                   # CoopNetworkTransport (LiteNetLib), RadminLanDiscovery
│   │   ├── Protocol/                  # PacketProtocol v17 (типы пакетов и бинарная сериализация)
│   │   └── Serialization/             # SaveArchiveBundler, SaveChunkAssembler, StateHasher (FNV-1a)
│   ├── Dd2RadminCoop.Plugin/          # Тонкий Bootstrapper BepInEx 5 и HotReloadLoader (Mono.Cecil)
│   └── Dd2RadminCoop.Runtime/         # Перезагружаемый рантайм и HarmonyX-патчи для IronCrown.dll
│       ├── Config/                    # PluginSettings (com.dd2radmincoop.mod.cfg)
│       ├── Sync/Core/                 # SaveSandboxPatch, DeterministicRngPatch, LoadingSafetyPatch, ProfileCheckpointCoordinator, SoftJsonResyncService, DomainSyncService
│       ├── Sync/Campaign/             # AltarAndCrossroadsSyncController
│       ├── Sync/Road/                 # StagecoachAndRoadSyncController
│       ├── Sync/Combat/               # CombatAndShrineSyncController
│       ├── Sync/Inn/                  # InnAndEconomySyncController
│       └── UI/                        # CoopUiController (F8 / HUD), PartnerCursorOverlay, CoopInput
├── tests/
│   └── Dd2RadminCoop.Core.Tests/      # Юнит- и UDP loopback-тесты (xUnit, .NET 8, 20 тестов)
├── third_party/
│   └── LiteNetLib/                    # Встроенные исходники LiteNetLib v1.0.1-1 (MIT)
└── tools/
    ├── deploy.ps1                     # Сборка Release + тесты + деплой Bootstrapper и runtime\ (-HotReload)
    └── launch_local_test.ps1          # Локальный тест 2 окон рядом на одном ПК
```

---

## Требования к установке

Выполняются на компьютерах **обоих игроков** (Хоста и Гостя):

| Требование | Версия / детали |
|---|---|
| **Игра** | **Darkest Dungeon II `v2.04.85095`** (Windows, 64-бит, Mono). **Версия должна строго совпадать у обоих игроков** — проверить её можно в главном меню игры. |
| **ОС** | Windows 10 / 11 (64-бит). |
| **Загрузчик модов** | **BepInEx `5.4.23.x` (`win_x64`)** — строго ветка 5.x (BepInEx 6 не поддерживается). |
| **Виртуальная сеть** | **Radmin VPN** (оба игрока в одной сети с адресами `26.x.x.x`) либо общая локальная сеть (LAN). |
| **Сеть и Брандмауэр** | Разрешён входящий/исходящий UDP-трафик для `Darkest Dungeon II.exe` на портах **`26952`** (игра) и **`26953`** (автопоиск комнат). |
| **Версия мода** | У обоих игроков должна быть установлена **одинаковая версия** `DD2 Radmin Co-op`. |
| **Для сборки из исходников** *(опционально)* | **.NET 8 SDK** (`dotnet --version`). Игрокам, ставящим готовый релиз, SDK не нужен. |

---

## Инструкция по установке

Установку выполняют **оба игрока**.

### Способ 1. Ручная установка готового релиза (рекомендуется для игроков)

#### Шаг 1. Установите BepInEx 5 (если ещё не установлен)

1. Скачайте архив **`BepInEx_win_x64_5.4.23.x.zip`** со страницы [релизов BepInEx](https://github.com/BepInEx/BepInEx/releases) (именно **`win_x64`** версии **`5.4.23.*`**).
2. Откройте корневую папку игры (где расположен `Darkest Dungeon II.exe`).
3. Распакуйте содержимое архива рядом с `Darkest Dungeon II.exe` (появятся `winhttp.dll`, `doorstop_config.ini` и папка `BepInEx`).
4. Запустите игру один раз до главного меню и закройте её — BepInEx автоматически создаст папки `BepInEx\plugins`, `BepInEx\config` и лог `BepInEx\LogOutput.log`.

#### Шаг 2. Установите DD2 Radmin Co-op

1. Скачайте актуальный архив **`DD2_Radmin_Coop_v*.zip`** со страницы [Releases](https://github.com/Cassex/dd2-radmin-coop/releases/latest).
2. Распакуйте архив мода в корневую папку игры с заменой / слиянием папки `BepInEx`.
3. Убедитесь, что структура файлов выглядит так:
   ```text
   <Папка с игрой>\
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

#### Шаг 3. Проверьте запуск и Брандмауэр Windows

1. Запустите `Darkest Dungeon II.exe`.
2. В верхней части экрана должна появиться плашка **`DD2 Radmin Co-op`**, а по нажатию **`F8`** должно открываться окно мода.
3. В файле `BepInEx\LogOutput.log` должна появиться строка:
   ```text
   [Info   :DD2 Radmin Co-op] [Dd2RadminCoop] Loaded DD2 Radmin Co-op v1.3.3 (generation #1). Press F8 in-game to open the Radmin Co-op menu.
   ```
4. При первом создании комнаты Windows запросит разрешение Брандмауэра для `Darkest Dungeon II.exe` — отметьте **«Частные сети» и «Публичные сети»** и нажмите **«Разрешить доступ»**.

---

### Способ 2. Сборка из исходников и автодеплой (для разработчиков)

Требуется установленный **.NET 8 SDK** и предварительно распакованный **BepInEx 5** в папке игры:

```powershell
# 1. Клонируйте репозиторий
git clone https://github.com/Cassex/dd2-radmin-coop.git
cd dd2-radmin-coop

# 2. Сборка Release + прогон xUnit-тестов + копирование Bootstrapper и runtime\ в игру:
powershell -ExecutionPolicy Bypass -File .\tools\deploy.ps1 -GameDir "C:\Games\Darkest Dungeon II"

# 2b. Горячая перезагрузка при запущенных окнах DD2 (если включён Режим разработчика в F8):
powershell -ExecutionPolicy Bypass -File .\tools\deploy.ps1 -HotReload -GameDir "C:\Games\Darkest Dungeon II"

# Или по отдельности (сборка и тесты):
dotnet build .\Dd2RadminCoop.sln -c Release -p:DD2GameDir="C:\Games\Darkest Dungeon II"
dotnet test .\tests\Dd2RadminCoop.Core.Tests\Dd2RadminCoop.Core.Tests.csproj -c Release
```

---

## Инструкция к игре

### 1. Подключение через Radmin VPN

1. **Объединитесь в сеть Radmin VPN:** один игрок выбирает *Сеть → Создать сеть*, второй — *Сеть → Присоединиться к сети*. У обоих должны отображаться активные IP-адреса `26.x.x.x`.
2. Оба игрока запускают **Darkest Dungeon II (`v2.04.85095`)** и нажимают **`F8`**.
3. На вкладке **«1. Подключение (Radmin VPN)»** каждый указывает своё имя.
4. **Хост** нажимает **«Создать комнату»**.
5. **Гость** видит комнату Хоста в списке *«Найденные комнаты в сети Radmin VPN»* (можно нажать **«Искать»**) и жмёт **«Войти»**. Если широковещательный поиск заблокирован — введите IP `26.x.x.x` Хоста вручную и нажмите **«Подключиться по IP»**.
6. **Хост** запускает новую Экспедицию (вход на **Алтарь Надежды**) или нажимает **«Продолжить»** — игра Гостя автоматически включит песочницу сохранений, скачает чекпоинт Хоста и загрузится в ту же сцену.

### 2. Как проходит совместная Экспедиция

- **Алтарь Надежды и Перекрёсток:**
  - На Алтаре оба игрока могут тратить Свечи и выбирать Исповедь (подпись главы с кнопкой «Отмена»).
  - На Перекрёстке 4 слота делятся по схеме **2 + 2** (переназначить пары можно в `F8 → 2. Герои, Правила и Синхр.`). Каждый выбирает своих героев, их Пути и 5 стартовых навыков.
- **Дорога и дилижанс:**
  - По умолчанию дилижансом управляет Хост. В любой момент любой игрок может нажать **`F7`** (или кнопку **«⇄ Руль (F7)»** в мини-HUD), чтобы передать или забрать руль.
  - На развилках и в дорожных событиях выбор может сделать любой игрок («первый успел»).
- **Бой и Святилища Размышлений:**
  - В HUD отображается, чей сейчас ход. Каждый игрок управляет строго своими 2 героями (выбранный навык подсвечивается и у напарника).
  - Если нужно отойти от ПК, нажмите **`AFK`** в мини-HUD — напарник временно сможет ходить за ваших героев.
- **Трактир и экономика:**
  - Покупки в Лавке, использование предметов трактира, Госпиталь, экипировка и прокачка у Тренера навыков синхронизируются на лету.
- **Завершение сессии:**
  - Для выхода используйте кнопку **«Отключиться от сессии»** в меню `F8` (либо закройте игру) — у Гостя безопасно выключится песочница и вернутся его личные одиночные сохранения.

### 3. Горячие клавиши, управление и настройки

| Действие / Элемент | Назначение |
|---|---|
| **`F8`** | Открыть / скрыть окно `DD2 Radmin Co-op` (подключение, герои и правила, синхронизация, вкладка разработчика) |
| **`F7`** *(или «⇄ Руль (F7)» в мини-HUD)* | Передать / вернуть управление дилижансом |
| **Кнопка `AFK`** *(в мини-HUD)* | Временно передать / вернуть управление своими 2 героями напарнику |
| **«⟳ Синхронизация» / «⟳ Перезагрузка»** *(в `F8 → вкладка 2`)* | Мягкое выравнивание состояния либо полная перезагрузка чекпоинта Хоста |
| **`BepInEx\config\com.dd2radmincoop.mod.cfg`** | Конфигурация мода: имя игрока, последний IP, UDP-порты (`26952` / `26953`), хоткеи (`F8` / `F7`), таймаут, отображение HUD, курсора, логов и режима разработчика |

### 4. Частые проблемы и решения

- **Гость не видит комнату в списке Radmin VPN:** убедитесь, что оба в одной сети Radmin VPN (зелёный статус), Брандмауэр Windows разрешает UDP-порты `26952`/`26953` для `Darkest Dungeon II.exe`, либо подключитесь вручную по IP `26.x.x.x` Хоста.
- **Мелкое расхождение HP, стресса или инвентаря:** откройте `F8 → 2. Герои, Правила и Синхр.` и нажмите **«⟳ Синхронизация»**.
- **Гость застрял на другом экране/сцене:** подождите несколько секунд (сработает встроенный Watchdog) или нажмите **«⟳ Перезагрузка»** в `F8`.
- **Мод не открывается по `F8`:** проверьте в `BepInEx\LogOutput.log`, что установлена именно `Darkest Dungeon II v2.04.85095` и 64-битный `BepInEx 5.4.23.x`, а файлы мода лежат в `BepInEx\plugins\Dd2RadminCoop\` (с подпапкой `runtime\`).

---

## Лицензии

### Исходный код проекта

- **DD2 Radmin Co-op** — открытый неофициальный фанатский мод для *Darkest Dungeon II* ([github.com/Cassex/dd2-radmin-coop](https://github.com/Cassex/dd2-radmin-coop)).

### Сторонние компоненты и зависимости

| Компонент | Назначение | Лицензия |
|---|---|---|
| [LiteNetLib](https://github.com/RevenantX/LiteNetLib) (`v1.0.1-1`) | UDP-транспорт, встроен в исходниках (`third_party/LiteNetLib`) | **MIT License** — см. [third_party/LiteNetLib/LICENSE.txt](third_party/LiteNetLib/LICENSE.txt) (Copyright © 2025 Ruslan Pyrch) |
| [BepInEx 5](https://github.com/BepInEx/BepInEx) | Внешний загрузчик плагинов Unity Mono (устанавливается пользователем отдельно) | **LGPL-2.1 License** |
| [HarmonyX](https://github.com/BepInEx/HarmonyX) | Рантайм-патчинг .NET-методов (поставляется в составе BepInEx 5) | **MIT License** |
| [xUnit.net](https://github.com/xunit/xunit) / `Microsoft.NET.Test.Sdk` | Модульные и интеграционные тесты (только для разработки) | **Apache-2.0** / **MIT License** |

### Правовая оговорка

> Это неофициальный фанатский проект, не связанный с **Red Hook Studios** и не одобренный ею. *Darkest Dungeon II* является зарегистрированной торговой маркой Red Hook Studios. Для совместной игры каждому игроку необходима собственная копия игры. **Radmin VPN** является сторонним программным обеспечением (Famatech) и не входит в состав мода.
