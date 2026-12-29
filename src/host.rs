//! Everything that runs without the window: keyboard hook, tray icon and menu, overlay. One thread with its own
//! message loop, so drawing the window can never delay a key.
use crate::draw::{Align, Canvas, Rect, font, icon_font};
use crate::lang::t;
use crate::settings::{self, cfg};
use crate::theme::Theme;
use crate::{engine, hotkeys, osd, runlog, updater, util};
use std::cell::RefCell;
use std::collections::{HashMap, HashSet};
use std::sync::Mutex;
use std::sync::atomic::{AtomicBool, AtomicIsize, Ordering};
use std::time::{Duration, Instant};
use windows::Win32::Foundation::*;
use windows::Win32::Graphics::Gdi::{CreateSolidBrush, DeleteObject, MONITOR_DEFAULTTONEAREST, MonitorFromPoint};
use windows::Win32::System::LibraryLoader::GetModuleHandleW;
use windows::Win32::System::Threading::SetEvent;
use windows::Win32::UI::Controls::{DRAWITEMSTRUCT, MEASUREITEMSTRUCT, ODS_SELECTED};
use windows::Win32::UI::Input::KeyboardAndMouse::{VK_VOLUME_DOWN, VK_VOLUME_MUTE, VK_VOLUME_UP};
use windows::Win32::UI::Shell::*;
use windows::Win32::UI::WindowsAndMessaging::*;
use windows::core::{PCWSTR, PWSTR, w};

/// One overlay message. pct = None: only name and note.
#[derive(Default)]
pub struct Osd {
    pub icon: usize,
    pub name: String,
    pub pct: Option<i32>,
    pub muted: bool,
    pub note: Option<String>,
    /// The overlay appears on the monitor of this window.
    pub hwnd: isize,
    /// Also when the overlay is turned off (preview in the settings).
    pub force: bool,
    /// Shown below: icon, name, percent and muted of every changed app.
    pub list: Vec<(usize, String, i32, bool)>,
}

const WM_TRAY: u32 = WM_APP + 1;
const WM_OSD: u32 = WM_APP + 2; // lparam: Box<Osd>
const WM_UPDATE: u32 = WM_APP + 3; // lparam: Box<String>, the new version
const NIN_KEYSELECT: u32 = NIN_SELECT | NINF_KEY;
const TIMER_HOOK: usize = 1;
const TIMER_UPDATE: usize = 2;
const TIMER_ALIVE: usize = 3;

static HOST: AtomicIsize = AtomicIsize::new(0);
static SHOW: AtomicIsize = AtomicIsize::new(0);
static HOOK: AtomicIsize = AtomicIsize::new(0);
/// Set by the window: then it shows updates itself.
pub static WINDOW_OPEN: AtomicBool = AtomicBool::new(false);

pub fn hwnd() -> HWND {
    HWND(HOST.load(Ordering::Relaxed) as _)
}

pub fn hook_active() -> bool {
    HOOK.load(Ordering::Relaxed) != 0 || crate::demo::on()
}

/// The window listens to this event, a second start of the program sets it as well.
pub fn open_window() {
    let _ = unsafe { SetEvent(HANDLE(SHOW.load(Ordering::Relaxed) as _)) };
}

fn post<T>(msg: u32, data: T) {
    let p = Box::into_raw(Box::new(data));
    unsafe {
        if PostMessageW(Some(hwnd()), msg, WPARAM(0), LPARAM(p as isize)).is_err() {
            drop(Box::from_raw(p));
        }
    }
}

pub fn show_osd(v: Osd) {
    if v.force || cfg().osd {
        post(WM_OSD, v);
    }
}

pub fn update_found(version: String) {
    post(WM_UPDATE, version);
}

pub fn quit(reason: &str) -> ! {
    runlog::end(reason);
    let _saving = settings::SAVING.lock(); // not in the middle of writing the settings
    unsafe {
        let _ = Shell_NotifyIconW(NIM_DELETE, &tray_data());
    }
    std::process::exit(0)
}

