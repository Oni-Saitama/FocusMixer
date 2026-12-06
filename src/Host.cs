using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace FocusMixer
{
    /// <summary>
    /// Everything that runs without the window: audio engine, keyboard hook, tray icon, overlay and updates.
    /// Lives on the WinUI thread; the window (Ui.MainWindow) only reads state and calls the methods here.
    /// </summary>
    class Host
    {
        public readonly Settings Cfg;
        public readonly Engine Engine;
        readonly Control ui;
        readonly OsdWindow osd;
        readonly NotifyIcon tray;
        readonly System.Windows.Forms.Timer hookTimer;
        readonly Native.LowLevelKeyboardProc hookProc;
        readonly Action showWindow, exit;
        IntPtr hook;
        ToolStripMenuItem interceptItem;

        public bool HookActive { get { return hook != IntPtr.Zero; } }
        /// <summary>Set by the window while it is open: then it shows updates itself.</summary>
        public Func<bool> WindowOpen = () => false;

        public Host(bool trayOnly, bool updated, Action showWindow, Action exit)
        {
            this.showWindow = showWindow;
            this.exit = exit;
            Cfg = Settings.Load();
            Palette.Design = () => Cfg.Design;

            ui = new Control();
            var h = ui.Handle; // create the window handle needed for BeginInvoke
            osd = new OsdWindow();
            h = osd.Handle;

            Engine = new Engine(Cfg, this);
            Engine.Start();

            ReloadHotkeys();
            hookProc = HookCallback;
            InstallHook();
            // Windows sometimes drops low-level hooks silently -> renew them regularly
            hookTimer = new System.Windows.Forms.Timer { Interval = 5 * 60 * 1000 };
            hookTimer.Tick += (s, e) => InstallHook();
            hookTimer.Start();

            tray = BuildTray();
            if (updated) Autostart.Refresh();
            ListenForSecondStart();

            Updater.Found += v => ui.BeginInvoke(new Action(() => OnUpdateFound(v)));
            if (Cfg.CheckUpdates) Updater.CheckAsync(4000);
            // the mixer usually runs for days in the tray: check again twice a day
            updateTimer = new System.Windows.Forms.Timer { Interval = 12 * 60 * 60 * 1000 };
            updateTimer.Tick += (s, e) => { if (Cfg.CheckUpdates) Updater.CheckAsync(0); };
            updateTimer.Start();

        }

        /// <summary>A second start of the exe sets this event: open the window.</summary>
        void ListenForSecondStart()
        {
            var ev = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ShowEventName);
            var t = new Thread(() => { while (ev.WaitOne()) ui.BeginInvoke(new Action(OpenGui)); });
            t.IsBackground = true;
            t.Start();
        }

        /// <summary>Runs an action on the UI thread (from the audio thread or a worker).</summary>
        public void Invoke(Action a)
        {
            try { ui.BeginInvoke(a); } catch (InvalidOperationException) { }
        }

        // ------------------------------------------------------------------ Updates

        readonly System.Windows.Forms.Timer updateTimer;
        string notifiedVersion;

        void OnUpdateFound(string version)
        {
            if (version == notifiedVersion) return;
            notifiedVersion = version;
            // With the window open, it shows its own dialog; otherwise a notification from the tray
            if (WindowOpen()) return;
            tray.BalloonTipTitle = L.T("Update verfügbar", "Update available");
            tray.BalloonTipText = string.Format(L.T("Focus Mixer {0} ist da. Klicke hier, um es zu installieren.",
                                                    "Focus Mixer {0} is out. Click here to install it."), version);
            tray.BalloonTipIcon = ToolTipIcon.Info;
            tray.ShowBalloonTip(10000);
        }

        public void InstallUpdate()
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

        // Custom shortcuts: index 0 = louder, 1 = quieter, 2 = mute, 3 = next output device
        static readonly int[] ActionVk = { Native.VK_VOLUME_UP, Native.VK_VOLUME_DOWN, Native.VK_VOLUME_MUTE };
        readonly int[] hkVk = new int[4];
        readonly int[] hkMods = new int[4];
        readonly HashSet<int> swallowUp = new HashSet<int>();
        readonly object captureSync = new object();
        string captureAction;   // "up" | "down" | "mute" | "device" while recording
        string captureError;    // "modifier" | "volume"
        DateTime captureUntil;

        void ReloadHotkeys()
        {
            string[] vals = { Cfg.HkUp, Cfg.HkDown, Cfg.HkMute, Cfg.HkDevice };
            for (int i = 0; i < hkVk.Length; i++)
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
                    if (down)
                    {
                        bool others = Cfg.CtrlOthers && vk != Native.VK_VOLUME_MUTE && Hotkeys.CurrentMods() == Hotkeys.Ctrl;
                        Engine.OnKey(vk, Native.GetForegroundWindow(), false, others);
                    }
                    return new IntPtr(1); // swallow the key -> the Windows volume stays untouched
                }

                // Custom shortcuts
                if (down && Array.IndexOf(hkVk, vk) >= 0)
                {
                    int mods = Hotkeys.CurrentMods();
                    int hit = FindHotkey(vk, mods, hkVk.Length);
                    // Ctrl + the louder/quieter shortcut: all other apps
                    bool others = hit < 0 && Cfg.CtrlOthers && (mods & Hotkeys.Ctrl) != 0;
                    if (others) hit = FindHotkey(vk, mods & ~Hotkeys.Ctrl, 2);
                    if (hit >= 0)
                    {
                        if (hit == 3) Engine.NextOutput(Native.GetForegroundWindow());
                        else Engine.OnKey(ActionVk[hit], Native.GetForegroundWindow(), true, others);
                        swallowUp.Add(vk);
                        Hotkeys.MaskMenu(mods);
                        return new IntPtr(1);
                    }
                }
            }
            return Native.CallNextHookEx(hook, nCode, wParam, lParam);
        }

        int FindHotkey(int vk, int mods, int count)
        {
            for (int i = 0; i < count; i++) if (hkVk[i] == vk && hkMods[i] == mods) return i;
            return -1;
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
                if (Cfg.HkDevice == val) Cfg.HkDevice = "";
                if (captureAction == "up") Cfg.HkUp = val;
                else if (captureAction == "down") Cfg.HkDown = val;
                else if (captureAction == "mute") Cfg.HkMute = val;
                else Cfg.HkDevice = val;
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

        public void StartCapture(string action)
        {
            lock (captureSync)
            {
                captureAction = Array.IndexOf(Hotkeys.Actions, action) >= 0 ? action : null;
                captureError = null;
                captureUntil = DateTime.UtcNow.AddSeconds(20);
            }
        }

        public void CancelCapture()
        {
            lock (captureSync) { captureAction = null; captureError = null; }
        }

        public void ClearHotkey(string action)
        {
            lock (captureSync)
            {
                if (action == "up") Cfg.HkUp = "";
                else if (action == "down") Cfg.HkDown = "";
                else if (action == "mute") Cfg.HkMute = "";
                else if (action == "device") Cfg.HkDevice = "";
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
            interceptItem.Checked = !Cfg.Intercept;
            interceptItem.CheckOnClick = true;
            interceptItem.CheckedChanged += (s, e) => { Cfg.Intercept = !interceptItem.Checked; Cfg.Save(); };
            var quit = new ToolStripMenuItem("", null, (s, e) => Quit());
            // Set the texts in the current language every time the menu opens
            EventHandler texts = (s, e) =>
            {
                open.Text = L.T("Mixer öffnen", "Open mixer");
                interceptItem.Text = L.T("Focus Mixer deaktivieren", "Disable Focus Mixer");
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

        public void OpenGui() { showWindow(); }

        public void Quit()
        {
            try { hookTimer.Stop(); updateTimer.Stop(); } catch { }
            if (hook != IntPtr.Zero) { Native.UnhookWindowsHookEx(hook); hook = IntPtr.Zero; }
            tray.Visible = false;
            tray.Dispose();
            exit();
        }

        // ------------------------------------------------------------------ Settings from the window
        public void ApplySettings(Dictionary<string, object> d)
        {
            object v;
            if (d.TryGetValue("step", out v)) { int s = Convert.ToInt32(v); if (s >= 1 && s <= 25) Cfg.Step = s; }
            if (d.TryGetValue("intercept", out v)) Cfg.Intercept = Convert.ToBoolean(v);
            if (d.TryGetValue("muteKey", out v)) Cfg.MuteKey = Convert.ToBoolean(v);
            if (d.TryGetValue("unmute", out v)) Cfg.UnmuteOnChange = Convert.ToBoolean(v);
            if (d.TryGetValue("ctrlOthers", out v)) Cfg.CtrlOthers = Convert.ToBoolean(v);
            if (d.TryGetValue("keepMaster", out v)) Engine.SetKeepMaster(Convert.ToBoolean(v));
            if (d.TryGetValue("cycleDevices", out v)) Cfg.CycleDevices = (List<string>)v;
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
            if (d.TryGetValue("design", out v))
            {
                string design = Convert.ToString(v);
                if (Array.IndexOf(Settings.Designs, design) >= 0) Cfg.Design = design;
            }
            Cfg.Save();
            ui.BeginInvoke(new Action(() => { if (interceptItem.Checked == Cfg.Intercept) interceptItem.Checked = !Cfg.Intercept; }));
        }
    }

    /// <summary>Dark tray menu in the Windows 11 style, check marks in the Windows accent color.</summary>
    class DarkRenderer : ToolStripRenderer
    {
        // the menu takes the colors of the chosen design, like the overlay
        static Color Bg { get { return Palette.Current.Bg; } }
        static Color Border { get { return Palette.Current.Track; } }
        static Color TextColor { get { return Palette.Current.Text; } }
        static Color Hover { get { return Palette.Current.Hover; } }
        static Color Accent { get { return Palette.Current.Accent; } }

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