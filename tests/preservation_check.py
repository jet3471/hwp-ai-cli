#!/usr/bin/env python3
"""Public preservation check: edits on public realistic HWPX forms must preserve
existing styles, header definitions, untouched paragraph layouts, table cell properties,
binary payloads, and every unmodeled object (text boxes, shapes, pictures, equations,
bookmarks, grouped containers).

Usage: python3 tests/preservation_check.py <hwp-ai binary> <work dir>
"""
import json
import os
import re
import shutil
import struct
import subprocess
import sys
import xml.etree.ElementTree as ET
import zipfile
import zlib
from collections import Counter

if len(sys.argv) < 3:
    print("usage: preservation_check.py <hwp-ai binary> <work dir>", file=sys.stderr)
    sys.exit(2)

BIN = os.path.abspath(sys.argv[1])
WORK = os.path.abspath(sys.argv[2])
HERE = os.path.dirname(os.path.abspath(__file__))
PUBLIC_FORMS = os.path.join(HERE, "fixtures", "public-forms")
IS_WIN_INTEROP = BIN.lower().endswith(".exe") and os.name != "nt"

UNMODELED = {
    "hp:rect", "hp:drawText", "hp:pic", "hc:img", "hp:equation", "hp:line",
    "hp:ellipse", "hp:arc", "hp:polygon", "hp:curve", "hp:connectLine",
    "hp:container", "hp:ole", "hp:chart", "hp:video", "hp:dutmal",
    "hp:compose", "hp:bookmark", "hp:textart",
}
TAG_RE = re.compile(r"<([A-Za-z][\w.-]*):([\w.-]+)[\s/>]")
HP_NS = "http://www.hancom.co.kr/hwpml/2011/paragraph"
HH_NS = "http://www.hancom.co.kr/hwpml/2011/head"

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


def element_counts(hwpx_path):
    c = Counter()
    with zipfile.ZipFile(hwpx_path) as z:
        for name in z.namelist():
            if re.match(r"Contents/section\d+\.xml$", name):
                xml = z.read(name).decode("utf-8")
                for prefix, local in TAG_RE.findall(xml):
                    tag = prefix + ":" + local
                    if tag not in ("hp:linesegarray", "hp:lineseg"):
                        c[tag] += 1
    return c


def read_bindata(hwpx_path):
    bins = {}
    with zipfile.ZipFile(hwpx_path) as z:
        for name in z.namelist():
            if name.startswith("BinData/"):
                bins[name] = z.read(name)
    return bins


def read_header_defs(hwpx_path):
    defs = {}
    with zipfile.ZipFile(hwpx_path) as z:
        root = ET.fromstring(z.read("Contents/header.xml"))
    for kind in ("charPr", "paraPr", "borderFill"):
        bucket = {}
        for el in root.iter(f"{{{HH_NS}}}{kind}"):
            el_id = el.attrib.get("id")
            if el_id is not None:
                bucket[el_id] = ET.tostring(el, encoding="unicode")
        defs[kind] = bucket
    return defs


def read_section0(hwpx_path):
    with zipfile.ZipFile(hwpx_path) as z:
        return ET.fromstring(z.read("Contents/section0.xml"))


def extract_unmodeled_subtrees(hwpx_path):
    root = read_section0(hwpx_path)
    out = {}
    for local in ("rect", "pic", "equation", "line", "ellipse", "container", "bookmark"):
        tag = f"{{{HP_NS}}}{local}"
        out[local] = [ET.tostring(el, encoding="unicode") for el in root.iter(tag)]
    return out


def make_tiny_png(path):
    w, h = 24, 12
    raw = b"".join(b"\x00" + bytes([180, 20, 20, 255] * w) for _ in range(h))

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


def verify_header_append_only(before_defs, after_defs, label):
    for kind, orig_map in before_defs.items():
        after_map = after_defs.get(kind, {})
        for el_id, orig_xml in orig_map.items():
            if after_map.get(el_id) != orig_xml:
                check(False, f"{label}: header.xml {kind} id={el_id} was mutated or removed")
                return
    check(True, f"{label}: header.xml definitions preserved append-only")


def verify_bindata_preserved(before_bins, after_bins, label):
    missing_or_changed = [k for k, v in before_bins.items() if after_bins.get(k) != v]
    check(not missing_or_changed, f"{label}: BinData entries byte-identical ({len(before_bins)} entries)" +
          (f" (changed: {missing_or_changed})" if missing_or_changed else ""))


def verify_unmodeled_subtrees(before_trees, after_trees, label, allow_extra_pic=False):
    for local, orig_list in before_trees.items():
        after_list = after_trees.get(local, [])
        if allow_extra_pic and local == "pic":
            ok = all(item in after_list for item in orig_list) and len(after_list) >= len(orig_list)
        else:
            ok = (after_list == orig_list)
        if not ok:
            check(False, f"{label}: unmodeled hp:{local} subtree changed (before={len(orig_list)}, after={len(after_list)})")
            return
    check(True, f"{label}: all unmodeled XML subtrees identical before/after edit")


