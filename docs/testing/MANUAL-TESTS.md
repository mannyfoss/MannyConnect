# Manual tests

Automated tests (`dotnet test tests/MannyConnect.Tests`) cover file formats, encryption, policy and the built-in
RDP client's launch and protocol code. Anything that draws on screen, talks to a real server or depends on the
operating system needs a person. This list is that part.

**How to report:** copy [TEST-REPORT-TEMPLATE.md](TEST-REPORT-TEMPLATE.md), fill it in, and save it **outside the
repository** (for example `Desktop\mRemoteNG\Test reports\2026-11-20 macOS arm64.md`). Then tell Claude the
path. Reports may contain real host names; Claude only copies placeholders into the repository.

Each test has an ID. Mark it **Pass**, **Fail**, **Blocked** (couldn't run it; say why) or **N/A**. For every
failure, add a short section: what you did, what you expected, what happened, and the Log tab (*Save log…*).

## What you need

* **RDP servers** (any you have in a lab):
  * **S1**: Windows 10/11 Pro or Server with NLA on (the default).
  * **S2**: a server with NLA off, or older Windows Server (2012 R2 / 2016).
  * **S3**: xrdp on Linux (`sudo apt install xrdp`), optional.
  * **S4**: anything behind an RD Gateway, optional.
* **Clients:** the platforms you can reach. Prioritise **macOS (Apple silicon)** and **Ubuntu 24.04 (X11 and
  Wayland sessions)**, then macOS Intel, then Linux arm64.
* A build that includes the built-in client: Settings → General → *RDP client* says *"This copy of MannyConnect
  includes the built-in client."*
* To capture details for a failure: quit MannyConnect, start it from a terminal with `WLOG_LEVEL=DEBUG`
  (`WLOG_LEVEL=DEBUG /Applications/MannyConnect.app/Contents/MacOS/MannyConnect` on macOS), reproduce it, then
  *Save log…* in the Log tab. **The debug log can contain host and user names. It never contains passwords, but
  check it before sharing it.**

## A. Built-in RDP client (macOS and Linux)

| ID | Test | Expected |
|---|---|---|
| A1 | Settings → General → RDP client shows *Automatic* by default | Note says the built-in client is included |
| A2 | Connect to **S1** with a saved user name and password | Tab opens, desktop fills the tab, sharp (not blurry) on Retina / HiDPI |
| A3 | First connection to a server with a self-signed certificate | *Verify host key*-style dialog showing the certificate's SHA-256 fingerprint. *Trust and connect* connects |
| A4 | Reconnect to the same server after A3 | No certificate question |
| A5 | Repeat A3 but choose *Cancel* | Tab says the certificate wasn't trusted; no session |
| A6 | Connection with *Server authentication* = *Always connect, even if authentication fails* | No certificate question |
| A7 | Connection with *Server authentication* = *Don't connect if authentication fails*, untrusted certificate | Refused; Log explains why |
| A8 | Wrong password | "the user name or password was rejected" |
| A9 | Connection without a saved password | MannyConnect asks for the password first |
| A10 | Typing: letters, digits, symbols, Shift, Caps Lock, arrows, Home/End, F1–F12, numeric keypad, in Notepad | Every key arrives; characters match the **remote** keyboard layout |
| A11 | Non-US keyboard (e.g. UK or German) on both ends | Symbols such as `@ " # \ \|` are correct |
| A12 | Ctrl+C / Ctrl+V inside the remote session | Work remotely |
| A13 | Copy text locally, click into the RDP tab, paste with Ctrl+V | Text arrives (the local clipboard is sent when the tab gets focus) |
| A14 | Copy text in the remote session, paste locally | Text arrives, line breaks intact |
| A15 | Mouse: move, left, right, middle click, double-click, drag a window, scroll wheel, back/forward buttons | All work; pointer lines up with the remote pointer |
| A16 | Resize the window, maximise, restore, drag the divider | Remote desktop resizes to the tab within about a second (Windows 8.1 / Server 2012 R2 and later) |
| A17 | Connection with a fixed resolution (e.g. 1280×800) or *Smart size* | Scaled to fit the tab, no resizing |
| A18 | *Ctrl+Alt+Del* button | Windows security screen appears |
| A19 | Ctrl+Tab and Ctrl+F4 inside an RDP tab | Switch / close MannyConnect tabs (not sent to the server) |
| A20 | Hold Alt or Ctrl, click another tab, release, come back | No key stuck down in the remote session |
| A21 | Sign out inside the remote session | Tab shows "Disconnected." with Reconnect |
| A22 | Close the tab while connected; check `ps aux \| grep mannyconnect-rdp` | No helper left running |
| A23 | Force-quit MannyConnect while connected | Helper exits within a few seconds |
| A24 | Server restarts, or the network drops for 30 s | Tab shows a disconnect reason, or reconnects automatically |
| A25 | *Save screenshot* and *Copy screenshot* in an RDP tab | Image of the remote desktop; macOS doesn't ask for Screen Recording permission |
| A26 | Four RDP tabs at once, switch between them | Each keeps its session; keyboard goes to the visible one |
| A27 | Connection with *Disk drives* redirected | Home folder visible in This PC on the remote side |
| A28 | Connection with *Sound: bring to this computer* (macOS) | Remote sound plays locally |
| A29 | **S2** (NLA off) with *Use CredSSP* unticked | Connects (Windows sign-in screen) |
| A30 | **S3** (xrdp) | Connects |
| A31 | **S4** through RD Gateway | Connects |
| A32 | During A2, run `ps -ef` and look at the `mannyconnect-rdp` line | No password, user name or host on the command line |
| A33 | 30 minutes of normal use (web browsing, video playing remotely) | Smooth enough to work; no growing memory in Activity Monitor / `top` |

## B. External client

| ID | Test | Expected |
|---|---|---|
| B1 | macOS: RDP client = *External* | Connecting opens Windows App with the .rdp file, as in 0.5.1 |
| B2 | Linux: RDP client = *External*, *Open RDP connections in tabs* on | xfreerdp inside a tab, as in 0.5.1 |
| B3 | Linux: *External*, tabs off | xfreerdp in its own window |
| B4 | *Built-in* chosen, but run a build without the helper (or rename it) | Falls back to the external client |
| B5 | Switch between built-in and external without restarting | Next connection uses the new choice |

## C. Regression (unchanged features, quick pass)

| ID | Test | Expected |
|---|---|---|
| C1 | Windows: RDP tab, maximise and restore | Resizes as in 0.5.1 (the Windows build doesn't contain the built-in client) |
| C2 | SSH tab, paste several lines | Paste warning as before |
| C3 | VNC tab | Works |
| C4 | Web tab with a self-signed certificate | Trust dialog, page loads |
| C5 | Open an encrypted mRemoteNG `confCons.xml`, edit, save, open it in mRemoteNG 1.76 | Opens there unchanged |
| C6 | Open / save `.mcxml` | Works |

## D. Packages

| ID | Test | Expected |
|---|---|---|
| D1 | macOS: unpack the `.tar.gz` on a Mac that has never run MannyConnect | Works after the documented Terminal step (until signing is in place) |
| D2 | `MannyConnect.app/Contents/MacOS/licenses/rdp/` | FreeRDP, OpenSSL and helper licence files present |
| D3 | Linux: run on a clean Ubuntu 22.04 **without** FreeRDP installed | Built-in RDP works |
| D4 | Windows MSI install / upgrade from 0.5.1 | Settings and connections kept |
