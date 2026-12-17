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

# SignTool versions that reject HTTPS /tr must not force a downgrade to HTTP.
# The managed RFC3161 client timestamps the existing CMS signer signature;
# Windows verifies the finished PE independently before any package is emitted.
function Get-IndependentTimestampUri([string]$Address) {
    $url = $null
    if ([string]::IsNullOrWhiteSpace($Address) -or $Address.Length -gt 512 -or -not [uri]::TryCreate($Address,[UriKind]::Absolute,[ref]$url) -or $url.Scheme -cne 'https' -or $url.HostNameType -ne [UriHostNameType]::Dns -or -not $url.IsDefaultPort -or $url.UserInfo.Length -or $url.Query.Length -or $url.Fragment.Length) { throw 'Use a trusted HTTPS RFC 3161 timestamp service.' }
    $url
}

function Add-IndependentHttpsTimestamp([string]$Path,[uri]$Server) {
    $Server = Get-IndependentTimestampUri $Server.OriginalString
    Add-Type -AssemblyName System.Security.Cryptography.Pkcs
    $fs = [IO.File]::Open($Path,[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
    try {
        $reader = [IO.BinaryReader]::new($fs,[Text.Encoding]::UTF8,$true)
        try {
            if ($fs.Length -lt 256 -or $reader.ReadUInt16() -ne 0x5a4d) { throw 'Invalid DOS header.' }
            $fs.Position = 0x3c
            $pe = [long]$reader.ReadUInt32()
            if ($pe -lt 64 -or $pe -gt $fs.Length - 24) { throw 'Invalid PE header location.' }
            $fs.Position = $pe
            if ($reader.ReadUInt32() -ne 0x4550) { throw 'Invalid PE signature.' }
            $fs.Position = $pe + 20
            $optionalLength = $reader.ReadUInt16()
            $optional = $pe + 24
            if ($optional + $optionalLength -gt $fs.Length) { throw 'Invalid optional header.' }
            $fs.Position = $optional
            switch ($reader.ReadUInt16()) {
                0x10b { $countOffset = $optional + 92; $directory = $optional + 128 }
                0x20b { $countOffset = $optional + 108; $directory = $optional + 144 }
                default { throw 'Unsupported PE optional header.' }
            }
            if ($directory + 8 -gt $optional + $optionalLength) { throw 'Missing PE security directory.' }
            $fs.Position = $countOffset
            if ($reader.ReadUInt32() -lt 5) { throw 'Missing PE certificate table.' }
            $fs.Position = $directory
            $offset = [long]$reader.ReadUInt32()
            $size = [long]$reader.ReadUInt32()
            # Only the single terminal embedded signature just created by our
            # SignTool call is permitted. Never edit arbitrary signed binaries.
            if ($offset % 8 -ne 0 -or $offset -lt $optional + $optionalLength -or $size -lt 16 -or $size -gt 1048576 -or $size % 8 -ne 0 -or $offset + $size -ne $fs.Length) { throw 'Unexpected PE certificate table layout.' }
            $fs.Position = $offset
            $length = [long]$reader.ReadUInt32()
            if ($length -lt 10 -or $length -gt $size -or $size - $length -gt 7 -or $reader.ReadUInt16() -ne 0x200 -or $reader.ReadUInt16() -ne 2) { throw 'Unexpected WIN_CERTIFICATE layout.' }
            [byte[]]$record = $reader.ReadBytes([int]($size - 8))
            if ($record.Length -ne $size - 8 -or $record[0] -ne 0x30) { throw 'Invalid embedded CMS record.' }
            # Decode the exact DER SEQUENCE, excluding WIN_CERTIFICATE padding.
            $headerLength = 2
            $bodyLength = [long]$record[1]
            if ($bodyLength -ge 128) {
                $n = [int]($bodyLength -band 127)
                if ($n -lt 1 -or $n -gt 4 -or $record.Length -lt 2 + $n -or $record[2] -eq 0) { throw 'Invalid CMS DER length.' }
                $headerLength += $n
                $bodyLength = 0
                for ($i=0; $i -lt $n; $i++) { $bodyLength = 256 * $bodyLength + $record[2 + $i] }
                if ($bodyLength -lt 128) { throw 'Non-canonical CMS DER length.' }
            }
            $totalLength = $headerLength + $bodyLength
            if ($totalLength -gt $length - 8 -or $record.Length - $totalLength -gt 7) { throw 'CMS record size mismatch.' }
            for ($i=$totalLength; $i -lt $record.Length; $i++) { if ($record[$i] -ne 0) { throw 'Nonzero certificate padding.' } }
            [byte[]]$cmsBytes = [byte[]]::new([int]$totalLength)
            [Array]::Copy($record,$cmsBytes,[int]$totalLength)
            $cms = [Security.Cryptography.Pkcs.SignedCms]::new()
            $cms.Decode($cmsBytes)
            if ($cms.SignerInfos.Count -ne 1) { throw 'Expected exactly one Authenticode signer.' }
            $signer = $cms.SignerInfos[0]
            if ($signer.UnsignedAttributes.Count -ne 0 -or $signer.CounterSignerInfos.Count -ne 0) { throw 'Refuse to change an existing countersignature.' }
            $originalSignature = [Convert]::ToBase64String($signer.GetSignature())

            # Transport is HTTPS with normal platform certificate/hostname
            # validation, no redirects, no credential delegation, bounded body
            # and timeout. The request contains a signature hash, not the EXE.
            $nonce = [Security.Cryptography.RandomNumberGenerator]::GetBytes(16)
            $request = [Security.Cryptography.Pkcs.Rfc3161TimestampRequest]::CreateFromSignerInfo($signer,[Security.Cryptography.HashAlgorithmName]::SHA256,$null,[ReadOnlyMemory[byte]]::new($nonce),$true,$null)
            $handler = [Net.Http.HttpClientHandler]::new()
            $handler.AllowAutoRedirect = $false
            $handler.UseDefaultCredentials = $false
            $client = [Net.Http.HttpClient]::new($handler)
            $client.Timeout = [TimeSpan]::FromSeconds(60)
            $client.MaxResponseContentBufferSize = 65536
            $content = [Net.Http.ByteArrayContent]::new($request.Encode())
            $content.Headers.ContentType = [Net.Http.Headers.MediaTypeHeaderValue]::new('application/timestamp-query')
            $client.DefaultRequestHeaders.Accept.Add([Net.Http.Headers.MediaTypeWithQualityHeaderValue]::new('application/timestamp-reply'))
            $response = $null
            try {
                try { $response = $client.PostAsync($Server,$content).GetAwaiter().GetResult() }
                catch { throw [InvalidOperationException]::new('HTTPS RFC3161 transport failed.',$_.Exception) }
                if ($response.StatusCode -ne [Net.HttpStatusCode]::OK -or $null -eq $response.Content.Headers.ContentType -or $response.Content.Headers.ContentType.MediaType -ine 'application/timestamp-reply') { throw 'Invalid HTTPS RFC3161 response.' }
                [byte[]]$responseBytes = $response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
                if ($responseBytes.Length -eq 0 -or $responseBytes.Length -gt 65536) { throw 'Invalid RFC3161 response size.' }
            } finally {
                if ($null -ne $response) { $response.Dispose() }
                $content.Dispose()
                $client.Dispose()
            }
            # ProcessResponse binds the nonce, digest algorithm and imprint;
            # signature verification additionally requires the actual TSA cert.
            $consumed = 0
            try { $token = $request.ProcessResponse([ReadOnlyMemory[byte]]::new($responseBytes),[ref]$consumed) }
            catch { throw [InvalidOperationException]::new('RFC3161 response did not match the request.',$_.Exception) }
            if ($consumed -ne $responseBytes.Length) { throw 'Trailing RFC3161 response data.' }
            $tsaCert = $null
            try {
                try { $tokenValid = $token.VerifySignatureForSignerInfo($signer,[ref]$tsaCert,$null) }
                catch { throw [InvalidOperationException]::new('RFC3161 timestamp signature mismatch.',$_.Exception) }
                if (-not $tokenValid -or $null -eq $tsaCert) { throw 'RFC3161 timestamp signature mismatch.' }
                $stamp = $token.TokenInfo.Timestamp
                if ([Math]::Abs(($stamp - [DateTimeOffset]::UtcNow).TotalMinutes) -gt 10) { throw 'RFC3161 timestamp is not current.' }
                $tokenBytes = $token.AsSignedCms().Encode()
                $signer.AddUnsignedAttribute([Security.Cryptography.AsnEncodedData]::new([Security.Cryptography.Oid]::new('1.3.6.1.4.1.311.3.3.1'),$tokenBytes))
                [byte[]]$updated = $cms.Encode()
                $check = [Security.Cryptography.Pkcs.SignedCms]::new()
                $check.Decode($updated)
                if ($check.SignerInfos.Count -ne 1 -or [Convert]::ToBase64String($check.SignerInfos[0].GetSignature()) -cne $originalSignature -or $check.SignerInfos[0].UnsignedAttributes.Count -ne 1 -or $check.SignerInfos[0].UnsignedAttributes[0].Oid.Value -cne '1.3.6.1.4.1.311.3.3.1') { throw 'AuthentiCode CMS update changed the primary signature or attribution.' }
                $expectedTsa = $tsaCert.Thumbprint
            } finally { if ($null -ne $tsaCert) { $tsaCert.Dispose() } }

            # The PE certificate table and its size field are excluded from the
            # Authenticode image digest. Rebuild only that one terminal record.
            $newLength = $updated.Length + 8
            $aligned = [int]([Math]::Ceiling($newLength / 8.0) * 8)
            if ($aligned -gt 1048576) { throw 'Updated certificate table too large.' }
            $writer = [IO.BinaryWriter]::new($fs,[Text.Encoding]::UTF8,$true)
            try {
                $fs.Position = $offset
                $writer.Write([uint32]$aligned)
                $writer.Write([uint16]0x200)
                $writer.Write([uint16]2)
                $writer.Write($updated)
                $writer.Write([byte[]]::new($aligned - $newLength))
                $writer.Flush()
                $fs.SetLength($offset + $aligned)
                $fs.Position = $directory + 4
                $writer.Write([uint32]$aligned)
                $writer.Flush()
                $fs.Flush($true)
            } finally { $writer.Dispose() }
        } finally { $reader.Dispose() }
    } finally { $fs.Dispose() }
    # This is intentionally not a substitute for WinTrust/SignTool below.
    $expectedTsa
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
        $url = Get-IndependentTimestampUri $TimestampServer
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
        $signArgs += $path
        Invoke-IndependentSignTool $tool $signArgs
        $null = Get-IndependentAuthenticodeEvidence -Executable $path -ExpectedThumbprint $CertificateThumbprint
        $expectedTsa = $null
        if ($timestamped) { $expectedTsa = Add-IndependentHttpsTimestamp $path $url }
        $verifyArgs = @('verify','/pa','/all')
        if ($timestamped) { $verifyArgs += '/tw' }
        $verifyArgs += $path
        Invoke-IndependentSignTool $tool $verifyArgs
        $evidence = Get-IndependentAuthenticodeEvidence -Executable $path -ExpectedThumbprint $CertificateThumbprint -RequireTimestamp:$timestamped
        if ($timestamped -and $evidence.timestampSignerThumbprint -ine $expectedTsa) { throw 'Windows reported a different timestamp signer.' }
        $evidence
    } finally { $cert.Dispose() }
}

Export-ModuleMember -Function Get-IndependentAuthenticodeEvidence,Set-IndependentAuthenticodeSignature
