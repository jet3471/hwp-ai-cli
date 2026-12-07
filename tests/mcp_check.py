#!/usr/bin/env python3
"""Checks `hwp-ai mcp` over stdio.

Usage: mcp_check.py <hwp-ai binary> <root as the binary sees it> <same root as this script sees it>
Prints one line per failed check and exits 1 if any check failed.
"""
import json
import os
import subprocess
import sys

BIN, ROOT_FOR_BIN, ROOT_LOCAL = sys.argv[1], sys.argv[2], sys.argv[3]
NAME = "홍길동"  # a Korean placeholder name
failures = []


def check(cond, what):
    if not cond:
        failures.append(what)


proc = subprocess.Popen(
    [BIN, "mcp", "--root", ROOT_FOR_BIN],
    stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
)
next_id = [0]


def send(obj):
    proc.stdin.write((json.dumps(obj, ensure_ascii=False) + "\n").encode("utf-8"))
    proc.stdin.flush()


def request(method, params=None):
    next_id[0] += 1
    msg = {"jsonrpc": "2.0", "id": next_id[0], "method": method}
    if params is not None:
        msg["params"] = params
    send(msg)
    line = proc.stdout.readline()
    if not line:
        raise SystemExit("server closed stdout; stderr: " + proc.stderr.read().decode("utf-8", "replace"))
    resp = json.loads(line.decode("utf-8"))
    if resp.get("id") != next_id[0]:
        failures.append("response id %r does not match request id %r" % (resp.get("id"), next_id[0]))
    return resp


def call(name, args):
    resp = request("tools/call", {"name": name, "arguments": args})
    if "error" in resp:
        return None, resp["error"]
    return resp["result"], None


def first_json(result):
    try:
        return json.loads(result["content"][0]["text"])
    except Exception:
        return None


def ok(result):
    return result is not None and result.get("isError") is False


def err_code(result):
    d = first_json(result) if result else None
    return d["error"]["code"] if d and not d.get("ok", True) else None


