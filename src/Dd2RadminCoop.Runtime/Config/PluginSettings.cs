using BepInEx.Configuration;
using UnityEngine;
using Dd2RadminCoop.Core.Domain;
using Dd2RadminCoop.Core.Protocol;

namespace Dd2RadminCoop.Plugin.Config
{
    public sealed class PluginSettings
    {
        public ConfigEntry<string> PlayerName { get; }
        public ConfigEntry<string> LastHostAddress { get; }
        public ConfigEntry<int> GamePort { get; }
        public ConfigEntry<int> DiscoveryPort { get; }
        public ConfigEntry<KeyCode> MenuHotkey { get; }
        public ConfigEntry<KeyCode> PassWheelHotkey { get; }
        public ConfigEntry<bool> ShowHudOverlay { get; }
        public ConfigEntry<bool> HudCollapsed { get; }
        public ConfigEntry<float> HudPosX { get; }
        public ConfigEntry<float> HudPosY { get; }
        public ConfigEntry<bool> ShowPartnerCursor { get; }
        public ConfigEntry<bool> ShowLogToasts { get; }
        public ConfigEntry<bool> LockInputOnDelayOrDesync { get; }
        public ConfigEntry<int> DisconnectTimeoutMs { get; }

        public ConfigEntry<bool> DefaultFullSyncMode { get; }
        public ConfigEntry<bool> DefaultSyncInnAndCrossroadsTabs { get; }
        public ConfigEntry<bool> DefaultForkVoting { get; }
        public ConfigEntry<bool> DefaultEncounterVoting { get; }
        public ConfigEntry<bool> DefaultRequireSpendApproval { get; }
        public ConfigEntry<int> DefaultVoteTimeoutSeconds { get; }
        public ConfigEntry<string> DefaultGuestSlots { get; }
        public ConfigEntry<string> SavedHeroOwnershipHints { get; }

        public ConfigEntry<bool> DeveloperMode { get; }
        public ConfigEntry<bool> AutoHotReloadOnBuild { get; }

        public PluginSettings(ConfigFile config)
        {
            PlayerName = config.Bind("Сессия", "ИмяИгрока", "Игрок",
                "Ваше имя, которое видит напарник в лобби, HUD и у указателя.");
            LastHostAddress = config.Bind("Сессия", "АдресХоста", "26.0.0.1",
                "Последний IP-адрес хоста в Radmin VPN для быстрого ручного подключения.");
            GamePort = config.Bind("Сессия", "ПортИгры", ProtocolConstants.DefaultGamePort,
                "Основной UDP-порт кооперативной сессии (по умолчанию 26952).");
            DiscoveryPort = config.Bind("Сессия", "ПортПоискаRadmin", ProtocolConstants.DefaultDiscoveryPort,
                "UDP-порт автопоиска комнат в локальной сети Radmin VPN (по умолчанию 26953).");

            MenuHotkey = config.Bind("Управление", "КлавишаМеню", KeyCode.F8,
                "Клавиша открытия главного окна кооператива.");
            PassWheelHotkey = config.Bind("Управление", "КлавишаПередачиРуля", KeyCode.F7,
                "Быстрая клавиша передачи или возврата управления дилижансом.");
            ShowHudOverlay = config.Bind("Интерфейс", "ПоказыватьHUD", true,
                "Отображать компактную панель пинга, режима, водителя и статуса.");
            HudCollapsed = config.Bind("Интерфейс", "СвернутьHUD", false,
                "Свернуто ли мини-меню HUD в компактную строку.");
            HudPosX = config.Bind("Интерфейс", "ПозицияHUD_X", -1f,
                "Позиция мини-меню HUD по горизонтали (-1 = правый верхний угол по умолчанию).");
            HudPosY = config.Bind("Интерфейс", "ПозицияHUD_Y", 12f,
                "Позиция мини-меню HUD по вертикали.");
            ShowPartnerCursor = config.Bind("Интерфейс", "ПоказыватьУказательНапарника", true,
                "Отображать курсор напарника и иконку его открытой вкладки на экране.");
            ShowLogToasts = config.Bind("Интерфейс", "ОтображатьЛоги", false,
                "Показывать все всплывающие уведомления (траты, покупки, переключения, синхронизация). Ошибки, обрыв связи и важные статусы (подпись главы, AFK, руль, запрос героя) видны всегда.");
            LockInputOnDelayOrDesync = config.Bind("Интерфейс", "БлокировкаВводаПриЗадержке", true,
                "Блокировать ввод обоим игрокам при обнаружении длительной задержки или рассинхрона («Синхронизация с компаньоном»).");
            DisconnectTimeoutMs = config.Bind("Сеть", "ТаймаутОтключенияМс", 20000,
                "Время молчания в миллисекундах, после которого соединение считается разорванным.");

            DefaultFullSyncMode = config.Bind("ПравилаХоста", "РежимПолнойСинхронизации", true,
                "Вкл (по умолчанию): все вкладки и меню на Алтаре, Перекрёстке и в Трактире зеркалируются у обоих (в пути и в бою локальны). Выкл: оба свободно ходят по любым меню и параллельно тратят ресурсы/готовят своих героев.");
            DefaultSyncInnAndCrossroadsTabs = config.Bind("ПравилаХоста", "СинхронизацияВкладокТрактираИПерекрестка", true,
                "Устаревший параметр (объединён с РежимПолнойСинхронизации).");

            DefaultForkVoting = config.Bind("ПравилаХоста", "ГолосованиеНаРазвилках", false,
                "Устаревший параметр (голосование отключено; решения принимаются по правилам режима сессии).");
            DefaultEncounterVoting = config.Bind("ПравилаХоста", "ГолосованиеВСобытиях", false,
                "Голосование у страждущих, в логовах, при выборе региона, сборе лута и отступлении.");
            DefaultRequireSpendApproval = config.Bind("ПравилаХоста", "ОдобрениеТратГостя", false,
                "Если Вкл — покупки и трата очков Мастерства гостем требуют подтверждения Хоста.");
            DefaultVoteTimeoutSeconds = config.Bind("ПравилаХоста", "ТаймерГолосованияСек", 20,
                "Сколько секунд длится голосование до броска монетки 50/50 при споре.");
            DefaultGuestSlots = config.Bind("ПравилаХоста", "СлотыГероевГостя", "3,4",
                "Устаревший параметр (оставлен для совместимости); распределение героев теперь задаётся по персонажам в F8.");
            SavedHeroOwnershipHints = config.Bind("ПравилаХоста", "НазначениеГероев", string.Empty,
                "Последнее распределение героев по ActorGuid (формат guid:owner) для восстановления после перезапуска игры.");

            DeveloperMode = config.Bind("Разработчик", "РежимРазработчика", false,
                "Включает вкладку «3. Разработчик» в окне F8 (hot-reload кода и аккуратная перезагрузка сейва у Хоста).");
            AutoHotReloadOnBuild = config.Bind("Разработчик", "АвтоHotReloadПриСборке", true,
                "При включённом режиме разработчика автоматически перезагружает код после запуска deploy.ps1 -HotReload.");
        }

