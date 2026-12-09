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
