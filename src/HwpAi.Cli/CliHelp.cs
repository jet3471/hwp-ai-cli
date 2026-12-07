using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace HwpAiAssistant
{
    public static partial class HwpStandaloneProgram
    {
        private static readonly string[] CliUsageLines =
        {
            "  hwp-ai create <file> [--text \"...\"] [--table \"...\"] [--template official|report|minutes|paper2col] [--no-overwrite] [--json]   # Create a new document (.hwpx/.hwp/.hml)",
            "  hwp-ai template <file> --type <official|report|minutes|paper2col> [--no-overwrite] [--json]   # Create a document from a built-in template",
            "  hwp-ai page-setup <file> [--paper A4|B5|A3|Letter|...] [--orientation portrait|landscape] [--preset default|narrow|wide|official|report] [--top 20] [--bottom 15] [--left 30] [--right 30] [--header 15] [--footer 15] [--gutter 0] [--json]   # Configure paper size, orientation, and margins (mm)",
            "  hwp-ai columns <file> --count <1..4> [--gap 8.0] [--line] [--json]   # Configure multi-column layout (1..4 columns), gap (mm), and divider line",
            "  hwp-ai header-footer <file> [--header \"...\"] [--footer \"...\"] [--page-number bottom-center|bottom-right|top-right|none] [--num-format DIGIT|CIRCLED_DIGIT|ROMAN_CAPITAL|HANGUL_SYLLABLE] [--header-align left|center|right] [--footer-align left|center|right] [--header-line \"SOLID:0.4:#1F3864\"|none] [--hide-first|--show-first] [--json]   # Configure header, footer, and page numbering",
            "  hwp-ai page-border <file> [--type none|SOLID|DOUBLE_SLIM|THICK_SLIM|SLIM_THICK|SLIM_THICK_SLIM|DASH|DOT] [--width 0.5] [--color \"#1F3864\"] [--offset 10] [--from paper|body] [--header-inside|--no-header-inside] [--footer-inside|--no-footer-inside] [--bg \"#FFFFFF\"] [--json]   # Configure page border and background color",
            "  hwp-ai format <file> [--index \"0,2-4\"] [--match \"text\"] [--style \"Normal|Body|Outline 1\"] [--font \"Hamchorom Batang\"] [--size 10] [--bold] [--italic] [--underline] [--color \"#000000\"] [--align justify|left|center|right] [--line-spacing 160] [--space-before 0] [--space-after 0] [--page-break-before|--no-page-break-before] [--json]   # Format paragraphs and characters",
            "  hwp-ai set-table <file> --rows \"col1|col2\\nval1|val2\" [--new] [--json]   # Populate an existing table or append a new table (--new)",
            "  hwp-ai merge-cells <file> [--table 0] --r1 <int> --c1 <int> --r2 <int> --c2 <int> [--json]   # Merge table cells (0-based row and column indices)",
            "  hwp-ai split-cell <file> [--table 0] --row <int> --col <int> [--rows 2] [--cols 1] [--json]   # Unmerge a merged cell or split a cell into rows/columns",
            "  hwp-ai style-table <file> [--preset default|official|blue|gray|academic] [--sum] [--avg] [--json]   # Apply table style preset and optional sum/average formula row",
            "  hwp-ai table-layout <file> [--table 0] [--widths \"25,60,25,60\"] [--heights \"8,,30\"] [--align left|center|right] [--header|--no-header] [--json]   # Set table column widths and row heights (mm), alignment, and header row flag",
            "  hwp-ai cell <file> [--table 0] [--row \"*|0|1-3\"] [--col \"*|0,2\"] [--text \"...\"] [--bg \"#EEF3F8\"] [--bold|--no-bold] [--align left|center|right] [--valign top|center|bottom] [--size 10] [--color \"#000000\"] [--font \"...\"] [--border \"TYPE:width:#RRGGBB\"|none] [--outline \"...\"] [--border-left|--border-right|--border-top|--border-bottom \"...\"] [--json]   # Format selected table cells",
            "  hwp-ai field <file> (--match \"@placeholder\" [--all] [--paragraph N] | --table T --row R --col C [--match \"@placeholder\"] | --paragraph N) [--name \"fieldName\"] --direction \"prompt in the document language\" [--help-text \"help\"] [--value \"initial\"] [--json]   # Create HWP click-here (CLICK_HERE) fields",
            "  hwp-ai fields <file> [--json]                              # List click-here fields and values in the document",
            "  hwp-ai fill <file> --set \"name=value\" [--set ...] [--from values.txt] [--encoding utf-8|cp949] [--out filled.hwpx] [--no-overwrite] [--allow-missing] [--json]   # Fill click-here fields with values",
            "  hwp-ai footnote <file> --text \"note text\" [--type FOOTNOTE|ENDNOTE] [--json]   # Append a footnote or endnote",
            "  hwp-ai insert-text <file> --text \"...\" [--after \"anchor\"] [--json]   # Insert paragraph(s) after matching anchor text or at the end",
            "  hwp-ai replace <file> --old \"search\" --new \"replacement\" [--nth N] [--json]   # Find and replace text across paragraphs and tables (--nth: only the Nth occurrence, .hwpx)",
            "  hwp-ai read <file> [--format context|markdown|json] [--json]   # Read document structure, tables, paragraphs, and footnotes",
            "  hwp-ai stats <file> [--json]                               # Compute character, word, line, paragraph, table, page, and wongoji counts",
            "  hwp-ai layout <file.hwpx|.hwp> [--detail] [--verify] [--json] # Page count, where each page starts, and which tables split across pages (no word processor needed)",
            "  hwp-ai export <in.hwpx|.hwp|.hml> --out <out.hwpx|.hwp|.hml|.pdf|.png> [--page N] [--dpi 150] [--no-overwrite] [--json]   # Convert format, or draw pages to PDF or PNG (one PNG per page: name-1.png, ...)",
            "  hwp-ai mcp [--root <dir>]                                   # Run an MCP server on stdio for MCP clients (HWPAI_ROOT limits file paths to one folder)",
            "  hwp-ai setup [--yes] [--root <dir> | --no-root] [--no-path] [--no-apps]   # Install for people: copy to a user folder, add to PATH, register the MCP server with AI apps (also runs on double-click)",
            "  hwp-ai sign-stamp <file> --name \"...\"                   # (Unsupported in CLI, E_UNSUPPORTED, exit code 2)",
            "  hwp-ai sign-image <file> --image <sign.png|.jpg> --match \"text\" [--nth 1] [--width 18] [--front] [--json]   # Place a signature picture over the Nth occurrence of a text (.hwpx), behind the text unless --front",
            "  hwp-ai sign-request <file> --recipient \"...\"               # (Unsupported in CLI, E_UNSUPPORTED, exit code 2)",
            "  hwp-ai ask <file> --agent <claude|codex|gemini> --prompt \"...\"   # (Unsupported in CLI, E_UNSUPPORTED, exit code 2)"
        };

        private static bool IsCliHelpFlag(string a)
        {
            return a == "--help" || a == "-h" || a == "/?";
        }

        private static void PrintCliHelp(string cmd, bool jsonMode)
        {
            string[] lines = CliUsageLines;
            if (!string.IsNullOrEmpty(cmd))
            {
                string name = cmd == "sign" ? "sign-stamp" : cmd == "request-sign" ? "sign-request" : cmd;
                string[] matched = CliUsageLines.Where(l => l.Contains(" " + name + " ")).ToArray();
                if (matched.Length > 0) lines = matched;
            }
            if (jsonMode)
            {
                string usageJson = string.Join(",", lines.Select(l => "\"" + EscapeCliJson(l.Trim()) + "\"").ToArray());
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "{{\"ok\":true,\"command\":\"help\",\"topic\":{0},\"usage\":[{1}]}}",
                    string.IsNullOrEmpty(cmd) ? "null" : ("\"" + EscapeCliJson(cmd) + "\""),
                    usageJson));
                return;
            }
            Console.WriteLine("hwp-ai (KS X 6101 .hwpx / .hwp / .hml command-line document tool for LLM agents)");
            Console.WriteLine();
            Console.WriteLine("Usage:");
            foreach (string line in lines) Console.WriteLine(line);
            Console.WriteLine();
            Console.WriteLine("Notes:");
            Console.WriteLine("  - The 'cli' prefix is optional (e.g., 'hwp-ai create a.hwpx' and 'hwp-ai cli create a.hwpx' are identical).");
            Console.WriteLine("  - <file> must immediately follow the command name.");
            Console.WriteLine("  - Pass --json to any command for a single structured JSON response on stdout.");
            Console.WriteLine("  - A save that would drop content the engine does not model (text boxes, shapes, pictures, nested HML tables, unknown elements) fails with E_CONTENT_LOSS; pass --force to save anyway.");
            Console.WriteLine("  - Exit codes: 0=ok, 1=usage/invalid option, 2=unsupported, 3=file/document I/O error, 4=target/constraint error.");
            Console.WriteLine();
            // Hancom's HWP format specification terms require this sentence in the help (see NOTICE).
            // Only the text help for people prints it; --json and MCP output for agents leave it out.
            Console.WriteLine(HancomNotice.Text);
        }
    }
}
