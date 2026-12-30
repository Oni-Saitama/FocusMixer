//! The mixer window (ui/app.slint): shows what the audio thread reports and passes on what the user does.
//! It only exists while it is open; closing it gives its memory back.
use crate::engine::{self, AppState, Levels, State};
use crate::hotkeys;
use crate::lang::{self, t};
use crate::settings::{self, cfg};
use crate::theme::{Argb, Theme as Colors};
use crate::updater::{self, Status};
use crate::{demo, draw, host, osd, runlog, util};
use slint::winit_030::{CustomApplicationHandler, EventResult, WinitWindowAccessor, winit};
use slint::{Color, ComponentHandle, Image, Model, ModelRc, Rgba8Pixel, SharedPixelBuffer, SharedString, Timer, TimerMode, VecModel};
use std::cell::{Cell, RefCell};
use std::collections::HashMap;
use std::rc::Rc;
use std::sync::atomic::Ordering;
use std::time::{Duration, Instant};
use windows::Win32::Foundation::{HANDLE, HWND, LPARAM, POINT, WPARAM};
use windows::Win32::Graphics::Dwm::{DWMWA_CAPTION_COLOR, DWMWA_USE_IMMERSIVE_DARK_MODE, DwmSetWindowAttribute};
use windows::Win32::Graphics::Gdi::{MONITOR_DEFAULTTOPRIMARY, MonitorFromPoint};
use windows::Win32::System::ProcessStatus::EmptyWorkingSet;
use windows::Win32::System::Threading::{GetCurrentProcess, INFINITE, WaitForSingleObject};
use windows::Win32::UI::WindowsAndMessaging::*;

slint::include_modules!();

const SPEAKER: &str = "\u{E7F5}";

struct Ui {
    win: MainWindow,
    apps: Rc<VecModel<AppRow>>,
    levels: Rc<VecModel<f32>>,
    /// Target level and shown level per app: rises fast, falls smoothly.
    shown: RefCell<HashMap<String, f32>>,
    last_levels: Cell<Instant>,
    changes: Cell<u32>,
    images: RefCell<HashMap<usize, Image>>,
    /// Values the user is changing right now: what the audio thread reports is older than that.
    held: RefCell<HashMap<String, Instant>>,
    pending_output: RefCell<Option<(String, Instant)>>,
    colors: Cell<Option<Colors>>,
    lang: RefCell<String>,
    later: RefCell<String>, // update dismissed with "Later" for this version, until the window is closed
    timers: [Timer; 2],
    icons: [HICON; 2],
}

impl Drop for Ui {
    fn drop(&mut self) {
        for i in self.icons {
            let _ = unsafe { DestroyIcon(i) };
        }
    }
}

thread_local!(static UI: RefCell<Option<Rc<Ui>>> = const { RefCell::new(None) });

fn ui() -> Option<Rc<Ui>> {
    UI.with_borrow(|u| u.clone())
}

/// winit listens to raw keyboard input. While it does, Windows does not call the keyboard hook of this program when
/// its own window is in front: the volume wheel and recording a shortcut would not work there.
struct NoRawInput;

impl CustomApplicationHandler for NoRawInput {
    fn resumed(&mut self, event_loop: &winit::event_loop::ActiveEventLoop) -> EventResult {
        event_loop.listen_device_events(winit::event_loop::DeviceEvents::Never);
        EventResult::Propagate
    }
}

/// Runs the user interface; called when the window is opened for the first time and never returns before the end.
pub fn run(show: HANDLE) {
    let show = show.0 as isize;
    let backend = slint::BackendSelector::new().backend_name("winit".into()).renderer_name("software".into());
    if let Err(e) = backend.with_winit_custom_application_handler(NoRawInput).select() {
        util::log(&format!("Window: {e}"));
    }
    slint::invoke_from_event_loop(open).expect("event loop");
    std::thread::spawn(move || {
        while unsafe { WaitForSingleObject(HANDLE(show as _), INFINITE) }.0 == 0 {
            let _ = slint::invoke_from_event_loop(open);
        }
    });
    if let Err(e) = slint::run_event_loop_until_quit() {
        util::log(&format!("Window: {e}"));
        host::quit("the window could not be shown, see error.log");
    }
}

