<#
.SYNOPSIS
    Builds a PDC release: the installer (PDC-Setup.exe) and update packages, with Velopack.

.DESCRIPTION
    Publishes a self-contained release build, then packs it into releases\. Installed copies of PDC
    look for updates at the -UpdateSource baked in here: by default the GitHub releases of
    gaza1994/PDC. To ship an update, run this script with a higher version and upload everything in
    releases\ to a new GitHub release.

.EXAMPLE
    .\build\release.ps1
    Builds the version in src\Pdc.App\Pdc.App.csproj.

.EXAMPLE
    .\build\release.ps1 -Version 0.2.1
    Builds 0.2.1 (bump <Version> in the .csproj too, so the app reports the same number).

.EXAMPLE
    .\build\release.ps1 -UpdateSource F:\pdc-releases
    Installed copies take updates from a folder instead (handy for testing an update locally).

.EXAMPLE
    .\build\release.ps1 -Version 0.0.1 -Releases $env:TEMP\pdc-try
    Puts the result somewhere else, to try the build without touching releases\.
#>
param(
    [string]$Version,
    [string]$UpdateSource,
    [string]$Releases
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$csproj = Join-Path $root 'src\Pdc.App\Pdc.App.csproj'

if (-not $Version) {
    $Version = ([xml](Get-Content $csproj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
    if (-not $Version) { throw "No <Version> in $csproj; pass -Version." }
}
if (-not $Releases) { $Releases = Join-Path $root 'releases' }
if (-not $UpdateSource) { $UpdateSource = 'https://github.com/gaza1994/PDC' }
$publish = Join-Path $root 'artifacts\publish'

Write-Host "PDC $Version  (updates from: $UpdateSource)" -ForegroundColor Cyan

# 1. Release build, self-contained, with the update source baked in.
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
dotnet publish (Join-Path $root 'src\Pdc.App') -c Release -r win-x64 --self-contained `
    "-p:Version=$Version" "-p:PdcUpdateSource=$UpdateSource" -o $publish
if ($LASTEXITCODE) { throw 'dotnet publish failed.' }

# dotnet publish leaves out PDC's own compiled XAML (PDC.pri and the .xbf files) for an
# unpackaged WinUI app, and without them the main window fails to load ("XAML parsing failed").
# Copy them from the Release build output, keeping their folders.
$built = Join-Path $root 'src\Pdc.App\bin\Release\net10.0-windows10.0.19041.0\win-x64'
Copy-Item (Join-Path $built 'PDC.pri') $publish -Force
Get-ChildItem $built -Recurse -Filter *.xbf | ForEach-Object {
    $dest = Join-Path $publish $_.FullName.Substring($built.Length + 1)
    New-Item -ItemType Directory -Force (Split-Path $dest) | Out-Null
    Copy-Item $_.FullName $dest -Force
}
if (-not (Test-Path (Join-Path $publish 'PDC.pri'))) { throw 'PDC.pri is missing from the release: the app would not start.' }
if (-not (Get-ChildItem $publish -Recurse -Filter MainWindow.xbf)) { throw 'MainWindow.xbf is missing from the release: the app would not start.' }

# pdc-term.exe (the terminal helper) must sit beside PDC.exe.
if (-not (Test-Path (Join-Path $publish 'pdc-term.exe'))) {
    dotnet publish (Join-Path $root 'src\Pdc.Term') -c Release -r win-x64 --self-contained -o $publish
    if ($LASTEXITCODE) { throw 'dotnet publish (pdc-term) failed.' }
}

# pdc-mcp.exe (what AI apps start) goes in as one file on its own: PDC copies it out of its folder
# before use, so an AI app that has it open can't stop PDC from updating.
Remove-Item (Join-Path $publish 'pdc-mcp.*') -Force
dotnet publish (Join-Path $root 'src\Pdc.Mcp') -c Release -r win-x64 "-p:Version=$Version" -p:PdcMcpSingle=true -o (Join-Path $root 'artifacts\mcp')
if ($LASTEXITCODE) { throw 'dotnet publish (pdc-mcp) failed.' }
Copy-Item (Join-Path $root 'artifacts\mcp\pdc-mcp.exe') $publish -Force
if (Test-Path (Join-Path $publish 'pdc-mcp.dll')) { throw 'pdc-mcp has to be one file.' }

# 2. Pack with Velopack: installer, full package and (from the second release on) a delta.
#    The package id is not "PDC": Velopack installs to %LOCALAPPDATA%\<id> and removes that folder
#    on uninstall, and %LOCALAPPDATA%\PDC holds PDC's settings and logs.
#    The title names the shortcuts, so it can't contain a colon.
Push-Location $root
try {
    dotnet tool restore | Out-Null
    # vpk moves its output out of its temp folder; with temp on another drive that move fails
    # ("The parameter is incorrect"), so it gets a temp folder on this drive.
    $vpkTemp = Join-Path $root 'artifacts\vpk-temp'
    New-Item -ItemType Directory -Force $vpkTemp | Out-Null
    $env:TEMP = $vpkTemp; $env:TMP = $vpkTemp
    dotnet vpk pack --packId PVEDesktopClient --packVersion $Version --packDir $publish `
        --mainExe PDC.exe --packTitle 'PDC' --runtime win-x64 `
        --icon (Join-Path $root 'src\Pdc.App\Assets\pdc.ico') --outputDir $Releases
    if ($LASTEXITCODE) { throw 'vpk pack failed.' }
}
finally { Pop-Location }

Write-Host ''
Write-Host "Done. Installer: $(Join-Path $Releases 'PVEDesktopClient-win-Setup.exe')" -ForegroundColor Green
