# История версий и план развития — DD2 Radmin Co-op

Целевая версия игры: **Darkest Dungeon II `v2.04.85095`** (Windows x64, Unity Mono, BepInEx 5).

---

## Вышедшие версии и изменения

### `v1.2.12` (протокол `v11`, блокировка ввода «Синхронизация с компаньоном» при задержке или рассинхроне)
- **Автоматическая блокировка ввода обоим игрокам (`PacketProtocol`, `CoopNetworkTransport`, `Dd2RadminCoopRuntime`, `CoopUiController`, `StagecoachAndRoadSyncController`):**
  - Добавлен пакет `SyncDelayLockState` (протокол `v11`) и метрика `SecondsSinceLastPartnerSignal` в `CoopNetworkTransport`.
  - При длительной задержке сети (пинг ≥ 600 мс дольше 2 с), отсутствии ответа от напарника (≥ 3.5 с) или рассинхроне режимов/сцен обоим игрокам показывается затемняющий оверлей **«Синхронизация с компаньоном»** с причиной и блокируется ввод мыши/клавиатуры (включая управление дилижансом).
  - Добавлена кнопка **«Отменить ожидание»**, которая снимает блокировку сразу у обоих игроков (с защитным кулдауном 12 с).
  - В меню `F8` (вкладка «2. Герои, Правила и Синхр.») добавлена галочка **«Блокировать ввод при задержке или рассинхроне («Синхронизация с компаньоном»)»** (`PluginSettings.LockInputOnDelayOrDesync`).
- **Тесты:** добавлен раунд-трип тест `ProtocolV11_SyncDelayLockPacket_RoundTrip` (12/12 тестов ядра).

---

### `v1.2.11` (перекомпоновка HUD и меню `F8`, правка текста подписи главы)
- **Оперативное управление перенесено в мини-окно (`CoopUiController`):**
  - В мини-окно (HUD) добавлен ряд кнопок **«⇄ Руль (F7)»** и **«AFK: отдать ход» / «✓ AFK: ВКЛ (вернуть)»** с жёлтой подсветкой активного AFK.
  - Убрана дублирующая кнопка «Руль (F7)» из строки статуса дилижанса (`DRIVING`).
  - Отслеживание `myAfk` и `isDriver` добавлено в кэш HUD для мгновенного обновления.
- **Синхронизация и перезагрузка перенесены в `F8` (`CoopUiController`):**
  - Вкладка `2` переименована в **«2. Герои, Правила и Синхр.»**.
  - Кнопки **«⟳ Синхронизация»** и **«⟳ Перезагрузка»** перенесены в `F8` с кратким описанием того, что делает каждая кнопка и когда её использовать.
- **Текст подписи главы Исповеди (`AltarAndCrossroadsSyncController`):**
  - Уточнена формулировка тоста и баннера: *«поставьте Вашу подпись»*.

---

### `v1.2.10` (протокол `v10`, авто-догон экрана Хоста при подключении, фикс Госпиталя и векторный указатель)
- **Авто-догон экрана Хоста `HostScreenStateSync` (`PacketProtocol`, `WindowTabSyncController`, `Dd2RadminCoopRuntime`, протокол `v10`):**
  - Добавлен единый снимок текущего экрана Хоста (`HostScreenStatePacket`) и пошаговый асинхронный догонятель на Госте после `SaveTransferLoadedAck`, `ForceSync` и переподключения после hot-reload (`BroadcastHostSceneCatchupToGuest`).
  - **Дорога (`DRIVING`):** автоматический вход в активный узел (`Hospital`, `DrivingStore`, `Story`, `Loot`, `BossSelect`) с выставлением точной вкладки и героя в Госпитале, а также fallback-перезапуск застрявшего `TileNodeBhv` и прямое открытие окна лута/выбора Исповеди.
  - **Алтарь / Перекрёсток / Трактир / Бой:** синхронизация открытой вкладки `SubScreenCollectionBhv`, выбранного героя предпросмотра и панелей Перекрёстка, героя и панели Пути в Тренере, открытой карточки героя (+ раздел и окно сборок навыков), Инвентаря, Дилижанса и активного окна лута после боя.
  - **Устранены слабые места подключения и Watchdog:** чекпоинт ставится в очередь, даже если Гость подключился во время `LOADING`/`UNDETERMINED` у Хоста; добавлена страховка от застревания Гостя в `MAIN_MENU` (> 8 с).
- **Исправлен дедлок `Triggered` в `map.json` песочницы Гостя (`ProfileCheckpointCoordinator`):**
  - При распаковке `DRIVING`-чекпоинта в песочнице Гостя все `"Triggered"` в `RowData.nodeTrig` сбрасываются в `"None"` (сейвы Хоста не затрагиваются), чтобы DD2 штатно активировал текущий дорожный узел у Гостя.
- **Исправлены инициализация и синхронизация вкладок Госпиталя (`WindowTabSyncController`):**
  - В `PartyBrowsePrefix` разрешён пропуск авто-инициализирующих вызовов `PartyBrowserBhv.OnBrowse` во время активного барьера синхронизации, а в обработчике `HospitalHero`/`TrainerHero` добавлена проверка готовности целевого экрана (устранены плейсхолдеры `actor_hp_value`, `minor_heal_amt`, `full_heal_cost` и чужой портрет).
  - Добавлен `SuppressNestedHookPrefix` на `HospitalScreenBhv.InitUI` и перехват кликов мышью по вкладкам Госпиталя (`OnHealingOpen`, `OnQuirksOpen`, `OnStoreOpen` → `TabSwitchScope.HospitalSubTab`).
