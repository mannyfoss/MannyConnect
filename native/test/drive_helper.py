#!/usr/bin/env python3
"""
Drives mannyconnect-rdp the way MannyConnect does, for testing the helper without the app (e.g. over SSH).

    python3 native/test/drive_helper.py native/out/osx-arm64/mannyconnect-rdp \
        --host 127.0.0.1 --user rdptest --password-file ~/rdptest-password.txt --out /tmp/rdp-shots

It starts the helper with the settings on stdin (as MannyConnect does), answers the certificate question, waits for the
session, then (optionally) types text, clicks, resizes and sends clipboard text, saving a screenshot (BMP) of the
shared screen buffer after each step. Everything the helper says is printed, so protocol problems are visible.
Only the Python standard library is used.
"""
import argparse
import base64
import mmap
import os
import queue
import struct
import subprocess
import sys
import tempfile
import threading
import time

# RDP scancodes (set 1) for the characters --type understands.
SCANCODES = {**{c: s for c, s in zip("qwertyuiop", range(0x10, 0x1A))},
             **{c: s for c, s in zip("asdfghjkl", range(0x1E, 0x27))},
             **{c: s for c, s in zip("zxcvbnm", range(0x2C, 0x33))},
             **{c: s for c, s in zip("1234567890", range(0x02, 0x0C))},
             " ": 0x39, "\n": 0x1C, "-": 0x0C, ".": 0x34, "/": 0x35}
SHIFT = 0x2A


def b64(text):
    return base64.b64encode(text.encode()).decode()


def unb64(text):
    try:
        return base64.b64decode(text).decode(errors="replace")
    except Exception:
        return f"<bad base64 {text!r}>"


