#Requires -Version 7.0
[CmdletBinding(DefaultParameterSetName='Inspect', SupportsShouldProcess)]
param(
    [Parameter(Mandatory,ParameterSetName='Create')][switch]$Create,
    [Parameter(Mandatory,ParameterSetName='Create')][switch]$DedicatedSigningHost,
    [Parameter(Mandatory,ParameterSetName='Inspect')]
    [ValidatePattern('\A[0-9a-fA-F]{40}\z')][string]$CertificateThumbprint,
    [Parameter(Mandatory,ParameterSetName='Create')]
    [Parameter(Mandatory,ParameterSetName='Inspect')][string]$PublicDirectory,
    [Parameter(Mandatory,ParameterSetName='Test')][switch]$SelfTest
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Windows with PowerShell 7+ is required.' }

$subject = 'CN=DISM GUI Independent Manifest Publisher'
$store = 'Cert:\CurrentUser\My'
$test = $PSCmdlet.ParameterSetName -eq 'Test'
if (-not $test -and $env:GITHUB_ACTIONS -eq 'true') {
    throw 'Do not provision the production publisher on a GitHub Actions runner.'
}
if ($test -and $env:GITHUB_ACTIONS -ne 'true') {
    throw 'The disposable test mode is confined to CI.'
}

function Get-PlainNewDirectory([string]$Path) {
    if (-not [IO.Path]::IsPathFullyQualified($Path) -or $Path.StartsWith('\\',[StringComparison]::Ordinal)) { throw 'Use a new absolute local directory.' }
    $full = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Path))
    $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($full))
    if ($drive.DriveType -ne [IO.DriveType]::Fixed -or $drive.DriveFormat -ine 'NTFS' -or (Test-Path -LiteralPath $full)) { throw 'Public output must be a nonexistent directory on local fixed NTFS storage.' }
    $parent = [IO.DirectoryInfo]::new([IO.Path]::GetDirectoryName($full))
    while ($null -ne $parent) {
        if (-not $parent.Exists -or ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Invalid public-output ancestor.' }
        $parent = $parent.Parent
    }
    $full
}