- **Векторный указатель напарника (`PartnerCursorOverlay`):**
  - ASCII-арт курсора заменён на векторную стрелку `32×32` с суперсэмплингом `4×4` (`SignedDistanceToPolygon`), выводом 1:1 с `FilterMode.Point` и тонкой светлой внешней каймой для чёткой видимости на тёмном фоне.
- **Тесты:** добавлен раунд-трип тест `ProtocolV10_HostScreenStateStoryCombatRngActionAndDevPackets_RoundTrip` (11/11 тестов ядра).

---

### `v1.2.9` (протокол `v9`, свободный режим без привязки вкладок, синхронизация пресетов, лута, барков, скинов дилижанса и подтверждение «Забрать надежду»)
- **Свободный режим (`FullSyncMode = false`) и упрощение настроек (`SessionRules`, `CoopUiController`, `WindowTabSyncController`):**
  - Параметр `SyncInnAndCrossroadsTabs` объединён с `FullSyncMode`; устаревший барьер/кнопка «Готов» убраны (`ShouldShowReadyBarrier() == false`).
  - В свободном режиме оба игрока независимо ходят по любым вкладкам и меню Алтаря, Перекрёстка и Трактира, совершают покупки, лечатся, улучшают навыки, выбирают решения и выезжают в путь (`CanTriggerKeyDecision` и `CanTriggerEmbark` доступны обоим).
  - Добавлена headless-синхронизация (применение напрямую в модели данных, когда у напарника открыта другая вкладка) для покупок на Алтаре (`ApplyRemoteAltarItemPurchaseHeadless`), Лавки (`ApplyRemoteStoreBuyHeadless`), Госпиталя (`ExecuteHospitalServiceHeadless`) и коммита Тренера (`ApplyRemoteTrainerCommit`).
  - В режиме полной синхронизации добавлена синхронизация окна сборок навыков (`ToggleSkillLoadoutScreen` / `CloseSkillLoadoutScreen`), отложенное закрытие окон при активном барьере (`FlushDeferredCloseIfReady`), синхронизация предпросмотра героя на Перекрёстке (`CrossroadsSelectPreviewHero`) и корректная обработка автозакрытия панели Пути.
- **Синхронизация пресетов героев и отрядов (`AltarAndCrossroadsSyncController`, протокол `v9`):**
  - Добавлена хост-авторитетная синхронизация сохранённых пресетов навыков (`ActorLoadout`) и отрядов (`PartyLoadout`) с сохранением в профиль Хоста (`loadout_<profile>.json`): создание, удаление, переименование и применение пресетов (`SyncLoadoutsSnapshot`, `LoadoutMutationRequest`), а также явная очистка визуального слота ростера при удалении героя (`ClearRosterSlotWithVisual`).
- **Защита экипировки чужих героев, скины дилижанса и исправления инвентаря (`InnAndEconomySyncController`, `SoftJsonResyncService`):**
  - Чужие экипированные безделушки, боевые предметы и косметика защищены от случайного изменения напарником (с учётом режима `AFK`), при этом общий рюкзак, еда/предметы Трактира, дилижанс, Лавка, Госпиталь и перестановка героев доступны обоим.
  - Добавлена синхронизация скинов дилижанса (`SelectNextStageCoachSkin` / `SelectPreviousStageCoachSkin` → `ApplyStageCoachSkinById`) и переименования дилижанса (`SetStageCoachName`).
  - Исправлено повреждение заблокированных слотов улучшений дилижанса и боевых слотов при мягком ресинке (исключён `MarkForRepopulate` на `InventoryItemContainerStageCoachUpgradeBhv` и `CombatInventoryItemContainerBhv`), добавлено обновление переполнения (`CheckOverfill`) и счётчика слотов (`InventorySlotCountBhv`), а при слиянии `peer-gear` патча на Хосте рассылается итоговый авторитетный снимок.
- **Подтверждение «Забрать надежду» и синхронизация лута (`InnAndEconomySyncController`):**
  - Добавлен диалог взаимного подтверждения для кнопки «Забрать надежду» в Трактире (`SubScreenInnEndRunBhv.OnEndRun` + `DrawCollectHopeDialogOnGui`) — завершение похода выполняется только после согласия обоих игроков.
  - Добавлена хост-авторитетная синхронизация выпадающего лута (`CommonUiBhv.ShowLoot` → `ApplyRemoteLootWindow`) и выравнивание RNG/инвентаря перед входом в дорожные узлы.
- **Синхронизация дорожных реплик (барков) и панелей рассказчика (`StagecoachAndRoadSyncController`, `PacketType.RoadBarkSync`, протокол `v9`):**
  - Добавлен пакет `RoadBarkSync` для хост-авторитетной синхронизации дорожных реплик героев и точных вариантов текста бантера (`Localization.NextRandomStringsIndex`) с подавлением рассинхронных локальных барков на Госте.
  - Добавлена синхронизация панелей рассказчика в пути (`TriggerNarrationPanelBhv.Execute`).
