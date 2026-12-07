# Changelog

All notable changes to `hwp-ai` are listed here. Dates are in KST.

## [0.4.1] - 2026-12-07

### Fixed
- **Backup preservation & non-destructive atomic commits (P1/P2)**: Saving `.hwpx`, `.hwp`, `.hml`, `.pdf`, or `.png` files no longer touches or deletes an existing `<file>.bak` file, and `AtomicFileCommit` never falls back to destructive in-place `File.Copy(..., overwrite: true)`. Cross-directory commits stage into a same-directory temp file first before atomic replacement (`File.Replace(..., null, true)` / same-directory `File.Move(..., overwrite: true)` on Windows; POSIX `rename(2)` on Linux/macOS), leaving existing targets untouched on failure.
- **Race-free `--no-overwrite` & MCP overwrite protection (P1)**: `AtomicFileCommit.Commit(..., allowOverwrite: false)` enforces overwrite refusal atomically in the kernel (POSIX `link(2)` with atomic `FileMode.CreateNew` fallback; Windows same-directory `MoveFileExW` without replace; dangling symlink detection), mapped to `HwpFileExistsException` -> `E_FILE_EXISTS` (exit code `3`). Wired across CLI `create`, `template`, `fill`, and `export` (including multi-page `.png` rollback of only newly committed pages on concurrent conflicts) as well as MCP `hwp_create`, `hwp_fill`, `hwp_export` (default `overwrite: false`), and `hwp_command` (`template` / `--out`).
- **HML document-order parsing & nested-table content-loss guard (P1/P2)**: `LoadHmlString` and `HmlTableParser` traverse HWPML XML in document order with nested-table depth handling (preserving `[paragraph, table, paragraph]` order across edits and round-trips) and record nested `<TABLE>` elements and unmodeled HWPML body elements so saves refuse with `E_CONTENT_LOSS` (exit code `4`) unless `--force` is passed (emitting `W_CONTENT_DROPPED`).
- **Core & CLI hardening**:
  - HWPX section parsing uses `XDocument` directly and verifies model-to-XML block binding before lossless save.
  - HWP 5.0 writes proper 16-byte inline TAB controls and preserves text after tabs; malformed/truncated HWP 5.0 records and non-HWP OLE containers fail with `E_INVALID_DOCUMENT`, and `PrvText`-only fallback loads cannot be saved over the original file.
  - `.hwpx`/`.hwp`/`.hml` extension whitelist is enforced in `SaveToFile` and CLI in-place commands (`E_INVALID_OPTION`).
  - Lossless multi-paragraph table cell `replace` preserves blank lines, whitespace changes, and `CLICK_HERE` fields while stripping invalid XML characters on every replace path and returning exact replacement counts.
  - `page-setup`, `columns`, `header-footer`, `footnote`, and `set-table` now require an existing file (`E_FILE_NOT_FOUND`) instead of creating blank files.
  - Text file loading honors UTF-8/UTF-16/UTF-32 BOMs and XML `encoding="..."` declarations with strict UTF-8 fallback; `fill --from` supports explicit `--encoding` with `E_INVALID_OPTION` validation.
  - Strict validation added for `#RRGGBB` hex colors (rejecting trailing newlines), alignments, `--page-number`, `--num-format`, `columns --count` (`1..4`), and `--orientation`.
  - Targeted `replace --nth` and `sign-image` match across adjacent `<hp:run>` nodes within a paragraph without bridging across `<hp:lineBreak/>` or `<hp:tab/>`.
  - MCP child timeouts confirm process termination and cancel/drain stream readers; Windows `setup --root` trims trailing separators from non-root paths while `CmdArg` rejects unsafe trailing backslashes.

### Added
- **Public preservation test suite**: Added zero-PII realistic public Korean HWPX form/report fixtures (`tests/fixtures/public-forms/`) and `tests/preservation_check.py`, verifying before/after style, `header.xml` append-only integrity, stored `linesegarray`, `BinData`, and unmodeled object preservation (`hp:rect`, `hp:drawText`, `hp:pic`, `hp:equation`, `hp:line`, `hp:ellipse`, `hp:container`, `hp:bookmark`) plus `.hwp`/`.hml` `E_CONTENT_LOSS` enforcement in public CI without requiring private `tests/corpus`.
- **Regression test suite & PR CI**: Added `tests/regression_check.py` (`.bak` preservation, `export --no-overwrite` including multi-page PNG, HML round-trip order, and core/CLI edge cases) and `.github/workflows/ci.yml` running Linux, Windows, and macOS checks on every PR.
- **CLI `--no-overwrite` on `create`, `template`, `fill`, and `export`**: Atomically refuses overwriting existing output targets (including dangling symlinks and all actual page files for multi-page PNG) with `E_FILE_EXISTS` (exit code `3`).

