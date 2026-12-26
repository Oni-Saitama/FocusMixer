//! Checks GitHub for a newer release, downloads its setup and starts it. The only request is an anonymous GET to the
//! public GitHub API; nothing about the user is sent.
use crate::{REPO, VERSION, host, util};
use serde::Deserialize;
use std::io::Write;
use std::path::PathBuf;
use std::sync::Mutex;
use std::time::Duration;
use windows::Win32::Networking::WinHttp::*;
use windows::core::{HSTRING, PCWSTR, w};

#[derive(Clone, Copy, PartialEq, Default, Debug)]
pub enum Status {
    #[default]
    Idle,
    Checking,
    UpToDate,
    Available,
    Downloading,
    Restarting,
    SearchFailed,
    /// Download or installation failed; the text says why.
    Failed(&'static str),
}

#[derive(Clone, Default)]
pub struct Update {
    pub status: Status,
    pub progress: i32,
    pub latest: Option<String>,
    pub notes: String,
    pub page: String,
    pub asset: Option<(String, u64)>, // url, size
}

static STATE: Mutex<Option<Update>> = Mutex::new(None);

pub fn state() -> Update {
    STATE.lock().unwrap().clone().unwrap_or_default()
}

pub fn set(f: impl FnOnce(&mut Update)) {
    f(STATE.lock().unwrap().get_or_insert_default());
}

pub fn releases_url() -> String {
    format!("https://github.com/{REPO}/releases")
}

fn setup_path() -> PathBuf {
    std::env::temp_dir().join("FocusMixer-Setup.exe")
}

#[derive(Deserialize)]
struct Release {
    tag_name: String,
    #[serde(default)]
    html_url: String,
    body: Option<String>,
    #[serde(default)]
    assets: Vec<Asset>,
}

#[derive(Deserialize)]
struct Asset {
    name: String,
    browser_download_url: String,
    #[serde(default)]
    size: u64,
}

fn version(s: &str) -> Option<[u32; 3]> {
    let mut p = s.trim_start_matches(['v', 'V']).split('.').map(|n| n.parse().ok());
    let v = [p.next()??, p.next()??, p.next().unwrap_or(Some(0))?];
    p.next().is_none().then_some(v)
}

/// What the answer of GitHub means for this version.
fn evaluate(json: &str) -> Result<Update, String> {
    let r: Release = serde_json::from_str(json).map_err(|e| e.to_string())?;
    let remote = version(&r.tag_name).ok_or("unexpected release tag")?;
    // only ever this project's own files and pages
    let ours = |url: &str| url.starts_with(&format!("https://github.com/{REPO}/"));
    let mut exes = r.assets.into_iter().filter(|a| a.name.to_lowercase().ends_with(".exe") && ours(&a.browser_download_url));
    let asset = exes.find(|a| a.name.eq_ignore_ascii_case("FocusMixer-Setup.exe"));
    Ok(Update {
        status: if Some(remote) > version(VERSION) { Status::Available } else { Status::UpToDate },
        progress: 0,
        latest: Some(remote.map(|n| n.to_string()).join(".")),
        notes: plain_notes(&r.body.unwrap_or_default().chars().take(4000).collect::<String>()),
        page: if ours(&r.html_url) { r.html_url } else { releases_url() },
        asset: asset.map(|a| (a.browser_download_url, a.size)),
    })
}

/// Release notes as plain text: headings, bullets, no Markdown marks.
fn plain_notes(md: &str) -> String {
    let line = |l: &str| {
        let mut l = l.replace("**", "").replace('`', "");
        // [text](url) -> text
        while let Some(mid) = l.find("](") {
            let (Some(open), Some(close)) = (l[..mid].rfind('['), l[mid..].find(')')) else { break };
            l = format!("{}{}{}", &l[..open], &l[open + 1..mid], &l[mid + close + 1..]);
        }
        let t = l.trim_start();
        if t.starts_with('#') {
            t.trim_start_matches('#').trim_start().to_string()
        } else if let Some(item) = t.strip_prefix("- ").or(t.strip_prefix("* ")) {
            format!("• {item}")
        } else {
            l
        }
    };
    md.replace('\r', "").split('\n').map(line).collect::<Vec<_>>().join("\n").trim().to_string()
}

pub fn check(delay: Duration) {
    let mut busy = false;
    set(|u| {
        busy = matches!(u.status, Status::Checking | Status::Downloading | Status::Restarting);
        if !busy {
            u.status = Status::Checking;
        }
    });
    if busy {
        return;
    }
    std::thread::spawn(move || {
        std::thread::sleep(delay);
        let mut json = vec![];
        let r = get(&format!("https://api.github.com/repos/{REPO}/releases/latest"), |part, _| json.extend_from_slice(part) == ());
        let new = match r {
            Ok(200) => evaluate(&String::from_utf8_lossy(&json)),
            Ok(404) => Ok(Update { status: Status::UpToDate, ..Default::default() }), // no release published yet
            Ok(code) => Err(format!("HTTP {code}")),
            Err(e) => Err(e),
        };
        match new {
            Ok(u) => {
                let found = (u.status == Status::Available).then(|| u.latest.clone()).flatten();
                set(|s| *s = u);
                if let Some(v) = found {
                    host::update_found(v);
                }
            }
            Err(e) => {
                util::log(&format!("Update check: {e}"));
                set(|s| s.status = Status::SearchFailed);
            }
        }
    });
}

/// Downloads the setup and starts it; it waits for this instance to quit.
pub fn install() {
    let mut asset = None;
    set(|u| {
        if matches!(u.status, Status::Available | Status::Failed(_)) && u.asset.is_some() {
            asset = u.asset.clone();
            u.status = Status::Downloading;
            u.progress = 0;
        }
    });
    let Some((url, size)) = asset else { return };
    std::thread::spawn(move || {
        if let Err((text, detail)) = download(&url, size) {
            util::log(&format!("Update install: {detail}"));
            let _ = std::fs::remove_file(setup_path());
            return set(|u| u.status = Status::Failed(text));
        }
        set(|u| u.status = Status::Restarting);
        if util::shell_open(&setup_path().to_string_lossy(), "--update") {
            host::quit("update installed");
        }
        set(|u| u.status = Status::Failed(DAMAGED));
    });
}

const NO_ACCESS: &str = "Kein Schreibzugriff auf den Programmordner. Lade das Update auf GitHub herunter.";
const DAMAGED: &str = "Die heruntergeladene Datei ist beschädigt. Versuch es später noch einmal.";
const NO_NETWORK: &str = "Download fehlgeschlagen. Prüfe deine Internetverbindung.";

fn download(url: &str, size: u64) -> Result<(), (&'static str, String)> {
    let mut file = std::fs::File::create(setup_path()).map_err(|e| (NO_ACCESS, e.to_string()))?;
    let (mut done, mut start, mut disk) = (0u64, vec![], None);
    let code = get(url, |part, total| {
        if start.len() < 2 {
            start.extend_from_slice(part);
        }
        done += part.len() as u64;
        let total = if total > 0 { total } else { size };
        if total > 0 {
            set(|u| u.progress = (done * 100 / total).min(99) as i32);
        }
        disk = file.write_all(part).err();
        disk.is_none()
    });
    if let Some(e) = disk {
        return Err((NO_ACCESS, e.to_string()));
    }
    match code {
        Ok(200) if done < 50 * 1024 || (size > 0 && done != size) || !start.starts_with(b"MZ") => Err((DAMAGED, format!("{done} of {size} bytes"))),
        Ok(200) => Ok(()),
        Ok(code) => Err((NO_NETWORK, format!("HTTP {code}"))),
        Err(e) => Err((NO_NETWORK, e)),
    }
}

struct Handle(*mut core::ffi::c_void);
impl Drop for Handle {
    fn drop(&mut self) {
        let _ = unsafe { WinHttpCloseHandle(self.0) };
    }
}

/// GET over HTTPS with the certificate checks and the proxy of Windows. `sink` gets each part and the total size
/// (0 = unknown) and returns false to stop. Returns the HTTP status; parts of other answers than 200 are dropped.
fn get(url: &str, mut sink: impl FnMut(&[u8], u64) -> bool) -> Result<u32, String> {
    let (host, path) = url.strip_prefix("https://").and_then(|u| u.split_once('/')).ok_or("not an https address")?;
    let err = |what: &str| format!("{what}: {}", windows::core::Error::from_thread());
    unsafe {
        let open = |p: *mut core::ffi::c_void, what| if p.is_null() { Err(err(what)) } else { Ok(Handle(p)) };
        let agent = HSTRING::from(format!("FocusMixer-Updater/{VERSION}"));
        let session = open(WinHttpOpen(&agent, WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY, PCWSTR::null(), PCWSTR::null(), 0), "open")?;
        let _ = WinHttpSetTimeouts(session.0, 20000, 20000, 30000, 30000);
        let conn = open(WinHttpConnect(session.0, &HSTRING::from(host), 443, 0), "connect")?;
        let path = HSTRING::from(format!("/{path}"));
        let req = WinHttpOpenRequest(conn.0, w!("GET"), &path, PCWSTR::null(), PCWSTR::null(), std::ptr::null(), WINHTTP_FLAG_SECURE);
        let req = open(req, "request")?;
        WinHttpSendRequest(req.0, None, None, 0, 0, 0).map_err(|e| format!("send: {e}"))?;
        WinHttpReceiveResponse(req.0, std::ptr::null_mut()).map_err(|e| format!("receive: {e}"))?;
        let number = |what: u32| {
            let (mut n, mut len) = (0u32, 4u32);
            let r = WinHttpQueryHeaders(req.0, what | WINHTTP_QUERY_FLAG_NUMBER, PCWSTR::null(), Some(&mut n as *mut _ as _), &mut len, std::ptr::null_mut());
            r.map_or(0, |_| n)
        };
        let status = number(WINHTTP_QUERY_STATUS_CODE);
        let total = number(WINHTTP_QUERY_CONTENT_LENGTH) as u64;
        let mut buf = vec![0u8; 64 * 1024];
        while status == 200 {
            let mut n = 0;
            WinHttpReadData(req.0, buf.as_mut_ptr() as _, buf.len() as u32, &mut n).map_err(|e| format!("read: {e}"))?;
            if n == 0 || !sink(&buf[..n as usize], total) {
                break;
            }
        }
        Ok(status)
    }
}

/// Removes the downloaded setup and what versions up to 1.2.1 left behind (they swapped the exe in place).
pub fn clean_up() {
    std::thread::spawn(|| {
        let old = std::env::current_exe().map(|e| e.with_extension("old.exe")).unwrap_or_default();
        for _ in 0..20 {
            // the setup may still be exiting
            for f in [&old, &setup_path()] {
                let _ = std::fs::remove_file(f);
            }
            if !old.exists() && !setup_path().exists() {
                return;
            }
            std::thread::sleep(Duration::from_millis(500));
        }
    });
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn compares_versions_as_numbers() {
        assert!(version("v1.10.0") > version("1.9.9"));
        assert_eq!(version("2.0"), Some([2, 0, 0]));
        assert_eq!([version("abc"), version("1"), version("1.2.3.4")], [None; 3]);
    }

    #[test]
    fn reads_a_release() {
        let release = |tag: &str, url: &str| {
            evaluate(&format!(
                r#"{{"tag_name":"{tag}","html_url":"https://evil.example/","body":null,"assets":[{{"name":"FocusMixer-Setup.exe","browser_download_url":"{url}","size":5}}]}}"#
            ))
            .unwrap()
        };
        let good = release("v99.0.0", "https://github.com/Oni-Saitama/FocusMixer/releases/download/v99/FocusMixer-Setup.exe");
        assert_eq!((good.status, good.latest.as_deref()), (Status::Available, Some("99.0.0")));
        assert!(good.asset.is_some());
        assert_eq!(good.page, releases_url(), "foreign pages are never opened");
        assert!(release("v99.0.0", "https://evil.example/FocusMixer-Setup.exe").asset.is_none());
        assert_eq!(release("v1.0.0", "").status, Status::UpToDate);
    }

    #[test]
    fn notes_without_markdown() {
        assert_eq!(plain_notes("## New\r\n- **Fast:** see [docs](https://x.y) and `z`\n"), "New\n• Fast: see docs and z");
    }

    #[test]
    #[ignore = "downloads a release from GitHub"]
    fn downloads_a_release() {
        let mut json = vec![];
        let r = get(&format!("https://api.github.com/repos/{REPO}/releases/latest"), |p, _| json.extend_from_slice(p) == ());
        assert_eq!(r, Ok(200));
        assert!(evaluate(&String::from_utf8_lossy(&json)).unwrap().latest.is_some());
        assert_eq!(download(&releases_url(), 0).unwrap_err().0, DAMAGED, "a web page is not a program");
        assert_eq!(download(&format!("{}/download/v1.2.1/FocusMixer.exe", releases_url()), 0), Ok(()));
        std::fs::remove_file(setup_path()).unwrap();
    }
}
