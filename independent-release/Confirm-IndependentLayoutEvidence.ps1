[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ReportDirectory,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$Commit
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# Offline review of the real Windows smoke artifact. Trust in its origin
# must come from the selected exact-commit GitHub run and archive digest.
# This script does not infer 4K hardware acceptance or publication rights.
function Assert-PlainDirectory([string]$Path) {
    $dir = [IO.DirectoryInfo]::new($Path)
    while ($null -ne $dir) {
        if (-not $dir.Exists -or ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Missing or reparse layout directory.' }
        $dir = $dir.Parent
    }
}
function Read-Text([string]$Path) {
    $info = [IO.FileInfo]::new($Path)
    if (-not $info.Exists -or ($info.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $info.Length -lt 1 -or $info.Length -gt 1048576) { throw 'Missing or invalid layout evidence file.' }
    [IO.File]::ReadAllText($info.FullName)
}
function Assert-Sha256([object]$Value) {
    if ($Value -isnot [string] -or $Value -cnotmatch '\A[0-9A-F]{64}\z') { throw 'Invalid layout SHA-256.' }
}
$root = [IO.Path]::GetFullPath($ReportDirectory)
Assert-PlainDirectory $root
$baseline = Read-Text (Join-Path $root 'layout-evidence.json') | ConvertFrom-Json
if ($baseline.commit -cne $Commit -or $baseline.requiredDpi -ne 0) { throw 'Baseline layout commit or mode mismatch.' }
Assert-Sha256 $baseline.guiSha256
Assert-Sha256 $baseline.fixtureSha256
$matches200 = @(foreach ($name in @('required-192','required-192-after-settings')) {
    $folder = Join-Path $root $name
    if (Test-Path -LiteralPath $folder) {
        Assert-PlainDirectory $folder
        if (Test-Path -LiteralPath (Join-Path $folder 'layout-evidence.json')) { $folder }
    }
})
if ($matches200.Count -ne 1) { throw 'Exactly one completed measured 192-DPI report is required.' }
$accepted = $matches200[0]
$data = Read-Text (Join-Path $accepted 'layout-evidence.json') | ConvertFrom-Json
if ($data.commit -cne $Commit -or $data.requiredDpi -ne 192 -or $data.guiSha256 -cne $baseline.guiSha256 -or $data.fixtureSha256 -cne $baseline.fixtureSha256) { throw '192-DPI layout identity mismatch.' }
$log = Read-Text (Join-Path $accepted 'layout.txt')
$screens = [regex]::Matches($log,'(?m)^LAYOUT-DISPLAYS\|dpi=([0-9,]+)\r?$')
if ($screens.Count -ne 1 -or '192' -cnotin $screens[0].Groups[1].Value.Split(',')) { throw 'Native monitor inventory does not establish 192 DPI.' }
$summary = [regex]::Matches($log,'(?m)^LAYOUT-SUMMARY\|[^\r\n]+\r?$')
if ($summary.Count -ne 1 -or $summary[0].Value.TrimEnd("`r") -cne 'LAYOUT-SUMMARY|PASS|failures=0') { throw 'Native layout summary did not pass.' }
$editUi = [regex]::Matches($log,'(?m)^WIM-EDIT-UI\|selection=PASS\|dpi=192\r?$')
if ($editUi.Count -ne 1 -or [regex]::Matches($log,'(?m)^WIM-EDIT-UI\|').Count -ne 1) { throw 'Missing measured WIM edit UI selection evidence.' }
$editRows = [regex]::Matches($log,'(?m)^LAYOUT\|directory\|(default|compact)\|dpi=192\|client=[1-9][0-9]*x[1-9][0-9]*\|controls=([1-9][0-9]*)\|PASS\r?$')
if ($editRows.Count -ne 2 -or @($editRows | Where-Object { [int]$_.Groups[2].Value -lt 11 }).Count -ne 0) { throw 'Missing WIM edit controls in measured browser snapshots.' }
$expected = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($window in @('main','wim360','wim-export','tree-compare','directory','mount-manager','driver-inventory','driver-studio')) {
    foreach ($phase in @('default','compact')) { $null = $expected.Add("$window-$phase.png") }
}
$rows = [regex]::Matches($log,'(?m)^LAYOUT\|([a-z0-9-]+)\|(default|compact)\|dpi=192\|client=([1-9][0-9]*)x([1-9][0-9]*)\|controls=[1-9][0-9]*\|PASS\r?$')
$allRows = [regex]::Matches($log,'(?m)^LAYOUT\|')
if ($rows.Count -ne 16 -or $allRows.Count -ne 16 -or @($data.snapshots).Count -ne 16 -or @(Get-ChildItem -LiteralPath $accepted -File -Filter '*.png' -Force).Count -ne 16) { throw 'Expected exactly sixteen passing 192-DPI snapshots.' }
$dimensions = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
foreach ($row in $rows) {
    $name = $row.Groups[1].Value + '-' + $row.Groups[2].Value + '.png'
    if (-not $expected.Contains($name) -or $dimensions.ContainsKey($name)) { throw 'Unexpected or duplicate native layout row.' }
    $dimensions.Add($name,@([int]$row.Groups[3].Value,[int]$row.Groups[4].Value))
}
foreach ($snapshot in $data.snapshots) {
    $name = [string]$snapshot.file
    if (-not $expected.Remove($name) -or $snapshot.dpi -ne 192) { throw 'Unexpected or duplicate 192-DPI snapshot.' }
    Assert-Sha256 $snapshot.sha256
    $path = Join-Path $accepted $name
    $file = [IO.FileInfo]::new($path)
    if (-not $file.Exists -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $file.Length -lt 24 -or $file.Length -gt 52428800) { throw 'Missing or invalid layout PNG.' }
    $stream = [IO.FileStream]::new($path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    try {
        if ($stream.Length -lt 24 -or $stream.Length -gt 52428800) { throw 'Invalid locked layout PNG length.' }
        $header = [byte[]]::new(24)
        $offset = 0
        while ($offset -lt $header.Length) {
            $read = $stream.Read($header,$offset,$header.Length-$offset)
            if ($read -eq 0) { throw 'Truncated PNG header.' }
            $offset += $read
        }
        if ([Convert]::ToHexString([byte[]]($header[0..15])) -cne '89504E470D0A1A0A0000000D49484452') { throw 'Unexpected layout PNG header.' }
        $width = [Convert]::ToUInt32([Convert]::ToHexString([byte[]]($header[16..19])),16)
        $height = [Convert]::ToUInt32([Convert]::ToHexString([byte[]]($header[20..23])),16)
        if ($width -ne $snapshot.width -or $height -ne $snapshot.height -or $width -lt $dimensions[$name][0] -or $height -lt $dimensions[$name][1] -or $width -gt 32768 -or $height -gt 32768) { throw 'Layout PNG dimensions mismatch.' }
        $stream.Position = 0
        if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) -cne $snapshot.sha256) { throw 'Layout PNG digest mismatch.' }
    } finally { $stream.Dispose() }
}
if ($expected.Count -ne 0) { throw 'Missing required snapshot.' }
[pscustomobject]@{commit=$Commit;result='PASS';requiredDpi=192;snapshotsVerified=16;guiSha256=$data.guiSha256;fixtureSha256=$data.fixtureSha256;physical4KVerified=$false}
