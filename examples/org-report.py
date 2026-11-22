"""Build an example annual organization activity report template using only the hwp-ai CLI.

Usage: python examples/org-report.py <hwp-ai-bin> <output.hwpx>
Structure: cover page, table of contents, founding purpose, chapter dividers, executive summary,
project reports, department reports, performance/budget tables, and appendix tables.
Styling: public-sector report conventions (page border, chapter divider bands, headline/serif fonts,
navy accent color, and tables with thick top/bottom borders and open left/right edges).
"""
import subprocess
import sys

H, F = sys.argv[1], sys.argv[2]
NAVY = "#1F3864"
LABEL = "#E9EDF4"   # label column background
HEAD = "#DCE3EE"    # table header row background
GRAY = "#595959"
LINE = "SOLID:0.12:#8C8C8C"   # inner grid border
EDGE = "SOLID:0.4:" + NAVY    # top and bottom table border
TITLE_FONT = "HY헤드라인M"
GOTHIC = "HY중고딕"
MYEONGJO = "휴먼명조"
E = "@_"  # empty-cell placeholder, cleared at the end
tables = []


def run(*args):
    r = subprocess.run([H, *args], stdin=subprocess.DEVNULL, capture_output=True, text=True, encoding="utf-8")
    if r.returncode != 0:
        sys.exit(f"Failed: {' '.join(args)}\n{r.stdout}{r.stderr}")
    return r.stdout


def para(text):
    run("insert-text", F, "--text", text)


def cell(idx, *opts):
    run("cli", "cell", F, "--table", str(idx), *opts)


def table(key, kind, rows, widths, heights, align="center"):
    """kind: kv=first column is label, grid=first row is header, box=text box, plain=custom."""
    run("cli", "set-table", F, "--new", "--rows", "\\n".join("|".join(r) for r in rows))
    idx = len(tables)
    tables.append(key)
    run("cli", "table-layout", F, "--table", str(idx), "--widths", ",".join(map(str, widths)),
        "--heights", ",".join(map(str, heights)), "--no-header", "--align", align)
    cell(idx, "--bg", "#FFFFFF", "--no-bold", "--size", "10.5", "--font", MYEONGJO, "--color", "#000000",
         "--align", "center", "--valign", "center", "--border", LINE)
    if kind == "plain":
        return idx
    # Official table style: thick navy top/bottom borders, no outer left/right borders
    cell(idx, "--outline", EDGE)
    cell(idx, "--col", "0", "--border-left", "none")
    cell(idx, "--col", str(len(widths) - 1), "--border-right", "none")
    if kind == "kv":
        cell(idx, "--col", "0", "--bg", LABEL, "--bold", "--font", GOTHIC, "--size", "10", "--color", NAVY)
        if len(widths) > 1:
            cell(idx, "--col", "1-%d" % (len(widths) - 1), "--align", "left")
    elif kind == "grid":
        cell(idx, "--row", "0", "--bg", HEAD, "--bold", "--font", GOTHIC, "--size", "10", "--color", NAVY,
             "--border-bottom", "SOLID:0.25:" + NAVY)
        if len(rows) > 1:
            cell(idx, "--row", "1", "--border-top", "SOLID:0.25:" + NAVY)
    elif kind == "box":
        cell(idx, "--align", "left", "--valign", "top", "--size", "11")
    return idx


def grid(header, n, first=None):
    rows = [header]
    for i in range(n):
        lead = first[i] if first and i < len(first) else E
        rows.append([lead] + [E] * (len(header) - 1))
    return rows


def divider(num, title, items):
    """Chapter divider page: chapter number, navy banner table, and section summary."""
    para(num)
    band = table("divider_" + num, "plain", [[title]], [120], [20])
    cell(band, "--bg", NAVY, "--color", "#FFFFFF", "--font", TITLE_FONT, "--size", "24", "--border", "SOLID:0.12:" + NAVY)
    para(items)


# ---------- Page setup ----------
run("cli", "create", F, "--table", "문서번호|@문서번호")
tables.append("doc_no")
run("cli", "page-setup", F, "--paper", "A4", "--orientation", "portrait", "--top", "16", "--bottom", "14",
    "--left", "22", "--right", "22", "--header", "11", "--footer", "10")
run("cli", "page-border", F, "--type", "THICK_SLIM", "--width", "0.7", "--color", NAVY, "--offset", "11",
    "--from", "paper", "--header-inside", "--footer-inside")
run("cli", "header-footer", F, "--header", "○○청년교류회 활동보고서", "--header-align", "right",
    "--header-line", "SOLID:0.25:" + NAVY, "--page-number", "bottom-center", "--hide-first")
