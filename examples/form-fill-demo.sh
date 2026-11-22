#!/usr/bin/env bash
# Example 2: Build an application form (.hwpx) with click-here fields and fill values into a copy.
# Usage: bash examples/form-fill-demo.sh [hwp-ai-path] [form-output.hwpx]
set -euo pipefail

H="${1:-./bin/hwp-ai}"
FORM="${2:-/tmp/application-form.hwpx}"
FILLED="${FORM%.hwpx}-filled.hwpx"
rm -f "$FORM" "$FILLED"

# 1. Create form document with @placeholder markers in the table
"$H" create "$FORM" --text "참 가 신 청 서" --table "성명|@이름
소속|@소속
연락처|@연락처"
"$H" format "$FORM" --match "참 가 신 청 서" --size 20 --bold --align center --space-after 12
"$H" table-layout "$FORM" --table 0 --widths "35,125" --heights "10,10,10" --align center --no-header
"$H" cell "$FORM" --table 0 --col 0 --bg "#EEF3F8" --bold --align center
"$H" cell "$FORM" --table 0 --col 1 --align left

# 2. Convert placeholder markers into HWP click-here fields
"$H" field "$FORM" --match "@이름" --name "성명" --direction "이름을 입력하세요"
"$H" field "$FORM" --match "@소속" --name "소속" --direction "소속 기관이나 학과를 입력하세요"
"$H" field "$FORM" --match "@연락처" --name "연락처" --direction "휴대전화 번호를 입력하세요"

echo "--- Form Fields (fields) ---"
"$H" fields "$FORM"

# 3. Fill field values and save to a new file
"$H" fill "$FORM" --out "$FILLED" --set "성명=김민수" --set "소속=정보통신공학과" --set "연락처=010-0000-0000"

echo "--- Filled Fields (fields) ---"
"$H" fields "$FILLED"
