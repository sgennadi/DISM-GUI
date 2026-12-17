[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$GuiExe,
    [Parameter(Mandatory)][string]$FixtureWim,
    [Parameter(Mandatory)][string]$ReportDirectory,
    [ValidateRange(0,768)][int]$RequiredDpi = 0
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Layout acceptance requires Windows.' }
if ($RequiredDpi -ne 0 -and $RequiredDpi -lt 48) { throw 'Required DPI must be zero (measure only) or 48-768.' }
$gui = [IO.Path]::GetFullPath($GuiExe)
$wim = [IO.Path]::GetFullPath($FixtureWim)
$report = [IO.Path]::GetFullPath($ReportDirectory)
if (-not [IO.File]::Exists($gui) -or -not [IO.File]::Exists($wim)) { throw 'Published GUI or two-index read-only WIM fixture missing.' }
if (Test-Path -LiteralPath $report) {
    if (-not (Test-Path -LiteralPath $report -PathType Container) -or @(Get-ChildItem -LiteralPath $report -Force).Count -ne 0) { throw 'Layout report directory must be new or empty.' }
} else { New-Item -ItemType Directory -Path $report | Out-Null }
$info = [Diagnostics.ProcessStartInfo]::new()
$info.FileName = $gui
$info.WorkingDirectory = [IO.Path]::GetDirectoryName($gui)
$info.UseShellExecute = $false
$info.CreateNoWindow = $true
$info.RedirectStandardOutput = $true
$info.RedirectStandardError = $true
foreach ($argument in @('--internal-layout-health',$wim,$report)) { $info.ArgumentList.Add($argument) }
if ($RequiredDpi -ne 0) { $info.ArgumentList.Add($RequiredDpi.ToString([Globalization.CultureInfo]::InvariantCulture)) }
$process = [Diagnostics.Process]::new()
$process.StartInfo = $info
$started = $false
$before = (Get-FileHash -LiteralPath $wim -Algorithm SHA256).Hash
try {
    if (-not $process.Start()) { throw 'Cannot launch layout diagnostic.' }
    $started = $true
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    if (-not $process.WaitForExit(120000)) { throw 'Layout diagnostic timed out.' }
    if (-not $stdout.Wait(10000) -or -not $stderr.Wait(10000)) { throw 'Layout diagnostic output timed out.' }
    $stdout.Result | Set-Content -LiteralPath (Join-Path $report 'layout.txt') -Encoding utf8
    $stderr.Result | Set-Content -LiteralPath (Join-Path $report 'errors.txt') -Encoding utf8
    Write-Host $stdout.Result
    if ($process.ExitCode -ne 0 -or $stdout.Result -notmatch 'LAYOUT-SUMMARY\|PASS\|failures=0') { throw "Published GUI layout diagnostic failed: $($stderr.Result)" }
    $expected = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($window in @('main','wim360','wim-export','tree-compare','directory','mount-manager','driver-inventory','driver-studio')) {
        foreach ($phase in @('default','compact')) { $null = $expected.Add("$window-$phase.png") }
    }
    $rows = @([regex]::Matches($stdout.Result,'(?m)^LAYOUT\|([a-z0-9-]+)\|(default|compact)\|dpi=([0-9]+)\|client=([1-9][0-9]*)x([1-9][0-9]*)\|controls=[1-9][0-9]*\|PASS\r?$'))
    if ($rows.Count -ne $expected.Count -or @(Get-ChildItem -LiteralPath $report -File -Filter '*.png').Count -ne $expected.Count) { throw 'Incomplete layout evidence.' }
    $snapshots = foreach ($row in $rows) {
        $file = $row.Groups[1].Value + '-' + $row.Groups[2].Value + '.png'
        if (-not $expected.Remove($file)) { throw "Duplicate or unexpected layout evidence: $file" }
        $dpi = [int]$row.Groups[3].Value
        if ($RequiredDpi -ne 0 -and $dpi -ne $RequiredDpi) { throw 'LAYOUT-DPI-MISMATCH: report row does not match required physical DPI.' }
        $path = Join-Path $report $file
        $bitmap = [Drawing.Image]::FromFile($path)
        try {
            if ($bitmap.RawFormat.Guid -ne [Drawing.Imaging.ImageFormat]::Png.Guid -or $bitmap.Width -lt [int]$row.Groups[4].Value -or $bitmap.Height -lt [int]$row.Groups[5].Value) { throw "Invalid layout image: $file" }
            [ordered]@{file=$file; dpi=$dpi; width=$bitmap.Width; height=$bitmap.Height; sha256=(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash}
        } finally { $bitmap.Dispose() }
    }
    if ($expected.Count) { throw 'Missing expected layout snapshots.' }
    if ((Get-FileHash -LiteralPath $wim -Algorithm SHA256).Hash -ne $before) { throw 'Layout diagnostic modified its WIM fixture.' }
    [ordered]@{
        commit=$env:GITHUB_SHA; requiredDpi=$RequiredDpi; guiSha256=(Get-FileHash -LiteralPath $gui -Algorithm SHA256).Hash
        fixtureSha256=$before; snapshots=@($snapshots)
    } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $report 'layout-evidence.json') -Encoding utf8
    Write-Host ('PASS: seven real published windows, default and compact viewports; measured DPI=' + (($rows | ForEach-Object { $_.Groups[3].Value } | Sort-Object -Unique) -join ','))
} finally {
    if ($started -and -not $process.HasExited) { $process.Kill($true); $process.WaitForExit() }
    $process.Dispose()
    if ((Get-FileHash -LiteralPath $wim -Algorithm SHA256).Hash -ne $before) { throw 'Layout diagnostic modified its WIM fixture.' }
}
