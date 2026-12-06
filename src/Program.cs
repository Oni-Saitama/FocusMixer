using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.Win32;

namespace FocusMixer
{
    static class Program
    {
        public const string Title = "Focus Mixer";
        public const string Repo = "Oni-Saitama/FocusMixer";
        public static readonly string Version = typeof(Program).Assembly.GetName().Version.ToString(3);
        // Icon ids are only valid for one run
        public static readonly string RunId = DateTime.UtcNow.Ticks.ToString("x");
        // A second start signals the running instance through this event to open its window
        public const string ShowEventName = @"Local\FocusMixer_Show";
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
                WinRT.ComWrappersSupport.InitializeComWrappers(); // so the overlay can read the Windows accent color
                OsdWindow.WriteSample(args[1]);
                return;
            }

            DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FocusMixer");
            Directory.CreateDirectory(DataDir);
            Migration.Run();
            bool trayOnly = args.Contains("--tray");
            bool updated = args.Contains("--updated");
            Demo.WithUpdate = args.Contains("--demo-update");
            Demo.On = Demo.WithUpdate || args.Contains("--demo");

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
                    // Already running: ask it to open its window
                    EventWaitHandle show;
                    if (EventWaitHandle.TryOpenExisting(ShowEventName, out show)) using (show) show.Set();
                    return;
                }

                Updater.CleanUp();
                System.Windows.Forms.Application.EnableVisualStyles();
                System.Windows.Forms.Application.SetCompatibleTextRenderingDefault(false);
                AppDomain.CurrentDomain.UnhandledException += (s, e) => Log(Convert.ToString(e.ExceptionObject));

                // single exe: the Windows App SDK files are unpacked next to the .NET runtime, tell it where
                Environment.SetEnvironmentVariable("MICROSOFT_WINDOWSAPPRUNTIME_BASE_DIRECTORY", AppContext.BaseDirectory);
                WinRT.ComWrappersSupport.InitializeComWrappers();
                Microsoft.UI.Xaml.Application.Start(p =>
                {
                    SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
                    try { new Ui.XamlApp(trayOnly, updated); }
                    catch (Exception ex) { Log("XAML start: " + ex); throw; }
                });
                mutex.ReleaseMutex();
            }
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
        /// <summary>Opens a URL or file with its default program.</summary>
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
        public bool UnmuteOnChange { get; set; }
        public bool CtrlOthers { get; set; }
        public bool KeepMaster { get; set; }
        public int MasterLevel { get; set; }
        // device ids the output shortcut cycles through; empty = all. Replaced as a whole, never changed in place
        public List<string> CycleDevices { get; set; }
        // apps whose volume is locked (app key -> percent). Replaced as a whole, never changed in place
        public Dictionary<string, int> LockedApps { get; set; }
        public bool Osd { get; set; }
        public string OsdPos { get; set; }
        public bool OpenOnStart { get; set; }
        public string Language { get; set; }
        public string HkUp { get; set; }
        public string HkDown { get; set; }
        public string HkMute { get; set; }
        public string HkDevice { get; set; }
        public bool CheckUpdates { get; set; }
        public string Design { get; set; }

        public static readonly string[] OsdPositions = { "top", "center", "bottom" };
        // system = light or dark like Windows
        public static readonly string[] Designs = { "system", "dark", "light" };
        static readonly object sync = new object();

        public Settings()
        {
            Step = 5; Intercept = true; MuteKey = true; UnmuteOnChange = true; KeepMaster = true; MasterLevel = 100; CycleDevices = new List<string>();
            LockedApps = new Dictionary<string, int>();
            Osd = true; OsdPos = "bottom"; OpenOnStart = true; Language = "auto";
            HkUp = ""; HkDown = ""; HkMute = ""; HkDevice = ""; CheckUpdates = true; Design = "system";
        }

        public bool Cycles(string deviceId) { var c = CycleDevices; return c.Count == 0 || c.Contains(deviceId); }

        static string FilePath { get { return Path.Combine(Program.DataDir, "settings.json"); } }

        public static Settings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    string json = File.ReadAllText(FilePath);
                    var s = JsonSerializer.Deserialize<Settings>(json);
                    if (s != null)
                    {
                        if (s.Step < 1 || s.Step > 25) s.Step = 5;
                        // values written by early German builds
                        if (s.OsdPos == "oben") s.OsdPos = "top";
                        else if (s.OsdPos == "mitte") s.OsdPos = "center";
                        else if (s.OsdPos == "unten") s.OsdPos = "bottom";
                        if (Array.IndexOf(OsdPositions, s.OsdPos) < 0) s.OsdPos = "bottom";
                        if (!L.IsValid(s.Language)) s.Language = "auto";
                        if (s.Design == "midnight") s.Design = "dark"; // 1.1.0
                        if (Array.IndexOf(Designs, s.Design) < 0) s.Design = "system";
                        s.MasterLevel = Math.Max(0, Math.Min(100, s.MasterLevel));
                        s.CycleDevices = s.CycleDevices ?? new List<string>();
                        s.LockedApps = s.LockedApps ?? new Dictionary<string, int>();
                        s.HkUp = s.HkUp ?? ""; s.HkDown = s.HkDown ?? ""; s.HkMute = s.HkMute ?? ""; s.HkDevice = s.HkDevice ?? "";
                        if (!json.Contains("\"CheckUpdates\"")) s.CheckUpdates = true;
                        if (!json.Contains("\"UnmuteOnChange\"")) s.UnmuteOnChange = true;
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
                try { File.WriteAllText(FilePath, JsonSerializer.Serialize(this)); }
                catch (Exception ex) { Program.Log("Saving settings: " + ex.Message); }
            }
        }

        public Dictionary<string, object> ToDict()
        {
            return new Dictionary<string, object> {
                { "step", Step }, { "intercept", Intercept }, { "muteKey", MuteKey }, { "unmute", UnmuteOnChange },
                { "ctrlOthers", CtrlOthers }, { "keepMaster", KeepMaster }, { "osd", Osd }, { "osdPos", OsdPos },
                { "openOnStart", OpenOnStart }, { "autostart", Autostart.Enabled }, { "language", Language },
                { "checkUpdates", CheckUpdates }, { "design", Design },
                { "hotkeys", new Dictionary<string, object> { { "up", Hotkeys.Describe(HkUp) }, { "down", Hotkeys.Describe(HkDown) }, { "mute", Hotkeys.Describe(HkMute) }, { "device", Hotkeys.Describe(HkDevice) } } }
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
                    if (on) k.SetValue(ValueName, "\"" + Environment.ProcessPath + "\" --tray");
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
