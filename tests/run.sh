#!/usr/bin/env bash
# Automated test suite for hwp-ai (Linux linux-x64 and Windows win-x64 binaries).
# Usage:
#   bash tests/run.sh
#   HWP_AI_WIN_BIN=/mnt/c/path/to/hwp-ai.exe bash tests/run.sh
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT_DIR"

LINUX_BIN_SRC=""
if [ -x "$ROOT_DIR/bin/hwp-ai" ]; then
  LINUX_BIN_SRC="$ROOT_DIR/bin/hwp-ai"
elif [ -x "$ROOT_DIR/src/HwpAi.Cli/bin/Release/net8.0/linux-x64/publish/hwp-ai" ]; then
  LINUX_BIN_SRC="$ROOT_DIR/src/HwpAi.Cli/bin/Release/net8.0/linux-x64/publish/hwp-ai"
elif [ -x "$ROOT_DIR/bin/Release/net8.0/linux-x64/publish/hwp-ai" ]; then
  LINUX_BIN_SRC="$ROOT_DIR/bin/Release/net8.0/linux-x64/publish/hwp-ai"
else
  echo "error: Linux binary (bin/hwp-ai) not found." >&2
  exit 1
fi

WIN_X64_BIN=""
if [ -f "$ROOT_DIR/bin/hwp-ai.exe" ]; then
  WIN_X64_BIN="$ROOT_DIR/bin/hwp-ai.exe"
elif [ -f "$ROOT_DIR/src/HwpAi.Cli/bin/Release/net8.0/win-x64/publish/hwp-ai.exe" ]; then
  WIN_X64_BIN="$ROOT_DIR/src/HwpAi.Cli/bin/Release/net8.0/win-x64/publish/hwp-ai.exe"
elif [ -f "$ROOT_DIR/bin/Release/net8.0/win-x64/publish/hwp-ai.exe" ]; then
  WIN_X64_BIN="$ROOT_DIR/bin/Release/net8.0/win-x64/publish/hwp-ai.exe"
fi

HAVE_WIN_X64=0
if [ -n "$WIN_X64_BIN" ] && command -v wslpath >/dev/null 2>&1; then
  HAVE_WIN_X64=1
else
  echo "note: win-x64 binary (bin/hwp-ai.exe) or wslpath not available; running Linux-only checks."
fi

LEGACY_WIN_BIN="${HWP_AI_WIN_BIN:-}"
HAVE_LEGACY_WIN=0
if [ -n "$LEGACY_WIN_BIN" ] && [ -f "$LEGACY_WIN_BIN" ] && command -v wslpath >/dev/null 2>&1; then
  HAVE_LEGACY_WIN=1
else
  echo "note: legacy Windows binary not set or not found (HWP_AI_WIN_BIN=${LEGACY_WIN_BIN}); skipping legacy comparison."
fi

FIX_DIR="tests/fixtures"
OUT_DIR="tests/tmp"
WORK_REL="tests/tmp/run-$$"
WORK_DIR="$ROOT_DIR/$WORK_REL"
TMP_LINUX_DIR="/tmp/hwp-ai-test-$$"
mkdir -p "$WORK_DIR" "$OUT_DIR" "$TMP_LINUX_DIR"
trap 'rm -rf "$WORK_DIR" "$TMP_LINUX_DIR"' EXIT

L="$TMP_LINUX_DIR/hwp-ai"
cp -f "$LINUX_BIN_SRC" "$L"
chmod +x "$L"

W="$WIN_X64_BIN"

PASS_LINUX=0
FAIL_LINUX=0
PASS_WIN=0
FAIL_WIN=0
PASS_PARITY=0
FAIL_PARITY=0

pass_target() {
  local target="$1"
  local msg="$2"
  echo "[PASS][$target] $msg"
  if [ "$target" = "linux-x64" ]; then
    PASS_LINUX=$((PASS_LINUX + 1))
  elif [ "$target" = "win-x64" ]; then
    PASS_WIN=$((PASS_WIN + 1))
  else
    PASS_PARITY=$((PASS_PARITY + 1))
  fi
}

fail_target() {
  local target="$1"
  local msg="$2"
  echo "[FAIL][$target] $msg" >&2
  if [ "$target" = "linux-x64" ]; then
    FAIL_LINUX=$((FAIL_LINUX + 1))
  elif [ "$target" = "win-x64" ]; then
    FAIL_WIN=$((FAIL_WIN + 1))
  else
    FAIL_PARITY=$((FAIL_PARITY + 1))
  fi
}

# Normalize OS-specific absolute paths and CR characters in JSON or text output for cross-OS comparison.
normalize_output() {
  python3 -c '
import os, sys, re
work_rel = sys.argv[1]
root_dir = sys.argv[2]
root_name = re.escape(os.path.basename(root_dir.rstrip("/\\")))
text = sys.stdin.read().replace("\r\n", "\n").replace("\r", "\n")
text = re.sub(r"[A-Za-z]:(?:\\\\|\\)[^\"\n]*?" + root_name + r"(?:\\\\|\\)", "<ROOT>/", text)
text = re.sub(r"/mnt/[a-z]/[^\"\n]*?" + root_name + r"/", "<ROOT>/", text)
text = text.replace(root_dir.rstrip("/") + "/", "<ROOT>/")
text = re.sub(r"/tmp/hwp-ai-test-[0-9]+/work/", "<ROOT>/" + work_rel + "/", text)
def fix_root_path(m):
    return m.group(0).replace("\\\\", "/").replace("\\", "/")
text = re.sub(r"<ROOT>/[^\"\s}]*", fix_root_path, text)
sys.stdout.write(text)
' "$WORK_REL" "$ROOT_DIR"
}

run_org_report_fast() {
  local bin="$1"
  local out_rel="$2"
  local out_log="$3"
  if [[ "$bin" == *.exe ]] && command -v python.exe >/dev/null 2>&1; then
    local win_repo win_exe win_out
    win_repo="$(wslpath -w "$ROOT_DIR")"
    win_exe="$(wslpath -w "$bin")"
    win_out="${win_repo}\\$(echo "$out_rel" | tr '/' '\\')"
    python.exe "${win_repo}\\examples\\org-report.py" "$win_exe" "$win_out" < /dev/null | normalize_output > "$out_log"
  else
    python3 examples/org-report.py "$bin" "$out_rel" < /dev/null | normalize_output > "$out_log"
  fi
}

# Launch long-running example scripts in the background early so they overlap with Sections 1-3.
mkdir -p "$TMP_LINUX_DIR/work/fix_linux-x64"
SUB_L_FAST="$TMP_LINUX_DIR/work/fix_linux-x64"
SUB_L="$WORK_REL/fix_linux-x64"
mkdir -p "$ROOT_DIR/$SUB_L"
(
  bash examples/basic-notice.sh "$L" "$SUB_L_FAST/notice.hwpx" < /dev/null > "$ROOT_DIR/$SUB_L/notice.out"
  bash examples/form-fill-demo.sh "$L" "$SUB_L_FAST/form.hwpx" < /dev/null > "$ROOT_DIR/$SUB_L/form.out"
  bash examples/activity-report.sh "$L" "$SUB_L_FAST/activity.hwpx" < /dev/null | normalize_output > "$ROOT_DIR/$SUB_L/activity.out"
  python3 examples/org-report.py "$L" "$SUB_L_FAST/org.hwpx" < /dev/null | normalize_output > "$ROOT_DIR/$SUB_L/org.out"
  cp -f "$SUB_L_FAST/"*.hwpx "$ROOT_DIR/$SUB_L/"
) &
PID_EX_L=$!

