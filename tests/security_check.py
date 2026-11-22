#!/usr/bin/env python3
"""Security regression checks for hwp-ai (hostile files, hostile arguments, the MCP boundary).

Usage: python3 tests/security_check.py <hwp-ai binary> <work dir>

Every case runs in its own folder below <work dir>. Each case prints [PASS] or [FAIL];
the exit code is 1 when any case failed. Python 3 standard library only.

A "clean failure" is an exit code from 1 to 4 (the documented CLI exit codes). A signal,
an out-of-memory kill, an unhandled .NET exception (134, 0xE0434352) or an access
violation (0xC0000005) shows up as some other code and counts as a crash.
"""
import json
import os
import queue
import shutil
import struct
import subprocess
import sys
import tempfile
import threading
import time
import zipfile
import zlib

if len(sys.argv) < 3:
    print("usage: security_check.py <hwp-ai binary> <work dir>", file=sys.stderr)
    sys.exit(2)

BIN = os.path.abspath(sys.argv[1])
WORK = os.path.abspath(sys.argv[2])
HERE = os.path.dirname(os.path.abspath(__file__))
FIXTURES = os.path.join(HERE, "fixtures")
IS_WIN = os.name == "nt"

ENV = dict(os.environ)
ENV["PYTHONIOENCODING"] = "utf-8"
ENV["PYTHONUTF8"] = "1"
ENV.pop("HWPAI_DEBUG", None)
ENV.pop("HWPAI_ROOT", None)

os.makedirs(WORK, exist_ok=True)

RESULTS = []          # (name, failures, skipped)
CASE_DIRS = []


class Skip(Exception):
    pass


# ---------------------------------------------------------------- helpers

def new_dir(name):
    d = tempfile.mkdtemp(prefix="sec-" + name + "-", dir=WORK)
    CASE_DIRS.append(d)
    return d


def run_bin(args, timeout=15, env=None):
    """Runs the binary. Returns (exit code or None on timeout, combined output, seconds)."""
    start = time.time()
    try:
        p = subprocess.run([BIN] + list(args), stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                           stderr=subprocess.PIPE, timeout=timeout, env=env or ENV)
    except subprocess.TimeoutExpired:
        return None, "", time.time() - start
    out = (p.stdout or b"").decode("utf-8", "replace") + (p.stderr or b"").decode("utf-8", "replace")
    return p.returncode, out, time.time() - start


def is_clean(code):
    return code is not None and 0 <= code <= 4


def is_clean_failure(code):
    return code is not None and 1 <= code <= 4


def describe(code, out):
    return "exit %r, output: %s" % (code, out.strip()[:300])


def base_hwpx(dest, text="Hello security"):
    """A small valid .hwpx made by the binary itself."""
    code, out, _ = run_bin(["create", dest, "--text", text, "--table", "A|B\nC|D", "--json"], timeout=60)
    if code != 0:
        raise RuntimeError("could not create a base document: " + describe(code, out))
    return dest


def read_zip(path):
    with zipfile.ZipFile(path) as z:
        return [(i.filename, z.read(i.filename)) for i in z.infolist()]


def write_zip(path, entries):
    """entries: list of (name, bytes). Names are stored exactly as given (no sanitising)."""
    with zipfile.ZipFile(path, "w", zipfile.ZIP_DEFLATED) as z:
        for name, data in entries:
            zi = zipfile.ZipInfo("placeholder")
            zi.filename = name
            zi.compress_type = zipfile.ZIP_DEFLATED
            zi.external_attr = 0o644 << 16
            z.writestr(zi, data)


def tiny_png():
    def chunk(kind, data):
        body = kind + data
        return struct.pack(">I", len(data)) + body + struct.pack(">I", zlib.crc32(body) & 0xFFFFFFFF)
    header = struct.pack(">IIBBBBB", 1, 1, 8, 2, 0, 0, 0)
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header) + chunk(b"IDAT", zlib.compress(b"\x00\xff\x00\x00")) + chunk(b"IEND", b"")


def files_named(root, names):
    found = []
    for base, _dirs, files in os.walk(root):
        for f in files:
            if f in names:
                found.append(os.path.join(base, f))
    return found


# ---------------------------------------------------------------- MCP client

