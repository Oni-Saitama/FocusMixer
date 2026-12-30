//! %APPDATA%\FocusMixer\settings.json and the autostart entry.
use crate::{lang, util};
use serde::{Deserialize, Serialize};
use crate::NAME;
use std::collections::BTreeMap;
use std::sync::{LazyLock, Mutex, MutexGuard};
use windows_registry::{CURRENT_USER, Type};

/// The names in the file are the ones of the versions up to 1.2, so existing settings stay.
#[derive(Clone, Serialize, Deserialize)]
#[serde(default, rename_all = "PascalCase")]
pub struct Settings {
    pub step: i32,
    pub intercept: bool,
    pub mute_key: bool,
    pub unmute_on_change: bool,
    pub ctrl_others: bool,
    /// The wheel changes all other apps while the one in the foreground plays nothing.
    pub silent_others: bool,
    pub keep_master: bool,
    /// None until the first start has taken over the current Windows volume, so it never jumps.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub master_level: Option<i32>,
    /// Devices the output shortcut cycles through; empty = all.
    pub cycle_devices: Vec<String>,
    /// Apps whose volume is locked (app key -> percent).
    pub locked_apps: BTreeMap<String, i32>,
    /// Last volume of apps for which Windows does not remember it (app key -> percent).
    pub app_volumes: BTreeMap<String, i32>,
    pub osd: bool,
    /// The overlay lists every app below the overall volume.
    pub osd_list: bool,
    pub osd_pos: String,
    /// large = with icon and app list, compact = small like the one of Windows
    pub osd_style: String,
    pub open_on_start: bool,
    pub language: String,
    pub hk_up: String,
    pub hk_down: String,
    pub hk_mute: String,
    pub hk_device: String,
    pub check_updates: bool,
    /// system = light or dark like Windows
    pub design: String,
    /// Sound Keeper is muted unless the default output's name contains this (no setting in the window).
    pub keeper_device: String,
}

impl Default for Settings {
    fn default() -> Self {
        Settings {
            step: 5,
            intercept: true,
            mute_key: true,
            unmute_on_change: true,
            ctrl_others: false,
            silent_others: true,
            keep_master: true,
            master_level: None,
            cycle_devices: vec![],
            locked_apps: BTreeMap::new(),
            app_volumes: BTreeMap::new(),
            osd: true,
            osd_list: true,
            osd_pos: "bottom".into(),
            osd_style: "large".into(),
            open_on_start: true,
            language: "auto".into(),
            hk_up: String::new(),
            hk_down: String::new(),
            hk_mute: String::new(),
            hk_device: String::new(),
            check_updates: true,
            design: "system".into(),
            keeper_device: String::new(),
        }
    }
}

impl Settings {
    fn parse(json: &str) -> serde_json::Result<Settings> {
        let mut s: Settings = serde_json::from_str(json.trim_start_matches('\u{feff}'))?;
        if !(1..=25).contains(&s.step) {
            s.step = 5;
        }
        if !["top", "center", "bottom"].contains(&s.osd_pos.as_str()) {
            s.osd_pos = "bottom".into();
        }
        if !["large", "compact"].contains(&s.osd_style.as_str()) {
            s.osd_style = "large".into();
        }
        if !lang::is_valid(&s.language) {
            s.language = "auto".into();
        }
        if s.design == "midnight" {
            s.design = "dark".into(); // 1.1.0
        }
        if !["system", "dark", "light"].contains(&s.design.as_str()) {
            s.design = "system".into();
        }
        s.master_level = s.master_level.map(|l| l.clamp(0, 100));
        Ok(s)
    }

    pub fn hotkeys(&self) -> [&String; 4] {
        [&self.hk_up, &self.hk_down, &self.hk_mute, &self.hk_device]
    }

    pub fn hotkeys_mut(&mut self) -> [&mut String; 4] {
        [&mut self.hk_up, &mut self.hk_down, &mut self.hk_mute, &mut self.hk_device]
    }

    pub fn cycles(&self, device: &str) -> bool {
        self.cycle_devices.is_empty() || self.cycle_devices.iter().any(|d| d == device)
    }
}

