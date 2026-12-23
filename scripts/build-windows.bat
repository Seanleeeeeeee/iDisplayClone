@echo off
setlocal EnableExtensions
cd /d "%~dp0..\windows\iDisplaySender"

echo ==================================================
echo  iDisplaySender - Windows build script
echo ==================================================
echo.

echo [1/3] Locating MSBuild...
set "MSB="
if exist "%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\MSBuild.exe" set "MSB=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\MSBuild.exe"
if not defined MSB if exist "%WINDIR%\Microsoft.NET\Framework\v4.0.30319\MSBuild.exe" set "MSB=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\MSBuild.exe"
if not defined MSB (
  echo [ERROR] MSBuild not found. Install .NET Framework 4.5+ or Visual Studio.
  echo.
  pause
  exit /b 1
)
echo       Using: %MSB%
echo.

echo [2/3] Building Release configuration...
"%MSB%" "iDisplaySender.csproj" /p:Configuration=Release /t:Rebuild /v:minimal %*
if errorlevel 1 (
  echo.
  echo [ERROR] Build FAILED. See compiler messages above.
  echo.
  pause
  exit /b 1
)
echo.

echo [3/3] Build OK.
echo.
echo Executable:
echo   %CD%\bin\Release\iDisplaySender.exe
echo.
echo Keep this window open, then press CONNECT on the iPad receiver.
echo.
pause
endlocal
