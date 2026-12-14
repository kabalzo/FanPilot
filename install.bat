@echo off
rem ============================================================================
rem  FanPilot - install / update
rem
rem  - installs FanPilot to "%ProgramFiles%\FanPilot"
rem  - registers the FanPilot Windows service with NSSM (starts automatically at boot,
rem    restarts itself if it ever stops, returns fans to BIOS control when stopped)
rem  - starts the tray app for the signed-in user (and at every logon)
rem
rem  Run it again to update: settings and history are kept.
rem  Usage: install.bat [nopause]
rem ============================================================================
setlocal EnableExtensions EnableDelayedExpansion
rem Use the Windows tools (find, timeout, sc...) even when started from a shell that puts others first on PATH.
set "PATH=%SystemRoot%\System32;%SystemRoot%;%SystemRoot%\System32\WindowsPowerShell\v1.0;%PATH%"
title FanPilot setup

rem Note: delayed expansion is on, so never put an exclamation mark in an echo line.
rem ---- administrator rights --------------------------------------------------
net session >nul 2>&1
if errorlevel 1 (
    echo Requesting administrator rights...
    if "%~1"=="" (
        powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath '%~f0' -Verb RunAs" >nul 2>&1
    ) else (
        powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath '%~f0' -ArgumentList '%*' -Verb RunAs" >nul 2>&1
    )
    if errorlevel 1 echo Administrator rights are required. Right-click install.bat and choose "Run as administrator".& pause
    exit /b
)
cd /d "%~dp0"
rem %~dp0 is not reliable inside CALLed labels, so keep the script folder in a variable.
set "HERE=%~dp0"

set "SVC=FanPilot"
set "DEST=%ProgramFiles%\FanPilot"
set "DATA=%ProgramData%\FanPilot"
set "LOGS=%ProgramData%\FanPilot\logs"
set "PS=powershell -NoProfile -ExecutionPolicy Bypass -Command"
set "WINGET_ARGS=--silent --accept-package-agreements --accept-source-agreements --disable-interactivity"

echo.
echo  ===========================================
echo    FanPilot setup
echo  ===========================================
echo.

rem ---- 1. find the program files (or build them) -----------------------------
set "SRC="
if exist "%~dp0FanPilot.Service.exe" set "SRC=%~dp0"
if not defined SRC if exist "%~dp0dist\FanPilot\FanPilot.Service.exe" set "SRC=%~dp0dist\FanPilot\"
if not defined SRC (
    if not exist "%~dp0build.bat" (
        echo  [x] FanPilot.Service.exe was not found next to install.bat.
        goto :fail
    )
    echo  [ ] Building FanPilot first...
    call "%~dp0build.bat" nopause
    if errorlevel 1 goto :fail
    set "SRC=%~dp0dist\FanPilot\"
)
echo  [ok] Program files: %SRC%

rem ---- 2. .NET runtimes ------------------------------------------------------
set "DOTNET=%ProgramFiles%\dotnet\dotnet.exe"
call :hasRuntime Microsoft.AspNetCore.App || call :winget Microsoft.DotNet.AspNetCore.10 "ASP.NET Core Runtime 10"
call :hasRuntime Microsoft.WindowsDesktop.App || call :winget Microsoft.DotNet.DesktopRuntime.10 ".NET Desktop Runtime 10"
call :hasRuntime Microsoft.AspNetCore.App || (
    echo  [x] The ASP.NET Core Runtime 10 is missing: https://dotnet.microsoft.com/download/dotnet/10.0
    goto :fail
)
call :hasRuntime Microsoft.WindowsDesktop.App || (
    echo  [x] The .NET Desktop Runtime 10 is missing: https://dotnet.microsoft.com/download/dotnet/10.0
    goto :fail
)
echo  [ok] .NET 10 runtimes

