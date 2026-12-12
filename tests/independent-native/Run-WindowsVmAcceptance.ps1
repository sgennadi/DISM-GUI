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
$work = Join-Path $env:RUNNER_TEMP ('IndependentVm-' + [Guid]::NewGuid().ToString('N'))
$driverRoot = Join-Path $work 'drivers'
$testRoot = Join-Path $work 'tests'
$out = Join-Path $work 'runner'
New-Item -ItemType Directory -Path $work,$driverRoot,$testRoot,$out | Out-Null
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
            if ($current.Scheme -ne 'https' -or $current.UserInfo -or -not $current.IsDefaultPort -or $current.DnsSafeHost -notin $Hosts) { throw "Unexpected media download origin: $($current.DnsSafeHost)" }
            $response = $client.GetAsync($current,[Net.Http.HttpCompletionOption]::ResponseHeadersRead,$cts.Token).GetAwaiter().GetResult()
            try {
                $status = [int]$response.StatusCode
                if ($status -in 301,302,303,307,308) {
                    if ($null -eq $response.Headers.Location) { throw 'Media redirect has no location.' }
                    $current = [uri]::new($current,$response.Headers.Location)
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

function Add-VirtioFixtures {
    # Public upstream Windows 10+ attestation-signed packages. Never install
    # a certificate, MSI, EXE, driver or test-signing setting into the host.
    $iso = Join-Path $work 'virtio-win.iso'
    $hash = Receive-OfficialMedia 'https://fedorapeople.org/groups/virt/virtio-win/direct-downloads/stable-virtio/virtio-win.iso' $iso @('fedorapeople.org') 2147483648
    $report.DriverSources += "Upstream virtio-win ISO SHA256=$hash"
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
                if ($infs.Count -eq 0 -or $cats.Count -eq 0 -or -not $used.Add($package.Name)) { continue }
                $valid = @($cats | Where-Object { (Get-AuthenticodeSignature -LiteralPath $_.FullName).Status -eq 'Valid' })
                if ($valid.Count -eq 0) { continue }
                $destination = Join-Path $driverRoot ('virtio-' + $package.Name)
                Copy-Item -LiteralPath $folder -Destination $destination -Recurse
                $count++
                if ($count -ge 16) { return }
            }
        }
        $report.Notes += "Public virtio package folders copied: $count"
    } finally {
        Dismount-DiskImage -ImagePath $iso -ErrorAction SilentlyContinue | Out-Null
        Remove-Item -LiteralPath $iso -Force -ErrorAction SilentlyContinue
    }
}

function Invoke-RealImage([string]$Source,[int]$Index,[string]$Kind) {
    $caseRoot = Join-Path $testRoot ($Kind + '-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $caseRoot | Out-Null
    $case = [ordered]@{ Kind=$Kind; Index=$Index; SourceSha256=(Get-FileHash -LiteralPath $Source -Algorithm SHA256).Hash; Status='RUNNING'; Coverage=@(); OriginalUnchanged=$false; ExitCode=$null }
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
        $case.OriginalUnchanged = ((Get-FileHash -LiteralPath $Source -Algorithm SHA256).Hash -eq $case.SourceSha256)
        if ($case.ExitCode -ne 0 -or -not $case.OriginalUnchanged -or $text -notmatch 'PASS: committed driver verified after remount; original WIM unchanged\.') { throw "Real $Kind integration failed or was not verified." }
        $case.Coverage = @([regex]::Matches($text,'PASS: real scenario (CopyINF|IncludeNeeds|SinglePackage) \|') | ForEach-Object { $_.Groups[1].Value } | Select-Object -Unique)
        if ($case.Coverage.Count -eq 0) { throw 'No completed driver scenario.' }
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
    # The public driver fixture supplements Azure-specific installed packages
    # which may already be in a target image or require unavailable dependencies.
    try { Add-VirtioFixtures } catch { $report.Notes += ('Public driver fixture: ' + $_.Exception.Message) }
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

    if ($arch -eq 'x64') {
        # Official Microsoft Evaluation Center English ISO link. Do not install
        # Windows or upload Microsoft media. The downloaded SHA is evidence of
        # fixture identity, not a separately published Microsoft checksum.
        $iso = Join-Path $work 'server2025-evaluation.iso'
        $install = Join-Path $work 'install.wim'
        try {
            $free = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($work)).AvailableFreeSpace
            if ($free -lt 20GB) { throw 'BLOCKED: less than 20 GiB available for full Windows evaluation media.' }
            $hash = Receive-OfficialMedia 'https://go.microsoft.com/fwlink/?clcid=0x409&country=us&culture=en-us&linkid=2345730' $iso @('go.microsoft.com','software-static.download.prss.microsoft.com','software.download.prss.microsoft.com','software-download.microsoft.com','download.microsoft.com','www.microsoft.com','aka.ms') 12884901888
            $report.Notes += "Microsoft Server evaluation ISO SHA256=$hash"
            try {
                $root = Get-IsoRoot $iso
                $source = Join-Path $root 'sources\install.wim'
                if (-not (Test-Path -LiteralPath $source -PathType Leaf)) { throw 'Evaluation ISO has no standalone install.wim.' }
                Copy-Item -LiteralPath $source -Destination $install
                $metadata = Get-WindowsImage -ImagePath $install -Index 2
                if ($null -eq $metadata) { throw 'Full Windows WIM index 2 unavailable.' }
            } finally {
                Dismount-DiskImage -ImagePath $iso -ErrorAction SilentlyContinue | Out-Null
                Remove-Item -LiteralPath $iso -Force -ErrorAction SilentlyContinue
            }
            Invoke-RealImage $install 2 'FullWindows'
        } catch {
            $report.Notes += ('Full Windows fixture: ' + $_.Exception.Message)
        } finally {
            Remove-Item -LiteralPath $install,$iso -Force -ErrorAction SilentlyContinue
        }
    } else {
        $report.Notes += 'Full ARM64 Windows install.wim is not provisioned by this workflow; ARM64 WinRE/WinPE is tested if available.'
    }

    $passed = @($report.Images | Where-Object Status -eq 'PASS')
    $failed = @($report.Images | Where-Object Status -eq 'FAIL')
    $missing = @(@('SinglePackage','IncludeNeeds','CopyINF') | Where-Object { $_ -notin $report.Coverage })
    if ($missing.Count) { $report.Notes += ('Real signed scenario coverage missing: ' + ($missing -join ', ')) }
    if ($failed.Count) { $report.Result = 'FAIL_REAL_SERVICING' }
    elseif ($passed.Count -eq 0) { $report.Result = 'BLOCKED_NO_REAL_TEST_PASSED' }
    elseif ($missing.Count -or ($arch -eq 'x64' -and -not @($passed | Where-Object Kind -eq 'FullWindows').Count) -or $arch -eq 'arm64') { $report.Result = 'PARTIAL_REAL_SERVICING' }
    else { $report.Result = 'PASS_REAL_WINDOWS_SERVICING'; $exitCode = 0 }
} catch {
    $report.Result = 'BLOCKED_OR_FAILED'
    $report.Notes += $_.Exception.Message
    Write-Host $_.Exception.Message
} finally {
    Save-Report
    Write-Host ('VM acceptance: ' + $report.Result)
}
# Missing real-media scenarios are not silently green.
exit $exitCode
