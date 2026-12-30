<h1 align="center">Focus Mixer</h1>

<p align="center">
  <b>Your keyboard's volume wheel or volume keys control only the app in the foreground – the Windows volume stays where it is.</b><br><br>
  <a href="https://github.com/Oni-Saitama/FocusMixer/releases/latest/download/FocusMixer-Setup.exe"><b>⬇ Download FocusMixer-Setup.exe</b></a>
  · <a href="https://github.com/Oni-Saitama/FocusMixer/releases">All releases</a>
</p>

---

Many keyboards have a volume wheel, but it always changes the **Windows master volume**.
Focus Mixer changes that: turn the wheel and only the app you are using right now gets louder
or quieter – like the Windows volume mixer, but right at your fingertips.

No volume wheel? Assign any key combination instead.

<p align="center"><img src="docs/mixer.png" alt="Focus Mixer – main window" width="100%"></p>

## Features

- 🎚️ **Per-app volume from the wheel** – the volume keys are caught and applied to the app in the foreground.
- 🔒 **The Windows volume stays put** – hold it at 100 % or any other value; if another program changes it, it is reset right away (can be turned off).
- 📌 **Lock single apps** – the lock button next to mute keeps an app at its volume; wheel, keys and other programs no longer change it.
- ⌨️ **Volume wheel or volume keys** – a wheel and louder/quieter keys (e.g. Fn + F11/F12) work the same way.
- 🤫 **Turn everything else down** – while the foreground app is silent, the wheel and the mute key change all other apps; optionally also while holding Ctrl.
- 🎹 **Custom shortcuts** for louder, quieter, mute and switching the output device – a single key (e.g. F8) or any combination. One step size for wheel, keys and shortcuts.
- 🎧 **Switch the output device** from the sidebar or with a shortcut – speakers, headphones or monitor in one click. You choose which devices the shortcut cycles through.
- 💬 **On-screen overlay** with app name, icon and volume – on the monitor the app is on, never steals focus.
- 🧩 **Multi-process apps just work** – Chrome, Edge, Firefox, Discord, Spotify, Store apps and games started from launchers are controlled as one app.
- 🔇 **Mute key** mutes only the app in the foreground (optional).
- 🖥️ **Modern window** with every app playing sound, real-time level meters and an activity history.
- 🪶 **Light on memory** – written in Rust: about 4 MB in the tray, about 13 MB with the window open.
- 🎨 **Light or dark** – follows Windows, or always dark or light, with your Windows accent color.
- 🔄 **Automatic updates** – checks GitHub at startup and installs a new version with one click.
- 🚀 **Autostart** and tray icon.
- 🌍 **12 languages:** English, Deutsch, Français, Español, Italiano, Português, Nederlands, Polski, Türkçe, Русский, 日本語, 简体中文 – follows the Windows language automatically.
- 📦 **Small setup, no admin rights** – a single 14 MB file, installs for your user only, uninstall from the Windows settings.

## Screenshots

### 🎧 Output device

Switch between speakers, headphones and monitors right from the sidebar – no trip to the Windows sound settings.

<img src="docs/output-device.png" alt="Output device picker in the sidebar" width="100%">

### ⚙️ Settings

Step size, volume wheel, custom shortcuts, startup, updates, language and overlay – all in one place,
applied and saved instantly.

<img src="docs/settings.png" alt="Settings with volume wheel and shortcut options" width="100%">

### 💬 Overlay

A short overlay shows the app and its new volume when the volume changes – on the monitor the app is on.

<p align="center"><img src="docs/overlay.png" alt="On-screen overlay" width="480"></p>

Prefer it smaller? The compact style looks like the one of Windows, with the name of the app or game below.

<p align="center"><img src="docs/overlay-compact.png" alt="Compact overlay" width="200"></p>

When the foreground app is silent, the wheel and the mute key change all other apps instead, and the overlay lists each of them.

<p align="center"><img src="docs/overlay-list.png" alt="Overlay with the overall volume and every app" width="480"></p>

### 📜 Activity

Every change from the wheel, a shortcut or the mixer window, with the old and the new value.

<img src="docs/activity.png" alt="Activity history" width="100%">

## Requirements

- Windows 10 (version 2004 or later) or Windows 11
- A keyboard with volume keys or a volume wheel – or any keyboard, using custom shortcuts

## Installation

