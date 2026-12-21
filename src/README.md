# MSI Performance Keyboard Utility v1.0.6

Portable Windows x64 application for MSI Vector GP78 HX 13VI / MS-17S1 and supported EC firmware 17S1IMS1.113. Windows 10/11 with .NET Framework 4.8 and administrator access required.

## Installation
1. Exit the old utility completely via the tray menu.
2. Extract this ZIP into a permanent folder. Replace the previous executable in its existing folder to retain the startup task path.
3. Launch MSI Performance Keyboard Utility.exe and approve the administrator prompt.
4. Check Settings for startup status; repair if needed.

## Changes in v1.0.6
- When a profile is selected during Cooler Boost, queue boost off, restore the previous profile, then apply the selected profile.
- The corner indicator now checks for an adjacent display before extending past an edge, preventing it from spilling across a shared monitor boundary. It retains edge bleed on exposed outer edges.
- Added regression checks for shared-edge clipping at standard and high DPI.

## Existing features
- One window for Home, Diagnostics and Settings.
- Record independent shortcuts in Settings: hold one side-specific Ctrl, Shift or Alt key, then press an arrow, letter, digit, F-key, Home/End, Page Up/Down, Insert or Delete. Apply to save, disable either shortcut, or restore defaults. Default: Right Ctrl + Down (profile), Right Ctrl + Up (Cooler Boost). The old Ctrl+Alt fallback is removed.
- Serialized and coalesced queued requests; failed operations or detected external state changes cancel queued requests and disarm hardware controls.
- Cooler Boost automatically selects Extreme Performance and restores the previous profile when disabled.
- System (default), Light and Dark appearance, top-left or top-right indicator, two-second selector fade, single-click tray restore, and a 10-second default startup delay.

## Safety and verification
The hardware/firmware allowlist, EC write allowlist, preflight checks, verified sequential hardware operations and failure behavior remain in place. No speculative hardware writes or MSI Center synchronization. Avoid simultaneous fan/profile changes in MSI Center or other utilities.

GitHub Actions compiles the x64 executable and runs mock EC, queue, shortcut and indicator edge-logic tests. Physical MSI hardware, multi-monitor rendering, real keyboard-hook behavior, Windows startup and theme rendering require validation on the target machine. Some native Windows controls may retain OS styling. The executable is unsigned; verify the included SHA-256 if desired. No manual compilation is needed.
