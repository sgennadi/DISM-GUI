# Discovery in disposable GitHub-hosted Windows desktop sessions only.
# Does not change display configuration or take desktop screenshots.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$ReportDirectory)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:RUNNER_OS -ne 'Windows') { throw 'This discovery is limited to disposable GitHub-hosted Windows runners.' }
$report = [IO.Path]::GetFullPath($ReportDirectory)
$null = New-Item -ItemType Directory -Path $report
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms
$session = [Diagnostics.Process]::GetCurrentProcess().SessionId
$root = [Windows.Automation.AutomationElement]::RootElement
$all = [Windows.Automation.Condition]::TrueCondition
$desc = [Windows.Automation.TreeScope]::Descendants
$children = [Windows.Automation.TreeScope]::Children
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
$state = [ordered]@{
    commit=$env:GITHUB_SHA; session=$session; interactive=[Environment]::UserInteractive
    screens=@([Windows.Forms.Screen]::AllScreens | ForEach-Object {
        @{primary=$_.Primary; width=$_.Bounds.Width; height=$_.Bounds.Height; workingWidth=$_.WorkingArea.Width; workingHeight=$_.WorkingArea.Height}
    })
    settingsWindow=$false; controls=@(); options=@(); result='NOT_AVAILABLE'; error=$null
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
    $elements = @($window.FindAll($desc,$all))
    $state.controls = @(foreach ($element in $elements) {
        try { Describe $element } catch {}
    })
    # Expand only the identified Scale or Display resolution combo boxes.
    # No selection and no arbitrary input is performed.
    foreach ($element in $elements) {
        try {
            if ($element.Current.ControlType -ne [Windows.Automation.ControlType]::ComboBox) { continue }
            if ($element.Current.Name -notmatch '^(Scale|Display resolution)(\b|$)' -and $element.Current.AutomationId -notmatch '(?i)Display_(Scaling|Resolution)') { continue }
            $pattern = $null
            if (-not $element.TryGetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern,[ref]$pattern)) { continue }
            $label = $element.Current.Name
            $pattern.Expand()
            Start-Sleep -Milliseconds 600
            $items = @($window.FindAll($desc,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::ListItem)))
            $state.options += [pscustomobject]@{name=$label; items=@($items | ForEach-Object { Describe $_ })}
            $pattern.Collapse()
        } catch {
            Write-Host ('Could not inspect Settings control: ' + $_.Exception.Message)
        }
    }
    $state.result = 'SETTINGS_DISCOVERED'
} catch { $state.error = $_.Exception.Message }
finally {
    $state | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $report 'display-discovery.json') -Encoding UTF8
    Write-Host ($state | ConvertTo-Json -Depth 8)
}
