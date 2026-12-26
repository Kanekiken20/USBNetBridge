<#
.SYNOPSIS
    Builds USBNetBridge (UI + Engine + Engine.Cli) in Release mode offline (zero NuGet),
    stages dist\USBNetBridge\ with all bundled /bin binaries, ensures .NET 8 Windows Desktop
    Runtime is available, and creates the Desktop shortcut USBNetBridge.lnk.
#>
[CmdletBinding()]
param(
    [switch]$SkipRuntimeCheck,
    [switch]$SkipShortcut,
    [switch]$SkipStartupReg
)

$ErrorActionPreference = 'Stop'

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$DotnetExe = Join-Path $RepoRoot 'tools\dotnet-sdk\dotnet.exe'
$UiProject = Join-Path $RepoRoot 'src\USBNetBridge.UI\USBNetBridge.UI.csproj'
$CliProject = Join-Path $RepoRoot 'src\USBNetBridge.Engine.Cli\USBNetBridge.Engine.Cli.csproj'
$AssetsBin = Join-Path $RepoRoot 'assets\bin'
$DistDir = Join-Path $RepoRoot 'dist\USBNetBridge'
$DistBin = Join-Path $DistDir 'bin'
$DistState = Join-Path $DistDir 'state'

if (-not (Test-Path $DotnetExe)) {
    throw "Portable .NET 8 SDK not found at '$DotnetExe'. Run scripts\setup-tools.ps1 first."
}

$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'

Write-Host "[1/6] Checking .NET 8 Windows Desktop Runtime..." -ForegroundColor Cyan
if (-not $SkipRuntimeCheck) {
    $sysDotnet = 'C:\Program Files\dotnet\dotnet.exe'
    $hasDesktop8 = $false
    if (Test-Path $sysDotnet) {
        $runtimes = & $sysDotnet --list-runtimes 2>$null
        if ($runtimes -match 'Microsoft\.WindowsDesktop\.App\s+8\.') {
            $hasDesktop8 = $true
        }
    }

    if (-not $hasDesktop8) {
        $runtimeUrl = 'https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/8.0.34/windowsdesktop-runtime-8.0.34-win-x64.exe'
        $tempInstaller = Join-Path $env:TEMP 'windowsdesktop-runtime-8.0.34-win-x64.exe'
        if (-not (Test-Path $tempInstaller)) {
            Write-Host "  Downloading .NET 8.0.34 Windows Desktop Runtime..."
            & curl.exe -fL --retry 3 -o $tempInstaller $runtimeUrl
            if ($LASTEXITCODE -ne 0) {
                throw "Failed to download .NET 8 Desktop Runtime (curl exit $LASTEXITCODE)."
            }
        }
        Write-Host "  Installing .NET 8.0.34 Windows Desktop Runtime (silent)..."
        $proc = Start-Process -FilePath $tempInstaller -ArgumentList '/install', '/quiet', '/norestart' -Wait -PassThru
        if ($proc.ExitCode -ne 0 -and $proc.ExitCode -ne 3010 -and $proc.ExitCode -ne 1638) {
            throw "Windows Desktop Runtime installer exited with code $($proc.ExitCode)."
        }
    } else {
        Write-Host "  .NET 8 Windows Desktop Runtime already installed."
    }
}

Write-Host "[2/6] Building USBNetBridge.UI (Release, offline)..." -ForegroundColor Cyan
$uiOut = Join-Path $RepoRoot 'src\USBNetBridge.UI\bin\Release\net8.0-windows'
& $DotnetExe build $UiProject -c Release -m:1 --disable-build-servers /p:RestoreIgnoreFailedSources=true
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build failed for USBNetBridge.UI (exit $LASTEXITCODE)."
}

Write-Host "[3/6] Building USBNetBridge.Engine.Cli (Release, offline)..." -ForegroundColor Cyan
$cliOut = Join-Path $RepoRoot 'src\USBNetBridge.Engine.Cli\bin\Release\net8.0-windows'
if (Test-Path $CliProject) {
    & $DotnetExe build $CliProject -c Release -m:1 --disable-build-servers /p:RestoreIgnoreFailedSources=true
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet build failed for USBNetBridge.Engine.Cli (exit $LASTEXITCODE)."
    }
}