class Mcp:
    def __init__(self, root, extra_env=None):
        env = dict(ENV)
        if extra_env:
            env.update(extra_env)
        self.proc = subprocess.Popen([BIN, "mcp", "--root", root], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                     stderr=subprocess.PIPE, env=env)
        self.lines = queue.Queue()
        self.next_id = 0
        threading.Thread(target=self._pump_out, daemon=True).start()
        threading.Thread(target=self._pump_err, daemon=True).start()

    def _pump_out(self):
        for raw in iter(self.proc.stdout.readline, b""):
            self.lines.put(raw.decode("utf-8", "replace"))
        self.lines.put(None)

    def _pump_err(self):
        for _ in iter(self.proc.stderr.readline, b""):
            pass

    def send_raw(self, text):
        self.proc.stdin.write((text + "\n").encode("utf-8"))
        self.proc.stdin.flush()

    def recv(self, timeout=90):
        try:
            line = self.lines.get(timeout=timeout)
        except queue.Empty:
            raise RuntimeError("no reply from the MCP server within %d seconds" % timeout)
        if line is None:
            raise RuntimeError("the MCP server closed its output (exit code %r)" % self.proc.poll())
        return json.loads(line)

    def request(self, method, params=None):
        self.next_id += 1
        msg = {"jsonrpc": "2.0", "id": self.next_id, "method": method}
        if params is not None:
            msg["params"] = params
        self.send_raw(json.dumps(msg))
        return self.recv_for(self.next_id)

    def recv_for(self, want_id, attempts=4):
        for _ in range(attempts):
            resp = self.recv()
            if resp.get("id") == want_id:
                return resp
        raise RuntimeError("no reply with id %r" % want_id)

    def call(self, name, args):
        return self.request("tools/call", {"name": name, "arguments": args})

    def close(self):
        try:
            self.proc.stdin.close()
        except Exception:
            pass
        try:
            self.proc.wait(timeout=30)
        except subprocess.TimeoutExpired:
            self.proc.kill()


def is_tool_error(resp):
    r = resp.get("result")
    return r is not None and r.get("isError") is True


def is_tool_ok(resp):
    r = resp.get("result")
    return r is not None and r.get("isError") is False


def tool_code(resp):
    try:
        return json.loads(resp["result"]["content"][0]["text"])["error"]["code"]
    except Exception:
        return None


def tool_text(resp):
    try:
        return resp["result"]["content"][0]["text"]
    except Exception:
        return ""


def start_mcp(case_name):
    d = new_dir(case_name)
    root = os.path.join(d, "root")
    os.makedirs(root)
    m = Mcp(root)
    r = m.request("initialize", {"protocolVersion": "2025-06-18", "capabilities": {},
                                 "clientInfo": {"name": "security-check", "version": "0"}})
    if "result" not in r:
        m.close()
        raise RuntimeError("initialize failed: %r" % r)
    m.send_raw(json.dumps({"jsonrpc": "2.0", "method": "notifications/initialized"}))
    return m, d, root


# ---------------------------------------------------------------- cases

def case_zip_bomb():
    d = new_dir("zipbomb")
    problems = []
    base = base_hwpx(os.path.join(d, "base.hwpx"))
    entries = [(n, b) for n, b in read_zip(base) if n != "Contents/section0.xml"]

    # 1. One XML entry that is 80 MB of zero bytes (a few hundred KB compressed).
    big = os.path.join(d, "bomb-big.hwpx")
    with zipfile.ZipFile(big, "w", zipfile.ZIP_DEFLATED) as z:
        for n, b in entries:
            z.writestr(n, b)
        zi = zipfile.ZipInfo("Contents/section0.xml")
        zi.compress_type = zipfile.ZIP_DEFLATED
        with z.open(zi, "w", force_zip64=True) as w:
            chunk = b"\x00" * (1024 * 1024)
            for _ in range(80):
                w.write(chunk)

    # 2. More than 10,500 small entries.
    many = os.path.join(d, "bomb-many.hwpx")
    with zipfile.ZipFile(many, "w", zipfile.ZIP_DEFLATED) as z:
        for n, b in read_zip(base):
            z.writestr(n, b)
        for i in range(10600):
            z.writestr("Contents/pad%05d.xml" % i, b"<a/>")

    for label, path in (("80 MB entry", big), ("10600 entries", many)):
        for cmd in ("read", "stats", "layout"):
            code, out, secs = run_bin([cmd, path, "--json"], timeout=15)
            if code is None:
                problems.append("%s: %s did not finish within 15 seconds" % (label, cmd))
            elif not is_clean_failure(code):
                problems.append("%s: %s -> %s" % (label, cmd, describe(code, out)))
    return problems


