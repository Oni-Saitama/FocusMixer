using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace FocusMixer
{
    /// <summary>
    /// Custom shortcuts (for keyboards without a volume wheel).
    /// Stored as "mods:vk", e.g. "3:38" = Ctrl+Alt+Up arrow.
    /// </summary>
    static class Hotkeys
    {
        public const int Ctrl = 1, Alt = 2, Shift = 4, Win = 8;
        public static readonly string[] Actions = { "up", "down", "mute", "device" };

        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint mapType);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetKeyNameText(int lParam, StringBuilder sb, int size);
        [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

        static bool Down(int vk) { return (GetAsyncKeyState(vk) & 0x8000) != 0; }

        public static int CurrentMods()
        {
            int m = 0;
            if (Down(0x11)) m |= Ctrl;
            if (Down(0x12)) m |= Alt;
            if (Down(0x10)) m |= Shift;
            if (Down(0x5B) || Down(0x5C)) m |= Win;
            return m;
        }

        public static bool IsModifier(int vk)
        {
            return (vk >= 0x10 && vk <= 0x12) || (vk >= 0xA0 && vk <= 0xA5) || vk == 0x5B || vk == 0x5C;
        }

        public static bool IsVolumeKey(int vk)
        {
            return vk == Native.VK_VOLUME_UP || vk == Native.VK_VOLUME_DOWN || vk == Native.VK_VOLUME_MUTE;
        }

        /// <summary>Keys nobody needs for typing, so binding them alone costs nothing.</summary>
        public static bool FreeKey(int vk)
        {
            return (vk >= 0x7C && vk <= 0x87)      // F13–F24
                || vk == 0x13 || vk == 0x91        // Pause, Scroll Lock
                || (vk >= 0xA6 && vk <= 0xAC)      // browser keys
                || (vk >= 0xB0 && vk <= 0xB7);     // media, mail and app keys
        }

        public static bool TryParse(string s, out int vk, out int mods)
        {
            vk = 0; mods = 0;
            if (string.IsNullOrEmpty(s)) return false;
            var p = s.Split(':');
            return p.Length == 2 && int.TryParse(p[0], out mods) && int.TryParse(p[1], out vk) && vk > 0 && vk < 256;
        }

        public static string Format(int vk, int mods) { return mods + ":" + vk; }

        /// <summary>Key name from the keyboard layout (e.g. "Ü", "Num +") as a fallback for the user interface.</summary>
        public static string KeyName(int vk)
        {
            try
            {
                uint scan = MapVirtualKey((uint)vk, 0);
                bool ext = (vk >= 0x21 && vk <= 0x2E) || vk == 0x6F || vk == 0x90 || vk == 0x5B || vk == 0x5C || vk == 0x5D;
                int lParam = (int)(scan << 16) | (ext ? 1 << 24 : 0);
                var sb = new StringBuilder(64);
                if (scan != 0 && GetKeyNameText(lParam, sb, sb.Capacity) > 0) return sb.ToString();
            }
            catch { }
            return "0x" + vk.ToString("X2");
        }

        /// <summary>
        /// After swallowing an Alt or Win combination, send an unassigned key
        /// so that neither the Start menu nor a menu bar opens on release.
        /// </summary>
        public static void MaskMenu(int mods)
        {
            if ((mods & (Alt | Win)) == 0) return;
            keybd_event(0xE8, 0, 0, UIntPtr.Zero);
            keybd_event(0xE8, 0, 2, UIntPtr.Zero);
        }

        public static object Describe(string s)
        {
            int vk, mods;
            if (!TryParse(s, out vk, out mods)) return null;
            return new Dictionary<string, object> {
                { "vk", vk }, { "mods", mods }, { "name", KeyName(vk) },
                // a single typing key (letter, F5, arrow …) is swallowed everywhere -> the UI shows a warning
                { "typing", mods == 0 && !FreeKey(vk) }
            };
        }
    }
}
