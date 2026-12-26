//! Shows afterwards whether the mixer was running all the time: run.log has every start, every end and its reason;
//! alive.txt is rewritten every minute. A run that was killed or crashed has no end, the next start notes that.
use crate::util::{self, DATA_DIR};
use std::sync::Mutex;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::{Duration, SystemTime};

static ENDED: AtomicBool = AtomicBool::new(false);
static LAST_ALIVE: Mutex<Option<(SystemTime, String)>> = Mutex::new(None);
/// Time of the last volume key or shortcut.
pub static LAST_KEY: Mutex<String> = Mutex::new(String::new());

pub fn start(args: &[String]) {
    let log = std::fs::read(DATA_DIR.join("run.log")).unwrap_or_default();
    if String::from_utf8_lossy(&log).lines().last().is_some_and(|l| !l.contains("  Ended: ")) {
        let last = std::fs::read_to_string(DATA_DIR.join("alive.txt")).unwrap_or("unknown".into());
        write(&format!("The last run ended unexpectedly. Last sign of life: {last}"));
    }
    let args = if args.is_empty() { String::new() } else { format!(" ({})", args.join(" ")) };
    write(&format!("Started {}, process {}{args}", crate::VERSION, std::process::id()));
    alive();
}

/// Only the first reason counts.
pub fn end(reason: &str) {
    if !ENDED.swap(true, Ordering::SeqCst) {
        write(&format!("Ended: {reason}"));
    }
}

/// Called every minute, through the tray thread and the audio thread: if one of them hangs, this stops.
pub fn alive() {
    let now = (SystemTime::now(), util::now());
    let mut last = LAST_ALIVE.lock().unwrap();
    if let Some((t, text)) = &*last
        && now.0.duration_since(*t).unwrap_or_default() > Duration::from_secs(180)
    {
        write(&format!("No sign of life since {text} (standby or not responding), running again now"));
    }
    let key = LAST_KEY.lock().unwrap().clone();
    let _ = std::fs::write(DATA_DIR.join("alive.txt"), format!("{}, last volume key: {}", now.1, if key.is_empty() { "none" } else { &key }));
    *last = Some(now);
}

pub fn write(text: &str) {
    static SYNC: Mutex<()> = Mutex::new(());
    let _g = SYNC.lock();
    if let Err(e) = util::append(&DATA_DIR.join("run.log"), 256 * 1024, text) {
        // after sign-in nothing arrived in run.log once: keep the reason where it can still be written
        let _ = util::append(&std::env::temp_dir().join("FocusMixer-run.log"), 256 * 1024, &format!("{text} | {e}"));
    }
}
