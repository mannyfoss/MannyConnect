# MannyConnect

*Many connections, many protocols, one window.*

A modern, cross-platform remote connections manager in the spirit of **mRemoteNG**, rebuilt on
**.NET 10 + Avalonia 12** instead of WinForms. It runs on Windows, macOS and Linux, opens your existing
mRemoteNG `confCons.xml` files directly, and hosts RDP, SSH, PowerShell, Telnet, VNC and FTP sessions in tabs.

![The main window: the connection tree on the left, the selected connection's properties on the right](docs/screenshot-light.png)

| | |
|---|---|
| ![An RDP tab showing a Windows Server sign-in screen](docs/screenshot-rdp-tab.png) | ![A web tab asking whether to trust a self-signed certificate, in the dark theme](docs/screenshot-web-certificate.png) |
| RDP in a tab, sized to fit | Web consoles, with self-signed certificates checked by fingerprint (dark theme) |
| ![An SSH tab asking the user to verify the server's host key](docs/screenshot-ssh-tab.png) | |
| SSH in a tab: a new server's host key is checked before connecting | |

*Screenshots: MannyConnect 0.7.0 on Windows 11.*

## Using it

1. **Open your connections.** The first time, MannyConnect starts with an empty file and a welcome page offering
   *New connection*, *New folder*, *Open a connections file…* and *Import…*. On a Windows PC that has mRemoteNG,
   *File → Open my mRemoteNG connections* opens its `confCons.xml` directly. The file you used last opens next
   time.
2. **Find a connection** in the tree on the left. Folders show their contents with a protocol badge (RDP, SSH,
   WEB…) on each entry. Type in the search box (Ctrl+F) to filter the tree, and use *View → Connection tree* to
   choose *Compact* (the default), *Detailed* or *Names only*.
3. **Connect** by double-clicking, pressing Enter, or clicking *Connect*. Each session opens in a tab beside the
   *Connections* tab, and a green dot in the tree marks open sessions. To connect to somewhere that isn't in your
   file, type `user@host:port` in *Quick connect* at the top right.
4. **Edit** the selected connection in *Properties*. Changes save automatically. The link icon next to a property
   makes it inherit the value from the parent folder, so a folder can set the user name, domain or password once
   for everything in it. *Show all properties* reveals the less common ones.
5. **Keep track** with the *Sessions* tab (what's open) and the *Log* tab (what happened, including why a
   connection failed). A session that drops keeps its tab and offers *Reconnect*.

Right-click a connection for *Connect*, *Duplicate*, *Copy host name / user name / password*, *Wake on LAN* and
your external tools; right-click a folder to connect to everything in it.

## Running it

**Windows, no install (portable):** run `MannyConnect-<version>-portable.exe`, or `-portable-arm64.exe` on
Windows on Arm (self-contained, no .NET install needed). The first
time each Windows user starts it, it shows the license (GPL v2) to review; that it was shown is remembered in
`%APPDATA%\MannyConnect\license-notice.json` with the rest of that user's MannyConnect settings. A copy installed by
the MSI doesn't show it again. On every platform, **Help › View License** shows the license any time.

**Windows, managed deployment:** `MannyConnect-<version>-x64.msi` installs per-machine to Program Files.
Double-click it for a step-by-step setup wizard: welcome, the license, destination folder, then install. As usual
for GPL software the license is there to review, not to accept. Install silently with
`msiexec /i MannyConnect-0.7.0-x64.msi /qn` (no wizard). Build it with
`installer/build-msi.sh` (wixl and msibuild from msitools).

Installing a newer MSI upgrades the one already there, in the same folder, and keeps your connections and
settings; the wizard says so before it starts. Installing an older version over a newer one is refused. If an
upgrade to 0.6.1 left MannyConnect missing from Program Files, install 0.6.2 or later over it, or clean up first
with `installer/Uninstall-OldMannyConnect.ps1` (run it in PowerShell as administrator; it keeps your connection
files and settings).

**Upgrading from NextRemote 0.2:** MannyConnect is the same app under a new name. The MSI replaces the
old install, and your settings, trusted host keys and connection files are copied across on first run.

**macOS:** download `MannyConnect-<version>-macos-arm64.tar.gz` (Apple silicon, M1 and later) or
`-macos-x64.tar.gz` (Intel), double-click it to unpack, and drag **MannyConnect.app** to Applications.
The app isn't signed with an Apple Developer ID yet, so macOS says a downloaded copy "is damaged and can't be
opened". Before the first launch, open **Terminal** and run these two commands, once:

```
xattr -cr /Applications/MannyConnect.app
codesign --force --deep -s - /Applications/MannyConnect.app
```

The first removes the "downloaded from the internet" flag; the second signs the app on your own Mac
(`codesign` is built into macOS). Then open MannyConnect normally. Repeat after installing a new version.

The first time you connect to something on your local network, macOS asks whether MannyConnect may find and
connect to devices on it. Choose **Allow**. If you chose *Don't Allow*, connections to local addresses fail
with a message saying so; turn it on in **System Settings → Privacy & Security → Local Network** and click
*Reconnect*.

**Linux, no install:** download `MannyConnect-<version>-linux-x64.tar.gz` (or `-linux-arm64.tar.gz`), unpack it
and run `./MannyConnect` in the unpacked folder. It's self-contained.

**From source** (any OS, needs the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)):

```
dotnet run --project src/MannyConnect.App
```

**Linux requirements:** none for RDP with the built-in client. For the external client, install FreeRDP
(`sudo apt install freerdp3-x11`, or `freerdp2-x11`).

**Build packages:** `.\build.ps1` (Windows) or `./build.sh` (Linux/macOS) runs the tests and publishes a
self-contained single-file app to `publish/<platform>/`. Add `-All` / `--all` to build for every platform.

## What it does

| | |
|---|---|
| **mRemoteNG compatible** | Reads ConfVersion 2.5–2.8 `confCons.xml` (and older, best effort) and writes 2.6, which mRemoteNG 1.76+ opens. Folders, inheritance, AES-GCM password encryption, custom file passwords, full-file encryption and KDF iterations all carry over. Attributes it doesn't know (from newer mRemoteNG versions) are kept. A `.backup` copy is made before the first save. |
| **Modern UI** | Fluent design, light/dark/system theme, searchable tree with protocol badges, drag-and-drop, property inspector with one-click inheritance toggles, quick connect (`user@host:port`), sessions and log panels. |
| **Protocols** | RDP, SSH v1/v2, PowerShell (over SSH or WinRM), Telnet, rlogin, raw, VNC, HTTP/HTTPS, FTP/FTPS, SMB file shares, Citrix ICA and External Apps. |
| **External tools** | Same `%HOSTNAME%`, `%USERNAME%`, `%PASSWORD%`… variables as mRemoteNG; your existing `extApps.xml` tools are imported automatically on Windows. Pre/post-connection tools are supported. |
| **Extras** | Wake-on-LAN, copy host/user/password (the clipboard clears after 30 s), sort, duplicate, connect to a whole folder. |

### Saving output and screenshots

* **Terminal tabs (SSH, Telnet, raw):** the 📄 button saves the session's scrollback (up to 10,000 lines) as a
  plain-text file, with a header naming the connection and time, which is handy for change records or switch
  configs.
* **Every session tab:** screenshot buttons copy the tab to the clipboard or save it as a PNG. They're also in
  the tab's right-click menu, which is the only place for RDP tabs. Terminal and VNC tabs are drawn by
  MannyConnect, so they're captured exactly. RDP and web tabs are copied from the screen; on macOS the first
  screenshot asks for Screen Recording permission.
* **The Log tab** has *Save log…*.

### How sessions open

Like mRemoteNG, connections open in **tabs** next to the always-present *Connections* tab:

| Protocol | Where it opens |
|---|---|
| **SSH v2** | Built-in xterm-compatible terminal tab (SSH.NET): 256 colours, mouse, scrollback, resize, and copy/paste with Ctrl+Shift+C / Ctrl+Shift+V or right-click. It authenticates with the saved password, keyboard-interactive, your SSH agent (ssh-agent, 1Password, Secretive, the Windows OpenSSH agent…), a key file set on the connection, or `~/.ssh/id_ed25519` / `id_ecdsa` / `id_rsa`; a key's passphrase is asked once per run. Host keys are verified and remembered, like OpenSSH's known_hosts. See *SSH extras* below for jump hosts, tunnels and the file browser. |
| **PowerShell** | Choose **Connect using** in the connection's *PowerShell* properties. **SSH** (the default, works everywhere with nothing to install): a terminal tab that signs in like an SSH connection (same keys, agent, jump hosts and tunnels) and starts Windows PowerShell or PowerShell 7 on the server. The server needs OpenSSH Server, which is built into Windows Server 2019 and later and Windows 10/11. **WinRM**: on Windows, a terminal tab running `Enter-PSSession` in the local PowerShell; the password is asked for in the tab and never saved on a command line, and with no user name your Windows sign-in is used. On macOS and Linux, WinRM needs PowerShell 7 (`pwsh`) and opens in a terminal window; if `pwsh` isn't installed, MannyConnect says so and suggests SSH. |
| **Telnet / raw TCP** | Built-in terminal tab, with terminal type and window size negotiation. |
| **FTP / FTPS** | A file browser tab: browse, drag files or folders in to upload, double-click to download, and rename, delete or create folders. Encryption is explicit FTPS by default (also implicit FTPS on port 990, or none); certificates the system doesn't trust are shown with their fingerprint to trust once or remember, as for web tabs. Plain FTP logs a warning, like Telnet. With no user name it signs in anonymously. |
| **SMB (Windows share)** | Opens the share in Explorer, Finder or your Linux file manager (`\\host\share` or `smb://host/share`), which ask for the password themselves. Any connection's right-click menu also has **Open file share**, which opens the computer's list of shares. |
| **VNC** | Built-in viewer tab: fit-to-window or 1:1 scrolling, view-only mode and a Ctrl+Alt+Del button. |
| **RDP** | **Windows:** a tab hosting Microsoft's Remote Desktop ActiveX control, the same engine as mstsc and mRemoteNG (via [FluentFTP](https://github.com/robinrodricks/FluentFTP) (MIT), [RoyalApps.Community.Rdp.WinForms](https://github.com/royalapplications/royalapps-community-rdp)). **macOS and Linux:** choose in **Settings → General → RDP client**. *Built-in* (the default when included): a FreeRDP-based client that ships with MannyConnect, needs nothing installed and always opens in a tab; the remote desktop follows the tab's size, with clipboard text and drive redirection (see [native/README.md](native/README.md) for what it doesn't do yet). *External*: on Linux, your installed `xfreerdp3`/`xfreerdp`, embedded in a tab or in its own window; on macOS, Windows App in its own window. |
| **SSH v1, rlogin** | PuTTY on Windows, or your terminal elsewhere. |
| **HTTP(S)** | A browser tab using the system's web engine (Edge WebView2 on Windows, WebKit on macOS, WebKitGTK on Linux: `sudo apt install libwebkit2gtk-4.1-0`), with back/forward, an address bar, *Copy user name/password* and *Open in your default browser*. Self-signed certificates (switches, printers, iLO…) are shown with their fingerprint to trust once or remember, like SSH host keys. Downloads (config backups, firmware…) are saved to your Downloads folder. Falls back to the default browser if the engine isn't installed. |

### SSH extras

Set these in the connection's **SSH** properties (folders can set them for everything inside, like any property):

* **Jump host:** connect through one or more SSH servers first, like `ssh -J`: `admin@bastion:2222`, or several
  separated by commas. Each jump host's key is checked like the target's, and they use your keys or ask for their
  own password; the connection's password is never sent to them.
* **Port forwarding:** tunnels opened with the session, written like OpenSSH's options: `L8080:intranet:80` (port
  8080 on this computer reaches `intranet:80` through the server), `R9000:localhost:3000` (port 9000 on the server
  reaches this computer) and `D1080` (a SOCKS proxy). They listen on localhost only, and the Log tab shows each one.
* **Private key file** and **Use SSH agent:** which keys to offer.
* **Files:** the *Files* button in an SSH or PowerShell-over-SSH tab opens an SFTP browser beside the terminal. Browse the server, drag
  files or folders onto it to upload, double-click to download, and rename, delete or create folders from the
  right-click menu. It uses its own connection through the same jump hosts.

When SSH opens in an external terminal instead (tabs turned off), the key file, jump hosts and tunnels are passed to
`ssh`. Administrators can turn tunnels and file transfer off by policy.

On Windows, SSH connections that name a saved **PuTTY session** still open in PuTTY, so keys and tunnels
configured there keep working. You can turn tabs off in **Settings → General** (separately for RDP); connections
then open in their own client windows (mstsc, FreeRDP, PuTTY…) and are tracked in the Sessions list.

**Copy and paste:** select text in a terminal tab and a small hint says how to copy it; right-click (or Ctrl+Shift+C,
⌃⇧C on macOS) copies it and shows a brief *Copied* confirmation. Copy and Paste are also in the **Edit** menu.

**Safe pasting:** pastes into terminal tabs use bracketed paste when the remote shell supports it (bash 5.1+, zsh,
fish), and escape characters are stripped from pasted text. When the server doesn't protect pastes (older systems,
switches, routers), MannyConnect asks before pasting several lines, with an option to paste them as a single line. A
single line ending in a newline is pasted without the newline, so it doesn't run until you press Enter. Both
behaviours can be changed in **Settings → General**.

