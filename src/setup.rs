//! FocusMixer-Setup.exe is the program itself: started under that name (or by the updater) it installs a copy of
//! itself for the current user, no admin rights needed.
use crate::settings;
use crate::{NAME, TITLE};
use crate::util::{self, INSTALL_DIR};
use std::error::Error;
use std::path::{Path, PathBuf};
use std::time::Duration;
use windows::Win32::Foundation::{CloseHandle, WAIT_OBJECT_0};
use windows::Win32::System::Com::*;
use windows::Win32::System::Threading::*;
use windows::Win32::UI::Shell::{FOLDERID_Programs, IShellLinkW, KF_FLAG_DEFAULT, SHGetKnownFolderPath, ShellLink};
use windows::Win32::UI::WindowsAndMessaging::{MB_ICONERROR, MessageBoxW};
use windows::core::{HSTRING, Interface, w};
use windows_registry::CURRENT_USER;

fn uninstall_key() -> String {
    format!(r"Software\Microsoft\Windows\CurrentVersion\Uninstall\{NAME}")
}

fn exe_name() -> String {
    format!("{NAME}.exe")
}

fn own_exe() -> PathBuf {
    std::env::current_exe().unwrap_or_default()
}

fn installed() -> bool {
    own_exe().parent().is_some_and(|d| d.to_string_lossy().eq_ignore_ascii_case(&INSTALL_DIR.to_string_lossy()))
}

/// `updated`: versions up to 1.2.1 swap the download in for themselves and start it with --updated.
pub fn wanted(update: bool, updated: bool) -> bool {
    let name = own_exe().file_name().unwrap_or_default().to_string_lossy().to_lowercase();
    !installed() && (update || updated || name.contains("setup"))
}

pub fn run(update: bool) {
    match install(update) {
        Ok(exe) => {
            util::shell_open(&exe.to_string_lossy(), if update { "--updated --tray" } else { "" });
        }
        Err(e) => {
            util::log(&format!("Setup: {e}"));
            let text = format!("Focus Mixer could not be installed:\n\n{e}");
            unsafe { MessageBoxW(None, &HSTRING::from(text), w!("Focus Mixer"), MB_ICONERROR) };
        }
    }
}

/// Ends every other FocusMixer.exe; with `wait` it first gets the time to quit by itself.
fn stop_others(wait: bool) {
    for (pid, p) in util::processes() {
        if !p.exe.eq_ignore_ascii_case(&exe_name()) || pid == std::process::id() {
            continue;
        }
        unsafe {
            let Ok(h) = OpenProcess(PROCESS_SYNCHRONIZE | PROCESS_TERMINATE, false, pid) else { continue };
            if WaitForSingleObject(h, if wait { 20000 } else { 0 }) != WAIT_OBJECT_0 {
                let _ = TerminateProcess(h, 1);
                WaitForSingleObject(h, 5000);
            }
            let _ = CloseHandle(h);
        }
    }
}

fn install(update: bool) -> Result<PathBuf, Box<dyn Error>> {
    stop_others(update);
    let dir: &Path = &INSTALL_DIR;
    // a virus scanner may hold files for a moment
    for i in 0.. {
        match std::fs::remove_dir_all(dir) {
            Err(e) if dir.exists() && i == 20 => return Err(e.into()),
            Err(_) if dir.exists() => std::thread::sleep(Duration::from_millis(500)),
            _ => break,
        }
    }
    std::fs::create_dir_all(dir)?;
    let exe = dir.join(exe_name());
    let size = std::fs::copy(own_exe(), &exe)?;
    // the copy must not inherit the "from the internet" mark, the user has already confirmed the setup
    let _ = std::fs::remove_file(format!("{}:Zone.Identifier", exe.display()));
    shortcut(&exe)?;

    let k = CURRENT_USER.create(uninstall_key())?;
    let path = exe.display().to_string();
    for (name, value) in [
        ("DisplayName", TITLE),
        ("DisplayVersion", crate::VERSION),
        ("Publisher", "Oni-Saitama"),
        ("DisplayIcon", &path),
        ("InstallLocation", &dir.display().to_string()),
        ("UninstallString", &format!("\"{path}\" --uninstall")),
        ("URLInfoAbout", &format!("https://github.com/{}", crate::REPO)),
    ] {
        k.set_string(name, value)?;
    }
    for (name, value) in [("NoModify", 1), ("NoRepair", 1), ("EstimatedSize", (size / 1024) as u32)] {
        k.set_u32(name, value)?;
    }
    Ok(exe)
}

fn shortcut_path() -> windows::core::Result<PathBuf> {
    let p = unsafe { SHGetKnownFolderPath(&FOLDERID_Programs, KF_FLAG_DEFAULT, None) };
    Ok(PathBuf::from(util::take(p).ok_or_else(windows::core::Error::from_thread)?).join(format!("{TITLE}.lnk")))
}

fn shortcut(exe: &Path) -> windows::core::Result<()> {
    unsafe {
        let _ = CoInitializeEx(None, COINIT_APARTMENTTHREADED);
        let link: IShellLinkW = CoCreateInstance(&ShellLink, None, CLSCTX_ALL)?;
        link.SetPath(&HSTRING::from(exe))?;
        link.SetWorkingDirectory(&HSTRING::from(exe.parent().unwrap_or(exe)))?;
        link.cast::<IPersistFile>()?.Save(&HSTRING::from(shortcut_path()?.as_path()), true)
    }
}

/// Called by "Apps" in the Windows settings. The settings in %APPDATA% stay.
pub fn uninstall() {
    stop_others(false);
    settings::set_autostart(false);
    if let Ok(p) = shortcut_path() {
        let _ = std::fs::remove_file(p);
    }
    let _ = CURRENT_USER.remove_tree(uninstall_key());
    if installed() {
        use std::os::windows::process::CommandExt;
        // a running exe cannot delete itself: cmd does it a moment after this one has exited
        let _ = std::process::Command::new("cmd.exe")
            .raw_arg(format!("/c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"{}\"", INSTALL_DIR.display()))
            .creation_flags(CREATE_NO_WINDOW.0)
            .current_dir(std::env::temp_dir())
            .spawn();
    }
}

/// The autostart entry keeps pointing at the installed program, also when an older version ran from somewhere else.
pub fn refresh_autostart() {
    if installed() && settings::autostart() {
        settings::set_autostart(true);
    }
}