function Write-NewFile([string]$Path,[byte[]]$Bytes) {
    $stream = [IO.FileStream]::new($Path,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try { $stream.Write($Bytes,0,$Bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
}

function Assert-PublisherCertificate($Cert,[string]$ExpectedSubject) {
    if ($Cert.Subject -cne $ExpectedSubject -or -not $Cert.HasPrivateKey -or $Cert.NotBefore -gt [DateTime]::Now -or $Cert.NotAfter -le [DateTime]::Now) { throw 'Wrong publisher subject, missing private key or invalid certificate dates.' }
    $key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($Cert)
    $pub = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPublicKey($Cert)
    try {
        if ($null -eq $key -or $null -eq $pub -or $key.KeySize -ne 3072 -or $pub.KeySize -ne 3072 -or $key -isnot [Security.Cryptography.RSACng]) { throw 'Expected RSA-3072 Windows CNG publisher.' }
        if ($key.Key.Provider.Provider -cne 'Microsoft Software Key Storage Provider' -or $key.Key.ExportPolicy -ne [Security.Cryptography.CngExportPolicies]::None -or $key.Key.IsMachineKey) { throw 'Expected a non-exportable current-user CNG key.' }
        $challenge = [Security.Cryptography.RandomNumberGenerator]::GetBytes(64)
        $hash = [Security.Cryptography.HashAlgorithmName]::SHA256
        $padding = [Security.Cryptography.RSASignaturePadding]::Pss
        $signature = $key.SignData($challenge,$hash,$padding)
        if (-not $pub.VerifyData($challenge,$signature,$hash,$padding)) { throw 'RSA-PSS signing/verification failed.' }
        [pscustomobject]@{
            Spki = $pub.ExportSubjectPublicKeyInfo()
            Certificate = $Cert.RawData
        }
    } finally {
        if ($null -ne $key) { $key.Dispose() }
        if ($null -ne $pub) { $pub.Dispose() }
    }
}

$createdThumbprint = $null
$cert = $null
$output = $null
try {
    if ($test) {
        $subject = "CN=DISM GUI CI manifest " + [guid]::NewGuid().ToString('N')
        $PublicDirectory = Join-Path $env:RUNNER_TEMP ('manifest-publisher-test-' + [guid]::NewGuid().ToString('N'))
    }
    $output = Get-PlainNewDirectory $PublicDirectory
    if ($Create -or $test) {
        if (-not $test) {
            if (-not $DedicatedSigningHost) { throw 'Use only a permanent protected signing host, not a disposable runner.' }
            if (@(Get-ChildItem -LiteralPath $store | Where-Object { $_.Subject -ceq $subject }).Count -ne 0) {
                throw 'Publisher already exists. Inspect and use its existing thumbprint; do not rotate the pinned key.'
            }
        }
        if (-not $PSCmdlet.ShouldProcess($subject,'Create a non-exportable current-user manifest signing key')) { return }
        $expiry = if ($test) { [DateTime]::Now.AddDays(1) } else { [DateTime]::Now.AddYears(5) }
        $cert = New-SelfSignedCertificate -Type Custom -Subject $subject -CertStoreLocation $store -KeyAlgorithm RSA -KeyLength 3072 -KeyUsage DigitalSignature -KeyExportPolicy NonExportable -Provider 'Microsoft Software Key Storage Provider' -HashAlgorithm SHA256 -NotAfter $expiry
        $createdThumbprint = $cert.Thumbprint
        if (-not $test) { Write-Host "Persistent manifest certificate thumbprint: $createdThumbprint" }
    } else {
        $cert = Get-Item -LiteralPath (Join-Path $store $CertificateThumbprint)
    }
    $result = Assert-PublisherCertificate $cert $subject
    if (-not $PSCmdlet.ShouldProcess($output,'Write new public-only certificate and SPKI')) { return }
    # The output contains public data only; keep the independent reference copy protected.
    New-Item -ItemType Directory -Path $output -ErrorAction Stop | Out-Null
    Write-NewFile (Join-Path $output 'publisher.cer') $result.Certificate
    Write-NewFile (Join-Path $output 'publisher.spki') $result.Spki
    $fingerprint = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($result.Spki))
    $publicCert = [Security.Cryptography.X509Certificates.X509Certificate2]::new([IO.File]::ReadAllBytes((Join-Path $output 'publisher.cer')))
    try {
        if ($publicCert.HasPrivateKey -or $publicCert.Thumbprint -cne $cert.Thumbprint) { throw 'Exported certificate identity mismatch.' }
        $publicKey = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPublicKey($publicCert)
        try {
            if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($publicKey.ExportSubjectPublicKeyInfo())) -cne $fingerprint -or (Get-FileHash -LiteralPath (Join-Path $output 'publisher.spki') -Algorithm SHA256).Hash -cne $fingerprint) { throw 'Exported SPKI mismatch.' }
        } finally { $publicKey.Dispose() }
    } finally { $publicCert.Dispose() }
    if ($test) { Write-Host 'PASS: non-exportable CNG RSA-3072, RSA-PSS signature, public-only certificate, exact SPKI SHA-256.' }
    else {
        [pscustomobject]@{
            CertificateThumbprint=$cert.Thumbprint
            PublisherSpkiSHA256=$fingerprint
            ValidUntil=$cert.NotAfter.ToString('o')
            PublicDirectory=$output
            PrivateKeyExported=$false
            AuthenticodeTrustEstablished=$false
            ReleasePublished=$false
        }
    }
} finally {
    if ($null -ne $cert) { $cert.Dispose() }
    if ($test -and $createdThumbprint -cmatch '\A[0-9A-F]{40}\z') {
        Remove-Item -LiteralPath (Join-Path $store $createdThumbprint) -DeleteKey -Force
        if (Test-Path -LiteralPath (Join-Path $store $createdThumbprint)) { throw 'Disposable signing certificate remained.' }
        if ($null -ne $output -and (Test-Path -LiteralPath $output)) {
            foreach ($leaf in @('publisher.cer','publisher.spki')) {
                $file = Join-Path $output $leaf
                if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file -Force }
            }
            [IO.Directory]::Delete($output,$false)
        }
    }
}