- **Боевые авто-навыки на себя (`CombatAndShrineSyncController`):**
  - Перехвачен `ActorInstance.SetSelectedSkill` для навыков с `m_IsAutoSelectSelfTarget` (например `pass_heal`) с проверкой владельца героя и исключением лишнего `EventSelectActor.Trigger` на удалённой стороне.
- **Тесты:** обновлены тесты `SessionRules_FullSyncMode_RoundTripAndPermissions` и `ProtocolV9_StoryChoicesCombatRngActionSyncAndDevPackets_RoundTrip` (11/11 тестов ядра).

---

### `v1.2.8` (протокол `v8`, готический указатель, Подпруда, двойная подпись главы, разделы карточки героя и полный аудит Перекрёстка)
- **Указатель напарника в стиле Darkest Dungeon II (`PartnerCursorOverlay`, протокол `v8`):**
  - Перерисован процедурный `32×32` кованый готический указатель с чернильным контуром, тенью, гранёной фаской, гардой и самоцветом (состаренная латунь для Хоста, призрачная сталь для Гостя) и тёмная пергаментная плашка с двойной рамкой и заклёпками.
  - В телеметрию указателя (`CursorTelemetryPacket.IsWindowFocused`) добавлено отслеживание фокуса окна (`Application.isFocused`): если напарник переключился из игры, рядом с его курсором отображается `[не в окне]` (или `[не в окне · Вкладка]`).
  - Добавлено отображение контекстов `Подпруда`, `Путь`, `Отряды`.
- **Гибкая синхронизация вкладок Трактира, Перекрёстка и карточки героя (`WindowTabSyncController`, `CoopUiController`, `SessionRules`):**
  - Во 2-ю вкладку `F8` добавлен переключатель **«Синхронизация вкладок Трактира и Перекрёстка»** (`SyncInnAndCrossroadsTabs`, по умолчанию вкл.).
  - В режиме полной синхронизации добавлена синхронизация всех 5 разделов карточки героя (`CharacterSheetTabBhv.HandleButtonClick` и `CharacterSheetUiBhv.MoveToTab`: Навыки, Отношения, Черты, Воспоминания, Косметика), а также панелей Пути и Отрядов на Перекрёстке (`TogglePathSelectionPanel` / `TogglePartyLoadoutPanel`). В пути (`DRIVING`) окна остаются локальными.
- **Синхронизация вкладки «Подпруда» в Алтаре Надежды (`AltarAndCrossroadsSyncController`):**
  - Перехвачен `OptionsItemBhv.OnOptionsToggle` для всех 6 модификаторов группы `OptionsValue.OptionGroup.ALTAR` + автоматическая рассылка полного снимка Подпруды от Хоста при входе на Алтарь, открытии Подпруды, загрузке чекпоинта и принудительной синхронизации.
- **Двойная подпись выбора главы Исповеди (`BossSelectWidgetBhv`):**
  - Выбор главы (`OnBossSelect`) синхронизируется между игроками.
  - При нажатии подписи (`OnConfirm`) первым игроком его ввод блокируется оверлеем **«Ожидание подписи компаньона»** с названием выбранной главы; у второго игрока подсвечивается выбранная глава и появляется баннер-подсказка. После подтверждения вторым игроком оба синхронно запускают анимацию подписи и выезжают в поход.
- **Полный аудит и исправления Перекрёстка и смены Пути героя (`AltarAndCrossroadsSyncController`, `InnAndEconomySyncController`):**
  - Исправлена смена Пути героя на Перекрёстке (`HeroSelectBhv.SetSelectedActorPath`, применение строго по `ActorGuid` с обновлением UI и пипсов позиций) и обновление открытой карточки героя при смене Пути у Тренера в Трактире.
  - Исправлены бросок случайного имени (`HeroSelectBhv.RollNewActorName`), поле имени (`m_textInput`), синхронизация **скинов героев (`ActorSkinId`)** вместе с палитрами и оружием, кнопка сброса героя (`LibraryActors.ResetActor`), а также полная синхронизация состояния при загрузке пресетов героев и отрядов (`CrossroadsSyncHeroState`: путь, 5 навыков, имя, косметика).
  - Убрана ложная блокировка настройки навыков/пресетов на Перекрёстке для героев, ещё не добавленных в 4 слота отряда.
- **Очистка UI и документации:** удалены все устаревшие упоминания ПКМ-пингов.

---

### `v1.2.7` (протокол `v7`, исправление поломки и рассинхрона колёс и брони дилижанса)
- **Устранено двойное списание колёс и брони у Гостя (`InnAndEconomySyncController`, `StagecoachAndRoadSyncController`):**
  - В `RunValuesSetValuePostfix` дебаунс отправки патча `runvalues-*` увеличен с `0.15 с` до `0.55 с`, чтобы корутина `RoadEventBhv.RunInteractionSequence` на Госте завершалась до прихода авторитетного `SetValue`, а ложная рассылка во время смены сцен (`GameModeMgr.IsChangingState()`) заблокирована.
  - Заблокирован `RoadEventBhv.OnTriggerEnter` у пассажира (кроме развилок), чтобы физический дилижанс пассажира не накручивал `m_collisionCount` и не триггерил препятствия самостоятельно.
  - В `OnRoadEventPacketReceived` добавлен фильтр `GetTriggerState() == TriggerState.None` и ограничение дистанции `<= 30 м` для всех дорожных событий (не только развилок).
