@echo off
REM ============================================================================
REM iDisplayClone - one-click push to Git remote (Windows)
REM Run this AFTER you created an empty repo on GitHub/Gitee/GitLab/CNB.
REM It will: set git identity -> add/update origin -> commit -> push.
REM credential helper uses Windows Credential Manager (browser/token login).
REM ============================================================================
setlocal
cd /d "%~dp0.."

echo.
echo ============================================================
echo   iDisplayClone - Push to Git remote
echo ============================================================
echo.

REM --- 1. git identity (local to this repo only) ---
echo [1/5] Git identity
echo   Current: "%GIT_AUTHOR_NAME%" is not read here; using repo config.
echo   Enter the name to use for commits (press Enter to keep default):
set "GIT_NAME="
set /p GIT_NAME="  Name [iDisplayClone Builder]: "
if "%GIT_NAME%"=="" set "GIT_NAME=iDisplayClone Builder"
echo   Enter the email for commits (press Enter to keep default):
set "GIT_EMAIL="
set /p GIT_EMAIL="  Email [builder@idisplayclone.local]: "
if "%GIT_EMAIL%"=="" set "GIT_EMAIL=builder@idisplayclone.local"
git config user.name "%GIT_NAME%"
git config user.email "%GIT_EMAIL%"
echo   Set: %GIT_NAME% ^<%GIT_EMAIL%^>

REM --- 2. credential helper ---
echo.
echo [2/5] Configure credential manager
git config credential.helper manager
echo   credential.helper = manager (Windows Credential Manager)

REM --- 3. remote URL ---
echo.
echo [3/5] Remote repository URL
echo   Examples:
echo     GitHub:   https://github.com/YOUR_NAME/iDisplayClone.git
echo     Gitee:    https://gitee.com/YOUR_NAME/iDisplayClone.git
echo     GitLab:   https://gitlab.com/YOUR_NAME/iDisplayClone.git
echo     CNB:      https://cnb.cool/YOUR_NAME/iDisplayClone.git
echo.
set "REPO_URL="
set /p REPO_URL="  Paste your repo HTTPS URL: "
if "%REPO_URL%"=="" (
  echo   [ERROR] No URL entered.
  goto :fail
)

git remote remove origin 2>nul
git remote add origin "%REPO_URL%"
echo   origin = %REPO_URL%

REM --- 4. commit any pending changes ---
echo.
echo [4/5] Commit pending changes (if any)
git add -A
git commit -m "chore: update before cloud build" 2>nul
if errorlevel 1 echo   Nothing to commit (already clean).

REM --- 5. push ---
echo.
echo [5/5] Push to origin (branch: master)
echo   >>> A login window / browser may pop up for the first push. <<<
echo   >>> GitHub/GitLab: sign in with browser.                      <<<
echo   >>> Gitee/CNB: use your username + ACCESS TOKEN as password.  <<<
echo.
git push -u origin master
if errorlevel 1 goto :pushfail

echo.
echo ============================================================
echo   PUSH OK!
echo   Next: connect this repo to Codemagic and trigger a build.
echo   See docs/CLOUD_BUILD_GUIDE.md
echo ============================================================
echo.
pause
exit /b 0

:pushfail
echo.
echo [PUSH FAILED] Common causes:
echo   1. Wrong URL / no permission  - check repo URL and your account.
echo   2. Auth failed                - GitHub/GitLab: retry browser login;
echo                                  Gitee/CNB: use access TOKEN as password.
echo   3. Remote not empty           - create the repo EMPTY (no README/license).
echo.
pause
exit /b 1

:fail
pause
exit /b 1
