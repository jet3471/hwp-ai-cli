#!/usr/bin/env python3
"""Checks `hwp-ai export` to PDF and PNG. Standard library only, so it runs on every CI machine.

Usage: python3 tests/render_check.py <hwp-ai binary> <work dir relative to the repo root> [--update-golden]

What it checks (each line prints [PASS] name or [FAIL] name: detail):
  - PNG: one file per page named <name>-1.png ..., page count = `layout`, picture size = paper size at --dpi,
    --page N writes one file under the exact name, and every page matches the stored reference picture in
    tests/fixtures/render/ (drawn with the bundled fonts, HWPAI_RENDER_FONTS=bundled, so every machine draws the
    same glyphs). The comparison is also run against a wrong page to prove it can fail.
  - PDF: header and trailer, cross-reference offsets point at their objects, page count = `layout`,
    --page N writes one page, every embedded font is a valid TrueType file that still holds every drawn glyph
    after subsetting, the text read back through ToUnicode contains every paragraph of `read` (spaces kept
    on single-line paragraphs), header, footer and page numbers on each page, and the file stays small.
  - .hwp input is drawn from a converted copy and says so (W_RENDER_CONVERTED).
Paths given to the binary are relative to the repo root so a Windows .exe started from WSL can use them.
"""
import json
import os
import re
import struct
import subprocess
import sys
import zlib

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
FIXTURE = "tests/fixtures/render.hwpx"
HWP_FIXTURE = "tests/fixtures/sample.hwp"
SHAPES_FIXTURE = "tests/fixtures/render-shapes.hwpx"
GOLDEN_DIR = "tests/fixtures/render"
GOLDEN_DPI = 100
# share of ink pixels allowed to have no ink within one pixel in the other picture
GOLDEN_TOLERANCE = 0.01

results = []


def check(name, ok, detail=""):
    results.append((name, bool(ok)))
    if ok:
        print("[PASS] " + name)
    else:
        print("[FAIL] " + name + (": " + detail if detail else ""))


def run(binary, args, bundled=True):
    env = dict(os.environ)
    if bundled:
        env["HWPAI_RENDER_FONTS"] = "bundled"
        # a Windows .exe started from WSL only sees variables listed in WSLENV
        env["WSLENV"] = ":".join(x for x in [env.get("WSLENV", ""), "HWPAI_RENDER_FONTS"] if x)
    p = subprocess.run([binary] + args + ["--json"], cwd=ROOT, stdin=subprocess.DEVNULL,
                       stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=env)
    out = p.stdout.decode("utf-8", "replace").strip()
    try:
        data = json.loads(out.splitlines()[-1]) if out else {}
    except ValueError:
        data = {"_raw": out}
    return p.returncode, data, p.stderr.decode("utf-8", "replace")


# ------------------------------------------------------------------ PNG

