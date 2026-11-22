#!/usr/bin/env bash
# Quick check that a built hwp-ai binary runs on this machine (used by CI on Linux, Windows and macOS).
# Usage: bash tests/smoke.sh <path to hwp-ai or hwp-ai.exe>
# Runs in bash on Linux, macOS (bash 3.2 is enough) and Windows Git Bash.
set -euo pipefail

if [ "$#" -lt 1 ]; then
  echo "usage: bash tests/smoke.sh <path to hwp-ai or hwp-ai.exe>" >&2
  exit 2
fi
B="$1"
if [ ! -f "$B" ]; then
  echo "error: binary not found: $B" >&2
  exit 2
fi

# Git Bash rewrites arguments that look like Unix paths before it starts a Windows program.
# Every path below is passed as a mixed path (C:/...) instead, so the rewriting stays off.
export MSYS_NO_PATHCONV=1
export MSYS2_ARG_CONV_EXCL='*'

D="$(mktemp -d "${TMPDIR:-/tmp}/hwp-ai-smoke.XXXXXX")"
trap 'rm -rf "$D"' EXIT
FAIL=0

# Windows programs need C:/... paths; plain Unix paths stay as they are.
native_path() {
  if command -v cygpath >/dev/null 2>&1; then cygpath -m "$1"; else printf '%s' "$1"; fi
}
D="$(native_path "$D")"

check() {
  local name="$1" expect="$2"; shift 2
  local out code=0
  out="$("$B" "$@" 2>&1 </dev/null)" || code=$?
  if [ "$code" = "0" ] && printf '%s' "$out" | grep -q -- "$expect"; then
    echo "[PASS] $name"
  else
    echo "[FAIL] $name (exit $code): $out"
    FAIL=1
  fi
}

# The command must fail with this exit code and print this text.
check_fail() {
  local name="$1" want_code="$2" expect="$3"; shift 3
  local out code=0
  out="$("$B" "$@" 2>&1 </dev/null)" || code=$?
  if [ "$code" = "$want_code" ] && printf '%s' "$out" | grep -q -- "$expect"; then
    echo "[PASS] $name"
  else
    echo "[FAIL] $name (exit $code, wanted $want_code): $out"
    FAIL=1
  fi
}

# Without arguments and without a terminal the help is printed, never the setup wizard.
check "help"          'hwp-ai create'   help
check "no arguments"  'hwp-ai create'

check "create"        '"ok":true'       create "$D/a.hwpx" --text "Smoke test line" --table "Name|Value\n@name|1" --json
check "read hwpx"     'Smoke test line' read "$D/a.hwpx" --json
check "insert-text"   '"ok":true'       insert-text "$D/a.hwpx" --text "Second line" --json
check "field"         '"ok":true'       field "$D/a.hwpx" --match "@name" --name "name" --direction "Enter a name" --json
check "fill"          '"ok":true'       fill "$D/a.hwpx" --set "name=Alex" --out "$D/b.hwpx" --json
check "read filled"   'Alex'            read "$D/b.hwpx" --json
check "export hwp"    '"ok":true'       export "$D/b.hwpx" --out "$D/b.hwp" --json
check "read hwp"      'Second line'     read "$D/b.hwp" --json
check "export hml"    '"ok":true'       export "$D/b.hwpx" --out "$D/b.hml" --json
check "layout"        '"pages"'         layout "$D/b.hwpx" --json

check "export pdf"    '"format":"pdf"'  export "$D/b.hwpx" --out "$D/b.pdf" --json
check "export png"    '"format":"png"'  export "$D/b.hwpx" --out "$D/b.png" --dpi 72 --json
if [ "$(head -c 5 "$D/b.pdf" 2>/dev/null)" = "%PDF-" ]; then echo "[PASS] pdf file"; else echo "[FAIL] pdf file missing or not a PDF"; FAIL=1; fi
if [ "$(head -c 4 "$D/b.png" 2>/dev/null | tail -c 3)" = "PNG" ]; then echo "[PASS] png file"; else echo "[FAIL] png file missing or not a PNG"; FAIL=1; fi

# Refusals: error codes and exit codes are the same on every system.
check_fail "missing file"        3 'E_FILE_NOT_FOUND' read "$D/missing.hwpx" --json
check_fail "bad export format"   1 'E_INVALID_OPTION' export "$D/b.hwpx" --out "$D/b.txt" --json
check_fail "unsupported command" 2 'E_UNSUPPORTED'    sign-stamp "$D/b.hwpx" --json
check_fail "NaN option"          1 'E_INVALID_OPTION' page-setup "$D/b.hwpx" --top NaN --json

# Detailed check of drawn output (reference pictures, PDF structure, fonts, text). Needs Python 3, which the
# arm64 QEMU container does not have.
PY=""
for p in python3 python; do
  if command -v "$p" >/dev/null 2>&1 && "$p" -c 'import sys; sys.exit(0 if sys.version_info[0] == 3 else 1)' >/dev/null 2>&1; then PY="$p"; break; fi
done
if [ -n "$PY" ]; then
  case "$B" in /*|[A-Za-z]:*) BA="$B" ;; *) BA="$PWD/$B" ;; esac
  BA="$(native_path "$BA")"
  ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
  if (cd "$ROOT" && PYTHONUTF8=1 "$PY" tests/render_check.py "$BA" "tests/tmp/smoke-render"); then echo "[PASS] render check"; else echo "[FAIL] render check"; FAIL=1; fi
else
  echo "note: Python 3 not found; skipping the detailed render check."
fi

if [ "$FAIL" = "0" ]; then echo "smoke: all passed"; else echo "smoke: FAILED"; exit 1; fi
