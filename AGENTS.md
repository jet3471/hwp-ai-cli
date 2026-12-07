# AGENTS.md — `hwp-ai` CLI Guide for LLM Agents

## What `hwp-ai` Is
`hwp-ai` is a standalone, cross-platform (Linux, Windows and macOS) command-line tool for creating, reading, formatting, and converting Korean word-processor documents in `.hwpx` (KS X 6101 OWPML), `.hwp` (HWP 5.0 compound binary), and `.hml` (HWPML 2.X) formats. It operates directly on document files without requiring any desktop office suite.

---

## Core Invocation Rules

1. **Put `<file>` immediately after the subcommand.**
   - Correct: `hwp-ai create /tmp/report.hwpx --text "Title" --json`
   - Incorrect: `hwp-ai create --text "Title" /tmp/report.hwpx` (fails with `E_USAGE`, exit code `1`).
   - The optional `cli` prefix (`hwp-ai cli <command> <file> ...`) is accepted as an alias for `hwp-ai <command> <file> ...`.

2. **Always pass `--json`.**
   - Every command supports `--json`.
   - With `--json`, `hwp-ai` prints a single JSON object to `stdout` on both success and failure:
     - Success: `{"ok":true,"command":"...","file":"...", ...}`
     - Failure: `{"ok":false,"error":{"code":"E_...","message":"..."}}`
   - Without `--json`, human-readable lines are printed to `stdout` and errors are printed to `stderr` as `error: E_CODE: message`.

3. **Check exit codes and error codes.**
   | Exit Code | Category | Error Codes |
   |---:|---|---|
   | `0` | Success | None |
   | `1` | Usage or invalid option | `E_USAGE`, `E_INVALID_OPTION` |
   | `2` | Unsupported command or format | `E_UNSUPPORTED` |
   | `3` | File or document I/O error | `E_FILE_NOT_FOUND`, `E_FILE_EXISTS`, `E_INVALID_DOCUMENT`, `E_IO` |
   | `4` | Target lookup or edit constraint error | `E_NO_MATCH`, `E_FIELD_NOT_FOUND`, `E_FIELD_CONFLICT`, `E_TABLE_INDEX`, `E_CELL_INDEX`, `E_PARAGRAPH_INDEX`, `E_CONTENT_LOSS` |

4. **Editing keeps what the engine does not model.**
   - Editing an existing `.hwpx` changes only the targeted XML nodes. Text boxes, shapes, pictures, equations, and unknown elements stay exactly as they were, and `header.xml` is only appended to.
   - If a save would still drop such content (for example, writing a Hangul-made document to `.hwp` or `.hml`, or overwriting text that contains a picture), the command fails with `E_CONTENT_LOSS` (exit code `4`) and the file is not written. The message lists what would be lost.
   - Do not add `--force` automatically. Report the `E_CONTENT_LOSS` message to the user and add `--force` only if the user accepts losing the listed content.
   - Editing or converting a `.hwp` made by the desktop word processor keeps its text and tables but simplifies formatting (character shapes, section and column settings). The command succeeds and prints `warning: W_FORMAT_SIMPLIFIED: ...` on `stderr`; tell the user which formatting was simplified.

5. **Write click-here prompts in the document's language.**
   - `field` requires `--direction "<prompt>"`; omitting it fails with `E_USAGE`.
   - The prompt appears inside the document for the person who fills it in. For a Korean document, write the prompt in Korean even though these instructions are in English.

6. **Unsupported commands return exit code `2` (`E_UNSUPPORTED`) on every platform:**
   - `sign`, `sign-stamp`, `sign-request`, `request-sign`
   - `sign-image` is supported for `.hwpx`: it places a picture over the Nth occurrence of a text (`--match`, `--nth`), behind the text. To fill one of several identical lines, use `replace --nth N`.
   - `ask`

7. **Check page layout after edits with `layout`.**
   - `hwp-ai layout <file.hwpx|.hwp> --json` reports the page count, the paragraph each page starts at, and tables that split across pages, without the desktop word processor.
   - Unedited paragraphs use the layout stored by the word processor (exact). Paragraphs created or edited by `hwp-ai` are measured, so page breaks near them are estimates (`W_LAYOUT_ESTIMATED`). Tell the user when a result is an estimate; a person should still check the final document before it is sent.
   - To look at the pages, draw them: `hwp-ai export <file> --out preview.png --json` writes one PNG per page (`preview-1.png`, ...); `--out <name>.pdf` writes a PDF. Fonts that are not installed are replaced by bundled ones at the same positions (`W_FONT_SUBSTITUTED`).

