[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SourceDirectory,
    [Parameter(Mandatory)][string]$LicenseDirectory,
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string]$WimlibBinaryZip,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][ValidateSet('x86','x64','arm64')][string]$Architecture,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-fA-F]{40}\z')][string]$CertificateThumbprint
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Use PowerShell 7+ on Windows.' }
Import-Module (Join-Path $PSScriptRoot 'ReleasePackage.psm1') -Force
# Select a pre-provisioned signing certificate. No private-key material is
# read from the repository, accepted as an argument, exported or printed.
$cert = Get-Item -LiteralPath "Cert:\CurrentUser\My\$CertificateThumbprint"
if (-not $cert.HasPrivateKey -or $cert.NotBefore -gt [DateTime]::Now -or $cert.NotAfter -lt [DateTime]::Now) { throw 'Signing certificate is unavailable or outside its validity period.' }
$key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
if ($null -eq $key) { throw 'An RSA private signing key is required.' }
try {
    New-IndependentSignedPackage -SourceDirectory $SourceDirectory -LicenseDirectory $LicenseDirectory -OutputDirectory $OutputDirectory -Version $Version -Architecture $Architecture -SigningKey $key -WimlibBinaryZip $WimlibBinaryZip
} finally {
    $key.Dispose()
    $cert.Dispose()
}