fn open() {
    if ui().is_none() {
        match create() {
            Ok(u) => UI.set(Some(Rc::new(u))),
            Err(e) => return util::log(&format!("Window: {e}")),
        }
        let u = ui().unwrap();
        u.apply_colors();
        u.place();
        if let Err(e) = u.win.show() {
            UI.set(None);
            return util::log(&format!("Window: {e}"));
        }
        host::WINDOW_OPEN.store(true, Ordering::Relaxed);
        poll();
    }
    if let Some(h) = ui().and_then(|u| u.hwnd()) {
        unsafe {
            if IsIconic(h).as_bool() {
                let _ = ShowWindow(h, SW_RESTORE);
            }
            let _ = SetForegroundWindow(h);
        }
    }
}

fn close() {
    host::WINDOW_OPEN.store(false, Ordering::Relaxed);
    runlog::write("Window closed, running in the tray");
    let Some(u) = UI.take() else { return };
    u.timers.iter().for_each(Timer::stop);
    let _ = u.win.hide();
    host::cancel_capture();
    drop(u);
    Timer::single_shot(Duration::from_millis(500), || {
        if ui().is_none() {
            let _ = unsafe { EmptyWorkingSet(GetCurrentProcess()) };
        }
    });
}

/// Something for the audio thread to do; the demo leaves the real volumes alone.
fn audio(f: impl FnOnce(&mut engine::Engine) + Send + 'static) {
    if !demo::on() {
        engine::post(f);
    }
}

