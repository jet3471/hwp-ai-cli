# hwp-ai-cli

**English** | [한국어](README.ko.md)

Make, read, and edit Korean Hangul documents (`.hwp`, `.hwpx`, `.hml`) just by asking your AI app (Claude, Cursor, Codex, etc.). Hangul does not need to be installed on your computer. Works on Windows, Mac, and Linux.

![Claude Code makes a meeting notice with hwp-ai: each command on the left changes the page on the right](docs/media/demo.webp)

Real-workflow demo: asking an AI to create and format a meeting notice, then opening the result in Hangul.

---

## 1. Download & Install

Click the download for your computer:

| Your Computer | Download |
|---|---|
| **Windows** (most Windows PCs) | [`hwp-ai-win-x64.zip`](https://github.com/jet3471/hwp-ai-cli/releases/latest/download/hwp-ai-win-x64.zip) |
| **Mac** (Apple Silicon — M1 / M2 / M3 / M4) | [`hwp-ai-osx-arm64.tar.gz`](https://github.com/jet3471/hwp-ai-cli/releases/latest/download/hwp-ai-osx-arm64.tar.gz) |
| **Mac** (older Intel Mac) | [`hwp-ai-osx-x64.tar.gz`](https://github.com/jet3471/hwp-ai-cli/releases/latest/download/hwp-ai-osx-x64.tar.gz) |
| **Linux / Windows ARM64** | [All downloads (Releases)](https://github.com/jet3471/hwp-ai-cli/releases/latest) |

1. **Unzip** the downloaded file and **double-click `hwp-ai`**.
2. Review the setup window and click **Install**.
   * Automatically connects to **Claude Desktop, Cursor, Claude Code, and Codex** on your PC.
   * Lets you choose which folders the AI may open (default: **Documents** folder only).
3. **Quit and reopen your AI app** so it picks up `hwp-ai` (setup offers to restart open desktop apps for you). It also creates a sample `report.hwpx` and runs a quick check if Claude Code or Codex is installed.

> **First-run security notice** (not code-signed yet):
> * **Windows**: "Windows protected your PC" → **More info** → **Run anyway**.
> * **Mac**: If warned the developer cannot be verified, open **System Settings → Privacy & Security** → **Open Anyway**, then double-click again.

To change the allowed folder later, open **hwp-ai setup** from the Start menu (Windows) or run `hwp-ai setup` in Terminal (Mac/Linux).

---

## 2. Just Ask Your AI

Once connected, ask your AI app in everyday language:

* "Create `meeting.hwpx` for next Tuesday at 2 PM with an agenda table."
* "Read `report.hwp` and summarize it in five bullet points."
* "Fill in `form.hwpx` with Name: Jane Doe, Department: Planning, and save it as a new file."
* "Make the title in `notice.hwpx` 18 pt bold and give the table a blue style."
* "How many pages is `plan.hwpx`, and does any table split across pages?"
* "Convert `old.hwp` to `.hwpx`, or save `notice.hwpx` as a PDF / PNG image."

PDF and PNG export work even without Hangul installed. Fonts missing on your computer are replaced with open fonts at the same positions, so spacing may look slightly different from Hangul.

---

## 3. Privacy & Safety

* **Runs 100% locally on your computer.** No developer server, no telemetry, and nothing is sent over the network by `hwp-ai`.
* **Folder access limit.** Desktop AI apps connected through setup can only access the folder you approved (terminal agents run commands directly, outside this limit).
* **Your AI provider's terms apply.** Text your AI app reads from a document is sent to whichever AI service (Anthropic, OpenAI, etc.) you use.
* **Disclaimer:** `hwp-ai` is provided "as is", without warranty ([MIT License](LICENSE)). Check important documents in Hangul before submitting or signing them.

---

## For Developers

* **LLM Agents & CLI**: Read [`AGENTS.md`](AGENTS.md) first · [`docs/cli-reference.md`](docs/cli-reference.md) · [`docs/사용법.md`](docs/사용법.md)
* **All Downloads**: [GitHub Releases](https://github.com/jet3471/hwp-ai-cli/releases/latest) (6 platforms + [`SHA256SUMS.txt`](https://github.com/jet3471/hwp-ai-cli/releases/latest/download/SHA256SUMS.txt))
* **Project Docs**: [`CONTRIBUTING.md`](CONTRIBUTING.md) · [`SECURITY.md`](SECURITY.md) · [`CHANGELOG.md`](CHANGELOG.md) · [`THIRD-PARTY-NOTICES.txt`](THIRD-PARTY-NOTICES.txt)

<details>
<summary><b>All Downloads, Linux Setup &amp; PATH Usage</b></summary>

| System | Archive |
|---|---|
| Windows x64 | [`hwp-ai-win-x64.zip`](https://github.com/jet3471/hwp-ai-cli/releases/latest/download/hwp-ai-win-x64.zip) |
| Windows ARM64 | [`hwp-ai-win-arm64.zip`](https://github.com/jet3471/hwp-ai-cli/releases/latest/download/hwp-ai-win-arm64.zip) |
| macOS Apple Silicon (M1+) | [`hwp-ai-osx-arm64.tar.gz`](https://github.com/jet3471/hwp-ai-cli/releases/latest/download/hwp-ai-osx-arm64.tar.gz) |
| macOS Intel | [`hwp-ai-osx-x64.tar.gz`](https://github.com/jet3471/hwp-ai-cli/releases/latest/download/hwp-ai-osx-x64.tar.gz) |
| Linux x64 | [`hwp-ai-linux-x64.tar.gz`](https://github.com/jet3471/hwp-ai-cli/releases/latest/download/hwp-ai-linux-x64.tar.gz) |
| Linux ARM64 (Raspberry Pi 4/5 64-bit, ARM servers) | [`hwp-ai-linux-arm64.tar.gz`](https://github.com/jet3471/hwp-ai-cli/releases/latest/download/hwp-ai-linux-arm64.tar.gz) |

Each archive contains a single self-contained executable (no .NET runtime needed) along with `LICENSE`, `NOTICE`, `THIRD-PARTY-NOTICES.txt`, and `OFL-Nanum-fonts.txt`. Checksums: [`SHA256SUMS.txt`](https://github.com/jet3471/hwp-ai-cli/releases/latest/download/SHA256SUMS.txt).

On Linux (or headless terminals):
```bash
tar -xzf hwp-ai-linux-x64.tar.gz && ./hwp-ai setup
```

To skip the setup wizard, place `hwp-ai` in any directory on your `PATH`, or run `hwp-ai setup --yes` for non-interactive installation.

</details>

<details>
<summary><b>CLI &amp; Manual MCP Server Setup</b></summary>

Direct CLI usage (always include `--json` for structured output):
```bash
hwp-ai create notice.hwpx --text "Meeting notice" --table "Time|Topic\n14:00|Kickoff" --json
hwp-ai read notice.hwpx --json
```

Manual MCP stdio server configuration for any MCP client:
```json
{ "mcpServers": { "hwp-ai": { "command": "hwp-ai", "args": ["mcp", "--root", "/path/to/documents"] } } }
```
`--root` confines the server to one directory (including symlink resolution checks). Over MCP, only `.hwpx`, `.hwp`, and `.hml` files may be opened, and `hwp_export` writes `.hwpx`, `.hwp`, `.hml`, `.pdf`, and `.png`. See [`AGENTS.md`](AGENTS.md) and [`docs/cli-reference.md`](docs/cli-reference.md#223b-mcp).

</details>

<details>
<summary><b>Build from Source, Dependencies &amp; Tests</b></summary>

Install from a source checkout (Linux / macOS):
```bash
bash install.sh
```

Build single-file self-contained binaries with the .NET 8 SDK:
```bash
# <rid>: linux-x64, linux-arm64, win-x64, win-arm64, osx-arm64, osx-x64
dotnet publish src/HwpAi.Cli -c Release -r <rid> --self-contained true -p:PublishSingleFile=true -o publish/<rid>
```
Cross-compiled macOS binaries need ad-hoc signing before first launch on Apple Silicon: `codesign --force -s - hwp-ai`.

Dependencies & fonts:
* [`OpenMcdf`](https://github.com/openmcdf/openmcdf) `3.4.0` (`MPL-2.0`) — HWP 5.0 OLE compound document streams
* [`SkiaSharp`](https://github.com/mono/SkiaSharp) `3.119.2` (`MIT`) — PDF and PNG rendering
* Bundled fallback fonts: Nanum Myeongjo & Nanum Gothic (`OFL-1.1`, [`src/HwpAi.Core/Render/Fonts/OFL.txt`](src/HwpAi.Core/Render/Fonts/OFL.txt))
* Font metrics: advance widths for installed fonts are read directly from local font files at runtime, falling back to the SIL OFL numbers in `src/HwpAi.Core/Layout/FontMetrics.tsv`
* Full notices: [`THIRD-PARTY-NOTICES.txt`](THIRD-PARTY-NOTICES.txt) and [`NOTICE`](NOTICE)

Tests & CI (`.github/workflows/release.yml`):
```bash
bash tests/run.sh          # full suite (Linux; also compares with win-x64 under WSL)
bash tests/smoke.sh <bin>  # quick check of one binary on any system
```
CI builds all 6 RIDs and runs native test suites on Linux x64, Windows x64, macOS Apple Silicon (`macos-15`), and macOS Intel (`macos-15-intel`), plus QEMU smoke tests for Linux ARM64.

</details>

---

## License

Licensed under the [MIT License](LICENSE). See also [`NOTICE`](NOTICE).

본 제품은 한글과컴퓨터의 한/글 문서 파일(.hwp) 공개 문서를 참고하여 개발하였습니다.

(This product was developed with reference to Hancom's public HWP document format specification; the sentence above is the attribution its terms require.)

* "한컴오피스" and "한글(HWP)" are registered trademarks of Hancom Inc. This project is independent and is not affiliated with or endorsed by Hancom Inc.
