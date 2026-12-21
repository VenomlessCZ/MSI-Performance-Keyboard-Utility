# MSI Performance Keyboard Utility v1.0.7

Portable Windows x64 application for MSI Vector GP78 HX 13VI / MS-17S1 and supported EC firmware 17S1IMS1.113. Windows 10/11 with .NET Framework 4.8 and administrator access required.

## Installation
1. Exit the old utility completely via the tray menu.
2. Extract this ZIP into a permanent folder. Replace the previous executable in its existing folder to retain the startup task path.
3. Launch MSI Performance Keyboard Utility.exe and approve the administrator prompt.
4. Check Settings for startup status; repair if needed.

## Changes in v1.0.7
- Rebuilt Settings layout with grouped sections and dividers, consistent control alignment, and a scrollable page that fits smaller screens.
- Appearance and indicator dropdowns follow the selected System, Light or Dark theme.
- Startup delay and repair controls, shortcut buttons, labels and indicator options now share aligned rows.

Hardware safeguards, monitor-aware indicator positioning, shortcut behavior, startup support and profile/Cooler Boost sequencing are retained. The utility remains restricted to its existing hardware and firmware allowlist. Avoid simultaneous fan/profile changes in MSI Center or other utilities.

GitHub Actions compiles the x64 executable and runs mock EC, queue, shortcut and indicator edge-logic tests. Physical MSI hardware, real keyboard-hook behavior, actual Windows theme styling and layout on the target display require testing on the target machine. Some native Windows controls may retain OS styling. The executable is unsigned; verify the included SHA-256 if desired. No manual compilation is needed.