fn create() -> Result<Ui, slint::PlatformError> {
    let win = MainWindow::new()?;
    let (apps, levels) = (Rc::new(VecModel::default()), Rc::new(VecModel::default()));
    let api = win.global::<Api>();
    api.set_apps(ModelRc::from(apps.clone()));
    api.set_levels(ModelRc::from(levels.clone()));
    api.set_version(crate::VERSION.into());

    let tr = win.global::<Tr>();
    // some explanations are written as the continuation of their title
    tr.on_lookup(|s, _| {
        let text = t(&s);
        let Some(rest) = text.strip_prefix("– ") else { return text.into() };
        let mut chars = rest.chars();
        let first: String = chars.next().into_iter().flat_map(char::to_uppercase).collect();
        (first + chars.as_str()).into()
    });
    tr.on_fill(|s, name, value| s.replace(&format!("{{{name}}}"), &value).into());

    api.on_set_volume(|key, v| {
        change(&key, |a| a.volume = v);
        // while dragging many values arrive: only the newest one per app is applied
        thread_local!(static LATEST: RefCell<HashMap<String, std::sync::Arc<std::sync::atomic::AtomicI32>>> = RefCell::default());
        let latest = LATEST.with_borrow_mut(|l| l.entry(key.to_string()).or_default().clone());
        latest.store(v + 1, Ordering::SeqCst);
        let key = key.to_string();
        audio(move |e| match latest.swap(0, Ordering::SeqCst) {
            0 => {}
            v => e.set_volume(&key, v - 1),
        });
    });
    api.on_set_mute(|key, on| {
        change(&key, |a| a.muted = on);
        audio(move |e| e.set_mute_key(&key, on));
    });
    api.on_set_lock(|key, on| {
        change(&key, |a| a.locked = on);
        audio(move |e| e.set_lock(&key, on));
    });
    api.on_set_bool(|key, on| {
        match key.as_str() {
            "keepMaster" => audio(move |e| e.set_keep_master(on)),
            "autostart" => settings::set_autostart(on),
            k => settings::change(|c| match k {
                "intercept" => c.intercept = on,
                "muteKey" => c.mute_key = on,
                "unmute" => c.unmute_on_change = on,
                "ctrlOthers" => c.ctrl_others = on,
                "silentOthers" => c.silent_others = on,
                "osd" => c.osd = on,
                "osdList" => c.osd_list = on,
                "openOnStart" => c.open_on_start = on,
                "checkUpdates" => c.check_updates = on,
                _ => {}
            }),
        }
        if key == "checkUpdates" && on {
            updater::check(Duration::ZERO);
        }
        poll();
    });
    api.on_set_text(|key, v| {
        settings::change(|c| match key.as_str() {
            "step" => c.step = v.parse().unwrap_or(5),
            "osdPos" => c.osd_pos = v.into(),
            "osdStyle" => c.osd_style = v.into(),
            "design" => c.design = v.into(),
            "language" => c.language = v.into(),
            _ => {}
        });
        if key == "language" {
            let choice = cfg().language.clone();
            lang::set(&choice);
        }
        poll();
    });
    api.on_set_output(|id| {
        let id = id.to_string();
        if let Some(u) = ui() {
            u.pending_output.replace(Some((id.clone(), Instant::now() + Duration::from_secs(3))));
        }
        audio(move |e| _ = e.set_output(&id));
        poll();
    });
    api.on_set_cycle(set_cycle);
    api.on_capture(|action, on| {
        match hotkeys::ACTIONS.iter().position(|a| action == *a) {
            Some(i) if on => host::start_capture(i),
            _ => host::cancel_capture(),
        }
        poll();
    });
    api.on_clear_hotkey(|action| {
        if let Some(i) = hotkeys::ACTIONS.iter().position(|a| action == *a) {
            settings::change(|c| c.hotkeys_mut()[i].clear());
        }
        poll();
    });
    api.on_test_osd(|| {
        let hwnd = ui().and_then(|u| u.hwnd()).map_or(0, |h| h.0 as isize);
        engine::post(move |e| e.test_osd(hwnd));
    });
    api.on_clear_log(|| {
        audio(|e| e.clear_log());
        poll();
    });
    api.on_quit(|| host::quit("quit by the user"));
    api.on_check_update(|| {
        if updater::state().status == Status::Available {
            if let Some(u) = ui() {
                u.later.take();
            }
        } else {
            updater::check(Duration::ZERO);
        }
        poll();
    });
    api.on_install_update(|| {
        if !demo::on() {
            updater::install();
        }
    });
    api.on_open_release(|| _ = util::shell_open(&updater::state().page, ""));
    api.on_dismiss_update(|| {
        if let Some(u) = ui() {
            u.later.replace(updater::state().latest.unwrap_or_default());
            u.win.global::<Api>().set_dialog("".into());
        }
    });
    win.window().on_close_requested(|| {
        // not from inside the event of the window that is about to go
        let _ = slint::invoke_from_event_loop(close);
        slint::CloseRequestResponse::KeepWindowShown
    });

    let timers = [Timer::default(), Timer::default()];
    timers[0].start(TimerMode::Repeated, Duration::from_millis(300), poll);
    timers[1].start(TimerMode::Repeated, Duration::from_millis(33), poll_levels);
    Ok(Ui {
        win,
        apps,
        levels,
        shown: RefCell::default(),
        last_levels: Cell::new(Instant::now()),
        changes: Cell::new(0),
        images: RefCell::default(),
        held: RefCell::default(),
        pending_output: RefCell::default(),
        colors: Cell::new(None),
        lang: RefCell::default(),
        later: RefCell::default(),
        timers,
        icons: [host::app_icon(SM_CXSMICON), host::app_icon(SM_CXICON)],
    })
}

/// Shows a change by the user at once, and keeps it until the audio thread has caught up.
fn change(key: &str, f: impl Fn(&mut AppRow)) {
    let Some(u) = ui() else { return };
    u.held.borrow_mut().insert(key.into(), Instant::now() + Duration::from_millis(800));
    let api = u.win.global::<Api>();
    let mut row = AppRow::default();
    match key {
        "@master" => {
            f(&mut row);
            api.set_master(row.volume);
        }
        "@focus" => {
            let mut h = api.get_hero();
            (row.volume, row.muted, row.locked) = (h.volume, h.muted, h.locked);
            f(&mut row);
            (h.volume, h.muted, h.locked) = (row.volume, row.muted, row.locked);
            api.set_hero(h);
        }
        _ => {
            if let Some((i, mut row)) = u.apps.iter().enumerate().find(|(_, r)| r.key == key) {
                f(&mut row);
                u.apps.set_row_data(i, row);
            }
        }
    }
}

