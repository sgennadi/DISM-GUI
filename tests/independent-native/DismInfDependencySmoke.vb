Option Strict On
Imports System
Imports System.IO
Imports System.Collections.Generic
Imports System.Linq
Imports System.Threading
Imports IndependentDismGui

Namespace NativeSmoke
    Friend Module DismInfDependencySmoke
        Private Sub Require(ok As Boolean, caption As String)
            If Not ok Then Throw New InvalidOperationException("FAIL: " & caption)
            Console.WriteLine("PASS: " & caption)
        End Sub
        Public Sub Run()
            Dim root = Path.Combine(Path.GetTempPath(), "inf-dependency-" & Guid.NewGuid().ToString("N"))
            Directory.CreateDirectory(root)
            Try
                Dim inf = Path.Combine(root, "fixture.inf")
                File.WriteAllLines(inf, New String() {
                    "[Version]", "Signature=""$Windows NT$""", "Class=Net", "ClassGUID={4d36e972-e325-11ce-bfc1-08002be10318}",
                    "[SourceDisksNames]", "1=""Test"",,,\common",
                    "[SourceDisksNames.amd64]", "1=""Test x64"",,,\x64",
                    "[SourceDisksNames.arm64]", "1=""Test ARM64"",,,\arm64",
                    "[SourceDisksFiles]", "driver.sys=1,bin", "extra.dll=1",
                    "[SourceDisksFiles.arm64]", "driver.sys=1,native",
                    "[Install.NTamd64]", "CopyFiles=@extra.dll,CopyList", "Include=netclass.inf", "Needs=Example.Install",
                    "[CopyList]", "renamed.sys,driver.sys"
                })
                Dim hash = New String("A"c, 64)
                Dim package As New DismPackageAuditResult(New DismPackageAuditRow() {
                    New DismPackageAuditRow("x64\bin\driver.sys", True, "synthetic", hash),
                    New DismPackageAuditRow("x64\extra.dll", True, "synthetic", hash),
                    New DismPackageAuditRow("arm64\native\driver.sys", True, "synthetic", hash),
                    New DismPackageAuditRow("arm64\extra.dll", False, "synthetic", hash)
                }, hash, True)
                Dim x64 = DismInfDependencyAudit.Inspect(inf, 9UI, package, CancellationToken.None)
                Require(x64.Problems.Count = 0 AndAlso x64.RequiredFiles.Contains("x64\bin\driver.sys"), "x64 disk decoration and subdirectory resolved")
                Require(x64.Advisory.Contains("Include: netclass.inf") AndAlso x64.Advisory.Contains("Needs: Example.Install") AndAlso x64.Advisory.Contains("CopyFiles: CopyList"), "INF references reported")
                Require(x64.Advisory.Contains("CopyFiles mapped: driver.sys (CopyList)") AndAlso Not x64.Advisory.Any(Function(item) item.Contains("renamed.sys")), "renamed CopyFiles entry uses original source filename")
                Require(x64.Advisory.Contains("CopyFiles mapped: extra.dll"), "direct CopyFiles source resolved")
                Dim arm = DismInfDependencyAudit.Inspect(inf, 12UI, package, CancellationToken.None)
                Require(arm.RequiredFiles.Contains("arm64\native\driver.sys") AndAlso arm.Problems.Any(Function(item) item.Contains("arm64\extra.dll")), "ARM64 override applied and untrusted source rejected")
                Dim rejected As Boolean = False
                Try
                    arm.RequireValid()
                Catch ex As IOException
                    rejected = True
                End Try
                Require(rejected, "dependency preflight blocks staging")
                Dim targetFolder = Path.Combine(root, "target-inf")
                Directory.CreateDirectory(targetFolder)
                Dim targetInf = Path.Combine(targetFolder, "netclass.inf")
                Dim helper = Path.Combine(targetFolder, "helper.inf")
                File.WriteAllLines(targetInf, New String() {"[Version]", "Signature=""$Windows NT$""", "[Example.Install]", "Include=helper.inf", "Needs=Helper.Install.Services"})
                File.WriteAllLines(helper, New String() {"[Version]", "Signature=""$Windows NT$""", "[Helper.Install.NTamd64.Services]", "AddService=fixture,0"})
                Dim linked = DismInfDependencyAudit.Inspect(inf, 9UI, package, CancellationToken.None, targetFolder)
                Require(linked.TargetFiles.Count = 2 AndAlso linked.TargetFiles.ContainsKey("helper.inf"), "Include and nested decorated Needs resolved from target INF directory")
                linked.RequireSameTarget(DismInfDependencyAudit.Inspect(inf, 9UI, package, CancellationToken.None, targetFolder))
                File.AppendAllText(helper, Environment.NewLine & "; changed")
                rejected = False
                Try
                    linked.RequireSameTarget(DismInfDependencyAudit.Inspect(inf, 9UI, package, CancellationToken.None, targetFolder))
                Catch ex As IOException
                    rejected = True
                End Try
                Require(rejected, "target INF fingerprint changes require rescan")
                File.Delete(helper)
                rejected = False
                Try
                    DismInfDependencyAudit.Inspect(inf, 9UI, package, CancellationToken.None, targetFolder)
                Catch ex As IOException
                    rejected = True
                End Try
                Require(rejected, "missing target Include blocks preflight")
                Dim original = File.ReadAllText(inf)
                File.AppendAllLines(inf, New String() {"[ExtraInstall.NTarm64]", "CopyINF=Other.inf"})
                Dim recursive = DismInfDependencyAudit.Inspect(inf, 9UI, package, CancellationToken.None)
                Require(recursive.CopyInfReferences.Contains("Other.inf"), "CopyINF references collected even across architecture sections")
                rejected = False
                Try
                    recursive.RequireValid()
                Catch ex As IOException
                    rejected = True
                End Try
                Require(rejected, "CopyINF cannot authorize another unaudited driver package")
                recursive.RequireValid(True)
                Dim ordered = DismCopyInfGraph.Walk(inf, Function(full) If(String.Equals(full, inf, StringComparison.OrdinalIgnoreCase), CType(New String() {"Other.inf", "nested\Child.inf"}, IReadOnlyList(Of String)), CType(If(Path.GetFileName(full) = "Other.inf", New String() {"fixture.inf"}, Array.Empty(Of String)()), IReadOnlyList(Of String))), CancellationToken.None)
                Require(ordered.Count = 3 AndAlso ordered(2).EndsWith("nested\Child.inf", StringComparison.OrdinalIgnoreCase), "CopyINF graph deduplicates peers and supports descendant paths")
                rejected = False
                Try
                    DismCopyInfGraph.Walk(inf, Function(full) CType(New String() {"..\outside.inf"}, IReadOnlyList(Of String)), CancellationToken.None)
                Catch ex As IOException
                    rejected = True
                End Try
                Require(rejected, "CopyINF traversal rejected")
                File.WriteAllText(inf, original)
                File.AppendAllLines(inf, New String() {"[SourceDisksFiles.amd64]", "unsafe.sys=1,..\escape"})
                rejected = False
                Try
                    DismInfDependencyAudit.Inspect(inf, 9UI, package, CancellationToken.None)
                Catch ex As IOException
                    rejected = True
                End Try
                Require(rejected, "source path traversal rejected")
            Finally
                Directory.Delete(root, True)
            End Try
        End Sub
    End Module
End Namespace