rem ---- 3. PawnIO driver (motherboard sensors and fan headers) ----------------
sc query PawnIO >nul 2>&1
if errorlevel 1 (
    call :winget namazso.PawnIO "PawnIO driver"
    sc query PawnIO >nul 2>&1
    if errorlevel 1 (
        echo  [warn] PawnIO is not installed. CPU, GPU and drive sensors still work, but motherboard
        echo      temperatures and fan headers need it. Get it from https://pawnio.eu and run setup again.
    ) else echo  [ok] PawnIO driver installed
) else echo  [ok] PawnIO driver

rem ---- 4. NSSM ---------------------------------------------------------------
call :findNssm
if not defined NSSM (
    call :winget NSSM.NSSM "NSSM service manager"
    call :findNssm
)
if not defined NSSM (
    echo  [ ] Downloading NSSM 2.24 from nssm.cc...
    set "NTMP=%TEMP%\fanpilot-nssm"
    if exist "!NTMP!" rmdir /s /q "!NTMP!"
    mkdir "!NTMP!" >nul 2>&1
    %PS% "$ProgressPreference='SilentlyContinue'; Invoke-WebRequest -UseBasicParsing 'https://nssm.cc/release/nssm-2.24.zip' -OutFile '!NTMP!\nssm.zip'; Expand-Archive -Force '!NTMP!\nssm.zip' '!NTMP!'" >nul 2>&1
    if exist "!NTMP!\nssm-2.24\win64\nssm.exe" set "NSSM=!NTMP!\nssm-2.24\win64\nssm.exe"
)
if not defined NSSM (
    echo  [x] NSSM was not found and could not be downloaded.
    echo      Put nssm.exe ^(64-bit^) in the "tools" folder next to install.bat and run setup again.
    goto :fail
)
echo  [ok] NSSM: %NSSM%

rem ---- 5. stop what is running -----------------------------------------------
if exist "%DEST%\FanPilot.exe" (
    "%DEST%\FanPilot.exe" --exit >nul 2>&1
    ping -n 3 127.0.0.1 >nul
)
sc query %SVC% >nul 2>&1
if not errorlevel 1 (
    echo  [ ] Stopping the running FanPilot service...
    "%NSSM%" stop %SVC% >nul 2>&1
    call :waitStopped
)
taskkill /im FanPilot.exe /f >nul 2>&1
taskkill /im FanPilot.Service.exe /f >nul 2>&1

rem ---- 6. copy files ---------------------------------------------------------
for %%A in ("%SRC%.") do set "SRCFULL=%%~fA"
for %%A in ("%DEST%") do set "DESTFULL=%%~fA"
if /i not "%SRCFULL%"=="%DESTFULL%" (
    echo  [ ] Copying files to %DEST%...
    robocopy "%SRCFULL%" "%DESTFULL%" /MIR /XF nssm.exe /XD dist /R:3 /W:1 /NFL /NDL /NJH /NJS /NP >nul
    if errorlevel 8 (
        echo  [x] Copying files failed.
        goto :fail
    )
)
for %%A in ("%NSSM%") do set "NSSMFULL=%%~fA"
if /i not "%NSSMFULL%"=="%DESTFULL%\nssm.exe" copy /y "%NSSM%" "%DEST%\nssm.exe" >nul
set "NSSM=%DEST%\nssm.exe"
if not exist "%LOGS%" mkdir "%LOGS%"
echo  [ok] Installed to %DEST%

