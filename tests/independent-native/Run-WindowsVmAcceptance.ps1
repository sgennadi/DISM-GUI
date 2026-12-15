[CmdletBinding()]
param([Parameter(Mandatory)][string]$ReportDirectory)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$PSNativeCommandUseErrorActionPreference = $false
# Every write is confined to the disposable runner workspace; only exported
# driver packages and copies of genuine Microsoft Windows media are serviced.
$reportPath = [IO.Path]::GetFullPath($ReportDirectory)
New-Item -ItemType Directory -Path $reportPath -Force | Out-Null
# Short local workspace avoids making mounted DriverStore paths needlessly long.
$work = Join-Path ([IO.Path]::GetPathRoot($env:RUNNER_TEMP)) ('DG-' + [Guid]::NewGuid().ToString('N').Substring(0,12))
$driverRoot = Join-Path $work 'drivers'
$testRoot = Join-Path $work 't'
$out = Join-Path $work 'runner'
if (Test-Path -LiteralPath $work) { throw 'Unique VM workspace unexpectedly exists.' }
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
try {
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true,$false)
    foreach ($sid in @($identity.User,[Security.Principal.SecurityIdentifier]::new('S-1-5-18'),[Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))) {
        $rule = [Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow')
        $acl.AddAccessRule($rule)
    }
    [IO.FileSystemAclExtensions]::CreateDirectory($acl,$work) | Out-Null
} finally { $identity.Dispose() }
New-Item -ItemType Directory -Path $driverRoot,$testRoot,$out | Out-Null
$arch = $env:TEST_ARCH
$report = [ordered]@{
    Commit = $env:GITHUB_SHA
    Runner = $env:RUNNER_OS
    OS = [Environment]::OSVersion.VersionString
    HostArchitecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
    TestArchitecture = $arch
    Elevated = $false
    ExportedPackages = 0
    DriverSources = @()
    Images = @()
    Coverage = @()
    Result = 'INCOMPLETE'
    Notes = @()
}
$exitCode = 1

function Save-Report {
    $report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $reportPath 'vm-acceptance.json') -Encoding utf8
}

