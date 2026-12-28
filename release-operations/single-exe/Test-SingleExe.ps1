param(
    [Parameter(Mandatory)][ValidateSet('x86','x64','arm64')][string]$Architecture,
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][string]$BundleDirectory
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (-not $env:GITHUB_ACTIONS -or -not $env:RUNNER_TEMP) { throw 'Use a disposable GitHub-hosted Windows test runner.' }
$exe = (Resolve-Path -LiteralPath $Executable).Path
$bundle = (Resolve-Path -LiteralPath $BundleDirectory).Path
$target = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) "DISM GUI Independent-$Architecture"
if (Test-Path -LiteralPath $target) { throw 'Test requires a fresh per-user installation.' }
$launch = Join-Path $target 'DISM GUI Launcher.exe'
$work = Join-Path $env:RUNNER_TEMP ("single-exe-test-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
function Run-Command([string]$Path,[string]$Argument,[string]$Expected) {
    $stdout = Join-Path $work ([guid]::NewGuid().ToString('N')+'.out')
    $stderr = Join-Path $work ([guid]::NewGuid().ToString('N')+'.err')
    $p = Start-Process -FilePath $Path -ArgumentList $Argument -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru
    if (-not $p.WaitForExit(300000)) { $p.Kill($true); throw "Process timed out: $Argument" }
    $text = Get-Content -LiteralPath $stdout -Raw
    if ($p.ExitCode -ne 0 -or $text -notmatch $Expected) {
        Get-Content -LiteralPath $stderr | Out-Host
        throw "Unexpected command result: $Argument exit=$($p.ExitCode) stdout=$text"
    }
    Write-Host $text.Trim()
}
function Get-InstalledGui {
    @(Get-CimInstance Win32_Process | Where-Object {
        $_.ExecutablePath -and $_.ExecutablePath.StartsWith($target + '\',[StringComparison]::OrdinalIgnoreCase) -and [IO.Path]::GetFileName($_.ExecutablePath) -ieq 'DISM GUI Independent.exe'
    })
}
function Start-And-Observe([string]$Label) {
    Write-Host "Starting one standalone EXE without arguments: $Label"
    $outer = Start-Process -FilePath $exe -PassThru
    if (-not $outer.WaitForExit(330000)) { $outer.Kill($true); throw 'Single executable did not complete its bootstrap.' }
    if ($outer.ExitCode -ne 0) { throw "Single executable exit code $($outer.ExitCode)" }
    $deadline = [DateTime]::UtcNow.AddSeconds(150)
    $gui = $null
    do {
        $matches = @(Get-InstalledGui)
        foreach ($row in $matches) {
            $p = Get-Process -Id $row.ProcessId -ErrorAction SilentlyContinue
            if ($null -ne $p -and $p.MainWindowHandle -ne [IntPtr]::Zero) { $gui = $p; break }
        }
        if ($null -eq $gui) { Start-Sleep -Milliseconds 750 }
    } until ($null -ne $gui -or [DateTime]::UtcNow -ge $deadline)
    if ($null -eq $gui) { throw 'No real GUI main window observed from the single executable.' }
    Write-Host "PASS ${Label}: actual GUI window pid $($gui.Id), title '$($gui.MainWindowTitle)'."
    if (-not $gui.CloseMainWindow() -or -not $gui.WaitForExit(30000)) { throw 'GUI did not shut down normally.' }
    $launcherDeadline = [DateTime]::UtcNow.AddSeconds(45)
    do {
        $active = @(Get-CimInstance Win32_Process | Where-Object {$_.ExecutablePath -and $_.ExecutablePath -ieq $launch})
        if ($active.Count) { Start-Sleep -Milliseconds 500 }
    } until (-not $active.Count -or [DateTime]::UtcNow -ge $launcherDeadline)
    if ($active.Count) { throw 'Installed launcher did not release the session.' }
}
Run-Command $exe '--verify' ("VERIFIED\|"+$Architecture+"\|5\.0\.0")
if (Test-Path -LiteralPath $target) { throw 'Verification should not install or create update state.' }
Start-And-Observe 'first launch, automatic provisioning'
$expectedLauncher = Join-Path $bundle "launchers/$Architecture/DISM GUI Launcher.exe"
if ((Get-FileHash -LiteralPath $launch -Algorithm SHA256).Hash -cne (Get-FileHash -LiteralPath $expectedLauncher -Algorithm SHA256).Hash) { throw 'Installed launcher differs from signed production bytes.' }
Run-Command $launch '--status' ("CONFIRMED\|"+$Architecture+"\|5\.0\.0")
Run-Command $launch '--health' 'HEALTHY\|5\.0\.0\|[0-9]+'
$created = (Get-Item -LiteralPath $target).CreationTimeUtc
Start-And-Observe 'second launch, existing installation retained'
if ((Get-Item -LiteralPath $target).CreationTimeUtc -ne $created) { throw 'Installation was unexpectedly recreated.' }
Run-Command $launch '--status' ("CONFIRMED\|"+$Architecture+"\|5\.0\.0")
Write-Host "PASS: one EXE verification, unattended first launch, real GUI, repeated launch, original signed launcher, confirmed release state ($Architecture)."
