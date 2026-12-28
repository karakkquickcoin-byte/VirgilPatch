# Publishing an updater upgrade

1. Increase the assembly/file/informational versions in `VirgilUpdater.cs`, the user-agent, application manifest
   and user guidance. Automatic upgrades require a strictly newer four-component assembly version.
2. Run the security and self-update tests. Keep the self-update protocol and startup confirmation compatible.
3. Run `./build.ps1 -SigningKeyPath <private-DPAPI-key-file>` from `updater`, using the Windows account that owns
   the release key. The maintainer's local `BuildUpdater.ps1` wrapper supplies the configured key path.
4. Commit/push the new EXE, `VirgilUpdater.zip`, ZIP checksum, `updater-release.json`, source and guidance together.
   Existing self-updating clients verify the signature and install the newer EXE. 1.4.4 and later check at launch; 1.4.2/1.4.3 check on Update. Patch files require an explicit Update, selection and confirmation.

The build verifies the private key against `release-public-key.xml` and the public key embedded in `SelfUpdate.cs`.
It rejects a release version that does not exceed the currently committed manifest. `-CompileOnly` is for local
development and does not create a release signature or package. Normal game patch publishing preserves the
existing updater release manifest; it does not require signing or rebuild the updater.

The Chronicles of Lordaeron launcher embeds `assets/lordaeron-background.png` as
`VirgilPatch.LauncherBackground`. Keep this resource in all builds, including regression-test builds that create
the window. An automatic upgrade downloads only the EXE, so its interface must not depend on sidecar artwork.
Keep the assembly filename/identity `VirgilUpdater` and the existing state directory for installed clients.

Keep the private key outside this repository. It is protected with Windows DPAPI for the maintainer's current
user account, plus a restricted file ACL. Losing access to this account/key prevents signing releases trusted by
installed clients; retain an appropriate secured account/key recovery backup. Never commit the private key,
decrypt it into this repository, or upload it with a release. Public keys are safe to publish.

To rotate keys, first ship a release signed by the old key that embeds the new trusted public key. Do not replace
the public key in metadata alone. The application pins its trusted key; unauthenticated key changes are refused.

Staging/backups are in a hidden `.virgil-update-<id>` folder beside the EXE. `result.log` records the upgrade result;
`previous.exe` is retained after success. A failed startup restores the old EXE and records the failed payload hash
beside it. A genuinely newer/different signed release can be attempted later. No downloaded game asset is executed.

The ambience track is embedded as VirgilPatch.LauncherAmbience from assets/lordaeron-ambience.mp3.
Compile LauncherAmbience.cs and reference Windows' .NET Framework WPF PresentationCore/WindowsBase assemblies.
Keep the complete EXE below the existing 16 MiB signed-channel limit, which older clients enforce too.
The build now checks this before signing. Do not raise the channel limit to accommodate large media.

For 1.5.1 compile all eight root C# source files, including LauncherVideo.cs, PatchSelection.cs and StrictJson.cs. Run recovery,
selection/preview, security, launcher, audio and self-update regression checks before signing. Keep the E-drive
publisher's virgil_publish.py and virgil_integrity.py in sync with publisher/ in the release repository.
Publisher changes do not require altering development patch assets. Restart an already-running publisher to load them.

The video background is embedded as VirgilPatch.LauncherVideo from assets/lordaeron-leaves.mp4.
Compile with System.Xaml.dll as well as the existing WPF references. Use H.264/yuv420p, 1000x466, 24 fps,
an integer-second seamless loop and no audio track. Keep the matching still image in LauncherBackground.
Never add videos to the game-asset allowlist or accept a video URL from game manifests. The video cache uses
verified embedded bytes and a lifetime read lock. Native decode/render failures must retain the still backdrop
and leave updater behavior usable. Test looping, cache tampering, pause/minimize, close, and old helper upgrades.
The existing 16 MiB signed-channel limit and release-version guard must not be raised or bypassed for media.

The 1.5.1 handoff-file writer publishes ready/started.ok only after writing and closing a temporary file,
then atomically moving it into place. Keep CreateNew/no-overwrite semantics, path validation, nonce contents,
signature checks and rollback protocol intact. Old helpers poll these files; publishing an open file can cause
an unnecessary rollback on a sharing violation. This compatibility fix is independent of video playback.

Handoff readers retry only Windows sharing/lock violations within the existing 15/45-second deadlines.
They recheck paths and exact nonce content and reject oversized records. Other I/O/validation failures still fail.

## Windows publisher signing and antivirus reports

The RSA signature in updater-release.json authenticates our updater channel. It is not a Windows Authenticode publisher signature or antivirus clearance. The current 1.5.6 executable is not Authenticode-signed. Preserve its exact hash while investigating scan/reputation reports; a pending scan alone is not a confirmed malware detection.

For a future publisher-signed release, configure a valid CA-trusted code-signing certificate with an accessible private key in CurrentUser/My, Microsoft SignTool, and your HTTPS RFC3161 timestamp service. Pass -AuthenticodeThumbprint, -TimestampUrl, -SignToolPath if needed, and -RequireAuthenticode to build.ps1. Signing prerequisites fail before compilation. The build verifies trust/revocation and code-signing usage, timestamps the signature, verifies it using Windows policy and the configured signer, and enforces the final size limit before generating the release hash, RSA signature, and ZIP. Never modify signed bytes after those steps; issue a higher version when changing executable signatures. No self-signed certificate or trust-store modification is used. Successful publisher signing still does not guarantee a reputation or antivirus verdict.