def evil_entries(base):
    keep = read_zip(base)
    payload = b"<evil>zip-slip-marker</evil>"
    names = ["../../outside_evil.xml", "..\\..\\outside_evil.xml", "\\evil.xml", "/evil.xml",
             "Contents/../../outside_evil.xml", "C:/evil.xml"]
    return keep + [(n, payload) for n in names]


def case_zip_slip():
    d = new_dir("zipslip")
    problems = []
    base = base_hwpx(os.path.join(d, "base.hwpx"))
    nest = os.path.join(d, "a", "b")
    os.makedirs(nest)
    evil = os.path.join(nest, "evil.hwpx")
    write_zip(evil, evil_entries(base))
    targets = {"outside_evil.xml", "evil.xml"}
    before = set(files_named(d, targets))
    commands = [
        ["read", evil, "--json"],
        ["stats", evil, "--json"],
        ["layout", evil, "--json"],
        ["export", evil, "--out", os.path.join(d, "a", "out.hwpx"), "--json"],
        ["export", evil, "--out", os.path.join(d, "a", "out.pdf"), "--json"],
        ["insert-text", evil, "--text", "x", "--json"],
    ]
    for args in commands:
        code, out, _ = run_bin(args, timeout=30)
        if not is_clean(code):
            problems.append("%s -> %s" % (args[0], describe(code, out)))
    # The folder that holds the archive and every parent up to the case folder must stay free of the entries.
    leaked = [p for p in files_named(d, targets) if p not in before]
    if leaked:
        problems.append("files were created by archive entries: %s" % leaked)
    if not IS_WIN and os.path.exists("/evil.xml"):
        problems.append("/evil.xml was created")
    return problems


def case_xxe():
    d = new_dir("xxe")
    problems = []
    base = base_hwpx(os.path.join(d, "base.hwpx"))
    canary = os.path.join(d, "canary.txt")
    token = "XXE-CANARY-7f3a91c2"
    with open(canary, "w", encoding="utf-8") as f:
        f.write(token)
    uri = "file:///" + canary.replace("\\", "/").lstrip("/")
    payloads = {
        "external": '<?xml version="1.0" encoding="UTF-8"?>\n<!DOCTYPE doc [<!ENTITY xxe SYSTEM "%s">]>\n'
                    '<doc>&xxe;</doc>' % uri,
        "passwd": '<?xml version="1.0" encoding="UTF-8"?>\n<!DOCTYPE doc [<!ENTITY xxe SYSTEM "file:///etc/passwd">]>\n'
                  '<doc>&xxe;</doc>',
        "internal": '<?xml version="1.0" encoding="UTF-8"?>\n<!DOCTYPE doc [<!ENTITY a "aaaaaaaaaa">'
                    '<!ENTITY b "&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;"><!ENTITY c "&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;">]>\n'
                    '<doc>&c;</doc>',
    }
    for label, xml in payloads.items():
        path = os.path.join(d, "xxe-%s.hwpx" % label)
        entries = [(n, b) for n, b in read_zip(base) if n != "Contents/section0.xml"]
        entries.append(("Contents/section0.xml", xml.encode("utf-8")))
        write_zip(path, entries)
        for cmd in ("read", "layout"):
            code, out, _ = run_bin([cmd, path, "--json"], timeout=15)
            if not is_clean_failure(code):
                problems.append("%s: %s was not refused: %s" % (label, cmd, describe(code, out)))
            if token in out or "root:x:" in out or "root:*:" in out:
                problems.append("%s: %s leaked file content: %s" % (label, cmd, out.strip()[:200]))
    return problems


