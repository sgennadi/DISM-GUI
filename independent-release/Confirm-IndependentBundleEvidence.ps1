[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ReportDirectory,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$Commit
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# Validate a review report, not the signed application. The archive SHA-256
# and its provenance must be independently verified against the exact CI run.
function Assert-UniqueJsonProperties([System.Text.Json.JsonElement]$Element) {
    if ($Element.ValueKind -eq [System.Text.Json.JsonValueKind]::Object) {
        $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($property in $Element.EnumerateObject()) {
            if (-not $names.Add($property.Name)) { throw 'Duplicate bundle report property.' }
            Assert-UniqueJsonProperties $property.Value
        }
    } elseif ($Element.ValueKind -eq [System.Text.Json.JsonValueKind]::Array) {
        foreach ($item in $Element.EnumerateArray()) { Assert-UniqueJsonProperties $item }
    }
}
function Assert-ExactProperties($Object,[string[]]$Names) {
    if ($Object -isnot [Collections.IDictionary] -or $Object.Count -ne $Names.Count) { throw 'Unexpected bundle report structure.' }
    foreach ($name in $Names) {
        if ($name -cnotin @($Object.Keys)) { throw "Missing bundle report property: $name" }
    }
}
function Assert-Hex($Value,[int]$Length) {
    if ($Value -isnot [string] -or $Value -cnotmatch ('\A[0-9A-F]{' + $Length + '}\z')) { throw 'Invalid bundle report fingerprint.' }
}
function Assert-Number($Object,[string]$Name,[int]$Expected) {
    $value = $Object[$Name]
    if (($value -isnot [long] -and $value -isnot [int]) -or $value -ne $Expected) { throw "Incorrect bundle report count: $Name" }
}
function Assert-Packages($Packages,[switch]$Timestamped) {
    if ($Packages -isnot [array] -or $Packages.Count -ne 3) { throw 'Expected three package evidence rows.' }
    $remaining = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($arch in @('x86','x64','arm64')) { $null = $remaining.Add($arch) }
    $keys = @('architecture','archiveSha256','launcherSha256')
    if ($Timestamped) { $keys += 'guiSha256' }
    foreach ($entry in $Packages) {
        Assert-ExactProperties $entry $keys
        if ($entry.architecture -isnot [string] -or -not $remaining.Remove($entry.architecture)) { throw 'Unexpected or duplicate bundle architecture.' }
        foreach ($key in $keys | Where-Object { $_ -cne 'architecture' }) { Assert-Hex $entry[$key] 64 }
    }
    if ($remaining.Count -ne 0) { throw 'Missing bundle architecture evidence.' }
}
$root = [IO.Path]::GetFullPath($ReportDirectory)
$dir = [IO.DirectoryInfo]::new($root)
while ($null -ne $dir) {
    if (-not $dir.Exists -or ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Missing or reparse bundle report directory.' }
    $dir = $dir.Parent
}
$path = Join-Path $root 'bundle-review.json'
$file = [IO.FileInfo]::new($path)
if (-not $file.Exists -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $file.Length -lt 1 -or $file.Length -gt 65536) { throw 'Missing or invalid bundle report.' }
$stream = [IO.FileStream]::new($path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
try {
    if ($stream.Length -lt 1 -or $stream.Length -gt 65536) { throw 'Invalid locked bundle report length.' }
    $reader = [IO.StreamReader]::new($stream,[Text.UTF8Encoding]::new($false,$true),$true,4096,$true)
    try { $json = $reader.ReadToEnd() } finally { $reader.Dispose() }
    $stream.Position = 0
    $sha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream))
} finally { $stream.Dispose() }
$doc = [System.Text.Json.JsonDocument]::Parse($json,[System.Text.Json.JsonDocumentOptions]::new())
try { Assert-UniqueJsonProperties $doc.RootElement } finally { $doc.Dispose() }
$data = $json | ConvertFrom-Json -AsHashtable -Depth 8
$flags = @('wrongPublisherRejected','changedLauncherRejected','extraFileRejected','actualInstall','fixtureKeyDeleted','timestampRequiredRejected','wrongAuthenticodePublisherRejected','authenticodeFixtureRemoved','timestampedActualInstall','timestampFixtureTrustRemoved','timestampFixtureKeysRemoved','timestampHttpRejected','timestampUntrustedTlsRejected','timestampReplayRejected','timestampTamperedTokenRejected','timestampRedirectRejected','timestampOversizedRejected','timestampRejectedFilesUnchanged')
$counts = [ordered]@{filesVerified=15;signaturesVerified=4;authenticodeVerified=6;timestampedFilesVerified=15;timestampedSignaturesVerified=4;timestampedAuthenticodeVerified=6;timestampRequests=6}
$keys = @('commit','result','releaseAuthorized','error','packages','timestampedPackages','timestampedCodeSigner','timestampedTimestampSigner','timestampedManifestPublisher') + $flags + @($counts.Keys)
Assert-ExactProperties $data $keys
if ($data.commit -cne $Commit -or $data.result -cne 'PASS' -or $data.releaseAuthorized -isnot [bool] -or $data.releaseAuthorized -or $null -ne $data.error) { throw 'Bundle report identity or result mismatch.' }
foreach ($name in $flags) { if ($data[$name] -isnot [bool] -or -not $data[$name]) { throw "Bundle acceptance not established: $name" } }
foreach ($name in $counts.Keys) { Assert-Number $data $name $counts[$name] }
Assert-Hex $data.timestampedCodeSigner 40
Assert-Hex $data.timestampedTimestampSigner 40
Assert-Hex $data.timestampedManifestPublisher 64
if ($data.timestampedCodeSigner -ceq $data.timestampedTimestampSigner) { throw 'Distinct signing and timestamp certificates required.' }
Assert-Packages $data.packages
Assert-Packages $data.timestampedPackages -Timestamped
[pscustomobject]@{commit=$Commit;result='PASS';reportSha256=$sha256;timestampedExecutables=6;timestampedPackages=3;negativeTimestampChecks=6;releaseAuthorized=$false}