if [ "$HAVE_WIN_X64" -eq 1 ]; then
  SUB_W="$WORK_REL/fix_win-x64"
  mkdir -p "$ROOT_DIR/$SUB_W"
  (
    bash examples/basic-notice.sh "$W" "$SUB_W/notice.hwpx" < /dev/null > "$ROOT_DIR/$SUB_W/notice.out"
    bash examples/form-fill-demo.sh "$W" "$SUB_W/form.hwpx" < /dev/null > "$ROOT_DIR/$SUB_W/form.out"
    bash examples/activity-report.sh "$W" "$SUB_W/activity.hwpx" < /dev/null | normalize_output > "$ROOT_DIR/$SUB_W/activity.out"
  ) &
  PID_EX_W_SH=$!
  (
    run_org_report_fast "$W" "$SUB_W/org.hwpx" "$ROOT_DIR/$SUB_W/org.out"
  ) &
  PID_EX_W_ORG=$!
fi

if [ "$HAVE_LEGACY_WIN" -eq 1 ]; then
  LEGACY_SUB="$WORK_REL/legacy_win"
  mkdir -p "$ROOT_DIR/$LEGACY_SUB"
  (
    bash examples/activity-report.sh "$LEGACY_WIN_BIN" "$LEGACY_SUB/activity.hwpx" < /dev/null >/dev/null
    "$LEGACY_WIN_BIN" export "$FIX_DIR/sample.hwpx" --out "$LEGACY_SUB/rt.hwp" < /dev/null >/dev/null
    "$LEGACY_WIN_BIN" export "$LEGACY_SUB/rt.hwp" --out "$LEGACY_SUB/rt.hwpx" < /dev/null >/dev/null
  ) &
  PID_EX_LEG_SH=$!
  (
    run_org_report_fast "$LEGACY_WIN_BIN" "$LEGACY_SUB/org.hwpx" "$ROOT_DIR/$LEGACY_SUB/org.out"
  ) &
  PID_EX_LEG_ORG=$!
fi

# Compare two .hwpx archives entry-by-entry (ignoring CreatedDate/ModifiedDate timestamps and PrvText CRLF/LF).
compare_hwpx_files() {
  local label="$1"
  local path_a="$2"
  local path_b="$3"
  local target_tag="${4:-parity}"
  if python3 - "$label" "$path_a" "$path_b" <<'PYEOF'
import sys, re, zipfile

label, path_a, path_b = sys.argv[1], sys.argv[2], sys.argv[3]
with zipfile.ZipFile(path_a, "r") as za, zipfile.ZipFile(path_b, "r") as zb:
    na = za.namelist()
    nb = zb.namelist()
    if na != nb:
        print(f"Entry list mismatch for {label}: {na} vs {nb}", file=sys.stderr)
        sys.exit(1)
    for name in na:
        ba = za.read(name)
        bb = zb.read(name)
        if ba == bb:
            continue
        ta = ba.decode("utf-8", errors="replace")
        tb = bb.decode("utf-8", errors="replace")
        if name == "Contents/content.hpf":
            norm_a = re.sub(r'(<opf:meta name="(?:CreatedDate|ModifiedDate)" content="text">)[^<]+(</opf:meta>)', r'\1TIMESTAMP\2', ta)
            norm_b = re.sub(r'(<opf:meta name="(?:CreatedDate|ModifiedDate)" content="text">)[^<]+(</opf:meta>)', r'\1TIMESTAMP\2', tb)
            if norm_a == norm_b:
                continue
        elif name == "Preview/PrvText.txt":
            if ta.replace("\r\n", "\n") == tb.replace("\r\n", "\n"):
                continue
        print(f"Content mismatch in {label} entry {name}", file=sys.stderr)
        sys.exit(1)
PYEOF
  then
    pass_target "$target_tag" "$label HWPX XML entries match"
  else
    fail_target "$target_tag" "$label HWPX XML entries differ"
  fi
}

JSON_VERIFY_LOG="$TMP_LINUX_DIR/json_verify.jsonl"
: > "$JSON_VERIFY_LOG"

echo "============================================================"
echo "1. Drawing to PDF/PNG; unsupported commands (E_UNSUPPORTED, exit code 2)"
echo "============================================================"

check_unsupported_on() {
  local target="$1"
  local bin="$2"
  local label="$3"
  shift 3
  local out_txt="$TMP_LINUX_DIR/unsup_${target}.out"
  local err_txt="$TMP_LINUX_DIR/unsup_${target}.err"
  set +e
  "$bin" "$@" < /dev/null >"$out_txt" 2>"$err_txt"
  local rc_txt=$?
  "$bin" "$@" --json < /dev/null >"$out_txt.json" 2>"$err_txt.json"
  local rc_json=$?
  set -e
  local err_msg
  err_msg="$(tr -d '\r' < "$err_txt")"
  local json_msg
  json_msg="$(tr -d '\r' < "$out_txt.json")"
  echo "$json_msg" >> "$JSON_VERIFY_LOG"

  if [ "$rc_txt" -eq 2 ] && [[ "$err_msg" == "error: E_UNSUPPORTED:"* ]] \
     && [ "$rc_json" -eq 2 ] && [[ "$json_msg" == *'"ok":false'* && "$json_msg" == *'"code":"E_UNSUPPORTED"'* ]]; then
    pass_target "$target" "$label -> exit 2, E_UNSUPPORTED (text and --json)"
  else
    fail_target "$target" "$label -> expected exit 2 & E_UNSUPPORTED, got rc_txt=$rc_txt err='$err_msg' rc_json=$rc_json json='$json_msg'"
  fi
}

run_unsupported_suite() {
  local target="$1"
  local bin="$2"
  check_unsupported_on "$target" "$bin" "sign" sign "$WORK_REL/out.hwpx" --name "Signer"
  check_unsupported_on "$target" "$bin" "sign-stamp" sign-stamp "$WORK_REL/out.hwpx" --name "Signer"
  check_unsupported_on "$target" "$bin" "sign-request" sign-request "$WORK_REL/out.hwpx" --recipient "Signer"
  check_unsupported_on "$target" "$bin" "request-sign" request-sign "$WORK_REL/out.hwpx" --recipient "Signer"
  check_unsupported_on "$target" "$bin" "ask" ask "$WORK_REL/out.hwpx" --prompt "Summarize"
}

# Drawing to PDF and PNG: valid files, the same page count as `layout`, embedded fonts subset (small PDF),
# one PNG per page, and a page number past the end refused with E_INVALID_OPTION.
check_render_on() {
  local target="$1"
  local bin="$2"
  local pdf="$WORK_REL/render_${target}.pdf"
  local png="$WORK_REL/render_${target}.png"
  local out="$TMP_LINUX_DIR/render_${target}"
  set +e
  "$bin" export "$FIX_DIR/sample.hwpx" --out "$pdf" --json < /dev/null >"$out.pdf.json" 2>/dev/null
  local rc_pdf=$?
  "$bin" export "$FIX_DIR/sample.hwpx" --out "$png" --page 1 --dpi 72 --json < /dev/null >"$out.png.json" 2>/dev/null
  local rc_png=$?
  "$bin" export "$FIX_DIR/sample.hwpx" --out "$png" --page 99 --json < /dev/null >"$out.bad.json" 2>/dev/null
  local rc_bad=$?
  "$bin" layout "$FIX_DIR/sample.hwpx" --json < /dev/null >"$out.layout.json" 2>/dev/null
  set -e
  local pages_pdf pages_layout head_pdf head_png size_pdf
  pages_pdf="$(tr -d '\r' < "$out.pdf.json" | grep -o '"pages":[0-9]*' | head -1 | cut -d: -f2)"
  pages_layout="$(tr -d '\r' < "$out.layout.json" | grep -o '"pages":[0-9]*' | head -1 | cut -d: -f2)"
  head_pdf="$(head -c 5 "$pdf" 2>/dev/null)"
  head_png="$(head -c 4 "$png" 2>/dev/null | tail -c 3)"
  size_pdf="$(stat -c %s "$pdf" 2>/dev/null || echo 0)"
  if [ "$rc_pdf" -eq 0 ] && [ "$head_pdf" = "%PDF-" ] && [ -n "$pages_pdf" ] && [ "$pages_pdf" = "$pages_layout" ] \
     && [ "$size_pdf" -lt 2000000 ] && [ "$rc_png" -eq 0 ] && [ "$head_png" = "PNG" ] \
     && [ "$rc_bad" -eq 1 ] && grep -q '"E_INVALID_OPTION"' "$out.bad.json"; then
    pass_target "$target" "export to PDF and PNG (pages $pages_pdf = layout, PDF $size_pdf bytes, --page past the end refused)"
  else
    fail_target "$target" "export to PDF/PNG: rc_pdf=$rc_pdf head='$head_pdf' pages=$pages_pdf layout=$pages_layout size=$size_pdf rc_png=$rc_png png='$head_png' rc_bad=$rc_bad $(tr -d '\r' < "$out.bad.json")"
  fi
}

