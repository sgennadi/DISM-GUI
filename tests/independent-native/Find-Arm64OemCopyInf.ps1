[CmdletBinding()]
param([Parameter(Mandatory)][string]$ReportDirectory)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
# Disposable hosted runner only. Download the pinned OEM deployment pack as
# data, never start its installer or load its driver binaries.
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'This fixture discovery requires an isolated GitHub-hosted Windows VM.' }
$reportDir = [IO.Path]::GetFullPath($ReportDirectory)
if (Test-Path -LiteralPath $reportDir) { throw 'Report directory already exists.' }
New-Item -ItemType Directory -Path $reportDir | Out-Null
$work = Join-Path $env:RUNNER_TEMP ('oem-arm64-discovery-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
$name = 'tp_t14s_gen6_21n1-21n2_w11_25_202609.exe'
$url = "https://download.lenovo.com/pccbbs/mobiles/$name"
$pin = 'E9F67AB06D866CCAD6670412E9686C3841143E399B65AD2188534D9DDAD728CA'
$report = [ordered]@{
    Commit=$env:GITHUB_SHA; Package=$name; Source=$url
    Reference='https://pcsupport.lenovo.com/us/en/products/laptops-and-netbooks/thinkpad-t-series-laptops/thinkpad-t14s-gen-6-type-21n1-21n2/21n2/downloads/ds570049-sccm-package-for-windows-11-arm-version-23h2-thinkpad-thinkpad-t14s-gen-6-type-21n1-21n2'
    ExpectedSha256=$pin; ActualSha256=$null; InfCount=0; Candidates=@()
    Result='INCOMPLETE'; Notes=@(); ServicingVerified=$false
}
$exitCode=1
try {
    if ([IO.DriveInfo]::new([IO.Path]::GetPathRoot($work)).AvailableFreeSpace -lt 8GB) { throw 'Insufficient disposable workspace capacity.' }
    $archive = Join-Path $work $name
    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $client = [Net.Http.HttpClient]::new($handler,$true)
    $cancel = [Threading.CancellationTokenSource]::new([TimeSpan]::FromMinutes(12))
    try {
        $response = $client.GetAsync($url,[Net.Http.HttpCompletionOption]::ResponseHeadersRead,$cancel.Token).GetAwaiter().GetResult()
        try {
            if ([int]$response.StatusCode -ne 200) { throw "OEM download HTTP status $([int]$response.StatusCode); redirect not followed." }
            $length = $response.Content.Headers.ContentLength
            if ($null -ne $length -and ($length -lt 65536 -or $length -gt 1GB)) { throw 'Unexpected OEM download size.' }
            $bodyStream = $response.Content.ReadAsStreamAsync($cancel.Token).GetAwaiter().GetResult()
            try {
                $output = [IO.FileStream]::new($archive,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
                try {
                    $buffer = [byte[]]::new(1048576)
                    $total = 0L
                    while (($count = $bodyStream.ReadAsync($buffer,0,$buffer.Length,$cancel.Token).GetAwaiter().GetResult()) -gt 0) {
                        $total += $count
                        if ($total -gt 1GB) { throw 'OEM download exceeds limit.' }
                        $output.Write($buffer,0,$count)
                    }
                    if ($total -lt 65536 -or ($null -ne $length -and $total -ne $length)) { throw 'Incomplete OEM download.' }
                    $output.Flush($true)
                } finally { $output.Dispose() }
            } finally { $bodyStream.Dispose() }
        } finally { $response.Dispose() }
    } finally { $cancel.Dispose(); $client.Dispose() }
    $report.ActualSha256 = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
    if ($report.ActualSha256 -cne $pin) { throw 'Published Lenovo SHA-256 mismatch.' }
    $sevenZip = Join-Path $env:ProgramFiles '7-Zip\7z.exe'
    if (-not (Test-Path -LiteralPath $sevenZip -PathType Leaf)) { throw 'Hosted archive reader unavailable; no installer fallback.' }
    # Require a readable embedded 7z payload. Never run a self-extractor.
    $listing = @(& $sevenZip l -t7z -slt -ba $archive)
    $entries = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $expanded = 0L
    foreach ($line in $listing) {
        if ($line -match '^(Symbolic Link|Hard Link|Alternate Stream) = .+') { throw 'Linked or alternate-stream archive entry refused.' }
        if ($line -match '^Path = (.+)$') {
            $relative = $Matches[1].Replace('/','\')
            if ([IO.Path]::IsPathRooted($relative) -or $relative.Contains(':') -or $relative -match '[\x00-\x1f]' -or $relative.Length -gt 220) { throw 'Unsafe OEM archive path.' }
            foreach ($part in $relative.Split('\')) {
                if (-not $part -or $part -in '.','..' -or $part.EndsWith('.') -or $part.EndsWith(' ') -or $part.Split('.')[0] -imatch '^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])$') { throw 'Unsafe OEM archive path segment.' }
            }
            if (-not $entries.Add($relative) -or $entries.Count -gt 20000) { throw 'Aliased or oversized OEM archive layout.' }
        }
        if ($line -match '^Size = ([0-9]+)$') {
            $expanded += [long]$Matches[1]
            if ($expanded -gt 4GB) { throw 'OEM archive expanded byte limit exceeded.' }
        }
    }
    if ($entries.Count -eq 0 -or $expanded -eq 0) { throw 'No bounded embedded archive listing; no installer fallback.' }
    $extract = Join-Path $work 'extract'
    New-Item -ItemType Directory -Path $extract | Out-Null
    & $sevenZip x -t7z -y "-o$extract" $archive | Out-Host
    $folders = [Collections.Generic.Stack[IO.DirectoryInfo]]::new()
    $folders.Push([IO.DirectoryInfo]::new($extract))
    $infs = [Collections.Generic.List[IO.FileInfo]]::new()
    $count = 0
    $bytes = 0L
    while ($folders.Count) {
        foreach ($item in $folders.Pop().EnumerateFileSystemInfos()) {
            $count++
            if ($count -gt 40000 -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected extracted tree.' }
            if ($item -is [IO.DirectoryInfo]) { $folders.Push($item); continue }
            $bytes += $item.Length
            if ($bytes -gt 4GB) { throw 'Extracted byte limit exceeded.' }
            $relative = [IO.Path]::GetRelativePath($extract,$item.FullName)
            if (-not $entries.Contains($relative)) { throw 'Unlisted extracted file.' }
            if ($item.Extension -ieq '.inf') {
                if ($item.Length -gt 4MB -or $infs.Count -ge 4096) { throw 'INF inventory limit exceeded.' }
                $infs.Add($item)
            }
        }
    }
    $report.InfCount = $infs.Count
    if ($infs.Count -eq 0) { throw 'No actual INF files in extracted OEM pack.' }
    $byName = @{}
    foreach ($inf in $infs) {
        if (-not $byName.ContainsKey($inf.Name)) { $byName[$inf.Name]=[Collections.Generic.List[IO.FileInfo]]::new() }
        $byName[$inf.Name].Add($inf)
    }
    foreach ($inf in $infs) {
        $directives = @(Select-String -LiteralPath $inf.FullName -Pattern '^\s*CopyINF\s*=')
        if (-not $directives.Count) { continue }
        if ($report.Candidates.Count -ge 128) { throw 'CopyINF candidate limit exceeded.' }
        $references = [Collections.Generic.List[object]]::new()
        foreach ($directive in $directives) {
            $literal = ($directive.Line -replace '^\s*CopyINF\s*=\s*','') -replace ';.*$',''
            foreach ($part in $literal.Split(',')) {
                $ref = $part.Trim().Trim('"')
                $supported = $ref -match '^[A-Za-z0-9_.-]+\.inf$'
                $matchesFound = if ($supported -and $byName.ContainsKey($ref)) { @($byName[$ref] | ForEach-Object { [IO.Path]::GetRelativePath($extract,$_.FullName) }) } else { @() }
                $references.Add([ordered]@{reference=$ref;literal=$supported;matches=@($matchesFound)})
            }
        }
        $catalogs = @(Get-ChildItem -LiteralPath $inf.DirectoryName -File -Filter '*.cat' | ForEach-Object {
            [ordered]@{name=$_.Name;signature=(Get-AuthenticodeSignature -LiteralPath $_.FullName).Status.ToString()}
        })
        $report.Candidates += [ordered]@{
            path=[IO.Path]::GetRelativePath($extract,$inf.FullName)
            sha256=(Get-FileHash -LiteralPath $inf.FullName -Algorithm SHA256).Hash
            references=@($references.ToArray());catalogs=$catalogs
        }
    }
    $report.Result = if ($report.Candidates.Count) { 'CANDIDATES_FOUND_NOT_SERVICED' } else { 'NO_COPYINF_CANDIDATES' }
    # Successful discovery is not the real servicing acceptance gate.
    $exitCode=0
} catch {
    $report.Result='BLOCKED_DISCOVERY'
    $report.Notes += $_.Exception.Message
    Write-Host $_.Exception.Message
} finally {
    $report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $reportDir 'oem-copyinf-discovery.json') -Encoding utf8
    Write-Host "OEM discovery: $($report.Result); INF=$($report.InfCount); candidates=$($report.Candidates.Count)"
}
exit $exitCode
