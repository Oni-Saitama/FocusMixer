//! Title of the song or video an app is playing, from the media controls of Windows. Asked on a thread of its own: an
//! app that does not answer must never delay the volume. Only started when the compact overlay needs it.
use crate::{engine, host, util};
use std::collections::HashMap;
use std::sync::LazyLock;
use std::sync::mpsc::{Receiver, Sender, channel};
use windows::Media::Control::{
    GlobalSystemMediaTransportControlsSession as MediaSession, GlobalSystemMediaTransportControlsSessionManager as Manager,
    GlobalSystemMediaTransportControlsSessionPlaybackStatus as Playback,
};
use windows::Win32::System::Com::{COINIT_MULTITHREADED, CoInitializeEx};

/// Program file and display name of an app.
#[derive(Clone, Default, PartialEq)]
pub struct App {
    pub exe: String,
    pub name: String,
}

static JOBS: LazyLock<Sender<App>> = LazyLock::new(|| {
    let (tx, rx) = channel();
    if let Err(e) = std::thread::Builder::new().name("Media".into()).spawn(move || run(rx)) {
        util::log(&format!("Media thread: {e}"));
    }
    tx
});

/// The answer arrives as `host::media_title`.
pub fn look_up(app: App) {
    let _ = JOBS.send(app);
}

fn run(rx: Receiver<App>) {
    let _ = unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) };
    let manager = match Manager::RequestAsync().and_then(|r| r.join()) {
        Ok(m) => m,
        Err(e) => return util::log(&format!("Media controls: {e}")),
    };
    let mut names = HashMap::new();
    while let Ok(app) = rx.recv() {
        let app = rx.try_iter().last().unwrap_or(app); // while turning only the newest one counts
        let title = title(&manager, &app, &mut names);
        host::media_title(app, title);
    }
}

fn title(manager: &Manager, app: &App, names: &mut HashMap<String, Option<String>>) -> Option<String> {
    let mut playing = |s: &MediaSession| {
        let id = s.SourceAppUserModelId().unwrap_or_default().to_string();
        let name = names.entry(id.clone()).or_insert_with(|| engine::start_menu_name(&id));
        belongs(&id, name.as_deref(), app) && s.GetPlaybackInfo().and_then(|i| i.PlaybackStatus()).is_ok_and(|p| p == Playback::Playing)
    };
    let session = manager.GetSessions().ok()?.into_iter().find(|s| playing(s))?;
    let title = session.TryGetMediaPropertiesAsync().and_then(|r| r.join()).and_then(|p| p.Title()).ok()?.to_string();
    let title = title.split_whitespace().collect::<Vec<_>>().join(" ");
    (!title.is_empty()).then_some(title)
}

/// Programs report themselves as "Spotify.exe", "Chrome" or "Chrome.UserData.Profile1"; Store apps and Firefox only
/// have an id, there the name in the start menu decides.
fn belongs(id: &str, start_menu_name: Option<&str>, app: &App) -> bool {
    let exe = app.exe.to_lowercase();
    let stem = exe.strip_suffix(".exe").unwrap_or(&exe);
    let same_program = !stem.is_empty() && id.to_lowercase().strip_prefix(stem).is_some_and(|rest| rest.is_empty() || rest.starts_with('.'));
    same_program || start_menu_name.is_some_and(|n| n.eq_ignore_ascii_case(&app.name))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn finds_the_app_of_a_media_session() {
        let app = |exe: &str, name: &str| App { exe: exe.into(), name: name.into() };
        let chrome = app("chrome.exe", "Google Chrome");
        assert!(belongs("Chrome", None, &chrome) && belongs("Chrome.UserData.Profile1", None, &chrome));
        assert!(belongs("Spotify.exe", None, &app("Spotify.exe", "Spotify")));
        assert!(belongs("308046B0AF4A39CB", Some("Firefox"), &app("firefox.exe", "Firefox")));
        assert!(!belongs("Chromely", None, &chrome) && !belongs("MSEdge", Some("Microsoft Edge"), &chrome));
        assert!(!belongs("Chrome", None, &app("", "Game")));
    }
}
