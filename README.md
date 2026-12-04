# Mac Look

A macOS-style desktop for Windows 11, rendered in liquid glass. One small `.exe`, no installer, and it keeps itself up to date.

## Features

- **Menu bar** with the active app's name, File / Edit / View / Window / Help menus that drive the app you're in, a battery on laptops (with the percentage if you like), Wi-Fi and Sound drop-downs, Spotlight, Control Center and a clock. Transparent like macOS Tahoe (its text turns dark over light wallpapers), or a Liquid Glass bar.
- **Dock** with spring-physics magnification, bounce on launch, open-app dots, Downloads and Recycle Bin. It auto-hides over your windows, pops up when your mouse touches the bottom edge, and stays up when nothing covers it.
- **Stacks**: click Downloads (or any folder) in the Dock and its newest files fan out above it with thumbnails, or open as a grid when there are many. Right-click the folder to pick Fan or Grid.
- **Quick Look**: select a file in File Explorer and press Space to preview it: photos, text and code, videos and music, and the size and dates of everything else. Space or Esc closes it, and the arrow keys move to the next file. Space works as normal while you're renaming or typing in a box.
- **Liquid glass** everywhere: the dock, menu bar, menus and panels frost and bend what's behind them, with curved, refracting edges and light catching the rim. The Dock, menu bar and System Settings follow what's really behind them (live wallpapers too), and a **Liquid Glass** slider in Control Center goes from crystal clear to frosted.
- **Launchpad**: tap the Windows key for pages of apps (7 × 5, page dots, swipe / scroll / arrow keys to flip), with search. Shortcuts to apps you've uninstalled are left out.
- **Desktop widgets** in Small, Medium and Large, on glass that comes from your wallpaper. They sit on the desktop behind your windows and fade back while an app is in front. Drag them around, right-click to resize or remove, and add more from **Edit Widgets…** (Notification Center or System Settings → Desktop & Dock).
  - **Weather** for the place set in Storm Central, where Windows says you are (with location turned on in Windows), or a city you type in: hourly and 5-day forecast, and severe-weather alerts in the US. Forecasts come from Open-Meteo and alerts from the National Weather Service. All that's sent is the place: your location rounded to about a kilometre, or the city name you type to find it. When the place comes from Windows, its name comes from BigDataCloud's free reverse geocoder.
  - **Storm Central**, with tabs like the app's main page. **Daily**: the forecast, hourly and 5-day. **Radar**: a live radar scope centred on you, out to 100 miles: storm cells as blips in Storm Central's colours (storm, hail, rotation, tornado signature) that flare as the beam sweeps past, each with a tail showing where it's heading, plus how many there are, the strongest, and when one will reach you. **Alerts**: the warnings out for your place in the National Weather Service's colours, storms on their way, today's severe-storm risk from the Storm Prediction Center, and Storm Central's newest story. **Air**: the air quality index, PM2.5, ozone and UV. On its own it shows Alerts while a warning is out or a storm is coming, and Daily otherwise; click a tab (or the dots on the small one) to keep it there. Uses the place set in Storm Central, where Windows says you are, or a city you type in; click the card to open Storm Central. Storm cells and storm tracking come from Storm Central, air quality from Open-Meteo. All that's sent is the place, rounded to about a kilometre. Radar, warnings and storm tracking cover the US. The radar scope only turns while you're looking at the desktop, and rests while an app is in front.
  - **Claude**: ask from the desktop and the Claude app opens with your question, or jump to Claude Code or Cowork. Uses the web if the app isn't installed.
  - **Ask AI**: one box for Claude, ChatGPT, Gemini, Copilot, Perplexity and Ollama. Gemini and Copilot can't be handed a question in a link, so it's copied for you to paste.
  - **Local AI**: answers from a model on your own PC through Ollama, with nothing sent anywhere. If Ollama isn't set up yet, it walks you through it and picks the model that suits your PC's graphics card, memory and free space.
  - **Clock** (analog or digital, here or any city, or a world clock with the cities you choose), **Calendar**, and **App Shortcut** for any app you like.
