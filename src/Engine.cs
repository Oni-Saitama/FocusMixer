using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace FocusMixer
{
    class Target { public int Pid; public string Path; public string Exe; }
    class AppInfo { public string Name; public int IconId; }

    class SessionRef
    {
        public IAudioSessionControl2 Ctl;
        public ISimpleAudioVolume Vol;
        public int Pid;
        public string Path;
        public string Exe;
        public bool IsSystem;
        public int State;
        public string DisplayName;
    }

    class AppGroup
    {
        public string Key;
        public string Name;
        public int IconId;
        public bool IsSystem;
        public List<SessionRef> Sessions = new List<SessionRef>();
    }

    class LogEntry
    {
        public DateTime Time;
        public string Key;
        public string Name;
        public int IconId;
        public string Kind; // wheel | shortcut | ui | mute
        public int From;
        public int To;
        public bool Muted;
    }

    /// <summary>
    /// All audio access runs on a dedicated MTA thread (one queue),
    /// so there are no COM threading issues and the keyboard hook returns immediately.
    /// </summary>
    class Engine
    {
        const int CLSCTX_ALL = 23;

        static readonly HashSet<string> ShellClasses = new HashSet<string>(new[] {
            "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Progman", "WorkerW", "NotifyIconOverflowWindow",
            "TopLevelWindowForOverflowXamlIsland", "XamlExplorerHostIslandWindow", "MultitaskingViewFrame",
            "ForegroundStaging", "TaskListThumbnailWnd", "Windows.UI.Core.CoreWindow", "#32768"
        }, StringComparer.OrdinalIgnoreCase);

        static readonly HashSet<string> ShellExes = new HashSet<string>(new[] {
            "startmenuexperiencehost.exe", "searchhost.exe", "searchapp.exe", "shellexperiencehost.exe",
            "lockapp.exe", "textinputhost.exe", "shellhost.exe"
        }, StringComparer.OrdinalIgnoreCase);

        readonly BlockingCollection<Action> queue = new BlockingCollection<Action>();
        readonly Settings settings;
        readonly App app;
        readonly int ownPid = Process.GetCurrentProcess().Id;
        Guid ctx = Guid.NewGuid();

        IMMDeviceEnumerator enumerator;
        readonly Dictionary<string, IAudioSessionManager2> managers = new Dictionary<string, IAudioSessionManager2>();
        string defaultId;
        IAudioEndpointVolume defaultVol;
        string defaultName;

        readonly Dictionary<int, string> pathCache = new Dictionary<int, string>();
        readonly Dictionary<string, AppInfo> appInfos = new Dictionary<string, AppInfo>(StringComparer.OrdinalIgnoreCase);
        readonly List<LogEntry> log = new List<LogEntry>();
        Target lastFocus;
        int corrections;

        public Engine(Settings s, App a) { settings = s; app = a; }

        public void Start()
        {
            var t = new Thread(Loop);
            t.IsBackground = true;
            t.Name = "Audio";
            t.SetApartmentState(ApartmentState.MTA);
            t.Start();
        }

        public void Post(Action a) { queue.Add(a); }

        public T Call<T>(Func<T> f)
        {
            T result = default(T);
            Exception error = null;
            var done = new ManualResetEventSlim(false);
            queue.Add(() =>
            {
                try { result = f(); }
                catch (Exception e) { error = e; }
                finally { done.Set(); }
            });
            if (!done.Wait(4000)) throw new TimeoutException("Audio thread is not responding");
            if (error != null) throw new Exception(error.Message, error);
            return result;
        }

        void Loop()
        {
            try { enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom(); }
            catch (Exception ex) { Program.Log("Audio enumerator: " + ex); }

            DateTime next = DateTime.MinValue;
            while (true)
            {
                Action a;
                if (queue.TryTake(out a, 120)) Run(a);
                if (DateTime.UtcNow >= next)
                {
                    next = DateTime.UtcNow.AddMilliseconds(200);
                    Run(Tick);
                }
            }
        }

        static void Run(Action a)
        {
            try { a(); }
            catch (Exception ex) { Program.Log(ex.ToString()); }
        }

        // ------------------------------------------------------------------ Tick

        void Tick()
        {
            if (enumerator == null) return;
            if (settings.KeepMaster)
            {
                var ev = DefaultVolume();
                if (ev != null)
                {
                    float v;
                    if (ev.GetMasterVolumeLevelScalar(out v) != 0) defaultVol = null;
                    else if (v < 0.995f)
                    {
                        ev.SetMasterVolumeLevelScalar(1f, ref ctx);
                        corrections++;
                    }
                }
            }
            IntPtr fg = Native.GetForegroundWindow();
            if (IsGuiWindow(fg))
            {
                // Freshly opened mixer window: start with no target until an app is clicked
                if (fg != guiHwnd) { guiHwnd = fg; lastFocus = null; }
                return;
            }
            var t = ResolveWindow(fg);
            if (t != null) lastFocus = t;
        }

        IntPtr guiHwnd;

        static bool IsGuiWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || Native.ClassName(hwnd) != "Chrome_WidgetWin_1") return false;
            string title = Native.WindowText(hwnd);
            return title.StartsWith(Program.Title, StringComparison.Ordinal) || IsLoadingTitle(title);
        }

        // While loading, the app window is briefly titled after its address, e.g. "127.0.0.1_/"
        static bool IsLoadingTitle(string title)
        {
            return title.StartsWith("127.0.0.1", StringComparison.Ordinal) || title.StartsWith("localhost", StringComparison.OrdinalIgnoreCase);
        }

        // ------------------------------------------------------------------ Keys

        public void OnKey(int vk, IntPtr hwnd, bool shortcut = false)
        {
            queue.Add(() => HandleKey(vk, hwnd, shortcut));
        }

        // Volume wheel and custom shortcuts both end up here: same step size for both
        void HandleKey(int vk, IntPtr hwnd, bool shortcut)
        {
            if (enumerator == null) return;
            var t = ResolveWindow(hwnd);
            if (t != null) lastFocus = t; else t = lastFocus;
            if (t == null)
            {
                app.ShowOsd(0, L.T("Keine App im Fokus", "No app in focus"), -1, false, L.T("Klicke zuerst ein Programm an", "Click on a program first"), hwnd, false);
                return;
            }

            var procs = Native.SnapshotProcesses();
            var all = EnumerateSessions(procs);
            var matched = Match(t, all, procs);
            var info = InfoFor(t.Path, t.Exe);
            if (matched.Count == 0)
            {
                app.ShowOsd(info.IconId, info.Name, -1, false, L.T("Spielt gerade keinen Ton ab", "Not playing any sound right now"), hwnd, false);
                return;
            }

            float cur; bool muted;
            Read(matched, out cur, out muted);
            int curPct = Pct(cur);
            string key = KeyFor(t);
            string kind = shortcut ? "shortcut" : "wheel";

            if (!shortcut)
            {
                // The app changed its own volume right before us (it gets the key through a path we cannot block)
                if (lastWheel != null && lastWheel.Key == key && (DateTime.UtcNow - lastWheel.Time).TotalSeconds < 1.5 &&
                    vk != Native.VK_VOLUME_MUTE && lastWheel.Vk == vk &&
                    (vk == Native.VK_VOLUME_UP ? curPct > lastWheel.Result : curPct < lastWheel.Result))
                    MarkOwnKeys(key, t, info.Name);

                if (HandlesKeysItself(key))
                {
                    // Leave it to the app, only show what it did
                    ShowAfterApp(matched, key, info, curPct, muted, vk, hwnd);
                    return;
                }
            }

            if (vk == Native.VK_VOLUME_MUTE)
            {
                bool nm = !muted;
                SetMute(matched, nm);
                AddLog(key, info.Name, info.IconId, "mute", curPct, curPct, nm);
                app.ShowOsd(info.IconId, info.Name, curPct, nm, null, hwnd, false);
                if (!shortcut) CheckLater(matched, key, t, info, vk, curPct, nm, hwnd);
                return;
            }

            int step = Math.Max(1, Math.Min(25, settings.Step));
            int np = vk == Native.VK_VOLUME_UP
                ? (curPct / step) * step + step
                : ((curPct + step - 1) / step) * step - step;
            np = Math.Max(0, Math.Min(100, np));
            SetVol(matched, np / 100f);
            if (vk == Native.VK_VOLUME_UP && muted) { SetMute(matched, false); muted = false; }
            AddLog(key, info.Name, info.IconId, kind, curPct, np, muted);
            app.ShowOsd(info.IconId, info.Name, np, muted, null, hwnd, false);
            if (!shortcut)
            {
                lastWheel = new WheelPress { Key = key, Vk = vk, Result = np, Time = DateTime.UtcNow };
                CheckLater(matched, key, t, info, vk, np, muted, hwnd);
            }
        }

        // ------------------------------------------------------------------ Apps that handle the volume keys themselves
        // Some players (e.g. VLC) read the volume wheel themselves, bypassing the keyboard hook.
        // If we changed the volume too, every notch would count twice. Such apps are detected
        // automatically and then left alone for the wheel; custom shortcuts still work for them.

        class WheelPress { public string Key; public int Vk; public int Result; public DateTime Time; }
        WheelPress lastWheel;

        bool HandlesKeysItself(string key)
        {
            var list = settings.OwnKeyApps;
            return list != null && list.Contains(key);
        }

        void MarkOwnKeys(string key, Target t, string name)
        {
            if (HandlesKeysItself(key)) return;
            var list = new List<string>(settings.OwnKeyApps ?? new List<string>());
            list.Add(key);
            settings.OwnKeyApps = list; // replaced, never modified in place (it is serialized on other threads)
            lastWheel = null;
            Program.Log("Handles volume keys itself: " + name + " (" + key + ")");
            app.SaveSettingsLater();
        }

        public bool ForgetOwnKeys(string key)
        {
            var list = new List<string>(settings.OwnKeyApps ?? new List<string>());
            if (!list.Remove(key)) return false;
            settings.OwnKeyApps = list;
            app.SaveSettingsLater();
            return true;
        }

        List<object> OwnKeyAppList()
        {
            var r = new List<object>();
            foreach (var k in settings.OwnKeyApps ?? new List<string>())
            {
                string name = k.StartsWith("pid:") ? k : InfoFor(k, Path.GetFileName(k)).Name;
                r.Add(new Dictionary<string, object> { { "key", k }, { "name", name } });
            }
            return r;
        }

        void Delay(int ms, Action a)
        {
            ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(ms); queue.Add(a); });
        }

        /// <summary>Shortly after our change: did the app change the same session on its own?</summary>
        void CheckLater(List<SessionRef> sessions, string key, Target t, AppInfo info, int vk, int expectedPct, bool expectedMute, IntPtr hwnd)
        {
            Delay(350, () =>
            {
                float v; bool m;
                try { Read(sessions, out v, out m); } catch { return; }
                int pct = Pct(v);
                bool foreign = vk == Native.VK_VOLUME_MUTE ? m != expectedMute
                    : vk == Native.VK_VOLUME_UP ? pct > expectedPct : pct < expectedPct;
                if (!foreign) return;
                MarkOwnKeys(key, t, info.Name);
                if (vk == Native.VK_VOLUME_MUTE)
                {
                    // both toggled -> nothing happened; apply the mute once more
                    SetMute(sessions, expectedMute);
                    m = expectedMute;
                }
                app.ShowOsd(info.IconId, info.Name, pct, m, null, hwnd, false);
            });
        }

        void ShowAfterApp(List<SessionRef> sessions, string key, AppInfo info, int beforePct, bool beforeMute, int vk, IntPtr hwnd)
        {
            Delay(200, () =>
            {
                float v; bool m;
                try { Read(sessions, out v, out m); } catch { return; }
                int pct = Pct(v);
                if (vk == Native.VK_VOLUME_MUTE) AddLog(key, info.Name, info.IconId, "mute", pct, pct, m);
                else AddLog(key, info.Name, info.IconId, "wheel", beforePct, pct, m);
                app.ShowOsd(info.IconId, info.Name, pct, m, null, hwnd, false);
            });
        }

        public void TestOsd(IntPtr hwnd)
        {
            AppInfo info = lastFocus != null ? InfoFor(lastFocus.Path, lastFocus.Exe) : null;
            app.ShowOsd(info != null ? info.IconId : 0, info != null ? info.Name : L.T("Beispiel-App", "Example app"), 65, false, null, hwnd, true);
        }

        // ------------------------------------------------------------------ User interface

        public Dictionary<string, object> State()
        {
            var d = new Dictionary<string, object>();
            var procs = Native.SnapshotProcesses();
            var all = enumerator != null ? EnumerateSessions(procs) : new List<SessionRef>();
            var groups = Group(all);

            List<SessionRef> fm = null;
            if (lastFocus != null)
            {
                fm = Match(lastFocus, all, procs);
                var info = InfoFor(lastFocus.Path, lastFocus.Exe);
                var f = new Dictionary<string, object>();
                f["name"] = info.Name;
                f["icon"] = info.IconId;
                f["hasAudio"] = fm.Count > 0;
                float v = 0; bool m = false;
                if (fm.Count > 0) Read(fm, out v, out m);
                f["volume"] = Pct(v);
                f["muted"] = m;
                f["peak"] = Peak(fm);
                f["active"] = fm.Any(s => s.State == 1);
                d["focus"] = f;
            }
            else d["focus"] = null;

            var apps = new List<object>();
            foreach (var g in groups)
            {
                float v; bool m;
                Read(g.Sessions, out v, out m);
                apps.Add(new Dictionary<string, object> {
                    { "key", g.Key }, { "name", g.Name }, { "icon", g.IconId },
                    { "volume", Pct(v) }, { "muted", m }, { "peak", Peak(g.Sessions) },
                    { "active", g.Sessions.Any(s => s.State == 1) },
                    { "focused", fm != null && g.Sessions.Any(s => fm.Contains(s)) },
                    { "system", g.IsSystem }
                });
            }
            d["apps"] = apps;
            levelGroups = groups;
            levelFocus = fm;

            var ev = DefaultVolume();
            float mv = 0; bool mm = false;
            if (ev != null) { ev.GetMasterVolumeLevelScalar(out mv); ev.GetMute(out mm); }
            d["master"] = new Dictionary<string, object> {
                { "volume", Pct(mv) }, { "muted", mm }, { "available", ev != null },
                { "device", defaultName ?? L.T("Kein Ausgabegerät", "No output device") }, { "corrections", corrections }
            };

            d["devices"] = Devices();

            d["log"] = log.Take(60).Select(l => (object)new Dictionary<string, object> {
                { "time", l.Time.ToString("HH:mm:ss") }, { "name", l.Name }, { "icon", l.IconId },
                { "kind", l.Kind }, { "from", l.From }, { "to", l.To }, { "muted", l.Muted }
            }).ToList();
            d["settings"] = settings.ToDict();
            d["hook"] = app.HookActive;
            d["lang"] = L.Code;
            d["capture"] = app.CaptureInfo();
            d["version"] = Program.Version;
            d["run"] = Program.RunId;
            d["update"] = Updater.State();
            d["ownKeyApps"] = OwnKeyAppList();
            return d;
        }

        // Sessions from the last State() call, reused for the fast level meters
        List<AppGroup> levelGroups;
        List<SessionRef> levelFocus;

        /// <summary>Only the peak levels (0 when muted) – cheap enough to ask for ~30 times per second.</summary>
        public Dictionary<string, object> Levels()
        {
            var d = new Dictionary<string, object>();
            if (levelGroups != null)
                foreach (var g in levelGroups) d[g.Key] = LiveLevel(g.Sessions);
            d["@focus"] = levelFocus != null && levelFocus.Count > 0 ? LiveLevel(levelFocus) : 0.0;
            return d;
        }

        static double LiveLevel(List<SessionRef> l)
        {
            try
            {
                float v; bool m;
                Read(l, out v, out m);
                return m ? 0.0 : Peak(l);
            }
            catch { return 0.0; }
        }

        public bool SetVolume(string key, int pct)
        {
            List<SessionRef> sessions; string logKey, name; int icon;
            if (!ResolveKey(key, out sessions, out logKey, out name, out icon)) return false;
            pct = Math.Max(0, Math.Min(100, pct));
            float v; bool m;
            Read(sessions, out v, out m);
            SetVol(sessions, pct / 100f);
            AddLog(logKey, name, icon, "ui", Pct(v), pct, m);
            return true;
        }

        public bool SetMuteByKey(string key, bool muted)
        {
            List<SessionRef> sessions; string logKey, name; int icon;
            if (!ResolveKey(key, out sessions, out logKey, out name, out icon)) return false;
            float v; bool m;
            Read(sessions, out v, out m);
            SetMute(sessions, muted);
            AddLog(logKey, name, icon, "mute", Pct(v), Pct(v), muted);
            return true;
        }

        public bool SetMaster(int pct)
        {
            if (settings.KeepMaster) return false;
            var ev = DefaultVolume();
            if (ev == null) return false;
            ev.SetMasterVolumeLevelScalar(Math.Max(0, Math.Min(100, pct)) / 100f, ref ctx);
            return true;
        }

        public bool ClearLog() { log.Clear(); return true; }

        bool ResolveKey(string key, out List<SessionRef> sessions, out string logKey, out string name, out int icon)
        {
            sessions = null; logKey = key; name = null; icon = 0;
            if (enumerator == null || string.IsNullOrEmpty(key)) return false;
            var procs = Native.SnapshotProcesses();
            var all = EnumerateSessions(procs);
            if (key == "@focus")
            {
                if (lastFocus == null) return false;
                sessions = Match(lastFocus, all, procs);
                var info = InfoFor(lastFocus.Path, lastFocus.Exe);
                name = info.Name; icon = info.IconId; logKey = KeyFor(lastFocus);
            }
            else
            {
                foreach (var g in Group(all))
                {
                    if (g.Key == key) { sessions = g.Sessions; name = g.Name; icon = g.IconId; break; }
                }
            }
            return sessions != null && sessions.Count > 0;
        }

        // ------------------------------------------------------------------ Focus

        Target ResolveWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return null;
            string cls = Native.ClassName(hwnd);
            if (ShellClasses.Contains(cls)) return null;
            uint pid;
            Native.GetWindowThreadProcessId(hwnd, out pid);
            if (pid == 0 || pid == ownPid) return null;
            string path = Native.ProcessPath((int)pid);
            string exe = path != null ? Path.GetFileName(path) : "";
            if (ShellExes.Contains(exe)) return null;
            if (IsOwnGui(hwnd, cls, exe)) return null;

            if (exe.Equals("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
            {
                // UWP/Store apps: the actual program lives in a child window
                uint child = 0;
                Native.EnumChildWindows(hwnd, (h, l) =>
                {
                    uint p;
                    Native.GetWindowThreadProcessId(h, out p);
                    if (p != pid) { child = p; return false; }
                    return true;
                }, IntPtr.Zero);
                if (child != 0)
                {
                    pid = child;
                    path = Native.ProcessPath((int)pid);
                    exe = path != null ? Path.GetFileName(path) : "";
                }
            }
            return new Target { Pid = (int)pid, Path = path, Exe = exe };
        }

        static readonly HashSet<string> BrowserExes = new HashSet<string>(new[] { "msedge.exe", "chrome.exe", "brave.exe" }, StringComparer.OrdinalIgnoreCase);

        /// <summary>Never use the mixer's own window (Edge/Chrome app window or browser tab) as the target.</summary>
        static bool IsOwnGui(IntPtr hwnd, string cls, string exe)
        {
            string title = Native.WindowText(hwnd);
            if (title.StartsWith(Program.Title, StringComparison.Ordinal)) return true;
            if (cls != "Chrome_WidgetWin_1" || !BrowserExes.Contains(exe)) return false;
            if (IsLoadingTitle(title)) return true;
            // Right after opening, don't take any browser window as the target (title may still be empty or incomplete)
            return (DateTime.UtcNow - Gui.OpenedUtc).TotalSeconds < 4;
        }

        static string KeyFor(Target t)
        {
            return t.Path != null ? t.Path.ToLowerInvariant() : "pid:" + t.Pid;
        }

        static List<SessionRef> Match(Target t, List<SessionRef> all, Dictionary<int, ProcEntry> procs)
        {
            var r = new List<SessionRef>();
            foreach (var s in all)
            {
                if (s.IsSystem) continue;
                if (s.Pid == t.Pid || (t.Path != null && s.Path != null && string.Equals(s.Path, t.Path, StringComparison.OrdinalIgnoreCase)))
                    r.Add(s);
            }
            if (r.Count > 0 || string.Equals(t.Exe, "explorer.exe", StringComparison.OrdinalIgnoreCase)) return r;
            // Child processes (e.g. a game started from a launcher, a script from a terminal)
            foreach (var s in all)
                if (!s.IsSystem && IsDescendant(s.Pid, t.Pid, procs)) r.Add(s);
            return r;
        }

        static bool IsDescendant(int pid, int ancestor, Dictionary<int, ProcEntry> procs)
        {
            for (int i = 0; i < 12; i++)
            {
                ProcEntry pe;
                if (!procs.TryGetValue(pid, out pe)) return false;
                if (pe.Parent == ancestor) return true;
                if (pe.Parent == 0 || pe.Parent == pid) return false;
                pid = pe.Parent;
            }
            return false;
        }

        // ------------------------------------------------------------------ Sessions

        List<SessionRef> EnumerateSessions(Dictionary<int, ProcEntry> procs)
        {
            var list = new List<SessionRef>();
            IMMDeviceCollection col;
            if (enumerator.EnumAudioEndpoints(0 /*eRender*/, 1 /*ACTIVE*/, out col) != 0 || col == null) return list;
            int n;
            col.GetCount(out n);
            for (int i = 0; i < n; i++)
            {
                IMMDevice dev;
                if (col.Item(i, out dev) != 0 || dev == null) continue;
                string id;
                dev.GetId(out id);
                IAudioSessionManager2 mgr;
                if (!managers.TryGetValue(id, out mgr))
                {
                    object o;
                    Guid iid = typeof(IAudioSessionManager2).GUID;
                    if (dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out o) != 0) continue;
                    mgr = (IAudioSessionManager2)o;
                    managers[id] = mgr;
                }
                IAudioSessionEnumerator se;
                if (mgr.GetSessionEnumerator(out se) != 0 || se == null) { managers.Remove(id); continue; }
                int c;
                se.GetCount(out c);
                for (int j = 0; j < c; j++)
                {
                    IAudioSessionControl2 s;
                    if (se.GetSession(j, out s) != 0 || s == null) continue;
                    int state;
                    s.GetState(out state);
                    if (state == 2) continue; // expired
                    int pid;
                    s.GetProcessId(out pid);
                    bool sys = s.IsSystemSoundsSession() == 0;
                    ProcEntry pe;
                    bool alive = procs.TryGetValue(pid, out pe);
                    if (!sys && !alive) continue;
                    var vol = s as ISimpleAudioVolume;
                    if (vol == null) continue;
                    string dn;
                    s.GetDisplayName(out dn);
                    var r = new SessionRef { Ctl = s, Vol = vol, Pid = pid, IsSystem = sys, State = state, DisplayName = dn };
                    if (!sys && pe != null)
                    {
                        r.Exe = pe.Exe;
                        r.Path = PathFor(pid, pe.Exe);
                    }
                    list.Add(r);
                }
            }
            return list;
        }

        string PathFor(int pid, string exe)
        {
            string cached;
            if (pathCache.TryGetValue(pid, out cached) && cached != null &&
                string.Equals(Path.GetFileName(cached), exe, StringComparison.OrdinalIgnoreCase))
                return cached;
            string p = Native.ProcessPath(pid);
            pathCache[pid] = p;
            if (pathCache.Count > 2000) pathCache.Clear();
            return p;
        }

        List<AppGroup> Group(List<SessionRef> all)
        {
            var map = new Dictionary<string, AppGroup>();
            var order = new List<AppGroup>();
            foreach (var s in all)
            {
                string key = s.IsSystem ? "system" : (s.Path != null ? s.Path.ToLowerInvariant() : "pid:" + s.Pid);
                AppGroup g;
                if (!map.TryGetValue(key, out g))
                {
                    g = new AppGroup { Key = key, IsSystem = s.IsSystem };
                    if (s.IsSystem) { g.Name = L.T("Systemsounds", "System sounds"); g.IconId = 0; }
                    else
                    {
                        var info = InfoFor(s.Path, s.Exe);
                        g.Name = info.Name;
                        g.IconId = info.IconId;
                        if (s.Path == null && !string.IsNullOrEmpty(s.DisplayName) && !s.DisplayName.StartsWith("@"))
                            g.Name = s.DisplayName;
                    }
                    map[key] = g;
                    order.Add(g);
                }
                g.Sessions.Add(s);
            }
            return order.OrderBy(g => g.IsSystem ? 1 : 0).ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        static SessionRef Rep(List<SessionRef> l)
        {
            foreach (var s in l) if (s.State == 1) return s;
            return l[0];
        }

        static void Read(List<SessionRef> l, out float v, out bool m)
        {
            v = 0; m = false;
            if (l.Count == 0) return;
            var r = Rep(l);
            r.Vol.GetMasterVolume(out v);
            r.Vol.GetMute(out m);
        }

        void SetVol(List<SessionRef> l, float v)
        {
            foreach (var s in l) s.Vol.SetMasterVolume(v, ref ctx);
        }

        void SetMute(List<SessionRef> l, bool m)
        {
            foreach (var s in l) s.Vol.SetMute(m, ref ctx);
        }

        static double Peak(List<SessionRef> l)
        {
            float max = 0;
            if (l == null) return 0;
            foreach (var s in l)
            {
                var meter = s.Ctl as IAudioMeterInformation;
                float p;
                if (meter != null && meter.GetPeakValue(out p) == 0 && p > max) max = p;
            }
            return Math.Round(max, 3);
        }

        static int Pct(float v) { return (int)Math.Round(v * 100); }

        // ------------------------------------------------------------------ Device

        IAudioEndpointVolume DefaultVolume()
        {
            if (enumerator == null) return null;
            IMMDevice dev;
            if (enumerator.GetDefaultAudioEndpoint(0 /*eRender*/, 1 /*eMultimedia*/, out dev) != 0 || dev == null)
            {
                defaultVol = null; defaultId = null; defaultName = null;
                return null;
            }
            string id;
            dev.GetId(out id);
            if (defaultVol == null || id != defaultId)
            {
                object o;
                Guid iid = typeof(IAudioEndpointVolume).GUID;
                if (dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out o) != 0) return null;
                defaultVol = (IAudioEndpointVolume)o;
                defaultId = id;
                defaultName = FriendlyName(dev);
            }
            return defaultVol;
        }

        static string FriendlyName(IMMDevice dev)
        {
            try
            {
                IPropertyStore ps;
                if (dev.OpenPropertyStore(0, out ps) != 0 || ps == null) return null;
                var key = new PROPERTYKEY { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };
                PROPVARIANT pv;
                if (ps.GetValue(ref key, out pv) != 0) return null;
                string s = pv.vt == 31 ? Marshal.PtrToStringUni(pv.pointer) : null;
                CoreAudioNative.PropVariantClear(ref pv);
                return s;
            }
            catch { return null; }
        }

        /// <summary>Device form factor: speaker | headphones | display | other</summary>
        static string FormFactor(IMMDevice dev)
        {
            try
            {
                IPropertyStore ps;
                if (dev.OpenPropertyStore(0, out ps) != 0 || ps == null) return "other";
                var key = new PROPERTYKEY { fmtid = new Guid("1da5d803-d492-4edd-8c23-e0c0ffee7f0e"), pid = 0 };
                PROPVARIANT pv;
                if (ps.GetValue(ref key, out pv) != 0) return "other";
                int f = pv.vt == 19 ? (int)(pv.pointer.ToInt64() & 0xFFFFFFFF) : -1;
                CoreAudioNative.PropVariantClear(ref pv);
                switch (f)
                {
                    case 1: return "speaker";
                    case 3: case 5: case 6: return "headphones";
                    case 9: return "display";
                    default: return "other";
                }
            }
            catch { return "other"; }
        }

        class DeviceInfo { public string Name; public string Kind; }
        readonly Dictionary<string, DeviceInfo> deviceInfos = new Dictionary<string, DeviceInfo>();

        List<object> Devices()
        {
            var list = new List<object>();
            if (enumerator == null) return list;
            DefaultVolume(); // refreshes defaultId
            IMMDeviceCollection col;
            if (enumerator.EnumAudioEndpoints(0 /*eRender*/, 1 /*ACTIVE*/, out col) != 0 || col == null) return list;
            int n;
            col.GetCount(out n);
            for (int i = 0; i < n; i++)
            {
                IMMDevice dev;
                if (col.Item(i, out dev) != 0 || dev == null) continue;
                string id;
                if (dev.GetId(out id) != 0 || id == null) continue;
                DeviceInfo di;
                if (!deviceInfos.TryGetValue(id, out di))
                {
                    di = new DeviceInfo { Name = FriendlyName(dev) ?? L.T("Unbekanntes Gerät", "Unknown device"), Kind = FormFactor(dev) };
                    deviceInfos[id] = di;
                }
                list.Add(new Dictionary<string, object> { { "id", id }, { "name", di.Name }, { "kind", di.Kind }, { "default", id == defaultId } });
            }
            return list.OrderBy(o => (string)((Dictionary<string, object>)o)["name"], StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        public bool SetOutput(string id)
        {
            if (enumerator == null || string.IsNullOrEmpty(id)) return false;
            IMMDevice dev;
            if (enumerator.GetDevice(id, out dev) != 0 || dev == null) return false;
            int st;
            if (dev.GetState(out st) != 0 || st != 1) return false;
            var pc = (IPolicyConfig)new PolicyConfigCom();
            try
            {
                // eConsole + eMultimedia, just like "Set as default device"
                if (pc.SetDefaultEndpoint(id, 0) != 0) return false;
                pc.SetDefaultEndpoint(id, 1);
            }
            finally { Marshal.ReleaseComObject(pc); }
            defaultVol = null;
            Tick(); // set the new device to 100 % right away (if enabled)
            return true;
        }

        // ------------------------------------------------------------------ App info

        AppInfo InfoFor(string path, string exe)
        {
            string k = path ?? ("exe:" + (exe ?? "?"));
            AppInfo info;
            if (appInfos.TryGetValue(k, out info)) return info;
            info = new AppInfo();
            string name = null;
            if (path != null)
            {
                try
                {
                    var fvi = FileVersionInfo.GetVersionInfo(path);
                    name = Clean(fvi.FileDescription);
                    if (string.IsNullOrEmpty(name)) name = Clean(fvi.ProductName);
                }
                catch { }
            }
            if (string.IsNullOrEmpty(name))
            {
                name = !string.IsNullOrEmpty(exe) ? Path.GetFileNameWithoutExtension(exe) : L.T("Unbekannte App", "Unknown app");
                if (name.Length > 0) name = char.ToUpper(name[0]) + name.Substring(1);
            }
            info.Name = name;
            info.IconId = path != null ? Icons.FromFile(path) : 0;
            appInfos[k] = info;
            return info;
        }

        static string Clean(string s)
        {
            if (s == null) return null;
            s = s.Trim();
            return s.Length > 60 ? s.Substring(0, 60) : s;
        }

        void AddLog(string key, string name, int icon, string kind, int from, int to, bool muted)
        {
            var now = DateTime.Now;
            if (log.Count > 0)
            {
                var l = log[0];
                if (l.Key == key && l.Kind == kind && kind != "mute" && (now - l.Time).TotalSeconds < 4)
                {
                    l.To = to; l.Time = now; l.Muted = muted;
                    return;
                }
            }
            log.Insert(0, new LogEntry { Time = now, Key = key, Name = name, IconId = icon, Kind = kind, From = from, To = to, Muted = muted });
            if (log.Count > 80) log.RemoveAt(log.Count - 1);
        }
    }

    /// <summary>Icon store (PNG bytes), thread-safe.</summary>
    static class Icons
    {
        static readonly object sync = new object();
        static readonly List<byte[]> store = new List<byte[]> { null };

        public static byte[] Get(int id)
        {
            lock (sync) return id > 0 && id < store.Count ? store[id] : null;
        }

        public static int FromFile(string path)
        {
            Bitmap bmp = null;
            try
            {
                IntPtr large, small;
                if (Native.SHDefExtractIcon(path, 0, 0, out large, out small, (uint)(64 | (16 << 16))) == 0 && large != IntPtr.Zero)
                {
                    using (var ic = Icon.FromHandle(large)) bmp = ic.ToBitmap();
                    Native.DestroyIcon(large);
                    if (small != IntPtr.Zero) Native.DestroyIcon(small);
                }
            }
            catch { bmp = null; }
            if (bmp == null)
            {
                try
                {
                    using (var ic = Icon.ExtractAssociatedIcon(path))
                        if (ic != null) bmp = ic.ToBitmap();
                }
                catch { }
            }
            if (bmp == null) return 0;
            using (bmp)
            using (var ms = new MemoryStream())
            {
                bmp.Save(ms, ImageFormat.Png);
                lock (sync)
                {
                    store.Add(ms.ToArray());
                    return store.Count - 1;
                }
            }
        }
    }
}