1. Download [`FocusMixer-Setup.exe`](https://github.com/Oni-Saitama/FocusMixer/releases/latest/download/FocusMixer-Setup.exe) and double-click it.
   It installs to `%LOCALAPPDATA%\Programs\FocusMixer` (no admin rights), adds Focus Mixer to the Start menu and starts it.
2. Optional: turn on **Settings → Start with Windows**.

To uninstall, use **Settings → Apps → Installed apps → Focus Mixer**. Your settings in `%APPDATA%\FocusMixer` stay.

> **SmartScreen warning:** The setup is not code-signed, so Windows may show *"Windows protected your PC"*.
> Click **More info → Run anyway**. If you prefer, [build it yourself](#build-from-source) – it takes a few minutes.

Updates install themselves: when a new version is out, Focus Mixer shows a dialog (or a tray notification) and installs the new version with one click.

## Usage

1. Click on any program (game, browser, music player …).
2. Turn the volume wheel – only that program changes. A short overlay shows the new value.
3. Click the tray icon to open the mixer. Right-click it to pause the wheel control or quit.

When the mixer window itself is in front, the wheel controls the app you used last.

## Settings

| Setting | Default | Description |
|---|---|---|
| Step size | 5 % | 1, 2, 5 or 10 % per wheel notch or key press |
| Louder/quieter controls the focused app | on | Volume wheel or louder/quieter keys change only the app in the foreground |
| Mute key mutes the app | on | Otherwise the mute key stays with Windows |
| Louder/quieter unmutes the app | on | Otherwise a muted app stays muted until you unmute it yourself |
| Control all other apps when the foreground app is silent | on | If the foreground app plays no sound, everything else gets quieter, louder or muted |
| Ctrl + Louder/Quieter/Mute controls all other apps | off | While holding Ctrl, everything except the foreground app gets quieter, louder or muted |
| Shortcuts | not set | Louder, quieter, mute on/off, next output device – a single key or a combination |
| Devices to switch between | all | The output devices the shortcut cycles through |
| Hold the Windows volume | on, at its current value | Resets the master volume to the value you set whenever another program changes it. The first start takes over the volume Windows has right now |
| Start with Windows | off | Starts hidden in the tray |
| Open window when the program starts | on | Never opens when started with Windows |
| Check for updates at startup | on | Asks GitHub for a newer release |
| Design | System | System (like Windows), Dark or Light |
| Language | automatic | Automatic or one of 12 languages |
| Overlay / position | on / bottom | Top, center or bottom |
| Overlay style | Large | Compact is as small as the one of Windows, with the name of the app below the bar |
| List every app in the overlay | on | Large style only: when all other apps are changed, the overlay shows each one with its volume below the overall volume |

Settings are stored in `%APPDATA%\FocusMixer\settings.json`. The file `run.log` next to it lists every start and end with its reason.

## Limitations

- **Apps running as administrator:** Windows does not let a normal program catch keys while an elevated window is in front. Run Focus Mixer as administrator too if you need that.
- **Keyboard software:** Some vendor tools (e.g. Corsair iCUE, Logitech G HUB) handle the wheel themselves. Set the wheel to the standard volume keys there.
- **Players with their own volume slider** (e.g. VLC) show the same per-app volume that Focus Mixer changes, so their slider moves along. The change itself comes only from Focus Mixer.
- **Browsers:** all windows and tabs of one browser share one volume, because Windows sees them as one app.
- An app appears only once it has opened an audio stream (that is how Windows works).

## Build from source

Needs [Rust](https://rustup.rs) with the Visual Studio C++ build tools (the Rust installer offers to install them):

```powershell
git clone https://github.com/Oni-Saitama/FocusMixer.git
cd FocusMixer
.\build.ps1      # or double-click build.bat
```

This creates `FocusMixer-Setup.exe` in the project folder. `cargo test` runs the tests; `cargo run` starts a debug version with its own settings next to the installed one. Every push is built by GitHub Actions; a tag like `v1.2.0` publishes a release automatically.

## How it works

| Part | File | What it does |
|---|---|---|
| Keyboard hook | `src/host.rs`, `src/hotkeys.rs` | Low-level keyboard hook catches the volume keys and custom shortcuts and swallows them |
| Audio engine | `src/engine.rs` | Windows Core Audio sessions per app, master volume lock, output device switching, focus detection |
| Tray and overlay | `src/host.rs`, `src/osd.rs` | Tray menu and a per-pixel-alpha layered window that is click-through and never activates |
| Updates | `src/updater.rs` | Reads the latest GitHub release, downloads the setup and runs it |
| Setup | `src/setup.rs` | The setup is the program itself: it copies itself and adds the Start menu and uninstall entries |
| Window | `ui/`, `src/window.rs` | [Slint](https://slint.dev) with its software renderer; only loaded while the window is open |

All audio work runs on one dedicated thread; the keyboard hook returns immediately.

## Add a language

1. Open `assets/i18n.json`, copy the `en` block under `langs` and change the code (e.g. `sv`), the native name and the texts. The numbers are positions in the `keys` list (the German originals).
2. Run `build.ps1` – done. Pull requests with new languages or better translations are very welcome!

## Privacy

- No local server and no open ports.
- The only internet request is the update check: an anonymous request to the public GitHub API
  (`api.github.com/repos/Oni-Saitama/FocusMixer/releases/latest`). You can turn it off in the settings.
- No telemetry, no accounts, no ads.

## License

[MIT](LICENSE)

<a href="https://slint.dev"><img src="https://raw.githubusercontent.com/slint-ui/slint/master/logo/MadeWithSlint-logo-light.svg" alt="Made with Slint" height="48"></a>
