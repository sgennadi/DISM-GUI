# Independent DISM GUI — work in progress

This project is a newly authored .NET 11 Windows Forms application. It does not download, patch, compile or link the mikecel79/DISMGUI source tree.

This preview includes WIM 360, Mount Manager and Driver Studio. WIM 360 reads, compares and verifies image contents. Mount Manager uses the Windows DISM API. Driver Studio can stage reviewed signed drivers into healthy writable x64 and ARM64 images. Review all changes before choosing Commit. Staging and committing are separate operations.

### Working with large driver folders

1. Choose a folder. The scan compares the packages with the selected mount and applies the default recommendations. **Refresh** repeats the scan.
2. Filter by version status, **CopyINF**, **Include / Needs** or **Selected**. The dependency filters use the available audit results. A package that failed before dependency inspection may appear only under **Review / skipped** or **All**.
3. **Select new** replaces all checks with eligible new INF families in the current view. It excludes upgrades, ambiguous families, boot-critical packages and overlapping companion groups. Duplicate detection uses the entire source folder even if a filter hides one of the copies. An empty or oversized result preserves the previous selection. Narrow the search if more than 100 packages match.
4. **Clear all** removes every check, including hidden ones. Filtering by itself keeps all selections. Review the hidden count and the complete package list before confirming **Add selected to WIM**.

### Verification

