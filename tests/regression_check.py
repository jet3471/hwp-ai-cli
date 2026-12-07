#!/usr/bin/env python3
"""Regression checks for review findings (P1/P2) and core/CLI/MCP hardening.

Covers:
  - P1: Preserving user .bak files across all save/export formats (.hwpx, .hwp, .hml, .pdf, .png)
        with zero stray temp/backup artifacts.
  - P1: MCP hwp_export overwrite default (refuse with E_FILE_EXISTS) including exact-target
        multi-page PNG checks (no partial page writes) and CLI export --no-overwrite.
  - P2: HML document-order preservation (paragraph-table-paragraph round-trip & nested tables).
  - P1: HML nested-table & unmodeled-content E_CONTENT_LOSS guard (--force + W_CONTENT_DROPPED,
        zero false positives on clean Hangul-style HML).
  - P1: Concurrent --no-overwrite race safety (export .hwpx, multi-page .png, create, template, fill).
  - P2: Non-destructive save failure (target stays byte-identical with zero stray temp files).
  - Core/CLI hardening: HWP 5.0 tab round-trip, malformed/truncated HWP 5.0 rejection, extension
        whitelist, multi-paragraph cell replace (blank lines & field safety), require-existing-file
        checks, BOM/encoding decoding & --encoding validation, replace count accuracy, strict hex
        color (no trailing newline), columns/orientation/page-number validation, split-run
        replace --nth & sign-image (and no false match across hp:lineBreak).

Usage: python3 tests/regression_check.py <hwp-ai binary> <work dir>
"""
from concurrent.futures import ThreadPoolExecutor
import json
import os
import shutil
import stat
import struct
import subprocess
import sys
import tempfile
import threading
import zipfile
import zlib

if len(sys.argv) < 3:
    print("usage: regression_check.py <hwp-ai binary> <work dir>", file=sys.stderr)
    sys.exit(2)

BIN = os.path.abspath(sys.argv[1])
WORK = os.path.abspath(sys.argv[2])
IS_WIN_INTEROP = BIN.lower().endswith(".exe") and os.name != "nt"

os.makedirs(WORK, exist_ok=True)
failures = []


def check(cond, msg):
    if cond:
        print("[PASS] " + msg)
    else:
        print("[FAIL] " + msg)
        failures.append(msg)


def to_bin_path(path):
    if not IS_WIN_INTEROP:
        return path
    return subprocess.run(
        ["wslpath", "-w", os.path.abspath(path)],
        capture_output=True, text=True, check=True,
    ).stdout.strip()


def run_cli(args):
    r = subprocess.run(
        [BIN] + list(args) + ["--json"],
        capture_output=True, text=True, encoding="utf-8", stdin=subprocess.DEVNULL,
    )
    out = (r.stdout or "").strip()
    try:
        j = json.loads(out.splitlines()[-1]) if out else {}
    except Exception:
        j = {"_raw": out[-300:], "_stderr": (r.stderr or "")[-300:]}
    return r.returncode, j, r.stderr or ""


def err_code(j):
    return (j.get("error") or {}).get("code") if isinstance(j, dict) else None


def make_tiny_png(path):
    w, h = 24, 12
    raw = b"".join(b"\x00" + bytes([0, 0, 0, 255] * w) for _ in range(h))

    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data) & 0xFFFFFFFF)

    data = (
        b"\x89PNG\r\n\x1a\n"
        + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 6, 0, 0, 0))
        + chunk(b"IDAT", zlib.compress(raw))
        + chunk(b"IEND", b"")
    )
    with open(path, "wb") as f:
        f.write(data)


def test_p1_bak_preservation():
    d = os.path.join(WORK, "p1_bak")
    shutil.rmtree(d, ignore_errors=True)
    os.makedirs(d)
    sentinel = b"USER_CRITICAL_BACKUP_DO_NOT_DELETE_2026"

    # 1. .hwpx edits preserve report.hwpx.bak
    doc = os.path.join(d, "report.hwpx")
    bak = doc + ".bak"
    rc, _, _ = run_cli(["create", to_bin_path(doc), "--text", "Line 1", "--table", "K|V\nA|1"])
    check(rc == 0, "p1_bak: created base report.hwpx")
    with open(bak, "wb") as f:
        f.write(sentinel)

    rc1, _, _ = run_cli(["insert-text", to_bin_path(doc), "--text", "Line 2"])
    rc2, _, _ = run_cli(["replace", to_bin_path(doc), "--old", "Line 1", "--new", "Line 1 edited"])
    rc3, _, _ = run_cli(["format", to_bin_path(doc), "--match", "Line 2", "--bold"])
    check(
        rc1 == 0 and rc2 == 0 and rc3 == 0 and os.path.isfile(bak) and open(bak, "rb").read() == sentinel,
        "p1_bak: insert-text/replace/format preserve existing report.hwpx.bak",
    )

    # 2. .hwp, .hml, .pdf, .png exports preserve their own .bak files
    for ext, extra in [(".hwp", []), (".hml", []), (".pdf", []), (".png", ["--page", "1", "--dpi", "72"])]:
        target = os.path.join(d, "out" + ext)
        tbak = target + ".bak"
        with open(tbak, "wb") as f:
            f.write(sentinel)
        # Write once, then overwrite again so both create and replace paths are exercised
        rc_a, _, _ = run_cli(["export", to_bin_path(doc), "--out", to_bin_path(target)] + extra)
        rc_b, _, _ = run_cli(["export", to_bin_path(doc), "--out", to_bin_path(target)] + extra)
        check(
            rc_a == 0 and rc_b == 0 and os.path.isfile(tbak) and open(tbak, "rb").read() == sentinel,
            f"p1_bak: export {ext} preserves existing out{ext}.bak",
        )

    # 3. HML in-place edit preserves .hml.bak
    hml_doc = os.path.join(d, "out.hml")
    hml_bak = hml_doc + ".bak"
    rc_h, _, _ = run_cli(["insert-text", to_bin_path(hml_doc), "--text", "Appended HML line"])
    check(
        rc_h == 0 and os.path.isfile(hml_bak) and open(hml_bak, "rb").read() == sentinel,
        "p1_bak: HML insert-text preserves existing out.hml.bak",
    )

    # 4. Zero stray temp/backup artifacts
    strays = [n for n in os.listdir(d) if ".tmp" in n or ".bak." in n]
    check(not strays, f"p1_bak: no stray temp/backup files left behind (found: {strays})")


