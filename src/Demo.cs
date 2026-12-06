using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;

namespace FocusMixer
{
    /// <summary>
    /// Made-up apps, devices and history for the README screenshots (start with --demo, or --demo-update
    /// to also show the update dialog). Only what the window shows is replaced: real volumes are never touched.
    /// </summary>
    static class Demo
    {
        public static bool On, WithUpdate;

        class App { public string Key, Name, Letter; public Color Color; public int Volume; public bool Muted, Active, Focus, System, Locked; public double Peak; public int Icon; }

        static readonly App[] apps = {
            new App { Key = "demo:discord", Name = "Discord", Letter = "D", Color = Color.FromArgb(88, 101, 242), Volume = 80, Active = true, Locked = true, Peak = 0.45 },
            new App { Key = "demo:firefox", Name = "Firefox", Letter = "F", Color = Color.FromArgb(255, 113, 57), Volume = 60 },
            new App { Key = "demo:game", Name = "My Game", Letter = "G", Color = Color.FromArgb(229, 72, 77), Volume = 70, Muted = true, Active = true },
            new App { Key = "demo:spotify", Name = "Spotify", Letter = "S", Color = Color.FromArgb(29, 185, 84), Volume = 45, Active = true, Focus = true, Peak = 0.6 },
            new App { Key = "demo:system", Name = "System sounds", Volume = 100, System = true },
        };
        static bool iconsMade;

        /// <summary>Replaces the live audio data in a State() result.</summary>
        public static void Apply(Dictionary<string, object> d)
        {
            if (!iconsMade)
            {
                foreach (var a in apps) if (a.Letter != null) a.Icon = Icons.Add(Tile(a.Letter, a.Color));
                iconsMade = true;
            }
            var list = new List<object>();
            App focus = null;
            foreach (var a in apps)
            {
                if (a.Focus) focus = a;
                list.Add(new Dictionary<string, object> {
                    { "key", a.Key }, { "name", a.Name }, { "icon", a.Icon }, { "volume", a.Volume }, { "muted", a.Muted },
                    { "peak", a.Peak }, { "active", a.Active }, { "focused", false }, { "locked", a.Locked }, { "system", a.System } });
            }
            d["apps"] = list;
            d["focus"] = new Dictionary<string, object> {
                { "name", focus.Name }, { "icon", focus.Icon }, { "hasAudio", true }, { "volume", focus.Volume },
                { "muted", false }, { "peak", focus.Peak }, { "active", true } };
            d["master"] = new Dictionary<string, object> {
                { "volume", 100 }, { "muted", false }, { "available", true }, { "device", "Speakers (Realtek Audio)" }, { "corrections", 0 } };
            d["devices"] = new List<object> {
                Device("demo:hs", "Headphones (HyperX Cloud II)", "headphones", false),
                Device("demo:lg", "LG ULTRAGEAR (NVIDIA High Definition Audio)", "display", false),
                Device("demo:sp", "Speakers (Realtek Audio)", "speaker", true) };
            d["log"] = new List<object> {
                Log("21:14:08", "Spotify", "wheel", 50, 45, false),
                Log("21:13:52", "My Game", "mute", 70, 70, true),
                Log("21:12:31", "Discord", "ui", 65, 80, false),
                Log("21:10:17", "Firefox", "shortcut", 50, 60, false),
                Log("21:09:44", "Spotify", "wheel", 60, 50, false) };
            d["update"] = WithUpdate
                ? new Dictionary<string, object> {
                    { "status", "available" }, { "error", null }, { "progress", 0 }, { "current", "1.1.0" }, { "latest", "1.2.0" },
                    { "notes", "## New\n- Lock the volume of single apps\n- Hold Ctrl to change all other apps\n- Hold the Windows volume at any value\n\n## Fixes\n- Text is easier to read in the dark and light designs" },
                    { "url", Updater.ReleasesUrl }, { "canInstall", true }, { "checked", "21:15" } }
                : new Dictionary<string, object> {
                    { "status", "uptodate" }, { "error", null }, { "progress", 0 }, { "current", Program.Version }, { "latest", Program.Version },
                    { "url", Updater.ReleasesUrl }, { "canInstall", false }, { "checked", "21:15" } };
        }

        /// <summary>Replaces the live meter values in a Levels() result.</summary>
        public static void Levels(Dictionary<string, object> d)
        {
            foreach (var a in apps) d[a.Key] = a.Muted ? 0.0 : a.Peak;
            d["@focus"] = 0.6;
        }

        static Dictionary<string, object> Device(string id, string name, string kind, bool def)
        {
            return new Dictionary<string, object> { { "id", id }, { "name", name }, { "kind", kind }, { "default", def }, { "cycle", true } };
        }

        static Dictionary<string, object> Log(string time, string name, string kind, int from, int to, bool muted)
        {
            int icon = 0;
            foreach (var a in apps) if (a.Name == name) icon = a.Icon;
            return new Dictionary<string, object> { { "time", time }, { "name", name }, { "icon", icon }, { "kind", kind }, { "from", from }, { "to", to }, { "muted", muted } };
        }

        // a neutral letter tile instead of a real app logo
        static byte[] Tile(string letter, Color color)
        {
            using (var bmp = new Bitmap(64, 64, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp))
                using (var p = Draw.RoundRect(new RectangleF(2, 2, 60, 60), 16))
                using (var b = new SolidBrush(color))
                using (var f = new Font("Segoe UI", 30, FontStyle.Bold, GraphicsUnit.Pixel))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.FillPath(b, p);
                    g.DrawString(letter, f, Brushes.White, new RectangleF(0, 0, 64, 64),
                                 new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center });
                }
                using (var ms = new MemoryStream()) { bmp.Save(ms, ImageFormat.Png); return ms.ToArray(); }
            }
        }
    }
}
