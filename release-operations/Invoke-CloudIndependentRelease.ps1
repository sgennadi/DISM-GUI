#Requires -Version 7.0
[CmdletBinding(DefaultParameterSetName='Build')]
param(
    [Parameter(Mandatory,ParameterSetName='Test')][switch]$SelfTest,
    [Parameter(Mandatory,ParameterSetName='Build')][string]$Repository,
    [Parameter(Mandatory,ParameterSetName='Build')][ValidatePattern('\A[0-9a-f]{40}\z')][string]$Commit,
    [Parameter(Mandatory,ParameterSetName='Build')][string]$Version,
    [Parameter(Mandatory,ParameterSetName='Build')][string]$FeedBase,
    [Parameter(Mandatory,ParameterSetName='Build')][string]$ApplicationNoticesDirectory,
    [Parameter(Mandatory,ParameterSetName='Build')][string]$OutputDirectory,
    [Parameter(Mandatory,ParameterSetName='Build')][switch]$ManifestOnlyAccepted
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows -or $env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:GITHUB_REPOSITORY -cne 'sgennadi/DISM-GUI') { throw 'Use only an isolated GitHub-hosted Windows runner for the intended repository.' }

$test = $PSCmdlet.ParameterSetName -eq 'Test'
$subject = 'CN=DISM GUI Independent Manifest Publisher'
$storePath = 'Cert:\CurrentUser\My'
$privateFlags = [Security.Cryptography.X509Certificates.X509KeyStorageFlags]::UserKeySet -bor [Security.Cryptography.X509Certificates.X509KeyStorageFlags]::PersistKeySet
$pfx = $null
$password = $null
$persisted = $null
$thumb = $null
$stored = $false
$expectedPin = $null
$public = $null

function Assert-ManifestPublisher($Cert,[string]$Pin,[string]$Subject) {
    if ($Pin -cnotmatch '\A[0-9A-F]{64}\z' -or $Cert.Subject -cne $Subject -or -not $Cert.HasPrivateKey -or $Cert.NotBefore -gt [DateTime]::Now -or $Cert.NotAfter -le [DateTime]::Now) { throw 'Invalid manifest signer identity or validity.' }
    $privateKey = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($Cert)
    $publicKey = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPublicKey($Cert)
    try {
        if ($null -eq $privateKey -or $null -eq $publicKey -or $privateKey.KeySize -ne 3072 -or $publicKey.KeySize -ne 3072) { throw 'Expected RSA-3072 manifest signer.' }
        $spki = $publicKey.ExportSubjectPublicKeyInfo()
        $actualPin = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($spki))
        if ($actualPin -cne $Pin) { throw 'Manifest publisher SPKI does not match the independent configured fingerprint.' }
        $hash = [Security.Cryptography.HashAlgorithmName]::SHA256
        $padding = [Security.Cryptography.RSASignaturePadding]::Pss
        $challenge = [Security.Cryptography.RandomNumberGenerator]::GetBytes(64)
        if (-not $publicKey.VerifyData($challenge,$privateKey.SignData($challenge,$hash,$padding),$hash,$padding)) { throw 'Manifest RSA-PSS verification failed.' }
        [pscustomobject]@{Thumbprint=$Cert.Thumbprint;Pin=$actualPin}
    } finally {
        if ($null -ne $privateKey) { $privateKey.Dispose() }
        if ($null -ne $publicKey) { $publicKey.Dispose() }
    }
}

