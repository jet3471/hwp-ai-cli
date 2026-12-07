#!/usr/bin/env python3
# Corpus preservation check: apply each edit command to a copy of each real-world document in
# tests/corpus/ and compare the element counts in Contents/section*.xml before and after.
# An element the engine does not model (text boxes, shapes, pictures, ...) must never disappear.
# Usage: corpus_check.py <hwp-ai binary> <corpus dir> <out dir>
# A Windows binary (*.exe) is run through WSL interop with file paths converted by wslpath.
import json, os, re, shutil, subprocess, sys, zipfile
from collections import Counter

BIN, CORPUS, OUT = sys.argv[1], sys.argv[2], sys.argv[3]
os.makedirs(OUT, exist_ok=True)
UNMODELED = {"hp:rect", "hp:drawText", "hp:pic", "hc:img", "hp:equation", "hp:line", "hp:ellipse", "hp:arc",
             "hp:polygon", "hp:curve", "hp:connectLine", "hp:container", "hp:ole", "hp:chart", "hp:video",
             "hp:dutmal", "hp:compose", "hp:bookmark", "hp:textart"}
PREFIX = {"paragraph": "hp", "section": "hs", "head": "hh", "core": "hc"}
TAG = re.compile(r"<([A-Za-z][\w.-]*):([\w.-]+)[\s/>]")

def counts(path):
    c = Counter()
    with zipfile.ZipFile(path) as z:
        for n in z.namelist():
            if re.match(r"Contents/section\d+\.xml$", n):
                for p, l in TAG.findall(z.read(n).decode("utf-8")):
                    t = p + ":" + l
                    if t not in ("hp:linesegarray", "hp:lineseg"):
                        c[t] += 1
    return c

IS_WIN_INTEROP = BIN.lower().endswith(".exe") and os.name != "nt"

def P(path):
    if not IS_WIN_INTEROP:
        return path
    return subprocess.run(["wslpath", "-w", os.path.abspath(path)], capture_output=True, text=True).stdout.strip()

def run(args):
    r = subprocess.run([BIN] + args + ["--json"], capture_output=True, text=True, encoding="utf-8", stdin=subprocess.DEVNULL)
    try:
        j = json.loads(r.stdout.strip().splitlines()[-1])
    except Exception:
        j = {"raw": r.stdout[-300:] + r.stderr[-300:]}
    return r.returncode, j

# Commands that save the file in place. {M} is a word in the body text, {T}/{R} pick a mergeable row.
COMMANDS = [
    ("insert-text", ["--text", "CORPUS inserted line"]),
    ("insert-text --after", ["--text", "CORPUS after anchor", "--after", "{M}"]),
    ("replace", ["--old", "{M}", "--new", "{M}X"]),
    ("set-table", ["--rows", "A|B\\n1|2", "--new"]),
    ("page-setup", ["--preset", "narrow"]),
    ("columns", ["--count", "2"]),
    ("header-footer", ["--header", "CORPUS header", "--page-number", "bottom-center"]),
    ("page-border", ["--type", "SOLID"]),
    ("format", ["--match", "{M}", "--bold", "--color", "#C00000"]),
    ("footnote", ["--text", "CORPUS note"]),
    ("style-table", ["--preset", "official"]),
    ("table-layout", ["--table", "0", "--align", "center"]),
    ("cell", ["--table", "0", "--row", "0", "--col", "0", "--bg", "#EEEEEE"]),
    ("merge-cells", ["--table", "{T}", "--r1", "{R}", "--c1", "0", "--r2", "{R}", "--c2", "1"]),
    ("split-cell", ["--table", "0", "--row", "0", "--col", "0", "--cols", "2"]),
    ("field", ["--match", "{M}", "--name", "f1", "--direction", "입력하세요"]),
    ("export .hwpx", None),
]

# Per-document settings live next to the documents in <corpus dir>/corpus.json, so that the file
# names of private documents never appear in this script:
#   {"<file>.hwpx": {"match": "<word in the body>", "merge": ["<table>", "<row>"],
#                    "expectError": {"<command name>": "E_..."}}}
# "merge" picks a table row whose first two cells are separate (picked from `read`).
# "expectError" lists commands that must fail, e.g. "format" on a document whose text is all in tables.
_cfg_path = os.path.join(CORPUS, "corpus.json")
CFG = json.load(open(_cfg_path, encoding="utf-8")) if os.path.exists(_cfg_path) else {}
MATCH = {d: c.get("match", "") for d, c in CFG.items()}
EXPECT_ERROR = {(d, cmd): code for d, c in CFG.items() for cmd, code in c.get("expectError", {}).items()}
MERGE = {d: tuple(c.get("merge", ["0", "0"])) for d, c in CFG.items()}

