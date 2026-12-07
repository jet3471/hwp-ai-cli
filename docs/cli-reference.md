# `hwp-ai` CLI Reference for LLM Agents

`hwp-ai` creates, reads, edits, formats, and converts `.hwpx` (KS X 6101 OWPML), `.hwp` (HWP 5.0 OLE compound file), and `.hml` (HWPML 2.X) documents from the command line on Linux, Windows and macOS.

There are 24 document commands: `create`, `template`, `page-setup`, `columns`, `header-footer`, `page-border`, `format`, `insert-text`, `replace`, `sign-image`, `footnote`, `set-table`, `style-table`, `table-layout`, `cell`, `merge-cells`, `split-cell`, `field`, `fields`, `fill`, `read`, `stats`, `layout` and `export`. `help`, `setup` and `mcp` are described in sections 2.23 to 2.23b, and the commands that always return `E_UNSUPPORTED` in section 2.24.

---

## 1. Global Invocation Conventions

### Syntax
```text
hwp-ai [cli] <command> <file> [options] [--json]
hwp-ai help [<command>] [--json]
```

* `<file>` **must immediately follow `<command>`**. Placing an option before `<file>` fails with `E_USAGE` (exit code `1`).
* The `cli` token before `<command>` is optional (`hwp-ai create ...` and `hwp-ai cli create ...` are identical).
* Passing `--json` anywhere on the command line switches output to a single JSON line on `stdout` for both success and error responses.
* Passing `--force` on any command that saves a file allows a save that would drop content the engine does not model (see "Content Preservation" below). Without it, such a save fails with `E_CONTENT_LOSS` and the file is left unchanged. Every command that writes a file can return `E_CONTENT_LOSS` (exit code `4`); the per-command error lists below do not repeat it.

### Content Preservation When Editing Existing Documents

* **`.hwpx` input, `.hwpx` output (in-place edits and `export` to `.hwpx`)**: the document is kept as an XML tree. A command changes only the nodes it targets; every other element in `Contents/section*.xml` is written back verbatim, including text boxes and shapes (`hp:rect`, `hp:drawText`), pictures (`hp:pic`, `hc:img`), equations, OLE objects, charts, bookmarks, and elements the engine does not know. `Contents/header.xml` is never rebuilt: new character shapes, paragraph shapes, border fills, and fonts are appended with new IDs and the `itemCnt` attributes are updated. Other package entries (`BinData/*`, scripts, settings) are copied unchanged.
* **Documents created by `create` or `template`** are built from the internal model. Once saved, reopening and editing them follows the rule above.
* **`.hwp` and `.hml` output** is always rebuilt from the internal model. If a `.hwpx` source contains any of the element types listed above, the save fails with `E_CONTENT_LOSS`. The error message lists each element type and its count.
* **`.hwp` input** (editing in place or `export` to any format) is read into the internal model. HWP 5.0 records are split into two groups:
  * **Content** the model cannot represent: drawing objects and pictures (`CTRL_HEADER(gso)` with `SHAPE_COMPONENT*`), equations, OLE objects, charts, text art, video, form objects, memos, headers and footers, footnotes and endnotes, fields such as `CTRL_HEADER(%clk)` or `CTRL_HEADER(%fmu)`, bookmarks, and any unknown control. The save fails with `E_CONTENT_LOSS`.
  * **Formatting** the model simplifies: character shape runs (`PARA_CHAR_SHAPE`), range tags, list headers, footnote shape, page border fill, control data, and the section, column, page number, and numbering controls (`secd`, `cold`, `pghd`, `pgct`, `pgnp`, `nwno`, `atno`, `idxm`). The save succeeds and prints a warning line.
* **`.hml` input** (editing in place or `export` to any format) is read into the internal model in document order. If the source contains nested `<TABLE>` elements inside table cells (or other unmodeled HWPML body content such as pictures, shapes, text boxes, equations, OLE objects, charts, headers/footers, footnotes/endnotes, memos, fields, or bookmarks), saving fails with `E_CONTENT_LOSS` unless `--force` is passed (which saves and emits `W_CONTENT_DROPPED`).
* **Atomic saves & `--no-overwrite`**: every document and render save writes to a unique sibling temp file and commits atomically without truncating or corrupting an existing target on failure (and without touching `<file>.bak`). Commands that accept `--no-overwrite` (`create`, `template`, `fill`, `export`) enforce overwrite refusal atomically at commit time (including dangling symlinks and multi-page PNG page sets) so concurrent runs never clobber an existing file.
* **Warnings** are printed to `stderr` as `warning: <CODE>: <message>` in both text and `--json` mode, so the single JSON line on `stdout` is unchanged. Codes: `W_FORMAT_SIMPLIFIED` (formatting records listed in the message were not kept) and `W_CONTENT_DROPPED` (`--force` saved without the listed content).
* **Safety check on every `.hwpx` save**: if the count of any unmodeled element type would drop compared with the loaded document (for example, `replace` or `cell --text` overwriting text that contains a picture), the save fails with `E_CONTENT_LOSS`.
* **`--force`** skips both checks and saves anyway. Use it only when losing the listed content is acceptable.
* Line layout caches (`hp:linesegarray`, `hp:lineseg`) are not preserved for edited paragraphs; the desktop word processor recalculates them when the file is opened.

### Exit Codes and Error Codes

| Exit Code | Error Code | Condition |
|---:|---|---|
| `0` | *(none)* | Command succeeded. |
| `1` | `E_USAGE` | Unknown command, missing `<file>`, option placed before `<file>`, missing required flag (`--out`, `--old`, `--rows`, `--set`, `--name`, `--direction` in `field`), or malformed `name=value` pair. |
| `1` | `E_INVALID_OPTION` | Invalid option value or syntax (unknown template/border type, invalid `#RRGGBB` color, invalid `--from` or `--format`, malformed index selector, mismatched `--widths`/`--heights` count, non-numeric dimension, a number that is not finite or out of range such as `NaN`, `Infinity` or `split-cell --rows 999999`, or an unsupported `export` extension). |
| `2` | `E_UNSUPPORTED` | Unsupported command (`sign`, `sign-stamp`, `sign-request`, `request-sign`, `ask`) or unsupported format (opening image/PDF files, drawing `.pdf`/`.png` from a file that is not `.hwpx`, `.hwp` or `.hml`, `layout` or `sign-image` on a format they do not read). |
| `3` | `E_FILE_NOT_FOUND` | Input document file or `--from` values file does not exist. |
| `3` | `E_FILE_EXISTS` | Output file (or a page file for multi-page PNG export) already exists when `--no-overwrite` is passed (`create`, `template`, `fill`, `export`) or when an MCP tool is called without `overwrite: true`. Enforced atomically at commit time. |
| `3` | `E_INVALID_DOCUMENT` | Corrupted or invalid `.hwpx` / `.hwp` / `.hml` file, or safety size limit exceeded. |
| `3` | `E_IO` | File system read/write or permission failure. |
| `4` | `E_NO_MATCH` | No paragraph matched `--match` in `format`, `--old` text not found in `replace`, or `--match` placeholder not found in `field`. |
| `4` | `E_FIELD_NOT_FOUND` | One or more field names in `fill` do not exist in the document (when `--allow-missing` is omitted). |
| `4` | `E_FIELD_CONFLICT` | New field overlaps an existing field in `field`, or `cell --text` attempted to overwrite a cell containing a field. |
| `4` | `E_TABLE_INDEX` | `--table` index is out of range (`0..tableCount-1`). |
| `4` | `E_CELL_INDEX` | Row or column index (`--row`, `--col`, `--r1`, `--c1`, `--r2`, `--c2`) is out of range or refers to a hidden merged cell. |
| `4` | `E_PARAGRAPH_INDEX` | Paragraph index (`--index` in `format`, `--paragraph` in `field`) is out of range (`0..paragraphCount-1`). |
| `4` | `E_CONTENT_LOSS` | The save would drop document content the engine does not model (text boxes, shapes, pictures, equations, nested HML tables, unmodeled HWPML elements, unknown HWPX elements, or unmodeled HWP 5.0 records). The file is not written. Re-run with `--force` to save anyway. |

The MCP server (`hwp-ai mcp`) also enforces `E_FILE_EXISTS` (default on file-creating and export tools unless `overwrite` is `true`) and adds `E_PATH_OUTSIDE_ROOT` (a path resolves outside `--root`). See section 2.23b.

### Error Output Format

Without `--json` (written to `stderr`):
```text
error: E_FILE_NOT_FOUND: Document file not found: /tmp/hwp-ai-examples/missing.hwpx
```

With `--json` (written to `stdout`):
```json
{"ok":false,"error":{"code":"E_FILE_NOT_FOUND","message":"Document file not found: /tmp/hwp-ai-examples/missing.hwpx"}}
```

---

## 2. Commands

### 2.1 `create`
Create a new `.hwpx`, `.hwp`, or `.hml` document from initial paragraphs, a pipe-delimited table, or a built-in template. Also accepts page-setup flags.

* **Syntax**:
  ```text
  hwp-ai create <file> [--text "<lines>"] [--table "<rows>"] [--template official|report|minutes|paper2col] [page-setup options] [--no-overwrite] [--json]
  ```
* **Arguments & Defaults**:
  | Option | Default | Description |
  |---|---|---|
  | `<file>` | *(required)* | Output document path ending in `.hwpx`, `.hwp` or `.hml`. No other extension is a document format (the MCP tool `hwp_create` refuses them). An existing file at that path is replaced by the CLI unless `--no-overwrite` is passed; the MCP tool refuses it unless `overwrite` is `true` (`E_FILE_EXISTS`). |
  | `--text "<lines>"` | `""` (1 empty paragraph) | Initial paragraph text. Literal `\n` or newline splits into multiple paragraphs. |
  | `--table "<rows>"` | *(none)* | Initial table rows separated by `\n`, columns separated by `\|`. |
  | `--template <name>` | *(none)* | Built-in template (`official`, `report`, `minutes`, `paper2col`). |
  | `--no-overwrite` | `false` | Refuse atomically with `E_FILE_EXISTS` (exit code `3`) if `<file>` already exists. |
  | Page-setup flags | A4 portrait | `--paper`, `--orientation`, `--preset`, `--top`, `--bottom`, `--left`, `--right`, `--header`, `--footer`, `--gutter`. |