**Command line:** `MannyConnect [file.xml] [--connect "Name" | --connect "Folder/Name"] …` opens a file and connects
on startup, which is handy for desktop shortcuts. mRemoteNG's `/cons:file.xml` is also accepted.

Tab shortcuts: **Ctrl+Tab / Ctrl+Shift+Tab** switch tabs, **Ctrl+F4** (or Ctrl+Shift+W, or middle-click)
closes a tab, and **F4** shows the selected connection's properties. If the server disconnects, the tab
keeps its output and offers **Reconnect**.

All client paths can be overridden in **Tools → Settings → Clients**.

## Security, privacy and administration

See **[SECURITY-AND-PRIVACY.md](SECURITY-AND-PRIVACY.md)** for data handling, encryption, how passwords are
passed to each client, the security review results and the residual risks. It's written to support a school or
Department of Education software risk assessment (ST4S / PIA).

Administrators can restrict MannyConnect with **policies**: block protocols, don't save passwords, require a
file password, disable external tools, always confirm multi-line pastes, or turn off SSH port forwarding or SFTP
file transfer. On Windows use the Group Policy
template in `installer/policy/` (`HKLM\SOFTWARE\Policies\MannyConnect`); on Linux and macOS use
`/etc/mannyconnect/policy.json` (example in `installer/policy/policy.example.json`).

