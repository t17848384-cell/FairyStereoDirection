<#
.SYNOPSIS
  Universal developer build, self-test, and Xbox Game Bar sideload installer for Fairy.StereoDirection.
.DESCRIPTION
  Auto-discovers MSBuild (via vswhere), Windows SDK makeappx.exe, and Python 3.10+ (numpy/Pillow).
  Builds the x64 UWP package + StereoCapture.exe, verifies SHA-256 integrity of every unpacked file,
  runs C# and Python self-tests, and developer-registers the widget in Xbox Game Bar (Win+G).
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\scripts\install_dev.ps1 -CheckOnly
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\scripts\install_dev.ps1 -Profile audio_only_generic
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\scripts\install_dev.ps1 -Uninstall
#>
param(
    [switch]$CheckOnly,
    [switch]$Uninstall,
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [string]$Profile = '',
    [string]$OutDir = ''
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot

if ($Uninstall) {
    $pkg = Get-AppxPackage -Name 'Fairy.StereoDirection' -ErrorAction SilentlyContinue
    if ($pkg) {
        Write-Host "Removing Fairy.StereoDirection $($pkg.Version)..."
        $pkg | Remove-AppxPackage
        Write-Host "Uninstalled." -ForegroundColor Green
    } else {
        Write-Host "Fairy.StereoDirection is not currently installed."
    }
    exit 0
}

function Find-MSBuild {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path $vswhere) {
        $found = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
        if ($found -and (Test-Path $found)) { return $found }
    }
    $cmd = Get-Command msbuild.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    return $null
}

function Find-MakeAppx {
    $kitsRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    if (Test-Path $kitsRoot) {
        $found = Get-ChildItem $kitsRoot -Recurse -Filter 'makeappx.exe' -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -like '*\x64\*' } |
            Sort-Object FullName -Descending |
            Select-Object -First 1
        if ($found) { return $found.FullName }
    }
    return $null
}

function Find-Python {
    $localApp = [Environment]::GetFolderPath('LocalApplicationData')
    foreach ($ver in @('Python314', 'Python313', 'Python312', 'Python311', 'Python310')) {
        $cand = Join-Path $localApp "Programs\Python\$ver\python.exe"
        if (Test-Path $cand) {
            & $cand -c "import sys, numpy, PIL; raise SystemExit(0 if sys.version_info >= (3, 10) else 1)" 2>$null
            if ($LASTEXITCODE -eq 0) { return $cand }
        }
    }
    $cmd = Get-Command python.exe -ErrorAction SilentlyContinue
    if ($cmd) {
        & $cmd.Source -c "import sys, numpy, PIL; raise SystemExit(0 if sys.version_info >= (3, 10) else 1)" 2>$null
        if ($LASTEXITCODE -eq 0) { return $cmd.Source }
    }
    return $null
}

Write-Host "=== Fairy.StereoDirection Environment Preflight ==="
$msbuild = Find-MSBuild
$makeappx = Find-MakeAppx
$python = Find-Python
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'

Write-Host "  MSBuild    : $(if ($msbuild) { $msbuild } else { 'MISSING (install Visual Studio UWP workload)' })"
Write-Host "  makeappx   : $(if ($makeappx) { $makeappx } else { 'MISSING (install Windows 10/11 SDK)' })"
Write-Host "  .NET csc   : $(if (Test-Path $csc) { $csc } else { 'MISSING' })"
Write-Host "  Python 3.10+: $(if ($python) { $python } else { 'MISSING (install Python 3.10+ with numpy and pillow)' })"

if ($CheckOnly) {
    if ($msbuild -and $makeappx -and (Test-Path $csc) -and $python) {
        Write-Host "`nPREFLIGHT PASS: All build and runtime prerequisites detected." -ForegroundColor Green
        exit 0
    } else {
        Write-Host "`nPREFLIGHT INCOMPLETE: Install missing prerequisites above." -ForegroundColor Yellow
        exit 1
    }
}

if (-not $msbuild) { throw "MSBuild not found. Install Visual Studio with the UWP development workload." }
if (-not $makeappx) { throw "makeappx.exe not found. Install Windows 10/11 SDK." }
if (-not $python) { throw "Python 3.10+ with numpy and pillow not found. Run: pip install numpy pillow" }

if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $OutDir = Join-Path $repoRoot 'bin\sideload_app'
}
$pkgDir = Join-Path $OutDir 'AppPackages'
$appDir = Join-Path $OutDir 'App'

