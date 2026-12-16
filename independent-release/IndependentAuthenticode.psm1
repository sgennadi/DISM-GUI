Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Assert-LocalPlainFile([string]$Path) {
    if (-not [IO.Path]::IsPathFullyQualified($Path) -or $Path.StartsWith('\\',[StringComparison]::Ordinal)) { throw 'Use absolute local Authenticode paths.' }
    $file = [IO.FileInfo]::new([IO.Path]::GetFullPath($Path))
    if (-not $file.Exists -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Missing or reparse Authenticode file.' }
    $dir = $file.Directory
    while ($null -ne $dir) {
        if (-not $dir.Exists -or ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Missing or reparse Authenticode ancestor.' }
        $dir = $dir.Parent
    }
    $file.FullName
}

function Get-IndependentAuthenticodeEvidence {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Executable,
        [Parameter(Mandatory)][ValidatePattern('\A[0-9a-fA-F]{40}\z')][string]$ExpectedThumbprint,
        [switch]$RequireTimestamp
    )
    if (-not $IsWindows) { throw 'Windows Authenticode verification requires Windows.' }
    $path = Assert-LocalPlainFile $Executable
    if ([IO.Path]::GetFileName($path) -cnotin @('DISM GUI Independent.exe','DISM GUI Launcher.exe')) { throw 'Unexpected independent executable name.' }
    $signature = Get-AuthenticodeSignature -LiteralPath $path
    if ($signature.Status.ToString() -cne 'Valid' -or $signature.SignatureType.ToString() -cne 'Authenticode' -or $null -eq $signature.SignerCertificate) { throw "Executable Authenticode trust failure: $($signature.Status)." }
    if ($signature.SignerCertificate.Thumbprint -ine $ExpectedThumbprint) { throw 'Executable Authenticode publisher mismatch.' }
    $timestamp = $null -ne $signature.TimeStamperCertificate
    if ($RequireTimestamp -and -not $timestamp) { throw 'Executable Authenticode timestamp required.' }
    [pscustomobject]@{
        status='Valid';signerThumbprint=$signature.SignerCertificate.Thumbprint
        timestampPresent=$timestamp
        timestampSignerThumbprint=$(if ($timestamp) { $signature.TimeStamperCertificate.Thumbprint } else { $null })
        sha256=(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
    }
}

function Invoke-IndependentSignTool([string]$Tool,[string[]]$Arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new($Tool)
    $info.WorkingDirectory = [IO.Path]::GetDirectoryName($Tool)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    foreach ($arg in $Arguments) { $info.ArgumentList.Add($arg) }
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $info
    $started = $false
    try {
        if (-not $process.Start()) { throw 'Cannot start SignTool.' }
        $started = $true
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(180000)) { throw 'SignTool operation timed out.' }
        if (-not $stdout.Wait(10000) -or -not $stderr.Wait(10000)) { throw 'SignTool output timed out.' }
        if ($stdout.Result.Length -gt 0) { Write-Host $stdout.Result }
        if ($stderr.Result.Length -gt 0) { Write-Host $stderr.Result }
        if ($process.ExitCode -ne 0) { throw "SignTool operation failed: $($process.ExitCode)" }
    } finally {
        if ($started -and -not $process.HasExited) {
            $process.Kill($true)
            if (-not $process.WaitForExit(10000)) { throw 'SignTool did not terminate.' }
        }
        $process.Dispose()
    }
}

function Set-IndependentAuthenticodeSignature {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Executable,
        [Parameter(Mandatory)][ValidatePattern('\A[0-9a-fA-F]{40}\z')][string]$CertificateThumbprint,
        [Parameter(Mandatory)][string]$SignToolPath,
        [string]$TimestampServer,
        [switch]$AllowUntimestampedCandidate
    )
    if (-not $IsWindows) { throw 'Windows Authenticode signing requires Windows.' }
    $timestamped = -not [string]::IsNullOrWhiteSpace($TimestampServer)
    if ($timestamped -eq $AllowUntimestampedCandidate.IsPresent) { throw 'Select a timestamp server or explicit untimestamped internal candidate mode.' }
    if ($timestamped) {
        $url = $null
        if ($TimestampServer.Length -gt 512 -or -not [uri]::TryCreate($TimestampServer,[UriKind]::Absolute,[ref]$url) -or $url.Scheme -cne 'https' -or $url.HostNameType -ne [UriHostNameType]::Dns -or -not $url.IsDefaultPort -or $url.UserInfo.Length -or $url.Query.Length -or $url.Fragment.Length) { throw 'Use a trusted HTTPS RFC 3161 timestamp service.' }
    }
    $path = Assert-LocalPlainFile $Executable
    if ([IO.Path]::GetFileName($path) -cnotin @('DISM GUI Independent.exe','DISM GUI Launcher.exe')) { throw 'Authenticode signing is restricted to independent executable names.' }
    $tool = Assert-LocalPlainFile $SignToolPath
    $toolSignature = Get-AuthenticodeSignature -LiteralPath $tool
    if ([IO.Path]::GetFileName($tool) -ine 'signtool.exe' -or $toolSignature.Status.ToString() -cne 'Valid' -or $null -eq $toolSignature.SignerCertificate -or $toolSignature.SignerCertificate.GetNameInfo([Security.Cryptography.X509Certificates.X509NameType]::SimpleName,$false) -cne 'Microsoft Corporation' -or [Diagnostics.FileVersionInfo]::GetVersionInfo($tool).OriginalFilename -ine 'signtool.exe') { throw 'Use validated Microsoft Windows SDK SignTool.' }
    $cert = Get-Item -LiteralPath "Cert:\CurrentUser\My\$CertificateThumbprint"
    try {
        $eku = @($cert.Extensions | Where-Object { $_ -is [Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension] } | ForEach-Object { $_.EnhancedKeyUsages } | ForEach-Object { $_.Value })
        if (-not $cert.HasPrivateKey -or '1.3.6.1.5.5.7.3.3' -notin $eku -or $cert.NotBefore -gt [DateTime]::Now -or $cert.NotAfter -lt [DateTime]::Now) { throw 'A current code-signing certificate with private key is required.' }
        $before = Get-AuthenticodeSignature -LiteralPath $path
        if ($before.Status.ToString() -cne 'NotSigned') { throw 'Refuse to overwrite an existing executable signature.' }
        $signArgs = @('sign','/s','My','/sha1',$CertificateThumbprint,'/fd','SHA256','/d','DISM GUI Independent')
        if ($timestamped) { $signArgs += @('/tr',$TimestampServer,'/td','SHA256') }
        $signArgs += $path
        Invoke-IndependentSignTool $tool $signArgs
        $verifyArgs = @('verify','/pa','/all')
        if ($timestamped) { $verifyArgs += '/tw' }
        $verifyArgs += $path
        Invoke-IndependentSignTool $tool $verifyArgs
        Get-IndependentAuthenticodeEvidence -Executable $path -ExpectedThumbprint $CertificateThumbprint -RequireTimestamp:$timestamped
    } finally { $cert.Dispose() }
}

Export-ModuleMember -Function Get-IndependentAuthenticodeEvidence,Set-IndependentAuthenticodeSignature