static CFG: LazyLock<Mutex<Settings>> = LazyLock::new(|| {
    let mut s = match std::fs::read_to_string(util::DATA_DIR.join("settings.json")) {
        Ok(json) => Settings::parse(&json).unwrap_or_else(|e| {
            util::log(&format!("Loading settings: {e}"));
            Settings::default()
        }),
        Err(_) => Settings::default(),
    };
    if crate::demo::on() {
        (s.keep_master, s.keeper_device) = (false, String::new());
    }
    lang::set(&s.language);
    Mutex::new(s)
});

/// Never call this twice in one statement: the first guard would still be held.
pub fn cfg() -> MutexGuard<'static, Settings> {
    CFG.lock().unwrap()
}

/// Held while the file is written; the program must not exit in the middle of that.
pub static SAVING: Mutex<()> = Mutex::new(());

pub fn save() {
    let _g = SAVING.lock();
    let json = serde_json::to_string(&*cfg()).unwrap();
    // written next to it and then swapped in: being killed in the middle must not cost the settings
    let (file, new) = (util::DATA_DIR.join("settings.json"), util::DATA_DIR.join("settings.new"));
    if let Err(e) = std::fs::write(&new, json).and_then(|_| std::fs::rename(&new, &file)) {
        util::log(&format!("Saving settings: {e}"));
    }
}

pub fn change(f: impl FnOnce(&mut Settings)) {
    f(&mut cfg());
    save();
}

// ---------------------------------------------------------------- autostart

const RUN: &str = r"Software\Microsoft\Windows\CurrentVersion\Run";
/// Where Task Manager stores "enabled/disabled" for startup apps. Current Windows 11 builds skip a Run entry that has
/// no value here, so it is written together with the Run entry.
const APPROVED: &str = r"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

pub fn autostart() -> bool {
    let run = CURRENT_USER.open(RUN).is_ok_and(|k| k.get_string(NAME).is_ok());
    // 03 = turned off in Task Manager
    let off = CURRENT_USER.open(APPROVED).and_then(|k| k.get_value(NAME)).is_ok_and(|v| v.first().is_some_and(|b| b & 1 == 1));
    run && !off
}

pub fn set_autostart(on: bool) {
    let write = || -> windows_registry::Result<()> {
        let run = CURRENT_USER.create(RUN)?;
        let approved = CURRENT_USER.create(APPROVED)?;
        if on {
            let exe = std::env::current_exe().unwrap_or_default();
            run.set_string(NAME, format!("\"{}\" --tray", exe.display()))?;
            approved.set_bytes(NAME, Type::Bytes, &[2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0])?;
        } else {
            let _ = run.remove_value(NAME);
            let _ = approved.remove_value(NAME);
        }
        Ok(())
    };
    if crate::demo::on() {
        return;
    }
    if let Err(e) = write() {
        util::log(&format!("Autostart: {e}"));
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reads_settings_of_older_versions() {
        let s = Settings::parse(
            "\u{feff}{\"Step\":99,\"Intercept\":false,\"MasterLevel\":130,\"LockedApps\":{\"c:\\\\a.exe\":40},\"OsdPos\":\"oben\",\"Language\":\"xx\",\"HkDevice\":\"1:123\",\"Design\":\"midnight\",\"New\":1}",
        )
        .unwrap();
        assert_eq!((s.step, s.intercept, s.master_level), (5, false, Some(100)));
        assert_eq!((s.osd_pos.as_str(), s.language.as_str(), s.design.as_str()), ("bottom", "auto", "dark"));
        assert_eq!((s.hk_device.as_str(), s.locked_apps["c:\\a.exe"]), ("1:123", 40));
        assert_eq!(Settings::parse("{}").unwrap().master_level, None, "the first start takes over the current volume");
        assert!(s.check_updates && s.unmute_on_change, "missing fields keep their default");
        let style = |v: &str| Settings::parse(&format!("{{\"OsdStyle\":\"{v}\"}}")).unwrap().osd_style;
        assert_eq!([s.osd_style.clone(), style("compact"), style("x")], ["large", "compact", "large"]);
        let json = serde_json::to_string(&s).unwrap();
        assert!(json.contains("\"UnmuteOnChange\"") && json.contains("\"HkUp\"") && json.contains("\"KeeperDevice\""));
    }
}
