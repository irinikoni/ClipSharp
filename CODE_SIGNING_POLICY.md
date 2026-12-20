# Code Signing Policy

This project uses free code signing provided by [SignPath.io](https://about.signpath.io) and a certificate by the [SignPath Foundation](https://signpath.org) *(pending approval)*.

## Roles
- **Committers & Reviewers:** Repository maintainers listed in GitHub repository settings. All changes to `master` are reviewed before tagging a release.
- **Approvers:** Project maintainers authorized to approve signing requests in SignPath.

## Build & Signing Process
- Signed artifacts are built **exclusively** by the public GitHub Actions workflow `.github/workflows/release.yml` on `windows-latest` from tagged commits in this repository.
- Third-party external tools (`FFmpeg`, `blur-cli`, `DepotDownloader`) are **never** bundled inside the signed executable; users optionally download them directly from their upstream releases with checksum verification.
- Every release publishes `SHA256SUMS.txt` alongside `CS2Clipper-Win64.zip` and `CS2Clipper.exe`.

## Privacy Policy
CS2 Clipper operates **locally and offline by default**. It does not collect telemetry, analytics, or crash reports, and never transmits demo files, coaching stats, or credentials to any third-party server operated by the maintainers. Steam QR authentication and demo sync communicate directly with Steam's official endpoints (or an optional self-hosted Cloudflare Worker proxy configured by the user). Secrets are stored encrypted with Windows DPAPI bound to the current Windows user.
