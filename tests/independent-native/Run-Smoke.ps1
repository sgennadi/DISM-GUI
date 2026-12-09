$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$work = Join-Path $env:RUNNER_TEMP ('native-smoke-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
$zipName = "wimlib-1.14.5-windows-$($env:PACKAGE_ARCH)-bin.zip"
$zip = Join-Path $work $zipName
Invoke-WebRequest -Uri "https://wimlib.net/downloads/$zipName" -OutFile $zip
if ((Get-FileHash -Algorithm SHA256 -LiteralPath $zip).Hash -ne $env:PACKAGE_SHA256) {
    throw 'Official wimlib package SHA-256 mismatch'
}
$distribution = Join-Path $work 'distribution'
Expand-Archive -LiteralPath $zip -DestinationPath $distribution
$dll = @(Get-ChildItem -LiteralPath $distribution -Recurse -File -Filter 'libwim-15.dll')
$cli = @(Get-ChildItem -LiteralPath $distribution -Recurse -File -Filter 'wimlib-imagex.exe')
if ($dll.Count -ne 1 -or $cli.Count -ne 1) { throw 'Unexpected upstream package layout' }
$out = Join-Path $work 'smoke'
dotnet publish tests/independent-native/NativeSmoke.vbproj -c Release -r $env:TARGET_RID --self-contained true -o $out
$native = Join-Path $out "native/$($env:TARGET_ARCH)"
New-Item -ItemType Directory -Path $native -Force | Out-Null
Get-ChildItem -LiteralPath $dll[0].DirectoryName -File -Filter '*.dll' | Copy-Item -Destination $native
$left = Join-Path $work 'left'
$right = Join-Path $work 'right'
New-Item -ItemType Directory -Path $left,$right | Out-Null
function Write-Ascii([string]$folder,[string]$name,[string]$value) {
    [IO.File]::WriteAllText((Join-Path $folder $name),$value,[Text.Encoding]::ASCII)
}
Write-Ascii $left 'data.txt' 'abc'
[IO.File]::WriteAllBytes((Join-Path $left 'binary.bin'),[byte[]](0,10,13,26,255,128,10))
Write-Ascii $right 'data.txt' 'xyz'
Write-Ascii $left 'left.txt' 'left'
Write-Ascii $right 'right.txt' 'right'
Write-Ascii $left 'same.txt' 'unchanged'
Write-Ascii $right 'same.txt' 'unchanged'
Write-Ascii $left 'length.txt' '1'
Write-Ascii $right 'length.txt' '123456'
$marker = 'UNIQUE-WIM-SMOKE-CORRUPTION-PAYLOAD-832FAE92C7B449ED'
Write-Ascii $left 'corrupt-me.txt' $marker
$wim = Join-Path $work 'fixture.wim'
& $cli[0].FullName capture $left $wim 'Left' --compress=none --check --no-acls
& $cli[0].FullName append $right $wim 'Right' --check --no-acls
$bytes = [IO.File]::ReadAllBytes($wim)
$position = [Text.Encoding]::Latin1.GetString($bytes).IndexOf($marker,[StringComparison]::Ordinal)
if ($position -lt 0) { throw 'Uncompressed payload not found in fixture' }
$bytes[$position] = $bytes[$position] -bxor 1
$corrupt = Join-Path $work 'corrupt.wim'
[IO.File]::WriteAllBytes($corrupt,$bytes)
& (Join-Path $out 'NativeSmoke.exe') $wim $corrupt
if ($LASTEXITCODE -ne 0) { throw "Native smoke failed: $LASTEXITCODE" }