**Interface size:** Settings → General → Interface size. *Automatic* switches to a compact layout on small or
highly scaled screens (for example 1920×1200 at 150%).

**Connection tree:** View → Connection tree (or Settings → General). *Detailed* shows the host under each name,
*Compact* (the default) one line with the protocol badge, and *Names only* fits the most connections on screen.
The host is shown when you hover over an entry.

**RDP display (macOS and Linux):** a connection's *Resolution*, *Automatic resize*, *Colours* and *Display
scaling* are used by the built-in client and by xfreerdp. *Fit to window* follows the tab's size; a fixed
resolution is used as is and scaled to fit. *Display scaling → Match this screen* uses the display's scaling
(for example 200 % on a Retina Mac), so text isn't tiny.

## Project layout

```
src/MannyConnect.Core      UI-free library: model, inheritance, confCons.xml serializer, crypto, launchers, settings
src/MannyConnect.App       Avalonia desktop app (MVVM with CommunityToolkit.Mvvm)
  Sessions/              Tab hosts, SSH/Telnet backends, VNC view, built-in RDP tab
native/                  mannyconnect-rdp, the FreeRDP-based RDP client for macOS and Linux (C), and its build
tests/MannyConnect.Tests   xUnit tests: mRemoteNG 1.76's own confCons fixture files, security and policy tests
installer/               MSI (WiX) with its setup wizard, macOS app and Linux tar builds, Group Policy templates
docs/testing/            Manual test plan and test report template
```

