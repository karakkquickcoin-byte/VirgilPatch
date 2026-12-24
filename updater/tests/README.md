# Updater regression tests

From this directory, in PowerShell:

```powershell
$testRoot = Join-Path $env:TEMP ('VirgilTests-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $testRoot | Out-Null
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$wpf = Join-Path (Split-Path $compiler) 'WPF'
& $compiler /nologo /target:exe /optimize+ /main:SecurityTests "/out:$testRoot\SecurityTests.exe" /r:System.Web.Extensions.dll /r:System.Xaml.dll "/r:$wpf\PresentationCore.dll" "/r:$wpf\WindowsBase.dll" /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll ../VirgilUpdater.cs ../SelfUpdate.cs ../LauncherTheme.cs ../LauncherAmbience.cs ../LauncherLinks.cs ../PatchSelection.cs ../StrictJson.cs ../LauncherVideo.cs /resource:../assets/lordaeron-leaves.mp4,VirgilPatch.LauncherVideo /resource:../assets/lordaeron-ambience.mp3,VirgilPatch.LauncherAmbience /resource:../assets/lordaeron-background.png,VirgilPatch.LauncherBackground SecurityTests.cs
& "$testRoot\SecurityTests.exe" $testRoot
```

The first argument is a new, empty scratch folder. These offline tests use synthetic manifests and game asset bytes.
They do not touch an existing installation or contact GitHub. An optional second argument points to a copied
production metadata snapshot (`index.json` and `patches/<name>/patch.json`). An optional third argument points
to a separate prepared fixture with a `jump` junction to a scratch folder, for junction rejection checks.

`NetworkSmoke.cs` is an optional network test. Compile with `/main:NetworkSmoke` instead and pass one nonexistent
output file path. It contacts only the configured public repository, retrieves its current index and verifies one
small game asset. It does not install patches. The test binary contains the updater code; use the explicit main selector.

The updater suite covers security safeguards and individual asset downloading, including more than 400 changed files,
an update exceeding the old 40-percent threshold, no-op updates, missing/corrupt assets and a lost state file.
The release also runs a first-install/second-run smoke test of the built EXE. Publisher snapshot-integrity tests accompany 1.5.0 in publisher/tests/.


`SelfUpdateTests.cs` validates signatures, trusted payload scope, size/hash/version checks and Windows argument
quoting. Compile it alongside all eight root updater C# files (use both media resources and WPF references above) with `/main:SelfUpdateTests`. It takes a
test fixture EXE (assembly name `VirgilUpdater`, version `1.4.1.0`) and a test-only private RSA XML key path.
Never use a production signing key for these fixtures. The accompanying audit's process harness tests real
replacement/restart, startup rollback, tampering, invalid signatures, downgrade rejection, read-only EXEs and the
actual Program/MainForm startup confirmation using a separate temporary test key and invisible offline windows.

`LauncherTests.cs` exercises the actual window with synthetic offline assets: idle startup with zero patch requests,
explicit Update with disabled actions during download, no-op updates, changed-file-only downloads, folder
retention, diagnostic disclosure and recoverable manifest failure. Compile with `/main:LauncherTests`, all eight
updater source files, WPF references, `System.Web.Extensions.dll` and both embedded media resources shown above. Pass a new
empty scratch folder, followed optionally by an output PNG path for an invisible-window updating preview.

`SelfUpdateGuiTests.cs` uses the same sources/resource and `/main:SelfUpdateGuiTests`. Pass a new scratch folder
and `network` or `signature` to verify that program-upgrade failures still allow normal patch checks.

`ManualUpdateTests.cs` verifies that launch only checks the program channel and folder selection makes no source requests; both preserve
unpublished development files and saved patch state, while explicit Update checks both channels. Compile with
the same eight sources, resources and references and `/main:ManualUpdateTests`; pass a fresh scratch folder.

`AmbienceTests.cs` verifies the real full-track playback at volume 0.4, mute, end-of-track looping, shutdown,
cache integrity/read locks/reuse and safe patch checks after audio fails. Compile with `/main:AmbienceTests`
and the same sources/resources/references, then pass a fresh scratch folder. Playback tests start muted.
LauncherTests automatically answers only its own scratch-fixture WoW-running warning if the user's game is open.
It does not close or modify the game. Actual release EXE CLI smoke tests use synthetic files and never play audio.

`RepairTests.cs` adds selected-folder isolation, interrupted installs, missing/corrupt metadata, stale legacy
hash caches, lost state, per-patch finalization, bad publications, bounded failure, cancellation and strict JSON.
Compile all eight root C# files with the same references/resources and `/main:RepairTests`; pass a scratch folder.
`DialogTests.cs` uses `LauncherTests.cs` for its fixture and exercises the actual selection/preview windows,
default selection, Deep repair and cancelling without downloading assets. Select `/main:DialogTests` and pass
a scratch folder plus an absolute image filename prefix. Fixtures never touch a real game installation.

`VideoTests.cs` exercises actual native playback/rendering of the silent 12-second embedded loop, cache hash/size
verification and read locks/reuse, looping, pause/resume, launcher minimize/shutdown, development-file/startup
request isolation, corrupt-media still fallback with a usable Update, and continued rejection of MP4 game payloads.
Compile with all eight root C# files and all three media resources, select `/main:VideoTests`, and pass a scratch
folder plus an absolute screenshot prefix. Test audio remains muted; the video is always silent.