* **Exit Codes / Error Codes**: `0`, `1` (`E_USAGE`, `E_INVALID_OPTION`), `3` (`E_FILE_EXISTS`, `E_IO`).
* **Example**:
  ```bash
  hwp-ai create /tmp/hwp-ai-examples/doc.hwpx --text "Quarterly Status Report\nPrepared by Engineering Team." --table "Item|Q1|Q2\nRevenue|120|150\nCost|80|90"
  ```
  Text output:
  ```text
  [OK] Created /tmp/hwp-ai-examples/doc.hwpx
  ```
  JSON output (`--json`):
  ```json
  {"ok":true,"command":"create","file":"/tmp/hwp-ai-examples/doc.hwpx","template":null,"paragraphs":2,"tables":1}
  ```

---

### 2.2 `template`
Create a document initialized with a built-in layout template.

* **Syntax**:
  ```text
  hwp-ai template <file> [--type official|report|minutes|paper2col] [--no-overwrite] [--json]
  ```
* **Arguments & Defaults**:
  | Option | Default | Description |
  |---|---|---|
  | `<file>` | *(required)* | Output document path. |
  | `--type <name>` | `official` | Template key: `official`, `report`, `minutes`, or `paper2col`. |
  | `--no-overwrite` | `false` | Refuse atomically with `E_FILE_EXISTS` (exit code `3`) if `<file>` already exists. |
* **Exit Codes / Error Codes**: `0`, `1` (`E_USAGE`, `E_INVALID_OPTION`), `3` (`E_FILE_EXISTS`, `E_IO`).
* **Example**:
  ```bash
  hwp-ai template /tmp/hwp-ai-examples/tpl.hwpx --type official
  ```
  Text output:
  ```text
  [OK] Applied template 'official' -> /tmp/hwp-ai-examples/tpl.hwpx
  ```
  JSON output (`--json`):
  ```json
  {"ok":true,"command":"template","file":"/tmp/hwp-ai-examples/tpl.hwpx","type":"official"}
  ```

---

### 2.3 `page-setup`
Update paper size, orientation, margin preset, and individual margins (in millimeters).

* **Syntax**:
  ```text
  hwp-ai page-setup <file> [--paper A4|B5|B4|A3|A5|A6|LETTER|LEGAL|...] [--orientation portrait|landscape] [--preset default|narrow|wide|official|report] [--top <mm>] [--bottom <mm>] [--left <mm>] [--right <mm>] [--header <mm>] [--footer <mm>] [--gutter <mm>] [--json]
  ```
* **Arguments & Defaults**:
  | Option | Default | Description |
  |---|---|---|
  | `--paper <key>` | `A4` (`210.0x297.0mm`) | Paper size preset (`A4`, `B5`, `B4`, `A3`, `A5`, `A6`, `LETTER`, `LEGAL`, `EXECUTIVE`). |
  | `--orientation <dir>` | `portrait` | `portrait` or `landscape`. |
  | `--preset <name>` | *(keep current)* | Margin preset: `default` (T20/B15/L30/R30/H15/F15), `narrow` (T15/B15/L20/R20/H10/F10), `wide` (T25/B20/L35/R35/H15/F15), `official` (T15/B15/L20/R20/H10/F10), `report` (T20/B15/L25/R25/H12/F12). |
  | `--top`, `--bottom`, `--left`, `--right`, `--header`, `--footer`, `--gutter` | *(keep current)* | Margin sizes in `mm` (`>= 0`). Overrides `--preset`. |
* **Exit Codes / Error Codes**: `0`, `1` (`E_USAGE`, `E_INVALID_OPTION`), `3` (`E_FILE_NOT_FOUND`, `E_INVALID_DOCUMENT`, `E_IO`).
* **Example**:
  ```bash
  hwp-ai page-setup /tmp/hwp-ai-examples/doc.hwpx --paper A4 --orientation portrait --top 20 --bottom 15 --left 25 --right 25 --header 12 --footer 12
  ```
  Text output:
  ```text
  [OK] Updated page-setup (A4 portrait, 210.0x297.0mm, margins T20.0/B15.0/L25.0/R25.0) in /tmp/hwp-ai-examples/doc.hwpx
  ```
  JSON output (`--json`):
  ```json
  {"ok":true,"command":"page-setup","file":"/tmp/hwp-ai-examples/doc.hwpx","paper":"A4","orientation":"portrait","widthMm":210.0,"heightMm":297.0,"marginsMm":{"top":20.0,"bottom":15.0,"left":25.0,"right":25.0,"header":12.0,"footer":12.0,"gutter":0.0}}
  ```

---

### 2.4 `columns`
Configure multi-column page layout (`1` to `4` columns), inter-column gap (`mm`), and optional divider line.

* **Syntax**:
  ```text
  hwp-ai columns <file> [--count <1..4>] [--gap <mm>] [--line] [--json]
  ```
* **Arguments & Defaults**:
  | Option | Default | Description |
  |---|---|---|
  | `--count <int>` | `2` | Number of columns (`1` to `4`; values outside `1..4` fail with `E_INVALID_OPTION`). |
  | `--gap <mm>` | `8.0` (or current) | Gap between columns in millimeters. |
  | `--line` | `false` | Draw a vertical divider line between columns. |
* **Exit Codes / Error Codes**: `0`, `1` (`E_USAGE`, `E_INVALID_OPTION`), `3` (`E_FILE_NOT_FOUND`, `E_INVALID_DOCUMENT`, `E_IO`).
* **Example**:
  ```bash
  hwp-ai columns /tmp/hwp-ai-examples/doc.hwpx --count 2 --gap 8 --line
  ```
  Text output:
  ```text
  [OK] Set 2 column(s) (gap=8.0mm) in /tmp/hwp-ai-examples/doc.hwpx
  ```
  JSON output (`--json`):
  ```json
  {"ok":true,"command":"columns","file":"/tmp/hwp-ai-examples/doc.hwpx","count":2,"gapMm":8.0,"line":true}
  ```

---

### 2.5 `header-footer`
Configure header text, footer text, alignments, header bottom rule, page number position/format, and first-page visibility. When footer (or header) text and page number share the same edge, `hwp-ai` automatically places the page number on a second line (`numType="PAGE"`) inside the footer/header so they do not overlap.

* **Syntax**:
  ```text
  hwp-ai header-footer <file> [--header "<text>"] [--footer "<text>"] [--header-align left|center|right] [--footer-align left|center|right] [--header-line "<TYPE:width:#RRGGBB>"|none] [--page-number none|top-left|top-center|top-right|bottom-left|bottom-center|bottom-right] [--num-format DIGIT|CIRCLED_DIGIT|ROMAN_CAPITAL|HANGUL_SYLLABLE] [--hide-first|--show-first] [--json]
  ```
* **Arguments & Defaults**:
  | Option | Default | Description |
  |---|---|---|
  | `--header "<text>"` | *(keep current)* | Header text. |
  | `--footer "<text>"` | *(keep current)* | Footer text. |
  | `--header-align`, `--footer-align` | `LEFT` | Horizontal alignment (`left`, `center`, `right`). |
  | `--header-line "<spec>"` | *(keep current)* | Rule below header: `TYPE[:widthMm[:#RRGGBB]]` or `none`. |
  | `--page-number <pos>` | *(keep current)* | `none`, `top-left`, `top-center`, `top-right`, `bottom-left`, `bottom-center`, `bottom-right`. |
  | `--num-format <fmt>` | `DIGIT` | `DIGIT`, `CIRCLED_DIGIT`, `ROMAN_CAPITAL`, or `HANGUL_SYLLABLE`. |
  | `--hide-first` / `--show-first` | `false` | Hide or show header, footer, and page number on page 1. |
* **Exit Codes / Error Codes**: `0`, `1` (`E_USAGE`, `E_INVALID_OPTION`), `3` (`E_FILE_NOT_FOUND`, `E_INVALID_DOCUMENT`, `E_IO`).
* **Example**:
  ```bash
  hwp-ai header-footer /tmp/hwp-ai-examples/doc.hwpx --header "Quarterly Status Report" --footer "Confidential" --page-number bottom-center --num-format DIGIT --header-align right --footer-align center --header-line "SOLID:0.4:#1F3864" --hide-first
  ```
  Text output:
  ```text
  [OK] Updated header/footer/page-number in /tmp/hwp-ai-examples/doc.hwpx
  ```
  JSON output (`--json`):
  ```json
  {"ok":true,"command":"header-footer","file":"/tmp/hwp-ai-examples/doc.hwpx","headerText":"Quarterly Status Report","footerText":"Confidential","headerAlign":"RIGHT","footerAlign":"CENTER","headerLine":"SOLID:0.4:#1F3864","pageNumberPos":"BottomCenter","pageNumberFormat":"DIGIT","hideFirstPage":true}
  ```

---

### 2.6 `page-border`
Configure page border line style, width, color, offset reference, and page background fill on an existing document.

* **Syntax**:
  ```text
  hwp-ai page-border <file> [--type none|SOLID|DOUBLE_SLIM|THICK_SLIM|SLIM_THICK|SLIM_THICK_SLIM|DASH|DOT|DASH_DOT|DASH_DOT_DOT|LONG_DASH|CIRCLE] [--width <mm>] [--color "#RRGGBB"] [--offset <mm>] [--from paper|body] [--header-inside|--no-header-inside] [--footer-inside|--no-footer-inside] [--bg "#RRGGBB"] [--json]
  ```
* **Arguments & Defaults**:
  | Option | Default | Description |
  |---|---|---|
  | `--type <type>` | `NONE` (or current) | OWPML border line type. |
  | `--width <mm>` | `0.12` (or current) | Snapped to nearest standard OWPML width (`0.1`, `0.12`, `0.15`, `0.2`, `0.25`, `0.3`, `0.4`, `0.5`, `0.6`, `0.7`, `1.0`, `1.5`, `2.0`, `3.0`, `4.0`, `5.0`). |
  | `--color "#RRGGBB"` | `#000000` | 6-digit hex color. |
  | `--offset <mm>` | `5.0` | Distance from reference edge in `mm` (applied to all 4 sides). |
  | `--from paper\|body` | `paper` | Measure offset from `paper` (`PAPER`) or `body` (`CONTENT`). |
  | `--header-inside` / `--no-header-inside` | `false` | Place header inside the border box. |
  | `--footer-inside` / `--no-footer-inside` | `false` | Place footer inside the border box. |
  | `--bg "#RRGGBB"` | `none` | Page background color (`#RRGGBB` or `none`). |
