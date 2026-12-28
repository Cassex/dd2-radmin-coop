using BepInEx.Configuration;
using UnityEngine;
using Dd2RadminCoop.Core.Domain;
using Dd2RadminCoop.Core.Protocol;

namespace Dd2RadminCoop.Plugin.Config
{
    public sealed class PluginSettings
    {
        public ConfigEntry<string> Language { get; }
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

        public ConfigEntry<int> DefaultVoteTimeoutSeconds { get; }
        public ConfigEntry<string> DefaultGuestSlots { get; }
        public ConfigEntry<string> SavedHeroOwnershipHints { get; }

        public ConfigEntry<bool> DeveloperMode { get; }
        public ConfigEntry<bool> AutoHotReloadOnBuild { get; }

        public PluginSettings(ConfigFile config)
        {
            Language = config.Bind("Interface", "Language", "EN",
                "Mod UI language: EN (English, default) or RU (Russian). Can also be switched in-game in the F8 menu.");
            PlayerName = config.Bind("Сессия", "ИмяИгрока", "Player",
                "Your display name shown to your partner in the lobby, HUD, and partner cursor.");
            LastHostAddress = config.Bind("Сессия", "АдресХоста", "26.0.0.1",
                "Last Host IP address in Radmin VPN for quick manual connect.");
            GamePort = config.Bind("Сессия", "ПортИгры", ProtocolConstants.DefaultGamePort,
                "Primary UDP port for the co-op session (default 26952).");
            DiscoveryPort = config.Bind("Сессия", "ПортПоискаRadmin", ProtocolConstants.DefaultDiscoveryPort,
                "UDP port for automatic room discovery on Radmin VPN / LAN (default 26953).");

            MenuHotkey = config.Bind("Управление", "КлавишаМеню", KeyCode.F8,
                "Hotkey to open/close the main co-op menu.");
            PassWheelHotkey = config.Bind("Управление", "КлавишаПередачиРуля", KeyCode.F7,
                "Quick hotkey to pass or reclaim stagecoach driving control.");
            ShowHudOverlay = config.Bind("Интерфейс", "ПоказыватьHUD", true,
                "Show the compact HUD panel (ping, mode, driver, and status).");
            HudCollapsed = config.Bind("Интерфейс", "СвернутьHUD", false,
                "Whether the compact HUD is collapsed into a single bar.");
            HudPosX = config.Bind("Интерфейс", "ПозицияHUD_X", -1f,
                "Horizontal HUD position (-1 = top-right corner by default).");
            HudPosY = config.Bind("Интерфейс", "ПозицияHUD_Y", 12f,
                "Vertical HUD position.");
            ShowPartnerCursor = config.Bind("Интерфейс", "ПоказыватьУказательНапарника", true,
                "Display your partner's cursor and their active tab badge on screen.");
            ShowLogToasts = config.Bind("Интерфейс", "ОтображатьЛоги", false,
                "Show all popup notifications (spending, purchases, switches, sync). Errors, disconnects, and key statuses (chapter signature, AFK, wheel, hero request) are always shown.");
            LockInputOnDelayOrDesync = config.Bind("Интерфейс", "БлокировкаВводаПриЗадержке", true,
                "Block input for both players during high latency or desync ('Syncing with partner').");
            DisconnectTimeoutMs = config.Bind("Сеть", "ТаймаутОтключенияМс", 20000,
                "Silence timeout in milliseconds before the connection is considered lost.");

            DefaultVoteTimeoutSeconds = config.Bind("ПравилаХоста", "ТаймерГолосованияСек", 20,
                "Legacy vote timeout in seconds.");
            DefaultGuestSlots = config.Bind("ПравилаХоста", "СлотыГероевГостя", "3,4",
                "Legacy slot setting (kept for compatibility); hero assignment is now per-hero in F8.");
            SavedHeroOwnershipHints = config.Bind("ПравилаХоста", "НазначениеГероев", string.Empty,
                "Last hero ownership assignment by ActorGuid (format guid:owner) restored after restart.");

            DeveloperMode = config.Bind("Разработчик", "РежимРазработчика", false,
                "Enables the '3. Developer' tab in the F8 window (code hot-reload and clean save reload for Host).");
            AutoHotReloadOnBuild = config.Bind("Разработчик", "АвтоHotReloadПриСборке", true,
                "When Developer Mode is enabled, automatically reloads code after running deploy.ps1 -HotReload.");
        }

        public SessionRules CreateInitialRules()
        {
            int[] slots = ParseGuestSlots(DefaultGuestSlots.Value);
            var rules = new SessionRules
            {
                FullSyncMode = false,
                SyncInnAndCrossroadsTabs = false,
                ForkVotingEnabled = false,
                EncounterVotingEnabled = false,
                RequireApprovalForGuestSpend = false,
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