### Changed
- **Modular architecture refactoring**: Split the monolithic `HwpStandalone.cs`, `HwpStandaloneLossless.cs`, `HwpxRenderer.cs`, `HwpStandaloneProgram.cs`, `HwpMcpServer.cs`, and `HwpSetup.cs` into cohesive `Internal/`, `Document/`, `Lossless/`, `Targeted/`, `Render/`, `Commands/`, `Mcp/`, and `Setup/` modules while unifying ZIP/OLE/XML/JSON/atomic-commit primitives with zero public API changes.

## [0.4.0] - 2026-11-22

### Fixed
- `export` and `layout`: a paragraph stored at vertical position 0 right after a page-tall inline table (a table whose stored line is taller than the page body, drawn row by row across pages) was drawn on top of that table, and `layout` did not count its page. Both commands now remember where the table began on its last page, so a following paragraph stored at the same position starts a new page. `export` and `layout` agree on the page count and the page start paragraphs for such documents.

### Security
- Hardened the MCP server: every path option is scoped to `--root`, only document files (`.hwpx`, `.hwp`, `.hml`) are opened and exports are limited to `.hwpx`, `.hwp`, `.hml`, `.pdf` and `.png`. `hwp_command` refuses `--force` inside `args` (use the `force` parameter) and refuses `--image`; `sign-image` is not offered through MCP.
- Security checks (`tests/security_check.py`) run in CI on Linux, macOS and Windows.

### Changed
- macOS: the setup window opens on a double-click from Finder and no longer takes over a normal terminal start.
- `install.sh` detects the system (Linux x64/arm64, macOS Apple Silicon/Intel), verifies `SHA256SUMS.txt` when it is present, and installs through a temporary file and an atomic move, so a symbolic link at the target is never overwritten.
- CI tests natively on three systems: Linux x64, Windows x64 (MCP, setup, drawing and security checks) and macOS Apple Silicon (`macos-15`) plus a security check on macOS Intel (`macos-15-intel`). `tests/setup_check.py` knows the macOS layout.
- Every release package now contains `LICENSE`, `NOTICE`, `THIRD-PARTY-NOTICES.txt` and `OFL-Nanum-fonts.txt`.
- `NOTICE` lists OpenMcdf 3.4.0 (MPL-2.0, unmodified, with its source commit), SkiaSharp 3.119.2 (MIT), Skia (BSD-3-Clause) and the .NET 8 runtime (MIT), and states that `FontMetrics.tsv` holds SIL OFL fallback advance-width numbers only while installed fonts are measured directly at runtime from local font files.
- `README.md` and `README.ko.md` gained "Where your data goes" and "Disclaimer" sections; `docs/사용법.md` describes `layout`, `sign-image` and the MCP limits; `CONTRIBUTING.md` lists the optional development tools `fontTools` and `pypdf`.
- The demo media was refreshed.

### Added
- `hwp-ai replace <file> --old ... --new ... --nth N` replaces only the Nth occurrence (document order, `.hwpx`), for forms with several identical lines such as signer lines. MCP `hwp_replace` takes `nth`.
- `hwp-ai sign-image <file.hwpx> --image <png|jpg> --match "<text>" [--nth N] [--width mm] [--front]` places a signature picture over the Nth occurrence of a text as a floating picture behind the text (no longer `E_UNSUPPORTED`). The picture is stored in `BinData/` and listed in `content.hpf`; the position comes from the stored line layout and font metrics (`positionEstimated` when there is none). Checked in Hangul 2024: opened, saved and printed to PDF with the picture over the seal mark of a Hangul-made form. Not offered through MCP yet (the image path would bypass the `--root` scope).

## [0.3.2] - 2026-11-17

### Changed
- `hwp-ai setup` ends by saying that the connected apps work only after a full restart, and asks (Y/N) whether to close the open desktop apps (Claude Desktop, Codex, Cursor) and open them again; Y does it. Terminal tools (Claude Code, Codex CLI) are never closed; the message says new windows pick up hwp-ai. With `--yes` or without a console nothing is closed.
- `hwp-ai setup` writes a sample report (`보고서.hwpx` on Korean systems, `report.hwpx` otherwise) into the document folder unless a file of that name exists, then sends "Read it and summarize" once to Claude Code (or Codex when Claude Code is not there) and shows the answer, so a first-time user sees hwp-ai work. It uses the person's AI usage once; `--yes`, tests and runs without a console only print the sentence to try.
- The setup summary line for apps that are not installed reads "Not installed" instead of "Not found".

## [0.3.1] - 2026-11-17