* **Exit Codes / Error Codes**: `0`, `1` (`E_USAGE`, `E_INVALID_OPTION`), `3` (`E_FILE_NOT_FOUND`, `E_INVALID_DOCUMENT`, `E_IO`).
* **Example**:
  ```bash
  hwp-ai page-border /tmp/hwp-ai-examples/doc.hwpx --type SOLID --width 0.4 --color "#1F3864" --offset 10 --from paper --header-inside --footer-inside --bg "#FFFFFF"
  ```
  Text output:
  ```text
  [OK] Page border SOLID 0.4mm #1F3864, offset 10mm from paper -> /tmp/hwp-ai-examples/doc.hwpx
  ```
  JSON output (`--json`):
  ```json
  {"ok":true,"command":"page-border","file":"/tmp/hwp-ai-examples/doc.hwpx","type":"SOLID","widthMm":0.4,"color":"#1F3864","offsetMm":10,"from":"paper","headerInside":true,"footerInside":true,"backgroundColor":"#FFFFFF"}
  ```

---

### 2.7 `format`
Apply character and paragraph formatting to all paragraphs or a filtered subset selected by `--index` and/or `--match`.

* **Syntax**:
  ```text
  hwp-ai format <file> [--index "<selector>"] [--match "<substring>"] [--style "<styleName>"] [--font "<fontFamily>"] [--size <pt>] [--bold] [--italic] [--underline] [--color "#RRGGBB"] [--align justify|left|center|right] [--line-spacing <percent>] [--space-before <pt>] [--space-after <pt>] [--page-break-before|--no-page-break-before] [--json]
  ```
* **Arguments & Defaults**:
  | Option | Default | Description |
  |---|---|---|
  | `--index "<sel>"` | `*` (all paragraphs) | 0-based paragraph index selector (`*`, `0`, `0,2`, `1-4`). |
  | `--match "<text>"` | *(none)* | Filter to paragraphs whose text contains `<text>`. |
  | `--style "<name>"` | *(keep current)* | Built-in style name (e.g., `Normal`, `Body`, `Outline 1`..`Outline 7`, `Header`, `Footnote`, `Endnote`, `Memo`, `Caption`). |
  | `--font "<name>"` | *(keep current)* | Font family name. |
  | `--size <pt>` | *(keep current)* | Font size in points (`> 0`). |
  | `--bold`, `--italic`, `--underline` | `false` | Enable bold, italic, or underline. |
  | `--color "#RRGGBB"` | *(keep current)* | Text color. |
  | `--align <align>` | *(keep current)* | `justify`, `left`, `center`, or `right`. |
  | `--line-spacing <pct>` | *(keep current)* | Line spacing percentage (e.g., `160`). |
  | `--space-before <pt>`, `--space-after <pt>` | *(keep current)* | Spacing before/after paragraph in points (`>= 0`). |
  | `--page-break-before` / `--no-page-break-before` | *(keep current)* | Toggle page break before matched paragraph(s). |
* **Exit Codes / Error Codes**: `0`, `1` (`E_USAGE`, `E_INVALID_OPTION`), `3` (`E_FILE_NOT_FOUND`, `E_INVALID_DOCUMENT`, `E_IO`), `4` (`E_PARAGRAPH_INDEX`, `E_NO_MATCH`).
* **Example**:
  ```bash
  hwp-ai format /tmp/hwp-ai-examples/doc.hwpx --match "Quarterly Status Report" --font "Arial" --size 16 --bold --color "#1F4E79" --align center --space-after 8
  ```
  Text output:
  ```text
  [OK] Applied paragraph/character formatting to 1 paragraph(s) in /tmp/hwp-ai-examples/doc.hwpx
  ```
  JSON output (`--json`):
  ```json
  {"ok":true,"command":"format","file":"/tmp/hwp-ai-examples/doc.hwpx","formattedParagraphs":1}
  ```

---

### 2.8 `insert-text`
Insert one or more paragraphs at the end of the document or immediately after the first paragraph matching `--after`. Creates the document if it does not exist.

* **Syntax**:
  ```text
  hwp-ai insert-text <file> --text "<lines>" [--after "<anchor>"] [--json]
  ```
* **Arguments & Defaults**:
  | Option | Default | Description |
  |---|---|---|
  | `--text "<lines>"` | *(required, non-empty)* | Text to insert. `\n` splits into multiple paragraphs. |
  | `--after "<anchor>"` | *(append at end)* | Case-insensitive substring anchor; inserts after the first matching paragraph (or at the end if not found). |
* **Exit Codes / Error Codes**: `0`, `1` (`E_USAGE`), `3` (`E_INVALID_DOCUMENT`, `E_IO`).
* **Example**:
  ```bash
  hwp-ai insert-text /tmp/hwp-ai-examples/doc.hwpx --text "Contact: @author" --after "Prepared by Engineering Team."
  ```
  Text output:
  ```text
  [OK] Inserted text into /tmp/hwp-ai-examples/doc.hwpx
  ```
  JSON output (`--json`):
  ```json
  {"ok":true,"command":"insert-text","file":"/tmp/hwp-ai-examples/doc.hwpx","addedParagraphs":1}
  ```

---

### 2.9 `replace`
Find and replace text across all paragraphs and table cells.

* **Syntax**:
  ```text
  hwp-ai replace <file> --old "<search>" [--new "<replacement>"] [--nth N] [--json]
  ```
* **Arguments & Defaults**:
  | Option | Default | Description |
  |---|---|---|
  | `--old "<search>"` | *(required, non-empty)* | Substring to find. |
  | `--new "<replacement>"` | `""` | Replacement string (empty string deletes matches). |
  | `--nth N` | *(all)* | Replace only the Nth occurrence (1-based, in document order: body paragraphs and table cells as they appear). `.hwpx` only. Matches across adjacent runs within the same paragraph (never bridging across line breaks or tabs). Use it for forms that repeat the same line, such as three identical signer lines. |
* **Exit Codes / Error Codes**: `0`, `1` (`E_USAGE`, `E_INVALID_OPTION` for a bad `--nth`), `2` (`E_UNSUPPORTED`: `--nth` on a non-`.hwpx` file), `3` (`E_FILE_NOT_FOUND`, `E_INVALID_DOCUMENT`, `E_IO`), `4` (`E_NO_MATCH`, also when `--nth` is larger than the number of occurrences).
* **Example**:
  ```bash
  hwp-ai replace /tmp/hwp-ai-examples/rep.hwpx --old "Engineering Team" --new "Platform Engineering Team"
  ```
  Text output:
  ```text
  [OK] Replaced 1 occurrence(s) in /tmp/hwp-ai-examples/rep.hwpx
  ```
  JSON output (`--json`):
  ```json
  {"ok":true,"command":"replace","file":"/tmp/hwp-ai-examples/rep.hwpx","replaced":1}
  ```

---

### 2.9a `sign-image`
Place a signature or seal picture over the Nth occurrence of a text, as a floating picture behind the text (the way a seal is stamped over the seal mark after a signer name). The text is not changed.

* **Syntax**:
  ```text
  hwp-ai sign-image <file.hwpx> --image <sign.png|.jpg> --match "<text>" [--nth 1] [--width 18] [--front] [--json]
  ```
* **Arguments & Defaults**:
  | Option | Default | Description |
  |---|---|---|
  | `--image <path>` | *(required)* | PNG or JPEG picture. It is stored in `BinData/` and listed in `Contents/content.hpf`. |
  | `--match "<text>"` | *(required)* | Text the picture covers. The picture is centered on it. |
  | `--nth N` | `1` | Which occurrence (1-based, document order, same counting as `replace --nth`). |
  | `--width <mm>` | `18` | Picture width in millimeters; the height keeps the picture's aspect ratio. |
  | `--front` | *(off)* | Put the picture in front of the text instead of behind it. |
* **Position**: horizontal center of the matched text, computed from the paragraph alignment, the stored line layout (`lineseg`) and font metrics; vertically centered on the line. If the paragraph has no stored line layout (for example it was just edited by `replace`), the cell or page width is used and the result has `"positionEstimated":true` (text mode prints `warning: W_LAYOUT_ESTIMATED`). Check the result with `export --out <name>.png` or in the word processor.
* **Exit Codes / Error Codes**: `0`, `1` (`E_USAGE`, `E_INVALID_OPTION` for a bad `--nth`/`--width` or an image that is not PNG/JPEG), `2` (`E_UNSUPPORTED` for `.hwp`/`.hml`), `3` (`E_FILE_NOT_FOUND` for the document or image, `E_INVALID_DOCUMENT`, `E_IO`), `4` (`E_NO_MATCH`).
* **Example** (fill the second of three identical signer lines and sign it):
  ```bash
  hwp-ai replace form.hwpx --old "Applicant:        (seal)" --new "Applicant:  Alex Kim  (seal)" --nth 2 --json
  hwp-ai sign-image form.hwpx --image sign.png --match "(seal)" --nth 2 --width 16 --json
  ```
  JSON output:
  ```json
  {"ok":true,"command":"sign-image","file":"/tmp/form.hwpx","match":"(seal)","nth":2,"binaryItem":"image3","widthMm":16.0,"heightMm":6.7,"wrap":"BEHIND_TEXT","positionEstimated":false}
  ```

---

### 2.10 `footnote`
Append a footnote or endnote to the document.

* **Syntax**:
  ```text
  hwp-ai footnote <file> --text "<note>" [--type FOOTNOTE|ENDNOTE] [--json]
  ```
* **Arguments & Defaults**:
  | Option | Default | Description |
  |---|---|---|
  | `--text "<note>"` | `""` | Footnote or endnote text. |
  | `--type <type>` | `FOOTNOTE` | `FOOTNOTE` or `ENDNOTE`. |
* **Exit Codes / Error Codes**: `0`, `1` (`E_USAGE`, `E_INVALID_OPTION`), `3` (`E_FILE_NOT_FOUND`, `E_INVALID_DOCUMENT`, `E_IO`).
* **Example**:
  ```bash
  hwp-ai footnote /tmp/hwp-ai-examples/doc.hwpx --text "All figures are in thousands of USD." --type FOOTNOTE
  ```
  Text output:
  ```text
  [OK] Added footnote to /tmp/hwp-ai-examples/doc.hwpx
  ```
  JSON output (`--json`):
  ```json
  {"ok":true,"command":"footnote","file":"/tmp/hwp-ai-examples/doc.hwpx","number":2,"type":"FOOTNOTE"}
  ```

---

### 2.11 `set-table`
Populate an existing table having empty cells or append a new table (`--new`) from pipe-separated rows.