def case_encrypted_hwp():
    d = new_dir("encrypted")
    problems = []
    src = os.path.join(FIXTURES, "sample.hwp")
    if not os.path.isfile(src):
        raise Skip("tests/fixtures/sample.hwp not found")
    with open(src, "rb") as f:
        data = bytearray(f.read())
    # The FileHeader stream starts with this signature; version is at +32 and the flags word at +36.
    sig = b"HWP Document File"
    pos = bytes(data).find(sig)
    if pos < 0 or pos + 40 > len(data):
        raise Skip("FileHeader signature not found in the sample .hwp")
    flags = struct.unpack_from("<I", data, pos + 36)[0]
    struct.pack_into("<I", data, pos + 36, flags | 0x2)
    path = os.path.join(d, "encrypted.hwp")
    with open(path, "wb") as f:
        f.write(data)
    if struct.unpack_from("<I", open(path, "rb").read(), pos + 36)[0] & 0x2 == 0:
        problems.append("test setup failed: the encryption bit was not set")
    for cmd in ("read", "stats", "layout"):
        code, out, _ = run_bin([cmd, path, "--json"], timeout=30)
        if code is None:
            problems.append("%s did not finish" % cmd)
        elif code == 0:
            problems.append("%s accepted an encrypted .hwp: %s" % (cmd, describe(code, out)))
        elif not is_clean_failure(code):
            problems.append("%s crashed: %s" % (cmd, describe(code, out)))
    # The unmodified sample must still read, so the failure above comes from the flag.
    code, out, _ = run_bin(["read", src, "--json"], timeout=30)
    if code != 0:
        problems.append("the unmodified sample.hwp no longer reads: " + describe(code, out))
    return problems


def case_cli_numbers():
    d = new_dir("numbers")
    problems = []
    doc = os.path.join(d, "n.hwpx")
    base_hwpx(doc, text="Hello security")
    png = os.path.join(d, "sign.png")
    with open(png, "wb") as f:
        f.write(tiny_png())

    code, out, _ = run_bin(["split-cell", doc, "--table", "0", "--row", "0", "--col", "0",
                            "--rows", "999999", "--cols", "999999", "--json"], timeout=30)
    if not is_clean_failure(code):
        problems.append("split-cell 999999x999999: " + describe(code, out))
    elif "E_INVALID_OPTION" not in out:
        problems.append("split-cell 999999x999999 did not report E_INVALID_OPTION: " + describe(code, out))

    cases = [
        ("page-setup --top NaN", ["page-setup", doc, "--top", "NaN", "--json"]),
        ("page-setup --left Infinity", ["page-setup", doc, "--left", "Infinity", "--json"]),
        ("format --size Infinity", ["format", doc, "--match", "Hello", "--size", "Infinity", "--json"]),
        ("format --size NaN", ["format", doc, "--match", "Hello", "--size", "NaN", "--json"]),
        ("sign-image --width NaN", ["sign-image", doc, "--image", png, "--match", "Hello", "--width", "NaN", "--json"]),
        ("columns --gap Infinity", ["columns", doc, "--count", "2", "--gap", "Infinity", "--json"]),
    ]
    for label, args in cases:
        code, out, _ = run_bin(args, timeout=30)
        if not is_clean_failure(code):
            problems.append("%s: %s" % (label, describe(code, out)))

    # The document must still be readable after all the refused edits.
    code, out, _ = run_bin(["read", doc, "--json"], timeout=30)
    if code != 0 or "Hello security" not in out:
        problems.append("document damaged by refused edits: " + describe(code, out))
    return problems


def case_surrogates():
    d = new_dir("surrogates")
    problems = []

    emoji = os.path.join(d, "emoji.hwpx")
    code, out, _ = run_bin(["create", emoji, "--text", "Rocket \U0001F680 launch \U00020BB7", "--json"], timeout=60)
    if code != 0:
        problems.append("create with emoji: " + describe(code, out))
    else:
        for name in ("out.png", "out.pdf"):
            target = os.path.join(d, name)
            code, out, _ = run_bin(["export", emoji, "--out", target, "--json"], timeout=60)
            if not is_clean(code):
                problems.append("export emoji to %s: %s" % (name, describe(code, out)))
            elif code == 0 and not (os.path.isfile(target) or files_named(d, {"out-1.png"})):
                problems.append("export emoji to %s reported success but wrote nothing" % name)
        code, out, _ = run_bin(["read", emoji, "--json"], timeout=30)
        if code != 0 or "\U0001F680" not in out.replace("\\ud83d\\ude80", "\U0001F680"):
            problems.append("emoji did not read back: " + describe(code, out))

    # A lone high surrogate written as raw (invalid) UTF-8 bytes inside the section XML.
    lone = os.path.join(d, "lone.hwpx")
    code, out, _ = run_bin(["create", lone, "--text", "ZZMARK", "--json"], timeout=60)
    if code != 0:
        problems.append("create for the lone surrogate case: " + describe(code, out))
        return problems
    entries = []
    for n, b in read_zip(lone):
        if n.startswith("Contents/section") and b"ZZMARK" in b:
            b = b.replace(b"ZZMARK", b"A\xed\xa0\x80B")
        entries.append((n, b))
    write_zip(lone, entries)
    # A lone surrogate as a numeric character reference, which the XML parser must refuse.
    ref = os.path.join(d, "ref.hwpx")
    shutil.copyfile(os.path.join(d, "emoji.hwpx"), ref)
    code, out, _ = run_bin(["create", ref, "--text", "ZZMARK", "--json"], timeout=60)
    entries = []
    for n, b in read_zip(ref):
        if n.startswith("Contents/section") and b"ZZMARK" in b:
            b = b.replace(b"ZZMARK", b"A&#xD800;B")
        entries.append((n, b))
    write_zip(ref, entries)
    for label, path in (("raw bytes", lone), ("char reference", ref)):
        for args in (["read", path, "--json"],
                     ["export", path, "--out", os.path.join(d, "s-%s.png" % label.split()[0]), "--json"],
                     ["export", path, "--out", os.path.join(d, "s-%s.pdf" % label.split()[0]), "--json"]):
            code, out, _ = run_bin(args, timeout=60)
            if not is_clean(code):
                problems.append("lone surrogate (%s) %s: %s" % (label, args[0], describe(code, out)))
    return problems


