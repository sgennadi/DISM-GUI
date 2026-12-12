[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Wim,
    [Parameter(Mandatory)][ValidateRange(1,2147483647)][int]$Index,
    [Parameter(Mandatory)][string]$Inf,
    [Parameter(Mandatory)][string]$WorkRoot,
    [Parameter(Mandatory)][string]$NativeDllFolder
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
try {
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Run this test in an elevated administrator terminal.'
    }
} finally { $identity.Dispose() }

$Wim = (Resolve-Path -LiteralPath $Wim).ProviderPath
$Inf = (Resolve-Path -LiteralPath $Inf).ProviderPath
$WorkRoot = (Resolve-Path -LiteralPath $WorkRoot).ProviderPath
$NativeDllFolder = (Resolve-Path -LiteralPath $NativeDllFolder).ProviderPath
$arch = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
if ($arch -notin @('x64','arm64','x86')) { throw "Unsupported runtime architecture: $arch" }
if (-not (Test-Path -LiteralPath (Join-Path $NativeDllFolder 'libwim-15.dll') -PathType Leaf)) {
    throw 'Supply the trusted architecture-matched wimlib DLL directory.'
}
$project = Join-Path $PSScriptRoot 'NativeSmoke.vbproj'
$build = Join-Path ([IO.Path]::GetTempPath()) ('DismGui-OfflineRunner-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $build | Out-Null
try {
    dotnet publish $project -c Release -r "win-$arch" --self-contained true -o $build
    if ($LASTEXITCODE -ne 0) { throw "NativeSmoke build failed: $LASTEXITCODE" }
    $native = Join-Path $build "native/$arch"
    New-Item -ItemType Directory -Path $native -Force | Out-Null
    Get-ChildItem -LiteralPath $NativeDllFolder -File -Filter '*.dll' | Copy-Item -Destination $native
    & (Join-Path $build 'NativeSmoke.exe') --offline-driver-test $Wim $Index $Inf $WorkRoot
    if ($LASTEXITCODE -ne 0) { throw "Offline driver test failed: $LASTEXITCODE" }
} finally {
    Remove-Item -LiteralPath $build -Recurse -Force
}
