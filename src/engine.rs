//! All audio access runs on one thread (one queue), so there are no COM threading issues and the keyboard hook
//! returns immediately.
use crate::host::{self, Osd};
use crate::lang::t;
use crate::settings::{self, cfg};
use crate::util::{self, Proc};
use std::collections::{HashMap, HashSet};
use std::rc::Rc;
use std::sync::mpsc::{Receiver, RecvTimeoutError, Sender, channel};
use std::sync::{Arc, Mutex, OnceLock};
use std::time::{Duration, Instant};
use windows::Win32::Devices::FunctionDiscovery::PKEY_Device_FriendlyName;
use windows::Win32::Foundation::{CloseHandle, HWND, LPARAM, PROPERTYKEY, S_OK, SIZE};
use windows::Win32::Globalization::lstrcmpiW;
use windows::Win32::Graphics::Gdi::*;
use windows::Win32::Media::Audio::Endpoints::{IAudioEndpointVolume, IAudioMeterInformation};
use windows::Win32::Media::Audio::*;
use windows::Win32::Storage::FileSystem::*;
use windows::Win32::Storage::Packaging::Appx::GetApplicationUserModelId;
use windows::Win32::System::Com::StructuredStorage::PropVariantToStringAlloc;
use windows::Win32::System::Com::*;
use windows::Win32::System::Variant::VT_UI4;
use windows::Win32::System::Threading::{OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION};
use windows::Win32::UI::Input::KeyboardAndMouse::{VIRTUAL_KEY, VK_VOLUME_MUTE, VK_VOLUME_UP};
use windows::Win32::UI::Shell::*;
use windows::Win32::UI::WindowsAndMessaging::*;
use windows::core::{BOOL, GUID, HRESULT, HSTRING, IUnknown, IUnknown_Vtbl, Interface, PCWSTR, PWSTR};

const SHELL_CLASSES: [&str; 12] = [
    "Shell_TrayWnd",
    "Shell_SecondaryTrayWnd",
    "Progman",
    "WorkerW",
    "NotifyIconOverflowWindow",
    "TopLevelWindowForOverflowXamlIsland",
    "XamlExplorerHostIslandWindow",
    "MultitaskingViewFrame",
    "ForegroundStaging",
    "TaskListThumbnailWnd",
    "Windows.UI.Core.CoreWindow",
    "#32768",
];
const SHELL_EXES: [&str; 7] = [
    "startmenuexperiencehost.exe",
    "searchhost.exe",
    "searchapp.exe",
    "shellexperiencehost.exe",
    "lockapp.exe",
    "textinputhost.exe",
    "shellhost.exe",
];

// Not officially documented, but stable since Windows 7 – the Windows sound settings use it to set the default device
// as well. Only the order of the methods matters.
#[windows_core::interface("f8679f50-850a-41cf-9c72-430f290290c8")]
unsafe trait IPolicyConfig: IUnknown {
    fn get_mix_format(&self) -> HRESULT;
    fn get_device_format(&self) -> HRESULT;
    fn reset_device_format(&self) -> HRESULT;
    fn set_device_format(&self) -> HRESULT;
    fn get_processing_period(&self) -> HRESULT;
    fn set_processing_period(&self) -> HRESULT;
    fn get_share_mode(&self) -> HRESULT;
    fn set_share_mode(&self) -> HRESULT;
    fn get_property_value(&self) -> HRESULT;
    fn set_property_value(&self) -> HRESULT;
    fn set_default_endpoint(&self, id: PCWSTR, role: i32) -> HRESULT;
}
const POLICY_CONFIG: GUID = GUID::from_u128(0x870af99c_171d_4f9e_af0d_e63df40c2bc9);

// ---------------------------------------------------------------- what the window shows

#[derive(Clone, Default)]
pub struct AppState {
    pub key: String,
    pub name: String,
    pub icon: usize,
    pub volume: i32,
    pub muted: bool,
    pub active: bool,
    pub focused: bool,
    pub locked: bool,
    pub system: bool,
    /// Only for the target of the wheel: false = it plays nothing right now.
    pub has_audio: bool,
}

#[derive(Clone)]
pub struct Device {
    pub id: String,
    pub name: String,
    pub kind: &'static str,
    pub default: bool,
}

#[derive(Clone)]
pub struct LogEntry {
    pub time: String,
    pub name: String,
    pub icon: usize,
    pub kind: &'static str, // wheel | shortcut | ui | mute
    pub from: i32,
    pub to: i32,
    pub muted: bool,
    key: String,
    at: Instant,
}

impl LogEntry {
    pub fn new(time: &str, name: &str, icon: usize, kind: &'static str, from: i32, to: i32, muted: bool) -> LogEntry {
        LogEntry { time: time.into(), name: name.into(), icon, kind, from, to, muted, key: name.into(), at: Instant::now() }
    }
}

#[derive(Default)]
pub struct State {
    pub focus: Option<AppState>,
    pub apps: Vec<AppState>,
    pub volume: i32,
    pub available: bool,
    pub device: Option<String>,
    pub devices: Vec<Device>,
    pub log: Vec<LogEntry>,
}

#[derive(Default)]
pub struct Levels {
    pub apps: Vec<(String, f32)>,
    pub focus: f32,
    /// Counts up with every change: the window reloads the full state as soon as this moves.
    pub changes: u32,
}

// ---------------------------------------------------------------- icons

pub struct IconImage {
    pub width: u32,
    pub height: u32,
    pub rgba: Vec<u8>,
}

static ICONS: Mutex<Vec<Arc<IconImage>>> = Mutex::new(vec![]);

/// Icon ids start at 1; 0 = no icon.
pub fn icon(id: usize) -> Option<Arc<IconImage>> {
    ICONS.lock().unwrap().get(id.checked_sub(1)?).cloned()
}

pub fn add_icon(i: IconImage) -> usize {
    let mut l = ICONS.lock().unwrap();
    l.push(Arc::new(i));
    l.len()
}

fn icon_from_file(path: &str) -> usize {
    unsafe {
        let file = HSTRING::from(path);
        let (mut large, mut small) = (HICON::default(), HICON::default());
        if SHDefExtractIconW(&file, 0, 0, Some(&mut large), Some(&mut small), 64 | (16 << 16)) != S_OK || large.is_invalid() {
            let mut fi = SHFILEINFOW::default();
            SHGetFileInfoW(&file, Default::default(), Some(&mut fi), size_of::<SHFILEINFOW>() as u32, SHGFI_ICON | SHGFI_LARGEICON);
            large = fi.hIcon;
        }
        let _ = DestroyIcon(small);
        let img = icon_pixels(large);
        let _ = DestroyIcon(large);
        img.map_or(0, add_icon)
    }
}