def case_redos():
    d = new_dir("redos")
    problems = []
    hwpx = base_hwpx(os.path.join(d, "r.hwpx"))
    hml = os.path.join(d, "r.hml")
    code, out, _ = run_bin(["export", hwpx, "--out", hml, "--json"], timeout=60)
    if code != 0:
        raise RuntimeError("could not make a base .hml: " + describe(code, out))
    with open(hml, "rb") as f:
        original = f.read()
    run_bin(["help"], timeout=60)  # warm start

    evil_parts = {
        "unterminated attribute": b'<TEXT a="' + b'\\' * 60000 + b'">',
        "quote storm": b'<P ' + b'a="" ' * 20000 + b'/>',
        "nested open tags": b'<' + b'P ' * 30000,
        "attribute spaces": b'<CHAR a=' + b' ' * 60000 + b'"x',
    }
    for label, part in evil_parts.items():
        path = os.path.join(d, "evil.hml")
        marker = original.rfind(b"</")
        data = original[:marker] + part + original[marker:] if marker > 0 else original + part
        with open(path, "wb") as f:
            f.write(data)
        for cmd in ("read", "stats"):
            code, out, secs = run_bin([cmd, path, "--json"], timeout=5)
            if code is None:
                problems.append("%s: %s hung (more than 5 seconds)" % (label, cmd))
            elif not is_clean(code):
                problems.append("%s: %s crashed: %s" % (label, cmd, describe(code, out)))
    return problems


def case_mcp_root_fail_closed():
    d = new_dir("mcproot")
    problems = []
    missing = os.path.join(d, "does-not-exist")
    attempts = [
        ("--root empty", ["mcp", "--root", ""], None),
        ("--root blank", ["mcp", "--root", "  "], None),
        ("--root .", ["mcp", "--root", "."], None),
        ("--root relative", ["mcp", "--root", "some/relative/dir"], None),
        ("--root missing folder", ["mcp", "--root", missing], None),
        ("HWPAI_ROOT blank", ["mcp"], {"HWPAI_ROOT": " "}),
        ("HWPAI_ROOT relative", ["mcp"], {"HWPAI_ROOT": "."}),
    ]
    for label, args, extra in attempts:
        env = dict(ENV)
        if extra:
            env.update(extra)
        code, out, secs = run_bin(args, timeout=15, env=env)
        if code is None:
            problems.append("%s: the server kept running (fail-open)" % label)
        elif not is_clean_failure(code):
            problems.append("%s: expected a non-zero exit, got %s" % (label, describe(code, out)))
    return problems


