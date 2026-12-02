@echo off
rem Build PiAgentTray.exe with the csc shipped in .NET Framework (no SDK needed)
setlocal
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe

set SRC=%~dp0src
set OUT=%~dp0PiAgentTray.exe

"%CSC%" /nologo /target:winexe /codepage:65001 /utf8output /optimize+ ^
  /out:"%OUT%" /win32icon:"%~dp0app.ico" /win32manifest:"%~dp0app.manifest" ^
  /r:System.dll /r:System.Core.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll ^
  "%SRC%\Program.cs" "%SRC%\Core.cs" "%SRC%\Supervisor.cs" "%SRC%\Installer.cs" "%SRC%\Ui.cs" "%SRC%\ServiceForm.cs"

if errorlevel 1 (
  echo.
  echo BUILD FAILED
  exit /b 1
)
echo.
echo BUILD OK: %OUT%
endlocal
