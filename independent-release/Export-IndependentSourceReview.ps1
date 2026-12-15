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
$source = Join-Path $root 'source'
$names = @($files.Keys | Sort-Object -CaseSensitive)
$inventory = [Collections.Generic.List[object]]::new()
$git = (Get-Command git.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
foreach ($name in $names) {
    $sha = $files[$name]
    $length = [long]((& git -C $repo cat-file -s $sha).Trim())
    if ($length -lt 1 -or $length -gt 4194304) { throw "Unexpected committed blob size: $name" }
    $destination = Join-Path $source $name
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination)) | Out-Null
    # git archive can apply export attributes and line-ending conversions.
    # cat-file returns raw Git blob bytes; bypass PowerShell text decoding.
    $info = [Diagnostics.ProcessStartInfo]::new($git)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    foreach ($arg in @('-C',$repo,'cat-file','blob',$sha)) { $info.ArgumentList.Add($arg) }
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $info
    $started = $false
    try {
        if (-not $process.Start()) { throw 'Cannot start Git blob reader.' }
        $started = $true
        $stderr = $process.StandardError.ReadToEndAsync()
        $stream = [IO.FileStream]::new($destination,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
        try {
            $buffer = [byte[]]::new(65536)
            $remaining = $length
            $inputStream = $process.StandardOutput.BaseStream
            while ($remaining -gt 0) {
                $count = $inputStream.Read($buffer,0,[int][Math]::Min($remaining,[long]$buffer.Length))
                if ($count -eq 0) { throw "Truncated Git blob: $name" }
                $stream.Write($buffer,0,$count)
                $remaining -= $count
            }
            if ($inputStream.ReadByte() -ne -1) { throw "Oversized Git blob: $name" }
            $stream.Flush($true)
        } finally { $stream.Dispose() }
        if (-not $process.WaitForExit(30000)) { throw "Git blob reader timeout: $name" }
        if ($process.ExitCode -ne 0) { throw "Git blob reader failed: $($stderr.GetAwaiter().GetResult())" }
    } finally {
        if ($started -and -not $process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
    }
    $actual = (& git -C $repo hash-object --no-filters -- $destination).Trim()
    if ($actual -cne $sha) { throw "Export content differs from committed blob: $name; expected=$sha; actual=$actual" }
    $inventory.Add([ordered]@{path=$name;gitBlob=$actual;bytes=$length;sha256=(Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash})
}
if ($inventory.Count -ne $files.Count) { throw 'Scoped export omitted tracked files.' }
$report = [ordered]@{commit=$Commit;purpose='internal isolated source review';legalClearance=$false;sourceDistributionAuthorized=$false;files=@($inventory.ToArray() | Sort-Object {$_.path})}
[IO.File]::WriteAllText((Join-Path $root 'source-inventory.json'),($report | ConvertTo-Json -Depth 5),[Text.UTF8Encoding]::new($false))
Write-Host "PASS: exact committed scoped source ($($inventory.Count) files); no legal clearance inferred."