The servicing VM checks persisted CopyINF on both the full Windows image and Setup WinPE for each architecture. The ARM64 job uses unchanged driver directories from the pinned Lenovo ThinkPad T14s package. The [first ARM64 run](https://github.com/sgennadi/DISM-GUI/actions/runs/49646438751/job/152907075915) verified `synaUtilApp_ext.inf` and `synaUtilApp_cmp.inf` after remount on Windows 11 IoT Enterprise LTSC and Setup WinPE. The expanded test prefers up to two non-overlapping CopyINF graphs using the same **Select new** policy as Driver Studio. Only the temporary test copy is committed. The discovery report and a valid CAT signature alone cannot pass the servicing test.

The layout test records the measured display scales, tests a 192 DPI monitor when available, and checks the names, dimensions and SHA-256 of fourteen PNGs from seven windows. A report at 96 DPI does not establish 200% scaling. The application diagnostic selects a matching monitor without changing display settings. After the ordinary tests, disposable GitHub-hosted runners can additionally attempt standard 200% scaling through Windows Display Settings accessibility controls. The published executable must independently measure 192 DPI; an unavailable setting is recorded separately, and a layout failure on a real 192-DPI monitor fails the job. If the monitor offers only 175%, 150% or 125%, the test also requests its highest offered standard scale and independently verifies every window at that DPI. This additional native evidence does not satisfy the 192-DPI requirement. This hosted-only probe does not change the registry, install a display driver or simulate a DPI event.

The sections below include historical implementation notes. For a release decision use the checks for the candidate commit and review the external prerequisites in `independent-release/Get-IndependentReleaseReadiness.ps1`.

The legacy project and its upstream-fetching scripts remain elsewhere in the repository for comparison only. They are NOT part of this independent project's build. Do not redistribute a repository-wide source archive as independently licensed until the legacy material is removed or rights are established.

No stable release is authorized by this scaffold.

## Native image metadata (preview)

The explicit wimlib mode reads image names, descriptions, architecture, edition, build, default language and file/directory counts and sizes where present. It does not mount or modify the image. Missing XML properties are marked as not recorded. Auto retains the existing DISM inventory and falls back to DISM if native loading or metadata reading fails.

The native DLL is not packaged by CI. Install only a trusted architecture-matched libwim-15.dll beside the executable under native/x86, native/x64 or native/arm64. Runtime validation with actual WIM/ESD files and DLL distribution/license review are still required. See the split-WIM section below for the current SWM support.

## WIM 360 metadata comparison

Open a WIM/ESD and select WIM 360 to read a single native metadata inventory. Compare any two indexes in the same image, swap direction, filter by matching/differing/missing properties or search values. Missing values are not evidence of equality. The view compares XML metadata only, not actual files, packages, drivers or hashes. Requires the matching external wimlib DLL; no image mount or write is performed.

## Native file browser (preview)

Use Browse left or Browse right in WIM 360 to list a selected index's directory contents directly through the public wimlib directory iterator. Double-click regular directories, use Up or Refresh, and filter by name. Lists are capped at 10,000 entries per folder and explicitly marked partial; reparse points are not followed. No extraction, mount, filesystem writes, data hashes or file contents comparison are performed. Native Windows ABI and real-image tests remain required.

## File tree comparison (preview)

Select two indexes in WIM 360 and choose Compare files. Compare root entries or recursively inspect both index trees in a single native image session. The view identifies left/right-only paths and attribute/type differences. Matching paths are explicitly unverified; file sizes, streams and hashes are not yet compared. The scan is cancellable and the table is virtualized. Limits: 10,000 root entries or 150,000 recursive entries per index; missing entries on a truncated side are unknown, not confirmed differences. CSV export includes scope, truncation and displayed row statuses and requires a new CSV file. Real native runtime tests remain outstanding.

## Fresh per-file SHA-256 (preview)

The WIM 360 directory browser hashes selected regular files using the public wimlib DLL extraction API in a redirected, isolated instance of the published DISM GUI executable. No wimlib-imagex.exe is required at runtime. Only the default stream is read. Literal case-sensitive paths, binary stdout, actual length and SHA-1 verification protect the result; named streams and ACLs are not hashed. No mount or file extraction to disk is performed. The smoke test uses wimlib-imagex solely to create fixtures, not to hash them. Native binary-output tests must pass on all three architectures.

## Persistent directory browser (preview)

The file browser uses one isolated directory worker with one open read-only WIM handle per window. Navigation and refresh request individual folders without repeatedly loading the archive. The worker retains a read lock; the browser never edits that source in place. Copy-only edits retain this read lock and publish a separate WIM. Missing or invalid folders report an error without ending the session. Cancelled or malformed responses terminate the worker; the next navigation starts a new session. Closing during an active operation cancels it and releases the worker before the window closes. Native smoke tests cover navigation, missing paths, worker reuse and lock release. Production-image performance has not yet been benchmarked.

## Split WIM (SWM) inspection

Select the first part (for example `install.swm`). The engine opens the numbered sibling parts (`install2.swm`, `install3.swm`, etc.) in the same directory, verifies their archive GUID, header version, part number and total part count, and holds all parts open without write or delete sharing during each native operation. The limit is 256 parts. Missing, mismatched or non-first parts are rejected. No filename globbing is used.

Auto and wimlib support index metadata, persistent directory browsing, tree comparison, default-stream SHA-256 (including batches), native resource verification and individual physical-part SHA-256 fingerprints. Explicit DISM mode is not used for SWM. SWM is read-only; splitting, joining, editing, mounting and deployment are not implemented in this independent branch. Nonstandard part filenames and delta-WIM resource sets are not supported. The multipart smoke fixture exercises these functions and negative cases on x86, x64 and ARM64; the new multipart run must pass before considering release.

## Microsoft DISM API inventory (preview)

For WIM/ESD inspection, Auto reads wimlib XML metadata and attempts complementary inventory using the system DismApi.dll. DISM.exe is a read-only fallback if the API query fails; an explicit DISM API selection never silently falls back. Explicit wimlib selection reads native XML only. Mounted images uses the Microsoft API by default because wimlib does not own the Windows mount registry. SWM stays on the validated wimlib path.

The application runs DismInitialize, DismGetImageInfo or DismGetMountedImageInfo, DismDelete, and DismShutdown in an isolated instance of its own published executable. The API DLL is loaded from the Windows system directory, not distributed by this application. Requests time out after 120 seconds; this timeout applies to read-only inventory, not servicing. Host API availability, architecture and privileges can affect results. The direct API smoke test bypasses the CLI fallback and checks two WIM indexes, mounted-image inventory, missing-file HRESULT diagnostics, repeated queries, and unchanged archive bytes. No mount, commit, remount, unmount or servicing operations have been added by this change.

## Driver Studio: selected driver staging (preview)

Driver Studio scans trusted external driver folders using DismGetDriverInfo and compares candidates with installed packages in the selected mounted image. The default selection excludes ambiguous INF families, unsigned packages and boot-critical packages. The selection is limited to 100 packages and is reviewed before writing. Read/write, healthy x64 and ARM64 target mounts are required; x86 staging is disabled because the DISM ForceUnsigned setting does not provide equivalent signature enforcement there. Before writes, the current image identity, architecture, INF SHA-256, package metadata and installed versions are revalidated. DismAddDriver is invoked with ForceUnsigned=False, and a uniquely new published INF must be confirmed in the mounted inventory. This is staging, not proof of device compatibility or binary equivalence. Eligible x64/ARM64 candidates are automatically audited against the explicit CAT; every present file must be trusted and its SHA-256 stored in the scan snapshot. Single-INF/CAT directories still require every present file to pass. Mixed OEM directories (multiple INF or CAT) use a private ACL-restricted temporary projection: the selected INF/CAT and only members authenticated by that exact CAT are copied from locked handles, with original relative paths. Every copied member is re-audited and must match the reviewed subset before DISM receives the isolated INF path. Other catalogs cannot authorize payloads for the selected INF. The source is not modified, and temporary files are removed after use. Before selection and again before writes, a read-only Windows SetupAPI parser audits declared SourceDisksFiles against SourceDisksNames for the target architecture and the selected CAT member snapshot. Decorated mappings override generic entries; unsafe relative paths, missing disk entries and missing or untrusted source files block staging. CopyFiles direct and named-list source references (including renamed destinations) remain advisory. Include resolves only against the mounted image's Windows/INF folder, never the host, and Needs is traversed recursively within the current INF and its explicitly included target INFs. Missing or ambiguous sections, missing files, cyclic Needs, and changed target INF SHA-256 snapshots block staging. Standard architecture-decorated companion sections are supported; version-specific and otherwise inactive sections are conservatively checked, not fully selected using target OS build semantics. CopyINF references are collected conservatively across sections. The recursive graph follows only same-directory and descendant INF paths (maximum 32 distinct packages); peer cycles are deduplicated, ambiguous INF names and invalid paths are rejected. Each linked package requires signed DISM metadata, target hardware IDs, its own CAT membership and source file audit, and Include/Needs preflight. Within one locked root audit, linked packages reuse the existing raw SHA-256 snapshots and file handles; each CAT membership is still independently verified, CAT bytes are rechecked, and the root file set is checked before and after graph traversal. No trust is cached across audits or scans. Raw SHA-256 reads use cancellable bounded chunks. Driver Studio Package details opens the existing scan snapshot without rehashing; Refresh performs a new audit, and staging always revalidates. An independently audited union of catalog members and catalogs is copied to an ACL-restricted temporary tree preserving relative paths; shared bytes must have identical SHA-256. The isolated graph is re-audited before DISM is invoked on the primary INF. After the write, every graph node must be confirmed by published INF bytes and metadata, no unexpected new third-party packages or missing previous names are accepted. Existing linked packages with the same date/version require matching INF bytes. This does not establish all stored payload bytes, OS compatibility or support for every INF layout; real signed multi-package staging remains a release gate. This is a conservative source-file preflight, not a complete dependency resolver or installation simulation; valid packages with inactive missing entries, CAB-only content or unusual mappings may require review. Before the first write, and again for each package, all fingerprints and file names are rechecked against the snapshot. Read-only file handles remain open through DismAddDriver and the post-write inventory check, and changes to the file set are checked before and after the call. These checks prevent ordinary writes/replacements of locked files and detect file-set changes; they do not prove INF dependency completeness or eliminate all directory races. The source repository must remain trusted and unchanged. No old package is automatically removed and no commit is performed. Stop takes effect between packages; earlier staged modifications remain. A blocked or uncertain write stops the batch and requires review. Tests exercise selection and metadata policies; actual external-driver integration in a complete offline Windows image remains a release gate.

## Real offline driver staging acceptance (explicit opt-in)

Use an elevated PowerShell terminal, .NET 11 SDK, a complete standalone Windows WIM, a signed driver INF not already present at the same version, a trusted host-architecture wimlib DLL directory, and a separate existing local NTFS work directory. Run `./tests/independent-native/Run-OfflineDriverTest.ps1 -Wim C:\Images\install.wim -Index 1 -Inf C:\Drivers\Vendor\driver.inf -WorkRoot D:\DismTests -NativeDllFolder C:\Tools\wimlib-x64` from the repository. The test locks the original WIM read-only and checks its SHA-256, copies it to a unique private workspace, mounts the copy, executes actual Driver Studio scan and staging, commits only that copy, remounts it read-only, and checks persisted INF bytes and metadata (including CopyINF graph nodes). It discards only its own exact mount and retains report.txt; the test copy is deleted only on verified success and retained on failure. No online driver installation, automatic global mount cleanup, DISM CLI, or runtime wimlib executable is used. This opt-in test is not executed by normal CI because the full Windows WIM and OEM package fixtures must be supplied separately. A real passing report remains required before independent stable release.

### Driver Studio responsiveness

Search is debounced by 180 ms; filtering preserves the highlighted candidate when it remains visible and does not rebuild the grid if the results are unchanged. Selected candidates and visible candidates use hash-set membership; the scan result takes an immutable copy of its candidate list. Progress posts to the UI at most once per 100 ms during each operation. The folder path has a separate row, buttons wrap, Add is the first displayed grid column, and Driver Studio and its report dialogs clamp their scaled size to the monitor working area. Per-monitor V2 DPI mode is retained. Actual visual verification on 200% DPI and throughput benchmarking on large OEM repositories remain acceptance tasks.

### Grouped streaming and solid ESD coverage

Native SHA-256 requests are grouped by image index inside one worker while results are returned in the original caller order. This reduces unnecessary index transitions without changing exact path, stored SHA-1, resource-length, EOF or worker-exit verification. Tree comparison reports unique-resource progress during the worker read, rather than waiting for the final row processing. Native CI creates a solid LZMS ESD fixture and checks inventory, persistent navigation, mixed-index byte hashing, resource deduplication, integrity and an unchanged source. Timing output is diagnostic only, not a claimed production speedup. The runtime remains DLL-only; the upstream CLI is used to construct test fixtures.

### Independent update trust (not an enabled updater)

The independent product has a separate signed stable manifest identity (`DISM-GUI-Independent`); it does not consume the legacy latest-release channel. The new trust primitive validates exact manifest bytes using RSA-PSS/SHA-256 with a separately trusted RSA public key (3072–8192 bits), strict schema 1 fields, stable channel, matching runtime architecture, strictly newer canonical three-part version, exact ZIP basename, length and SHA-256. Native smoke tests use ephemeral RSA keys and negative fixtures (wrong signer, tampering, downgrade/replay, wrong architecture/channel/product, unsafe asset name, duplicate JSON fields and wrong archive content). No production key is configured, no release is downloaded or installed, and this code does not perform ZIP extraction or executable replacement. Before enabling automatic updates, provision the publisher key outside the release feed, implement fixed-origin release retrieval, signed packaging, rollback-safe protected installation and archive extraction checks, and verify redistribution/licensing. CI artifacts remain non-release. Do not trust a key supplied by the downloaded manifest or enable the legacy updater's disabled installation path.

### Independent update activation journal (not enabled)

Verified ZIP staging checks Windows-safe paths, duplicates, links, expanded sizes and signed archive hashes before extracting into a private directory. The activation journal records the last confirmed version, a pending trial version and a high-water version for replay protection. It serializes writers with an exclusive lock and writes a flushed temporary file before replacing the state file on local NTFS. Explicit confirmation or rollback must match the pending version; rollback retains the high-water mark so the rejected version cannot be offered again. Missing/corrupt state fails closed and provisioning cannot overwrite existing history. The caller must provide a separately secured installation state directory; the journal alone does not establish directory ACL trust or verify installed executables. No launcher, automatic health check, production signing key, network feed, executable replacement or automatic installation is enabled by this change. CI uses ephemeral signatures and private state fixtures, not production keys or installed application files.

### Side-by-side update trial slots (not a production launcher)

A prepared trial requires a preprovisioned protected NTFS state directory and existing `versions/<architecture>/<confirmed-version>` slot. The candidate is staged from the verified ZIP into a new directory, promoted without overwriting another slot, and independently compared by SHA-256 against each entry of the signed ZIP. Its exact file/directory set and reparse-point attributes are checked; read locks remain held through the trial. Only then is the journal marked pending. Explicit confirmation rechecks the file set; disposing an unconfirmed trial rolls back its version choice, while recovery after interruption rolls back a pending journal. Failed or orphan candidate slots are retained, not reused or automatically deleted; the prior release is not modified. The caller must establish root ACL trust, verify the previous installed release, and implement a genuine readiness handshake before confirming. This component does not start applications, provide production signing keys, or enable automatic installation. Before publishing a pending trial, the payload lease checks native PE machine, PE32/PE32+ format, executable/DLL role and the main executable entry point on the same locked files verified against the signed ZIP. It requires native/<architecture>/libwim-15.dll and rejects other native architecture directories. The single-file package policy requires native EXE/DLL companions (managed standalone assemblies are not accepted in this layout). These are structural checks, not proof that a process can start. Native tests use the actual host-architecture smoke apphost and upstream wimlib DLL, reject a signed DLL substituted for the EXE, wrong machine and malformed headers. A production signing key, distribution/license review, secure installation root provisioning, and real launcher health handshake remain required. The tests use real signed-fixture PE payloads and simulated trial decisions, not executable health checks. The high-water mark remains after rollback.

### Responsive image browsing and shared DPI layout

WIM/ESD/SWM directory browsing uses virtual grid rows, a debounced in-memory search, and preserves the highlighted path when still visible. The grid exposes recorded default-stream size and named-stream count; unknown metadata remains blank. Navigation controls wrap and are separate from the path. Driver inventory sorts once on refresh, caches summary counts, debounces search, avoids rebuilding identical results and refreshes automatically after Driver Studio closes. Tree comparisons skip unchanged virtual-row rebuilds. Main, Mount Manager, Driver Studio, WIM 360, browser and comparison windows share a 96-DPI baseline and clamp their normal bounds to the monitor work area on show and DPI changes. This reduces avoidable UI work; real 200% DPI visual acceptance and large-repository timings remain outstanding. No image-write capability or signature policy changes are introduced.

### Hosted Windows VM acceptance (actual servicing)

The separate `independent-windows-vm-acceptance.yml` workflow runs the independent .NET 11 native harness on Windows Server 2025 x64 and Windows 11 ARM64 hosted VMs. It exports actual third-party packages from the VM, supplements them with official upstream signed virtio fixtures, uses genuine preinstalled WinRE/WinPE when accessible, and on x64 attempts to acquire the public Microsoft Server 2025 Evaluation ISO via its official HTTPS redirect. Only standalone WIM copies are serviced. The download origins and size are bounded, exact media hashes are recorded, and no ISO, driver, test certificate, or host modification is published or installed. The new `--offline-driver-auto-test` mode selects independently eligible signed packages representing single-package, target Include/Needs and multi-node CopyINF cases when available, uses the real Driver Studio staging implementation, commits only a test copy, remounts read-only and verifies the installed INF bytes and unchanged original. The job retains JSON/text evidence only. Missing scenarios or unavailable media are reported as partial/blocked rather than success. Full ARM64 install.wim is not yet provisioned; real x86 staging remains intentionally disabled. This does not substitute for 200% visual testing or OEM hardware boot tests.

### Published GUI startup acceptance

Native CI starts the actual published single-file GUI in the internal `--internal-startup-health` diagnostic mode. It verifies the supported wimlib ABI and required exports, initializes and cleans up wimlib, reads mounted-image inventory through DISM API, opens MainWindow with the normal PerMonitorV2 configuration, and processes a posted message on its real UI thread before closing and returning a challenge-bound READY record with architecture, assembly version and actual DeviceDpi. The parent enforces a process timeout, successful exit and matching challenge/architecture. Invalid challenges and missing native DLLs are negative cases. No image is opened or serviced, and no update is activated. A successful startup probe is not a complete launcher, visual 200% DPI inspection or production update health guarantee. The CI runner's actual DPI is reported rather than simulated or claimed to be 200%.

### Real Windows VM investigation — 2026-12-13

The first real acceptance run downloaded Server 2025 evaluation media and successfully mounted both WinRE and a full install.wim index, but DismGetDrivers returned 0x8007000D before driver staging. ARM64 lacked a usable image. The next run uses short private local workspace paths, records separate verbose native all-driver and OEM-only probes against the identical registered mount, and runs system DISM.exe read-only comparison on probe failure. Bounded diagnostics are uploaded, not Windows images or driver payloads. The normal GUI still uses complete native inventory and refuses writes if it cannot establish it; the OEM-only and CLI diagnostics are not fallback authorization. Inventory marshalling is shared between display and scan. This is an investigation, not a confirmed fix. ARM64 now attempts the official Windows 11 IoT Enterprise LTSC 2024 evaluation ISO linked by Microsoft's Evaluation Center, checks the WIM architecture and applies the same copy-only acceptance criteria. Media SHA-256 is recorded, not asserted to match an independently published hash. No Windows installation or boot is performed. See https://www.microsoft.com/en-us/evalcenter/download-windows-11-iot-enterprise-ltsc-eval .

### Real update candidate readiness trial

The internal RunStartupHealthAndConfirm method starts the already authenticated, read-locked candidate in its own protected version directory, without shell or elevation, with a random 256-bit challenge. It bounds process time (120 seconds) and both redirected output streams, requires normal zero exit, no stderr, a single matching READY response, exact runtime architecture and canonical signed version, and a plausible actual DPI. Only then does it recheck the payload tree and confirm the pending journal state. Failure or cancellation rolls back to the previously confirmed version and retains the replay floor. The trial confirmation method is private; callers can inspect the pending payload without changing state, but only the real health trial can confirm activation. Oversized or malformed health streams are observed independently so failure does not wait for another pipe to close. Cancellation rolls back and preserves the replay floor; tests cover payload-only verification and cancelled trials. The journal remains a lower-level state-machine component, not execution authorization. CI signs the published GUI fixture with an ephemeral key, verifies actual launch/confirmation and a wrong-version rollback, and reports actual DPI. The fixture is published with version 1.2.3 for this test only; no release version changes. This is a trial coordinator, not a deployed production launcher: trusted installation-root provisioning, publisher-key distribution, signed feed, and verifying the confirmed slot on each normal launch still remain required. It does not establish visual correctness at 200% DPI or real OEM servicing.

### GUI layout evidence on Windows VMs

The main window and mounted-driver inventory now give paths/search their own full-width rows and use wrapping command groups. Monitor fitting preserves the original logical minimum size for DPI changes. The published GUI layout diagnostic exercises seven real WinForms windows (main, WIM 360, tree comparison, directory browser, Mount Manager, driver inventory, Driver Studio), in their default and compact 900×540 logical viewports subject to actual monitor size and window minimums. Auto-load is suppressed only in the diagnostic for servicing and directory dialogs; synthetic mounted-image context is for layout only, and no control actions are triggered. The diagnostic checks actionable controls' geometry, button preferred sizes and grid viewport, then renders only each window to PNG with actual DPI and dimensions in a text report. CI retains 14 application-window images per architecture; it also checks the source WIM hash. The test is not full workflow interaction, does not certify every label or custom rendering, and only proves layout at the VM's actual measured DPI (normally 96). Physical 192 DPI/200% validation remains required.

### Real Windows VM follow-up — 2026-12-13

Run 49070134647 verified all-driver inventory on real WinRE x64 (364), Server 2025 x64 (695), and Windows 11 IoT LTSC ARM64 (389). Both architectures staged real signed drivers and committed private copies; post-remount INF verification failed at the overly broad source-link policy. This change keeps all source/CAT link rejection intact and gives registered mount Windows\\INF published OEM files a separate reader. It accepts only normal leaves or Microsoft IO_REPARSE_TAG_WIM (0x80000008), inspects the leaf without following it, disallows all reparse ancestors, checks the read handle's final DOS path and rechecks the leaf and ancestors, and hashes bounded INF bytes. Unknown tags remain blocked. Both single-driver and CopyINF staging verify the exact published INF bytes, and acceptance logs the observed tag and digest after read-only remount. The known muxp/mux_mp companion fixture is assembled from byte-identical exports when both are uniquely available; production signatures and graph checks remain mandatory. This is a targeted proposed fix; actual tag and full post-commit acceptance still require the new VM run. The shorter mount path correlation is observed, not proof of the original HRESULT root cause. See Microsoft documentation: https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-fscc/c8e77b37-3909-4fe6-a4ea-2b9d423b1ee4 .

### Automatic short mount directory

Mount Manager accepts an empty mount-folder field. It allocates a unique short `DGMount-<id>` directory at the root of the image's fixed NTFS volume (or the Windows volume when the source is not NTFS), using a protected ACL for the current identity, SYSTEM and Administrators. It validates the source, index and mount conflicts before creating that directory. Read-only is still the default, and manual folder selection is unchanged. The actual directory is shown in the registered mount list; it is retained on failure and after unmount rather than deleted by a name-based cleanup rule. For HRESULT 0x8007000D, the driver-inventory diagnostic now recommends a short mount path and explicit handling of existing changes; it does not claim an established root cause, remount automatically, or accept a partial list. The privileged native smoke test mounts its own test WIM in an automatically selected directory, verifies actual file content and unchanged bytes, unmounts, and removes only that test-owned empty directory. The separate real servicing test is still required.

### Confirmed real-image results and stronger persistence acceptance

Runs 49096539206 and 49096810220 passed real x64 WinRE and Server 2025 integration for CopyINF (muxp.inf/mux_mp.inf), Include/Needs (mlx5.inf), and a standalone mlx4eth63.inf package. Both ARM64 runs passed Include/Needs (mana_bus_vf.inf) and standalone manavf.inf on Windows 11 IoT Enterprise LTSC, including committed/remounted INF SHA-256 and unchanged original; the ARM64 acceptance job remained partial because no genuine signed ARM64 CopyINF fixture was available. All verified published INF leaves used WIM reparse tag 0x80000008. The next acceptance extends the same protected read-only remount to independently locate the unique FileRepository directory matching each reviewed INF/CAT hash and verify all declared source payload bytes against the reviewed CAT-backed snapshot. The check is bounded, rejects links/path escape, and requires exactly one matching package. This is a stricter test of persisted DriverStore content, not a complete hardware installation simulation or an enabled new staging gate. The VM also tests actual Setup boot.wim from the same official evaluation ISO on both architectures. Missing fixtures continue to produce partial status, not a false pass. The public virtio fallback remains unavailable due to the HTTPS origin restriction; no insecure redirect is permitted.

### DriverStore verification before Commit

Acceptance run 49125079490 proved persisted INF/CAT/declared SYS and DLL bytes on three real x64 images (WinRE, Server 2025 install.wim and Setup boot.wim) and two ARM64 images (Windows 11 IoT LTSC install.wim and Setup boot.wim). ARM64 signed CopyINF remains untested due to fixture availability. The new production staging path reuses the tested bounded DriverStore verifier inside the existing DISM lifecycle, without recursive DISM initialization. Each single package and each node of a CopyINF graph must match the reviewed INF, catalog and declared source-member hashes in exactly one FileRepository directory before it is reported Staged. The operation finishes verifying an attempted write even when cancellation is requested, and stops the batch if verification fails; the existing confirmation dialog warns about unverified changes. There is no automatic commit or rollback of a mounted image, and the user must explicitly decide whether to discard or inspect uncertain changes. The real-image acceptance now requires the pre-commit verification marker and independently rechecks persisted bytes after remount. These new production changes require fresh CI and real VM results; they do not prove every possible driver layout or actual device boot.

### Update storage ACL boundary

The update journal now requires a protected, explicit DACL and trusted ownership on its root, and validates state and lock-file ACLs before use. Payload verification checks every directory and file in the extracted release, in addition to the signed ZIP and exact bytes. Version storage and the previous executable are checked before starting a trial. The restricted ACL policy allows only the current identity, SYSTEM and local Administrators, rejects unexpected ACEs (including outsider read-only grants), unknown ownership, null/empty or noncanonical DACLs, and preserves reparse-point rejection. Native tests provision a private test root and inject outsider grants into the root, journal and signed payload; all must be rejected. This is a private single-identity storage boundary, not a machine-wide installer. A trusted installer still needs to establish a trusted parent chain, independently verify the previously confirmed release, and distribute a pinned production signing key. These changes do not enable production updates or elevation from a user-writable folder.

### Persisted release proof and confirmed-slot verification

The first ACL smoke run rejected the deliberately injected outsider ACE on all three architectures, then failed because restoring an unmodified FileSystemSecurity snapshot with SetAccessControl does not write the original DACL. The negative tests now explicitly remove the injected rule, persist that modification and positively revalidate the original private ACL before continuing. The production allow-list is unchanged.

Trial preparation now persists the exact signed manifest, detached signature and bounded publisher-verified archive under a private canonical proofs/architecture/version directory before publishing a pending journal state. It never overwrites an existing proof and keeps incomplete staging directories separate from canonical version lookups. The exact-version authentication entry point is distinct from the strictly-newer update verifier; it requires the signed version to equal the journal's confirmed version and cannot relax BeginTrial's replay floor. IndependentConfirmedRelease.Open recovers an interrupted journal while retaining its high-water mark, then authenticates the selected version from the caller's independently pinned key and holds the journal and verified payload leases. Missing/tampered proof, wrong publisher/version/architecture and altered installed bytes fail closed. New tests exercise successful reauthentication after actual GUI startup, rollback, missing or altered proof and modified confirmed executable. The installer still has to provision the first release's signed proof and protect its parent chain; the actual production launcher and publisher key are not yet deployed. Proof ZIP retention adds disk usage, and cleanup/retention policy remains intentionally unimplemented.

### Authenticated initial installation and rollback baseline

The initial installer primitive creates a new private installation root only after reauthenticating an exact installer-selected version and its signed archive against an independently pinned publisher key. It stages the payload, persists and reopens its proof, and publishes the initial activation journal last. Existing roots are never reset; failed new provisioning is retained for explicit recovery. This primitive does not execute the application. The confirmed-release lease can run its normal challenge-bound startup diagnostic without changing activation history. Trial preparation now requires the same pinned publisher key, independently reauthenticates the candidate metadata and the complete previous confirmed payload, and holds both file leases until the trial ends. A missing previous proof or signature mismatch blocks staging; successful health confirmation cannot bypass either payload check. Native CI publishes actual GUI versions 1.2.2 and 1.2.3 as test fixtures and tests initial authentication/health, a different publisher, an existing root, missing previous proof, locked previous bytes, successful update and rollback. These are installer/launcher primitives, not a deployed installer or production publisher key. The installer remains responsible for the trusted parent and version identity. CI and actual initial installation tests must pass before release.

### Confirmed normal GUI session

After CI 49154008617 passed initial installation and two-version update/rollback on all three architectures, this change adds a separate normal-GUI launch path. The child shows the real MainWindow, reports the challenge-bound readiness response, and keeps running until the user closes it. The confirmed release lease retains its verified payload file handles and exclusive activation journal for the entire child lifetime. Only unready startup has a timeout and cancellation/termination path; cancellation after readiness does not terminate an active GUI or release its locks. The launcher never passes arbitrary arguments or elevates. It suppresses common inherited .NET startup-hook, profiler and diagnostic overrides, without claiming complete environment or parent-directory trust. The smoke test opens a real authenticated GUI after rollback, checks journal and file locks while it is running, cancels the startup token, and closes the window gracefully. Failure cleanup is restricted to the CI-owned child. This is an internal launcher session primitive, not yet a deployed standalone launcher or production signed update channel. The new tests require CI confirmation.

### Standalone launcher (non-release)

CI 49155398719 passed the real authenticated GUI-session primitive on x86, x64 and ARM64. The separate `independent-launcher/IndependentLauncher.vbproj` now builds a .NET 11 WinExe with an asInvoker manifest. It uses the fixed `state` directory beside its own EXE inside an explicitly ACL-protected installation directory. The launcher never accepts a root, executable path, arbitrary application arguments or runtime publisher-key override. The publisher SPKI and exact bootstrap version are embedded at build time (`IndependentPublisherKeyFile` and `IndependentInitialRelease`); an unconfigured build refuses all activation commands. The explicit local commands are `--install <signed-package-folder>`, `--update <signed-package-folder>`, `--status`, `--health`, and `--launch` (also the no-argument default). A local package contains `release.json`, `release.sig` and the signed canonical ZIP. All installation/update commands use the existing signed proof, rollback and health machinery. CI publishes the unconfigured launcher as a non-release artifact and tests a separately compiled fixture with an ephemeral publisher key, two actual GUI versions, wrong publisher, replay, failed health rollback, and a normal window session. The test key is never embedded in a production build. The trusted installer still must provision the parent chain and launcher itself, and the production public key and network feed are not configured. No elevation, machine-wide installation, download or automatic channel activation is implemented by this standalone entry point. Fresh CI must pass before release.

### Pinned HTTPS update transport (non-release)

The standalone launcher build initially failed with BC30980 because the local variable rsa shadowed its case-insensitive VB.NET type name. The separate correction renames that variable without changing key verification. This change adds explicit `--check-online` and `--update-online` commands. A configured launcher embeds `IndependentFeedBase`, a canonical HTTPS directory URL, at build time. Its architecture directory contains release.json, release.sig and the exact signed asset name. HTTP redirects, changed response URI, encoded responses, non-HTTPS/noncanonical bases and oversized metadata or archives are rejected. The publisher key never comes from the feed. Metadata is authenticated before ZIP download, the confirmed version is a no-op, and the recorded high-water mark rejects failed releases before downloading. A private NTFS download directory holds exact-length SHA-256-verified bytes; trial preparation independently reauthenticates them and the prior release. Network failures cannot activate an unsigned package. Incomplete downloads are retained privately; retention and automatic launch-time UX are not yet implemented. The fixture tests exercise controlled HttpMessageHandler responses, not an actual external TLS server. Real network/feed deployment, publishing the production key, and fresh Windows CI are required. Builds without an embedded feed URL reject online commands; no production feed has been activated.

### Offline release packaging

`independent-release/New-SignedIndependentRelease.ps1` prepares the exact signed stable ZIP, release.json and release.sig using an existing RSA 3072–8192-bit signing key in Cert:\CurrentUser\My. No private key is exported. `Export-IndependentPublisherKey.ps1` exports only its SPKI public key for the launcher's build-time resource. The package module verifies a canonical version, native PE machine and EXE/DLL role, published EXE file version, explicit architecture-matched DLLs, source file locks, safe paths and archive limits, then independently rehashes every ZIP entry before signing. The output directory is new, private and published by rename only after verification; no release is uploaded. The caller must supply reviewed redistribution notices in a separate directory; this requirement does not establish licensing rights. CI uses an ephemeral key and test-only notice to create the valid initial/update packages, verifies them through the separate launcher and requires an incorrect executable-version request to fail before package publication. Actual Windows certificate-store signing and legally cleared redistribution still require production provisioning and CI evidence.

### Automatic startup update mode

A release build can opt into automatic signed updates with `IndependentAutoUpdate=true` together with the independently pinned public key and HTTPS feed base. Unconfigured builds default to false. No-argument launch checks, downloads and validates the newer signed release before opening the verified normal GUI; explicit --launch skips network work, and --launch-auto requests the update check explicitly. A compact per-monitor-DPI progress window shows verification, bounded download percentage and activation stages, and Skip/close requests cooperative cancellation without releasing locks mid-transaction. Network, signature, cancellation or trial failures fall back only to the independently reauthenticated confirmed release; if that also fails, launch is blocked. Explicit online commands still report errors. The standalone CI test exercises normal GUI and automatic-launch fallback with no configured feed, while controlled transport tests exercise signed responses and rejection paths. Real configured HTTPS publication and successful online end-to-end activation remain unverified. The feature is not enabled in production until the publisher and feed are provisioned.

### No-argument launcher readiness regression

Run 49247092332 confirmed real signed HTTPS update, default TLS rejection of unknown CA, redirect rejection, corrupt ZIP rejection, rollback and replay protection independently on x86, x64 and ARM64. The final no-argument automatic GUI assertion timed out on all three because the observing test required SESSION while Program.vb explicitly suppressed it for args.Length=0. This correction reports SESSION to redirected stdout for normal no-argument starts as well, and keeps a ready GUI running if an optional observer disconnects. The regular standalone test now covers the default no-argument launch in addition to explicit launch and fallback. HTTPS failure diagnostics report the observed request sequence, activation journal and direct child identity before terminating the disposable test process. This identifies a deterministic observation mismatch; whether the full automatic TLS activation and CA-removal regression pass must still be confirmed in the next actual CI run.

### Per-identity installer and atomic directory provisioning

CI 49347842625 independently confirmed no-argument automatic HTTPS activation, actual updated GUI startup and removal of the ephemeral TLS trust root on x86, x64 and ARM64. The next setup change adds `--setup <signed-package-folder>` to an independently obtained trusted Launcher distribution. It uses the OS LocalApplicationData known folder and a fixed architecture-specific name (DISM GUI Independent-x86/x64/arm64), refuses existing installations, validates the entire signed initial archive before creating the destination, copies only its running native launcher EXE and verifies the copied SHA-256. Parent-chain ACL checks reject reparse points, untrusted owners and effective outsider grants capable of deleting/replacing or altering ancestor metadata/security. Existing parent read/traverse and create-child permissions are not equivalent to permission to replace an existing child. Private directory creation now passes the security descriptor atomically to CreateDirectoryW and fails if another caller wins the name; archive staging shares that implementation. Initial Bootstrap runs actual startup health before writing the first confirmed journal (the low-level structural-only smoke fixture is explicitly marked). Existing install history remains untouched; failed new installation roots are preserved for explicit recovery. CI covers competing creation, unsafe ancestor grants, wrong initial assembly identity, fixed per-user setup, wrong publisher, repeated setup and upgrade of the installed EXE. The per-user installer uses asInvoker and does not auto-elevate, create a machine-wide trust boundary, register shortcuts, or authorize running user-writable files as another privileged identity. The initial launcher itself must be authenticated by the distribution channel; it cannot establish its own trust. Production key, legal redistribution, high-DPI and ARM64 CopyINF remain release gates. New setup/ACL changes await Windows CI.

### Expanded real CopyINF fixture discovery

The previous ARM64 real servicing run passed Include/Needs and single-package staging with before/after-commit DriverStore verification but did not contain a signed CopyINF pair. CI 49380212530 separately passed the protected setup and real automatic HTTPS update on all architectures. The real servicing fixture now records redirect-rejection details, keeps HTTPS mandatory, and can normalize a same-origin Fedora versioned ISO redirect to HTTPS without issuing any plaintext request. The documented upstream archive 0.1.285-1 is a direct HTTPS fallback, not necessarily the latest stable ISO. Each downloaded media hash is recorded and individual driver catalogs still must pass production trust and dependency audits. Additional bounded discovery examines literal CopyINF companion names from exported and public driver packages, reconstructs only unambiguous local companion graphs using byte-identical file copies, and records missing/ambiguous/special-syntax references. It does not change an INF, re-sign a catalog, install drivers into the runner host or claim that candidate discovery alone proves real servicing. The existing known mux pair and per-image native servicing tests remain. ARM64 CopyINF is still unconfirmed until the actual signed graph passes both native staging and persisted DriverStore verification.

### Measured high-DPI layout gate

Window fitting now retains the original explicit 96-DPI minimum for each attached form instead of capturing a possibly already scaled/clamped MinimumSize. The shared pure geometry regression covers 96/120/144/192/240/288 DPI, a 4K work area, small negative-origin monitor, moving back to a larger or lower-DPI monitor and repeated fitting without drift. These synthetic geometry cases do NOT establish actual high-DPI rendering. The published GUI layout diagnostic independently compares DeviceDpi against native GetDpiForWindow on every snapshot. Run `pwsh -File tests/independent-native/Run-LayoutAcceptance.ps1 -GuiExe <published-exe> -FixtureWim <two-index-WIM> -ReportDirectory <new-folder> -RequiredDpi 192` on a Windows desktop configured to 200% scale. The gate requires all fourteen real-window renders and their measured 192 DPI, checks actionable control bounds and the fixture hash, and fails closed on mismatched scale. Hosted smoke runs also test rejection of an intentionally wrong DPI. No registry override, fake DPI message, or global monitor setting is used. Actual 192-DPI acceptance remains open until a runner with that measured scale executes it.

### Bounded temporary download cache (CI pending)

Temporary downloads are leased exclusively through activation and rollback. Completed and failed leases remove only the expected private archive and its empty directory; abandoned lease-GUID folders are recovered under the exclusive lock, with ACL and layout checks and no recursive deletion. Legacy download-GUID folders are preserved because older launchers do not participate in the lock. Admission caps legacy entries at eight and legacy bytes plus the new archive at 2 GiB, rejecting unknown content. This does not prune signed proof or version slots. Existing release and replay state are unchanged. VM 49396636008 passed real CopyINF on x64 and confirmed real ARM64 Include/Needs and single-package persistence, but ARM64 CopyINF remains unavailable; measured 192 DPI and production signing/redistribution remain open.

### Bounded retained release storage and previous-confirmed identity

CI 49408027951 passed temporary download cleanup and full native/HTTPS regression on x86, x64 and ARM64. Activation journal schema 2 now records the actual previous successfully confirmed version, updates it only when a new candidate passes health, and preserves it through failed or interrupted trials. Schema 1 remains readable without guessing its unknown previous version; the next durable transition uses schema 2. Older pre-schema-2 launchers must not be used against migrated state. A new non-destructive capacity gate under the activation lock counts retained version and proof directories, including abandoned staging folders, checks protected ACLs/no reparse points and per-slot size/entry limits, allows at most eight slots per tree including the prospective new slot, and reserves space for worst-case expanded payload, signed ZIP and filesystem overhead. A refusal occurs before any new staging and does not advance replay history or delete data. This is intentionally an admission guard, not automatic old-release pruning: a separate authenticated retirement mechanism is still needed before long-running production deployments reach the cap. Tests cover v1 migration, invalid previous identity, failed-trial preservation, capacity refusal and real health-confirmed previous identity. Actual CopyINF ARM64 remains missing from the 12 upstream VirtIO folders and the hosted DriverStore; x64 servicing and ARM64 Include/Needs and single-package staging persisted successfully. New state/storage code requires fresh CI.

### Authenticated obsolete release retirement (pending CI)

CI 49465332256, 49465332262 and 49465332443 passed build, native and upstream wimlib materials jobs on x86, x64 and ARM64. Under the exclusive activation lock, before staging another update, retention now verifies the actual previous confirmed release and only considers canonical version/proof pairs strictly older than that recorded identity. Each retired pair must pass the existing pinned-publisher signature, signed archive digest, exact payload tree/hash/PE and ACL/reparse checks. Deletion names come only from the authenticated archive, with exclusive-reader preflight and no recursive removal. Current and previous confirmed slots, newer failed trials, incomplete or unknown pairs and damaged data are preserved. The signed proof is removed last; an interrupted partial retirement is preserved on restart, never guessed or resumed from incomplete authentication, and still counts toward the existing capacity gate. This deliberately favors preservation over automatic recovery of every byte; repeated interruptions or unknown data can require manual review. Schema-1 histories without a known previous identity do not prune. Regression coverage uses signed structural fixtures, including a tampered previous proof; no simulated state transition is claimed as real GUI health. Fresh Windows CI is required. The production key, redistribution approval, measured 192 DPI and ARM64 CopyINF remain open.

### Windows certificate-store signing trial

The launcher acceptance now creates a uniquely named, non-exportable RSA-3072 CNG key in the disposable test identity's personal certificate store. Both valid packages are produced using the existing certificate-thumbprint signing script; the pinned test launcher's public key is exported through the production public-key script. The test verifies manifest signatures, publisher fingerprints, authentication, actual update and rollback checks, then removes the exact fixture certificate and key. No trust root, production signing credential or release asset is installed or published. An actual successful test run is required before reporting that the certificate-store path passes.

### High-DPI viewport regression

The real 168-DPI run [49763127162](https://github.com/sgennadi/DISM-GUI/actions/runs/49763127162) exposed 17 clipped actionable controls across the seven windows. The artifacts showed the right-hand Driver Studio controls outside the compact viewport. Single-column TableLayoutPanels now explicitly allocate 100% of the available width instead of using the default automatically sized column. The layout diagnostic additionally checks that the layout containers fit their own parents. Real 96- and 168-DPI regression results are required to confirm the fix.

### Measured 200% hosted display acceptance

The verified 175% run [49764430453](https://github.com/sgennadi/DISM-GUI/actions/runs/49764430453) passed all fourteen renders at 168 DPI on x86, x64 and ARM64, with zero clipped controls or layout containers. Its hosted virtual display also offered 1600x1200. The subsequent run [49784602906](https://github.com/sgennadi/DISM-GUI/actions/runs/49784602906), commit 107d8b969355b555302dbd381de62d77848d953b, selected Windows standard 1600x1200 mode and 200% through the interactive Settings UI. All three architectures passed fourteen real renders with independently measured native 192 DPI, zero clipped controls or containers, and unchanged source fixture. All 42 required screenshots and their SHA-256 digests were inspected against their reports. This is actual 200% scale on a hosted display, not physical 4K hardware acceptance. The exact subsequent candidate must retain these results.


### Mandatory measured 192-DPI evidence gate

Exact commit ff0638ebef949854639e1e3ecbcdfa7808c31ec5 passed all fifteen CI jobs, including the complete signed three-architecture bundle, native 192-DPI screenshots on all three architectures, and real x64 (FullWindows, WinRE, SetupWinPE) and ARM64 (FullWindows, SetupWinPE) driver servicing with CopyINF, Include/Needs and unchanged original images. The native workflow now additionally requires an exact-commit measured 192-DPI report and re-verifies the native monitor inventory, all fourteen passing window rows, PNG dimensions and SHA-256, plus GUI and WIM identity against the baseline. Missing 192-DPI evidence fails CI rather than allowing a fallback DPI to count as acceptance. Negative tests reject a missing report, another commit and a modified PNG. The release-readiness inventory requires that named verification step to pass on every architecture. The offline verifier accepts a downloaded, verified artifact directory and expected commit; provenance and the archive digest must still be verified independently. No claim of physical 4K hardware acceptance, production signing or legal clearance is made.


### Independent Windows Authenticode candidate preparation

The previous candidate fa9b9ab249c5a9ecf8dcc7ac4870369191b9b6db passed all fifteen CI jobs. This next change adds a separate optional Windows code-signing identity and timestamped SignTool path to the complete bundle builder. The newly published native GUI and launcher are signed before packaging/hashing. The bundle verifier can require an independently pinned code-signing certificate and timestamp, re-checking the exact executables even inside the signed archive. Internal untimestamped candidates are explicitly distinguished from timestamped candidates. CI uses a disposable local test CA, distinct code-signing and manifest keys, verifies all six embedded signatures and four manifest signatures, rejects an unexpected code signer or absent timestamp, and exercises the signed x64 installation. Test keys and trust root are removed. The actual production certificate, timestamp service, HTTPS feed, final legal clearance and physical 4K hardware remain external; no release is authorized.


### RFC 3161 timestamped bundle acceptance

Commit 9dc93508d2e9fcf81a7fbac49cb1a71b29441437 passed all fifteen CI jobs, including the real signing of six executables with the disposable Windows code-signing certificate. The next test preserves that untimestamped negative fixture and additionally prepares a separate fully timestamped bundle. A private, ephemeral RFC 3161 authority and TLS server listen solely on loopback HTTPS; OpenSSL creates the actual DER timestamp responses over the signed message imprint and Windows SignTool must independently verify them. All six executable timestamps must identify the exact fixture TSA certificate, and the strict verifier and actual signed x64 installation must pass. The SDK SignTool rejected HTTPS /tr on the hosted VM, so the candidate now uses the platform RFC 3161 CMS API and HTTPS transport with a nonce, a bounded response and no redirects. Only the fresh terminal PE certificate table may be updated; SignTool and Windows Authenticode independently verify the resulting executable and exact timestamp signer. No public service is assumed to accept HTTPS or contacted by this test. Private fixture keys and trust root are removed. SignTool operations have a bounded timeout; there is no silent fallback to HTTP or untimestamped signing. Production certificate, production TSA, external feed and redistribution approval remain separate.

Commit 8a6937604fb3e6dad340390e568c1afaccb0c4a6 passed all fifteen CI jobs, including six actual HTTPS RFC 3161 countersignatures independently verified by Windows SignTool and the signed x64 installation. The next smoke adds a trusted positive control, replay using the same primary signature but a fresh nonce, a corrupted TSA signature, an HTTP address, an untrusted TLS root, a redirect and an oversized reply. Each negative case must leave the original Authenticode-signed EXE byte-identical and untimestamped. The fixture records the exact endpoint sequence to ensure redirects were not followed. No public timestamp service or production key is used.

### Exact signed bundle evidence gate

The bundle CI review now records SHA-256 of the exact six timestamped executables and all three archives, the distinct test code-signing and TSA fingerprints, the manifest SPKI fingerprint, and the acceptance and cleanup flags. A separate read-only evidence verifier requires the selected commit, exact counts, typed successful flags, expected architectures and canonical hashes and refuses duplicate JSON properties. A dedicated mandatory CI step checks missing evidence, a foreign commit, a failed or string-valued flag, an invalid hash and duplicate architectures/properties. The readiness inventory requires this step in addition to all native DPI and servicing gates. The report does not authenticate itself: verify its artifact provenance and ZIP SHA-256 against the selected GitHub run. No production release authorization is inferred.

### Standalone WIM index export (Windows CI pending)

WIM 360 now offers **Export left index...**. Select an index in the left
selector (or swap indexes), choose a nonexistent local NTFS .wim file, and
confirm. Export uses the public wimlib DLL create/export/write APIs with
standard LZX compression and a new integrity table; no runtime CLI, no
source changes, and no append or overwrite. WIM, solid ESD and validated first
SWM parts are accepted. If the selected source index is marked bootable, the
new index 1 retains that flag. The source is held read-only without write or
delete sharing for the operation. A protected sibling staging directory
holds the temporary result; only a successfully reopened single-index WIM
with matching selected metadata, boot-index state and verified resources is
renamed to the new filename. Cancellation before publication leaves no
destination. These checks are not proof of bootability or authenticity;
only trusted sources and destination directories should be used. The first
smoke exercises real WIM, ESD and SWM export, representative stream hashes,
boot flag, cancellation before and after native write, no overwrite, staging
cleanup and unchanged original archive-part SHA-256 on all three Windows
architectures. A physical 4K display and production-sized exports have not
been benchmarked. Native API reference:
https://wimlib.net/apidoc/group__G__modifying__wims.html
https://wimlib.net/apidoc/group__G__writing__and__overwriting__wims.html


### Multiple-index export (Windows CI passed)

Commit 3bc1694256624a628bbd578d7f0b32b5e62a1322 passed all fifteen
CI jobs, including actual WIM, split SWM and solid ESD export on x86,
x64 and ARM64, source preservation and real measured 192 DPI.
The existing single-index API remains a wrapper over the new
multiple-index export. WIM 360 uses one **Export indexes...** action:
the left index is preselected; check any subset, or Select all/Clear.
The UI produces source order; the backend validates a snapshot of
unique positive indexes, accepts an explicit order, exports all
selected resources into a single new WIM and remaps the boot index.
Unselected boot indexes remain unmarked. Per-index metadata, resource
integrity and output count are verified before the same protected
non-overwriting publication. There is no editing, recompression in place,
or automatic name change. If a source contains duplicate names that
the native export refuses, the operation fails without publication.
Real fixture tests verify reordered indexes, invalid choices, root paths,
different/shared stream hashes and original archive parts for all
three formats. The new picker is part of the mandatory 192-DPI gate,
increasing current acceptance to sixteen screenshots per architecture.

Acceptance for exact implementation commit `8a2c3345a1f1d70c17c0df732324874207ddd8a5` was checked on 2026-12-20: all 15 jobs across five push workflows completed successfully. [Native WIM tests](https://github.com/sgennadi/DISM-GUI/actions/runs/50127143530) passed the exact 192-DPI evidence gate on x86, x64 and ARM64; [build and signed-bundle tests](https://github.com/sgennadi/DISM-GUI/actions/runs/50127143613) passed the exact signed-bundle evidence gate; [actual offline servicing](https://github.com/sgennadi/DISM-GUI/actions/runs/50127143636) passed on x64 and ARM64; [isolated source review](https://github.com/sgennadi/DISM-GUI/actions/runs/50127143575) and [wimlib materials](https://github.com/sgennadi/DISM-GUI/actions/runs/50127143658) passed on all three architectures. This records GitHub job/step results, not a new local rerun or independent artifact inspection. Production signing credentials, external HTTPS feed, release-material legal review and physical 4K acceptance remain separate gates; no Stable publication is authorized by these test results.


### Cross-project reuse and direct file edit (candidate; CI pending)

Before implementing a new engine or workflow, check the existing related
sgennadi repositories for a suitable owned implementation, tests and
known failure modes. Prefer reusable verified components over duplicated
code, preserve upstream attribution and check licensing and architecture
compatibility. Do not assume that a feature in another repository has
passed all acceptance gates in this application.

This direct-file-edit backend adapts the ISO-WCX BSD-licensed
[src/wim_edit.cpp](https://github.com/sgennadi/ISO-WCX/blob/main/src/wim_edit.cpp)
protected-copy / ordinary-entry / native DLL approach, with the lessons
from [source identity](https://github.com/sgennadi/ISO-WCX/commit/6201b62517a7142dcf3c740889b798e479e37033)
and [WIM integration](https://github.com/sgennadi/ISO-WCX/blob/main/docs/wim-integration.md).
The VB.NET candidate uses a read-locked original, private sibling copy,
free-space preflight, exact long/DOS alias checks, regular-file-only
add/replace/delete, wimlib native edit and overwrite on the copy only,
original archive identity/boot-index verification, SHA-256 readback of
changed data and full native resource verification before non-overwriting
publication. No DISM mount, WIMGAPI Apply/Capture or runtime CLI is used.
ESD/SWM and nonstandard WIM editing, multiple commands in a single
transaction, hard links, named streams, short-name targets, directory
editing and in-place replacement are not enabled in this first candidate.
Native regression for exact commit `1d2ca75a5e59c94fee33e61e3a80a5133f78e729`
was verified on 2026-12-20: [native smoke run 50674490051](https://github.com/sgennadi/DISM-GUI/actions/runs/50674490051)
passed x86, x64 and ARM64 add, replace, delete, cancellation before publication,
source SHA-256 preservation, alias and existing-output rejection, and measured
192-DPI layout on the pre-integration browser. All 15 jobs in the five push
workflows passed. Strict ACL capture uses a scoped impersonation token and
does not fall back to an ACL-dropping mode.

### WIM 360 copy-only file editing (GUI candidate; CI pending)

In WIM 360 choose **Browse left** or **Browse right**. In the directory
browser use **Add file...** (the local filename is added to the open folder),
**Replace selected...** (the selected image path is retained), or
**Delete selected...**. Review the source, index, exact image path,
input and destination in the confirmation (Cancel is the default).
Choose a new absolute local NTFS `.wim`; existing output and source
overwrite are refused. Add/replace require the existing administrator imaging
privileges for strict ACL capture. One operation creates one new WIM with all
indexes preserved; reopen the result for the next operation. The browser
continues to show the original, retaining its read-only source lock.
Unsupported formats, remote UNC source paths, partial listings and
nonordinary targets are not offered for editing; the native engine still
enforces exact aliases, special file restrictions and the standalone WIM
header. Navigation, hashing and other edits are blocked while the task runs.
Cancel or close requests cancellation and waits for native cleanup; cancellation
before atomic publication leaves no result, whereas a publication already
completed is reported as success. The existing native tests now keep a
live browser worker open during all three operations. The measured layout
diagnostic loads real fixture rows, checks selection-dependent command
states and requires the new controls in both default and compact 192-DPI
screenshots. It does not click confirmation dialogs or perform GUI writes.

Independent DISM/WIMGAPI readback of edited images, realistic large media
performance, full interactive GUI acceptance, new exact-commit Windows CI
and production signing/licensing gates remain outstanding.


### WIM 360 interactive acceptance and Microsoft cross-reader (candidate)

Exact commit `966b6b3eb9c339269b8edfe658e536cb4c220095` passed all 15 jobs
in the five push workflows, checked on 2026-12-21:
[native WIM smoke / measured 192 DPI](https://github.com/sgennadi/DISM-GUI/actions/runs/50682648858),
[isolated compilation](https://github.com/sgennadi/DISM-GUI/actions/runs/50682648867),
[release materials](https://github.com/sgennadi/DISM-GUI/actions/runs/50682648802),
[build and disposable signed bundle](https://github.com/sgennadi/DISM-GUI/actions/runs/50682648767)
and [real Windows servicing](https://github.com/sgennadi/DISM-GUI/actions/runs/50682648799).
The native job logs confirm add/replace/delete with the original read-only
browser worker live, cancellation before publication, unchanged input SHA-256,
clean staging, and eleven directory browser controls at measured 192 DPI
on x86, x64 and ARM64. The servicing logs confirm CopyINF, Include/Needs and
standalone signed driver cases after commit/remount on real x64 and ARM64
Windows. These are non-release results.

The next mandatory native smoke drives the **published** application through
the ordinary WIM 360 windows and file/confirmation dialogs at measured
192 DPI on disposable hosted Windows only. There is no test editing mode
or confirmation override. It checks Cancel as the default confirmation,
cancel-before-write, actual add/replace/delete to three fresh WIMs, and the
active Cancel edit button with a large test payload. After each successful
edit, the system WIMGAPI opens the output read-only and applies both indexes
with verification into new test directories. It compares the entire file and
directory trees and each file's SHA-256 against the generated capture trees
plus the exact requested change; the unchanged second index and absence of
the deleted file are checked independently of wimlib. The readback adapts
ISO-WCX's WIMCreateFile/LoadImage/ApplyImage read-only path and verified
apply flags, with temporary imaging privileges confined to the isolated
test process. No production ACL checks or signing/licensing policies are
changed. The exact-commit layout evidence gate additionally requires the
interactive result and the three distinct Microsoft reader output digests.
This is a proposed acceptance test, not evidence of a successful run until
the new exact-commit CI completes. It is not a large real-image throughput
benchmark, physical 4K acceptance, or production release authorization.