class Helper:
    def __init__(self, exe, args, password):
        self.surface_dir = tempfile.mkdtemp(prefix="mannyconnect-rdp-test-")
        os.chmod(self.surface_dir, 0o700)
        env = dict(os.environ)
        env["MANNYCONNECT_RDP_SHM_DIR"] = self.surface_dir
        env["MANNYCONNECT_RDP_CONFIG_DIR"] = os.path.join(self.surface_dir, "config")
        self.stderr = open(os.path.join(self.surface_dir, "..", os.path.basename(self.surface_dir) + ".stderr.txt"), "w")
        # Same as MannyConnect: the arguments (with the password) go first on stdin, never in the environment.
        self.proc = subprocess.Popen([exe, "--args-on-stdin"], env=env, text=True,
                                     stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=self.stderr, bufsize=1)
        self.proc.stdin.write("\n".join(args + [f"/p:{password}", "ARGS-END"]) + "\n")
        self.proc.stdin.flush()
        self.messages = queue.Queue()
        self.surface = None  # (mmap, width, height, stride)
        self.dirty = 0
        self.ended = False
        threading.Thread(target=self._read, daemon=True).start()

    def _read(self):
        for line in self.proc.stdout:
            self.messages.put(line.rstrip("\n"))
        self.messages.put(None)

    def send(self, line):
        if self.ended:
            return
        print(f"  -> {line if not line.startswith('CLIP ') else 'CLIP <' + unb64(line[5:]) + '>'}")
        try:
            self.proc.stdin.write(line + "\n")
            self.proc.stdin.flush()
        except (BrokenPipeError, ValueError):
            self.ended = True

    def pump(self, seconds, until=None, cert_answer=2):
        """Handles messages for up to `seconds`; returns the first message whose type is in `until`."""
        deadline = time.time() + seconds
        while time.time() < deadline:
            try:
                line = self.messages.get(timeout=max(0.05, deadline - time.time()))
            except queue.Empty:
                break
            if line is None:
                print("  <- (helper closed its output)")
                self.ended = True
                return "EOF"
            parts = line.split(" ")
            kind = parts[0]
            if kind == "DIRTY":
                self.dirty += 1
            elif kind == "SURFACE":
                w, h, stride, path = int(parts[1]), int(parts[2]), int(parts[3]), unb64(parts[4])
                with open(path, "rb") as f:
                    m = mmap.mmap(f.fileno(), stride * h, prot=mmap.PROT_READ)
                os.unlink(path)
                self.surface = (m, w, h, stride)
                print(f"  <- SURFACE {w}x{h} stride {stride} ({os.path.basename(path)}, mapped and deleted)")
            elif kind == "CERT":
                changed, host, port, subject, issuer, fp, old = parts[1], unb64(parts[2]), parts[3], unb64(parts[4]), \
                    unb64(parts[5]), unb64(parts[6]), unb64(parts[7])
                print(f"  <- CERT changed={changed} host={host}:{port}\n       subject={subject}\n       issuer={issuer}"
                      f"\n       sha256={fp}" + (f"\n       old={old}" if old else ""))
                self.send(f"CERT {cert_answer}")
            elif kind == "CLIP":
                print(f"  <- CLIP {unb64(parts[1])!r}")
            elif kind == "END":
                self.ended = True
                print(f"  <- END error={parts[1]} info={parts[2]} name={unb64(parts[3])!r} "
                      f"text={unb64(parts[4])!r} reason={unb64(parts[5]) if len(parts) > 5 else ''!r}")
            else:
                print(f"  <- {line}")
            if until and kind in until:
                return kind
        return None

    def screenshot(self, path):
        if not self.surface:
            print("  (no surface yet)")
            return
        m, w, h, stride = self.surface
        # 32-bit BMP, top-down (negative height); BGRX rows are what BMP expects.
        header = struct.pack("<2sIHHI", b"BM", 54 + w * h * 4, 0, 0, 54) + \
            struct.pack("<IiiHHIIiiII", 40, w, -h, 1, 32, 0, w * h * 4, 2835, 2835, 0, 0)
        with open(path, "wb") as f:
            f.write(header)
            for y in range(h):
                f.write(m[y * stride:y * stride + w * 4])
        print(f"  saved {path} ({w}x{h}, {self.dirty} updates so far)")

    def key(self, code, down, extended=False):
        self.proc.stdin.write(f"KEY {1 if down else 0} {code} {1 if extended else 0}\n")

    def type_text(self, text):
        print(f"  -> typing {text!r}")
        for ch in text:
            shift = ch.isupper()
            code = SCANCODES.get(ch.lower())
            if code is None:
                continue
            if shift:
                self.key(SHIFT, True)
            self.key(code, True)
            self.key(code, False)
            if shift:
                self.key(SHIFT, False)
            self.proc.stdin.flush()
            time.sleep(0.02)

    def click(self, x, y, button=0x1000):
        self.send(f"MOUSE 2048 {x} {y}")
        self.send(f"MOUSE {0x8000 | button} {x} {y}")
        self.send(f"MOUSE {button} {x} {y}")

    def close(self):
        try:
            self.send("QUIT")
            self.proc.stdin.close()
        except Exception:
            pass
        try:
            self.proc.wait(10)
        except subprocess.TimeoutExpired:
            self.proc.kill()
        print(f"  helper exit code {self.proc.returncode}")


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("helper")
    p.add_argument("--host", required=True)
    p.add_argument("--port", type=int, default=3389)
    p.add_argument("--user", default="")
    p.add_argument("--password-file", help="file whose first line is the password (kept off the command line)")
    p.add_argument("--size", default="1280x800")
    p.add_argument("--nla", action="store_true", help="allow NLA (default: TLS only, as for servers like xrdp)")
    p.add_argument("--cert-answer", type=int, default=2, help="0 reject, 1 trust and remember, 2 this session")
    p.add_argument("--type", dest="text", help="text to type once connected (letters, digits, space, - . / and \\n)")
    p.add_argument("--click", help="x,y to left-click once connected")
    p.add_argument("--resize", help="WxH to request once connected")
    p.add_argument("--clip", help="clipboard text to offer once connected")
    p.add_argument("--hold", type=float, default=0, help="seconds to keep the session open at the end")
    p.add_argument("--out", default=tempfile.gettempdir(), help="folder for screenshots")
    p.add_argument("--arg", action="append", default=[], help="extra FreeRDP argument (repeatable)")
    a = p.parse_args()

    password = ""
    if a.password_file:
        with open(os.path.expanduser(a.password_file)) as f:
            password = f.readline().strip()
    args = [f"/v:{a.host}:{a.port}", f"/size:{a.size}", "+dynamic-resolution", "+clipboard", "/bpp:32"]
    if a.user:
        args.append(f"/u:{a.user}")
    if not a.nla:
        args.append("/sec:tls")
    args += a.arg
    os.makedirs(a.out, exist_ok=True)

    print(f"Starting {a.helper} -> {a.host}:{a.port}")
    h = Helper(a.helper, args, password)
    try:
        r = h.pump(60, until={"CONNECTED", "END", "EOF"}, cert_answer=a.cert_answer)
        if r != "CONNECTED":
            print("FAILED: not connected")
            return 1
        print("CONNECTED")
        h.pump(6)
        h.screenshot(os.path.join(a.out, "1-connected.bmp"))
        if a.click:
            x, y = (int(v) for v in a.click.split(","))
            h.click(x, y)
            h.pump(3)
        if a.text:
            h.type_text(a.text)
            h.pump(3)
            h.screenshot(os.path.join(a.out, "2-typed.bmp"))
        if a.clip:
            h.send("CLIP " + b64(a.clip))
            h.pump(2)
        if a.resize:
            w, hh = a.resize.lower().split("x")
            h.send(f"RESIZE {w} {hh}")
            h.pump(8, until={"SURFACE"})
            h.pump(3)
            h.screenshot(os.path.join(a.out, "3-resized.bmp"))
        if a.hold:
            h.pump(a.hold)
        if h.ended:
            print("FAILED: the session ended early")
            return 1
        print("OK")
        return 0
    finally:
        h.close()
        print(f"  helper diagnostics: {h.stderr.name}")


if __name__ == "__main__":
    sys.exit(main())
