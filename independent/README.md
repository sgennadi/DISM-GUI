# Independent DISM GUI — work in progress

This project is a newly authored .NET 11 Windows Forms application. It does not download, patch, compile or link the mikecel79/DISMGUI source tree.

Current implemented functionality: choose a local image and run a read-only DISM /Get-WimInfo command, and inspect mounted WIM images with /Get-MountedWimInfo. The UI is DPI-aware. All other DISM GUI features remain to be independently implemented or provenance-reviewed before reuse.

The legacy project and its upstream-fetching scripts remain elsewhere in the repository for comparison only. They are NOT part of this independent project's build. Do not redistribute a repository-wide source archive as independently licensed until the legacy material is removed or rights are established.

No stable release is authorized by this scaffold.

## Native image metadata (preview)

The explicit wimlib mode reads image names, descriptions, architecture, edition, build, default language and file/directory counts and sizes where present. It does not mount or modify the image. Missing XML properties are marked as not recorded. Auto retains the existing DISM inventory and falls back to DISM if native loading or metadata reading fails.

The native DLL is not packaged by CI. Install only a trusted architecture-matched libwim-15.dll beside the executable under native/x86, native/x64 or native/arm64. Runtime validation with actual WIM/ESD files and DLL distribution/license review are still required. Split WIM support is not implemented by this change.

## WIM 360 metadata comparison

Open a WIM/ESD and select WIM 360 to read a single native metadata inventory. Compare any two indexes in the same image, swap direction, filter by matching/differing/missing properties or search values. Missing values are not evidence of equality. The view compares XML metadata only, not actual files, packages, drivers or hashes. Requires the matching external wimlib DLL; no image mount or write is performed.

## Native file browser (preview)

Use Browse left or Browse right in WIM 360 to list a selected index's directory contents directly through the public wimlib directory iterator. Double-click regular directories, use Up or Refresh, and filter by name. Lists are capped at 10,000 entries per folder and explicitly marked partial; reparse points are not followed. No extraction, mount, filesystem writes, data hashes or file contents comparison are performed. Native Windows ABI and real-image tests remain required.

## File tree comparison (preview)

Select two indexes in WIM 360 and choose Compare files. Compare root entries or recursively inspect both index trees in a single native image session. The view identifies left/right-only paths and attribute/type differences. Matching paths are explicitly unverified; file sizes, streams and hashes are not yet compared. The scan is cancellable and the table is virtualized. Limits: 10,000 root entries or 150,000 recursive entries per index; missing entries on a truncated side are unknown, not confirmed differences. CSV export includes scope, truncation and displayed row statuses and requires a new CSV file. Real native runtime tests remain outstanding.

## Fresh per-file SHA-256 (preview)

In the WIM 360 directory browser select a regular file and use SHA-256 selected. The architecture-matched wimlib-imagex.exe must be installed beside the trusted wimlib DLL. The operation streams only the default data stream through stdout using literal, case-sensitive paths; it checks actual length and SHA-1 against the recorded metadata before returning SHA-256. It does not mount or extract files to disk. Encrypted files, reparse points and missing metadata are rejected; named streams and ACLs are not hashed. The executable is not bundled in release artifacts. The native smoke fixture now checks fresh hashes against known bytes.
