using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace FocusMixer.Ui
{
    /// <summary>
    /// The window is written in German; i18n.json maps every German text (by index) to the other languages.
    /// Missing entries fall back to English, then to German.
    /// </summary>
    static class I18n
    {
        public static readonly List<KeyValuePair<string, string>> Languages = new List<KeyValuePair<string, string>>();
        static readonly Dictionary<string, Dictionary<string, string>> dict = new Dictionary<string, Dictionary<string, string>>();
        static readonly HashSet<string> keys = new HashSet<string>();
        public static string Lang = "de";

        static I18n()
        {
            try
            {
                using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("i18n.json"))
                using (var doc = JsonDocument.Parse(s))
                {
                    var keyList = new List<string>();
                    foreach (var k in doc.RootElement.GetProperty("keys").EnumerateArray()) keyList.Add(k.GetString());
                    keys.UnionWith(keyList);
                    foreach (var lang in doc.RootElement.GetProperty("langs").EnumerateObject())
                    {
                        Languages.Add(new KeyValuePair<string, string>(lang.Name, lang.Value.GetProperty("name").GetString()));
                        var m = new Dictionary<string, string>();
                        foreach (var t in lang.Value.GetProperty("t").EnumerateObject())
                        {
                            int i;
                            if (int.TryParse(t.Name, out i) && i < keyList.Count && t.Value.GetString().Length > 0) m[keyList[i]] = t.Value.GetString();
                        }
                        dict[lang.Name] = m;
                    }
                }
            }
            catch (Exception ex) { Program.Log("Translations: " + ex.Message); }
        }

        public static string T(string de)
        {
            if (de == null || Lang == "de") return de;
            Dictionary<string, string> m;
            string s;
            if (dict.TryGetValue(Lang, out m) && m.TryGetValue(de, out s)) return s;
            if (dict.TryGetValue("en", out m) && m.TryGetValue(de, out s)) return s;
            return de;
        }

        /// <summary>T() with {name} placeholders.</summary>
        public static string F(string de, params object[] pairs)
        {
            string s = T(de);
            for (int i = 0; i + 1 < pairs.Length; i += 2) s = s.Replace("{" + pairs[i] + "}", Convert.ToString(pairs[i + 1]));
            return s;
        }

        // ------------------------------------------------------------------ translating XAML

        /// <summary>Translates all German texts below root (text, headers, tooltips, screen reader names).</summary>
        public static void Translate(object root)
        {
            var o = root as DependencyObject;
            if (o == null) return;

            if (o is TextBlock tb) Tr(tb, TextBlock.TextProperty, tb.Text);
            if (o is ContentControl cc && cc.Content is string) Tr(cc, ContentControl.ContentProperty, (string)cc.Content);
            if (o is NavigationViewItem nvi && nvi.Content is string) Tr(nvi, ContentControl.ContentProperty, (string)nvi.Content);
            if (o is MenuFlyoutItem mfi) Tr(mfi, MenuFlyoutItem.TextProperty, mfi.Text);
            var tip = ToolTipService.GetToolTip(o) as string;
            if (tip != null) Tr(o, ToolTipService.ToolTipProperty, tip);
            Tr(o, AutomationProperties.NameProperty, AutomationProperties.GetName(o));

            // walk the logical children of the containers this window uses
            if (o is Panel p) foreach (var c in p.Children) Translate(c);
            if (o is Border b) Translate(b.Child);
            if (o is ContentControl c2 && !(c2.Content is string)) Translate(c2.Content);
            if (o is UserControl uc) Translate(uc.Content);
            if (o is ScrollViewer sv) Translate(sv.Content);
            if (o is ItemsControl ic) foreach (var it in ic.Items) Translate(it);
            if (o is NavigationView nv)
            {
                foreach (var it in nv.MenuItems) Translate(it);
                foreach (var it in nv.FooterMenuItems) Translate(it);
                Translate(nv.PaneFooter);
                Translate(nv.Content);
            }
            if (o is Button btn && btn.Flyout is MenuFlyout mf) foreach (var it in mf.Items) Translate(it);
        }

        // Runs once on a freshly built window (a language change rebuilds the window), so no originals are kept
        static void Tr(DependencyObject o, DependencyProperty prop, string current)
        {
            if (Lang == "de" || string.IsNullOrEmpty(current) || !keys.Contains(current.Trim())) return;
            o.SetValue(prop, T(current.Trim()));
        }

        public static bool Has(string de) { return keys.Contains(de); }
    }
}