fn set_cycle(id: SharedString, on: bool) {
    let Some(u) = ui() else { return };
    let shown: Vec<Choice> = u.win.global::<Api>().get_cycle().iter().collect();
    settings::change(|c| c.cycle_devices = next_cycle(&shown.iter().map(|d| (d.id.as_str(), d.checked)).collect::<Vec<_>>(), &c.cycle_devices, &id, on));
    poll();
}

/// The new device choice for the shortcut. At least one device stays chosen; all = empty list, so devices that are
/// plugged in later take part; chosen devices that are unplugged right now stay chosen.
fn next_cycle(shown: &[(&str, bool)], saved: &[String], id: &str, on: bool) -> Vec<String> {
    let chosen: Vec<String> = shown.iter().filter(|(d, c)| if *d == id { on } else { *c }).map(|d| d.0.to_string()).collect();
    if chosen.is_empty() {
        return saved.to_vec();
    }
    if chosen.len() == shown.len() {
        return vec![];
    }
    let unplugged = saved.iter().filter(|s| shown.iter().all(|d| d.0 != *s)).cloned();
    chosen.into_iter().chain(unplugged).collect()
}

fn poll() {
    engine::post(|e| {
        let s = if demo::on() { demo::state() } else { e.state() };
        let _ = slint::invoke_from_event_loop(move || {
            if let Some(u) = ui() {
                u.render(s);
            }
        });
    });
}

fn poll_levels() {
    if ui().and_then(|u| u.hwnd()).is_some_and(|h| unsafe { IsIconic(h) }.as_bool()) {
        return;
    }
    engine::post(|e| {
        let l = if demo::on() { demo::levels() } else { e.levels() };
        let _ = slint::invoke_from_event_loop(move || {
            if let Some(u) = ui() {
                u.render_levels(l);
            }
        });
    });
}

fn color(c: Argb) -> Color {
    Color::from_argb_encoded(c)
}

/// The choices of a drop-down list; the model is only replaced when something changed, so an open list stays usable.
fn update_model<T: Clone + PartialEq + 'static>(old: ModelRc<T>, new: Vec<T>, set: impl FnOnce(ModelRc<T>)) {
    if old.row_count() != new.len() || old.iter().zip(&new).any(|(a, b)| a != *b) {
        set(ModelRc::new(VecModel::from(new)));
    }
}

impl Ui {
    fn hwnd(&self) -> Option<HWND> {
        use raw_window_handle::{HasWindowHandle, RawWindowHandle};
        self.win.window().with_winit_window(|w| match w.window_handle().map(|h| h.as_raw()) {
            Ok(RawWindowHandle::Win32(h)) => Some(HWND(h.hwnd.get() as _)),
            _ => None,
        })?
    }

    fn is_held(&self, key: &str) -> bool {
        self.held.borrow().get(key).is_some_and(|t| *t > Instant::now())
    }

    /// Centered on the main monitor.
    fn place(&self) {
        let (area, scale) = osd::monitor_info(unsafe { MonitorFromPoint(POINT::default(), MONITOR_DEFAULTTOPRIMARY) });
        let (aw, ah) = (area.right - area.left, area.bottom - area.top);
        let (w, h) = ((1180.0 * scale) as i32, (800.0 * scale) as i32);
        let title_bar = (32.0 * scale) as i32;
        let (w, h) = (w.min(aw), h.min(ah - title_bar));
        self.win.window().set_size(slint::PhysicalSize::new(w as u32, h as u32));
        self.win.window().set_position(slint::PhysicalPosition::new(area.left + (aw - w) / 2, area.top + (ah - h - title_bar) / 2));
    }

