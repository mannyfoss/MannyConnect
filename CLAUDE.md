# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

MannyConnect: a cross-platform (Windows, macOS, Linux) remote connections manager in the spirit of mRemoteNG,
on .NET 10 + Avalonia 12. It opens mRemoteNG `confCons.xml` files directly and hosts RDP, SSH, PowerShell,
Telnet, VNC, HTTP(S), FTP and more in tabs. Licensed GPL v2.

## Commands

```sh
dotnet run --project src/MannyConnect.App                     # run from source
dotnet test tests/MannyConnect.Tests                          # all tests (xUnit)
dotnet test tests/MannyConnect.Tests --filter "FullyQualifiedName~SshTests"          # one class
dotnet test tests/MannyConnect.Tests --filter "FullyQualifiedName~SshTests.<Name>"   # one test
./build.sh [--all]          # tests + self-contained single-file publish to publish/<rid>/ (build.ps1 [-All] on Windows)
bash native/build.sh linux-x64   # built-in RDP helper (FreeRDP + OpenSSL, static) into native/out/<rid>/
installer/build-msi.sh           # Windows MSI (msitools: wixl, msibuild)
installer/build-linux-tar.sh <rid> / installer/build-macos-app.sh <rid>
```

- **Lock files:** `Directory.Build.props` enables `packages.lock.json` for every project and all release RIDs.
  After changing a `PackageReference`, run `dotnet restore` and commit the updated lock files; CI restores in
  locked mode and fails otherwise.
- `MannyConnect.App` multi-targets `net10.0` and `net10.0-windows`. The Windows target defines `WINDOWS` and adds
  WinForms-based packages (RoyalApps RDP ActiveX, WebView2); guard Windows-only code with `#if WINDOWS`.
- Releases are built only by `.github/workflows/release.yml` from a `v*` tag (see `docs/RELEASING.md`). The
  version is `<Version>` in `src/MannyConnect.App/MannyConnect.App.csproj`.

## Architecture

- `src/MannyConnect.Core`: UI-free library. `Model/` (connection tree, inheritance, protocols),
  `Serialization/` (`ConfConsSerializer` for mRemoteNG files, `McxmlSerializer` for the encrypted `.mcxml`
  format), `Security/` (mRemoteNG-compatible crypto providers, SSH known hosts, web certificate trust),
  `Launching/` (`Launcher` builds client command lines, e.g. `BuildFreeRdpArgs`; `RdpHelper` speaks to the native
  RDP helper), `Settings/` (`AppSettings`, admin `Policy`, license notice, update checker), `Ssh/`.
- `src/MannyConnect.App`: Avalonia app, MVVM with CommunityToolkit.Mvvm (`ViewModels/MainViewModel.cs`).
  `Sessions/` holds one tab host per protocol (`Tabs.cs`, terminal backends for SSH/Telnet/local console,
  `VncView`, `WebTab`, `FileTab`/`FtpFiles`/`RemoteFiles` for FTP and SFTP, `RdpTab` on Windows,
  `BuiltinRdpTab` on macOS/Linux).
- **Connection properties are defined once** in `Core/Model/PropertyDefinitions.cs`. The property editor, XML
  serializer and inheritance are generated from that table, so a new property is usually one line there.
- **File compatibility is a hard constraint:** reads confCons 2.5–2.8, writes 2.6; unknown attributes must be
  preserved; encryption must match mRemoteNG's `AeadCryptographyProvider` byte for byte. Tests use mRemoteNG
  1.76's own fixture files in `tests/MannyConnect.Tests/Fixtures`. `.mcxml` (Argon2id + AES-256-GCM, always fully
  encrypted, values bound to node id and property) is specified in the README.
- **Native RDP helper** (`native/mannyconnect-rdp`, C, MIT): a separate process so Apache-2.0 FreeRDP/OpenSSL are
  never linked into GPL code, and so a crash only ends one tab. Line protocol over stdin/stdout (documented in the
  C file's header); arguments including the password are sent on stdin after `--args-on-stdin`, never on the
  command line or in the environment. The screen is a shared BGRX file in a user-only folder. See
  `native/README.md`.
- Secrets handling and admin policies (`/etc/mannyconnect/policy.json`, or `HKLM\SOFTWARE\Policies\MannyConnect`
  via `installer/policy/`) are documented in `SECURITY-AND-PRIVACY.md`; keep it accurate when changing how
  passwords are stored or passed to clients.

## Other docs

- `docs/testing/MANUAL-TESTS.md`: manual test plan (UI, protocols against real servers).
- `lab/`: Proxmox test-VM automation (unattended Windows installs).