- **Исправлены пересчёт максимума и отображение UI колёс и брони (`SoftJsonResyncService`):**
  - После `StageCoach.LoadFromJson` вызывается `RunValues.UpdateCachedRunStatMinMaxValues()` до применения `runValues`, чтобы предметы дилижанса на `+1` к макс. колёсам/броне не обрезались (`Clamp`) по устаревшему максимуму; для ключей используется `RunValueType.GetName()`.
  - Исправлен вызов `StageCoachUiStatsBhv.UpdateStats(bool)` (передаётся `false` вместо `null`, что ранее молча падало и оставляло пипсы колёс/брони не обновлёнными).

---

### `v1.2.6` (протокол `v7`, усиленные кнопки «⟳ Синхронизация» и «⟳ Перезагрузка»)
- **Улучшенная кнопка «⟳ Синхронизация» (мягкий ресинк без загрузки):**
  - Принудительное снятие зависших барьеров вкладок (`WindowTabSyncController.ForceUnstickAndReleaseBarrier`) и боевых таймеров ожидания на Госте (`CombatAndShrineSyncController.ClearStuckWaitBarriers`) при нажатии любым игроком.
  - Принудительная синхронизация порядка героев в строю (`PartyOrderSync`) и мгновенный хард-снап дилижанса (`ForceCoachSyncAndSnap`: немедленная отправка координат от водителя, гашение фантомной скорости и точный снап `m_body` + `ResetWagon()` у пассажира).
  - Сбор **всех активных** `RunValues` из `RunValues.m_Values` (вместо 6 зашитых ключей) и расширенная перерисовка открытых UI после применения патча: Госпиталь (`HospitalScreenBhv`), Лавка (`StoreUiBhv`) и боевой HUD (`BattleInfoUiBhv.RefreshActorInfos` / `QueryTurnOrder` / `RefreshTurnOrderPortraits`).
- **Улучшенная кнопка «⟳ Перезагрузка» (быстрая перезагрузка Гостя со всеми защитами):**
  - Принудительный сброс зависших состояний передачи (`RequestHostCheckpointTransfer(..., force: true)`), барьеров вкладок, арбитра и очередей перед отправкой свежего сейва Хоста.
  - Надёжный выход Гостя в главное меню через `CleanSaveReloadController.ExitToMainMenuWithoutSavingStatic` (закрытие `StoryBhv`, очистка `ScreenStackBhv`, остановка `NarrationMgr`, `MapMgrBhv.ClearGame()`) — открытые модалки, лут и диалоги больше не блокируют переход.
  - Добавлены защитные таймауты (20 с на подготовку сохранения Хоста, 28 с на загрузку чекпоинта Гостем) и полный авто-догон после `SaveTransferLoadedAck` (снятие барьера вкладок, `SessionRules`, владение `2 + 2`, `PartyOrderSync`, мягкий JSON-патч и контекст текущей сцены, включая снап дилижанса).

---

### `v1.2.5` (протокол `v7`, устранение боевых рассинхронов, синхронизация ИИ врагов и многоволновых боёв)
- **Точные барьеры `BattleStateMachine` ДО `SetState(...)` (`CombatAndShrineSyncController`):**
  - В `BsmUpdatePrefix` на Госте барьеры теперь проверяют `m_NextStateQueue.Peek()` до вызова `SetState` / `OnEnterState` / `EventBattleStateChanged.Trigger`:
    - Перед `BEFORE_TURN` (начало нового раунда) Гость ждёт `CombatTurnOrderSync` для `round + 1`, чтобы `BattleTurnOrder` и RNG Хоста применялись до `EventBattleStartRound.Trigger`.
    - Перед `START_TURN` Гость применяет `CombatTurnRngSync` Хоста до тиков DoT, квирков, токенов, тринкетов и баффов начала хода.
- **Авторитетная синхронизация каждого действия боя (`PacketType.CombatActionSync`, протокол `v7`):**
  - Перед `IN_TURN_CALCULATE` (`PreCalculate`) Хост отправляет Гостю точные `SkillId`, `TargetGuid`, `NextActorGuid`, индекс действия в ходе (поддержка свободных действий / Combat Items) и снимок `RandomContainer` + `UnityEngine.Random.state`. Если локальный ИИ врага на Госте выбрал другой скилл или цель, выбор принудительно приводится к выбору Хоста.
  - Перед `IN_TURN_PERFORM` (`PrePerform`) Хост отправляет финальный снимок RNG и `NextActorGuid` прямо перед `ApplySkillStartEffects()` и `FinalizeResults()` — урон, криты, уклонения, сопротивления, токены и призывы совпадают 1:1.
  - Добавлена защита от зависания ИИ врага на Госте в `IN_TURN_SELECT` (> 0.35 с ожидания при уже полученном `PreCalculate`).
- **Надёжный детектор волн в Логовах (`CombatAndShrineSyncController`):**
  - Смена волны теперь определяется по сбросу раунда или полной замене состава врагов (0 пересечений GUID) вместо `min(enemyGuid)`, что исключило ложные сбросы при смерти отдельных врагов/трупов.
  - При реальной смене волны корректно сбрасывается `_lastAppliedTurnOrderRound` (сохраняя уже пришедшие пакеты новой волны), а тег боевого дайджеста переведён на стабильный `combat-w{waveIndex}-r{round}-t{turn}`.
