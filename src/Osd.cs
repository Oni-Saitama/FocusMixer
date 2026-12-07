using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Windows.Forms;

namespace FocusMixer
{
    /// <summary>
    /// Overlay shown when the volume changes: a semi-transparent, rounded card
    /// (layered window with real alpha channel); never takes focus and lets clicks pass through.
    /// </summary>
    class OsdWindow : Form
    {
        readonly Timer timer;
        readonly Dictionary<int, Bitmap> icons = new Dictionary<int, Bitmap>();
        Bitmap frame;
        Native.POINT framePos;
        int alpha;
        DateTime hideAt;
        float scale = 1f;

        public OsdWindow()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-32000, -32000);
            Size = new Size(1, 1);
            timer = new Timer { Interval = 15 };
            timer.Tick += OnTick;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                // LAYERED | TOOLWINDOW | NOACTIVATE | TRANSPARENT | TOPMOST
                cp.ExStyle |= 0x80000 | 0x80 | 0x08000000 | 0x20 | 0x8;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        public void ShowValue(int iconId, string name, int pct, bool muted, string note, string pos, IntPtr hwnd)
        {
            Screen scr = hwnd != IntPtr.Zero ? Screen.FromHandle(hwnd) : Screen.PrimaryScreen;
            scale = ScaleFor(scr);
            var bmp = Render(IconFor(iconId), name, pct, muted, note, scale);
            Rectangle wa = scr.WorkingArea;
            int x = wa.Left + (wa.Width - bmp.Width) / 2;
            int y;
            if (pos == "top") y = wa.Top + (int)(36 * scale);
            else if (pos == "center") y = wa.Top + (wa.Height - bmp.Height) / 2;
            else y = wa.Bottom - bmp.Height - (int)(56 * scale);

            if (frame != null) frame.Dispose();
            frame = bmp;
            framePos = new Native.POINT { x = x, y = y };
            hideAt = DateTime.UtcNow.AddMilliseconds(1600);
            if (alpha == 0) alpha = 1;
            Apply();
            if (!Visible) Show();
            BringToTop();
            timer.Start();
        }

