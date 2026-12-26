//! Small helpers around Windows: paths, processes, log file.
use crate::NAME;
use std::collections::HashMap;
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::{LazyLock, Mutex};
use windows::Win32::Foundation::{CloseHandle, SYSTEMTIME};
use windows::Win32::System::Com::CoTaskMemFree;
use windows::Win32::System::Diagnostics::ToolHelp::*;
use windows::Win32::System::SystemInformation::GetLocalTime;
use windows::Win32::System::Threading::*;
use windows::Win32::UI::Shell::ShellExecuteW;
use windows::Win32::UI::WindowsAndMessaging::SW_SHOWNORMAL;
use windows::core::{HSTRING, PWSTR, w};

fn env_dir(var: &str) -> PathBuf {
    std::env::var_os(var).map_or_else(std::env::temp_dir, PathBuf::from)
}

/// %APPDATA%\FocusMixer; the demo has settings of its own.
pub static DATA_DIR: LazyLock<PathBuf> = LazyLock::new(|| {
    let d = if crate::demo::on() { std::env::temp_dir().join("FocusMixer-Demo") } else { env_dir("APPDATA").join(NAME) };
    let _ = std::fs::create_dir_all(&d);
    d
});

/// %LOCALAPPDATA%\Programs\FocusMixer
pub static INSTALL_DIR: LazyLock<PathBuf> = LazyLock::new(|| env_dir("LOCALAPPDATA").join("Programs").join(NAME));

/// "2026-12-22 04:30:00", local time
pub fn now() -> String {
    let t = local_time();
    format!("{:04}-{:02}-{:02} {:02}:{:02}:{:02}", t.wYear, t.wMonth, t.wDay, t.wHour, t.wMinute, t.wSecond)
}

fn local_time() -> SYSTEMTIME {
    unsafe { GetLocalTime() }
}

/// Appends a line; a file that got larger than `max` is started again.
pub fn append(path: &Path, max: u64, text: &str) -> std::io::Result<()> {
    if std::fs::metadata(path).is_ok_and(|m| m.len() > max) {
        std::fs::remove_file(path)?;
    }
    let mut f = std::fs::OpenOptions::new().create(true).append(true).open(path)?;
    f.write_all(format!("{}  {text}\r\n", now()).as_bytes())
}

/// Writes to %APPDATA%\FocusMixer\error.log.
pub fn log(text: &str) {
    static SYNC: Mutex<()> = Mutex::new(());
    let _g = SYNC.lock();
    let _ = append(&DATA_DIR.join("error.log"), 512 * 1024, text);
}

/// Opens a URL or starts a program outside of this process.
pub fn shell_open(file: &str, args: &str) -> bool {
    let r = unsafe { ShellExecuteW(None, w!("open"), &HSTRING::from(file), &HSTRING::from(args), None, SW_SHOWNORMAL) };
    r.0 as isize > 32
}

/// Takes a string that COM allocated for us.
pub fn take(p: windows::core::Result<PWSTR>) -> Option<String> {
    let p = p.ok().filter(|p| !p.is_null())?;
    unsafe {
        let s = p.to_string().ok();
        CoTaskMemFree(Some(p.0 as _));
        s
    }
}

pub fn from_wide(b: &[u16]) -> String {
    String::from_utf16_lossy(&b[..b.iter().position(|c| *c == 0).unwrap_or(b.len())])
}

pub fn file_name(path: &str) -> &str {
    path.rsplit('\\').next().unwrap_or(path)
}

pub struct Proc {
    pub parent: u32,
    pub exe: String,
}

pub fn processes() -> HashMap<u32, Proc> {
    let mut map = HashMap::new();
    unsafe {
        let Ok(snap) = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) else { return map };
        let mut e = PROCESSENTRY32W { dwSize: size_of::<PROCESSENTRY32W>() as u32, ..Default::default() };
        let mut ok = Process32FirstW(snap, &mut e).is_ok();
        while ok {
            map.insert(e.th32ProcessID, Proc { parent: e.th32ParentProcessID, exe: from_wide(&e.szExeFile) });
            ok = Process32NextW(snap, &mut e).is_ok();
        }
        let _ = CloseHandle(snap);
    }
    map
}

pub fn process_path(pid: u32) -> Option<String> {
    unsafe {
        let h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid).ok()?;
        let mut buf = [0u16; 1024];
        let mut n = buf.len() as u32;
        let r = QueryFullProcessImageNameW(h, PROCESS_NAME_WIN32, PWSTR(buf.as_mut_ptr()), &mut n);
        let _ = CloseHandle(h);
        r.ok().map(|_| String::from_utf16_lossy(&buf[..n as usize]))
    }
}
