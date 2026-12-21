# Discovery and optional standard Display Settings changes in disposable
# GitHub-hosted Windows desktop sessions only. No registry writes, custom
# scaling, synthetic DPI messages, display-driver installs or screenshots.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$ReportDirectory,[switch]$Attempt200)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:RUNNER_OS -ne 'Windows') { throw 'This probe is limited to disposable GitHub-hosted Windows runners.' }
$report = [IO.Path]::GetFullPath($ReportDirectory)
$null = New-Item -ItemType Directory -Path $report
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class DisplayProbeWindow {
    [DllImport("user32.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern uint GetWindowThreadProcessId(IntPtr hwnd,out uint pid);
    [DllImport("user32.dll",SetLastError=true),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern bool PostMessage(IntPtr hwnd,uint message,IntPtr wparam,IntPtr lparam);
}
'@
$session = [Diagnostics.Process]::GetCurrentProcess().SessionId
$root = [Windows.Automation.AutomationElement]::RootElement
$all = [Windows.Automation.Condition]::TrueCondition
$desc = [Windows.Automation.TreeScope]::Descendants
$children = [Windows.Automation.TreeScope]::Children
$elementType = [Windows.Automation.AutomationElement]::ControlTypeProperty
function Describe([Windows.Automation.AutomationElement]$element) {
    [pscustomobject]@{
        name=$element.Current.Name; id=$element.Current.AutomationId
        type=$element.Current.ControlType.ProgrammaticName; class=$element.Current.ClassName
        enabled=$element.Current.IsEnabled; offscreen=$element.Current.IsOffscreen
        patterns=@($element.GetSupportedPatterns() | ForEach-Object { $_.ProgrammaticName })
    }
}
function Find-Settings {
    foreach ($element in $root.FindAll($children,$all)) {
        try {
            $process = Get-Process -Id $element.Current.ProcessId -ErrorAction Stop
            if ($process.SessionId -eq $session -and (
                $process.ProcessName -eq 'SystemSettings' -or
                ($process.ProcessName -eq 'ApplicationFrameHost' -and $element.Current.Name -eq 'Settings'))) { return $element }
        } catch {}
    }
}
function Find-DisplayCombo([Windows.Automation.AutomationElement]$window,[string]$kind) {
    $combos = @($window.FindAll($desc,[Windows.Automation.PropertyCondition]::new($elementType,[Windows.Automation.ControlType]::ComboBox)))
    $matches = @(foreach ($element in $combos) {
        if ($kind -eq 'Scale') {
            if ($element.Current.Name -match '^Scale(\b|$)' -or $element.Current.AutomationId -match '(?i)Display_Scaling') { $element }
        } elseif ($element.Current.Name -match '^Display resolution(\b|$)' -or $element.Current.AutomationId -match '(?i)Display_Resolution') { $element }
    })
    if ($matches.Count -eq 1) { return $matches[0] }
}
function Read-Options([Windows.Automation.AutomationElement]$window,[string]$kind,[string[]]$preferences,[bool]$select) {
    $combo = Find-DisplayCombo $window $kind
    if ($null -eq $combo -or -not $combo.Current.IsEnabled) { return [pscustomobject]@{kind=$kind; items=@(); selected=$null} }
    $expand = $null
    if (-not $combo.TryGetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern,[ref]$expand)) { return [pscustomobject]@{kind=$kind; items=@(); selected=$null} }
    $picked = $null
    $items = @()
    try {
        $expand.Expand()
        Start-Sleep -Milliseconds 800
        # Some Settings versions expose the list as a popup. Enumerate only
        # descendants of this Settings frame and its own process popup windows.
        $condition = [Windows.Automation.PropertyCondition]::new($elementType,[Windows.Automation.ControlType]::ListItem)
        $list = @($combo.FindAll($desc,$condition))
        if (-not $list.Count) { $list = @($window.FindAll($desc,$condition)) }
        if (-not $list.Count) {
            foreach ($top in $root.FindAll($children,$all)) {
                try {
                    $p = Get-Process -Id $top.Current.ProcessId -ErrorAction Stop
                    if ($p.SessionId -eq $session -and $p.ProcessName -eq 'SystemSettings') { $list += @($top.FindAll($desc,$condition)) }
                } catch {}
            }
        }
        $items = @(foreach ($item in $list) { try { Describe $item } catch {} })
        if ($select) {
            foreach ($preference in $preferences) {
                $matching = @($list | Where-Object { $_.Current.Name -match $preference -and $_.Current.IsEnabled -and -not $_.Current.IsOffscreen })
                if ($matching.Count -ne 1) { continue }
                $selection = $null
                if ($matching[0].TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern,[ref]$selection)) {
                    $picked = $matching[0].Current.Name
                    $selection.Select()
                    break
                }
            }
        }
    } finally {
        try { $expand.Collapse() } catch {}
    }
    return [pscustomobject]@{kind=$kind; items=$items; selected=$picked}
}
function Close-ProbeSettings([Windows.Automation.AutomationElement]$Window) {
    # The probe itself opened this exact Settings frame in a disposable
    # hosted session. Close the frame normally after selecting scale, never
    # terminate the application or touch any other window/process.
    if ($null -eq $Window) { return $false }
    $id = $Window.Current.ProcessId
    $process = Get-Process -Id $id -ErrorAction Stop
    if ($process.SessionId -ne $session -or ($process.ProcessName -ne 'SystemSettings' -and
        -not ($process.ProcessName -eq 'ApplicationFrameHost' -and $Window.Current.Name -eq 'Settings'))) {
        throw 'Refusing to close a non-Settings or foreign-session window.'
    }
    $hwnd = [IntPtr]$Window.Current.NativeWindowHandle
    [uint32]$actual = 0
    if ($hwnd -eq [IntPtr]::Zero -or [DisplayProbeWindow]::GetWindowThreadProcessId($hwnd,[ref]$actual) -eq 0 -or $actual -ne $id) { throw 'Settings frame native ownership not established.' }
    $pattern = $null
    if ($Window.TryGetCurrentPattern([Windows.Automation.WindowPattern]::Pattern,[ref]$pattern)) {
        try { $pattern.Close() } catch { Write-Host ('Settings WindowPattern.Close unavailable: ' + $_.Exception.Message) }
    }
    for ($i=0; $i -lt 8 -and [DisplayProbeWindow]::IsWindowVisible($hwnd); $i++) { Start-Sleep -Milliseconds 100 }
    if ([DisplayProbeWindow]::IsWindowVisible($hwnd)) {
        $actual = 0
        if ([DisplayProbeWindow]::GetWindowThreadProcessId($hwnd,[ref]$actual) -eq 0 -or $actual -ne $id) { throw 'Settings frame ownership changed before close.' }
        if (-not [DisplayProbeWindow]::PostMessage($hwnd,0x10,[IntPtr]::Zero,[IntPtr]::Zero)) { throw 'Cannot close the exact Settings frame.' }
        for ($i=0; $i -lt 50 -and [DisplayProbeWindow]::IsWindowVisible($hwnd); $i++) { Start-Sleep -Milliseconds 100 }
    }
    return (-not [DisplayProbeWindow]::IsWindowVisible($hwnd))
}
$window = $null
$state = [ordered]@{
    commit=$env:GITHUB_SHA; session=$session; interactive=[Environment]::UserInteractive; attempt200=[bool]$Attempt200
    screens=@([Windows.Forms.Screen]::AllScreens | ForEach-Object {
        @{primary=$_.Primary; width=$_.Bounds.Width; height=$_.Bounds.Height; workingWidth=$_.WorkingArea.Width; workingHeight=$_.WorkingArea.Height}
    })
    settingsWindow=$false; settingsClosed=$false; settingsCloseError=$null; controls=@(); options=@(); requestedDpi=0; result='NOT_AVAILABLE'; error=$null
}
try {
    Start-Process 'ms-settings:display'
    $window = $null
    for ($i=0; $i -lt 20; $i++) {
        Start-Sleep -Seconds 1
        $window = Find-Settings
        if ($null -ne $window) { break }
    }
    if ($null -eq $window) { throw 'No Windows Settings window available.' }
    $state.settingsWindow = $true
    Start-Sleep -Seconds 3
    $state.controls = @(foreach ($element in $window.FindAll($desc,$all)) {
        try {
            if ($element.Current.AutomationId -match '^SystemSettings_Display_' -or $element.Current.Name -in @('Scale','Display resolution','Scale & layout')) { Describe $element }
        } catch {}
    })
    $scale = Read-Options $window 'Scale' @('^200\s*%(\s*\(Recommended\))?$') ([bool]$Attempt200)
    $state.options += $scale
    if ($Attempt200 -and -not $scale.selected) {
        # Select only standard resolutions actually offered by Settings.
        # A taller 1600x1200 mode may offer a larger scale than 1920x1080.
        # Try each mode independently and stop once 200% is really offered.
        foreach ($preference in @(
            '^3840\s*[x\u00d7]\s*2160(\s*\(Recommended\))?$',
            '^2560\s*[x\u00d7]\s*1440(\s*\(Recommended\))?$',
            '^1920\s*[x\u00d7]\s*1200(\s*\(Recommended\))?$',
            '^1600\s*[x\u00d7]\s*1200(\s*\(Recommended\))?$',
            '^1920\s*[x\u00d7]\s*1080(\s*\(Recommended\))?$'
        )) {
            if ($null -eq $window) { break }
            $resolution = Read-Options $window 'Resolution' @($preference) $true
            $state.options += $resolution
            if (-not $resolution.selected) { continue }
            for ($i=0; $i -lt 8; $i++) {
                Start-Sleep -Milliseconds 500
                $window = Find-Settings
                if ($null -eq $window) { continue }
                $keep = @($window.FindAll($desc,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,'Keep changes')) | Where-Object { $_.Current.IsEnabled -and -not $_.Current.IsOffscreen })
                if ($keep.Count -eq 1) {
                    $invoke = $null
                    if ($keep[0].TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern,[ref]$invoke)) { $invoke.Invoke(); break }
                }
            }
            Start-Sleep -Seconds 2
            $window = Find-Settings
            if ($null -ne $window) {
                $scale = Read-Options $window 'Scale' @('^200\s*%(\s*\(Recommended\))?$') $true
                $state.options += $scale
                if ($scale.selected) { break }
            }
        }
    } elseif (-not $Attempt200) {
        $state.options += Read-Options $window 'Resolution' @() $false
    }
    # Hosted virtual screens may offer only up to 175%. Exercise the
    # highest standard option independently, without claiming a 200% pass.
    if ($Attempt200 -and -not $scale.selected -and $null -ne $window) {
        $scale = Read-Options $window 'Scale' @(
            '^175\s*%(\s*\(Recommended\))?$',
            '^150\s*%(\s*\(Recommended\))?$',
            '^125\s*%(\s*\(Recommended\))?$'
        ) $true
        $state.options += $scale
    }
    if ($scale.selected -match '^(200|175|150|125)\s*%') {
        $state.requestedDpi = [int]([int]$Matches[1] * 96 / 100)
        Start-Sleep -Seconds 3
    }
    # Selecting the option never constitutes DPI acceptance. The separate
    # published GUI must independently measure the requested monitor DPI.
    $state.result = if ($state.requestedDpi -eq 192) { 'SCALE_200_REQUESTED' }
        elseif ($state.requestedDpi -gt 0) { 'FALLBACK_SCALE_REQUESTED' }
        else { 'SETTINGS_DISCOVERED' }
} catch { $state.error = $_.Exception.Message }
finally {
    if ($state.settingsWindow -and $null -ne $window) {
        try { $state.settingsClosed = Close-ProbeSettings $window } catch { $state.settingsCloseError = $_.Exception.Message }
        Write-Host ('Display Settings frame closed: ' + $state.settingsClosed + '; error=' + $state.settingsCloseError)
    }
    $state | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $report 'display-discovery.json') -Encoding UTF8
    Write-Host ('Display Settings probe: ' + $state.result + '; session=' + $state.session + '; error=' + $state.error)
}