        // Windows can push the overlay behind normal windows although it is still marked topmost.
        // Only leaving and re-entering the topmost group brings it back (flags: no move, no size, no activate)
        void BringToTop()
        {
            Native.SetWindowPos(Handle, new IntPtr(-2), 0, 0, 0, 0, 0x13);
            Native.SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x13);
        }

        void OnTick(object sender, EventArgs e)
        {
            if (DateTime.UtcNow < hideAt) alpha = Math.Min(255, alpha + 45);
            else alpha = Math.Max(0, alpha - 18);
            if (alpha == 0)
            {
                timer.Stop();
                Hide();
                return;
            }
            Apply();
        }

        void Apply()
        {
            if (frame == null || !IsHandleCreated) return;
            IntPtr screenDc = Native.GetDC(IntPtr.Zero);
            IntPtr memDc = Native.CreateCompatibleDC(screenDc);
            IntPtr hBmp = frame.GetHbitmap(Color.FromArgb(0));
            IntPtr old = Native.SelectObject(memDc, hBmp);
            try
            {
                var size = new Native.SIZE { cx = frame.Width, cy = frame.Height };
                var src = new Native.POINT();
                // glide up slightly while fading in
                int lift = (int)((1f - alpha / 255f) * 10 * scale);
                var dst = new Native.POINT { x = framePos.x, y = framePos.y + lift };
                var blend = new Native.BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = (byte)alpha, AlphaFormat = 1 };
                Native.UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, 2);
            }
            finally
            {
                Native.SelectObject(memDc, old);
                Native.DeleteObject(hBmp);
                Native.DeleteDC(memDc);
                Native.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        Bitmap IconFor(int id)
        {
            if (id <= 0) return null;
            Bitmap b;
            if (icons.TryGetValue(id, out b)) return b;
            var png = Icons.Get(id);
            if (png == null) return null;
            try { b = new Bitmap(new MemoryStream(png)); } catch { b = null; }
            icons[id] = b;
            return b;
        }

        static float ScaleFor(Screen scr)
        {
            try
            {
                var pt = new Native.POINT { x = scr.Bounds.Left + scr.Bounds.Width / 2, y = scr.Bounds.Top + scr.Bounds.Height / 2 };
                IntPtr mon = Native.MonitorFromPoint(pt, 2);
                uint dx, dy;
                if (Native.GetDpiForMonitor(mon, 0, out dx, out dy) == 0 && dx > 0) return dx / 96f;
            }
            catch { }
            return 1f;
        }

        static readonly Dictionary<string, string> fontCache = new Dictionary<string, string>();

        // Japanese and Chinese need their own fonts, otherwise boxes appear
        static string FontFamilyName()
        {
            string code = L.Code;
            string cached;
            if (fontCache.TryGetValue(code, out cached)) return cached;
            string[] candidates =
                code == "ja" ? new[] { "Yu Gothic UI", "Meiryo UI", "MS UI Gothic", "Segoe UI" } :
                code == "zh" ? new[] { "Microsoft YaHei UI", "Microsoft YaHei", "SimSun", "Segoe UI" } :
                new[] { "Segoe UI Variable Display", "Segoe UI Variable Text", "Segoe UI" };
            string found = FontFamily.GenericSansSerif.Name;
            foreach (var name in candidates)
            {
                try { using (new FontFamily(name)) { found = name; break; } }
                catch (ArgumentException) { }
            }
            fontCache[code] = found;
            return found;
        }

        /// <summary>Writes a sample overlay as PNG (used for the screenshots in the README).</summary>
        public static void WriteSample(string path)
        {
            using (var icon = new Bitmap(64, 64, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(icon))
                using (var p = Draw.RoundRect(new RectangleF(2, 2, 60, 60), 18))
                using (var b = new SolidBrush(Color.FromArgb(29, 185, 84)))
                using (var f = new Font("Segoe UI", 30, FontStyle.Bold, GraphicsUnit.Pixel))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.FillPath(b, p);
                    g.DrawString("S", f, Brushes.White, new RectangleF(0, 0, 64, 64),
                                 new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center });
                }
                using (var bmp = Render(icon, "Spotify", 45, false, null, 2f)) bmp.Save(path, ImageFormat.Png);
            }
        }

        static Bitmap Render(Bitmap icon, string name, int pct, bool muted, string note, float s)
        {
            int W = (int)(360 * s), H = (int)(84 * s);
            var bmp = new Bitmap(W, H, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                var pal = Palette.Current;
                var rect = new RectangleF(0.5f, 0.5f, W - 1.5f, H - 1.5f);
                using (var path = Draw.RoundRect(rect, 12 * s))
                {
                    using (var bg = new SolidBrush(Color.FromArgb(248, pal.Bg)))
                        g.FillPath(bg, path);
                    using (var pen = new Pen(pal.Stroke, Math.Max(1f, s)))
                        g.DrawPath(pen, path);
                }

                float pad = 18 * s;
                float box = 48 * s;
                var boxRect = new RectangleF(pad, (H - box) / 2, box, box);
                using (var bp = Draw.RoundRect(boxRect, 8 * s))
                using (var bb = new SolidBrush(pal.Box))
                    g.FillPath(bb, bp);
                float isz = 32 * s;
                var iconRect = new RectangleF(boxRect.X + (box - isz) / 2, boxRect.Y + (box - isz) / 2, isz, isz);
                if (icon != null) g.DrawImage(icon, iconRect);
                else DrawSpeaker(g, iconRect, pal.Text);

                float tx = boxRect.Right + 14 * s;
                float right = W - pad;
                string fam = FontFamilyName();
                using (var nameFont = new Font(fam, 15 * s, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var valFont = new Font(fam, 21 * s, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var noteFont = new Font(fam, 12.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var white = new SolidBrush(pal.Text))
                using (var dim = new SolidBrush(pal.Dim))
                using (var accent = new SolidBrush(muted ? pal.Muted : pal.Accent))
                {
                    string val = pct < 0 ? "" : (muted ? L.T("Stumm", "Muted") : pct + " %");
                    var valFmt = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center };
                    SizeF vs = val.Length > 0 ? g.MeasureString(val, valFont) : SizeF.Empty;
                    var nameRect = new RectangleF(tx, 15 * s, right - tx - vs.Width - 8 * s, 24 * s);
                    var nameFmt = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter, LineAlignment = StringAlignment.Center };
                    g.DrawString(name ?? "", nameFont, white, nameRect, nameFmt);
                    if (val.Length > 0) g.DrawString(val, valFont, accent, new RectangleF(tx, 13 * s, right - tx, 28 * s), valFmt);

                    if (note != null || pct < 0)
                    {
                        g.DrawString(note ?? "", noteFont, dim, new RectangleF(tx, 44 * s, right - tx, 22 * s), nameFmt);
                    }
                    else
                    {
                        float by = 52 * s, bh = 6 * s;
                        var track = new RectangleF(tx, by, right - tx, bh);
                        using (var tp = Draw.RoundRect(track, bh / 2))
                        using (var tb = new SolidBrush(pal.Track))
                            g.FillPath(tb, tp);
                        float fw = track.Width * Math.Max(0, Math.Min(100, pct)) / 100f;
                        if (fw >= bh)
                        {
                            var fill = new RectangleF(tx, by, fw, bh);
                            Color c = muted ? pal.Dim : pal.Accent;
                            using (var fp = Draw.RoundRect(fill, bh / 2))
                            using (var fb = new SolidBrush(c))
                                g.FillPath(fb, fp);
                        }
                    }
                }
            }
            return bmp;
        }

        static void DrawSpeaker(Graphics g, RectangleF r, Color c)
        {
            float u = r.Width / 24f;
            using (var b = new SolidBrush(c))
            using (var p = new Pen(c, 2 * u) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                g.FillPolygon(b, new[] {
                    new PointF(r.X + 3 * u, r.Y + 9 * u), new PointF(r.X + 7 * u, r.Y + 9 * u),
                    new PointF(r.X + 12 * u, r.Y + 5 * u), new PointF(r.X + 12 * u, r.Y + 19 * u),
                    new PointF(r.X + 7 * u, r.Y + 15 * u), new PointF(r.X + 3 * u, r.Y + 15 * u)
                });
                g.DrawArc(p, r.X + 9 * u, r.Y + 8 * u, 8 * u, 8 * u, -50, 100);
                g.DrawArc(p, r.X + 7 * u, r.Y + 4 * u, 16 * u, 16 * u, -50, 100);
            }
        }
    }

    static class AppIcon
    {
        static readonly Dictionary<int, byte[]> pngCache = new Dictionary<int, byte[]>();

        public static Bitmap Render(int size)
        {
            var b = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(b))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                float s = size / 64f;
                // the volume wheel: dark tile, knob with a marker, blue level arc around it
                var rect = new RectangleF(2 * s, 2 * s, 60 * s, 60 * s);
                using (var path = Draw.RoundRect(rect, 14 * s))
                using (var tile = new SolidBrush(Color.FromArgb(32, 32, 32)))
                    g.FillPath(tile, path);
                var ring = new RectangleF(12 * s, 12 * s, 40 * s, 40 * s);
                float w = 5 * s;
                using (var track = new Pen(Color.FromArgb(58, 58, 58), w))
                    g.DrawEllipse(track, ring);
                using (var level = new Pen(Color.FromArgb(76, 194, 255), w) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    g.DrawArc(level, ring, 135, 200);
                using (var knob = new SolidBrush(Color.FromArgb(51, 51, 51)))
                    g.FillEllipse(knob, 20 * s, 20 * s, 24 * s, 24 * s);
                float d = Math.Max(1.5f, 2.6f * s);
                g.FillEllipse(Brushes.White, 38.3f * s - d, 29 * s - d, 2 * d, 2 * d);
            }
            return b;
        }

        public static byte[] Png(int size)
        {
            lock (pngCache)
            {
                byte[] data;
                if (pngCache.TryGetValue(size, out data)) return data;
                using (var bmp = Render(size))
                using (var ms = new MemoryStream())
                {
                    bmp.Save(ms, ImageFormat.Png);
                    data = ms.ToArray();
                }
                pngCache[size] = data;
                return data;
            }
        }

        public static Icon TrayIcon()
        {
            int size = Math.Max(16, SystemInformation.SmallIconSize.Width);
            using (var bmp = Render(size))
                return Icon.FromHandle(bmp.GetHicon());
        }

        /// <summary>Writes an .ico file (PNG entries) for the program icon.</summary>
        public static void WriteIco(string path)
        {
            int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 256 };
            var images = new List<byte[]>();
            foreach (int sz in sizes) images.Add(Png(sz));
            using (var fs = File.Create(path))
            using (var w = new BinaryWriter(fs))
            {
                w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
                int offset = 6 + 16 * sizes.Length;
                for (int i = 0; i < sizes.Length; i++)
                {
                    w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                    w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                    w.Write((byte)0); w.Write((byte)0);
                    w.Write((short)1); w.Write((short)32);
                    w.Write(images[i].Length);
                    w.Write(offset);
                    offset += images[i].Length;
                }
                foreach (var img in images) w.Write(img);
            }
        }
    }

    /// <summary>Overlay and tray menu colors for the chosen design, the same as in the window.</summary>
    class Palette
    {
        public Color Bg, Stroke, Text, Dim, Accent, Box, Track, Muted, Hover;

        /// <summary>Set by the host: the design currently chosen in the settings.</summary>
        public static Func<string> Design = () => "system";

        public static Palette Current
        {
            get
            {
                // Windows 11 grays with the Windows accent color
                bool dark = IsDark(Design());
                var p = dark
                    ? Make(0x2B2B2B, 0xFFFFFF, 0x1A, 0xFFFFFF, 0xC5C5C5, 0x4CC2FF, 0x3A3A3A, 0x3A3A3A, 0xFF99A4, true)
                    : Make(0xFBFBFB, 0x000000, 0x1A, 0x1A1A1A, 0x5F5F5F, 0x005FB8, 0xEDEDED, 0xD6D6D6, 0xC42B1C, false);
                var a = Ui.Theme.FluentAccent(dark);
                p.Accent = Color.FromArgb(a.R, a.G, a.B);
                return p;
            }
        }

        static Palette Make(int bg, int stroke, int strokeAlpha, int text, int dim, int accent, int box, int track, int muted, bool dark)
        {
            return new Palette
            {
                Bg = C(bg), Stroke = Color.FromArgb(strokeAlpha, C(stroke)),
                Text = C(text), Dim = C(dim), Accent = C(accent),
                Box = C(box), Track = C(track), Muted = C(muted),
                Hover = dark ? Color.FromArgb(20, 255, 255, 255) : Color.FromArgb(14, 0, 0, 0)
            };
        }

        static Color C(int rgb) { return Color.FromArgb(255, Color.FromArgb(rgb)); }

        public static bool IsDark(string design) { return design == "dark" || (design != "light" && WindowsDark()); }

        static bool WindowsDark()
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                    return k != null && k.GetValue("AppsUseLightTheme") is int v && v == 0;
            }
            catch { return false; }
        }
    }
}
