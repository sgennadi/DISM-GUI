[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Repository,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{40}\z')][string]$Commit,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$FeedBase,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-fA-F]{40}\z')][string]$CertificateThumbprint,
    [Parameter(Mandatory)][string]$ApplicationNoticesDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateSet('x86','x64','arm64')][string[]]$Architecture = @('x86','x64','arm64'),
    [ValidatePattern('\A[0-9a-fA-F]{40}\z')][string]$AuthenticodeCertificateThumbprint,
    [string]$AuthenticodeSignToolPath,
    [string]$AuthenticodeTimestampServer,
    [switch]$AllowUntimestampedAuthenticodeCandidate
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (-not $IsWindows) { throw 'Use PowerShell 7+ on Windows.' }
$authenticodeRequested = -not [string]::IsNullOrWhiteSpace($AuthenticodeCertificateThumbprint)
$timestampRequested = -not [string]::IsNullOrWhiteSpace($AuthenticodeTimestampServer)
if ($authenticodeRequested) {
    if ($AuthenticodeCertificateThumbprint -ieq $CertificateThumbprint -or [string]::IsNullOrWhiteSpace($AuthenticodeSignToolPath) -or $timestampRequested -eq $AllowUntimestampedAuthenticodeCandidate.IsPresent) { throw 'Use a separate code-signing certificate, SDK SignTool and timestamp server or explicit internal candidate mode.' }
} elseif (-not [string]::IsNullOrWhiteSpace($AuthenticodeSignToolPath) -or $timestampRequested -or $AllowUntimestampedAuthenticodeCandidate) { throw 'Incomplete Authenticode signing configuration.' }
$authenticodeMode = if ($timestampRequested) { 'timestamped' } elseif ($authenticodeRequested) { 'internal-untimestamped' } else { 'not-requested' }
$parsed = [version]::Parse($Version)
if ($parsed.Build -lt 0 -or $parsed.Revision -ne -1 -or $parsed.ToString(3) -cne $Version) { throw 'Expected canonical major.minor.patch release version.' }
$uri = $null
if ($FeedBase.Length -gt 512 -or -not [uri]::TryCreate($FeedBase,[UriKind]::Absolute,[ref]$uri) -or $uri.Scheme -cne 'https' -or $uri.HostNameType -ne [UriHostNameType]::Dns -or -not $uri.IsDefaultPort -or $uri.UserInfo.Length -or $uri.Query.Length -or $uri.Fragment.Length -or $uri.AbsolutePath -cnotmatch '\A/(?:[A-Za-z0-9_-]+/)+\z' -or $uri.AbsoluteUri -cne $FeedBase) { throw 'Feed base must be a canonical HTTPS DNS directory URL.' }
$architectures = @($Architecture | ForEach-Object { $_.ToLowerInvariant() })
if ($architectures.Count -lt 1 -or $architectures.Count -gt 3 -or @($architectures | Sort-Object -Unique).Count -ne $architectures.Count) { throw 'Invalid or duplicate architecture.' }
function FixedPath([string]$Path) {
    if (-not [IO.Path]::IsPathFullyQualified($Path) -or $Path.StartsWith('\\',[StringComparison]::Ordinal)) { throw 'Use absolute local release paths.' }
    $full = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Path))
    $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($full))
    if ($drive.DriveType -ne [IO.DriveType]::Fixed -or $drive.DriveFormat -ine 'NTFS') { throw 'Use fixed local NTFS storage.' }
    return $full
}
function Assert-PlainDirectory([string]$Path) {
    $dir = [IO.DirectoryInfo]::new($Path)
    while ($null -ne $dir) {
        if (-not $dir.Exists -or ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Invalid release directory or ancestor.' }
        $dir = $dir.Parent
    }
}
function New-PrivateDirectory([string]$Path) {
    if (Test-Path -LiteralPath $Path) { throw 'Release workspace already exists.' }
    Assert-PlainDirectory ([IO.Path]::GetDirectoryName($Path))
    $security = [Security.AccessControl.DirectorySecurity]::new()
    $security.SetAccessRuleProtection($true,$false)
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        foreach ($sid in @($identity.User,[Security.Principal.SecurityIdentifier]::new('S-1-5-18'),[Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))) {
            $rule = [Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow')
            $security.AddAccessRule($rule)
        }
        [IO.FileSystemAclExtensions]::CreateDirectory($security,$Path) | Out-Null
    } finally { $identity.Dispose() }
}
function Copy-NewLockedFile([string]$Source,[string]$Destination,[long]$Maximum) {
    $file = [IO.FileInfo]::new($Source)
    if (-not $file.Exists -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Invalid release input file.' }
    $inputStream = [IO.FileStream]::new($file.FullName,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    try {
        if ($inputStream.Length -lt 1 -or $inputStream.Length -gt $Maximum) { throw 'Release input file size outside limit.' }
        $outputStream = [IO.FileStream]::new($Destination,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
        try { $inputStream.CopyTo($outputStream); $outputStream.Flush($true) } finally { $outputStream.Dispose() }
    } finally { $inputStream.Dispose() }
}
function Assert-LauncherPE([string]$Path,[string]$Arch) {
    Add-Type -AssemblyName System.Reflection.Metadata
    $stream = [IO.File]::OpenRead($Path)
    try {
        $reader = [Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            $headers = $reader.PEHeaders
            $machine = @{x86='I386';x64='Amd64';arm64='Arm64'}[$Arch]
            if ($null -eq $headers.PEHeader -or $headers.CoffHeader.Machine.ToString() -cne $machine -or $null -ne $headers.CorHeader -or ($headers.CoffHeader.Characteristics -band [Reflection.PortableExecutable.Characteristics]::Dll) -or $headers.PEHeader.AddressOfEntryPoint -eq 0) { throw "Unexpected launcher PE identity: $Arch" }
        } finally { $reader.Dispose() }
    } finally { $stream.Dispose() }
    $fileVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($Path)
    if ($fileVersion.FileMajorPart -ne $parsed.Major -or $fileVersion.FileMinorPart -ne $parsed.Minor -or $fileVersion.FileBuildPart -ne $parsed.Build -or $fileVersion.FilePrivatePart -ne 0) { throw "Launcher file version mismatch: $Arch" }
}
$repo = FixedPath $Repository
$target = FixedPath $OutputDirectory
$notices = FixedPath $ApplicationNoticesDirectory
Assert-PlainDirectory $repo
Assert-PlainDirectory $notices
Assert-PlainDirectory ([IO.Path]::GetDirectoryName($target))
if (Test-Path -LiteralPath $target) { throw 'Release bundle output already exists.' }
$repoRoot = FixedPath ((& git -C $repo rev-parse --show-toplevel).Trim())
$prefix = $repoRoot + [IO.Path]::DirectorySeparatorChar
if ($target.Equals($repoRoot,[StringComparison]::OrdinalIgnoreCase) -or $target.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)) { throw 'Bundle output must be outside the source repository.' }
$noticeFiles = @([IO.DirectoryInfo]::new($notices).EnumerateFileSystemInfos())
if ($noticeFiles.Count -lt 1 -or $noticeFiles.Count -gt 128) { throw 'Application and dependency notices must be supplied.' }
foreach ($notice in $noticeFiles) {
    if ($notice -isnot [IO.FileInfo] -or ($notice.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $notice.Name -cnotmatch '\A[A-Za-z0-9_-][A-Za-z0-9_. -]{0,99}\.(?:txt|md|json|spdx)\z' -or $notice.Length -lt 1 -or $notice.Length -gt 10485760) { throw 'Unexpected application notice entry.' }
}
$cert = Get-Item -LiteralPath "Cert:\CurrentUser\My\$CertificateThumbprint"
$key = $null
$work = $null
$published = $false
try {
    if (-not $cert.HasPrivateKey -or $cert.NotBefore -gt [DateTime]::Now -or $cert.NotAfter -lt [DateTime]::Now) { throw 'Signing certificate is unavailable or outside its validity period.' }
    $key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
    if ($null -eq $key -or $key.KeySize -lt 3072 -or $key.KeySize -gt 8192) { throw 'RSA publisher key size outside policy.' }
    $work = Join-Path ([IO.Path]::GetDirectoryName($target)) ('candidate-work-' + [guid]::NewGuid().ToString('N'))
    New-PrivateDirectory $work
    $stagedNotices = Join-Path $work 'application-notices'
    New-Item -ItemType Directory -Path $stagedNotices | Out-Null
    foreach ($notice in $noticeFiles) { Copy-NewLockedFile $notice.FullName (Join-Path $stagedNotices $notice.Name) 10485760 }
    $noticeFiles = @([IO.DirectoryInfo]::new($stagedNotices).EnumerateFiles())
    $review = Join-Path $work 'review'
    & (Join-Path $PSScriptRoot 'Export-IndependentSourceReview.ps1') -Repository $repoRoot -Commit $Commit -OutputDirectory $review
    $snapshot = Join-Path $review 'source'
    $releaseTools = Join-Path $snapshot 'independent-release'
    $runningScript = [IO.File]::ReadAllText($PSCommandPath).Replace("`r`n","`n")
    $committedScript = [IO.File]::ReadAllText((Join-Path $releaseTools 'New-IndependentReleaseBundle.ps1')).Replace("`r`n","`n")
    if ($runningScript -cne $committedScript) { throw 'Run the bundle builder from the exact candidate commit.' }
    if ($authenticodeRequested) {
        Import-Module (Join-Path $releaseTools 'IndependentAuthenticode.psm1') -Force
    }
    $bundle = Join-Path $work 'bundle'
    New-PrivateDirectory $bundle
    $trustedCert = Join-Path $work 'trusted-publisher.cer'
    $spki = Join-Path $work 'trusted-publisher.spki'
    [IO.File]::WriteAllBytes($trustedCert,$cert.RawData)
    & (Join-Path $releaseTools 'Export-IndependentPublisherKey.ps1') -CertificateThumbprint $CertificateThumbprint -OutputFile $spki | Out-Host
    $publisherHash = (Get-FileHash -LiteralPath $spki -Algorithm SHA256).Hash
    Copy-NewLockedFile $trustedCert (Join-Path $bundle 'publisher.cer') 65536
    Copy-NewLockedFile $spki (Join-Path $bundle 'publisher.spki') 65536
    Copy-NewLockedFile (Join-Path $review 'source-inventory.json') (Join-Path $bundle 'source-inventory.json') 1048576
    $feedRoot = Join-Path $bundle 'feed'
    $launcherRoot = Join-Path $bundle 'launchers'
    New-Item -ItemType Directory -Path $feedRoot,$launcherRoot | Out-Null
    $authenticode = [Collections.Generic.List[object]]::new()
    Push-Location $snapshot
    try {
        $sdk = (& dotnet --version).Trim()
        if ($sdk -notmatch '^11\.0\.') { throw "The exact candidate requires the .NET 11 SDK: $sdk" }
        foreach ($arch in $architectures) {
            $rid = "win-$arch"
            $gui = Join-Path $work "gui-$arch"
            $launcher = Join-Path $work "launcher-$arch"
            $materials = Join-Path $work "materials-$arch"
            & (Join-Path $releaseTools 'Get-WimlibReleaseMaterials.ps1') -Architecture $arch -OutputDirectory $materials -RetainVerifiedBinary | Out-Host
            dotnet publish independent/DismGui.Independent.vbproj -c Release -r $rid --self-contained true -p:PublishSingleFile=true -p:PublishReadyToRun=false "-p:Version=$Version" -p:ContinuousIntegrationBuild=true -o $gui | Out-Host
            $guiExe = Join-Path $gui 'DISM GUI Independent.exe'
            $guiEvidence = if ($authenticodeRequested) {
                Set-IndependentAuthenticodeSignature -Executable $guiExe -CertificateThumbprint $AuthenticodeCertificateThumbprint -SignToolPath $AuthenticodeSignToolPath -TimestampServer $AuthenticodeTimestampServer -AllowUntimestampedCandidate:$AllowUntimestampedAuthenticodeCandidate
            } else { [pscustomobject]@{status=(Get-AuthenticodeSignature -LiteralPath $guiExe).Status.ToString()} }
            $native = Join-Path $gui "native/$arch"
            New-Item -ItemType Directory -Path $native -Force | Out-Null
            foreach ($dll in Get-ChildItem -LiteralPath (Join-Path $materials "native/$arch") -File -Filter '*.dll') { Copy-NewLockedFile $dll.FullName (Join-Path $native $dll.Name) 8388608 }
            $licenses = Join-Path $materials 'licenses'
            foreach ($notice in $noticeFiles) { Copy-NewLockedFile $notice.FullName (Join-Path $licenses $notice.Name) 10485760 }
            $package = & (Join-Path $releaseTools 'New-SignedIndependentRelease.ps1') -SourceDirectory $gui -LicenseDirectory $licenses -WimlibBinaryZip (Join-Path $materials 'verified-wimlib-binary.zip') -OutputDirectory (Join-Path $feedRoot $arch) -Version $Version -Architecture $arch -CertificateThumbprint $CertificateThumbprint
            if ($package.Version -cne $Version -or $package.Architecture -cne $arch -or $package.PublisherKeySHA256 -cne $publisherHash) { throw 'Unexpected signed package identity.' }
            dotnet publish independent-launcher/IndependentLauncher.vbproj -c Release -r $rid --self-contained true -p:PublishSingleFile=true -p:PublishReadyToRun=false "-p:Version=$Version" -p:ContinuousIntegrationBuild=true "-p:IndependentPublisherKeyFile=$spki" "-p:IndependentInitialRelease=$Version" "-p:IndependentFeedBase=$FeedBase" -p:IndependentAutoUpdate=true -o $launcher | Out-Host
            $launcherExe = Join-Path $launcher 'DISM GUI Launcher.exe'
            $launcherEvidence = if ($authenticodeRequested) {
                Set-IndependentAuthenticodeSignature -Executable $launcherExe -CertificateThumbprint $AuthenticodeCertificateThumbprint -SignToolPath $AuthenticodeSignToolPath -TimestampServer $AuthenticodeTimestampServer -AllowUntimestampedCandidate:$AllowUntimestampedAuthenticodeCandidate
            } else { [pscustomobject]@{status=(Get-AuthenticodeSignature -LiteralPath $launcherExe).Status.ToString()} }
            Assert-LauncherPE $launcherExe $arch
            $destination = Join-Path $launcherRoot $arch
            New-Item -ItemType Directory -Path $destination | Out-Null
            Copy-NewLockedFile $launcherExe (Join-Path $destination 'DISM GUI Launcher.exe') 1073741824
            $authenticode.Add([ordered]@{architecture=$arch;gui=$guiEvidence;launcher=$launcherEvidence})
        }
    } finally { Pop-Location }
    $files = @(Get-ChildItem -LiteralPath $bundle -Recurse -File | Sort-Object FullName | ForEach-Object {
        [ordered]@{path=[IO.Path]::GetRelativePath($bundle,$_.FullName).Replace('\','/');bytes=$_.Length;sha256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash}
    })
    $data = [ordered]@{schema=1;product='DISM-GUI-Independent';commit=$Commit;version=$Version;architectures=$architectures;feedBase=$FeedBase;publisherSha256=$publisherHash;sdk=$sdk;authenticodeMode=$authenticodeMode;authenticodeSigner=$AuthenticodeCertificateThumbprint;authenticode=@($authenticode.ToArray());files=$files;releaseAuthorized=$false}
    $bytes = [Text.UTF8Encoding]::new($false).GetBytes(($data | ConvertTo-Json -Depth 6 -Compress))
    $signature = $key.SignData($bytes,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pss)
    [IO.File]::WriteAllBytes((Join-Path $bundle 'bundle.json'),$bytes)
    [IO.File]::WriteAllBytes((Join-Path $bundle 'bundle.sig'),$signature)
    $verify = @{BundleDirectory=$bundle;TrustedPublisherCertificate=$trustedCert}
    if ($authenticodeRequested) {
        $verify.ExpectedAuthenticodeThumbprint = $AuthenticodeCertificateThumbprint
        $verify.RequireTimestampedAuthenticode = $timestampRequested
    }
    $verified = & (Join-Path $releaseTools 'Confirm-IndependentReleaseBundle.ps1') @verify
    if ($verified.Commit -cne $Commit -or $verified.Version -cne $Version -or $verified.PublisherSHA256 -cne $publisherHash) { throw 'Verified bundle identity mismatch.' }
    [IO.Directory]::Move($bundle,$target)
    $published = $true
    [pscustomobject]@{Directory=$target;Commit=$Commit;Version=$Version;Architectures=$architectures;PublisherSHA256=$publisherHash;FilesVerified=$verified.FilesVerified;SignaturesVerified=$verified.SignaturesVerified;AuthenticodeMode=$authenticodeMode;Authenticode=$authenticode.ToArray();AuthenticodeVerified=$verified.AuthenticodeVerified;ReleaseAuthorized=$false}
} finally {
    if ($null -ne $key) { $key.Dispose() }
    $cert.Dispose()
    if ($null -ne $work -and (Test-Path -LiteralPath $work)) {
        if ($published) {
            # Only our unique private build directory is eligible for cleanup.
            # Preserve it if a reparse point or cleanup failure is discovered.
            try {
                if (@(Get-ChildItem -LiteralPath $work -Recurse -Force | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count) { throw 'Unexpected reparse point in work directory.' }
                Remove-Item -LiteralPath $work -Recurse -Force
            } catch { Write-Warning "Private build workspace retained: $work" }
        } else { Write-Warning "Unpublished private build workspace retained: $work" }
    }
}
