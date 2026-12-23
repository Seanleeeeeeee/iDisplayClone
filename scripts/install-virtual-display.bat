@echo off
setlocal EnableExtensions
chcp 65001 >nul
cd /d "%~dp0.."

echo ============================================================
echo  iDisplayClone - Virtual Extended Display Installer
echo  Driver: Virtual Display Driver 26.12.3 (MIT, SignPath signed)
echo  Source: github.com/VirtualDrivers/Virtual-Display-Driver
echo ============================================================
echo.

net session >nul 2>&1
if errorlevel 1 (
  echo [INFO] Requesting administrator privileges...
  powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
  exit /b 0
)

set "SRC=%CD%\assets\virtual-display\driver"
rem On 64-bit Windows, %ProgramW6432% always points to C:\Program Files even
rem when this batch runs inside a 32-bit cmd.exe (SysWOW64 redirection).
set "PF64=%ProgramW6432%"
if not defined PF64 set "PF64=%ProgramFiles%"
set "DST=%PF64%\iDisplayClone\VirtualDisplay"
if not exist "%SRC%\MttVDD.inf" (
  echo [ERROR] Driver files missing: %SRC%\MttVDD.inf
  pause
  exit /b 1
)

if not exist "%DST%" mkdir "%DST%"
copy /Y "%SRC%\*" "%DST%\" >nul
echo [1/3] Driver copied to: %DST%

echo [2/3] Locating 64-bit pnputil.exe...
set "PNPUTIL="
if exist "%SystemRoot%\Sysnative\pnputil.exe" set "PNPUTIL=%SystemRoot%\Sysnative\pnputil.exe"
if not defined PNPUTIL if exist "%SystemRoot%\System32\pnputil.exe" set "PNPUTIL=%SystemRoot%\System32\pnputil.exe"
if not defined PNPUTIL (
  echo [ERROR] pnputil.exe not found in Sysnative or System32.
  echo         This installer requires Windows 8 or newer (64-bit recommended).
  pause
  exit /b 1
)
echo      Using: %PNPUTIL%
"%PNPUTIL%" /add-driver "%DST%\MttVDD.inf" /install
if errorlevel 1 (
  echo [ERROR] pnputil failed. Please check Windows Driver Signature Enforcement.
  pause
  exit /b 1
)

echo [3/3] Creating virtual display device...
set "DEVCON="
for %%P in ("%PF64%\Windows Kits\10\Tools\x64\devcon.exe" "%SystemRoot%\System32\devcon.exe") do (
  if exist %%~P set "DEVCON=%%~P"
)
if defined DEVCON (
  "%DEVCON%" install "%DST%\MttVDD.inf" Root\MttVDD
) else (
  echo.
  echo ------------------------------------------------------------
  echo  devcon.exe not found. Create the device once via Device Manager:
  echo   1. Win+R -^> devmgmt.msc
  echo   2. Action -^> Add legacy hardware
  echo   3. Install the hardware manually -^> Next
  echo   4. Show all devices -^> Have Disk... -^> Browse to:
  echo      %DST%\MttVDD.inf
  echo   5. Select "Virtual Display Driver" and finish
  echo ------------------------------------------------------------
)

echo.
echo Final step (once):
echo   Settings -^> System -^> Display -^> Extend these displays
echo   Drag the new virtual display to the RIGHT of your main screen.
echo   Then in iDisplaySender choose "Extend" to project the right-side area.
echo.
echo Done.
pause
endlocal
