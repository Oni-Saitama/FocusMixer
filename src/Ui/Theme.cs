using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace FocusMixer.Ui
{
    /// <summary>
    /// The three designs. Every color the window uses lives in one shared brush; switching the design only
    /// changes the brush colors, so all controls update at once without rebuilding the window.
    /// fluent   = Windows 11: Mica background, light or dark like Windows, Windows accent color
    /// midnight = dark navy surfaces with a violet accent
    /// light    = bright gray page with white cards and a violet accent
    /// </summary>
    static class Theme
    {
        static readonly UISettings ui = new UISettings();
        // own brushes, declared in App.xaml (so its styles can use them) and recolored here
        public static SolidColorBrush Page, Card, CardStroke, Subtle, Accent, AccentHover, OnAccent, AccentSoft, Track;
        public static readonly SolidColorBrush Pane = new SolidColorBrush();
        public static readonly SolidColorBrush Content = new SolidColorBrush();
        public static readonly SolidColorBrush ContentStroke = new SolidColorBrush();
        public static readonly SolidColorBrush Dialog = new SolidColorBrush();

        static object FindObj(ResourceDictionary r, string key)
        {
            object o;
            if (r.TryGetValue(key, out o)) return o;
            foreach (var m in r.MergedDictionaries) { o = FindObj(m, key); if (o != null) return o; }
            return null;
        }

        static SolidColorBrush Find(ResourceDictionary r, string key) { return (SolidColorBrush)FindObj(r, key); }

        /// <summary>An app resource (style, brush) for elements built in code.</summary>
        public static T Res<T>(string key) where T : class { return FindObj(Application.Current.Resources, key) as T; }

        /// <summary>Picks up the own brushes and adds the keys the WinUI controls read, pointing at the same brushes.</summary>
        public static void Register(ResourceDictionary r)
        {
            Page = Find(r, "FmPageBrush"); Card = Find(r, "FmCardBrush"); CardStroke = Find(r, "FmCardStrokeBrush");
            Subtle = Find(r, "FmSubtleBrush"); Accent = Find(r, "FmAccentBrush"); AccentHover = Find(r, "FmAccentHoverBrush");
            OnAccent = Find(r, "FmOnAccentBrush"); AccentSoft = Find(r, "FmAccentSoftBrush"); Track = Find(r, "FmTrackBrush");

            foreach (var k in new[] {
                "ToggleSwitchFillOn", "ToggleSwitchStrokeOn", "SliderTrackValueFill", "SliderThumbBackground",
                "AccentButtonBackground", "NavigationViewSelectionIndicatorForeground", "ProgressBarForeground",
                "AccentFillColorDefaultBrush", "RadioButtonOuterEllipseCheckedFill", "CheckBoxCheckBackgroundFillChecked" })
                r[k] = Accent;
            foreach (var k in new[] {
                "ToggleSwitchFillOnPointerOver", "ToggleSwitchFillOnPressed", "ToggleSwitchStrokeOnPointerOver", "ToggleSwitchStrokeOnPressed",
                "SliderTrackValueFillPointerOver", "SliderTrackValueFillPressed", "SliderThumbBackgroundPointerOver", "SliderThumbBackgroundPressed",
                "AccentButtonBackgroundPointerOver", "AccentButtonBackgroundPressed", "AccentFillColorSecondaryBrush", "AccentFillColorTertiaryBrush",
                "RadioButtonOuterEllipseCheckedFillPointerOver", "RadioButtonOuterEllipseCheckedFillPressed" })
                r[k] = AccentHover;
            foreach (var k in new[] { "ToggleSwitchKnobFillOn", "ToggleSwitchKnobFillOnPointerOver", "ToggleSwitchKnobFillOnPressed",
                "AccentButtonForeground", "AccentButtonForegroundPointerOver", "AccentButtonForegroundPressed", "TextOnAccentFillColorPrimaryBrush" })
                r[k] = OnAccent;
            r["NavigationViewDefaultPaneBackground"] = Pane;
            r["NavigationViewExpandedPaneBackground"] = Pane;
            r["NavigationViewContentBackground"] = Content;
            r["NavigationViewContentGridBorderBrush"] = ContentStroke;
            r["ContentDialogBackground"] = Dialog;
        }

        /// <summary>Light or dark for the given design (fluent follows Windows).</summary>
        public static ElementTheme ThemeFor(string design)
        {
            return design == "midnight" ? ElementTheme.Dark : design == "light" ? ElementTheme.Light : ElementTheme.Default;
        }

        /// <summary>Sets all brush colors. dark = the theme the window actually shows.</summary>
        public static void Apply(string design, bool dark)
        {
            if (design == "midnight")
            {
                Set(Page, 0xFF151826); Set(Card, 0xFF1E2235); Set(CardStroke, 0x1F8C96FF); Set(Subtle, 0xFF262B42);
                Set(Accent, 0xFF8B7CF6); Set(AccentHover, 0xFF9C8FF8); Set(OnAccent, 0xFFFFFFFF); Set(AccentSoft, 0x338B7CF6);
                Set(Track, 0xFF2C3150); Set(Pane, 0xFF11131F); Set(Content, 0xFF151826); Set(ContentStroke, 0x1F8C96FF);
                Set(Dialog, 0xFF1E2235);
            }
            else if (design == "light")
            {
                Set(Page, 0xFFF4F5FA); Set(Card, 0xFFFFFFFF); Set(CardStroke, 0x14141E3C); Set(Subtle, 0xFFEFEDFD);
                Set(Accent, 0xFF6C5CE7); Set(AccentHover, 0xFF7D6FEA); Set(OnAccent, 0xFFFFFFFF); Set(AccentSoft, 0x226C5CE7);
                Set(Track, 0xFFE3E4EF); Set(Pane, 0xFFFFFFFF); Set(Content, 0xFFF4F5FA); Set(ContentStroke, 0x14141E3C);
                Set(Dialog, 0xFFFFFFFF);
            }
            else
            {
                // the values WinUI itself uses for these surfaces on Mica, plus the Windows accent color
                Color acc = FluentAccent(dark);
                Color accHover = Shade(dark ? UIColorType.AccentLight1 : UIColorType.AccentDark2);
                Set(Page, 0x00000000);
                Set(Card, dark ? 0x0DFFFFFFu : 0xB3FFFFFFu);
                Set(CardStroke, dark ? 0x19000000u : 0x0F000000u);
                Set(Subtle, dark ? 0x0FFFFFFFu : 0x09000000u);
                Accent.Color = acc; AccentHover.Color = accHover;
                Set(OnAccent, dark ? 0xFF000000u : 0xFFFFFFFFu);
                AccentSoft.Color = Color.FromArgb(0x33, acc.R, acc.G, acc.B);
                Set(Track, dark ? 0x1FFFFFFFu : 0x1A000000u);
                Set(Pane, 0x00000000);
                Set(Content, dark ? 0x4C3A3A3Au : 0x80FFFFFFu);
                Set(ContentStroke, dark ? 0x19000000u : 0x0F000000u);
                Set(Dialog, dark ? 0xFF2B2B2Bu : 0xFFF9F9F9u);
            }
        }

        /// <summary>The Windows accent color in the shade WinUI uses for light or dark (also for the overlay and tray menu).</summary>
        public static Color FluentAccent(bool dark) { return Shade(dark ? UIColorType.AccentLight2 : UIColorType.AccentDark1); }

        public static bool UsesMica(string design) { return design != "midnight" && design != "light"; }

        static Color Shade(UIColorType t)
        {
            try { return ui.GetColorValue(t); }
            catch
            {
                // outside a running app (e.g. --write-osd-sample): Windows keeps the same shades in AccentPalette,
                // 4 bytes each from Light3 to Dark3
                try
                {
                    var p = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\Accent", "AccentPalette", null) as byte[];
                    int i = 4 * (8 - (int)t);
                    if (p != null && (int)t >= 2 && i + 2 < p.Length) return Color.FromArgb(255, p[i], p[i + 1], p[i + 2]);
                }
                catch { }
                return Color.FromArgb(255, 0, 120, 212);
            }
        }

        public static UISettings Settings { get { return ui; } }

        static void Set(SolidColorBrush b, uint argb)
        {
            b.Color = Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
        }

    }
}
