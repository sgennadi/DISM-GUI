# Independent DISM GUI — work in progress

This project is a newly authored .NET 11 Windows Forms application. It does not download, patch, compile or link the mikecel79/DISMGUI source tree.

Current implemented functionality: choose a local image and run a read-only DISM /Get-WimInfo command, and inspect mounted WIM images with /Get-MountedWimInfo. The UI is DPI-aware. All other DISM GUI features remain to be independently implemented or provenance-reviewed before reuse.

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

The file browser uses one isolated directory worker with one open read-only WIM handle per window. Navigation and refresh request individual folders without repeatedly loading the archive. The worker retains a read lock; close the browser before editing the source. Missing or invalid folders report an error without ending the session. Cancelled or malformed responses terminate the worker; the next navigation starts a new session. Closing during an active operation cancels it and releases the worker before the window closes. Native smoke tests cover navigation, missing paths, worker reuse and lock release. Production-image performance has not yet been benchmarked.

## Split WIM (SWM) inspection

Select the first part (for example `install.swm`). The engine opens the numbered sibling parts (`install2.swm`, `install3.swm`, etc.) in the same directory, verifies their archive GUID, header version, part number and total part count, and holds all parts open without write or delete sharing during each native operation. The limit is 256 parts. Missing, mismatched or non-first parts are rejected. No filename globbing is used.

Auto and wimlib support index metadata, persistent directory browsing, tree comparison, default-stream SHA-256 (including batches), native resource verification and individual physical-part SHA-256 fingerprints. Explicit DISM mode is not used for SWM. SWM is read-only; splitting, joining, editing, mounting and deployment are not implemented in this independent branch. Nonstandard part filenames and delta-WIM resource sets are not supported. The multipart smoke fixture exercises these functions and negative cases on x86, x64 and ARM64; the new multipart run must pass before considering release.

## Microsoft DISM API inventory (preview)

For WIM/ESD inspection, Auto reads wimlib XML metadata and attempts complementary inventory using the system DismApi.dll. DISM.exe is a read-only fallback if the API query fails; an explicit DISM API selection never silently falls back. Explicit wimlib selection reads native XML only. Mounted images uses the Microsoft API by default because wimlib does not own the Windows mount registry. SWM stays on the validated wimlib path.

The application runs DismInitialize, DismGetImageInfo or DismGetMountedImageInfo, DismDelete, and DismShutdown in an isolated instance of its own published executable. The API DLL is loaded from the Windows system directory, not distributed by this application. Requests time out after 120 seconds; this timeout applies to read-only inventory, not servicing. Host API availability, architecture and privileges can affect results. The direct API smoke test bypasses the CLI fallback and checks two WIM indexes, mounted-image inventory, missing-file HRESULT diagnostics, repeated queries, and unchanged archive bytes. No mount, commit, remount, unmount or servicing operations have been added by this change.

## Driver Studio: selected driver staging (preview)

Driver Studio scans trusted external driver folders using DismGetDriverInfo and compares candidates with installed packages in the selected mounted image. The default selection excludes ambiguous INF families, unsigned packages and boot-critical packages. The selection is limited to 100 packages and is reviewed before writing. Read/write, healthy x64 and ARM64 target mounts are required; x86 staging is disabled because the DISM ForceUnsigned setting does not provide equivalent signature enforcement there. Before writes, the current image identity, architecture, INF SHA-256, package metadata and installed versions are revalidated. DismAddDriver is invoked with ForceUnsigned=False, and a uniquely new published INF must be confirmed in the mounted inventory. This is staging, not proof of device compatibility or binary equivalence. Eligible x64/ARM64 candidates are automatically audited against the explicit CAT; every present file must be trusted and its SHA-256 stored in the scan snapshot. Single-INF/CAT directories still require every present file to pass. Mixed OEM directories (multiple INF or CAT) use a private ACL-restricted temporary projection: the selected INF/CAT and only members authenticated by that exact CAT are copied from locked handles, with original relative paths. Every copied member is re-audited and must match the reviewed subset before DISM receives the isolated INF path. Other catalogs cannot authorize payloads for the selected INF. The source is not modified, and temporary files are removed after use. Before selection and again before writes, a read-only Windows SetupAPI parser audits declared SourceDisksFiles against SourceDisksNames for the target architecture and the selected CAT member snapshot. Decorated mappings override generic entries; unsafe relative paths, missing disk entries and missing or untrusted source files block staging. CopyFiles, Include, Needs and CopyINF are reported as advisory (not fully resolved across decorated install sections or target system INFs). This is a conservative source-file preflight, not a complete dependency resolver or installation simulation; valid packages with inactive missing entries, CAB-only content or unusual mappings may require review. Before the first write, and again for each package, all fingerprints and file names are rechecked against the snapshot. Read-only file handles remain open through DismAddDriver and the post-write inventory check, and changes to the file set are checked before and after the call. These checks prevent ordinary writes/replacements of locked files and detect file-set changes; they do not prove INF dependency completeness or eliminate all directory races. The source repository must remain trusted and unchanged. No old package is automatically removed and no commit is performed. Stop takes effect between packages; earlier staged modifications remain. A blocked or uncertain write stops the batch and requires review. Tests exercise selection and metadata policies; actual external-driver integration in a complete offline Windows image remains a release gate.
