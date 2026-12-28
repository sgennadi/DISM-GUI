param(
    [Parameter(Mandatory)][string]$BundleDirectory,
    [Parameter(Mandatory)][string]$CandidateDirectory,
    [Parameter(Mandatory)][string]$PublisherMetadata,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$version = '5.0.0'
$commit = '040551bd6a4b320bc8b1b7fc82d70a87effd2e75'
$pin = '1D7AD28D01977C6A94382B464A4C1EB4BE830AF06749A7D9D320EB42FF173442'
$bundle = (Resolve-Path -LiteralPath $BundleDirectory).Path
$candidate = (Resolve-Path -LiteralPath $CandidateDirectory).Path
if (Test-Path -LiteralPath $OutputDirectory) { throw 'Publication staging must be new.' }
$out = New-Item -ItemType Directory -Path $OutputDirectory
$trusted = Join-Path $out.FullName 'trusted-publisher.cer'
$publisher = Get-Content -LiteralPath $PublisherMetadata -Raw | ConvertFrom-Json
if ($publisher.publisherSpkiSha256 -cne $pin -or $publisher.feedBase -cne 'https://sgennadi.github.io/DISM-GUI/independent/stable/' -or $publisher.manifestOnly -ne $true) { throw 'Unexpected public publisher identity.' }
[IO.File]::WriteAllBytes($trusted,[Convert]::FromBase64String($publisher.certificateDerBase64))
$result = & (Join-Path $candidate 'independent-release/Confirm-IndependentReleaseBundle.ps1') -BundleDirectory $bundle -TrustedPublisherCertificate $trusted
if ($result.Commit -cne $commit -or $result.Version -cne $version -or $result.PublisherSHA256 -cne $pin -or $result.SignaturesVerified -ne 4 -or $result.FilesVerified -ne 15 -or $result.AuthenticodeVerified -ne 0 -or (@($result.Architectures | Sort-Object) -join ',') -cne 'arm64,x64,x86') { throw 'Unexpected signed bundle verification results.' }
$result | ConvertTo-Json -Depth 4 | Out-Host
$manifest = Get-Content -LiteralPath (Join-Path $bundle 'bundle.json') -Raw | ConvertFrom-Json
$site = Join-Path $out.FullName 'site'
$assets = Join-Path $out.FullName 'assets'
New-Item -ItemType Directory -Path $site,$assets | Out-Null
$feed = Join-Path $site 'independent/stable'
New-Item -ItemType Directory -Path $feed | Out-Null
function Assert-VerifiedCopy([string]$Path,[string]$ManifestName) {
    $entry = @($manifest.files | Where-Object {$_.path -ceq $ManifestName})
    if ($entry.Count -ne 1 -or (Get-Item -LiteralPath $Path).Length -ne $entry[0].bytes -or (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -cne $entry[0].sha256) { throw "Staged bytes do not match the signed bundle: $ManifestName" }
}
foreach ($arch in @('x86','x64','arm64')) {
    $source = Join-Path $bundle "feed/$arch"
    $siteArch = Join-Path $feed $arch
    $stage = Join-Path $out.FullName "bootstrap-$arch"
    $package = Join-Path $stage 'package'
    New-Item -ItemType Directory -Path $siteArch,$package | Out-Null
    $zipName = "DISM-GUI-Independent-$version-win-$arch.zip"
    foreach ($name in @('release.json','release.sig',$zipName)) {
        $from = Join-Path $source $name
        $toSite = Join-Path $siteArch $name
        $toPackage = Join-Path $package $name
        Copy-Item -LiteralPath $from -Destination $toSite
        Copy-Item -LiteralPath $from -Destination $toPackage
        Assert-VerifiedCopy $toSite "feed/$arch/$name"
        Assert-VerifiedCopy $toPackage "feed/$arch/$name"
    }
    $launcher = Join-Path $stage 'DISM GUI Launcher.exe'
    Copy-Item -LiteralPath (Join-Path $bundle "launchers/$arch/DISM GUI Launcher.exe") -Destination $launcher
    Assert-VerifiedCopy $launcher "launchers/$arch/DISM GUI Launcher.exe"
    $install = @(
        '@echo off',
        'setlocal EnableExtensions DisableDelayedExpansion',
        'start "" /wait "%~dp0DISM GUI Launcher.exe" --setup "%~dp0package"',
        'if errorlevel 1 (',
        '  echo Setup failed. See diagnostics. Existing installations are not overwritten.',
        '  pause',
        '  exit /b 1',
        ')',
        ('start "" "%LOCALAPPDATA%\DISM GUI Independent-' + $arch + '\DISM GUI Launcher.exe"'),
        'exit /b 0'
    ) -join "\r\n"
    # The bootstrap batch file never elevates or changes security settings.
    [IO.File]::WriteAllText((Join-Path $stage 'Install.cmd'),$install.Replace('\r\n',[Environment]::NewLine)+[Environment]::NewLine,[Text.Encoding]::ASCII)
    $readme = @(
        "DISM GUI Independent $version stable | $arch",
        'Extract the entire ZIP into a local NTFS folder. Do not run from inside the ZIP.',
        'Verify the published ZIP SHA256 against the official GitHub release before running.',
        'Run Install.cmd once as your normal user. It invokes the pinned launcher --setup.',
        "Installed launcher: %LOCALAPPDATA%\DISM GUI Independent-$arch\DISM GUI Launcher.exe",
        'For subsequent launches use the installed launcher. Do not run initial setup again.',
        'The EXE is not Authenticode signed. The launcher uses the embedded RSA-PSS publisher pin to authenticate update manifests and signed package digests.',
        'A Windows reputation warning may occur; do not disable SmartScreen or other security settings.',
        'The application payload includes license and source materials.',
        "Publisher SPKI SHA256: $pin",
        'Update feed: https://sgennadi.github.io/DISM-GUI/independent/stable/'
    ) -join [Environment]::NewLine
    [IO.File]::WriteAllText((Join-Path $stage 'README.txt'),$readme,[Text.UTF8Encoding]::new($false))
    $dest = Join-Path $assets "DISM-GUI-Independent-$version-Setup-win-$arch.zip"
    [IO.Compression.ZipFile]::CreateFromDirectory($stage,$dest,[IO.Compression.CompressionLevel]::NoCompression,$false)
    $archive = [IO.Compression.ZipFile]::OpenRead($dest)
    try {
        if ($archive.Entries.Count -ne 6) { throw "Unexpected initial installer ZIP file count: $arch" }
        foreach ($path in @('DISM GUI Launcher.exe','package/release.json','package/release.sig',"package/$zipName")) {
            $entry = $archive.GetEntry($path)
            if ($null -eq $entry) { throw "Missing installer ZIP entry: $path" }
            $expectedPath = if ($path -ceq 'DISM GUI Launcher.exe') {"launchers/$arch/DISM GUI Launcher.exe"} else {"feed/$arch/" + $path.Substring(8)}
            $expected = @($manifest.files | Where-Object {$_.path -ceq $expectedPath})
            $stream = $entry.Open()
            try {
                if ($expected.Count -ne 1 -or $entry.Length -ne $expected[0].bytes -or [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) -cne $expected[0].sha256) { throw "Installer ZIP contents differ from signed bundle: $path" }
            } finally { $stream.Dispose() }
        }
    } finally { $archive.Dispose() }
    Remove-Item -LiteralPath $stage -Recurse -Force
}
foreach ($name in @('bundle.json','bundle.sig','publisher.cer','publisher.spki','source-inventory.json')) {
    Copy-Item -LiteralPath (Join-Path $bundle $name) -Destination (Join-Path $assets $name)
}
$hashes = @(Get-ChildItem -LiteralPath $assets -File | Sort-Object Name | ForEach-Object { "{0}  {1}" -f (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash,$_.Name })
[IO.File]::WriteAllLines((Join-Path $assets 'SHA256SUMS.txt'),$hashes,[Text.UTF8Encoding]::new($false))
[IO.File]::WriteAllText((Join-Path $site 'index.html'),'<!doctype html><html lang="en"><meta charset="utf-8"><title>DISM GUI Independent Updates</title><p>Stable signed update feed. <a href="https://github.com/sgennadi/DISM-GUI/releases/tag/independent-v5.0.0">Official release</a>.</p></html>',[Text.UTF8Encoding]::new($false))
$siteBytes = (Get-ChildItem -LiteralPath $site -File -Recurse | Measure-Object Length -Sum).Sum
if ($siteBytes -gt 950000000) { throw 'Pages site exceeds conservative publication size limit.' }
Write-Host "Verified staged release and Pages feed: $siteBytes bytes."
