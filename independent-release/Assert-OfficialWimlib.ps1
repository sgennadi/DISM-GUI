# Inputs are already opened with FileShare.Read by ReleasePackage.psm1.
# Verify exact official upstream bytes, not caller-provided provenance JSON.
function Assert-OfficialWimlib([string]$BinaryZip,[string]$Architecture,[Collections.Generic.Dictionary[string,IO.FileStream]]$Guards) {
    $pin = @{
        x86='3739EB2291B9A86D2FCC2914C4B2B53317C045DE214782E46588ED8350371905'
        x64='2F446D6FA3866582175F1A22A7BE198EEEE0AEC7ABA5B4E04AD25C99EAE2D265'
        arm64='2C2E3E50CF21BFDD4FFD693B5052B231AA04A10C85F218AE61EB5A031DFCDD8F'
    }[$Architecture]
    $sourceName = 'licenses/wimlib-1.14.5.tar.gz'
    if (-not $Guards.ContainsKey($sourceName)) { throw 'Exact upstream wimlib source archive is required.' }
    $source = $Guards[$sourceName]
    if ($source.Length -gt 8388608) { throw 'Upstream wimlib source archive exceeds limit.' }
    $source.Position = 0
    if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($source)) -cne '84221A3ABD5B91228F15F8E6065C335A336237B5738197B75BF419EEA561A194') { throw 'Upstream wimlib source SHA-256 mismatch.' }
    $source.Position = 0
    $binary = Assert-LocalPath $BinaryZip
    Assert-PlainDirectory ([IO.Path]::GetDirectoryName($binary))
    if ([IO.File]::GetAttributes($binary) -band [IO.FileAttributes]::ReparsePoint) { throw 'Reparse point in official binary ZIP.' }
    $stream = [IO.FileStream]::new($binary,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    try {
        if ($stream.Length -lt 1 -or $stream.Length -gt 8388608 -or [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) -cne $pin) { throw 'Official wimlib binary ZIP SHA-256 mismatch.' }
        $stream.Position = 0
        $zip = [IO.Compression.ZipArchive]::new($stream,[IO.Compression.ZipArchiveMode]::Read,$true)
        try {
            if ($zip.Entries.Count -lt 1 -or $zip.Entries.Count -gt 256) { throw 'Unexpected official binary ZIP layout.' }
            $lib = @($zip.Entries | Where-Object { $_.Name -ceq 'libwim-15.dll' })
            if ($lib.Count -ne 1) { throw 'Expected exactly one official libwim DLL.' }
            $prefix = $lib[0].FullName.Substring(0,$lib[0].FullName.Length - $lib[0].Name.Length)
            if ($prefix -cnotmatch '\A(?:[A-Za-z0-9_.-]+/)?\z') { throw 'Unexpected official binary ZIP root.' }
            $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            $nativePrefix = "native/$Architecture/"
            foreach ($entry in $zip.Entries) {
                if (-not $entry.FullName.StartsWith($prefix,[StringComparison]::Ordinal) -or $entry.FullName -cne ($prefix + $entry.Name)) { continue }
                $isDll = $entry.Name.EndsWith('.dll',[StringComparison]::OrdinalIgnoreCase)
                $isNotice = $entry.Name -cmatch '\A(?:COPYING|README|NEWS)[A-Za-z0-9_.-]*\.txt\z'
                if (-not $isDll -and -not $isNotice) { continue }
                Assert-Name $entry.Name
                $name = if ($isDll) { $nativePrefix + $entry.Name } else { 'licenses/' + $entry.Name }
                if (-not $seen.Add($name) -or -not $Guards.ContainsKey($name) -or $entry.Length -lt 1 -or $entry.Length -gt 8388608 -or ($entry.ExternalAttributes -band 0x400) -or (($entry.ExternalAttributes -shr 16) -band 0xf000) -notin @(0,0x8000)) { throw "Missing or invalid official wimlib member: $name" }
                $guard = $Guards[$name]
                if ($guard.Length -ne $entry.Length) { throw "Official wimlib member mismatch: $name" }
                $guard.Position = 0
                $actual = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($guard))
                $guard.Position = 0
                $member = $entry.Open()
                try { $expected = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($member)) } finally { $member.Dispose() }
                if ($actual -cne $expected) { throw "Official wimlib member mismatch: $name" }
            }
            foreach ($required in @('COPYING.txt','COPYING.GPLv3.txt','COPYING.LGPL.txt','COPYING.libdivsufsort-lite.txt','README.txt','README.WINDOWS.txt')) {
                if (-not $seen.Contains('licenses/' + $required)) { throw "Missing official wimlib notice: $required" }
            }
            if (-not $seen.Contains($nativePrefix + 'libwim-15.dll')) { throw 'Official libwim DLL is missing.' }
            foreach ($name in $Guards.Keys) {
                if ($name.StartsWith($nativePrefix,[StringComparison]::Ordinal) -and -not $seen.Contains($name)) { throw "Unexpected non-upstream native DLL: $name" }
            }
        } finally { $zip.Dispose() }
    } finally { $stream.Dispose() }
}
