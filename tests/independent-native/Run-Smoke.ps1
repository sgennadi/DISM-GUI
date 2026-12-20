$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$work = Join-Path $env:RUNNER_TEMP ('native-smoke-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
$zipName = "wimlib-1.14.5-windows-$($env:PACKAGE_ARCH)-bin.zip"
$zip = Join-Path $work $zipName
Invoke-WebRequest -Uri "https://wimlib.net/downloads/$zipName" -OutFile $zip
if ((Get-FileHash -Algorithm SHA256 -LiteralPath $zip).Hash -ne $env:PACKAGE_SHA256) {
    throw 'Official wimlib package SHA-256 mismatch'
}
$distribution = Join-Path $work 'distribution'
Expand-Archive -LiteralPath $zip -DestinationPath $distribution
$dll = @(Get-ChildItem -LiteralPath $distribution -Recurse -File -Filter 'libwim-15.dll')
$cli = @(Get-ChildItem -LiteralPath $distribution -Recurse -File -Filter 'wimlib-imagex.exe')
if ($dll.Count -ne 1 -or $cli.Count -ne 1) { throw 'Unexpected upstream package layout' }
$out = Join-Path $work 'smoke'
dotnet publish tests/independent-native/NativeSmoke.vbproj -c Release -r $env:TARGET_RID --self-contained true -o $out
$native = Join-Path $out "native/$($env:TARGET_ARCH)"
New-Item -ItemType Directory -Path $native -Force | Out-Null
Get-ChildItem -LiteralPath $dll[0].DirectoryName -File -Filter '*.dll' | Copy-Item -Destination $native
$left = Join-Path $work 'left'
$right = Join-Path $work 'right'
New-Item -ItemType Directory -Path $left,$right | Out-Null
function Write-Ascii([string]$folder,[string]$name,[string]$value) {
    [IO.File]::WriteAllText((Join-Path $folder $name),$value,[Text.Encoding]::ASCII)
}
Write-Ascii $left 'data.txt' 'abc'
$nested = Join-Path $left 'nested'
New-Item -ItemType Directory -Path $nested | Out-Null
Write-Ascii $nested 'child.txt' 'nested payload'
[IO.File]::WriteAllBytes((Join-Path $left 'binary.bin'),[byte[]](0,10,13,26,255,128,10))
Write-Ascii $right 'data.txt' 'xyz'
Write-Ascii $left 'left.txt' 'left'
Write-Ascii $right 'right.txt' 'right'
Write-Ascii $left 'same.txt' 'unchanged'
Write-Ascii $right 'same.txt' 'unchanged'
Write-Ascii $left 'length.txt' '1'
Write-Ascii $right 'length.txt' '123456'
# Force several SWM parts with distinct uncompressed file resources.
for ($i = 1; $i -le 3; $i++) {
    $payload = [byte[]]::new(768 * 1024)
    [Random]::new(1400 + $i).NextBytes($payload)
    [IO.File]::WriteAllBytes((Join-Path $left "payload-$i.bin"),$payload)
}
$marker = 'UNIQUE-WIM-SMOKE-CORRUPTION-PAYLOAD-832FAE92C7B449ED'
Write-Ascii $left 'corrupt-me.txt' $marker
$wim = Join-Path $work 'fixture.wim'
& $cli[0].FullName capture $left $wim 'Left' --compress=none --check --no-acls
& $cli[0].FullName append $right $wim 'Right' --check --no-acls --boot
$bytes = [IO.File]::ReadAllBytes($wim)
$position = [Text.Encoding]::Latin1.GetString($bytes).IndexOf($marker,[StringComparison]::Ordinal)
if ($position -lt 0) { throw 'Uncompressed payload not found in fixture' }
$bytes[$position] = $bytes[$position] -bxor 1
$corrupt = Join-Path $work 'corrupt.wim'
[IO.File]::WriteAllBytes($corrupt,$bytes)
$splitDir = Join-Path $work 'split'
New-Item -ItemType Directory -Path $splitDir | Out-Null
$swm = Join-Path $splitDir 'fixture.swm'
& $cli[0].FullName split $wim $swm 1 --check
if (@(Get-ChildItem -LiteralPath $splitDir -File -Filter '*.swm').Count -lt 2) { throw 'Split fixture did not produce multiple parts' }
# A real solid LZMS archive exercises ESD-specific resource decoding.
$esd = Join-Path $work 'fixture.esd'
& $cli[0].FullName export $wim all $esd --compress=LZMS --solid --check --boot
if (-not (Test-Path -LiteralPath $esd -PathType Leaf)) { throw 'Solid ESD fixture missing' }
& (Join-Path $out 'NativeSmoke.exe') $wim $corrupt $swm $esd
if ($LASTEXITCODE -ne 0) { throw "Native smoke failed: $LASTEXITCODE" }


# Exercise the actual published WinExe with redirected binary stdout, not just
# the console smoke harness. The runtime directory contains DLLs only.
$guiOut = Join-Path $work 'published-gui'
dotnet publish independent/DismGui.Independent.vbproj -c Release -r $env:TARGET_RID --self-contained true -p:PublishSingleFile=true -p:PublishReadyToRun=false -p:Version=1.2.3 -o $guiOut
$guiNative = Join-Path $guiOut "native/$($env:TARGET_ARCH)"
New-Item -ItemType Directory -Path $guiNative -Force | Out-Null
Get-ChildItem -LiteralPath $dll[0].DirectoryName -File -Filter '*.dll' | Copy-Item -Destination $guiNative
$guiExe = Join-Path $guiOut 'DISM GUI Independent.exe'
if (-not (Test-Path -LiteralPath $guiExe -PathType Leaf)) { throw 'Published GUI executable missing' }
if (@(Get-ChildItem -LiteralPath $guiOut -Recurse -File -Filter 'wimlib-imagex.exe').Count -ne 0) { throw 'Unwanted runtime CLI dependency' }
function Read-GuiWorker([string]$imagePath, [string]$internalPath, [bool]$expectSuccess, [string]$Executable = $guiExe) {
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = $Executable
    $info.WorkingDirectory = Split-Path -Parent $Executable
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    foreach ($arg in @('--internal-wim-stream',$imagePath,'1',$internalPath)) {
        $info.ArgumentList.Add($arg)
    }
    $process = [Diagnostics.Process]::new()
    $buffer = [IO.MemoryStream]::new()
    $process.StartInfo = $info
    try {
        if (-not $process.Start()) { throw 'Cannot launch published GUI worker' }
        $read = $process.StandardOutput.BaseStream.CopyToAsync($buffer)
        $err = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(60000)) { throw 'GUI worker timed out' }
        if (-not $read.Wait(10000) -or -not $err.Wait(10000)) { throw 'GUI worker stream timed out' }
        if ($expectSuccess -and $process.ExitCode -ne 0) { throw "GUI worker failed: $($process.ExitCode) $($err.Result)" }
        if (-not $expectSuccess -and $process.ExitCode -eq 0) { throw 'GUI worker unexpectedly succeeded' }
        return [Convert]::ToHexString($buffer.ToArray())
    } finally {
        if (-not $process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
        $buffer.Dispose()
    }
}
$before = (Get-FileHash -Algorithm SHA256 -LiteralPath $wim).Hash
$actual = Read-GuiWorker $wim '\binary.bin' $true
if ($actual -ne '000A0D1AFF800A') { throw "Published GUI worker binary mismatch: $actual" }
$null = Read-GuiWorker $wim '\missing.bin' $false
if ((Get-FileHash -Algorithm SHA256 -LiteralPath $wim).Hash -ne $before) { throw 'Published GUI worker changed the source' }
Write-Host 'PASS: Published WinExe streamed exact binary bytes with DLL-only runtime; missing file rejected; original unchanged.'


# Direct Microsoft DISM API test in the published GUI, with no CLI fallback.
function Invoke-DismInventoryWorker([string[]]$workerArgs, [bool]$expectSuccess) {
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = $guiExe
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    $info.ArgumentList.Add('--internal-dism-inventory')
    foreach ($arg in $workerArgs) { $info.ArgumentList.Add($arg) }
    $proc = [Diagnostics.Process]::new()
    $proc.StartInfo = $info
    $started = $false
    try {
        if (-not $proc.Start()) { throw 'Cannot start direct DISM API worker' }
        $started = $true
        $stdout = $proc.StandardOutput.ReadToEndAsync()
        $stderr = $proc.StandardError.ReadToEndAsync()
        if (-not $proc.WaitForExit(120000)) { throw 'Direct DISM API worker timed out' }
        if (-not $stdout.Wait(10000) -or -not $stderr.Wait(10000)) { throw 'DISM API response stream timed out' }
        if ($expectSuccess) {
            if ($proc.ExitCode -ne 0) { throw "Direct DISM API worker failed: $($proc.ExitCode) $($stderr.Result)" }
            if ([string]::IsNullOrWhiteSpace($stdout.Result)) { throw 'Missing DISM API response' }
        } else {
            if ($proc.ExitCode -eq 0 -or -not [string]::IsNullOrWhiteSpace($stdout.Result)) { throw 'Invalid DISM API request unexpectedly produced a successful report' }
            if ($stderr.Result -notmatch 'DismGetImageInfo failed \(0x[0-9A-F]{8}\)') { throw "Expected native HRESULT diagnostic: $($stderr.Result)" }
        }
        return $stdout.Result
    } finally {
        if ($started -and -not $proc.HasExited) { $proc.Kill($true); $proc.WaitForExit() }
        $proc.Dispose()
    }
}
$before = (Get-FileHash -Algorithm SHA256 -LiteralPath $wim).Hash
$report = Invoke-DismInventoryWorker @('image',$wim) $true
if ($report -notmatch '(?m)^Image count: 2\r?$' -or $report -notmatch '(?m)^Index: 1\r?\nName: Left\r?$' -or $report -notmatch '(?m)^Index: 2\r?\nName: Right\r?$') {
    throw "DISM API WIM inventory mismatch: $report"
}
$mounts = Invoke-DismInventoryWorker @('mounts') $true
if ($mounts -notmatch '(?m)^Mounted image count: [0-9]+\r?$') { throw "DISM API mounted-image inventory mismatch: $mounts" }
$null = Invoke-DismInventoryWorker @('image',(Join-Path $work 'missing.wim')) $false
$repeat = Invoke-DismInventoryWorker @('image',$wim) $true
if ($repeat -ne $report) { throw 'DISM API repeated inventory changed' }
if ((Get-FileHash -Algorithm SHA256 -LiteralPath $wim).Hash -ne $before) { throw 'DISM API changed the read-only fixture' }
Write-Host 'PASS: direct DISM API image and mounted-image inventory, native error reporting, repeat query, unchanged source.'


# Start the published GUI, not just its console/native worker. The challenge
# is echoed only after a real window and a WinForms message loop respond.
function Invoke-GuiHealth([string]$Executable, [string]$Challenge, [bool]$ExpectSuccess) {
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = $Executable
    $info.WorkingDirectory = Split-Path -Parent $Executable
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.CreateNoWindow = $true
    $info.ArgumentList.Add('--internal-startup-health')
    $info.ArgumentList.Add($Challenge)
    $proc = [Diagnostics.Process]::new()
    $proc.StartInfo = $info
    $started = $false
    try {
        if (-not $proc.Start()) { throw 'Cannot start GUI health worker.' }
        $started = $true
        $stdout = $proc.StandardOutput.ReadToEndAsync()
        $stderr = $proc.StandardError.ReadToEndAsync()
        if (-not $proc.WaitForExit(120000)) { throw 'GUI health timeout.' }
        if (-not $stdout.Wait(10000) -or -not $stderr.Wait(10000)) { throw 'GUI health stream timeout.' }
        if ($ExpectSuccess) {
            $pattern = '^READY\|' + [regex]::Escape($Challenge) + '\|' + [regex]::Escape($env:TARGET_ARCH) + '\|[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+\|([0-9]+)$'
            if ($proc.ExitCode -ne 0 -or $stdout.Result.Trim() -cnotmatch $pattern) { throw "Published GUI startup failed: exit=$($proc.ExitCode) output=$($stdout.Result) error=$($stderr.Result)" }
            Write-Host ('PASS: native libraries, main window and UI message loop ready; actual DeviceDpi=' + $Matches[1])
        } else {
            if ($proc.ExitCode -eq 0 -or $stdout.Result -match 'READY\|' -or $stderr.Result -notmatch 'Startup health failed:') { throw 'Invalid startup health unexpectedly succeeded or lacked its diagnostic.' }
            Write-Host 'PASS: startup health rejects invalid request or missing runtime.'
        }
    } finally {
        if ($started -and -not $proc.HasExited) { $proc.Kill($true); $proc.WaitForExit() }
        $proc.Dispose()
    }
}
$challenge = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
Invoke-GuiHealth $guiExe $challenge $true
Invoke-GuiHealth $guiExe 'invalid' $false
$withoutNative = Join-Path $work 'gui-without-native'
New-Item -ItemType Directory -Path $withoutNative | Out-Null
# Copy root application files only, leaving the verified native directory absent.
Get-ChildItem -LiteralPath $guiOut -File | Copy-Item -Destination $withoutNative
Invoke-GuiHealth (Join-Path $withoutNative 'DISM GUI Independent.exe') $challenge $false

# Real signed-fixture trial uses ephemeral test keys only. This publish's
# explicit version is a test identity, not a production version change.
$previousGuiOut = Join-Path $work 'published-previous-gui'
dotnet publish independent/DismGui.Independent.vbproj -c Release -r $env:TARGET_RID --self-contained true -p:PublishSingleFile=true -p:PublishReadyToRun=false -p:Version=1.2.2 -o $previousGuiOut
if ($LASTEXITCODE -ne 0) { throw 'Previous GUI fixture publish failed' }
$previousNative = Join-Path $previousGuiOut "native/$($env:TARGET_ARCH)"
New-Item -ItemType Directory -Path $previousNative -Force | Out-Null
Get-ChildItem -LiteralPath $guiNative -File -Filter '*.dll' | Copy-Item -Destination $previousNative
& (Join-Path $out 'NativeSmoke.exe') --update-launch-test $guiOut $previousGuiOut
if ($LASTEXITCODE -ne 0) { throw 'Real update startup trial failed' }
# An older, independently pinned ABI-compatible upstream DLL is a real
# replacement, not just a renamed copy of the distributed 1.14.5 bytes.
# 1.14.4 is a CI-only input; never include it in production packages.
$alternatePins = @{
    x86 = '9F2C938B5CC7770EB2FB9C8E769EAE05506D4CCD4F82A4677371D8877D0F32B1'
    x64 = '6D99E242BFBC6D36FC987D433D63772180551B7F2D8DE43E9561535A3E2C16D8'
    arm64 = 'C3F2E88F6F5EAE68EDF7DCEC0350D4290C0954F870F40A3E3FC7CDE7DE52BF45'
}
$alternateName = "wimlib-1.14.4-windows-$($env:PACKAGE_ARCH)-bin.zip"
$alternateZip = Join-Path $work $alternateName
Invoke-WebRequest -Uri "https://wimlib.net/downloads/$alternateName" -OutFile $alternateZip -TimeoutSec 90
if ((Get-Item -LiteralPath $alternateZip).Length -gt 8388608 -or (Get-FileHash -Algorithm SHA256 -LiteralPath $alternateZip).Hash -cne $alternatePins[$env:TARGET_ARCH]) {
    throw 'Official alternate wimlib 1.14.4 ZIP SHA-256 mismatch.'
}
$alternateDistribution = Join-Path $work 'alternate-distribution'
Expand-Archive -LiteralPath $alternateZip -DestinationPath $alternateDistribution
$alternateDll = @(Get-ChildItem -LiteralPath $alternateDistribution -Recurse -File -Filter 'libwim-15.dll')
if ($alternateDll.Count -ne 1) { throw 'Expected one alternate upstream DLL.' }
& ./tests/independent-native/Run-LauncherSmoke.ps1 -WorkRoot $work -PreviousGui $previousGuiOut -NewGui $guiOut -WimlibBinaryZip $zip -AlternateDllFolder $alternateDll[0].DirectoryName
$portableExe = Join-Path $work 'launcher-smoke/portable-replacement/DISM GUI Independent.exe'
Invoke-GuiHealth $portableExe $challenge $true
$portableBefore = (Get-FileHash -Algorithm SHA256 -LiteralPath $wim).Hash
$portableActual = Read-GuiWorker $wim '\binary.bin' $true $portableExe
if ($portableActual -cne '000A0D1AFF800A') { throw 'Portable replacement returned incorrect WIM bytes.' }
if ((Get-FileHash -Algorithm SHA256 -LiteralPath $wim).Hash -cne $portableBefore) { throw 'Portable replacement changed the WIM.' }
Write-Host 'PASS: separate portable GUI starts and reads exact real WIM bytes with replaced upstream 1.14.4 DLL; fixture unchanged'


# Real measured-DPI layout acceptance and a negative required-DPI test.
$layoutReport = Join-Path (Get-Location).Path 'ui-layout-report'
& ./tests/independent-native/Run-LayoutAcceptance.ps1 -GuiExe $guiExe -FixtureWim $wim -ReportDirectory $layoutReport
$layoutText = Get-Content -LiteralPath (Join-Path $layoutReport 'layout.txt') -Raw
$measured = [regex]::Match($layoutText,'\|dpi=([0-9]+)\|')
if (-not $measured.Success) { throw 'Missing actual layout DPI.' }
$screens = [regex]::Match($layoutText,'(?m)^LAYOUT-DISPLAYS\|dpi=([0-9,]+)\r?$')
if (-not $screens.Success) { throw 'Missing native monitor DPI inventory.' }
$available = @($screens.Groups[1].Value.Split(',') | ForEach-Object { [int]$_ })
$required = if (192 -in $available) { 192 } else { [int]$measured.Groups[1].Value }
& ./tests/independent-native/Run-LayoutAcceptance.ps1 -GuiExe $guiExe -FixtureWim $wim -ReportDirectory (Join-Path $layoutReport "required-$required") -RequiredDpi $required
if ($required -ne 192) { Write-Host 'Actual 200% layout acceptance remains open. No 192-DPI monitor on this VM.' }
# A second monitor may have a different scale. Reject a genuinely absent DPI.
$wrongDpi = 192
while ($wrongDpi -in $available -and $wrongDpi -lt 768) { $wrongDpi++ }
if ($wrongDpi -in $available) { throw 'No absent DPI available to exercise rejection.' }
$rejected = $false
try {
    & ./tests/independent-native/Run-LayoutAcceptance.ps1 -GuiExe $guiExe -FixtureWim $wim -ReportDirectory (Join-Path $work 'wrong-dpi-layout') -RequiredDpi $wrongDpi
} catch {
    if ($_.Exception.Message -match 'LAYOUT-DPI-MISMATCH') { $rejected = $true } else { throw }
}
if (-not $rejected) { throw 'Layout gate accepted a different physical monitor DPI.' }
Write-Host 'PASS: real DPI gate rejects a mismatched monitor scale; geometry tests are not real DPI evidence.'

# On disposable hosted runners only, try the standard Windows Settings
# display controls after the original smoke/layout tests. A failed attempt
# to obtain 200% is recorded as unavailable, never as a 192-DPI pass.
if ($required -ne 192 -and $env:GITHUB_ACTIONS -eq 'true' -and $env:RUNNER_ENVIRONMENT -eq 'github-hosted') {
    $probeDir = Join-Path $layoutReport 'display-discovery'
    $probeScript = Join-Path (Get-Location).Path 'tests/independent-display/Probe-HostedDisplay.ps1'
    $probe = $null
    $probeStarted = $false
    try {
        $probeInfo = [Diagnostics.ProcessStartInfo]::new()
        $probeInfo.FileName = (Get-Command powershell.exe -ErrorAction Stop).Source
        $probeInfo.UseShellExecute = $false
        $probeInfo.CreateNoWindow = $true
        $probeInfo.RedirectStandardOutput = $true
        $probeInfo.RedirectStandardError = $true
        foreach ($argument in @('-NoProfile','-File',$probeScript,'-ReportDirectory',$probeDir,'-Attempt200')) { $probeInfo.ArgumentList.Add($argument) }
        $probe = [Diagnostics.Process]::new()
        $probe.StartInfo = $probeInfo
        $probeStarted = $probe.Start()
        if (-not $probeStarted) { throw 'Display probe did not start.' }
        $probeOutput = $probe.StandardOutput.ReadToEndAsync()
        $probeError = $probe.StandardError.ReadToEndAsync()
        if (-not $probe.WaitForExit(120000)) { throw 'Hosted display Settings probe timed out.' }
        if (-not $probeOutput.Wait(10000) -or -not $probeError.Wait(10000)) { throw 'Hosted display probe output timed out.' }
        Write-Host $probeOutput.Result
        if ($probe.ExitCode -ne 0) { throw "Display Settings probe exit=$($probe.ExitCode): $($probeError.Result)" }
    } catch {
        Write-Host ('Display Settings control unavailable: ' + $_.Exception.Message)
    } finally {
        if ($null -ne $probe) {
            if ($probeStarted -and -not $probe.HasExited) { $probe.Kill($true); $probe.WaitForExit() }
            $probe.Dispose()
        }
    }

    $actual200 = Join-Path $layoutReport 'required-192-after-settings'
    try {
        & ./tests/independent-native/Run-LayoutAcceptance.ps1 -GuiExe $guiExe -FixtureWim $wim -ReportDirectory $actual200 -RequiredDpi 192
        Write-Host 'PASS: actual 200% display acceptance after standard Windows Settings change.'
    } catch {
        $message = $_.Exception.Message
        # An absent monitor is different from a layout failure on a 192-DPI
        # monitor. Only the former is explicitly recorded as unavailable.
        $absent = [regex]::Match($message,'LAYOUT-DPI-MISMATCH: required=192; available=([0-9,]*)')
        if (-not $absent.Success -or ('192' -in $absent.Groups[1].Value.Split(','))) { throw }
        Write-Host ('Actual 200% layout remains open; Windows reported available DPI=' + $absent.Groups[1].Value)
        $probeEvidence = Join-Path $probeDir 'display-discovery.json'
        if (Test-Path -LiteralPath $probeEvidence -PathType Leaf) {
            $display = Get-Content -LiteralPath $probeEvidence -Raw | ConvertFrom-Json
            if ($display.commit -cne $env:GITHUB_SHA) { throw 'Display probe commit mismatch.' }
            $fallbackDpi = [int]$display.requestedDpi
            if ($fallbackDpi -in @(168,144,120)) {
                $fallbackPath = Join-Path $layoutReport "required-$fallbackDpi-after-settings"
                try {
                    & ./tests/independent-native/Run-LayoutAcceptance.ps1 -GuiExe $guiExe -FixtureWim $wim -ReportDirectory $fallbackPath -RequiredDpi $fallbackDpi
                    Write-Host "PASS: additional measured $fallbackDpi DPI layout; actual 192 DPI remains unverified."
                } catch {
                    $missing = [regex]::Match($_.Exception.Message,"LAYOUT-DPI-MISMATCH: required=$fallbackDpi; available=([0-9,]*)")
                    if (-not $missing.Success -or ([string]$fallbackDpi -in $missing.Groups[1].Value.Split(','))) { throw }
                    Write-Host "Requested fallback DPI unavailable; Windows reported available DPI=$($missing.Groups[1].Value)"
                }
            }
        }
    }
}


# Independently drive the real published WIM 360 windows after the layout
# diagnostic has established measured 192 DPI. Use the Windows PowerShell
# desktop UIA assemblies just as the hosted display probe does.
if ($env:GITHUB_ACTIONS -eq 'true' -and $env:RUNNER_ENVIRONMENT -eq 'github-hosted') {
    $accepted192 = @(foreach ($name in @('required-192','required-192-after-settings')) {
        $path = Join-Path $layoutReport $name
        if (Test-Path -LiteralPath (Join-Path $path 'layout-evidence.json') -PathType Leaf) { $path }
    })
    if ($accepted192.Count -ne 1) { throw 'Interactive edit acceptance requires exactly one measured 192-DPI layout report.' }
    $interactiveEvidence = Join-Path $layoutReport 'wim-edit-interactive.json'
    $interactiveScript = Join-Path (Get-Location).Path 'tests/independent-native/Run-InteractiveWimEditSmoke.ps1'
    $interactiveInfo = [Diagnostics.ProcessStartInfo]::new()
    $interactiveInfo.FileName = (Get-Command powershell.exe -ErrorAction Stop).Source
    $interactiveInfo.UseShellExecute = $false
    $interactiveInfo.CreateNoWindow = $true
    # Windows PowerShell must initialize its own module path, not use
    # PowerShell 7's inherited PSModulePath from the matrix shell.
    $null = $interactiveInfo.Environment.Remove('PSModulePath')
    $interactiveInfo.RedirectStandardOutput = $true
    $interactiveInfo.RedirectStandardError = $true
    foreach ($argument in @('-NoProfile','-STA','-File',$interactiveScript,'-GuiExe',$guiExe,'-FixtureWim',$wim,'-LeftTree',$left,'-RightTree',$right,'-WorkRoot',$work,'-EvidencePath',$interactiveEvidence)) {
        $interactiveInfo.ArgumentList.Add($argument)
    }
    $interactive = [Diagnostics.Process]::new()
    $interactive.StartInfo = $interactiveInfo
    $started = $false
    try {
        $started = $interactive.Start()
        if (-not $started) { throw 'Interactive WIM edit smoke did not start.' }
        $interactiveOutput = $interactive.StandardOutput.ReadToEndAsync()
        $interactiveError = $interactive.StandardError.ReadToEndAsync()
        if (-not $interactive.WaitForExit(420000)) { throw 'Interactive WIM edit smoke timed out.' }
        if (-not $interactiveOutput.Wait(10000) -or -not $interactiveError.Wait(10000)) { throw 'Interactive smoke output timed out.' }
        Write-Host $interactiveOutput.Result
        if ($interactive.ExitCode -ne 0) { throw "Interactive WIM edit smoke exit=$($interactive.ExitCode): $($interactiveError.Result)" }
        if (-not (Test-Path -LiteralPath $interactiveEvidence -PathType Leaf)) { throw 'Interactive WIM edit evidence missing.' }
        $proof = Get-Content -LiteralPath $interactiveEvidence -Raw | ConvertFrom-Json
        if ($proof.result -cne 'PASS' -or $proof.commit -cne $env:GITHUB_SHA -or $proof.architecture -cne $env:TARGET_ARCH -or $proof.dpi -ne 192) { throw 'Interactive WIM edit acceptance did not pass for this exact commit/architecture.' }
    } finally {
        if ($started -and -not $interactive.HasExited) { $interactive.Kill($true); $interactive.WaitForExit() }
        $interactive.Dispose()
    }
}