/// Width, height and BGRA pixels, top row first.
unsafe fn bitmap_pixels(bmp: HBITMAP) -> Option<(u32, u32, Vec<u8>)> {
    unsafe {
        let mut b = BITMAP::default();
        GetObjectW(bmp.into(), size_of::<BITMAP>() as i32, Some(&mut b as *mut _ as _));
        let (w, h) = (b.bmWidth, b.bmHeight);
        let mut bi = BITMAPINFO {
            bmiHeader: BITMAPINFOHEADER {
                biSize: size_of::<BITMAPINFOHEADER>() as u32,
                biWidth: w,
                biHeight: -h, // top row first
                biPlanes: 1,
                biBitCount: 32,
                ..Default::default()
            },
            ..Default::default()
        };
        let mut px = vec![0u8; (w * h * 4).max(0) as usize];
        let dc = GetDC(None);
        let n = if px.is_empty() { 0 } else { GetDIBits(dc, bmp, 0, h as u32, Some(px.as_mut_ptr() as _), &mut bi, DIB_RGB_COLORS) };
        ReleaseDC(None, dc);
        (n > 0).then_some((w as u32, h as u32, px))
    }
}

unsafe fn icon_pixels(icon: HICON) -> Option<IconImage> {
    unsafe {
        let mut info = ICONINFO::default();
        GetIconInfo(icon, &mut info).ok()?;
        let color = bitmap_pixels(info.hbmColor);
        let mask = bitmap_pixels(info.hbmMask);
        let _ = DeleteObject(info.hbmColor.into());
        let _ = DeleteObject(info.hbmMask.into());
        let (width, height, mut rgba) = color?;
        let no_alpha = rgba.chunks_exact(4).all(|p| p[3] == 0); // old icons without alpha use the mask
        for (i, p) in rgba.chunks_exact_mut(4).enumerate() {
            p.swap(0, 2);
            if no_alpha {
                p[3] = if mask.as_ref().is_some_and(|m| m.2.get(i * 4).is_some_and(|v| *v != 0)) { 0 } else { 255 };
            }
        }
        Some(IconImage { width, height, rgba })
    }
}

/// Name and icon of a Store app as in the start menu: its exe often has neither.
fn store_app(pid: u32) -> Option<(String, usize)> {
    unsafe {
        let mut id = [0u16; 256];
        let mut n = id.len() as u32;
        let h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid).ok()?;
        let r = GetApplicationUserModelId(h, &mut n, Some(PWSTR(id.as_mut_ptr())));
        let _ = CloseHandle(h);
        r.ok().ok()?;
        start_menu_app(&util::from_wide(&id))
    }
}

pub fn start_menu_app(id: &str) -> Option<(String, usize)> {
    unsafe {
        let path = HSTRING::from(format!(r"shell:AppsFolder\{id}"));
        let item: IShellItem = SHCreateItemFromParsingName(&path, None).ok()?;
        let name = util::take(item.GetDisplayName(SIGDN_NORMALDISPLAY))?;
        let bmp = item.cast::<IShellItemImageFactory>().and_then(|f| f.GetImage(SIZE { cx: 64, cy: 64 }, SIIGBF_ICONONLY));
        let icon = bmp.ok().and_then(|bmp| {
            let px = bitmap_pixels(bmp);
            let _ = DeleteObject(bmp.into());
            let (width, height, mut rgba) = px?;
            for p in rgba.chunks_exact_mut(4) {
                p.swap(0, 2);
                let a = p[3] as u32;
                for c in &mut p[..3] {
                    *c = (*c as u32 * 255).checked_div(a).unwrap_or(0).min(255) as u8; // the shell premultiplies
                }
            }
            Some(add_icon(IconImage { width, height, rgba }))
        });
        Some((name, icon.unwrap_or(0)))
    }
}

// ---------------------------------------------------------------- the audio thread

type Job = Box<dyn FnOnce(&mut Engine) + Send>;
static JOBS: OnceLock<Sender<Job>> = OnceLock::new();

/// Runs f on the audio thread, without waiting for it.
pub fn post(f: impl FnOnce(&mut Engine) + Send + 'static) {
    if let Some(tx) = JOBS.get() {
        let _ = tx.send(Box::new(f));
    }
}

pub fn start() {
    let (tx, rx) = channel();
    let _ = JOBS.set(tx);
    std::thread::Builder::new().name("Audio".into()).spawn(move || run(rx)).expect("audio thread");
}

fn run(rx: Receiver<Job>) {
    let mut e = Engine::new();
    let mut next = Instant::now();
    loop {
        let until = e.keep.as_ref().map_or(next, |k| next.min(k.0));
        match rx.recv_timeout(until.saturating_duration_since(Instant::now())) {
            Ok(job) => job(&mut e),
            Err(RecvTimeoutError::Timeout) => {}
            Err(RecvTimeoutError::Disconnected) => return,
        }
        if Instant::now() >= next {
            next = Instant::now() + Duration::from_millis(200);
            e.tick();
        }
        if e.keep.as_ref().is_some_and(|k| Instant::now() >= k.0) {
            e.apply_kept();
        }
    }
}

#[derive(Clone, PartialEq)]
struct Target {
    pid: u32,
    path: Option<String>,
    exe: String,
}

struct Session {
    ctl: IAudioSessionControl2,
    vol: ISimpleAudioVolume,
    pid: u32,
    path: Option<String>,
    exe: String,
    system: bool,
    active: bool,
    display: Option<String>,
}

type Sessions = Vec<Rc<Session>>;

/// Tells the audio thread about a new session, so its volume is right from the start.
#[windows_core::implement(IAudioSessionNotification)]
struct NewSession;

impl IAudioSessionNotification_Impl for NewSession_Impl {
    fn OnSessionCreated(&self, _: windows::core::Ref<IAudioSessionControl>) -> windows::core::Result<()> {
        post(|e| e.check_apps());
        Ok(())
    }
}

struct Group {
    key: String,
    name: String,
    icon: usize,
    system: bool,
    sessions: Sessions,
}

/// One app on one device under the common "all other apps" control: its volume is full × level.
#[derive(Clone, Copy, Debug)]
struct Fader {
    full: f32,
    level: f32,
}

impl Fader {
    fn vol(&self) -> f32 {
        self.full * self.level
    }
}