def main():
    # 1. Run corpus_check.py across all public realistic forms (every edit command + .hwp E_CONTENT_LOSS guard).
    corpus_out = os.path.join(WORK, "public-corpus-out")
    shutil.rmtree(corpus_out, ignore_errors=True)
    os.makedirs(corpus_out, exist_ok=True)
    r = subprocess.run(
        [sys.executable, os.path.join(HERE, "corpus_check.py"), BIN, PUBLIC_FORMS, corpus_out],
        capture_output=True, text=True, encoding="utf-8",
    )
    check(
        r.returncode == 0,
        "public-forms corpus_check (all 17 edit commands + fill + .hwp E_CONTENT_LOSS/--force)" +
        ("" if r.returncode == 0 else ": " + (r.stdout + r.stderr)[-500:]),
    )

    # 2. Deep before/after fidelity check on official-application-form.hwpx
    form_src = os.path.join(PUBLIC_FORMS, "official-application-form.hwpx")
    before_header = read_header_defs(form_src)
    before_bins = read_bindata(form_src)
    before_trees = extract_unmodeled_subtrees(form_src)
    before_sec = read_section0(form_src)
    before_paras = list(before_sec.findall(f"{{{HP_NS}}}p"))
    # Capture untouched metadata paragraph's exact paraPrIDRef, charPrIDRef, and linesegarray
    meta_before = None
    for p in before_paras:
        txt = "".join(p.itertext())
        if "FORM-2026-001" in txt:
            meta_before = (
                p.attrib.get("paraPrIDRef"),
                [run.attrib.get("charPrIDRef") for run in p.findall(f"{{{HP_NS}}}run")],
                ET.tostring(p.find(f"{{{HP_NS}}}linesegarray"), encoding="unicode") if p.find(f"{{{HP_NS}}}linesegarray") is not None else None,
            )
            break
    check(meta_before is not None and meta_before[2] is not None, "form fixture has stored linesegarray on untouched paragraph")

    # Capture original table cell geometry and borderFillIDRef for row 0 (untouched by fill)
    before_tbl = before_sec.find(f".//{{{HP_NS}}}tbl")
    before_row0 = [
        (
            tc.attrib.get("borderFillIDRef"),
            ET.tostring(tc.find(f"{{{HP_NS}}}cellSpan"), encoding="unicode"),
            ET.tostring(tc.find(f"{{{HP_NS}}}cellSz"), encoding="unicode"),
        )
        for tc in before_tbl.findall(f"{{{HP_NS}}}tr")[0].findall(f"{{{HP_NS}}}tc")
    ]

    # Fill all 5 CLICK_HERE fields into a new file and verify full structural/style preservation
    filled = os.path.join(WORK, "form-filled.hwpx")
    rc, j, _ = run_cli([
        "fill", to_bin_path(form_src),
        "--set", "applicant_inline=Kim Minji",
        "--set", "department=Platform QA",
        "--set", "applicant=Kim Minji",
        "--set", "subject=Public Preservation Verification",
        "--set", "notes=Line 1\\nLine 2",
        "--out", to_bin_path(filled),
    ])
    check(rc == 0 and j.get("ok") is True and j.get("filled") == 5, f"form fill populated all 5 fields: {j}")
    verify_header_append_only(before_header, read_header_defs(filled), "form fill")
    verify_bindata_preserved(before_bins, read_bindata(filled), "form fill")
    verify_unmodeled_subtrees(before_trees, extract_unmodeled_subtrees(filled), "form fill")

    # Check untouched metadata paragraph kept its exact style + stored linesegarray
    after_sec = read_section0(filled)
    meta_after = None
    for p in after_sec.findall(f"{{{HP_NS}}}p"):
        if "FORM-2026-001" in "".join(p.itertext()):
            lsa = p.find(f"{{{HP_NS}}}linesegarray")
            meta_after = (
                p.attrib.get("paraPrIDRef"),
                [run.attrib.get("charPrIDRef") for run in p.findall(f"{{{HP_NS}}}run")],
                ET.tostring(lsa, encoding="unicode") if lsa is not None else None,
            )
            break
    check(meta_after == meta_before, f"form fill kept untouched paragraph style & linesegarray intact")

    # Check untouched table header row kept exact borderFillIDRef, cellSpan, cellSz
    after_tbl = after_sec.find(f".//{{{HP_NS}}}tbl")
    after_row0 = [
        (
            tc.attrib.get("borderFillIDRef"),
            ET.tostring(tc.find(f"{{{HP_NS}}}cellSpan"), encoding="unicode"),
            ET.tostring(tc.find(f"{{{HP_NS}}}cellSz"), encoding="unicode"),
        )
        for tc in after_tbl.findall(f"{{{HP_NS}}}tr")[0].findall(f"{{{HP_NS}}}tc")
    ]
    check(after_row0 == before_row0, "form fill kept untouched table header row styles/sizes intact")

    # Verify filled form still reads back values, computes layout, and exports cleanly to PDF & PNG
    rc_r, j_r, _ = run_cli(["read", to_bin_path(filled), "--format", "context"])
    check(rc_r == 0 and "Platform QA" in j_r.get("text", "") and "Public Preservation Verification" in j_r.get("text", ""),
          "form fill readback shows filled values")
    rc_l, j_l, _ = run_cli(["layout", to_bin_path(filled)])
    check(rc_l == 0 and j_l.get("pages", 0) >= 1, f"form fill layout succeeds: {j_l}")
    pdf_out = os.path.join(WORK, "form-filled.pdf")
    png_out = os.path.join(WORK, "form-filled.png")
    rc_pdf, _, _ = run_cli(["export", to_bin_path(filled), "--out", to_bin_path(pdf_out)])
    rc_png, _, _ = run_cli(["export", to_bin_path(filled), "--out", to_bin_path(png_out), "--page", "1", "--dpi", "72"])
    check(rc_pdf == 0 and open(pdf_out, "rb").read(5) == b"%PDF-", "form fill exports valid PDF")
    check(rc_png == 0 and open(png_out, "rb").read(4) == b"\x89PNG", "form fill exports valid PNG")

    # Verify .hml export refuses with E_CONTENT_LOSS without --force and succeeds with --force + W_CONTENT_DROPPED
    hml_out = os.path.join(WORK, "form-loss.hml")
    if os.path.exists(hml_out):
        os.remove(hml_out)
    rc_hml, j_hml, _ = run_cli(["export", to_bin_path(form_src), "--out", to_bin_path(hml_out)])
    check(
        rc_hml == 4 and (j_hml.get("error") or {}).get("code") == "E_CONTENT_LOSS" and not os.path.exists(hml_out),
        f"form export to .hml without --force refused with E_CONTENT_LOSS: {j_hml}",
    )
    rc_hml_f, _, err_hml_f = run_cli(["export", to_bin_path(form_src), "--out", to_bin_path(hml_out), "--force"])
    check(rc_hml_f == 0 and os.path.exists(hml_out) and "W_CONTENT_DROPPED" in err_hml_f,
          "form export to .hml with --force succeeds and emits W_CONTENT_DROPPED")

    # 3. Split-run targeted replace --nth and sign-image on multi-section-report.hwpx while preserving shapes/containers/pictures
    rep_src = os.path.join(PUBLIC_FORMS, "multi-section-report.hwpx")
    rep_copy = os.path.join(WORK, "report-targeted.hwpx")
    shutil.copyfile(rep_src, rep_copy)
    rep_before_header = read_header_defs(rep_copy)
    rep_before_bins = read_bindata(rep_copy)
    rep_before_trees = extract_unmodeled_subtrees(rep_copy)

    # Second signer line is split across two adjacent <hp:run> nodes in multi-section-report.hwpx
    seal_mark = "(\uc11c\uba85)"
    signer2_old = "\uac80\ud1a0\uc7902: ____ (\uc11c\uba85)"
    signer2_new = "\uac80\ud1a0\uc7902: Alex (\uc11c\uba85)"
    rc_rn, j_rn, _ = run_cli(["replace", to_bin_path(rep_copy), "--old", signer2_old, "--new", signer2_new, "--nth", "1"])
    check(rc_rn == 0 and j_rn.get("replaced") == 1, f"split-run replace --nth succeeded on report fixture: {j_rn}")

    seal_png = os.path.join(WORK, "seal.png")
    make_tiny_png(seal_png)
    rc_si, j_si, _ = run_cli(["sign-image", to_bin_path(rep_copy), "--image", to_bin_path(seal_png), "--match", seal_mark, "--nth", "2", "--width", "12"])
    check(rc_si == 0 and j_si.get("ok") is True and j_si.get("nth") == 2, f"split-run sign-image --nth 2 succeeded on report fixture: {j_si}")

    verify_header_append_only(rep_before_header, read_header_defs(rep_copy), "report targeted edits")
    verify_bindata_preserved(rep_before_bins, read_bindata(rep_copy), "report targeted edits")
    verify_unmodeled_subtrees(rep_before_trees, extract_unmodeled_subtrees(rep_copy), "report targeted edits", allow_extra_pic=True)

    if failures:
        print(f"preservation_check: {len(failures)} FAILED")
        sys.exit(1)
    print("preservation_check: all passed")


if __name__ == "__main__":
    main()
