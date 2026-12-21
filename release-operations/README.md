# DISM GUI Independent 5.0.0 — release preparation (manifest-only signing)

This branch does not change the application or the tested candidate. The exact candidate for the first Stable release is `040551bd6a4b320bc8b1b7fc82d70a87effd2e75`. All 15 exact-commit CI jobs passed, including measured 192 DPI, real Windows servicing and interactive WIM editing. [Build and signed-bundle CI](https://github.com/sgennadi/DISM-GUI/actions/runs/50707786477); [native acceptance](https://github.com/sgennadi/DISM-GUI/actions/runs/50707786462).

## 1. Permanent manifest publisher

No trusted Authenticode certificate is available. Do not use an ephemeral CI signer, self-sign an EXE and claim trusted Authenticode, import an arbitrary root into customer systems, or weaken launcher verification. The separately pinned RSA-PSS manifest publisher provides authenticated updates *after* the initial launcher is obtained through a separately authenticated channel. Unsigned EXEs can show Windows reputation warnings. This is an explicit manifest-only release option; the previous production Authenticode and physical 4K gates remain unfulfilled and must be recorded as limitations if the owner authorizes this path.

Use a protected, persistent Windows signing workstation under a dedicated user identity, PowerShell 7 and fixed local NTFS storage. Keep the identity and hardware protected; the software CNG key is non-exportable. Loss of the host/key would prevent issuing updates trusted by existing launchers. Establish an organizational key-recovery/rotation plan before the first public release. The current launcher does not automatically rotate its pinned key. Do not generate the permanent key on a disposable runner or send any private key/password through chat, GitHub or an artifact.

From this preparation branch, run once under that signing identity:

```powershell
pwsh -NoProfile -File .\release-operations\Initialize-IndependentManifestPublisher.ps1 -Create -DedicatedSigningHost -PublicDirectory C:\ReleaseSigning\DISMGUI-Publisher
```

The parent directory above must already exist and the output directory must not exist. Record the certificate thumbprint and the SHA-256 fingerprint of publisher.spki separately from the release feed. Keep the public reference certificate from that directory. The script signs and verifies a challenge, exports only public certificate/SPKI and does not install a trust root.

For subsequent releases, use the original signing identity and existing certificate. Do not create a new key:

```powershell
pwsh -NoProfile -File .\release-operations\Initialize-IndependentManifestPublisher.ps1 -CertificateThumbprint YOUR_EXISTING_THUMBPRINT -PublicDirectory C:\ReleaseSigning\Publisher-Recheck
```

## 2. Build the exact tested candidate

From a separate trusted local clone, checkout the exact candidate (not this preparation branch). This preserves the prior exact-commit CI results. Confirm independent/source and dependency distribution rights and supply reviewed application/dependency notices in a separate directory; the existing wimlib materials script includes pinned verified upstream DLL, source and notices. Do not bundle the legacy app's repository-wide source.

The following is a template; replace the absolute paths and the proposed feed base with an actual direct, canonical HTTPS directory that the owner controls. The launcher deliberately rejects redirects; direct GitHub release asset URLs are not interchangeable with this feed.

```powershell
git checkout --detach 040551bd6a4b320bc8b1b7fc82d70a87effd2e75
./independent-release/Get-IndependentReleaseReadiness.ps1 -Commit 040551bd6a4b320bc8b1b7fc82d70a87effd2e75 -RequireAutomatedTests
./independent-release/New-IndependentReleaseBundle.ps1 -Repository C:\Source\DISM-GUI -Commit 040551bd6a4b320bc8b1b7fc82d70a87effd2e75 -Version 5.0.0 -FeedBase 'https://YOUR_ACTUAL_HOST/independent/stable/' -CertificateThumbprint YOUR_EXISTING_THUMBPRINT -ApplicationNoticesDirectory C:\ReleaseSigning\ApprovedNotices -OutputDirectory C:\ReleaseSigning\DISMGUI-5.0.0
./independent-release/Confirm-IndependentReleaseBundle.ps1 -BundleDirectory C:\ReleaseSigning\DISMGUI-5.0.0 -TrustedPublisherCertificate C:\ReleaseSigning\DISMGUI-Publisher\publisher.cer
```

The builder embeds the pinned public SPKI, feed URL, initial version and `IndependentAutoUpdate=true` in the launcher for x86, x64 and ARM64. Omitting the optional Authenticode arguments is intentional, and must not be confused with signed EXEs. The bundle verifier reauthenticates the signed bundle against the independent public certificate. It does not grant publication permission.

## 3. Publish only after explicit acceptance

- Verify exact release version, source commit, publisher fingerprint and all three architecture bundles from the independent reference certificate. Do not use disposable publisher packages as release assets.
- Provision the real HTTPS feed with no redirects or content transformation; each architecture directory contains the signed ZIP, release.json and release.sig. Upload archives before switching metadata, using a staged, coordinated publish where possible, and retain the previous version. Do not publish a manifest before its referenced archive is available.
- Independently verify actual HTTPS responses and every downloaded byte against the signed bundle. Authenticate initial launcher distribution separately (e.g. verified official distribution with separately distributed SHA-256 fingerprints) and test initial setup and end-to-end automatic activation/rollback on a disposable Windows machine. A first public release requires a separately signed newer test release on a non-production feed to exercise the full protocol with the persistent publication configuration; never put a dummy update in the production channel.
- Document explicitly that the initial GUI and launcher lack trusted Authenticode, that the production feed/first-install test and licensing review must pass, and that physical 4K acceptance has not been performed. Do not label an unsigned or unauthorized bundle as if it passed the original Authenticode gate.
- Preserve legacy 4.3.27 and the independent tested commit. Never use its legacy update channel for Independent.

No production certificate, feed, signed production bundle, public release or automatic update was deployed by this preparation branch. The application candidate and original release readiness script are unchanged.

## Cloud-hosted signing option (owner approved)

A permanent Windows signing host is not available. The owner approved storing the manifest publisher in the GitHub Actions environment `independent-stable-signing`. A persistent RSA-3072 manifest-only identity was created, encrypted with a randomly generated password, and installed as two environment secrets. The temporary private staging files were removed after the secret names and independently recorded public fingerprint were verified. Do not recreate, replace, reveal or copy these secrets; the publisher key is pinned by every launcher. The GitHub environment is restricted to the exact release-preparation branch and requires an owner review. The public certificate and SPKI fingerprint are in `production-publisher-public.json`.

The cloud import/cleanup regression passed [run 50732827131](https://github.com/sgennadi/DISM-GUI/actions/runs/50732827131) using a disposable PFX only. Actual production certificate import and signed bundle still need the guarded production workflow. The release workflow is manual-only, and never signs arbitrary pushes or pull requests. Only the selected, tested candidate commit may be built. GitHub Pages has been configured for workflow deployment at `https://sgennadi.github.io/DISM-GUI/`, but no release feed or public Stable has been deployed. The intended canonical feed is `https://sgennadi.github.io/DISM-GUI/independent/stable/`.

The public fingerprint is `1D7AD28D01977C6A94382B464A4C1EB4BE830AF06749A7D9D320EB42FF173442`. The original Authenticode signer is still unavailable; the Windows binaries will not claim trusted Authenticode. Hostless cloud signing is a distinct threat model: the GitHub environment, trusted workflow code and its approval now form the private-key protection boundary. If the environment secrets are deleted, a lost key cannot be recovered from its fingerprint or public certificate. Key rotation/recovery is not yet implemented. A separate source/notice review and a verified live-feed publication are still required.
