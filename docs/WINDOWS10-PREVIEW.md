# Windows 10 compatibility (x64)

The MSI and portable packages target Windows 10 1809 (build 17763) or later.
The Microsoft Store package still targets Windows 11.

Windows App SDK 1.8 supports this platform baseline. Microsoft servicing/support
depends on the Windows edition and release lifecycle. This does not guarantee
all Enhanced Snap features have been validated on Windows 10.

The MSI checks the 64-bit registry build number; the runtime checks the same
minimum. Windows 10 uses a system title bar, solid popup and group surfaces,
and system window corners instead of Windows 11 visual effects. The settings
size persistence, larger layout cards, optional gap fill and held-drag restore
mechanics remain in place.

## Desktop acceptance
- Confirm winver reports build 17763 or higher and System type is 64-bit.
- Prefer the portable ZIP first; confirm the engine and Settings open.
- Test the MSI install, settings-window resizing/reopen, drag-to-top with
  several custom layouts, disable automatic gap filling, then drag a newly
  snapped window out while holding the button; size and grip should restore
  without oscillation.
- Quit and verify the original Windows Snap behavior is restored.

CI builds and unit-tests the package on a Windows build host. The installation and desktop behavior were manually validated on Windows 10
Enterprise 2004 (build 19041.508). Older builds at the minimum baseline have
not been tested on an interactive desktop.
