using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace FocusMixer
{
    class App : ApplicationContext
    {
        public readonly Settings Cfg;
        readonly Engine engine;
        readonly WebServer server;
        readonly Control ui;
        readonly OsdWindow osd;
        readonly NotifyIcon tray;
        readonly Timer hookTimer;
        readonly Native.LowLevelKeyboardProc hookProc;
        IntPtr hook;
        ToolStripMenuItem interceptItem;

        public bool HookActive { get { return hook != IntPtr.Zero; } }

        public App(bool trayOnly, bool updated)
        {
            Cfg = Settings.Load();

            ui = new Control();
            var h = ui.Handle; // create the window handle needed for BeginInvoke
            osd = new OsdWindow();
            h = osd.Handle;

            engine = new Engine(Cfg, this);
            engine.Start();

            ReloadHotkeys();
            hookProc = HookCallback;
            InstallHook();
            // Windows sometimes drops low-level hooks silently -> renew them regularly
            hookTimer = new Timer { Interval = 5 * 60 * 1000 };
            hookTimer.Tick += (s, e) => InstallHook();
            hookTimer.Start();

            server = new WebServer(Route);
            if (server.Start(Program.DefaultPort))
            {
                try { File.WriteAllText(Program.PortFile, server.Port.ToString()); } catch { }
            }
            else Program.Log("No free port found for the user interface.");

            tray = BuildTray();
            if (updated) Autostart.Refresh();

            Updater.Found += v => ui.BeginInvoke(new Action(() => OnUpdateFound(v)));
            if (Cfg.CheckUpdates) Updater.CheckAsync(4000);
            // the mixer usually runs for days in the tray: check again twice a day
            updateTimer = new Timer { Interval = 12 * 60 * 60 * 1000 };
            updateTimer.Tick += (s, e) => { if (Cfg.CheckUpdates) Updater.CheckAsync(0); };
            updateTimer.Start();

            if (!trayOnly && Cfg.OpenOnStart) OpenGui();
        }

        // ------------------------------------------------------------------ Updates

        readonly Timer updateTimer;
        string notifiedVersion;

        void OnUpdateFound(string version)
        {
            if (version == notifiedVersion) return;
            notifiedVersion = version;
            // With the window open, the page shows its own dialog; otherwise a notification from the tray
            if (Native.FindWindow("Chrome_WidgetWin_1", Program.Title) != IntPtr.Zero) return;
            tray.BalloonTipTitle = L.T("Update verfügbar", "Update available");
            tray.BalloonTipText = string.Format(L.T("Focus Mixer {0} ist da. Klicke hier, um es zu installieren.",
                                                    "Focus Mixer {0} is out. Click here to install it."), version);
            tray.BalloonTipIcon = ToolTipIcon.Info;
            tray.ShowBalloonTip(10000);
        }

        /// <summary>Saves the settings on the UI thread (callable from any thread).</summary>
        public void SaveSettingsLater()
        {
            try { ui.BeginInvoke(new Action(Cfg.Save)); } catch (InvalidOperationException) { }
        }

        void InstallUpdate()
        {
            Updater.InstallAsync(() => ui.BeginInvoke(new Action(Quit)));
        }

        // ------------------------------------------------------------------ Keyboard hook

        void InstallHook()
        {
            IntPtr old = hook;
            IntPtr fresh = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, hookProc, Native.GetModuleHandle(null), 0);
            if (fresh == IntPtr.Zero)
            {
                Program.Log("Keyboard hook failed: " + Marshal.GetLastWin32Error());
                return;
            }
            hook = fresh;
            if (old != IntPtr.Zero) Native.UnhookWindowsHookEx(old);
        }

        // Custom shortcuts: index 0 = louder, 1 = quieter, 2 = mute
        static readonly int[] ActionVk = { Native.VK_VOLUME_UP, Native.VK_VOLUME_DOWN, Native.VK_VOLUME_MUTE };
        readonly int[] hkVk = new int[3];
        readonly int[] hkMods = new int[3];
        readonly HashSet<int> swallowUp = new HashSet<int>();
        readonly object captureSync = new object();
        string captureAction;   // "up" | "down" | "mute" while recording
        string captureError;    // "modifier" | "volume"
        DateTime captureUntil;

        void ReloadHotkeys()
        {
            string[] vals = { Cfg.HkUp, Cfg.HkDown, Cfg.HkMute };
            for (int i = 0; i < 3; i++)
            {
                int vk, mods;
                if (Hotkeys.TryParse(vals[i], out vk, out mods)) { hkVk[i] = vk; hkMods[i] = mods; }
                else { hkVk[i] = 0; hkMods[i] = 0; }
            }
        }

        IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int vk = Marshal.ReadInt32(lParam);
                int msg = wParam.ToInt32();
                bool down = msg == Native.WM_KEYDOWN || msg == Native.WM_SYSKEYDOWN;
                bool up = msg == 0x0101 || msg == 0x0105;

                // Also swallow the release of a key we swallowed
                if (up && swallowUp.Remove(vk)) return new IntPtr(1);

                // Recording a new shortcut
                if (captureAction != null && down && !Hotkeys.IsModifier(vk) && vk != 0xE8)
                {
                    if (DateTime.UtcNow > captureUntil) captureAction = null;
                    else
                    {
                        int mods = Hotkeys.CurrentMods();
                        Capture(vk, mods);
                        swallowUp.Add(vk);
                        Hotkeys.MaskMenu(mods);
                        return new IntPtr(1);
                    }
                }

                // Volume keys / volume wheel
                // (a volume wheel and louder/quieter keys send the same keys; each can be turned off on its own)
                if ((Cfg.Intercept && (vk == Native.VK_VOLUME_UP || vk == Native.VK_VOLUME_DOWN)) || (Cfg.MuteKey && vk == Native.VK_VOLUME_MUTE))
                {
                    if (down) engine.OnKey(vk, Native.GetForegroundWindow());
                    return new IntPtr(1); // swallow the key -> the Windows volume stays untouched
                }

                // Custom shortcuts
                if (down)
                {
                    for (int i = 0; i < 3; i++)
                    {
                        if (hkVk[i] != vk) continue;
                        int mods = Hotkeys.CurrentMods();
                        if (mods != hkMods[i]) continue;
                        engine.OnKey(ActionVk[i], Native.GetForegroundWindow(), true);
                        swallowUp.Add(vk);
                        Hotkeys.MaskMenu(mods);
                        return new IntPtr(1);
                    }
                }
            }
            return Native.CallNextHookEx(hook, nCode, wParam, lParam);
        }

        // Runs inside the hook (UI thread): only set fields here, save afterwards
        void Capture(int vk, int mods)
        {
            lock (captureSync)
            {
                if (vk == 0x1B && mods == 0) { captureAction = null; captureError = null; return; } // Esc = cancel
                if (Hotkeys.IsVolumeKey(vk)) { captureError = "volume"; return; }
                // single keys without Ctrl/Alt/Shift/Win are allowed; the UI warns about typing keys

                string val = Hotkeys.Format(vk, mods);
                if (Cfg.HkUp == val) Cfg.HkUp = "";
                if (Cfg.HkDown == val) Cfg.HkDown = "";
                if (Cfg.HkMute == val) Cfg.HkMute = "";
                if (captureAction == "up") Cfg.HkUp = val;
                else if (captureAction == "down") Cfg.HkDown = val;
                else Cfg.HkMute = val;
                captureAction = null;
                captureError = null;
                ReloadHotkeys();
            }
            ui.BeginInvoke(new Action(Cfg.Save));
        }

        public object CaptureInfo()
        {
            lock (captureSync)
            {
                if (captureAction == null) return null;
                if (DateTime.UtcNow > captureUntil) { captureAction = null; return null; }
                return new Dictionary<string, object> { { "action", captureAction }, { "error", captureError } };
            }
        }

        void StartCapture(string action)
        {
            lock (captureSync)
            {
                captureAction = Array.IndexOf(Hotkeys.Actions, action) >= 0 ? action : null;
                captureError = null;
                captureUntil = DateTime.UtcNow.AddSeconds(20);
            }
        }

        void ClearHotkey(string action)
        {
            lock (captureSync)
            {
                if (action == "up") Cfg.HkUp = "";
                else if (action == "down") Cfg.HkDown = "";
                else if (action == "mute") Cfg.HkMute = "";
                ReloadHotkeys();
            }
            Cfg.Save();
        }

        // ------------------------------------------------------------------ OSD

        public void ShowOsd(int iconId, string name, int pct, bool muted, string note, IntPtr hwnd, bool force)
        {
            if (!force && !Cfg.Osd) return;
            string pos = Cfg.OsdPos;
            try
            {
                ui.BeginInvoke(new Action(() => osd.ShowValue(iconId, name, pct, muted, note, pos, hwnd)));
            }
            catch (InvalidOperationException) { }
        }

        // ------------------------------------------------------------------ Tray

        NotifyIcon BuildTray()
        {
            var menu = new ContextMenuStrip();
            menu.Renderer = new DarkRenderer();
            menu.ShowImageMargin = false;
            menu.ShowCheckMargin = true;
            menu.Font = new Font("Segoe UI", 9.5f);
            menu.Padding = new Padding(4);

            var open = new ToolStripMenuItem("", null, (s, e) => OpenGui());
            open.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            interceptItem = new ToolStripMenuItem("");
            interceptItem.Checked = Cfg.Intercept;
            interceptItem.CheckOnClick = true;
            interceptItem.CheckedChanged += (s, e) => { Cfg.Intercept = interceptItem.Checked; Cfg.Save(); };
            var quit = new ToolStripMenuItem("", null, (s, e) => Quit());
            // Set the texts in the current language every time the menu opens
            EventHandler texts = (s, e) =>
            {
                open.Text = L.T("Mixer öffnen", "Open mixer");
                interceptItem.Text = L.T("Lautstärkerad steuert Apps", "Volume wheel / keys control apps");
                quit.Text = L.T("Beenden", "Quit");
            };
            texts(null, EventArgs.Empty);
            menu.Opening += (s, e) => texts(s, e);
            foreach (ToolStripItem it in new ToolStripItem[] { open, interceptItem, quit })
                it.Padding = new Padding(4, 5, 4, 5);

            menu.Items.Add(open);
            menu.Items.Add(interceptItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(quit);

            var ni = new NotifyIcon();
            ni.Icon = AppIcon.TrayIcon();
            ni.Text = Program.Title;
            ni.ContextMenuStrip = menu;
            ni.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) OpenGui(); };
            ni.BalloonTipClicked += (s, e) => OpenGui(); // the page then shows the update dialog
            ni.Visible = true;
            return ni;
        }

        void OpenGui()
        {
            if (server.Port > 0) Gui.Open(server.Port);
        }

        void Quit()
        {
            try { hookTimer.Stop(); updateTimer.Stop(); } catch { }
            if (hook != IntPtr.Zero) { Native.UnhookWindowsHookEx(hook); hook = IntPtr.Zero; }
            tray.Visible = false;
            tray.Dispose();
            server.Stop();
            try { File.Delete(Program.PortFile); } catch { }
            ExitThread();
        }

        // ------------------------------------------------------------------ HTTP routes

        Response Route(string method, string rawPath, string body)
        {
            string p = rawPath;
            int q = p.IndexOf('?');
            if (q >= 0) p = p.Substring(0, q);

            if (method == "GET")
            {
                if (p == "/" || p == "/index.html")
                    return Response.Bytes(Resource("index.html"), "text/html; charset=utf-8", "no-store");
                if (p == "/i18n.js")
                    return Response.Bytes(Resource("i18n.js"), "text/javascript; charset=utf-8", "no-store");
                if (p == "/favicon.png")
                    return Response.Bytes(AppIcon.Png(128), "image/png", "max-age=86400");
                if (p == "/api/state")
                    return Response.Json(engine.Call(() => engine.State()));
                if (p == "/api/levels")
                    return Response.Json(engine.Call(() => engine.Levels()));
                if (p.StartsWith("/api/icon/"))
                {
                    int id;
                    if (int.TryParse(p.Substring(10), out id))
                    {
                        var b = Icons.Get(id);
                        if (b != null) return Response.Bytes(b, "image/png", "max-age=86400");
                    }
                    return Response.Error(404, "No icon");
                }
                return Response.Error(404, "Not found");
            }

            if (method != "POST") return Response.Error(404, "Not found");

            var data = new JavaScriptSerializer().DeserializeObject(string.IsNullOrEmpty(body) ? "{}" : body) as Dictionary<string, object>
                       ?? new Dictionary<string, object>();
            switch (p)
            {
                case "/api/volume":
                    {
                        string key = Str(data, "key");
                        int vol = Int(data, "volume");
                        return Ok(engine.Call(() => engine.SetVolume(key, vol)));
                    }
                case "/api/mute":
                    {
                        string key = Str(data, "key");
                        bool m = Bool(data, "muted");
                        return Ok(engine.Call(() => engine.SetMuteByKey(key, m)));
                    }
                case "/api/master":
                    {
                        int vol = Int(data, "volume");
                        return Ok(engine.Call(() => engine.SetMaster(vol)));
                    }
                case "/api/settings":
                    ApplySettings(data);
                    return Ok(true);
                case "/api/hotkey/capture":
                    StartCapture(Str(data, "action"));
                    return Ok(true);
                case "/api/hotkey/cancel":
                    lock (captureSync) { captureAction = null; captureError = null; }
                    return Ok(true);
                case "/api/hotkey/clear":
                    ClearHotkey(Str(data, "action"));
                    return Ok(true);
                case "/api/output":
                    {
                        string id = Str(data, "id");
                        return Ok(engine.Call(() => engine.SetOutput(id)));
                    }
                case "/api/ownkeys/remove":
                    {
                        string key = Str(data, "key");
                        return Ok(engine.Call(() => engine.ForgetOwnKeys(key)));
                    }
                case "/api/log/clear":
                    return Ok(engine.Call(() => engine.ClearLog()));
                case "/api/osd-test":
                    {
                        IntPtr fg = Native.GetForegroundWindow();
                        engine.Post(() => engine.TestOsd(fg));
                        return Ok(true);
                    }
                case "/api/update/check":
                    Updater.CheckAsync(0);
                    return Ok(true);
                case "/api/update/install":
                    InstallUpdate();
                    return Ok(true);
                case "/api/update/open":
                    {
                        // only ever open this project's GitHub pages
                        string url = Convert.ToString(Updater.State()["url"]);
                        if (!url.StartsWith("https://github.com/" + Program.Repo + "/", StringComparison.OrdinalIgnoreCase)) url = Updater.ReleasesUrl;
                        Gui.TryStart(url, null);
                        return Ok(true);
                    }
                case "/api/quit":
                    ui.BeginInvoke(new Action(Quit));
                    return Ok(true);
            }
            return Response.Error(404, "Not found");
        }

        void ApplySettings(Dictionary<string, object> d)
        {
            object v;
            if (d.TryGetValue("step", out v)) { int s = Convert.ToInt32(v); if (s >= 1 && s <= 25) Cfg.Step = s; }
            if (d.TryGetValue("intercept", out v)) Cfg.Intercept = Convert.ToBoolean(v);
            if (d.TryGetValue("muteKey", out v)) Cfg.MuteKey = Convert.ToBoolean(v);
            if (d.TryGetValue("keepMaster", out v)) Cfg.KeepMaster = Convert.ToBoolean(v);
            if (d.TryGetValue("osd", out v)) Cfg.Osd = Convert.ToBoolean(v);
            if (d.TryGetValue("openOnStart", out v)) Cfg.OpenOnStart = Convert.ToBoolean(v);
            if (d.TryGetValue("osdPos", out v))
            {
                string pos = Convert.ToString(v);
                if (Array.IndexOf(Settings.OsdPositions, pos) >= 0) Cfg.OsdPos = pos;
            }
            if (d.TryGetValue("autostart", out v)) Autostart.Set(Convert.ToBoolean(v));
            if (d.TryGetValue("checkUpdates", out v))
            {
                Cfg.CheckUpdates = Convert.ToBoolean(v);
                if (Cfg.CheckUpdates) Updater.CheckAsync(0);
            }
            if (d.TryGetValue("language", out v))
            {
                string lang = Convert.ToString(v);
                if (L.IsValid(lang)) { Cfg.Language = lang; L.Set(lang); }
            }
            Cfg.Save();
            ui.BeginInvoke(new Action(() => { if (interceptItem.Checked != Cfg.Intercept) interceptItem.Checked = Cfg.Intercept; }));
        }

        readonly Dictionary<string, byte[]> resources = new Dictionary<string, byte[]>();

        byte[] Resource(string name)
        {
            lock (resources)
            {
                byte[] data;
                if (resources.TryGetValue(name, out data)) return data;
                using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
                using (var ms = new MemoryStream())
                {
                    if (s == null) return null;
                    s.CopyTo(ms);
                    data = ms.ToArray();
                }
                resources[name] = data;
                return data;
            }
        }

        static Response Ok(bool ok)
        {
            return Response.Json(new Dictionary<string, object> { { "ok", ok } });
        }

        static string Str(Dictionary<string, object> d, string k)
        {
            object v;
            return d.TryGetValue(k, out v) && v != null ? Convert.ToString(v) : null;
        }

        static int Int(Dictionary<string, object> d, string k)
        {
            object v;
            return d.TryGetValue(k, out v) && v != null ? Convert.ToInt32(v) : 0;
        }

        static bool Bool(Dictionary<string, object> d, string k)
        {
            object v;
            return d.TryGetValue(k, out v) && v != null && Convert.ToBoolean(v);
        }
    }

    /// <summary>Dark, rounded tray menu.</summary>
    class DarkRenderer : ToolStripRenderer
    {
        static readonly Color Bg = Color.FromArgb(30, 22, 38);
        static readonly Color Border = Color.FromArgb(72, 62, 86);
        static readonly Color TextColor = Color.FromArgb(240, 236, 246);
        static readonly Color Hover = Color.FromArgb(48, 98, 227, 192);
        static readonly Color Accent = Color.FromArgb(98, 227, 192);

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using (var b = new SolidBrush(Bg)) e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using (var p = new Pen(Border)) e.Graphics.DrawRectangle(p, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || !e.Item.Enabled) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(2, 1, e.Item.Width - 4, e.Item.Height - 2);
            using (var path = Draw.RoundRect(r, 6))
            using (var b = new SolidBrush(Hover))
                g.FillPath(b, path);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = TextColor;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using (var p = new Pen(Border)) e.Graphics.DrawLine(p, 8, y, e.Item.Width - 8, y);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = e.ImageRectangle;
            float s = r.Height / 16f;
            using (var p = new Pen(Accent, 2f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                g.DrawLines(p, new[] {
                    new PointF(r.X + 3 * s, r.Y + 8.5f * s),
                    new PointF(r.X + 6.5f * s, r.Y + 12 * s),
                    new PointF(r.X + 13 * s, r.Y + 4.5f * s)
                });
            }
        }
    }

    static class Draw
    {
        public static GraphicsPath RoundRect(RectangleF r, float radius)
        {
            var path = new GraphicsPath();
            float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