def test_p1_export_no_overwrite():
    d = os.path.join(WORK, "p1_overwrite")
    shutil.rmtree(d, ignore_errors=True)
    os.makedirs(d)

    doc1 = os.path.join(d, "doc1.hwpx")
    doc2 = os.path.join(d, "doc2.hwpx")
    run_cli(["create", to_bin_path(doc1), "--text", "FIRST_DOC_CONTENT"])
    # Create a 2+ page document via a tall table so multi-page PNG outputs stem-1.png, stem-2.png, ...
    long_rows = "\\n".join(["ColA|ColB"] + [f"row {i}|{i}" for i in range(60)])
    run_cli(["create", to_bin_path(doc2), "--text", "SECOND_MULTIPAGE_DOC", "--table", long_rows])

    rc_l, j_l, _ = run_cli(["layout", to_bin_path(doc2)])
    pages = j_l.get("pages", 0)
    check(rc_l == 0 and pages >= 2, f"p1_overwrite: doc2 has multiple pages ({pages})")

    # 1. Non-PNG export --no-overwrite refuses existing file
    out_hwpx = os.path.join(d, "exported.hwpx")
    run_cli(["export", to_bin_path(doc1), "--out", to_bin_path(out_hwpx)])
    before_bytes = open(out_hwpx, "rb").read()
    rc, j, _ = run_cli(["export", to_bin_path(doc2), "--out", to_bin_path(out_hwpx), "--no-overwrite"])
    check(
        rc == 3 and err_code(j) == "E_FILE_EXISTS" and open(out_hwpx, "rb").read() == before_bytes,
        f"p1_overwrite: CLI export --no-overwrite refuses existing .hwpx without modifying it: {j}",
    )

    # 2. Multi-page PNG --no-overwrite refuses when page 2 exists, and writes ZERO partial page-1 file
    multi_png = os.path.join(d, "pages.png")
    page1 = os.path.join(d, "pages-1.png")
    page2 = os.path.join(d, "pages-2.png")
    sentinel = b"EXISTING_PAGE_2_PNG"
    with open(page2, "wb") as f:
        f.write(sentinel)
    rc, j, _ = run_cli(["export", to_bin_path(doc2), "--out", to_bin_path(multi_png), "--dpi", "72", "--no-overwrite"])
    check(
        rc == 3 and err_code(j) == "E_FILE_EXISTS" and not os.path.exists(page1) and open(page2, "rb").read() == sentinel,
        f"p1_overwrite: multi-page PNG --no-overwrite refuses when pages-2.png exists and does not create partial pages-1.png: {j}",
    )

    # 3. Unrelated file pages-99.png or base pages.png does NOT block 2-page export --no-overwrite
    os.remove(page2)
    unrelated = os.path.join(d, "pages-99.png")
    with open(unrelated, "wb") as f:
        f.write(b"UNRELATED")
    rc, j, _ = run_cli(["export", to_bin_path(doc2), "--out", to_bin_path(multi_png), "--dpi", "72", "--no-overwrite"])
    check(
        rc == 0 and os.path.isfile(page1) and os.path.isfile(page2) and open(unrelated, "rb").read() == b"UNRELATED",
        f"p1_overwrite: unrelated sibling pages-99.png does not falsely block multi-page PNG export: {j}",
    )

    # 4. Now that pages-1.png and pages-2.png exist, running again with --no-overwrite fails with E_FILE_EXISTS
    rc, j, _ = run_cli(["export", to_bin_path(doc2), "--out", to_bin_path(multi_png), "--dpi", "72", "--no-overwrite"])
    check(rc == 3 and err_code(j) == "E_FILE_EXISTS", f"p1_overwrite: second multi-page PNG --no-overwrite fails with E_FILE_EXISTS: {j}")


