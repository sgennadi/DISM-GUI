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

1. Integrate the verified source archive and notices into the signed distribution (or a matching, durable source distribution alongside it), including any applicable runtime dependency sources, notices and build instructions. The current signed packager does not yet accept the source tarball.
2. Review independent application code provenance, application license and distribution terms; nothing here grants permission to redistribute unrelated legacy code.
3. Address LGPL library replacement rights. The GUI directly loads a DLL relative to its own executable, and ABI-compatible replacement in a separately obtained portable copy is technically possible. The authenticated installed slot must continue to reject modified bytes. Provide and test a separate explicit portable/custom-library distribution workflow with documented ABI constraints, no updater bypass or privilege elevation, and review that it satisfies the applicable license, including terms permitting modification and reverse engineering for debugging such modifications.
4. Do not claim redistribution is legally cleared based solely on archive hash verification. Do not ship wimlib-imagex.exe as an application runtime dependency. Do not publish Stable until production publisher trust, source delivery and remaining real Windows acceptance are resolved.

Official ARM64 upstream binaries are marked experimental; preserve that qualification in distribution documentation.
