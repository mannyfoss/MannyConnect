# Releasing MannyConnect

Releases are built by GitHub from a version tag (`.github/workflows/release.yml`), never on a personal computer. Each
file gets a **build attestation**: a record signed through GitHub that links its SHA-256 hash to the commit and
workflow that built it.

## Once only: repository settings

On GitHub, under **Settings**:

1. **Environments → New environment → `release`:** add yourself as a *required reviewer*, and limit deployment to tags
   matching `v*`. Until this exists, a tag drafts a release without asking for approval.
2. **Rules → Rulesets:** protect `main` (require a pull request, block force pushes and deletion), and protect tags
   matching `v*` (block updates and deletion).
3. **General → Releases:** turn on *release immutability*, so files can't be swapped after publishing.
4. Your own account: two-factor sign-in, preferably with a passkey or hardware key.

## Each release

1. Change `<Version>` in `src/MannyConnect.App/MannyConnect.App.csproj`, and merge it into `main`.
2. Tag that commit and push the tag:

   ```bash
   git tag -a v0.8.0 -m "MannyConnect 0.8.0"
   git push origin v0.8.0
   ```

3. Wait for the builds, then approve the *release* job. It creates a **draft** that only maintainers can see.
4. Download a package from the draft, check it (below) and try it.
5. Write the release notes and publish. Clear *Set as a pre-release* for a stable release.

The workflow stops if the tag doesn't match the version, the commit isn't on `main`, a test fails, or a package is
missing. If a Mac job is cancelled because GitHub had no runner free, choose **Re-run failed jobs**.

## Checking a download

With the [GitHub CLI](https://cli.github.com):

```bash
gh attestation verify MannyConnect-0.8.0-x64.msi --repo mannyfoss/MannyConnect --signer-workflow mannyfoss/MannyConnect/.github/workflows/release.yml --source-ref refs/tags/v0.8.0
```

It fails if the file was changed, or was built by anything other than this workflow from that tag. Releases up to
0.7.0 were made before this workflow and have checksums only.

## What's pinned

| Input | Pinned by |
|---|---|
| NuGet packages, including indirect ones | Version and content hash, in each project's `packages.lock.json`. Release builds refuse anything else |
| GitHub Actions | Commit |
| OpenSSL and FreeRDP sources | Commit, in `native/build.sh` |
| .NET SDK, and the runtime inside the packages | Exact version (`DOTNET_SDK` in the workflow) |

After changing a package, run `dotnet restore` and commit the lock files. When changing `DOTNET_SDK`, check that the
lock files still match by opening a pull request: it builds every package without releasing anything.

## What this doesn't prove

* That the source is safe: a harmful change merged into `main`, or a harmful dependency, would be built and attested
  like any other. Review changes and dependency updates.
* Anything about the build machines themselves. GitHub's runner images, and the compilers and packaging tools on them
  (Xcode, gcc, CMake, msitools), are trusted and not pinned.
* That a rebuild gives identical files. Builds aren't byte-for-byte reproducible yet.