try {
    if ($test) {
        $subject = 'CN=DISM GUI CI cloud manifest ' + [guid]::NewGuid().ToString('N')
        $key = [Security.Cryptography.RSA]::Create(3072)
        $fixture = $null
        try {
            $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new($subject,$key,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1)
            $fixture = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-5),[DateTimeOffset]::UtcNow.AddDays(1))
            $password = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
            $pfx = $fixture.Export([Security.Cryptography.X509Certificates.X509ContentType]::Pkcs12,$password)
            $expectedPin = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($key.ExportSubjectPublicKeyInfo()))
        } finally { if ($null -ne $fixture) { $fixture.Dispose() }; $key.Dispose() }
    } else {
        if (-not $ManifestOnlyAccepted -or $env:GITHUB_EVENT_NAME -ne 'workflow_dispatch' -or $env:GITHUB_REF -cne 'refs/heads/release/independent-5.0.0-preparation') { throw 'Cloud signing requires explicit manual release dispatch on the protected preparation branch.' }
        if ([string]::IsNullOrWhiteSpace($env:INDEPENDENT_MANIFEST_PFX) -or [string]::IsNullOrWhiteSpace($env:INDEPENDENT_MANIFEST_PASSWORD) -or $env:INDEPENDENT_MANIFEST_SPKI_SHA256 -cnotmatch '\A[0-9A-F]{64}\z') { throw 'Required protected environment configuration is absent.' }
        if ($env:INDEPENDENT_MANIFEST_PFX.Length -gt 65536 -or $env:INDEPENDENT_MANIFEST_PASSWORD.Length -gt 256) { throw 'Manifest credential length outside limit.' }
        $pfx = [Convert]::FromBase64String($env:INDEPENDENT_MANIFEST_PFX)
        $password = $env:INDEPENDENT_MANIFEST_PASSWORD
        $expectedPin = $env:INDEPENDENT_MANIFEST_SPKI_SHA256
        # Do not pass secret environment variables to the build subprocesses.
        Remove-Item Env:\INDEPENDENT_MANIFEST_PFX,Env:\INDEPENDENT_MANIFEST_PASSWORD -ErrorAction SilentlyContinue
    }

    # Authenticate the PFX without persisting anything before accepting the key.
    $probe = [Security.Cryptography.X509Certificates.X509Certificate2]::new($pfx,$password,[Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet)
    try {
        $identity = Assert-ManifestPublisher $probe $expectedPin $subject
        if ($test) {
            $rejected = $false
            try { $null = Assert-ManifestPublisher $probe ('0' * 64) $subject } catch { if ($_.Exception.Message -like '*SPKI does not match*') { $rejected = $true } else { throw } }
            if (-not $rejected) { throw 'Wrong pin was accepted.' }
        }
    } finally { $probe.Dispose() }
    $thumb = $identity.Thumbprint
    $path = Join-Path $storePath $thumb
    if (Test-Path -LiteralPath $path) { throw 'Existing certificate would be overwritten; refusing.' }

    # Import into this disposable runner's personal store without Exportable.
    $persisted = [Security.Cryptography.X509Certificates.X509Certificate2]::new($pfx,$password,$privateFlags)
    [Array]::Clear($pfx,0,$pfx.Length)
    $pfx = $null
    $password = $null
    $verified = Assert-ManifestPublisher $persisted $expectedPin $subject
    if ($verified.Thumbprint -cne $thumb) { throw 'Persisted certificate identity mismatch.' }
    $store = [Security.Cryptography.X509Certificates.X509Store]::new([Security.Cryptography.X509Certificates.StoreName]::My,[Security.Cryptography.X509Certificates.StoreLocation]::CurrentUser)
    try {
        $store.Open([Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite)
        $store.Add($persisted)
        $stored = $true
    } finally { $store.Dispose() }
    $lookup = Get-Item -LiteralPath $path
    try { $null = Assert-ManifestPublisher $lookup $expectedPin $subject } finally { $lookup.Dispose() }

    if ($test) {
        if (Test-Path Env:\INDEPENDENT_MANIFEST_PFX) { throw 'Unexpected production secret in test environment.' }
        Write-Host 'PASS: disposable encrypted PFX, RSA-PSS, exact public pin, wrong-pin rejection and personal-store signing.'
    } else {
        $head = (& git -C $Repository rev-parse HEAD).Trim()
        if ($LASTEXITCODE -ne 0 -or $head -cne $Commit) { throw 'Candidate checkout does not match the selected commit.' }
        & (Join-Path $Repository 'independent-release/Get-IndependentReleaseReadiness.ps1') -Commit $Commit -RequireAutomatedTests | Out-Host
        # The exact tested release tool builds and independently verifies the bundle.
        # No Authenticode is claimed; no GitHub release/Pages publication from this process.
        & (Join-Path $Repository 'independent-release/New-IndependentReleaseBundle.ps1') -Repository $Repository -Commit $Commit -Version $Version -FeedBase $FeedBase -CertificateThumbprint $thumb -ApplicationNoticesDirectory $ApplicationNoticesDirectory -OutputDirectory $OutputDirectory
    }
} finally {
    Remove-Item Env:\INDEPENDENT_MANIFEST_PFX,Env:\INDEPENDENT_MANIFEST_PASSWORD -ErrorAction SilentlyContinue
    if ($null -ne $pfx) { [Array]::Clear($pfx,0,$pfx.Length) }
    $password = $null
    if ($null -ne $persisted) { $persisted.Dispose() }
    if ($stored -and $thumb -cmatch '\A[0-9A-F]{40}\z') {
        $path = Join-Path $storePath $thumb
        Remove-Item -LiteralPath $path -DeleteKey -Force
        if (Test-Path -LiteralPath $path) { throw 'Disposable imported certificate was not removed.' }
        Write-Host 'PASS: imported personal-store certificate removed.'
    }
}