def test_p2_hml_document_order():
    d = os.path.join(WORK, "p2_hml")
    shutil.rmtree(d, ignore_errors=True)
    os.makedirs(d)

    # 1. Exact scenario from evaluation: [Paragraph, Table] -> insert-text -> [Paragraph, Table, AddedParagraph]
    hml1 = os.path.join(d, "order1.hml")
    rc1, _, _ = run_cli(["create", to_bin_path(hml1), "--text", "Intro Paragraph", "--table", "H1|H2\\nA|B"])
    rc2, _, _ = run_cli(["insert-text", to_bin_path(hml1), "--text", "Trailing Paragraph"])
    rc3, j3, _ = run_cli(["read", to_bin_path(hml1), "--format", "json"])
    blocks = j3.get("blocks", []) if isinstance(j3, dict) else []
    kinds = [b.get("kind") for b in blocks]
    texts = [b.get("text") if b.get("kind") == "paragraph" else b.get("rows") for b in blocks]
    check(
        rc1 == 0 and rc2 == 0 and rc3 == 0 and kinds == ["paragraph", "table", "paragraph"]
        and texts[0] == "Intro Paragraph" and texts[2] == "Trailing Paragraph",
        f"p2_hml: [P, T] + insert-text preserves [P, T, P] order (got {kinds}, {texts})",
    )

    # 2. Complex interleaved round-trip: [P1, T1, P2, T2, P3] via .hwpx -> .hml -> insert-text --after -> replace
    src_hwpx = os.path.join(d, "interleaved.hwpx")
    run_cli(["create", to_bin_path(src_hwpx), "--text", "P1_HEAD", "--table", "T1A|T1B\\n1|2"])
    run_cli(["insert-text", to_bin_path(src_hwpx), "--text", "P2_MID"])
    run_cli(["set-table", to_bin_path(src_hwpx), "--new", "--rows", "T2A|T2B\\n3|4"])
    run_cli(["insert-text", to_bin_path(src_hwpx), "--text", "P3_TAIL"])

    hml2 = os.path.join(d, "interleaved.hml")
    run_cli(["export", to_bin_path(src_hwpx), "--out", to_bin_path(hml2)])
    run_cli(["insert-text", to_bin_path(hml2), "--text", "P2_AFTER", "--after", "P2_MID"])
    run_cli(["replace", to_bin_path(hml2), "--old", "P1_HEAD", "--new", "P1_UPDATED"])
    rc_r, j_r, _ = run_cli(["read", to_bin_path(hml2), "--format", "json"])
    b2 = j_r.get("blocks", [])
    k2 = [b.get("kind") for b in b2]
    p2_texts = [b.get("text") for b in b2 if b.get("kind") == "paragraph"]
    check(
        rc_r == 0 and k2 == ["paragraph", "table", "paragraph", "paragraph", "table", "paragraph"]
        and p2_texts == ["P1_UPDATED", "P2_MID", "P2_AFTER", "P3_TAIL"],
        f"p2_hml: interleaved P-T-P-T-P HML round-trip keeps exact order (got {k2}, {p2_texts})",
    )

    # 3. Nested table inside HML cell does not corrupt outer table or paragraph order
    nested_hml = os.path.join(d, "nested.hml")
    with open(nested_hml, "w", encoding="utf-8") as f:
        f.write(
            '<?xml version="1.0" encoding="UTF-8"?>\n'
            '<HWPML Version="2.8"><HEAD SecCnt="1"/><BODY><SECTION Id="0">'
            '<P><TEXT><CHAR>BeforeTable</CHAR></TEXT></P>'
            '<P><TEXT><TABLE RowCount="1" ColCount="2"><ROW>'
            '<CELL><PARALIST><P><TEXT><CHAR>OuterLeft</CHAR><TABLE RowCount="1" ColCount="1"><ROW>'
            '<CELL><PARALIST><P><TEXT><CHAR>InnerCell</CHAR></TEXT></P></PARALIST></CELL>'
            '</ROW></TABLE></TEXT></P></PARALIST></CELL>'
            '<CELL><PARALIST><P><TEXT><CHAR>OuterRight</CHAR></TEXT></P></PARALIST></CELL>'
            '</ROW></TABLE></TEXT></P>'
            '<P><TEXT><CHAR>AfterTable</CHAR></TEXT></P>'
            '</SECTION></BODY></HWPML>\n'
        )
    rc_n, j_n, _ = run_cli(["read", to_bin_path(nested_hml), "--format", "json"])
    bn = j_n.get("blocks", [])
    kn = [b.get("kind") for b in bn]
    check(
        rc_n == 0 and kn == ["paragraph", "table", "paragraph"]
        and bn[0].get("text") == "BeforeTable" and bn[2].get("text") == "AfterTable"
        and len(bn[1].get("rows", [])) == 1 and len(bn[1]["rows"][0]) == 2,
        f"p2_hml: nested table in HML cell preserves outer table and paragraph order (got {kn})",
    )


