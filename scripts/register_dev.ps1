# Register a verified loose development package with both old processes stopped.
param([Parameter(Mandatory=$true)][string]$AppDir)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$AppDir = (Resolve-Path -LiteralPath $AppDir).Path
$manifest = Join-Path $AppDir 'AppxManifest.xml'
$identity = ([xml](Get-Content -LiteralPath $manifest -Raw -Encoding UTF8)).Package.Identity
$name = 'Fairy.StereoDirection'
if ($identity.Name -ne $name -or $identity.Publisher -ne 'CN=Fairy Audio Tools') { throw 'Unexpected package identity' }
$old = Get-AppxPackage -Name $name
if (Get-Process -Name 'StereoCapture','FairyStereoWidget' -ErrorAction SilentlyContinue) {
    throw "Stop the session and close the old widget first. Verified files remain at $AppDir."
}
$register = [Action]{ Add-AppxPackage -Register $manifest -ErrorAction Stop }
if ($old) {
    if (!$old.IsDevelopmentMode -or [version]$old.Version -gt [version]$identity.Version) {
        throw 'This installer only upgrades loose development packages.'
    }
    if ([version]$old.Version -eq [version]$identity.Version -and $old.InstallLocation -ne $AppDir) {
        throw "Version $($old.Version) is already registered at $($old.InstallLocation). Windows may keep that location. Use -BuildOnly for a second build, or increment the package version."
    }
    $state = Join-Path $env:LOCALAPPDATA "Packages\$($old.PackageFamilyName)\LocalState"
    if (!(Test-Path -LiteralPath $state)) { [void][IO.Directory]::CreateDirectory($state) }
    Add-Type -Path @("$root\Shared\StereoIpcProtocol.cs", "$root\ReleaseTools\LeaseCutover.cs")
    $result = [FairyStereo.Release.LeaseCutover]::TrySwitch($state,
        "$($old.InstallLocation)\FairyStereoWidget.exe", "$($old.InstallLocation)\Desktop\StereoCapture.exe", $register)
    if ($result -ne 'committed') { throw "Upgrade blocked ($result). Check the previous session. Staged files remain at $AppDir." }
} else {
    $register.Invoke()
}
$new = Get-AppxPackage -Name $name
if ($new.Status -ne 'Ok' -or $new.Version -ne $identity.Version -or $new.InstallLocation -ne $AppDir) {
    throw 'Registration did not select the staged package.'
}
$new | Select-Object Name, Version, Status | Format-Table -AutoSize