report = []
fail = 0
for doc in sorted(f for f in os.listdir(CORPUS) if f.endswith(".hwpx")):
    src = os.path.join(CORPUS, doc)
    base = counts(src)
    stem = os.path.splitext(doc)[0]
    m = MATCH.get(doc, "")
    t, r = MERGE.get(doc, ("0", "0"))
    for name, args in COMMANDS:
        out = os.path.join(OUT, stem + "__" + re.sub(r"[^a-z.-]+", "_", name) + ".hwpx")
        if name == "export .hwpx":
            if os.path.exists(out): os.remove(out)
            code, j = run(["export", P(src), "--out", P(out)])
        else:
            shutil.copyfile(src, out)
            a = [x.replace("{M}", m).replace("{T}", t).replace("{R}", r) for x in args]
            a = [x.replace("\\n", "\n") for x in a]
            code, j = run([name.split()[0], P(out)] + a)
        expected_err = EXPECT_ERROR.get((doc, name))
        if expected_err:
            got = (j.get("error") or {}).get("code") if isinstance(j, dict) else None
            ok = got == expected_err
            if not ok: fail += 1
            report.append((doc, name, "PASS" if ok else "FAIL", code, "expected " + expected_err + ", got " + str(got)))
            continue
        if code != 0:
            report.append((doc, name, "ERROR", code, json.dumps(j, ensure_ascii=False)[:200]))
            fail += 1
            continue
        after = counts(out)
        lost = {k: (base[k], after.get(k, 0)) for k in base if after.get(k, 0) < base[k]}
        lost_unmodeled = {k: v for k, v in lost.items() if k in UNMODELED}
        status = "FAIL" if lost_unmodeled else ("CHANGED" if lost else "PASS")
        if lost_unmodeled: fail += 1
        report.append((doc, name, status, code, json.dumps(lost, ensure_ascii=False)))

# fill: create a field first, then fill it into a new file.
for doc in sorted(f for f in os.listdir(CORPUS) if f.endswith(".hwpx")):
    src = os.path.join(CORPUS, doc); stem = os.path.splitext(doc)[0]
    tmp = os.path.join(OUT, stem + "__field-for-fill.hwpx"); out = os.path.join(OUT, stem + "__fill.hwpx")
    shutil.copyfile(src, tmp)
    c1, j1 = run(["field", P(tmp), "--match", MATCH[doc], "--name", "f1", "--direction", "입력하세요"])
    c2, j2 = run(["fill", P(tmp), "--set", "f1=CORPUS value", "--out", P(out)])
    if c1 or c2:
        report.append((doc, "fill", "ERROR", c2 or c1, json.dumps(j2 if c2 else j1, ensure_ascii=False)[:200])); fail += 1
    else:
        base = counts(src); after = counts(out)
        lost = {k: (base[k], after.get(k, 0)) for k in base if after.get(k, 0) < base[k]}
        bad = {k: v for k, v in lost.items() if k in UNMODELED}
        if bad: fail += 1
        report.append((doc, "fill", "FAIL" if bad else ("CHANGED" if lost else "PASS"), 0, json.dumps(lost, ensure_ascii=False)))
    os.remove(tmp)

# Export to .hwp must refuse with E_CONTENT_LOSS when unmodeled content exists; --force must save.
for doc in sorted(f for f in os.listdir(CORPUS) if f.endswith(".hwpx")):
    src = os.path.join(CORPUS, doc); stem = os.path.splitext(doc)[0]
    out = os.path.join(OUT, stem + "__export.hwp")
    if os.path.exists(out): os.remove(out)
    code, j = run(["export", P(src), "--out", P(out)])
    err = (j.get("error") or {}).get("code") if isinstance(j, dict) else None
    has_unmodeled = any(counts(src).get(k, 0) for k in UNMODELED)
    expect = "E_CONTENT_LOSS" if has_unmodeled else None
    ok = (err == expect) and (os.path.exists(out) == (expect is None))
    if not ok: fail += 1
    report.append((doc, "export .hwp", "PASS" if ok else "FAIL", code, (err or "") + " " + json.dumps(j, ensure_ascii=False)[:160]))
    code, j = run(["export", P(src), "--out", P(out), "--force"])
    ok = code == 0 and os.path.exists(out)
    if not ok: fail += 1
    report.append((doc, "export .hwp --force", "PASS" if ok else "FAIL", code, ""))
    if os.path.exists(out): os.remove(out)

for row in report:
    print("\t".join(str(x) for x in row))
print("FAILURES", fail)
sys.exit(1 if fail else 0)
