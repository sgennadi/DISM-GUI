[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$Commit,
    [switch]$RequireAutomatedTests
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# Read-only evidence inventory for the independent release candidate.
# A successful report is NOT permission to sign or publish a release.
$repository = 'sgennadi/DISM-GUI'
$api = "https://api.github.com/repos/$repository"
$headers = @{
    Accept='application/vnd.github+json'
    'X-GitHub-Api-Version'='2022-11-28'
}
if (-not [string]::IsNullOrWhiteSpace($env:GH_TOKEN)) {
    $headers.Authorization = 'Bearer ' + $env:GH_TOKEN
}
function Get-GitHubJson([string]$Path) {
    # All paths below are fixed repository API resources; no user-supplied URLs.
    Invoke-RestMethod -Uri ($api + $Path) -Headers $headers -MaximumRedirection 0 -TimeoutSec 30
}
$null = Get-GitHubJson "/commits/$Commit"
$required = @(
    @{File='independent-net11.yml';Name='Independent build and signed bundle';BundleStep='Require exact signed bundle evidence';Jobs=@('^independent \(win-x86\)$','^independent \(win-x64\)$','^independent \(win-arm64\)$','^bundle$')},
    @{File='independent-native-smoke.yml';Name='Native Windows smoke, update and mandatory measured 192 DPI';RequiredStep='Require exact 192 DPI evidence';Jobs=@('^native \(win-x86,','^native \(win-x64,','^native \(win-arm64,')},
    @{File='independent-source-review.yml';Name='Isolated source build';Jobs=@('^isolated \(win-x86\)$','^isolated \(win-x64\)$','^isolated \(win-arm64\)$')},
    @{File='independent-wimlib-materials.yml';Name='Upstream wimlib materials';Jobs=@('^materials \(x86\)$','^materials \(x64\)$','^materials \(arm64\)$')},
    @{File='independent-windows-vm-acceptance.yml';Name='Real signed offline servicing';Jobs=@('^servicing \(windows-2025, x64\)$','^servicing \(windows-11-arm, arm64\)$')}
)
$results = [Collections.Generic.List[object]]::new()
foreach ($gate in $required) {
    $row = [ordered]@{gate=$gate.Name;workflow=$gate.File;status='MISSING';runId=$null;runAttempt=$null;url=$null;jobs=@();detail=$null}
    try {
        $response = Get-GitHubJson "/actions/workflows/$($gate.File)/runs?head_sha=$Commit&per_page=100"
        $runs = @($response.workflow_runs | Where-Object { $_.head_sha -ceq $Commit } | Sort-Object {[long]$_.id} -Descending)
        if ($runs.Count -gt 0) {
            $run = $runs[0]
            $row.runId = $run.id
            $row.runAttempt = $run.run_attempt
            $row.url = $run.html_url
            $row.status = 'PENDING'
            if ($run.status -eq 'completed') {
                $jobList = Get-GitHubJson "/actions/runs/$($run.id)/attempts/$($run.run_attempt)/jobs?per_page=100"
                $jobs = @($jobList.jobs)
                $row.jobs = @($jobs | ForEach-Object {[ordered]@{name=$_.name;status=$_.status;conclusion=$_.conclusion}})
                if ($jobList.total_count -ne $jobs.Count) { throw 'Incomplete job listing.' }
                $pass = $run.conclusion -eq 'success'
                foreach ($pattern in $gate.Jobs) {
                    $matchesFound = @($jobs | Where-Object { $_.name -cmatch $pattern })
                    if ($matchesFound.Count -ne 1 -or $matchesFound[0].status -ne 'completed' -or $matchesFound[0].conclusion -ne 'success') {
                        $pass = $false
                    } else {
                        $stepName = $null
                        if ($gate.ContainsKey('RequiredStep')) { $stepName = $gate.RequiredStep }
                        elseif ($gate.ContainsKey('BundleStep') -and $matchesFound[0].name -ceq 'bundle') { $stepName = $gate.BundleStep }
                        if ($null -ne $stepName) {
                            $step = @($matchesFound[0].steps | Where-Object { $_.name -ceq $stepName })
                            if ($step.Count -ne 1 -or $step[0].status -ne 'completed' -or $step[0].conclusion -ne 'success') { $pass = $false }
                        }
                    }
                }
                $row.status = if ($pass) { 'PASS' } else { 'NOT_PASSED' }
                $row.detail = $run.conclusion
            }
        }
    } catch {
        $row.status = 'UNAVAILABLE'
        # Do not include request headers, auth tokens, or raw HTTP objects.
        $row.detail = 'GitHub evidence could not be retrieved or was incomplete.'
    }
    $results.Add($row)
}
$automatedPassed = @($results.ToArray() | Where-Object { $_.status -ne 'PASS' }).Count -eq 0
$external = @(
    [ordered]@{gate='Physical 4K display';status='NOT_VERIFIED';detail='Mandatory measured 192 DPI is now in the native CI gate; hosted virtual resolution does not verify physical 4K hardware.'},
    [ordered]@{gate='Production publisher and feed';status='REQUIRES_REVIEW';detail='Provision separate trusted manifest and Authenticode signing identities, a production HTTPS RFC 3161 TSA, signed release and HTTPS feed; CI fixture keys and TSA are not production credentials.'},
    [ordered]@{gate='Independent and third-party redistribution';status='REQUIRES_REVIEW';detail='Confirm application provenance, applicable source and notices, and redistribution authorization.'}
)
$report = [ordered]@{
    repository=$repository;commit=$Commit;checkedUtc=[DateTime]::UtcNow.ToString('o')
    automatedTestsPassed=$automatedPassed;automated=@($results.ToArray());external=$external
    releaseAuthorized=$false
    note='Only exact-commit runs are accepted. The latest run must pass every required matrix job and the mandatory measured 192-DPI evidence step on all three architectures plus the exact signed bundle evidence gate. OEM candidate discovery is not real servicing. No signing, publication or approval is performed.'
}
$report | ConvertTo-Json -Depth 8
if ($RequireAutomatedTests -and -not $automatedPassed) { exit 1 }
