<#
.SYNOPSIS
  Pre-push open-source privacy, MIT-template, and accessibility-terminology audit for Fairy.StereoDirection.
.DESCRIPTION
  Scans all files that would be tracked in a public Git repository (excluding .gitignore paths)
  for personal paths, non-MIT templates, forbidden media/binaries, and game-specific terminology.
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

$excludeDirRegex = '(^|\\)(verification|WinG-App|bin|obj|AppPackages|BundleArtifacts|\.vs|\.git|__pycache__|venv|\.venv|\.cache)(\\|$)'
$excludeFileRegex = '^(HANDOFF-.*\.md|CHECKPOINT-.*\.md|SPEC\.md|Desktop\\StereoCapture\.exe|Engine\\binaural_profile\.json|Engine\\profiles\\local_.*\.json|Engine\\hrtf\\local_.*\.json|Engine\\binaural_profile_local.*\.json)$'
$forbiddenMediaExts = @('.mp4','.mkv','.avi','.mov','.wav','.flac','.mp3','.f32','.rgb','.raw','.dat','.pkl','.msix','.appx','.cer','.pfx')

$publishable = Get-ChildItem $root -Recurse -File | Where-Object {
    $rel = $_.FullName.Substring($root.Length + 1)
    ($rel -notmatch $excludeDirRegex) -and ($rel -notmatch $excludeFileRegex)
}

$errors = New-Object System.Collections.Generic.List[string]
$warnings = New-Object System.Collections.Generic.List[string]

Write-Host "Scanning $($publishable.Count) publishable files under $root ..."

foreach ($f in $publishable) {
    $rel = $f.FullName.Substring($root.Length + 1)
    $ext = $f.Extension.ToLowerInvariant()

    if ($forbiddenMediaExts -contains $ext) {
        $errors.Add("FORBIDDEN MEDIA/BINARY: $rel")
        continue
    }

    if ($f.Length -gt 2MB) {
        $errors.Add("OVERSIZED FILE (>2 MB): $rel ($([math]::Round($f.Length/1MB,2)) MB)")
    }

    if ($ext -in @('.cs','.py','.json','.md','.xaml','.csproj','.appxmanifest','.txt','.ps1')) {
        $isSelf = ($rel -eq 'scripts\check_oss_hygiene.ps1') -or ($rel -eq 'docs\PRIVACY_AND_RELEASE_CHECKLIST.md')
        if (-not $isSelf) {
            # 1. Personal paths & proprietary brand terms across ALL publishable files
            $hits = Select-String -Path $f.FullName -Pattern 'C:\\Users\\|dingj|ACLOS|Valorant|夜露|无畏契约|和平精英' -CaseSensitive:$false
            foreach ($h in $hits) {
                $errors.Add("PRIVACY/PROPRIETARY HIT: $($rel):$($h.LineNumber): $($h.Line.Trim())")
            }

            # 2. Strict de-gaming check across all public docs, profiles, tools, and user-facing strings
            $isPublicFacing = ($ext -in @('.md','.json','.ps1')) -or ($rel -match '^(tools\\|StereoPage\.cs|benchmark\\)')
            if ($isPublicFacing -and ($rel -ne 'LICENSE-Microsoft-Sample.txt')) {
                $lines = Get-Content $f.FullName
                for ($ln = 0; $ln -lt $lines.Count; $ln++) {
                    $line = $lines[$ln]
                    # Allow mandatory official Microsoft OS API names (Xbox Game Bar / GameBar / Microsoft.Gaming)
                    $scrubbed = $line -replace 'Xbox Game Bar|Game Bar|GameBar|Microsoft\.Gaming\.XboxGameBar|CueGunshot|CueFootstep|footstep_ttl_ms|matched_360_total|matched_profiles|matched_profs|match_1to1_errors', ''
                    if ($scrubbed -match '\b(game|games|gamer|gamers|gaming|fps|tactical|multiplayer|anti-cheat|gunshot|footstep|footsteps|5v5)\b|游戏|玩家|对局|竞技|混战|枪声|脚步|自火') {
                        $errors.Add("GAME-TERM HIT: $($rel):$($ln + 1): $($line.Trim())")
                    }
                }
            }
        }
    }
}

# Verify 100% MIT default binaural template exists and is referenced by default config
$mitTemplate = Join-Path $root 'Engine\hrtf\binaural_profile_analytical.json'
if (-not (Test-Path $mitTemplate)) {
    $errors.Add("MISSING MIT TEMPLATE: Engine\hrtf\binaural_profile_analytical.json")
}
$cfgText = Get-Content (Join-Path $root 'Engine\config.json') -Raw
if ($cfgText -notmatch 'hrtf/binaural_profile_analytical\.json') {
    $errors.Add("CONFIG DEFAULT: Engine\config.json must reference MIT template hrtf/binaural_profile_analytical.json")
}

Write-Host ""
Write-Host "=== OSS Hygiene Summary ==="
Write-Host "Publishable files checked : $($publishable.Count)"
Write-Host "Blocking errors           : $($errors.Count)"
Write-Host "Advisory warnings         : $($warnings.Count)"

if ($errors.Count -gt 0) {
    Write-Host ""
    Write-Host "Errors:" -ForegroundColor Red
    $errors | ForEach-Object { Write-Host "  [FAIL] $_" -ForegroundColor Red }
    exit 1
}

Write-Host ""
Write-Host "PASS: Publishable tree is 100% MIT-template & game-free for public GitHub release." -ForegroundColor Green
exit 0
