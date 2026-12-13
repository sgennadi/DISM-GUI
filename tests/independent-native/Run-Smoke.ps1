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
& $cli[0].FullName append $right $wim 'Right' --check --no-acls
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
& $cli[0].FullName export $wim all $esd --compress=LZMS --solid --check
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
function Read-GuiWorker([string]$imagePath, [string]$internalPath, [bool]$expectSuccess) {
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = $guiExe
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
& ./tests/independent-native/Run-LauncherSmoke.ps1 -WorkRoot $work -PreviousGui $previousGuiOut -NewGui $guiOut


# Published GUI layout regression: real monitor DPI and two viewport sizes,
# with only application-window renders retained as CI evidence.
$layoutReport = Join-Path (Get-Location).Path 'ui-layout-report'
New-Item -ItemType Directory -Path $layoutReport -Force | Out-Null
$layoutInfo = [Diagnostics.ProcessStartInfo]::new()
$layoutInfo.FileName = $guiExe
$layoutInfo.WorkingDirectory = $guiOut
$layoutInfo.UseShellExecute = $false
$layoutInfo.CreateNoWindow = $true
$layoutInfo.RedirectStandardOutput = $true
$layoutInfo.RedirectStandardError = $true
foreach ($argument in @('--internal-layout-health',$wim,$layoutReport)) { $layoutInfo.ArgumentList.Add($argument) }
$layoutProcess = [Diagnostics.Process]::new()
$layoutProcess.StartInfo = $layoutInfo
$layoutStarted = $false
$layoutBefore = (Get-FileHash -LiteralPath $wim -Algorithm SHA256).Hash
try {
    if (-not $layoutProcess.Start()) { throw 'Cannot launch layout diagnostic.' }
    $layoutStarted = $true
    $layoutStdout = $layoutProcess.StandardOutput.ReadToEndAsync()
    $layoutStderr = $layoutProcess.StandardError.ReadToEndAsync()
    if (-not $layoutProcess.WaitForExit(120000)) { throw 'Layout diagnostic timed out.' }
    if (-not $layoutStdout.Wait(10000) -or -not $layoutStderr.Wait(10000)) { throw 'Layout diagnostic output timed out.' }
    $layoutStdout.Result | Set-Content -LiteralPath (Join-Path $layoutReport 'layout.txt') -Encoding utf8
    $layoutStderr.Result | Set-Content -LiteralPath (Join-Path $layoutReport 'errors.txt') -Encoding utf8
    Write-Host $layoutStdout.Result
    if ($layoutProcess.ExitCode -ne 0 -or $layoutStdout.Result -notmatch 'LAYOUT-SUMMARY\|PASS\|failures=0') { throw "Published GUI layout diagnostic failed: $($layoutStderr.Result)" }
    $layoutRows = @([regex]::Matches($layoutStdout.Result,'(?m)^LAYOUT\|[^\r\n]+\|PASS\r?$'))
    if ($layoutRows.Count -ne 14 -or @(Get-ChildItem -LiteralPath $layoutReport -File -Filter '*.png').Count -ne 14) { throw 'Incomplete layout evidence.' }
    if ((Get-FileHash -LiteralPath $wim -Algorithm SHA256).Hash -ne $layoutBefore) { throw 'Layout diagnostic modified its fixture.' }
    Write-Host 'PASS: seven published GUI windows fit default and compact viewports at measured DPI.'
} finally {
    if ($layoutStarted -and -not $layoutProcess.HasExited) { $layoutProcess.Kill($true); $layoutProcess.WaitForExit() }
    $layoutProcess.Dispose()
}
