## Focus Mixer 1.3.0

## Rebuilt in Rust
Focus Mixer has been rewritten from scratch in Rust, with a new window built with [Slint](https://slint.dev). It no longer brings along .NET and the Windows App SDK: the download shrinks from 86 MB to 14 MB.

## Memory
- **In the tray:** about 4 MB
- **With the window open:** about 13 MB

## New
- **Nothing playing in front? Control everything else:** when the foreground app is silent, the wheel and the mute key change all other apps.
- **Ctrl + mute key** mutes all other apps, just like Ctrl + louder/quieter changes them (optional).
- **New overlay for all apps:** shows the overall volume and lists every app with its own volume.
- **Remembers more volumes:** apps whose volume Windows forgets, such as Media Player, start again at the volume you set.
- **Setup:** installs for your user without admin rights, with a Start menu entry and an uninstaller. Updating from an older version installs it automatically and keeps your settings.
