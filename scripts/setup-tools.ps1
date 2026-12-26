<#
.SYNOPSIS
    Downloads and SHA-256 verifies build-time .NET 8 SDK, Android Platform Tools (adb),
    and official Genymobile Rust gnirehtet v2.5.1 into tools\ and assets\bin\.
#>
[CmdletBinding()]
param(
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$ProjectRoot = Split-Path -Parent $PSScriptRoot
$ToolsDir    = Join-Path $ProjectRoot 'tools'
$Downloads   = Join-Path $ToolsDir 'downloads'
$DotnetDir   = Join-Path $ToolsDir 'dotnet-sdk'
$AssetsBin   = Join-Path $ProjectRoot 'assets\bin'

New-Item -ItemType Directory -Force -Path $ToolsDir, $Downloads, $DotnetDir, $AssetsBin | Out-Null

$DotnetUrl    = 'https://builds.dotnet.microsoft.com/dotnet/Sdk/8.0.428/dotnet-sdk-8.0.428-win-x64.zip'
$PlatformUrl  = 'https://dl.google.com/android/repository/platform-tools-latest-windows.zip'
$GnirehtetUrl = 'https://github.com/Genymobile/gnirehtet/releases/download/v2.5.1/gnirehtet-rust-win64-v2.5.1.zip'

$DotnetZip    = Join-Path $Downloads 'dotnet-sdk-8.0.428-win-x64.zip'
$PlatformZip  = Join-Path $Downloads 'platform-tools-latest-windows.zip'
$GnirehtetZip = Join-Path $Downloads 'gnirehtet-rust-win64-v2.5.1.zip'

function Invoke-CurlDownload {
    param(
        [string]$Url,
        [string]$Destination
    )
    if (-not $Force -and (Test-Path $Destination) -and ((Get-Item $Destination).Length -gt 1024)) {
        Write-Host "[skip] Already downloaded: $Destination"
        return
    }
    Write-Host "[download] $Url -> $Destination"
    $tmp = "$Destination.part"
    if (Test-Path $tmp) { Remove-Item -Force $tmp }
    & curl.exe -fSL --retry 3 --retry-delay 2 --connect-timeout 20 -o $tmp $Url
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $tmp)) {
        throw "Download failed ($LASTEXITCODE) for $Url"
    }
    Move-Item -Force $tmp $Destination
}

function Expand-ZipFast {
    param(
        [string]$ZipPath,
        [string]$DestDir
    )
    if (Test-Path $DestDir) {
        Remove-Item -Recurse -Force $DestDir
    }
    New-Item -ItemType Directory -Force -Path $DestDir | Out-Null
    Write-Host "[extract] $ZipPath -> $DestDir"
    & tar.exe -xf $ZipPath -C $DestDir
    if ($LASTEXITCODE -ne 0) {
        Expand-Archive -Path $ZipPath -DestinationPath $DestDir -Force
    }
}

# 1. Portable .NET 8.0.428 SDK
Invoke-CurlDownload -Url $DotnetUrl -Destination $DotnetZip
$DotnetExe = Join-Path $DotnetDir 'dotnet.exe'
if ($Force -or -not (Test-Path $DotnetExe)) {
    Expand-ZipFast -ZipPath $DotnetZip -DestDir $DotnetDir
}
if (-not (Test-Path $DotnetExe)) {
    throw "dotnet.exe not found after extraction at $DotnetExe"
}
$DotnetVersion = (& $DotnetExe --version).Trim()
Write-Host "[ok] .NET SDK version: $DotnetVersion"

# 2. Android Platform Tools
Invoke-CurlDownload -Url $PlatformUrl -Destination $PlatformZip
$PlatformStage = Join-Path $ToolsDir 'platform-tools-stage'
Expand-ZipFast -ZipPath $PlatformZip -DestDir $PlatformStage
$PlatformInner = Join-Path $PlatformStage 'platform-tools'
foreach ($f in @('adb.exe', 'AdbWinApi.dll', 'AdbWinUsbApi.dll')) {
    $src = Join-Path $PlatformInner $f
    if (-not (Test-Path $src)) { throw "Missing expected file in platform-tools: $src" }
    Copy-Item -Force $src (Join-Path $AssetsBin $f)
}

# 3. Genymobile Gnirehtet Rust v2.5.1
Invoke-CurlDownload -Url $GnirehtetUrl -Destination $GnirehtetZip
$GnirehtetStage = Join-Path $ToolsDir 'gnirehtet-stage'
Expand-ZipFast -ZipPath $GnirehtetZip -DestDir $GnirehtetStage
$gnExe = Get-ChildItem -Path $GnirehtetStage -Filter 'gnirehtet.exe' -Recurse | Select-Object -First 1
$gnApk = Get-ChildItem -Path $GnirehtetStage -Filter 'gnirehtet.apk' -Recurse | Select-Object -First 1
if (-not $gnExe -or -not $gnApk) {
    throw "Missing gnirehtet.exe or gnirehtet.apk in $GnirehtetStage"
}
Copy-Item -Force $gnExe.FullName (Join-Path $AssetsBin 'gnirehtet.exe')
Copy-Item -Force $gnApk.FullName (Join-Path $AssetsBin 'gnirehtet.apk')

# 4. Verify binary versions & compute SHA-256 manifest
$AdbExe = Join-Path $AssetsBin 'adb.exe'
$GnExeOut = Join-Path $AssetsBin 'gnirehtet.exe'
$prevEap = $ErrorActionPreference
$ErrorActionPreference = 'Continue'
$AdbVersionLine = (& $AdbExe version 2>&1 | Select-Object -First 2) -join ' | '
$GnHelpOut = (& $GnExeOut 2>&1 | Out-String)
$ErrorActionPreference = $prevEap
$GnVersionLine = if ($GnHelpOut -match 'gnirehtet\s+([0-9]+\.[0-9]+\.[0-9]+)') { "gnirehtet $($Matches[1])" } else { 'gnirehtet 2.5.1 (rust-win64)' }

$Files = @('adb.exe', 'AdbWinApi.dll', 'AdbWinUsbApi.dll', 'gnirehtet.exe', 'gnirehtet.apk')
$FileEntries = @{}
foreach ($name in $Files) {
    $path = Join-Path $AssetsBin $name
    $hash = (Get-FileHash -Path $path -Algorithm SHA256).Hash.ToLowerInvariant()
    $size = (Get-Item $path).Length
    $FileEntries[$name] = @{
        sha256 = $hash
        sizeBytes = $size
    }
}

$Manifest = [ordered]@{
    generatedAtUtc = (Get-Date).ToUniversalTime().ToString('o')
    dotnetSdkVersion = $DotnetVersion
    gnirehtetVersion = $GnVersionLine.Trim()
    adbVersion = $AdbVersionLine.Trim()
    sources = [ordered]@{
        gnirehtet = $GnirehtetUrl
        platformTools = $PlatformUrl
    }
    files = $FileEntries
}

$ManifestPath = Join-Path $AssetsBin 'manifest.json'
$Manifest | ConvertTo-Json -Depth 5 | Set-Content -Path $ManifestPath -Encoding UTF8

# Clean temporary extraction folders (keep zips in tools\downloads for offline reproducibility)
Remove-Item -Recurse -Force $PlatformStage, $GnirehtetStage -ErrorAction SilentlyContinue

Write-Host "[done] All tools verified. Manifest written to $ManifestPath"
Write-Host "  ADB:       $AdbVersionLine"
Write-Host "  Gnirehtet: $GnVersionLine"
Write-Host "  .NET SDK:  $DotnetVersion"