def case_mcp_survives_bad_json():
    m, d, root = start_mcp("mcpbad")
    problems = []
    try:
        m.send_raw('{"jsonrpc":"2.0","id":1,"method":5}')
        r = m.recv()
        if "error" not in r:
            problems.append("a non-string method got no error reply: %r" % r)
        m.send_raw('{"jsonrpc":"2.0","id":2,"id":3,"method":"ping"}')
        m.recv()
        m.send_raw("[1,2,3]")
        for _ in range(3):
            r = m.recv()
            if r.get("error", {}).get("code") != -32600:
                problems.append("invalid batch element should answer -32600: %r" % r)
        m.send_raw("this is not json")
        r = m.recv()
        if r.get("error", {}).get("code") != -32700:
            problems.append("invalid JSON should answer -32700: %r" % r)
        m.send_raw('{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":5,"arguments":7}}')
        m.recv()
        r = m.request("tools/list")
        names = [t.get("name") for t in r.get("result", {}).get("tools", [])]
        if "hwp_read" not in names or "hwp_command" not in names:
            problems.append("tools/list after bad messages is wrong: %r" % r)
        if m.proc.poll() is not None:
            problems.append("the server exited after bad messages (code %r)" % m.proc.poll())
    finally:
        m.close()
    return problems


def case_mcp_create_extensions():
    m, d, root = start_mcp("mcpext")
    problems = []
    try:
        for ext in (".txt", ".sh", ".exe", ".bashrc", ".docx", ""):
            name = "evil" + ext if ext else "evil_noext"
            r = m.call("hwp_create", {"file": name, "text": "x"})
            if not is_tool_error(r):
                problems.append("hwp_create accepted %r: %r" % (name, r))
            if os.path.exists(os.path.join(root, name)):
                problems.append("hwp_create wrote %r" % name)
        r = m.call("hwp_create", {"file": "good.hwpx", "text": "x"})
        if not is_tool_ok(r):
            problems.append("hwp_create refused a normal .hwpx: %r" % r)
        # An existing file is not replaced without overwrite.
        r = m.call("hwp_create", {"file": "good.hwpx", "text": "second"})
        if not (is_tool_error(r) and tool_code(r) == "E_FILE_EXISTS"):
            problems.append("hwp_create over an existing file should be E_FILE_EXISTS: %r" % r)
        r = m.call("hwp_export", {"file": "good.hwpx", "out": "x.txt"})
        if not is_tool_error(r):
            problems.append("hwp_export accepted a .txt output: %r" % r)
        if IS_WIN:
            for name in ("CON.hwpx", "NUL.hwpx", "good.hwpx:stream"):
                r = m.call("hwp_create", {"file": name, "text": "x", "overwrite": True})
                if not is_tool_error(r):
                    problems.append("hwp_create accepted the Windows name %r: %r" % (name, r))
    finally:
        m.close()
    return problems


def case_mcp_command_limits():
    m, d, root = start_mcp("mcpcmd")
    problems = []
    outside = os.path.join(d, "outside_out.hwpx")
    try:
        r = m.call("hwp_create", {"file": "doc.hwpx", "text": "Hello command", "table": "A|B\nC|D"})
        if not is_tool_ok(r):
            raise RuntimeError("hwp_create failed: %r" % r)
        png = os.path.join(root, "sign.png")
        with open(png, "wb") as f:
            f.write(tiny_png())

        r = m.call("hwp_command", {"command": "sign-image", "file": "doc.hwpx",
                                   "args": ["--image", "sign.png", "--match", "Hello"]})
        if not is_tool_error(r):
            problems.append("hwp_command sign-image was not refused: %r" % r)
        r = m.call("hwp_command", {"command": "format", "file": "doc.hwpx",
                                   "args": ["--match", "Hello", "--image", png]})
        if not is_tool_error(r):
            problems.append("hwp_command --image was not refused: %r" % r)
        r = m.call("hwp_command", {"command": "format", "file": "doc.hwpx",
                                   "args": ["--match", "Hello", "--IMAGE=" + png]})
        if not is_tool_error(r):
            problems.append("hwp_command --IMAGE=value was not refused: %r" % r)
        for spelling in ("--OUT", "--Out", "--out"):
            r = m.call("hwp_command", {"command": "set-table", "file": "doc.hwpx",
                                       "args": ["--rows", "a|b", spelling, outside]})
            if not is_tool_error(r):
                problems.append("hwp_command %s outside the root was not refused: %r" % (spelling, r))
        r = m.call("hwp_command", {"command": "set-table", "file": "doc.hwpx",
                                   "args": ["--rows", "a|b", "--OUT=" + outside]})
        if not is_tool_error(r):
            problems.append("hwp_command --OUT=value outside the root was not refused: %r" % r)
        if os.path.exists(outside):
            problems.append("a file was written outside the root: " + outside)
        for forced in ("--force", "--FORCE", "--force=true"):
            r = m.call("hwp_command", {"command": "format", "file": "doc.hwpx", "args": ["--match", "Hello", forced]})
            if not is_tool_error(r):
                problems.append("hwp_command %s inside args was not refused: %r" % (forced, r))
        r = m.call("hwp_command", {"command": "format doc.hwpx --match Hello --force"})
        if not is_tool_error(r):
            problems.append("--force inside a whole command line was not refused: %r" % r)
        for helper in ("-h", "--help", "/?"):
            r = m.call("hwp_command", {"command": "format", "file": "doc.hwpx", "args": [helper]})
            if not is_tool_error(r):
                problems.append("hwp_command help word %r was not refused: %r" % (helper, r))
        # A command that has its own tool, or that does not exist, is not reachable here.
        for other in ("read", "export", "mcp", "setup"):
            r = m.call("hwp_command", {"command": other, "file": "doc.hwpx"})
            if not is_tool_error(r):
                problems.append("hwp_command ran %r: %r" % (other, r))
    finally:
        m.close()
    return problems