* **Syntax**:
  ```text
  hwp-ai set-table <file> --rows "<row1>\n<row2>" [--new] [--json]
  ```
* **Arguments & Defaults**:
  | Option | Default | Description |
  |---|---|---|
  | `--rows "<spec>"` | *(required)* | Rows separated by `\n`, cells separated by `\|`. Markdown separator rows (`\|---\|---\|`) are ignored automatically. |
  | `--new` | `false` | Always append a new table block instead of filling an existing table with empty cells. |
* **Exit Codes / Error Codes**: `0`, `1` (`E_USAGE`, `E_INVALID_OPTION`), `3` (`E_FILE_NOT_FOUND`, `E_INVALID_DOCUMENT`, `E_IO`).
* **Example**:
  ```bash
  hwp-ai set-table /tmp/hwp-ai-examples/doc.hwpx --new --rows "Region|Target|Actual\nNorth|50|55\nSouth|70|95"
  ```
  Text output:
  ```text
  [OK] Updated table (3 rows) in /tmp/hwp-ai-examples/doc.hwpx
  ```
  JSON output (`--json`):
  ```json
  {"ok":true,"command":"set-table","file":"/tmp/hwp-ai-examples/doc.hwpx","rows":3,"cols":3,"newTable":true}
  ```

---

### 2.12 `style-table`
Apply a visual preset (`default`, `official`, `blue`, `gray`, `academic`) to all tables in the document and optionally append or compute a sum (`--sum`) or average (`--avg`) row.

* **Syntax**:
  ```text
  hwp-ai style-table <file> [--preset default|official|blue|gray|academic] [--sum] [--avg] [--json]
  ```
* **Arguments & Defaults**:
  | Option | Default | Description |
  |---|---|---|
  | `--preset <name>` | `official` | Visual preset: `default`, `official`, `blue`, `gray`, or `academic`. |
  | `--sum` | `false` | Compute column sums and append/update a summary row. |
  | `--avg` | `false` | Compute column averages and append/update an average row. |
* **Exit Codes / Error Codes**: `0`, `1` (`E_USAGE`), `3` (`E_FILE_NOT_FOUND`, `E_INVALID_DOCUMENT`, `E_IO`).
* **Example**:
  ```bash
  hwp-ai style-table /tmp/hwp-ai-examples/st.hwpx --preset official --sum
  ```
  Text output:
  ```text
  [OK] Styled table(s) in /tmp/hwp-ai-examples/st.hwpx
  ```
  JSON output (`--json`):
  ```json
  {"ok":true,"command":"style-table","file":"/tmp/hwp-ai-examples/st.hwpx","preset":"official","tables":1,"sum":true,"avg":false}
  ```

---

### 2.13 `table-layout`
Set explicit column widths (`mm`), row heights (`mm`), horizontal table alignment, and header-row behavior for a specific table.

* **Syntax**:
  ```text
  hwp-ai table-layout <file> [--table <0-based-idx>] [--widths "<w1,w2,...>"] [--heights "<h1,h2,...>"] [--align left|center|right] [--header|--no-header] [--json]
  ```
* **Arguments & Defaults**:
  | Option | Default | Description |
  |---|---|---|
  | `--table <int>` | `0` | 0-based table index. |
  | `--widths "<csv>"` | *(keep current)* | Comma-separated column widths in `mm`. Count must match column count; empty or `0` entries use automatic width. |
  | `--heights "<csv>"` | *(keep current)* | Comma-separated row heights in `mm`. Count must match row count; empty or `0` entries use default height. |
  | `--align <align>` | *(keep current)* | Table alignment on page: `left`, `center`, `right`. |
  | `--header` / `--no-header` | *(keep current)* | Treat row 0 as a repeating header row (`--header`) or a plain data/form row (`--no-header`). |
* **Exit Codes / Error Codes**: `0`, `1` (`E_USAGE`, `E_INVALID_OPTION`), `3` (`E_FILE_NOT_FOUND`, `E_INVALID_DOCUMENT`, `E_IO`), `4` (`E_TABLE_INDEX`).
* **Example**:
  ```bash
  hwp-ai table-layout /tmp/hwp-ai-examples/st.hwpx --table 0 --widths "50,55,55" --heights "8,8,8,8" --align center --header
  ```
  Text output:
  ```text
  [OK] Updated layout of table[0] -> /tmp/hwp-ai-examples/st.hwpx
  ```
  JSON output (`--json`):
  ```json
  {"ok":true,"command":"table-layout","file":"/tmp/hwp-ai-examples/st.hwpx","table":0,"align":"CENTER","header":true,"widthsMm":[50,55,55],"heightsMm":[8,8,8,8]}
  ```

---

### 2.14 `cell`
Modify text, background color, font, alignment, and borders of selected cells in a table.

* **Syntax**:
  ```text
  hwp-ai cell <file> [--table <0-based-idx>] [--row "<selector>"] [--col "<selector>"] [--text "<text>"] [--bg "#RRGGBB"] [--color "#RRGGBB"] [--font "<font>"] [--size <pt>] [--bold|--no-bold] [--align left|center|right|justify] [--valign top|center|bottom] [--border "<spec>"|none] [--outline "<spec>"|none] [--border-left "<spec>"] [--border-right "<spec>"] [--border-top "<spec>"] [--border-bottom "<spec>"] [--json]
  ```
* **Arguments & Defaults**:
  | Option | Default | Description |
  |---|---|---|
  | `--table <int>` | `0` | 0-based table index. |
  | `--row "<sel>"`, `--col "<sel>"` | `*` (all rows/cols) | 0-based selector (`*`, `0`, `0,2`, `1-3`). |
  | `--text "<text>"` | *(keep current)* | Replace cell text (`\n` creates multiple lines). Fails with `E_FIELD_CONFLICT` if the cell contains a `CLICK_HERE` field. |
  | `--bg "#RRGGBB"`, `--color "#RRGGBB"` | *(keep current)* | Cell background color and text color. |
  | `--font "<name>"`, `--size <pt>` | *(keep current)* | Font family and size in points. |
  | `--bold` / `--no-bold` | *(keep current)* | Enable or disable bold text. |
  | `--align <h>`, `--valign <v>` | *(keep current)* | Horizontal (`left`, `center`, `right`, `justify`) and vertical (`top`, `center`, `bottom`) alignment. |
  | `--border`, `--outline`, `--border-left/right/top/bottom` | *(keep current)* | Border spec `TYPE[:widthMm[:#RRGGBB]]` or `none`. Applied in order: `--border` (all 4 sides), `--outline` (outer edges of selection), then individual side flags. |
* **Exit Codes / Error Codes**: `0`, `1` (`E_USAGE`, `E_INVALID_OPTION`), `3` (`E_FILE_NOT_FOUND`, `E_INVALID_DOCUMENT`, `E_IO`), `4` (`E_TABLE_INDEX`, `E_CELL_INDEX`, `E_FIELD_CONFLICT`).
* **Example**:
  ```bash
  hwp-ai cell /tmp/hwp-ai-examples/st.hwpx --table 0 --row 0 --col "*" --bg "#EEF3F8" --bold --align center
  ```
  Text output:
  ```text
  [OK] Updated 3 cell(s) in table[0] -> /tmp/hwp-ai-examples/st.hwpx
  ```
  JSON output (`--json`):
  ```json
  {"ok":true,"command":"cell","file":"/tmp/hwp-ai-examples/st.hwpx","table":0,"updatedCells":3}
  ```

---

### 2.15 `merge-cells`
Merge a rectangular range of cells `(r1, c1)..(r2, c2)` in a table.

* **Syntax**:
  ```text
  hwp-ai merge-cells <file> [--table <0-based-idx>] --r1 <int> --c1 <int> --r2 <int> --c2 <int> [--json]
  ```
* **Arguments & Defaults**:
  | Option | Default | Description |
  |---|---|---|
  | `--table <int>` | `0` | 0-based table index. |
  | `--r1`, `--c1`, `--r2`, `--c2` | `0`, `0`, `0`, `1` | 0-based start/end row and column indices. |
* **Exit Codes / Error Codes**: `0`, `1` (`E_USAGE`), `3` (`E_FILE_NOT_FOUND`, `E_INVALID_DOCUMENT`, `E_IO`), `4` (`E_TABLE_INDEX`, `E_CELL_INDEX`).
* **Example**:
  ```bash
  hwp-ai merge-cells /tmp/hwp-ai-examples/mc.hwpx --table 0 --r1 0 --c1 1 --r2 0 --c2 2
  ```
  Text output:
  ```text
  [OK] Merged cells (0,1)..(0,2) in /tmp/hwp-ai-examples/mc.hwpx
  ```
  JSON output (`--json`):
  ```json
  {"ok":true,"command":"merge-cells","file":"/tmp/hwp-ai-examples/mc.hwpx","table":0,"r1":0,"c1":1,"r2":0,"c2":2}
  ```

---

### 2.16 `split-cell`
Unmerge a previously merged cell or split a cell into additional rows and columns.

* **Syntax**:
  ```text
  hwp-ai split-cell <file> [--table <0-based-idx>] --row <int> --col <int> [--rows <int>] [--cols <int>] [--json]
  ```
* **Arguments & Defaults**:
  | Option | Default | Description |
  |---|---|---|
  | `--table <int>` | `0` | 0-based table index. |
  | `--row <int>`, `--col <int>` | `0`, `0` | 0-based target cell coordinates. |
  | `--rows <int>`, `--cols <int>` | `2`, `1` | Number of rows/columns when splitting an unmerged cell. |
* **Exit Codes / Error Codes**: `0`, `1` (`E_USAGE`), `3` (`E_FILE_NOT_FOUND`, `E_INVALID_DOCUMENT`, `E_IO`), `4` (`E_TABLE_INDEX`, `E_CELL_INDEX`).
* **Example**:
  ```bash
  hwp-ai split-cell /tmp/hwp-ai-examples/mc.hwpx --table 0 --row 0 --col 1 --rows 1 --cols 2
  ```
  Text output:
  ```text
  [OK] Split cell (0,1) in /tmp/hwp-ai-examples/mc.hwpx
  ```
  JSON output (`--json`):
  ```json
  {"ok":true,"command":"split-cell","file":"/tmp/hwp-ai-examples/mc.hwpx","table":0,"row":0,"col":1,"rows":1,"cols":2}
  ```

---

