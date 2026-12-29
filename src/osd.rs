//! The short overlay with app name and volume: a layered window that is click-through and never takes the focus.
//! Lives on the tray thread.
use crate::draw::{Align, Canvas, PREMULTIPLIED, Rect, font, icon_font};
use crate::{demo, engine};
use crate::host::Osd;
use crate::lang::{self, t};
use crate::media::{self, App};
use crate::settings::cfg;
use crate::theme::Theme;
use std::cell::RefCell;
use std::time::{Duration, Instant};
use windows::Win32::Foundation::*;
use windows::Win32::Graphics::Gdi::*;
use windows::Win32::System::Com::{COINIT_MULTITHREADED, CoInitializeEx};
use windows::Win32::UI::HiDpi::{GetDpiForMonitor, MDT_EFFECTIVE_DPI};
use windows::Win32::UI::WindowsAndMessaging::*;
use windows::core::w;

/// The drawn overlay as a device context UpdateLayeredWindow can read.
struct Frame {
    dc: HDC,
    bitmap: HBITMAP,
    old: HGDIOBJ,
    pixels: *mut u8,
    width: i32,
    height: i32,
}

impl Frame {
    /// None if there is not enough memory.
    fn new(width: i32, height: i32) -> Option<Frame> {
        unsafe {
            let dc = CreateCompatibleDC(None);
            let bi = BITMAPINFO {
                bmiHeader: BITMAPINFOHEADER {
                    biSize: size_of::<BITMAPINFOHEADER>() as u32,
                    biWidth: width,
                    biHeight: -height,
                    biPlanes: 1,
                    biBitCount: 32,
                    ..Default::default()
                },
                ..Default::default()
            };
            let mut pixels = std::ptr::null_mut();
            let Ok(bitmap) = CreateDIBSection(None, &bi, DIB_RGB_COLORS, &mut pixels, None, 0) else {
                let _ = DeleteDC(dc);
                return None;
            };
            Some(Frame { dc, bitmap, old: SelectObject(dc, bitmap.into()), pixels: pixels as *mut u8, width, height })
        }
    }

    /// The empty panel to draw on.
    fn panel(&self, p: &Theme, radius: f32, s: f32) -> Canvas {
        let c = unsafe { Canvas::on_pixels(self.width, self.height, PREMULTIPLIED, self.pixels) };
        let body = Rect(0.5, 0.5, self.width as f32 - 1.5, self.height as f32 - 1.5);
        c.fill(body, radius * s, p.card() & 0x00FFFFFF | 0xF8000000);
        c.outline(body, radius * s, s.max(1.0), p.line());
        c
    }
}

impl Drop for Frame {
    fn drop(&mut self) {
        unsafe {
            SelectObject(self.dc, self.old);
            let _ = DeleteObject(self.bitmap.into());
            let _ = DeleteDC(self.dc);
        }
    }
}

struct Overlay {
    hwnd: HWND,
    frame: Option<Frame>,
    pos: POINT,
    scale: f32,
    alpha: i32,
    hide_at: Instant,
    /// What the compact overlay shows, to draw it again when the title arrives.
    shown: Osd,
    /// Last title and the app it belongs to.
    title: (App, Option<String>),
}

thread_local!(static OVERLAY: RefCell<Option<Overlay>> = const { RefCell::new(None) });

unsafe extern "system" fn proc(hwnd: HWND, msg: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    if msg == WM_TIMER {
        OVERLAY.with_borrow_mut(|o| o.as_mut().map(Overlay::fade));
        return LRESULT(0);
    }
    unsafe { DefWindowProcW(hwnd, msg, w, l) }
}

pub fn show(v: Osd) {
    OVERLAY.with_borrow_mut(|o| {
        if o.is_none() {
            let hwnd = unsafe {
                let class = WNDCLASSW { lpfnWndProc: Some(proc), lpszClassName: w!("FocusMixerOverlay"), ..Default::default() };
                RegisterClassW(&class);
                let style = WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_TOPMOST;
                CreateWindowExW(style, class.lpszClassName, w!("Focus Mixer"), WS_POPUP, 0, 0, 0, 0, None, None, None, None)
            };
            let Ok(hwnd) = hwnd else { return };
            *o = Some(Overlay { hwnd, frame: None, pos: POINT::default(), scale: 1.0, alpha: 0, hide_at: Instant::now(), shown: Osd::default(), title: Default::default() });
        }
        o.as_mut().unwrap().show(v);
    });
}