def case_mcp_text_is_not_a_flag():
    m, d, root = start_mcp("mcptext")
    problems = []
    try:
        r = m.call("hwp_create", {"file": "flags.hwpx", "text": "--force"})
        if not is_tool_ok(r):
            problems.append("hwp_create with text --force failed: %r" % r)
        r = m.call("hwp_insert_text", {"file": "flags.hwpx", "text": "-h"})
        if not is_tool_ok(r):
            problems.append("hwp_insert_text with text -h failed: %r" % r)
        r = m.call("hwp_insert_text", {"file": "flags.hwpx", "text": "--json"})
        if not is_tool_ok(r):
            problems.append("hwp_insert_text with text --json failed: %r" % r)
        r = m.call("hwp_insert_text", {"file": "flags.hwpx", "text": "/?"})
        if not is_tool_ok(r):
            problems.append("hwp_insert_text with text /? failed: %r" % r)
        r = m.call("hwp_read", {"file": "flags.hwpx"})
        text = tool_text(r)
        if not is_tool_ok(r):
            problems.append("hwp_read failed: %r" % r)
        for want in ("--force", "-h", "--json", "/?"):
            if want not in text:
                problems.append("the text %r was not stored as paragraph text: %r" % (want, text[:300]))
        # hwp_replace values travel the same way.
        r = m.call("hwp_replace", {"file": "flags.hwpx", "old": "--force", "new": "--help"})
        if not is_tool_ok(r):
            problems.append("hwp_replace of --force with --help failed: %r" % r)
        text = tool_text(m.call("hwp_read", {"file": "flags.hwpx"}))
        if "--help" not in text:
            problems.append("hwp_replace did not store --help as text: %r" % text[:300])
    finally:
        m.close()
    return problems