### 2.17 `field`
Create one or more HWP click-here (`CLICK_HERE`) fields by replacing a placeholder string (`--match`), targeting a specific table cell (`--table`/`--row`/`--col`), or appending to a paragraph (`--paragraph`).

* **Syntax**:
  ```text
  hwp-ai field <file> (--match "<placeholder>" [--all] [--paragraph <N>] | --table <T> --row <R> --col <C> [--match "<placeholder>"] | --paragraph <N>) [--name "<fieldName>"] --direction "<prompt>" [--help-text "<help>"] [--value "<initialValue>"] [--json]
  ```
* **Arguments & Defaults**:
  | Option | Default | Description |
  |---|---|---|
  | `--match "<placeholder>"` | *(none)* | Placeholder token to replace (e.g., `@applicant`). |
  | `--name "<fieldName>"` | Derived from `--match` (strips `@`, `{}`, `[]`) | Field identifier used by `fields` and `fill`. |
  | `--direction "<prompt>"` | *(required)* | Prompt shown inside the empty click-here field. Missing `--direction` fails with `E_USAGE`. The prompt is visible to the person filling in the document, so **write it in the document's language** (for a Korean document, write a Korean prompt), not in the language of the command line. |
  | `--help-text "<help>"` | `""` | Tooltip/status help text. |
  | `--value "<val>"` | `""` | Initial field value (must not contain `--match`). |
  | `--all` | `false` | Replace all occurrences of `--match` instead of only the first. |
  | `--table <T>`, `--row <R>`, `--col <C>` | `-1` | Target a specific 0-based table cell. |
  | `--paragraph <N>` | `-1` | Target a specific 0-based body paragraph. |
* **Exit Codes / Error Codes**: `0`, `1` (`E_USAGE`), `3` (`E_FILE_NOT_FOUND`, `E_INVALID_DOCUMENT`, `E_IO`), `4` (`E_NO_MATCH`, `E_FIELD_CONFLICT`, `E_TABLE_INDEX`, `E_CELL_INDEX`, `E_PARAGRAPH_INDEX`).
* **Example**:
  ```bash
  hwp-ai field /tmp/hwp-ai-examples/form.hwpx --match "@applicant" --name "applicant" --direction "Enter applicant name" --help-text "Full legal name"
  ```
  (This example document is in English, so the prompt is in English.)
  Text output:
  ```text
  [OK] Added 1 click-here field(s) 'applicant' in /tmp/hwp-ai-examples/form.hwpx
  ```
  JSON output (`--json`):
  ```json
  {"ok":true,"command":"field","file":"/tmp/hwp-ai-examples/form.hwpx","name":"department","direction":"Enter department","added":1}
  ```

---

### 2.18 `fields`
List all click-here (`CLICK_HERE`) fields in the document along with their current values, prompts, help strings, and locations.

* **Syntax**:
  ```text
  hwp-ai fields <file> [--json]
  ```
* **Arguments & Defaults**:
  | Option | Default | Description |
  |---|---|---|
  | `<file>` | *(required)* | Input document path. |
* **Exit Codes / Error Codes**: `0`, `1` (`E_USAGE`), `3` (`E_FILE_NOT_FOUND`, `E_INVALID_DOCUMENT`, `E_IO`).
* **Example**:
  ```bash
  hwp-ai fields /tmp/hwp-ai-examples/form.hwpx
  ```
  Default output (without `--json`):
  ```json
  [{"name":"applicant","value":"","direction":"Enter applicant name","help":"Full legal name","location":"table 0 row 0 col 1"},
   {"name":"department","value":"","direction":"Enter department","help":"Current team","location":"table 0 row 1 col 1"}]
  ```
  JSON envelope output (`--json`):
  ```json
  {"ok":true,"command":"fields","file":"/tmp/hwp-ai-examples/form.hwpx","count":2,"fields":[{"name":"applicant","value":"","direction":"Enter applicant name","help":"Full legal name","location":"table 0 row 0 col 1"},{"name":"department","value":"","direction":"Enter department","help":"Current team","location":"table 0 row 1 col 1"}]}
  ```

---

### 2.19 `fill`
Populate click-here fields by name from `--set "name=value"` arguments and/or a UTF-8 `key=value` file (`--from`), saving in place or to `--out`.

* **Syntax**:
  ```text
  hwp-ai fill <file> --set "<name>=<value>" [--set ...] [--from <values.txt>] [--encoding <name>] [--out <out.hwpx>] [--no-overwrite] [--allow-missing] [--json]
  ```
* **Arguments & Defaults**:
  | Option | Default | Description |
  |---|---|---|
  | `--set "<name>=<value>"` | *(at least one `--set` or `--from`)* | Field assignment (repeatable). `\n` inserts a line break inside table cells. |
  | `--from <values.txt>` | *(none)* | Text file with `name=value` lines (`#` comments and blank lines ignored). BOMs (UTF-8, UTF-16, UTF-32) are detected automatically; otherwise strict UTF-8 is used unless `--encoding` is given. |
  | `--encoding <name>` | *(BOM or strict UTF-8)* | Explicit text encoding for `--from` (for example `utf-8`, `utf-16le`, `cp949`, `euc-kr`). |
  | `--out <path>` | `<file>` (in-place) | Destination file path (must end in `.hwpx`, `.hwp`, or `.hml`). |
  | `--no-overwrite` | `false` | Refuse atomically with `E_FILE_EXISTS` (exit code `3`) if the destination file already exists. |
  | `--allow-missing` | `false` | Succeed even if some specified field names do not exist in the document. |
* **Exit Codes / Error Codes**: `0`, `1` (`E_USAGE`, `E_INVALID_OPTION`), `3` (`E_FILE_NOT_FOUND`, `E_FILE_EXISTS`, `E_INVALID_DOCUMENT`, `E_IO`), `4` (`E_FIELD_NOT_FOUND`).
* **Example**:
  ```bash
  hwp-ai fill /tmp/hwp-ai-examples/form.hwpx --set "applicant=Jane Doe" --set "department=Platform Engineering" --out /tmp/hwp-ai-examples/form-filled.hwpx
  ```
  Text output:
  ```text
  [OK] Filled 2 field(s) -> /tmp/hwp-ai-examples/form-filled.hwpx
  ```
  JSON output (`--json`):
  ```json
  {"ok":true,"command":"fill","file":"/tmp/hwp-ai-examples/form.hwpx","out":"/tmp/hwp-ai-examples/form-filled.hwpx","filled":2,"missing":[]}
  ```

---

### 2.20 `read`
Read document page setup, tables, body paragraphs, and footnotes in `context`, `markdown`, or `json` format.

* **Syntax**:
  ```text
  hwp-ai read <file> [--format context|markdown|json] [--json]
  ```
* **Arguments & Defaults**:
  | Option | Default | Description |
  |---|---|---|
  | `--format <fmt>` | `context` (or `json` when `--json` is set) | `context` (structured summary with `[Page Setup: ...]`, `[Table #N ...]`, `[Body Paragraphs]`, `[Footnotes]`), `markdown` (`md`), or `json`. |
* **Exit Codes / Error Codes**: `0`, `1` (`E_USAGE`, `E_INVALID_OPTION`), `2` (`E_UNSUPPORTED`), `3` (`E_FILE_NOT_FOUND`, `E_INVALID_DOCUMENT`, `E_IO`).
* **Example**:
  ```bash
  hwp-ai read /tmp/hwp-ai-examples/form-filled.hwpx --format context
  ```
  Text output (`--format context`):
  ```text
  [Page Setup: A4 (210.0x297.0mm, portrait), margins T20.0/B15.0/L30.0/R30.0/H15.0/F15.0/G0.0mm, 1 column(s)]
  [Table #1 (2x2, 0 empty cell(s))]
  | Applicant | Jane Doe |
  | Department | Platform Engineering |

  [Body Paragraphs]
  Application Form
  ```
  Text output (`--format markdown`):
  ```markdown
  Application Form
  | Applicant | Jane Doe |
  | --- | --- |
  | Department | Platform Engineering |
  ```
  JSON output (`--json`):
  ```json
  {"ok":true,"command":"read","file":"/tmp/hwp-ai-examples/form-filled.hwpx","format":"json","text":"[Page Setup: A4 (210.0x297.0mm, portrait), margins T20.0/B15.0/L30.0/R30.0/H15.0/F15.0/G0.0mm, 1 column(s)]\n[Table #1 (2x2, 0 empty cell(s))]\n| Applicant | Jane Doe |\n| Department | Platform Engineering |\n\n[Body Paragraphs]\nApplication Form","title":"form-filled.hwpx","pageSetup":{"paperType":"A4","widthMm":210.0,"heightMm":297.0,"landscape":false,"topMm":20.0,"bottomMm":15.0,"leftMm":30.0,"rightMm":30.0,"headerMm":15.0,"footerMm":15.0,"gutterMm":0.0,"columns":1,"headerText":"","footerText":"","pageNumberPos":"None"},"blocks":[{"kind":"paragraph","style":"Normal","font":"Arial","sizePt":10.0,"bold":false,"align":"JUSTIFY","text":"Application Form"},{"kind":"table","caption":"","rows":[["Applicant","Jane Doe"],["Department","Platform Engineering"]]}],"footnotes":[]}
  ```

---

### 2.21 `stats`
Compute character counts (with and without spaces), word count, line count, paragraph count, table count, footnote count, estimated page count, and 200-cell manuscript (`wongoji200`) pages.

* **Syntax**:
  ```text
  hwp-ai stats <file> [--json]
  ```
* **Arguments & Defaults**:
  | Option | Default | Description |
  |---|---|---|
  | `<file>` | *(required)* | Input document path. |
* **Exit Codes / Error Codes**: `0`, `1` (`E_USAGE`), `3` (`E_FILE_NOT_FOUND`, `E_INVALID_DOCUMENT`, `E_IO`).
* **Example**:
  ```bash
  hwp-ai stats /tmp/hwp-ai-examples/form-filled.hwpx
  ```
  Default output (without `--json`):
  ```json
  {"charWithSpaces":63,"charWithoutSpaces":60,"words":8,"lines":5,"paragraphs":1,"tables":1,"footnotes":0,"pages":1,"wongoji200":0.3 }
  ```
  JSON envelope output (`--json`):
  ```json
  {"ok":true,"command":"stats","file":"/tmp/hwp-ai-examples/form-filled.hwpx","charWithSpaces":63,"charWithoutSpaces":60,"words":8,"lines":5,"paragraphs":1,"tables":1,"footnotes":0,"pages":1,"wongoji200":0.3}
  ```