The connection properties are defined once in `Core/Model/PropertyDefinitions.cs`. The property editor,
the XML serializer and inheritance are all generated from that table, so a new property is one line.

## File formats

MannyConnect reads and writes two formats. **File → Save as…** lets you pick either, and
**File → Convert to MannyConnect format…** (or *Convert…* on the yellow banner) makes an `.mcxml` copy of an
mRemoteNG file.

| | mRemoteNG (`confCons.xml`) | MannyConnect (`.mcxml`) |
|---|---|---|
| Opens in mRemoteNG | Yes | No |
| Key derivation | PBKDF2-HMAC-SHA1, once **per saved password** (50,000 rounds for new files) | **Argon2id** once per file (64 MiB, 3 passes, 4 lanes; RFC 9106) |
| Encryption | AES-256-GCM | AES-256-GCM, with each value bound to its connection and field |
| Without a file password | Publicly known default key (`mR3m`): passwords are only obscured | Not possible: every `.mcxml` file **requires** a file password (at least 8 characters); there's no default key |
| Full-file encryption | Optional | **Always**: host names, user names and the whole tree are encrypted |
| Tampering | Detected per value | Detected per value, and values can't be moved between connections |
| Open time with many passwords | Grows with each saved password | About 0.4 s regardless of size |

The tree, properties and inheritance are identical in both formats, so converting either way loses nothing.

**About quantum computers:** both formats use only symmetric encryption and password hashing, with no public-key
cryptography. Grover's algorithm at most halves AES-256's strength, to about 128 bits, which remains out of
reach. Argon2id makes every password guess slow and memory-hungry, quantum or not, so AES-256 with Argon2id is
considered quantum-resistant for stored data. The file password is the part to choose well; the password dialog
shows a strength hint.

