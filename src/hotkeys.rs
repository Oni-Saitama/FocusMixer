//! Custom shortcuts (for keyboards without a volume wheel). Stored as "mods:vk", e.g. "3:38" = Ctrl+Alt+Up arrow.
use crate::lang::t;
use windows::Win32::UI::Input::KeyboardAndMouse::*;

pub const CTRL: i32 = 1;
const ALT: i32 = 2;
const SHIFT: i32 = 4;
const WIN: i32 = 8;
/// Same order as Settings::hotkeys().
pub const ACTIONS: [&str; 4] = ["up", "down", "mute", "device"];

pub fn current_mods() -> i32 {
    let down = |vk: VIRTUAL_KEY| unsafe { GetAsyncKeyState(vk.0 as i32) } < 0;
    let mut m = 0;
    for (on, bit) in [(down(VK_CONTROL), CTRL), (down(VK_MENU), ALT), (down(VK_SHIFT), SHIFT), (down(VK_LWIN) || down(VK_RWIN), WIN)] {
        if on {
            m |= bit;
        }
    }
    m
}

pub fn is_modifier(vk: i32) -> bool {
    matches!(vk, 0x10..=0x12 | 0xA0..=0xA5 | 0x5B | 0x5C)
}

pub fn is_volume_key(vk: i32) -> bool {
    matches!(vk, 0xAD..=0xAF)
}

pub fn parse(s: &str) -> Option<(i32, i32)> {
    let (mods, vk) = s.split_once(':')?;
    let (mods, vk) = (mods.parse().ok()?, vk.parse().ok()?);
    (0 < vk && vk < 256).then_some((mods, vk))
}

/// Which action a key press starts, and whether it is meant for all other apps (Ctrl + louder/quieter/mute).
pub fn find(keys: [&String; 4], vk: i32, mods: i32, ctrl_others: bool) -> Option<(usize, bool)> {
    let hit = |mods| keys.iter().position(|k| parse(k) == Some((mods, vk)));
    if let Some(i) = hit(mods) {
        return Some((i, false));
    }
    if ctrl_others && mods & CTRL != 0 { hit(mods & !CTRL).filter(|i| *i < 3).map(|i| (i, true)) } else { None }
}

/// A single key for typing (letter, F5, arrow …) is swallowed everywhere: the window shows a warning.
/// F13–F24, Pause, Scroll Lock, browser and media keys cost nothing.
pub fn blocks_typing(mods: i32, vk: i32) -> bool {
    mods == 0 && !matches!(vk, 0x7C..=0x87 | 0x13 | 0x91 | 0xA6..=0xAC | 0xB0..=0xB7)
}

/// The keycaps to show, e.g. ["Strg", "Alt", "F8"].
pub fn parts(s: &str) -> Vec<String> {
    let Some((mods, vk)) = parse(s) else { return vec![] };
    let mut p = vec![];
    if mods & CTRL != 0 {
        p.push(t("Strg"));
    }
    for (bit, name) in [(ALT, "Alt"), (SHIFT, "Shift"), (WIN, "Win")] {
        if mods & bit != 0 {
            p.push(name.to_string());
        }
    }
    p.push(key_label(vk));
    p
}

fn key_label(vk: i32) -> String {
    let fixed = match vk {
        0x08 => "⌫",
        0x09 => "Tab",
        0x0D => "Enter",
        0x13 => "Pause",
        0x14 => "Caps Lock",
        0x1B => "Esc",
        0x20 => "Space",
        0x21 => "Page Up",
        0x22 => "Page Down",
        0x23 => "End",
        0x24 => "Home",
        0x25 => "←",
        0x26 => "↑",
        0x27 => "→",
        0x28 => "↓",
        0x2C => "Print",
        0x2D => "Insert",
        0x2E => "Delete",
        0x5D => "Menu",
        0x6A => "Num *",
        0x6B => "Num +",
        0x6D => "Num −",
        0x6E => "Num ,",
        0x6F => "Num /",
        0x90 => "Num Lock",
        0x91 => "Scroll Lock",
        0xA6 => "Browser ←",
        0xA7 => "Browser →",
        0xA8 => "Browser ⟳",
        0xA9 => "Browser ✕",
        0xAA => "Search",
        0xAB => "Favorites",
        0xAC => "Home Page",
        0xB0 => "⏭",
        0xB1 => "⏮",
        0xB2 => "⏹",
        0xB3 => "⏯",
        0xB4 => "Mail",
        0xB5 => "Media",
        0xB6 => "App 1",
        0xB7 => "App 2",
        _ => "",
    };
    match vk {
        _ if !fixed.is_empty() => fixed.into(),
        0x30..=0x39 | 0x41..=0x5A => (vk as u8 as char).to_string(),
        0x60..=0x69 => format!("Num {}", vk - 0x60),
        0x70..=0x87 => format!("F{}", vk - 0x6F),
        _ => layout_name(vk),
    }
}

/// Key name from the keyboard layout, e.g. "Ü".
fn layout_name(vk: i32) -> String {
    let mut buf = [0u16; 64];
    let n = unsafe {
        let scan = MapVirtualKeyW(vk as u32, MAPVK_VK_TO_VSC);
        if scan == 0 { 0 } else { GetKeyNameTextW((scan << 16) as i32, &mut buf) }
    };
    if n > 0 { String::from_utf16_lossy(&buf[..n as usize]) } else { format!("0x{vk:02X}") }
}

/// After swallowing an Alt or Win combination, send an unassigned key so that neither the Start menu nor a menu bar
/// opens on release.
pub fn mask_menu(mods: i32) {
    if mods & (ALT | WIN) != 0 {
        unsafe {
            keybd_event(0xE8, 0, KEYBD_EVENT_FLAGS(0), 0);
            keybd_event(0xE8, 0, KEYEVENTF_KEYUP, 0);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn finds_shortcuts() {
        let k = ["2:38", "2:40", "2:77", "0:123"].map(String::from);
        let find = |vk, mods, others| find([&k[0], &k[1], &k[2], &k[3]], vk, mods, others);
        assert_eq!(find(38, ALT, false), Some((0, false)));
        assert_eq!(find(40, ALT | CTRL, true), Some((1, true)));
        assert_eq!(find(40, ALT | CTRL, false), None);
        assert_eq!(find(77, ALT | CTRL, true), Some((2, true)));
        assert_eq!(find(123, 0, true), Some((3, false)));
        assert_eq!(find(123, CTRL, true), None, "switching the device is never meant for other apps");
        assert_eq!(parse("1:300"), None);
    }
}
