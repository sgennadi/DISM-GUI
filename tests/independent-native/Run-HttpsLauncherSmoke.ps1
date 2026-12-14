# Dot-sourced by Run-LauncherSmoke.ps1. Uses the actual published launcher,
# actual signed GUI archives and the production HttpClient/TLS validation path.
# CurrentUser Root imports can display a Windows trust-confirmation dialog.
# Use the machine Root store only on the disposable elevated hosted runner.
# Even certificate tooling must have a finite timeout and report its failure.
function Invoke-CiCertificateTool([string[]]$Arguments) {
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = [Diagnostics.ProcessStartInfo]::new((Join-Path ([Environment]::SystemDirectory) 'certutil.exe'))
    $process.StartInfo.UseShellExecute = $false
    $process.StartInfo.CreateNoWindow = $true
    $process.StartInfo.RedirectStandardOutput = $true
    $process.StartInfo.RedirectStandardError = $true
    foreach ($argument in $Arguments) { $process.StartInfo.ArgumentList.Add($argument) }
    $started = $false
    try {
        if (-not $process.Start()) { throw 'Cannot start certificate store utility.' }
        $started = $true
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(30000)) { throw "Certificate store utility timed out: $($Arguments -join ' ')" }
        if (-not $stdout.Wait(5000) -or -not $stderr.Wait(5000)) { throw 'Certificate store utility stream timeout.' }
        if ($process.ExitCode -ne 0) { throw "Certificate store utility failed: $($process.ExitCode); $($stdout.Result); $($stderr.Result)" }
    } finally {
        if ($started -and -not $process.HasExited) {
            $process.Kill($true)
            if (-not $process.WaitForExit(5000)) { throw 'Certificate store utility did not terminate.' }
        }
        $process.Dispose()
    }
}

function Get-CiRootCount([string]$Thumbprint) {
    $store = [Security.Cryptography.X509Certificates.X509Store]::new('Root','LocalMachine')
    try {
        $store.Open([Security.Cryptography.X509Certificates.OpenFlags]::ReadOnly)
        return $store.Certificates.Find([Security.Cryptography.X509Certificates.X509FindType]::FindByThumbprint,$Thumbprint,$false).Count
    } finally { $store.Dispose() }
}

function Remove-CiTlsRoot([string]$Thumbprint) {
    if ((Get-CiRootCount $Thumbprint) -gt 0) {
        Invoke-CiCertificateTool @('-f','-delstore','Root',$Thumbprint)
    }
    if ((Get-CiRootCount $Thumbprint) -ne 0) { throw 'Ephemeral TLS CA remains trusted.' }
}

