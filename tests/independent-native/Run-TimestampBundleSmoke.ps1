# Dot-sourced by Run-ReleaseBundleSmoke.ps1. A real RFC 3161 test authority
# exists ONLY in a disposable elevated hosted VM, on IPv4 loopback HTTPS.
# Neither the fixture's keys nor its packets are sent to an external service.
# A rejected timestamp must never alter the executable, even its unhashed
# certificate table. Only private copies of the previously verified EXE are used.
function Assert-CiTimestampRejected {
    param($Module,[string]$Source,[string]$Work,[string]$Name,[string]$Address,[string]$Expected,[string]$CodeThumbprint)
    $dir = Join-Path $Work $Name
    New-PrivateDirectory $dir
    $copy = Join-Path $dir 'DISM GUI Launcher.exe'
    [IO.File]::Copy($Source,$copy,$false)
    $before = (Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash
    $failure = $null
    try {
        & $Module { param($file,$url) Add-IndependentHttpsTimestamp $file ([uri]$url) } $copy $Address | Out-Null
    } catch { $failure = $_.Exception }
    if ($null -eq $failure -or $failure.Message -notmatch $Expected) { throw "Unexpected timestamp negative test outcome ($Name): $failure" }
    if ((Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash -cne $before) { throw "Rejected timestamp modified the executable: $Name" }
    $evidence = & $Module { param($file,$thumb) Get-IndependentAuthenticodeEvidence -Executable $file -ExpectedThumbprint $thumb } $copy $CodeThumbprint
    if ($evidence.timestampPresent -or $evidence.sha256 -cne $before) { throw "Rejected timestamp changed Authenticode evidence: $Name" }
    Write-Host "PASS: RFC3161 rejected $Name; original signed executable unchanged."
}

function Invoke-CiTimestampBundleSmoke {
    param(
        [Parameter(Mandatory)][string]$Work,
        [Parameter(Mandatory)][string]$PublisherThumbprint,
        [Parameter(Mandatory)][string]$CodeThumbprint,
        [Parameter(Mandatory)][string]$TrustedPublisher,
        [Parameter(Mandatory)][string]$SignTool,
        [Parameter(Mandatory)][string]$Notice,
        [Parameter(Mandatory)][string]$UntimestampedLauncher,
        [Parameter(Mandatory)]$State
    )
    if (-not $IsWindows -or $env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'Timestamp fixture requires a disposable hosted Windows VM.' }
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        $principal = [Security.Principal.WindowsPrincipal]::new($identity)
        if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Timestamp fixture requires an already elevated VM.' }
    } finally { $identity.Dispose() }
    $folder = Join-Path $Work 'timestamp-fixture'
    New-PrivateDirectory $folder
    $rootThumb = $null
    $trustAttempted = $false
    $server = $null
    $stdOut = $null
    $stdErr = $null
    try {
        $openssl = Join-Path $env:ProgramFiles 'Git/usr/bin/openssl.exe'
        if (-not (Test-Path -LiteralPath $openssl -PathType Leaf)) { throw 'Expected Git for Windows OpenSSL in hosted SDK image.' }
        $python = (Get-Command python.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
        $config = @'
[ req ]
distinguished_name = dn
[ dn ]
[ root_ext ]
basicConstraints = critical,CA:TRUE,pathlen:0
keyUsage = critical,keyCertSign,cRLSign
subjectKeyIdentifier = hash
authorityKeyIdentifier = keyid:always
[ tls_ext ]
basicConstraints = critical,CA:FALSE
keyUsage = critical,digitalSignature,keyEncipherment
extendedKeyUsage = serverAuth
subjectAltName = DNS:localhost
subjectKeyIdentifier = hash
authorityKeyIdentifier = keyid,issuer
[ tsa_ext ]
basicConstraints = critical,CA:FALSE
keyUsage = critical,digitalSignature
extendedKeyUsage = critical,timeStamping
subjectKeyIdentifier = hash
authorityKeyIdentifier = keyid,issuer
[ tsa ]
default_tsa = tsa_config
[ tsa_config ]
serial = tsa.serial
signer_cert = tsa.pem
certs = root.pem
signer_key = tsa.key
signer_digest = sha256
default_policy = 1.2.3.4.1
digests = sha256
accuracy = secs:1
ordering = no
tsa_name = yes
ess_cert_id_chain = no
ess_cert_id_alg = sha256
'@
        [IO.File]::WriteAllText((Join-Path $folder 'tsa.cnf'),$config,[Text.UTF8Encoding]::new($false))
        [IO.File]::WriteAllText((Join-Path $folder 'tsa.serial'),"01`n",[Text.Encoding]::ASCII)
        Push-Location $folder
        try {
            & $openssl req -new -x509 -newkey rsa:3072 -nodes -sha256 -days 2 -subj "/CN=DISM GUI CI TSA $([guid]::NewGuid())" -config tsa.cnf -extensions root_ext -keyout root.key -out root.pem
            & $openssl x509 -in root.pem -outform DER -out root.cer
            & $openssl req -new -newkey rsa:2048 -nodes -sha256 -subj '/CN=localhost' -config tsa.cnf -keyout tls.key -out tls.csr
            & $openssl x509 -req -in tls.csr -CA root.pem -CAkey root.key -CAcreateserial -days 1 -sha256 -extfile tsa.cnf -extensions tls_ext -out tls.pem
            & $openssl req -new -newkey rsa:3072 -nodes -sha256 -subj '/CN=DISM GUI CI Timestamp Only' -config tsa.cnf -keyout tsa.key -out tsa.csr
            & $openssl x509 -req -in tsa.csr -CA root.pem -CAkey root.key -CAserial root.srl -days 1 -sha256 -extfile tsa.cnf -extensions tsa_ext -out tsa.pem
            & $openssl x509 -in tsa.pem -outform DER -out tsa.cer
        } finally { Pop-Location }
        # Discard the fixture's issuing key before listening. TLS and TSA
        # service keys are private test material, never output as artifacts.
        [IO.File]::Delete((Join-Path $folder 'root.key'))
        $root = [Security.Cryptography.X509Certificates.X509Certificate2]::new((Join-Path $folder 'root.cer'))
        $tsa = [Security.Cryptography.X509Certificates.X509Certificate2]::new((Join-Path $folder 'tsa.cer'))
        try { $rootThumb = $root.Thumbprint; $tsaThumb = $tsa.Thumbprint } finally { $root.Dispose(); $tsa.Dispose() }
        if ($rootThumb -cnotmatch '\A[0-9A-F]{40}\z' -or $tsaThumb -cnotmatch '\A[0-9A-F]{40}\z' -or (Get-CiRootCount $rootThumb) -ne 0) { throw 'Invalid or existing timestamp fixture authority.' }

        $serverScript = @'
import http.server
import pathlib
import ssl
import subprocess
import sys

ROOT = pathlib.Path.cwd()
OPENSSL = sys.argv[1]

class Handler(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def setup(self):
        self.request.settimeout(15)
        super().setup()

    def do_POST(self):
        try:
            size = int(self.headers.get("Content-Length", "0"))
            kind = self.headers.get("Content-Type", "").split(";")[0].strip().lower()
            if (self.path not in ("/rfc3161", "/save", "/replay", "/bad-token", "/redirect", "/oversized")
                    or kind != "application/timestamp-query"
                    or not 0 < size <= 65536 or self.headers.get("Transfer-Encoding")):
                self.send_error(400)
                return
            request = self.rfile.read(size)
            if len(request) != size:
                self.send_error(400)
                return
            with open(ROOT / "paths", "a", encoding="ascii") as log:
                log.write(self.path + "\n")
            if self.path == "/redirect":
                self.send_response(307)
                self.send_header("Location", "/rfc3161")
                self.send_header("Content-Length", "0")
                self.send_header("Connection", "close")
                self.end_headers()
                self.close_connection = True
                return
            if self.path == "/oversized":
                # The client rejects by Content-Length before reading the body.
                self.send_response(200)
                self.send_header("Content-Type", "application/timestamp-reply")
                self.send_header("Content-Length", "65537")
                self.send_header("Connection", "close")
                self.end_headers()
                self.close_connection = True
                return
            if self.path == "/replay":
                response = (ROOT / "saved.tsr").read_bytes()
            else:
                (ROOT / "request.tsq").write_bytes(request)
                subprocess.run([OPENSSL, "ts", "-reply", "-config", "tsa.cnf",
                                "-queryfile", "request.tsq", "-out", "response.tsr"],
                               cwd=ROOT, timeout=20, check=True,
                               capture_output=True)
                response = (ROOT / "response.tsr").read_bytes()
                if self.path == "/save":
                    (ROOT / "saved.tsr").write_bytes(response)
                elif self.path == "/bad-token":
                    # OpenSSL's unsigned-attribute-free CMS ends in its
                    # signature OCTET STRING. Change one signature byte only.
                    response = response[:-1] + bytes([response[-1] ^ 1])
            if not 0 < len(response) <= 65536:
                self.send_error(500)
                return
            self.send_response(200)
            self.send_header("Content-Type", "application/timestamp-reply")
            self.send_header("Content-Length", str(len(response)))
            self.send_header("Connection", "close")
            self.end_headers()
            self.wfile.write(response)
            self.wfile.flush()
            if self.path == "/rfc3161":
                with open(ROOT / "requests", "a", encoding="ascii") as log:
                    log.write("RFC3161\n")
            self.close_connection = True
        except Exception as exc:
            print(type(exc).__name__, str(exc), file=sys.stderr, flush=True)
            self.send_error(500)

    def log_message(self, format, *args):
        pass

class Server(http.server.HTTPServer):
    allow_reuse_address = False

server = Server(("127.0.0.1", 443), Handler)
context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
context.minimum_version = ssl.TLSVersion.TLSv1_2
context.load_cert_chain("tls.pem", "tls.key")
server.socket = context.wrap_socket(server.socket, server_side=True)
(ROOT / "ready").write_text("ready", encoding="ascii")
server.serve_forever()
'@
        $scriptFile = Join-Path $folder 'timestamp-server.py'
        [IO.File]::WriteAllText($scriptFile,$serverScript,[Text.UTF8Encoding]::new($false))
        $info = [Diagnostics.ProcessStartInfo]::new($python)
        $info.WorkingDirectory = $folder
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $info.RedirectStandardOutput = $true
        $info.RedirectStandardError = $true
        foreach ($argument in @('-u',$scriptFile,$openssl)) { $info.ArgumentList.Add($argument) }
        $server = [Diagnostics.Process]::Start($info)
        $stdOut = $server.StandardOutput.ReadToEndAsync()
        $stdErr = $server.StandardError.ReadToEndAsync()
        $deadline = [DateTime]::UtcNow.AddSeconds(30)
        while (-not (Test-Path -LiteralPath (Join-Path $folder 'ready') -PathType Leaf)) {
            if ($server.HasExited) { throw "Timestamp fixture exited: $($stdErr.GetAwaiter().GetResult())" }
            if ([DateTime]::UtcNow -gt $deadline) { throw 'Timestamp fixture startup timeout.' }
            Start-Sleep -Milliseconds 100
        }
        $module = Import-Module (Join-Path $env:GITHUB_WORKSPACE 'independent-release/IndependentAuthenticode.psm1') -Force -PassThru
        $negative = Join-Path $folder 'negative'
        New-PrivateDirectory $negative
        $sourceHash = (Get-FileHash -LiteralPath $UntimestampedLauncher -Algorithm SHA256).Hash
        Assert-CiTimestampRejected $module $UntimestampedLauncher $negative 'http-refused' 'http://localhost/rfc3161' 'trusted HTTPS' $CodeThumbprint
        Assert-CiTimestampRejected $module $UntimestampedLauncher $negative 'untrusted-TLS' 'https://localhost/rfc3161' 'transport failed' $CodeThumbprint
        if (Test-Path -LiteralPath (Join-Path $folder 'paths')) { throw 'A request reached the server before its TLS trust was established.' }
        $State.timestampHttpRejected = $true
        $State.timestampUntrustedTlsRejected = $true
        $trustAttempted = $true
        Invoke-CiCertificateTool @('-f','-addstore','Root',(Join-Path $folder 'root.cer'))
        if ((Get-CiRootCount $rootThumb) -ne 1) { throw 'Timestamp fixture root missing.' }

        # Build a valid timestamp for the SAME original signer used in the
        # following replay test, so only a newly generated nonce can reject it.
        $savedDir = Join-Path $negative 'valid-control'
        New-PrivateDirectory $savedDir
        $savedExe = Join-Path $savedDir 'DISM GUI Launcher.exe'
        [IO.File]::Copy($UntimestampedLauncher,$savedExe,$false)
        $actualTsa = & $module { param($file) Add-IndependentHttpsTimestamp $file ([uri]'https://localhost/save') } $savedExe
        if ($actualTsa -cne $tsaThumb) { throw 'Wrong timestamp control TSA.' }
        $null = & $module { param($file,$thumb) Get-IndependentAuthenticodeEvidence -Executable $file -ExpectedThumbprint $thumb -RequireTimestamp } $savedExe $CodeThumbprint
        Assert-CiTimestampRejected $module $UntimestampedLauncher $negative 'replayed-nonce' 'https://localhost/replay' 'response did not match the request' $CodeThumbprint
        Assert-CiTimestampRejected $module $UntimestampedLauncher $negative 'tampered-token' 'https://localhost/bad-token' 'signature mismatch|response did not match the request' $CodeThumbprint
        Assert-CiTimestampRejected $module $UntimestampedLauncher $negative 'redirect' 'https://localhost/redirect' 'Invalid HTTPS RFC3161 response' $CodeThumbprint
        Assert-CiTimestampRejected $module $UntimestampedLauncher $negative 'oversized' 'https://localhost/oversized' 'transport failed|response size' $CodeThumbprint
        $observed = @(Get-Content -LiteralPath (Join-Path $folder 'paths'))
        if (($observed -join '|') -cne '/save|/replay|/bad-token|/redirect|/oversized') { throw 'Unexpected endpoint sequence; a redirect may have been followed.' }
        if ((Get-FileHash -LiteralPath $UntimestampedLauncher -Algorithm SHA256).Hash -cne $sourceHash) { throw 'Original signed bundle changed during rejection tests.' }
        $State.timestampReplayRejected = $true
        $State.timestampTamperedTokenRejected = $true
        $State.timestampRedirectRejected = $true
        $State.timestampOversizedRejected = $true
        $State.timestampRejectedFilesUnchanged = $true
        $bundle = Join-Path $Work 'timestamped-bundle'
        $result = & ./independent-release/New-IndependentReleaseBundle.ps1 -Repository $env:GITHUB_WORKSPACE -Commit $env:GITHUB_SHA -Version '1.2.4' -FeedBase 'https://example.invalid/independent/' -CertificateThumbprint $PublisherThumbprint -ApplicationNoticesDirectory $Notice -OutputDirectory $bundle -AuthenticodeCertificateThumbprint $CodeThumbprint -AuthenticodeSignToolPath $SignTool -AuthenticodeTimestampServer 'https://localhost/rfc3161'
        $verified = & ./independent-release/Confirm-IndependentReleaseBundle.ps1 -BundleDirectory $bundle -TrustedPublisherCertificate $TrustedPublisher -ExpectedAuthenticodeThumbprint $CodeThumbprint -RequireTimestampedAuthenticode
        if ($result.Commit -cne $env:GITHUB_SHA -or $result.AuthenticodeMode -cne 'timestamped' -or $result.AuthenticodeVerified -ne 6 -or $verified.AuthenticodeVerified -ne 6 -or $verified.FilesVerified -ne 15 -or $verified.SignaturesVerified -ne 4 -or $verified.ReleaseAuthorized) { throw 'Timestamped bundle identity mismatch.' }
        foreach ($row in $result.Authenticode) {
            foreach ($file in @($row.gui,$row.launcher)) {
                if (-not $file.timestampPresent -or $file.timestampSignerThumbprint -cne $tsaThumb) { throw 'Wrong or missing RFC3161 fixture timestamp signer.' }
            }
        }
        $State.timestampRequests = @(Get-Content -LiteralPath (Join-Path $folder 'requests')).Count
        if ($State.timestampRequests -lt 6) { throw 'Expected at least six actual HTTPS RFC3161 requests.' }
        $install = Join-Path $Work 'timestamped-install'
        New-PrivateDirectory $install
        $exe = Join-Path $install 'DISM GUI Launcher.exe'
        [IO.File]::Copy((Join-Path $bundle 'launchers/x64/DISM GUI Launcher.exe'),$exe,$false)
        Invoke-Launcher $exe @('--install',(Join-Path $bundle 'feed/x64')) '^INSTALLED\|1\.2\.4\|[0-9]+$'
        Invoke-Launcher $exe @('--health') '^HEALTHY\|1\.2\.4\|[0-9]+$'
        $State.timestampedAuthenticodeVerified = $verified.AuthenticodeVerified
        $State.timestampedFilesVerified = $verified.FilesVerified
        $State.timestampedSignaturesVerified = $verified.SignaturesVerified
        $State.timestampedCodeSigner = $CodeThumbprint
        $State.timestampedTimestampSigner = $tsaThumb
        $State.timestampedManifestPublisher = $verified.PublisherSHA256
        foreach ($row in $result.Authenticode) {
            $arch = $row.architecture
            $zip = Join-Path $bundle "feed/$arch/DISM-GUI-Independent-1.2.4-win-$arch.zip"
            $launcherHash = (Get-FileHash -LiteralPath (Join-Path $bundle "launchers/$arch/DISM GUI Launcher.exe") -Algorithm SHA256).Hash
            if ($launcherHash -cne $row.launcher.sha256 -or $row.gui.signerThumbprint -ine $CodeThumbprint -or $row.launcher.signerThumbprint -ine $CodeThumbprint) { throw 'Timestamped report file identity mismatch.' }
            $State.timestampedPackages += [ordered]@{architecture=$arch;archiveSha256=(Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash;launcherSha256=$launcherHash;guiSha256=$row.gui.sha256}
        }
        $State.timestampedActualInstall = $true
        Write-Host 'PASS: six real RFC3161 timestamps via loopback HTTPS; strict verification and installed signed x64 candidate.'
    } finally {
        try {
            if ($null -ne $server) {
                if (-not $server.HasExited) { $server.Kill($true); if (-not $server.WaitForExit(10000)) { throw 'Timestamp fixture did not stop.' } }
                if ($null -ne $stdErr -and $stdErr.Wait(5000) -and $stdErr.Result.Length -gt 0) { Write-Host "Timestamp fixture diagnostics: $($stdErr.Result)" }
                $server.Dispose()
            }
        } finally {
            try {
                if ($trustAttempted -and $rootThumb -cmatch '\A[0-9A-F]{40}\z') {
                    Remove-CiTlsRoot $rootThumb
                    $State.timestampFixtureTrustRemoved = (Get-CiRootCount $rootThumb) -eq 0
                }
            } finally {
                # Only the known private test-service key files, never keys in
                # the actual Windows publisher certificate store.
                foreach ($name in @('root.key','tls.key','tsa.key')) {
                    $path = Join-Path $folder $name
                    if ([IO.File]::Exists($path)) { [IO.File]::Delete($path) }
                }
                $State.timestampFixtureKeysRemoved = @(@('root.key','tls.key','tsa.key') | Where-Object { [IO.File]::Exists((Join-Path $folder $_)) }).Count -eq 0
                if (-not $State.timestampFixtureKeysRemoved) { throw 'Timestamp fixture private key cleanup failure.' }
            }
        }
    }
}
