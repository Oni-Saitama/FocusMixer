using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Text.Json;

namespace FocusMixer
{
    /// <summary>
    /// Checks GitHub for a newer release and can replace the running exe with it.
    /// The only request is an anonymous GET to the public GitHub API; nothing about the user is sent.
    /// </summary>
    static class Updater
    {
        static readonly object sync = new object();
        static string status = "idle";   // idle | checking | uptodate | available | downloading | error
        static string error;             // network | noaccess | invalid
        static int progress;
        static string latest, notes, pageUrl, assetUrl;
        static long assetSize;
        static DateTime checkedUtc = DateTime.MinValue;

        /// <summary>Raised (on a worker thread) when a newer version was found.</summary>
        public static event Action<string> Found;

        static string ExePath { get { return Environment.ProcessPath; } }
        static string OldPath { get { return Path.Combine(Path.GetDirectoryName(ExePath), Path.GetFileNameWithoutExtension(ExePath) + ".old.exe"); } }
        static string NewPath { get { return Path.Combine(Path.GetDirectoryName(ExePath), Path.GetFileNameWithoutExtension(ExePath) + ".update.exe"); } }
        public static string ReleasesUrl { get { return "https://github.com/" + Program.Repo + "/releases"; } }

        public static Dictionary<string, object> State()
        {
            lock (sync)
            {
                return new Dictionary<string, object> {
                    { "status", status }, { "error", error }, { "progress", progress },
                    { "current", Program.Version }, { "latest", latest }, { "notes", notes },
                    { "url", pageUrl ?? ReleasesUrl }, { "canInstall", assetUrl != null },
                    { "checked", checkedUtc == DateTime.MinValue ? null : checkedUtc.ToLocalTime().ToString("HH:mm") }
                };
            }
        }

        public static void CheckAsync(int delayMs)
        {
            lock (sync)
            {
                if (status == "checking" || status == "downloading") return;
                status = "checking"; error = null;
            }
            var t = new Thread(() =>
            {
                if (delayMs > 0) Thread.Sleep(delayMs);
                Check();
            });
            t.IsBackground = true;
            t.Start();
        }

        static HttpWebRequest Request(string url)
        {
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "FocusMixer-Updater/" + Program.Version;
            req.Timeout = 20000;
            req.ReadWriteTimeout = 30000;
            return req;
        }

        static string Str(JsonElement e, string name)
        {
            JsonElement v;
            return e.TryGetProperty(name, out v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        }

        static void Check()
        {
            try
            {
                var req = Request("https://api.github.com/repos/" + Program.Repo + "/releases/latest");
                req.Accept = "application/vnd.github+json";
                string json;
                try
                {
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var r = new StreamReader(resp.GetResponseStream()))
                        json = r.ReadToEnd();
                }
                catch (WebException wex)
                {
                    var hr = wex.Response as HttpWebResponse;
                    if (hr != null && hr.StatusCode == HttpStatusCode.NotFound)
                    {
                        // no release published yet
                        lock (sync) { status = "uptodate"; checkedUtc = DateTime.UtcNow; }
                        return;
                    }
                    throw;
                }

                var d = JsonDocument.Parse(json).RootElement;
                string tag = Str(d, "tag_name");
                Version remote, local;
                if (tag == null || !Version.TryParse(tag.TrimStart('v', 'V'), out remote) || !Version.TryParse(Program.Version, out local))
                    throw new FormatException("Unexpected release data");

                string asset = null; long size = 0;
                JsonElement assets;
                if (d.TryGetProperty("assets", out assets) && assets.ValueKind == JsonValueKind.Array)
                {
                    foreach (var o in assets.EnumerateArray())
                    {
                        string name = Str(o, "name") ?? "";
                        if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                        string url = Str(o, "browser_download_url");
                        if (url == null || !url.StartsWith("https://github.com/" + Program.Repo + "/", StringComparison.OrdinalIgnoreCase)) continue;
                        JsonElement sz;
                        asset = url; size = o.TryGetProperty("size", out sz) && sz.ValueKind == JsonValueKind.Number ? sz.GetInt64() : 0;
                        if (name.Equals("FocusMixer.exe", StringComparison.OrdinalIgnoreCase)) break;
                    }
                }

                string page = Str(d, "html_url");
                if (page == null || !page.StartsWith("https://github.com/" + Program.Repo + "/", StringComparison.OrdinalIgnoreCase)) page = ReleasesUrl;
                string body = Str(d, "body");
                if (body != null && body.Length > 4000) body = body.Substring(0, 4000) + " …";

                bool newer = remote.CompareTo(local) > 0;
                lock (sync)
                {
                    checkedUtc = DateTime.UtcNow;
                    latest = remote.ToString(3);
                    notes = body;
                    pageUrl = page;
                    assetUrl = asset; assetSize = size;
                    status = newer ? "available" : "uptodate";
                }
                if (newer && Found != null) Found(latest);
            }
            catch (Exception ex)
            {
                Program.Log("Update check: " + ex.Message);
                lock (sync) { status = "error"; error = "network"; checkedUtc = DateTime.UtcNow; }
            }
        }