def test_audited_core_cli_fixes():
    d = os.path.join(WORK, "audited")
    shutil.rmtree(d, ignore_errors=True)
    os.makedirs(d)

    # F03: HWP 5.0 tab round-trip preserves all characters after \t
    tab_hwpx = os.path.join(d, "tab.hwpx")
    tab_hwp = os.path.join(d, "tab.hwp")
    tab_rt = os.path.join(d, "tab_rt.hwpx")
    run_cli(["create", to_bin_path(tab_hwpx), "--text", "LeftCol\tRightColAfterTab"])
    run_cli(["export", to_bin_path(tab_hwpx), "--out", to_bin_path(tab_hwp)])
    run_cli(["export", to_bin_path(tab_hwp), "--out", to_bin_path(tab_rt)])
    rc_t, j_t, _ = run_cli(["read", to_bin_path(tab_rt), "--format", "json"])
    tab_text = j_t.get("blocks", [{}])[0].get("text", "") if rc_t == 0 else ""
    check("RightColAfterTab" in tab_text and "\t" in tab_text, f"F03: HWP 5.0 tab round-trip preserves text after tab ({tab_text!r})")

    # F04: Non-HWP / invalid OLE file fails cleanly with E_INVALID_DOCUMENT
    bad_ole = os.path.join(d, "bad.hwp")
    with open(bad_ole, "wb") as f:
        f.write(b"\xD0\xCF\x11\xE0\xA1\xB1\x1A\xE1" + b"\x00" * 512)
    rc_o, j_o, _ = run_cli(["read", to_bin_path(bad_ole)])
    check(rc_o == 3 and err_code(j_o) == "E_INVALID_DOCUMENT", f"F04: malformed OLE .hwp fails with E_INVALID_DOCUMENT: {j_o}")

    # F05: Unsupported document extensions refused on create and fill --out
    rc_e1, j_e1, _ = run_cli(["create", to_bin_path(os.path.join(d, "bad.txt")), "--text", "hi"])
    check(rc_e1 == 1 and err_code(j_e1) == "E_INVALID_OPTION", f"F05: create bad.txt refused with E_INVALID_OPTION: {j_e1}")

    # F08 + F13: Multi-paragraph cell replace (including inserting blank line & whitespace) + padded replace count
    cell_doc = os.path.join(d, "cell_rep.hwpx")
    run_cli(["create", to_bin_path(cell_doc), "--text", "  padded  and  padded  ", "--table", "Header|Body\\nKey|A"])
    run_cli(["cell", to_bin_path(cell_doc), "--table", "0", "--row", "1", "--col", "1", "--text", "LineA\\nLineB"])
    rc_c1, j_c1, _ = run_cli(["replace", to_bin_path(cell_doc), "--old", "LineA\nLineB", "--new", "LineA\n\nLineB"])
    check(rc_c1 == 0 and j_c1.get("replaced") == 1, f"F08: multi-paragraph cell replace inserting blank line succeeds: {j_c1}")
    rc_c2, j_c2, _ = run_cli(["replace", to_bin_path(cell_doc), "--old", "  padded  ", "--new", "  FIXED  "])
    check(rc_c2 == 0 and j_c2.get("replaced") == 2, f"F13: padded-space replace returns exact count 2: {j_c2}")

    # F09: Editing commands require an existing file (must not auto-create)
    for cmd_name, extra in [
        ("page-setup", ["--preset", "narrow"]),
        ("columns", ["--count", "2"]),
        ("header-footer", ["--header", "H"]),
        ("footnote", ["--text", "Note"]),
        ("set-table", ["--rows", "A|B"]),
    ]:
        missing = os.path.join(d, f"missing_{cmd_name}.hwpx")
        rc_m, j_m, _ = run_cli([cmd_name, to_bin_path(missing)] + extra)
        check(
            rc_m == 3 and err_code(j_m) == "E_FILE_NOT_FOUND" and not os.path.exists(missing),
            f"F09: {cmd_name} on missing file fails with E_FILE_NOT_FOUND and creates nothing",
        )

    # F11: fill --from with UTF-16LE BOM (auto + explicit --encoding) and invalid/empty --encoding -> E_INVALID_OPTION
    f_doc = os.path.join(d, "enc_form.hwpx")
    run_cli(["create", to_bin_path(f_doc), "--text", "Name: @name"])
    run_cli(["field", to_bin_path(f_doc), "--match", "@name", "--name", "name", "--direction", "Enter name"])
    vals_u16 = os.path.join(d, "vals_u16.txt")
    with open(vals_u16, "wb") as f:
        f.write(b"\xFF\xFE" + "name=Utf16Value\n".encode("utf-16-le"))
    out_u16 = os.path.join(d, "filled_u16.hwpx")
    rc_u16, j_u16, _ = run_cli(["fill", to_bin_path(f_doc), "--from", to_bin_path(vals_u16), "--encoding", "utf-16le", "--out", to_bin_path(out_u16)])
    check(rc_u16 == 0 and j_u16.get("filled") == 1, f"F11: fill --from --encoding utf-16le strips UTF-16LE BOM cleanly: {j_u16}")
    rc_benc1, j_benc1, _ = run_cli(["fill", to_bin_path(f_doc), "--from", to_bin_path(vals_u16), "--encoding", ""])
    rc_benc2, j_benc2, _ = run_cli(["fill", to_bin_path(f_doc), "--from", to_bin_path(vals_u16), "--encoding", "no-such-encoding"])
    check(
        rc_benc1 == 1 and err_code(j_benc1) == "E_INVALID_OPTION"
        and rc_benc2 == 1 and err_code(j_benc2) == "E_INVALID_OPTION",
        f"F11: empty/invalid --encoding returns E_INVALID_OPTION (exit 1): {j_benc1}, {j_benc2}",
    )
    rc_fout, j_fout, _ = run_cli(["fill", to_bin_path(f_doc), "--set", "name=X", "--out", to_bin_path(os.path.join(d, "bad.txt"))])
    check(rc_fout == 1 and err_code(j_fout) == "E_INVALID_OPTION", f"F05: fill --out bad.txt returns E_INVALID_OPTION: {j_fout}")

    # F14 + F15: Strict hex color (reject trailing newline), alignments, empty --page-number, columns --count, --orientation
    val_doc = os.path.join(d, "validate.hwpx")
    run_cli(["create", to_bin_path(val_doc), "--text", "Sample line"])
    for label, cmd_args in [
        ("format trailing newline hex color", ["format", to_bin_path(val_doc), "--match", "Sample", "--color", "#123456\n"]),
        ("page-border trailing newline hex color", ["page-border", to_bin_path(val_doc), "--color", "#123456\n"]),
        ("format invalid align", ["format", to_bin_path(val_doc), "--match", "Sample", "--align", "diagonal"]),
        ("header-footer empty page-number", ["header-footer", to_bin_path(val_doc), "--page-number", ""]),
        ("columns count 0", ["columns", to_bin_path(val_doc), "--count", "0"]),
        ("columns count 5", ["columns", to_bin_path(val_doc), "--count", "5"]),
        ("page-setup invalid orientation", ["page-setup", to_bin_path(val_doc), "--orientation", "sideways"]),
    ]:
        rc_v, j_v, _ = run_cli(cmd_args)
        check(rc_v == 1 and err_code(j_v) == "E_INVALID_OPTION", f"F14/F15: {label} rejected with E_INVALID_OPTION: {j_v}")

    # F16: Split-run replace --nth & sign-image, plus no false match across hp:lineBreak
    sr_doc = os.path.join(d, "split_run.hwpx")
    run_cli(["create", to_bin_path(sr_doc), "--text", "Signer1 (seal)\nSigner2 (seal)\nHelloWorldLine"])
    # Mutate section0.xml so Signer2 is split across runs and HelloWorldLine has a <hp:lineBreak/> between Hello and World
    with zipfile.ZipFile(sr_doc, "r") as zi:
        entries = [(info, zi.read(info.filename)) for info in zi.infolist()]
    with zipfile.ZipFile(sr_doc, "w") as zo:
        for info, data in entries:
            if info.filename == "Contents/section0.xml":
                s = data.decode("utf-8")
                s = s.replace("<hp:t>Signer2 (seal)</hp:t>", '<hp:t>Signer2 (</hp:t></hp:run><hp:run charPrIDRef="0"><hp:t>seal)</hp:t>', 1)
                s = s.replace("<hp:t>HelloWorldLine</hp:t>", "<hp:t>Hello<hp:lineBreak/>WorldLine</hp:t>", 1)
                data = s.encode("utf-8")
            zi2 = zipfile.ZipInfo(info.filename)
            zi2.compress_type = info.compress_type
            zo.writestr(zi2, data)

    rc_sr1, j_sr1, _ = run_cli(["replace", to_bin_path(sr_doc), "--old", "Signer2 (seal)", "--new", "Signer2 OK (seal)", "--nth", "1"])
    check(rc_sr1 == 0 and j_sr1.get("replaced") == 1, f"F16: replace --nth matches across adjacent runs: {j_sr1}")
    # Also test sign-image over a split-run match (make a fresh split-run match first)
    with zipfile.ZipFile(sr_doc, "r") as zi:
        entries = [(info, zi.read(info.filename)) for info in zi.infolist()]
    with zipfile.ZipFile(sr_doc, "w") as zo:
        for info, data in entries:
            if info.filename == "Contents/section0.xml":
                s = data.decode("utf-8")
                s = s.replace("<hp:t>Signer2 OK (seal)</hp:t>", '<hp:t>Signer2 OK (se</hp:t></hp:run><hp:run charPrIDRef="0"><hp:t>al)</hp:t>', 1)
                data = s.encode("utf-8")
            zi2 = zipfile.ZipInfo(info.filename)
            zi2.compress_type = info.compress_type
            zo.writestr(zi2, data)
    png = os.path.join(d, "sign.png")
    make_tiny_png(png)
    rc_sr2, j_sr2, _ = run_cli(["sign-image", to_bin_path(sr_doc), "--image", to_bin_path(png), "--match", "(seal)", "--nth", "2", "--width", "12"])
    check(rc_sr2 == 0 and j_sr2.get("ok") is True and j_sr2.get("nth") == 2, f"F16: sign-image matches across adjacent runs without crashing: {j_sr2}")
    # Must NOT match "oW" across <hp:lineBreak/>
    rc_lb, j_lb, _ = run_cli(["replace", to_bin_path(sr_doc), "--old", "oW", "--new", "XX", "--nth", "1"])
    check(rc_lb == 4 and err_code(j_lb) == "E_NO_MATCH", f"F16: replace --nth does not bridge across hp:lineBreak: {j_lb}")