/// Returns when the keyboard hook and the tray icon are ready.
pub fn start(show: HANDLE) {
    SHOW.store(show.0 as isize, Ordering::Relaxed);
    let (tx, rx) = std::sync::mpsc::channel();
    let run = move || unsafe {
        let class = WNDCLASSW { lpfnWndProc: Some(proc), lpszClassName: w!("FocusMixerHost"), ..Default::default() };
        RegisterClassW(&class);
        // a hidden normal window: message-only windows get neither the sign-out nor the "taskbar was created" message
        let hwnd = CreateWindowExW(WS_EX_TOOLWINDOW, class.lpszClassName, w!("Focus Mixer"), WS_POPUP, 0, 0, 0, 0, None, None, None, None);
        HOST.store(hwnd.expect("host window").0 as isize, Ordering::Relaxed);
        install_hook();
        add_tray_icon();
        let hwnd = Some(self::hwnd());
        SetTimer(hwnd, TIMER_HOOK, 5 * 60 * 1000, None);
        SetTimer(hwnd, TIMER_UPDATE, 12 * 60 * 60 * 1000, None); // the mixer usually runs for days
        SetTimer(hwnd, TIMER_ALIVE, 60 * 1000, None);
        if cfg().check_updates {
            updater::check(Duration::from_secs(4));
        }
        let _ = tx.send(());
        let mut msg = MSG::default();
        while GetMessageW(&mut msg, None, 0, 0).as_bool() {
            let _ = TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
    };
    std::thread::Builder::new().name("Tray".into()).spawn(run).expect("tray thread");
    let _ = rx.recv();
}

unsafe extern "system" fn proc(hwnd: HWND, msg: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    static TASKBAR_CREATED: std::sync::LazyLock<u32> = std::sync::LazyLock::new(|| unsafe { RegisterWindowMessageW(w!("TaskbarCreated")) });
    unsafe {
        match msg {
            WM_TIMER => match w.0 {
                TIMER_HOOK => install_hook(), // Windows sometimes drops low-level hooks silently
                TIMER_UPDATE if cfg().check_updates => updater::check(Duration::ZERO),
                TIMER_ALIVE => engine::post(|_| runlog::alive()),
                _ => {}
            },
            WM_OSD => osd::show(&Box::from_raw(l.0 as *mut Osd)),
            WM_UPDATE => update_balloon(*Box::from_raw(l.0 as *mut String)),
            WM_TRAY => match l.0 as u32 & 0xFFFF {
                NIN_SELECT | NIN_KEYSELECT | NIN_BALLOONUSERCLICK => open_window(), // the window then shows the update
                WM_CONTEXTMENU => menu(POINT { x: w.0 as i16 as i32, y: (w.0 >> 16) as i16 as i32 }),
                _ => {}
            },
            WM_MEASUREITEM => {
                measure_item(&mut *(l.0 as *mut MEASUREITEMSTRUCT));
                return LRESULT(1);
            }
            WM_DRAWITEM => {
                draw_item(&*(l.0 as *const DRAWITEMSTRUCT));
                return LRESULT(1);
            }
            WM_ENDSESSION if w.0 != 0 => runlog::end("Windows signed out or shut down"),
            _ if msg == *TASKBAR_CREATED => add_tray_icon(), // Explorer was restarted
            _ => return DefWindowProcW(hwnd, msg, w, l),
        }
    }
    LRESULT(0)
}

// ---------------------------------------------------------------- keyboard hook

struct Capture {
    action: usize,
    wrong_key: bool,
    until: Instant,
}
static CAPTURE: Mutex<Option<Capture>> = Mutex::new(None);

/// The shortcut being recorded: index in hotkeys::ACTIONS, and whether a volume key was pressed for it.
pub fn capture_info() -> Option<(usize, bool)> {
    let mut c = CAPTURE.lock().unwrap();
    if c.as_ref().is_some_and(|c| Instant::now() > c.until) {
        *c = None;
    }
    c.as_ref().map(|c| (c.action, c.wrong_key))
}

pub fn start_capture(action: usize) {
    *CAPTURE.lock().unwrap() = Some(Capture { action, wrong_key: false, until: Instant::now() + Duration::from_secs(20) });
}

pub fn cancel_capture() {
    *CAPTURE.lock().unwrap() = None;
}

fn install_hook() {
    if crate::demo::on() {
        return;
    }
    unsafe {
        let old = HOOK.load(Ordering::Relaxed);
        let module = GetModuleHandleW(None).unwrap_or_default();
        match SetWindowsHookExW(WH_KEYBOARD_LL, Some(hook), Some(module.into()), 0) {
            Ok(h) => HOOK.store(h.0 as isize, Ordering::Relaxed),
            Err(e) => return util::log(&format!("Keyboard hook failed: {e}")),
        }
        if old != 0 {
            let _ = UnhookWindowsHookEx(HHOOK(old as _));
        }
    }
}

thread_local!(static SWALLOW_UP: RefCell<HashSet<i32>> = RefCell::new(HashSet::new()));

unsafe extern "system" fn hook(code: i32, w: WPARAM, l: LPARAM) -> LRESULT {
    unsafe {
        if code >= 0 {
            let vk = (*(l.0 as *const KBDLLHOOKSTRUCT)).vkCode as i32;
            let down = matches!(w.0 as u32, WM_KEYDOWN | WM_SYSKEYDOWN);
            if on_key(vk, down) {
                return LRESULT(1);
            }
        }
        CallNextHookEx(None, code, w, l)
    }
}

/// Windows repeats a key that is held down. After a lost release (e.g. on the lock screen) the time decides.
fn is_repeat(vk: i32, down: bool) -> bool {
    thread_local!(static HELD: RefCell<HashMap<i32, Instant>> = RefCell::default());
    HELD.with_borrow_mut(|h| {
        if !down {
            h.remove(&vk);
            return false;
        }
        // the longest delay Windows offers before repeating is one second
        h.insert(vk, Instant::now()).is_some_and(|last| last.elapsed() < Duration::from_millis(1200))
    })
}

/// true = swallow the key
fn on_key(vk: i32, down: bool) -> bool {
    let repeat = is_repeat(vk, down);
    // also swallow the release of a key we swallowed
    if !down && SWALLOW_UP.with_borrow_mut(|s| s.remove(&vk)) {
        return true;
    }
    let swallow = |mods| {
        SWALLOW_UP.with_borrow_mut(|s| s.insert(vk));
        hotkeys::mask_menu(mods);
        true
    };
    if down && !hotkeys::is_modifier(vk) && vk != 0xE8 && capture_info().is_some() {
        let mods = hotkeys::current_mods();
        record(vk, mods);
        return swallow(mods);
    }

    let c = cfg().clone();
    let (up, quieter, mute) = (VK_VOLUME_UP.0 as i32, VK_VOLUME_DOWN.0 as i32, VK_VOLUME_MUTE.0 as i32);
    let fg = || unsafe { GetForegroundWindow() }.0 as isize;
    // a volume wheel and louder/quieter keys send the same keys; swallowed, so the Windows volume stays untouched
    if (c.intercept && (vk == up || vk == quieter)) || (c.mute_key && vk == mute) {
        // holding the mute key must not switch on and off again and again
        if down && !(repeat && vk == mute) {
            let others = c.ctrl_others && hotkeys::current_mods() == hotkeys::CTRL;
            send(vk, fg(), false, others);
        }
        return true;
    }
    if down && c.hotkeys().iter().any(|k| hotkeys::parse(k).is_some_and(|k| k.1 == vk)) {
        let mods = hotkeys::current_mods();
        if let Some((action, others)) = hotkeys::find(c.hotkeys(), vk, mods, c.ctrl_others) {
            match action {
                2.. if repeat => {} // mute and output device: once per press
                3 => {
                    *runlog::LAST_KEY.lock().unwrap() = util::now();
                    let hwnd = fg();
                    engine::post(move |e| e.next_output(hwnd));
                }
                a => send([up, quieter, mute][a], fg(), true, others),
            }
            return swallow(mods);
        }
    }
    false
}

fn send(vk: i32, hwnd: isize, shortcut: bool, others: bool) {
    *runlog::LAST_KEY.lock().unwrap() = util::now();
    let vk = windows::Win32::UI::Input::KeyboardAndMouse::VIRTUAL_KEY(vk as u16);
    engine::post(move |e| e.on_key(vk, hwnd, shortcut, others));
}

// runs inside the hook: the file is written afterwards
fn record(vk: i32, mods: i32) {
    let mut capture = CAPTURE.lock().unwrap();
    let Some(c) = capture.as_mut() else { return };
    if hotkeys::is_volume_key(vk) {
        c.wrong_key = true;
        return;
    }
    let action = c.action;
    *capture = None;
    if vk == 0x1B && mods == 0 {
        return; // Esc = cancel
    }
    let value = format!("{mods}:{vk}");
    for (i, k) in cfg().hotkeys_mut().into_iter().enumerate() {
        if i == action {
            *k = value.clone();
        } else if *k == value {
            k.clear(); // one key does one thing
        }
    }
    engine::post(|_| settings::save());
}

// ---------------------------------------------------------------- tray icon and menu

fn tray_data() -> NOTIFYICONDATAW {
    NOTIFYICONDATAW {
        cbSize: size_of::<NOTIFYICONDATAW>() as u32,
        hWnd: hwnd(),
        uID: 1,
        uCallbackMessage: WM_TRAY,
        ..Default::default()
    }
}

fn copy_text(to: &mut [u16], s: &str) {
    let max = to.len() - 1;
    for (a, b) in to[..max].iter_mut().zip(s.encode_utf16()) {
        *a = b;
    }
}

/// The program icon in the size Windows wants for this metric.
pub fn app_icon(metric: SYSTEM_METRICS_INDEX) -> HICON {
    unsafe {
        let size = GetSystemMetrics(metric);
        let module = GetModuleHandleW(None).unwrap_or_default();
        LoadImageW(Some(module.into()), PCWSTR(1 as _), IMAGE_ICON, size, size, LR_DEFAULTCOLOR).map(|h| HICON(h.0)).unwrap_or_default()
    }
}

fn add_tray_icon() {
    let mut d = tray_data();
    d.uFlags = NIF_ICON | NIF_MESSAGE | NIF_TIP | NIF_SHOWTIP;
    d.hIcon = app_icon(SM_CXSMICON);
    d.Anonymous.uVersion = NOTIFYICON_VERSION_4;
    copy_text(&mut d.szTip, crate::TITLE);
    unsafe {
        let _ = Shell_NotifyIconW(NIM_DELETE, &d); // it can still be there: the message also comes after a change of the scaling
        // right after sign-in the taskbar may not be ready yet; it then sends "TaskbarCreated" when it is
        if !Shell_NotifyIconW(NIM_ADD, &d).as_bool() {
            util::log("Tray icon could not be added yet");
        }
        let _ = Shell_NotifyIconW(NIM_SETVERSION, &d);
        let _ = DestroyIcon(d.hIcon);
    }
}

fn update_balloon(version: String) {
    thread_local!(static NOTIFIED: RefCell<String> = const { RefCell::new(String::new()) });
    if NOTIFIED.replace(version.clone()) == version || WINDOW_OPEN.load(Ordering::Relaxed) {
        return;
    }
    let mut d = tray_data();
    d.uFlags = NIF_INFO;
    d.dwInfoFlags = NIIF_INFO;
    copy_text(&mut d.szInfoTitle, &t("Update verfügbar"));
    copy_text(&mut d.szInfo, &t("Focus Mixer {0} ist da. Klicke hier, um es zu installieren.").replace("{0}", &version));
    let _ = unsafe { Shell_NotifyIconW(NIM_MODIFY, &d) };
}

/// Starts with what screen readers need to read a self-drawn menu item.
#[repr(C)]
struct MenuItem {
    signature: u32,
    len: u32,
    ptr: PWSTR,
    wide: Vec<u16>,
    text: String,
    bold: bool,
    checked: bool,
}

struct MenuLook {
    theme: Theme,
    scale: f32,
}
thread_local!(static LOOK: RefCell<Option<MenuLook>> = const { RefCell::new(None) });

fn menu(at: POINT) {
    let items: Vec<Box<MenuItem>> = [(t("Mixer öffnen"), true, false), (t("Focus Mixer deaktivieren"), false, !cfg().intercept), (t("Beenden"), false, false)]
        .into_iter()
        .map(|(text, bold, checked)| {
            let mut wide: Vec<u16> = text.encode_utf16().chain([0]).collect();
            Box::new(MenuItem { signature: 0xAA0DF00D, len: wide.len() as u32 - 1, ptr: PWSTR(wide.as_mut_ptr()), wide, text, bold, checked })
        })
        .collect();
    let theme = Theme::current();
    let scale = osd::monitor_info(unsafe { MonitorFromPoint(at, MONITOR_DEFAULTTONEAREST) }).1;
    LOOK.set(Some(MenuLook { theme, scale }));
    let chosen = unsafe {
        let Ok(menu) = CreatePopupMenu() else { return };
        for (i, it) in items.iter().enumerate() {
            if i == 2 {
                let _ = AppendMenuW(menu, MF_OWNERDRAW | MF_DISABLED, 0, PCWSTR::null()); // separator
            }
            let checked = if it.checked { MF_CHECKED } else { MF_UNCHECKED };
            let _ = AppendMenuW(menu, MF_OWNERDRAW | checked, i + 1, PCWSTR(&**it as *const MenuItem as _));
        }
        let c = theme.card();
        let brush = CreateSolidBrush(COLORREF((c & 0xFF) << 16 | c & 0xFF00 | c >> 16 & 0xFF));
        let info = MENUINFO {
            cbSize: size_of::<MENUINFO>() as u32,
            fMask: MIM_BACKGROUND | MIM_STYLE,
            dwStyle: MNS_NOCHECK,
            hbrBack: brush,
            ..Default::default()
        };
        let _ = SetMenuInfo(menu, &info);
        let _ = SetForegroundWindow(hwnd()); // otherwise the menu stays open when clicking elsewhere
        let r = TrackPopupMenuEx(menu, (TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_BOTTOMALIGN).0, at.x, at.y, hwnd(), None);
        let _ = DestroyMenu(menu);
        let _ = DeleteObject(brush.into());
        r.0
    };
    LOOK.set(None);
    match chosen {
        1 => open_window(),
        2 => settings::change(|c| c.intercept = !c.intercept),
        3 => quit("quit by the user"),
        _ => {}
    }
}

unsafe fn measure_item(m: &mut MEASUREITEMSTRUCT) {
    LOOK.with_borrow(|l| {
        let Some(l) = l else { return };
        let s = l.scale;
        if m.itemData == 0 {
            m.itemHeight = (9.0 * s) as u32;
            return;
        }
        let it = unsafe { &*(m.itemData as *const MenuItem) };
        let mut px = [0u8; 4];
        let c = unsafe { Canvas::on_pixels(1, 1, crate::draw::PREMULTIPLIED, px.as_mut_ptr()) };
        let w = c.text(&it.text, font(), 14.0 * s, it.bold, Rect(0.0, 0.0, 4000.0, 100.0), Align::Left, None);
        m.itemWidth = (w + 64.0 * s) as u32;
        m.itemHeight = (36.0 * s) as u32;
    });
}

unsafe fn draw_item(d: &DRAWITEMSTRUCT) {
    LOOK.with_borrow(|l| {
        let Some(MenuLook { theme, scale: s }) = l else { return };
        let r = d.rcItem;
        let (x, y, w, h) = (r.left as f32, r.top as f32, (r.right - r.left) as f32, (r.bottom - r.top) as f32);
        let c = Canvas::on_dc(d.hDC);
        c.fill(Rect(x - 1.0, y - 1.0, w + 2.0, h + 2.0), 0.1, theme.card());
        if d.itemData == 0 {
            return c.fill(Rect(x + 8.0 * s, y + h / 2.0, w - 16.0 * s, s.max(1.0)), 0.1, theme.line());
        }
        let it = unsafe { &*(d.itemData as *const MenuItem) };
        if d.itemState.0 & ODS_SELECTED.0 != 0 {
            c.fill(Rect(x + 3.0 * s, y + s, w - 6.0 * s, h - 2.0 * s), 7.0 * s, theme.hover());
        }
        if it.checked {
            c.text("\u{E73E}", icon_font(), 13.0 * s, false, Rect(x + 8.0 * s, y, 24.0 * s, h), Align::Center, Some(theme.accent));
        }
        c.text(&it.text, font(), 14.0 * s, it.bold, Rect(x + 36.0 * s, y, w - 40.0 * s, h), Align::Left, Some(theme.text()));
    });
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn held_key_counts_once() {
        assert_eq!([is_repeat(1, true), is_repeat(1, true), is_repeat(2, true)], [false, true, false]);
        assert_eq!([is_repeat(1, false), is_repeat(1, true)], [false, false], "a new press after the release");
    }
}