        public SessionRules CreateInitialRules()
        {
            int[] slots = ParseGuestSlots(DefaultGuestSlots.Value);
            var rules = new SessionRules
            {
                FullSyncMode = DefaultFullSyncMode.Value,
                SyncInnAndCrossroadsTabs = DefaultSyncInnAndCrossroadsTabs.Value,
                ForkVotingEnabled = DefaultForkVoting.Value,
                EncounterVotingEnabled = DefaultEncounterVoting.Value,
                RequireApprovalForGuestSpend = DefaultRequireSpendApproval.Value,
                VoteTimeoutSeconds = DefaultVoteTimeoutSeconds.Value,
                GuestHeroSlots = slots,
                DriverPeerId = SessionRules.HostPeerId
            };
            rules.Normalize();
            return rules;
        }

        public void SaveRulesToConfig(SessionRules rules)
        {
            if (rules == null) return;
            rules.Normalize();
            DefaultFullSyncMode.Value = rules.FullSyncMode;
            DefaultSyncInnAndCrossroadsTabs.Value = rules.SyncInnAndCrossroadsTabs;
            DefaultForkVoting.Value = rules.ForkVotingEnabled;
            DefaultEncounterVoting.Value = rules.EncounterVotingEnabled;
            DefaultRequireSpendApproval.Value = rules.RequireApprovalForGuestSpend;
            DefaultVoteTimeoutSeconds.Value = rules.VoteTimeoutSeconds;
            DefaultGuestSlots.Value = $"{rules.GuestHeroSlots[0] + 1},{rules.GuestHeroSlots[1] + 1}";
        }

        private static int[] ParseGuestSlots(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return new[] { 2, 3 };
            string[] parts = raw.Split(',', ';', ' ');
            int s0 = -1;
            int s1 = -1;
            foreach (string p in parts)
            {
                if (int.TryParse(p.Trim(), out int val) && val >= 1 && val <= 4)
                {
                    int zb = val - 1;
                    if (s0 < 0) s0 = zb;
                    else if (zb != s0) { s1 = zb; break; }
                }
            }
            return (s0 >= 0 && s1 >= 0) ? new[] { s0, s1 } : new[] { 2, 3 };
        }
    }
}
