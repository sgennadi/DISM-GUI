param(
    [Parameter(Mandatory)][ValidateSet('x86','x64','arm64')][string]$Architecture,
    [Parameter(Mandatory)][string]$BundleDirectory,
    [Parameter(Mandatory)][string]$CandidateDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$version = '5.0.0'
$commit = '040551bd6a4b320bc8b1b7fc82d70a87effd2e75'
$pin = '1D7AD28D01977C6A94382B464A4C1EB4BE830AF06749A7D9D320EB42FF173442'
$bundle = (Resolve-Path -LiteralPath $BundleDirectory).Path
$candidate = (Resolve-Path -LiteralPath $CandidateDirectory).Path
if (Test-Path -LiteralPath $OutputDirectory) { throw 'Output must be new.' }
$output = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$work = Join-Path $env:RUNNER_TEMP ("single-exe-build-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $public = Get-Content -LiteralPath (Join-Path $PSScriptRoot '../production-publisher-public.json') -Raw | ConvertFrom-Json
    if ($public.publisherSpkiSha256 -cne $pin) { throw 'Publisher pin mismatch.' }
    $cert = Join-Path $work 'trusted.cer'
    [IO.File]::WriteAllBytes($cert,[Convert]::FromBase64String($public.certificateDerBase64))
    $result = & (Join-Path $candidate 'independent-release/Confirm-IndependentReleaseBundle.ps1') -BundleDirectory $bundle -TrustedPublisherCertificate $cert
    if ($result.Commit -cne $commit -or $result.Version -cne $version -or $result.PublisherSHA256 -cne $pin -or $result.FilesVerified -ne 15 -or $result.SignaturesVerified -ne 4) { throw 'Production bundle failed independent verification.' }
    $result | ConvertTo-Json -Depth 5 | Out-Host
    $payload = Join-Path $work 'payload'
    New-Item -ItemType Directory -Path $payload | Out-Null
    foreach ($file in @('publisher.spki','bundle.json','bundle.sig')) {
        Copy-Item -LiteralPath (Join-Path $bundle $file) -Destination (Join-Path $payload $file)
    }
    foreach ($file in @('release.json','release.sig')) {
        Copy-Item -LiteralPath (Join-Path $bundle "feed/$Architecture/$file") -Destination (Join-Path $payload $file)
    }
    Copy-Item -LiteralPath (Join-Path $bundle "launchers/$Architecture/DISM GUI Launcher.exe") -Destination (Join-Path $payload 'launcher.exe')
    Copy-Item -LiteralPath (Join-Path $bundle "feed/$Architecture/DISM-GUI-Independent-$version-win-$Architecture.zip") -Destination (Join-Path $payload 'package.zip')
    $project = Join-Path $PSScriptRoot 'SingleExe.vbproj'
    $publish = Join-Path $work 'publish'
    $sdk = (& dotnet --version).Trim()
    if ($LASTEXITCODE -ne 0 -or $sdk -cne '11.0.101') { throw "Unexpected SDK for matched runtime notices: $sdk" }
    $env:NUGET_PACKAGES = Join-Path $work 'nuget'
    dotnet publish $project -c Release -r "win-$Architecture" --self-contained true '-p:PublishSingleFile=true' '-p:EnableCompressionInSingleFile=true' '-p:PublishReadyToRun=false' '-p:Version=5.0.0' '-p:ContinuousIntegrationBuild=true' "-p:PayloadDirectory=$payload" -o $publish | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Single executable build failed.' }
    foreach ($family in @('microsoft.netcore.app.runtime','microsoft.windowsdesktop.app.runtime')) {
        $versions = @(Get-ChildItem -LiteralPath (Join-Path $env:NUGET_PACKAGES "$family.win-$Architecture") -Directory)
        if ($versions.Count -ne 1 -or $versions[0].Name -cne '11.0.1') { throw "Runtime pack does not match the reviewed notices: $family" }
    }
    $exe = Join-Path $output "DISM-GUI-Independent-$version-win-$Architecture.exe"
    Copy-Item -LiteralPath (Join-Path $publish 'DISM GUI Independent.exe') -Destination $exe
    $file = Get-Item -LiteralPath $exe
    if ($file.Length -lt 1000000 -or $file.Length -gt 500000000) { throw 'Unexpected single EXE size.' }
    $hash = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash
    Write-Host "Single executable: $($file.Name) | $($file.Length) bytes | SHA256 $hash"
    [IO.File]::WriteAllText((Join-Path $output "SHA256-$Architecture.txt"),"$hash  $($file.Name)"+[Environment]::NewLine,[Text.UTF8Encoding]::new($false))
} finally {
    Remove-Item -LiteralPath $work -Recurse -Force
}