pub struct Engine {
    enumerator: Option<IMMDeviceEnumerator>,
    context: GUID,
    managers: HashMap<String, IAudioSessionManager2>,
    default: Option<(String, IAudioEndpointVolume, Option<String>)>, // id, volume, name
    paths: HashMap<u32, Option<String>>,
    infos: HashMap<String, (String, usize)>,
    device_infos: HashMap<String, (String, &'static str)>,
    log: Vec<LogEntry>,
    last_focus: Option<Target>,
    gui: HWND,
    /// Last held Windows volume: device, what was set and what the device reported back.
    held: Option<(String, f32, f32)>,
    next_app_check: Instant,
    /// Sessions `check_apps` has already seen, see `forgotten`.
    known: HashSet<String>,
    keeper_for: Option<String>,
    keeper_until: Instant,
    next_keeper_check: Instant,
    faders: HashMap<String, Fader>,
    faders_moved: Option<Instant>,
    /// Session ids that `mute_others` has muted.
    muted_others: HashSet<String>,
    /// Volumes to apply once more at this time, see `keep_value`.
    keep: Option<(Instant, Vec<(Sessions, f32)>)>,
    changes: u32,
    // sessions from the last state(), reused for the fast level meters
    level_groups: Vec<(String, Sessions)>,
    level_focus: Sessions,
}

fn pct(v: f32) -> i32 {
    (v * 100.0).round() as i32
}

/// One step up (or down, if negative), always landing on a multiple of the step.
fn next_pct(cur: i32, step: i32) -> i32 {
    let n = if step > 0 { cur / step + 1 } else { (cur - step - 1) / -step - 1 };
    (n * step.abs()).clamp(0, 100)
}

/// The loudest app moves by one step (as the overlay shows it), the others in proportion. They reach 0 together and
/// come back up in their old balance.
fn step_faders(all: &mut [Fader], step: i32) {
    let cur = all.iter().fold(0f32, |m, f| m.max(f.vol()));
    let next = next_pct(pct(cur), step) as f32 / 100.0;
    if step < 0 {
        let ratio = if cur > 0.0 { next / cur } else { 0.0 };
        return all.iter_mut().for_each(|f| f.level *= ratio);
    }
    // what "one step" is measured by: the loudest app, or the one that was the loudest when all are at 0
    let by = |f: &Fader| if cur > 0.0 { f.vol() } else { f.full };
    let full = all.iter().max_by(|a, b| by(a).total_cmp(&by(b))).map_or(0.0, |f| f.full);
    if full == 0.0 {
        return all.iter_mut().for_each(|f| *f = Fader { full: next, level: 1.0 });
    }
    // not limited by the loudest being at 100 %: apps that are still turned down go on rising
    let up = if next > cur { next - cur } else { step as f32 / 100.0 } / full;
    for f in all {
        f.level = (f.level + up).min((next / full).max(1.0)).min(next / f.full);
        if f.level > 1.0 {
            *f = Fader { full: f.vol(), level: 1.0 };
        }
    }
}

fn is_descendant(mut pid: u32, ancestor: u32, procs: &HashMap<u32, Proc>) -> bool {
    for _ in 0..12 {
        let Some(p) = procs.get(&pid) else { return false };
        if p.parent == ancestor {
            return true;
        }
        if p.parent == 0 || p.parent == pid {
            return false;
        }
        pid = p.parent;
    }
    false
}

fn key_for(system: bool, path: &Option<String>, pid: u32) -> String {
    match path {
        _ if system => "system".into(),
        Some(p) => p.to_lowercase(),
        None => format!("pid:{pid}"),
    }
}

impl Session {
    fn key(&self) -> String {
        key_for(self.system, &self.path, self.pid)
    }
    /// The app on one device.
    fn id(&self) -> String {
        util::take(unsafe { self.ctl.GetSessionIdentifier() }).unwrap_or_else(|| format!("pid:{}", self.pid))
    }
    fn locked(&self) -> bool {
        cfg().locked_apps.contains_key(&self.key())
    }
    /// Id of a session that Windows cannot assign to a program (Media Player and others): it gets a random id every
    /// time, so Windows never brings its volume back.
    fn forgotten(&self) -> Option<String> {
        let id = util::take(unsafe { self.ctl.GetSessionInstanceIdentifier() })?;
        (!self.system && self.path.is_some() && id.contains("|#%b")).then_some(id)
    }
}

impl Target {
    fn key(&self) -> String {
        key_for(false, &self.path, self.pid)
    }
}

/// Volume and mute of a group: from the session that is playing.
fn read(l: &[Rc<Session>]) -> (f32, bool) {
    let Some(s) = l.iter().find(|s| s.active).or(l.first()) else { return (0.0, false) };
    unsafe { (s.vol.GetMasterVolume().unwrap_or(0.0), s.vol.GetMute().is_ok_and(|m| m.as_bool())) }
}

fn level(l: &[Rc<Session>]) -> f32 {
    if read(l).1 {
        return 0.0;
    }
    let peak = |s: &Rc<Session>| unsafe { s.ctl.cast::<IAudioMeterInformation>().and_then(|m| m.GetPeakValue()).unwrap_or(0.0) };
    l.iter().map(peak).fold(0.0, f32::max)
}

fn window_pid(hwnd: HWND) -> u32 {
    let mut pid = 0;
    unsafe { GetWindowThreadProcessId(hwnd, Some(&mut pid)) };
    pid
}

/// The mixer window is in front: it must never become the target.
fn is_own(hwnd: HWND) -> bool {
    !hwnd.is_invalid() && window_pid(hwnd) == std::process::id()
}

fn resolve_window(hwnd: HWND) -> Option<Target> {
    if hwnd.is_invalid() {
        return None;
    }
    let mut buf = [0u16; 256];
    let n = unsafe { GetClassNameW(hwnd, &mut buf) };
    let class = String::from_utf16_lossy(&buf[..n as usize]);
    if SHELL_CLASSES.iter().any(|c| c.eq_ignore_ascii_case(&class)) {
        return None;
    }
    let mut pid = window_pid(hwnd);
    if pid == 0 || pid == std::process::id() {
        return None;
    }
    let find = |pid: u32| {
        let path = util::process_path(pid);
        let exe = path.as_deref().map_or("", util::file_name).to_string();
        (path, exe)
    };
    let (mut path, mut exe) = find(pid);
    if SHELL_EXES.iter().any(|e| e.eq_ignore_ascii_case(&exe)) {
        return None;
    }
    if exe.eq_ignore_ascii_case("ApplicationFrameHost.exe") {
        // Store apps: the actual program lives in a child window
        unsafe extern "system" fn other_process(h: HWND, l: LPARAM) -> BOOL {
            let (frame, child) = unsafe { &mut *(l.0 as *mut (u32, u32)) };
            let pid = window_pid(h);
            if pid != *frame {
                *child = pid;
            }
            (pid == *frame).into()
        }
        let mut pair = (pid, 0u32);
        unsafe {
            let _ = EnumChildWindows(Some(hwnd), Some(other_process), LPARAM(&mut pair as *mut _ as isize));
        }
        if pair.1 != 0 {
            pid = pair.1;
            (path, exe) = find(pid);
        }
    }
    Some(Target { pid, path, exe })
}

fn matching(target: &Target, all: &[Rc<Session>], procs: &HashMap<u32, Proc>) -> Sessions {
    let same_path = |s: &Session| matches!((&s.path, &target.path), (Some(a), Some(b)) if a.to_lowercase() == b.to_lowercase());
    let apps = || all.iter().filter(|s| !s.system);
    let r: Sessions = apps().filter(|s| s.pid == target.pid || same_path(s)).cloned().collect();
    if !r.is_empty() || target.exe.eq_ignore_ascii_case("explorer.exe") {
        return r;
    }
    // child processes (e.g. a game started from a launcher, a script from a terminal)
    apps().filter(|s| is_descendant(s.pid, target.pid, procs)).cloned().collect()
}

fn by_name(a: &str, b: &str) -> std::cmp::Ordering {
    unsafe { lstrcmpiW(&HSTRING::from(a), &HSTRING::from(b)) }.cmp(&0)
}

fn property(dev: &IMMDevice, key: &PROPERTYKEY) -> Option<windows::Win32::System::Com::StructuredStorage::PROPVARIANT> {
    unsafe { dev.OpenPropertyStore(STGM_READ).ok()?.GetValue(key).ok() }
}

fn friendly_name(dev: &IMMDevice) -> Option<String> {
    let v = property(dev, &PKEY_Device_FriendlyName)?;
    util::take(unsafe { PropVariantToStringAlloc(&v) }).filter(|s| !s.is_empty())
}

/// Device form factor: speaker | headphones | display | other
fn form_factor(dev: &IMMDevice) -> &'static str {
    let Some(v) = property(dev, &PKEY_AudioEndpoint_FormFactor) else { return "other" };
    let v = unsafe { &v.Anonymous.Anonymous };
    match if v.vt == VT_UI4 { unsafe { v.Anonymous.ulVal } } else { 99 } {
        1 => "speaker",
        3 | 5 | 6 => "headphones",
        9 => "display",
        _ => "other",
    }
}

