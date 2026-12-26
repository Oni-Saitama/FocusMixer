//! Light or dark and the Windows accent color, shared by the window, the overlay and the tray menu.
use crate::settings::cfg;
use windows_registry::CURRENT_USER;

/// 0xAARRGGBB
pub type Argb = u32;

#[derive(Clone, Copy, PartialEq)]
pub struct Theme {
    pub dark: bool,
    pub accent: Argb,
    pub accent_hover: Argb,
    pub accent_text: Argb,
}

impl Theme {
    pub fn current() -> Theme {
        let design = cfg().design.clone();
        let dark = match design.as_str() {
            "dark" => true,
            "light" => false,
            _ => CURRENT_USER
                .open(r"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize")
                .and_then(|k| k.get_u32("AppsUseLightTheme"))
                .is_ok_and(|v| v == 0),
        };
        // the shades of the accent color, 4 bytes each: Light 3, 2, 1, base, Dark 1, 2, 3
        let palette = CURRENT_USER
            .open(r"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent")
            .and_then(|k| k.get_value("AccentPalette"))
            .map(|v| v.to_vec())
            .unwrap_or_default();
        let shade = |i: usize, fallback: Argb| match palette.get(i * 4..i * 4 + 3) {
            Some(c) => 0xFF000000 | (c[0] as u32) << 16 | (c[1] as u32) << 8 | c[2] as u32,
            None => fallback,
        };
        if dark {
            Theme { dark, accent: shade(1, 0xFF4CC2FF), accent_hover: shade(2, 0xFF47B1E8), accent_text: shade(0, 0xFF99EBFF) }
        } else {
            Theme { dark, accent: shade(4, 0xFF005FB8), accent_hover: shade(5, 0xFF003E92), accent_text: shade(5, 0xFF003E92) }
        }
    }

    // the same values as in ui/theme.slint
    pub fn card(&self) -> Argb {
        if self.dark { 0xFF282A32 } else { 0xFFFFFFFF }
    }
    pub fn line(&self) -> Argb {
        if self.dark { 0x24FFFFFF } else { 0x281C2240 }
    }
    pub fn hover(&self) -> Argb {
        if self.dark { 0x18FFFFFF } else { 0x101C2240 }
    }
    pub fn track(&self) -> Argb {
        if self.dark { 0x24FFFFFF } else { 0x1F1C2240 }
    }
    pub fn text(&self) -> Argb {
        if self.dark { 0xFFF3F4F8 } else { 0xFF1B1D28 }
    }
    pub fn dim(&self) -> Argb {
        if self.dark { 0xFFB1B4C1 } else { 0xFF5C6072 }
    }
    pub fn critical(&self) -> Argb {
        if self.dark { 0xFFFF99A4 } else { 0xFFC42B1C }
    }
    pub fn page(&self) -> Argb {
        if self.dark { 0xFF14151A } else { 0xFFE9ECF4 }
    }
}
