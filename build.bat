@echo off
rem ============================================================================
rem  FanPilot - build
rem  Publishes the service and the tray app into dist\FanPilot, then builds the installer
rem  dist\FanPilot-Setup.exe (needs Inno Setup 6: winget install JRSoftware.InnoSetup).
rem  Usage: build.bat [nopause]
rem ============================================================================
setlocal EnableExtensions
rem Use the Windows tools (find, timeout, sc...) even when started from a shell that puts others first on PATH.
set "PATH=%SystemRoot%\System32;%SystemRoot%;%SystemRoot%\System32\WindowsPowerShell\v1.0;%PATH%"
cd /d "%~dp0"

set "OUT=%~dp0dist\FanPilot"
set "DOTNET=dotnet"
where dotnet >nul 2>&1 || set "DOTNET=%ProgramFiles%\dotnet\dotnet.exe"
"%DOTNET%" --list-sdks 2>nul | findstr /b "10." >nul
if errorlevel 1 (
    echo.
    echo  The .NET 10 SDK is needed to build FanPilot.
    echo  Install it with:  winget install Microsoft.DotNet.SDK.10
    echo  or download it from https://dotnet.microsoft.com/download/dotnet/10.0
    goto :fail
)

echo.
echo  Building FanPilot into %OUT%
echo.
if exist "%OUT%" rmdir /s /q "%OUT%"

"%DOTNET%" publish "src\FanPilot.Service\FanPilot.Service.csproj" -c Release -o "%OUT%" --nologo -v q
if errorlevel 1 goto :fail
"%DOTNET%" publish "src\FanPilot.Tray\FanPilot.Tray.csproj" -c Release -o "%OUT%" --nologo -v q
if errorlevel 1 goto :fail

rem Make the dist folder self-contained: it can be copied to another PC and installed from there.
copy /y "install.bat" "%OUT%\" >nul
copy /y "uninstall.bat" "%OUT%\" >nul
copy /y "README.md" "%OUT%\" >nul
copy /y "LICENSE" "%OUT%\LICENSE.txt" >nul
copy /y "THIRD-PARTY-NOTICES.md" "%OUT%\THIRD-PARTY-NOTICES.txt" >nul
if exist "tools\nssm.exe" copy /y "tools\nssm.exe" "%OUT%\" >nul

rem Drop files nobody needs at runtime.
del /q "%OUT%\*.xml" 2>nul
del /q "%OUT%\*.pdb" 2>nul
del /q "%OUT%\web.config" 2>nul

rem ---- installer ----------------------------------------------------------------
if not exist "tools\nssm.exe" if exist "%ProgramFiles%\nssm\win64\nssm.exe" copy /y "%ProgramFiles%\nssm\win64\nssm.exe" "tools\nssm.exe" >nul
set "ISCC="
if exist "%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe" set "ISCC=%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe"
if not defined ISCC if exist "%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe"
if not defined ISCC if exist "%ProgramFiles%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles%\Inno Setup 6\ISCC.exe"
if not defined ISCC for /f "delims=" %%I in ('where ISCC.exe 2^>nul') do if not defined ISCC set "ISCC=%%I"
if not defined ISCC (
    echo  Inno Setup 6 was not found, so no installer was built.
    echo  Install it with:  winget install JRSoftware.InnoSetup   then run build.bat again.
    echo  You can still install from %OUT% with install.bat.
    goto :done
)
if not exist "tools\nssm.exe" (
    echo  tools\nssm.exe is missing ^(64-bit NSSM 2.24 from https://nssm.cc^), so no installer was built.
    goto :done
)
"%ISCC%" /Q "installer\FanPilot.iss"
if errorlevel 1 goto :fail
echo  Installer: %~dp0dist\FanPilot-Setup.exe

:done
echo.
echo  Done. Files are in %OUT%
echo.
if /i not "%~1"=="nopause" pause
exit /b 0

:fail
echo.
echo  Build failed.
if /i not "%~1"=="nopause" pause
exit /b 1
