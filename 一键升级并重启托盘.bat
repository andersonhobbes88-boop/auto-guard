@echo off
setlocal EnableExtensions
set "DEST=%LOCALAPPDATA%\Programs\PiAgent"
set "SRC=%~dp0"

echo ============================================
echo   AutoGuard v1.1 - Upgrade
echo ============================================
echo   Source : %SRC%
echo   Target : %DEST%
echo.
echo   [!] The tray will restart.
echo       Pi Web (port 30141) will be unavailable for a few seconds.
echo.
pause

if not exist "%DEST%" (
  echo [ERROR] Target folder not found: %DEST%
  echo         Run PiAgentTray.exe first to install.
  pause
  exit /b 1
)

echo.
echo [1/4] Stopping old tray...
taskkill /IM PiAgentTray.exe /F >nul 2>&1
timeout /t 2 /nobreak >nul

echo [2/4] Copying program...
copy /Y "%SRC%PiAgentTray.exe" "%DEST%\PiAgentTray.exe" >nul
if errorlevel 1 goto COPYFAIL

echo [3/4] Deploying services.d and docs...
if not exist "%DEST%\services.d" mkdir "%DEST%\services.d"
xcopy /Y /I "%SRC%services.d\*.json" "%DEST%\services.d\" >nul
copy /Y "%SRC%*.md" "%DEST%\" >nul

echo [4/4] Starting new version...
start "" "%DEST%\PiAgentTray.exe" --tray

echo.
echo ============================================
echo   DONE
echo ============================================
echo   1) Hover the tray icon: tooltip should say "AutoGuard"
echo   2) Open the window: list should include "WeChat Bridge (Pi)"
echo   3) Check log: %LOCALAPPDATA%\PiAgent\logs\
echo.
timeout /t 8
exit /b 0

:COPYFAIL
echo.
echo [ERROR] Copy failed - the tray is probably still running.
echo         Right-click the tray icon, choose Exit, then run this again.
echo.
pause
exit /b 1