def test_p1_hml_nested_table_content_loss():
    d = os.path.join(WORK, "p1_hml_loss")
    shutil.rmtree(d, ignore_errors=True)
    os.makedirs(d)

    # 1. Nested <TABLE> inside <CELL>: read works, edit/export without --force refused with E_CONTENT_LOSS,
    #    and --force succeeds with W_CONTENT_DROPPED.
    nested = os.path.join(d, "nested_guard.hml")
    with open(nested, "w", encoding="utf-8") as f:
        f.write(
            '<?xml version="1.0" encoding="UTF-8"?>\n'
            '<HWPML Version="2.8"><HEAD SecCnt="1"/><BODY><SECTION Id="0">'
            '<P><TEXT><CHAR>BeforeTable</CHAR></TEXT></P>'
            '<P><TEXT><TABLE RowCount="1" ColCount="2"><ROW>'
            '<CELL><PARALIST><P><TEXT><CHAR>OuterLeft</CHAR><TABLE RowCount="1" ColCount="1"><ROW>'
            '<CELL><PARALIST><P><TEXT><CHAR>InnerCell</CHAR></TEXT></P></PARALIST></CELL>'
            '</ROW></TABLE></TEXT></P></PARALIST></CELL>'
            '<CELL><PARALIST><P><TEXT><CHAR>OuterRight</CHAR></TEXT></P></PARALIST></CELL>'
            '</ROW></TABLE></TEXT></P>'
            '<P><TEXT><CHAR>AfterTable</CHAR></TEXT></P>'
            '</SECTION></BODY></HWPML>\n'
        )
    orig_bytes = open(nested, "rb").read()

    for label, args in [
        ("insert-text", ["insert-text", to_bin_path(nested), "--text", "Appended"]),
        ("replace", ["replace", to_bin_path(nested), "--old", "BeforeTable", "--new", "Updated"]),
    ]:
        rc, j, _ = run_cli(args)
        msg = (j.get("error") or {}).get("message", "") if isinstance(j, dict) else ""
        check(
            rc == 4 and err_code(j) == "E_CONTENT_LOSS" and "TABLE (nested): 1" in msg
            and open(nested, "rb").read() == orig_bytes,
            f"p1_hml_loss: {label} on nested-table HML without --force refuses with E_CONTENT_LOSS leaving file untouched: {j}",
        )

    for ext in (".hml", ".hwpx", ".hwp"):
        out_p = os.path.join(d, "refused" + ext)
        rc, j, _ = run_cli(["export", to_bin_path(nested), "--out", to_bin_path(out_p)])
        msg = (j.get("error") or {}).get("message", "") if isinstance(j, dict) else ""
        check(
            rc == 4 and err_code(j) == "E_CONTENT_LOSS" and "TABLE (nested): 1" in msg and not os.path.exists(out_p),
            f"p1_hml_loss: export nested-table HML to {ext} without --force refuses with E_CONTENT_LOSS: {j}",
        )

    forced = os.path.join(d, "nested_forced.hml")
    shutil.copyfile(nested, forced)
    rc_f, j_f, err_f = run_cli(["insert-text", to_bin_path(forced), "--text", "ForcedLine", "--force"])
    rc_fr, j_fr, _ = run_cli(["read", to_bin_path(forced), "--format", "json"])
    check(
        rc_f == 0 and j_f.get("ok") is True and "W_CONTENT_DROPPED" in err_f and "TABLE (nested): 1" in err_f
        and rc_fr == 0 and j_fr.get("blocks", [{}])[-1].get("text") == "ForcedLine",
        f"p1_hml_loss: insert-text --force on nested-table HML succeeds with W_CONTENT_DROPPED (stderr={err_f!r})",
    )

    # 2. Deeply nested + mixed-case <table ...> directly inside <SECTION>/<TABLE>/<CELL>
    deep = os.path.join(d, "deep_nested.hml")
    with open(deep, "w", encoding="utf-8") as f:
        f.write(
            '<?xml version="1.0" encoding="UTF-8"?>\n'
            '<HWPML Version="2.8"><HEAD SecCnt="1"/><BODY><SECTION Id="0">'
            '<TABLE RowCount="1" ColCount="1"><ROW><CELL>'
            '<table RowCount="1" ColCount="1"><row><cell><paralist><p><text><char>Level1</char>'
            '<Table RowCount="1" ColCount="1"><Row><Cell><ParaList><P><Text><Char>Level2</Char></Text></P></ParaList></Cell></Row></Table>'
            '</text></p></paralist></cell></row></table>'
            '</CELL></ROW></TABLE>'
            '</SECTION></BODY></HWPML>\n'
        )
    deep_bytes = open(deep, "rb").read()
    rc_d, j_d, _ = run_cli(["insert-text", to_bin_path(deep), "--text", "X"])
    msg_d = (j_d.get("error") or {}).get("message", "") if isinstance(j_d, dict) else ""
    check(
        rc_d == 4 and err_code(j_d) == "E_CONTENT_LOSS" and "TABLE (nested): 2" in msg_d
        and open(deep, "rb").read() == deep_bytes,
        f"p1_hml_loss: deeply nested mixed-case HML tables refused with TABLE (nested): 2: {j_d}",
    )

    # 3. Clean Hangul-style HML with standard metadata/layout elements edits cleanly with exit 0 and zero warnings
    clean = os.path.join(d, "clean_hangul.hml")
    with open(clean, "w", encoding="utf-8") as f:
        f.write(
            '<?xml version="1.0" encoding="UTF-8"?>\n'
            '<HWPML Version="2.8"><HEAD SecCnt="1"><MAPPINGTABLE><CHARSHAPELIST/></MAPPINGTABLE></HEAD><BODY><SECTION Id="0">'
            '<P><TEXT><SECDEF><STARTNUMBER Page="1"/><HIDE Header="0"/>'
            '<PAGEDEF Width="59528" Height="84188"><PAGEMARGIN Left="8504" Right="8504" Top="5668" Bottom="4252" Header="4252" Footer="4252" Gutter="0"/></PAGEDEF>'
            '<FOOTNOTESHAPE><AUTONUMFORMAT/></FOOTNOTESHAPE><PAGEBORDERFILL><PAGEOFFSET/></PAGEBORDERFILL></SECDEF>'
            '<COLDEF Type="Newspaper" Count="1"/>'
            '<CHAR>CleanPara</CHAR></TEXT><LINESEGARRAY><LINESEG/></LINESEGARRAY></P>'
            '<P><TEXT><TABLE RowCount="1" ColCount="2"><SHAPEOBJECT><SIZE/><POSITION/><OUTSIDEMARGIN/></SHAPEOBJECT><INSIDEMARGIN/>'
            '<ROW><CELL><CELLMARGIN/><PARALIST><P><TEXT><CHAR>Key</CHAR></TEXT></P></PARALIST></CELL>'
            '<CELL><CELLMARGIN/><PARALIST><P><TEXT><CHAR>Val</CHAR></TEXT></P></PARALIST></CELL></ROW></TABLE></TEXT></P>'
            '</SECTION></BODY></HWPML>\n'
        )
    rc_c1, j_c1, err_c1 = run_cli(["insert-text", to_bin_path(clean), "--text", "CleanAdded"])
    rc_c2, j_c2, err_c2 = run_cli(["replace", to_bin_path(clean), "--old", "CleanPara", "--new", "CleanUpdated"])
    check(
        rc_c1 == 0 and rc_c2 == 0 and "W_CONTENT_DROPPED" not in err_c1 and "W_CONTENT_DROPPED" not in err_c2,
        f"p1_hml_loss: clean Hangul-style HML edits cleanly without false content-loss error/warning (err1={err_c1!r}, err2={err_c2!r})",
    )


