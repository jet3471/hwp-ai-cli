#!/usr/bin/env bash
# Example 1: Create a notice document (.hwpx) with a table and a footnote, then export to .hwp.
# Usage: bash examples/basic-notice.sh [hwp-ai-path] [output.hwpx]
set -euo pipefail

H="${1:-./bin/hwp-ai}"
OUT="${2:-/tmp/notice-demo.hwpx}"
OUT_HWP="${OUT%.hwpx}.hwp"
rm -f "$OUT" "$OUT_HWP"

# 1. Create document and configure page setup and header/footer
"$H" create "$OUT" --text "2026년 상반기 정기 모임 안내
회원 여러분의 참석을 부탁드립니다." --table "일시|장소|대상
2026. 5. 10. 14:00|대회의실|전 회원"
"$H" page-setup "$OUT" --paper A4 --orientation portrait --preset default
"$H" header-footer "$OUT" --header "정기 모임 안내문" --page-number bottom-center

# 2. Format title paragraph and style table
"$H" format "$OUT" --match "2026년 상반기 정기 모임 안내" --font "함초롬돋움" --size 18 --bold --align center --space-after 10
"$H" style-table "$OUT" --preset official

# 3. Insert paragraph, replace text, and add a footnote
"$H" insert-text "$OUT" --text "문의처: 사무국" --after "회원 여러분의 참석을 부탁드립니다."
"$H" replace "$OUT" --old "대회의실" --new "본관 3층 대회의실"
"$H" footnote "$OUT" --text "주차권은 안내 데스크에서 배부합니다."

# 4. Export to .hwp and print document content and statistics
"$H" export "$OUT" --out "$OUT_HWP"
echo "--- Document Content (read) ---"
"$H" read "$OUT"
echo "--- Document Statistics (stats) ---"
"$H" stats "$OUT"