check_render_on "linux-x64" "$L"
if [ "$HAVE_WIN_X64" -eq 1 ]; then
  check_render_on "win-x64" "$W"
fi

# Drawn output checked in detail (tests/render_check.py): pictures against stored references, PDF structure,
# embedded font subsets, text read back from the PDF, --page, and .hwp input.
run_render_check_for() {
  local target="$1"
  local bin="$2"
  local log="$TMP_LINUX_DIR/render_check_${target}.txt"
  set +e
  python3 "$ROOT_DIR/tests/render_check.py" "$bin" "$WORK_REL/render-check-$target" > "$log" 2>&1
  local rc=$?
  set -e
  local line
  while IFS= read -r line; do
    case "$line" in
      "[PASS] "*) pass_target "$target" "render: ${line#\[PASS\] }" ;;
      "[FAIL] "*) fail_target "$target" "render: ${line#\[FAIL\] }" ;;
    esac
  done < <(tr -d '\r' < "$log")
  if [ "$rc" -ne 0 ] && ! grep -q '^\[FAIL\]' "$log"; then
    fail_target "$target" "render_check.py stopped with exit $rc: $(tail -5 "$log")"
  fi
}

run_render_check_for "linux-x64" "$L"
if [ "$HAVE_WIN_X64" -eq 1 ]; then
  run_render_check_for "win-x64" "$W"
fi

run_unsupported_suite "linux-x64" "$L"
if [ "$HAVE_WIN_X64" -eq 1 ]; then
  run_unsupported_suite "win-x64" "$W"
fi

# Targeted edits: replace --nth changes one occurrence only, and sign-image puts a floating picture
# (behind the text) over the Nth match, with the image stored in BinData and listed in content.hpf.
check_targeted_on() {
  local target="$1"
  local bin="$2"
  local doc="$WORK_REL/targeted_${target}.hwpx"
  local png="$WORK_REL/targeted_sign.png"
  python3 - "$png" <<'EOF'
import struct, sys, zlib
w, h = 60, 24
raw = b"".join(b"\x00" + bytes([0, 0, 0, 255] * w) for _ in range(h))
def chunk(t, d):
    return struct.pack(">I", len(d)) + t + d + struct.pack(">I", zlib.crc32(t + d) & 0xffffffff)
data = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 6, 0, 0, 0)) + chunk(b"IDAT", zlib.compress(raw)) + chunk(b"IEND", b"")
open(sys.argv[1], "wb").write(data)
EOF
  set +e
  "$bin" create "$doc" --text "Name: ____ (seal)\nName: ____ (seal)\nName: ____ (seal)" --json < /dev/null > /dev/null
  local rep sig bad
  rep="$("$bin" replace "$doc" --old "Name: ____ (seal)" --new "Name: Alex (seal)" --nth 2 --json < /dev/null | tr -d '\r')"
  sig="$("$bin" sign-image "$doc" --image "$png" --match "(seal)" --nth 2 --width 15 --json < /dev/null | tr -d '\r')"
  bad="$("$bin" sign-image "$doc" --image "$png" --match "(seal)" --nth 9 --json < /dev/null | tr -d '\r')"
  local bad_rc=$?
  set -e
  echo "$rep" >> "$JSON_VERIFY_LOG"; echo "$sig" >> "$JSON_VERIFY_LOG"; echo "$bad" >> "$JSON_VERIFY_LOG"
  if python3 - "$doc" "$rep" "$sig" "$bad" <<'EOF'
import json, re, sys, zipfile
doc, rep, sig, bad = sys.argv[1], json.loads(sys.argv[2]), json.loads(sys.argv[3]), json.loads(sys.argv[4])
assert rep.get("ok") and rep.get("replaced") == 1, rep
assert sig.get("ok") and sig.get("wrap") == "BEHIND_TEXT" and sig.get("nth") == 2, sig
assert not bad.get("ok") and bad["error"]["code"] == "E_NO_MATCH", bad
z = zipfile.ZipFile(doc)
sec = z.read("Contents/section0.xml").decode("utf-8")
texts = re.findall(r"<hp:t>([^<]*)</hp:t>", sec)
assert [t for t in texts if t.startswith("Name:")] == ["Name: ____ (seal)", "Name: Alex (seal)", "Name: ____ (seal)"], texts
paras = re.findall(r"<hp:p [^>]*>.*?</hp:p>", sec, re.S)
with_pic = [p for p in paras if "<hp:pic" in p]
assert len(with_pic) == 1 and "Alex" in with_pic[0], "picture must sit in the second paragraph"
assert 'textWrap="BEHIND_TEXT"' in with_pic[0] and 'treatAsChar="0"' in with_pic[0]
item = sig["binaryItem"]
assert ("BinData/%s.png" % item) in z.namelist()
assert ('href="BinData/%s.png"' % item) in z.read("Contents/content.hpf").decode("utf-8")
EOF
  then
    pass_target "$target" "replace --nth and sign-image --match/--nth (BinData, manifest, behind-text picture, E_NO_MATCH past the end)"
  else
    fail_target "$target" "replace --nth / sign-image check failed (rc for out-of-range nth: $bad_rc)"
  fi
}

check_targeted_on "linux-x64" "$L"
if [ "$HAVE_WIN_X64" -eq 1 ]; then
  check_targeted_on "win-x64" "$W"
fi

echo ""
echo "============================================================"
echo "2. Error codes, exit codes, and --json error contract"
echo "============================================================"

check_error_on() {
  local target="$1"
  local bin="$2"
  local exp_rc="$3"
  local exp_code="$4"
  local label="$5"
  shift 5
  local out_f="$TMP_LINUX_DIR/err_${target}.out"
  local err_f="$TMP_LINUX_DIR/err_${target}.err"
  set +e
  "$bin" "$@" < /dev/null >"$out_f" 2>"$err_f"
  local rc_txt=$?
  "$bin" "$@" --json < /dev/null >"$out_f.json" 2>"$err_f.json"
  local rc_json=$?
  set -e
  local err_line
  err_line="$(tr -d '\r' < "$err_f")"
  local json_line
  json_line="$(tr -d '\r' < "$out_f.json")"
  echo "$json_line" >> "$JSON_VERIFY_LOG"

  if [ "$rc_txt" -eq "$exp_rc" ] && [[ "$err_line" == "error: ${exp_code}:"* ]] \
     && [ "$rc_json" -eq "$exp_rc" ] && [[ "$json_line" == *'"ok":false'* && "$json_line" == *"\"code\":\"${exp_code}\""* ]]; then
    pass_target "$target" "$label -> exit $exp_rc, $exp_code"
  else
    fail_target "$target" "$label -> expected exit $exp_rc & $exp_code, got rc_txt=$rc_txt err='$err_line' rc_json=$rc_json json='$json_line'"
  fi
}

