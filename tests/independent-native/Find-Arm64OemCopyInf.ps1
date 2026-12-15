[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ReportDirectory,
    [string]$FixtureDirectory
)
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
    ExpectedSha256=$pin; ActualSha256=$null; Extractor=$null; ExtractorSha256=$null; InfCount=0; Candidates=@()
    Result='INCOMPLETE'; Notes=@(); FixtureFolders=@(); ServicingVerified=$false
}
function Receive-PinnedFixture([string]$Uri,[string]$Destination,[long]$Minimum,[long]$Limit) {
    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $client = [Net.Http.HttpClient]::new($handler,$true)
    $cancel = [Threading.CancellationTokenSource]::new([TimeSpan]::FromMinutes(12))
    try {
        $response = $client.GetAsync($Uri,[Net.Http.HttpCompletionOption]::ResponseHeadersRead,$cancel.Token).GetAwaiter().GetResult()
        try {
            if ([int]$response.StatusCode -ne 200) { throw "Fixture download HTTP status $([int]$response.StatusCode); redirect not followed." }
            $length = $response.Content.Headers.ContentLength
            if ($null -ne $length -and ($length -lt $Minimum -or $length -gt $Limit)) { throw 'Unexpected Fixture download size.' }
            $bodyStream = $response.Content.ReadAsStreamAsync($cancel.Token).GetAwaiter().GetResult()
            try {
                $output = [IO.FileStream]::new($Destination,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
                try {
                    $buffer = [byte[]]::new(1048576)
                    $total = 0L
                    while (($count = $bodyStream.ReadAsync($buffer,0,$buffer.Length,$cancel.Token).GetAwaiter().GetResult()) -gt 0) {
                        $total += $count
                        if ($total -gt $Limit) { throw 'Fixture download exceeds limit.' }
                        $output.Write($buffer,0,$count)
                    }
                    if ($total -lt $Minimum -or ($null -ne $length -and $total -ne $length)) { throw 'Incomplete Fixture download.' }
                    $output.Flush($true)
                } finally { $output.Dispose() }
            } finally { $bodyStream.Dispose() }
        } finally { $response.Dispose() }
    } finally { $cancel.Dispose(); $client.Dispose() }
}

# Optional handoff to the offline ARM64 test on this same disposable VM.
# No driver bytes go to the uploaded report. Select whole signed package
# folders to preserve relative paths, shared payloads and companion catalogs.
function Export-Arm64Fixture([string]$Target) {
    if ($env:TEST_ARCH -ne 'arm64' -or [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString() -ne 'Arm64') {
        throw 'Only the native ARM64 servicing job can prepare driver fixtures.'
    }
    $target = [IO.Path]::GetFullPath($Target)
    if ((Test-Path -LiteralPath $target) -or -not (Test-Path -LiteralPath (Split-Path -Parent $target) -PathType Container)) {
        throw 'Expected a new private fixture directory.'
    }
    # Exact roots from the SHA-256-pinned pack. Never choose a destination
    # from archive metadata or merge files from different driver families.
    $sources = [ordered]@{
        '01-Synaptics' = 'code$GetExtractPath$\Security\N42GF12W\Synaptics'
        '02-Goodix'    = 'code$GetExtractPath$\Security\N42GF12W\Goodix'
        '03-ETD'       = 'code$GetExtractPath$\Input\N42G208W'
    }
    $reviewed = @{
        'synaUtilApp_ext.inf' = 'C05D6FA2CC11B9A218D2F66AC1A1C4C70D41522DAE92B96778D3A2AFAE455463'
        'synaWudfBioUsbUwp.inf' = 'EA153DB920E8F3A15C2413462B1A1A4181B20A1F170DD96F1F5A23CD64E47322'
        'goodixExtInf_UWP.inf' = 'DA08479F24E1E6ACF5BC793A9176A5040F53C1CE0F7B4BBAF69ABA38FECF107B'
        'ETD.inf' = '4DBDC694BEA40F51D1550A8BFE1E1177F05A576CA78A32B3E0C3DD4142E10C3E'
    }
    foreach ($candidate in $report.Candidates) {
        $leaf = [IO.Path]::GetFileName($candidate.path)
        $folder = [IO.Path]::GetDirectoryName($candidate.path)
        if ($folder -notin $sources.Values -or $reviewed[$leaf] -cne $candidate.sha256) { throw 'Unrecognized CopyINF primary.' }
        foreach ($ref in $candidate.references) {
            if (-not $ref.literal -or $ref.matches.Count -ne 1 -or [IO.Path]::GetDirectoryName($ref.matches[0]) -ine $folder) {
                throw "Missing, ambiguous or non-local companion for $leaf."
            }
        }
        if ($candidate.catalogs.Count -eq 0 -or @($candidate.catalogs | Where-Object signature -ne 'Valid').Count) {
            throw "Untrusted fixture catalog for $leaf."
        }
        $reviewed.Remove($leaf)
    }
    if ($reviewed.Count) { throw 'Incomplete set of reviewed ARM64 roots.' }
    New-Item -ItemType Directory -Path $target | Out-Null
    foreach ($pair in $sources.GetEnumerator()) {
        [IO.Directory]::Move((Join-Path $extract $pair.Value),(Join-Path $target $pair.Key))
        $report.FixtureFolders += $pair.Key
    }
    Write-Host 'Prepared ARM64 Synaptics, Goodix and ETD folders for independent INF/CAT and payload checks.'
}

$exitCode=1
try {
    if ([IO.DriveInfo]::new([IO.Path]::GetPathRoot($work)).AvailableFreeSpace -lt 8GB) { throw 'Insufficient disposable workspace capacity.' }
    $archive = Join-Path $work $name
    Receive-PinnedFixture $url $archive 65536 1GB
    $report.ActualSha256 = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
    if ($report.ActualSha256 -cne $pin) { throw 'Published Lenovo SHA-256 mismatch.' }
    $sevenZip = Join-Path $env:ProgramFiles '7-Zip\7z.exe'
    $entries = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $expectedSizes = [Collections.Generic.Dictionary[string,long]]::new([StringComparer]::OrdinalIgnoreCase)
    $expanded = 0L
    $format = $null
    $listing = @()
    # Probe recognized data-container formats only, never PE resources
    # or execution of the OEM installer. A successful listing must contain
    # actual INF and CAT entries, not just an unrelated PE overlay.
    if (Test-Path -LiteralPath $sevenZip -PathType Leaf) {
        foreach ($kind in @('7z','zip','cab','nsis')) {
            $PSNativeCommandUseErrorActionPreference = $false
            try {
                $probe = @(& $sevenZip l "-t$kind" -slt -ba $archive 2> (Join-Path $work "probe-$kind.txt"))
                $code = $LASTEXITCODE
            } finally { $PSNativeCommandUseErrorActionPreference = $true }
            if ($code -eq 0 -and @($probe -match '^Path = .+\.inf$').Count -gt 0 -and @($probe -match '^Path = .+\.cat$').Count -gt 0) {
                $format = $kind
                $listing = $probe
                break
            }
            $report.Notes += "7-Zip probe $kind did not expose INF/CAT data (exit $code)."
        }
    }
    function Add-ListedPath([string]$Relative) {
        $relative = $Relative.Replace('/','\')
        if ([IO.Path]::IsPathRooted($relative) -or $relative -match '[<>:"|?*\x00-\x1f]' -or $relative.Length -gt 220) { throw 'Unsafe OEM archive path.' }
        foreach ($part in $relative.Split('\')) {
            if (-not $part -or $part -in '.','..' -or $part.EndsWith('.') -or $part.EndsWith(' ') -or $part.StartsWith(' ') -or $part.Split('.')[0] -imatch '^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])$') { throw 'Unsafe OEM archive path segment.' }
        }
        if (-not $entries.Add($relative) -or $entries.Count -gt 20000) { throw 'Aliased or oversized OEM archive layout.' }
        return $relative
    }
    $inno = $null
    if ($null -ne $format) {
        $report.Extractor = "7-Zip/$format"
        foreach ($line in $listing) {
            if ($line -match '^(Symbolic Link|Hard Link|Alternate Stream) = .+') { throw 'Linked or alternate-stream archive entry refused.' }
            if ($line -match '^Path = (.+)$') {
                $null = Add-ListedPath $Matches[1]
            }
            if ($line -match '^Size = ([0-9]+)$') {
                $expanded += [long]$Matches[1]
                if ($expanded -gt 4GB) { throw 'OEM archive expanded byte limit exceeded.' }
            }
        }
    } else {
        # The original 7z-only probe failed for this exact Lenovo package.
        # Use the upstream innoextract 1.9 ZIP, pinned to the SHA-256 published
        # in constexpr.org/innoextract/files/innoextract-1.9/SHA256SUMS.
        # This helper is fixture-only and is not shipped with DISM GUI.
        $toolZip = Join-Path $work 'innoextract-1.9-windows.zip'
        $toolUri = 'https://constexpr.org/innoextract/files/innoextract-1.9/innoextract-1.9-windows.zip'
        $toolPin = '6989342C9B026A00A72A38F23B62A8E6A22CC5DE69805CF47D68AC2FEC993065'
        Receive-PinnedFixture $toolUri $toolZip 520705 520705
        $report.ExtractorSha256 = (Get-FileHash -LiteralPath $toolZip -Algorithm SHA256).Hash
        if ($report.ExtractorSha256 -cne $toolPin) { throw 'Published innoextract SHA-256 mismatch.' }
        $toolRoot = Join-Path $work 'innoextract'
        Expand-Archive -LiteralPath $toolZip -DestinationPath $toolRoot
        $tools = @(Get-ChildItem -LiteralPath $toolRoot -Recurse -File -Filter 'innoextract.exe')
        if ($tools.Count -ne 1 -or ($tools[0].Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected pinned innoextract layout.' }
        $inno = $tools[0].FullName
        $report.Extractor = 'innoextract/1.9'
        # Silent list-sizes format: decimal uncompressed size, space, path.
        # Reject unknown installer versions, instead of guessing their layout.
        $listing = @(& $inno --silent --no-extract-unknown --no-gog-galaxy --list-sizes -- $archive)
        foreach ($line in $listing) {
            if ($line -notmatch '^\s*([0-9]+) (.+)$') { throw 'Unrecognized innoextract listing format.' }
            $length = [long]$Matches[1]
            $relative = Add-ListedPath $Matches[2]
            $expectedSizes.Add($relative,$length)
            $expanded += $length
            if ($expanded -gt 4GB) { throw 'OEM archive expanded byte limit exceeded.' }
        }
        if (@($entries | Where-Object { $_ -match '\.inf$' }).Count -eq 0 -or @($entries | Where-Object { $_ -match '\.cat$' }).Count -eq 0) { throw 'Inno Setup payload does not expose INF/CAT data.' }
    }
    if ($entries.Count -eq 0 -or $expanded -eq 0) { throw 'No bounded archive listing; no installer fallback.' }
    $extract = Join-Path $work 'extract'
    New-Item -ItemType Directory -Path $extract | Out-Null
    if ($null -ne $format) {
        & $sevenZip x "-t$format" -y "-o$extract" $archive | Out-Host
    } else {
        # --test makes checksum failures fatal during extraction.
        & $inno --silent --no-extract-unknown --no-gog-galaxy --extract --test --output-dir $extract -- $archive | Out-Host
    }
    Write-Host "Read-only OEM extraction: $($report.Extractor), listed entries=$($entries.Count)"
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
            if ($null -ne $inno) {
                if (-not $expectedSizes.ContainsKey($relative) -or $expectedSizes[$relative] -ne $item.Length) { throw 'Extracted Inno Setup entry size mismatch.' }
                $null = $expectedSizes.Remove($relative)
            }
            if ($item.Extension -ieq '.inf') {
                if ($item.Length -gt 4MB -or $infs.Count -ge 4096) { throw 'INF inventory limit exceeded.' }
                $infs.Add($item)
            }
        }
    }
    if ($null -ne $inno -and $expectedSizes.Count -ne 0) { throw 'Listed Inno Setup files were omitted.' }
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
    if ($FixtureDirectory) { Export-Arm64Fixture $FixtureDirectory }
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