/// The answer to `media::look_up`.
pub fn set_title(app: App, title: Option<String>) {
    OVERLAY.with_borrow_mut(|o| o.as_mut().map(|o| o.set_title(app, title)));
}

fn app_of(v: &Osd) -> App {
    App { exe: v.exe.clone(), name: v.name.clone() }
}

/// Work area and scale of a monitor.
pub fn monitor_info(m: HMONITOR) -> (RECT, f32) {
    let mut mi = MONITORINFO { cbSize: size_of::<MONITORINFO>() as u32, ..Default::default() };
    let (mut dx, mut dy) = (96, 96);
    unsafe {
        let _ = GetMonitorInfoW(m, &mut mi);
        let _ = GetDpiForMonitor(m, MDT_EFFECTIVE_DPI, &mut dx, &mut dy);
    }
    (mi.rcWork, dx as f32 / 96.0)
}

impl Overlay {
    fn show(&mut self, v: Osd) {
        let compact = cfg().osd_style == "compact";
        // a gap to the taskbar like the one of Windows
        let bottom = if compact { 12.0 } else { 56.0 };
        let (area, scale) = monitor_info(unsafe { MonitorFromWindow(HWND(v.hwnd as _), MONITOR_DEFAULTTOPRIMARY) });
        let Some(f) = (if compact { self.render_compact(&v, scale) } else { render(&v, scale) }) else { return };
        self.scale = scale;
        self.pos.x = area.left + (area.right - area.left - f.width) / 2;
        self.pos.y = match cfg().osd_pos.as_str() {
            "top" => area.top + (36.0 * scale) as i32,
            "center" => area.top + (area.bottom - area.top - f.height) / 2,
            _ => area.bottom - f.height - (bottom * scale) as i32,
        };
        self.frame = Some(f);
        self.hide_at = Instant::now() + Duration::from_millis(1600);
        self.alpha = self.alpha.max(1);
        self.apply();
        unsafe {
            let _ = ShowWindow(self.hwnd, SW_SHOWNOACTIVATE);
            // Windows can push the overlay behind normal windows although it is still marked topmost.
            // Only leaving and re-entering the topmost group brings it back.
            for z in [HWND_NOTOPMOST, HWND_TOPMOST] {
                let _ = SetWindowPos(self.hwnd, Some(z), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
            SetTimer(Some(self.hwnd), 1, 15, None);
        }
        if compact && !v.exe.is_empty() && v.note.is_none() {
            media::look_up(app_of(&v));
        }
        self.shown = v;
    }

    /// Below the bar: what the app is playing, otherwise its name.
    fn render_compact(&self, v: &Osd, s: f32) -> Option<Frame> {
        let title = self.title.1.as_ref().filter(|_| !v.exe.is_empty() && self.title.0 == app_of(v));
        render_compact(v, title.unwrap_or(&v.name), s)
    }

    fn set_title(&mut self, app: App, title: Option<String>) {
        let new = (app, title);
        if self.title == new {
            return;
        }
        self.title = new;
        let waiting = self.frame.is_some() && app_of(&self.shown) == self.title.0 && cfg().osd_style == "compact";
        if waiting && let Some(f) = self.render_compact(&self.shown, self.scale) {
            self.frame = Some(f);
            self.apply();
        }
    }

    fn fade(&mut self) {
        self.alpha = if Instant::now() < self.hide_at {
            if self.alpha == 255 {
                return;
            }
            (self.alpha + 45).min(255)
        } else {
            (self.alpha - 18).max(0)
        };
        if self.alpha > 0 {
            return self.apply();
        }
        unsafe {
            let _ = KillTimer(Some(self.hwnd), 1);
            let _ = ShowWindow(self.hwnd, SW_HIDE);
        }
        self.frame = None;
    }

    fn apply(&self) {
        let Some(f) = &self.frame else { return };
        // glide up slightly while fading in
        let lift = ((1.0 - self.alpha as f32 / 255.0) * 10.0 * self.scale) as i32;
        let dst = POINT { x: self.pos.x, y: self.pos.y + lift };
        let size = SIZE { cx: f.width, cy: f.height };
        let blend = BLENDFUNCTION { BlendOp: AC_SRC_OVER as u8, SourceConstantAlpha: self.alpha as u8, AlphaFormat: AC_SRC_ALPHA as u8, ..Default::default() };
        unsafe {
            let _ = UpdateLayeredWindow(self.hwnd, None, Some(&dst), Some(&size), Some(f.dc), Some(&POINT::default()), COLORREF(0), Some(&blend), ULW_ALPHA);
        }
    }
}

/// Rows of the app list; what does not fit becomes a last row "+ n".
const MAX_ROWS: usize = 10;
const ROW: f32 = 28.0;
/// Height of the part with the big icon, the whole overlay without a list.
const HEAD: f32 = 84.0;

fn render(v: &Osd, s: f32) -> Option<Frame> {
    let rows = v.list.len().min(MAX_ROWS) as f32;
    let (width, height) = ((360.0 * s) as i32, ((HEAD + if rows > 0.0 { rows * ROW + 10.0 } else { 0.0 }) * s) as i32);
    let f = Frame::new(width, height)?;
    let p = Theme::current();
    let c = f.panel(&p, 16.0, s);
    let w = width as f32;

    let h = HEAD * s;
    let (pad, tile) = (18.0 * s, 48.0 * s);
    let tile_rect = Rect(pad, (h - tile) / 2.0, tile, tile);
    c.fill(tile_rect, 12.0 * s, p.hover());
    let size = 32.0 * s;
    match engine::icon(v.icon) {
        Some(i) => c.image(&i, Rect(pad + (tile - size) / 2.0, (h - size) / 2.0, size, size)),
        None => _ = c.text("\u{E767}", icon_font(), 24.0 * s, false, tile_rect, Align::Center, Some(p.text())),
    }

    let x = pad + tile + 14.0 * s;
    let room = w - pad - x;
    let mut value_width = 0.0;
    if let Some(pct) = v.pct {
        let value = if v.muted { t("Stumm") } else { format!("{pct} %") };
        let color = if v.muted { p.critical() } else { p.accent };
        value_width = c.text(&value, font(), 21.0 * s, true, Rect(x, 13.0 * s, room, 28.0 * s), Align::Right, Some(color));
    }
    c.text(&v.name, font(), 15.0 * s, true, Rect(x, 15.0 * s, room - value_width - 8.0 * s, 24.0 * s), Align::Left, Some(p.text()));
    match (&v.note, v.pct) {
        (None, Some(pct)) => {
            let (y, bar) = (52.0 * s, 6.0 * s);
            c.fill(Rect(x, y, room, bar), bar / 2.0, p.track());
            let filled = room * pct as f32 / 100.0;
            if filled >= bar {
                c.fill(Rect(x, y, filled, bar), bar / 2.0, if v.muted { p.dim() } else { p.accent });
            }
        }
        (note, _) => _ = c.text(note.as_deref().unwrap_or(""), font(), 12.5 * s, false, Rect(x, 44.0 * s, room, 22.0 * s), Align::Left, Some(p.dim())),
    }
    list(&c, &p, v, w, s);
    drop(c);
    Some(f)
}

/// Small like the one of Windows: symbol, bar and number, below them one line of text.
fn render_compact(v: &Osd, text: &str, s: f32) -> Option<Frame> {
    let f = Frame::new((200.0 * s) as i32, (62.0 * s) as i32)?;
    let p = Theme::current();
    let c = f.panel(&p, 8.0, s);
    c.use_exact_spacing();
    let (w, pad, row) = (f.width as f32, 14.0 * s, 42.0 * s);
    // without a percentage (output device, silent app) the name takes the place of the bar
    let (x, bar_end) = (pad + 28.0 * s, w - pad - 34.0 * s);
    let symbol = match v.pct {
        _ if v.muted => "\u{E74F}",
        Some(0) => "\u{E992}",
        Some(..=33) => "\u{E993}",
        Some(34..=66) => "\u{E994}",
        _ => "\u{E995}",
    };
    c.text(symbol, icon_font(), 16.0 * s, false, Rect(pad - 4.0 * s, 0.0, 26.0 * s, row), Align::Center, Some(p.text()));
    if let Some(pct) = v.pct {
        let (bar, room) = (4.0 * s, bar_end - x);
        let y = (row - bar) / 2.0;
        c.fill(Rect(x, y, room, bar), bar / 2.0, p.track());
        let filled = room * pct as f32 / 100.0;
        if filled >= bar {
            c.fill(Rect(x, y, filled, bar), bar / 2.0, if v.muted { p.dim() } else { p.accent });
        }
        c.text(&pct.to_string(), font(), 14.0 * s, false, Rect(bar_end, 0.0, w - pad - bar_end + 4.0 * s, row), Align::Right, Some(p.text()));
    } else {
        c.text(&v.name, font(), 13.0 * s, false, Rect(x, 0.0, w - pad - x, row), Align::Left, Some(p.text()));
    }
    let line = v.note.as_deref().unwrap_or(if v.pct.is_some() { text } else { "" });
    c.text(line, font(), 12.0 * s, false, Rect(pad - 2.0 * s, 35.0 * s, w - 2.0 * pad + 4.0 * s, 20.0 * s), Align::Left, Some(p.dim()));
    drop(c);
    Some(f)
}

/// One line per app: icon, name and percent, aligned with the part above.
fn list(c: &Canvas, p: &Theme, v: &Osd, w: f32, s: f32) {
    let shown = if v.list.len() > MAX_ROWS { MAX_ROWS - 1 } else { v.list.len() };
    let (pad, tile, icon, value, h) = (18.0 * s, 48.0 * s, 20.0 * s, 70.0 * s, ROW * s);
    let x = pad + tile + 14.0 * s;
    let line = |i: usize| (HEAD - 4.0) * s + h * i as f32;
    for (i, (id, name, pct, muted)) in v.list[..shown].iter().enumerate() {
        let y = line(i);
        match engine::icon(*id) {
            Some(img) => c.image(&img, Rect(pad + (tile - icon) / 2.0, y + (h - icon) / 2.0, icon, icon)),
            None => _ = c.text("\u{E767}", icon_font(), 15.0 * s, false, Rect(pad, y, tile, h), Align::Center, Some(p.text())),
        }
        c.text(name, font(), 13.0 * s, false, Rect(x, y, w - pad - value - x, h), Align::Left, Some(p.text()));
        let (text, color) = if *muted { (t("Stumm"), p.critical()) } else { (format!("{pct} %"), p.dim()) };
        c.text(&text, font(), 13.0 * s, true, Rect(w - pad - value, y, value, h), Align::Right, Some(color));
    }
    if shown < v.list.len() {
        c.text(&format!("+ {}", v.list.len() - shown), font(), 13.0 * s, false, Rect(x, line(shown), value, h), Align::Left, Some(p.dim()));
    }
}

/// Writes the overlays as BMP files with alpha (for the pictures in the README).
pub fn write_samples(folder: &str) {
    let _ = unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) };
    lang::set("en");
    let [clock, outlook, xbox, player] = demo::icons();
    let one = Osd { icon: player, name: "Media Player".into(), pct: Some(45), ..Default::default() };
    let apps = [(clock, "Clock", 40, false), (player, "Media Player", 45, false), (outlook, "Outlook", 60, false), (xbox, "Xbox", 70, false)];
    let list = apps.map(|(icon, name, pct, muted)| (icon, name.to_string(), pct, muted)).to_vec();
    let all = Osd { name: t("Gesamtlautstärke"), pct: Some(70), list, ..Default::default() };
    let compact = render_compact(&one, "Song title", 2.0);
    for (f, file) in [(render(&one, 2.0), "overlay"), (render(&all, 2.0), "overlay-list"), (compact, "overlay-compact")] {
        let Some(f) = f else { return };
        let len = (f.width * f.height * 4) as usize;
        let mut out = Vec::from(*b"BM");
        for n in [54 + len as u32, 0, 54, 40, f.width as u32, (-f.height) as u32, 1 | 32 << 16, 0, len as u32, 0, 0, 0, 0] {
            out.extend(n.to_le_bytes());
        }
        out.extend(unsafe { std::slice::from_raw_parts(f.pixels, len) });
        let _ = std::fs::write(format!("{folder}\\{file}.bmp"), out);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn long_app_list_is_cut_off() {
        let v = |n: usize| Osd { list: (1..=n).map(|i| (0, format!("App {i}"), i as i32 * 8 % 101, i == 2)).collect(), ..Default::default() };
        let height = |n| render(&v(n), 1.0).unwrap().height;
        assert_eq!([height(0), height(3), height(10), height(12)], [84, 178, 374, 374]);
    }
}
