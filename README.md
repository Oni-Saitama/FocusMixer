<h1 align="center">Focus Mixer</h1>

<p align="center">
  <b>Your keyboard's volume wheel or volume keys control only the app in the foreground – the Windows volume stays where it is.</b><br><br>
  <a href="https://github.com/Oni-Saitama/FocusMixer/releases/latest/download/FocusMixer.exe"><b>⬇ Download FocusMixer.exe</b></a>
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
- 🤫 **Turn everything else down** – optional: hold Ctrl while using the wheel or keys to change all apps except the one in the foreground.
- 🎹 **Custom shortcuts** for louder, quieter, mute and switching the output device – a single key (e.g. F8) or any combination. One step size for wheel, keys and shortcuts.
- 🎧 **Switch the output device** from the sidebar or with a shortcut – speakers, headphones or monitor in one click. You choose which devices the shortcut cycles through.
- 💬 **On-screen overlay** with app name, icon and volume – on the monitor the app is on, never steals focus.
- 🧩 **Multi-process apps just work** – Chrome, Edge, Firefox, Discord, Spotify, Store apps and games started from launchers are controlled as one app.
- 🔇 **Mute key** mutes only the app in the foreground (optional).
- 🖥️ **Native Windows 11 window** (WinUI 3, Mica) with every app playing sound, real-time level meters and an activity history.
- 🎨 **Light or dark** – follows Windows, or always dark or light, with your Windows accent color.
- 🔄 **Automatic updates** – checks GitHub at startup and installs a new version with one click.
- 🚀 **Autostart** and tray icon.
- 🌍 **12 languages:** English, Deutsch, Français, Español, Italiano, Português, Nederlands, Polski, Türkçe, Русский, 日本語, 简体中文 – follows the Windows language automatically.
- 📦 **One file, no installer** – a single self-contained `.exe` (about 85 MB, includes .NET and the Windows App SDK), nothing else to download.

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

### 📜 Activity

Every change from the wheel, a shortcut or the mixer window, with the old and the new value.

<img src="docs/activity.png" alt="Activity history" width="100%">

### 🔄 Updates

When a new version is out, Focus Mixer shows what's new and installs it with one click.

<img src="docs/update.png" alt="Update dialog with release notes" width="100%">

## Requirements

- Windows 10 (version 2004 or later) or Windows 11
- A keyboard with volume keys or a volume wheel – or any keyboard, using custom shortcuts

## Installation

1. Download [`FocusMixer.exe`](https://github.com/Oni-Saitama/FocusMixer/releases/latest/download/FocusMixer.exe).
2. Put it in a permanent folder (e.g. `Documents\FocusMixer`) and double-click it.
3. Optional: turn on **Settings → Start with Windows**.

> **SmartScreen warning:** The exe is not code-signed, so Windows may show *"Windows protected your PC"*.
> Click **More info → Run anyway**. If you prefer, [build it yourself](#build-from-source) – it takes about a minute.

Updates install themselves: when a new version is out, Focus Mixer shows a dialog (or a tray notification) and replaces the exe with one click.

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
| Ctrl + Louder/Quieter controls all other apps | off | While holding Ctrl, everything except the foreground app gets quieter or louder |
| Shortcuts | not set | Louder, quieter, mute on/off, next output device – a single key or a combination |
| Devices to switch between | all | The output devices the shortcut cycles through |
| Hold the Windows volume | on, 100 % | Resets the master volume to the value you set whenever another program changes it |
| Start with Windows | off | Starts hidden in the tray |
| Open window when the program starts | on | Never opens when started with Windows |
| Check for updates at startup | on | Asks GitHub for a newer release |
| Design | System | System (like Windows), Dark or Light |
| Language | automatic | Automatic or one of 12 languages |
| Overlay / position | on / bottom | Top, center or bottom |

Settings are stored in `%APPDATA%\FocusMixer\settings.json`.

## Limitations

- **Apps running as administrator:** Windows does not let a normal program catch keys while an elevated window is in front. Run Focus Mixer as administrator too if you need that.
- **Keyboard software:** Some vendor tools (e.g. Corsair iCUE, Logitech G HUB) handle the wheel themselves. Set the wheel to the standard volume keys there.
- **Players with their own volume slider** (e.g. VLC) show the same per-app volume that Focus Mixer changes, so their slider moves along. The change itself comes only from Focus Mixer.
- **Browsers:** all windows and tabs of one browser share one volume, because Windows sees them as one app.
- An app appears only once it has opened an audio stream (that is how Windows works).

## Build from source

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download) (or newer); Visual Studio is not required:

```powershell
git clone https://github.com/Oni-Saitama/FocusMixer.git
cd FocusMixer
.\build.ps1      # or double-click build.bat
```

This creates `FocusMixer.exe` in the project folder. Every push is built by GitHub Actions; a tag like `v1.2.0` publishes a release automatically.

## How it works

| Part | File | What it does |
|---|---|---|
| Keyboard hook | `src/Host.cs`, `src/Hotkeys.cs` | Low-level keyboard hook catches the volume keys and custom shortcuts and swallows them |
| Audio engine | `src/Engine.cs`, `src/CoreAudio.cs` | Windows Core Audio sessions per app, master volume lock, output device switching, focus detection |
| Tray and overlay | `src/Host.cs`, `src/Osd.cs` | Per-pixel-alpha layered window, click-through, never activates |
| Updates | `src/Updater.cs` | Reads the latest GitHub release, downloads the exe and swaps it in |
| Window | `src/Ui/` | WinUI 3 (XAML), talks to the audio engine directly; the designs live in `src/Ui/Theme.cs` |

All audio work runs on one dedicated thread; the keyboard hook returns immediately.

## Add a language

1. Open `src/Ui/i18n.json`, copy the `en` block under `langs` and change the code (e.g. `sv`), the native name and the texts. The numbers are positions in the `keys` list (the German originals).
2. Add the same code to `Supported` in `src/Lang.cs` (and optionally translate the tray and overlay texts there).
3. Run `build.ps1` – done. Pull requests with new languages or better translations are very welcome!

## Privacy

- No local server and no open ports.
- The only internet request is the update check: an anonymous request to the public GitHub API
  (`api.github.com/repos/Oni-Saitama/FocusMixer/releases/latest`). You can turn it off in the settings.
- No telemetry, no accounts, no ads.

## License

[MIT](LICENSE)
