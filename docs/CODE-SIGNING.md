# Code signing plan

Goal: remove the Windows SmartScreen warning and the macOS "damaged and can't be opened" Terminal step, and let
anyone check that a download really came from this project, at the lowest cost that is trusted by default.

## Recommendation

| Platform | What | Cost (checked Nov 2026) | Publisher shown to users |
|---|---|---|---|
| **Windows** (exe, MSI) | **SignPath Foundation** free open-source signing, from GitHub Actions | Free | "SignPath Foundation" |
| Windows, fallback | **Certum Open Source Code Signing** certificate | about €69 a year (card + reader set) | "Open Source Developer, *your name*" |
| **macOS** (.app) | **Apple Developer Program**: Developer ID signing + notarisation | AUD 149 a year | Your name (individual) or organisation |
| **Linux** (tar.gz) and all files | SHA-256 checksums + **GitHub artifact attestations** | Free | Proven to be built by this repository's workflow |

**Expected total: AUD 149 a year**, plus about €69 a year only if SignPath doesn't accept the project.

### Why not the others

* **Azure Artifact Signing (Trusted Signing)**, US$9.99 a month, is the cheapest paid option, but individual
  developers can only sign up from the USA and Canada, and Australian organisations aren't eligible either.
* **EV certificates** (AUD 500+ a year) no longer remove SmartScreen warnings instantly, since Microsoft changed
  this in 2024, so the extra cost buys nothing here.
* **Self-signed / ad-hoc signing** (what macOS builds use today) isn't trusted by anyone else's computer.

### What to expect on Windows

A signed file shows a named publisher instead of "Unknown publisher". SmartScreen may still warn about a new
release until enough people have downloaded it (reputation builds per certificate). MSIs deployed through Intune,
Group Policy or SCCM aren't affected by SmartScreen.

## Steps only you can do (accounts, payment, identity checks)

### 1. SignPath Foundation (Windows)

1. Turn on two-factor authentication for every GitHub account with write access to `mannyfoss/MannyConnect`.
   SignPath requires it.
2. Apply at <https://signpath.org> (open-source application). The project qualifies: it has an OSI-approved licence
   (GPL-2.0), a public repository and public releases.
3. They will ask for a **code signing policy** page. I can write `docs/CODE-SIGNING-POLICY.md` with the required
   wording, roles (you as approver) and privacy statement once you've applied.
4. They sign only files built by GitHub Actions from this repository, so releases must be built by a release
   workflow, not on a PC. That workflow now exists (see [RELEASING.md](RELEASING.md)).

If they decline, or it takes too long: buy **Certum Open Source Code Signing** from shop.certum.eu. Identity
checks take a few days. Signing then happens on a Windows PC with the card plugged in (`signtool`), as one extra
step in the release checklist.

### 2. Apple Developer Program (macOS)

1. Enrol at <https://developer.apple.com/programs/enroll/> as an **individual** (needs an Apple Account with
   two-factor authentication, AUD 149 a year). Enrolling as an organisation needs a D-U-N-S number and shows the
   organisation's name.
2. In Certificates, Identifiers & Profiles, create a **Developer ID Application** certificate. Export it with its
   private key as a `.p12` file with a strong password.
3. Create an **app-specific password** at <https://account.apple.com> for notarisation, and note your **Team ID**.
4. Add these as GitHub repository secrets (Settings → Secrets and variables → Actions). Claude can't change
   repository settings:
   `MACOS_CERT_P12_BASE64`, `MACOS_CERT_PASSWORD`, `APPLE_ID`, `APPLE_APP_PASSWORD`, `APPLE_TEAM_ID`.

Then I'll add signing to the release workflow:

* `codesign --options runtime --timestamp` on `mannyconnect-rdp` first, then on the app, with the entitlements .NET
  needs: `com.apple.security.cs.allow-jit`, `com.apple.security.cs.allow-unsigned-executable-memory` and
  `com.apple.security.cs.disable-library-validation`.
* `xcrun notarytool submit --wait`, then `xcrun stapler staple` on the `.app`.
* Package as a `.dmg` or `.zip`. The `xattr` / `codesign` Terminal step disappears from the README and release notes.

### 3. Checksums and attestations (all platforms, free)

**Written** (`.github/workflows/release.yml`), for releases after 0.7.0. It publishes a `SHA256SUMS` file and a GitHub
build attestation for every file; see [RELEASING.md](RELEASING.md). Anyone can check a download with:

```bash
gh attestation verify MannyConnect-0.8.0-linux-x64.tar.gz --repo mannyfoss/MannyConnect
```

This also gives school IT reviewers (ST4S) a documented supply-chain control.

## Order of work

1. You: apply to SignPath and enrol in the Apple Developer Program (both take days to weeks).
2. Claude (written, not yet used for a release): release workflow on GitHub Actions that builds every package, including `mannyconnect-rdp`, with
   checksums and attestations. Useful even before any certificate arrives.
3. Claude, once the secrets exist: macOS signing and notarisation, then SignPath (or Certum) signing.
4. Update `SECURITY-AND-PRIVACY.md` (supply chain section), README and release notes.
