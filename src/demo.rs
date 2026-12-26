//! Made-up apps, devices and history for the README pictures (start with --demo). Only what the window shows is
//! replaced: real volumes are never touched.
use crate::engine::{AppState, Device, Levels, LogEntry, State, start_menu_app};
use crate::updater::{self, Status, Update};
use std::sync::OnceLock;

static ON: OnceLock<()> = OnceLock::new();

pub fn init(on: bool) {
    if on {
        let _ = ON.set(());
    }
}

pub fn on() -> bool {
    ON.get().is_some()
}

const PEAKS: [(&str, f32); 2] = [("Clock", 0.45), ("Media Player", 0.6)];

/// Icons of apps that come with Windows: Clock, Outlook, Xbox and Media Player (0 where one is missing).
pub fn icons() -> [usize; 4] {
    static ICONS: OnceLock<[usize; 4]> = OnceLock::new();
    *ICONS.get_or_init(|| {
        [
            "Microsoft.WindowsAlarms_8wekyb3d8bbwe!App",
            "Microsoft.OutlookForWindows_8wekyb3d8bbwe!Microsoft.OutlookforWindows",
            "Microsoft.GamingApp_8wekyb3d8bbwe!Microsoft.Xbox.App",
            "Microsoft.ZuneMusic_8wekyb3d8bbwe!Microsoft.ZuneMusic",
        ]
        .map(|id| start_menu_app(id).map_or(0, |a| a.1))
    })
}

pub fn state() -> State {
    let icons = icons();
    let app = |name: &str, icon: usize, volume| AppState { key: name.into(), name: name.into(), icon, volume, has_audio: true, ..Default::default() };
    let player = AppState { active: true, ..app("Media Player", icons[3], 45) };
    let device = |name: &str, kind, default| Device { id: name.into(), name: name.into(), kind, default };
    updater::set(|u| *u = Update { status: Status::UpToDate, ..Default::default() });
    State {
        focus: Some(player.clone()),
        apps: vec![
            AppState { active: true, locked: true, ..app("Clock", icons[0], 80) },
            app("Outlook", icons[1], 60),
            AppState { active: true, muted: true, ..app("Xbox", icons[2], 70) },
            player,
            AppState { system: true, ..app("System sounds", 0, 100) },
        ],
        volume: 100,
        available: true,
        device: Some("Speakers (Realtek Audio)".into()),
        devices: vec![
            device("Headphones (HyperX Cloud II)", "headphones", false),
            device("LG ULTRAGEAR (NVIDIA High Definition Audio)", "display", false),
            device("Speakers (Realtek Audio)", "speaker", true),
        ],
        log: vec![
            LogEntry::new("21:14:08", "Media Player", icons[3], "wheel", 50, 45, false),
            LogEntry::new("21:13:52", "Xbox", icons[2], "mute", 70, 70, true),
            LogEntry::new("21:12:31", "Clock", icons[0], "ui", 65, 80, false),
            LogEntry::new("21:10:17", "Outlook", icons[1], "shortcut", 50, 60, false),
            LogEntry::new("21:09:44", "Media Player", icons[3], "wheel", 60, 50, false),
        ],
    }
}

pub fn levels() -> Levels {
    Levels { apps: PEAKS.map(|(k, v)| (k.to_string(), v)).to_vec(), focus: 0.6, changes: 0 }
}
