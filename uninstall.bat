@echo off
rem ============================================================================
rem  FanPilot - uninstall
rem  Stops the service (fans go back to BIOS control), removes the service, the tray
rem  app, its start-up entry, the shortcut and the program folder.
rem  Settings and history are kept unless you choose to delete them.
rem  Usage: uninstall.bat [nopause] [purge]
rem ============================================================================
setlocal EnableExtensions
rem Use the Windows tools (find, timeout, sc...) even when started from a shell that puts others first on PATH.
set "PATH=%SystemRoot%\System32;%SystemRoot%;%SystemRoot%\System32\WindowsPowerShell\v1.0;%PATH%"
title FanPilot uninstall

net session >nul 2>&1
if errorlevel 1 (
    echo Requesting administrator rights...
    if "%~1"=="" (
        powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath '%~f0' -Verb RunAs" >nul 2>&1
    ) else (
        powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath '%~f0' -ArgumentList '%*' -Verb RunAs" >nul 2>&1
    )
    exit /b
)

set "SVC=FanPilot"
set "DEST=%ProgramFiles%\FanPilot"
set "DATA=%ProgramData%\FanPilot"
set "NOPAUSE="
set "PURGE="
for %%A in (%*) do (
    if /i "%%~A"=="nopause" set "NOPAUSE=1"
    if /i "%%~A"=="purge" set "PURGE=1"
)

rem Running from inside the folder we are about to delete: continue from a copy in %TEMP%.
for %%A in ("%~dp0.") do set "HEREFULL=%%~fA"
for %%A in ("%DEST%") do set "DESTFULL=%%~fA"
if /i "%HEREFULL%"=="%DESTFULL%" (
    copy /y "%~f0" "%TEMP%\fanpilot-uninstall.bat" >nul
    cd /d "%TEMP%"
    "%TEMP%\fanpilot-uninstall.bat" %*
    exit /b
)

echo.
echo  ===========================================
echo    FanPilot uninstall
echo  ===========================================
echo.

if not defined PURGE if not defined NOPAUSE (
    choice /c YN /n /m "  Also delete settings, history and logs in %DATA%? [Y/N] "
    if not errorlevel 2 set "PURGE=1"
    echo.
)

rem ---- tray app --------------------------------------------------------------
if exist "%DEST%\FanPilot.exe" (
    "%DEST%\FanPilot.exe" --exit >nul 2>&1
    ping -n 3 127.0.0.1 >nul
)
taskkill /im FanPilot.exe /f >nul 2>&1
reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v FanPilot /f >nul 2>&1
del /q "%ProgramData%\Microsoft\Windows\Start Menu\Programs\FanPilot.lnk" 2>nul
echo  [ok] Tray app closed and removed from start-up

rem ---- service ---------------------------------------------------------------
set "NSSM="
if exist "%DEST%\nssm.exe" set "NSSM=%DEST%\nssm.exe"
if not defined NSSM for /f "delims=" %%N in ('where nssm.exe 2^>nul') do if not defined NSSM set "NSSM=%%N"
if not defined NSSM if exist "%ProgramFiles%\nssm\win64\nssm.exe" set "NSSM=%ProgramFiles%\nssm\win64\nssm.exe"

sc query %SVC% >nul 2>&1
if not errorlevel 1 (
    echo  [ ] Stopping the service ^(fans return to BIOS control^)...
    if defined NSSM ("%NSSM%" stop %SVC% >nul 2>&1) else (sc stop %SVC% >nul 2>&1)
    for /l %%I in (1,1,30) do (
        sc query %SVC% | find "STOPPED" >nul || ping -n 2 127.0.0.1 >nul
    )
    if defined NSSM ("%NSSM%" remove %SVC% confirm >nul 2>&1) else (sc delete %SVC% >nul 2>&1)
    sc query %SVC% >nul 2>&1
    if errorlevel 1 (echo  [ok] Service removed) else (sc delete %SVC% >nul 2>&1 & echo  [ok] Service marked for removal ^(finishes after a restart^))
) else echo  [ok] No service to remove
taskkill /im FanPilot.Service.exe /f >nul 2>&1

rem ---- files -----------------------------------------------------------------
if exist "%DEST%" (
    rmdir /s /q "%DEST%" 2>nul
    if exist "%DEST%" (
        ping -n 3 127.0.0.1 >nul
        rmdir /s /q "%DEST%" 2>nul
    )
    if exist "%DEST%" (echo  [!] Some files in %DEST% are in use; delete the folder after a restart.) else (echo  [ok] Removed %DEST%)
)
if defined PURGE (
    rmdir /s /q "%DATA%" 2>nul
    rmdir /s /q "%LOCALAPPDATA%\FanPilot" 2>nul
    echo  [ok] Deleted settings, history and logs
) else (
    echo  [ok] Kept settings and history in %DATA%
)

echo.
echo  FanPilot has been removed. PawnIO, NSSM and the .NET runtimes were left installed
echo  because other programs may use them.
echo.
if not defined NOPAUSE pause
exit /b 0
