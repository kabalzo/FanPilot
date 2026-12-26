<#
  Builds FanPilot-Setup.exe in the project folder.
  Usage: powershell -ExecutionPolicy Bypass -File tools\build.ps1

  Needs the .NET 10 SDK (winget install Microsoft.DotNet.SDK.10), Inno Setup 6
  (winget install JRSoftware.InnoSetup) and the 64-bit nssm.exe (NSSM 2.24, https://nssm.cc) in tools\.
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root 'dist\FanPilot'
$nssm = Join-Path $PSScriptRoot 'nssm.exe'

$iscc = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
    (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source
) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6 was not found. Install it with: winget install JRSoftware.InnoSetup' }

if (-not (Test-Path $nssm)) {
    $installed = "$env:ProgramFiles\nssm\win64\nssm.exe"
    if (-not (Test-Path $installed)) { throw 'tools\nssm.exe is missing: copy the 64-bit nssm.exe (NSSM 2.24, https://nssm.cc) there.' }
    Copy-Item $installed $nssm
}

# It runs with full rights on every PC, so only the known program goes into setup.
if ((Get-FileHash $nssm -Algorithm SHA256).Hash -ne 'F689EE9AF94B00E9E3F0BB072B34CAAF207F32DCB4F5782FC9CA351DF9A06C97') { throw "$nssm is not the 64-bit nssm.exe of NSSM 2.24 (https://nssm.cc)." }

if (Test-Path $out) { Remove-Item $out -Recurse -Force }
foreach ($project in 'Service', 'Tray') {
    dotnet publish "$root\src\FanPilot.$project\FanPilot.$project.csproj" -c Release -o $out --nologo -v q
    if ($LASTEXITCODE) { throw "Building FanPilot.$project failed." }
}
Copy-Item "$root\README.md" $out
Copy-Item "$root\LICENSE" "$out\LICENSE.txt"
Copy-Item "$root\THIRD-PARTY-NOTICES.md" "$out\THIRD-PARTY-NOTICES.txt"
# Files nobody needs at runtime.
Remove-Item "$out\*.xml", "$out\*.pdb", "$out\web.config" -ErrorAction SilentlyContinue

& $iscc /Q "$root\installer\FanPilot.iss"
if ($LASTEXITCODE) { throw 'Building the installer failed.' }
Remove-Item $out -Recurse -Force
if (-not (Get-ChildItem "$root\dist" -Force)) { Remove-Item "$root\dist" }
Write-Host "Done: $root\FanPilot-Setup.exe"
$version = ([xml](Get-Content "$root\Directory.Build.props")).Project.PropertyGroup.Version | Select-Object -First 1
Write-Host "For a GitHub release, upload it as FanPilot-$version-Setup.exe: the built-in update looks for that name."
