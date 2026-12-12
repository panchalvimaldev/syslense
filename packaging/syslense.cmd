@echo off
rem SysLense: install, status, uninstall. Run from an elevated prompt.
setlocal
set "AGENT=%~dp0Agent\syslense-agent.exe"
set "APP=%~dp0App\syslense-server.exe"
if /i "%~1"=="install" goto install
if /i "%~1"=="status" goto status
if /i "%~1"=="uninstall" goto uninstall

echo SysLense
echo.
echo   syslense install [--port n]               Install or update SysLense on this server.
echo                                             --port: the Agent's local port, default 7444.
echo   syslense status                           Show the services and the connection between them.
echo   syslense uninstall [--keep-data] [--yes]  Remove SysLense and the data it collected.
echo.
echo Run install and uninstall from an elevated (Administrator) prompt.
if "%~1"=="" exit /b 0
if /i "%~1"=="help" exit /b 0
exit /b 2

:install
"%AGENT%" install-all %2 %3 %4 %5
exit /b %errorlevel%

:status
"%AGENT%" status
echo.
"%APP%" status
exit /b %errorlevel%

:uninstall
"%AGENT%" uninstall-all %2 %3 %4
if not "%errorlevel%"=="10" exit /b %errorlevel%

rem Everything is removed except this folder, which the uninstaller was running from.
cd /d "%SystemRoot%"
rmdir /s /q "%~dp0Agent"
rmdir /s /q "%~dp0App"
del /q "%~dp0README.md" "%~dp0LICENSE" "%~dp0SECURITY.md" "%~dp0THIRD-PARTY-NOTICES.md" 2>nul
if exist "%~dp0Agent" goto leftover
if exist "%~dp0App" goto leftover
echo SysLense is removed.
rem One line: after (goto) this file is closed, so it can delete itself.
(goto) 2>nul & del /q "%~f0" & rmdir "%~dp0." 2>nul & cmd /c exit 0

:leftover
echo Some files in "%~dp0" are in use. Delete this folder yourself.
exit /b 1
