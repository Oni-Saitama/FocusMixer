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
        readonly Host app;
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

        public Engine(Settings s, Host a) { settings = s; app = a; }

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

        /// <summary>Runs f on the audio thread without blocking the caller (the window's UI thread).</summary>
        public System.Threading.Tasks.Task<T> CallAsync<T>(Func<T> f)
        {
            var tcs = new System.Threading.Tasks.TaskCompletionSource<T>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
            queue.Add(() =>
            {
                try { tcs.SetResult(f()); }
                catch (Exception e) { tcs.SetException(e); }
            });
            return tcs.Task;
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
            if (saveSettings) { saveSettings = false; settings.Save(); }
            if (enumerator == null) return;
            if (settings.KeepMaster)
            {
                var ev = DefaultVolume();
                if (ev != null)
                {
                    float v, want = settings.MasterLevel / 100f;
                    // devices with coarse volume steps never read back exactly what was set: accept what they made of it
                    bool settled = heldWant == want && heldDevice == defaultId;
                    if (ev.GetMasterVolumeLevelScalar(out v) != 0) defaultVol = null;
                    else if (Math.Abs(v - want) > 0.005f && !(settled && Math.Abs(v - heldGot) <= 0.005f))
                    {
                        ev.SetMasterVolumeLevelScalar(want, ref ctx);
                        heldWant = want; heldDevice = defaultId;
                        if (ev.GetMasterVolumeLevelScalar(out heldGot) != 0) heldGot = want;
                        corrections++;
                    }
                }
            }
            if (settings.LockedApps.Count > 0 && DateTime.UtcNow >= nextLockCheck)
            {
                nextLockCheck = DateTime.UtcNow.AddSeconds(1); // looking up all apps costs too much for every tick
                KeepLocked();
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
        float heldWant = -1, heldGot;   // last held Windows volume: what was set and what the device reported back
        string heldDevice;
        bool saveSettings;
        DateTime nextLockCheck;

        /// <summary>The window was hidden: the next time it opens counts as freshly opened.</summary>
        public void GuiClosed() { guiHwnd = IntPtr.Zero; }

        /// <summary>The mixer window (or its tray menu) is in front: it must never become the target.</summary>
        bool IsGuiWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            uint pid;
            Native.GetWindowThreadProcessId(hwnd, out pid);
            return pid == ownPid;
        }

        // ------------------------------------------------------------------ Keys

        /// <summary>others = Ctrl is held: change every app except the one in the foreground.</summary>
        public void OnKey(int vk, IntPtr hwnd, bool shortcut = false, bool others = false)
        {
            queue.Add(() => HandleKey(vk, hwnd, shortcut, others));
        }

        // Volume wheel and custom shortcuts both end up here: same step size for both
        void HandleKey(int vk, IntPtr hwnd, bool shortcut, bool others)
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
            int step = Math.Max(1, Math.Min(25, settings.Step));
            string kind = shortcut ? "shortcut" : "wheel";
            if (others)
            {
                StepOthers(all.Except(matched).Where(s => !Locked(s)), vk == Native.VK_VOLUME_UP ? step : -step, kind, hwnd);
                return;
            }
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

            if (vk == Native.VK_VOLUME_MUTE)
            {
                bool nm = !muted;
                SetMute(matched, nm);
                AddLog(key, info.Name, info.IconId, "mute", curPct, curPct, nm);
                app.ShowOsd(info.IconId, info.Name, curPct, nm, null, hwnd, false);
                return;
            }

            if (matched.RemoveAll(Locked) > 0)
            {
                if (matched.Count == 0)
                {
                    app.ShowOsd(info.IconId, info.Name, curPct, muted, L.T("Lautstärke ist festgesetzt", "Volume is locked"), hwnd, false);
                    return;
                }
                Read(matched, out cur, out muted);
                curPct = Pct(cur);
            }

            int np = vk == Native.VK_VOLUME_UP
                ? (curPct / step) * step + step
                : ((curPct + step - 1) / step) * step - step;
            np = Math.Max(0, Math.Min(100, np));
            SetVol(matched, np / 100f);
            if (muted && settings.UnmuteOnChange) { SetMute(matched, false); muted = false; }
            AddLog(key, info.Name, info.IconId, kind, curPct, np, muted);
            app.ShowOsd(info.IconId, info.Name, np, muted, null, hwnd, false);
            KeepValue((matched, np / 100f));
        }

        /// <summary>One app on one device under the common "all other apps" control: its volume is Full × Level.</summary>
        class Fader { public float Full, Level = 1; public float Vol { get { return Full * Level; } } }

        readonly Dictionary<string, Fader> faders = new Dictionary<string, Fader>();
        long fadersMoved;

        static int Clamp(int pct) { return Math.Max(0, Math.Min(100, pct)); }

        // All other apps move in proportion, so they keep their balance and reach 0 and their old volume together
        void StepOthers(IEnumerable<SessionRef> sessions, int step, string kind, IntPtr hwnd)
        {
            string name = L.T("Alle anderen Apps", "All other apps");
            // per device: an app can have a different volume on each output device
            var groups = sessions.GroupBy(s => { string id; return s.Ctl.GetSessionIdentifier(out id) == 0 ? id : "pid:" + s.Pid; })
                .Select(g => (g.Key, Sessions: g.ToList())).ToList();
            if (groups.Count == 0)
            {
                app.ShowOsd(0, name, -1, false, L.T("Spielt gerade keinen Ton ab", "Not playing any sound right now"), hwnd, false);
                return;
            }
            // while turning, don't trust what is read: some players write their volume back slightly changed (see KeepValue)
            bool turning = Environment.TickCount64 - fadersMoved < 1000;
            var all = groups.Select(g =>
            {
                float v; bool m;
                Read(g.Sessions, out v, out m);
                Fader f;
                if (!faders.TryGetValue(g.Key, out f) || (!turning && Math.Abs(v - f.Vol) > 0.006f)) faders[g.Key] = f = new Fader { Full = v };
                return f;
            }).ToList();
            int from = Pct(all.Max(f => f.Vol));
            if (step > 0 && all.All(f => f.Level >= 1))
            {
                // every app is back at its own volume: raise them together until the loudest reaches 100 %
                float top = all.Max(f => f.Full), next = Math.Min(1, top + step / 100f);
                foreach (var f in all) f.Full = top > 0 ? f.Full * (next / top) : next;
            }
            else foreach (var f in all) f.Level = Clamp(Pct(f.Level) + step) / 100f;

            for (int i = 0; i < all.Count; i++) SetVol(groups[i].Sessions, all[i].Vol);
            fadersMoved = Environment.TickCount64;
            int to = Pct(all.Max(f => f.Vol));
            if (to != from) AddLog("@others", name, 0, kind, from, to, false);
            KeepValue(groups.Select((g, i) => (g.Sessions, all[i].Vol)).ToArray());
            app.ShowOsd(0, name, to, false, null, hwnd, false);
        }

        /// <summary>
        /// Some players (e.g. VLC) mirror their session volume into their own volume control and
        /// write it back slightly changed. Re-apply our value once, so only Focus Mixer decides.
        /// </summary>
        int keepGen;

        void KeepValue(params (List<SessionRef> Sessions, float Vol)[] values)
        {
            int gen = Interlocked.Increment(ref keepGen);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(300);
                queue.Add(() =>
                {
                    // a newer change came in meanwhile: re-applying this older value would make the volume jump back
                    if (gen != Volatile.Read(ref keepGen)) return;
                    foreach (var x in values)
                    {
                        float v; bool m;
                        try { Read(x.Sessions, out v, out m); } catch { continue; }
                        if (Pct(v) != Pct(x.Vol)) SetVol(x.Sessions, x.Vol);
                    }
                });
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
            bool guiInFront = IsGuiWindow(Native.GetForegroundWindow());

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
                f["locked"] = fm.Count > 0 && fm.All(Locked);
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
                    { "focused", fm != null && !guiInFront && g.Sessions.Any(s => fm.Contains(s)) },
                    { "locked", settings.LockedApps.ContainsKey(g.Key) },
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
            if (Demo.On) Demo.Apply(d);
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
            d["@v"] = changes; // the UI reloads the full state as soon as this moves
            if (Demo.On) Demo.Levels(d);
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
            Interlocked.Increment(ref keepGen); // a pending re-apply from the wheel must not undo this
            SetVol(sessions, pct / 100f);
            SetLocks(sessions.Where(Locked), g => pct); // a locked app stays locked, at the new value
            AddLog(logKey, name, icon, "ui", Pct(v), pct, m);
            return true;
        }

        // ---- apps with a locked volume: only the sliders in the window still change it

        bool Locked(SessionRef s) { return settings.LockedApps.ContainsKey(KeyFor(s)); }

        /// <summary>Locks the app at its current volume, or unlocks it.</summary>
        public bool SetLockByKey(string key, bool locked)
        {
            List<SessionRef> sessions; string logKey, name; int icon;
            if (!ResolveKey(key, out sessions, out logKey, out name, out icon)) return false;
            Interlocked.Increment(ref keepGen);
            SetLocks(sessions, g => { float v; bool m; Read(g, out v, out m); return locked ? Pct(v) : (int?)null; });
            return true;
        }

        void SetLocks(IEnumerable<SessionRef> sessions, Func<List<SessionRef>, int?> value)
        {
            var locks = new Dictionary<string, int>(settings.LockedApps);
            // a process without a known path has no key that would still fit after a restart
            foreach (var g in sessions.Where(s => s.IsSystem || s.Path != null).GroupBy(KeyFor))
            {
                int? pct = value(g.ToList());
                if (pct != null) locks[g.Key] = pct.Value; else locks.Remove(g.Key);
                saveSettings = true;
            }
            settings.LockedApps = locks;
            nextLockCheck = DateTime.MinValue;
            Interlocked.Increment(ref changes);
        }

        void KeepLocked()
        {
            foreach (var s in EnumerateSessions(Native.SnapshotProcesses()))
            {
                int pct; float v;
                if (!settings.LockedApps.TryGetValue(KeyFor(s), out pct)) continue;
                if (s.Vol.GetMasterVolume(out v) == 0 && Pct(v) != pct) SetVol(new List<SessionRef> { s }, pct / 100f);
            }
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

        /// <summary>Sets the Windows volume; while it is held, this is also the new value to hold.</summary>
        public bool SetMaster(int pct)
        {
            var ev = DefaultVolume();
            if (ev == null) return false;
            pct = Clamp(pct);
            if (settings.KeepMaster) { settings.MasterLevel = pct; saveSettings = true; }
            ev.SetMasterVolumeLevelScalar(pct / 100f, ref ctx);
            return true;
        }

        /// <summary>Holds the Windows volume where it is right now, so switching this on never makes it jump.</summary>
        public void SetKeepMaster(bool on)
        {
            queue.Add(() =>
            {
                float v;
                var ev = DefaultVolume();
                if (on && !settings.KeepMaster && ev != null && ev.GetMasterVolumeLevelScalar(out v) == 0) settings.MasterLevel = Pct(v);
                settings.KeepMaster = on;
                saveSettings = true;
            });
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

        static string KeyFor(Target t)
        {
            return t.Path != null ? t.Path.ToLowerInvariant() : "pid:" + t.Pid;
        }

        static string KeyFor(SessionRef s)
        {
            return s.IsSystem ? "system" : s.Path != null ? s.Path.ToLowerInvariant() : "pid:" + s.Pid;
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
                string key = KeyFor(s);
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

        int changes;

        void SetVol(List<SessionRef> l, float v)
        {
            foreach (var s in l) s.Vol.SetMasterVolume(v, ref ctx);
            Interlocked.Increment(ref changes);
        }

        void SetMute(List<SessionRef> l, bool m)
        {
            foreach (var s in l) s.Vol.SetMute(m, ref ctx);
            Interlocked.Increment(ref changes);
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
                list.Add(new Dictionary<string, object> { { "id", id }, { "name", di.Name }, { "kind", di.Kind }, { "default", id == defaultId }, { "cycle", settings.Cycles(id) } });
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
            Tick(); // set the new device to the held volume right away (if enabled)
            return true;
        }

        /// <summary>Shortcut: switch to the next active output device chosen in the settings (alphabetical, like the list in the window).</summary>
        public void NextOutput(IntPtr hwnd)
        {
            queue.Add(() =>
            {
                var devs = Devices().Cast<Dictionary<string, object>>().Where(d => (bool)d["cycle"]).ToList();
                if (devs.Count == 0)
                {
                    app.ShowOsd(0, L.T("Kein Ausgabegerät", "No output device"), -1, false, null, hwnd, false);
                    return;
                }
                var next = devs[(devs.FindIndex(d => (bool)d["default"]) + 1) % devs.Count];
                if (!SetOutput((string)next["id"])) return;
                Interlocked.Increment(ref changes); // the window shows the new device right away
                app.ShowOsd(0, (string)next["name"], -1, false, L.T("Ausgabegerät", "Output device"), hwnd, false);
            });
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

        public static int Add(byte[] png)
        {
            lock (sync) { store.Add(png); return store.Count - 1; }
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