run("cli", "table-layout", F, "--table", "0", "--widths", "20,42", "--heights", "7", "--align", "left", "--no-header")
cell(0, "--bg", "#FFFFFF", "--no-bold", "--size", "9", "--font", GOTHIC, "--align", "left", "--border", LINE)
cell(0, "--col", "0", "--bg", LABEL, "--bold", "--color", NAVY, "--align", "center")

# ---------- Cover page ----------
title = table("title", "plain", [["@보고연도"], ["활 동 보 고 서"], ["Annual Activity Report"]], [150], [14, 28, 10])
cell(title, "--border", "none")
cell(title, "--row", "0", "--border-top", "THICK_SLIM:1.0:" + NAVY, "--font", TITLE_FONT, "--size", "18", "--color", NAVY)
cell(title, "--row", "1", "--font", TITLE_FONT, "--size", "36")
cell(title, "--row", "2", "--border-bottom", "SLIM_THICK:1.0:" + NAVY, "--font", GOTHIC, "--size", "11", "--color", GRAY)
para("제 출 처 :  @제출처")
para("제 출 일 :  @제출일")
table("org_info", "kv", [
    ["단 체 명", "○○청년교류회"],
    ["대 표 자", "@대표자"],
    ["소 재 지", "@소재지"],
    ["연 락 처", "@연락처"],
    ["고유번호", "@고유번호"],
    ["보고 기간", "@보고기간"],
], [32, 108], [9] * 6)
para("○○청년교류회")
para("Example Youth Exchange Club")

# ---------- Table of contents ----------
para("목      차")
toc = table("toc", "plain", [
    ["제1장", "전체 총괄", "들어가며, 주요 성과 요약, 다음 연도를 향해"],
    ["제2장", "주요 사업 실적", "사업별 추진 실적, 개요, 일정, 참가자, 만족도"],
    ["제3장", "부서별 활동", "부서별 목표, 조직, 추진 실적, 향후 계획"],
    ["제4장", "성과 지표 및 예산 집행", "성과 지표, 예산 집행 현황, 재원별 현황"],
    ["제5장", "참고 자료", "임원 및 회원 현황, 활동 일지, 증빙 자료"],
], [18, 62, 86], [16] * 5)
cell(toc, "--border", "DOT:0.12:#8C8C8C")
cell(toc, "--outline", EDGE)
cell(toc, "--col", "0", "--border-left", "none")
cell(toc, "--col", "2", "--border-right", "none")
cell(toc, "--col", "0", "--bg", NAVY, "--color", "#FFFFFF", "--font", TITLE_FONT, "--size", "12",
     "--border-right", "SOLID:0.12:" + NAVY)
cell(toc, "--col", "1", "--font", TITLE_FONT, "--size", "13", "--align", "left")
cell(toc, "--col", "2", "--font", MYEONGJO, "--size", "10", "--color", GRAY, "--align", "left")

# ---------- Founding purpose ----------
para("단 체 설 립 목 적")
para("○○청년교류회 정관 제2조")
purpose = table("purpose", "plain", [["@설립목적"]], [150], [175])
cell(purpose, "--border", "DOUBLE_SLIM:0.5:" + NAVY, "--align", "left", "--valign", "top", "--size", "13")

# ---------- Chapter I: Executive Summary ----------
divider("제 1 장", "전 체 총 괄", "들어가며  /  주요 성과 요약  /  다음 연도를 향해")
para("□ 들어가며")
table("intro", "box", [["@총괄_들어가며"]], [166], [78])
para("□ 주요 성과 요약")
table("summary", "grid", grid(["번호", "사업명", "주요 성과", "비고"], 5, ["1", "2", "3", "4", "5"]),
      [14, 46, 86, 20], [9] * 6)
para("□ 다음 연도를 향해")
table("next_year", "box", [["@총괄_다음연도"]], [166], [62])

# ---------- Chapter II: Key Project Results ----------
divider("제 2 장", "주 요 사 업 실 적", "사업별 추진 내용과 결과  /  사업 개요  /  일정  /  참가자  /  만족도")
para("① @사업1_명")
table("proj_report", "kv", [
    ["배경 및 취지", "@사업1_배경"],
    ["목    표", "@사업1_목표"],
    ["추진 내용", "@사업1_내용"],
    ["추진 결과", "@사업1_결과"],
    ["향후 계획", "@사업1_향후"],
], [30, 136], [32, 24, 52, 44, 28])
para("□ 사업 개요")
table("proj_overview", "kv", [[k, E] for k in ["사 업 명", "일    정", "장    소", "대    상", "참가 인원", "주최 및 주관", "협력 기관", "소요 예산"]],
      [30, 136], [7] * 8)
