# MSI Performance Keyboard Utility v1.0.3

Portable Windows x64 application for MSI Vector GP78 HX 13VI / MS-17S1 and supported EC firmware 17S1IMS1.113 only. Requires Windows 10/11 and .NET Framework 4.8. Administrator access is required for the existing verified EC interface.

## Installation
1. Exit the old utility completely via the tray menu.
2. Extract the release ZIP into a permanent folder. To retain your scheduled-task path, replace the previous executable in its existing folder.
3. Launch MSI Performance Keyboard Utility.exe and approve the administrator prompt.
4. Open Settings to check Windows startup status. Repair startup if necessary.

## Changes
- Compact home with three direct profile tiles, Cooler Boost, Settings, Diagnostics, Hide to tray.
- Dedicated diagnostics window with copy and refresh/diagnose buttons; background logging is retained.
- Persistent shortcut settings: select a side-specific Ctrl, Shift or Alt hold modifier, capture arrow, letter, digit or F-key action keys, and customize fallback modifier pair and keys. Duplicate mappings and Windows registered fallback conflicts are rejected. Default: Right Ctrl + Down (profile), Right Ctrl + Up (boost); Ctrl + Alt + Down/Up fallbacks. Release modifier to confirm. Shortcut changes take effect after closing Settings. Primary hook shortcuts cannot reliably detect conflicts with other keyboard-hook applications.
- Configurable startup delay (10 seconds default), existing startup path repair, registration verification and up to three read-only initialization attempts at sign-in. No write retries.
- Native corner positioning and clipping, persistent visibility/size preferences, single-click tray restore.

The EC backend, firmware/hardware allowlist, sequential verified reads/writes, profile recipes and boost restoration are carried over from v1.0.2. Unknown or changing EC states continue to disable writes. MSI Center synchronization is not implemented. Do not use competing fan/profile controllers simultaneously.

CI compiles the EXE, checks its version and runs mock-EC regression tests. Physical MSI hardware, real keyboard hook behavior, Windows sign-in, visual layout and corner rendering need testing on the target laptop. This is unsigned software; inspect the source and verify the included SHA-256 if desired. No manual compilation is needed for the release ZIP.
