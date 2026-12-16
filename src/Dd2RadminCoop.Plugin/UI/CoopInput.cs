using System;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Dd2RadminCoop.Plugin.UI
{
    public static class CoopInput
    {
        public static bool WasKeyPressedThisFrame(KeyCode keyCode)
        {
            try
            {
                var kb = Keyboard.current;
                if (kb != null && Enum.TryParse(keyCode.ToString(), ignoreCase: true, out Key key) && key != Key.None)
                {
                    return kb[key].wasPressedThisFrame;
                }
            }
            catch
            {
            }

            try
            {
                return Input.GetKeyDown(keyCode);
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

            try
            {
                return Input.GetMouseButtonDown(1);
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

            try
            {
                return Input.GetMouseButton(1);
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

            try
            {
                Vector3 p = Input.mousePosition;
                return new Vector2(p.x, p.y);
            }
            catch
            {
                return Vector2.zero;
            }
        }
    }
}
