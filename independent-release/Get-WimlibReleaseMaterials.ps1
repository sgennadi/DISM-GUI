[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('x86','x64','arm64')][string]$Architecture,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$BinaryZip,
    [string]$SourceArchive,
    [switch]$RetainVerifiedBinary
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Use PowerShell 7+ on Windows.' }
$Architecture = $Architecture.ToLowerInvariant()
$version = '1.14.5'
$sourceHash = '84221A3ABD5B91228F15F8E6065C335A336237B5738197B75BF419EEA561A194'
$platform = @{x86='i686';x64='x86_64';arm64='aarch64'}[$Architecture]
$binaryHash = @{
    x86='3739EB2291B9A86D2FCC2914C4B2B53317C045DE214782E46588ED8350371905'
    x64='2F446D6FA3866582175F1A22A7BE198EEEE0AEC7ABA5B4E04AD25C99EAE2D265'
    arm64='2C2E3E50CF21BFDD4FFD693B5052B231AA04A10C85F218AE61EB5A031DFCDD8F'
}[$Architecture]
$binaryName = "wimlib-$version-windows-$platform-bin.zip"
$sourceName = "wimlib-$version.tar.gz"

function LocalPath([string]$Path) {
    if (-not [IO.Path]::IsPathFullyQualified($Path) -or $Path.StartsWith('\\',[StringComparison]::Ordinal)) { throw 'Use absolute local paths.' }
    $full = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Path))
    $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($full))
    if ($drive.DriveType -ne [IO.DriveType]::Fixed -or $drive.DriveFormat -ine 'NTFS') { throw 'Use fixed NTFS storage.' }
    return $full
}
function PlainAncestors([string]$Directory) {
    $folder = [IO.DirectoryInfo]::new($Directory)
    while ($null -ne $folder) {
        if (-not $folder.Exists -or ($folder.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Missing or reparse directory: $($folder.FullName)" }
        $folder = $folder.Parent
    }
}
function Receive-PinnedFile([string]$Name,[string]$Destination) {
    # Only the exact release-origin HTTPS URL, never arbitrary supplied URLs.
    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $client = [Net.Http.HttpClient]::new($handler,$true)
    $cts = [Threading.CancellationTokenSource]::new([TimeSpan]::FromMinutes(2))
    try {
        $response = $client.GetAsync("https://wimlib.net/downloads/$Name",[Net.Http.HttpCompletionOption]::ResponseHeadersRead,$cts.Token).GetAwaiter().GetResult()
        try {
            if ([int]$response.StatusCode -ne 200) { throw "Upstream release HTTP status: $([int]$response.StatusCode)" }
            $length = $response.Content.Headers.ContentLength
            if ($null -ne $length -and ($length -lt 1 -or $length -gt 8388608)) { throw 'Upstream release length outside limit.' }
            $inputStream = $response.Content.ReadAsStreamAsync($cts.Token).GetAwaiter().GetResult()
            try {
                $output = [IO.FileStream]::new($Destination,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
                try {
                    $buffer = [byte[]]::new(65536)
                    $total = 0L
                    while (($count = $inputStream.ReadAsync($buffer,0,$buffer.Length,$cts.Token).GetAwaiter().GetResult()) -gt 0) {
                        $total += $count
                        if ($total -gt 8388608) { throw 'Upstream release exceeds size limit.' }
                        $output.Write($buffer,0,$count)
                    }
                    if ($total -lt 1 -or ($null -ne $length -and $total -ne $length)) { throw 'Incomplete upstream release.' }
                    $output.Flush($true)
                } finally { $output.Dispose() }
            } finally { $inputStream.Dispose() }
        } finally { $response.Dispose() }
    } finally { $cts.Dispose(); $client.Dispose() }
}
function Open-PinnedFile([string]$Path,[string]$Expected) {
    $full = LocalPath $Path
    PlainAncestors ([IO.Path]::GetDirectoryName($full))
    if ([IO.File]::GetAttributes($full) -band [IO.FileAttributes]::ReparsePoint) { throw 'Reparse point in upstream release input.' }
    $guard = [IO.FileStream]::new($full,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    try {
        if ($guard.Length -lt 1 -or $guard.Length -gt 8388608) { throw 'Upstream archive size outside limit.' }
        if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($guard)) -cne $Expected) { throw "Official upstream SHA-256 mismatch: $([IO.Path]::GetFileName($full))" }
        $guard.Position = 0
        return $guard
    } catch { $guard.Dispose(); throw }
}
function Copy-Locked([IO.Stream]$InputStream,[string]$Destination,[long]$Length,[long]$Limit) {
    if ($Length -lt 1 -or $Length -gt $Limit) { throw 'Release material length outside limit.' }
    $output = [IO.FileStream]::new($Destination,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try {
        $buffer = [byte[]]::new(65536)
        $remaining = $Length
        while ($remaining -gt 0) {
            $count = $InputStream.Read($buffer,0,[int][Math]::Min([long]$buffer.Length,$remaining))
            if ($count -eq 0) { throw 'Incomplete release material.' }
            $output.Write($buffer,0,$count)
            $remaining -= $count
        }
        if ($InputStream.ReadByte() -ne -1) { throw 'Oversized release material.' }
        $output.Flush($true)
    } finally { $output.Dispose() }
}
$target = LocalPath $OutputDirectory
$parent = [IO.Path]::GetDirectoryName($target)
PlainAncestors $parent
if (Test-Path -LiteralPath $target) { throw 'Release materials output already exists.' }
# Unpublished temporary directory. It is never reused or recursively deleted.
$staging = Join-Path $parent ('wimlib-materials-' + [guid]::NewGuid().ToString('N'))
$security = [Security.AccessControl.DirectorySecurity]::new()
$security.SetAccessRuleProtection($true,$false)
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
try {
    foreach ($sid in @($identity.User,[Security.Principal.SecurityIdentifier]::new('S-1-5-18'),[Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))) {
        $rule = [Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow')
        $security.AddAccessRule($rule)
    }
    if (Test-Path -LiteralPath $staging) { throw 'Release materials staging unexpectedly exists.' }
    [IO.FileSystemAclExtensions]::CreateDirectory($security,$staging) | Out-Null
} finally { $identity.Dispose() }
$downloads = Join-Path $staging 'downloads'
$native = Join-Path $staging "native/$Architecture"
$licenses = Join-Path $staging 'licenses'
New-Item -ItemType Directory -Path $downloads,$native,$licenses | Out-Null
if ([string]::IsNullOrWhiteSpace($BinaryZip)) {
    $BinaryZip = Join-Path $downloads $binaryName
    Receive-PinnedFile $binaryName $BinaryZip
}
if ([string]::IsNullOrWhiteSpace($SourceArchive)) {
    $SourceArchive = Join-Path $downloads $sourceName
    Receive-PinnedFile $sourceName $SourceArchive
}
$binary = Open-PinnedFile $BinaryZip $binaryHash
try {
    $source = Open-PinnedFile $SourceArchive $sourceHash
    try {
        Add-Type -AssemblyName System.IO.Compression
        $zip = [IO.Compression.ZipArchive]::new($binary,[IO.Compression.ZipArchiveMode]::Read,$true)
        try {
            if ($zip.Entries.Count -lt 1 -or $zip.Entries.Count -gt 256) { throw 'Unexpected upstream ZIP layout.' }
            $dlls = @($zip.Entries | Where-Object { $_.Name -ceq 'libwim-15.dll' })
            if ($dlls.Count -ne 1) { throw 'Expected one upstream libwim-15.dll.' }
            $dllEntry = $dlls[0]
            $prefix = $dllEntry.FullName.Substring(0,$dllEntry.FullName.Length - $dllEntry.Name.Length)
            if ($prefix -cnotmatch '\A(?:[A-Za-z0-9_.-]+/)?\z') { throw 'Unexpected upstream package root.' }
            $required = @('COPYING.txt','COPYING.GPLv3.txt','COPYING.LGPL.txt','COPYING.libdivsufsort-lite.txt','README.txt','README.WINDOWS.txt')
            $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            foreach ($entry in $zip.Entries) {
                if (-not $entry.FullName.StartsWith($prefix,[StringComparison]::Ordinal) -or $entry.FullName -cne ($prefix + $entry.Name)) { continue }
                $name = $entry.Name
                if ($name -cnotmatch '\A[A-Za-z0-9_.-]+\z' -or $name.StartsWith('.') -or $name.EndsWith('.')) { continue }
                $isDll = $name.EndsWith('.dll',[StringComparison]::OrdinalIgnoreCase)
                $isNotice = $name -cmatch '\A(?:COPYING|README|NEWS)[A-Za-z0-9_.-]*\.txt\z'
                if (-not $isDll -and -not $isNotice) { continue }
                if (-not $seen.Add($name) -or ($entry.ExternalAttributes -band 0x400) -or (($entry.ExternalAttributes -shr 16) -band 0xf000) -notin @(0,0x8000)) { throw 'Unexpected upstream ZIP member.' }
                $destination = Join-Path $(if ($isDll) { $native } else { $licenses }) $name
                $stream = $entry.Open()
                try { Copy-Locked $stream $destination $entry.Length 8388608 } finally { $stream.Dispose() }
            }
            foreach ($name in $required) {
                if (-not (Test-Path -LiteralPath (Join-Path $licenses $name) -PathType Leaf)) { throw "Required upstream license/documentation missing: $name" }
            }
            if (-not (Test-Path -LiteralPath (Join-Path $native 'libwim-15.dll') -PathType Leaf)) { throw 'Upstream native DLL was not copied.' }
        } finally { $zip.Dispose() }
        # The local bundle builder needs the exact upstream binary ZIP as
        # an independent input to its signing-time check. Keep it only when
        # requested and never place it in the signed application's licenses.
        if ($RetainVerifiedBinary) {
            $binary.Position = 0
            $verifiedBinary = Join-Path $staging 'verified-wimlib-binary.zip'
            Copy-Locked $binary $verifiedBinary $binary.Length 8388608
            if ((Get-FileHash -LiteralPath $verifiedBinary -Algorithm SHA256).Hash -cne $binaryHash) { throw 'Retained binary archive hash mismatch.' }
        }
        # Preserve the complete exact release tarball, not a reconstructed
        # Git checkout or a subset of the source files.
        Copy-Locked $source (Join-Path $licenses $sourceName) $source.Length 8388608
        if ((Get-FileHash -LiteralPath (Join-Path $licenses $sourceName) -Algorithm SHA256).Hash -cne $sourceHash) { throw 'Copied source archive hash mismatch.' }
        $fileReport = @(Get-ChildItem -LiteralPath $native,$licenses -File | Sort-Object FullName | ForEach-Object {
            [ordered]@{path=[IO.Path]::GetRelativePath($staging,$_.FullName).Replace('\','/');bytes=$_.Length;sha256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash}
        })
        $report = [ordered]@{
            version=$version; architecture=$Architecture
            binaryUrl="https://wimlib.net/downloads/$binaryName"; binarySha256=$binaryHash
            sourceUrl="https://wimlib.net/downloads/$sourceName"; sourceSha256=$sourceHash
            releaseAnnouncement='https://wimlib.net/forums/viewtopic.php?t=1133'
            license='LGPL-2.1-or-later option for Windows libwim, subject to applicable third-party terms'
            runtimeCliIncluded=$false; files=$fileReport
            legalClearance=$false
        }
        [IO.File]::WriteAllText((Join-Path $staging 'provenance.json'),($report | ConvertTo-Json -Depth 6),[Text.UTF8Encoding]::new($false))
    } finally { $source.Dispose() }
} finally { $binary.Dispose() }
# Remove only our exact temporary input files. Caller-supplied paths are
# never removed. The copied source archive and its notices remain.
foreach ($name in @($binaryName,$sourceName)) {
    $temporary = Join-Path $downloads $name
    if (Test-Path -LiteralPath $temporary -PathType Leaf) { [IO.File]::Delete($temporary) }
}
[IO.Directory]::Delete($downloads,$false)
[IO.Directory]::Move($staging,$target)
Write-Output "Verified wimlib $version $Architecture materials: $target"
