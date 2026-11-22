#!/usr/bin/env python3
"""Compare `hwp-ai layout` page counts with PDFs printed by the word processor.

Usage:
  python tests/layout_check.py --bin "<hwp-ai binary or command line>" --pairs <list.txt> [--path-prefix PREFIX]

<list.txt> has one .hwpx path per line. The PDF with the same base name next to it is the reference.
Only PDFs whose producer string contains "Hancom" are used. Documents stay where they are;
only counts are printed, so private documents can be checked without copying them anywhere.
Requires pypdf.
"""
import argparse
import json
import os
import shlex
import subprocess
import sys

import pypdf


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--bin", required=True)
    ap.add_argument("--pairs", required=True)
    ap.add_argument("--path-prefix", default="")
    ap.add_argument("--verbose", action="store_true")
    a = ap.parse_args()
    stats = {"stored": [0, 0], "mixed": [0, 0], "computed": [0, 0]}
    rows = []
    for line in open(a.pairs, encoding="utf-8"):
        doc = line.strip()
        if not doc.lower().endswith(".hwpx"):
            continue
        path = os.path.join(a.path_prefix, doc) if a.path_prefix else doc
        pdf = os.path.splitext(path)[0] + ".pdf"
        if not os.path.exists(pdf):
            continue
        try:
            r = pypdf.PdfReader(pdf)
            producer = str((r.metadata or {}).get("/Producer", ""))
            want = len(r.pages)
        except Exception:
            continue
        if "Hancom" not in producer:
            continue
        p = subprocess.run(shlex.split(a.bin) + ["layout", path, "--json"], capture_output=True, text=True, encoding="utf-8")
        try:
            out = json.loads(p.stdout)
        except Exception:
            rows.append(("ERR", want, None, doc))
            continue
        if not out.get("ok"):
            rows.append(("ERR", want, out.get("error", {}).get("code"), doc))
            continue
        got = out["pages"]
        mode = out["mode"]
        stats[mode][1] += 1
        stats[mode][0] += int(got == want)
        rows.append(("OK" if got == want else "XX", want, got, doc, mode))
    for r in rows:
        if a.verbose or r[0] != "OK":
            print("\t".join(str(x) for x in r))
    tot = sum(v[1] for v in stats.values())
    ok = sum(v[0] for v in stats.values())
    errors = sum(1 for r in rows if r[0] == "ERR")
    print("page count matches: %d/%d  (%s); errors: %d" % (ok, tot, ", ".join("%s %d/%d" % (k, v[0], v[1]) for k, v in stats.items()), errors))
    return 1 if errors else 0


if __name__ == "__main__":
    sys.exit(main())
