param(
    [Parameter(Mandatory)][string]$Workspace,
    [Parameter(Mandatory)][string]$Architecture,
    [Parameter(Mandatory)][string]$Pfx,
    [Parameter(Mandatory)][string]$ValidPackage,
    [Parameter(Mandatory)][string]$WrongPackage,
    [Parameter(Mandatory)][string]$BadHealthPackage
)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'TLS fixture requires a disposable GitHub-hosted runner.' }
Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

public static class LoopbackHttpsFeed {
    public static void Run(string workspace, string arch, string pfx, string password,
                           string valid, string wrong, string badHealth) {
        using (var cert = X509CertificateLoader.LoadPkcs12FromFile(pfx, password, X509KeyStorageFlags.UserKeySet)) {
            var listener = new TcpListener(IPAddress.Loopback, 443);
            listener.ExclusiveAddressUse = true;
            listener.Start();
            try {
                File.WriteAllText(Path.Combine(workspace, "ready"), "ready");
                for (;;) {
                    using (var tcp = listener.AcceptTcpClient()) {
                        tcp.ReceiveTimeout = 15000;
                        tcp.SendTimeout = 30000;
                        using (var tls = new SslStream(tcp.GetStream(), false)) {
                            try {
                                tls.AuthenticateAsServer(cert, false, SslProtocols.Tls12, false);
                                tls.ReadTimeout = 15000;
                                tls.WriteTimeout = 30000;
                                Serve(tls, workspace, arch, valid, wrong, badHealth);
                            } catch (AuthenticationException e) {
                                File.AppendAllText(Path.Combine(workspace, "tls-errors"), e.GetType().Name + Environment.NewLine);
                            } catch (IOException e) {
                                File.AppendAllText(Path.Combine(workspace, "tls-errors"), e.GetType().Name + Environment.NewLine);
                            }
                        }
                    }
                }
            } finally { listener.Stop(); }
        }
    }
    private static void Serve(SslStream stream, string workspace, string arch, string valid, string wrong, string badHealth) {
        // Bounded HTTP/1.1 GET headers, one request per encrypted connection.
        using (var bytes = new MemoryStream()) {
            int end = 0;
            while (bytes.Length < 16384) {
                int b = stream.ReadByte();
                if (b < 0) return;
                bytes.WriteByte((byte)b);
                end = (end << 8) | b;
                if (end == 0x0d0a0d0a) break;
            }
            if (end != 0x0d0a0d0a) return;
            string request = Encoding.ASCII.GetString(bytes.ToArray()).Split(new[]{"\r\n"}, StringSplitOptions.None)[0];
            var fields = request.Split(' ');
            if (fields.Length != 3 || fields[0] != "GET" || fields[2] != "HTTP/1.1") {
                Header(stream, "400 Bad Request", 0, ""); return;
            }
            string path = fields[1];
            File.AppendAllText(Path.Combine(workspace, "requests"), path + Environment.NewLine);
            string mode = File.ReadAllText(Path.Combine(workspace, "mode")).Trim();
            string prefix = "/stable/" + arch + "/";
            if (!path.StartsWith(prefix, StringComparison.Ordinal)) {
                Header(stream, "404 Not Found", 0, ""); return;
            }
            string name = path.Substring(prefix.Length);
            if (mode == "redirect") {
                Header(stream, "302 Found", 0, "Location: https://localhost/stable/" + arch + "/unexpected\r\n"); return;
            }
            string folder = mode == "wrong" ? wrong : mode == "badhealth" ? badHealth : valid;
            string version = mode == "wrong" ? "1.2.2" : mode == "badhealth" ? "1.2.4" : "1.2.3";
            string archive = "DISM-GUI-Independent-" + version + "-win-" + arch + ".zip";
            if (name != "release.json" && name != "release.sig" && name != archive) {
                Header(stream, "404 Not Found", 0, ""); return;
            }
            using (var file = File.OpenRead(Path.Combine(folder, name))) {
                Header(stream, "200 OK", file.Length, "");
                if (mode == "corrupt" && name == archive) {
                    int first = file.ReadByte();
                    if (first < 0) throw new IOException("Empty fixture archive.");
                    stream.WriteByte((byte)(first ^ 1));
                }
                file.CopyTo(stream);
                stream.Flush();
            }
        }
    }
    private static void Header(Stream stream, string status, long size, string extra) {
        byte[] header = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\nContent-Length: " + size +
            "\r\nConnection: close\r\nContent-Type: application/octet-stream\r\n" + extra + "\r\n");
        stream.Write(header, 0, header.Length);
        stream.Flush();
    }
}
'@
[LoopbackHttpsFeed]::Run($Workspace,$Architecture,$Pfx,$env:FIXTURE_PFX_PASSWORD,$ValidPackage,$WrongPackage,$BadHealthPackage)