- **Your region, your way**: 12- or 24-hour time, the first day of the week, and °F or °C all start from your Windows region settings and can be changed in System Settings → Menu Bar.
- **Mission Control** (Ctrl+Alt+Up): every open window as a live thumbnail that flies out from where it really is, with a Spaces strip of your Windows virtual desktops along the top.
- **Spotlight** (Alt+Space): Apps, Files, Actions and Clipboard tabs, a calculator and web search. Clipboard history stays in memory only and skips passwords that apps mark as private. Programmer leftovers (Python and Node.js consoles, IDLE, manuals, uninstallers, installers) stay out of the results, so it lists real apps.
- **Control Center** and **Notification Center** with display brightness (laptop screens and DDC/CI monitors), volume, dark mode, Stage Manager, media controls, a calendar and more.
- **Premium icons**: every app icon on a glossy rounded plate, macOS Tahoe's Clear or Tinted looks, or your own PNG per app (right-click → Change Icon…).
- **Glass window frames**: frosted title bars and rounded corners on every app window, including File Explorer.
- **Window animations**: every window zooms open once it has finished drawing, shrinks away when it closes, and genies into the dock when you minimize it.
- **Stage Manager**: the window you're using stays in the middle, the others wait in a 3D strip on the left.
- **Window tiling**: drag a window to the left, right or top edge for a glass preview, let go to fill that part of the screen. Windows' own drag-to-edge snapping is paused while it's on.
- **Live Activities** in the menu bar for music and timers (right-click the clock), and a **Music mini player** with album-art colours.
- **Screen Saver**: an Aerial flight over mountains with Morning / Day / Evening / Night lighting, or Retro vector lines. It's a screen saver, not a lock.
- **Lock Screen**: your wallpaper on Windows' lock screen (a live wallpaper's still too), without Windows' tips and fun facts, and Mac-style fades: locking fades into a Mac lock screen with a big clock, the date and your account picture, and unlocking fades it away into your desktop. Windows' own password box stays (no app may draw over it, which is what keeps it safe). Windows shows its lock screen before Mac Look starts, so the picture stays when you quit; turning it off in Settings or uninstalling puts Windows' own picture and tips back.
- **Window switcher (Alt+Tab)**: every open window as a live card on a glass panel, with a gliding highlight; let go to zoom into the window you picked. Or a row of app icons, like Command-Tab on a Mac.
- **Traffic lights**: Mac red / yellow / green buttons over every app's own buttons (or on the left, or off).
- **System Settings for Windows**: a Mac-style settings app with a searchable sidebar covering Wi-Fi, Bluetooth, Sound, Displays, Wallpaper, Storage, Users, Privacy and more, plus every Mac Look option.
- **Customizable Launchpad**: pin apps to the top, drag to rearrange, rename, hide, change icons, add your own apps.
- **Hot Corners**, **screenshot shortcuts** (Ctrl+Shift+3 / 4 / 5 with a floating preview), **Force Quit** (Ctrl+Alt+Esc) and **About This PC**.
- **Dock editing like a Mac**: drag icons to reorder, drag one off the Dock to remove it.
- **Settings** window for dock size, magnification, auto-hide, clock format, light/dark, accent colour, glass frost/tint/refraction/shine, and the apps in your dock.

## Install

1. Download **`MacLook.zip`** from the [latest release](https://github.com/KingCreeper531/MacLook/releases/latest) and extract it.
2. Run **`MacLookSetup.exe`** and click **Install**. It installs just for you (no admin prompt), adds Start menu and Desktop shortcuts, and can open Mac Look at sign-in.

Prefer no installer? Download `MacLook.exe` instead and run it from anywhere.

Windows SmartScreen may warn you because the app isn't code-signed. Choose **More info → Run anyway**.

Updates install automatically. You can turn that off, or check by hand, in **Settings → General**.

**Uninstall:** Windows Settings → Apps → Installed apps → Mac Look → Uninstall. Your taskbar and wallpaper are put back.

Silent options for scripting: `MacLookSetup.exe --silent [--no-launch]` and `MacLook.exe --uninstall --quiet`.

## Quitting and the Windows taskbar

Mac Look hides the Windows taskbar while it runs and puts it back when you quit (brush icon in the menu bar → **Quit Mac Look**). If it ever gets force-closed and something stays changed (taskbar hidden, a window left invisible or minimized, Windows' minimize animation or drag-to-edge snapping off), run:

```
MacLook.exe --restore
```

The next start of Mac Look does the same.

## Antivirus warnings

Mac Look is not code-signed yet, so a few antivirus engines may flag it as "unknown" (it hides the taskbar, watches the Windows key and takes screenshots for the glass effect, which heuristic scanners sometimes dislike). All the source code is in this repo, and you can build it yourself with `build.ps1`.

## Fully see-through File Explorer

Mac Look only changes other apps' windows through public Windows APIs (title bar material, corners and borders). To make the *inside* of File Explorer translucent, use the **Translucent Windows** mod in [Windhawk](https://windhawk.net/).

## Build from source

No SDK needed. This uses the C# compiler that ships with Windows (.NET Framework 4.x):

```
powershell -ExecutionPolicy Bypass -File build.ps1
```

`MacLook.exe` and `MacLookSetup.exe` are written next to `build.ps1`. Settings, the dock list and custom icons live in `%AppData%\MacLook`.

**Self-test:** `MacLook.exe --selftest <folder>` opens every part of Mac Look and saves a picture of each into the folder, drawn over your wallpaper (not a screenshot), then quits. Start it on a separate desktop (`CreateDesktop`) and nothing appears on your screen; it never changes your taskbar, settings or other Windows settings. Add `--windows <app.exe>` to open and close that app's windows ten times with the real animations and Mac buttons and log what happened, or `--windows <app.exe> --stage` / `--tiling` to test Stage Manager or tiling.

## Releasing an update

1. Bump the version in `src/Program.cs` (`AssemblyVersion`).
2. Build, then publish a GitHub release whose tag is the new version (for example `v2.3.0`) with both `MacLook.exe` and `MacLookSetup.exe` attached. The updater downloads `MacLook.exe`.

Running copies pick it up within a few hours, or right away with **Check for Updates**.

## Credits

Some interaction ideas (spring dock, elastic slider, glare hover, blur-in) were inspired by [React Bits](https://github.com/DavidHDev/react-bits) and re-implemented natively. All artwork is drawn by Mac Look itself, and app icons come from the apps installed on your PC.

Mac Look is an independent project and is not affiliated with or endorsed by Apple Inc. macOS is a trademark of Apple Inc.