Write-Host "[4/6] Staging dist\USBNetBridge\ ..." -ForegroundColor Cyan
if (Test-Path $DistDir) {
    # Stop any running USBNetBridge / gnirehtet / adb processes executing out of dist\USBNetBridge\ so staging never hits file locks
    $distPrefix = (Resolve-Path $DistDir).Path.TrimEnd('\') + '\'
    foreach ($pname in @('USBNetBridge', 'gnirehtet', 'adb')) {
        Get-Process -Name $pname -ErrorAction SilentlyContinue | ForEach-Object {
            try {
                $pPath = $_.MainModule.FileName
                if ($pPath -and $pPath.StartsWith($distPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
                    Write-Host "  Stopping running process $pname (PID=$($_.Id)) from dist..."
                    Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue
                    try { $_.WaitForExit(3000) | Out-Null } catch { }
                }
            } catch { }
        }
    }
    Start-Sleep -Milliseconds 500

    # Preserve dist\USBNetBridge\state if present
    Get-ChildItem -Path $DistDir -Exclude 'state' | Remove-Item -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $DistDir, $DistBin, $DistState | Out-Null

# Copy UI build output
Copy-Item -Path (Join-Path $uiOut '*') -Destination $DistDir -Recurse -Force

# Copy Engine CLI helper (required for on-demand runas UAC elevation)
if (Test-Path $cliOut) {
    foreach ($file in @('USBNetBridge.Engine.Cli.exe', 'USBNetBridge.Engine.Cli.dll', 'USBNetBridge.Engine.Cli.runtimeconfig.json', 'USBNetBridge.Engine.Cli.deps.json')) {
        $srcFile = Join-Path $cliOut $file
        if (Test-Path $srcFile) {
            Copy-Item -Path $srcFile -Destination $DistDir -Force
        }
    }
}

# Stage bundled /bin tools
if (-not (Test-Path $AssetsBin)) {
    throw "Bundled binaries folder '$AssetsBin' not found. Run scripts\setup-tools.ps1 first."
}
Copy-Item -Path (Join-Path $AssetsBin '*') -Destination $DistBin -Recurse -Force

# Verify all 5 required binaries + manifest exist in dist\USBNetBridge\bin
$requiredBins = @('adb.exe', 'AdbWinApi.dll', 'AdbWinUsbApi.dll', 'gnirehtet.exe', 'gnirehtet.apk', 'manifest.json')
foreach ($rb in $requiredBins) {
    $target = Join-Path $DistBin $rb
    if (-not (Test-Path $target)) {
        throw "Required bundled binary missing in dist: $target"
    }
}

# Write portable fallback launcher (for PCs without system-wide .NET 8 Desktop Runtime)
$fallbackCmd = @"
@echo off
setlocal
if exist "%~dp0..\..\tools\dotnet-sdk\dotnet.exe" (
    set "DOTNET_ROOT=%~dp0..\..\tools\dotnet-sdk"
)
start "" "%~dp0USBNetBridge.exe" %*
"@
Set-Content -Path (Join-Path $DistDir 'Launch-USBNetBridge.cmd') -Value $fallbackCmd -Encoding Ascii

Write-Host "[5/6] Creating Desktop shortcut..." -ForegroundColor Cyan
$exePath = Join-Path $DistDir 'USBNetBridge.exe'
if (-not $SkipShortcut) {
    $desktopDir = [Environment]::GetFolderPath('Desktop')
    $shortcutPath = Join-Path $desktopDir 'USBNetBridge.lnk'

    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($shortcutPath)
    $shortcut.TargetPath = $exePath
    $shortcut.WorkingDirectory = $DistDir
    $shortcut.IconLocation = "$exePath,0"
    $shortcut.Description = 'USBNetBridge — Share Laptop Ethernet to Android Phone over USB-C'
    $shortcut.Save()
    Write-Host "  Created shortcut: $shortcutPath"
}

Write-Host "[6/6] Registering Windows Startup entry (HKCU Run)..." -ForegroundColor Cyan
if (-not $SkipStartupReg) {
    $runKeyPath = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
    if (-not (Test-Path $runKeyPath)) {
        New-Item -Path $runKeyPath -Force | Out-Null
    }
    $startupCmd = "`"$exePath`" --startup"
    Set-ItemProperty -Path $runKeyPath -Name 'USBNetBridge' -Value $startupCmd
    Write-Host "  Registered startup: $startupCmd"
}

Write-Host ""
Write-Host "SUCCESS: Packaged USBNetBridge at $DistDir" -ForegroundColor Green
Get-ChildItem -Path $DistDir | Select-Object Name, Length | Format-Table -AutoSize
Get-ChildItem -Path $DistBin | Select-Object Name, Length | Format-Table -AutoSize