    fn apply_colors(&self) {
        let c = Colors::current();
        let theme = self.win.global::<Theme>();
        if self.colors.get() != Some(c) {
            theme.set_dark(c.dark);
            theme.set_accent(color(c.accent));
            theme.set_accent_hover(color(c.accent_hover));
            theme.set_accent_text(color(c.accent_text));
            theme.set_icon_font(draw::icon_font().into());
        }
        // the title bar in the color of the window (Windows 10 only knows light and dark)
        if let Some(h) = self.hwnd()
            && self.colors.replace(Some(c)) != Some(c)
        {
            let dark = c.dark as i32;
            let p = c.page();
            let caption = (p & 0xFF) << 16 | p & 0xFF00 | p >> 16 & 0xFF;
            unsafe {
                let _ = DwmSetWindowAttribute(h, DWMWA_USE_IMMERSIVE_DARK_MODE, &dark as *const _ as _, 4);
                let _ = DwmSetWindowAttribute(h, DWMWA_CAPTION_COLOR, &caption as *const _ as _, 4);
                for (kind, icon) in [ICON_SMALL, ICON_BIG].into_iter().zip(&self.icons) {
                    SendMessageW(h, WM_SETICON, Some(WPARAM(kind as usize)), Some(LPARAM(icon.0 as isize)));
                }
            }
        }
    }

    fn image(&self, id: usize) -> (Image, bool) {
        if let Some(i) = self.images.borrow().get(&id) {
            return (i.clone(), true);
        }
        let Some(i) = engine::icon(id) else { return (Image::default(), false) };
        let img = Image::from_rgba8(SharedPixelBuffer::<Rgba8Pixel>::clone_from_slice(&i.rgba, i.width, i.height));
        self.images.borrow_mut().insert(id, img.clone());
        (img, true)
    }

    fn render(&self, s: State) {
        self.apply_colors();
        let code = lang::code();
        if self.lang.replace(code.clone()) != code {
            let tr = self.win.global::<Tr>();
            tr.set_lang(tr.get_lang() + 1);
        }
        self.render_apps(&s);
        self.render_devices(&s);
        self.render_settings();
        self.render_update();
        let log = s
            .log
            .iter()
            .map(|l| {
                let (icon, has_icon) = self.image(l.icon);
                LogRow { time: l.time.as_str().into(), name: l.name.as_str().into(), icon, has_icon, kind: l.kind.into(), from: l.from, to: l.to, muted: l.muted }
            })
            .collect();
        let api = self.win.global::<Api>();
        update_model(api.get_log(), log, |m| api.set_log(m));
    }

    fn render_apps(&self, s: &State) {
        let api = self.win.global::<Api>();
        let mut hero = Hero::default();
        if let Some(f) = &s.focus {
            let (icon, has_icon) = self.image(f.icon);
            hero = Hero {
                known: true,
                has_audio: f.has_audio,
                name: f.name.as_str().into(),
                icon,
                has_icon,
                volume: f.volume,
                muted: f.muted,
                active: f.active,
                locked: f.locked,
            };
        }
        if self.is_held("@focus") {
            let old = api.get_hero();
            (hero.volume, hero.muted, hero.locked) = (old.volume, old.muted, old.locked);
        }
        if hero != api.get_hero() {
            api.set_hero(hero);
        }

        let row = |a: &AppState| {
            let (icon, has_icon) = self.image(a.icon);
            AppRow {
                key: a.key.as_str().into(),
                name: a.name.as_str().into(),
                icon,
                has_icon,
                volume: a.volume,
                muted: a.muted,
                active: a.active,
                focused: a.focused,
                locked: a.locked,
                system: a.system,
                lockable: !a.key.starts_with("pid:"), // nothing to recognize it by after a restart
            }
        };
        let mut rows: Vec<AppRow> = s.apps.iter().map(row).collect();
        let same = self.apps.iter().map(|r| r.key).eq(rows.iter().map(|r| r.key.clone()));
        // a slider that is being dragged must not suddenly belong to another app
        if !same && self.apps.iter().any(|r| self.is_held(&r.key)) {
            return;
        }
        for (i, r) in rows.iter_mut().enumerate().filter(|_| same) {
            let old = self.apps.row_data(i).unwrap();
            if self.is_held(&r.key) {
                (r.volume, r.muted, r.locked) = (old.volume, old.muted, old.locked);
            }
            if *r != old {
                self.apps.set_row_data(i, r.clone());
            }
        }
        if !same {
            self.levels.set_vec(rows.iter().map(|r| self.shown.borrow().get(r.key.as_str()).copied().unwrap_or(0.0)).collect::<Vec<_>>());
            self.apps.set_vec(rows);
        }
    }