/// Program name from the version info: file description, else product name.
fn version_name(path: &str) -> Option<String> {
    unsafe {
        let file = HSTRING::from(path);
        let size = GetFileVersionInfoSizeW(&file, None);
        if size == 0 {
            return None;
        }
        let mut data = vec![0u8; size as usize];
        GetFileVersionInfoW(&file, None, size, data.as_mut_ptr() as _).ok()?;
        let query = |block: &str| -> Option<&[u16]> {
            let (mut p, mut n) = (std::ptr::null_mut(), 0u32);
            let ok = VerQueryValueW(data.as_ptr() as _, &HSTRING::from(block), &mut p, &mut n).as_bool();
            (ok && n > 0 && !p.is_null()).then(|| std::slice::from_raw_parts(p as *const u16, n as usize))
        };
        let mut tables: Vec<String> = vec![];
        // here n counts bytes: 2 words (language, code page)
        if let Some(tr) = query(r"\VarFileInfo\Translation").filter(|t| t.len() >= 4) {
            tables.push(format!("{:04x}{:04x}", tr[0], tr[1]));
        }
        tables.extend(["040904b0", "040904e4", "04090000"].map(String::from));
        for field in ["FileDescription", "ProductName"] {
            for table in &tables {
                let name = query(&format!(r"\StringFileInfo\{table}\{field}")).map(util::from_wide).unwrap_or_default();
                if !name.trim().is_empty() {
                    return Some(name.trim().chars().take(60).collect());
                }
            }
        }
        None
    }
}