8. **`hwp-ai setup` is for people.**
   - It installs the binary and registers the MCP server with AI apps after asking the person once. Do not run it unless the user asks you to install `hwp-ai`.

9. **MCP clients use `hwp-ai mcp`.**
   - Agents with a shell should call the CLI directly as described here. Clients without a shell can start `hwp-ai mcp --root <dir>` and use the same commands as MCP tools (`hwp_read`, `hwp_fill`, `hwp_command`, ...). The rules above still apply; see [`docs/cli-reference.md`](docs/cli-reference.md#223b-mcp).
   - The MCP server only opens document files with the extensions `.hwpx`, `.hwp` and `.hml`; `hwp_export` also writes `.pdf` and `.png`. Paths outside `--root` are refused. `hwp_create`, `hwp_fill --out`, and `hwp_export` (including every page file written by multi-page `.png` export) refuse to overwrite existing files (`E_FILE_EXISTS`) unless `overwrite: true` is passed after user confirmation.
   - `hwp_command` does not offer `sign-image` and refuses the `--image` option (the picture could come from any path). It also refuses `--force` inside `args`; use the separate `force` parameter, and only after the user accepts the `E_CONTENT_LOSS` loss. Run `sign-image` through the CLI instead.

---

## Common Workflows

### 1. Create a Document with Page Setup, Header/Footer, and Formatted Title
```bash
hwp-ai create /tmp/hwp-ai-workflows/notice.hwpx --text "Project Kickoff Notice\nAll team leads are requested to attend." --table "Date|Room|Organizer\n2026-11-05 14:00|Conference Room A|PMO" --json
hwp-ai page-setup /tmp/hwp-ai-workflows/notice.hwpx --paper A4 --orientation portrait --preset default --json
hwp-ai format /tmp/hwp-ai-workflows/notice.hwpx --match "Project Kickoff Notice" --font "Arial" --size 18 --bold --color "#1F4E79" --align center --space-after 10 --json
hwp-ai style-table /tmp/hwp-ai-workflows/notice.hwpx --preset official --json
hwp-ai table-layout /tmp/hwp-ai-workflows/notice.hwpx --table 0 --widths "45,65,40" --heights "9,9" --align center --header --json
```

### 2. Create a Form with Click-Here Fields and Fill Values
Insert placeholder tokens (such as `@requester`) into paragraphs or table cells, convert them into `CLICK_HERE` fields with `field`, inspect with `fields`, and populate values into a new file with `fill`:
```bash
hwp-ai create /tmp/hwp-ai-workflows/request-form.hwpx --text "Equipment Request Form" --table "Requester|@requester\nDepartment|@department\nItem|@item" --json
hwp-ai field /tmp/hwp-ai-workflows/request-form.hwpx --match "@requester" --name "requester" --direction "Enter full name" --json
hwp-ai field /tmp/hwp-ai-workflows/request-form.hwpx --match "@department" --name "department" --direction "Enter department name" --json
hwp-ai field /tmp/hwp-ai-workflows/request-form.hwpx --match "@item" --name "item" --direction "Enter requested equipment" --json
hwp-ai fields /tmp/hwp-ai-workflows/request-form.hwpx --json
hwp-ai fill /tmp/hwp-ai-workflows/request-form.hwpx --set "requester=Alex Kim" --set "department=Security Operations" --set "item=Hardware Security Key" --out /tmp/hwp-ai-workflows/request-filled.hwpx --json
```

### 3. Read, Inspect Statistics and Page Layout, and Export to `.hwp`
```bash
hwp-ai read /tmp/hwp-ai-workflows/request-filled.hwpx --json
hwp-ai stats /tmp/hwp-ai-workflows/request-filled.hwpx --json
hwp-ai layout /tmp/hwp-ai-workflows/request-filled.hwpx --json
hwp-ai export /tmp/hwp-ai-workflows/request-filled.hwpx --out /tmp/hwp-ai-workflows/request-filled.hwp --json
```

---

## Full Command Reference
For complete syntax, arguments, defaults, text/JSON output schemas, exit/error codes, and step-by-step recipes for all 24 supported commands (including `layout` and `sign-image`) and unsupported commands, read [`docs/cli-reference.md`](docs/cli-reference.md).
