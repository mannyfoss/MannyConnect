# Built-in RDP client (macOS and Linux)

`mannyconnect-rdp` is a small, headless FreeRDP 3 client. MannyConnect starts one for each RDP tab when
**Settings → General → RDP client** is *Automatic* or *Built-in*, shows the remote screen it draws, and sends it
keyboard, mouse and clipboard input. Windows doesn't use it: it has Microsoft's RDP control.

It is a separate program rather than a library inside MannyConnect for two reasons:

* **Licences.** FreeRDP and OpenSSL are Apache 2.0, which can't be combined with GPL v2 code (MannyConnect) in one
  program. The helper is MIT licensed, and MannyConnect only talks to it through a pipe and a shared screen buffer.
* **Robustness.** A crash in the RDP stack ends one tab, not the app.

## How it fits together

| | |
|---|---|
| `mannyconnect-rdp/mannyconnect-rdp.c` | The helper. Its header comment documents the line protocol. |
| `src/MannyConnect.Core/Launching/RdpHelper.cs` | Finds and starts the helper; parses and writes the protocol; keyboard scancodes. |
| `src/MannyConnect.App/Sessions/BuiltinRdpTab.cs` | The tab and the view that draws the shared screen buffer. |
| `build.sh` | Builds OpenSSL, FreeRDP and the helper from source, statically, into `out/<rid>/`. |
| `.github/workflows/native-rdp.yml` | Runs `build.sh` for linux-x64, linux-arm64, osx-arm64 and osx-x64. |

* Connection settings use FreeRDP's own command-line syntax (`Launcher.BuildFreeRdpArgs`). The helper is started
  with `--args-on-stdin` and reads them, one per line up to `ARGS-END`, as the first lines on its standard input.
  They include the password, so they are never on the command line or in the environment, where other processes of
  the same user could read them (`ps -E`, `/proc/<pid>/environ`).
* The screen is a 32-bit BGRX file in a folder only the user can open (`/dev/shm` on Linux, the per-user temporary
  folder on macOS). MannyConnect maps it and deletes the file at once.
* Unknown or changed server certificates are shown to the user, like SSH host keys. Trusted certificates are kept
  in FreeRDP's format in `<settings folder>/freerdp/`.

## Building

```bash
bash native/build.sh linux-x64      # or linux-arm64, osx-arm64, osx-x64
./build.sh                          # the app build copies native/out/<rid>/mannyconnect-rdp next to MannyConnect
```

On a Mac, `installer/build-macos-app.sh osx-arm64` (or `osx-x64`) runs `native/build.sh` itself, so one command
builds the helper and the app. It needs Xcode's command-line tools and `brew install cmake ninja pkg-config`.
On Linux it stops if the macOS helper is missing rather than building an app without it.

Or run the **Built-in RDP helper** workflow on GitHub and unzip each artefact into `native/out/<rid>/`
(then `chmod +x native/out/*/mannyconnect-rdp`, because zip files lose the executable bit).

Versions are pinned at the top of `build.sh` (`FREERDP_VERSION`, `OPENSSL_VERSION`); both projects publish
security fixes often, so bump them for each MannyConnect release.

For a quick test without rebuilding the app, point MannyConnect at a helper anywhere:
`MANNYCONNECT_RDP_HELPER=/path/to/mannyconnect-rdp`. Set `WLOG_LEVEL=DEBUG` before starting MannyConnect to
copy all of FreeRDP's diagnostics into the Log tab.

## Not in the first version

Printer and smart card redirection, sound on Linux (macOS has it), the remote mouse pointer's shape (the local arrow
is shown), Kerberos and Azure AD sign-in, H.264. Server certificates are checked against OpenSSL's default CA
store, not the macOS Keychain or the Linux system store, so certificates from an internal CA ask once.
