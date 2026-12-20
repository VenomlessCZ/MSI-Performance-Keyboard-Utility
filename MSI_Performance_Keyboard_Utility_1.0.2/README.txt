MSI Performance Keyboard Utility 1.0.2
======================================

Update: permanent performance indicator
- Red: Extreme Performance
- Blue: Balanced
- Green: ECO-Silent
- Top right of the primary display, 9 logical pixels per side by default, flush triangular corner; adjustable 4–20 px.
- Updates from verified EC readbacks, not the shortcut selection preview.
- Hides when EC state is unknown/unverified; remains visible when the app is in the tray.
- The "Show performance indicator (top right)" checkbox is on by default and remembers your preference.
- Resolution, primary monitor and DPI positioning are rechecked every second while visible.

Installation (Windows 10/11):
1. Exit the previous utility fully using its tray menu.
2. Extract this ZIP into a permanent folder.
3. Run Build once\Build.cmd. It builds Application\MSI Performance Keyboard Utility.exe using the Windows .NET Framework compiler.
4. Open that EXE and approve the administrator prompt.
5. If you had Windows startup enabled and moved to a new folder, uncheck and recheck the Windows sign-in setting to update the scheduled task path.

No compiled EXE is included: the original 1.0.0 archive contained build-on-Windows source, and the development environment does not have a Windows C# compiler. Hardware compatibility, actual click-through, DPI handling and overlay rendering have not been retested on Windows in this release. The existing hardware backend and controls are unchanged. Static checks verified the changes and positioning arithmetic.

Ordinary desktop and borderless applications should support the overlay; exclusive fullscreen or protected Windows desktop surfaces may cover it.
