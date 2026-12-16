[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BundleDirectory,
    [Parameter(Mandatory)][string]$TrustedPublisherCertificate
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Use PowerShell 7+ on Windows.' }
function LocalPath([string]$Path) {
    if (-not [IO.Path]::IsPathFullyQualified($Path) -or $Path.StartsWith('\\',[StringComparison]::Ordinal)) { throw 'Use absolute local bundle paths.' }
    [IO.Path]::GetFullPath($Path)
}
function Read-BoundedFile([string]$Path,[int]$Maximum) {
    $file = [IO.FileInfo]::new($Path)
    if (-not $file.Exists -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $file.Length -lt 1 -or $file.Length -gt $Maximum) { throw "Invalid bundle metadata file: $($file.Name)" }
    $stream = [IO.FileStream]::new($file.FullName,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    try {
        if ($stream.Length -lt 1 -or $stream.Length -gt $Maximum) { throw 'Bundle metadata length changed.' }
        $bytes = [byte[]]::new([int]$stream.Length)
        $offset = 0
        while ($offset -lt $bytes.Length) {
            $count = $stream.Read($bytes,$offset,$bytes.Length-$offset)
            if ($count -eq 0) { throw 'Truncated bundle metadata.' }
            $offset += $count
        }
        return ,$bytes
    } finally { $stream.Dispose() }
}
$root = [IO.Path]::TrimEndingDirectorySeparator((LocalPath $BundleDirectory))
$trustedFile = LocalPath $TrustedPublisherCertificate
$prefix = $root + [IO.Path]::DirectorySeparatorChar
if ($trustedFile.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)) { throw 'The trusted publisher certificate must come from outside the bundle.' }
$ancestor = [IO.DirectoryInfo]::new($root)
while ($null -ne $ancestor) {
    if (-not $ancestor.Exists -or ($ancestor.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Invalid bundle directory or ancestor.' }
    $ancestor = $ancestor.Parent
}
$cert = [Security.Cryptography.X509Certificates.X509Certificate2]::new((Read-BoundedFile $trustedFile 65536))
$key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPublicKey($cert)
if ($null -eq $key) { $cert.Dispose(); throw 'Trusted RSA publisher key missing.' }
try {
    if ($key.KeySize -lt 3072 -or $key.KeySize -gt 8192) { throw 'Trusted publisher key size outside policy.' }
    $fingerprint = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($key.ExportSubjectPublicKeyInfo()))
    $manifest = Read-BoundedFile (Join-Path $root 'bundle.json') 1048576
    $signature = Read-BoundedFile (Join-Path $root 'bundle.sig') 1024
    $hash = [Security.Cryptography.HashAlgorithmName]::SHA256
    $padding = [Security.Cryptography.RSASignaturePadding]::Pss
    if (-not $key.VerifyData($manifest,$signature,$hash,$padding)) { throw 'Bundle publisher signature verification failed.' }
    $data = [Text.UTF8Encoding]::new($false,$true).GetString($manifest) | ConvertFrom-Json
    if ($data.schema -ne 1 -or $data.product -cne 'DISM-GUI-Independent' -or $data.commit -cnotmatch '\A[0-9a-f]{40}\z' -or $data.publisherSha256 -cne $fingerprint -or $data.releaseAuthorized -ne $false) { throw 'Bundle manifest identity mismatch.' }
    $version = [version]::Parse($data.version)
    if ($version.Build -lt 0 -or $version.Revision -ne -1 -or $version.ToString(3) -cne $data.version) { throw 'Invalid bundle version.' }
    $architectures = @($data.architectures)
    if ($architectures.Count -lt 1 -or $architectures.Count -gt 3 -or @($architectures | Sort-Object -Unique).Count -ne $architectures.Count) { throw 'Invalid bundle architecture set.' }
    $expected = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($name in @('publisher.cer','publisher.spki','source-inventory.json')) { $null = $expected.Add($name) }
    foreach ($arch in $architectures) {
        if ($arch -cnotin @('x86','x64','arm64')) { throw 'Unsupported bundle architecture.' }
        foreach ($name in @("feed/$arch/release.json","feed/$arch/release.sig","feed/$arch/DISM-GUI-Independent-$($data.version)-win-$arch.zip","launchers/$arch/DISM GUI Launcher.exe")) { $null = $expected.Add($name) }
    }
    $entries = @($data.files)
    if ($entries.Count -ne $expected.Count) { throw 'Bundle manifest file count mismatch.' }
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $locks = [Collections.Generic.List[IO.FileStream]]::new()
    try {
        # Check the actual directory tree before opening any manifest path.
        $actualNames = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $treeCount = 0
        foreach ($item in Get-ChildItem -LiteralPath $root -Recurse -Force) {
            $treeCount++
            if ($treeCount -gt 128) { throw 'Bundle directory entry limit exceeded.' }
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Reparse point in bundle.' }
            if ($item.PSIsContainer) { continue }
            $name = [IO.Path]::GetRelativePath($root,$item.FullName).Replace('\','/')
            if ($name -cin @('bundle.json','bundle.sig')) { continue }
            if (-not $actualNames.Add($name) -or -not $expected.Contains($name)) { throw "Unexpected bundle file: $name" }
        }
        if (-not $actualNames.SetEquals($expected)) { throw 'Bundle files missing.' }
        foreach ($item in $entries) {
            if (-not $expected.Contains([string]$item.path) -or -not $seen.Add([string]$item.path) -or $item.sha256 -cnotmatch '\A[0-9A-F]{64}\z') { throw 'Unexpected or duplicate manifest entry.' }
            $path = Join-Path $root $item.path
            $guard = [IO.FileStream]::new($path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
            $locks.Add($guard)
            if ($guard.Length -ne $item.bytes -or $guard.Length -lt 1 -or $guard.Length -gt 1073741824 -or [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($guard)) -cne $item.sha256) { throw "Bundle payload length or digest mismatch: $($item.path)" }
        }
        if (-not $seen.SetEquals($expected)) { throw 'Manifest file set incomplete.' }
        if ((Get-FileHash -LiteralPath (Join-Path $root 'publisher.spki') -Algorithm SHA256).Hash -cne $fingerprint) { throw 'Bundled public key does not match trusted publisher.' }
        $bundledCert = [Security.Cryptography.X509Certificates.X509Certificate2]::new((Read-BoundedFile (Join-Path $root 'publisher.cer') 65536))
        try {
            $bundledKey = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPublicKey($bundledCert)
            if ($null -eq $bundledKey) { throw 'Bundled public certificate has no RSA key.' }
            try { if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bundledKey.ExportSubjectPublicKeyInfo())) -cne $fingerprint) { throw 'Bundled certificate does not match trusted publisher.' } }
            finally { $bundledKey.Dispose() }
        } finally { $bundledCert.Dispose() }
        $inventory = Get-Content -LiteralPath (Join-Path $root 'source-inventory.json') -Raw | ConvertFrom-Json
        if ($inventory.commit -cne $data.commit -or $inventory.legalClearance -ne $false) { throw 'Source inventory identity mismatch.' }
        foreach ($arch in $architectures) {
            $feed = Join-Path $root "feed/$arch"
            $release = Read-BoundedFile (Join-Path $feed 'release.json') 32768
            $releaseSignature = Read-BoundedFile (Join-Path $feed 'release.sig') 1024
            if (-not $key.VerifyData($release,$releaseSignature,$hash,$padding)) { throw "Feed publisher signature verification failed: $arch" }
            $row = [Text.UTF8Encoding]::new($false,$true).GetString($release) | ConvertFrom-Json
            $asset = "DISM-GUI-Independent-$($data.version)-win-$arch.zip"
            if ($row.schema -ne 1 -or $row.product -cne $data.product -or $row.channel -cne 'stable' -or $row.architecture -cne $arch -or $row.version -cne $data.version -or $row.asset -cne $asset) { throw "Feed manifest identity mismatch: $arch" }
            $zip = Join-Path $feed $asset
            if ((Get-Item -LiteralPath $zip).Length -ne $row.bytes -or (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -cne $row.sha256) { throw "Feed archive digest mismatch: $arch" }
        }
        [pscustomobject]@{Commit=$data.commit;Version=$data.version;Architectures=$architectures;PublisherSHA256=$fingerprint;FilesVerified=$expected.Count;SignaturesVerified=1+$architectures.Count;ReleaseAuthorized=$false}
    } finally { foreach ($guard in $locks) { $guard.Dispose() } }
} finally { $key.Dispose(); $cert.Dispose() }
