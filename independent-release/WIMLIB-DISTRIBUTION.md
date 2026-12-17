# wimlib distribution preparation (not release clearance)

The upstream v1.14.5 release announcement publishes SHA-256 hashes for the full source tarball and the three Windows binary ZIPs. The tag's COPYING file permits Windows libwim under LGPL-2.1-or-later (or GPL-3.0-or-later); the choice is conditional on applicable third-party terms. The whole wimlib project, including its command-line program, is otherwise GPL-3.0-or-later. The upstream Windows build script copies license notices and extracts a libdivsufsort-lite notice.

References:
- https://wimlib.net/forums/viewtopic.php?t=1133
- https://github.com/ebiggers/wimlib/blob/v1.14.5/COPYING
- https://github.com/ebiggers/wimlib/blob/v1.14.5/README.WINDOWS.md
- https://github.com/ebiggers/wimlib/blob/v1.14.5/tools/windows-build.sh
- https://www.gnu.org/licenses/old-licenses/lgpl-2.1.html

Run Get-WimlibReleaseMaterials.ps1 with an architecture and a new absolute local NTFS output directory. It pins the published hashes, copies only root native DLLs and the original upstream notices/documentation, preserves the exact source tarball, and writes per-file provenance. Offline input archives can be supplied; they are subject to the same pins. No downloaded program executes. The CI workflow tests all architectures and publishes provenance JSON only, not a production bundle.

Remaining release work:

1. The signed packager now requires the original architecture-specific upstream binary ZIP. It independently pins its SHA-256, checks every native DLL and official notice against that ZIP while release inputs remain read-locked, and embeds the exact pinned source tarball under `licenses/` in the signed distribution. The binary ZIP and CLI are not shipped. Use the `licenses` directory from `Get-WimlibReleaseMaterials.ps1` plus reviewed application notices; retain or separately download the official binary ZIP as `-WimlibBinaryZip`. Native CI exercises signed packages and tampered DLL/source/notice rejection. The [Windows smoke run](https://github.com/sgennadi/DISM-GUI/actions/runs/49646438728) passed on x86, x64 and ARM64. Review the applicable runtime dependency sources, build instructions and distribution terms before publishing.
2. Review independent application code provenance, application license and distribution terms; nothing here grants permission to redistribute unrelated legacy code.
3. Provide the separate portable replacement procedure below. The authenticated installed slot must continue to reject modified bytes. Review the applicable license and final application terms, including permission to modify the library and reverse engineer for debugging such modifications; this technical path alone is not legal clearance.
4. Do not claim redistribution is legally cleared based solely on archive hash verification. Do not ship wimlib-imagex.exe as an application runtime dependency. Do not publish Stable until production publisher trust, source delivery and remaining real Windows acceptance are resolved.

Official ARM64 upstream binaries are marked experimental; preserve that qualification in distribution documentation.


## Separate portable / user-replaceable library procedure

The signed release ZIP already contains the self-contained GUI EXE, native DLLs and original notices/source. It contains neither an updater launcher nor an activation journal. After authenticating the original distribution through the trusted publisher channel, extract that ZIP into a **new, user-owned local directory outside any installed launcher tree**. Keep the original archive and notices unchanged. Open DISM GUI Independent.exe directly from that portable directory. Do not copy an installed slot or its state, change its ACLs, edit a release manifest, or use a modified archive as a signed update.

For a user-built, trusted, ABI-compatible wimlib replacement, close every process from that portable copy. Back up its native directory, replace native/<architecture>/libwim-15.dll and its matching companion DLLs there, and keep the replacement's corresponding source, notices and build details separately. The library must match the EXE process architecture and the public Windows ABI/exports reviewed against wimlib 1.14.4/1.14.5. Custom compatible builds may retain that ABI version identity; arbitrary future versions are not asserted to be compatible. The library runs as native code with the GUI process's permissions: use only code you trust, do not run a modified portable copy elevated, and do not use it to service production images until separately validated. This procedure does not change the protected automatic update channel. To return to the publisher's original portable bytes, extract the original authenticated ZIP again into another new folder.

CI exercises genuine replacement using the official 1.14.4 binary ZIP for each architecture, pinned to the hashes in the 2024-02-24 upstream announcement (https://wimlib.net/forums/viewtopic.php?t=737). It verifies changed DLL bytes, identical GUI bytes, real startup and exact WIM stream output, unchanged test WIM, and refusal of the same replacement inside a signed test installation. The 1.14.4 binary is a test input only; do not distribute it under the 1.14.5 license or ship it in the signed release. The [Windows smoke run](https://github.com/sgennadi/DISM-GUI/actions/runs/49646438728) verified this replacement on all three architectures. It does not certify arbitrary custom builds, complete LGPL compliance, or grant permission to distribute the independent or legacy application code.

## Isolated independent source inventory

The non-release source-review workflow exports only exact committed files from `independent/`, `independent-launcher/`, `independent-release/` and `tests/independent-native/` into a new directory outside the checkout. It verifies each exported file against its Git blob and records its SHA-256. It then builds the independent GUI, launcher and native test project from that isolated snapshot for x86, x64 and ARM64. Only the inventory JSON is uploaded; no source snapshot, keys or release archive are published. The [isolated build](https://github.com/sgennadi/DISM-GUI/actions/runs/49646438670) passed on all three architectures at commit `4de6239`. It verifies build isolation only. Independent authorship, applicable third-party terms and release authorization still require review.

## Certificate-store trial and remaining production inputs

The exact-commit native run [49760840587](https://github.com/sgennadi/DISM-GUI/actions/runs/49760840587) passed certificate-store signing, public-key export, actual signed installation/update and fixture key cleanup on x86, x64 and ARM64. The key was a non-exportable disposable RSA-3072 CNG key; the run does not establish a production publisher identity or Windows Authenticode signature. Review the actual certificate/key and signed release feed separately before publishing. Display Settings offered at most 1920×1080 and 175% scale on those hosted Windows desktops. All measured layout renders from that run were at 96 DPI; the next trial requests the highest offered standard scale as additional evidence. Real 192-DPI acceptance remains explicitly open.

## Local complete release bundle

`New-IndependentReleaseBundle.ps1` prepares a candidate outside the checkout on local NTFS. It takes the exact candidate commit, release version, canonical pinned HTTPS directory URL, pre-provisioned publisher certificate thumbprint and a directory of reviewed application/dependency notices. It exports and builds the scoped committed source, retrieves the pinned upstream wimlib material, creates one signed package and one configured launcher per requested architecture, signs the complete bundle inventory, and verifies it before moving the finished bundle to its new output path. No private key is exported. The private signing workspace and upstream binary ZIP do not become distribution files. The source inventory contains file identities and hashes, not the legacy source tree.

Run with PowerShell 7 on Windows with the .NET 11 SDK and Git. For example, substitute the actual reviewed inputs in:

```powershell
./independent-release/New-IndependentReleaseBundle.ps1 -Repository C:\src\DISM-GUI -Commit <candidate-sha> -Version <version> -FeedBase <canonical-https-directory-url> -CertificateThumbprint <publisher-thumbprint> -ApplicationNoticesDirectory C:\ReleaseInputs\Notices -OutputDirectory C:\ReleaseCandidates\Independent-<version>
```

The bundle has `feed/<architecture>/release.json`, `release.sig` and the signed archive for each architecture, plus `launchers/<architecture>/DISM GUI Launcher.exe`, public publisher material, a scoped source inventory and signed `bundle.json` / `bundle.sig`. The launchers embed the pinned public key, initial release version and feed base, with the verified automatic update mode enabled. Deploy the feed separately only after review. Authenticate the launcher in the distribution channel. Bundle verification requires the separately trusted public certificate supplied outside the bundle:

```powershell
./independent-release/Confirm-IndependentReleaseBundle.ps1 -BundleDirectory C:\ReleaseCandidates\Independent-<version> -TrustedPublisherCertificate C:\ReleaseInputs\TrustedPublisher.cer
```

The verifier checks the publisher signature, every bundle file length and SHA-256, exact file set, source commit identity, all per-architecture manifest signatures and signed ZIP hashes. It rejects changed launcher bytes and unlisted files. The signed bundle records the actual Authenticode statuses for review. Its publisher signature does not establish Windows Authenticode trust, redistribution rights or publication authorization. CI uses a disposable non-exportable certificate and an invalid example feed origin, verifies all three packages and exercises a real x64 install. Only the verification report is uploaded. A successful CI result is required before stating that the complete bundle preparation path passes.


## Windows Authenticode as an additional release candidate control

The exact-commit local bundle builder accepts three additional parameters: `-AuthenticodeCertificateThumbprint`, `-AuthenticodeSignToolPath` (full path to authenticated Windows SDK signtool.exe), and `-AuthenticodeTimestampServer` (trusted HTTPS RFC 3161 timestamp service). The code-signing certificate is a separate pre-provisioned CurrentUser/My certificate with a private key and code-signing EKU; the manifest publisher certificate signs the update feed and complete bundle independently. SignTool performs SHA-256 signing on the newly built GUI and Launcher. The HTTPS-only RFC 3161 client requests a SHA-256 timestamp on the original signer signature, verifies the returned nonce and signature, attaches the token to the single embedded PE certificate record, and independently runs SignTool verification and Windows Authenticode verification before packaging or hashing. This avoids the observed Windows SDK rejection of the HTTPS /tr URL; it never downgrades to HTTP. Verification requires the Windows Authenticode policy, exact selected signer and timestamp when requested. The signed bundle inventory records the mode, both executable signature identities, timestamps and SHA-256. No production private key is exported, and the builder cannot authorize publication.

For an internal non-timestamped candidate only, explicitly substitute `-AllowUntimestampedAuthenticodeCandidate` for the timestamp-server parameter. Such a bundle is marked `internal-untimestamped` and the strict verifier rejects it. Omitting Authenticode parameters preserves the existing manifest-only candidate mode. These modes are not production publication paths. To independently verify a production-timestamped candidate, obtain the code-signing certificate thumbprint through a trusted channel, then run:

```powershell
./independent-release/Confirm-IndependentReleaseBundle.ps1 -BundleDirectory C:\ReleaseCandidates\Independent-<version> -TrustedPublisherCertificate C:\ReleaseInputs\TrustedPublisher.cer -ExpectedAuthenticodeThumbprint <trusted-code-signing-thumbprint> -RequireTimestampedAuthenticode
```

The verifier first checks the signed bundle/feeds; it independently checks each actual Launcher and the one exact GUI entry in each ZIP against the specified Windows publisher identity and recorded hashes. It extracts only that entry into a new private temporary directory for signature validation, then deletes it. Do not sign, re-sign or timestamp an EXE after packaging. The CI test uses a disposable local test CA and separate non-exportable code-signing certificate, no external timestamp service, and removes both certificates and keys. It must verify all six embedded signatures plus the existing four manifest signatures, reject the wrong Authenticode publisher and missing timestamp in strict mode, then install the signed x64 application. Only the review report is uploaded. A real trusted production signer and timestamp service remain external release prerequisites.

Microsoft SignTool reference: https://learn.microsoft.com/en-us/windows/win32/seccrypto/signtool


The complete candidate smoke now also attempts a separate RFC 3161 timestamped build against a private ephemeral HTTPS TSA on the disposable runner. It checks six actual returned tokens, the exact TSA signer and strict bundle verification, then installs the timestamped x64 candidate. No public TSA is presumed accessible; no HTTPS-to-HTTP fallback is allowed. The local authority is not a production identity. SignTool commands are bounded and a failed timestamp leaves the private work directory unpublished.

The Windows CI smoke additionally verifies that HTTP, untrusted TLS, replayed nonces, corrupted TSA tokens, redirects and oversized responses are rejected before modifying an existing signed EXE. All checks use private fixture copies, a loopback server and fresh temporary trust; no public timestamp endpoint is contacted.