- **Тесты:** обновлён тест протокола `ProtocolV7_StoryChoicesCombatRngActionSyncAndDevPackets_RoundTrip` (11/11 тестов ядра).

---

### `v1.2.4` (протокол `v6`, переработка выбора управляемых героев 2 + 2 по `ActorGuid`)
- **Авторитетное распределение героев строго 2 + 2 по `ActorGuid` (`HeroOwnershipRegistry`, `Dd2RadminCoopRuntime`):**
  - Вместо привязки к номерам слотов введена сверка `ReconcileWithParty`: владелец сохраняется за конкретным персонажем при любых перестановках в строю, отправке чекпоинтов и перезагрузках.
  - При гибели героя и приходе замены в Трактире новый герой автоматически отдаётся тому игроку, у кого остался 1 герой (восстанавливая баланс 2 + 2).
  - Добавлена строгая валидация 2 + 2 (`TrySetGuestHeroes`), быстрый обмен парами (`TrySwapAllOwners`) и сохранение привязки в конфиге (`НазначениеГероев`) между перезапусками игры.
- **Панель выбора героев с портретами в `F8` (`HeroPortraitCache`, `CoopUiController`):**
  - Во вкладке **«2. Герои, Правила и AFK»** отображается список текущих героев отряда (Перекрёсток, дорога, Трактир, бой) с аватарками из `ResourceDatabaseActors`, локализованным названием класса, именем и позицией.
  - **У Хоста:** переключение любых героев между Хостом и Гостем (с черновиком и мгновенным применением при выборе ровно 2 героев для Гостя) + кнопка **«⇄ Поменять пары»**.
  - **У Гостя:** просмотр текущего распределения и кнопка **«Попросить героя»** с уведомлением Хосту.
  - Старые пресеты слотов (`Гостю: 3 и 4` и т.д.) и вывод номеров слотов в HUD убраны.
- **Свободный Перекрёсток через Хоста (`AltarAndCrossroadsSyncController`):**
  - Сняты жёсткие блокировки слотов на Перекрёстке: герои свободно добавляются, удаляются, перемешиваются (`OnRandomCompositionButton`), применяются из пресетов (`SetPartyLoadout`) и переставляются. Все изменения от Гостя авторитетно проходят через Хоста.
  - Убраны вызовы `AssignFromPartyOrder` в `ProfileCheckpointCoordinator`, `CombatAndShrineSyncController` и `InnAndEconomySyncController`, которые ранее затирали привязку по `ActorGuid`.
- **Тесты:** добавлен юнит-тест `HeroOwnershipRegistry_StrictTwoPlusTwo_SurvivesReorderingDeathsAndReplacements` (11/11 тестов ядра).

---

### `v1.2.3` (протокол `v6`, крупный пакет исправлений синхронизации кампании, боя, Трактира и HUD)
Комплексное устранение рассинхронов по итогам полного прохождения экспедиции до босса Горы и разбора парных логов Хоста/Гостя:

- **Бой, многоволновое Логово и защита RNG (`CombatAndShrineSyncController`, `SoftJsonResyncService`):**
  - В тег боевого дайджеста добавлена сигнатура текущей волны врагов (`combat-e{enemySig}-r{round}-t{turn}`), что устраняет ложные срабатывания дайджестов из прошлых боёв/волн; при смене волны в Логове сбрасывается счётчик `_lastAppliedTurnOrderRound` с сохранением уже пришедших пакетов новой волны.
  - Боевые мягкие патчи (`combat-*`) больше не перезаписывают `RandomContainer` вне фазы `BattleState.IN_TURN_SELECT` (исправлен рассинхрон выбора скилла ИИ врагов на входе в `START_TURN`).
  - Исправлено обновление полосы очерёдности ходов (`BattleInfoUiBhv.QueryTurnOrder` + `RefreshTurnOrderPortraits`) и хэш инвентаря (`ItemInstance.GetItemDefinition()?.m_id` и `GetQty()` — убраны стартовые предупреждения HarmonyX).
- **Еда в Трактире и устранение бага с ростом Max HP (`SoftJsonResyncService`, `InnAndEconomySyncController`):**
  - Исправлено дублирование статов экипировки дилижанса/безделушек/воспоминаний при повторном `LoadFromJson` (очистка `m_DataContainer` перед `PostLoadFromJson` и сохранение `m_Hp`/`m_PreviousHpMax` после `RefreshStats()`, добавлен `BuffContainer` в дайджест).
  - Добавлена авторитетная синхронизация предметов отдыха и еды в Трактире (`RestWidgetBhv.LockStagedItem`) с передачей pre-RNG от Хоста.
- **Навыки, Тренер (Школа закалки), Пути и владение героями (`AltarAndCrossroadsSyncController`, `InnAndEconomySyncController`):**
  - Заблокировано изменение навыков, сборок (loadout), Путей и улучшений у чужих героев во всех режимах; исправлена двусторонняя синхронизация экипировки навыков Гостя на Хоста и обновление UI кнопок.
  - Синхронизированы трата очков мастерства (`UpgradeSkillButton.UpgradeSkill`), кнопка «Сбросить» (`InnUpgradeSkillsBhv.OnResetPressed`) и смена Пути (`PurchasePathChange`).