    fn render_levels(&self, l: Levels) {
        // a volume was changed (wheel, keys, shortcut): fetch the full state now
        if self.changes.replace(l.changes) != l.changes {
            poll();
        }
        let dt = self.last_levels.replace(Instant::now()).elapsed().as_secs_f32().min(0.1);
        let mut shown = self.shown.borrow_mut();
        let mut next = |key: &str, peak: f32| {
            let target = peak.clamp(0.0, 1.0).sqrt();
            let cur = shown.entry(key.into()).or_default();
            *cur = if target > *cur { *cur + (target - *cur) * (dt * 35.0).min(1.0) } else { target.max(*cur - dt * 1.4) };
            (*cur * 200.0).round() / 200.0 // steps of half a percent: nothing is drawn for less
        };
        let api = self.win.global::<Api>();
        api.set_hero_level(next("@focus", l.focus));
        for (i, r) in self.apps.iter().enumerate() {
            let peak = l.apps.iter().find(|a| a.0 == r.key.as_str()).map_or(0.0, |a| a.1);
            let v = next(&r.key, peak);
            if self.levels.row_data(i).is_some_and(|old| old != v) {
                self.levels.set_row_data(i, v);
            }
        }
    }

    fn render_devices(&self, s: &State) {
        let api = self.win.global::<Api>();
        if !self.is_held("@master") {
            api.set_master(s.volume);
        }
        api.set_has_output(s.available);
        let mut pending = self.pending_output.borrow_mut();
        if pending.as_ref().is_some_and(|(id, until)| Instant::now() > *until || s.devices.iter().any(|d| d.default && d.id == *id)) {
            *pending = None;
        }
        let glyph = |kind: &str| match kind {
            "speaker" => SPEAKER,
            "headphones" => "\u{E7F6}",
            "display" => "\u{E7F4}",
            _ => "\u{E767}",
        };
        let is_current = |d: &engine::Device| pending.as_ref().map_or(d.default, |p| p.0 == d.id);
        let current = s.devices.iter().find(|d| is_current(d));
        let name = current.map(|d| d.name.clone()).or(s.device.clone().filter(|_| s.available)).unwrap_or_else(|| t("Kein Ausgabegerät"));
        api.set_device(name.into());
        api.set_device_icon(current.map_or(SPEAKER, |d| glyph(d.kind)).into());

        let choice = |d: &engine::Device, checked| Choice { id: d.id.as_str().into(), text: d.name.as_str().into(), icon: glyph(d.kind).into(), checked };
        let c = cfg().clone();
        update_model(api.get_devices(), s.devices.iter().map(|d| choice(d, is_current(d))).collect(), |m| api.set_devices(m));
        let cycle: Vec<Choice> = s.devices.iter().map(|d| choice(d, c.cycles(&d.id))).collect();
        let n = cycle.iter().filter(|d| d.checked).count();
        let text = if n == cycle.len() { t("Alle Geräte") } else { t("{n} von {m}").replace("{n}", &n.to_string()).replace("{m}", &cycle.len().to_string()) };
        api.set_cycle_text(text.into());
        update_model(api.get_cycle(), cycle, |m| api.set_cycle(m));
    }

