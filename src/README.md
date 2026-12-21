# MSI Performance Keyboard Utility v1.0.5

Portable Windows x64 application for MSI Vector GP78 HX 13VI / MS-17S1 and supported EC firmware 17S1IMS1.113 only. Windows 10/11 with .NET Framework 4.8 and administrator access required.

## Installation
1. Exit the old utility completely via the tray menu.
2. Extract the ZIP into a permanent folder. Replace the previous executable in its existing folder to retain the startup task path.
3. Launch MSI Performance Keyboard Utility.exe and approve the administrator prompt.
4. Check Settings for startup status; repair if necessary.

## Changes in v1.0.5\n- Fixed a profile change requested while Cooler Boost is on: the utility now queues boost off, restores the pre-boost profile, then applies the requested profile. Operations remain sequential and are canceled after uncertain reads or failures.\n- Corrected indicator placement to align with the physical display boundary and use a DPI-aware edge anchor.\n\n## Changes
- Home, Diagnostics and Settings now share one window. The diagnostic log, copy and refresh actions are on the Diagnostics page.
- Record independent shortcuts in Settings: click a shortcut field, hold one side-specific Ctrl, Shift or Alt key, then press an arrow, letter, digit, F-key, Home/End, Page Up/Down, Insert or Delete. Apply shortcuts to save. Individual shortcuts can be disabled or restored to defaults. Default: Right Ctrl + Down (profile), Right Ctrl + Up (Cooler Boost). The old Ctrl+Alt fallback has been removed. Release the modifier to confirm the selection. Existing primary shortcut settings are migrated.
- Both selectors accept inputs while a previous verified operation is still running. Requests are serialized; consecutive pending requests of the same kind coalesce to the latest target. Cooler Boost turns on Extreme Performance and restores the previous profile when disabled; choose a different profile after requesting boost off. A failed operation or external state change cancels pending requests and disarms hardware control.
- Settings now includes System (default), Light and Dark appearance, plus top-left or top-right corner indicator position. Indicator colors are brighter: red, blue and green; the indicator displays verified EC profile only. The existing overlay remains dark.
- Retains the 10-second default startup delay, task repair and verification, read-only startup retries, single-click tray restore, two-second selector fade, and indicator visibility/size.

## Safety and verification
The hardware/firmware allowlist, EC write allowlist, preflight checks, verified sequential hardware operations and failure behavior are unchanged. No speculative hardware writes or MSI Center synchronization. Do not use competing fan/profile controllers simultaneously. CI checks the freshly compiled x64 EXE version and runs mock EC and selector queue tests. Physical MSI hardware, real keyboard-hook behavior, sign-in, actual dark theme rendering and corner placement require validation on the target machine. Some native Windows controls may retain OS styling. The executable is unsigned; verify the included SHA-256 if desired. No manual compilation is needed.