- **Отношения, прочность колёс/брони, имена и косметика (`InnAndEconomySyncController`, `SoftJsonResyncService`):**
  - Добавлена синхронизация `AffinityManager`, отправка `pre-embark-sync` перед выездом из Трактира и синхронизация кнопок отношений (`EmbarkRelationshipBtnBhv.OnRelationshipButtonPressed`).
  - Исправлены ключи `TrackedRunValueKeys` (`stage_coach_wheels`, `stage_coach_armor`, `hero_upgrade_points`, `torch`, `doom`, `escalation`) и добавлена синхронизация починки колёс/брони (`RunValueTransactionButtonBhv.OnClick`) и изменений `RunValues.SetValue`.
  - Добавлена синхронизация переименования героев (`EventHeroNameChanged`), дилижанса (`StageCoachConfigUiBhv.OnEditNameComplete`) и косметики героев (палитры и наборы оружия через `EventActorChangedCosmetics`).
- **Победа над боссом Горы, подсчёт свечей и развилки дорог (`InnAndEconomySyncController`, `StagecoachAndRoadSyncController`):**
  - Синхронизированы кнопка «Продолжить» после победы над боссом Горы и при подсчёте свечей (`GameOverScreenWidgetBhv`, `DoomResetScreenWidgetBhv`, `TorchCompletionWidgetBhv`), пропуск финального ролика (`VideoPlayerControllerBhv.OnEndCinematic`) и завершение экспедиции (`AbandonRun`).
  - Исправлена синхронизация развилок дорог (`TriggerIntersectionBhv`, постановка выбора развилки в очередь до появления иконок и догон активной развилки).
- **Барьер вкладок и интерфейс (`WindowTabSyncController`, `CoopUiController`, `PluginSettings`):**
  - Устранены ложные `TAB_DROP_BARRIER` при автовыборе первого героя во время открытия экрана Трактира и при автозакрытии окон на выезде (`InnEmbarkConfirm`).
  - Вкладка «Разработчик» полностью скрыта и заблокирована для Гостя.
  - Мини-HUD стал перетаскиваемым и сворачиваемым с сохранением позиции и состояния в конфиге (`HudCollapsed`, `HudPosX`, `HudPosY`).

---

### `v1.2.2` (протокол `v6`, крупная оптимизация FPS, памяти и устранение фризов)
Глубокая оптимизация производительности рантайма, сетевого ядра и IMGUI-интерфейса (без изменения сетевого протокола и игровой логики):

- **Устранены постоянные полные сканы сцены (`FindObjectOfType`) в реальном времени:**
  - В `PartnerCursorOverlay.DetectLocalUiContext()` окна `CharacterSheet`, `Inventory` и `StageCoach` теперь читаются за `O(1)` через синглтон `CommonUiBhv.Instance`; остальные экраны кешируются по ссылке с кулдауном повторного поиска (вместо 11–13 вызовов `FindObjectOfType` каждые 160 мс); текст бейджа напарника кешируется.
  - В `StagecoachAndRoadSyncController.Tick()` закешированы ссылки на `StageCoachVehicleControlBhv` и `DrivingSimulationBhv` (убраны 2 покадровых `FindObjectOfType` в самой тяжёлой 3D-сцене дороги).
  - В `InnAndEconomySyncController.IsStoryCurrentlyRunning()` закешированы `Type`, `MethodInfo` и инстанс `StoryBhv`, а проверка в `Tick()` затроттлена до 4 Гц (убран покадровый обход всех сборок `AppDomain` во время дорожных событий).
- **Переработан угловой HUD (`CoopUiController.DrawHudCorner`):** убран `GUILayout` из постоянно видимого HUD (переход на фиксированные `GUI.Box`/`GUI.Label`/`GUI.Button`), добавлено кеширование строк (обновление ≤ 4 Гц или при смене состояния) и пропуск неиспользуемых `OnGUI`-событий (`Layout`/ввод без клика).
- **Устранены периодические Win32-микрофризы и лишний поллинг:**
  - Обновление IP Radmin (`NetworkInterface.GetAllNetworkInterfaces()`) теперь выполняется только при открытой вкладке подключения в меню `F8`, а broadcast-адреса в `RadminLanDiscovery` кешируются на 25 с.
  - `RadminLanDiscovery.Poll()` отключён во время активной кооп-сессии (`IsPartnerConnected`) и больше не аллоцирует `_rooms.ToArray()` каждый кадр.
- **Снижено GC-давление и оверхед рефлексии:**
  - `CoopNetworkTransport` переиспользует буферы `NetDataWriter`/`NetDataReader` и использует очередь структур вместо замыканий-делегатов на каждый пакет (~38 пак/с); `OnNetworkLatencyUpdate` обновляет `volatile int` напрямую.
  - В `CoopInput.WasKeyPressedThisFrame()` добавлен кеш `KeyCode → Key` (убран покадровый `ToString()` + `Enum.TryParse`).
  - В `SoftJsonResyncService` закешированы `FieldRefAccess`, `MethodInfo` и `FieldInfo` (`GameTypeMgr`, `CombatBhv`, `RandomContainer`, `UnityEngine.Random.State`, `ItemInstance`); в `CombatAndShrineSyncController` убраны покадровые строковые ключи `round:turn`.
  - Подробное диагностическое логирование `CoopDiagLog` (повторная сериализация RNG, пополевой JSON-diff и `AutoFlush` на диск) теперь активно **только при включённом «Режиме разработчика»** в `F8` (0 накладных расходов для обычной игры).
  - Оптимизирован `HotReloadLoader.ReadCurrentStampSignature()` (проверка mtime без повторного чтения файла).