def read_png(path):
    """Returns (width, height, gray rows as bytes) with alpha blended over white."""
    with open(path, "rb") as f:
        data = f.read()
    if data[:8] != b"\x89PNG\r\n\x1a\n":
        raise ValueError("not a PNG file")
    pos, idat, ihdr = 8, [], None
    while pos < len(data):
        length, kind = struct.unpack(">I4s", data[pos:pos + 8])
        body = data[pos + 8:pos + 8 + length]
        crc = struct.unpack(">I", data[pos + 8 + length:pos + 12 + length])[0]
        if zlib.crc32(kind + body) & 0xFFFFFFFF != crc:
            raise ValueError("bad CRC in chunk " + kind.decode("latin-1"))
        if kind == b"IHDR":
            ihdr = struct.unpack(">IIBBBBB", body)
        elif kind == b"IDAT":
            idat.append(body)
        elif kind == b"IEND":
            break
        pos += 12 + length
    w, h, depth, ctype, _, _, interlace = ihdr
    if depth != 8 or interlace != 0 or ctype not in (0, 2, 4, 6):
        raise ValueError("unsupported PNG layout depth=%d color=%d interlace=%d" % (depth, ctype, interlace))
    bpp = {0: 1, 2: 3, 4: 2, 6: 4}[ctype]
    raw = zlib.decompress(b"".join(idat))
    stride = w * bpp
    prev = bytearray(stride)
    rows = []
    pos = 0
    for _ in range(h):
        ft = raw[pos]
        line = bytearray(raw[pos + 1:pos + 1 + stride])
        pos += 1 + stride
        if ft == 1:
            for i in range(bpp, stride):
                line[i] = (line[i] + line[i - bpp]) & 0xFF
        elif ft == 2:
            for i in range(stride):
                line[i] = (line[i] + prev[i]) & 0xFF
        elif ft == 3:
            for i in range(stride):
                left = line[i - bpp] if i >= bpp else 0
                line[i] = (line[i] + ((left + prev[i]) >> 1)) & 0xFF
        elif ft == 4:
            for i in range(stride):
                a = line[i - bpp] if i >= bpp else 0
                b = prev[i]
                c = prev[i - bpp] if i >= bpp else 0
                p = a + b - c
                pa, pb, pc = abs(p - a), abs(p - b), abs(p - c)
                pr = a if pa <= pb and pa <= pc else (b if pb <= pc else c)
                line[i] = (line[i] + pr) & 0xFF
        elif ft != 0:
            raise ValueError("bad PNG filter %d" % ft)
        prev = line
        if ctype in (2, 6):
            r, g, b = line[0::bpp], line[1::bpp], line[2::bpp]
            gray = bytes((rr * 299 + gg * 587 + bb * 114) // 1000 for rr, gg, bb in zip(r, g, b))
        else:
            gray = bytes(line[0::bpp])
        if ctype in (4, 6):
            alpha = line[bpp - 1::bpp]
            gray = bytes(255 - ((255 - v) * a) // 255 for v, a in zip(gray, alpha))
        rows.append(gray)
    return w, h, rows


def ink_mask(rows, threshold):
    return [bytes(1 if v < threshold else 0 for v in row) for row in rows]


def grow(mask):
    """Each pixel becomes ink if it or one of its 8 neighbours is ink."""
    h, w = len(mask), len(mask[0])
    horiz = []
    for row in mask:
        r = bytearray(row)
        for i in range(w):
            if row[i]:
                if i > 0:
                    r[i - 1] = 1
                if i + 1 < w:
                    r[i + 1] = 1
        horiz.append(r)
    out = []
    for y in range(h):
        r = bytearray(horiz[y])
        for yy in (y - 1, y + 1):
            if 0 <= yy < h:
                for i, v in enumerate(horiz[yy]):
                    if v:
                        r[i] = 1
        out.append(r)
    return out


def compare_pictures(a_path, b_path):
    """Share of ink pixels in either picture with no ink within one pixel in the other (0 = same)."""
    aw, ah, ar = read_png(a_path)
    bw, bh, br = read_png(b_path)
    if (aw, ah) != (bw, bh):
        return 1.0, "size %dx%d vs %dx%d" % (aw, ah, bw, bh)
    return compare_rows(ar, br)


def compare_rows(ar, br):
    ah, aw = len(ar), len(ar[0])
    # dark pixels in one picture need at least light ink within one pixel in the other: the glyph rasterizer
    # differs between systems (Windows draws strokes a little lighter or shifted by a pixel)
    am, bm = ink_mask(ar, 192), ink_mask(br, 192)
    ag, bg = grow(ink_mask(ar, 240)), grow(ink_mask(br, 240))
    # counted per 50x50 tile too, so one missing word on a full page is not averaged away
    tile = 50
    tiles = {}
    for y in range(ah):
        for i in range(aw):
            a, b = am[y][i], bm[y][i]
            if a or b:
                t = tiles.setdefault((y // tile, i // tile), [0, 0])
                if a:
                    t[0] += 1
                    t[1] += 0 if bg[y][i] else 1
                if b:
                    t[0] += 1
                    t[1] += 0 if ag[y][i] else 1
    ink = sum(t[0] for t in tiles.values())
    miss = sum(t[1] for t in tiles.values())
    if ink == 0:
        return 1.0, "no ink in either picture"
    worst_key, worst = None, 0.0
    for key, (tink, tmiss) in tiles.items():
        if tink >= 100 and tmiss / tink > worst:
            worst_key, worst = key, tmiss / tink
    note = "%d of %d ink pixels differ" % (miss, ink)
    if worst_key:
        note += ", worst tile at x=%d y=%d: %.3f" % (worst_key[1] * tile, worst_key[0] * tile, worst)
    return max(miss / ink, worst), note


# ------------------------------------------------------------------ PDF

def pdf_objects(data):
    objs = {}
    for m in re.finditer(rb"(\d+) 0 obj\b(.*?)\bendobj", data, re.S):
        objs[int(m.group(1))] = m.group(2)
    return objs


def pdf_stream(body):
    if b"stream" not in body:
        return None
    head, rest = body.split(b"stream", 1)
    rest = rest[2:] if rest.startswith(b"\r\n") else rest[1:]
    length = re.search(rb"/Length (\d+)", head)
    raw = rest[:int(length.group(1))] if length else rest[:rest.rfind(b"endstream")]
    if b"/FlateDecode" in head:
        return zlib.decompress(raw)
    return raw


def pdf_xref_ok(data, objs):
    m = re.search(rb"startxref\s+(\d+)\s+%%EOF\s*$", data)
    if not m:
        return False, "no startxref / %%EOF at the end"
    pos = int(m.group(1))
    if data[pos:pos + 4] != b"xref":
        return False, "startxref does not point at the xref table"
    lines = data[pos:].split(b"\n")
    first, count = (int(x) for x in lines[1].split()[:2])
    bad = []
    for k in range(count):
        parts = lines[2 + k].split()
        num = first + k
        if parts[2] == b"n":
            off = int(parts[0])
            if not data[off:off + 20].startswith(("%d 0 obj" % num).encode()):
                bad.append(num)
    if bad:
        return False, "xref offsets wrong for objects %s" % bad[:5]
    if len([1 for k in range(count) if lines[2 + k].split()[2] == b"n"]) != len(objs):
        return False, "xref lists a different number of objects than the file holds"
    return True, "%d objects" % len(objs)


def ref(body, key):
    m = re.search(rb"/" + key + rb" (\d+) 0 R", body)
    return int(m.group(1)) if m else None


def parse_cmap(text):
    mp = {}
    for block in re.findall(rb"beginbfchar(.*?)endbfchar", text, re.S):
        for src, dst in re.findall(rb"<([0-9A-Fa-f]+)>\s*<([0-9A-Fa-f]+)>", block):
            mp[int(src, 16)] = bytes.fromhex(dst.decode()).decode("utf-16-be")
    for block in re.findall(rb"beginbfrange(.*?)endbfrange", text, re.S):
        for lo, hi, dst in re.findall(rb"<([0-9A-Fa-f]+)>\s*<([0-9A-Fa-f]+)>\s*<([0-9A-Fa-f]+)>", block):
            base = int(dst, 16)
            for k, code in enumerate(range(int(lo, 16), int(hi, 16) + 1)):
                mp[code] = chr(base + k)
    return mp


def check_truetype(font, used):
    """Validates the sfnt table directory and that every used glyph id still has outline data."""
    if font[:4] not in (b"\x00\x01\x00\x00", b"true"):
        return "not a TrueType file"
    n = struct.unpack(">H", font[4:6])[0]
    tables = {}
    for k in range(n):
        tag, _, off, length = struct.unpack(">4sIII", font[12 + 16 * k:28 + 16 * k])
        if off + length > len(font):
            return "table %s runs past the end" % tag
        tables[tag] = font[off:off + length]
    for t in (b"head", b"hhea", b"maxp", b"loca", b"glyf", b"hmtx", b"cmap"):
        if t not in tables:
            return "table %s missing" % t.decode()
    if struct.unpack(">I", tables[b"head"][12:16])[0] != 0x5F0F3CF5:
        return "head magic number wrong"
    long_loca = struct.unpack(">h", tables[b"head"][50:52])[0] == 1
    glyphs = struct.unpack(">H", tables[b"maxp"][4:6])[0]
    loca = tables[b"loca"]
    if long_loca:
        offs = struct.unpack(">%dI" % (glyphs + 1), loca[:4 * (glyphs + 1)])
    else:
        offs = [x * 2 for x in struct.unpack(">%dH" % (glyphs + 1), loca[:2 * (glyphs + 1)])]
    if any(offs[k] > offs[k + 1] for k in range(glyphs)) or offs[-1] > len(tables[b"glyf"]):
        return "loca offsets out of order or past glyf"
    empty = [g for g, ch in used if g >= glyphs or (offs[g] == offs[g + 1] and not ch.isspace())]
    if empty:
        return "drawn glyphs lost by subsetting: %s" % empty[:5]
    return None


def pdf_pages(data):
    """Returns (pages, fonts) where pages is a list of lists of text lines and fonts maps font object ids
    to (ToUnicode map, font file bytes or None, set of used glyph ids)."""
    objs = pdf_objects(data)
    pages_root = [b for b in objs.values() if re.search(rb"/Type /Pages\b", b)]
    kids = [int(x) for x in re.findall(rb"(\d+) 0 R", re.search(rb"/Kids \[(.*?)\]", pages_root[0], re.S).group(1))]
    fonts = {}
    pages = []
    for pid in kids:
        page = objs[pid]
        font_dict = re.search(rb"/Font <<(.*?)>>", page, re.S)
        names = {}
        if font_dict:
            for name, oid in re.findall(rb"/(\w+) (\d+) 0 R", font_dict.group(1)):
                oid = int(oid)
                names[name] = oid
                if oid not in fonts:
                    fbody = objs[oid]
                    tu = ref(fbody, b"ToUnicode")
                    cmap = parse_cmap(pdf_stream(objs[tu])) if tu else {}
                    ffile = None
                    desc = re.search(rb"/DescendantFonts \[(\d+) 0 R\]", fbody)
                    if desc:
                        fd = ref(objs[int(desc.group(1))], b"FontDescriptor")
                        ff = ref(objs[fd], b"FontFile2") if fd else None
                        ffile = pdf_stream(objs[ff]) if ff else None
                    fonts[oid] = (cmap, ffile, set())
        content = pdf_stream(objs[ref(page, b"Contents")])
        lines, cur_y, cur, font = [], None, [], None
        for m in re.finditer(rb"/(\w+) [\d.]+ Tf|([-\d.]+) ([-\d.]+) Tm|<([0-9A-Fa-f]*)> Tj", content):
            if m.group(1):
                font = names.get(m.group(1))
            elif m.group(2):
                y = round(float(m.group(3)))
                if cur_y is not None and abs(y - cur_y) > 50:
                    lines.append("".join(cur))
                    cur = []
                cur_y = y
            else:
                hexs = m.group(4).decode()
                cmap, _, used = fonts.get(font, ({}, None, set()))
                for k in range(0, len(hexs), 4):
                    gid = int(hexs[k:k + 4], 16)
                    ch = cmap.get(gid, "�")
                    used.add((gid, ch))
                    cur.append(ch)
        if cur:
            lines.append("".join(cur))
        pages.append(lines)
    return objs, pages, fonts


def read_items(text):
    """Paragraphs and table cells from `read` text (lines in brackets describe the document, not its text)."""
    items = []
    for line in re.split(r"\r?\n", text):
        s = line.strip()
        if not s or (s.startswith("[") and s.endswith("]")):
            continue
        if s.startswith("|") and s.endswith("|"):
            items.extend(c.strip() for c in s.strip("|").split("|") if c.strip() and c.strip() != "(empty)")
        else:
            items.append(s)
    return items


# ------------------------------------------------------------------ main

def main():
    if len(sys.argv) < 3:
        print(__doc__)
        return 2
    binary, work = sys.argv[1], sys.argv[2].replace("\\", "/").rstrip("/")
    update = "--update-golden" in sys.argv
    os.makedirs(os.path.join(ROOT, work), exist_ok=True)

    rc, lay, _ = run(binary, ["layout", FIXTURE])
    pages = lay.get("pages", 0)
    check("layout of the render fixture", rc == 0 and pages >= 3, "rc=%d pages=%s" % (rc, pages))
    paper = (lay.get("sections") or [{}])[0]

    # PNG, every page
    rc, out, err = run(binary, ["export", FIXTURE, "--out", work + "/r.png", "--dpi", str(GOLDEN_DPI)])
    digits = len(str(pages))
    names = ["r-%s.png" % str(n).zfill(digits) for n in range(1, pages + 1)]
    files_ok = rc == 0 and out.get("pages") == pages and [os.path.basename(f.replace("\\", "/")) for f in out.get("files", [])] == names \
        and all(os.path.isfile(os.path.join(ROOT, work, n)) for n in names)
    check("PNG: one file per page named r-1.png ... (%d pages = layout)" % pages, files_ok, "rc=%d %s %s" % (rc, out, err.strip()))
    check("PNG: bundled fonts reported as substitutes", "W_FONT_SUBSTITUTED" in err + json.dumps(out, ensure_ascii=False), err.strip())

    want_w = round(paper.get("paperWidthMm", 210) / 25.4 * GOLDEN_DPI)
    want_h = round(paper.get("paperHeightMm", 297) / 25.4 * GOLDEN_DPI)
    sizes = []
    for n in names:
        try:
            w, h, _ = read_png(os.path.join(ROOT, work, n))
            sizes.append((w, h))
        except Exception as e:  # noqa: BLE001 (report any decode error)
            sizes.append(str(e))
    check("PNG: valid files sized to the paper at %d dpi (%dx%d)" % (GOLDEN_DPI, want_w, want_h),
          files_ok and all(abs(s[0] - want_w) <= 1 and abs(s[1] - want_h) <= 1 for s in sizes if isinstance(s, tuple))
          and all(isinstance(s, tuple) for s in sizes), str(sizes))

    if update:
        os.makedirs(os.path.join(ROOT, GOLDEN_DIR), exist_ok=True)
        for k, n in enumerate(names, 1):
            with open(os.path.join(ROOT, work, n), "rb") as src, open(os.path.join(ROOT, GOLDEN_DIR, "page-%d.png" % k), "wb") as dst:
                dst.write(src.read())
        print("updated %d reference pictures in %s" % (len(names), GOLDEN_DIR))

    golden = [os.path.join(ROOT, GOLDEN_DIR, "page-%d.png" % k) for k in range(1, pages + 1)]
    if files_ok and all(os.path.isfile(g) for g in golden):
        worst, notes = 0.0, []
        for k, n in enumerate(names):
            diff, note = compare_pictures(os.path.join(ROOT, work, n), golden[k])
            worst = max(worst, diff)
            notes.append("page %d: %.4f (%s)" % (k + 1, diff, note))
        check("PNG: every page matches its reference picture (worst %.4f, limit %.2f)" % (worst, GOLDEN_TOLERANCE),
              worst <= GOLDEN_TOLERANCE, "; ".join(notes))
        wrong, note = compare_pictures(os.path.join(ROOT, work, names[0]), golden[1])
        check("PNG: the comparison rejects a wrong page (page 1 vs reference 2: %.3f)" % wrong, wrong > 0.2, note)
        _, _, ref_rows = read_png(golden[0])
        white = bytes([255]) * len(ref_rows[0])
        moved, note = compare_rows([white] * 3 + ref_rows[:-3], ref_rows)
        check("PNG: the comparison rejects text moved down 3 pixels (%.3f)" % moved, moved > 5 * GOLDEN_TOLERANCE, note)
        # blank out one word in the middle of the title line (about 13 % down the page, centered)
        h, w = len(ref_rows), len(ref_rows[0])
        x0, x1 = w * 45 // 100, w * 55 // 100
        gone = [row[:x0] + white[x0:x1] + row[x1:] if h * 11 // 100 <= y < h * 15 // 100 else row
                for y, row in enumerate(ref_rows)]
        erased, note = compare_rows(gone, ref_rows)
        check("PNG: the comparison rejects a missing word (%.3f)" % erased, erased > GOLDEN_TOLERANCE, note)
    else:
        check("PNG: reference pictures present in " + GOLDEN_DIR, False, "missing; run with --update-golden and look at them")

    # PNG, one page under the exact name
    rc, out, _ = run(binary, ["export", FIXTURE, "--out", work + "/one.png", "--page", "2", "--dpi", "36"])
    one = os.path.join(ROOT, work, "one.png")
    ok = rc == 0 and out.get("writtenPages") == [2] and len(out.get("files", [])) == 1 and os.path.isfile(one)
    if ok:
        w, h, _ = read_png(one)
        ok = abs(w - round(paper.get("paperWidthMm", 210) / 25.4 * 36)) <= 1
    check("PNG: --page 2 writes one file under the given name", ok, str(out))

    # PDF, every page
    rc, out, err = run(binary, ["export", FIXTURE, "--out", work + "/r.pdf"])
    pdf_path = os.path.join(ROOT, work, "r.pdf")
    data = open(pdf_path, "rb").read() if os.path.isfile(pdf_path) else b""
    check("PDF: written with %%PDF- header and %%EOF trailer", rc == 0 and data.startswith(b"%PDF-1.") and data.rstrip().endswith(b"%%EOF"), "rc=%d %s" % (rc, err.strip()))
    if not data:
        return finish()
    objs = pdf_objects(data)
    ok, note = pdf_xref_ok(data, objs)
    check("PDF: cross-reference table points at every object (%s)" % note, ok, note)
    objs, pdf_text, fonts = pdf_pages(data)
    check("PDF: %d pages = layout" % len(pdf_text), len(pdf_text) == pages, "pdf %d, layout %d" % (len(pdf_text), pages))
    check("PDF: small file with subset fonts (%d bytes < 600000)" % len(data), len(data) < 600000, str(len(data)))

    bad = []
    for oid, (cmap, ffile, used) in fonts.items():
        if ffile is None:
            bad.append("font %d has no embedded TrueType file" % oid)
            continue
        problem = check_truetype(ffile, used)
        if problem:
            bad.append("font %d: %s" % (oid, problem))
        if any(ch == "�" for _, ch in used):
            bad.append("font %d: glyphs without a ToUnicode entry" % oid)
    check("PDF: %d embedded fonts are valid TrueType and keep every drawn glyph" % len(fonts), fonts and not bad, "; ".join(bad))

    # text read back from the PDF
    rc, rd, _ = run(binary, ["read", FIXTURE])
    paras = read_items(rd.get("text", ""))
    # header, footer and page number lines sit between the halves of a paragraph that crosses a page
    margin = re.compile(r"시험 머리말|시험 꼬리말|-?\s*\d+\s*-?")
    flat = "".join("".join(ln for ln in lines if not margin.fullmatch(ln.strip())) for lines in pdf_text)
    squash = re.sub(r"\s+", "", flat)
    missing = [p for p in paras if re.sub(r"\s+", "", p) not in squash]
    check("PDF: text of all %d paragraphs and cells can be read back" % len(paras), rc == 0 and paras and not missing, "missing: %s" % missing[:3])
    all_lines = [ln.strip() for lines in pdf_text for ln in lines]
    exact = ["hwp-ai PDF and PNG check 2026", "렌더링 시험 문서", "마지막 문단"]
    lost = [s for s in exact if s not in all_lines]
    check("PDF: single-line paragraphs read back with their spaces", not lost, "not found as lines: %s; first lines: %s" % (lost, all_lines[:6]))
    per_page = []
    for n, lines in enumerate(pdf_text, 1):
        text = [ln.strip() for ln in lines]
        if "시험 머리말" not in text or "시험 꼬리말" not in text or not any(re.fullmatch(r"-?\s*%d\s*-?" % n, t) for t in text):
            per_page.append(n)
    check("PDF: header, footer and page number on every page", not per_page, "pages without them: %s" % per_page)

    # PDF, one page
    rc, out, _ = run(binary, ["export", FIXTURE, "--out", work + "/p3.pdf", "--page", "3"])
    p3 = os.path.join(ROOT, work, "p3.pdf")
    ok = rc == 0 and out.get("writtenPages") == [3] and os.path.isfile(p3)
    if ok:
        _, one_page, _ = pdf_pages(open(p3, "rb").read())
        ok = len(one_page) == 1 and any(re.fullmatch(r"-?\s*3\s*-?", t.strip()) for t in one_page[0])
    check("PDF: --page 3 writes only page 3", ok, str(out))

    # .hwp input
    rc, out, err = run(binary, ["export", HWP_FIXTURE, "--out", work + "/hwp.pdf"], bundled=True)
    hwp_pdf = os.path.join(ROOT, work, "hwp.pdf")
    warn = err + json.dumps(out, ensure_ascii=False)
    text_ok, lost = False, []
    if rc == 0 and os.path.isfile(hwp_pdf):
        _, hp, _ = pdf_pages(open(hwp_pdf, "rb").read())
        rc2, rd2, _ = run(binary, ["read", HWP_FIXTURE])
        items = read_items(rd2.get("text", ""))
        drawn = re.sub(r"\s+", "", "".join("".join(lines) for lines in hp))
        lost = [p for p in items if re.sub(r"\s+", "", p) not in drawn]
        text_ok = bool(items) and not lost
    check(".hwp input: drawn from a converted copy with W_RENDER_CONVERTED, text readable", rc == 0 and "W_RENDER_CONVERTED" in warn and text_ok,
          "rc=%d missing text %s; %s" % (rc, lost[:3], warn.strip()[:200]))

    check_shapes(binary, work, update)
    check_stored_page_breaks(binary, work)
    return finish()


def check_shapes(binary, work, update):
    """Shapes (rectangle, rounded rectangle with gradient, ellipse, arrow line, polygon, pie, Bezier curve, group)
    and footnotes (two on page 1, a two-line one on page 2, body text kept above them)."""
    rc, lay, _ = run(binary, ["layout", SHAPES_FIXTURE])
    pages = lay.get("pages", 0)
    starts = [p.get("preview", "") for p in lay.get("pageStarts", [])]
    rc, out, err = run(binary, ["export", SHAPES_FIXTURE, "--out", work + "/s.png", "--dpi", str(GOLDEN_DPI)])
    warn = err + json.dumps(out, ensure_ascii=False)
    names = ["s-%d.png" % n for n in range(1, pages + 1)]
    ok = rc == 0 and pages == 2 and out.get("pages") == pages and "W_RENDER_OBJECT_SKIPPED" not in warn and "W_RENDER_NOTES_SKIPPED" not in warn
    check("shapes and footnotes: drawn with no skipped objects or notes, %d pages = layout" % pages, ok, "rc=%d pages=%s %s" % (rc, pages, warn.strip()[:300]))
    if not ok:
        return
    if update:
        for k, n in enumerate(names, 1):
            with open(os.path.join(ROOT, work, n), "rb") as src, open(os.path.join(ROOT, GOLDEN_DIR, "shapes-page-%d.png" % k), "wb") as dst:
                dst.write(src.read())
        print("updated %d shape reference pictures in %s" % (len(names), GOLDEN_DIR))
    golden = [os.path.join(ROOT, GOLDEN_DIR, "shapes-page-%d.png" % k) for k in range(1, pages + 1)]
    if all(os.path.isfile(g) for g in golden):
        worst, notes = 0.0, []
        for k, n in enumerate(names):
            diff, note = compare_pictures(os.path.join(ROOT, work, n), golden[k])
            worst = max(worst, diff)
            notes.append("page %d: %.4f (%s)" % (k + 1, diff, note))
        check("shapes and footnotes: pages match their reference pictures (worst %.4f)" % worst, worst <= GOLDEN_TOLERANCE, "; ".join(notes))
    else:
        check("shapes and footnotes: reference pictures present", False, "missing; run with --update-golden and look at them")

    rc, out, _ = run(binary, ["export", SHAPES_FIXTURE, "--out", work + "/s.pdf"])
    path = os.path.join(ROOT, work, "s.pdf")
    if rc != 0 or not os.path.isfile(path):
        check("shapes and footnotes: PDF written", False, str(out))
        return
    data = open(path, "rb").read()
    objs, text, _ = pdf_pages(data)
    lines = [[ln.strip() for ln in page] for page in text]
    want = {1: ["1) 첫째 각주입니다. 각주는 쪽 아래에 그려집니다.", "2) 둘째 각주입니다."], 2: ["3) 셋째 각주는 둘째 쪽 아래에 있어야 합니다."]}
    missing = []
    for pg, items in want.items():
        for s in items:
            if pg > len(lines) or not any(ln.startswith(s) for ln in lines[pg - 1]):
                missing.append("page %d: %s" % (pg, s))
    check("shapes and footnotes: each footnote read back from the PDF at the bottom of its page", not missing, "; ".join(missing))
    # where page 2 begins must be the same for the drawing and the layout command
    body2 = next((ln for ln in lines[1] if ln), "") if len(lines) > 1 else ""
    same = len(starts) == 2 and body2.startswith(starts[1].strip()[:12])
    check("shapes and footnotes: page 2 starts at the same paragraph as in `layout` (%s)" % starts[1:2], same, "drawn: %r" % body2[:30])
    content = b"".join(pdf_stream(objs[ref(objs[pid], b"Contents")]) for pid in sorted(objs) if re.search(rb"/Type /Page\b", objs[pid]))
    curves = len(re.findall(rb" c\n", content))
    fills = len(re.findall(rb"\nf\n|\nf\*\n|\nB\n", content))
    check("shapes and footnotes: PDF holds vector shapes (%d curve segments, %d fills)" % (curves, fills), curves >= 8 and fills >= 6, "curves=%d fills=%d" % (curves, fills))


def lineseg(vpos, size, spacing=600):
    return ('<hp:linesegarray><hp:lineseg textpos="0" vertpos="%d" vertsize="%d" textheight="%d" baseline="%d" spacing="%d" '
            'horzpos="0" horzsize="42520" flags="393216"/></hp:linesegarray>' % (vpos, size, min(size, 1000), min(size, 850), spacing))


def check_stored_page_breaks(binary, work):
    """Stored layout, consecutive paragraphs stored at vertpos 0: a paragraph that follows a page-tall inline table and is
    stored at the same vertpos 0 as that table paragraph starts a new page (it used to be drawn over the table, and `layout`
    did not count that page). Builds a synthetic four-page document: page 1 a heading, page 2 a table paragraph stored at
    vertpos 0 with a line taller than the body (the table itself fits), page 3 a paragraph stored at vertpos 0 and a second
    table, page 4 a paragraph stored at vertpos 0 again. `layout` and the PDF must agree on four pages and show each paragraph
    on its own page."""
    import zipfile
    base = work + "/stored-base.hwpx"
    big = work + "/stored-big.hwpx"
    out_rel = work + "/stored-breaks.hwpx"
    rows = "\\n".join("R%d|x" % n for n in range(1, 11))   # the command reads a backslash and n as a row break
    rc1, _, _ = run(binary, ["create", base, "--text", "Heading", "--table", "C1|C2\\nD1|D2"])
    rc2, _, _ = run(binary, ["create", big, "--text", "Heading", "--table", rows])
    if rc1 != 0 or rc2 != 0:
        check("stored page breaks: synthetic document created", False, "create rc=%d/%d" % (rc1, rc2))
        return

    def section(path):
        return zipfile.ZipFile(os.path.join(ROOT, path)).read("Contents/section0.xml").decode("utf-8")

    def split(sec):
        end_first = sec.index("</hp:p>") + len("</hp:p>")
        start_tbl = sec.index('<hp:p id="1000002"')
        end_tbl = sec.rindex("</hp:p>") + len("</hp:p>")
        return sec[:end_first], sec[start_tbl:end_tbl], sec[end_tbl:]

    head, _, tail = split(section(base))
    small_head, small_tbl, _ = split(section(base))
    _, big_tbl, _ = split(section(big))
    head = head.replace("</hp:run></hp:p>", "</hp:run>" + lineseg(0, 1000) + "</hp:p>", 1)

    def table_para(xml, pid, vpos, size, page_break="0"):
        xml = xml.replace('<hp:p id="1000002"', '<hp:p id="%d"' % pid, 1)
        xml = xml.replace('pageBreak="0"', 'pageBreak="%s"' % page_break, 1)
        return xml[:-len("</hp:p>")] + lineseg(vpos, size) + "</hp:p>"

    def text_para(pid, text, vpos):
        return ('<hp:p id="%d" paraPrIDRef="0" styleIDRef="0" pageBreak="0" columnBreak="0" merged="0"><hp:run charPrIDRef="0">'
                '<hp:t>%s</hp:t></hp:run>%s</hp:p>' % (pid, text, lineseg(vpos, 1300)))

    big_tbl = re.sub(r'height="1100"', 'height="5500"', big_tbl)
    big_tbl = re.sub(r'(<hp:sz width="\d+" widthRelTo="ABSOLUTE" height=")\d+', r"\g<1>55000", big_tbl, count=1)
    body = (head
            + table_para(big_tbl, 2000001, 0, 70000, page_break="1")    # page 2: line taller than the body, table 55000 high
            + text_para(2000002, "[Attach 2] after the table", 0)       # page 3, stored at vertpos 0 like the table paragraph
            + table_para(small_tbl, 2000003, 2212, 2766)
            + text_para(2000004, "[Attach 3] third page", 0)            # page 4
            + tail)
    src = zipfile.ZipFile(os.path.join(ROOT, base))
    with zipfile.ZipFile(os.path.join(ROOT, out_rel), "w") as dst:
        for info in src.infolist():
            data = body.encode("utf-8") if info.filename == "Contents/section0.xml" else src.read(info.filename)
            dst.writestr(info, data, compress_type=info.compress_type)
    rc, lay, _ = run(binary, ["layout", out_rel])
    starts = [(q.get("page"), q.get("paragraph")) for q in lay.get("pageStarts", [])]
    check("stored page breaks: `layout` counts four pages, starting at paragraphs 0, 1, 2 and 4", rc == 0 and lay.get("pages") == 4
          and starts == [(1, 0), (2, 1), (3, 2), (4, 4)], "rc=%d pages=%s starts=%s" % (rc, lay.get("pages"), starts))
    rc, out, _ = run(binary, ["export", out_rel, "--out", work + "/stored-breaks.pdf"])
    path = os.path.join(ROOT, work, "stored-breaks.pdf")
    if rc != 0 or not os.path.isfile(path):
        check("stored page breaks: PDF written", False, str(out))
        return
    _, text, _ = pdf_pages(open(path, "rb").read())
    flat = ["".join(page).replace(" ", "") for page in text]
    check("stored page breaks: PDF has the same four pages as `layout`", len(flat) == lay.get("pages") == 4, "pdf %d, layout %s" % (len(flat), lay.get("pages")))
    if len(flat) != 4:
        return
    check("stored page breaks: each paragraph is on its own page, nothing drawn over the table",
          "Heading" in flat[0] and "Attach2" not in flat[0] and "Attach3" not in flat[0]
          and "R1" in flat[1] and "R10" in flat[1] and "Attach2" not in flat[1] and "Attach3" not in flat[1] and "Heading" not in flat[1]
          and "Attach2" in flat[2] and "D1" in flat[2] and "R1" not in flat[2] and "Attach3" not in flat[2]
          and "Attach3" in flat[3] and "Attach2" not in flat[3],
          " | ".join(f[:60] for f in flat))


def finish():
    failed = [n for n, ok in results if not ok]
    print("render_check: %d passed, %d failed" % (len(results) - len(failed), len(failed)))
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