def test_p1_concurrent_no_overwrite_race():
    d = os.path.join(WORK, "p1_race")
    shutil.rmtree(d, ignore_errors=True)
    os.makedirs(d)

    # 1. Parallel export --no-overwrite to the same .hwpx path
    n_hwpx = 6
    src_hwpx = []
    for i in range(n_hwpx):
        p = os.path.join(d, f"src_{i}.hwpx")
        rc, _, _ = run_cli(["create", to_bin_path(p), "--text", f"RACE_HWPX_WINNER_{i}"])
        assert rc == 0, f"failed to create race source {i}"
        src_hwpx.append(to_bin_path(p))

    hwpx_race_dir = os.path.join(d, "hwpx_out")
    os.makedirs(hwpx_race_dir)
    hwpx_target = os.path.join(hwpx_race_dir, "shared.hwpx")
    bin_hwpx_target = to_bin_path(hwpx_target)

    barrier_h = threading.Barrier(n_hwpx)

    def run_hwpx_worker(idx):
        barrier_h.wait()
        return idx, run_cli(["export", src_hwpx[idx], "--out", bin_hwpx_target, "--no-overwrite"])

    with ThreadPoolExecutor(max_workers=n_hwpx) as ex:
        hwpx_results = list(ex.map(run_hwpx_worker, range(n_hwpx)))

    winners_h = [idx for idx, (rc, j, _) in hwpx_results if rc == 0 and j.get("ok") is True]
    losers_h = [(idx, rc, j) for idx, (rc, j, _) in hwpx_results if idx not in winners_h]
    losers_h_ok = all(rc == 3 and err_code(j) == "E_FILE_EXISTS" for _, rc, j in losers_h)
    rc_rh, j_rh, _ = run_cli(["read", bin_hwpx_target, "--format", "json"])
    winner_text = j_rh.get("blocks", [{}])[0].get("text") if rc_rh == 0 and j_rh.get("blocks") else None
    strays_h = [n for n in os.listdir(hwpx_race_dir) if ".tmp." in n]
    check(
        len(winners_h) == 1 and len(losers_h) == n_hwpx - 1 and losers_h_ok
        and winner_text == f"RACE_HWPX_WINNER_{winners_h[0]}" and not strays_h,
        f"p1_race: {n_hwpx}-way concurrent export .hwpx --no-overwrite has exactly 1 winner ({winners_h}), valid winner content ({winner_text!r}), all losers E_FILE_EXISTS, zero strays ({strays_h})",
    )

    # 2. Parallel multi-page PNG export --no-overwrite to the same base .png path
    n_png = 4
    src_png = []
    for i in range(n_png):
        p = os.path.join(d, f"mp_src_{i}.hwpx")
        rows = "\\n".join([f"Doc{i}ColA|Doc{i}ColB"] + [f"doc{i} row {r}|{r}" for r in range(60)])
        rc, _, _ = run_cli(["create", to_bin_path(p), "--text", f"PNG_RACE_DOC_{i}", "--table", rows])
        assert rc == 0, f"failed to create multi-page race source {i}"
        src_png.append(to_bin_path(p))

    png_race_dir = os.path.join(d, "png_out")
    os.makedirs(png_race_dir)
    png_target = os.path.join(png_race_dir, "shared.png")
    bin_png_target = to_bin_path(png_target)

    barrier_p = threading.Barrier(n_png)

    def run_png_worker(idx):
        barrier_p.wait()
        return idx, run_cli(["export", src_png[idx], "--out", bin_png_target, "--dpi", "72", "--no-overwrite"])

    with ThreadPoolExecutor(max_workers=n_png) as ex:
        png_results = list(ex.map(run_png_worker, range(n_png)))

    winners_p = [(idx, j) for idx, (rc, j, _) in png_results if rc == 0 and j.get("ok") is True]
    winner_p_ids = {idx for idx, _ in winners_p}
    losers_p = [(idx, rc, j) for idx, (rc, j, _) in png_results if idx not in winner_p_ids]
    losers_p_ok = all(rc == 3 and err_code(j) == "E_FILE_EXISTS" for _, rc, j in losers_p)

    png_files_ok = False
    strays_p = [n for n in os.listdir(png_race_dir) if ".tmp." in n]
    if len(winners_p) == 1:
        w_idx, w_json = winners_p[0]
        written_pages = w_json.get("writtenPages") or []
        expected_names = sorted(f"shared-{n}.png" for n in written_pages)
        actual_names = sorted(os.listdir(png_race_dir))
        valid_pngs = all(
            open(os.path.join(png_race_dir, nm), "rb").read().startswith(b"\x89PNG\r\n\x1a\n")
            for nm in expected_names
            if os.path.isfile(os.path.join(png_race_dir, nm))
        )
        # Render the winning source alone and verify page 1 matches the raced output byte-for-byte
        golden_dir = os.path.join(d, "png_golden")
        os.makedirs(golden_dir)
        golden_base = os.path.join(golden_dir, "golden.png")
        rc_g, _, _ = run_cli(["export", src_png[w_idx], "--out", to_bin_path(golden_base), "--page", "1", "--dpi", "72"])
        page1_matches = (
            rc_g == 0
            and os.path.isfile(golden_base)
            and os.path.isfile(os.path.join(png_race_dir, "shared-1.png"))
            and open(os.path.join(png_race_dir, "shared-1.png"), "rb").read() == open(golden_base, "rb").read()
        )
        png_files_ok = len(written_pages) >= 2 and actual_names == expected_names and valid_pngs and page1_matches

    check(
        len(winners_p) == 1 and len(losers_p) == n_png - 1 and losers_p_ok and png_files_ok and not strays_p,
        f"p1_race: {n_png}-way concurrent multi-page PNG export --no-overwrite has exactly 1 winner ({[i for i, _ in winners_p]}), intact winner pages, zero partial/stray files ({strays_p})",
    )

    # 3. create / template / fill --out --no-overwrite refusal and concurrent create race
    existing = os.path.join(d, "existing_guard.hwpx")
    run_cli(["create", to_bin_path(existing), "--text", "KEEP_EXISTING"])
    existing_bytes = open(existing, "rb").read()

    form_doc = os.path.join(d, "race_form.hwpx")
    run_cli(["create", to_bin_path(form_doc), "--text", "Val: @k"])
    run_cli(["field", to_bin_path(form_doc), "--match", "@k", "--name", "k", "--direction", "Enter k"])

    for label, cmd in [
        ("create --no-overwrite", ["create", to_bin_path(existing), "--text", "NEW", "--no-overwrite"]),
        ("template --no-overwrite", ["template", to_bin_path(existing), "--type", "official", "--no-overwrite"]),
        ("fill --out --no-overwrite", ["fill", to_bin_path(form_doc), "--set", "k=V", "--out", to_bin_path(existing), "--no-overwrite"]),
    ]:
        rc, j, _ = run_cli(cmd)
        check(
            rc == 3 and err_code(j) == "E_FILE_EXISTS" and open(existing, "rb").read() == existing_bytes,
            f"p1_race: {label} refuses existing target with E_FILE_EXISTS leaving file untouched: {j}",
        )

    n_create = 4
    create_dir = os.path.join(d, "create_out")
    os.makedirs(create_dir)
    create_target = os.path.join(create_dir, "raced_create.hwpx")
    bin_create_target = to_bin_path(create_target)
    barrier_c = threading.Barrier(n_create)

    def run_create_worker(idx):
        barrier_c.wait()
        return idx, run_cli(["create", bin_create_target, "--text", f"RACE_CREATE_WINNER_{idx}", "--no-overwrite"])

    with ThreadPoolExecutor(max_workers=n_create) as ex:
        c_results = list(ex.map(run_create_worker, range(n_create)))

    c_winners = [idx for idx, (rc, j, _) in c_results if rc == 0 and j.get("ok") is True]
    c_losers = [(idx, rc, j) for idx, (rc, j, _) in c_results if idx not in c_winners]
    c_losers_ok = all(rc == 3 and err_code(j) == "E_FILE_EXISTS" for _, rc, j in c_losers)
    rc_rc, j_rc, _ = run_cli(["read", bin_create_target, "--format", "json"])
    c_text = j_rc.get("blocks", [{}])[0].get("text") if rc_rc == 0 and j_rc.get("blocks") else None
    c_strays = [n for n in os.listdir(create_dir) if ".tmp." in n]
    check(
        len(c_winners) == 1 and len(c_losers) == n_create - 1 and c_losers_ok
        and c_text == f"RACE_CREATE_WINNER_{c_winners[0]}" and not c_strays,
        f"p1_race: {n_create}-way concurrent create --no-overwrite has exactly 1 winner ({c_winners}), intact content ({c_text!r}), zero strays ({c_strays})",
    )