para("□ 세부 일정")
table("schedule", "grid", grid(["일자", "시간", "내용", "장소"], 4), [25, 30, 76, 35], [8] * 5)
para("□ 참가자 현황")
table("participants", "grid", grid(["구분", "19~24세", "25~29세", "30~34세", "35세 이상", "계"], 3, ["남", "여", "계"]),
      [30, 27, 27, 27, 28, 27], [8] * 4)
para("□ 만족도 조사 결과")
table("satisfaction", "grid", grid(["문항", "매우 만족", "만족", "보통", "불만족", "매우 불만족", "평균(5점)"], 4,
                           ["전반적 만족도", "프로그램 구성", "운영 및 진행", "재참여 의향"]),
      [38, 22, 20, 20, 22, 23, 21], [8] * 5)
para("※ 응답자 수 :      명 (응답률      %)")
para("※ 사업이 더 있으면 ① 제목부터 만족도 표까지 복사해 ②, ③으로 이어 씁니다.")

# ---------- Chapter III: Department Activities ----------
divider("제 3 장", "부 서 별 활 동", "부서별 목표  /  조직  /  추진 실적  /  향후 계획")
para("○ 부서명 : @부서1_명")
table("dept", "kv", [
    ["연간 목표", E],
    ["담당 사업", E],
    ["조직 체계", "부서장 :              차장 :              부원 :"],
    ["추진 실적", E],
    ["향후 계획", E],
], [30, 136], [22, 16, 10, 62, 30])
para("※ 부서가 더 있으면 부서명과 표를 복사해 이어 씁니다.")

# ---------- Chapter IV: KPIs and Budget Execution ----------
divider("제 4 장", "성 과 지 표 및 예 산 집 행", "성과 지표  /  예산 집행 현황  /  재원별 현황")
para("□ 성과 지표")
table("kpi", "grid", grid(["성과 지표", "목표", "실적", "달성률(%)", "비고"], 5), [50, 28, 28, 25, 35], [9] * 6)
para("□ 예산 집행 현황")
budget = table("budget", "grid", grid(["비목", "예산액(원)", "집행액(원)", "집행률(%)", "비고"], 5,
                                  ["사업비", "운영비", "홍보비", "기타", "합계"]), [35, 34, 34, 25, 38], [9] * 6)
cell(budget, "--row", "5", "--bg", LABEL, "--bold", "--border-top", "SOLID:0.25:" + NAVY)
cell(budget, "--row", "4", "--border-bottom", "SOLID:0.25:" + NAVY)
para("□ 재원별 현황")
fund = table("funding", "grid", grid(["재원", "금액(원)", "비율(%)", "비고"], 5,
                                ["자체 회비", "보조금", "후원금", "기타", "합계"]), [40, 45, 30, 51], [9] * 6)
cell(fund, "--row", "5", "--bg", LABEL, "--bold", "--border-top", "SOLID:0.25:" + NAVY)
cell(fund, "--row", "4", "--border-bottom", "SOLID:0.25:" + NAVY)
para("※ 보조금 사업은 기관이 정한 정산 서식을 따로 붙입니다.")

# ---------- Chapter V: Appendix ----------
divider("제 5 장", "참 고 자 료", "임원 및 회원 현황  /  주요 활동 일지  /  증빙 자료 목록")
para("□ 임원 현황")
table("officers", "grid", grid(["직위", "성명", "담당 업무", "임기"], 7, ["대표", "부대표", "사무국장"]),
      [30, 30, 66, 40], [8] * 8)
para("□ 회원 현황 (기준일 : @회원기준일)")
table("members", "grid", grid(["구분", "총원", "19~24세", "25~29세", "30~34세", "35세 이상"], 1, ["회원 수"]),
      [30, 27, 27, 27, 27, 28], [9] * 2)
para("□ 주요 활동 일지")
table("log", "grid", grid(["월", "일", "활동 내용", "비고"], 12), [15, 15, 101, 35], [8] * 13)
para("□ 증빙 자료 목록")
table("evidence", "grid", grid(["번호", "자료명", "비고"], 5, ["1", "2", "3", "4", "5"]), [15, 111, 40], [8] * 6)
para("위와 같이 @보고연도 활동 결과를 보고합니다.")
para("@제출일")
para("○○청년교류회 대표  @대표자  (직인)")
para("@제출처 귀하")

# ---------- Paragraph formatting ----------
run("cli", "format", F, "--font", MYEONGJO, "--size", "11", "--align", "left", "--line-spacing", "160",
    "--space-before", "0", "--space-after", "0")
