# MannyConnect: security and privacy statement

*Version 0.7.0, December 2026. Prepared to support a software risk assessment, for example a request to the
Department of Education Victoria's IT Security Team under the "ICT Software in Schools – Risk Assessment"
policy, which uses Safer Technologies 4 Schools (ST4S) reports.*

> **Status.** MannyConnect has **not** been assessed by ST4S or by the Department. This document describes how
> the software behaves so that it can be assessed. Under the Department's policy, an unassessed product needs an
> assessment request through the Service Desk, and schools are advised to complete a Privacy Impact Assessment (PIA).

## 1. What MannyConnect is

MannyConnect is a desktop remote connections manager for IT staff. It's a cross-platform successor to mRemoteNG
and uses the same connection file format (`confCons.xml`). It opens RDP, SSH, Telnet, VNC, HTTP(S) and
Citrix ICA connections to computers the user chooses. It's intended for technicians and administrators, not for
students.

* Desktop application (Windows 10/11, Linux, macOS). No server component, no cloud service, no user accounts.
* Open source (GPL v2), built with .NET 10 and Avalonia 12.
* Runs as a standard user. It needs no administrator rights, installs no services, drivers or background tasks,
  and doesn't start automatically.

## 2. Data it handles

| Data | Where it's stored | Protection |
|---|---|---|
| Connection list: names, host names, ports, user names, domains, descriptions | The connection file chosen by the user (default `%APPDATA%\MannyConnect\confCons.xml`, or `~/.config/MannyConnect/` on Linux) | `.mcxml`: always encrypted (AES-256-GCM, see below). mRemoteNG format: plain XML, unless *full-file encryption* is turned on |
| Saved passwords in MannyConnect-format files (`.mcxml`) | Same file, per field | AES-256-GCM under a key derived once per file with Argon2id (64 MiB, 3 passes, 4 lanes); each value bound to its connection and field; a file password of at least 8 characters is **required** for every `.mcxml` file (no default key, no unencrypted mode). See §4 |
| Saved passwords in mRemoteNG-format files (confCons.xml) | Same file, per field | AES-256-GCM, key from PBKDF2-HMAC-SHA1 (50,000 rounds for new files, at least 10,000 for existing ones; random salt per value). See §4 |
| App settings: theme, window size, client paths, external tool definitions | `%APPDATA%\MannyConnect\settings.json` | No secrets are stored here |
| Trusted SSH host keys | `%APPDATA%\MannyConnect\known_hosts` | Public fingerprints only |
| That the user has been shown the license (portable `MannyConnect.exe` only) | `%APPDATA%\MannyConnect\license-notice.json` | License id, date, app version and the folder the executable ran from |
| Web certificates the user chose to trust (built-in browser) | `%APPDATA%\MannyConnect\trusted_web_certificates` | Public fingerprints only |
| Built-in browser data: cookies, cache and site storage of pages opened in web tabs | `%LOCALAPPDATA%\MannyConnect\WebView` (`~/.local/share/MannyConnect/WebView` on Linux; WebKit's own app storage on macOS) | Protected by the user's profile permissions, like any browser profile. Delete the folder to sign out of everything |
| Log panel | Memory only; never written to disk | Doesn't record passwords |
| Temporary `.rdp` / `.ica` files (external clients only) | Per-user temp folder | No passwords; deleted after one minute |

**Personal information.** MannyConnect doesn't collect, transmit or process personal information about students,
parents or staff, apart from whatever user names technicians type into their own connection entries.
It has **no telemetry, analytics, crash reporting, advertising or licence checks**, and apart from the update
check below it makes **no network connections other than the ones the user starts** to the hosts in their
connection list (plus the DNS lookups those need).

**Update check.** At most once a day, and from *Help → Check for updates*, MannyConnect reads the public list of
releases from GitHub (`https://api.github.com/repos/mannyfoss/MannyConnect/releases`). The request carries no
account, identifier or personal data; GitHub sees the computer's IP address and the MannyConnect version.
It only shows a notice linking to the release page: it never downloads or installs anything. Users can turn it
off in Settings, and administrators can turn it off for everyone with the *Don't check for updates* policy (§6).

## 3. Network behaviour by protocol

| Protocol | In MannyConnect | Encryption in transit |
|---|---|---|
| RDP (Windows) | Microsoft Remote Desktop ActiveX control (same engine as `mstsc`) in a tab | TLS / CredSSP (NLA) as negotiated with the server. Server certificate checking follows the connection's *Server authentication* setting |
| RDP (macOS, Linux), built-in client (default when included) | `mannyconnect-rdp`, a separate helper program built from FreeRDP 3 and OpenSSL 3.5 and shipped with MannyConnect, drawn in a tab | TLS / NLA, as above. Certificates the system doesn't trust are shown to the user with their SHA-256 fingerprint; a trusted certificate is remembered (in FreeRDP's format, in MannyConnect's settings folder) and a changed one triggers a warning. *Don't connect if authentication fails* refuses untrusted certificates outright |
| RDP (Linux), external client | FreeRDP (`xfreerdp`) installed by the user, embedded in a tab or in its own window | TLS / NLA, as above (FreeRDP trusts a server's certificate on first use) |
| RDP (macOS), external client | Windows App, in its own window | As configured in Windows App |
| SSH v2 | Built-in terminal (SSH.NET) | SSH encryption. Host keys are verified: the user confirms unknown keys and is warned when a known key changes, including for each jump host. Keys can come from the SSH agent (private keys stay in the agent) or from key files; a key file's passphrase is asked once and the unlocked key is kept in memory only until MannyConnect quits. A connection's password is never sent to its jump hosts. Port forwards listen on the loopback address only. The SFTP browser uses a separate connection with the same checks |
| PowerShell over SSH | Built-in terminal (SSH.NET), the same connection as SSH v2 with `powershell.exe` or `pwsh` started on the server | SSH encryption, with the same host key, key and jump host checks as SSH v2 |
| PowerShell over WinRM (Windows) | The local Windows PowerShell or PowerShell 7 running `Enter-PSSession` in a terminal tab (Windows pseudo console). The command is passed encoded and contains no password: the password is asked for in the tab, or Windows uses the signed-in account (Kerberos/NTLM) | As negotiated by WinRM: Kerberos or NTLM message encryption over HTTP (port 5985), or TLS when *Use HTTPS* is on (5986). Windows' own WinRM client rules apply (TrustedHosts for computers outside the domain) |
| PowerShell over WinRM (macOS, Linux) | PowerShell 7 (`pwsh`) installed by the user, in a terminal window. MannyConnect explains what's needed if it isn't installed | As above, with PowerShell's WSMan client |
| FTP / FTPS | Built-in file browser (FluentFTP) | Explicit FTPS by default (TLS 1.2 or 1.3, control and data connections), or implicit FTPS. Certificates the system doesn't trust are shown with their SHA-256 fingerprint and can be trusted once or remembered, in the same store as web certificates; a changed certificate triggers a warning. **Plain FTP has no encryption** and logs a warning on each use. Blocked with file transfer by policy |
| SMB file shares | Opened in the system's file manager (Explorer, Finder, the Linux file manager), which handles the sign-in. MannyConnect passes only the address and user name, never the password | SMB signing and encryption as negotiated by the operating system |
| VNC | Built-in viewer (MarcusW.VncClient) | **None** beyond the VNC password challenge. Use through a VPN or SSH tunnel, or block by policy |
| Telnet, rlogin, raw TCP | Built-in terminal | **None.** The app logs a warning on each use. Recommended to block by policy (§6) |
| HTTP / HTTPS | A browser tab using the operating system's web engine (Edge WebView2 on Windows, WebKit on macOS, WebKitGTK on Linux), so security updates come from Windows Update / the OS. Falls back to the default browser if no engine is available or the setting is off. Only `http://` and `https://` addresses are allowed; links to `file:`, custom app handlers and the like are blocked, and developer tools are off | HTTPS as provided by the server. Certificates the system doesn't trust (common on switches and printers) are shown to the user with their SHA-256 fingerprint before the page loads; once trusted, **only that exact certificate** is accepted, and a changed certificate triggers a warning, like SSH host keys. Plain HTTP pages are labelled *Not secure* |
| ICA | Generated `.ica` file opened by Citrix Workspace | As configured in Citrix |

## 4. Credential handling

* **At rest, MannyConnect format (`.mcxml`, recommended).** The file password is turned into a key once,
  with **Argon2id** (RFC 9106: 64 MiB of memory, 3 passes, 4 lanes; verified against the RFC's test vector),
  which makes each password guess slow and memory-hungry. Every saved password is encrypted with
  **AES-256-GCM** under that key, with a random nonce. Its connection's Id and field name are authenticated, so
  values can't be swapped between connections unnoticed. There is **no default key** and no unencrypted mode:
  every `.mcxml` file needs a file password (at least 8 characters), and the whole connection tree, including
  host names, user names and the file's name, is encrypted as well. The format uses
  no public-key cryptography, and AES-256 with Argon2id is considered resistant to quantum computers (Grover's
  algorithm at most halves AES-256's strength, to about 128 bits). mRemoteNG files can be converted with
  *File → Convert to MannyConnect format*, and the original is kept.
* **At rest, mRemoteNG format.** Saved passwords use mRemoteNG's AEAD format (AES-256-GCM, 128-bit salt and nonce, 128-bit tag).
  If the file has **no file password**, the key comes from mRemoteNG's publicly known default password (`mR3m`).
  That only obscures passwords; it doesn't protect them. MannyConnect shows a warning in that case, and
  administrators can require a file password by policy (§6). New files use 50,000 key-derivation rounds;
  files opened from disk keep their own count (raised to at least 10,000; mRemoteNG's default is 1,000) until a
  file password is set or changed, when they move to 50,000. mRemoteNG 1.75 and later read this setting from the
  file, so compatibility is kept. Passwords are decrypted in parallel, so opening stays quick.
* **Handing passwords to remote-desktop clients** without exposing them on the process command line, where other
  local users could read them:
  * Embedded SSH, Telnet and VNC: in-process, never passed to another program.
  * Embedded RDP on Windows: given to the Microsoft RDP control in memory.
  * External `mstsc`: written with the Windows Credential Manager API (`CredWrite`), scoped to the logon
    session, and deleted 20 seconds after `mstsc` starts.
  * PuTTY: passed with `-pwfile` (PuTTY 0.77+) via a temporary file only the user can read, deleted after
    15 seconds. With PuTTY older than 0.77, `-pw` is used and the password is visible in the process list, so
    update PuTTY.
  * FreeRDP 3: all arguments, including passwords, go on standard input (`/args-from:stdin`), so they're neither
    on the command line nor in the environment, where other processes of the same user could read them
    (`ps -E`, `/proc/<pid>/environ`). FreeRDP 2: the password goes on standard input. With FreeRDP 2 only, an RD
    Gateway password still appears on the command line.
  * Built-in RDP client (macOS, Linux): all arguments, including the password, go on standard input too
    (`--args-on-stdin`); the helper wipes its copy once FreeRDP has parsed them. The remote screen is exchanged through a file in a folder only the user can open
    (`/dev/shm` on Linux, the per-user temporary folder on macOS), deleted as soon as it's mapped; MannyConnect
    only accepts screen files from that session's folder. Clipboard text is exchanged only while the session is
    open: remote copies go to the local clipboard, and local text is offered to the server when the RDP tab gets
    the keyboard focus.
* **Clipboard.** "Copy password" clears the clipboard after 30 seconds if it still holds the password. Remote
  programs can't read or write the local clipboard through terminal escape sequences (OSC 52 is disabled).
* **Pasting into terminals.** Bracketed paste is used when the remote shell supports it, and escape characters
  are removed from pasted text. When the server doesn't protect pastes, multi-line pastes need confirmation, and
  a single line ending in a newline isn't run automatically.

## 5. Security review (November 2026)

A source-code review covered input from connection files (which are often shared between staff), process
launching, cryptography, parsing and dependencies. Findings were fixed and covered by automated tests
(`tests/MannyConnect.Tests/SecurityTests.cs`, `PolicyTests.cs`):

| # | Finding | Severity | Fix |
|---|---|---|---|
| 1 | A web connection whose address was `file://`, `ms-settings:` or another URI scheme could launch arbitrary programs or handlers when opened | High | Only `http` and `https` URLs can be opened |
| 2 | A host or user name starting with `-` (e.g. `-oProxyCommand=…`) could be read as a command-line option by `ssh`, PuTTY or `telnet` | High | Host and user names are validated (no leading `-`, spaces, quotes or control characters), and `ssh` gets `--` before the destination |
| 3 | Line breaks in connection values could add settings to generated `.rdp` / `.ica` files (e.g. `alternate shell`, drive redirection) | Medium | Line breaks are stripped from every value written to those files |
| 4 | Passwords were visible in the process list (`cmdkey /pass:`, PuTTY `-pw`, FreeRDP `/p:`) | Medium | Credential Manager API, `-pwfile`, and standard-input hand-off (§4) |
| 5 | External tool variables were inserted without escaping | Medium | mRemoteNG's escaping rules: `%VAR%` (quotes and shell characters escaped), `%-VAR%`, `%!VAR%` (raw) |
| 6 | XML parsing allowed DTDs (entity-expansion "billion laughs" risk) | Low | DTDs are prohibited for connection files and imported tool lists |
| 7 | A malicious VNC server could announce an enormous screen to exhaust memory | Low | Screen size is capped at 16,384 × 16,384 pixels and 120 megapixels |
| 8 | An embedded FreeRDP process could outlive the app after a crash | Low | The kernel ends FreeRDP when MannyConnect exits (`PR_SET_PDEATHSIG` via `setpriv`), and processes are cleaned up on normal exit |
| 9 | Only 1,000 key-derivation rounds for saved passwords | Low | At least 10,000 rounds when saving |

**Dependency scan:** `dotnet list package --vulnerable --include-transitive` against the NuGet advisory database
reported **no known vulnerable or deprecated packages** (16 November 2026).

### Residual risks and limitations

* **Unsigned binaries.** Release builds aren't code-signed yet (planned: see `docs/CODE-SIGNING.md`), so Windows
  SmartScreen or application-control policies (WDAC/AppLocker) may block them. For managed deployment, sign the MSI
  and executable with your organisation's certificate, or allow-list them by hash or publisher.
  Releases after 0.7.0 are built by GitHub Actions from a version tag, with dependencies pinned and a signed build
  attestation for every file, so a download can be checked against the public source (`docs/RELEASING.md`). Earlier
  releases have checksums only.
* **Bundled native code (macOS, Linux).** The built-in RDP client contains its own copies of FreeRDP and OpenSSL,
  so their security fixes arrive with MannyConnect updates rather than OS updates. Both are pinned in
  `native/build.sh` and should be updated for every release. Organisations that prefer OS-managed packages can
  choose the external client (Linux: the distribution's FreeRDP).
* **Default key (mRemoteNG format only).** mRemoteNG-format files without a file password protect saved
  passwords only with the public default key (§4). Convert to `.mcxml`, or use *Require a password on
  connection files* or *Don't save passwords*.
* **Server authentication defaults.** New RDP connections default to *Warn me if authentication fails*.
  Connections imported from mRemoteNG keep their own setting for compatibility, and mRemoteNG's default
  ("always connect") doesn't verify server certificates, so "warn me" or "don't connect" is recommended there too.
* **VNC client library.** MarcusW.VncClient (MIT) hasn't been updated since 2021. It only talks to servers the
  user chooses, but it parses data from them. A VPN or SSH tunnel is recommended for VNC.
* **Built-in browser.** Web tabs run real web pages in the system's web engine, with the same exposure as a
  browser. Downloads (e.g. configuration backups) go to the user's Downloads folder: on Windows through
  WebView2's own download handling; on macOS and Linux MannyConnect fetches the file over the same connection,
  with the tab's sign-in cookies and the same certificate trust as the page. MannyConnect keeps them to http/https, opens pop-ups as tabs and never fills in passwords itself (the
  toolbar can copy the saved user name or password; a copied password is cleared from the clipboard after 30
  seconds). Admins can turn web tabs off in Settings, in which case pages open in the default browser.
* **Unencrypted protocols** (Telnet, rlogin, raw, HTTP, VNC) are inherently unsafe on untrusted networks and can
  be blocked by policy.
* **No automatic updates.** Updates must be deployed by IT (for example by MSI through SCCM or Intune).

## 6. Administration and deployment

* **Installer:** `MannyConnect.msi`: per-machine install to `C:\Program Files\MannyConnect`, Start menu shortcut,
  standard uninstall entry, major upgrades. Run interactively, it's a step-by-step wizard that shows the license
  (GPL v2) for review before installing. Silent: `msiexec /i MannyConnect.msi /qn` (no wizard), and to remove, `msiexec /x MannyConnect.msi /qn`. The MSI
  records its install folder in `HKLM\SOFTWARE\MannyConnect` (`InstallDir`), so upgrades keep that folder and the
  installed app doesn't show the license again. A portable single-file `MannyConnect.exe` is also available; it
  shows each user the license on first start.
* **Policies** (they only ever restrict users):
  * Windows: Group Policy template `installer/policy/MannyConnect.admx` / `.adml`, which writes to
    `HKLM\SOFTWARE\Policies\MannyConnect`.
  * Linux/macOS: `/etc/mannyconnect/policy.json`.

  | Policy | Effect |
  |---|---|
  | Block protocols (`DisabledProtocols`) | e.g. `Telnet, Rlogin, RAW, VNC` can't be used |
  | Don't save passwords (`DisableSavingPasswords`) | Passwords are never written to files; users are asked when connecting |
  | Require a password on connection files (`RequireFilePassword`) | Files can't be saved until they have a file password |
  | Disable external tools (`DisableExternalTools`) | No external programs are started from MannyConnect |
  | Always confirm multi-line pastes (`ForcePasteWarning`) | The paste warning can't be turned off |
  | Don't check for updates (`DisableUpdateCheck`) | MannyConnect never contacts GitHub to look for new versions |
  | Turn off SSH port forwarding (`DisablePortForwarding`) | Tunnels set on connections (L, R, D) aren't opened, in the built-in client or the external `ssh` |
  | Turn off file transfer (`DisableFileTransfer`) | SSH tabs don't offer the SFTP browser, and FTP and SMB connections (including *Open file share*) can't be opened |

  Active policies are shown in Settings, in About, and in the log.
* **Files on disk:** program files under Program Files; per-user data under `%APPDATA%\MannyConnect`; nothing
  under `HKLM` except the policy key and the installer's own entries.

## 7. Accessibility

Keyboard operation throughout (tree navigation, Enter to connect, F2 rename, F4 properties, Ctrl+Tab between
tabs, Ctrl+F search), screen-reader names on icon-only buttons and every property editor (UI Automation on
Windows, AT-SPI on Linux), light and dark themes, and a compact or standard interface size for high-DPI and
small screens.

## 8. Third-party components

All are open source and come from nuget.org. No component sends telemetry at run time. Avalonia's build tooling
can send anonymous *build-time* statistics from the developer's machine; the build scripts turn this off
(`AVALONIA_TELEMETRY_OPTOUT=1`).

| Component | Version | Licence | Purpose |
|---|---|---|---|
| Avalonia (+ Desktop, Fluent, Skia, HarfBuzz) | 12.1.6 | MIT | User interface |
| SvcSystems.UI.Terminal / XTerm.NET | 2.3.4 / 3.0.3 | MIT | Terminal emulator |
| SSH.NET | 2026.0.1 | MIT | SSH client |
| FluentFTP | 55.1.0 | MIT | FTP and FTPS client |
| MarcusW.VncClient | 1.0.0-alpha4 | MIT | VNC (RFB) protocol |
| RoyalApps.Community.Rdp.WinForms / Devolutions.MsRdpEx | 2.1.0 / 2026.11.10 | MIT | Hosting Microsoft's RDP control (Windows) |
| BouncyCastle.Cryptography | 2.7.0 | MIT | AES-GCM, Serpent and Twofish for mRemoteNG file compatibility |
| CommunityToolkit.Mvvm | 8.4.2 | MIT | UI plumbing |
| Avalonia.Controls.WebView | 12.1.2 | MIT | Hosting the system web engine in web tabs |
| Microsoft.Web.WebView2 (Core only, Windows) | 1.0.4314.35 | BSD-3-Clause | Accepting web certificates the user trusted |
| WebView2 Runtime / WebKit / WebKitGTK (part of the OS) | OS-provided | Microsoft / LGPL-2.1 | Web engine for web tabs |
| FreeRDP (system package, Linux) | 2.x / 3.x | Apache 2.0 | External RDP client on Linux |
| FreeRDP, built from source into `mannyconnect-rdp` | 3.33.1 | Apache 2.0 | Built-in RDP client (macOS, Linux). A separate program, MIT licensed, never linked into MannyConnect |
| OpenSSL, built from source into `mannyconnect-rdp` | 3.5.9 (LTS) | Apache 2.0 | TLS for the built-in RDP client |

## 9. Suggested steps for a school or the Department

1. Raise an assessment request with the IT Security Team through the Service Desk, attaching this document, and
   complete a PIA (MannyConnect stores staff user names and, optionally, encrypted passwords for school systems).
2. Deploy with the MSI and set the recommended policies: block Telnet, rlogin and raw; require a file password
   (or don't save passwords); always confirm multi-line pastes.
3. Sign the binaries, or allow-list them, to suit your application-control policy.
4. Keep connection files in the user's profile or an access-controlled share, not on public shares.
