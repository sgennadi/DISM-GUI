[CmdletBinding()]
param([Parameter(Mandatory)][string]$ReportDirectory)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (-not $IsWindows -or $env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'Use a disposable GitHub-hosted Windows VM.' }
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
try {
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Authenticode fixture requires an already elevated disposable runner.' }
} finally { $identity.Dispose() }
# Reuse the bounded certificate-store utility tested by the HTTPS fixture.
. (Join-Path $PSScriptRoot 'Run-HttpsLauncherSmoke.ps1')
. (Join-Path $PSScriptRoot 'Run-TimestampBundleSmoke.ps1')
$report = [IO.Path]::GetFullPath($ReportDirectory)
New-Item -ItemType Directory -Path $report | Out-Null
$work = Join-Path $env:RUNNER_TEMP ('release-bundle-smoke-' + [guid]::NewGuid().ToString('N'))
function New-PrivateDirectory([string]$Path) {
    $security = [Security.AccessControl.DirectorySecurity]::new()
    $security.SetAccessRuleProtection($true,$false)
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        foreach ($sid in @($identity.User,[Security.Principal.SecurityIdentifier]::new('S-1-5-18'),[Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))) {
            $rule = [Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow')
            $security.AddAccessRule($rule)
        }
        [IO.FileSystemAclExtensions]::CreateDirectory($security,$Path) | Out-Null
    } finally { $identity.Dispose() }
}
function Invoke-Launcher([string]$Exe,[string[]]$Arguments,[string]$Expected) {
    $info = [Diagnostics.ProcessStartInfo]::new($Exe)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    foreach ($arg in $Arguments) { $info.ArgumentList.Add($arg) }
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $info
    $started = $false
    try {
        if (-not $process.Start()) { throw 'Bundle launcher did not start.' }
        $started = $true
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(180000)) { throw 'Bundle launcher timed out.' }
        if (-not $stdout.Wait(10000) -or -not $stderr.Wait(10000)) { throw 'Bundle launcher stream timeout.' }
        if ($process.ExitCode -ne 0 -or $stdout.Result.Trim() -cnotmatch $Expected) { throw "Unexpected bundle launcher result: $($process.ExitCode); $($stdout.Result); $($stderr.Result)" }
        Write-Host "PASS: $($stdout.Result.Trim())"
    } finally {
        if ($started -and -not $process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
    }
}
New-PrivateDirectory $work
$thumb = $null
$rootThumb = $null
$rootTrustAttempted = $false
$codeThumb = $null
$state = [ordered]@{commit=$env:GITHUB_SHA;result='FAIL';releaseAuthorized=$false;packages=@();timestampedPackages=@();timestampedCodeSigner=$null;timestampedTimestampSigner=$null;timestampedManifestPublisher=$null;timestampedFilesVerified=0;timestampedSignaturesVerified=0;filesVerified=0;signaturesVerified=0;wrongPublisherRejected=$false;changedLauncherRejected=$false;extraFileRejected=$false;actualInstall=$false;fixtureKeyDeleted=$false;authenticodeVerified=0;timestampRequiredRejected=$false;wrongAuthenticodePublisherRejected=$false;authenticodeFixtureRemoved=$false;timestampedAuthenticodeVerified=0;timestampRequests=0;timestampedActualInstall=$false;timestampFixtureTrustRemoved=$false;timestampFixtureKeysRemoved=$false;timestampHttpRejected=$false;timestampUntrustedTlsRejected=$false;timestampReplayRejected=$false;timestampTamperedTokenRejected=$false;timestampRedirectRejected=$false;timestampOversizedRejected=$false;timestampRejectedFilesUnchanged=$false;error=$null}
try {
    $created = New-SelfSignedCertificate -Type Custom -Subject ('CN=DISM GUI CI bundle ' + [guid]::NewGuid().ToString('N')) -CertStoreLocation 'Cert:\CurrentUser\My' -KeyAlgorithm RSA -KeyLength 3072 -KeyUsage DigitalSignature -KeyExportPolicy NonExportable -Provider 'Microsoft Software Key Storage Provider' -HashAlgorithm SHA256 -NotAfter ([DateTime]::Now.AddDays(1))
    $thumb = [string]$created.Thumbprint
    if ($created -is [IDisposable]) { $created.Dispose() }
    if ($thumb -cnotmatch '\A[0-9A-F]{40}\z') { throw 'Unexpected fixture certificate identity.' }
    $cert = Get-Item -LiteralPath "Cert:\CurrentUser\My\$thumb"
    $trusted = Join-Path $work 'trusted-fixture.cer'
    try { [IO.File]::WriteAllBytes($trusted,$cert.RawData) } finally { $cert.Dispose() }
    # A private test CA and code-signing leaf are scoped to this disposable VM.
    # The release manifest key remains distinct. No certificate is exported
    # with a private key, and no signed fixture is published.
    $rootCert = New-SelfSignedCertificate -Type Custom -Subject ('CN=DISM GUI CI Authenticode root ' + [guid]::NewGuid().ToString('N')) -CertStoreLocation 'Cert:\CurrentUser\My' -KeyAlgorithm RSA -KeyLength 3072 -KeyUsage CertSign,CRLSign -KeyExportPolicy NonExportable -Provider 'Microsoft Software Key Storage Provider' -HashAlgorithm SHA256 -TextExtension @('2.5.29.19={critical}{text}ca=1&pathlength=0') -NotAfter ([DateTime]::Now.AddDays(2))
    $rootThumb = [string]$rootCert.Thumbprint
    try {
        $codeCert = New-SelfSignedCertificate -Type CodeSigningCert -Subject ('CN=DISM GUI CI Authenticode ' + [guid]::NewGuid().ToString('N')) -Signer $rootCert -CertStoreLocation 'Cert:\CurrentUser\My' -KeyAlgorithm RSA -KeyLength 3072 -KeyExportPolicy NonExportable -Provider 'Microsoft Software Key Storage Provider' -HashAlgorithm SHA256 -NotAfter ([DateTime]::Now.AddDays(1))
        try { $codeThumb = [string]$codeCert.Thumbprint } finally { $codeCert.Dispose() }
        if ($rootThumb -cnotmatch '\A[0-9A-F]{40}\z' -or $codeThumb -cnotmatch '\A[0-9A-F]{40}\z') { throw 'Unexpected Authenticode test identity.' }
        $rootFile = Join-Path $work 'authenticode-fixture-root.cer'
        [IO.File]::WriteAllBytes($rootFile,$rootCert.RawData)
        if ((Get-CiRootCount $rootThumb) -ne 0) { throw 'Unexpected existing fixture trust root.' }
        $rootTrustAttempted = $true
        Invoke-CiCertificateTool @('-f','-addstore','Root',$rootFile)
        if ((Get-CiRootCount $rootThumb) -ne 1) { throw 'Fixture CA missing from machine trust store.' }
    } finally { $rootCert.Dispose() }
    $sdkBin = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10/bin'
    $signTool = @(Get-ChildItem -LiteralPath $sdkBin -Directory | Where-Object { $_.Name -match '^10\.0\.[0-9]+\.[0-9]+$' } | Sort-Object { [version]$_.Name } -Descending | ForEach-Object { Join-Path $_.FullName 'x64/signtool.exe' } | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf }) | Select-Object -First 1
    if ([string]::IsNullOrWhiteSpace($signTool)) { throw 'Windows SDK SignTool not installed.' }
    $notice = Join-Path $work 'notices'
    New-Item -ItemType Directory -Path $notice | Out-Null
    [IO.File]::WriteAllText((Join-Path $notice 'CI-FIXTURE-APPLICATION.txt'),'Test inputs only. No production release or redistribution authorization.')
    $bundle = Join-Path $work 'bundle'
    $result = & ./independent-release/New-IndependentReleaseBundle.ps1 -Repository $env:GITHUB_WORKSPACE -Commit $env:GITHUB_SHA -Version '1.2.3' -FeedBase 'https://example.invalid/independent/' -CertificateThumbprint $thumb -ApplicationNoticesDirectory $notice -OutputDirectory $bundle -AuthenticodeCertificateThumbprint $codeThumb -AuthenticodeSignToolPath $signTool -AllowUntimestampedAuthenticodeCandidate
    $verified = & ./independent-release/Confirm-IndependentReleaseBundle.ps1 -BundleDirectory $bundle -TrustedPublisherCertificate $trusted -ExpectedAuthenticodeThumbprint $codeThumb
    if ($result.Commit -cne $env:GITHUB_SHA -or $result.Version -cne '1.2.3' -or $verified.FilesVerified -ne 15 -or $verified.SignaturesVerified -ne 4 -or $verified.PublisherSHA256 -cne $result.PublisherSHA256 -or $verified.ReleaseAuthorized) { throw 'Full bundle verification identity mismatch.' }
    if ($result.AuthenticodeMode -cne 'internal-untimestamped' -or $result.AuthenticodeVerified -ne 6 -or $verified.AuthenticodeVerified -ne 6) { throw 'Six actual Authenticode signatures were not verified.' }
    $state.authenticodeVerified = $verified.AuthenticodeVerified
    try { & ./independent-release/Confirm-IndependentReleaseBundle.ps1 -BundleDirectory $bundle -TrustedPublisherCertificate $trusted -ExpectedAuthenticodeThumbprint $codeThumb -RequireTimestampedAuthenticode | Out-Null }
    catch { if ($_.Exception.Message -match 'Timestamped Authenticode bundle required') { $state.timestampRequiredRejected = $true } else { throw } }
    if (-not $state.timestampRequiredRejected) { throw 'Untimestamped fixture accepted as timestamped.' }
    try { & ./independent-release/Confirm-IndependentReleaseBundle.ps1 -BundleDirectory $bundle -TrustedPublisherCertificate $trusted -ExpectedAuthenticodeThumbprint $thumb | Out-Null }
    catch { if ($_.Exception.Message -match 'Expected Authenticode publisher not established') { $state.wrongAuthenticodePublisherRejected = $true } else { throw } }
    if (-not $state.wrongAuthenticodePublisherRejected) { throw 'Wrong Authenticode publisher accepted.' }
    $state.filesVerified = $verified.FilesVerified
    $state.signaturesVerified = $verified.SignaturesVerified
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    foreach ($arch in @('x86','x64','arm64')) {
        $zip = Join-Path $bundle "feed/$arch/DISM-GUI-Independent-1.2.3-win-$arch.zip"
        $archive = [IO.Compression.ZipFile]::OpenRead($zip)
        try {
            if ($null -eq $archive.GetEntry('licenses/CI-FIXTURE-APPLICATION.txt') -or $null -eq $archive.GetEntry('licenses/wimlib-1.14.5.tar.gz') -or $null -eq $archive.GetEntry("native/$arch/libwim-15.dll") -or @($archive.Entries | Where-Object { $_.Name -ieq 'wimlib-imagex.exe' -or $_.Name -like '*.zip' }).Count -ne 0) { throw "Unexpected signed bundle package layout: $arch" }
        } finally { $archive.Dispose() }
        $state.packages += [ordered]@{architecture=$arch;archiveSha256=(Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash;launcherSha256=(Get-FileHash -LiteralPath (Join-Path $bundle "launchers/$arch/DISM GUI Launcher.exe") -Algorithm SHA256).Hash}
    }
    $outsider = [Security.Cryptography.RSA]::Create(3072)
    try {
        $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=bundle negative test',$outsider,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1)
        $wrong = $request.CreateSelfSigned([DateTimeOffset]::Now.AddMinutes(-5),[DateTimeOffset]::Now.AddHours(1))
        $wrongPath = Join-Path $work 'wrong.cer'
        try { [IO.File]::WriteAllBytes($wrongPath,$wrong.RawData) } finally { $wrong.Dispose() }
        try { & ./independent-release/Confirm-IndependentReleaseBundle.ps1 -BundleDirectory $bundle -TrustedPublisherCertificate $wrongPath | Out-Null }
        catch { if ($_.Exception.Message -match 'signature verification failed') { $state.wrongPublisherRejected = $true } else { throw } }
        if (-not $state.wrongPublisherRejected) { throw 'Wrong bundle publisher accepted.' }
    } finally { $outsider.Dispose() }
    $exe = Join-Path $bundle 'launchers/x64/DISM GUI Launcher.exe'
    $length = (Get-Item -LiteralPath $exe).Length
    $before = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash
    try {
        $file = [IO.FileStream]::new($exe,[IO.FileMode]::Append,[IO.FileAccess]::Write,[IO.FileShare]::None)
        try { $file.WriteByte(42) } finally { $file.Dispose() }
        try { & ./independent-release/Confirm-IndependentReleaseBundle.ps1 -BundleDirectory $bundle -TrustedPublisherCertificate $trusted | Out-Null }
        catch { if ($_.Exception.Message -match 'length or digest mismatch') { $state.changedLauncherRejected = $true } else { throw } }
        if (-not $state.changedLauncherRejected) { throw 'Changed bundle launcher accepted.' }
    } finally {
        $file = [IO.FileStream]::new($exe,[IO.FileMode]::Open,[IO.FileAccess]::Write,[IO.FileShare]::None)
        try { $file.SetLength($length) } finally { $file.Dispose() }
    }
    if ((Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash -cne $before) { throw 'Launcher fixture restoration failed.' }
    $extra = Join-Path $bundle 'unexpected.txt'
    try {
        [IO.File]::WriteAllText($extra,'unexpected')
        try { & ./independent-release/Confirm-IndependentReleaseBundle.ps1 -BundleDirectory $bundle -TrustedPublisherCertificate $trusted | Out-Null }
        catch { if ($_.Exception.Message -match 'Unexpected bundle file') { $state.extraFileRejected = $true } else { throw } }
        if (-not $state.extraFileRejected) { throw 'Unlisted bundle file accepted.' }
    } finally { [IO.File]::Delete($extra) }
    & ./independent-release/Confirm-IndependentReleaseBundle.ps1 -BundleDirectory $bundle -TrustedPublisherCertificate $trusted | Out-Host
    $install = Join-Path $work 'private-install'
    New-PrivateDirectory $install
    $testExe = Join-Path $install 'DISM GUI Launcher.exe'
    [IO.File]::Copy($exe,$testExe,$false)
    Invoke-Launcher $testExe @('--install',(Join-Path $bundle 'feed/x64')) '^INSTALLED\|1\.2\.3\|[0-9]+$'
    Invoke-Launcher $testExe @('--status') '^CONFIRMED\|x64\|1\.2\.3$'
    Invoke-Launcher $testExe @('--health') '^HEALTHY\|1\.2\.3\|[0-9]+$'
    $state.actualInstall = $true
    Invoke-CiTimestampBundleSmoke -Work $work -PublisherThumbprint $thumb -CodeThumbprint $codeThumb -TrustedPublisher $trusted -SignTool $signTool -Notice $notice -UntimestampedLauncher $exe -State $state
    if (-not $state.timestampFixtureTrustRemoved -or -not $state.timestampFixtureKeysRemoved) { throw 'Timestamp fixture cleanup not confirmed.' }
    $state.result = 'PASS'
    Write-Host 'PASS: exact-commit three-architecture bundle, six Authenticode signatures, public trust, tamper refusal and real x64 installation.'
} catch {
    $state.error = $_.Exception.Message
    throw
} finally {
    try {
        try {
            try {
                if ($rootTrustAttempted -and $rootThumb -cmatch '\A[0-9A-F]{40}\z') {
                    Remove-CiTlsRoot $rootThumb
                }
            } finally {
                try {
                    if ($codeThumb -cmatch '\A[0-9A-F]{40}\z' -and (Test-Path -LiteralPath "Cert:\CurrentUser\My\$codeThumb")) { Remove-Item -LiteralPath "Cert:\CurrentUser\My\$codeThumb" -DeleteKey -Force }
                } finally {
                    if ($rootThumb -cmatch '\A[0-9A-F]{40}\z' -and (Test-Path -LiteralPath "Cert:\CurrentUser\My\$rootThumb")) { Remove-Item -LiteralPath "Cert:\CurrentUser\My\$rootThumb" -DeleteKey -Force }
                }
            }
            if ($null -ne $codeThumb -and $null -ne $rootThumb) {
                $state.authenticodeFixtureRemoved = -not (((Get-CiRootCount $rootThumb) -ne 0) -or (Test-Path -LiteralPath "Cert:\CurrentUser\My\$rootThumb") -or (Test-Path -LiteralPath "Cert:\CurrentUser\My\$codeThumb"))
                if (-not $state.authenticodeFixtureRemoved) { throw 'Authenticode fixture trust/key cleanup failed.' }
            }
        } finally {
            if ($thumb -cmatch '\A[0-9A-F]{40}\z') {
                $certPath = "Cert:\CurrentUser\My\$thumb"
                Remove-Item -LiteralPath $certPath -DeleteKey -Force
                $state.fixtureKeyDeleted = -not (Test-Path -LiteralPath $certPath)
                if (-not $state.fixtureKeyDeleted) { throw 'Fixture certificate/key cleanup failed.' }
            }
        }
    } catch {
        $state.result = 'FAIL'
        $state.error = $_.Exception.Message
        throw
    } finally {
        $state | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $report 'bundle-review.json') -Encoding utf8
    }
}