# When a substring matches multiple rules, later rules override earlier ones.
fmt = [
    ("@제출일", ["--size", "13", "--align", "center", "--space-after", "16"]),
    ("제 출 처 : ", ["--font", MYEONGJO, "--size", "14", "--align", "center", "--space-before", "48", "--space-after", "6"]),
    ("제 출 일 : ", ["--font", MYEONGJO, "--size", "14", "--align", "center", "--space-after", "40"]),
    ("○○청년교류회", ["--font", TITLE_FONT, "--size", "22", "--color", NAVY, "--align", "center", "--space-before", "40"]),
    ("Example Youth Exchange", ["--font", GOTHIC, "--size", "11", "--color", GRAY, "--align", "center"]),
    ("목      차", ["--font", TITLE_FONT, "--size", "24", "--align", "center", "--space-before", "40",
                  "--space-after", "30", "--page-break-before"]),
    ("단 체 설 립 목 적", ["--font", TITLE_FONT, "--size", "22", "--align", "center", "--space-before", "16",
                       "--space-after", "4", "--page-break-before"]),
    ("정관 제2조", ["--font", GOTHIC, "--size", "11", "--color", GRAY, "--align", "center", "--space-after", "14"]),
    ("□ ", ["--font", TITLE_FONT, "--size", "13", "--color", NAVY, "--space-before", "12", "--space-after", "5"]),
    ("① ", ["--font", TITLE_FONT, "--size", "16", "--color", "#000000", "--space-after", "8", "--page-break-before"]),
    ("○ ", ["--font", TITLE_FONT, "--size", "14", "--space-after", "6", "--page-break-before"]),
    # Note lines containing "①" are reset here so they do not inherit the heading page break.
    ("※ ", ["--font", MYEONGJO, "--size", "9.5", "--color", GRAY, "--space-before", "3", "--space-after", "0",
            "--no-page-break-before"]),
    ("위와 같이", ["--size", "14", "--align", "center", "--space-before", "36", "--space-after", "12"]),
    ("(직인)", ["--font", TITLE_FONT, "--size", "16", "--color", "#000000", "--align", "center", "--space-after", "20"]),
    ("@제출처 귀하", ["--font", TITLE_FONT, "--size", "15", "--align", "left"]),
]
for match, opts in fmt:
    run("cli", "format", F, "--match", match, *opts)
# Chapter divider paragraphs
for n in range(1, 6):
    run("cli", "format", F, "--match", "제 %d 장" % n, "--font", TITLE_FONT, "--size", "26", "--color", NAVY,
        "--align", "center", "--space-before", "210", "--space-after", "16", "--page-break-before")
run("cli", "format", F, "--match", "  /  ", "--font", GOTHIC, "--size", "11", "--color", GRAY,
    "--align", "center", "--space-before", "12")
# Start the first heading after each chapter divider on a new page
for first in ["□ 들어가며", "□ 성과 지표", "□ 임원 현황", "□ 사업 개요", "□ 증빙 자료 목록"]:
    run("cli", "format", F, "--match", first, "--page-break-before", "--space-before", "0")

# ---------- Clear empty-cell placeholders ----------
run("replace", F, "--old", E, "--new", "")

# ---------- Click-here fields ----------
fields = [
    ("@문서번호", "EX-2026-000", False),
    ("@보고연도", "2026년도", True),
    ("@제출처", "제출 기관명 (예: ○○시 청년정책과)", True),
    ("@제출일", "2026. 00. 00.", True),
    ("@대표자", "대표자 성명", True),
    ("@소재지", "단체 주소", False),
    ("@연락처", "전화, 이메일", False),
    ("@고유번호", "비영리단체 고유번호", False),
    ("@보고기간", "2026. 1. 1. ~ 2026. 12. 31.", False),
    ("@설립목적", "정관에 적힌 단체 설립 목적과 주요 사업을 적습니다.", False),
    ("@총괄_들어가며", "한 해의 운영 방향, 여건 변화, 주요 활동 흐름을 요약합니다.", False),
    ("@총괄_다음연도", "올해 드러난 과제와 다음 연도 운영 방향을 적습니다.", False),
    ("@사업1_명", "사업명", False),
    ("@사업1_배경", "사업을 하게 된 배경과 필요성을 적습니다.", False),
    ("@사업1_목표", "사업 목표를 번호를 붙여 적습니다.", False),
    ("@사업1_내용", "무엇을 언제 어떻게 했는지 적습니다.", False),
    ("@사업1_결과", "수치와 참가자 반응 등 확인된 결과를 적습니다.", False),
    ("@사업1_향후", "드러난 과제와 다음 계획을 적습니다.", False),
    ("@부서1_명", "부서명", False),
    ("@회원기준일", "2026. 00. 00.", False),
]
for match, direction, all_ in fields:
    args = ["cli", "field", F, "--match", match, "--direction", direction]
    if all_:
        args.append("--all")
    run(*args)
print(run("cli", "fields", F))
print("Tables:", len(tables))
