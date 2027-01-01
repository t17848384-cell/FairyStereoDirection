# Windows x64. Real processes, locks and memory maps, with simulated UWP and audio endpoints.
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot)
$vs = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$csc = & $vs -latest -products '*' -find 'MSBuild\Current\Bin\Roslyn\csc.exe' | Select-Object -First 1
if (!$csc) { throw 'Roslyn compiler required' }
$out = Join-Path $root ('obj\lease-tests-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $out | Out-Null
$common = @("$root\ReleaseTools\LeaseCutover.cs", "$root\Shared\StereoIpcProtocol.cs",
    "$root\Desktop\Runtime\LeaseAndSupervisor.cs", "$root\Desktop\Ipc\SharedMemoryBus.cs")
& $csc /nologo /target:exe /main:Negative /optimize+ /platform:x64 "/out:$out\Controls.exe" $common "$PSScriptRoot\EndpointStub.cs" "$PSScriptRoot\Negative.cs"
if ($LASTEXITCODE) { throw 'Control compilation failed' }
foreach ($name in 'ProbeUi24','ProbeWorker24') { Copy-Item "$out\Controls.exe" "$out\$name.exe" }
& "$out\Controls.exe"
if ($LASTEXITCODE) { throw 'Control regression' }

# Inject deterministic pauses only in build copies. The shipping client has no test callbacks.
$client = [IO.File]::ReadAllText("$root\StereoIpcClient.cs")
$before = 'CommitLease(activeToken, isActive, fbEnabled);'
$odd = 'shmView.WriteArray(StereoIpcProtocol.LeaseOffset + 8, leaseBuf, 8, 52);'
$move = 'if (items[i].Move(items[i].To)) continue;'
$orphan = [IO.File]::ReadAllText("$root\ReleaseTools\OrphanLease.cs")
foreach ($hook in $before,$odd,$move) {
    if ([regex]::Matches($client + $orphan, [regex]::Escape($hook)).Count -ne 1) { throw "Update injection point $hook" }
}
$client = $client.Replace($before, 'Race23.Pause("before"); '+$before).Replace($odd,'Race23.Pause("odd"); '+$odd+' Race23.Pause("payload");')
[IO.File]::WriteAllText("$out\Client.cs",$client)
[IO.File]::WriteAllText("$out\Recovery.cs",$orphan.Replace($move,'Race23.BeforeMove(root,i,items[i].To); '+$move))
$files = $common + @("$root\MarkerLayout.cs","$root\StereoPage.cs","$root\StereoStatus.cs",
    "$out\Client.cs","$out\Recovery.cs","$PSScriptRoot\IndependentUi.cs","$PSScriptRoot\Recover.cs",
    "$PSScriptRoot\ProbeFault.cs","$PSScriptRoot\VerifyFault.cs")
& $csc /nologo /target:exe /main:Race23 /optimize+ /platform:x64 /define:FIX "/out:$out\Manager.exe" $files
if ($LASTEXITCODE) { throw 'Fixture compilation failed' }
foreach ($name in 'Fixture25','Helper25') { Copy-Item "$out\Manager.exe" "$out\$name.exe" }
& "$out\Manager.exe" parent
if ($LASTEXITCODE) { throw 'Orphan recovery regression' }
Write-Host "PASS. Results in $out"
