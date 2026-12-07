using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;

namespace FocusMixer.Ui
{
    /// <summary>
    /// The mixer window. It asks the audio engine for its state (every 300 ms, and right away when a volume changed)
    /// and for the live levels (~30 times per second); every click goes straight to the engine or the host.
    /// </summary>
    public sealed partial class MainWindow : Window
    {
        readonly Host host;
        Engine engine { get { return host.Engine; } }
        readonly IntPtr hwnd;
        Dictionary<string, object> state;
        readonly DispatcherQueueTimer pollTimer, levelTimer;
        bool closed, rendering, polling, pollAgain;
        int lastChange = -1;
        static string lastPage = "mixer";   // survives closing and reopening the window
        static System.Drawing.Icon ico;     // kept: once collected, the taskbar button loses its icon

        internal MainWindow(Host host)
        {
            this.host = host;
            I18n.Lang = L.Code;
            InitializeComponent();
            hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);

            // ---- window frame
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(TitleBar);
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
            try
            {
                ico = ico ?? System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath);
                if (ico != null) AppWindow.SetIcon(Win32Interop.GetIconIdFromIcon(ico.Handle));
            }
            catch { }
            TitleIcon.Source = Bitmap(AppIcon.Png(64));
            Center();
            double scale = GetDpiForWindow(hwnd) / 96.0;
            var presenter = AppWindow.Presenter as OverlappedPresenter;
            if (presenter != null) { presenter.PreferredMinimumWidth = (int)(940 * scale); presenter.PreferredMinimumHeight = (int)(600 * scale); }

            // ---- design
            ApplyDesign(host.Cfg.Design);
            Root.ActualThemeChanged += (s, e) => ApplyDesign(host.Cfg.Design);
            Theme.Settings.ColorValuesChanged += OnSystemColors;

            // ---- static content built in code
            BuildHotkeyRows();
            BuildInfo();
            LangBox.Items.Add(new ComboBoxItem { Content = I18n.T("Automatisch"), Tag = "auto" });
            foreach (var l in I18n.Languages) LangBox.Items.Add(new ComboBoxItem { Content = l.Value, Tag = l.Key });

            // ---- events
            Nav.SelectionChanged += (s, e) => { var it = e.SelectedItemContainer as NavigationViewItem; if (it != null) ShowPage((string)it.Tag); };
            WireSettings(Root);
            BindSlider(HeroSlider, "@focus", v => HeroValue.Text = v + " %");
            BindSlider(SysSlider, "@master", ShowMaster);
            BindSlider(HoldSlider, "@master", ShowMaster);
            HeroMute.Click += (s, e) => ToggleMute("@focus", HeroMute);
            HeroLock.Click += (s, e) => ToggleLock("@focus", HeroLock);
            OutMenu.Opening += (s, e) => BuildOutputMenu();
            CycleFlyout.Opening += (s, e) => BuildCycleList();
            ClearLog.Click += async (s, e) =>
            {
                if (await Confirm("Verlauf leeren?", "Alle Einträge der Aktivität werden entfernt. Die Lautstärken bleiben, wie sie sind.", "Leeren"))
                    engine.Post(() => engine.ClearLog());
                Poll();
            };
            OsdTest.Click += (s, e) => engine.Post(() => engine.TestOsd(hwnd));
            UpdCheck.Click += (s, e) => CheckOrShowUpdate();
            QuitButton.Click += async (s, e) =>
            {
                if (await Confirm("Focus Mixer beenden?", "Das Lautstärkerad steuert dann wieder die Windows-Lautstärke. Du kannst den Mixer jederzeit neu starten.", "Beenden"))
                    host.Quit();
            };

            I18n.Translate(Root);
            SelectPage(lastPage);
            // Pages fill the whole scroll area and are centered with padding: ScrollViewer centers by the measured
            // width (off-center) and on fractional pixels (blurry text), so it must never do the centering itself
            foreach (var sv in new[] { PageMixer, PageLog, PageSettings, PageInfo })
                sv.SizeChanged += (s, e) =>
                {
                    var page = (StackPanel)((ScrollViewer)s).Content;
                    double side = 36 + Math.Max(0, Math.Floor((e.NewSize.Width - 1040) / 2));
                    page.Width = e.NewSize.Width;
                    page.Padding = new Thickness(side, page.Padding.Top, side, page.Padding.Bottom);
                };