function Receive-OfficialMedia([string]$Uri, [string]$Destination, [string[]]$Hosts, [long]$Limit) {
    # TLS and an explicit redirect host allowlist; no registration, credentials
    # or external executable is downloaded or run. Record the exact byte hash.
    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $client = [Net.Http.HttpClient]::new($handler)
    $client.Timeout = [TimeSpan]::FromMinutes(20)
    $cts = [Threading.CancellationTokenSource]::new([TimeSpan]::FromMinutes(20))
    try {
        $current = [uri]$Uri
        for ($i=0; $i -le 8; $i++) {
            if ($current.Scheme -ne 'https' -or $current.UserInfo -or -not $current.IsDefaultPort -or $current.DnsSafeHost -notin $Hosts) {
                throw "Unexpected media download origin: scheme=$($current.Scheme); host=$($current.DnsSafeHost); port=$($current.Port); credentials=$([bool]$current.UserInfo); allowedHosts=$($Hosts -join ',')"
            }
            $response = $client.GetAsync($current,[Net.Http.HttpCompletionOption]::ResponseHeadersRead,$cts.Token).GetAwaiter().GetResult()
            try {
                $status = [int]$response.StatusCode
                if ($status -in 301,302,303,307,308) {
                    if ($null -eq $response.Headers.Location) { throw 'Media redirect has no location.' }
                    $next = [uri]::new($current,$response.Headers.Location)
                    # Fedora's versioned archive aliases can advertise an
                    # absolute http Location. Never make a plaintext request:
                    # only upgrade this narrowly recognized same-host path
                    # to TLS, from an already authenticated HTTPS response.
                    if ($current.Scheme -ceq 'https' -and $current.DnsSafeHost -ieq 'fedorapeople.org' -and
                        $next.Scheme -ceq 'http' -and $next.DnsSafeHost -ieq 'fedorapeople.org' -and
                        $next.IsDefaultPort -and -not $next.UserInfo -and -not $next.Query -and -not $next.Fragment -and
                        $next.AbsolutePath -cmatch '^/groups/virt/virtio-win/direct-downloads/archive-virtio/virtio-win-[0-9]+\.[0-9]+\.[0-9]+-[0-9]+/virtio-win(?:-[0-9]+\.[0-9]+\.[0-9]+)?\.iso$') {
                        $builder = [UriBuilder]::new($next)
                        $builder.Scheme = 'https'
                        $builder.Port = -1
                        $next = $builder.Uri
                        Write-Host 'Fedora archive Location upgraded to HTTPS; no HTTP request sent.'
                    }
                    $current = $next
                    continue
                }
                $response.EnsureSuccessStatusCode() | Out-Null
                $length = $response.Content.Headers.ContentLength
                if ($null -ne $length -and ($length -lt 65536 -or $length -gt $Limit)) { throw "Unexpected media length: $length" }
                $bodyStream = $response.Content.ReadAsStreamAsync($cts.Token).GetAwaiter().GetResult()
                try {
                    $output = [IO.FileStream]::new($Destination,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
                    try {
                        $buffer = [byte[]]::new(1048576)
                        $total = 0L
                        while (($count = $bodyStream.ReadAsync($buffer,0,$buffer.Length,$cts.Token).GetAwaiter().GetResult()) -gt 0) {
                            $total += $count
                            if ($total -gt $Limit) { throw 'Media exceeds download limit.' }
                            $output.Write($buffer,0,$count)
                        }
                        if ($total -lt 65536 -or ($null -ne $length -and $total -ne $length)) { throw 'Incomplete media download.' }
                        $output.Flush($true)
                    } finally { $output.Dispose() }
                } finally { $bodyStream.Dispose() }
                Write-Host "Downloaded official media: $($current.DnsSafeHost) | $total bytes"
                return (Get-FileHash -LiteralPath $Destination -Algorithm SHA256).Hash
            } finally { $response.Dispose() }
        }
        throw 'Too many media redirects.'
    } finally {
        $cts.Dispose()
        $client.Dispose()
        $handler.Dispose()
    }
}

function Get-IsoRoot([string]$Iso) {
    $disk = Mount-DiskImage -ImagePath $Iso -Access ReadOnly -PassThru
    $volumes = @($disk | Get-Volume | Where-Object { $_.DriveLetter })
    if ($volumes.Count -ne 1) { throw 'Expected one readable ISO volume.' }
    return ($volumes[0].DriveLetter + ':\')
}

function Export-InstalledPackages {
    $entries = @(Get-WindowsDriver -Online | Where-Object { -not $_.Inbox -and $_.Driver -match '^oem[0-9]+\.inf$' })
    $prioritized = @($entries | Sort-Object @{Expression={
        try { if (Select-String -LiteralPath $_.OriginalFileName -Pattern '^\s*CopyINF\s*=' -Quiet) { 0 } elseif (Select-String -LiteralPath $_.OriginalFileName -Pattern '^\s*(Include|Needs)\s*=' -Quiet) { 1 } else { 2 } }
        catch { 3 }
    }},Driver | Select-Object -First 32)
    foreach ($entry in $prioritized) {
        $destination = Join-Path $driverRoot $entry.Driver
        New-Item -ItemType Directory -Path $destination | Out-Null
        & "$env:windir\System32\pnputil.exe" /export-driver $entry.Driver $destination 2>&1 | Out-Host
        if ($LASTEXITCODE -eq 0 -and @(Get-ChildItem -LiteralPath $destination -Recurse -File -Filter '*.inf').Count -gt 0) {
            $report.ExportedPackages++
        }
    }
    if ($report.ExportedPackages -gt 0) { $report.DriverSources += 'Exported real third-party packages from VM Driver Store' }
}

# pnputil exports each signed package separately. For the known CopyINF pair
# observed on the x64 runner, reproduce the companion layout without changing
# any INF, CAT, or payload bytes. No new signing or driver installation.
function Add-ExportedCopyInfFixture {
    $primary = @(Get-ChildItem -LiteralPath $driverRoot -Recurse -File -Filter 'muxp.inf')
    $companion = @(Get-ChildItem -LiteralPath $driverRoot -Recurse -File -Filter 'mux_mp.inf')
    if ($primary.Count -ne 1 -or $companion.Count -ne 1) {
        $report.Notes += 'CopyINF muxp/mux_mp fixture not uniquely available from host export.'
        return
    }
    if (-not (Select-String -LiteralPath $primary[0].FullName -Pattern '^\s*CopyINF\s*=.*mux_mp\.inf' -Quiet)) {
        $report.Notes += 'Exported muxp INF does not declare the expected CopyINF companion.'
        return
    }
    if ($primary[0].DirectoryName -eq $companion[0].DirectoryName) { return }
    $destination = Join-Path $driverRoot 'copyinf-mux-pair'
    if (Test-Path -LiteralPath $destination) { throw 'CopyINF fixture destination already exists.' }
    New-Item -ItemType Directory -Path $destination | Out-Null
    $complete = $false
    try {
        foreach ($folder in @($primary[0].DirectoryName,$companion[0].DirectoryName)) {
            foreach ($file in @(Get-ChildItem -LiteralPath $folder -Recurse -File)) {
                if (($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Exported CopyINF payload is a reparse point.' }
                $relative = [IO.Path]::GetRelativePath($folder,$file.FullName)
                $target = [IO.Path]::GetFullPath((Join-Path $destination $relative))
                if (-not $target.StartsWith($destination + '\',[StringComparison]::OrdinalIgnoreCase)) { throw 'CopyINF fixture path escaped its directory.' }
                $sourceHash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
                if (Test-Path -LiteralPath $target -PathType Leaf) {
                    if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $sourceHash) { throw "Conflicting exported companion file: $relative" }
                } else {
                    New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
                    [IO.File]::Copy($file.FullName,$target,$false)
                    if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $sourceHash) { throw "CopyINF fixture fingerprint mismatch: $relative" }
                }
            }
        }
        $complete = $true
        $report.DriverSources += 'Byte-identical exported muxp/mux_mp CopyINF companion fixture'
        Write-Host 'Prepared genuine exported CopyINF companion fixture; production CAT audits still required.'
    } finally {
        if (-not $complete) { Remove-Item -LiteralPath $destination -Recurse -Force }
    }
}

function Add-VirtioFixtures {
    # Public upstream Windows 10+ attestation-signed packages. Never install
    # a certificate, MSI, EXE, driver or test-signing setting into the host.
    $iso = Join-Path $work 'virtio-win.iso'
    $uri = 'https://fedorapeople.org/groups/virt/virtio-win/direct-downloads/stable-virtio/virtio-win.iso'
    try {
        $hash = Receive-OfficialMedia -Uri $uri -Destination $iso -Hosts @('fedorapeople.org') -Limit 2147483648
    } catch {
        $report.Notes += ('Stable virtio alias: ' + $_.Exception.Message)
        if (Test-Path -LiteralPath $iso -PathType Leaf) { Remove-Item -LiteralPath $iso -Force }
        # A directly addressed upstream archive avoids redirect-dependent
        # failures. This is a fallback fixture, not a claim of newest media.
        $uri = 'https://fedorapeople.org/groups/virt/virtio-win/direct-downloads/archive-virtio/virtio-win-0.1.285-1/virtio-win-0.1.285.iso'
        $hash = Receive-OfficialMedia -Uri $uri -Destination $iso -Hosts @('fedorapeople.org') -Limit 2147483648
    }
    $report.DriverSources += "Upstream virtio-win ISO $uri SHA256=$hash"
    try {
        $root = Get-IsoRoot $iso
        $platform = if ($arch -eq 'x64') { 'amd64' } else { 'arm64' }
        $used = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        $count = 0
        foreach ($os in @('w11','2k25','2k22','w10')) {
            foreach ($package in @(Get-ChildItem -LiteralPath $root -Directory)) {
                $folder = Join-Path $package.FullName "$os\$platform"
                if (-not (Test-Path -LiteralPath $folder -PathType Container)) { continue }
                $infs = @(Get-ChildItem -LiteralPath $folder -File -Filter '*.inf')
                $cats = @(Get-ChildItem -LiteralPath $folder -File -Filter '*.cat')
                if ($infs.Count -eq 0 -or $cats.Count -eq 0 -or $used.Contains($package.Name)) { continue }
                $valid = @($cats | Where-Object { (Get-AuthenticodeSignature -LiteralPath $_.FullName).Status -eq 'Valid' })
                if ($valid.Count -eq 0) { continue }
                $null = $used.Add($package.Name)
                $destination = Join-Path $driverRoot ('virtio-' + $package.Name)
                Copy-Item -LiteralPath $folder -Destination $destination -Recurse
                $count++
                if ($count -ge 16) {
                    $report.Notes += "Public virtio package folders copied: $count (bounded fixture limit)"
                    return
                }
            }
        }
        $report.Notes += "Public virtio package folders copied: $count"
    } finally {
        Dismount-DiskImage -ImagePath $iso -ErrorAction SilentlyContinue | Out-Null
        Remove-Item -LiteralPath $iso -Force -ErrorAction SilentlyContinue
    }
}


# Discover additional genuine CopyINF groups from a bounded snapshot of the
# exported OEM and official-media package directories. This is only fixture
# preparation, not the production SetupAPI dependency resolver or trust gate.
# Only literal bare INF names are reconstructed: macros, continuations,
# relative subpaths and ambiguous packages are deliberately left to the
# actual production parser. No INF or CAT bytes are rewritten.
function Add-DiscoveredCopyInfFixtures {
    $all = @(Get-ChildItem -LiteralPath $driverRoot -Recurse -File -Filter '*.inf' | Select-Object -First 513)
    if ($all.Count -gt 512) { throw 'CopyINF discovery input exceeds 512 INF files.' }
    $byName = @{}
    $references = @{}
    foreach ($inf in $all) {
        if ($inf.Length -lt 1 -or $inf.Length -gt 16777216 -or ($inf.Attributes -band [IO.FileAttributes]::ReparsePoint)) { continue }
        if (-not $byName.ContainsKey($inf.Name)) { $byName[$inf.Name] = [Collections.Generic.List[IO.FileInfo]]::new() }
        $byName[$inf.Name].Add($inf)
        $declared = @(Select-String -LiteralPath $inf.FullName -Pattern '^\s*CopyINF\s*=')
        if ($declared.Count -eq 0) {
            $references[$inf.FullName] = [string[]]@()
            continue
        }
        $refs = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        $supported = $true
        foreach ($match in $declared) {
            # The narrow grammar cannot misinterpret strings or nested paths.
            $line = ($match.Line -replace '^\s*CopyINF\s*=\s*','') -replace ';.*$',''
            foreach ($raw in $line.Split(',')) {
                $name = $raw.Trim().Trim('"')
                if ($name -cnotmatch '^[A-Za-z0-9_.-]+\.inf$' -or $name -match '^\.' -or $name.Length -gt 120) {
                    $supported = $false
                    break
                }
                $null = $refs.Add($name)
            }
            if (-not $supported -or $refs.Count -gt 128) { $supported = $false; break }
        }
        if ($supported -and $refs.Count -gt 0) { $references[$inf.FullName] = [string[]]@($refs) }
        $report.Notes += "CopyINF discovery candidate: $($inf.Name); literal=$supported; refs=$($refs -join ',')"
    }

    $created = 0
    $attempts = 0
    foreach ($primary in $all) {
        if (-not $references.ContainsKey($primary.FullName) -or $references[$primary.FullName].Count -eq 0) { continue }
        if ($attempts -ge 12 -or $created -ge 4) { break }
        $attempts++
        try {
            $queue = [Collections.Generic.Queue[IO.FileInfo]]::new()
            $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            $folders = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            $queue.Enqueue($primary)
            while ($queue.Count -gt 0) {
                $node = $queue.Dequeue()
                if (-not $seen.Add($node.FullName)) { continue }
                if ($seen.Count -gt 32) { throw 'CopyINF graph exceeds fixture limit.' }
                if (-not $references.ContainsKey($node.FullName)) { throw "Unsupported CopyINF syntax: $($node.Name)" }
                $null = $folders.Add($node.DirectoryName)
                foreach ($reference in $references[$node.FullName]) {
                    if (-not $byName.ContainsKey($reference)) { throw "Missing companion: $reference" }
                    $matches = @($byName[$reference])
                    $local = @($matches | Where-Object { $_.DirectoryName -ieq $node.DirectoryName })
                    if ($local.Count -eq 1) { $queue.Enqueue($local[0]) }
                    elseif ($matches.Count -eq 1) { $queue.Enqueue($matches[0]) }
                    else { throw "Ambiguous companion: $reference" }
                }
            }
            if ($folders.Count -le 1) {
                $report.Notes += "CopyINF candidate already has colocated companions: $($primary.Name)"
                continue
            }

            $destination = Join-Path $driverRoot ('copyinf-discovered-' + [guid]::NewGuid().ToString('N').Substring(0,12))
            New-Item -ItemType Directory -Path $destination | Out-Null
            $complete = $false
            try {
                $fileCount = 0
                $bytes = 0L
                foreach ($folder in $folders) {
                    $entries = @(Get-ChildItem -LiteralPath $folder -Recurse -Force | Select-Object -First 2049)
                    if ($entries.Count -gt 2048) { throw 'CopyINF source folder exceeds fixture entry limit.' }
                    foreach ($entry in $entries) {
                        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Reparse point in CopyINF fixture source.' }
                        if ($entry.PSIsContainer) { continue }
                        $fileCount++
                        $bytes += $entry.Length
                        if ($fileCount -gt 2048 -or $bytes -gt 536870912) { throw 'CopyINF fixture size limit exceeded.' }
                        $relative = [IO.Path]::GetRelativePath($folder,$entry.FullName)
                        $target = [IO.Path]::GetFullPath((Join-Path $destination $relative))
                        if (-not $target.StartsWith($destination + '\',[StringComparison]::OrdinalIgnoreCase)) { throw 'CopyINF fixture escaped its root.' }
                        $sourceHash = (Get-FileHash -LiteralPath $entry.FullName -Algorithm SHA256).Hash
                        if (Test-Path -LiteralPath $target -PathType Leaf) {
                            if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -cne $sourceHash) { throw "Conflicting companion payload: $relative" }
                        } else {
                            New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
                            [IO.File]::Copy($entry.FullName,$target,$false)
                            if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -cne $sourceHash) { throw "CopyINF fixture payload hash mismatch: $relative" }
                        }
                    }
                }
                $complete = $true
                $created++
                $report.DriverSources += "Byte-identical discovered CopyINF layout: $($primary.Name); packages=$($seen.Count)"
                Write-Host "Prepared discovered CopyINF layout: $($primary.Name); independent production audits still required."
            } finally {
                if (-not $complete) { Remove-Item -LiteralPath $destination -Recurse -Force }
            }
        } catch {
            $report.Notes += "CopyINF discovery $($primary.Name): $($_.Exception.Message)"
        }
    }
    $report.Notes += "Additional CopyINF layouts created: $created; candidates inspected: $attempts"
}

function Add-Arm64OemFixtures {
    # Keep the discovery process and its native-command preferences separate.
    # Expose the reviewed package folders to the scan only after full success.
    $pending = Join-Path $work 'pending-oem'
    $discovery = Join-Path $reportPath 'oem'
    & (Join-Path $PSHOME 'pwsh.exe') -NoProfile -NonInteractive -File (Join-Path $PSScriptRoot 'Find-Arm64OemCopyInf.ps1') -ReportDirectory $discovery -FixtureDirectory $pending
    if ($LASTEXITCODE -ne 0) { throw 'ARM64 OEM preparation failed. See oem-copyinf-discovery.json.' }
    $evidence = Get-Content -LiteralPath (Join-Path $discovery 'oem-copyinf-discovery.json') -Raw | ConvertFrom-Json
    if ($evidence.Commit -cne $env:GITHUB_SHA -or $evidence.Result -cne 'CANDIDATES_FOUND_NOT_SERVICED' -or
        $evidence.FixtureFolders.Count -ne 3 -or $evidence.ServicingVerified) { throw 'Incomplete OEM handoff.' }
    [IO.Directory]::Move($pending,(Join-Path $driverRoot 'oem-lenovo'))
    $report.DriverSources += "Lenovo ARM64 $($evidence.Package) SHA256=$($evidence.ActualSha256)"
}

function Invoke-RealImage([string]$Source,[int]$Index,[string]$Kind) {
    $caseRoot = Join-Path $testRoot ($Kind.Substring(0,1) + '-' + [Guid]::NewGuid().ToString('N').Substring(0,8))
    New-Item -ItemType Directory -Path $caseRoot | Out-Null
    $case = [ordered]@{ Kind=$Kind; Index=$Index; SourceSha256=(Get-FileHash -LiteralPath $Source -Algorithm SHA256).Hash; Status='RUNNING'; Coverage=@(); VerifiedCopyInf=@(); OriginalUnchanged=$false; ExitCode=$null }
    $report.Images += $case
    Save-Report
    try {
        $exe = Join-Path $out 'NativeSmoke.exe'
        & $exe --offline-driver-auto-test $Source $Index $driverRoot $caseRoot 2>&1 | Out-Host
        $case.ExitCode = $LASTEXITCODE
        $logs = @(Get-ChildItem -LiteralPath $caseRoot -Directory | ForEach-Object { Join-Path $_.FullName 'report.txt' } | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf })
        if ($logs.Count -ne 1) { throw 'Expected a single actual native servicing report.' }
        $text = Get-Content -LiteralPath $logs[0] -Raw
        Copy-Item -LiteralPath $logs[0] -Destination (Join-Path $reportPath ($Kind + '.txt'))
        # Retain only bounded diagnostic logs, not the mounted image or drivers.
        $diagnosticRoot = Split-Path -Parent $logs[0]
        foreach ($file in @(Get-ChildItem -LiteralPath $diagnosticRoot -File | Where-Object { $_.Name -match '^(api|cli)-(all|oem)\.(log|txt)$' })) {
            Get-Content -LiteralPath $file.FullName -Tail 4000 | Set-Content -LiteralPath (Join-Path $reportPath ($Kind + '-' + $file.Name)) -Encoding utf8
        }
        if ($case.ExitCode -ne 0) {
            $systemLog = Join-Path $env:windir 'Logs\DISM\dism.log'
            if (Test-Path -LiteralPath $systemLog -PathType Leaf) {
                Get-Content -LiteralPath $systemLog -Tail 4000 | Set-Content -LiteralPath (Join-Path $reportPath ($Kind + '-system-dism-tail.log')) -Encoding utf8
            }
        }
        $case.OriginalUnchanged = ((Get-FileHash -LiteralPath $Source -Algorithm SHA256).Hash -eq $case.SourceSha256)
        if ($case.ExitCode -ne 0 -or -not $case.OriginalUnchanged -or $text -notmatch 'PASS: committed driver verified after remount; original WIM unchanged\.') { throw "Real $Kind integration failed or was not verified." }
        $case.Coverage = @([regex]::Matches($text,'PASS: real scenario (CopyINF|IncludeNeeds|SinglePackage) \|') | ForEach-Object { $_.Groups[1].Value } | Select-Object -Unique)
        if ($case.Coverage.Count -eq 0) { throw 'No completed driver scenario.' }
        $case.VerifiedCopyInf = @([regex]::Matches($text,'(?m)^\S+ PASS: real scenario CopyINF \| ([^\r\n]+)\r?$') | ForEach-Object { $_.Groups[1].Value })
        if ($case.VerifiedCopyInf.Count) { Write-Host "Persisted CopyINF on $Kind ($arch): $($case.VerifiedCopyInf -join ', ')" }
        $report.Coverage = @($report.Coverage + $case.Coverage | Select-Object -Unique)
        $case.Status = 'PASS'
    } catch {
        $case.Status = 'FAIL'
        $report.Notes += $_.Exception.Message
        Write-Host $_.Exception.Message
    } finally { Save-Report }
}

try {
    if ($arch -notin @('x64','arm64') -or $report.HostArchitecture.ToLowerInvariant() -ne $arch) { throw 'Unexpected VM architecture.' }
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try { $report.Elevated = [Security.Principal.WindowsPrincipal]::new($identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) } finally { $identity.Dispose() }
    if (-not $report.Elevated) { throw 'BLOCKED: VM does not provide elevated servicing context.' }
    Import-Module Dism -ErrorAction Stop
    dotnet publish tests/independent-native/NativeSmoke.vbproj -c Release -r "win-$arch" --self-contained true -o $out
    if ($LASTEXITCODE -ne 0) { throw 'Independent native test runner build failed.' }
    try { Export-InstalledPackages } catch { $report.Notes += ('Host export: ' + $_.Exception.Message) }
    try { Add-ExportedCopyInfFixture } catch { $report.Notes += ('CopyINF fixture: ' + $_.Exception.Message) }
    # The public driver fixture supplements Azure-specific installed packages
    # which may already be in a target image or require unavailable dependencies.
    try { Add-VirtioFixtures } catch { $report.Notes += ('Public driver fixture: ' + $_.Exception.Message) }
    try { Add-DiscoveredCopyInfFixtures } catch { $report.Notes += ('Generic CopyINF discovery: ' + $_.Exception.Message) }
    # OEM companion layouts are already complete. Do not mix them into
    # the generic discovery/reconstruction pass for host exports.
    if ($arch -eq 'arm64') {
        try { Add-Arm64OemFixtures } catch { $report.Notes += ('ARM64 OEM fixture: ' + $_.Exception.Message) }
    }
    if (@(Get-ChildItem -LiteralPath $driverRoot -Recurse -File -Filter '*.inf').Count -eq 0) { throw 'BLOCKED: no real OEM INF fixtures available.' }
    Save-Report
    $platform = if ($arch -eq 'x64') { 'amd64' } else { 'arm64' }
    $kit = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Windows Kits\10\Assessment and Deployment Kit\Windows Preinstallation Environment'
    $images = @(
        (Join-Path $env:windir 'System32\Recovery\Winre.wim'),
        'C:\Recovery\WindowsRE\Winre.wim',
        (Join-Path $kit "$platform\en-us\winpe.wim"),
        (Join-Path $kit "$platform\winpe.wim")
    )
    $recoveryTested = $false
    foreach ($image in $images) {
        if (-not (Test-Path -LiteralPath $image -PathType Leaf)) { continue }
        $local = Join-Path $work 'recovery.wim'
        try {
            Copy-Item -LiteralPath $image -Destination $local -ErrorAction Stop
            $null = Get-WindowsImage -ImagePath $local -Index 1
            $kind = if ([IO.Path]::GetFileName($image) -ieq 'winre.wim') { 'WinRE' } else { 'WinPE' }
            Invoke-RealImage $local 1 $kind
            $recoveryTested = $true
            break
        } catch {
            $report.Notes += ('Recovery fixture: ' + $_.Exception.Message)
        } finally { Remove-Item -LiteralPath $local -Force -ErrorAction SilentlyContinue }
    }
    if (-not $recoveryTested) { $report.Notes += 'No usable genuine WinRE/WinPE WIM preinstalled on this VM.' }

    if ($arch -in @('x64','arm64')) {
        # Public Microsoft Evaluation Center media: Server 2025 on x64;
        # Windows 11 IoT Enterprise LTSC 2024 evaluation on ARM64.
        # Never boot or install it. Record fixture hash; it is not an
        # independently verified published checksum.
        $mediaUri = if ($arch -eq 'x64') { 'https://go.microsoft.com/fwlink/?clcid=0x409&country=us&culture=en-us&linkid=2345730' } else { 'https://go.microsoft.com/fwlink/?linkid=2269595&clcid=0x409&culture=en-us&country=us' }
        $index = if ($arch -eq 'x64') { 2 } else { 1 }
        $iso = Join-Path $work 'evaluation.iso'
        $install = Join-Path $work 'install.wim'
        $boot = Join-Path $work 'boot.wim'
        $bootIndex = 0
        try {
            $free = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($work)).AvailableFreeSpace
            if ($free -lt 20GB) { throw 'BLOCKED: less than 20 GiB available for full Windows evaluation media.' }
            $hash = Receive-OfficialMedia $mediaUri $iso @('go.microsoft.com','software-static.download.prss.microsoft.com','software.download.prss.microsoft.com','software-download.microsoft.com','download.microsoft.com','www.microsoft.com','aka.ms') 12884901888
            $report.Notes += "Microsoft $arch evaluation ISO SHA256=$hash"
            try {
                $root = Get-IsoRoot $iso
                $source = Join-Path $root 'sources\install.wim'
                if (-not (Test-Path -LiteralPath $source -PathType Leaf)) { throw 'Evaluation ISO has no standalone install.wim.' }
                Copy-Item -LiteralPath $source -Destination $install
                $metadata = Get-WindowsImage -ImagePath $install -Index $index
                if ($null -eq $metadata) { throw "Full Windows WIM index $index unavailable." }
                $actualArch = [string]$metadata.Architecture
                if (($arch -eq 'arm64' -and $actualArch -notin @('12','arm64','aarch64')) -or ($arch -eq 'x64' -and $actualArch -notin @('9','amd64','x64'))) { throw "Unexpected evaluation WIM architecture: $actualArch" }
                Write-Host "Evaluation image: $($metadata.ImageName), architecture=$actualArch, index=$index"
                # Use genuine Setup WinPE from the same official ISO, including
                # ARM64 where the hosted VM has no readable recovery WIM.
                $bootSource = Join-Path $root 'sources\boot.wim'
                if (Test-Path -LiteralPath $bootSource -PathType Leaf) {
                    try {
                        Copy-Item -LiteralPath $bootSource -Destination $boot
                        $bootImages = @(Get-WindowsImage -ImagePath $boot)
                        $candidateIndex = if ($bootImages.Count -ge 2) { 2 } else { 1 }
                        $bootMetadata = Get-WindowsImage -ImagePath $boot -Index $candidateIndex
                        $bootArch = [string]$bootMetadata.Architecture
                        if (($arch -eq 'arm64' -and $bootArch -notin @('12','arm64','aarch64')) -or ($arch -eq 'x64' -and $bootArch -notin @('9','amd64','x64'))) { throw "Unexpected boot WIM architecture: $bootArch" }
                        $bootIndex = $candidateIndex
                        Write-Host "Evaluation boot.wim: $($bootMetadata.ImageName), architecture=$bootArch, index=$bootIndex"
                    } catch { $report.Notes += ('Setup WinPE fixture: ' + $_.Exception.Message) }
                } else { $report.Notes += 'Evaluation ISO has no standalone boot.wim.' }
            } finally {
                Dismount-DiskImage -ImagePath $iso -ErrorAction SilentlyContinue | Out-Null
                Remove-Item -LiteralPath $iso -Force -ErrorAction SilentlyContinue
            }
            Invoke-RealImage $install $index 'FullWindows'
            Remove-Item -LiteralPath $install -Force -ErrorAction SilentlyContinue
            if ($bootIndex -gt 0) { Invoke-RealImage $boot $bootIndex 'SetupWinPE' }
        } catch {
            $report.Notes += ('Full Windows fixture: ' + $_.Exception.Message)
        } finally {
            Remove-Item -LiteralPath $install,$boot,$iso -Force -ErrorAction SilentlyContinue
        }
    }

    $passed = @($report.Images | Where-Object Status -eq 'PASS')
    $failed = @($report.Images | Where-Object Status -eq 'FAIL')
    $missing = @(@('SinglePackage','IncludeNeeds','CopyINF') | Where-Object { $_ -notin $report.Coverage })
    if ($missing.Count) { $report.Notes += ('Real signed scenario coverage missing: ' + ($missing -join ', ')) }
    $missingCopyInf = @('FullWindows','SetupWinPE' | Where-Object {
        $kind = $_
        -not @($passed | Where-Object { $_.Kind -eq $kind -and $_.VerifiedCopyInf.Count -gt 0 }).Count
    })
    if ($missingCopyInf.Count) { $report.Notes += ('Missing persisted CopyINF on: ' + ($missingCopyInf -join ', ')) }
    if ($failed.Count) { $report.Result = 'FAIL_REAL_SERVICING' }
    elseif ($passed.Count -eq 0) { $report.Result = 'BLOCKED_NO_REAL_TEST_PASSED' }
    elseif ($missing.Count -or $missingCopyInf.Count) { $report.Result = 'PARTIAL_REAL_SERVICING' }
    else { $report.Result = 'PASS_REAL_WINDOWS_SERVICING'; $exitCode = 0 }
} catch {
    $report.Result = 'BLOCKED_OR_FAILED'
    $report.Notes += $_.Exception.Message
    Write-Host $_.Exception.Message
} finally {
    Save-Report
    foreach ($note in $report.Notes) { Write-Host ('VM note: ' + $note) }
    Write-Host ('VM acceptance: ' + $report.Result)
}
# Missing real-media scenarios are not silently green.
exit $exitCode
