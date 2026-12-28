param(
    [Parameter(Mandatory)][string]$CandidateDirectory,
    [Parameter(Mandatory)][string]$NoticeDirectory
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = (Resolve-Path -LiteralPath $CandidateDirectory).Path
$notice = (Resolve-Path -LiteralPath $NoticeDirectory).Path
if ([string]::IsNullOrWhiteSpace($env:NUGET_PACKAGES) -or -not [IO.Path]::IsPathFullyQualified($env:NUGET_PACKAGES)) { throw 'An isolated absolute NUGET_PACKAGES directory is required.' }
$noticePattern = '^(LICENSE|THIRD[-_ ]*PARTY[-_ ]*NOTICES)(\.(TXT|MD))?$'
$metadataUri = 'https://builds.dotnet.microsoft.com/dotnet/release-metadata/11.0/releases.json'
$metadata = $null
function Copy-Notices([IO.FileInfo[]]$Files, [string]$Prefix) {
    $i = 0
    foreach ($file in $Files) {
        $i++
        if ($file.Length -lt 1 -or $file.Length -gt 16777216) { throw "Invalid notice length: $Prefix $($file.Name)" }
        Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $notice "$Prefix-$i-$($file.Name).txt")
    }
}
foreach ($rid in @('win-x86','win-x64','win-arm64')) {
    dotnet restore (Join-Path $repo 'independent/DismGui.Independent.vbproj') -r $rid '-p:SelfContained=true'
    if ($LASTEXITCODE -ne 0) { throw 'Runtime restore failed.' }
    dotnet restore (Join-Path $repo 'independent-launcher/IndependentLauncher.vbproj') -r $rid '-p:SelfContained=true'
    if ($LASTEXITCODE -ne 0) { throw 'Launcher runtime restore failed.' }
    foreach ($package in @("microsoft.netcore.app.runtime.$rid","microsoft.windowsdesktop.app.runtime.$rid")) {
        $root = Join-Path $env:NUGET_PACKAGES $package
        $versions = @(Get-ChildItem -LiteralPath $root -Directory)
        if ($versions.Count -ne 1) { throw "Expected exactly one restored runtime package version: $package" }
        $version = $versions[0].Name
        if ($version -cnotmatch '\A11\.0\.[0-9]+\z') { throw "Unexpected stable runtime version: $version" }
        $files = @(Get-ChildItem -LiteralPath $versions[0].FullName -File -Recurse | Where-Object {$_.Name -match $noticePattern})
        Write-Host "Runtime package $package $version notices: $($files.Name -join ', ')"
        if (-not ($files.Name -match '^LICENSE')) { throw "Required runtime license missing: $package" }
        Copy-Notices $files "$package-$version"
        if ($files.Name -match '^THIRD') { continue }
        if ($package -cnotlike 'microsoft.windowsdesktop.app.runtime.*') { throw "Required runtime third-party notices missing: $package" }
        # The official version-matched binary distribution is the authoritative
        # fallback for notices absent from the Desktop NuGet runtime pack.
        if ($null -eq $metadata) {
            $metadata = Invoke-RestMethod -Uri $metadataUri -MaximumRedirection 0 -TimeoutSec 90
        }
        $entries = @($metadata.releases | Where-Object { $_.PSObject.Properties['windowsdesktop'] -and $_.windowsdesktop.version -ceq $version } | ForEach-Object {$_.windowsdesktop.files} | Where-Object { $_.rid -ceq $rid -and $_.name -ceq "windowsdesktop-runtime-$rid.zip" })
        if ($entries.Count -ne 1) { throw "Exact official Desktop runtime distribution not found: $version $rid" }
        $entry = $entries[0]
        $uri = [uri]$entry.url
        $expectedPath = "/dotnet/WindowsDesktop/$version/windowsdesktop-runtime-$version-$rid.zip"
        if ($uri.Scheme -cne 'https' -or $uri.Host -cne 'builds.dotnet.microsoft.com' -or $uri.AbsolutePath -cne $expectedPath -or $uri.Query -or $uri.Fragment -or $entry.hash -cnotmatch '\A[0-9a-fA-F]{128}\z') { throw 'Unexpected official runtime distribution metadata.' }
        $work = Join-Path $env:RUNNER_TEMP ("desktop-notices-" + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $work | Out-Null
        try {
            $zip = Join-Path $work 'desktop.zip'
            Invoke-WebRequest -Uri $uri -OutFile $zip -MaximumRedirection 0 -TimeoutSec 180
            $actual = (Get-FileHash -LiteralPath $zip -Algorithm SHA512).Hash
            if ($actual -ine $entry.hash) { throw "Official Desktop runtime archive hash mismatch: $version $rid" }
            $expanded = Join-Path $work 'expanded'
            Expand-Archive -LiteralPath $zip -DestinationPath $expanded
            $desktop = Join-Path $expanded "shared/Microsoft.WindowsDesktop.App/$version"
            if (-not (Test-Path -LiteralPath $desktop -PathType Container)) { throw 'Official Desktop runtime directory missing.' }
            # Confirm that the DLLs in the selected NuGet pack are the very same
            # binary distribution, including localized resources.
            $matched = 0
            foreach ($sub in @("runtimes/$rid/lib/net11.0","runtimes/$rid/native")) {
                $packPath = Join-Path $versions[0].FullName $sub
                if (-not (Test-Path -LiteralPath $packPath -PathType Container)) { continue }
                foreach ($binary in Get-ChildItem -LiteralPath $packPath -Recurse -File -Filter '*.dll') {
                    $relative = [IO.Path]::GetRelativePath($packPath,$binary.FullName)
                    $official = Join-Path $desktop $relative
                    if (-not (Test-Path -LiteralPath $official -PathType Leaf) -or (Get-FileHash -LiteralPath $binary.FullName -Algorithm SHA256).Hash -cne (Get-FileHash -LiteralPath $official -Algorithm SHA256).Hash) { throw "Desktop binary differs from version-matched official archive: $relative" }
                    $matched++
                }
            }
            if ($matched -lt 10) { throw 'Insufficient matching Desktop runtime binaries.' }
            $archiveNotices = @(Get-ChildItem -LiteralPath $expanded -Recurse -File | Where-Object {$_.Name -match $noticePattern})
            $archiveNames = @($archiveNotices | ForEach-Object Name)
            Write-Host "Official Desktop archive notice candidates: $($archiveNames -join ', ')"
            if ($archiveNames -match '^LICENSE' -and $archiveNames -match '^THIRD') {
                Copy-Notices $archiveNotices "$package-$version-official-distribution"
                $noticeSource = "Official Windows Desktop runtime archive"
            } else {
                # Some Windows Desktop binary archives do not carry their own
                # top-level notices. The corresponding official SDK contains
                # the combined .NET product notices and the WindowsDesktop SDK
                # notices. Require the exact SDK/runtime release relationship.
                $sdkVersion = (& dotnet --version).Trim()
                if ($LASTEXITCODE -ne 0 -or $sdkVersion -cnotmatch '\A11\.0\.[0-9]+\z') { throw 'Cannot identify the exact installed SDK.' }
                $sdkRelease = @($metadata.releases | Where-Object {
                    $_.PSObject.Properties['windowsdesktop'] -and $_.windowsdesktop.version -ceq $version -and
                    $_.PSObject.Properties['sdks'] -and @($_.sdks | Where-Object {$_.version -ceq $sdkVersion}).Count -eq 1
                })
                if ($sdkRelease.Count -ne 1) { throw "Installed SDK $sdkVersion is not in the same official release as Desktop $version." }
                $dotnetExe = (Get-Command dotnet -CommandType Application).Source
                $dotnetRoot = Split-Path -Parent $dotnetExe
                $sdkRoot = Join-Path $dotnetRoot "sdk/$sdkVersion"
                $combined = @(Get-ChildItem -LiteralPath $dotnetRoot -File | Where-Object {$_.Name -match $noticePattern})
                $desktopSdk = @(Get-ChildItem -LiteralPath (Join-Path $sdkRoot 'Sdks/Microsoft.NET.Sdk.WindowsDesktop') -File | Where-Object {$_.Name -match $noticePattern})
                $combinedNames = @($combined | ForEach-Object Name)
                $desktopNames = @($desktopSdk | ForEach-Object Name)
                Write-Host "SDK $sdkVersion product notices: $($combinedNames -join ', '); Desktop SDK notices: $($desktopNames -join ', ')"
                if (-not ($combinedNames -match '^LICENSE') -or -not ($combinedNames -match '^THIRD') -or -not ($desktopNames -match '^LICENSE') -or -not ($desktopNames -match '^THIRD')) { throw 'Exact-release official SDK lacks required product/WindowsDesktop notices.' }
                Copy-Notices $combined "$package-$version-sdk-$sdkVersion-product"
                Copy-Notices $desktopSdk "$package-$version-sdk-$sdkVersion-windowsdesktop"
                $noticeSource = "Official version-matched SDK $sdkVersion product and WindowsDesktop SDK notices"
            }
            [IO.File]::WriteAllText((Join-Path $notice "$package-$version-notice-provenance.txt"),"Official Microsoft version-matched Windows Desktop runtime distribution"+[Environment]::NewLine+"Source: $uri"+[Environment]::NewLine+"SHA512: $actual"+[Environment]::NewLine+"Matching NuGet package DLLs: $matched"+[Environment]::NewLine+"Notice source: $noticeSource"+[Environment]::NewLine)
            Write-Host "Official Desktop runtime $version $rid SHA512 verified; $matched matching DLLs; notices: $noticeSource"
        } finally {
            Remove-Item -LiteralPath $work -Recurse -Force
        }
    }
}