run_error_suite() {
  local target="$1"
  local bin="$2"
  local base_dir="$3"
  mkdir -p "$base_dir"
  local err_doc="$base_dir/err_Base_${target}.hwpx"
  local bad_doc="$base_dir/corrupt_${target}.hwpx"
  "$bin" create "$err_doc" --text "Alpha paragraph\nBeta paragraph" --table "ColA|ColB\n@tok|Val2" < /dev/null >/dev/null
  "$bin" field "$err_doc" --match "@tok" --name "tokField" --direction "Enter token" < /dev/null >/dev/null
  printf 'not-a-valid-zip-archive' > "$bad_doc"

  check_error_on "$target" "$bin" 1 "E_USAGE" "unknown command" unknown-subcmd "$err_doc"
  check_error_on "$target" "$bin" 1 "E_USAGE" "missing file argument" create
  check_error_on "$target" "$bin" 1 "E_USAGE" "option before file path" create --text "Hello" "$err_doc"
  check_error_on "$target" "$bin" 1 "E_USAGE" "export missing --out" export "$err_doc"
  check_error_on "$target" "$bin" 1 "E_USAGE" "replace missing --old" replace "$err_doc" --new "X"
  check_error_on "$target" "$bin" 1 "E_USAGE" "fill missing --set" fill "$err_doc"
  check_error_on "$target" "$bin" 1 "E_USAGE" "fill malformed key=value" fill "$err_doc" --set "invalid_pair"
  check_error_on "$target" "$bin" 1 "E_USAGE" "field missing --name and --match" field "$err_doc"
  check_error_on "$target" "$bin" 1 "E_INVALID_OPTION" "template unknown type" template "$err_doc" --type unknown_tpl
  check_error_on "$target" "$bin" 1 "E_INVALID_OPTION" "page-border unknown type" page-border "$err_doc" --type INVALID_LINE
  check_error_on "$target" "$bin" 1 "E_INVALID_OPTION" "page-border invalid color" page-border "$err_doc" --color "blue"
  check_error_on "$target" "$bin" 1 "E_INVALID_OPTION" "format malformed --index" format "$err_doc" --index "abc" --bold
  check_error_on "$target" "$bin" 1 "E_INVALID_OPTION" "table-layout mismatched --widths count" table-layout "$err_doc" --table 0 --widths "30,40,50"
  check_error_on "$target" "$bin" 1 "E_INVALID_OPTION" "read invalid --format" read "$err_doc" --format xml
  check_error_on "$target" "$bin" 3 "E_FILE_NOT_FOUND" "read missing file" read "$base_dir/does_not_exist.hwpx"
  check_error_on "$target" "$bin" 3 "E_INVALID_DOCUMENT" "read corrupted hwpx" read "$bad_doc"
  check_error_on "$target" "$bin" 4 "E_NO_MATCH" "format unmatched --match" format "$err_doc" --match "NonExistentSentence" --bold
  check_error_on "$target" "$bin" 4 "E_NO_MATCH" "replace unmatched --old" replace "$err_doc" --old "NonExistentText" --new "New"
  check_error_on "$target" "$bin" 1 "E_USAGE" "field missing --direction" field "$err_doc" --match "@tok"
  check_error_on "$target" "$bin" 4 "E_NO_MATCH" "field unmatched --match" field "$err_doc" --match "@missing_placeholder" --direction "Enter value"
  check_error_on "$target" "$bin" 4 "E_FIELD_NOT_FOUND" "fill missing field name" fill "$err_doc" --set "missingField=123"
  check_error_on "$target" "$bin" 4 "E_FIELD_CONFLICT" "cell overwrite field with --text" cell "$err_doc" --table 0 --row 1 --col 0 --text "Overwrite"
  check_error_on "$target" "$bin" 4 "E_TABLE_INDEX" "table-layout out-of-range --table" table-layout "$err_doc" --table 9 --widths "40,40"
  check_error_on "$target" "$bin" 4 "E_CELL_INDEX" "cell out-of-range --row" cell "$err_doc" --table 0 --row 9 --col 0 --bold
  check_error_on "$target" "$bin" 4 "E_PARAGRAPH_INDEX" "format out-of-range --index" format "$err_doc" --index "99" --bold
}

run_error_suite "linux-x64" "$L" "$TMP_LINUX_DIR/work/err_linux"
if [ "$HAVE_WIN_X64" -eq 1 ]; then
  run_error_suite "win-x64" "$W" "$WORK_REL/err_win"
fi

echo ""
echo "============================================================"
echo "3. All 22 commands (--json & XML parity between linux-x64 and win-x64)"
echo "============================================================"

run_all_commands_for() {
  local target="$1"
  local bin="$2"
  local sub="$3"
  mkdir -p "$sub"
  local doc="$sub/all_cmds.hwpx"
  local filled="$sub/filled.hwpx"
  local tpl="$sub/tpl.hwpx"
  local exported_hml="$sub/exported.hml"
  local exported_hwp="$sub/exported.hwp"
  local exported_hwpx="$sub/exported_rt.hwpx"
  local pn_doc="$sub/pagenum.hwpx"
  local log_f="$sub/json_outputs.jsonl"
  : > "$log_f"

  run_json_cmd() {
    local out
    out="$("$bin" "$@" --json < /dev/null | tr -d '\r')"
    echo "$out" >> "$log_f"
    echo "$out" >> "$JSON_VERIFY_LOG"
  }

  run_json_cmd create "$doc" --text "첫 문단\n둘째 문단" --table "항목|값1|값2\n가|10|20\n나|30|40"
  run_json_cmd page-setup "$doc" --paper A4 --orientation portrait --top 20 --bottom 15 --left 25 --right 25
  run_json_cmd columns "$doc" --count 2 --gap 8 --line
  run_json_cmd header-footer "$doc" --header "머리말 시험" --footer "꼬리말 시험" --page-number bottom-center
  run_json_cmd page-border "$doc" --type SOLID --width 0.4 --color "#1F3864" --offset 10 --from paper
  run_json_cmd format "$doc" --match "첫 문단" --font "함초롬돋움" --size 14 --bold --color "#1F4E79" --align center
  run_json_cmd set-table "$doc" --new --rows "A|B\n1|2"
  run_json_cmd style-table "$doc" --preset official --sum
  run_json_cmd merge-cells "$doc" --table 1 --r1 0 --c1 0 --r2 0 --c2 1
  run_json_cmd split-cell "$doc" --table 1 --row 0 --col 0 --rows 1 --cols 2
  run_json_cmd table-layout "$doc" --table 0 --widths "40,40,40" --heights "8,8,8,8" --align center
  run_json_cmd cell "$doc" --table 0 --row 0 --col "*" --bg "#EEF3F8" --bold
  run_json_cmd insert-text "$doc" --text "자리표시 @이름 문단" --after "첫 문단"
  run_json_cmd replace "$doc" --old "둘째 문단" --new "바뀐 둘째 문단"
  run_json_cmd field "$doc" --match "@이름" --name "성명" --direction "이름 입력"
  run_json_cmd fields "$doc"
  run_json_cmd fill "$doc" --set "성명=홍길동" --out "$filled"
  run_json_cmd footnote "$filled" --text "각주 시험 문구" --type FOOTNOTE
  run_json_cmd stats "$filled"
  run_json_cmd layout "$filled"
  run_json_cmd template "$tpl" --type official
  run_json_cmd export "$filled" --out "$exported_hml"
  run_json_cmd read "$exported_hml" --format context
  run_json_cmd export "$filled" --out "$exported_hwp"
  run_json_cmd export "$exported_hwp" --out "$exported_hwpx"
  run_json_cmd read "$exported_hwpx" --format markdown
  run_json_cmd read "$filled" --format json
  run_json_cmd help

  if python3 -c '
import json, sys
with open(sys.argv[1], "r", encoding="utf-8") as f:
    lines = [l.strip() for l in f if l.strip()]
assert len(lines) == 28, f"Expected 28 JSON lines, got {len(lines)}"
for l in lines:
    d = json.loads(l)
    assert d.get("ok") is True, f"Not ok: {l}"
' "$log_f"; then
    pass_target "$target" "all 22 commands + help succeeded with valid --json output"
  else
    fail_target "$target" "one or more commands produced invalid --json output"
  fi

  # Header/footer + page-number non-overlapping regression test
  "$bin" create "$pn_doc" --text "본문" < /dev/null >/dev/null
  "$bin" header-footer "$pn_doc" --footer "대외비 무단 복제 금지" --page-number bottom-center < /dev/null >/dev/null
  "$bin" header-footer "$pn_doc" --header "머리말" < /dev/null >/dev/null
  local pn_sec
  pn_sec="$(python3 -c 'import sys,zipfile;print(zipfile.ZipFile(sys.argv[1]).read("Contents/section0.xml").decode())' "$pn_doc")"
  local pn_read
  pn_read="$("$bin" read "$pn_doc" < /dev/null | tr -d '\r' | head -1)"
  if [[ "$pn_sec" == *'numType="PAGE"'* && "$pn_sec" != *'<hp:pageNum '* && "$pn_read" == *'footer="대외비 무단 복제 금지", pageNumber=BottomCenter'* ]]; then
    pass_target "$target" "footer text + bottom page number stored as second paragraph in footer without overlap"
  else
    fail_target "$target" "footer page number regression failed: $pn_read"
  fi
}