rem ---- 7. register the service -----------------------------------------------
sc query %SVC% >nul 2>&1
if errorlevel 1 (
    "%NSSM%" install %SVC% "%DEST%\FanPilot.Service.exe" >nul
    if errorlevel 1 (
        echo  [x] Could not create the service.
        goto :fail
    )
)
"%NSSM%" set %SVC% Application "%DEST%\FanPilot.Service.exe" >nul
"%NSSM%" set %SVC% AppDirectory "%DEST%" >nul
"%NSSM%" reset %SVC% AppParameters >nul 2>&1
"%NSSM%" set %SVC% DisplayName "FanPilot" >nul
"%NSSM%" set %SVC% Description "FanPilot hardware monitor and fan control. Dashboard: http://localhost:47815" >nul
"%NSSM%" set %SVC% Start SERVICE_AUTO_START >nul
"%NSSM%" set %SVC% ObjectName LocalSystem >nul
"%NSSM%" set %SVC% Type SERVICE_WIN32_OWN_PROCESS >nul
"%NSSM%" set %SVC% AppPriority ABOVE_NORMAL_PRIORITY_CLASS >nul
rem Graceful stop: Ctrl+C first, then WM_CLOSE to its hidden window. Both hand fans back to the BIOS.
"%NSSM%" set %SVC% AppStopMethodSkip 0 >nul
"%NSSM%" set %SVC% AppStopMethodConsole 8000 >nul
"%NSSM%" set %SVC% AppStopMethodWindow 5000 >nul
"%NSSM%" set %SVC% AppStopMethodThreads 3000 >nul
rem Restart if it ever exits (it also exits on purpose with code 3 to restart from the dashboard).
"%NSSM%" set %SVC% AppExit Default Restart >nul
"%NSSM%" set %SVC% AppRestartDelay 3000 >nul
"%NSSM%" set %SVC% AppThrottle 10000 >nul
"%NSSM%" set %SVC% AppStdout "%LOGS%\service.log" >nul
"%NSSM%" set %SVC% AppStderr "%LOGS%\service.log" >nul
"%NSSM%" set %SVC% AppStdoutCreationDisposition 4 >nul
"%NSSM%" set %SVC% AppStderrCreationDisposition 4 >nul
"%NSSM%" set %SVC% AppRotateFiles 1 >nul
"%NSSM%" set %SVC% AppRotateOnline 1 >nul
"%NSSM%" set %SVC% AppRotateBytes 5242880 >nul
"%NSSM%" set %SVC% AppNoConsole 0 >nul
rem If NSSM itself fails, Windows restarts the service.
sc failure %SVC% reset= 86400 actions= restart/5000/restart/10000/restart/30000 >nul
sc failureflag %SVC% 1 >nul 2>&1
echo  [ok] Service "%SVC%" registered (starts automatically at boot)

rem ---- 8. start and verify ---------------------------------------------------
call :readPort
echo  [ ] Starting the service (opening hardware takes about 10 seconds)...
"%NSSM%" start %SVC% >nul 2>&1
call :waitReady 60
if errorlevel 1 (
    echo  [warn] The service did not answer yet; trying again without a console window...
    "%NSSM%" stop %SVC% >nul 2>&1
    call :waitStopped
    "%NSSM%" set %SVC% AppNoConsole 1 >nul
    "%NSSM%" start %SVC% >nul 2>&1
    call :waitReady 60
    if errorlevel 1 (
        echo  [x] The FanPilot service did not start. Last log lines:
        echo.
        %PS% "if (Test-Path '%LOGS%\service.log') { Get-Content '%LOGS%\service.log' -Tail 15 }"
        echo.
        echo      Full log: %LOGS%\service.log
        goto :fail
    )
)
echo  [ok] Service running: http://localhost:%PORT%

rem ---- 9. tray app -----------------------------------------------------------
rem Start with Windows for this user (the tray also sets this on its first run).
reg add "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v FanPilot /t REG_SZ /d "\"%DEST%\FanPilot.exe\" --background" /f >nul
rem Start menu shortcut for everyone.
%PS% "$s=(New-Object -ComObject WScript.Shell).CreateShortcut([Environment]::GetFolderPath('CommonPrograms')+'\FanPilot.lnk'); $s.TargetPath='%DEST%\FanPilot.exe'; $s.WorkingDirectory='%DEST%'; $s.Description='FanPilot - temperatures and fan control'; $s.Save()" >nul 2>&1
rem Launch through Explorer so it runs as you, not as administrator.
start "" explorer.exe "%DEST%\FanPilot.exe"
echo  [ok] Tray app started (look for the temperature next to the clock)

