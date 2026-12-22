@echo off
REM ============================================================================
REM iDisplayClone - start web preview (Windows, zero cost, no Apple account)
REM 1) start WebSocket bridge (TCP 8900 -> WS 8765)
REM 2) open preview page in default browser
REM Keep the bridge window OPEN while using "live" mode.
REM ============================================================================
setlocal
cd /d "%~dp0.."

echo.
echo ============================================================
echo   iDisplayClone - Web Preview
echo ============================================================
echo.

REM --- check python ---
where python >nul 2>&1
if errorlevel 1 (
  echo [ERROR] Python not found in PATH.
  echo   Install Python or add it to PATH, then retry.
  goto :fail
)

REM --- start bridge in a new window ---
echo [1/2] Starting WebSocket bridge (TCP 8900 -^> WS 8765) ...
start "iDisplayClone WS Bridge" cmd /c "python \"%~dp0ws_bridge.py\" & pause"

REM --- open preview page ---
echo [2/2] Opening preview page in browser ...
start "" "%~dp0..\preview\index.html"

echo.
echo ============================================================
echo   DONE.
echo   - Browser opened the preview page (demo mode by default).
echo   - To see REAL screen:
echo       1. Run iDisplaySender.exe (listens on TCP 8900)
echo       2. Switch page to "Real Connection", click Connect
echo   - Keep the "WS Bridge" window open while connected.
echo ============================================================
echo.
pause
exit /b 0

:fail
echo.
pause
exit /b 1