- **Устранены утечки памяти и ресурсов:** удалена пустая не отписывающаяся подписка `EventManager.AddListener<EventIntersectionCalculatedChoices>` в `StagecoachAndRoadSyncController`; добавлено освобождение `Texture2D` в `PartnerCursorOverlay.DisposeResources()` и `WindowTabSyncController.DisposeResources()` при Hot Reload / выходе.

---

### `v1.2.1` (протокол `v4`, релиз исправлений по итогам 2-оконного тестирования)
Пакет критических исправлений синхронизации боя, событий в пути, Перекрёстка, загрузки сейвов и физики дилижанса:

- **Защита от бесконечной загрузки (`LoadingSafetyPatch`):** перехват `DoomMeterWidgetBhv.Init / UpdateMaxDoomObjects` устраняет ванильный краш переполнения `float.MaxValue → int.MinValue` при загрузке сохранений из вступительной долины (`ValleyIntro`, где нет `doom_manager.json`); отправка `SaveTransferLoadedAck` перенесена на момент фактического завершения загрузки сцены Гостя.
- **Побитовая синхронизация RNG в бою:** исправлена сериализация `RandomContainer` — теперь сбрасывается `SaveCurrentState()` и синхронизируются **оба** контейнера (`s_Saved` и `s_Unsaved` через `PerFieldToJson`/`PerFieldApplyTo`, без затирания `m_randomMap`) плюс `UnityEngine.Random.state`. К каждому `CombatCommandPacket` прикладывается pre-skill RNG; перед каждым ходом врага отправляется `CombatTurnRngSync`; барьер `BattleTurnOrder` отрабатывает в `BEFORE_TURN || START_TURN` (устраняет рассинхрон урона, убийств, дебаффов, ИИ монстров и порядка ходов во 2+ раунде).
- **Перекрёсток (`HeroSelectBhv`):** перехвачены `SwapActorGuidsAtRosterIndexes`, `AddToFirstPossibleSlot`, `ClearRosterIndex` и `ClearRosterSlotWithActorGuid` — заблокирован перенос/удаление в чужих слотах и добавлен полный 4-слотовый снимок `CrossroadsFullRosterSync`.
- **События в пути / Страждущие (`StoryChoicesSync`):** Хост рассылает точный словарь `StoryCalculation.m_StoryChoices` + RNG, Гость ждёт его в `StoryState.START` до открытия UI выбора; выбор варианта сопоставляется по `ActorGuid` с очередью ожидания.
- **Дилижанс (`StageCoachVehicleControlBhv`):** сохранён кинематический режим корневого `m_body` (исправлено проваливание лошадей/камеры под землю и невозможность ехать у водителя), ввод пассажира блокируется через `get_IsPlayerInputEnabled` + обнуление внутренней скорости `m_state`, а `FixedUpdate()` остаётся активным с синхронизацией `m_body`, `VehicleRigidbody` и анимаций галопа/поворота лошадей (`HorseBhv.SetSpeedRatio` / `SetTurnSpdRatio`) в `Postfix`.
- **Принудительная синхронизация в HUD и безопасный ресинк боя:** добавлены кнопки **`⟳ Синхр.`** и **`⟳ Ресинк сейва`** прямо в HUD (работают у Хоста и Гостя), исправлен `SetCombatScenarioPrefix` (`if (isLoad) return true;`, устранён краш при загрузке боевого чекпоинта), добавлен троттлинг `ReturnToMainMenu` и закрытие `StoryBhv.EndStory()`.
- **Указатель и локальный тест:** исправлено определение `AcademicViewUiBhv.IsActive` (убран залипающий бейдж `[Осмотр]` в бою); добавлен [tools/launch_local_test.ps1](tools/launch_local_test.ps1) для запуска 2 окон DD2 рядом на одном ПК.

---

### `v1.2.0` (протокол `v3`, коммит `3b60173`)
Крупное обновление синхронизации интерфейса, трекинга указателя и отключения паузы:

- **Режим полной синхронизации (`FullSyncMode`, включён по умолчанию, переключается Хостом в `F8`):**
  - Двусторонняя синхронизация вкладок Алтаря Надежды и Трактира (`SubScreenCollectionBhv`, `StoreUiBhv`, `HospitalScreenBhv`, `InnUpgradeSkillsBhv`), подвкладок Госпиталя и перелистывания героев (`PartyBrowserBhv.OnBrowse`) через барьер загрузки (`TabSyncCoordinator`: `tabSeq` + ACK от напарника, победа Хоста при одновременной гонке, защитный таймаут `3.0 с`).
  - Полный отказ от всплывающих голосований и обязательной кнопки «Готов» в пользу мгновенной фоновой арбитрации `first wins` через Хоста (`FirstWinsArbiter`): оба игрока совершают покупки, лечатся в Госпитале, принимают решения в событиях/логовах/развилках и нажимают «Отправиться» (`Embark`).
  - **При отключении `FullSyncMode` в `F8`:** вкладки становятся независимыми (без барьера загрузки), ключевые выборы и `Embark` переходят Хосту, при этом покупки и выбор дороги на развилках остаются доступны обоим (`first wins`).
  - В пути (`DRIVING`) локальные окна (Карта `M`, Герой `C`, Инвентарь `I`, Дилижанс `Q`) **не зеркалируются**, но все мутации данных синхронизируются.