CMDS_L="$TMP_LINUX_DIR/work/cmds_linux-x64"
run_all_commands_for "linux-x64" "$L" "$CMDS_L"
if [ "$HAVE_WIN_X64" -eq 1 ]; then
  CMDS_W="$WORK_REL/cmds_win-x64"
  run_all_commands_for "win-x64" "$W" "$CMDS_W"

  # Ignore OS-specific W_FONT_SUBSTITUTED warning entries when comparing Linux (no proprietary fonts) against Windows (installed fonts).
  normalize_output < "$CMDS_L/json_outputs.jsonl" | sed -e 's/cmds_linux-x64/cmds_TARGET/g' -e 's/,"W_FONT_SUBSTITUTED:[^"]*"//g' -e 's/"W_FONT_SUBSTITUTED:[^"]*",//g' -e 's/"W_FONT_SUBSTITUTED:[^"]*"//g' > "$TMP_LINUX_DIR/norm_linux.jsonl"
  normalize_output < "$ROOT_DIR/$CMDS_W/json_outputs.jsonl" | sed -e 's/cmds_win-x64/cmds_TARGET/g' -e 's/,"W_FONT_SUBSTITUTED:[^"]*"//g' -e 's/"W_FONT_SUBSTITUTED:[^"]*",//g' -e 's/"W_FONT_SUBSTITUTED:[^"]*"//g' > "$TMP_LINUX_DIR/norm_win.jsonl"
  if diff -u "$TMP_LINUX_DIR/norm_linux.jsonl" "$TMP_LINUX_DIR/norm_win.jsonl" > "$TMP_LINUX_DIR/diff_jsonl.txt"; then
    pass_target "parity" "all 22 commands --json outputs match between linux-x64 and win-x64"
  else
    fail_target "parity" "--json outputs differ between linux-x64 and win-x64"
    cat "$TMP_LINUX_DIR/diff_jsonl.txt"
  fi

  compare_hwpx_files "all_cmds.hwpx (linux-x64 vs win-x64)" "$CMDS_L/all_cmds.hwpx" "$ROOT_DIR/$CMDS_W/all_cmds.hwpx" "parity"
  compare_hwpx_files "filled.hwpx (linux-x64 vs win-x64)" "$CMDS_L/filled.hwpx" "$ROOT_DIR/$CMDS_W/filled.hwpx" "parity"
  compare_hwpx_files "tpl.hwpx (linux-x64 vs win-x64)" "$CMDS_L/tpl.hwpx" "$ROOT_DIR/$CMDS_W/tpl.hwpx" "parity"
  compare_hwpx_files "pagenum.hwpx (linux-x64 vs win-x64)" "$CMDS_L/pagenum.hwpx" "$ROOT_DIR/$CMDS_W/pagenum.hwpx" "parity"
fi

# Validate every JSON line collected across Sections 1, 2, and 3
if python3 -c '
import json, sys
with open(sys.argv[1], "r", encoding="utf-8") as f:
    for idx, line in enumerate(f, 1):
        line = line.strip()
        if not line:
            continue
        d = json.loads(line)
        assert isinstance(d, dict) and "ok" in d, f"Line {idx} missing ok field: {line}"
' "$JSON_VERIFY_LOG"; then
  pass_target "parity" "all --json outputs across success and error cases are valid JSON objects"
else
  fail_target "parity" "invalid JSON found in collected --json outputs"
fi

echo ""
echo "============================================================"
echo "4. Fixtures (sample.hwp, sample.hwpx) and Examples comparison"
echo "============================================================"

run_fixtures_for() {
  local target="$1"
  local bin="$2"
  local sub="$3"
  mkdir -p "$sub"

  for sample in "$FIX_DIR/sample.hwp" "$FIX_DIR/sample.hwpx"; do
    local bn
    bn="$(basename "$sample")"
    for fmt in context markdown json; do
      "$bin" read "$sample" --format "$fmt" < /dev/null | normalize_output > "$sub/${bn}_read_${fmt}.txt"
      "$bin" read "$sample" --format "$fmt" --json < /dev/null | normalize_output > "$sub/${bn}_read_${fmt}.json"
    done
    for cmd_name in stats fields; do
      "$bin" "$cmd_name" "$sample" < /dev/null | normalize_output > "$sub/${bn}_${cmd_name}.txt"
      "$bin" "$cmd_name" "$sample" --json < /dev/null | normalize_output > "$sub/${bn}_${cmd_name}.json"
    done
    pass_target "$target" "$bn read/stats/fields (text and --json)"
  done

  "$bin" export "$FIX_DIR/sample.hwpx" --out "$sub/rt.hwp" < /dev/null >/dev/null
  "$bin" export "$sub/rt.hwp" --out "$sub/rt.hwpx" < /dev/null >/dev/null
  "$bin" read "$sub/rt.hwpx" < /dev/null | normalize_output > "$sub/rt_read.txt"
  if grep -q "주요 업무 추진 계획" "$sub/rt_read.txt"; then
    pass_target "$target" "sample.hwpx -> hwp -> hwpx round-trip preserves content"
  else
    fail_target "$target" "sample.hwpx -> hwp -> hwpx round-trip lost content"
  fi
}

run_fixtures_for "linux-x64" "$L" "$SUB_L"
if [ "$HAVE_WIN_X64" -eq 1 ]; then
  run_fixtures_for "win-x64" "$W" "$SUB_W"
fi

wait "$PID_EX_L"
pass_target "linux-x64" "examples (basic-notice, form-fill-demo, activity-report, org-report) executed"