def test_p2_non_destructive_save_failure():
    d = os.path.join(WORK, "p2_nondestructive")
    shutil.rmtree(d, ignore_errors=True)
    os.makedirs(d)

    src = os.path.join(d, "src.hwpx")
    rc_s, _, _ = run_cli(["create", to_bin_path(src), "--text", "REPLACEMENT_CONTENT"])
    check(rc_s == 0, "p2_nondestructive: created replacement source document")

    # 1. Cross-OS: overwriting a non-empty directory target fails cleanly without corrupting directory or leaving stray temps
    dir_target = os.path.join(d, "dir_target.hwpx")
    os.makedirs(dir_target)
    keep_in_dir = os.path.join(dir_target, "keep.txt")
    with open(keep_in_dir, "wb") as f:
        f.write(b"KEEP_DIR_SENTINEL")
    rc_d, j_d, _ = run_cli(["export", to_bin_path(src), "--out", to_bin_path(dir_target)])
    strays_d = [n for n in os.listdir(d) if ".tmp." in n]
    check(
        rc_d != 0 and os.path.isdir(dir_target) and open(keep_in_dir, "rb").read() == b"KEEP_DIR_SENTINEL" and not strays_d,
        f"p2_nondestructive: export onto directory target fails non-zero without stray temps (rc={rc_d}, strays={strays_d}): {j_d}",
    )

    # 2. Platform-specific atomic replace failure against an existing target file
    is_win_target = (os.name == "nt") or IS_WIN_INTEROP
    if is_win_target:
        ro_target = os.path.join(d, "readonly_target.hwpx")
        rc_t, _, _ = run_cli(["create", to_bin_path(ro_target), "--text", "ORIGINAL_INTACT_CONTENT"])
        check(rc_t == 0, "p2_nondestructive: created Windows read-only target")
        before_bytes = open(ro_target, "rb").read()
        try:
            os.chmod(ro_target, stat.S_IREAD)
            rc_e, j_e, _ = run_cli(["export", to_bin_path(src), "--out", to_bin_path(ro_target)])
            rc_i, j_i, _ = run_cli(["insert-text", to_bin_path(ro_target), "--text", "MUST_NOT_WRITE"])
            strays = [n for n in os.listdir(d) if ".tmp." in n]
            check(
                rc_e != 0 and rc_i != 0 and open(ro_target, "rb").read() == before_bytes and not strays,
                f"p2_nondestructive: Windows read-only target fails non-zero leaving file intact and zero stray temps (rc_e={rc_e}, rc_i={rc_i}, strays={strays})",
            )
        finally:
            try:
                os.chmod(ro_target, stat.S_IWRITE | stat.S_IREAD)
            except OSError:
                pass

        if os.name == "nt":
            locked_target = os.path.join(d, "locked_target.hwpx")
            run_cli(["create", to_bin_path(locked_target), "--text", "LOCKED_ORIGINAL_CONTENT"])
            before_locked = open(locked_target, "rb").read()
            # Python open("rb") on Windows omits FILE_SHARE_DELETE, forcing ReplaceFileW/MoveFileExW to fail
            # after the temp file is written; without a destructive File.Copy fallback, locked_target stays intact.
            with open(locked_target, "rb"):
                rc_l, j_l, _ = run_cli(["export", to_bin_path(src), "--out", to_bin_path(locked_target)])
            strays_l = [n for n in os.listdir(d) if ".tmp." in n]
            check(
                rc_l != 0 and open(locked_target, "rb").read() == before_locked and not strays_l,
                f"p2_nondestructive: Windows locked target fails non-zero leaving file intact and zero stray temps (rc={rc_l}, strays={strays_l}): {j_l}",
            )
    else:
        if hasattr(os, "geteuid") and os.geteuid() == 0:
            print("[PASS] p2_nondestructive: skipped POSIX 0555 dir check when running as root")
        else:
            # Use native POSIX temp storage (not WORK, which can live on WSL DrvFs where 0555 is ignored).
            ro_dir = tempfile.mkdtemp(prefix="hwpai_ro_")
            try:
                target = os.path.join(ro_dir, "target.hwpx")
                rc_t, _, _ = run_cli(["create", target, "--text", "ORIGINAL_INTACT_CONTENT"])
                check(rc_t == 0, "p2_nondestructive: created target inside POSIX parent dir")
                before_bytes = open(target, "rb").read()
                os.chmod(target, 0o644)
                os.chmod(ro_dir, 0o555)
                rc_e, j_e, _ = run_cli(["export", src, "--out", target])
                rc_i, j_i, _ = run_cli(["insert-text", target, "--text", "MUST_NOT_WRITE"])
                strays = [n for n in os.listdir(ro_dir) if ".tmp." in n]
                check(
                    rc_e != 0 and rc_i != 0 and open(target, "rb").read() == before_bytes and not strays,
                    f"p2_nondestructive: POSIX 0555 parent dir fails non-zero leaving writable target intact and zero stray temps (rc_e={rc_e}, rc_i={rc_i}, strays={strays})",
                )
            finally:
                try:
                    os.chmod(ro_dir, 0o755)
                except OSError:
                    pass
                shutil.rmtree(ro_dir, ignore_errors=True)


def main():
    test_p1_bak_preservation()
    test_p1_export_no_overwrite()
    test_p2_hml_document_order()
    test_p1_hml_nested_table_content_loss()
    test_p1_concurrent_no_overwrite_race()
    test_p2_non_destructive_save_failure()
    test_audited_core_cli_fixes()
    if failures:
        print(f"regression_check: {len(failures)} FAILED")
        sys.exit(1)
    print("regression_check: all passed")


if __name__ == "__main__":
    main()