            // ---- live data
            pollTimer = DispatcherQueue.CreateTimer();
            pollTimer.Interval = TimeSpan.FromMilliseconds(300);
            pollTimer.Tick += (s, e) => Poll();
            levelTimer = DispatcherQueue.CreateTimer();
            levelTimer.Interval = TimeSpan.FromMilliseconds(33);
            levelTimer.Tick += (s, e) => PollLevels();
            AppWindow.Closing += (s, e) => { e.Cancel = true; HideToTray(); };
            Closed += (s, e) =>
            {
                closed = true;
                StopLive();
                Theme.Settings.ColorValuesChanged -= OnSystemColors;
            };
            StartLive();
        }

        void StartLive()
        {
            pollTimer.Start(); levelTimer.Start();
            CompositionTarget.Rendering += DrawLevels;
            Poll();
        }

        void StopLive()
        {
            pollTimer.Stop(); levelTimer.Stop();
            CompositionTarget.Rendering -= DrawLevels;
        }

        // Closing only hides the window: WinUI never frees a closed one (about 5 MB each time it was opened)
        bool hidden;

        void HideToTray()
        {
            hidden = true;
            StopLive();
            // an open question must not still be there the next time
            foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot))
                if (popup.Child is ContentDialog d) d.Hide();
            AppWindow.Hide();
            updLater = "";
            engine.Post(engine.GuiClosed);
            ((XamlApp)Application.Current).TrimMemory(1500);
        }

        void Center()
        {
            double scale = GetDpiForWindow(hwnd) / 96.0;
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            int w = Math.Min((int)(1180 * scale), area.Width), h = Math.Min((int)(800 * scale), area.Height);
            AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h));
        }

        [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);

        /// <summary>Shows the window and brings it to the front.</summary>
        public void Present()
        {
            var p = AppWindow.Presenter as OverlappedPresenter;
            if (p != null && (hidden ? p.State != OverlappedPresenterState.Restored : p.State == OverlappedPresenterState.Minimized)) p.Restore();
            if (hidden)
            {
                hidden = false;
                Center(); // its monitor may be gone by now
                StartLive();
            }
            Activate();
            Native.SetForegroundWindow(hwnd);
        }

        // ------------------------------------------------------------------ design

        // the Windows accent color was changed
        void OnSystemColors(Windows.UI.ViewManagement.UISettings s, object o)
        {
            DispatcherQueue.TryEnqueue(() => { if (!closed) ApplyDesign(host.Cfg.Design); });
        }

        void ApplyDesign(string design)
        {
            Root.RequestedTheme = Theme.ThemeFor(design);
            bool dark = Palette.IsDark(design);
            Theme.Apply(dark);
            if (SystemBackdrop == null) SystemBackdrop = new MicaBackdrop();

            // caption buttons (minimize, maximize, close) in the matching colors
            var tb = AppWindow.TitleBar;
            var fg = dark ? Colors.White : Colors.Black;
            tb.ButtonBackgroundColor = Colors.Transparent;
            tb.ButtonInactiveBackgroundColor = Colors.Transparent;
            tb.ButtonForegroundColor = fg;
            tb.ButtonHoverForegroundColor = fg;
            tb.ButtonHoverBackgroundColor = dark ? Windows.UI.Color.FromArgb(0x15, 255, 255, 255) : Windows.UI.Color.FromArgb(0x10, 0, 0, 0);
            tb.ButtonPressedBackgroundColor = dark ? Windows.UI.Color.FromArgb(0x0B, 255, 255, 255) : Windows.UI.Color.FromArgb(0x08, 0, 0, 0);
            tb.ButtonInactiveForegroundColor = dark ? Windows.UI.Color.FromArgb(0x80, 255, 255, 255) : Windows.UI.Color.FromArgb(0x80, 0, 0, 0);
        }

        // ------------------------------------------------------------------ navigation

        void SelectPage(string tag)
        {
            foreach (var it in Nav.MenuItems.Concat(Nav.FooterMenuItems).OfType<NavigationViewItem>())
                if ((string)it.Tag == tag) { Nav.SelectedItem = it; break; }
            ShowPage(tag);
        }

        void ShowPage(string tag)
        {
            lastPage = tag;
            PageMixer.Visibility = tag == "mixer" ? Visibility.Visible : Visibility.Collapsed;
            PageLog.Visibility = tag == "log" ? Visibility.Visible : Visibility.Collapsed;
            PageSettings.Visibility = tag == "settings" ? Visibility.Visible : Visibility.Collapsed;
            PageInfo.Visibility = tag == "info" ? Visibility.Visible : Visibility.Collapsed;
        }

        // ------------------------------------------------------------------ state

        async void Poll()
        {
            if (closed) return;
            if (polling) { pollAgain = true; return; }
            polling = true;
            try
            {
                state = await engine.CallAsync(() => engine.State());
                if (!closed) Render();
            }
            catch (Exception ex) { Program.Log("Window: " + ex); }
            polling = false;
            if (pollAgain) { pollAgain = false; Poll(); }
        }

        static object Get(Dictionary<string, object> d, string k) { object v; return d != null && d.TryGetValue(k, out v) ? v : null; }
        static Dictionary<string, object> Dict(Dictionary<string, object> d, string k) { return Get(d, k) as Dictionary<string, object>; }
        static string Str(Dictionary<string, object> d, string k) { return Get(d, k) as string; }
        static int Int(Dictionary<string, object> d, string k) { var v = Get(d, k); return v == null ? 0 : Convert.ToInt32(v); }
        static bool Bool(Dictionary<string, object> d, string k) { var v = Get(d, k); return v != null && Convert.ToBoolean(v); }
        static double Dbl(Dictionary<string, object> d, string k) { var v = Get(d, k); return v == null ? 0 : Convert.ToDouble(v); }
        static List<Dictionary<string, object>> List(Dictionary<string, object> d, string k)
        {
            var l = Get(d, k) as System.Collections.IEnumerable;
            return l == null ? new List<Dictionary<string, object>>() : l.OfType<Dictionary<string, object>>().ToList();
        }

        void Render()
        {
            // the language was changed (here or in the settings file): build the window again in the new language
            if (Str(state, "lang") != null && Str(state, "lang") != I18n.Lang) { Rebuild(); return; }
            rendering = true;
            try
            {
                RenderHero();
                RenderSystem();
                RenderApps();
                RenderLog();
                RenderSettings();
                RenderHotkeys();
                RenderUpdate();
            }
            finally { rendering = false; }
        }

        void Rebuild()
        {
            closed = true;
            var pos = AppWindow.Position; var size = AppWindow.Size;
            var next = new MainWindow(host);
            next.AppWindow.MoveAndResize(new RectInt32(pos.X, pos.Y, size.Width, size.Height));
            ((XamlApp)Application.Current).Replace(this, next);
        }

        // ------------------------------------------------------------------ holding values the user is changing

        readonly Dictionary<string, DateTime> holdUntil = new Dictionary<string, DateTime>();
        bool Held(string k) { DateTime t; return holdUntil.TryGetValue(k, out t) && t > DateTime.UtcNow; }
        void Hold(string k, int ms = 800) { holdUntil[k] = DateTime.UtcNow.AddMilliseconds(ms); }

        // Volume changes are collected and sent in one go: the last value per app wins
        readonly Dictionary<string, int> pendingVolume = new Dictionary<string, int>();
        bool drainPosted;

        void SendVolume(string key, int v)
        {
            Hold(key);
            lock (pendingVolume)
            {
                pendingVolume[key] = v;
                if (drainPosted) return;
                drainPosted = true;
            }
            engine.Post(() =>
            {
                Dictionary<string, int> todo;
                lock (pendingVolume) { todo = new Dictionary<string, int>(pendingVolume); pendingVolume.Clear(); drainPosted = false; }
                foreach (var kv in todo)
                {
                    if (kv.Key == "@master") engine.SetMaster(kv.Value);
                    else engine.SetVolume(kv.Key, kv.Value);
                }
            });
        }

        void BindSlider(Slider s, string key, Action<int> onValue)
        {
            s.ValueChanged += (o, e) =>
            {
                if (rendering) return;
                int v = (int)Math.Round(e.NewValue);
                onValue(v);
                SendVolume(key, v);
            };
            // the mouse wheel over a slider changes it by the step size, like the volume wheel
            s.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((o, e) =>
            {
                if (!s.IsEnabled) return;
                int step = state != null ? Int(Dict(state, "settings"), "step") : 5;
                int delta = e.GetCurrentPoint(s).Properties.MouseWheelDelta;
                s.Value = Math.Max(0, Math.Min(100, s.Value + (delta > 0 ? step : -step)));
                e.Handled = true;
            }), true);
        }

        void ToggleMute(string key, Button b)
        {
            bool m = !(b.Tag is bool && (bool)b.Tag);
            Hold(key);
            SetMuteButton(b, m);
            engine.Post(() => engine.SetMuteByKey(key, m));
        }

        void ToggleLock(string key, Button b)
        {
            bool on = !(b.Tag is bool && (bool)b.Tag);
            Hold(key);
            SetLockButton(b, on);
            engine.Post(() => engine.SetLockByKey(key, on));
        }

        static void SetMuteButton(Button b, bool muted) { SetButton(b, muted, muted ? "\uE74F" : "\uE767", muted ? "Ton einschalten" : "Stummschalten"); }
        static void SetLockButton(Button b, bool locked) { SetButton(b, locked, locked ? "\uE72E" : "\uE785", locked ? "Festsetzung aufheben" : "Lautstärke festsetzen"); }

        static void SetButton(Button b, bool on, string glyph, string tip)
        {
            if (b.Tag is bool && (bool)b.Tag == on && b.Content != null) return;
            b.Tag = on;
            b.Content = new FontIcon { Glyph = glyph, FontSize = 16 };
            b.Style = Theme.Res<Style>(on ? "FmIconButtonAccent" : "FmIconButton");
            tip = I18n.T(tip);
            ToolTipService.SetToolTip(b, tip);
            AutomationProperties.SetName(b, tip);
        }

        // ------------------------------------------------------------------ icons

        static readonly Dictionary<int, BitmapImage> iconCache = new Dictionary<int, BitmapImage>();

        static BitmapImage Bitmap(byte[] png)
        {
            if (png == null) return null;
            var bi = new BitmapImage();
            try { bi.SetSource(new MemoryStream(png).AsRandomAccessStream()); } catch { return null; }
            return bi;
        }

        static BitmapImage AppImage(int id)
        {
            if (id <= 0) return null;
            BitmapImage bi;
            if (!iconCache.TryGetValue(id, out bi)) { bi = Bitmap(Icons.Get(id)); iconCache[id] = bi; }
            return bi;
        }

        // ------------------------------------------------------------------ focus card

        void RenderHero()
        {
            var f = Dict(state, "focus");
            bool has = f != null && Bool(f, "hasAudio");
            var img = f != null ? AppImage(Int(f, "icon")) : null;
            HeroImage.Source = img;
            HeroGlyph.Visibility = img == null ? Visibility.Visible : Visibility.Collapsed;
            HeroName.Text = f != null ? Str(f, "name") : I18n.T("Noch keine App im Fokus");
            HeroSub.Text = f == null ? I18n.T("Klicke ein Programm an, dann erscheint es hier.")
                : I18n.T(!has ? "Spielt gerade keinen Ton ab – das Rad wirkt, sobald Ton läuft."
                    : Bool(f, "muted") ? "Stummgeschaltet" : Bool(f, "active") ? "Spielt gerade Ton ab" : "Bereit");
            HeroSlider.IsEnabled = has;
            HeroMute.IsEnabled = HeroLock.IsEnabled = has;
            if (!has) levelTarget["@focus"] = 0;
            if (!Held("@focus"))
            {
                int v = has ? Int(f, "volume") : 0;
                HeroSlider.Value = v;
                HeroValue.Text = has ? v + " %" : "–";
                SetMuteButton(HeroMute, has && Bool(f, "muted"));
                SetLockButton(HeroLock, has && Bool(f, "locked"));
            }
        }

        // ------------------------------------------------------------------ Windows volume, status card, output device

        static readonly Dictionary<string, string> DeviceGlyph = new Dictionary<string, string> {
            { "speaker", "" }, { "headphones", "" }, { "display", "" }, { "other", "" } };
        string pendingOutput; DateTime pendingOutputUntil;

        void ShowMaster(int vol)
        {
            SysValue.Text = HoldValue.Text = vol + " %";
            HoldText.Text = I18n.F("Auf {v} % halten", "v", vol);
        }

        void RenderSystem()
        {
            var m = Dict(state, "master");
            var s = Dict(state, "settings");
            int vol = Int(m, "volume");
            SysDevice.Text = Bool(m, "available") ? Str(m, "device") : I18n.T("Kein Ausgabegerät gefunden");
            SysSlider.IsEnabled = HoldSlider.IsEnabled = Bool(m, "available");
            if (!Held("@master")) { SysSlider.Value = HoldSlider.Value = vol; ShowMaster(vol); }
            StMaster.Text = vol + " %";
            StBar.Width = Math.Max(0, StTrack.ActualWidth * vol / 100.0);
            bool on = Bool(state, "hook") && (Bool(s, "intercept") || Bool(s, "muteKey"));
            StDot.Fill = on ? Theme.Accent : Theme.Critical;
            StHook.Text = I18n.T(on ? "Lautstärketasten aktiv" : "Lautstärketasten aus");

            var devs = List(state, "devices");
            if (pendingOutput != null && (DateTime.UtcNow > pendingOutputUntil || devs.Any(d => Str(d, "id") == pendingOutput && Bool(d, "default")))) pendingOutput = null;
            string curId = pendingOutput ?? devs.Where(d => Bool(d, "default")).Select(d => Str(d, "id")).FirstOrDefault();
            var cur = devs.FirstOrDefault(d => Str(d, "id") == curId);
            OutName.Text = cur != null ? Str(cur, "name") : (Bool(m, "available") ? Str(m, "device") : I18n.T("Kein Ausgabegerät"));
            string g;
            OutIcon.Glyph = DeviceGlyph.TryGetValue(cur != null ? Str(cur, "kind") : "speaker", out g) ? g : "";
            OutButton.IsEnabled = CycleButton.IsEnabled = devs.Count > 0;
            int cycling = devs.Count(d => Bool(d, "cycle"));
            CycleButton.Content = cycling == devs.Count ? I18n.T("Alle Geräte") : I18n.F("{n} von {m}", "n", cycling, "m", devs.Count);
        }

        // ---- which devices the output shortcut cycles through

        void BuildCycleList()
        {
            CycleList.Children.Clear();
            foreach (var d in List(state, "devices"))
            {
                var box = new CheckBox { Content = Str(d, "name"), Tag = Str(d, "id"), IsChecked = Bool(d, "cycle") };
                box.Click += (s, e) => SaveCycle();
                CycleList.Children.Add(box);
            }
            KeepOneChecked();
        }

        void SaveCycle()
        {
            var boxes = CycleList.Children.OfType<CheckBox>().ToList();
            var shown = boxes.Select(b => (string)b.Tag).ToList();
            var chosen = boxes.Where(b => b.IsChecked == true).Select(b => (string)b.Tag).ToList();
            // all = also devices that are plugged in later; otherwise chosen devices that are unplugged right now stay chosen
            var ids = chosen.Count == boxes.Count ? new List<string>() : chosen.Concat(host.Cfg.CycleDevices.Where(id => !shown.Contains(id))).ToList();
            host.ApplySettings(new Dictionary<string, object> { { "cycleDevices", ids } });
            KeepOneChecked();
            Poll();
        }

        void KeepOneChecked()
        {
            var on = CycleList.Children.OfType<CheckBox>().Where(b => b.IsChecked == true).ToList();
            foreach (var b in on) b.IsEnabled = on.Count > 1;
        }

        void BuildOutputMenu()
        {
            OutMenu.Items.Clear();
            if (state == null) return;
            var devs = List(state, "devices");
            string curId = pendingOutput ?? devs.Where(d => Bool(d, "default")).Select(d => Str(d, "id")).FirstOrDefault();
            foreach (var d in devs)
            {
                string id = Str(d, "id"), g;
                var item = new RadioMenuFlyoutItem { Text = Str(d, "name"), IsChecked = id == curId, GroupName = "out" };
                item.Icon = new FontIcon { Glyph = DeviceGlyph.TryGetValue(Str(d, "kind") ?? "", out g) ? g : "" };
                item.Click += (s, e) =>
                {
                    if (id == curId) return;
                    pendingOutput = id; pendingOutputUntil = DateTime.UtcNow.AddSeconds(3);
                    OutName.Text = Str(d, "name");
                    engine.Post(() => engine.SetOutput(id));
                    Poll();
                };
                OutMenu.Items.Add(item);
            }
            if (devs.Count == 0) OutMenu.Items.Add(new MenuFlyoutItem { Text = I18n.T("Kein Ausgabegerät gefunden"), IsEnabled = false });
        }

        // ------------------------------------------------------------------ app list

        class AppRow
        {
            public string Key;
            public Grid Root;
            public Image Img;
            public FontIcon Glyph;
            public TextBlock Name, Status, Value;
            public Border FocusTag;
            public Slider Slider;
            public Button Mute, Lock;
            public ScaleTransform Meter;
            public int Icon = int.MinValue;
        }

        readonly Dictionary<string, AppRow> rows = new Dictionary<string, AppRow>();

        AppRow CreateRow(string key)
        {
            var r = new AppRow { Key = key };
            r.Root = new Grid { Style = Theme.Res<Style>("FmSettingCard") };
            foreach (var w in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), new GridLength(220), new GridLength(48), GridLength.Auto })
                r.Root.ColumnDefinitions.Add(new ColumnDefinition { Width = w });

            var iconBox = new Grid { Width = 32, Height = 32, VerticalAlignment = VerticalAlignment.Center };
            r.Img = new Image { Width = 28, Height = 28 };
            r.Glyph = new FontIcon { Glyph = "", FontSize = 18 };
            iconBox.Children.Add(r.Img); iconBox.Children.Add(r.Glyph);
            r.Root.Children.Add(iconBox);

            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 4 };
            var nameLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            r.Name = new TextBlock { Style = Theme.Res<Style>("FmRowTitle"), TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap };
            r.FocusTag = new Border { Background = Theme.AccentSoft, CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 0, 6, 1), VerticalAlignment = VerticalAlignment.Center };
            r.FocusTag.Child = new TextBlock { Text = I18n.T("Fokus"), Style = Theme.Res<Style>("CaptionTextBlockStyle") };
            nameLine.Children.Add(r.Name); nameLine.Children.Add(r.FocusTag);
            var meta = new Grid { ColumnSpacing = 10 };
            meta.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            meta.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
            r.Status = new TextBlock { Style = Theme.Res<Style>("FmRowDesc"), MinWidth = 52 };
            var meterBox = new Grid { Height = 3, VerticalAlignment = VerticalAlignment.Center };
            meterBox.Children.Add(new Border { Style = Theme.Res<Style>("FmMeterTrack") });
            r.Meter = new ScaleTransform { ScaleX = 0 };
            meterBox.Children.Add(new Border { Height = 3, CornerRadius = new CornerRadius(2), Background = Theme.Accent, RenderTransform = r.Meter, RenderTransformOrigin = new Windows.Foundation.Point(0, 0.5) });
            Grid.SetColumn(meterBox, 1);
            meta.Children.Add(r.Status); meta.Children.Add(meterBox);
            text.Children.Add(nameLine); text.Children.Add(meta);
            Grid.SetColumn(text, 1);
            r.Root.Children.Add(text);

            r.Slider = new Slider { Minimum = 0, Maximum = 100, StepFrequency = 1, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(r.Slider, 2);
            r.Root.Children.Add(r.Slider);
            r.Value = new TextBlock { Style = Theme.Res<Style>("FmValue") };
            Grid.SetColumn(r.Value, 3);
            r.Root.Children.Add(r.Value);
            r.Mute = new Button { Style = Theme.Res<Style>("FmIconButton"), VerticalAlignment = VerticalAlignment.Center };
            r.Lock = new Button { VerticalAlignment = VerticalAlignment.Center, IsEnabled = !key.StartsWith("pid:") };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            buttons.Children.Add(r.Mute); buttons.Children.Add(r.Lock);
            Grid.SetColumn(buttons, 4);
            r.Root.Children.Add(buttons);

            BindSlider(r.Slider, key, v => r.Value.Text = v + " %");
            r.Mute.Click += (s, e) => ToggleMute(key, r.Mute);
            r.Lock.Click += (s, e) => ToggleLock(key, r.Lock);
            return r;
        }

        void RenderApps()
        {
            var apps = List(state, "apps");
            AppsEmpty.Visibility = apps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            AppsList.Visibility = apps.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            var seen = new HashSet<string>();
            for (int i = 0; i < apps.Count; i++)
            {
                var a = apps[i];
                string key = Str(a, "key");
                seen.Add(key);
                AppRow r;
                if (!rows.TryGetValue(key, out r)) { r = CreateRow(key); rows[key] = r; }
                int at = AppsList.Children.IndexOf(r.Root);
                if (at != i)
                {
                    if (at >= 0) AppsList.Children.RemoveAt(at);
                    AppsList.Children.Insert(Math.Min(i, AppsList.Children.Count), r.Root);
                }
                int icon = Int(a, "icon");
                if (r.Icon != icon)
                {
                    r.Icon = icon;
                    var img = AppImage(icon);
                    r.Img.Source = img;
                    r.Glyph.Visibility = img == null ? Visibility.Visible : Visibility.Collapsed;
                    r.Glyph.Glyph = Bool(a, "system") ? "" : "";
                }
                r.Name.Text = Str(a, "name");
                r.FocusTag.Visibility = Bool(a, "focused") ? Visibility.Visible : Visibility.Collapsed;
                bool muted = Bool(a, "muted");
                r.Status.Text = I18n.T(muted ? "Stumm" : Bool(a, "active") ? "Spielt" : "Ruhig");
                AutomationProperties.SetName(r.Slider, I18n.T("Lautstärke") + " " + Str(a, "name"));
                if (!Held(key))
                {
                    r.Slider.Value = Int(a, "volume");
                    r.Value.Text = Int(a, "volume") + " %";
                    SetMuteButton(r.Mute, muted);
                    SetLockButton(r.Lock, Bool(a, "locked"));
                }
            }
            foreach (var gone in rows.Keys.Where(k => !seen.Contains(k)).ToList())
            {
                AppsList.Children.Remove(rows[gone].Root);
                rows.Remove(gone);
                levelTarget.Remove(gone); levelShown.Remove(gone);
            }
        }

        // ------------------------------------------------------------------ live level meters

        // Peaks come ~30 times per second; drawing runs every frame with a fast rise and a smooth fall
        readonly Dictionary<string, double> levelTarget = new Dictionary<string, double>();
        readonly Dictionary<string, double> levelShown = new Dictionary<string, double>();
        DateTime lastFrame = DateTime.UtcNow;
        bool levelsBusy;

        async void PollLevels()
        {
            if (closed || levelsBusy || state == null) return;
            levelsBusy = true;
            try
            {
                var l = await engine.CallAsync(() => engine.Levels());
                int v = Convert.ToInt32(l["@v"]);
                // a volume was changed (wheel, keys, shortcut): fetch the full state now
                if (lastChange >= 0 && v != lastChange) Poll();
                lastChange = v;
                foreach (var kv in l)
                    if (kv.Key != "@v") levelTarget[kv.Key] = Math.Sqrt(Math.Max(0, Math.Min(1, Convert.ToDouble(kv.Value))));
            }
            catch { }
            levelsBusy = false;
        }

        void DrawLevels(object sender, object e)
        {
            var now = DateTime.UtcNow;
            double dt = Math.Min(0.1, (now - lastFrame).TotalSeconds);
            lastFrame = now;
            foreach (var kv in levelTarget)
            {
                double cur, target = kv.Value;
                levelShown.TryGetValue(kv.Key, out cur);
                double v = target > cur ? cur + (target - cur) * Math.Min(1, dt * 35) : Math.Max(target, cur - dt * 1.4);
                if (Math.Abs(v - cur) < 0.0005 && levelShown.ContainsKey(kv.Key)) continue;
                levelShown[kv.Key] = v;
                AppRow r;
                if (kv.Key == "@focus") ((ScaleTransform)HeroMeter.RenderTransform).ScaleX = v;
                else if (rows.TryGetValue(kv.Key, out r)) r.Meter.ScaleX = v;
            }
            // keep iterating safely: levelShown is changed above, levelTarget only by PollLevels
        }

        // ------------------------------------------------------------------ activity

        string lastLog;

        void RenderLog()
        {
            var log = List(state, "log");
            string sig = string.Join("|", log.Select(l => Str(l, "time") + Str(l, "name") + Str(l, "kind") + Int(l, "to") + Bool(l, "muted")));
            if (sig == lastLog) return;
            lastLog = sig;
            LogCard.Visibility = log.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            LogEmpty.Visibility = log.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
            ClearLog.IsEnabled = log.Count > 0;
            LogList.Children.Clear();
            for (int i = 0; i < log.Count; i++)
            {
                var l = log[i];
                var row = new Grid { Padding = new Thickness(16, 10, 16, 10), ColumnSpacing = 12 };
                if (i < log.Count - 1) { row.BorderBrush = Theme.CardStroke; row.BorderThickness = new Thickness(0, 0, 0, 1); }
                foreach (var w in new[] { new GridLength(64), new GridLength(20), new GridLength(1, GridUnitType.Star), GridLength.Auto, new GridLength(96) })
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
                row.Children.Add(new TextBlock { Text = Str(l, "time"), Style = Theme.Res<Style>("FmRowDesc"), VerticalAlignment = VerticalAlignment.Center, FontFamily = new FontFamily("Consolas") });
                var img = AppImage(Int(l, "icon"));
                FrameworkElement icon = img != null ? (FrameworkElement)new Image { Source = img, Width = 18, Height = 18 } : new FontIcon { Glyph = "", FontSize = 14 };
                Grid.SetColumn(icon, 1); row.Children.Add(icon);
                var name = new TextBlock { Text = Str(l, "name"), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(name, 2); row.Children.Add(name);
                string kind = Str(l, "kind");
                var change = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
                if (kind == "mute") change.Text = I18n.T(Bool(l, "muted") ? "Stumm geschaltet" : "Ton wieder an");
                else
                {
                    change.Inlines.Add(new Run { Text = Int(l, "from") + " %", Foreground = Theme.Dim });
                    change.Inlines.Add(new Run { Text = "  →  ", Foreground = Theme.Dim });
                    change.Inlines.Add(new Run { Text = Int(l, "to") + " %", FontWeight = FontWeights.SemiBold });
                }
                Grid.SetColumn(change, 3); row.Children.Add(change);
                string src = kind == "mute" ? "Stumm" : kind == "wheel" ? "Rad" : kind == "shortcut" ? "Tastenkürzel" : "Oberfläche";
                var tag = new Border { Background = kind == "wheel" || kind == "shortcut" ? (Brush)Theme.AccentSoft : Theme.Subtle, CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 1, 8, 2), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
                tag.Child = new TextBlock { Text = I18n.T(src), Style = Theme.Res<Style>("CaptionTextBlockStyle") };
                Grid.SetColumn(tag, 4); row.Children.Add(tag);
                LogList.Children.Add(row);
            }
        }

        // ------------------------------------------------------------------ settings

        readonly List<ToggleSwitch> toggles = new List<ToggleSwitch>();
        readonly List<ComboBox> combos = new List<ComboBox>();

        /// <summary>Every ToggleSwitch and ComboBox with a Tag is a setting of that name.</summary>
        void WireSettings(object root, Panel parent = null)
        {
            var o = root as DependencyObject;
            if (o == null) return;
            if (o is ToggleSwitch ts && ts.Tag is string)
            {
                toggles.Add(ts);
                ts.Toggled += (s, e) => { if (!rendering) ApplySetting((string)ts.Tag, ts.IsOn); };
                // settings rows: "Ein"/"Aus" left of the switch, like the Windows settings
                if (parent is Grid g)
                {
                    var stateText = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
                    RoutedEventHandler upd = (s, e) => stateText.Text = I18n.T(ts.IsOn ? "Ein" : "Aus");
                    upd(null, null);
                    ts.Toggled += upd;
                    var box = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
                    Grid.SetColumn(box, Grid.GetColumn(ts));
                    g.Children[g.Children.IndexOf(ts)] = box;
                    box.Children.Add(stateText);
                    box.Children.Add(ts);
                }
            }
            if (o is ComboBox cb && cb.Tag is string)
            {
                combos.Add(cb);
                cb.SelectionChanged += (s, e) =>
                {
                    var it = cb.SelectedItem as ComboBoxItem;
                    if (rendering || it == null) return;
                    string k = (string)cb.Tag, v = (string)it.Tag;
                    if (k == "step") ApplySetting(k, int.Parse(v)); else ApplySetting(k, v);
                };
            }
            if (o is Panel p) foreach (var c in p.Children.ToList()) WireSettings(c, p);
            if (o is Border b) WireSettings(b.Child);
            if (o is ScrollViewer sv) WireSettings(sv.Content);
            if (o is NavigationView nv) WireSettings(nv.Content);
        }

        void ApplySetting(string k, object v)
        {
            Hold("set:" + k, 1500);
            // the same setting may appear twice (Windows volume on the mixer page and in the settings)
            rendering = true;
            foreach (var t in toggles) if ((string)t.Tag == k && v is bool) t.IsOn = (bool)v;
            rendering = false;
            host.ApplySettings(new Dictionary<string, object> { { k, v } });
            if (k == "design") ApplyDesign((string)v);
            Poll();
        }

        void RenderSettings()
        {
            var s = Dict(state, "settings");
            foreach (var t in toggles)
            {
                string k = (string)t.Tag;
                if (!Held("set:" + k) && t.IsOn != Bool(s, k)) t.IsOn = Bool(s, k);
            }
            foreach (var c in combos)
            {
                string k = (string)c.Tag;
                if (Held("set:" + k) || c.IsDropDownOpen) continue;
                string v = Convert.ToString(Get(s, k));
                var it = c.Items.OfType<ComboBoxItem>().FirstOrDefault(x => (string)x.Tag == v);
                if (it != null && !ReferenceEquals(c.SelectedItem, it)) c.SelectedItem = it;
            }
        }

        // ------------------------------------------------------------------ shortcuts

        class HotkeyRow
        {
            public string Action;
            public StackPanel Keys;
            public TextBlock Msg;
            public Button Set, Clear;
            public Grid Root;
        }

        readonly List<HotkeyRow> hkRows = new List<HotkeyRow>();

        void BuildHotkeyRows()
        {
            var defs = new[] {
                new[] { "up", "", "Lauter", "Macht die App im Vordergrund lauter." },
                new[] { "down", "", "Leiser", "Macht die App im Vordergrund leiser." },
                new[] { "mute", "", "Stumm an/aus", "Schaltet die App im Vordergrund stumm oder wieder laut." },
                new[] { "device", "", "Ausgabegerät wechseln", "Springt zum nächsten Ausgabegerät, z. B. von Lautsprechern zu Kopfhörern." }
            };
            foreach (var d in defs)
            {
                var r = new HotkeyRow { Action = d[0] };
                r.Root = new Grid { Style = Theme.Res<Style>("FmSettingCard") };
                foreach (var w in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto, new GridLength(36) })
                    r.Root.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
                r.Root.Children.Add(new FontIcon { Glyph = d[1], Style = Theme.Res<Style>("FmSettingIcon") });
                var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                text.Children.Add(new TextBlock { Text = d[2], Style = Theme.Res<Style>("FmRowTitle") });
                text.Children.Add(new TextBlock { Text = d[3], Style = Theme.Res<Style>("FmRowDesc") });
                r.Msg = new TextBlock { Style = Theme.Res<Style>("FmRowDesc"), Visibility = Visibility.Collapsed };
                text.Children.Add(r.Msg);
                Grid.SetColumn(text, 1); r.Root.Children.Add(text);
                r.Keys = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(r.Keys, 2); r.Root.Children.Add(r.Keys);
                r.Set = new Button { MinWidth = 100, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(r.Set, 3); r.Root.Children.Add(r.Set);
                r.Clear = new Button { Style = Theme.Res<Style>("FmIconButton"), Content = new FontIcon { Glyph = "", FontSize = 12 }, VerticalAlignment = VerticalAlignment.Center };
                ToolTipService.SetToolTip(r.Clear, "Entfernen");
                AutomationProperties.SetName(r.Clear, "Entfernen");
                Grid.SetColumn(r.Clear, 4); r.Root.Children.Add(r.Clear);

                r.Set.Click += (s, e) =>
                {
                    var cap = Dict(state, "capture");
                    bool capturing = cap != null && Str(cap, "action") == r.Action;
                    if (capturing) host.CancelCapture(); else host.StartCapture(r.Action);
                    lastHk = null;
                    Poll();
                };
                r.Clear.Click += (s, e) => { host.ClearHotkey(r.Action); lastHk = null; Poll(); };
                hkRows.Add(r);
                HotkeyList.Children.Add(r.Root);
            }
        }

        static readonly Dictionary<int, string> KeyNames = new Dictionary<int, string> {
            { 0x08, "⌫" }, { 0x09, "Tab" }, { 0x0D, "Enter" }, { 0x13, "Pause" }, { 0x14, "Caps Lock" }, { 0x1B, "Esc" }, { 0x20, "Space" },
            { 0x21, "Page Up" }, { 0x22, "Page Down" }, { 0x23, "End" }, { 0x24, "Home" }, { 0x25, "←" }, { 0x26, "↑" }, { 0x27, "→" }, { 0x28, "↓" },
            { 0x2C, "Print" }, { 0x2D, "Insert" }, { 0x2E, "Delete" }, { 0x5D, "Menu" }, { 0x6A, "Num *" }, { 0x6B, "Num +" }, { 0x6D, "Num −" },
            { 0x6E, "Num ," }, { 0x6F, "Num /" }, { 0x90, "Num Lock" }, { 0x91, "Scroll Lock" },
            { 0xA6, "Browser ←" }, { 0xA7, "Browser →" }, { 0xA8, "Browser ⟳" }, { 0xA9, "Browser ✕" }, { 0xAA, "Search" }, { 0xAB, "Favorites" }, { 0xAC, "Home Page" },
            { 0xB0, "⏭" }, { 0xB1, "⏮" }, { 0xB2, "⏹" }, { 0xB3, "⏯" }, { 0xB4, "Mail" }, { 0xB5, "Media" }, { 0xB6, "App 1" }, { 0xB7, "App 2" }
        };

        static string KeyLabel(int vk, string fallback)
        {
            string n;
            if (KeyNames.TryGetValue(vk, out n)) return n;
            if ((vk >= 0x30 && vk <= 0x39) || (vk >= 0x41 && vk <= 0x5A)) return ((char)vk).ToString();
            if (vk >= 0x60 && vk <= 0x69) return "Num " + (vk - 0x60);
            if (vk >= 0x70 && vk <= 0x87) return "F" + (vk - 0x6F);
            return fallback ?? ("#" + vk);
        }

        static Border Keycap(string text)
        {
            return new Border
            {
                Background = Theme.Subtle, BorderBrush = Theme.CardStroke, BorderThickness = new Thickness(1, 1, 1, 2),
                CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 2, 8, 2),
                Child = new TextBlock { Text = text, Style = Theme.Res<Style>("CaptionTextBlockStyle"), FontWeight = FontWeights.SemiBold }
            };
        }

        string lastHk;

        void RenderHotkeys()
        {
            var hks = Dict(Dict(state, "settings"), "hotkeys");
            var cap = Dict(state, "capture");
            string sig = string.Join("|", hkRows.Select(r => { var h = Dict(hks, r.Action); return h == null ? "-" : Int(h, "vk") + ":" + Int(h, "mods"); }))
                + (cap == null ? "" : Str(cap, "action") + Str(cap, "error"));
            if (sig == lastHk) return;
            lastHk = sig;
            foreach (var r in hkRows)
            {
                var hk = Dict(hks, r.Action);
                bool capturing = cap != null && Str(cap, "action") == r.Action;
                r.Keys.Children.Clear();
                if (capturing)
                    r.Keys.Children.Add(new TextBlock { Text = I18n.T("Drücke jetzt die Tasten … (Esc bricht ab)"), Foreground = Theme.AccentText, VerticalAlignment = VerticalAlignment.Center });
                else if (hk == null)
                    r.Keys.Children.Add(new TextBlock { Text = I18n.T("Nicht belegt"), Style = Theme.Res<Style>("FmRowDesc"), VerticalAlignment = VerticalAlignment.Center });
                else
                {
                    int mods = Int(hk, "mods");
                    var parts = new List<string>();
                    if ((mods & 1) != 0) parts.Add(I18n.T("Strg"));
                    if ((mods & 2) != 0) parts.Add("Alt");
                    if ((mods & 4) != 0) parts.Add("Shift");
                    if ((mods & 8) != 0) parts.Add("Win");
                    parts.Add(KeyLabel(Int(hk, "vk"), Str(hk, "name")));
                    for (int i = 0; i < parts.Count; i++)
                    {
                        if (i > 0) r.Keys.Children.Add(new TextBlock { Text = "+", VerticalAlignment = VerticalAlignment.Center, Foreground = Theme.Dim });
                        r.Keys.Children.Add(Keycap(parts[i]));
                    }
                }
                bool err = capturing && Str(cap, "error") != null;
                bool warn = !capturing && hk != null && Bool(hk, "typing");
                r.Msg.Text = err ? I18n.T("Diese Taste ist schon die Lautstärketaste.") : warn ? I18n.T("Hinweis: Diese Taste funktioniert dann in anderen Programmen nicht mehr.") : "";
                r.Msg.Foreground = err ? Theme.Critical : Theme.Caution;
                r.Msg.Visibility = err || warn ? Visibility.Visible : Visibility.Collapsed;
                r.Set.Content = I18n.T(capturing ? "Abbrechen" : hk != null ? "Ändern" : "Festlegen");
                r.Set.Style = capturing ? Theme.Res<Style>("AccentButtonStyle") : Theme.Res<Style>("DefaultButtonStyle");
                r.Clear.Visibility = hk != null && !capturing ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        // ------------------------------------------------------------------ info page

        void BuildInfo()
        {
            var steps = new[] {
                new[] { "1", "App anklicken", "Spiel, Browser, Musik – was im Vordergrund ist, ist das Ziel." },
                new[] { "2", "Am Rad drehen", "Nur diese App wird lauter oder leiser. Eine Einblendung zeigt den Wert." },
                new[] { "3", "Windows bleibt gleich laut", "Die Gesamtlautstärke wird festgehalten, nichts verstellt sich." }
            };
            for (int i = 0; i < steps.Length; i++)
            {
                var card = new Border { Style = Theme.Res<Style>("FmCard"), Padding = new Thickness(20) };
                var sp = new StackPanel { Spacing = 6 };
                var num = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(14), Background = Theme.AccentSoft, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 6) };
                num.Child = new TextBlock { Text = steps[i][0], Foreground = Theme.AccentText, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                sp.Children.Add(num);
                sp.Children.Add(new TextBlock { Text = steps[i][1], Style = Theme.Res<Style>("BodyStrongTextBlockStyle") });
                sp.Children.Add(new TextBlock { Text = steps[i][2], Style = Theme.Res<Style>("FmRowDesc") });
                card.Child = sp;
                Grid.SetColumn(card, i);
                Steps.Children.Add(card);
            }

            var notes = new[] {
                new[] { "", "Browser & Co.", "– Programme mit mehreren Prozessen (Chrome, Edge, Firefox, Discord, Spotify) werden als eine App gesteuert." },
                new[] { "", "Mixer-Fenster im Vordergrund", "– dann steuert das Rad die zuletzt benutzte App, nicht dieses Fenster." },
                new[] { "", "Programme mit Administratorrechten", "– Windows lässt das Rad dort nicht abfangen. Dann den Focus Mixer ebenfalls als Administrator starten." },
                new[] { "", "Kein Lautstärkerad?", "– in den Einstellungen unter „Tastenkürzel“ eigene Tasten festlegen." },
                new[] { "", "Tastatur-Software", "– manche Hersteller-Tools (z. B. iCUE, G HUB) verarbeiten das Rad selbst. Dort das Rad auf normale Lautstärketasten stellen." }
            };
            for (int i = 0; i < notes.Length; i++)
            {
                var row = new Grid { Padding = new Thickness(16, 12, 16, 12), ColumnSpacing = 14 };
                if (i < notes.Length - 1) { row.BorderBrush = Theme.CardStroke; row.BorderThickness = new Thickness(0, 0, 0, 1); }
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.Children.Add(new FontIcon { Glyph = notes[i][0], FontSize = 16, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) });
                var tb = new TextBlock { TextWrapping = TextWrapping.Wrap };
                tb.Inlines.Add(new Run { Text = I18n.T(notes[i][1]), FontWeight = FontWeights.SemiBold });
                tb.Inlines.Add(new Run { Text = " " + I18n.T(notes[i][2]), Foreground = Theme.Dim });
                Grid.SetColumn(tb, 1);
                row.Children.Add(tb);
                Notes.Children.Add(row);
            }
        }

        // ------------------------------------------------------------------ dialogs

        bool dialogOpen;

        async System.Threading.Tasks.Task<bool> Confirm(string title, string text, string ok)
        {
            if (dialogOpen) return false;
            var d = new ContentDialog
            {
                XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme,
                Title = I18n.T(title), Content = new TextBlock { Text = I18n.T(text), TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = I18n.T(ok), CloseButtonText = I18n.T("Abbrechen"), DefaultButton = ContentDialogButton.Primary
            };
            dialogOpen = true;
            try { return await d.ShowAsync() == ContentDialogResult.Primary; }
            finally { dialogOpen = false; }
        }

        // ------------------------------------------------------------------ updates

        ContentDialog updDialog;
        TextBlock updText, updNotes, updErr;
        ProgressBar updProgress;
        string updLater = "";     // "dismissed with Later" for this version (until the window is closed)
        bool updBusy;

        string LaterKey(Dictionary<string, object> u) { return Str(u, "latest"); }

        void RenderUpdate()
        {
            var u = Dict(state, "update") ?? new Dictionary<string, object> { { "status", "idle" } };
            string st = Str(u, "status"), err = Str(u, "error");
            VersionText.Text = I18n.T("Version") + " " + Program.Version;
            UpdStatus.Text = st == "checking" ? I18n.T("Suche nach Updates …")
                : st == "available" ? I18n.F("Update auf {v} verfügbar", "v", Str(u, "latest"))
                : st == "downloading" ? I18n.F("Wird heruntergeladen … {p} %", "p", Int(u, "progress"))
                : st == "uptodate" ? I18n.T("Du hast die neueste Version.")
                : st == "error" && err == "network" && Str(u, "latest") == null ? I18n.T("Update-Suche fehlgeschlagen")
                : st == "error" ? I18n.T("Update fehlgeschlagen") : "Focus Mixer";
            UpdStatus.Foreground = st == "available" ? Theme.AccentText : Theme.Dim;
            UpdCheckText.Text = I18n.T(st == "available" ? "Update installieren" : "Nach Updates suchen");
            UpdCheck.Style = Theme.Res<Style>(st == "available" ? "AccentButtonStyle" : "DefaultButtonStyle");
            UpdCheck.IsEnabled = st != "checking" && st != "downloading";

            bool wanted = Str(u, "latest") != null && (st == "available" || st == "downloading" || (st == "error" && err != "network"))
                && (updBusy || updLater != LaterKey(u));
            if (wanted && updDialog == null && !dialogOpen) ShowUpdateDialog();
            if (updDialog != null) FillUpdateDialog(u);
        }

        void CheckOrShowUpdate()
        {
            var u = Dict(state, "update") ?? new Dictionary<string, object>();
            if (Str(u, "status") == "available") { updLater = ""; RenderUpdate(); return; }
            Updater.CheckAsync(0);
            Poll();
        }

        async void ShowUpdateDialog()
        {
            updText = new TextBlock { TextWrapping = TextWrapping.Wrap };
            updNotes = new TextBlock { TextWrapping = TextWrapping.Wrap, Style = Theme.Res<Style>("FmRowDesc") };
            updProgress = new ProgressBar { Maximum = 100, Visibility = Visibility.Collapsed };
            updErr = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Theme.Critical, Visibility = Visibility.Collapsed };
            var content = new StackPanel { Spacing = 12, MinWidth = 420 };
            content.Children.Add(updText);
            content.Children.Add(new ScrollViewer { Content = updNotes, MaxHeight = 220 });
            content.Children.Add(updProgress);
            content.Children.Add(updErr);
            updDialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, Title = I18n.T("Update verfügbar"), Content = content,
                PrimaryButtonText = I18n.T("Jetzt installieren"), SecondaryButtonText = I18n.T("Auf GitHub ansehen"), CloseButtonText = I18n.T("Später"),
                DefaultButton = ContentDialogButton.Primary
            };
            updDialog.PrimaryButtonClick += (s, e) =>
            {
                e.Cancel = true; // stays open and shows the download
                updBusy = true;
                host.InstallUpdate();
                Poll();
            };
            updDialog.SecondaryButtonClick += (s, e) =>
            {
                e.Cancel = true;
                // only ever open this project's GitHub pages
                string url = Str(Dict(state, "update"), "url") ?? Updater.ReleasesUrl;
                if (!url.StartsWith("https://github.com/" + Program.Repo + "/", StringComparison.OrdinalIgnoreCase)) url = Updater.ReleasesUrl;
                Gui.TryStart(url, null);
            };
            updDialog.Closing += (s, e) =>
            {
                var u = Dict(state, "update");
                if (Str(u, "status") == "downloading") { e.Cancel = true; return; }
                updLater = LaterKey(u);
                updBusy = false;
            };
            FillUpdateDialog(Dict(state, "update"));
            dialogOpen = true;
            try { await updDialog.ShowAsync(); }
            finally { dialogOpen = false; updDialog = null; }
        }

        void FillUpdateDialog(Dictionary<string, object> u)
        {
            string st = Str(u, "status"), err = Str(u, "error");
            bool dl = st == "downloading";
            updText.Text = I18n.F("Version {v} ist da – du nutzt {c}.", "v", Str(u, "latest"), "c", Str(u, "current"));
            updNotes.Text = NotesText(Str(u, "notes"));
            updProgress.Visibility = dl || updBusy ? Visibility.Visible : Visibility.Collapsed;
            updProgress.Value = dl ? Int(u, "progress") : updBusy ? 100 : 0;
            updErr.Text = st != "error" ? "" : I18n.T(err == "noaccess" ? "Kein Schreibzugriff auf den Programmordner. Lade das Update auf GitHub herunter."
                : err == "invalid" ? "Die heruntergeladene Datei ist beschädigt. Versuch es später noch einmal." : "Download fehlgeschlagen. Prüfe deine Internetverbindung.");
            updErr.Visibility = st == "error" ? Visibility.Visible : Visibility.Collapsed;
            updDialog.IsPrimaryButtonEnabled = !dl && !(updBusy && st != "error") && Bool(u, "canInstall");
            updDialog.PrimaryButtonText = updBusy && !dl && st != "error" ? I18n.T("Wird neu gestartet …")
                : dl ? I18n.F("Wird heruntergeladen … {p} %", "p", Int(u, "progress"))
                : st == "error" ? I18n.T("Erneut versuchen") : I18n.T("Jetzt installieren");
            updDialog.IsSecondaryButtonEnabled = !dl;
        }

        /// <summary>Release notes as plain text: headings, bullets, no Markdown marks.</summary>
        static string NotesText(string md)
        {
            if (string.IsNullOrEmpty(md)) return "";
            var lines = md.Replace("\r", "").Split('\n').Select(l =>
            {
                l = Regex.Replace(l, @"\[([^\]]+)\]\([^)]+\)", "$1");
                l = Regex.Replace(l, @"\*\*([^*]+)\*\*", "$1");
                l = Regex.Replace(l, @"`([^`]+)`", "$1");
                if (Regex.IsMatch(l, @"^#{1,6}\s")) return Regex.Replace(l, @"^#+\s*", "");
                if (Regex.IsMatch(l, @"^\s*[-*]\s+")) return "• " + Regex.Replace(l, @"^\s*[-*]\s+", "");
                return l;
            });
            return string.Join("\n", lines).Trim();
        }
    }
}
