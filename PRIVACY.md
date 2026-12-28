# Privacy policy

**Enhanced Snap** · Update feature

Enhanced Snap is a window-management utility. Window management runs locally on your PC; the optional update feature connects to the public GitHub repository. Enhanced Snap does not collect, sell, or share personal information, and does not send window contents, settings, or diagnostic logs to a service.

## What Enhanced Snap does on your PC

- **No telemetry.** Enhanced Snap does not run analytics, advertising, accounts or crash reporting.
- **Optional updates.** When you manually check for an update or enable automatic checks, Enhanced Snap requests release metadata from the public VikaKumaChR/EnhancedSnap repository on GitHub. If you request or enable update downloads, it fetches the release installers and checksums. GitHub receives normal connection metadata (such as your IP address) according to its own privacy notice. No window data, local diagnostic logs, or account credentials are uploaded. Automatic update access can be turned off in Settings.
- **Windows and pointer.** To snap windows it follows window moves and the pointer position while you drag a window,
  and reads window positions, sizes, titles and app names to arrange them, group them and label snap groups.
- **Keyboard shortcuts.** It watches for its shortcuts — Win + arrow keys, Win + Z, Alt + Tab, Win + Tab, and Shift or
  Ctrl while you drag a window — as they happen. Keystrokes are not recorded, stored or sent anywhere.
- **Window pictures.** To show snap groups in taskbar previews, Alt + Tab, Task View and Snap Assist, it captures
  pictures of the grouped windows in memory and hands them to Windows for display. They are never saved to disk or
  sent anywhere, and are released when no longer needed.
- **Windows Snap setting.** While it runs with *Replace Windows Snap* on, it turns off the *Snap windows* setting in
  Windows and turns it back on when Enhanced Snap pauses, quits or is uninstalled.

## Files on your PC

- Settings: `settings.json`, and diagnostic logs (when Enhanced Snap starts and stops, and errors; they can include
  the names of apps involved), in `%LOCALAPPDATA%\EnhancedSnap`. The Microsoft Store version keeps them in its own
  package folder, which Windows deletes when you uninstall the app.
- These settings and logs never leave your PC. Downloaded update files and check timestamps are stored locally. Normal update files can be managed via *Settings → About → Open settings folder*. Explicit administrator-mode updates are staged in the administrator-only Enhanced Snap Update Cache under Program Files; no background elevated downloads or silent installation occur.

## Children

Enhanced Snap collects no data from anyone, including children.

## Contact and changes

Questions: open an issue at <https://github.com/VikaKumaChR/EnhancedSnap/issues>. Changes to this policy are published in this file,
with a new effective date.