- **Трекинг указателя напарника (`PartnerCursorOverlay`):**
  - Выделенный 4-й UDP-канал `ChannelCursorSequenced` (`~18 Гц`), нормализация координат под разные разрешения (`2560×1440` ↔ `1920×1080`), процедурная стрелка с именем и бейджем открытой вкладки рядом с указателем.
  - В локальных окнах поездки (`M`/`C`/`I`/`Q`) и меню (`Esc`/`F8`) стрелка остаётся видимой полупрозрачной с иконкой открытой вкладки; локальный тумблер показа указателя вынесен в `F8`.
- **Отключение паузы по `Esc` (`PauseSuppressionPatch`):**
  - Перехват `GameSpeedMgr.SetPauseActive(bool)` — меню `Esc` в кооперативе больше не останавливает время, дилижанс и бой.
- **Свободная перестановка героев, Госпиталь и экипировка:**
  - В пути (`DRIVING`) и в Трактире менять порядок героев в отряде (`HeroRibbonContainerBhv` → `PartyOrderSync`) может любой игрок; в бою управление остаётся строго `2 + 2`.
  - Добавлена синхронизация всех услуг Госпиталя (`HospitalScreenBhv`: малое/полное лечение, снятие болезней, закрепление и удаление черт) и двусторонняя синхронизация экипировки Гостя (`BroadcastPeerGearPatch`).

---

### `v1.1.0` (протокол `v2`, коммит `db135f6`)
Крупный пакет исправлений по итогам первого живого теста в Radmin VPN:

- **Бой и RNG:** добавлена авторитетная синхронизация состава врагов (`CombatScenarioSync` через `GameTypeMgr.SetCombatScenario`) и очерёдности ходов (`CombatTurnOrderSync` через `BattleTurnOrder.RollTurnOrder`); исправлен `DeterministicRngPatch` (`identifierContainer.GetIdentifier()` + `ForceSetNextActorGuid`).
- **Дилижанс и руль `F7`:** переработан перехват `StageCoachVehicleControlBhv.FixedUpdate` и передача руля через `SessionRules.DriverPeerId`.
- **Алтарь Надежды и автодогон:** добавлена синхронизация выезда с Алтаря (`AltarOfHopeUiBhv.OnEmbark` / `ExitAltar` → `AltarConfirmEmbark`) и 5-секундный Watchdog (`ModeAndSceneStatus`), автоматически отправляющий чекпоинт при застревании Гостя на предыдущей сцене.
- **UI и ввод (коммиты `50f8206`, `b070647`):** переход на `Unity.InputSystem` (`CoopInput`), защита от уничтожения `BepInEx_Manager` через `ReferenceEquals(CorePlugin, null)`, плотные фоны `IMGUI`.

---

### `v1.0.0` (протокол `v1`, коммит `d91cf7b`)
Первая полная реализация **DD2 Radmin Co-op** с нуля (полная замена устаревшего `Dd2Coop 0.1.0` с Nexus #286):

- Чистое ядро `Dd2RadminCoop.Core` (`netstandard2.1`, встроенный `LiteNetLib`, `xUnit`-тесты с UDP loopback и имитацией лага/потерь).
- Автопоиск комнат в подсети Radmin VPN (`26.x.x.x`, UDP `26953`) и ручное подключение по IP (UDP `26952`).
- Изолированная песочница сохранений Гостя (`SaveSandboxPatch`) с автоматическим восстановлением личного профиля.
- Совместный Алтарь Надежды, Перекрёсток (`2 + 2` героя по `ActorGuid`), вождение дилижанса (`20 Гц`) с отключением дрейфа бантера у пассажира, бой, Святилища Размышлений, режим `AFK`, Трактир/Лавка/Тренер, мягкий JSON-ресинк без выхода в меню, универсальные ПКМ-пинги и русскоязычный интерфейс `F8`.

---

## Запланированное

1. Утилита для теста качества и стабильности соединения для режима полной синхронизации.
2. Доработать функцию готовности для другого режима (`FullSyncMode = ВЫКЛ`).
3. Доработать другие режимы игры (помимо базовых Экспедиций / Confessions).
4. Доработать интерфейс выбора управляемых героев (Перекрёсток / перераспределение слотов).
5. Доработать движение дилижанса (дополнительное сглаживание поворотов, синхронизация дорожного мусора и визуальных эффектов).
6. Альтернативный режим в Трактире/Тренере/Госпитале: независимое перелистывание просматриваемого героя и независимые вкладки (каждый игрок параллельно смотрит и настраивает своих 2 героев без принудительного зеркалирования экрана).
7. keybindings на все модовые кнопки