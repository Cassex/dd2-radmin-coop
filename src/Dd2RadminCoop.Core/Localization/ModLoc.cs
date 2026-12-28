using System;

namespace Dd2RadminCoop.Core.Localization
{
    public enum ModLanguage : byte
    {
        En = 0,
        Ru = 1
    }

    /// <summary>
    /// Lightweight runtime localization helper shared by Core and Runtime (zero Unity/BepInEx dependencies).
    /// English (ModLanguage.En) is the default language; switching at runtime updates all UI, toasts, and logs immediately.
    /// </summary>
    public static class ModLoc
    {
        private static volatile int _current = (int)ModLanguage.En;

        public static ModLanguage Current
        {
            get => (ModLanguage)_current;
            set
            {
                int next = (int)value;
                if (_current == next) return;
                _current = next;
                LanguageChanged?.Invoke(value);
            }
        }

        public static bool IsRussian => _current == (int)ModLanguage.Ru;

        public static event Action<ModLanguage> LanguageChanged;

        public static string T(string en, string ru)
        {
            return _current == (int)ModLanguage.Ru ? ru : en;
        }

        public static ModLanguage ParseOrDefault(string raw, ModLanguage fallback = ModLanguage.En)
        {
            if (string.IsNullOrWhiteSpace(raw)) return fallback;
            string s = raw.Trim();
            if (s.Equals("ru", StringComparison.OrdinalIgnoreCase)
                || s.Equals("russian", StringComparison.OrdinalIgnoreCase)
                || s.Equals("rus", StringComparison.OrdinalIgnoreCase)
                || s.Equals("русский", StringComparison.OrdinalIgnoreCase)
                || s.Equals("рус", StringComparison.OrdinalIgnoreCase))
            {
                return ModLanguage.Ru;
            }

            if (s.Equals("en", StringComparison.OrdinalIgnoreCase)
                || s.Equals("english", StringComparison.OrdinalIgnoreCase)
                || s.Equals("eng", StringComparison.OrdinalIgnoreCase)
                || s.Equals("английский", StringComparison.OrdinalIgnoreCase))
            {
                return ModLanguage.En;
            }

            return fallback;
        }

        public static string ToConfigCode(ModLanguage lang)
        {
            return lang == ModLanguage.Ru ? "RU" : "EN";
        }
    }
}
