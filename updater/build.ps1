param(
    [string]$SigningKeyPath=$env:VIRGIL_UPDATER_SIGNING_KEY,
    [switch]$CompileOnly,
    [string]$AuthenticodeThumbprint=$env:VIRGIL_AUTHENTICODE_THUMBPRINT,
    [string]$TimestampUrl=$env:VIRGIL_AUTHENTICODE_TIMESTAMP_URL,
    [string]$SignToolPath,
    [switch]$RequireAuthenticode
)
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Security,System.IO.Compression,System.IO.Compression.FileSystem   # needed by a fresh PowerShell

# Publisher signing is separate from the RSA signature trusted by the self-updater.
# Validate all prerequisites BEFORE compiling or changing the previous release executable.
$publisherCertificate=$null
if ($RequireAuthenticode -and [string]::IsNullOrWhiteSpace($AuthenticodeThumbprint)) {
    throw 'Trusted publisher signing was required but no Authenticode certificate thumbprint was configured.'
}
if (-not [string]::IsNullOrWhiteSpace($AuthenticodeThumbprint)) {
    if ($AuthenticodeThumbprint -notmatch '\A[0-9a-fA-F]{40}\z') { throw 'Invalid Authenticode certificate thumbprint.' }
    $publisherCertificate=Get-Item -LiteralPath ("Cert:\CurrentUser\My\"+$AuthenticodeThumbprint) -ErrorAction Stop
    if (-not $publisherCertificate.HasPrivateKey -or $publisherCertificate.NotBefore -gt (Get-Date) -or $publisherCertificate.NotAfter -le (Get-Date) -or
        -not @($publisherCertificate.EnhancedKeyUsageList | Where-Object { $_.ObjectId.Value -eq '1.3.6.1.5.5.7.3.3' }).Count) {
        throw 'A current certificate with a private key and code-signing authority is required.'
    }
    $chain=[Security.Cryptography.X509Certificates.X509Chain]::new()
    try {
        $chain.ChainPolicy.RevocationMode=[Security.Cryptography.X509Certificates.X509RevocationMode]::Online
        if (-not $chain.Build($publisherCertificate)) { throw 'The publisher certificate chain is not trusted or revocation could not be checked.' }
    } finally { $chain.Dispose() }
    $timestampUri=$null
    if (-not [Uri]::TryCreate($TimestampUrl,[UriKind]::Absolute,[ref]$timestampUri) -or $timestampUri.Scheme -ne 'https' -or $timestampUri.UserInfo) {
        throw 'Configure a trusted HTTPS RFC3161 timestamp service URL without credentials.'
    }
    if (-not $SignToolPath) {
        $signToolCommand=Get-Command signtool.exe -ErrorAction SilentlyContinue
        if ($signToolCommand) { $SignToolPath=$signToolCommand.Source }
    }
    if (-not $SignToolPath -or -not (Test-Path -LiteralPath $SignToolPath -PathType Leaf)) { throw 'Microsoft SignTool is required for publisher signing.' }
}

$compiler=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $compiler)) { throw '.NET Framework compiler was not found.' }
if (-not $CompileOnly -and (-not $SigningKeyPath -or -not (Test-Path -LiteralPath $SigningKeyPath))) {
    throw 'Release builds require -SigningKeyPath pointing to the private DPAPI-protected release key. Use -CompileOnly for local development.'
}
if (-not $CompileOnly -and (Test-Path -LiteralPath (Join-Path (Split-Path $PSScriptRoot) '.git'))) {
    $repoRoot=Split-Path $PSScriptRoot
    $tracked=@(& git -c "safe.directory=$repoRoot" -C $repoRoot ls-tree --name-only HEAD -- updater-release.json)
    if ($LASTEXITCODE -ne 0) { throw 'Cannot inspect the previous committed updater release.' }
    if ($tracked.Count -gt 0) {
        $previous=(& git -c "safe.directory=$repoRoot" -C $repoRoot show HEAD:updater-release.json | Out-String | ConvertFrom-Json)
        if ($LASTEXITCODE -ne 0) { throw 'Cannot read the previous committed updater release.' }
        $source=[IO.File]::ReadAllText((Join-Path $PSScriptRoot 'VirgilUpdater.cs'))
        $versionMatch=[regex]::Match($source,'AssemblyVersion\("([^"]+)"\)')
        if (-not $versionMatch.Success -or [version]$versionMatch.Groups[1].Value -le [version]$previous.version) {
            throw 'Release version must increase before publishing another automatic updater upgrade.'
        }
    }
}
$wpf=Join-Path (Split-Path $compiler) 'WPF'
Push-Location $PSScriptRoot
try {
    & $compiler /nologo /target:winexe /optimize+ /out:VirgilUpdater.exe /r:System.Web.Extensions.dll /r:System.Xaml.dll "/r:$wpf\PresentationCore.dll" "/r:$wpf\WindowsBase.dll" /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /win32icon:virgil.ico /win32manifest:app.manifest /resource:assets/lordaeron-background.png,VirgilPatch.LauncherBackground /resource:assets/lordaeron-ambience.mp3,VirgilPatch.LauncherAmbience /resource:assets/lordaeron-leaves.mp4,VirgilPatch.LauncherVideo /resource:assets/spoken-players-addon.zip,VirgilPatch.SpokenPlayersAddon VirgilUpdater.cs LauncherVideo.cs SelfUpdate.cs LauncherTheme.cs LauncherAmbience.cs LauncherLinks.cs PatchSelection.cs PatchDiagnostics.cs InstallationFolders.cs StrictJson.cs LockedSource.cs EpsilonBackup.cs EpsilonBackupWindow.cs PatchManager.cs PatchManagerWindow.cs VoicePins.cs VoiceManager.cs VoiceManagerWindow.cs
    if ($LASTEXITCODE -ne 0) { throw 'Updater build failed.' }
    if ((Get-Item -LiteralPath 'VirgilUpdater.exe').Length -gt 16MB) { throw 'Updater exceeds the 16 MiB size limit trusted by existing self-updating clients.' }
    if ($publisherCertificate) {
        & $SignToolPath sign /sha1 $AuthenticodeThumbprint /fd SHA256 /tr $TimestampUrl /td SHA256 (Join-Path $PSScriptRoot 'VirgilUpdater.exe')
        if ($LASTEXITCODE -ne 0) { throw 'Authenticode publisher signing failed; nothing was packaged or published.' }
        & $SignToolPath verify /pa /all (Join-Path $PSScriptRoot 'VirgilUpdater.exe')
        if ($LASTEXITCODE -ne 0) { throw 'Windows publisher signature verification failed.' }
        $publisherSignature=Get-AuthenticodeSignature -LiteralPath (Join-Path $PSScriptRoot 'VirgilUpdater.exe')
        if ($publisherSignature.Status -ne 'Valid' -or $publisherSignature.SignerCertificate.Thumbprint -ne $AuthenticodeThumbprint -or -not $publisherSignature.TimeStamperCertificate) {
            throw 'A valid timestamped signature from the configured publisher certificate is required.'
        }
    }
    if ((Get-Item -LiteralPath (Join-Path $PSScriptRoot 'VirgilUpdater.exe')).Length -gt 16MB) { throw 'Final signed updater exceeds the trusted 16 MiB size limit.' }
    if (-not $publisherCertificate) { Write-Warning 'No Windows Authenticode publisher signature configured. The release-channel signature is separate and does not establish antivirus acceptance.' }
    # Hash and RSA-sign the final Authenticode-signed bytes, never the pre-signing executable.
    if ($CompileOnly) { return }
    $entropy=[Text.Encoding]::UTF8.GetBytes('VirgilPatchUpdaterReleaseKey/v1')
    $clear=[Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($SigningKeyPath),$entropy,[Security.Cryptography.DataProtectionScope]::CurrentUser)
    $rsa=[Security.Cryptography.RSACryptoServiceProvider]::new([Security.Cryptography.CspParameters]::new(24))
    $rsa.PersistKeyInCsp=$false
    try {
        try { $rsa.FromXmlString([Text.Encoding]::UTF8.GetString($clear)) } finally { [Array]::Clear($clear,0,$clear.Length) }
        $public=[IO.File]::ReadAllText((Join-Path $PSScriptRoot 'release-public-key.xml')).Trim()
        if ($rsa.ToXmlString($false) -ne $public -or -not ([IO.File]::ReadAllText((Join-Path $PSScriptRoot 'SelfUpdate.cs')).Contains($public))) {
            throw 'Release key does not match the public key embedded in the updater.'
        }
        $exe=Get-Item -LiteralPath (Join-Path $PSScriptRoot 'VirgilUpdater.exe')
        $version=$exe.VersionInfo.FileVersion
        $hash=(Get-FileHash -Algorithm SHA256 -LiteralPath $exe.FullName).Hash.ToLowerInvariant()
        $sizeText=$exe.Length.ToString([Globalization.CultureInfo]::InvariantCulture)
        $message="VirgilPatchUpdaterRelease/v1`n$version`nupdater/VirgilUpdater.exe`n$sizeText`n$hash`n"
        $signature=[Convert]::ToBase64String($rsa.SignData([Text.Encoding]::UTF8.GetBytes($message),[Security.Cryptography.CryptoConfig]::MapNameToOID('SHA256')))
        $manifest=[ordered]@{ format=1; version=$version; file='updater/VirgilUpdater.exe'; size=$exe.Length; sha256=$hash; signature=$signature }
        $repoRoot=Split-Path $PSScriptRoot
        [IO.File]::WriteAllText((Join-Path $repoRoot 'updater-release.json'),($manifest | ConvertTo-Json),[Text.UTF8Encoding]::new($false))
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $zipPath=Join-Path $repoRoot 'VirgilUpdater.zip'
        $newZip=$zipPath+'.new'
        if (Test-Path -LiteralPath $newZip) { throw 'Stale build ZIP exists; inspect it first.' }
        $zip=[IO.Compression.ZipFile]::Open($newZip,[IO.Compression.ZipArchiveMode]::Create)
        try {
            foreach ($name in @('VirgilUpdater.exe','How to use.txt')) {
                [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip,(Join-Path $PSScriptRoot $name),$name,[IO.Compression.CompressionLevel]::Optimal)
            }
        } finally { $zip.Dispose() }
        if (Test-Path -LiteralPath $zipPath) { [IO.File]::Replace($newZip,$zipPath,[NullString]::Value) } else { [IO.File]::Move($newZip,$zipPath) }
        $zipHash=(Get-FileHash -Algorithm SHA256 -LiteralPath $zipPath).Hash.ToLowerInvariant()
        [IO.File]::WriteAllText($zipPath+'.sha256',"$zipHash  VirgilUpdater.zip`n",[Text.UTF8Encoding]::new($false))
        Write-Output "Built and signed updater $version. Publish the EXE, ZIP, checksum and updater-release.json together."
    } finally { $rsa.Dispose() }
} finally { Pop-Location }
