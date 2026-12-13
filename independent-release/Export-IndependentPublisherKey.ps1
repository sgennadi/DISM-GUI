[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-fA-F]{40}\z')][string]$CertificateThumbprint,
    [Parameter(Mandatory)][string]$OutputFile
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows -or -not [IO.Path]::IsPathFullyQualified($OutputFile) -or $OutputFile.StartsWith('\\',[StringComparison]::Ordinal)) { throw 'Use Windows PowerShell 7+ and an absolute local output path.' }
$cert = Get-Item -LiteralPath "Cert:\CurrentUser\My\$CertificateThumbprint"
$key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPublicKey($cert)
if ($null -eq $key) { throw 'RSA publisher public key is unavailable.' }
try {
    if ($key.KeySize -lt 3072 -or $key.KeySize -gt 8192) { throw 'Publisher RSA key size outside policy.' }
    $bytes = $key.ExportSubjectPublicKeyInfo()
    $stream = [IO.FileStream]::new($OutputFile,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try { $stream.Write($bytes,0,$bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
    Write-Output ('Publisher SPKI SHA256: ' + [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)))
} finally { $key.Dispose(); $cert.Dispose() }
