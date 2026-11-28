@echo off
chcp 65001 >nul
cd /d "%~dp0"
echo ============================================
echo  Publish existing subscription.txt to GitHub
echo  Repo: cheney-hub/free-clash
echo ============================================
echo.
V2RaySubUpdater.exe --publish-only
set RC=%ERRORLEVEL%
echo.
pause
exit /b %RC%
