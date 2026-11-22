# hwp-ai-cli

[English](README.md) | **한국어**

AI 앱(Claude, Cursor, Codex 등)에게 말로 부탁하기만 하면 한글 문서(`.hwp`, `.hwpx`, `.hml`)를 만들고, 읽고, 고쳐 줍니다. 컴퓨터에 한글 프로그램이 깔려 있지 않아도 쓸 수 있고, 윈도우·맥·리눅스를 모두 지원합니다.

![Claude Code가 hwp-ai로 회의 안내문을 만드는 모습: 왼쪽 명령이 실행될 때마다 오른쪽 문서가 바뀝니다](docs/media/demo.webp)

실제 실행 기록을 바탕으로 만든 데모입니다. 왼쪽처럼 지시하면 오른쪽 문서가 만들어지고, 마지막 장면은 한글에서 그대로 연 화면입니다.

---

## 1. 다운로드 및 설치

내 컴퓨터에 맞는 파일을 눌러 바로 받으세요.

| 내 컴퓨터 | 다운로드 |
|---|---|
| **윈도우** (일반 윈도우 PC) | [`hwp-ai-win-x64.zip`](https://github.com/jet3471/hwp-ai-cli/releases/latest/download/hwp-ai-win-x64.zip) |
| **맥** (애플 실리콘 — M1 / M2 / M3 / M4) | [`hwp-ai-osx-arm64.tar.gz`](https://github.com/jet3471/hwp-ai-cli/releases/latest/download/hwp-ai-osx-arm64.tar.gz) |
| **맥** (구형 인텔 맥) | [`hwp-ai-osx-x64.tar.gz`](https://github.com/jet3471/hwp-ai-cli/releases/latest/download/hwp-ai-osx-x64.tar.gz) |
| **리눅스 / 윈도우 ARM64** | [전체 파일 목록 (Releases)](https://github.com/jet3471/hwp-ai-cli/releases/latest) |

1. 받은 압축 파일을 풀고 **`hwp-ai`를 더블클릭**합니다.
2. 설치 창이 나오면 내용을 확인하고 **설치**를 누릅니다.
   * 컴퓨터에 있는 AI 앱(**Claude Desktop, Cursor, Claude Code, Codex**)을 자동으로 찾아 연결합니다.
   * AI가 열어 볼 수 있는 폴더 범위도 이때 고릅니다(기본값: **문서** 폴더만).
3. 연결을 적용하려면 **AI 앱을 완전히 껐다가 다시 켭니다**(설치 마지막에 켜져 있는 앱을 다시 열어 드릴지 물어봅니다). 원하면 문서 폴더에 예시 `보고서.hwpx`를 만들어 바로 테스트해 줍니다.

> **처음 실행할 때 보안 경고가 뜰 수 있습니다** (아직 코드 서명 전)
> * **윈도우**: "Windows의 PC 보호" 창에서 **추가 정보** → **실행**
> * **맥**: 개발자를 확인할 수 없다고 나오면 **시스템 설정 → 개인정보 보호 및 보안** → **그래도 열기**를 누른 뒤 다시 더블클릭

나중에 허용 폴더를 바꾸려면 윈도우는 시작 메뉴에서 **hwp-ai 설정**을 열고, 맥·리눅스는 터미널에서 `hwp-ai setup`을 다시 실행하면 됩니다.

---

## 2. 이렇게 말해 보세요

연결이 끝나면 AI 앱 채팅창에 평소처럼 부탁하면 됩니다.

* "다음 주 화요일 오후 2시 팀 회의 안내문을 `회의안내.hwpx`로 만들어 줘. 일정은 표로 깔끔하게 넣어 줘."
* "`보고서.hwp` 읽고 핵심만 다섯 줄로 요약해 줘."
* "`신청서.hwpx`에 이름 홍길동, 부서 기획팀을 채워서 새 파일로 저장해 줘."
* "`공문.hwpx` 제목을 18pt 굵게 바꾸고 표는 파란색 스타일로 꾸며 줘."
* "`계획서.hwpx` 몇 쪽이야? 페이지 사이에서 잘리는 표가 있어?"
* "`예전문서.hwp`를 `.hwpx`로 바꾸고, `공문.hwpx`를 PDF나 그림(PNG)으로 저장해 줘."

PDF·PNG 저장도 한글 프로그램 없이 자체적으로 처리합니다. 컴퓨터에 없는 글꼴은 비슷한 오픈 글꼴로 대체해 그리므로 한글에서 본 모양과 조금 다를 수 있습니다.

---

## 3. 내 파일은 안전한가요?

* **100% 내 컴퓨터 안에서만 동작합니다.** 개발자 서버나 사용 통계(텔레메트리)가 없으며, `hwp-ai`가 외부 네트워크로 아무것도 보내지 않습니다.
* **허용한 폴더만 접근합니다.** 데스크톱 AI 앱은 설치할 때 고른 폴더 밖의 문서를 열 수 없습니다(단, 터미널에서 쓰는 도구는 명령줄 권한으로 직접 실행합니다).
* **AI 서비스 약관 참고:** AI가 문서에서 읽은 내용은 사용자가 연결한 AI 제공사(Anthropic, OpenAI 등)로 전달되며 해당 제공사의 약관이 적용됩니다.
* **면책 안내:** `hwp-ai`는 있는 그대로(AS-IS) 제공되며 보증하지 않습니다([MIT 라이선스](LICENSE)). 중요한 문서는 제출·서명 전에 한글 프로그램에서 한 번 더 확인하세요.

---

## 개발자용 안내

* **LLM 에이전트 & CLI 문서**: 에이전트 필독 [`AGENTS.md`](AGENTS.md) · [`docs/cli-reference.md`](docs/cli-reference.md) · [`docs/사용법.md`](docs/사용법.md)
* **전체 다운로드**: [GitHub Releases](https://github.com/jet3471/hwp-ai-cli/releases/latest) (6개 OS 빌드 + [`SHA256SUMS.txt`](https://github.com/jet3471/hwp-ai-cli/releases/latest/download/SHA256SUMS.txt))
* **프로젝트 문서**: [`CONTRIBUTING.md`](CONTRIBUTING.md) · [`SECURITY.md`](SECURITY.md) · [`CHANGELOG.md`](CHANGELOG.md) · [`THIRD-PARTY-NOTICES.txt`](THIRD-PARTY-NOTICES.txt)

<details>
<summary><b>전체 다운로드 표, 리눅스 설치 및 PATH 직접 사용</b></summary>

| 시스템 | 압축 파일 |
|---|---|
| 윈도우 x64 | [`hwp-ai-win-x64.zip`](https://github.com/jet3471/hwp-ai-cli/releases/latest/download/hwp-ai-win-x64.zip) |
| 윈도우 ARM64 | [`hwp-ai-win-arm64.zip`](https://github.com/jet3471/hwp-ai-cli/releases/latest/download/hwp-ai-win-arm64.zip) |
| 맥 애플 실리콘 (M1 이상) | [`hwp-ai-osx-arm64.tar.gz`](https://github.com/jet3471/hwp-ai-cli/releases/latest/download/hwp-ai-osx-arm64.tar.gz) |
| 맥 인텔 | [`hwp-ai-osx-x64.tar.gz`](https://github.com/jet3471/hwp-ai-cli/releases/latest/download/hwp-ai-osx-x64.tar.gz) |
| 리눅스 x64 | [`hwp-ai-linux-x64.tar.gz`](https://github.com/jet3471/hwp-ai-cli/releases/latest/download/hwp-ai-linux-x64.tar.gz) |
| 리눅스 ARM64 (라즈베리 파이 4/5 64비트, ARM 서버) | [`hwp-ai-linux-arm64.tar.gz`](https://github.com/jet3471/hwp-ai-cli/releases/latest/download/hwp-ai-linux-arm64.tar.gz) |

모든 압축 파일은 .NET 런타임 설치가 필요 없는 단일 실행 파일과 `LICENSE`, `NOTICE`, `THIRD-PARTY-NOTICES.txt`, `OFL-Nanum-fonts.txt`를 포함합니다. 체크섬: [`SHA256SUMS.txt`](https://github.com/jet3471/hwp-ai-cli/releases/latest/download/SHA256SUMS.txt).

리눅스 등 터미널 환경 설치:
```bash
tar -xzf hwp-ai-linux-x64.tar.gz && ./hwp-ai setup
```

설치 창 없이 쓰려면 `hwp-ai` 파일을 `PATH` 폴더에 두거나, 무인 설치로 `hwp-ai setup --yes`를 실행하세요.

</details>

<details>
<summary><b>명령줄(CLI) 및 MCP 서버 수동 설정</b></summary>

명령줄 직접 호출 (자동화·에이전트 호출 시 `--json` 권장):
```bash
hwp-ai create 안내.hwpx --text "회의 안내" --table "시간|안건\n14:00|개회" --json
hwp-ai read 안내.hwpx --json
```

MCP stdio 서버 수동 등록 예시:
```json
{ "mcpServers": { "hwp-ai": { "command": "hwp-ai", "args": ["mcp", "--root", "/path/to/documents"] } } }
```
`--root`로 지정한 폴더 밖(심볼릭 링크 포함)은 열지 않으며, MCP로 열 수 있는 형식은 `.hwpx`, `.hwp`, `.hml`, 내보내기는 `.hwpx`, `.hwp`, `.hml`, `.pdf`, `.png`로 제한됩니다. 자세한 도구 스펙은 [`AGENTS.md`](AGENTS.md) 및 [`docs/cli-reference.md`](docs/cli-reference.md#223b-mcp)를 참고하세요.

</details>

<details>
<summary><b>소스 빌드, 의존성 및 테스트 실행</b></summary>

소스 저장소에서 바로 설치 (리눅스·맥):
```bash
bash install.sh
```

.NET 8 SDK로 직접 단일 파일 빌드:
```bash
# <rid>: linux-x64, linux-arm64, win-x64, win-arm64, osx-arm64, osx-x64
dotnet publish src/HwpAi.Cli -c Release -r <rid> --self-contained true -p:PublishSingleFile=true -o publish/<rid>
```
다른 OS에서 크로스 빌드한 애플 실리콘용 바이너리는 맥에서 첫 실행 전 `codesign --force -s - hwp-ai` 서명이 필요합니다.

외부 의존성 및 글꼴:
* [`OpenMcdf`](https://github.com/openmcdf/openmcdf) `3.4.0` (`MPL-2.0`) — HWP 5.0 OLE 복합 문서 처리
* [`SkiaSharp`](https://github.com/mono/SkiaSharp) `3.119.2` (`MIT`) — PDF·PNG 렌더링
* 동봉 오픈 글꼴: 나눔명조, 나눔고딕 (`OFL-1.1`, [`src/HwpAi.Core/Render/Fonts/OFL.txt`](src/HwpAi.Core/Render/Fonts/OFL.txt))
* 글꼴 폭 측정: 런타임에 사용자 컴퓨터의 설치 글꼴 파일에서 직접 폭을 읽고, 미설치 시 `src/HwpAi.Core/Layout/FontMetrics.tsv`의 SIL OFL 글꼴 수치로 대체
* 전체 라이선스 고지: [`THIRD-PARTY-NOTICES.txt`](THIRD-PARTY-NOTICES.txt), [`NOTICE`](NOTICE)

테스트 및 CI (`.github/workflows/release.yml`):
```bash
bash tests/run.sh          # 전체 시험 (리눅스, WSL에서는 win-x64 교차 검증 포함)
bash tests/smoke.sh <bin>  # 단일 바이너리 빠른 점검 (모든 OS)
```
GitHub Actions CI가 6개 RID 빌드 후 리눅스 x64, 윈도우 x64, 맥 애플 실리콘(`macos-15`), 맥 인텔(`macos-15-intel`) 네이티브 테스트 및 리눅스 ARM64 QEMU 스모크 테스트를 실행합니다.

</details>

---

## 라이선스

[MIT 라이선스](LICENSE)를 따릅니다. 제3자 고지는 [`NOTICE`](NOTICE)를 참고하세요.

본 제품은 한글과컴퓨터의 한/글 문서 파일(.hwp) 공개 문서를 참고하여 개발하였습니다.

* "한컴오피스"와 "한글(HWP)"은 한글과컴퓨터의 등록 상표입니다. 이 프로젝트는 독립적인 오픈소스 프로젝트이며 한글과컴퓨터와 관련이 없고 보증을 받지 않았습니다.