if (Test-Path $OutDir) { Remove-Item -Recurse -Force $OutDir }
New-Item -ItemType Directory -Path $pkgDir -Force | Out-Null

$activeProcs = Get-Process -Name 'StereoCapture','FairyStereoWidget' -ErrorAction SilentlyContinue
if ($activeProcs) {
    Write-Host "Stopping idle FairyStereo processes: $($activeProcs.ProcessName -join ', ')"
    $activeProcs | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 400
}

Write-Host "`nBuilding FairyStereoWidget ($Configuration | x64)..."
& $msbuild (Join-Path $repoRoot 'FairyStereoWidget.csproj') `
    /t:Build `
    /p:Configuration=$Configuration `
    /p:Platform=x64 `
    /p:AppxBundle=Never `
    /p:UapAppxPackageBuildMode=SideloadOnly `
    /p:AppxPackageSigningEnabled=false `
    /p:AppxPackageDir="$pkgDir\" `
    /v:minimal
if ($LASTEXITCODE -ne 0) { throw "MSBuild failed with exit code $LASTEXITCODE" }

$msix = Get-ChildItem $pkgDir -Recurse -Filter '*.msix' | Select-Object -First 1
if (-not $msix) { throw "No .msix package produced in $pkgDir" }
Write-Host "Unpacking $($msix.Name) ($([math]::Round($msix.Length/1MB, 2)) MB)..."
& $makeappx unpack /p $msix.FullName /d $appDir /o | Out-Null
if ($LASTEXITCODE -ne 0) { throw "makeappx unpack failed ($LASTEXITCODE)" }

# Verify SHA-256 of every unpacked file against the MSIX archive
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::OpenRead($msix.FullName)
$sha = [System.Security.Cryptography.SHA256]::Create()
$checked = 0; $mismatches = 0
try {
    foreach ($entry in $zip.Entries) {
        if ($entry.FullName.EndsWith('/')) { continue }
        $rel = $entry.FullName.Replace('/', '\')
        if ($rel -eq '[Content_Types].xml' -or $rel -eq 'AppxBlockMap.xml' -or $rel -like 'AppxMetadata\*') { continue }
        $diskPath = Join-Path $appDir $rel
        if (-not (Test-Path -LiteralPath $diskPath)) { $mismatches++; continue }
        $zs = $entry.Open(); $zh = [BitConverter]::ToString($sha.ComputeHash($zs)); $zs.Dispose()
        $ds = [System.IO.File]::OpenRead($diskPath); $dh = [BitConverter]::ToString($sha.ComputeHash($ds)); $ds.Dispose()
        if ($zh -ne $dh) { $mismatches++ }
        $checked++
    }
} finally { $zip.Dispose(); $sha.Dispose() }
Write-Host "SHA-256 verified files: $checked, mismatches: $mismatches"
if ($mismatches -ne 0) { throw "MSIX SHA-256 integrity check failed!" }

if (-not [string]::IsNullOrWhiteSpace($Profile)) {
    $cfgFile = Join-Path $appDir 'Engine\config.json'
    $cfgObj = Get-Content $cfgFile -Raw | ConvertFrom-Json
    $cfgObj.active_profile = $Profile
    $cfgObj | ConvertTo-Json -Depth 10 | Set-Content $cfgFile -Encoding UTF8
    Write-Host "Configured packaged active_profile = $Profile"
}

Write-Host "`nRunning packaged self-tests..."
$sc = Start-Process -FilePath (Join-Path $appDir 'Desktop\StereoCapture.exe') -ArgumentList '--selftest' -Wait -PassThru -NoNewWindow
if ($sc.ExitCode -ne 0) { throw "StereoCapture.exe --selftest failed ($($sc.ExitCode))" }
& $python -B (Join-Path $appDir 'Engine\fairy_core_engine.py') --mode selftest
if ($LASTEXITCODE -ne 0) { throw "Engine selftest failed ($LASTEXITCODE)" }

Write-Host "`nRegistering Xbox Game Bar widget (requires Windows Developer Mode)..."
Add-AppxPackage -Register (Join-Path $appDir 'AppxManifest.xml') -ForceApplicationShutdown -ForceUpdateFromAnyVersion
Get-AppxPackage -Name 'Fairy.StereoDirection' | Select-Object Name, Version, Status | Format-Table -AutoSize
Write-Host "Done! Press Win+G -> Widget Menu -> '立体声方向' -> Start -> Pin." -ForegroundColor Green
