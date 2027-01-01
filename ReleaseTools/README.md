# Session ownership and recovery

The UI grants the capture worker a short lease. The shared memory record takes priority. File fallback uses a versioned token and a proof file held open by the owner. Upgrade the UI and worker together. A legacy worker cannot use the new file format.

## Developer installation

Stop capture and close the widget. Keep Game Bar from reopening it during registration. Run the installer from a fresh PowerShell process. Each build uses a new directory. Keep both the old and new directories until you have verified the upgrade. Local calibrations and custom profiles stay in the old directory unless you migrate them separately.

For an existing development package, `scripts/register_dev.ps1` calls `LeaseCutover.TrySwitch`. The guard rejects running processes, open mappings, remaining leases and incomplete writes. It holds exclusive file handles while Windows registers the replacement. It cannot control unrelated launchers or undo a partially completed Windows deployment. Do not attempt a live upgrade.

If the guard refuses an upgrade, check the current package with `Get-AppxPackage Fairy.StereoDirection`. Close the old session normally and retry. Avoid deleting ownership files. The installer leaves them untouched. Windows may retain the original directory for a same-version registration. Use `-BuildOnly` to test another build of the same version.

## Supervised recovery

`LeaseCutover.OrphanLease` is an opt-in API for a 64-bit supervisor controlling both launch paths and a dedicated local state directory. The supervisor must retain a witness created while the original UI was alive, using its process ID, creation time, executable paths and session token. The installer has no such witness and never performs automatic orphan recovery.

After the witnessed process exits, allow the quiet period of at least eight seconds. `Isolate(false)` validates ownership and moves matching state files to session-specific names. `Isolate(true)` restores them when safe. Treat collisions, a partial rollback or an unknown owner as a reason to stop and inspect the state. Never infer ownership from file age alone.

## Regression tests

On x64 Windows with Visual Studio and the .NET Framework compiler installed, run

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\tests\leases\run.ps1
```

The harness runs real child processes and file locks under a fresh `obj` directory. It simulates the UI and audio endpoints. Timing and failure hooks are injected into test copies only. It checks six interrupted sessions, refusal while the owner is alive, rollback and restoration, and delivery of a new session's first frame.