def case_mcp_symlinks():
    if IS_WIN:
        raise Skip("symbolic links need extra rights on Windows; POSIX only")
    m, d, root = start_mcp("mcplink")
    problems = []
    outside = os.path.join(d, "outside")
    os.makedirs(outside)
    victim = os.path.join(outside, "victim.hwpx")
    base_hwpx(victim, text="Outside text")
    before = open(victim, "rb").read()
    try:
        try:
            os.symlink(victim, os.path.join(root, "link_existing.hwpx"))
            os.symlink(os.path.join(outside, "new_file.hwpx"), os.path.join(root, "link_dangling.hwpx"))
            os.symlink(outside, os.path.join(root, "linkdir"))
            os.symlink("link_dangling2.hwpx", os.path.join(root, "link_dangling1.hwpx"))
            os.symlink(os.path.join(outside, "new_chain.hwpx"), os.path.join(root, "link_dangling2.hwpx"))
        except OSError as ex:
            raise Skip("cannot create symbolic links here: %s" % ex)

        r = m.call("hwp_read", {"file": "link_existing.hwpx"})
        if not (is_tool_error(r) and tool_code(r) == "E_PATH_OUTSIDE_ROOT"):
            problems.append("read through a link to an outside file: %r" % r)
        if "Outside text" in tool_text(r):
            problems.append("outside content leaked through a link")
        r = m.call("hwp_insert_text", {"file": "link_existing.hwpx", "text": "tamper"})
        if not is_tool_error(r):
            problems.append("write through a link to an outside file: %r" % r)
        if open(victim, "rb").read() != before:
            problems.append("the outside file was modified through a link")

        for name in ("link_dangling.hwpx", "link_dangling1.hwpx"):
            r = m.call("hwp_create", {"file": name, "text": "x", "overwrite": True})
            if not (is_tool_error(r) and tool_code(r) == "E_PATH_OUTSIDE_ROOT"):
                problems.append("hwp_create on a dangling link %s: %r" % (name, r))
            r = m.call("hwp_insert_text", {"file": name, "text": "x"})
            if not is_tool_error(r):
                problems.append("hwp_insert_text on a dangling link %s: %r" % (name, r))
            r = m.call("hwp_read", {"file": name})
            if not is_tool_error(r):
                problems.append("hwp_read on a dangling link %s: %r" % (name, r))
        r = m.call("hwp_export", {"file": "link_existing.hwpx", "out": "link_dangling.hwpx"})
        if not is_tool_error(r):
            problems.append("hwp_export onto a dangling link: %r" % r)
        r = m.call("hwp_create", {"file": "linkdir/inside.hwpx", "text": "x"})
        if not (is_tool_error(r) and tool_code(r) == "E_PATH_OUTSIDE_ROOT"):
            problems.append("hwp_create below a folder link that leaves the root: %r" % r)
        r = m.call("hwp_create", {"file": "linkdir/deep/inside.hwpx", "text": "x"})
        if not is_tool_error(r):
            problems.append("hwp_create below a folder link (deep path): %r" % r)

        created = [n for n in os.listdir(outside) if n != "victim.hwpx"]
        if created:
            problems.append("files appeared outside the root: %s" % created)

        # A link that stays inside the root is fine.
        r = m.call("hwp_create", {"file": "real.hwpx", "text": "inside"})
        os.symlink(os.path.join(root, "real.hwpx"), os.path.join(root, "link_inside.hwpx"))
        r = m.call("hwp_read", {"file": "link_inside.hwpx"})
        if not is_tool_ok(r):
            problems.append("a link that stays inside the root was refused: %r" % r)
    finally:
        m.close()
    return problems


CASES = [
    ("zip bomb (.hwpx): oversized entry and too many entries end in a clean error", case_zip_bomb),
    ("zip-slip (.hwpx): entries with ../ and \\ and drive paths write nothing", case_zip_slip),
    ("XXE and DTD (.hwpx): DOCTYPE with entities is refused, nothing leaks", case_xxe),
    ("encrypted .hwp: refused with a clean error", case_encrypted_hwp),
    ("CLI numbers: huge split-cell, NaN and Infinity options are refused", case_cli_numbers),
    ("surrogates: emoji and lone surrogates do not crash read or export", case_surrogates),
    ("ReDoS (.hml): pathological markup ends within 5 seconds", case_redos),
    ("MCP: --root empty, relative or missing fails closed", case_mcp_root_fail_closed),
    ("MCP: server survives malformed JSON-RPC", case_mcp_survives_bad_json),
    ("MCP: hwp_create refuses .txt .sh .exe and other extensions", case_mcp_create_extensions),
    ("MCP: hwp_command blocks sign-image, --image, --OUT outside, --force, help words", case_mcp_command_limits),
    ("MCP: text values --force and -h are stored as paragraph text", case_mcp_text_is_not_a_flag),
    ("MCP: symbolic links and dangling links out of the root are refused (POSIX)", case_mcp_symlinks),
]


def main():
    if not os.path.isfile(BIN):
        print("[FAIL] binary not found: " + BIN)
        return 1
    failed = 0
    for name, fn in CASES:
        try:
            problems = fn()
            if problems:
                failed += 1
                print("[FAIL] " + name)
                for p in problems:
                    print("       - " + p)
            else:
                print("[PASS] " + name)
        except Skip as s:
            print("[SKIP] %s (%s)" % (name, s))
        except Exception as ex:
            failed += 1
            print("[FAIL] %s: %s: %s" % (name, type(ex).__name__, ex))
    if failed == 0:
        for d in CASE_DIRS:
            shutil.rmtree(d, ignore_errors=True)
        print("security_check: all passed")
        return 0
    print("security_check: %d case(s) FAILED (work folders kept in %s)" % (failed, WORK))
    return 1


if __name__ == "__main__":
    sys.exit(main())