    fn render_settings(&self) {
        let api = self.win.global::<Api>();
        let c = cfg().clone();
        api.set_keys_active(host::hook_active() && (c.intercept || c.mute_key));

        let mut languages = vec![Choice { id: "auto".into(), text: t("Automatisch").into(), checked: c.language == "auto", ..Default::default() }];
        // the names never change: only read them from the translation file when the choice did
        if api.get_languages().row_count() == 0 || api.get_languages().iter().any(|l| l.checked != (l.id == c.language.as_str()) || l.id == "auto" && l.text != languages[0].text) {
            languages.extend(lang::languages().into_iter().map(|(id, name)| Choice { checked: id == c.language, id: id.into(), text: name.into(), ..Default::default() }));
            api.set_languages(ModelRc::new(VecModel::from(languages)));
        }
        let language = api.get_languages().iter().find(|l| l.checked).map(|l| l.text).unwrap_or_default();
        let options = Options {
            step: c.step,
            intercept: c.intercept,
            mute_key: c.mute_key,
            unmute: c.unmute_on_change,
            ctrl_others: c.ctrl_others,
            silent_others: c.silent_others,
            keep_master: c.keep_master || demo::on(),
            osd: c.osd,
            osd_list: c.osd_list,
            osd_pos: c.osd_pos.as_str().into(),
            osd_style: c.osd_style.as_str().into(),
            open_on_start: c.open_on_start,
            autostart: settings::autostart(),
            language,
            check_updates: c.check_updates,
            design: c.design.as_str().into(),
        };
        if options != api.get_options() {
            api.set_options(options);
        }

        let capture = host::capture_info();
        let old = api.get_hotkeys();
        let rows: Vec<HotkeyRow> = c
            .hotkeys()
            .iter()
            .enumerate()
            .map(|(i, k)| {
                let parts: Vec<SharedString> = hotkeys::parts(k).into_iter().map(Into::into).collect();
                let capturing = capture.is_some_and(|c| c.0 == i);
                // models are compared by identity: keep the old one when the keys are the same
                let before = old.row_data(i).map(|r| r.parts).filter(|p| p.iter().eq(parts.iter().cloned()));
                HotkeyRow {
                    action: hotkeys::ACTIONS[i].into(),
                    parts: before.unwrap_or_else(|| ModelRc::new(VecModel::from(parts))),
                    capturing,
                    error: capturing && capture.is_some_and(|c| c.1),
                    warn: !capturing && hotkeys::parse(k).is_some_and(|(mods, vk)| hotkeys::blocks_typing(mods, vk)),
                }
            })
            .collect();
        update_model(old, rows, |m| api.set_hotkeys(m));
    }

    fn render_update(&self) {
        let api = self.win.global::<Api>();
        let u = updater::state();
        let latest = u.latest.clone().unwrap_or_default();
        let downloading = || t("Wird heruntergeladen … {p} %").replace("{p}", &u.progress.to_string());
        let text = match u.status {
            Status::Idle => crate::TITLE.into(),
            Status::Checking => t("Suche nach Updates …"),
            Status::UpToDate => t("Du hast die neueste Version."),
            Status::Available => t("Update auf {v} verfügbar").replace("{v}", &latest),
            Status::Downloading => downloading(),
            Status::Restarting => t("Wird neu gestartet …"),
            Status::SearchFailed => t("Update-Suche fehlgeschlagen"),
            Status::Failed(_) => t("Update fehlgeschlagen"),
        };
        let new = Update {
            status: match u.status {
                Status::Checking => "checking",
                Status::Available => "available",
                Status::Downloading => "downloading",
                Status::Restarting => "restarting",
                _ => "",
            }
            .into(),
            text: text.into(),
            headline: t("Version {v} ist da – du nutzt {c}.").replace("{v}", &latest).replace("{c}", crate::VERSION).into(),
            notes: u.notes.as_str().into(),
            error: if let Status::Failed(e) = u.status { t(e).into() } else { "".into() },
            progress: if u.status == Status::Restarting { 100 } else { u.progress },
            button: match u.status {
                Status::Downloading => downloading(),
                Status::Restarting => t("Wird neu gestartet …"),
                Status::Failed(_) => t("Erneut versuchen"),
                _ => t("Jetzt installieren"),
            }
            .into(),
            can_install: u.asset.is_some(),
        };
        if new != api.get_update() {
            api.set_update(new);
        }
        if u.status == Status::Available && *self.later.borrow() != latest && api.get_dialog() == "" {
            api.set_dialog("update".into());
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn device_choice_for_the_shortcut() {
        let saved = ["b".to_string(), "unplugged".to_string()];
        let shown = [("a", false), ("b", true), ("c", false)];
        assert_eq!(next_cycle(&shown, &saved, "a", true), ["a", "b", "unplugged"]);
        assert_eq!(next_cycle(&shown, &saved, "b", false), saved, "one device stays chosen");
        assert!(next_cycle(&[("a", true), ("b", false)], &saved, "b", true).is_empty(), "all = also later ones");
    }
}