impl Engine {
    fn new() -> Engine {
        let (enumerator, context) = unsafe {
            let _ = CoInitializeEx(None, COINIT_MULTITHREADED);
            (CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL), CoCreateGuid().unwrap_or_default())
        };
        if let Err(e) = &enumerator {
            util::log(&format!("Audio enumerator: {e}"));
        }
        let now = Instant::now();
        Engine {
            enumerator: enumerator.ok(),
            context,
            managers: HashMap::new(),
            default: None,
            paths: HashMap::new(),
            infos: HashMap::new(),
            device_infos: HashMap::new(),
            log: vec![],
            last_focus: None,
            gui: HWND::default(),
            held: None,
            next_app_check: now,
            known: HashSet::new(),
            keeper_for: None,
            keeper_until: now,
            next_keeper_check: now,
            faders: HashMap::new(),
            faders_moved: None,
            muted_others: HashSet::new(),
            keep: None,
            changes: 0,
            level_groups: vec![],
            level_focus: vec![],
        }
    }

    fn tick(&mut self) {
        let c = cfg().clone();
        if c.keep_master {
            match c.master_level {
                Some(level) => self.hold_master(level as f32 / 100.0),
                None if self.default_volume().is_some() => self.set_keep_master(true), // first start
                None => {}
            }
        }
        if Instant::now() >= self.next_app_check {
            self.check_apps();
        }
        if !c.keeper_device.trim().is_empty() {
            self.default_volume(); // refreshes the default device
            let id = self.default.as_ref().map(|d| d.0.clone());
            // only after the start and a change of the output; Sound Keeper may need a moment to open the new device
            if id != self.keeper_for {
                self.keeper_for = id;
                self.keeper_until = Instant::now() + Duration::from_secs(30);
            }
            if Instant::now() < self.keeper_until && Instant::now() >= self.next_keeper_check {
                self.next_keeper_check = Instant::now() + Duration::from_secs(1);
                self.mute_sound_keeper(&c.keeper_device);
            }
        }
        let fg = unsafe { GetForegroundWindow() };
        if is_own(fg) {
            // a freshly opened mixer window starts with no target until an app is clicked
            if fg != self.gui && fg != host::hwnd() {
                self.gui = fg;
                self.last_focus = None;
            }
        } else if let Some(t) = resolve_window(fg) {
            self.last_focus = Some(t);
        }
    }

    /// Holds locked apps and brings back the volumes that Windows forgets.
    fn check_apps(&mut self) {
        self.next_app_check = Instant::now() + Duration::from_secs(1); // looking up all apps costs too much for every tick
        let (locked, volumes) = {
            let c = cfg();
            (c.locked_apps.clone(), c.app_volumes.clone())
        };
        if locked.is_empty() && volumes.is_empty() {
            return;
        }
        let mut known = HashSet::new();
        for s in self.sessions(&util::processes()) {
            let new = s.forgotten().is_some_and(|id| {
                let new = !self.known.contains(&id);
                known.insert(id);
                new
            });
            let want = locked.get(&s.key()).or(volumes.get(&s.key()).filter(|_| new));
            if let Some(&p) = want
                && unsafe { s.vol.GetMasterVolume() }.is_ok_and(|v| pct(v) != p)
            {
                self.set_vol(&[s], p as f32 / 100.0);
            }
        }
        self.known = known;
    }

    fn hold_master(&mut self, want: f32) {
        let Some(ev) = self.default_volume() else { return };
        let id = self.default.as_ref().map(|d| d.0.clone()).unwrap_or_default();
        unsafe {
            let Ok(v) = ev.GetMasterVolumeLevelScalar() else {
                self.default = None;
                return;
            };
            // devices with coarse volume steps never read back exactly what was set: accept what they made of it
            let settled = self.held.as_ref().is_some_and(|(d, w, got)| *d == id && *w == want && (v - got).abs() <= 0.005);
            if (v - want).abs() > 0.005 && !settled {
                let _ = ev.SetMasterVolumeLevelScalar(want, &self.context);
                self.held = Some((id, want, ev.GetMasterVolumeLevelScalar().unwrap_or(want)));
            }
        }
    }

    /// Sound Keeper has no device choice: it is muted unless the chosen output is the default one.
    fn mute_sound_keeper(&mut self, device: &str) {
        let name = self.default.as_ref().and_then(|d| d.2.clone()).unwrap_or_default();
        let mute = !name.to_lowercase().contains(&device.trim().to_lowercase());
        for s in self.sessions(&util::processes()) {
            if s.exe.eq_ignore_ascii_case("SoundKeeper.exe") && unsafe { s.vol.GetMute() }.is_ok_and(|m| m.as_bool() != mute) {
                let _ = unsafe { s.vol.SetMute(mute, &self.context) };
            }
        }
    }

    // ---------------------------------------------------------------- keys

    /// Volume wheel and custom shortcuts both end up here: same step size for both.
    /// others = Ctrl is held: change every app except the one in the foreground.
    pub fn on_key(&mut self, vk: VIRTUAL_KEY, hwnd: isize, shortcut: bool, others: bool) {
        if let Some(t) = resolve_window(HWND(hwnd as _)) {
            self.last_focus = Some(t);
        }
        let osd = |icon, name: String, pct, muted, note: Option<String>| host::show_osd(Osd { icon, name, pct, muted, note, hwnd, ..Default::default() });
        let target = self.last_focus.clone();
        let procs = util::processes();
        let all = self.sessions(&procs);
        let mut matched = target.as_ref().map_or(vec![], |t| matching(t, &all, &procs));
        let step = cfg().step.clamp(1, 25);
        let kind = if shortcut { "shortcut" } else { "wheel" };
        if others || (matched.is_empty() && cfg().silent_others) {
            // Sound Keeper is inaudible, and turned down it no longer keeps the speakers awake
            let keeper = |s: &Session| !cfg().keeper_device.is_empty() && s.exe.eq_ignore_ascii_case("SoundKeeper.exe");
            let mut rest: Sessions = all.into_iter().filter(|s| !matched.iter().any(|m| Rc::ptr_eq(m, s)) && !keeper(s)).collect();
            let silent = rest.is_empty();
            rest.retain(|s| !s.locked());
            if rest.is_empty() {
                let note = if silent { "Spielt gerade keinen Ton ab" } else { "Lautstärke ist festgesetzt" };
                return osd(0, t("Gesamtlautstärke"), None, false, Some(t(note)));
            }
            if vk == VK_VOLUME_MUTE {
                return self.mute_others(rest, hwnd);
            }
            return self.step_others(rest, if vk == VK_VOLUME_UP { step } else { -step }, kind, hwnd);
        }
        let Some(target) = target else { return };
        let (name, icon) = self.info(&target.path, &target.exe, target.pid);
        if matched.is_empty() {
            return osd(icon, name, None, false, Some(t("Spielt gerade keinen Ton ab")));
        }
        let (v, mut muted) = read(&matched);
        let mut cur = pct(v);
        if vk == VK_VOLUME_MUTE {
            self.set_mute(&matched, !muted);
            self.add_log(target.key(), &name, icon, "mute", cur, cur, !muted);
            return osd(icon, name, Some(cur), !muted, None);
        }
        let before = matched.len();
        matched.retain(|s| !s.locked());
        if matched.is_empty() {
            return osd(icon, name, Some(cur), muted, Some(t("Lautstärke ist festgesetzt")));
        }
        if matched.len() < before {
            let (v, m) = read(&matched);
            (cur, muted) = (pct(v), m);
        }
        // while turning, go on from our own value: some players write theirs back slightly changed (see keep_value)
        let id = matched[0].id();
        if let Some((_, v)) = self.keep.iter().flat_map(|k| &k.1).find(|(l, _)| l.iter().any(|s| s.id() == id)) {
            cur = pct(*v);
        }
        let new = next_pct(cur, if vk == VK_VOLUME_UP { step } else { -step });
        self.set_vol(&matched, new as f32 / 100.0);
        if muted && cfg().unmute_on_change {
            self.set_mute(&matched, false);
            muted = false;
        }
        self.add_log(target.key(), &name, icon, kind, cur, new, muted);
        osd(icon, name, Some(new), muted, None);
        self.keep_value(vec![(matched, new as f32 / 100.0)]);
    }

    fn step_others(&mut self, sessions: Sessions, step: i32, kind: &'static str, hwnd: isize) {
        let name = t("Alle anderen Apps");
        let shown = sessions.clone();
        // per device: an app can have a different volume on each output device
        let mut groups: Vec<(String, Sessions)> = vec![];
        for s in sessions {
            let id = s.id();
            match groups.iter_mut().find(|g| g.0 == id) {
                Some(g) => g.1.push(s),
                None => groups.push((id, vec![s])),
            }
        }
        // while turning, don't trust what is read: some players write their volume back slightly changed (see keep_value)
        let turning = self.faders_moved.is_some_and(|m| m.elapsed() < Duration::from_secs(1));
        let mut all: Vec<Fader> = groups
            .iter()
            .map(|(id, s)| {
                let v = read(s).0;
                self.faders.get(id).copied().filter(|f| turning || (v - f.vol()).abs() <= 0.006).unwrap_or(Fader { full: v, level: 1.0 })
            })
            .collect();
        let loudest = |all: &[Fader]| pct(all.iter().fold(0f32, |m, f| m.max(f.vol())));
        let from = loudest(&all);
        step_faders(&mut all, step);
        let to = loudest(&all);
        let mut keep = vec![];
        for ((id, s), f) in groups.into_iter().zip(&all) {
            self.set_vol(&s, f.vol());
            self.faders.insert(id, *f);
            keep.push((s, f.vol()));
        }
        self.faders_moved = Some(Instant::now());
        if cfg().unmute_on_change {
            let l = self.take_muted_others(&shown);
            self.set_mute(&l, false);
        }
        if to != from {
            self.add_log("@others".into(), &name, 0, kind, from, to, false);
        }
        self.keep_value(keep);
        self.others_osd(&shown, to, false, hwnd);
    }

    /// The sessions among these that `mute_others` has muted. The ones that are missing right now (closed app, other
    /// output device) stay remembered, so they get their sound back later.
    fn take_muted_others(&mut self, sessions: &[Rc<Session>]) -> Sessions {
        let own: Sessions = sessions.iter().filter(|s| self.muted_others.contains(&s.id())).cloned().collect();
        for s in &own {
            self.muted_others.remove(&s.id());
        }
        own
    }

    /// Mutes all; the next time only what this has muted gets its sound back, not what was muted before.
    fn mute_others(&mut self, sessions: Sessions, hwnd: isize) {
        let is_muted = |s: &Rc<Session>| unsafe { s.vol.GetMute() }.is_ok_and(|m| m.as_bool());
        let loud: Sessions = sessions.iter().filter(|s| !is_muted(s)).cloned().collect();
        let mute = !loud.is_empty();
        if mute {
            self.muted_others.extend(loud.iter().map(|s| s.id()));
            self.set_mute(&loud, true);
        } else {
            let own = self.take_muted_others(&sessions);
            self.set_mute(if own.is_empty() { &sessions } else { &own }, false);
        }
        let p = pct(sessions.iter().map(|s| read(&[s.clone()]).0).fold(0.0, f32::max));
        self.add_log("@others".into(), &t("Alle anderen Apps"), 0, "mute", p, p, mute);
        self.others_osd(&sessions, p, mute, hwnd);
    }

    fn others_osd(&mut self, sessions: &[Rc<Session>], p: i32, muted: bool, hwnd: isize) {
        let list = if cfg().osd_list { self.group(sessions) } else { vec![] }
            .into_iter()
            .map(|g| {
                let (v, muted) = read(&g.sessions);
                (g.icon, g.name, pct(v), muted)
            })
            .collect();
        host::show_osd(Osd { name: t("Gesamtlautstärke"), pct: Some(p), muted, hwnd, list, ..Default::default() });
    }

    /// Some players (e.g. VLC) mirror their session volume into their own volume control and write it back slightly
    /// changed. Re-apply our value once, so only Focus Mixer decides. A newer change replaces the waiting one:
    /// applying the older value would make the volume jump back.
    fn keep_value(&mut self, values: Vec<(Sessions, f32)>) {
        self.keep = Some((Instant::now() + Duration::from_millis(300), values));
    }

    fn apply_kept(&mut self) {
        let mut volumes = cfg().app_volumes.clone();
        for (s, v) in self.keep.take().map(|k| k.1).unwrap_or_default() {
            if pct(read(&s).0) != pct(v) {
                self.set_vol(&s, v);
            }
            for s in s.iter().filter(|s| s.forgotten().is_some()) {
                // shortcut: the key holds the version of a Store app, use its package family if forgetting after updates annoys
                volumes.insert(s.key(), pct(v));
            }
        }
        if volumes != cfg().app_volumes {
            settings::change(|c| c.app_volumes = volumes);
        }
    }

    pub fn test_osd(&mut self, hwnd: isize) {
        let (name, icon) = match self.last_focus.clone() {
            Some(f) => self.info(&f.path, &f.exe, f.pid),
            None => (t("Beispiel-App"), 0),
        };
        host::show_osd(Osd { icon, name, pct: Some(65), muted: false, note: None, hwnd, force: true, ..Default::default() });
    }

    // ---------------------------------------------------------------- user interface

    pub fn state(&mut self) -> State {
        let procs = util::processes();
        let all = self.sessions(&procs);
        let own = is_own(unsafe { GetForegroundWindow() });
        let mut target: Sessions = vec![];
        let focus = self.last_focus.clone().map(|f| {
            target = matching(&f, &all, &procs);
            let (name, icon) = self.info(&f.path, &f.exe, f.pid);
            let (v, muted) = read(&target);
            AppState {
                key: "@focus".into(),
                name,
                icon,
                volume: pct(v),
                muted,
                active: target.iter().any(|s| s.active),
                has_audio: !target.is_empty(),
                locked: !target.is_empty() && target.iter().all(|s| s.locked()),
                ..Default::default()
            }
        });
        let groups = self.group(&all);
        let locked = cfg().locked_apps.clone();
        let apps = groups
            .iter()
            .map(|g| {
                let (v, muted) = read(&g.sessions);
                AppState {
                    key: g.key.clone(),
                    name: g.name.clone(),
                    icon: g.icon,
                    volume: pct(v),
                    muted,
                    active: g.sessions.iter().any(|s| s.active),
                    focused: !own && g.sessions.iter().any(|s| target.iter().any(|t| Rc::ptr_eq(s, t))),
                    locked: locked.contains_key(&g.key),
                    system: g.system,
                    has_audio: true,
                }
            })
            .collect();
        self.level_groups = groups.into_iter().map(|g| (g.key, g.sessions)).collect();
        self.level_focus = target;
        let master = self.default_volume();
        State {
            focus,
            apps,
            volume: master.as_ref().and_then(|m| unsafe { m.GetMasterVolumeLevelScalar() }.ok()).map_or(0, pct),
            available: master.is_some(),
            device: self.default.as_ref().and_then(|d| d.2.clone()),
            devices: self.devices(),
            log: self.log.iter().take(60).cloned().collect(),
        }
    }

    /// Only the peak levels (0 when muted) – cheap enough to ask for ~30 times per second.
    pub fn levels(&self) -> Levels {
        Levels {
            apps: self.level_groups.iter().map(|(k, s)| (k.clone(), level(s))).collect(),
            focus: level(&self.level_focus),
            changes: self.changes,
        }
    }

    pub fn set_volume(&mut self, key: &str, p: i32) {
        if key == "@master" {
            return self.set_master(p);
        }
        let Some((sessions, log_key, name, icon)) = self.resolve_key(key) else { return };
        let p = p.clamp(0, 100);
        let (v, muted) = read(&sessions);
        self.set_vol(&sessions, p as f32 / 100.0);
        self.keep_value(vec![(sessions.clone(), p as f32 / 100.0)]); // also replaces a pending one from the wheel
        // a locked app stays locked, at the new value
        let locked: Sessions = sessions.into_iter().filter(|s| s.locked()).collect();
        self.set_locks(&locked, |_| Some(p));
        self.add_log(log_key, &name, icon, "ui", pct(v), p, muted);
    }

    /// Locks the app at its current volume, or unlocks it: then only the sliders in the window still change it.
    pub fn set_lock(&mut self, key: &str, locked: bool) {
        let Some((sessions, ..)) = self.resolve_key(key) else { return };
        self.keep = None;
        self.set_locks(&sessions, |g| locked.then(|| pct(read(g).0)));
    }

    fn set_locks(&mut self, sessions: &[Rc<Session>], value: impl Fn(&[Rc<Session>]) -> Option<i32>) {
        let mut locks = cfg().locked_apps.clone();
        let old = locks.clone();
        // a process without a known path has no key that would still fit after a restart
        for s in sessions.iter().filter(|s| s.system || s.path.is_some()) {
            let key = s.key();
            let same: Sessions = sessions.iter().filter(|o| o.key() == key).cloned().collect();
            match value(&same) {
                Some(p) => locks.insert(key, p),
                None => locks.remove(&key),
            };
        }
        if locks != old {
            settings::change(|c| c.locked_apps = locks);
        }
        self.next_app_check = Instant::now();
        self.changes += 1;
    }

    pub fn set_mute_key(&mut self, key: &str, muted: bool) {
        let Some((sessions, log_key, name, icon)) = self.resolve_key(key) else { return };
        let p = pct(read(&sessions).0);
        self.set_mute(&sessions, muted);
        self.add_log(log_key, &name, icon, "mute", p, p, muted);
    }

    /// Sets the Windows volume; while it is held, this is also the new value to hold.
    fn set_master(&mut self, p: i32) {
        let Some(ev) = self.default_volume() else { return };
        let p = p.clamp(0, 100);
        if cfg().keep_master {
            settings::change(|c| c.master_level = Some(p));
        }
        let _ = unsafe { ev.SetMasterVolumeLevelScalar(p as f32 / 100.0, &self.context) };
    }

    /// Holds the Windows volume where it is right now, so switching this on never makes it jump.
    pub fn set_keep_master(&mut self, on: bool) {
        let now = self.default_volume().and_then(|ev| unsafe { ev.GetMasterVolumeLevelScalar() }.ok());
        settings::change(|c| {
            if let Some(v) = now
                && on
                && (!c.keep_master || c.master_level.is_none())
            {
                c.master_level = Some(pct(v));
            }
            c.keep_master = on;
        });
    }

    pub fn clear_log(&mut self) {
        self.log.clear();
    }

    /// Sessions, log key, name and icon for "@focus" or the key of an app.
    fn resolve_key(&mut self, key: &str) -> Option<(Sessions, String, String, usize)> {
        let procs = util::processes();
        let all = self.sessions(&procs);
        let r = if key == "@focus" {
            let f = self.last_focus.clone()?;
            let (name, icon) = self.info(&f.path, &f.exe, f.pid);
            (matching(&f, &all, &procs), f.key(), name, icon)
        } else {
            let g = self.group(&all).into_iter().find(|g| g.key == key)?;
            (g.sessions, g.key, g.name, g.icon)
        };
        (!r.0.is_empty()).then_some(r)
    }

    // ---------------------------------------------------------------- sessions

    fn active_devices(&self) -> Vec<(String, IMMDevice)> {
        let Some(en) = &self.enumerator else { return vec![] };
        unsafe {
            let Ok(col) = en.EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE) else { return vec![] };
            (0..col.GetCount().unwrap_or(0))
                .filter_map(|i| {
                    let d = col.Item(i).ok()?;
                    Some((util::take(d.GetId())?, d))
                })
                .collect()
        }
    }

    fn sessions(&mut self, procs: &HashMap<u32, Proc>) -> Sessions {
        let mut list = vec![];
        self.default_volume(); // refreshes the default device
        let default = self.default.as_ref().map(|d| d.0.clone());
        let mut devices = self.active_devices();
        devices.sort_by_key(|d| Some(&d.0) != default.as_ref()); // an app on two devices shows its volume on the default one
        for (id, dev) in devices {
            unsafe {
                if !self.managers.contains_key(&id) {
                    let Ok(m) = dev.Activate::<IAudioSessionManager2>(CLSCTX_ALL, None) else { continue };
                    let _ = m.RegisterSessionNotification(&IAudioSessionNotification::from(NewSession));
                    self.managers.insert(id.clone(), m);
                }
                let Ok(en) = self.managers[&id].GetSessionEnumerator() else {
                    self.managers.remove(&id);
                    continue;
                };
                for i in 0..en.GetCount().unwrap_or(0) {
                    let Ok(ctl) = en.GetSession(i).and_then(|s| s.cast::<IAudioSessionControl2>()) else { continue };
                    let state = ctl.GetState().unwrap_or(AudioSessionStateExpired);
                    if state == AudioSessionStateExpired {
                        continue;
                    }
                    let pid = ctl.GetProcessId().unwrap_or(0);
                    let system = ctl.IsSystemSoundsSession() == S_OK;
                    // every device has system sounds, but only the ones of the default device can be heard
                    if system && default.as_ref().is_some_and(|d| *d != id) {
                        continue;
                    }
                    let proc = procs.get(&pid);
                    if !system && proc.is_none() {
                        continue;
                    }
                    let Ok(vol) = ctl.cast::<ISimpleAudioVolume>() else { continue };
                    let exe = proc.filter(|_| !system).map(|p| p.exe.clone()).unwrap_or_default();
                    list.push(Rc::new(Session {
                        path: if system { None } else { self.path_for(pid, &exe) },
                        display: util::take(ctl.GetDisplayName()),
                        active: state == AudioSessionStateActive,
                        ctl,
                        vol,
                        pid,
                        exe,
                        system,
                    }));
                }
            }
        }
        list
    }

    fn path_for(&mut self, pid: u32, exe: &str) -> Option<String> {
        if let Some(Some(p)) = self.paths.get(&pid)
            && util::file_name(p).eq_ignore_ascii_case(exe)
        {
            return Some(p.clone());
        }
        let p = util::process_path(pid);
        if self.paths.len() > 2000 {
            self.paths.clear();
        }
        self.paths.insert(pid, p.clone());
        p
    }

    fn group(&mut self, all: &[Rc<Session>]) -> Vec<Group> {
        let mut groups: Vec<Group> = vec![];
        for s in all {
            let key = s.key();
            if let Some(g) = groups.iter_mut().find(|g| g.key == key) {
                g.sessions.push(s.clone());
                continue;
            }
            let (mut name, icon) = if s.system { (t("Systemsounds"), 0) } else { self.info(&s.path, &s.exe, s.pid) };
            if let Some(d) = s.display.as_ref().filter(|d| !s.system && s.path.is_none() && !d.is_empty() && !d.starts_with('@')) {
                name = d.clone();
            }
            groups.push(Group { key, name, icon, system: s.system, sessions: vec![s.clone()] });
        }
        groups.sort_by(|a, b| a.system.cmp(&b.system).then_with(|| by_name(&a.name, &b.name)));
        groups
    }

    fn set_vol(&mut self, l: &[Rc<Session>], v: f32) {
        for s in l {
            let _ = unsafe { s.vol.SetMasterVolume(v, &self.context) };
        }
        self.changes += 1;
    }

    fn set_mute(&mut self, l: &[Rc<Session>], m: bool) {
        for s in l {
            let _ = unsafe { s.vol.SetMute(m, &self.context) };
        }
        self.changes += 1;
    }

    // ---------------------------------------------------------------- devices

    /// Volume control of the default output; also refreshes `default`.
    fn default_volume(&mut self) -> Option<IAudioEndpointVolume> {
        unsafe {
            let dev = self.enumerator.as_ref().and_then(|e| e.GetDefaultAudioEndpoint(eRender, eMultimedia).ok());
            let id = dev.as_ref().and_then(|d| util::take(d.GetId()));
            let (Some(dev), Some(id)) = (dev, id) else {
                self.default = None;
                return None;
            };
            if self.default.as_ref().is_none_or(|d| d.0 != id) {
                let vol = dev.Activate::<IAudioEndpointVolume>(CLSCTX_ALL, None).ok()?;
                self.default = Some((id, vol, friendly_name(&dev)));
            }
            self.default.as_ref().map(|d| d.1.clone())
        }
    }

    fn devices(&mut self) -> Vec<Device> {
        self.default_volume();
        let default = self.default.as_ref().map(|d| d.0.clone());
        let mut list: Vec<Device> = self
            .active_devices()
            .into_iter()
            .map(|(id, dev)| {
                let (name, kind) = self
                    .device_infos
                    .entry(id.clone())
                    .or_insert_with(|| (friendly_name(&dev).unwrap_or_else(|| t("Unbekanntes Gerät")), form_factor(&dev)))
                    .clone();
                Device { default: Some(&id) == default.as_ref(), id, name, kind }
            })
            .collect();
        list.sort_by(|a, b| by_name(&a.name, &b.name));
        list
    }

    pub fn set_output(&mut self, id: &str) -> bool {
        let set = || -> windows::core::Result<()> {
            unsafe {
                let pc: IPolicyConfig = CoCreateInstance(&POLICY_CONFIG, None, CLSCTX_ALL)?;
                let id = HSTRING::from(id);
                // eConsole + eMultimedia, just like "Set as default device"
                pc.set_default_endpoint(PCWSTR(id.as_ptr()), 0).ok()?;
                pc.set_default_endpoint(PCWSTR(id.as_ptr()), 1).ok()
            }
        };
        if !self.active_devices().iter().any(|d| d.0 == id) {
            return false;
        }
        if let Err(e) = set() {
            util::log(&format!("Output device: {e}"));
            return false;
        }
        self.default = None;
        self.changes += 1; // the window shows the new device right away
        self.tick(); // set the new device to the held volume right away (if enabled)
        true
    }

    /// Shortcut: switch to the next active output device chosen in the settings (alphabetical, like the list in the window).
    pub fn next_output(&mut self, hwnd: isize) {
        let osd = |name, note| host::show_osd(Osd { icon: 0, name, pct: None, muted: false, note, hwnd, ..Default::default() });
        let c = cfg().clone();
        let devs: Vec<Device> = self.devices().into_iter().filter(|d| c.cycles(&d.id)).collect();
        if devs.is_empty() {
            return osd(t("Kein Ausgabegerät"), None);
        }
        let next = &devs[devs.iter().position(|d| d.default).map_or(0, |i| i + 1) % devs.len()];
        if self.set_output(&next.id) {
            osd(next.name.clone(), Some(t("Ausgabegerät")));
        }
    }

    // ---------------------------------------------------------------- app info

    /// Name and icon id of a program.
    fn info(&mut self, path: &Option<String>, exe: &str, pid: u32) -> (String, usize) {
        let key = path.as_ref().map_or_else(|| format!("exe:{exe}"), |p| p.to_lowercase());
        if let Some(i) = self.infos.get(&key) {
            return i.clone();
        }
        if key.contains(r"\windowsapps\")
            && let Some(i) = store_app(pid)
        {
            self.infos.insert(key, i.clone());
            return i;
        }
        let name = path.as_deref().and_then(version_name).unwrap_or_else(|| {
            let stem = exe.rsplit_once('.').map_or(exe, |s| s.0);
            let mut c = stem.chars();
            c.next().map_or_else(|| t("Unbekannte App"), |f| f.to_uppercase().chain(c).collect())
        });
        let info = (name, path.as_deref().map_or(0, icon_from_file));
        self.infos.insert(key, info.clone());
        info
    }

    fn add_log(&mut self, key: String, name: &str, icon: usize, kind: &'static str, from: i32, to: i32, muted: bool) {
        let mut e = LogEntry { key, ..LogEntry::new(&util::now()[11..], name, icon, kind, from, to, muted) };
        if let Some(l) = self.log.first_mut()
            && l.key == e.key
            && l.kind == kind
            && kind != "mute"
            && l.at.elapsed() < Duration::from_secs(4)
        {
            e.from = l.from;
            *l = e;
            return;
        }
        self.log.insert(0, e);
        self.log.truncate(80);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn steps_land_on_multiples() {
        assert_eq!([next_pct(43, 5), next_pct(45, 5), next_pct(43, -5), next_pct(45, -5)], [45, 50, 40, 40]);
        assert_eq!([next_pct(43, 2), next_pct(43, -2), next_pct(44, 2), next_pct(43, 1)], [44, 42, 46, 44]);
        assert_eq!([next_pct(100, 5), next_pct(98, 10), next_pct(0, -5), next_pct(3, -5)], [100, 100, 0, 0]);
    }

    #[test]
    fn other_apps_keep_their_balance() {
        let at = |full| Fader { full, level: 1.0 };
        let steps = |f: &mut [Fader], n, step| (0..n).for_each(|_| step_faders(f, step));
        let show = |f: &[Fader]| f.iter().map(|f| pct(f.vol())).collect::<Vec<_>>();

        let mut f = [at(0.8), at(0.4)];
        steps(&mut f, 9, -10);
        assert_eq!(show(&f), [0, 0]);
        steps(&mut f, 8, 10);
        assert_eq!(show(&f), [80, 40], "back in the old balance");
        steps(&mut f, 3, 10);
        assert_eq!(show(&f), [100, 50], "louder together until one reaches 100 %");

        let mut f = [at(0.43), at(0.215)];
        steps(&mut f, 1, -5);
        assert_eq!(show(&f), [40, 20], "first to the next multiple");
        steps(&mut f, 2, 5);
        assert_eq!(show(&f), [50, 25]);

        let mut f = [at(0.0), at(0.0)];
        steps(&mut f, 1, 5);
        assert_eq!(show(&f), [5, 5]);

        // all silent, then a new app starts at 100 %: the others still come back
        let mut f = [at(0.6), at(0.3)];
        steps(&mut f, 12, -5);
        let mut f = [f[0], f[1], at(1.0)];
        steps(&mut f, 25, 5);
        assert_eq!(show(&f), [60, 30, 100]);
    }

    #[test]
    fn every_step_moves_the_loudest_app_to_the_next_multiple() {
        for step in [1, 2, 5, 10] {
            for start in 0..=100 {
                let v = start as f32 / 100.0 + 0.003;
                // the second app has joined while the others were turned down
                let mut f = [Fader { full: 1.0, level: v }, Fader { full: v * 0.97, level: 1.0 }, Fader { full: 0.07, level: 1.0 }];
                let loudest = |f: &[Fader]| f.iter().map(|f| pct(f.vol())).max().unwrap();
                for up in [true, false, false, false, true, true, true, true, true, false] {
                    let (from, step) = (loudest(&f), if up { step } else { -step });
                    step_faders(&mut f, step);
                    assert_eq!(loudest(&f), next_pct(from, step), "from {from}, step {step}, start {start}");
                }
            }
        }
    }

    #[test]
    fn finds_child_processes() {
        let p = |parent| Proc { parent, exe: String::new() };
        let procs = HashMap::from([(1, p(0)), (2, p(1)), (3, p(2)), (9, p(9))]);
        assert!(is_descendant(3, 1, &procs) && is_descendant(2, 1, &procs));
        assert!(!is_descendant(1, 3, &procs) && !is_descendant(9, 1, &procs));
    }
}