try:
    r = request("initialize", {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "test", "version": "0"}})
    res = r.get("result", {})
    check(res.get("protocolVersion") == "2025-06-18", "initialize protocolVersion: %r" % res.get("protocolVersion"))
    check(res.get("serverInfo", {}).get("name") == "hwp-ai", "initialize serverInfo: %r" % res.get("serverInfo"))
    check("tools" in res.get("capabilities", {}), "initialize lacks tools capability")
    send({"jsonrpc": "2.0", "method": "notifications/initialized"})  # must get no reply

    r = request("initialize", {"protocolVersion": "1999-01-01"})
    check(r.get("result", {}).get("protocolVersion") == "2025-06-18", "unknown protocol version should fall back to 2025-06-18")

    tools = request("tools/list")["result"]["tools"]
    names = sorted(t["name"] for t in tools)
    want = sorted(["hwp_read", "hwp_create", "hwp_insert_text", "hwp_replace", "hwp_fields", "hwp_fill",
                   "hwp_layout", "hwp_stats", "hwp_export", "hwp_command", "hwp_help"])
    check(names == want, "tools/list names: %r" % names)
    check(all(t["inputSchema"]["type"] == "object" for t in tools), "every inputSchema must be an object schema")

    # Create, insert (real newline and Korean text), read back.
    res, _ = call("hwp_create", {"file": "doc.hwpx", "text": "Title\nFirst line"})
    check(ok(res), "hwp_create failed: %r" % res)
    check(os.path.isfile(os.path.join(ROOT_LOCAL, "doc.hwpx")), "hwp_create did not write doc.hwpx inside the root")
    res, _ = call("hwp_insert_text", {"file": "doc.hwpx", "text": "Second\n" + NAME, "after": "First line"})
    check(ok(res) and first_json(res).get("addedParagraphs") == 2, "hwp_insert_text: %r" % res)
    res, _ = call("hwp_read", {"file": "doc.hwpx"})
    text = res["content"][0]["text"] if res else ""
    check(ok(res) and "Title" in text and NAME in text and not text.startswith("{"), "hwp_read markdown should return plain text: %r" % text[:200])
    res, _ = call("hwp_read", {"file": "doc.hwpx", "format": "json"})
    check(ok(res) and first_json(res).get("blocks") is not None, "hwp_read json should return the JSON object")

    # Form: field via hwp_command, list, fill to a new file.
    res, _ = call("hwp_create", {"file": "form.hwpx", "text": "Form", "table": "Name|@name"})
    check(ok(res), "hwp_create form: %r" % res)
    res, _ = call("hwp_command", {"command": "field", "file": "form.hwpx", "args": ["--match", "@name", "--name", "name", "--direction", "Enter name"]})
    check(ok(res), "hwp_command field: %r" % res)
    res, _ = call("hwp_fields", {"file": "form.hwpx"})
    check(ok(res) and "name" in res["content"][0]["text"], "hwp_fields: %r" % res)
    res, _ = call("hwp_fill", {"file": "form.hwpx", "values": {"name": NAME}, "out": "filled.hwpx"})
    check(ok(res) and first_json(res).get("filled") == 1, "hwp_fill: %r" % res)
    res, _ = call("hwp_read", {"file": "filled.hwpx", "format": "context"})
    check(ok(res) and NAME in res["content"][0]["text"], "filled value not read back: %r" % res)
    res, _ = call("hwp_fill", {"file": "form.hwpx", "values": {"nope": "x"}, "out": "filled2.hwpx"})
    check(res is not None and res["isError"] is True and err_code(res) == "E_FIELD_NOT_FOUND", "fill of a missing field should be E_FIELD_NOT_FOUND: %r" % res)

    res, _ = call("hwp_command", {"command": "format", "file": "doc.hwpx", "args": ["--match", "Title", "--bold", "--size", "16"]})
    check(ok(res), "hwp_command format: %r" % res)
    res, _ = call("hwp_layout", {"file": "doc.hwpx"})
    check(ok(res) and first_json(res).get("pages") == 1, "hwp_layout: %r" % res)
    res, _ = call("hwp_stats", {"file": "doc.hwpx"})
    check(ok(res), "hwp_stats: %r" % res)
    res, _ = call("hwp_export", {"file": "doc.hwpx", "out": "doc.hwp"})
    check(ok(res) and os.path.isfile(os.path.join(ROOT_LOCAL, "doc.hwp")), "hwp_export to .hwp: %r" % res)
    res, _ = call("hwp_help", {"command": "cell"})
    check(ok(res) and "hwp-ai cell" in res["content"][0]["text"], "hwp_help cell: %r" % res)

    # CLI errors come back as tool errors with the CLI's code.
    res, _ = call("hwp_replace", {"file": "doc.hwpx", "old": "no such text", "new": "x"})
    check(res is not None and res["isError"] is True and err_code(res) == "E_NO_MATCH", "replace without match: %r" % res)
    res, _ = call("hwp_export", {"file": "doc.hwpx", "out": "doc.pdf"})
    check(ok(res) and open(os.path.join(ROOT_LOCAL, "doc.pdf"), "rb").read(5) == b"%PDF-", "export to pdf: %r" % res)
    res, _ = call("hwp_export", {"file": "doc.hwpx", "out": "doc.pdf"})
    check(res is not None and res["isError"] is True and err_code(res) == "E_FILE_EXISTS", "export over existing pdf without overwrite: %r" % res)
    res, _ = call("hwp_export", {"file": "doc.hwpx", "out": "doc.pdf", "overwrite": True})
    check(ok(res), "export over existing pdf with overwrite=True: %r" % res)
    res, _ = call("hwp_export", {"file": "doc.hwpx", "out": "doc.png", "page": 1, "dpi": 72})
    check(ok(res) and open(os.path.join(ROOT_LOCAL, "doc.png"), "rb").read(4) == b"\x89PNG", "export page 1 to png: %r" % res)
    res, _ = call("hwp_export", {"file": "doc.hwpx", "out": "doc.png", "page": 1, "dpi": 72})
    check(res is not None and res["isError"] is True and err_code(res) == "E_FILE_EXISTS", "export over existing png without overwrite: %r" % res)
    res, _ = call("hwp_export", {"file": "doc.hwpx", "out": "doc.png", "page": 99, "overwrite": True})
    check(err_code(res) == "E_INVALID_OPTION", "export of a page past the end: %r" % res)

    # Multi-page PNG export overwrite protection: checks all actual page files before writing page 1.
    long_rows = "\n".join(["ColA|ColB"] + ["row %d|%d" % (i, i) for i in range(60)])
    res, _ = call("hwp_create", {"file": "multi.hwpx", "text": "Multi-page doc", "table": long_rows})
    check(ok(res), "hwp_create multi-page doc: %r" % res)
    mp1 = os.path.join(ROOT_LOCAL, "mp-1.png")
    mp2 = os.path.join(ROOT_LOCAL, "mp-2.png")
    with open(mp2, "wb") as f:
        f.write(b"KEEP_EXISTING_MP2")
    res, _ = call("hwp_export", {"file": "multi.hwpx", "out": "mp.png", "dpi": 72})
    check(res is not None and res["isError"] is True and err_code(res) == "E_FILE_EXISTS" and not os.path.exists(mp1) and open(mp2, "rb").read() == b"KEEP_EXISTING_MP2",
          "multi-page png export without overwrite must refuse when mp-2.png exists and not write partial mp-1.png: %r" % res)
    res, _ = call("hwp_export", {"file": "multi.hwpx", "out": "mp.png", "dpi": 72, "overwrite": True})
    check(ok(res) and os.path.isfile(mp1) and open(mp2, "rb").read(4) == b"\x89PNG", "multi-page png export with overwrite=True: %r" % res)
    res, _ = call("hwp_export", {"file": "multi.hwpx", "out": "mp.png", "dpi": 72})
    check(res is not None and res["isError"] is True and err_code(res) == "E_FILE_EXISTS", "second multi-page png export without overwrite: %r" % res)

    res, _ = call("hwp_read", {"file": "missing.hwpx"})
    check(res is not None and res["isError"] is True and err_code(res) == "E_FILE_NOT_FOUND", "read of a missing file: %r" % res)

    # Root scope.
    import ntpath
    import posixpath
    pm = ntpath if "\\" in ROOT_FOR_BIN else posixpath
    for bad in ["../outside.hwpx", pm.join(pm.dirname(ROOT_FOR_BIN.rstrip("/\\")), "outside.hwpx")]:
        res, _ = call("hwp_create", {"file": bad, "text": "x"})
        check(res is not None and res["isError"] is True and err_code(res) == "E_PATH_OUTSIDE_ROOT", "path outside root %r: %r" % (bad, res))
    res, _ = call("hwp_fill", {"file": "form.hwpx", "values": {"name": "x"}, "out": "../escape.hwpx"})
    check(err_code(res) == "E_PATH_OUTSIDE_ROOT", "fill --out outside root: %r" % res)
    res, _ = call("hwp_command", {"command": "set-table", "file": "doc.hwpx", "args": ["--rows", "a|b", "--out", "../escape.hwpx"]})
    check(err_code(res) == "E_PATH_OUTSIDE_ROOT", "--out inside hwp_command args outside root: %r" % res)
    check(not os.path.exists(os.path.join(os.path.dirname(ROOT_LOCAL.rstrip("/")), "outside.hwpx")), "a file was written outside the root")

    # Guard rails on hwp_command.
    res, _ = call("hwp_command", {"command": "format", "file": "doc.hwpx", "args": ["--match", "Title", "--force"]})
    check(err_code(res) == "E_USAGE", "--force inside args should be refused: %r" % res)
    res, _ = call("hwp_command", {"command": "read", "file": "doc.hwpx"})
    check(err_code(res) == "E_USAGE", "commands with their own tool are not reachable through hwp_command: %r" % res)

    # A whole command line in "command" is split into command, file and args.
    res, _ = call("hwp_command", {"command": 'format "doc.hwpx" --match Title --size 18 --bold'})
    check(ok(res), "hwp_command with a whole command line: %r" % res)
    res, _ = call("hwp_command", {"command": "hwp-ai style-table doc.hwpx --preset blue"})
    check(ok(res), "hwp_command line with the hwp-ai prefix: %r" % res)
    res, _ = call("hwp_command", {"command": "format doc.hwpx", "args": ["--match", "Title", "--size", "12"]})
    check(ok(res), "hwp_command line plus args: %r" % res)
    res, _ = call("hwp_command", {"command": "set-table doc.hwpx --rows 'a|b' --out ../escape.hwpx"})
    check(err_code(res) == "E_PATH_OUTSIDE_ROOT", "--out in a command line outside root: %r" % res)
    res, _ = call("hwp_command", {"command": "format doc.hwpx --match Title --force"})
    check(err_code(res) == "E_USAGE", "--force in a command line should be refused: %r" % res)
    _, e = call("hwp_command", {})
    check(e is not None and e["code"] == -32602 and "args" in e.get("message", ""), "missing command should explain the arguments: %r" % e)

    # Protocol errors.
    _, e = call("hwp_read", {})
    check(e is not None and e["code"] == -32602, "missing required argument should be -32602: %r" % e)
    _, e = call("no_such_tool", {})
    check(e is not None and e["code"] == -32602, "unknown tool should be -32602: %r" % e)
    r = request("no/such/method")
    check(r.get("error", {}).get("code") == -32601, "unknown method should be -32601: %r" % r)
    r = request("ping")
    check(r.get("result") == {}, "ping: %r" % r)
finally:
    proc.stdin.close()
    try:
        proc.wait(timeout=30)
    except subprocess.TimeoutExpired:
        proc.kill()
        failures.append("server did not exit after stdin closed")

check(proc.returncode == 0, "server exit code after stdin closed: %r" % proc.returncode)
for f in failures:
    print(f)
sys.exit(1 if failures else 0)
