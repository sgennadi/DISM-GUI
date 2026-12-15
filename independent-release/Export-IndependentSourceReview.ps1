[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Repository,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$Commit,
    [Parameter(Mandatory)][string]$OutputDirectory
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
# Internal review only. A scoped snapshot is not a grant of redistribution
# rights. Never include legacy files, working-tree changes, keys or outputs.
$repo = [IO.Path]::GetFullPath($Repository)
$root = [IO.Path]::GetFullPath($OutputDirectory)
if (-not [IO.Path]::IsPathFullyQualified($OutputDirectory) -or $root.StartsWith('\\',[StringComparison]::Ordinal)) { throw 'Use an absolute local review directory.' }
if (Test-Path -LiteralPath $root) { throw 'Review output already exists.' }
$parent = [IO.DirectoryInfo]::new([IO.Path]::GetDirectoryName($root))
while ($null -ne $parent) {
    if (-not $parent.Exists -or ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Invalid review output parent.' }
    $parent = $parent.Parent
}
$repoRoot = (& git -C $repo rev-parse --show-toplevel).Trim()
$repoFull = [IO.Path]::GetFullPath($repoRoot)
$repoPrefix = [IO.Path]::TrimEndingDirectorySeparator($repoFull) + [IO.Path]::DirectorySeparatorChar
if ($root.StartsWith($repoPrefix,[StringComparison]::OrdinalIgnoreCase) -or $root.Equals($repoFull,[StringComparison]::OrdinalIgnoreCase)) { throw 'Review output must be outside the repository.' }
$actualCommit = (& git -C $repo rev-parse "$Commit^{commit}").Trim()
if ($actualCommit -cne $Commit) { throw 'Require the exact reviewed commit.' }
$scopes = @('independent','independent-launcher','independent-release','tests/independent-native')
$rows = @(& git -C $repo ls-tree -r --full-tree $Commit -- @scopes)
$files = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
$aliases = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($row in $rows) {
    if ($row -cnotmatch '\A100644 blob ([0-9a-f]{40})\t((?:independent|independent-launcher|independent-release|tests/independent-native)/[A-Za-z0-9_-][A-Za-z0-9_.-]*\.(?:vb|vbproj|ps1|psm1|md|manifest))\z') {
        throw "Unexpected tracked entry in review scope: $row"
    }
    $sha = $Matches[1]
    $name = $Matches[2]
    if ($name.Split('/')[-1].Split('.')[0] -imatch '\A(?:CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])\z' -or -not $aliases.Add($name)) { throw 'Unsafe or aliased review path.' }
    $files.Add($name,$sha)
}
if ($files.Count -lt 1 -or $files.Count -gt 512) { throw 'Review source count outside limit.' }
foreach ($name in @('independent/DismGui.Independent.vbproj','independent-launcher/IndependentLauncher.vbproj','tests/independent-native/NativeSmoke.vbproj','independent-release/ReleasePackage.psm1')) {
    if (-not $files.ContainsKey($name)) { throw "Required review entry missing: $name" }
}
[IO.Directory]::CreateDirectory($root) | Out-Null
$archive = Join-Path $root 'scoped-review.zip'
$source = Join-Path $root 'source'
$names = @($files.Keys | Sort-Object -CaseSensitive)
& git -C $repo archive --format=zip "--output=$archive" $Commit -- @names
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::OpenRead($archive)
$seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$inventory = [Collections.Generic.List[object]]::new()
try {
    foreach ($entry in $zip.Entries) {
        $name = $entry.FullName
        if ($name.EndsWith('/')) {
            if ($entry.Length -ne 0 -or ($entry.ExternalAttributes -band 0x400)) { throw 'Unsafe archive directory.' }
            if (-not @($names | Where-Object { $_.StartsWith($name,[StringComparison]::Ordinal) }).Count) { throw 'Unexpected archive directory.' }
            continue
        }
        if (-not $files.ContainsKey($name) -or -not $seen.Add($name) -or $entry.Length -lt 1 -or $entry.Length -gt 4194304 -or ($entry.ExternalAttributes -band 0x400) -or (($entry.ExternalAttributes -shr 16) -band 0xf000) -notin @(0,0x8000)) { throw "Unexpected archive entry: $name" }
        $destination = Join-Path $source $name
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination)) | Out-Null
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,$destination,$false)
        $actual = (& git -C $repo hash-object --no-filters -- $destination).Trim()
        if ($actual -cne $files[$name]) { throw "Archive content differs from committed blob: $name" }
        $inventory.Add([ordered]@{path=$name;gitBlob=$actual;bytes=$entry.Length;sha256=(Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash})
    }
} finally { $zip.Dispose() }
if ($seen.Count -ne $files.Count) { throw 'Scoped archive omitted tracked files.' }
$report = [ordered]@{commit=$Commit;purpose='internal isolated source review';legalClearance=$false;sourceDistributionAuthorized=$false;files=@($inventory.ToArray() | Sort-Object {$_.path})}
[IO.File]::WriteAllText((Join-Path $root 'source-inventory.json'),($report | ConvertTo-Json -Depth 5),[Text.UTF8Encoding]::new($false))
Write-Host "PASS: exact committed scoped source ($($seen.Count) files); no legal clearance inferred."