SelfUpdateTests verifies temporarily locked handoff files are retried, wrong nonces and oversized records are
rejected, and existing handoff files cannot be overwritten. Real process tests also exercise shipped older
helpers. These checks accompany the unchanged signature, path, version, checksum, binary lock and rollback tests.


`MigrationTests.cs` (compile with `RepairTests.cs`, `/main:MigrationTests`, the same root sources and resources) covers side-effect-free checks/cancellation, in-place rename, metadata-ranked and checksum-correct duplicate reuse, complementary partial installs, an existing outdated canonical folder, failure/retry, unrelated-folder isolation, portable plans, fixed baseline folder names across revisions, persisted repair/retirement mapping and malicious mapping/identity rejection. Runtime junction creation needs an NTFS scratch filesystem; the migration additionally validates every directory entry for reparse points before any move. Duplicate rollback directories are siblings of the scratch Patches root.

TripleLockTests.cs covers 12 isolated cases: three uncached install reads, recent-release same-size/mtime corruption, poisoned caches for new assets, unchanged-file fast checks versus Deep repair, corruption after staging and placement, retry, plan root changes (including another Updater), exact destination summaries, invalid change-list paths, cancellation before metadata, and zero-download fresh rechecks. Run with RepairTests.cs fixtures.

DiagnosticsTests.cs adds 12 privacy and button integration checks: personal path components and network shares, stable local aliases, repeated game folders and nearby installations, arbitrary metadata/event/exception secrets, no asset reads or writes, bounded event history, missing roots, Copy diagnostics UI and clipboard failure. Compile with RepairTests.cs and LauncherTests.cs fixtures.

InstallationTests.cs adds 14 cases for required main/retail markers, wrong package subfolders, nearby duplicate detection, persisted five-use cadence, failed confirmation remaining due, Yes/No/Cancel and reselection, actual fifth Update and immediate troubleshoot flows, blocking before patch requests, themed invalid-layout confirmation, and changelog gear. Compile with LauncherTests.cs and RepairTests.cs.

SecurityAdditionsTests.cs covers 15 cases across the five 1.5.7 guards: canonical signed/BOM metadata, duplicate/escaped fields, bad UTF8/missing fields, commit/path pinning, six superscript Windows device names, ordinary asset names, valid state roundtrip and malformed/unsafe entries, simultaneous writer rejection before transfer, independent roots, failure recovery and lock cleanup. Compile with RepairTests.cs fixtures.

`CaseRepairTests.cs` reproduces case-only published updates and repairs current metadata with differently capitalized disk files, nested directories, and metadata filenames. It also covers check/cancel preservation, invalid-payload preservation, inconsistent manifest directory spellings, unmanaged files, selection isolation, zero-download repairs and idempotence. Compile with `/main:CaseRepairTests` and `RepairTests.cs` for its offline `RepairSource`; pass a fresh E-drive scratch directory. `SecurityAdditionsTests` accepts an optional second argument pointing to a test-only private RSA XML key, avoiding dependence on a prior test workspace.

`StartupRepairTests.cs` verifies the bounded automatic Wallpiece05 repair, both-file checksum preflight, missing/unknown files, invalid IDs/JSON, concurrent locking, preservation of unrelated files, and actual MainForm startup without Update. Compile with `/main:StartupRepairTests` plus `RepairTests.cs`; pass a fresh E-drive scratch root.

For 1.5.11, `StartupRepairTests.cs` covers arbitrary models/textures/metadata across mapped and legacy managed patches, nested directory casing, unmapped patch reporting, modified/missing files, malformed manifests and path traversal, concurrency/cancellation/game-start deferral, no content reads for exact-name assets, read-only diagnostics, and actual background MainForm launch without Update. The game-status override is used only on isolated test roots so the suite can run while a real game remains open.

`ManualInstallTests.cs` (1.5.15) covers the "Download entire patch" ZIP: byte-identical contents, canonical folder names, zero downloads for a following Update, single-patch selection, checksum rejection, cancel cleanup, Downloads location and the main-page button. Compile with `/main:ManualInstallTests`, all root sources and the three media resources; pass a scratch folder and optionally a PNG path.


`PatchManagerTests.cs` (`/main:VirgilPatch.PatchManagerTests`) builds a fake Epsilon `_retail_` in the scratch folder and checks parking/unparking whole folders, Stop between folders, the resume journal, conflicts, unsafe names, game-running refusal, junction skipping, loadout storage and the exact YES consent. `PatchManagerUpdateTests.cs` (`/main:PatchManagerUpdateTests`, compile with `RepairTests.cs`) checks that Update skips parked patches, including update all, and that a v3 patch turned back on is updated to the published v6, downloading only changed files. Compile both with all root updater sources including `PatchManager.cs` and `PatchManagerWindow.cs`.

`VoiceManagerTests.cs` (1.5.17, `/main:VirgilPatch.VoiceManagerTests`, args: scratch folder, PNG prefix) covers the Epsilon folder lock, addon install/repair/backup/no-downgrade, pinned downloads, redirects, resume and cancel, the administrator step with a fake setup (planted DLL, swapped files, files held open), folder permissions through Windows' AccessCheck, the whole job and the window. `VoiceNetworkSmoke.cs` is the optional real 3.5 GB download; it never runs the setup. Neither can test the real elevated install.

1.5.18 additions: `VoiceManagerTests.cs` covers the steadier pace step (rights, other folders, unprotected folder, file in use, odd settings) and the update page; `PatchManagerTests.cs` covers folders moved offline by hand, renamed patches in loadouts and the live list; `DialogTests.cs` covers the OFFLINE row and turning it live.
