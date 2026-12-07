using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace HwpAiAssistant
{
    public static partial class HwpMcpServer
    {
        private static JsonArray BuildToolList()
        {
            JsonObject File(string what) => Str("Path to the " + what + " (.hwpx, .hwp or .hml)." + RootNote());
            JsonObject Force() => new JsonObject
            {
                ["type"] = "boolean",
                ["description"] = "Save even if content the engine does not model would be lost. Set only after the user accepted the loss reported by E_CONTENT_LOSS."
            };
            JsonObject Overwrite(string what) => new JsonObject
            {
                ["type"] = "boolean",
                ["description"] = "Replace " + what + " if it already exists (default false: fails with E_FILE_EXISTS). Set only after the user agreed to replace that file."
            };

            var tools = new JsonArray
            {
                Tool("hwp_read", "Read a document: page setup, tables, paragraphs and footnotes.", true,
                    Props(("file", File("document")),
                          ("format", Enum("Output format. markdown (default) for reading, context for a structured summary with table numbers, json for blocks with formatting.", "markdown", "context", "json"))),
                    "file"),
                Tool("hwp_create", "Create a new document, optionally with text, a table, or a built-in template. An existing file is not replaced unless overwrite is true.", false,
                    Props(("file", File("new document")),
                          ("text", Str("Paragraph text. \\n separates paragraphs.")),
                          ("table", Str("Table rows: cells separated by |, rows by \\n.")),
                          ("template", Enum("Built-in template instead of text/table.", "official", "report", "minutes", "paper2col")),
                          ("overwrite", Overwrite("the file"))),
                    "file"),
                Tool("hwp_insert_text", "Insert paragraphs after the first paragraph containing an anchor, or at the end. Creates the file if it does not exist.", false,
                    Props(("file", File("document")),
                          ("text", Str("Text to insert. \\n separates paragraphs.")),
                          ("after", Str("Case-insensitive anchor text. Omit to append at the end.")),
                          ("force", Force())),
                    "file", "text"),
                Tool("hwp_replace", "Find and replace text in all paragraphs and table cells.", false,
                    Props(("file", File("document")),
                          ("old", Str("Text to find.")),
                          ("new", Str("Replacement. Empty deletes the matches.")),
                          ("nth", Num("Replace only this occurrence (1-based, document order; .hwpx only). Omit to replace all.")),
                          ("force", Force())),
                    "file", "old"),
                Tool("hwp_fields", "List the click-here fields (form fields) of a document with their current values.", true,
                    Props(("file", File("document"))),
                    "file"),
                Tool("hwp_fill", "Fill click-here fields by name.", false,
                    Props(("file", File("document")),
                          ("values", new JsonObject
                          {
                              ["type"] = "object",
                              ["description"] = "Field name to value. A newline inside a value becomes a line break in a table cell.",
                              ["additionalProperties"] = new JsonObject { ["type"] = "string" }
                          }),
                          ("out", Str("Save to this path (.hwpx, .hwp or .hml) instead of overwriting the document." + RootNote())),
                          ("allow_missing", new JsonObject { ["type"] = "boolean", ["description"] = "Succeed even if some field names do not exist." }),
                          ("overwrite", Overwrite("the out file")),
                          ("force", Force())),
                    "file", "values"),
                Tool("hwp_layout", "Compute the page count, where each page starts and which tables split across pages, without the desktop word processor.", true,
                    Props(("file", File("document (.hwpx or .hwp)")),
                          ("detail", new JsonObject { ["type"] = "boolean", ["description"] = "Include per-page detail." })),
                    "file"),
                Tool("hwp_stats", "Count characters, words, lines, paragraphs, tables, footnotes and estimated pages.", true,
                    Props(("file", File("document"))),
                    "file"),
                Tool("hwp_export", "Convert between .hwpx, .hwp and .hml, or draw the pages to .pdf or .png (one PNG per page: name-1.png, name-2.png, ...; a single file when page is given). Existing output files are not replaced unless overwrite is true.", false,
                    Props(("file", File("source document")),
                          ("out", Str("Output path ending in .hwpx, .hwp, .hml, .pdf or .png." + RootNote())),
                          ("page", Num("PDF or PNG only: draw just this page (1-based).")),
                          ("dpi", Num("PNG only: resolution, 36 to 600 (default 150).")),
                          ("overwrite", Overwrite("the out file (or page files for multi-page PNG export)")),
                          ("force", Force())),
                    "file", "out"),
                Tool("hwp_command",
                    "Run any other editing command: " + string.Join(", ", GenericCommands) + ". " +
                    "Pass the command's options as an argument list, for example [\"--match\", \"Title\", \"--bold\", \"--size\", \"16\"]. " +
                    "A whole command line in command (format doc.hwpx --bold) is also accepted. " +
                    "Call hwp_help with the command name for its options.", false,
                    Props(("command", Enum("Command name.", GenericCommands)),
                          ("file", File("document")),
                          ("args", new JsonObject
                          {
                              ["type"] = "array",
                              ["items"] = new JsonObject { ["type"] = "string" },
                              ["description"] = "Options after the file, one array item per word. Do not include --json or --force."
                          }),
                          ("overwrite", Overwrite("the file (template only)")),
                          ("force", Force())),
                    "command", "file"),
                Tool("hwp_help", "Show the usage line of one command, or of all commands.", true,
                    Props(("command", Str("Command name, for example format or cell. Omit for all commands."))))
            };
            return tools;
        }

        private static string RootNote()
        {
            return _root == null ? "" : " Relative paths are resolved inside the server's root folder; paths outside it are refused.";
        }

        private static JsonObject Tool(string name, string description, bool readOnly, JsonObject properties, params string[] required)
        {
            var schema = new JsonObject { ["type"] = "object", ["properties"] = properties };
            if (required.Length > 0) schema["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray());
            return new JsonObject
            {
                ["name"] = name,
                ["description"] = description,
                ["inputSchema"] = schema,
                ["annotations"] = new JsonObject
                {
                    ["readOnlyHint"] = readOnly,
                    ["destructiveHint"] = !readOnly,
                    ["openWorldHint"] = false
                }
            };
        }

        private static JsonObject Props(params (string Name, JsonObject Schema)[] props)
        {
            var o = new JsonObject();
            foreach (var p in props) o[p.Name] = p.Schema;
            return o;
        }

        private static JsonObject Str(string description)
        {
            return new JsonObject { ["type"] = "string", ["description"] = description };
        }

        private static JsonObject Num(string description)
        {
            return new JsonObject { ["type"] = "integer", ["description"] = description };
        }

        private static string OptIntText(JsonObject a, string key)
        {
            JsonNode n = a[key];
            if (n == null) return null;
            if (n.GetValueKind() != JsonValueKind.Number) throw new McpInvalidParamsException(key + " must be an integer.");
            return n.ToJsonString();
        }

        private static JsonObject Enum(string description, params string[] values)
        {
            return new JsonObject
            {
                ["type"] = "string",
                ["description"] = description,
                ["enum"] = new JsonArray(values.Select(v => (JsonNode)v).ToArray())
            };
        }
    }
}