### Added
- PDF and PNG export draws shapes: rectangles (rounded corners), ellipses, lines with arrow heads, polygons, arcs (open, pie, chord), Bezier curves and grouped shapes, with their line style, solid or gradient fill, shadow and text. Their stored transforms (translation, scale, rotation) are applied.
- PDF and PNG export draws footnotes: a raised number in the text, and the notes at the bottom of the page under the separator line set in the section. Paragraphs that are measured (new or edited by hwp-ai) leave room for the notes, and `hwp-ai layout` counts pages the same way. Endnotes, equations, charts, OLE objects and text art are still reported as not drawn. On the 42 local documents with a printed PDF the results did not change (page count 36/42, overlap mean 0.843; `layout` 41/46).
- `HWPAI_RENDER_FONTS=bundled` draws every face with the bundled fonts, so PDF and PNG output is the same on every machine.
- Tests for drawn output (`tests/render_check.py`, run by `tests/run.sh` and by the CI smoke test on Linux, Windows and macOS): a four-page fixture with a table, header, footer and page numbers is compared page by page against stored pictures (`tests/fixtures/render/`), and the comparison is shown to reject a wrong page, text moved by 3 pixels and a missing word. The PDF is checked for its cross-reference table, page count, valid embedded font subsets that keep every drawn glyph, text read back with spaces, header, footer and page number on each page, `--page`, and `.hwp` input. A second fixture with every shape kind and three footnotes is compared the same way, and its footnote text, vector shapes and the page break shared with `layout` are checked.

## [0.3.0] - 2026-11-17

### Added
- `hwp-ai export <file> --out <name>.pdf|<name>.png [--page N] [--dpi N]` draws the pages without the desktop word processor (MCP `hwp_export` takes `page` and `dpi`). Text, tables (rows split across pages, repeated header rows), pictures, text boxes, headers, footers, page numbers, numbering and bullets are drawn at the positions of the stored line layout, or of the measured one for new and edited paragraphs. Fonts that are not installed are drawn with the bundled Nanum Myeongjo or Nanum Gothic at the original positions. PDF text can be selected; only the glyphs used are embedded. Measured on 42 local Hangul documents with a PDF printed by Hangul 2024: the page count matched for 36, and their pages overlapped the printed ones by 84% on average, median 88% (ink within 2 px at 50 dpi). Documents edited by hwp-ai are measured, not stored, so their line and page breaks can differ.

### Changed
- `hwp-ai layout` keeps space-before at the top of a page and when a paragraph moves to the next page, as the word processor does (99 of 107 page-top paragraphs in stored layouts).

## [0.2.0] - 2026-11-17

### Added
- `hwp-ai setup`: installs for people. Opening the binary by double-click (Windows, macOS) starts it. It copies the binary to a user folder, adds it to PATH and registers the MCP server with Claude Desktop, Claude Code, Cursor and Codex. It shows the whole plan first and asks once. Korean messages on Korean systems.
- `hwp-ai mcp [--root <dir>]` serves the CLI as an MCP stdio server (11 tools: `hwp_read`, `hwp_create`, `hwp_insert_text`, `hwp_replace`, `hwp_fields`, `hwp_fill`, `hwp_layout`, `hwp_stats`, `hwp_export`, `hwp_command`, `hwp_help`). Paths outside `--root` (or `HWPAI_ROOT`), including links that point outside it, fail with `E_PATH_OUTSIDE_ROOT`.
- `hwp-ai layout <file> --json` reports page count, the paragraph each page starts at, and tables split across pages, without the desktop word processor. Works for `.hwpx` and `.hwp` (HWP 5.0, from the stored line segments).
- Layout handles inline tables taller than a page, keep-with-next, keep-lines, widow/orphan control, default tab stops, half-em spaces and condensed text; `--verify` compares measured and stored line breaks.

### Changed
- MCP `hwp_command` also accepts a whole command line in `command` (for example `format "doc.hwpx" --size 20 --bold`) and splits it into command, file and options. A call without `command` now explains the expected arguments.
- License is now plain MIT. The earlier attribution condition was removed.
- `hwp-ai help` (text output for people) ends with the attribution sentence required by Hancom's public HWP format specification terms. `--json` and MCP output for agents leave it out. The sentence is also in `NOTICE`, `README.md`, `docs/사용법.md` and the source, and release archives now include `NOTICE`.

## [0.1.0] - 2026-11-11

First release. Builds for Linux (x64, ARM64), Windows (x64, ARM64) and macOS (Apple Silicon, Intel), with `SHA256SUMS`.

- Create, read, edit and convert `.hwpx`, `.hwp` (HWP 5.0) and `.hml` (HWPML 2.x) documents.
- `--json` output on every command, fixed error codes and exit codes.
- Lossless `.hwpx` editing: elements the engine does not model are kept. A save that would drop content fails with `E_CONTENT_LOSS` unless `--force` is given.
- Click-here form fields (`field`, `fields`, `fill`), tables, page setup, headers and footers, formatting.
