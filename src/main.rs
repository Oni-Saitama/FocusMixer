#![windows_subsystem = "windows"]
#![deny(unsafe_op_in_unsafe_fn)]

mod demo;
mod draw;
mod engine;
mod hotkeys;
mod host;
mod lang;
mod media;
mod osd;
mod runlog;
mod settings;
mod setup;
mod theme;
mod updater;
mod util;
mod window;

use windows::Win32::Foundation::{ERROR_ALREADY_EXISTS, GetLastError, WAIT_ABANDONED, WAIT_OBJECT_0};
use windows::Win32::System::Threading::{CreateEventW, CreateMutexW, INFINITE, SetEvent, WaitForSingleObject};
use windows::Win32::UI::WindowsAndMessaging::AllowSetForegroundWindow;
use windows::core::HSTRING;

/// Debug builds are a program of their own, with their own settings: they run next to the installed one.
pub const TITLE: &str = if cfg!(debug_assertions) { "Focus Mixer (Debug)" } else { "Focus Mixer" };
pub const NAME: &str = if cfg!(debug_assertions) { "FocusMixer-Debug" } else { "FocusMixer" };
pub const REPO: &str = "Oni-Saitama/FocusMixer";
pub const VERSION: &str = env!("CARGO_PKG_VERSION");

fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let has = |a: &str| args.iter().any(|x| x == a);

    if has("--uninstall") {
        return setup::uninstall();
    }
    if setup::wanted(has("--update"), has("--updated")) {
        return setup::run(has("--update") || has("--updated"));
    }
    if let [cmd, path] = &args[..]
        && cmd == "--write-osd-samples"
    {
        return osd::write_samples(path);
    }

    std::panic::set_hook(Box::new(|p| {
        util::log(&format!("Crash: {p}"));
        runlog::end("crashed, see error.log");
    }));
    demo::init(has("--demo"));

    unsafe {
        // a second start signals the running instance through this event to open its window
        // the demo runs next to it
        let name = |what| HSTRING::from(format!("Local\\{NAME}_{what}{}", if demo::on() { "_Demo" } else { "" }));
        let show = CreateEventW(None, false, false, &name("Show")).expect("event");
        let instance = name("Instance"); // kept alive: freeing it could change the last error
        let mutex = CreateMutexW(None, true, &instance).expect("mutex");
        let mut first = GetLastError() != ERROR_ALREADY_EXISTS;
        if !first && has("--updated") {
            // started by the setup: wait until the old version has exited
            let r = WaitForSingleObject(mutex, 15000);
            first = r == WAIT_OBJECT_0 || r == WAIT_ABANDONED;
        }
        if !first {
            let _ = AllowSetForegroundWindow(u32::MAX); // the running instance may bring its window to the front
            let _ = SetEvent(show);
            return;
        }

        runlog::start(&args);
        updater::clean_up();
        engine::start();
        host::start(show);
        setup::refresh_autostart();
        if !has("--tray") && settings::cfg().open_on_start {
            host::open_window();
        }

        // Slint is only loaded when the window is opened for the first time
        WaitForSingleObject(show, INFINITE);
        window::run(show);
    }
}