For Norton reports, obtain the exact warning or detection name, Alert ID, and a SHA256 matching the public release. The official review route is https://submissions.norton.com/submitsample; Norton requires a contact email and CAPTCHA as well as detection details. Submit only the public executable/URL, not private logs, user files or signing keys. No submission or user-supplied personal information is collected automatically. Do not add antivirus exclusions, disable protection, or describe a hash/signature check as an antivirus scan.

## 1.5.10 startup repair exception

The signed program upgrade still runs on launch. After startup confirmation, the new launcher performs the bounded Wallpiece05 casing repair in a previously mapped TexturePatch installation. Both local files must match hashes recorded by completed installs; only their directory-entry capitalization changes. Missing, modified or unmapped files are deferred to manual Update, and running WoW/concurrent updater locks defer the repair. Other patch downloads and updates still require explicit confirmation. Regression coverage includes an actual MainForm launch with no Update click.

## 1.5.11 generalized startup filename check

Supersedes the two-file 1.5.10 repair. On launch, a cancellable background pass inventories every direct installed patch manifest, validates all entries and directory spellings, and checks actual disk capitalization. Only mismatches in previously managed files receive content hashes; repairs require completed-install hashes and fresh pre/post-rename verification. Unmanaged/modified mismatches and missing files are reported without guessing names, overwriting files or downloading assets. Invalid manifests are deferred independently. WoW running/starting and concurrent patch-update locks defer changes. Correctly named files are not opened for hashing. Regression tests inject game-running status only for isolated scratch fixtures; production always checks real WoW processes.


1.5.12 weekly encrypted patches: Update asks for the current weekly code, with a small Pass number. The same box accepts the maintainer recovery code. Passwords are never embedded in the app. Signed program upgrades remain password independent. Publisher setup and local record instructions: publisher/WEEKLY_PASSWORDS.md. Compile LockedSource.cs in all test/release builds.

## 1.5.15 Manual Install and Epsilon backup

The main page adds MANUAL INSTALL > "Download entire patch": after the normal weekly-code gate it downloads every file of the chosen patches from the pinned commit, verifies each against its manifest Git blob SHA-1 (3 attempts), and writes one ZIP to the player's Downloads known folder (another location is asked for only when that drive lacks space). ZIP folders use the canonical Patches folder names, so Update afterwards fetches nothing. Cancel/failure removes the .partial ZIP and work folder; the game folder is never written. 1.5.15 also ships the held Guides & Links > Backup / Repair / Verify Backup feature. Tests: ManualInstallTests and EpsilonBackupTests.

## 1.5.16 Patch Manager

Main page > Patch Manager. Two typed YES consents per opening. Moves whole patch folders between _retail_\Patches and its sibling _retail_\PatchesOFF with one same-volume Directory.Move each (never split), and creates only PatchesOFF. Layout validated (folder named Patches inside _retail_ with Wow.exe beside it), links/junctions refused and skipped, same-drive check, never merges or overwrites (a name present in both folders is a conflict left alone), refuses while Wow or Epsilon runs (rechecked before every folder). Stop now is honoured between folders. A journal (PatchesOFF\virgil-patch-manager-journal.json) lets an interrupted run be finished on next open. Loadouts are stored in %APPDATA%\VirgilPatch\patch-manager.json (StrictJson, validated names). Update skips parked patches in Updater.Check (all paths, including update all) and in the selection dialog; once turned on they are scanned and updated normally. Tests: PatchManagerTests and PatchManagerUpdateTests (compile the latter with RepairTests.cs). Compile PatchManager.cs and PatchManagerWindow.cs in all test/release builds.

## 1.5.17 Voice Manager

Main page > Voice Manager > Yes / No. See SECURITY.md for the rules. Compile VoicePins.cs, VoiceManager.cs and
VoiceManagerWindow.cs, and embed assets/spoken-players-addon.zip as VirgilPatch.SpokenPlayersAddon, in all test and release
builds. To ship another addon or voicepack version, check the files first, then run tools/pin_voices.py; it rewrites the ZIP
and VoicePins.cs. Up to 1.5.18 the setup came from the author's site, which
replaces the file at the same address, so an author release on 2026-12-25 broke new voice installs. See 1.5.19.

Spoken Players is listed as "All Rights Reserved". On 2026-12-24 the maintainer reported that its author, sahnetee, gave
permission and said it is free to use; keep that message. Before publishing, test one complete install, with the Windows
permission prompt, on a PC that does not have the voices yet. Tests: VoiceManagerTests (offline) and VoiceNetworkSmoke
(3.5 GB download). Use /main:VirgilPatch.VoiceManagerTests.

## 1.5.18 Voice update, offline patches

Addon 0.24.1-epsilon11. VoiceSteady sets noise_w to 0.1 in the 46 voice.json files: at the end of the administrator step of a
new install, and for existing 1.5.17 installs through a second administrator switch, --voice-steady, which takes the Patches
folder and nothing else. It only touches the protected SpokenPlayers-Voices folder; voices installed elsewhere are left alone.
The main button reads "Voice Manager: update" when the addon is older or the pace is still uneven. PatchParking.ParkedFolder
matches versioned folder names (FolderMigration.IsVariant) for published patches, so folders moved by hand are not downloaded
again. Ticking an OFFLINE row in the Update list asks, then does one PatchParking.Move.

## 1.5.19 Voice setup from our own repository

The checked, unmodified voice setup (GPL-3.0) is on the orphan branch voice-setup, tag voice-setup-1, with its licence and
source. VoiceFile.SetupCommit names that commit. Never delete that branch or tag: released launchers download from it.
To ship a newer setup: check it, commit it on voice-setup with a new tag, change SetupCommit, run tools/pin_voices.py, and
test a real install. The 46 voices still come from the author's Hugging Face repository at a fixed revision; they would only
disappear if the author deleted it. A damaged .part file is now downloaded again by itself.
