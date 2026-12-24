using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Dd2RadminCoop.Plugin.UI
{
    public static class CoopInput
    {
        private static readonly Dictionary<KeyCode, Key> KeyMapCache = new Dictionary<KeyCode, Key>(32)
        {
            { KeyCode.Alpha0, Key.Digit0 },
            { KeyCode.Alpha1, Key.Digit1 },
            { KeyCode.Alpha2, Key.Digit2 },
            { KeyCode.Alpha3, Key.Digit3 },
            { KeyCode.Alpha4, Key.Digit4 },
            { KeyCode.Alpha5, Key.Digit5 },
            { KeyCode.Alpha6, Key.Digit6 },
            { KeyCode.Alpha7, Key.Digit7 },
            { KeyCode.Alpha8, Key.Digit8 },
            { KeyCode.Alpha9, Key.Digit9 },
            { KeyCode.Return, Key.Enter },
            { KeyCode.LeftControl, Key.LeftCtrl },
            { KeyCode.RightControl, Key.RightCtrl },
            { KeyCode.BackQuote, Key.Backquote },
            { KeyCode.Keypad0, Key.Numpad0 },
            { KeyCode.Keypad1, Key.Numpad1 },
            { KeyCode.Keypad2, Key.Numpad2 },
            { KeyCode.Keypad3, Key.Numpad3 },
            { KeyCode.Keypad4, Key.Numpad4 },
            { KeyCode.Keypad5, Key.Numpad5 },
            { KeyCode.Keypad6, Key.Numpad6 },
            { KeyCode.Keypad7, Key.Numpad7 },
            { KeyCode.Keypad8, Key.Numpad8 },
            { KeyCode.Keypad9, Key.Numpad9 },
            { KeyCode.KeypadEnter, Key.NumpadEnter }
        };
        private static bool _legacyInputDisabled;

        private static Key ResolveInputSystemKey(KeyCode keyCode)
        {
            if (KeyMapCache.TryGetValue(keyCode, out Key cached))
            {
                return cached;
            }

            Key resolved = Enum.TryParse(keyCode.ToString(), ignoreCase: true, out Key parsed) ? parsed : Key.None;
            KeyMapCache[keyCode] = resolved;
            return resolved;
        }

        public static bool WasKeyPressedThisFrame(KeyCode keyCode)
        {
            try
            {
                var kb = Keyboard.current;
                if (kb != null)
                {
                    Key key = ResolveInputSystemKey(keyCode);
                    if (key != Key.None)
                    {
                        return kb[key].wasPressedThisFrame;
                    }
                }
            }
            catch
            {
            }

            if (_legacyInputDisabled) return false;
            try
            {
                return Input.GetKeyDown(keyCode);
            }
            catch (InvalidOperationException)
            {
                _legacyInputDisabled = true;
                return false;
            }
            catch
            {
                return false;
            }
        }

        public static bool WasRightMousePressedThisFrame()
        {
            try
            {
                var mouse = Mouse.current;
                if (mouse != null)
                {
                    return mouse.rightButton.wasPressedThisFrame;
                }
            }
            catch
            {
            }

            if (_legacyInputDisabled) return false;
            try
            {
                return Input.GetMouseButtonDown(1);
            }
            catch (InvalidOperationException)
            {
                _legacyInputDisabled = true;
                return false;
            }
            catch
            {
                return false;
            }
        }

        public static bool IsRightMouseHeld()
        {
            try
            {
                var mouse = Mouse.current;
                if (mouse != null)
                {
                    return mouse.rightButton.isPressed;
                }
            }
            catch
            {
            }

            if (_legacyInputDisabled) return false;
            try
            {
                return Input.GetMouseButton(1);
            }
            catch (InvalidOperationException)
            {
                _legacyInputDisabled = true;
                return false;
            }
            catch
            {
                return false;
            }
        }

        public static Vector2 GetMousePosition()
        {
            try
            {
                var mouse = Mouse.current;
                if (mouse != null)
                {
                    return mouse.position.ReadValue();
                }
            }
            catch
            {
            }

            if (_legacyInputDisabled) return Vector2.zero;
            try
            {
                Vector3 p = Input.mousePosition;
                return new Vector2(p.x, p.y);
            }
            catch (InvalidOperationException)
            {
                _legacyInputDisabled = true;
                return Vector2.zero;
            }
            catch
            {
                return Vector2.zero;
            }
        }
    }
}