if [ "$HAVE_WIN_X64" -eq 1 ]; then
  wait "$PID_EX_W_SH" "$PID_EX_W_ORG"
  pass_target "win-x64" "examples (basic-notice, form-fill-demo, activity-report, org-report) executed"

  for f in \
    sample.hwp_read_context.txt sample.hwp_read_markdown.txt sample.hwp_read_json.txt \
    sample.hwp_read_context.json sample.hwp_read_markdown.json sample.hwp_read_json.json \
    sample.hwp_stats.txt sample.hwp_stats.json sample.hwp_fields.txt sample.hwp_fields.json \
    sample.hwpx_read_context.txt sample.hwpx_read_markdown.txt sample.hwpx_read_json.txt \
    sample.hwpx_read_context.json sample.hwpx_read_markdown.json sample.hwpx_read_json.json \
    sample.hwpx_stats.txt sample.hwpx_stats.json sample.hwpx_fields.txt sample.hwpx_fields.json \
    rt_read.txt; do
    if diff -u "$WORK_DIR/fix_linux-x64/$f" "$WORK_DIR/fix_win-x64/$f" > "$TMP_LINUX_DIR/diff_fix.txt"; then
      :
    else
      fail_target "parity" "fixture output mismatch in $f"
      cat "$TMP_LINUX_DIR/diff_fix.txt"
    fi
  done
  if diff -u <(sed 's/fix_linux-x64/fix_TARGET/g' "$WORK_DIR/fix_linux-x64/activity.out") <(sed 's/fix_win-x64/fix_TARGET/g' "$WORK_DIR/fix_win-x64/activity.out") > "$TMP_LINUX_DIR/diff_act.txt" \
     && diff -u "$WORK_DIR/fix_linux-x64/org.out" "$WORK_DIR/fix_win-x64/org.out" > "$TMP_LINUX_DIR/diff_org.txt"; then
    pass_target "parity" "all fixture & example text/JSON outputs match between linux-x64 and win-x64"
  else
    fail_target "parity" "example stdout mismatch between linux-x64 and win-x64"
    cat "$TMP_LINUX_DIR/diff_act.txt" "$TMP_LINUX_DIR/diff_org.txt"
  fi

  # Cross-read .hwp between linux-x64 and win-x64
  "$W" read "$WORK_REL/fix_linux-x64/rt.hwp" < /dev/null | normalize_output > "$TMP_LINUX_DIR/win_read_linux_rt.txt"
  "$L" read "$WORK_REL/fix_win-x64/rt.hwp" < /dev/null | normalize_output > "$TMP_LINUX_DIR/linux_read_win_rt.txt"
  if diff -u "$TMP_LINUX_DIR/win_read_linux_rt.txt" "$TMP_LINUX_DIR/linux_read_win_rt.txt" > "$TMP_LINUX_DIR/diff_cross.txt"; then
    pass_target "parity" "cross-reading .hwp between linux-x64 and win-x64 matches"
  else
    fail_target "parity" "cross-reading .hwp between linux-x64 and win-x64 differs"
  fi

  compare_hwpx_files "activity-report.sh (linux-x64 vs win-x64)" "$WORK_DIR/fix_linux-x64/activity.hwpx" "$WORK_DIR/fix_win-x64/activity.hwpx" "parity"
  compare_hwpx_files "org-report.py (linux-x64 vs win-x64)" "$WORK_DIR/fix_linux-x64/org.hwpx" "$WORK_DIR/fix_win-x64/org.hwpx" "parity"
  compare_hwpx_files "basic-notice.sh (linux-x64 vs win-x64)" "$WORK_DIR/fix_linux-x64/notice.hwpx" "$WORK_DIR/fix_win-x64/notice.hwpx" "parity"
  compare_hwpx_files "form-fill-demo.sh (linux-x64 vs win-x64)" "$WORK_DIR/fix_linux-x64/form-filled.hwpx" "$WORK_DIR/fix_win-x64/form-filled.hwpx" "parity"
fi

if [ "$HAVE_LEGACY_WIN" -eq 1 ]; then
  wait "$PID_EX_LEG_SH" "$PID_EX_LEG_ORG"
  echo ""
  echo "--- Comparing generated HWPX XML against legacy Windows binary ($LEGACY_WIN_BIN) ---"
  compare_hwpx_files "activity-report.sh (linux-x64 vs legacy win)" "$WORK_DIR/fix_linux-x64/activity.hwpx" "$ROOT_DIR/$LEGACY_SUB/activity.hwpx" "parity"
  compare_hwpx_files "org-report.py (linux-x64 vs legacy win)" "$WORK_DIR/fix_linux-x64/org.hwpx" "$ROOT_DIR/$LEGACY_SUB/org.hwpx" "parity"
  compare_hwpx_files "sample.hwpx round-trip (linux-x64 vs legacy win)" "$WORK_DIR/fix_linux-x64/rt.hwpx" "$ROOT_DIR/$LEGACY_SUB/rt.hwpx" "parity"
fi

echo ""
echo "============================================================"
echo "4b. Public forms & real-world corpus: editing must not drop document elements or styles"
echo "============================================================"

run_public_preservation_for() {
  local target="$1"
  local bin="$2"
  local out="$WORK_DIR/preservation_$target"
  rm -rf "$out"
  mkdir -p "$out"
  if pres_report="$(python3 "$ROOT_DIR/tests/preservation_check.py" "$bin" "$out" 2>&1)"; then
    pass_target "$target" "public form preservation: styles, header definitions, linesegarray, BinData, shapes/pictures/equations/bookmarks kept; .hwp/.hml E_CONTENT_LOSS enforced"
  else
    fail_target "$target" "public form preservation check failed: $pres_report"
  fi
}

run_public_preservation_for "linux-x64" "$L"
if [ "$HAVE_WIN_X64" -eq 1 ]; then
  run_public_preservation_for "win-x64" "$W"
fi

# Output files stay in tests/tmp/corpus-out/<target>/ for a manual check in the desktop word processor.
run_corpus_for() {
  local target="$1"
  local bin="$2"
  local out="$ROOT_DIR/tests/tmp/corpus-out/$target"
  rm -rf "$out"
  mkdir -p "$out"
  if python3 "$ROOT_DIR/tests/corpus_check.py" "$bin" "$ROOT_DIR/tests/corpus" "$out" > "$out/report.tsv" 2>&1; then
    pass_target "$target" "corpus edits keep every unmodeled element (text boxes, shapes, pictures); .hwp export refuses with E_CONTENT_LOSS unless --force"
  else
    fail_target "$target" "corpus preservation check failed (see tests/tmp/corpus-out/$target/report.tsv)"
    grep -v -P "\tPASS\t|\tCHANGED\t" "$out/report.tsv" || true
  fi
}

if [ -d "$ROOT_DIR/tests/corpus" ]; then
  run_corpus_for "linux-x64" "$L"
  if [ "$HAVE_WIN_X64" -eq 1 ]; then
    run_corpus_for "win-x64" "$W"
    if diff -u <(cut -f1-3 "$ROOT_DIR/tests/tmp/corpus-out/linux-x64/report.tsv") <(cut -f1-3 "$ROOT_DIR/tests/tmp/corpus-out/win-x64/report.tsv") > "$TMP_LINUX_DIR/diff_corpus.txt"; then
      pass_target "parity" "corpus preservation results match between linux-x64 and win-x64"
    else
      fail_target "parity" "corpus preservation results differ between linux-x64 and win-x64"
      cat "$TMP_LINUX_DIR/diff_corpus.txt"
    fi
  fi
else
  echo "note: tests/corpus not found; skipping corpus preservation check."
fi

echo ""
echo "============================================================"
echo "4c. Page layout (layout command)"
echo "============================================================"