        /// <summary>Downloads the new exe, swaps it in and starts it. onReady runs when the old instance should quit.</summary>
        public static void InstallAsync(Action onReady)
        {
            string url;
            lock (sync)
            {
                if (status != "available" && !(status == "error" && latest != null)) return;
                if (assetUrl == null) return;
                url = assetUrl;
                status = "downloading"; error = null; progress = 0;
            }
            var t = new Thread(() =>
            {
                try
                {
                    Download(url);
                    Swap();
                    // ShellExecute: the new process must not inherit our handles,
                    // otherwise it would keep our listening socket and the port stays blocked
                    Process.Start(new ProcessStartInfo(ExePath, "--updated --tray") { UseShellExecute = true });
                    onReady();
                }
                catch (UnauthorizedAccessException ex) { Fail("noaccess", ex); }
                catch (IOException ex) { Fail(ex is FileNotFoundException ? "invalid" : "noaccess", ex); }
                catch (InvalidDataException ex) { Fail("invalid", ex); }
                catch (Exception ex) { Fail("network", ex); }
            });
            t.IsBackground = true;
            t.Start();
        }

        static void Fail(string code, Exception ex)
        {
            Program.Log("Update install: " + ex.Message);
            try { if (File.Exists(NewPath)) File.Delete(NewPath); } catch { }
            lock (sync) { status = "error"; error = code; }
        }

        static void Download(string url)
        {
            // Write next to the exe: fails early if the folder is not writable
            using (var fs = new FileStream(NewPath, FileMode.Create, FileAccess.Write))
            {
                var req = Request(url);
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var s = resp.GetResponseStream())
                {
                    long total = resp.ContentLength > 0 ? resp.ContentLength : assetSize;
                    var buf = new byte[81920];
                    long done = 0; int n;
                    while ((n = s.Read(buf, 0, buf.Length)) > 0)
                    {
                        fs.Write(buf, 0, n);
                        done += n;
                        if (total > 0) lock (sync) progress = (int)Math.Min(99, done * 100 / total);
                    }
                }
            }
            var info = new FileInfo(NewPath);
            if (info.Length < 50 * 1024 || (assetSize > 0 && info.Length != assetSize)) throw new InvalidDataException("Download incomplete");
            using (var fs = File.OpenRead(NewPath))
            {
                if (fs.ReadByte() != 'M' || fs.ReadByte() != 'Z') throw new InvalidDataException("Not a Windows program");
            }
            lock (sync) progress = 100;
        }

        static void Swap()
        {
            // A running exe cannot be overwritten, but it can be renamed
            if (File.Exists(OldPath)) File.Delete(OldPath);
            File.Move(ExePath, OldPath);
            try { File.Move(NewPath, ExePath); }
            catch
            {
                File.Move(OldPath, ExePath); // roll back
                throw;
            }
        }

        /// <summary>Removes the previous exe after an update (it may still be exiting).</summary>
        public static void CleanUp()
        {
            var t = new Thread(() =>
            {
                for (int i = 0; i < 20; i++)
                {
                    try
                    {
                        if (File.Exists(OldPath)) File.Delete(OldPath);
                        if (File.Exists(NewPath)) File.Delete(NewPath);
                        return;
                    }
                    catch { Thread.Sleep(500); }
                }
            });
            t.IsBackground = true;
            t.Start();
        }
    }
}