rem ---- 10. other fan software ------------------------------------------------
set "CONFLICTS="
for %%P in (FanControl.exe ArmouryCrate.Service.exe AsusFanControlService.exe iCUE.exe "NZXT CAM.exe" MSI.CentralServer.exe ArgusMonitor.exe SpeedFan.exe) do (
    tasklist /fi "imagename eq %%~P" 2>nul | find /i "%%~P" >nul && set "CONFLICTS=!CONFLICTS! %%~nP"
)
if defined CONFLICTS (
    echo.
    echo  [warn] Other fan software is running:%CONFLICTS%
    echo      FanPilot leaves every fan on BIOS control until you choose otherwise. If you switch a fan
    echo      to Manual or Curve in FanPilot, turn off control of that fan in the other app ^(or close it^)
    echo      so the two do not fight over it.
)

echo.
echo  ===========================================
echo    FanPilot is installed.
echo  ===========================================
echo    Dashboard : http://localhost:%PORT%  ^(or click the tray icon^)
echo    Settings  : %DATA%\config.json
echo    Logs      : %LOGS%
echo    Uninstall : "%DEST%\uninstall.bat"
echo.
if /i not "%~1"=="nopause" pause
exit /b 0

rem ============================================================================
:fail
echo.
echo  Setup did not finish. Fix the problem above and run install.bat again.
if /i not "%~1"=="nopause" pause
exit /b 1

rem ---- helpers ---------------------------------------------------------------
:hasRuntime
if not exist "%DOTNET%" exit /b 1
"%DOTNET%" --list-runtimes 2>nul | findstr /r /c:"^%~1 10\." >nul
exit /b %errorlevel%

:winget
where winget >nul 2>&1 || exit /b 1
echo  [ ] Installing %~2 with winget...
winget install --id %~1 -e %WINGET_ARGS% >nul 2>&1
exit /b 0

:findNssm
set "NSSM="
if exist "%HERE%tools\nssm.exe" set "NSSM=%HERE%tools\nssm.exe"& exit /b 0
if exist "%SRC%nssm.exe" set "NSSM=%SRC%nssm.exe"& exit /b 0
if exist "%DEST%\nssm.exe" set "NSSM=%DEST%\nssm.exe"& exit /b 0
for /f "delims=" %%N in ('where nssm.exe 2^>nul') do if not defined NSSM set "NSSM=%%N"
if defined NSSM exit /b 0
if exist "%ProgramFiles%\nssm\win64\nssm.exe" set "NSSM=%ProgramFiles%\nssm\win64\nssm.exe"& exit /b 0
if exist "%LOCALAPPDATA%\Microsoft\WinGet\Links\nssm.exe" set "NSSM=%LOCALAPPDATA%\Microsoft\WinGet\Links\nssm.exe"& exit /b 0
for /d %%D in ("%LOCALAPPDATA%\Microsoft\WinGet\Packages\NSSM.NSSM*") do (
    for /f "delims=" %%N in ('dir /b /s "%%D\nssm.exe" 2^>nul ^| findstr /i "win64"') do if not defined NSSM set "NSSM=%%N"
)
for /d %%D in ("%ProgramFiles%\WinGet\Packages\NSSM.NSSM*") do (
    for /f "delims=" %%N in ('dir /b /s "%%D\nssm.exe" 2^>nul ^| findstr /i "win64"') do if not defined NSSM set "NSSM=%%N"
)
exit /b 0

:waitStopped
for /l %%I in (1,1,30) do (
    sc query %SVC% | find "STOPPED" >nul && exit /b 0
    ping -n 2 127.0.0.1 >nul
)
exit /b 1

:readPort
set "PORT=47815"
if exist "%DATA%\config.json" (
    for /f "delims=" %%P in ('%PS% "try { (Get-Content -Raw '%DATA%\config.json' | ConvertFrom-Json).port } catch { 47815 }"') do set "PORT=%%P"
)
if "%PORT%"=="" set "PORT=47815"
exit /b 0

:waitReady
%PS% "$end=(Get-Date).AddSeconds(%~1); while ((Get-Date) -lt $end) { try { $r = Invoke-RestMethod -UseBasicParsing -TimeoutSec 2 'http://127.0.0.1:%PORT%/api/status'; if ($r.ready) { exit 0 } } catch { }; Start-Sleep -Milliseconds 700 }; exit 1"
exit /b %errorlevel%