---

### 2.21b `layout`
Compute the page layout of an `.hwpx` or `.hwp` document without the desktop word processor: page count, the paragraph each page starts at, and which tables split across pages. Use it after editing to check that a document still fits the intended number of pages.

How it works:
* Paragraphs last laid out by the desktop word processor carry its stored line layout; `layout` reads it, so page breaks for unedited documents match the word processor (`"mode":"stored"`).
* Paragraphs without a stored layout (created or edited by `hwp-ai`) are measured with embedded font width tables (spaces count as half an em and may shrink by the paragraph's `condense` percent, as the word processor does) (`"mode":"computed"` or `"mixed"`). Page breaks near them are estimates and a `W_LAYOUT_ESTIMATED` warning is printed.
* Floating objects (text wrapped around, behind, or in front of text) are not used when measuring and produce `W_FLOATING_IGNORED`. Tables crossing a page boundary produce `W_TABLE_SPLIT`. Fonts without a width table produce `W_FONT_SUBSTITUTED`.
* Warnings go to `stderr` and are also listed in the JSON `warnings` array.

* **Syntax**:
  ```text
  hwp-ai layout <file.hwpx|.hwp> [--detail] [--verify] [--json]
  ```
* **Arguments & Defaults**:
  | Option | Default | Description |
  |---|---|---|
  | `<file.hwpx\|.hwp>` | *(required)* | Input document. The format is detected from the content. For HWP 5.0 `.hwp`, only the stored line layout is used (text is not measured): a `.hwp` without one (for example written by `hwp-ai`) returns `E_UNSUPPORTED`, as do HWP 3.0 and `.hml`; convert with `export` to `.hwpx` first. `--verify` needs `.hwpx`. |
  | `--detail` | off | Also list every top-level paragraph with its pages, line count, and source (`stored`, `computed`, `stored-heights`). |
  | `--verify` | off | Measure every unedited plain-text paragraph as if it had no stored layout and compare the line breaks with the stored ones. Adds `verify` (`checked`, `matched`, `multiLineChecked`, `multiLineMatched`, up to 20 `mismatches`). Use it to judge how far measured page breaks can be trusted for a document's fonts. |
* **Output fields (`--json`)**: `pages`, `mode`, `storedParagraphs`, `measuredParagraphs`, `sections[]` (paper and body size in mm, columns, first/last page), `pageStarts[]` (one entry per page: `page`, `section`, `paragraph`, `continued` = the page starts inside a paragraph that began on an earlier page, `preview`), `tables[]` (`startPage`, `endPage`, `split`, `inline`, `heightMm`), `warnings[]`, and with `--detail` `paragraphs[]`.
* **Exit Codes / Error Codes**: `0`, `1` (`E_USAGE`), `2` (`E_UNSUPPORTED` for `.hwp` without a stored layout, HWP 3.0, `.hml`, or `--verify` on `.hwp`), `3` (`E_FILE_NOT_FOUND`, `E_INVALID_DOCUMENT`, `E_IO`).
* **Example**:
  ```bash
  hwp-ai layout /tmp/hwp-ai-examples/report.hwpx
  ```
  Default output (without `--json`):
  ```text
  warning: W_LAYOUT_ESTIMATED: 6 paragraph(s) have no stored layout and were measured; page breaks near them are estimates.
  pages: 3 (mode: computed; stored paragraphs: 0, measured paragraphs: 6)
  section 0: pages 1-3, paper 210.0x297.0 mm, body 150.0x232.0 mm, columns 1
  table: section 0 paragraph 5, 3 rows, pages 3-3 (inline)
  page 1 starts at paragraph 0.0: Quarterly Report
  page 2 starts inside paragraph 0.2: This paragraph is long enough to wrap ac
  page 3 starts inside paragraph 0.3: This paragraph is long enough to wrap ac
  ```
  JSON envelope output (`--json`):
  ```json
  {"ok":true,"command":"layout","file":"/tmp/hwp-ai-examples/report.hwpx","pages":3,"mode":"computed","storedParagraphs":0,"measuredParagraphs":6,"sections":[{"index":0,"firstPage":1,"lastPage":3,"paperWidthMm":210.0,"paperHeightMm":297.0,"bodyWidthMm":150.0,"bodyHeightMm":232.0,"columns":1}],"pageStarts":[{"page":1,"section":0,"paragraph":0,"continued":false,"preview":"Quarterly Report"},{"page":2,"section":0,"paragraph":2,"continued":true,"preview":"This paragraph is long enough to wrap ac"},{"page":3,"section":0,"paragraph":3,"continued":true,"preview":"This paragraph is long enough to wrap ac"}],"tables":[{"section":0,"paragraph":5,"rows":3,"startPage":3,"endPage":3,"split":false,"inline":true,"heightMm":13.6}],"warnings":["W_LAYOUT_ESTIMATED: 6 paragraph(s) have no stored layout and were measured; page breaks near them are estimates."]}
  ```

---

### 2.22 `export`
Convert a document between `.hwpx`, `.hwp`, and `.hml` formats, or draw its pages to `.pdf` or `.png` without the desktop word processor.

* **Syntax**:
  ```text
  hwp-ai export <in.hwpx|.hwp|.hml> --out <out.hwpx|.hwp|.hml|.pdf|.png> [--page N] [--dpi 150] [--no-overwrite] [--json]
  ```
* **Arguments & Defaults**:
  | Option | Default | Description |
  |---|---|---|
  | `<inFile>` | *(required)* | Source document path. |
  | `--out <outFile>` | *(required)* | Output path ending in `.hwpx`, `.hwp`, `.hml`, `.pdf` or `.png`. Any other extension (for example `.txt`) fails with `E_INVALID_OPTION`. |
  | `--page <N>` | all pages | `.pdf`/`.png` only: draw just page `N` (1-based). |
  | `--dpi <N>` | `150` | `.png` only: resolution, `36` to `600`. |
  | `--no-overwrite` | `false` | Refuse atomically with `E_FILE_EXISTS` (exit code `3`) if `--out` — or any page file that multi-page `.png` export would write — already exists (rolling back any newly written pages of the same invocation on concurrent conflict). |
* **Drawing (`.pdf`, `.png`)**:
  * Pages follow the same layout as `layout`: the line layout the word processor stored in each paragraph is used where present; other paragraphs are measured, so their line and page breaks are estimates (`W_LAYOUT_ESTIMATED` from `layout`).
  * Text, tables (borders, fills, merged cells, rows split across pages, repeated header rows), pictures (PNG, JPEG, BMP, GIF), text boxes, shapes (rectangles, ellipses, lines with arrow heads, polygons, arcs, curves and groups, with solid or gradient fills), footnotes, headers and footers, page numbers, automatic numbering and bullets are drawn. Footnotes sit at the bottom of the page under a separator line; paragraphs that `hwp-ai` measures leave room for them, and `layout` counts pages the same way. Equations, charts, OLE objects, text art and endnotes are not drawn and are reported as warnings on `stderr`.
  * Installed fonts are used by name. A font that is not installed is drawn with the bundled Nanum Myeongjo (serif faces) or Nanum Gothic (other faces) at the original character positions (`W_FONT_SUBSTITUTED`), so line breaks do not change. Set the environment variable `HWPAI_RENDER_FONTS=bundled` to draw every face with the bundled fonts, so the output is the same on every machine (the test suite uses this to compare pages against stored pictures).
  * `.pdf`: one file with every page; text can be selected and copied; only the glyphs used are embedded.
  * `.png`: one file per page, named `<name>-1.png`, `<name>-2.png`, ... (zero-padded to the page count); with `--page`, or for a one-page document, exactly `--out`.
  * `.hwp` and `.hml` input is drawn from a converted copy (`W_RENDER_CONVERTED`); convert to `.hwpx` first for the closest result.
* **Exit Codes / Error Codes**: `0`, `1` (`E_USAGE`, `E_INVALID_OPTION`, including an unsupported output extension, `--page` past the last page and `--dpi` outside 36 to 600), `2` (`E_UNSUPPORTED` when drawing `.pdf`/`.png` from an input that is not `.hwpx`, `.hwp` or `.hml`), `3` (`E_FILE_NOT_FOUND`, `E_FILE_EXISTS`, `E_INVALID_DOCUMENT`, `E_IO`).
* **Example**:
  ```bash
  hwp-ai export /tmp/hwp-ai-examples/form-filled.hwpx --out /tmp/hwp-ai-examples/form-filled.hwp
  ```
  Text output:
  ```text
  [OK] Exported /tmp/hwp-ai-examples/form-filled.hwpx -> /tmp/hwp-ai-examples/form-filled.hwp
  ```
  JSON output (`--json`):
  ```json
  {"ok":true,"command":"export","source":"/tmp/hwp-ai-examples/form-filled.hwpx","out":"/tmp/hwp-ai-examples/form-filled.hwp","format":"hwp"}
  ```
  Drawing to PDF and PNG:
  ```bash
  hwp-ai export /tmp/hwp-ai-examples/form-filled.hwpx --out /tmp/hwp-ai-examples/form-filled.pdf --json
  hwp-ai export /tmp/hwp-ai-examples/form-filled.hwpx --out /tmp/hwp-ai-examples/form-filled.png --page 1 --dpi 100 --json
  ```
  JSON output:
  ```json
  {"ok":true,"command":"export","source":"/tmp/hwp-ai-examples/form-filled.hwpx","out":"/tmp/hwp-ai-examples/form-filled.pdf","format":"pdf","pages":1,"writtenPages":[1],"files":["/tmp/hwp-ai-examples/form-filled.pdf"]}
  {"ok":true,"command":"export","source":"/tmp/hwp-ai-examples/form-filled.hwpx","out":"/tmp/hwp-ai-examples/form-filled.png","format":"png","pages":1,"writtenPages":[1],"files":["/tmp/hwp-ai-examples/form-filled.png"],"dpi":100}
  ```

---

### 2.23 `help`
Display usage information for all commands or a single command without modifying any files.

* **Syntax**:
  ```text
  hwp-ai help [<command>] [--json]
  hwp-ai <command> --help [--json]
  ```
* **Output**: the text output (for people) ends with the attribution sentence required by the terms of Hancom's public HWP format specification (Korean, see `NOTICE`). This sentence is the only Korean text in the CLI's own output. With `--json` (and the MCP tool `hwp_help`) the sentence is left out: `{"ok":true,"command":"help","topic":null,"usage":[...]}`.
* **Exit Codes**: `0`.

---

### 2.23a `setup`
Install `hwp-ai` for people. Also starts when the binary is opened by double-click with no arguments: on Windows when Explorer created the console for it, on macOS when Finder opened Terminal.app (`TERM_PROGRAM=Apple_Terminal`) in the home folder with input and output on a terminal. In every other case (pipes, agents, CI, SSH, iTerm, an editor's terminal, Linux) `hwp-ai` with no arguments prints the help. Agents should not run setup unless the user asks.

* **Syntax**:
  ```text
  hwp-ai setup [--yes] [--root <dir> | --no-root] [--no-path] [--no-apps]
  ```
* **Folders the AI may open**: on a console, without `--yes`, `--root` or `--no-root`, the wizard first asks: the Documents folder (default), the whole user folder, one folder chosen in a folder window (a typed or dropped path where no window is available), or no limit. The current registration is preselected, so running setup again is how the choice is changed. On Windows, setup adds a Start menu entry "hwp-ai setup" (its name is translated in Korean) that opens the wizard again.
* **Steps** (the wizard shows the whole plan and asks once; `--yes` skips the questions):
  1. Copy the running binary to `%LOCALAPPDATA%\Programs\hwp-ai\hwp-ai.exe` (Windows) or `~/.local/bin/hwp-ai` (macOS, Linux). Skipped when it already runs from there. If an AI app is running the installed copy, the wizard names the app and asks whether to end it and copy again (default no).
  2. Add that folder to `PATH`: the user `Path` in the registry (Windows) or an `export PATH=...` line in the shell's startup file: `~/.zshrc` for zsh (also on macOS when `SHELL` is not set), `~/.bashrc` for bash on Linux, and on macOS for bash the first existing of `~/.bash_profile`, `~/.bash_login`, `~/.profile` (`~/.bash_profile` when none exists), because Terminal.app starts login shells.
  3. Use the folders the MCP server may open (`--root`; `--no-root` for no limit; default: the Documents folder).
  4. Register `hwp-ai mcp --root <dir>` (`hwp-ai mcp` with no limit) with each AI app found: Claude Desktop (`claude_desktop_config.json`: `~/Library/Application Support/Claude/` on macOS, `~/.config/Claude/` on Linux, `%LOCALAPPDATA%\Claude-Data\<package>\` or `%APPDATA%\Claude\` on Windows), Claude Code (`claude mcp add --scope user`), Cursor (`~/.cursor/mcp.json`), Codex (`[mcp_servers.hwp-ai]` in `~/.codex/config.toml`). Other entries in those files are kept. A JSON file with comments is not changed and is reported as a failure.
* **Note**: the limit applies to the MCP server. Agents with a shell (Claude Code, Codex) can also run the `hwp-ai` command directly, which has no folder limit.
* **Options**: `--no-path` skips step 2, `--no-apps` skips step 4. Messages are Korean when the system language is Korean (`HWPAI_LANG=en|ko` overrides).
* **Exit Codes**: `0` (all chosen steps done, or cancelled), `1` (`E_INVALID_OPTION`), `3` (a step failed; the summary lists it).

---

### 2.23b `mcp`
Run a Model Context Protocol server on stdio for MCP clients that have no shell (desktop chat apps, editors). Each tool call runs the matching CLI command with `--json`, so results and error codes are the same as on the command line.

* **Syntax**:
  ```text
  hwp-ai mcp [--root <dir>]
  ```
* **Arguments & Defaults**:
  | Option | Default | Description |
  |---|---|---|
  | `--root <dir>` | `HWPAI_ROOT` environment variable, else none | Every file path must resolve inside this folder; relative paths are resolved against it. Paths outside it, including through symbolic links (also links whose target does not exist yet) and Windows junctions, fail with `E_PATH_OUTSIDE_ROOT`. A root that is given but blank or not a full path (`--root ""`, `--root .`, a blank or relative `HWPAI_ROOT`) is refused at start with `E_USAGE` (fail closed, it never means "no root"). Without a root, any path the user account can reach is allowed and the server prints a warning on `stderr`. |
* **Tools**:
  | Tool | CLI command | Writes files |
  |---|---|---|
  | `hwp_read` | `read` (`format`: `markdown` default, `context`, `json`; `markdown` and `context` return plain text) | No |
  | `hwp_create` | `create` (`text`, `table`, `template`; `overwrite`: replace an existing file, default `false`) | Yes |
  | `hwp_insert_text` | `insert-text` (creates the file if it does not exist; `force`) | Yes |
  | `hwp_replace` | `replace` (`nth`, `force`) | Yes |
  | `hwp_fields` | `fields` | No |
  | `hwp_fill` | `fill` (`values` is an object of field name to value; `out`, `allow_missing`, `force`; `overwrite`: replace an existing `out` file, default `false`) | Yes |
  | `hwp_layout` | `layout` (`detail`) | No |
  | `hwp_stats` | `stats` | No |
  | `hwp_export` | `export` (`page` and `dpi` for `.pdf`/`.png`; `overwrite`: replace existing output file(s) including multi-page PNG page files, default `false`; `force`) | Yes |
  | `hwp_command` | `template`, `page-setup`, `columns`, `header-footer`, `page-border`, `format`, `set-table`, `merge-cells`, `split-cell`, `style-table`, `table-layout`, `cell`, `field`, `footnote` (14 commands; options passed as an `args` string array; a whole command line in `command`, such as `format doc.hwpx --bold`, is also split into command, file and options; `overwrite` applies to `template` and `--out` paths; `force`) | Yes |
  | `hwp_help` | `help` | No |
* **Files and extensions**:
  * `file` must end in `.hwpx`, `.hwp` or `.hml` in every tool; `hwp_export` `out` may also end in `.pdf` or `.png`; `hwp_fill` `out` must end in `.hwpx`, `.hwp` or `.hml`. A link is followed first: the name and the file it points to must both end in an allowed extension. Anything else fails with `E_INVALID_OPTION` (so `hwp_create` cannot write `.txt`, `.sh`, `.exe` or `.docx` names).
  * Windows: names with a `:` after the drive (alternate data streams) and reserved device names (`CON`, `NUL`, `COM1`, ...) fail with `E_INVALID_OPTION`.
  * `hwp_create`, `hwp_fill` (when `out` is a different file than `file`), `hwp_export` (including every page file that a multi-page `.png` export will write), and `hwp_command` (`template` or `--out` to a different file) do not replace an existing file: they fail with `E_FILE_EXISTS` unless `overwrite` is `true`. Ask the user before setting `overwrite`.
* **`hwp_command` limits**:
  * Allowed commands are exactly the 14 listed above. `sign-image` is not offered, because it reads a picture from any path; use the CLI for it. Commands that have their own tool (`read`, `export`, `insert-text`, ...), `mcp`, `setup` and the unsupported commands fail with `E_USAGE`.
  * Refused in `args` (the match ignores case and also covers the `--name=value` form): `--image` (`E_USAGE`), `--force` (`E_USAGE`, use the `force` parameter), `--help`, `-h` and `/?` (`E_USAGE`, use `hwp_help`). `--json` is dropped because the server always adds it.
  * `--out` and `--from` in `args` are resolved like any other path (inside the root, links resolved, `--out` must end in an allowed document extension), except `--from` of `page-border`, which is `paper` or `body` and not a path.
* **Behavior**:
  * A CLI failure is returned as a tool result with `isError: true` and the CLI's JSON error object (`{"ok":false,"error":{"code":"E_...","message":"..."}}`) as text. `stderr` warnings (such as `W_FORMAT_SIMPLIFIED`) are returned as a second text item. Errors the server raises before it runs the CLI (`E_FILE_EXISTS`, `E_PATH_OUTSIDE_ROOT`, `E_INVALID_OPTION`, `E_USAGE`) use the same shape.
  * Real newlines in text arguments become paragraph or cell line breaks (the CLI's `\n`).
  * Free text (`text`, `table`, `after`, `old`, `new`) is passed to the CLI as `--name=value`, so a value such as `--force`, `-h` or `--json` is stored as paragraph text and never read as an option.
  * `--force` is never added unless the tool's `force` argument is `true`; `--force` inside `hwp_command` `args` is refused with `E_USAGE`.
  * A tool call that runs longer than 120 seconds is stopped (`E_IO`). A request line larger than 16 MB is refused with `-32600`, and a child that prints more than 16 MB is stopped (`E_IO`).
  * Malformed requests get JSON-RPC errors: invalid JSON `-32700`, a message that is not a valid request (for example a `method` that is not a string) `-32600`, unknown method `-32601`, unknown tool or missing or mistyped argument `-32602`, unexpected server failure `-32603` (fixed text, no paths). No message stops the server.
* **Client configuration example** (JSON used by most MCP clients):
  ```json
  {
    "mcpServers": {
      "hwp-ai": {
        "command": "/home/user/.local/bin/hwp-ai",
        "args": ["mcp", "--root", "/home/user/documents"]
      }
    }
  }
  ```
  For Claude Code: `claude mcp add hwp-ai -- hwp-ai mcp --root /home/user/documents`.
* **Exit Codes / Error Codes**: `0` when stdin closes, `1` (`E_USAGE`) for an unknown option or a blank or non-absolute root, `3` (`E_FILE_NOT_FOUND`) when the root folder does not exist, `3` (`E_IO`) when links in the root cannot be resolved.

---

### 2.24 Unsupported Commands (`E_UNSUPPORTED`, Exit Code `2`)
The following commands need features of the desktop editor (signature drawing, an assistant panel) and always return exit code `2` with error code `E_UNSUPPORTED` on every platform:
* `hwp-ai sign <file> ...`
* `hwp-ai sign-stamp <file> ...`
* `hwp-ai sign-request <file> ...`
* `hwp-ai request-sign <file> ...`
* `hwp-ai ask <file> ...`

Example:
```bash
hwp-ai ask /tmp/hwp-ai-examples/form-filled.hwpx --prompt "Summarize" --json
```
Output (exit code `2`):
```json
{"ok":false,"error":{"code":"E_UNSUPPORTED","message":"Command 'ask' is not supported in the CLI."}}
```

---

## 3. End-to-End Workflow Examples

### 3.1 Building a Formatted Document Form
```bash
hwp-ai create /tmp/hwp-ai-workflows/notice.hwpx --text "Project Kickoff Notice\nAll team leads are requested to attend." --table "Date|Room|Organizer\n2026-11-05 14:00|Conference Room A|PMO" --json
# {"ok":true,"command":"create","file":"/tmp/hwp-ai-workflows/notice.hwpx","template":null,"paragraphs":2,"tables":1}

hwp-ai page-setup /tmp/hwp-ai-workflows/notice.hwpx --paper A4 --orientation portrait --preset default --json
# {"ok":true,"command":"page-setup","file":"/tmp/hwp-ai-workflows/notice.hwpx","paper":"A4","orientation":"portrait","widthMm":210.0,"heightMm":297.0,"marginsMm":{"top":20.0,"bottom":15.0,"left":30.0,"right":30.0,"header":15.0,"footer":15.0,"gutter":0.0}}

hwp-ai format /tmp/hwp-ai-workflows/notice.hwpx --match "Project Kickoff Notice" --font "Arial" --size 18 --bold --color "#1F4E79" --align center --space-after 10 --json
# {"ok":true,"command":"format","file":"/tmp/hwp-ai-workflows/notice.hwpx","formattedParagraphs":1}

hwp-ai style-table /tmp/hwp-ai-workflows/notice.hwpx --preset official --json
# {"ok":true,"command":"style-table","file":"/tmp/hwp-ai-workflows/notice.hwpx","preset":"official","tables":1,"sum":false,"avg":false}

hwp-ai table-layout /tmp/hwp-ai-workflows/notice.hwpx --table 0 --widths "45,65,40" --heights "9,9" --align center --header --json
# {"ok":true,"command":"table-layout","file":"/tmp/hwp-ai-workflows/notice.hwpx","table":0,"align":"CENTER","header":true,"widthsMm":[45,65,40],"heightsMm":[9,9]}
```

### 3.2 Creating and Filling Click-Here Fields
```bash
hwp-ai create /tmp/hwp-ai-workflows/request-form.hwpx --text "Equipment Request Form" --table "Requester|@requester\nDepartment|@department\nItem|@item" --json
# {"ok":true,"command":"create","file":"/tmp/hwp-ai-workflows/request-form.hwpx","template":null,"paragraphs":1,"tables":1}

hwp-ai table-layout /tmp/hwp-ai-workflows/request-form.hwpx --table 0 --widths "40,110" --heights "10,10,10" --no-header --align center --json
# {"ok":true,"command":"table-layout","file":"/tmp/hwp-ai-workflows/request-form.hwpx","table":0,"align":"CENTER","header":false,"widthsMm":[40,110],"heightsMm":[10,10,10]}

hwp-ai cell /tmp/hwp-ai-workflows/request-form.hwpx --table 0 --col 0 --bg "#EEF3F8" --bold --align center --json
# {"ok":true,"command":"cell","file":"/tmp/hwp-ai-workflows/request-form.hwpx","table":0,"updatedCells":3}

hwp-ai field /tmp/hwp-ai-workflows/request-form.hwpx --match "@requester" --name "requester" --direction "Enter full name" --json
# {"ok":true,"command":"field","file":"/tmp/hwp-ai-workflows/request-form.hwpx","name":"requester","direction":"Enter full name","added":1}

hwp-ai field /tmp/hwp-ai-workflows/request-form.hwpx --match "@department" --name "department" --direction "Enter department name" --json
# {"ok":true,"command":"field","file":"/tmp/hwp-ai-workflows/request-form.hwpx","name":"department","direction":"Enter department name","added":1}

hwp-ai field /tmp/hwp-ai-workflows/request-form.hwpx --match "@item" --name "item" --direction "Enter requested equipment" --json
# {"ok":true,"command":"field","file":"/tmp/hwp-ai-workflows/request-form.hwpx","name":"item","direction":"Enter requested equipment","added":1}

hwp-ai fields /tmp/hwp-ai-workflows/request-form.hwpx --json
# {"ok":true,"command":"fields","file":"/tmp/hwp-ai-workflows/request-form.hwpx","count":3,"fields":[{"name":"requester","value":"","direction":"Enter full name","help":"","location":"table 0 row 0 col 1"},{"name":"department","value":"","direction":"Enter department name","help":"","location":"table 0 row 1 col 1"},{"name":"item","value":"","direction":"Enter requested equipment","help":"","location":"table 0 row 2 col 1"}]}

hwp-ai fill /tmp/hwp-ai-workflows/request-form.hwpx --set "requester=Alex Kim" --set "department=Security Operations" --set "item=Hardware Security Key" --out /tmp/hwp-ai-workflows/request-filled.hwpx --json
# {"ok":true,"command":"fill","file":"/tmp/hwp-ai-workflows/request-form.hwpx","out":"/tmp/hwp-ai-workflows/request-filled.hwpx","filled":3,"missing":[]}
```

### 3.3 Editing Tables (Adding Tables, Merging/Splitting Cells, Borders, Summary Rows)
```bash
hwp-ai create /tmp/hwp-ai-workflows/budget.hwpx --text "Department Budget Summary" --json
# {"ok":true,"command":"create","file":"/tmp/hwp-ai-workflows/budget.hwpx","template":null,"paragraphs":1,"tables":0}

hwp-ai set-table /tmp/hwp-ai-workflows/budget.hwpx --new --rows "Category|Q1|Q2\nInfrastructure|120|140\nOperations|80|95" --json
# {"ok":true,"command":"set-table","file":"/tmp/hwp-ai-workflows/budget.hwpx","rows":3,"cols":3,"newTable":true}

hwp-ai style-table /tmp/hwp-ai-workflows/budget.hwpx --preset official --sum --json
# {"ok":true,"command":"style-table","file":"/tmp/hwp-ai-workflows/budget.hwpx","preset":"official","tables":1,"sum":true,"avg":false}

hwp-ai set-table /tmp/hwp-ai-workflows/budget.hwpx --new --rows "Title|@title|\nOwner|@owner|Status" --json
# {"ok":true,"command":"set-table","file":"/tmp/hwp-ai-workflows/budget.hwpx","rows":2,"cols":3,"newTable":true}

hwp-ai merge-cells /tmp/hwp-ai-workflows/budget.hwpx --table 1 --r1 0 --c1 1 --r2 0 --c2 2 --json
# {"ok":true,"command":"merge-cells","file":"/tmp/hwp-ai-workflows/budget.hwpx","table":1,"r1":0,"c1":1,"r2":0,"c2":2}

hwp-ai split-cell /tmp/hwp-ai-workflows/budget.hwpx --table 1 --row 0 --col 1 --rows 1 --cols 2 --json
# {"ok":true,"command":"split-cell","file":"/tmp/hwp-ai-workflows/budget.hwpx","table":1,"row":0,"col":1,"rows":1,"cols":2}

hwp-ai cell /tmp/hwp-ai-workflows/budget.hwpx --table 0 --row 0 --col "*" --bg "#DCE3EE" --bold --align center --border-bottom "SOLID:0.4:#1F3864" --json
# {"ok":true,"command":"cell","file":"/tmp/hwp-ai-workflows/budget.hwpx","table":0,"updatedCells":3}
```

### 3.4 Page Setup, Header, Footer, Page Numbers, Page Border, and Columns
```bash
hwp-ai create /tmp/hwp-ai-workflows/paged.hwpx --text "Executive Summary\nSection body paragraph." --json
# {"ok":true,"command":"create","file":"/tmp/hwp-ai-workflows/paged.hwpx","template":null,"paragraphs":2,"tables":0}

hwp-ai page-setup /tmp/hwp-ai-workflows/paged.hwpx --paper A4 --orientation portrait --top 18 --bottom 15 --left 22 --right 22 --header 10 --footer 10 --json
# {"ok":true,"command":"page-setup","file":"/tmp/hwp-ai-workflows/paged.hwpx","paper":"A4","orientation":"portrait","widthMm":210.0,"heightMm":297.0,"marginsMm":{"top":18.0,"bottom":15.0,"left":22.0,"right":22.0,"header":10.0,"footer":10.0,"gutter":0.0}}

hwp-ai header-footer /tmp/hwp-ai-workflows/paged.hwpx --header "2026 Annual Review" --footer "Internal Use Only" --page-number bottom-center --num-format DIGIT --header-align right --footer-align center --header-line "SOLID:0.25:#1F3864" --hide-first --json
# {"ok":true,"command":"header-footer","file":"/tmp/hwp-ai-workflows/paged.hwpx","headerText":"2026 Annual Review","footerText":"Internal Use Only","headerAlign":"RIGHT","footerAlign":"CENTER","headerLine":"SOLID:0.25:#1F3864","pageNumberPos":"BottomCenter","pageNumberFormat":"DIGIT","hideFirstPage":true}

hwp-ai page-border /tmp/hwp-ai-workflows/paged.hwpx --type THICK_SLIM --width 0.7 --color "#1F3864" --offset 11 --from paper --header-inside --footer-inside --json
# {"ok":true,"command":"page-border","file":"/tmp/hwp-ai-workflows/paged.hwpx","type":"THICK_SLIM","widthMm":0.7,"color":"#1F3864","offsetMm":11,"from":"paper","headerInside":true,"footerInside":true,"backgroundColor":"#FFFFFF"}

hwp-ai columns /tmp/hwp-ai-workflows/paged.hwpx --count 2 --gap 8 --line --json
# {"ok":true,"command":"columns","file":"/tmp/hwp-ai-workflows/paged.hwpx","count":2,"gapMm":8.0,"line":true}
```

### 3.5 Exporting to `.hwp` / `.hml` and Checking Document Statistics
```bash
hwp-ai export /tmp/hwp-ai-workflows/request-filled.hwpx --out /tmp/hwp-ai-workflows/request-filled.hwp --json
# {"ok":true,"command":"export","source":"/tmp/hwp-ai-workflows/request-filled.hwpx","out":"/tmp/hwp-ai-workflows/request-filled.hwp","format":"hwp"}

hwp-ai export /tmp/hwp-ai-workflows/request-filled.hwpx --out /tmp/hwp-ai-workflows/request-filled.hml --json
# {"ok":true,"command":"export","source":"/tmp/hwp-ai-workflows/request-filled.hwpx","out":"/tmp/hwp-ai-workflows/request-filled.hml","format":"hml"}

hwp-ai stats /tmp/hwp-ai-workflows/request-filled.hwp --json
# {"ok":true,"command":"stats","file":"/tmp/hwp-ai-workflows/request-filled.hwp","charWithSpaces":93,"charWithoutSpaces":87,"words":13,"lines":7,"paragraphs":1,"tables":1,"footnotes":0,"pages":1,"wongoji200":0.5}
```
