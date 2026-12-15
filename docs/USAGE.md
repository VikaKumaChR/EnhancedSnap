# Using Enhanced Snap

[README](../README.md) · [正體中文](USAGE.zh-TW.md)

Snapping puts the windows you have open side by side, so you can see and use several at once — a document next to a
browser, say. Enhanced Snap keeps the way Windows does it and adds rounded corners and spacing.

## Install

| Where | Package | Notes |
| --- | --- | --- |
| [**Microsoft Store**](https://apps.microsoft.com/detail/9p14s84633ll) | Enhanced Snap | Installs and updates through the Store; starts at sign-in (listed in *Settings → Apps → Startup*). Doesn't offer *Snap apps running as administrator*. |
| [**GitHub Releases**](https://github.com/VikaKumaChR/EnhancedSnap/releases/latest) | `EnhancedSnap-<version>-x64.msi` | Per-user install (no admin prompt) into `%LOCALAPPDATA%\Programs\Enhanced Snap`, Start menu shortcut, launches at sign-in, clean uninstall from *Settings → Apps*. Replaces any earlier preview build. |
| | `EnhancedSnap-<version>-x64-portable.zip` | Unzip anywhere and run `EnhancedSnap.exe`. Enable *Launch at sign-in* in Settings if you want it. |

Requirements: **Windows 10 1809** (build 17763) or later, x64, including Windows 11 (Store edition still requires Windows 11). Windows 10 uses system title bars and solid surfaces. Nothing else — the .NET code is compiled to native
code and the Windows App SDK is bundled.

> The GitHub downloads are not code-signed yet. Microsoft Edge may say the file *isn't commonly downloaded*, Chrome may
> call it uncommon, Windows may show *Windows protected your PC* with an unknown publisher, and Smart App Control, if it
> is on, may block them: Windows doesn't know the file yet. Before you open one, check it:
> `Get-FileHash .\EnhancedSnap-<version>-x64.msi` must match the SHA-256 next to the file on the release page and in
> `SHA256SUMS.txt`; if it doesn't, delete the file. Smart App Control has no per-app exception. The
> [Store version](https://apps.microsoft.com/detail/9p14s84633ll) is signed by Microsoft, and Windows doesn't warn about
> it. See also [code signing](CODE_SIGNING.md).

## Update the app

In Settings, check for updates from GitHub Releases. Manual-only is the default; you may enable automatic checks and notifications, or automatic checks and downloads. For MSI installations, the downloaded package is checked against the published SHA-256 and re-checked before opening the Windows Installer with your confirmation. An elevated engine only checks and notifies. An explicit Download and install action in an elevated Settings process uses an administrator-only cache, rather than a user-writable MSI. Portable users can open the release and download a fresh ZIP; the Store edition updates through Microsoft Store. The packages are unsigned; the app does not bypass Windows security prompts or perform unattended installation.

## The basics

**Snap windows side by side.** Drag a window towards the top of the screen: the snap bar peeks out at the top, and
slides all the way down when the pointer reaches the top centre. Drop the window on a layout in it. Snap Assist then shows your
other open windows: click one for each space left.

**Pick your own layouts for the snap layout menu.** The top snap bar shows all enabled layouts together, without
category tabs. The maximize-button and <kbd>Win</kbd> + <kbd>Z</kbd> flyout still has **Default**, **Top and bottom**
and **Custom** tabs. The preferred set appears first in the top gallery; duplicate layouts appear only once.
In the flyout, rest the pointer on a set name or click it to switch. Set up your own in *Settings → Layouts →
Snap layout menu*: turn off Default and Top and bottom to show only your chosen custom group, add built-in or custom layouts, reorder them, or create a new one. The priority selector appears only when more than one group is available. If it is the only available group, the last enabled built-in group cannot be turned off; deleting the last custom layout with both built-in groups off restores Default in the settings.

**Resize them together.** Point at the gap between two windows until a bar appears and the pointer turns into a
resize arrow, then drag. Every window along that gap resizes with it. At the top or bottom of the screen you can grab
the end of the gap too, all the way to the edge.

**Fill an empty space.** Closed a window in a group? Drag any other window over the empty space: a preview shows where
it will go, and dropping it there adds it to the group. Turn off **Fill empty zones when dragging** in **General**
to stop this without disabling the top snap bar or Snap Assist.

**Bring a group back.** Windows you snapped together stay a group. It is listed as **Group | …** when you point at the
app's taskbar button and in <kbd>Alt</kbd> + <kbd>Tab</kbd>; pick it to bring all of its windows back at once.

## Shortcuts

| Shortcut | Action |
| --- | --- |
| Drag to a side / corner / top | Half / quarter / rounded fill; near the top the snap bar peeks, the top centre opens it |
| In the flyout, rest on or click a set's name | Switch between Default, Top and bottom and your Custom set; the top bar shows all enabled layouts directly |
| Hover the maximize button, <kbd>Win</kbd> + <kbd>Z</kbd> | Snap layouts flyout, with the snap bar's sets |
| Hover a gap inside a group, then drag when the resize arrow shows | Resize all adjoining windows together (each stops at its app's minimum size and at a quarter of the display's shorter side) |
| Drag a window over a group's empty space | Join the group in that space |
| <kbd>Alt</kbd> + <kbd>Tab</kbd>, <kbd>Win</kbd> + <kbd>Tab</kbd> | Pick **Group \| …** to bring a whole snap group back (listed first while you're in the group) |
| X on **Group \| …** (taskbar preview, Alt + Tab, Task View) | Close every window of the group |
| <kbd>Shift</kbd> + drag | Show zones and drop the window into one (or *always* show zones; then Shift moves freely) |
| <kbd>Ctrl</kbd> while dragging | Span from the first zone to the current one |
| <kbd>Win</kbd> + <kbd>←</kbd> / <kbd>→</kbd> | Zone on the left / right (continues onto the next monitor) |
| <kbd>Win</kbd> + <kbd>↑</kbd> | Zone above, or fill the screen with rounded corners; again = maximize |
| <kbd>Win</kbd> + <kbd>↓</kbd> | Zone below, back from fill, or unsnap to the original size |

Click the tray icon to open **Settings**; right-click it for *Layouts*, *Pause snapping* and *Quit*.
Running `EnhancedSnap.exe` again also opens Settings.

## Settings and logs

- Settings: `%LOCALAPPDATA%\EnhancedSnap\settings.json` (human-readable; changes apply live)
- Logs: `%LOCALAPPDATA%\EnhancedSnap\logs\` (lifecycle and errors only)
- Microsoft Store version: Windows keeps both in the app's own folder,
  `%LOCALAPPDATA%\Packages\<package>\LocalCache\Local\EnhancedSnap`, and removes them with the app.
  *Settings → About → Open settings folder* opens the right one either way.

Your window data, settings and logs stay on your PC. Enhanced Snap has no telemetry; optional updates connect to GitHub ([privacy](../PRIVACY.md)).