<details><summary>.mcxml format details</summary>

```xml
<?xml version="1.0" encoding="utf-8"?>
<MannyConnect FormatVersion="1" Name="Connections" FullFileEncryption="true">
  <Encryption Cipher="AES-256-GCM" Kdf="Argon2id" Memory="65536" Iterations="3" Parallelism="4"
              Salt="base64(16 random bytes)" Check="sealed('MannyConnect', context 'check')" />
  <EncryptedContent>sealed(&lt;Content Name="…"&gt;&lt;Node … /&gt;…&lt;/Content&gt;, context 'content')</EncryptedContent>
</MannyConnect>
```

* `key = Argon2id(file password, Salt, Memory KiB, Iterations, Parallelism)`, 32 bytes, Argon2 version 1.3.
* `sealed(x, context)` = base64(12-byte random nonce ‖ AES-256-GCM ciphertext ‖ 16-byte tag), with `context`
  (UTF-8) as associated data.
* `Check` lets a wrong password be told apart from a damaged file.
* The `Node` elements (and the file's real name) are wrapped in `<Content>` and stored as
  `<EncryptedContent>sealed(content, 'content')</EncryptedContent>`. Inside it, each saved password is also
  sealed on its own with context `value\n{Id}\n{Property}`, so it can't be moved to another connection or field.
* Files saved by MannyConnect 0.5.x without a password or without full encryption still open; they are fully
  encrypted (and need a file password) the next time they're saved. Weaker key settings are upgraded then too.
* Node attributes (properties, `Inherit…` flags) are the same as in mRemoteNG's confCons.xml 2.8.
* When opening a file, its key settings are bounds-checked (8 MiB–1 GiB of memory, at most 20 passes), so a
  hostile file can't exhaust the computer.

</details>

## Compatibility notes

* The encryption matches mRemoteNG's `AeadCryptographyProvider` byte for byte: PBKDF2-HMAC-SHA1 →
  AES-256-GCM, 128-bit salt as associated data, 128-bit nonce. AES, Serpent and Twofish with GCM, CCM and
  EAX are supported for reading. Pre-2.6 files (MD5 + AES-CBC) can be read; saving upgrades them.
* An unprotected mRemoteNG-format file uses mRemoteNG's built-in key (`mR3m`), as mRemoteNG does. Set a real
  password with **File → Password protection**, or convert the file to `.mcxml`.
* PowerShell connections use mRemoteNG 1.77's protocol name, `PowerShell`. FTP and SMB connections, and the
  new SSH, PowerShell and FTP settings, are MannyConnect additions: mRemoteNG keeps them when it saves the file but
  can't open FTP or SMB connections itself.
* Not yet carried over: SQL Server connection storage, the credential manager preview, and the RDCMan and PuTTY
  Connection Manager importers.

## Third-party components

[Avalonia](https://avaloniaui.net) (MIT), [SvcSystems.UI.Terminal](https://github.com/IvanJosipovic/SvcSystems.UI.Terminal)
and XTerm.NET (MIT), [SSH.NET](https://github.com/sshnet/SSH.NET) (MIT),
[RoyalApps.Community.Rdp.WinForms](https://github.com/royalapplications/royalapps-community-rdp) and Devolutions.MsRdpEx (MIT),
[MarcusW.VncClient](https://github.com/MarcusWichelmann/MarcusW.VncClient) (MIT; the key mapping and rendering
code was adapted from its Avalonia package), [BouncyCastle](https://www.bouncycastle.org/csharp/) (MIT),
CommunityToolkit.Mvvm (MIT), [Avalonia WebView](https://www.nuget.org/packages/Avalonia.Controls.WebView) (MIT),
the Microsoft WebView2 SDK (BSD-3-Clause, Windows only), and Material Design Icons (Apache 2.0).
On macOS and Linux, the built-in RDP client (`mannyconnect-rdp`, MIT) is a separate program containing
[FreeRDP](https://www.freerdp.com) and [OpenSSL](https://www.openssl-library.org) (both Apache 2.0); their licences
ship in `licenses/rdp/`.

## Credits

* **Manny**: project lead, requirements and testing.
* **The [mRemoteNG](https://github.com/mRemoteNG/mRemoteNG) developers**: the original application, its
  connection file format and many of its ideas.
* **Claude** (Anthropic): development of this cross-platform version.

## Licence

GPL v2, same as mRemoteNG, from which this is derived. See `LICENSE`.