# 02_*.hwpx: 4 pages in the PDF printed by the desktop word processor (Hwp 2024), so this value is verified.
# 06_*.hwpx: regression value from the stored layout (no printed PDF in the repository).
run_layout_for() {
  local target="$1"
  local bin="$2"
  local out ok=1
  check_pages() {
    local file="$1" want_pages="$2" want_mode="$3"
    out="$("$bin" layout "$file" --json 2>/dev/null < /dev/null | tr -d '\r')" || true
    if ! python3 -c '
import json, sys
d = json.loads(sys.argv[1])
assert d["ok"] is True
assert d["pages"] == int(sys.argv[2]), d["pages"]
assert d["mode"] == sys.argv[3], d["mode"]
assert len(d["pageStarts"]) == d["pages"]
' "$out" "$want_pages" "$want_mode"; then
      fail_target "$target" "layout $file expected $want_pages pages ($want_mode): $out"
      ok=0
    fi
  }
  if [ -d "$ROOT_DIR/tests/corpus" ]; then
    for f in tests/corpus/02_*.hwpx; do check_pages "$f" 4 stored; done
    for f in tests/corpus/06_*.hwpx; do check_pages "$f" 16 stored; done
    # Measured line breaks against stored layouts: full match when fonts are installed (win-x64 >= 170), OFL fallback otherwise (>= 100).
    for f in tests/corpus/06_*.hwpx; do
      out="$("$bin" layout "$f" --verify --json 2>/dev/null < /dev/null | tr -d '\r')" || true
      if ! python3 -c '
import json, sys
d = json.loads(sys.argv[1])
v = d["verify"]
has_subst = any(w.startswith("W_FONT_SUBSTITUTED:") for w in d.get("warnings", []))
floor = 170 if (sys.argv[2] == "win-x64" or not has_subst) else 100
assert v["checked"] >= 180 and v["matched"] >= floor, (sys.argv[2], d.get("warnings"), v)
' "$out" "$target"; then
        fail_target "$target" "layout --verify agreement dropped on $f: $out"
        ok=0
      fi
    done
  fi
  check_pages "$FIX_DIR/sample.hwpx" 1 computed
  # An inline table taller than a page must be reported as split across pages.
  local long_tbl="$TMP_LINUX_DIR/long_table_$target.hwpx"
  local long_arg="$long_tbl"
  if [[ "$bin" == *.exe ]]; then long_arg="$(wslpath -w "$long_tbl")"; fi
  local long_rows
  long_rows="$(python3 -c 'print("\\n".join(["Item|Value"] + ["row %d|%d" % (i, i * 10) for i in range(150)]))')"
  "$bin" create "$long_arg" --text "Long table test" --table "$long_rows" < /dev/null > /dev/null 2>&1 || true
  out="$("$bin" layout "$long_arg" --json 2>/dev/null < /dev/null | tr -d '\r')" || true
  if ! python3 -c '
import json, sys
d = json.loads(sys.argv[1])
t = [x for x in d["tables"] if x["rows"] == 151]
assert d["pages"] >= 3 and t and t[0]["split"] and t[0]["endPage"] > t[0]["startPage"], d
' "$out"; then
    fail_target "$target" "a page-tall inline table should be reported as split: $out"
    ok=0
  fi
  local code=0
  "$bin" layout "$FIX_DIR/sample.hwp" --json < /dev/null > "$TMP_LINUX_DIR/layout_hwp.json" 2>/dev/null || code=$?
  if [ "$code" -ne 2 ] || ! grep -q '"E_UNSUPPORTED"' "$TMP_LINUX_DIR/layout_hwp.json"; then
    fail_target "$target" "layout on a .hwp without stored layout should fail with E_UNSUPPORTED (exit 2), got exit $code"
    ok=0
  fi
  # A section that is not valid XML is a document error (exit 3), not a usage error.
  local bad="$TMP_LINUX_DIR/bad_section_$target.hwpx"
  python3 -c '
import sys, zipfile
src, dst = sys.argv[1], sys.argv[2]
with zipfile.ZipFile(src) as zi, zipfile.ZipFile(dst, "w") as zo:
    for n in zi.namelist():
        data = zi.read(n)
        if n == "Contents/section0.xml":
            data = data[: len(data) // 2]
        zo.writestr(n, data)
' "$FIX_DIR/sample.hwpx" "$bad"
  local bad_arg="$bad"
  if [[ "$bin" == *.exe ]]; then bad_arg="$(wslpath -w "$bad")"; fi
  code=0
  "$bin" layout "$bad_arg" --json < /dev/null > "$TMP_LINUX_DIR/layout_bad.json" 2>/dev/null || code=$?
  if [ "$code" -ne 3 ] || ! grep -q '"E_INVALID_DOCUMENT"' "$TMP_LINUX_DIR/layout_bad.json"; then
    fail_target "$target" "layout on malformed section XML should fail with E_INVALID_DOCUMENT (exit 3), got exit $code"
    ok=0
  fi
  code=0
  "$bin" layout "$FIX_DIR/does-not-exist.hwpx" --json < /dev/null > /dev/null 2>&1 || code=$?
  if [ "$code" -ne 3 ]; then
    fail_target "$target" "layout on a missing file should exit 3, got $code"
    ok=0
  fi
  if [ "$ok" -eq 1 ]; then
    pass_target "$target" "layout page counts (stored and measured), verify floor, .hwp without stored layout refused with E_UNSUPPORTED, malformed XML exit 3, missing file exit 3"
  fi
}

run_layout_for "linux-x64" "$L"
if [ "$HAVE_WIN_X64" -eq 1 ]; then
  run_layout_for "win-x64" "$W"
fi

echo ""
echo "============================================================"
echo "4d. MCP server (hwp-ai mcp over stdio)"
echo "============================================================"

run_mcp_for() {
  local target="$1" bin="$2"
  local root="$TMP_LINUX_DIR/mcp_$target"
  rm -rf "$root" "$TMP_LINUX_DIR/outside.hwpx" "$TMP_LINUX_DIR/escape.hwpx"
  mkdir -p "$root"
  local root_arg="$root"
  if [[ "$bin" == *.exe ]]; then root_arg="$(wslpath -w "$root")"; fi
  local report
  if report="$(python3 "$ROOT_DIR/tests/mcp_check.py" "$bin" "$root_arg" "$root" 2>&1)"; then
    pass_target "$target" "MCP server: initialize, tools/list, all 11 tools, CLI error codes as tool errors, root scope, protocol errors"
  else
    fail_target "$target" "MCP server checks failed: $report"
  fi
}

run_mcp_for "linux-x64" "$L"
if [ "$HAVE_WIN_X64" -eq 1 ]; then
  run_mcp_for "win-x64" "$W"
fi

echo ""
echo "============================================================"
echo "4e. Setup wizard (hwp-ai setup, throw-away home)"
echo "============================================================"

run_setup_for() {
  local target="$1" bin="$2" kind="$3"
  local home="$TMP_LINUX_DIR/setup_home_$target"
  local home_arg="$home"
  if [[ "$bin" == *.exe ]]; then home_arg="$(wslpath -w "$home")"; fi
  local report
  if report="$(python3 "$ROOT_DIR/tests/setup_check.py" "$bin" "$home_arg" "$home" "$kind" 2>&1)"; then
    pass_target "$target" "setup: no input changes nothing, --yes installs and registers Claude Desktop/Cursor/Codex, second run identical, commented JSON refused, bad --root refused"
  else
    fail_target "$target" "setup checks failed: $report"
  fi
}

# On a Mac the native binary is checked against the macOS paths (Library/Application Support, .zshrc).
SETUP_KIND="linux"
if [ "$(uname -s)" = "Darwin" ]; then SETUP_KIND="macos"; fi
run_setup_for "linux-x64" "$L" "$SETUP_KIND"
if [ "$HAVE_WIN_X64" -eq 1 ]; then
  run_setup_for "win-x64" "$W" windows
fi

echo ""
echo "============================================================"
echo "4f. Security regression checks (hostile files, hostile arguments, MCP boundary)"
echo "============================================================"

# security_check.py hands the same paths to the binary and to Python, so it runs against the native
# binary only. The Windows binary runs it natively: python tests/security_check.py <hwp-ai.exe> <work dir>.
TMP_SEC="$TMP_LINUX_DIR/security"
rm -rf "$TMP_SEC"
mkdir -p "$TMP_SEC"
if sec_report="$(python3 "$ROOT_DIR/tests/security_check.py" "$L" "$TMP_SEC" 2>&1)"; then
  pass_target "linux-x64" "security: zip bomb, zip-slip, XXE, encrypted .hwp, NaN and huge numbers, surrogates, ReDoS, MCP root fail-closed, malformed JSON-RPC, extension limits, hwp_command limits, text values not flags, symbolic links"
else
  fail_target "linux-x64" "security checks failed: $sec_report"
fi

echo ""
echo "============================================================"
echo "4g. Review & hardening regression checks (.bak preservation, export --no-overwrite, HML order, CLI/core)"
echo "============================================================"

run_regression_for() {
  local target="$1"
  local bin="$2"
  local out="$WORK_DIR/regression_$target"
  rm -rf "$out"
  mkdir -p "$out"
  if reg_report="$(python3 "$ROOT_DIR/tests/regression_check.py" "$bin" "$out" 2>&1)"; then
    pass_target "$target" "regression: .bak preservation, export --no-overwrite (incl. multi-page PNG), HML doc-order round-trip, HWP 5.0 tabs/validation, multi-para cell replace, split-run replace/sign-image, strict option validation"
  else
    fail_target "$target" "regression checks failed: $reg_report"
  fi
}

run_regression_for "linux-x64" "$L"
if [ "$HAVE_WIN_X64" -eq 1 ]; then
  run_regression_for "win-x64" "$W"
fi

echo ""
echo "============================================================"
echo "5. Hangul / English-only verification"
echo "============================================================"

if python3 - "$ROOT_DIR" "$L" <<'PYEOF'
import os, re, subprocess, sys

root = sys.argv[1]
bin_path = sys.argv[2]
hangul_re = re.compile(r"[\u1100-\u11FF\u3130-\u318F\uA960-\uA97F\uAC00-\uD7A3\uD7B0-\uD7FF]")
errors = []

# 1. LLM documentation files and the security, setup, preservation, and regression check scripts must contain zero Hangul characters anywhere.
for rel in ["AGENTS.md", "docs/cli-reference.md", "tests/security_check.py", "tests/setup_check.py", "tests/preservation_check.py", "tests/regression_check.py"]:
    p = os.path.join(root, rel)
    with open(p, "r", encoding="utf-8") as f:
        for idx, line in enumerate(f, 1):
            if hangul_re.search(line):
                errors.append(f"{rel}:{idx}: Hangul found in an English-only file: {line.strip()}")

# 2. All C# files in src/HwpAi.Cli/ (including subdirectories) must contain zero Hangul characters anywhere.
cli_dir = os.path.join(root, "src", "HwpAi.Cli")
for dirpath, _, filenames in os.walk(cli_dir):
    for fn in sorted(filenames):
        if not fn.endswith(".cs"):
            continue
        p = os.path.join(dirpath, fn)
        rel_p = os.path.relpath(p, root)
        with open(p, "r", encoding="utf-8") as f:
            for idx, line in enumerate(f, 1):
                if hangul_re.search(line):
                    errors.append(f"{rel_p}:{idx}: Hangul found in CLI source: {line.strip()}")

# 3. C# comments in src/HwpAi.Core/ (including subdirectories) must contain zero Hangul characters.
core_dir = os.path.join(root, "src", "HwpAi.Core")
for dirpath, _, filenames in os.walk(core_dir):
    for fn in sorted(filenames):
        if not fn.endswith(".cs"):
            continue
        p = os.path.join(dirpath, fn)
        rel_p = os.path.relpath(p, root)
        with open(p, "r", encoding="utf-8") as f:
            for idx, line in enumerate(f, 1):
                no_str = re.sub(r'@"[^"]*"|"(?:\\.|[^"\\])*"', '""', line)
                m = re.search(r"//.*", no_str)
                if m and hangul_re.search(m.group(0)):
                    errors.append(f"{rel_p}:{idx}: Hangul found in C# comment: {line.strip()}")

# 4. Shell and Python script comments/docstrings (including inline comments) must contain zero Hangul characters.
import io, tokenize
scripts = [
    "install.sh",
    "tests/run.sh",
    "tests/smoke.sh",
    "examples/basic-notice.sh",
    "examples/form-fill-demo.sh",
    "examples/activity-report.sh",
    "examples/org-report.py",
]
for rel in scripts:
    p = os.path.join(root, rel)
    with open(p, "r", encoding="utf-8") as f:
        content = f.read()
    if rel.endswith(".py"):
        for tok in tokenize.generate_tokens(io.StringIO(content).readline):
            if tok.type == tokenize.COMMENT and hangul_re.search(tok.string):
                errors.append(f"{rel}:{tok.start[0]}: Hangul found in Python comment: {tok.string}")
        for m in re.finditer(r'"""[\s\S]*?"""', content):
            if hangul_re.search(m.group(0)):
                errors.append(f"{rel}: Hangul found in Python docstring")
    else:
        for idx, line in enumerate(content.splitlines(), 1):
            no_str = re.sub(r"\"(?:\\.|[^\"\\])*\"|'[^']*'", '""', line)
            m = re.search(r"#.*", no_str)
            if m and hangul_re.search(m.group(0)):
                errors.append(f"{rel}:{idx}: Hangul found in shell comment: {line.strip()}")

# 5. CLI self-generated output (help, --help, errors, read headers on English doc) must contain zero Hangul.
# The one exception is the attribution sentence required by Hancom's HWP format specification terms;
# it must appear verbatim in the text help for people, and not in --json output (read by agents).
import json
notice = "본 제품은 한글과컴퓨터의 한/글 문서 파일(.hwp) 공개 문서를 참고하여 개발하였습니다."
for args in [["help"], ["help", "--json"], ["create", "--help"], ["read", "/tmp/nonexistent_check.hwpx"], ["read", "/tmp/nonexistent_check.hwpx", "--json"], ["sign", "/tmp/a.hwpx"]]:
    r = subprocess.run([bin_path, *args], stdin=subprocess.DEVNULL, capture_output=True, text=True, encoding="utf-8")
    combined = (r.stdout or "") + (r.stderr or "")
    if "--json" in args:
        if hangul_re.search(combined) or "\\ubcf8 \\uc81c\\ud488" in combined.lower():
            errors.append(f"CLI --json output for {args} contains Hangul or the attribution sentence: {combined.strip()}")
        continue
    if args == ["help"] and notice not in combined:
        errors.append(f"CLI output for {args} lacks the Hancom attribution sentence")
    if hangul_re.search(combined.replace(notice, "")):
        errors.append(f"CLI output for {args} contains Hangul: {combined.strip()}")
for rel in ["NOTICE", "README.md", "README.ko.md", "docs/사용법.md", "src/HwpAi.Core/HancomNotice.cs"]:
    with open(os.path.join(root, rel), "r", encoding="utf-8") as f:
        if notice not in f.read():
            errors.append(f"{rel}: Hancom attribution sentence missing")

if errors:
    for e in errors:
        print(e, file=sys.stderr)
    sys.exit(1)
PYEOF
then
  pass_target "parity" "Hangul check passed (0 Hangul in AGENTS.md, docs/cli-reference.md, src/HwpAi.Cli, all source/script comments, and CLI help/error messages; Hancom attribution sentence present)"
else
  fail_target "parity" "Hangul check failed"
fi

echo ""
echo "============================================================"
echo "Test Summary:"
echo "  Linux (linux-x64)    : PASS=${PASS_LINUX}, FAIL=${FAIL_LINUX}"
if [ "$HAVE_WIN_X64" -eq 1 ]; then
  echo "  Windows (win-x64)    : PASS=${PASS_WIN}, FAIL=${FAIL_WIN}"
fi
echo "  Parity & Verification: PASS=${PASS_PARITY}, FAIL=${FAIL_PARITY}"
TOTAL_PASS=$((PASS_LINUX + PASS_WIN + PASS_PARITY))
TOTAL_FAIL=$((FAIL_LINUX + FAIL_WIN + FAIL_PARITY))
echo "  Total                : PASS=${TOTAL_PASS}, FAIL=${TOTAL_FAIL}"
echo "============================================================"

if [ "$TOTAL_FAIL" -ne 0 ]; then
  exit 1
fi
