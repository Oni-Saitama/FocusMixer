using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace FocusMixer
{
    static class Program
    {
        public const string Title = "Focus Mixer";
        public const string Repo = "Oni-Saitama/FocusMixer";
        public const int DefaultPort = 48231;
        public static readonly string Version = typeof(Program).Assembly.GetName().Version.ToString(3);
        // Icon ids are only valid for one run -> put a run id into icon URLs so the browser cache never mixes them up
        public static readonly string RunId = DateTime.UtcNow.Ticks.ToString("x");
        public static string DataDir;
        static readonly object logSync = new object();

        [STAThread]
        static void Main(string[] args)
        {
            if (args.Length >= 2 && args[0] == "--write-icon")
            {
                AppIcon.WriteIco(args[1]);
                return;
            }
            if (args.Length >= 2 && args[0] == "--write-osd-sample")
            {
                L.Set("en");
                OsdWindow.WriteSample(args[1]);
                return;
            }

            DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FocusMixer");
            Directory.CreateDirectory(DataDir);
            Migration.Run();
            bool trayOnly = args.Contains("--tray");
            bool updated = args.Contains("--updated");

            bool created;
            using (var mutex = new Mutex(true, @"Local\FocusMixer_Instance", out created))
            {
                if (!created && updated)
                {
                    // Started by the updater: wait until the old version has exited
                    try { created = mutex.WaitOne(15000); }
                    catch (AbandonedMutexException) { created = true; }
                }
                if (!created)
                {
                    // Already running: just open the window
                    int port = ReadPort();
                    if (port > 0) Gui.Open(port);
                    return;
                }

                Updater.CleanUp();
                Native.EnableDpiAwareness();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += (s, e) => Log(e.Exception.ToString());
                AppDomain.CurrentDomain.UnhandledException += (s, e) => Log(Convert.ToString(e.ExceptionObject));
                Application.Run(new App(trayOnly, updated));
                mutex.ReleaseMutex();
            }
        }

        public static string PortFile { get { return Path.Combine(DataDir, "port.txt"); } }

        static int ReadPort()
        {
            try { return int.Parse(File.ReadAllText(PortFile).Trim()); }
            catch { return 0; }
        }

        public static void Log(string text)
        {
            try
            {
                lock (logSync)
                {
                    string f = Path.Combine(DataDir ?? Path.GetTempPath(), "error.log");
                    if (File.Exists(f) && new FileInfo(f).Length > 512 * 1024) File.Delete(f);
                    File.AppendAllText(f, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + text + Environment.NewLine);
                }
            }
            catch { }
        }
    }

    /// <summary>Takes over settings and autostart from early builds that were called "Fokus Mixer".</summary>
    static class Migration
    {
        public static void Run()
        {
            try
            {
                string oldName = "Fokus" + "Mixer";
                string oldDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), oldName);
                string oldSettings = Path.Combine(oldDir, "einstellungen.json");
                string newSettings = Path.Combine(Program.DataDir, "settings.json");
                if (File.Exists(oldSettings) && !File.Exists(newSettings)) File.Copy(oldSettings, newSettings);

                using (var k = Registry.CurrentUser.OpenSubKey(Autostart.RunKey, true))
                {
                    if (k != null && k.GetValue(oldName) != null)
                    {
                        k.DeleteValue(oldName, false);
                        Autostart.Set(true);
                    }
                }
                using (var a = Registry.CurrentUser.OpenSubKey(Autostart.ApprovedKey, true))
                    if (a != null && a.GetValue(oldName) != null) a.DeleteValue(oldName, false);
                Autostart.Repair();
            }
            catch (Exception ex) { Program.Log("Migration: " + ex.Message); }
        }
    }

    static class Gui
    {
        // When the window was last opened: while it loads, its title is not "Focus Mixer" yet
        public static DateTime OpenedUtc = DateTime.MinValue;

        public static void Open(int port)
        {
            OpenedUtc = DateTime.UtcNow;
            IntPtr h = Native.FindWindow("Chrome_WidgetWin_1", Program.Title);
            if (h != IntPtr.Zero)
            {
                if (Native.IsIconic(h)) Native.ShowWindow(h, 9);
                Native.SetForegroundWindow(h);
                return;
            }
            string url = "http://127.0.0.1:" + port + "/";
            // 1. Edge in app mode (part of Windows 10/11), 2. Chrome/Brave in app mode, 3. default browser
            foreach (var browser in new[] { "msedge.exe", "chrome.exe", "brave.exe" })
            {
                if (TryStart(browser, "--app=" + url + " --window-size=1180,800")) return;
            }
            TryStart(url, null);
        }

        public static bool TryStart(string file, string args)
        {
            try
            {
                var psi = new ProcessStartInfo(file);
                if (args != null) psi.Arguments = args;
                psi.UseShellExecute = true;
                Process.Start(psi);
                return true;
            }
            catch { return false; }
        }
    }

    public class Settings
    {
        public int Step { get; set; }
        public bool Intercept { get; set; }
        public bool MuteKey { get; set; }
        public bool KeepMaster { get; set; }
        public bool Osd { get; set; }
        public string OsdPos { get; set; }
        public bool OpenOnStart { get; set; }
        public string Language { get; set; }
        public string HkUp { get; set; }
        public string HkDown { get; set; }
        public string HkMute { get; set; }
        public bool CheckUpdates { get; set; }
        /// <summary>Apps (exe path, lower case) that react to the volume keys themselves, e.g. VLC.</summary>
        public List<string> OwnKeyApps { get; set; }

        public static readonly string[] OsdPositions = { "top", "center", "bottom" };
        static readonly object sync = new object();

        public Settings()
        {
            Step = 5; Intercept = true; MuteKey = true; KeepMaster = true;
            Osd = true; OsdPos = "bottom"; OpenOnStart = true; Language = "auto";
            HkUp = ""; HkDown = ""; HkMute = ""; CheckUpdates = true;
            OwnKeyApps = new List<string>();
        }

        static string FilePath { get { return Path.Combine(Program.DataDir, "settings.json"); } }

        public static Settings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    string json = File.ReadAllText(FilePath);
                    var s = new JavaScriptSerializer().Deserialize<Settings>(json);
                    if (s != null)
                    {
                        if (s.Step < 1 || s.Step > 25) s.Step = 5;
                        // values written by early German builds
                        if (s.OsdPos == "oben") s.OsdPos = "top";
                        else if (s.OsdPos == "mitte") s.OsdPos = "center";
                        else if (s.OsdPos == "unten") s.OsdPos = "bottom";
                        if (Array.IndexOf(OsdPositions, s.OsdPos) < 0) s.OsdPos = "bottom";
                        if (!L.IsValid(s.Language)) s.Language = "auto";
                        if (!json.Contains("\"CheckUpdates\"")) s.CheckUpdates = true;
                        if (s.OwnKeyApps == null) s.OwnKeyApps = new List<string>();
                        L.Set(s.Language);
                        return s;
                    }
                }
            }
            catch (Exception ex) { Program.Log("Loading settings: " + ex.Message); }
            return new Settings();
        }

        public void Save()
        {
            lock (sync)
            {
                try { File.WriteAllText(FilePath, new JavaScriptSerializer().Serialize(this)); }
                catch (Exception ex) { Program.Log("Saving settings: " + ex.Message); }
            }
        }

        public Dictionary<string, object> ToDict()
        {
            return new Dictionary<string, object> {
                { "step", Step }, { "intercept", Intercept }, { "muteKey", MuteKey },
                { "keepMaster", KeepMaster }, { "osd", Osd }, { "osdPos", OsdPos },
                { "openOnStart", OpenOnStart }, { "autostart", Autostart.Enabled }, { "language", Language },
                { "checkUpdates", CheckUpdates },
                { "hotkeys", new Dictionary<string, object> { { "up", Hotkeys.Describe(HkUp) }, { "down", Hotkeys.Describe(HkDown) }, { "mute", Hotkeys.Describe(HkMute) } } }
            };
        }
    }

    static class Autostart
    {
        public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        // Where Task Manager stores "enabled/disabled" for startup apps. Current Windows 11 builds
        // skip a Run entry that has no value here, so it is written together with the Run entry.
        public const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        const string ValueName = "FocusMixer";
        static bool? cached;

        public static bool Enabled
        {
            get
            {
                if (cached == null)
                {
                    try
                    {
                        bool run, disabled = false;
                        using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                            run = k != null && k.GetValue(ValueName) != null;
                        using (var a = Registry.CurrentUser.OpenSubKey(ApprovedKey))
                        {
                            var b = a != null ? a.GetValue(ValueName) as byte[] : null;
                            disabled = b != null && b.Length > 0 && (b[0] & 1) == 1; // 03 = turned off in Task Manager
                        }
                        cached = run && !disabled;
                    }
                    catch { cached = false; }
                }
                return cached.Value;
            }
        }

        public static void Set(bool on)
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (on) k.SetValue(ValueName, "\"" + Application.ExecutablePath + "\" --tray");
                    else k.DeleteValue(ValueName, false);
                }
                using (var a = Registry.CurrentUser.CreateSubKey(ApprovedKey))
                {
                    if (on) a.SetValue(ValueName, new byte[] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RegistryValueKind.Binary);
                    else a.DeleteValue(ValueName, false);
                }
            }
            catch (Exception ex) { Program.Log("Autostart: " + ex.Message); }
            cached = null;
        }

        /// <summary>Repairs entries written by 1.0.0/1.0.1, which lacked the approval value.</summary>
        public static void Repair()
        {
            try
            {
                bool run, hasApproval;
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                    run = k != null && k.GetValue(ValueName) != null;
                using (var a = Registry.CurrentUser.OpenSubKey(ApprovedKey))
                    hasApproval = a != null && a.GetValue(ValueName) != null;
                if (run && !hasApproval) Set(true);
            }
            catch (Exception ex) { Program.Log("Autostart repair: " + ex.Message); }
        }

        /// <summary>Keeps the autostart entry pointing at this exe.</summary>
        public static void Refresh()
        {
            if (Enabled) Set(true);
        }
    }
}
