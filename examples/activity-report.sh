# Build an example activity report template using only the hwp-ai CLI (including click-here fields).
# Usage: bash examples/activity-report.sh <hwp-ai-bin> <output.hwpx>
set -e
H="$1"
F="$2"
rm -f "$F"
LABEL="#EEF3F8"
NAVY="#1F4E79"

# 0. Page setup and top-left document number table
"$H" cli create "$F" --table "문서번호|@문서번호"
"$H" cli page-setup "$F" --paper A4 --orientation portrait --top 12 --bottom 10 --left 20 --right 20 --header 8 --footer 8
"$H" cli header-footer "$F" --footer "○○청년교류회" --page-number none

# 1. Title and body skeleton
"$H" insert-text "$F" --text "활 동 보 고 서"
"$H" insert-text "$F" --text "○○청년교류회 Example Youth Exchange Club"
"$H" insert-text "$F" --text "1. 행사 정보"
"$H" cli set-table "$F" --new --rows "행사명|@행사명||\n행사일자|@행사일자|행사장소|@행사장소\n주관|@주관|제출기한|@제출기한"
"$H" cli merge-cells "$F" --table 1 --r1 0 --c1 1 --r2 0 --c2 3
"$H" insert-text "$F" --text "2. 작성자 정보"
"$H" cli set-table "$F" --new --rows "성명|@성명|소속단|@소속단"
"$H" insert-text "$F" --text "3. 활동 내용"
"$H" cli set-table "$F" --new --rows "활동 개요|@활동개요\n주요 활동|@주요활동\n성과 및 소감|@성과및소감\n건의 사항|@건의사항"
"$H" insert-text "$F" --text "4. 활동 사진"
"$H" cli set-table "$F" --new --rows "@빈칸|@빈칸\n@사진설명1|@사진설명2\n@빈칸|@빈칸\n@사진설명3|@사진설명4"
"$H" insert-text "$F" --text "위와 같이 활동 결과를 보고합니다."
"$H" insert-text "$F" --text "2026년        월        일"
"$H" insert-text "$F" --text "작성자 :                              (서명)"
"$H" insert-text "$F" --text "○○청년교류회 귀중"
"$H" insert-text "$F" --text "※ 안내문이 보이는 칸(누름틀)을 누르면 바로 입력할 수 있으며 안내문은 인쇄되지 않습니다. 사진은 4매 이내로 넣고 제출기한까지 담당자에게 제출해 주세요."

# 2. Table styling: official preset, dimensions, cell background, and alignment
"$H" cli style-table "$F" --preset official
"$H" cli table-layout "$F" --table 0 --widths "20,45" --heights "7" --align left --no-header
"$H" cli table-layout "$F" --table 1 --widths "28,57,28,57" --heights "9,9,9" --no-header
"$H" cli table-layout "$F" --table 2 --widths "28,57,28,57" --heights "10" --no-header
"$H" cli table-layout "$F" --table 3 --widths "28,142" --heights "30,54,40,20" --no-header
"$H" cli table-layout "$F" --table 4 --widths "85,85" --heights "62,8,62,8" --no-header
for t in 0 1 2 3 4; do "$H" cli cell "$F" --table $t --row "*" --col "*" --bg "#FFFFFF" --no-bold --size 10 --font "함초롬돋움" --align left --valign center; done
"$H" cli cell "$F" --table 0 --col 0 --bg "$LABEL" --bold --align center --size 9
"$H" cli cell "$F" --table 0 --col 1 --size 9
"$H" cli cell "$F" --table 1 --col "0,2" --bg "$LABEL" --bold --align center
"$H" cli cell "$F" --table 2 --col "0,2" --bg "$LABEL" --bold --align center
"$H" cli cell "$F" --table 3 --col 0 --bg "$LABEL" --bold --align center
"$H" cli cell "$F" --table 3 --col 1 --valign top
"$H" cli cell "$F" --table 4 --row "0,2" --text "" --align center
"$H" cli cell "$F" --table 4 --row "1,3" --size 9

# 3. Paragraph formatting
"$H" cli format "$F" --font "함초롬돋움" --size 10 --align left --line-spacing 160 --space-before 0 --space-after 0
"$H" cli format "$F" --match "활 동 보 고 서" --size 22 --bold --align center --space-before 8 --space-after 2
"$H" cli format "$F" --match "Example Youth Exchange" --size 10 --color "#666666" --align center --space-after 10
"$H" cli format "$F" --match ". 행사 정보" --size 12 --bold --color "$NAVY" --space-before 4 --space-after 2
"$H" cli format "$F" --match ". 작성자 정보" --size 12 --bold --color "$NAVY" --space-before 8 --space-after 2
"$H" cli format "$F" --match ". 활동 내용" --size 12 --bold --color "$NAVY" --space-before 8 --space-after 2
"$H" cli format "$F" --match ". 활동 사진" --size 12 --bold --color "$NAVY" --space-before 0 --space-after 2 --page-break-before
"$H" cli format "$F" --match "위와 같이" --size 11 --align center --space-before 14 --space-after 6
"$H" cli format "$F" --match "2026년" --size 11 --align center --space-after 8
"$H" cli format "$F" --match "작성자 :" --size 11 --align right --space-after 10
"$H" cli format "$F" --match "귀중" --size 15 --bold --align center --space-after 10
"$H" cli format "$F" --match "※" --size 8.5 --color "#666666"

# 4. Click-here fields: administrator fields filled before distribution
"$H" cli field "$F" --match "@문서번호" --direction "EX-2026-000"
"$H" cli field "$F" --match "@행사명" --direction "행사명 (관리자 입력)"
"$H" cli field "$F" --match "@행사일자" --direction "2026. 00. 00.(요일)"
"$H" cli field "$F" --match "@행사장소" --direction "행사 장소"
"$H" cli field "$F" --match "@주관" --direction "주관 부서 또는 지부"
"$H" cli field "$F" --match "@제출기한" --direction "2026. 00. 00.까지"
# Fields filled by the report author
"$H" cli field "$F" --match "@성명" --direction "이름을 입력하세요" --help-text "작성자 입력"
"$H" cli field "$F" --match "@소속단" --direction "예: 경남지부 국제교류단" --help-text "작성자 입력"
"$H" cli field "$F" --match "@활동개요" --direction "행사 목적과 본인이 맡은 역할을 2~3줄로 적어 주세요." --help-text "작성자 입력"
"$H" cli field "$F" --match "@주요활동" --direction "시간 순서대로 한 일을 적어 주세요. (예: 10:00 참가자 등록 안내, 13:00 분임 토의 진행)" --help-text "작성자 입력"
"$H" cli field "$F" --match "@성과및소감" --direction "활동으로 얻은 성과와 배우거나 느낀 점을 적어 주세요." --help-text "작성자 입력"
"$H" cli field "$F" --match "@건의사항" --direction "다음 행사에 바라는 점이 있으면 적어 주세요. (없으면 '없음')" --help-text "작성자 입력"
"$H" cli field "$F" --match "@사진설명1" --direction "사진 1 설명" --help-text "작성자 입력"
"$H" cli field "$F" --match "@사진설명2" --direction "사진 2 설명" --help-text "작성자 입력"
"$H" cli field "$F" --match "@사진설명3" --direction "사진 3 설명" --help-text "작성자 입력"
"$H" cli field "$F" --match "@사진설명4" --direction "사진 4 설명" --help-text "작성자 입력"

"$H" cli fields "$F"
