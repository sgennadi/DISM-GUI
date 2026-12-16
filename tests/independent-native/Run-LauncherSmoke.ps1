param(
    [Parameter(Mandatory)][string]$WorkRoot,
    [Parameter(Mandatory)][string]$PreviousGui,
    [Parameter(Mandatory)][string]$NewGui,
    [Parameter(Mandatory)][string]$WimlibBinaryZip,
    [Parameter(Mandatory)][string]$AlternateDllFolder
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$work = Join-Path $WorkRoot 'launcher-smoke'
New-Item -ItemType Directory -Path $work | Out-Null
function New-PrivateDirectory([string]$Path) {
    $security = [Security.AccessControl.DirectorySecurity]::new()
    $security.SetAccessRuleProtection($true,$false)
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        foreach ($sid in @($identity.User,[Security.Principal.SecurityIdentifier]::new([Security.Principal.WellKnownSidType]::LocalSystemSid,$null),[Security.Principal.SecurityIdentifier]::new([Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid,$null))) {
            $rule = [Security.AccessControl.FileSystemAccessRule]::new($sid,[Security.AccessControl.FileSystemRights]::FullControl,([Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [Security.AccessControl.InheritanceFlags]::ObjectInherit),[Security.AccessControl.PropagationFlags]::None,[Security.AccessControl.AccessControlType]::Allow)
            $security.AddAccessRule($rule)
        }
        [IO.FileSystemAclExtensions]::CreateDirectory($security,$Path) | Out-Null
    } finally { $identity.Dispose() }
}
function New-SignedPackage([string]$Folder,[string]$Gui,[string]$Version,[Security.Cryptography.RSA]$Signer) {
    New-Item -ItemType Directory -Path $Folder | Out-Null
    $asset = "DISM-GUI-Independent-$Version-win-$($env:TARGET_ARCH).zip"
    $archive = Join-Path $Folder $asset
    $zip = [IO.Compression.ZipFile]::Open($archive,[IO.Compression.ZipArchiveMode]::Create)
    try {
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip,(Join-Path $Gui 'DISM GUI Independent.exe'),'DISM GUI Independent.exe') | Out-Null
        foreach ($dll in @(Get-ChildItem -LiteralPath (Join-Path $Gui "native/$($env:TARGET_ARCH)") -File -Filter '*.dll')) {
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip,$dll.FullName,"native/$($env:TARGET_ARCH)/$($dll.Name)") | Out-Null
        }
    } finally { $zip.Dispose() }
    $manifest = [ordered]@{schema=1;product='DISM-GUI-Independent';channel='stable';architecture=$env:TARGET_ARCH;version=$Version;asset=$asset;bytes=(Get-Item -LiteralPath $archive).Length;sha256=(Get-FileHash -Algorithm SHA256 -LiteralPath $archive).Hash}
    $bytes = [Text.UTF8Encoding]::new($false).GetBytes(($manifest | ConvertTo-Json -Compress))
    [IO.File]::WriteAllBytes((Join-Path $Folder 'release.json'),$bytes)
    [IO.File]::WriteAllBytes((Join-Path $Folder 'release.sig'),$Signer.SignData($bytes,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pss))
}
function New-LaunchInfo([string]$Exe,[string[]]$Arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new($Exe)
    $info.WorkingDirectory = Split-Path -Parent $Exe
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    return $info
}
function Invoke-Launcher([string]$Exe,[string[]]$Arguments,[bool]$Success,[string]$Pattern) {
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = New-LaunchInfo $Exe $Arguments
    $started = $false
    try {
        if (-not $process.Start()) { throw 'Standalone launcher did not start.' }
        $started = $true
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(180000)) { throw 'Standalone launcher command timeout.' }
        if (-not $stdout.Wait(10000) -or -not $stderr.Wait(10000)) { throw 'Standalone launcher stream timeout.' }
        $result = if ($Success) { $stdout.Result.Trim() } else { $stderr.Result.Trim() }
        if (($Success -and $process.ExitCode -ne 0) -or (-not $Success -and $process.ExitCode -eq 0) -or $result -cnotmatch $Pattern) {
            throw "Unexpected standalone launcher result: exit=$($process.ExitCode); stdout=$($stdout.Result); stderr=$($stderr.Result)"
        }
        Write-Host "PASS: standalone launcher $($Arguments[0]) | $result"
    } finally {
        if ($started -and -not $process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
    }
}
# Exercise the real Windows certificate-store entry points with a disposable,
# non-exportable CNG key. Never add this certificate to a trust store or export
# its private key. The test cleans up only the certificate it creates.
$publisher = $null
$publisherCert = $null
$publisherThumbprint = $null
$outsider = [Security.Cryptography.RSA]::Create(3072)
try {
    $subject = 'CN=DISM GUI CI publisher ' + [guid]::NewGuid().ToString('N')
    $created = New-SelfSignedCertificate -Type Custom -Subject $subject -CertStoreLocation 'Cert:\CurrentUser\My' -KeyAlgorithm RSA -KeyLength 3072 -KeyUsage DigitalSignature -KeyExportPolicy NonExportable -Provider 'Microsoft Software Key Storage Provider' -HashAlgorithm SHA256 -NotAfter ([DateTime]::Now.AddDays(1))
    $publisherThumbprint = [string]$created.Thumbprint
    if ($created -is [IDisposable]) { $created.Dispose() }
    if ($publisherThumbprint -cnotmatch '\A[0-9A-F]{40}\z') { throw 'Unexpected test certificate identity.' }
    $publisherCert = Get-Item -LiteralPath "Cert:\CurrentUser\My\$publisherThumbprint"
    $publisher = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($publisherCert)
    if ($publisher -isnot [Security.Cryptography.RSACng] -or $publisher.KeySize -ne 3072 -or $publisher.Key.ExportPolicy -ne [Security.Cryptography.CngExportPolicies]::None) { throw 'Expected a non-exportable CNG fixture key.' }

    # The keyless build has no production or test publisher embedded.
    $unconfigured = Join-Path $work 'unconfigured'
    dotnet publish independent-launcher/IndependentLauncher.vbproj -c Release -r $env:TARGET_RID --self-contained true -p:PublishSingleFile=true -p:PublishReadyToRun=false -o $unconfigured
    if ($LASTEXITCODE -ne 0) { throw 'Unconfigured launcher publish failed' }
    Invoke-Launcher (Join-Path $unconfigured 'DISM GUI Launcher.exe') @('--status') $false 'Publisher key is not configured'
    $keyFile = Join-Path $work 'fixture-public.spki'
    $keyReport = & ./independent-release/Export-IndependentPublisherKey.ps1 -CertificateThumbprint $publisherThumbprint -OutputFile $keyFile
    $keyDigest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($publisher.ExportSubjectPublicKeyInfo()))
    if ((Get-FileHash -LiteralPath $keyFile -Algorithm SHA256).Hash -cne $keyDigest -or $keyReport -cne "Publisher SPKI SHA256: $keyDigest") { throw 'Certificate-store public key export mismatch.' }
    $launcherBuild = Join-Path $work 'keyed-build'
    dotnet publish independent-launcher/IndependentLauncher.vbproj -c Release -r $env:TARGET_RID --self-contained true -p:PublishSingleFile=true -p:PublishReadyToRun=false "-p:IndependentPublisherKeyFile=$keyFile" -p:IndependentInitialRelease=1.2.2 -o $launcherBuild
    if ($LASTEXITCODE -ne 0) { throw 'Keyed test launcher publish failed' }
    $launcherDir = Join-Path $work 'private-launcher'
    New-PrivateDirectory $launcherDir
    $exe = Join-Path $launcherDir 'DISM GUI Launcher.exe'
    [IO.File]::Copy((Join-Path $launcherBuild 'DISM GUI Launcher.exe'),$exe,$false)
    $initial = Join-Path $work 'initial'
    $update = Join-Path $work 'update'
    $wrong = Join-Path $work 'wrong-publisher'
    $badHealth = Join-Path $work 'wrong-version'
    # The release packager, not the adversarial fixture helper, creates
    # the two valid packages. The test notice is not a redistribution grant.
    $materials = Join-Path $work 'verified-wimlib'
    & ./independent-release/Get-WimlibReleaseMaterials.ps1 -Architecture $env:TARGET_ARCH -OutputDirectory $materials -BinaryZip $WimlibBinaryZip
    $fixtureNotices = Join-Path $materials 'licenses'
    [IO.File]::WriteAllText((Join-Path $fixtureNotices 'CI-FIXTURE.txt'),'Test-only package. No release or redistribution authorization.')
    $initialReport = & ./independent-release/New-SignedIndependentRelease.ps1 -SourceDirectory $PreviousGui -LicenseDirectory $fixtureNotices -OutputDirectory $initial -Version '1.2.2' -Architecture $env:TARGET_ARCH -CertificateThumbprint $publisherThumbprint -WimlibBinaryZip $WimlibBinaryZip
    $updateReport = & ./independent-release/New-SignedIndependentRelease.ps1 -SourceDirectory $NewGui -LicenseDirectory $fixtureNotices -OutputDirectory $update -Version '1.2.3' -Architecture $env:TARGET_ARCH -CertificateThumbprint $publisherThumbprint -WimlibBinaryZip $WimlibBinaryZip
    if ($initialReport.Version -cne '1.2.2' -or $updateReport.Version -cne '1.2.3' -or $initialReport.PublisherKeySHA256 -cne $keyDigest -or $updateReport.PublisherKeySHA256 -cne $keyDigest) { throw 'Signed release packager identity mismatch.' }
    foreach ($folder in @($initial,$update)) {
        $manifest = [IO.File]::ReadAllBytes((Join-Path $folder 'release.json'))
        $signature = [IO.File]::ReadAllBytes((Join-Path $folder 'release.sig'))
        if (-not $publisher.VerifyData($manifest,$signature,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pss)) { throw 'Certificate-store package signature mismatch.' }
    }
    Write-Host 'PASS: real Windows certificate-store signing and public-key export with non-exportable fixture key; no trust-store change.'
    Import-Module ./independent-release/ReleasePackage.psm1 -Force
    $wrongVersionOutput = Join-Path $work 'refused-version-package'
    $blocked = $false
    try {
        New-IndependentSignedPackage -SourceDirectory $NewGui -LicenseDirectory $fixtureNotices -OutputDirectory $wrongVersionOutput -Version '1.2.4' -Architecture $env:TARGET_ARCH -SigningKey $publisher -WimlibBinaryZip $WimlibBinaryZip | Out-Null
    } catch { if ($_.Exception.Message -match 'file version does not match') { $blocked = $true } else { throw } }
    if (-not $blocked -or (Test-Path -LiteralPath $wrongVersionOutput)) { throw 'Packager did not reject an incorrect executable version.' }
    $archive = [IO.Compression.ZipFile]::OpenRead((Join-Path $update $updateReport.Asset))
    try {
        $entry = $archive.GetEntry('licenses/wimlib-1.14.5.tar.gz')
        if ($null -eq $entry) { throw 'Signed source archive missing.' }
        $sourceStream = $entry.Open()
        try {
            if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($sourceStream)) -cne '84221A3ABD5B91228F15F8E6065C335A336237B5738197B75BF419EEA561A194') { throw 'Signed source hash mismatch.' }
        } finally { $sourceStream.Dispose() }
        if (@($archive.Entries | Where-Object { $_.Name -like 'wimlib*-bin.zip' -or $_.Name -ieq 'wimlib-imagex.exe' }).Count -ne 0) { throw 'Unwanted upstream CLI or binary ZIP included.' }
    } finally { $archive.Dispose() }
    foreach ($fileName in @('wimlib-1.14.5.tar.gz','COPYING.LGPL.txt')) {
        $badNotices = Join-Path $work ('bad-notices-' + $fileName)
        New-Item -ItemType Directory -Path $badNotices | Out-Null
        Get-ChildItem -LiteralPath $fixtureNotices -File | Copy-Item -Destination $badNotices
        [IO.File]::AppendAllText((Join-Path $badNotices $fileName),'tampered')
        $refused = Join-Path $work ('refused-' + $fileName)
        $blocked = $false
        try {
            New-IndependentSignedPackage -SourceDirectory $NewGui -LicenseDirectory $badNotices -OutputDirectory $refused -Version '1.2.3' -Architecture $env:TARGET_ARCH -SigningKey $publisher -WimlibBinaryZip $WimlibBinaryZip | Out-Null
        } catch { if ($_.Exception.Message -match 'source SHA-256 mismatch|member mismatch') { $blocked = $true } else { throw } }
        if (-not $blocked -or (Test-Path -LiteralPath $refused)) { throw "Packager accepted altered upstream material: $fileName" }
    }
    $badGui = Join-Path $work 'bad-gui-dll'
    $badNative = Join-Path $badGui "native/$($env:TARGET_ARCH)"
    New-Item -ItemType Directory -Path $badNative -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $NewGui 'DISM GUI Independent.exe') -Destination $badGui
    Get-ChildItem -LiteralPath (Join-Path $NewGui "native/$($env:TARGET_ARCH)") -File | Copy-Item -Destination $badNative
    [IO.File]::AppendAllText((Join-Path $badNative 'libwim-15.dll'),'tampered')
    $refused = Join-Path $work 'refused-dll'
    $blocked = $false
    try {
        New-IndependentSignedPackage -SourceDirectory $badGui -LicenseDirectory $fixtureNotices -OutputDirectory $refused -Version '1.2.3' -Architecture $env:TARGET_ARCH -SigningKey $publisher -WimlibBinaryZip $WimlibBinaryZip | Out-Null
    } catch { if ($_.Exception.Message -match 'member mismatch') { $blocked = $true } else { throw } }
    if (-not $blocked -or (Test-Path -LiteralPath $refused)) { throw 'Packager accepted altered upstream DLL.' }
    Write-Host 'PASS: signed EXE/DLL/source and notices, refused altered source, notice, DLL and wrong version'
    New-SignedPackage $wrong $PreviousGui '1.2.2' $outsider
    New-SignedPackage $badHealth $NewGui '1.2.4' $publisher
    # Actual separate setup invocation, using the fixed OS per-user path.
    # This directory is disposable on hosted CI only; never delete an
    # existing user installation, even in a test.
    $setupTarget = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) "DISM GUI Independent-$($env:TARGET_ARCH)"
    if (Test-Path -LiteralPath $setupTarget) { throw 'Fixed setup fixture destination already exists.' }
    $setupOwned = $false
    $distributionExe = Join-Path $launcherBuild 'DISM GUI Launcher.exe'
    try {
        Invoke-Launcher $distributionExe @('--setup',$wrong) $false 'Publisher signature verification failed'
        if (Test-Path -LiteralPath $setupTarget) { throw 'Wrong publisher created setup directory.' }
        Invoke-Launcher $distributionExe @('--setup',$initial) $true '^SETUP\|1\.2\.2\|[0-9]+$'
        $setupOwned = $true
        $installedExe = Join-Path $setupTarget 'DISM GUI Launcher.exe'
        if ((Get-FileHash -LiteralPath $installedExe -Algorithm SHA256).Hash -cne (Get-FileHash -LiteralPath $distributionExe -Algorithm SHA256).Hash) { throw 'Setup copied different launcher bytes.' }
        Invoke-Launcher $installedExe @('--status') $true ('^CONFIRMED\|' + $env:TARGET_ARCH + '\|1\.2\.2$')
        Invoke-Launcher $distributionExe @('--setup',$initial) $false 'already exists'
        Invoke-Launcher $installedExe @('--update',$update) $true '^UPDATED\|1\.2\.3\|[0-9]+$'
        Invoke-Launcher $installedExe @('--status') $true ('^CONFIRMED\|' + $env:TARGET_ARCH + '\|1\.2\.3$')
        Write-Host 'PASS: fixed per-user setup, launcher byte identity, repeat-install rejection and authenticated upgrade'
    } finally {
        if ($setupOwned -and $env:GITHUB_ACTIONS -eq 'true' -and $env:RUNNER_ENVIRONMENT -eq 'github-hosted') {
            Remove-Item -LiteralPath $setupTarget -Recurse -Force
        }
    }
    Invoke-Launcher $exe @('--install',$wrong) $false 'Publisher signature verification failed'
    if (Test-Path -LiteralPath (Join-Path $launcherDir 'state')) { throw 'Wrong publisher created installation state.' }
    Invoke-Launcher $exe @('--install',$initial) $true '^INSTALLED\|1\.2\.2\|[0-9]+$'
    Invoke-Launcher $exe @('--status') $true ('^CONFIRMED\|' + $env:TARGET_ARCH + '\|1\.2\.2$')
    Invoke-Launcher $exe @('--install',$initial) $false 'already exists'
    Invoke-Launcher $exe @('--update',$update) $true '^UPDATED\|1\.2\.3\|[0-9]+$'
    Invoke-Launcher $exe @('--update',$badHealth) $false 'did not match the signed release identity'
    Invoke-Launcher $exe @('--status') $true ('^CONFIRMED\|' + $env:TARGET_ARCH + '\|1\.2\.3$')
    Invoke-Launcher $exe @('--health') $true '^HEALTHY\|1\.2\.3\|[0-9]+$'
    Invoke-Launcher $exe @('--check-online') $false 'Online update feed is not configured'
    Invoke-Launcher $exe @('--update-online') $false 'Online update feed is not configured'
    Invoke-Launcher $exe @('--update',$update) $false 'Replay, downgrade or same-version release rejected'
    Invoke-Launcher $exe @('--launch','arbitrary.exe') $false 'Unexpected launcher arguments'
    # Exercise the default no-argument path as well as explicit normal
    # launch and automatic-update fallback without a feed.
    foreach ($mode in @('--launch','--launch-auto','default')) {
        $parent = [Diagnostics.Process]::new()
        # Keep a genuinely empty argument array; PowerShell's assignment
        # from an empty pipeline would otherwise produce a null value.
        $launchArguments = @(if ($mode -cne 'default') { $mode })
        $parent.StartInfo = New-LaunchInfo $exe $launchArguments
        $started = $false
        $child = $null
        try {
            if (-not $parent.Start()) { throw 'Standalone GUI launcher did not start.' }
            $started = $true
            $stderr = $parent.StandardError.ReadToEndAsync()
            $ready = $parent.StandardOutput.ReadLineAsync()
            if (-not $ready.Wait(150000) -or $ready.Result -cnotmatch '^SESSION\|([0-9]+)\|([0-9]+)$') { throw 'Standalone GUI session did not become ready.' }
            $childId = [int]$Matches[1]
            $expectedExe = Join-Path $launcherDir "state/versions/$($env:TARGET_ARCH)/1.2.3/DISM GUI Independent.exe"
            $actual = Get-CimInstance -ClassName Win32_Process -Filter "ProcessId=$childId"
            if ($null -eq $actual -or $actual.ParentProcessId -ne $parent.Id -or $actual.ExecutablePath -ine $expectedExe) {
                # Compare normalized paths because Join-Path may preserve slashes.
                if ($null -eq $actual -or $actual.ParentProcessId -ne $parent.Id -or $actual.ExecutablePath -ine [IO.Path]::GetFullPath($expectedExe)) { throw 'Unexpected launched child identity.' }
            }
            $child = [Diagnostics.Process]::GetProcessById($childId)
            Invoke-Launcher $exe @('--status') $false 'Launcher blocked:'
            $child.Refresh()
            if (-not $child.CloseMainWindow() -or -not $child.WaitForExit(15000)) { throw 'Standalone GUI did not close gracefully.' }
            if (-not $parent.WaitForExit(15000) -or $parent.ExitCode -ne 0) { throw 'Standalone launcher did not finish cleanly.' }
            if (-not $stderr.Wait(10000)) { throw 'Standalone launcher error stream timeout.' }
            if ($mode -ceq '--launch-auto' -and $stderr.Result -notmatch 'Automatic update skipped: Online update feed is not configured') { throw 'Automatic startup did not report its unavailable feed.' }
            Write-Host "PASS: standalone authenticated GUI $mode ran with exclusive journal and graceful exit"
        } finally {
            if ($started -and -not $parent.HasExited) { $parent.Kill($true); $parent.WaitForExit() }
            if ($null -ne $child) { $child.Dispose() }
            $parent.Dispose()
        }
    }
    Invoke-Launcher $exe @('--status') $true ('^CONFIRMED\|' + $env:TARGET_ARCH + '\|1\.2\.3$')
    . (Join-Path $PSScriptRoot 'Run-HttpsLauncherSmoke.ps1')
    Invoke-HttpsLauncherSmoke -Work $work -KeyFile $keyFile -Initial $initial -Update $update -Wrong $wrong -BadHealth $badHealth

    # Deliberately separate, user-owned portable copy of the exact signed
    # release ZIP generated and authenticated above. No launcher or journal
    # is copied, and no update validation setting is changed.
    $portable = Join-Path $work 'portable-replacement'
    New-PrivateDirectory $portable
    [IO.Compression.ZipFile]::ExtractToDirectory((Join-Path $update $updateReport.Asset),$portable)
    $portableExe = Join-Path $portable 'DISM GUI Independent.exe'
    $portableNative = Join-Path $portable "native/$($env:TARGET_ARCH)"
    $originalDll = Join-Path $portableNative 'libwim-15.dll'
    $oldHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $originalDll).Hash
    $replacement = Join-Path $AlternateDllFolder 'libwim-15.dll'
    $replacementHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $replacement).Hash
    if ($oldHash -ceq $replacementHash) { throw 'Portable test needs genuinely different library bytes.' }
    $exeHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $portableExe).Hash
    # Only disposable portable test files are replaced. Use all matching
    # alternate upstream companion DLLs, not the upstream command-line tool.
    foreach ($entry in @(Get-ChildItem -LiteralPath $portableNative -File -Filter '*.dll')) { [IO.File]::Delete($entry.FullName) }
    foreach ($entry in @(Get-ChildItem -LiteralPath $AlternateDllFolder -File -Filter '*.dll')) {
        [IO.File]::Copy($entry.FullName,(Join-Path $portableNative $entry.Name),$false)
    }
    if ((Get-FileHash -Algorithm SHA256 -LiteralPath $originalDll).Hash -cne $replacementHash -or (Get-FileHash -Algorithm SHA256 -LiteralPath $portableExe).Hash -cne $exeHash -or (Test-Path -LiteralPath (Join-Path $portable 'state')) -or (Test-Path -LiteralPath (Join-Path $portable 'DISM GUI Launcher.exe'))) { throw 'Portable replacement layout or identity mismatch.' }

    # The very same alternate DLL must still be rejected in an authenticated
    # installed slot. Only mutate the disposable CI-owned installation.
    $installedDll = Join-Path $launcherDir "state/versions/$($env:TARGET_ARCH)/1.2.3/native/$($env:TARGET_ARCH)/libwim-15.dll"
    if ((Get-FileHash -Algorithm SHA256 -LiteralPath $installedDll).Hash -cne $oldHash) { throw 'Installed fixture library differs from signed portable original.' }
    $originalBytes = [IO.File]::ReadAllBytes($installedDll)
    try {
        [IO.File]::WriteAllBytes($installedDll,[IO.File]::ReadAllBytes($replacement))
        Invoke-Launcher $exe @('--health') $false 'Release payload (length|digest) mismatch'
    } finally {
        [IO.File]::WriteAllBytes($installedDll,$originalBytes)
    }
    if ((Get-FileHash -Algorithm SHA256 -LiteralPath $installedDll).Hash -cne $oldHash) { throw 'Signed test slot restoration failed.' }
    Invoke-Launcher $exe @('--health') $true '^HEALTHY\|1\.2\.3\|[0-9]+$'
    Write-Host 'PASS: authenticated installed slot rejects alternate DLL while separate portable copy permits replacement'
} finally {
    if ($null -ne $publisher) { $publisher.Dispose() }
    if ($null -ne $publisherCert) { $publisherCert.Dispose() }
    $outsider.Dispose()
    if ($publisherThumbprint -cmatch '\A[0-9A-F]{40}\z') {
        $certPath = "Cert:\CurrentUser\My\$publisherThumbprint"
        Remove-Item -LiteralPath $certPath -DeleteKey -Force
        if (Test-Path -LiteralPath $certPath) { throw 'Disposable publisher certificate cleanup failed.' }
        Write-Host 'PASS: disposable publisher certificate and its private key removed.'
    }
}