function Invoke-HttpsLauncherSmoke {
    param(
        [Parameter(Mandatory)][string]$Work,
        [Parameter(Mandatory)][string]$KeyFile,
        [Parameter(Mandatory)][string]$Initial,
        [Parameter(Mandatory)][string]$Update,
        [Parameter(Mandatory)][string]$Wrong,
        [Parameter(Mandatory)][string]$BadHealth
    )
    if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
        throw 'Real TLS test requires a disposable GitHub-hosted Windows runner.'
    }
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        $principal = [Security.Principal.WindowsPrincipal]::new($identity)
        if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'TLS fixture requires an already elevated hosted runner; no elevation is attempted.' }
    } finally { $identity.Dispose() }
    $tlsWork = Join-Path $Work 'https-loopback'
    New-PrivateDirectory $tlsWork
    $rootKey = $null; $leafKey = $null; $rootCert = $null; $leafPublic = $null; $leafCert = $null
    $server = $null; $trustAttempted = $false; $pfx = $null
    try {
        # Ephemeral TLS CA and server key are separate from the package publisher.
        $rootKey = [Security.Cryptography.RSA]::Create(3072)
        $leafKey = [Security.Cryptography.RSA]::Create(2048)
        $hash = [Security.Cryptography.HashAlgorithmName]::SHA256
        $padding = [Security.Cryptography.RSASignaturePadding]::Pkcs1
        $rootRequest = [Security.Cryptography.X509Certificates.CertificateRequest]::new("CN=DISM GUI CI TLS $([guid]::NewGuid())",$rootKey,$hash,$padding)
        $rootRequest.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509BasicConstraintsExtension]::new($true,$true,0,$true))
        $rootRequest.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509KeyUsageExtension]::new([Security.Cryptography.X509Certificates.X509KeyUsageFlags]::KeyCertSign,$true))
        $rootRequest.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509SubjectKeyIdentifierExtension]::new($rootRequest.PublicKey,$false))
        $now = [DateTimeOffset]::UtcNow
        $rootCert = $rootRequest.CreateSelfSigned($now.AddMinutes(-10),$now.AddHours(3))
        $leafRequest = [Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=localhost',$leafKey,$hash,$padding)
        $leafRequest.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509BasicConstraintsExtension]::new($false,$false,0,$true))
        $leafRequest.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509KeyUsageExtension]::new(([Security.Cryptography.X509Certificates.X509KeyUsageFlags]::DigitalSignature -bor [Security.Cryptography.X509Certificates.X509KeyUsageFlags]::KeyEncipherment),$true))
        $oids = [Security.Cryptography.OidCollection]::new()
        $null = $oids.Add([Security.Cryptography.Oid]::new('1.3.6.1.5.5.7.3.1'))
        $leafRequest.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension]::new($oids,$false))
        $san = [Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder]::new()
        $san.AddDnsName('localhost')
        $leafRequest.CertificateExtensions.Add($san.Build())
        $serial = [Security.Cryptography.RandomNumberGenerator]::GetBytes(16)
        $serial[0] = 1
        $leafPublic = $leafRequest.Create($rootCert,$now.AddMinutes(-5),$now.AddHours(2),$serial)
        $leafCert = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::CopyWithPrivateKey($leafPublic,$leafKey)
        $pfx = Join-Path $tlsWork 'fixture-leaf.pfx'
        $password = [guid]::NewGuid().ToString('N')
        [IO.File]::WriteAllBytes($pfx,$leafCert.Export([Security.Cryptography.X509Certificates.X509ContentType]::Pfx,$password))
        $rootFile = Join-Path $tlsWork 'fixture-root.cer'
        [IO.File]::WriteAllBytes($rootFile,$rootCert.Export([Security.Cryptography.X509Certificates.X509ContentType]::Cert))
        $modeFile = Join-Path $tlsWork 'mode'
        $requestsFile = Join-Path $tlsWork 'requests'
        [IO.File]::WriteAllText($modeFile,'valid')
        [IO.File]::WriteAllText($requestsFile,'')

        $serverInfo = [Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME 'pwsh.exe'))
        $serverInfo.UseShellExecute = $false
        $serverInfo.CreateNoWindow = $true
        $serverInfo.RedirectStandardOutput = $true
        $serverInfo.RedirectStandardError = $true
        $serverInfo.Environment['FIXTURE_PFX_PASSWORD'] = $password
        foreach ($arg in @('-NoProfile','-NonInteractive','-File',(Join-Path $PSScriptRoot 'Start-LoopbackHttpsFeed.ps1'),'-Workspace',$tlsWork,'-Architecture',$env:TARGET_ARCH,'-Pfx',$pfx,'-ValidPackage',$Update,'-WrongPackage',$Wrong,'-BadHealthPackage',$BadHealth)) {
            $serverInfo.ArgumentList.Add($arg)
        }
        $server = [Diagnostics.Process]::Start($serverInfo)
        $serverOut = $server.StandardOutput.ReadToEndAsync()
        $serverErr = $server.StandardError.ReadToEndAsync()
        $limit = [DateTime]::UtcNow.AddSeconds(45)
        while (-not [IO.File]::Exists((Join-Path $tlsWork 'ready'))) {
            if ($server.HasExited) { throw "HTTPS fixture exited: $($serverErr.GetAwaiter().GetResult())" }
            if ([DateTime]::UtcNow -gt $limit) { throw 'HTTPS fixture startup timed out.' }
            Start-Sleep -Milliseconds 100
        }

        $build = Join-Path $tlsWork 'online-build'
        dotnet publish independent-launcher/IndependentLauncher.vbproj -c Release -r $env:TARGET_RID --self-contained true -p:PublishSingleFile=true -p:PublishReadyToRun=false "-p:IndependentPublisherKeyFile=$KeyFile" -p:IndependentInitialRelease=1.2.2 -p:IndependentFeedBase=https://localhost/stable/ -p:IndependentAutoUpdate=true -o $build
        if ($LASTEXITCODE -ne 0) { throw 'HTTPS test launcher publish failed.' }
        $install = Join-Path $tlsWork 'online-install'
        New-PrivateDirectory $install
        $exe = Join-Path $install 'DISM GUI Launcher.exe'
        [IO.File]::Copy((Join-Path $build 'DISM GUI Launcher.exe'),$exe,$false)
        Invoke-Launcher $exe @('--install',$Initial) $true '^INSTALLED\|1\.2\.2\|[0-9]+$'
        Invoke-Launcher $exe @('--check-online') $false 'SSL|TLS|certificate|authentication|secure connection'
        if (@(Get-Content -LiteralPath $requestsFile).Count -ne 0) { throw 'Untrusted TLS connection sent an HTTP request.' }
        Write-Host 'PASS: unknown TLS CA rejected before HTTP request'

        # Unique test-only public CA in the disposable machine store.
        # No certificate-validation callback or production setting is changed.
        if ((Get-CiRootCount $rootCert.Thumbprint) -ne 0) { throw 'Unexpected pre-existing fixture CA.' }
        $trustAttempted = $true
        Write-Host 'Installing ephemeral CI TLS CA into LocalMachine Root (30-second deadline)'
        Invoke-CiCertificateTool @('-f','-addstore','Root',$rootFile)
        if ((Get-CiRootCount $rootCert.Thumbprint) -ne 1) { throw 'Fixture CA missing from machine trust store.' }
        Write-Host 'PASS: test CA provisioned without interactive trust dialog'

        function Set-FeedMode([string]$Mode) {
            [IO.File]::WriteAllText($modeFile,$Mode)
            [IO.File]::WriteAllText($requestsFile,'')
        }
        function Assert-FeedRequests([string[]]$Names) {
            $actual = @(Get-Content -LiteralPath $requestsFile)
            $expected = @($Names | ForEach-Object { "/stable/$($env:TARGET_ARCH)/$_" })
            if (($actual -join '|') -cne ($expected -join '|')) { throw "Unexpected HTTPS requests: $($actual -join ', '); expected: $($expected -join ', ')" }
        }
        $asset = "DISM-GUI-Independent-1.2.3-win-$($env:TARGET_ARCH).zip"
        Set-FeedMode 'redirect'
        Invoke-Launcher $exe @('--update-online') $false 'HTTP 302'
        Assert-FeedRequests @('release.json')
        Set-FeedMode 'wrong'
        Invoke-Launcher $exe @('--update-online') $false 'Publisher signature verification failed'
        Assert-FeedRequests @('release.json','release.sig')
        Set-FeedMode 'corrupt'
        Invoke-Launcher $exe @('--update-online') $false 'archive digest does not match'
        Assert-FeedRequests @('release.json','release.sig',$asset)
        Invoke-Launcher $exe @('--status') $true ('^CONFIRMED\|' + $env:TARGET_ARCH + '\|1\.2\.2$')
        Set-FeedMode 'valid'
        Invoke-Launcher $exe @('--check-online') $true '^AVAILABLE\|1\.2\.3$'
        Assert-FeedRequests @('release.json','release.sig')
        Set-FeedMode 'valid'
        Invoke-Launcher $exe @('--update-online') $true '^UPDATED\|1\.2\.3\|[0-9]+$'
        Assert-FeedRequests @('release.json','release.sig',$asset)
        Invoke-Launcher $exe @('--health') $true '^HEALTHY\|1\.2\.3\|[0-9]+$'
        Set-FeedMode 'valid'
        Invoke-Launcher $exe @('--update-online') $true '^CURRENT\|1\.2\.3$'
        Assert-FeedRequests @('release.json','release.sig')
        Set-FeedMode 'badhealth'
        Invoke-Launcher $exe @('--update-online') $false 'did not match the signed release identity'
        Assert-FeedRequests @('release.json','release.sig',"DISM-GUI-Independent-1.2.4-win-$($env:TARGET_ARCH).zip")
        Invoke-Launcher $exe @('--status') $true ('^CONFIRMED\|' + $env:TARGET_ARCH + '\|1\.2\.3$')
        Set-FeedMode 'badhealth'
        Invoke-Launcher $exe @('--update-online') $false 'recorded replay floor'
        Assert-FeedRequests @('release.json','release.sig')
        Write-Host 'PASS: real HTTPS signed update, redirect rejection, corrupt ZIP rejection, rollback and replay protection'

        # A separate clean installation must update and open the real GUI
        # automatically, with no explicit update or launch arguments.
        $auto = Join-Path $tlsWork 'automatic-install'
        New-PrivateDirectory $auto
        $autoExe = Join-Path $auto 'DISM GUI Launcher.exe'
        [IO.File]::Copy((Join-Path $build 'DISM GUI Launcher.exe'),$autoExe,$false)
        Invoke-Launcher $autoExe @('--install',$Initial) $true '^INSTALLED\|1\.2\.2\|[0-9]+$'
        Set-FeedMode 'valid'
        $parent = [Diagnostics.Process]::new()
        $parent.StartInfo = New-LaunchInfo $autoExe @()
        $started = $false
        $child = $null
        try {
            if (-not $parent.Start()) { throw 'Automatic HTTPS launcher did not start.' }
            $started = $true
            $stderr = $parent.StandardError.ReadToEndAsync()
            $ready = $parent.StandardOutput.ReadLineAsync()
            if (-not $ready.Wait(180000) -or $ready.Result -cnotmatch '^SESSION\|([0-9]+)\|([0-9]+)$') {
                # Capture the evidence before cleanup. The feed request
                # sequence and journal distinguish a missing observer
                # message from a genuine failed download or activation.
                $observedRequests = @(Get-Content -LiteralPath $requestsFile -ErrorAction SilentlyContinue)
                $journalPath = Join-Path $auto 'state/activation.state'
                $journalText = if (Test-Path -LiteralPath $journalPath -PathType Leaf) { (Get-Content -LiteralPath $journalPath -Raw) } else { '<missing>' }
                $observedReply = if ($ready.IsCompletedSuccessfully) { [string]$ready.Result } else { '<no readiness line>' }
                $processState = if ($parent.HasExited) { "exit=$($parent.ExitCode)" } else { 'still running' }
                Write-Host "Automatic HTTPS failure diagnostics: launcher $processState; reply=$observedReply; requests=$($observedRequests -join ', '); state=$journalText"
                $descendants = @(Get-CimInstance -ClassName Win32_Process -Filter "ParentProcessId=$($parent.Id)" -ErrorAction SilentlyContinue)
                foreach ($descendant in $descendants) { Write-Host "Automatic launcher child: PID=$($descendant.ProcessId); name=$($descendant.Name); path=$($descendant.ExecutablePath)" }
                if ($stderr.IsCompletedSuccessfully) { Write-Host "Automatic launcher stderr: $($stderr.Result)" }
                throw 'Updated GUI session did not become ready.'
            }
            $childId = [int]$Matches[1]
            $actual = Get-CimInstance -ClassName Win32_Process -Filter "ProcessId=$childId"
            $expectedExe = [IO.Path]::GetFullPath((Join-Path $auto "state/versions/$($env:TARGET_ARCH)/1.2.3/DISM GUI Independent.exe"))
            if ($null -eq $actual -or $actual.ParentProcessId -ne $parent.Id -or $actual.ExecutablePath -ine $expectedExe) { throw 'Automatic launch did not start the updated GUI.' }
            $child = [Diagnostics.Process]::GetProcessById($childId)
            Assert-FeedRequests @('release.json','release.sig',$asset)
            Invoke-Launcher $autoExe @('--status') $false 'Launcher blocked:'
            if (-not $child.CloseMainWindow() -or -not $child.WaitForExit(15000)) { throw 'Updated GUI did not close gracefully.' }
            if (-not $parent.WaitForExit(15000) -or $parent.ExitCode -ne 0) { throw 'Automatic launcher did not finish cleanly.' }
            if (-not $stderr.Wait(10000) -or $stderr.Result.Trim().Length -ne 0) { throw 'Unexpected automatic update error.' }
        } finally {
            if ($started -and -not $parent.HasExited) { $parent.Kill($true); $parent.WaitForExit() }
            if ($null -ne $child) { $child.Dispose() }
            $parent.Dispose()
        }
        Invoke-Launcher $autoExe @('--status') $true ('^CONFIRMED\|' + $env:TARGET_ARCH + '\|1\.2\.3$')
        Write-Host 'PASS: no-argument launcher downloaded signed release via TLS, activated it and opened the updated GUI'

        # Regression: removing the CI CA must restore the original trust
        # boundary. Use a fresh real Launcher process while TLS still runs.
        Remove-CiTlsRoot $rootCert.Thumbprint
        Set-FeedMode 'valid'
        Invoke-Launcher $autoExe @('--check-online') $false 'SSL|TLS|certificate|authentication|secure connection'
        if (@(Get-Content -LiteralPath $requestsFile).Count -ne 0) { throw 'Removed CA still permits an HTTP request.' }
        Write-Host 'PASS: removed test CA no longer authorizes actual TLS connections'
    } finally {
        try {
            if ($null -ne $server) {
                if (-not $server.HasExited) { $server.Kill($true); $server.WaitForExit() }
                $server.Dispose()
            }
        } finally {
            try {
                if ($null -ne $rootCert -and $trustAttempted) {
                    # Idempotent removal of this exact CI CA on all exit paths.
                    Remove-CiTlsRoot $rootCert.Thumbprint
                }
            } finally {
                foreach ($object in @($leafCert,$leafPublic,$rootCert,$leafKey,$rootKey)) { if ($null -ne $object) { $object.Dispose() } }
                if ($null -ne $pfx -and [IO.File]::Exists($pfx)) { [IO.File]::Delete($pfx) }
            }
        }
    }
}
