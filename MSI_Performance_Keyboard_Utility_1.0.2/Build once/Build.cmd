@echo off
setlocal
cd /d "%~dp0"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo The Windows .NET Framework C# compiler was not found. Windows 10/11 with .NET Framework 4.8 is required.
  if /i not "%~1"=="--quiet" pause
  exit /b 1
)
if not exist "..\Application" mkdir "..\Application"
echo Building MSI Performance Keyboard Utility 1.0.2 from the included source...
"%CSC%" /nologo /win32icon:App.ico /win32manifest:app.manifest /target:winexe /platform:x64 /optimize+ /out:"..\Application\MSI Performance Keyboard Utility.exe" /reference:System.dll /reference:System.Core.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll /reference:System.Management.dll MSIHotkeyManager.cs
if errorlevel 1 (
  echo Build failed.
  if /i not "%~1"=="--quiet" pause
  exit /b 1
)
echo Build succeeded: Application\MSI Performance Keyboard Utility.exe
if /i not "%~1"=="--quiet" pause
exit /b 0
