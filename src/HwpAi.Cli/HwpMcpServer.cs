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
    // =========================================================================
    // MCP server (hwp-ai mcp)
    //
    // Speaks the Model Context Protocol over stdio: one JSON-RPC 2.0 message per
    // line on stdin, one per line on stdout. Each tool call runs this same
    // executable as a child process with --json, so the MCP tools return exactly
    // what the CLI returns and share its error codes. Nothing but protocol
    // messages is written to stdout; diagnostics go to stderr.
    // =========================================================================

    public static class HwpMcpServer
    {
        private const string ServerName = "hwp-ai";
        private const string ServerVersion = "0.4.0";
        private const string DefaultProtocolVersion = "2025-06-18";
        private static readonly string[] SupportedProtocolVersions = { "2025-06-18", "2025-03-26", "2024-11-05" };
        private const int ChildTimeoutMs = 120000;
        // A request line or a child's output larger than this is refused (memory guard).
        private const int MaxLineChars = 16 * 1024 * 1024;
        private const int MaxChildOutputChars = 16 * 1024 * 1024;
        // More links than this while resolving one path counts as a loop.
        private const int MaxLinkHops = 40;

        // Extensions a tool may read or write. Anything else (for example .docx, .bashrc) is refused,
        // because the engine would write an .hwpx archive over it.
        private static readonly string[] DocExt = { ".hwpx", ".hwp", ".hml" };
        private static readonly string[] ExportExt = { ".hwpx", ".hwp", ".hml", ".pdf", ".png" };

        // Commands reachable through the generic hwp_command tool. Commands that have
        // their own tool, and commands the CLI does not support, are not listed.
        // sign-image is deliberately not listed: it reads a picture from any path (--image).
        private static readonly string[] GenericCommands =
        {
            "template", "page-setup", "columns", "header-footer", "page-border", "format",
            "set-table", "merge-cells", "split-cell", "style-table", "table-layout", "cell",
            "field", "footnote"
        };

        // Relaxed escaping keeps Korean text and quotes readable for the model. Output is never HTML.
        private static readonly JsonSerializerOptions WireJson = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        private static string _root;
        private static TextWriter _out;

        public static int Run(string[] args)
        {
            string rootArg = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--root" && i + 1 < args.Length) rootArg = args[++i];
                else if (args[i] == "--help" || args[i] == "-h")
                {
                    Console.Error.WriteLine("Usage: hwp-ai mcp [--root <dir>]");
                    Console.Error.WriteLine("Runs an MCP server on stdio. --root (or HWPAI_ROOT) limits every file path to that folder.");
                    return CliExitCodes.Ok;
                }
                else
                {
                    Console.Error.WriteLine("error: E_USAGE: Unknown option '" + args[i] + "'. Usage: hwp-ai mcp [--root <dir>]");
                    return CliExitCodes.Usage;
                }
            }

            // A root that is given but blank or relative fails closed instead of meaning "no root".
            string envRoot = Environment.GetEnvironmentVariable("HWPAI_ROOT");
            string root = rootArg ?? envRoot;
            if (root != null)
            {
                string source = rootArg != null ? "--root" : "HWPAI_ROOT";
                if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
                {
                    Console.Error.WriteLine("error: E_USAGE: " + source + " must be a full folder path (for example /home/me/Documents or C:\\Users\\me\\Documents), got '" + root + "'.");
                    return CliExitCodes.Usage;
                }
                string full = Path.GetFullPath(root);
                if (!Directory.Exists(full))
                {
                    Console.Error.WriteLine("error: E_FILE_NOT_FOUND: Root folder does not exist: " + full);
                    return CliExitCodes.FileError;
                }
                string canonical;
                try { canonical = CanonicalPath(full, null); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    Console.Error.WriteLine("error: E_IO: Could not resolve links in the root folder " + full + ": " + ex.Message);
                    return CliExitCodes.FileError;
                }
                if (canonical == null || !Directory.Exists(canonical))
                {
                    Console.Error.WriteLine("error: E_IO: Could not resolve links in the root folder " + full + ".");
                    return CliExitCodes.FileError;
                }
                _root = canonical.Length > Path.GetPathRoot(canonical).Length
                    ? canonical.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    : canonical;
            }
            // Say which folder the tools may touch, so a wrong or missing limit is visible in the client's log.
            Console.Error.WriteLine(_root != null
                ? "hwp-ai mcp: root folder: " + _root
                : "hwp-ai mcp: warning: no root folder (--root or HWPAI_ROOT); every path the client sends is allowed.");

            _out = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));

            string line;
            bool tooLong;
            while ((line = ReadBoundedLine(input, out tooLong)) != null)
            {
                if (tooLong)
                {
                    WriteError(null, -32600, "Invalid Request: message larger than " + (MaxLineChars / (1024 * 1024)) + " MB");
                    continue;
                }
                if (line.Trim().Length == 0) continue;
                JsonNode msg;
                try { msg = JsonNode.Parse(line); }
                catch (JsonException)
                {
                    WriteError(null, -32700, "Parse error");
                    continue;
                }
                if (msg is JsonArray batch)
                {
                    // Batches were removed from the protocol in 2025-06-18; answer each item anyway.
                    foreach (JsonNode item in batch) HandleMessageSafe(item);
                }
                else
                {
                    HandleMessageSafe(msg);
                }
            }
            return CliExitCodes.Ok;
        }

        // Reads one line of at most MaxLineChars characters. A longer line is read to its end,
        // dropped, and reported through tooLong. Returns null at the end of the input.
        private static string ReadBoundedLine(TextReader reader, out bool tooLong)
        {
            tooLong = false;
            var sb = new StringBuilder();
            bool any = false;
            int c;
            while ((c = reader.Read()) != -1)
            {
                any = true;
                if (c == '\n') break;
                if (tooLong) continue;
                if (sb.Length >= MaxLineChars)
                {
                    tooLong = true;
                    sb.Clear();
                    continue;
                }
                sb.Append((char)c);
            }
            if (!any) return null;
            if (sb.Length > 0 && sb[sb.Length - 1] == '\r') sb.Length--;
            return sb.ToString();
        }

        // No message, however malformed, may stop the server.
        private static void HandleMessageSafe(JsonNode msg)
        {
            try
            {
                HandleMessage(msg);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("hwp-ai mcp: invalid message: " + ex);
                try { WriteError(null, -32600, "Invalid Request"); } catch (Exception) { }
            }
        }

        private static string StringOrNull(JsonNode n)
        {
            return n is JsonValue v && v.TryGetValue(out string s) ? s : null;
        }

        private static void HandleMessage(JsonNode msg)
        {
            JsonObject obj = msg as JsonObject;
            if (obj == null)
            {
                WriteError(null, -32600, "Invalid Request");
                return;
            }
            JsonNode id;
            string method;
            bool isRequest;
            try
            {
                // Reading a property can throw (duplicate keys); a method that is not a string is invalid.
                id = obj["id"];
                method = StringOrNull(obj["method"]);
                isRequest = obj.ContainsKey("id") && method != null;
                if (method == null && obj.ContainsKey("method"))
                {
                    WriteError(obj.ContainsKey("id") ? id : null, -32600, "Invalid Request");
                    return;
                }
            }
            catch (Exception)
            {
                WriteError(null, -32600, "Invalid Request");
                return;
            }
            if (method == null)
            {
                // A response from the client (we never send requests) or garbage; ignore.
                return;
            }

            try
            {
                switch (method)
                {
                    case "initialize":
                        if (isRequest) WriteResult(id, Initialize(obj["params"] as JsonObject));
                        return;
                    case "ping":
                        if (isRequest) WriteResult(id, new JsonObject());
                        return;
                    case "tools/list":
                        if (isRequest) WriteResult(id, new JsonObject { ["tools"] = BuildToolList() });
                        return;
                    case "tools/call":
                        if (isRequest) WriteResult(id, CallTool(obj["params"] as JsonObject));
                        return;
                    default:
                        if (method.StartsWith("notifications/", StringComparison.Ordinal)) return;
                        if (isRequest) WriteError(id, -32601, "Method not found: " + method);
                        return;
                }
            }
            catch (McpInvalidParamsException ex)
            {
                if (isRequest) WriteError(id, -32602, ex.Message);
            }
            catch (Exception ex)
            {
                // Details stay in the server log; the client gets a fixed text (no paths or stack traces).
                Console.Error.WriteLine("hwp-ai mcp: internal error: " + ex);
                if (isRequest) WriteError(id, -32603, "Internal error");
            }
        }

        private static JsonObject Initialize(JsonObject p)
        {
            string requested = p != null ? StringOrNull(p["protocolVersion"]) : null;
            string version = requested != null && SupportedProtocolVersions.Contains(requested) ? requested : DefaultProtocolVersion;
            return new JsonObject
            {
                ["protocolVersion"] = version,
                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                ["serverInfo"] = new JsonObject { ["name"] = ServerName, ["version"] = ServerVersion },
                ["instructions"] =
                    "hwp-ai edits Korean word-processor documents (.hwpx, .hwp, .hml) in place without the desktop word processor. " +
                    "Edits keep text boxes, shapes and pictures. If a tool fails with E_CONTENT_LOSS, tell the user what would be lost " +
                    "and set force=true only after the user accepts. After edits, hwp_layout reports page breaks; measured results are estimates. " +
                    "Write click-here prompts and inserted text in the document's own language."
            };
        }

        // ------------------------------------------------------------------ tools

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

        // ------------------------------------------------------------- tool calls

        private static JsonObject CallTool(JsonObject p)
        {
            if (p == null) throw new McpInvalidParamsException("Missing params.");
            string name = StringOrNull(p["name"]);
            JsonObject a = p["arguments"] as JsonObject ?? new JsonObject();

            var argv = new List<string>();
            bool returnTextField = false;
            try
            {
                switch (name)
                {
                    case "hwp_read":
                    {
                        string format = OptStr(a, "format") ?? "markdown";
                        if (format != "markdown" && format != "context" && format != "json")
                            return ToolError("E_INVALID_OPTION", "format must be markdown, context or json.");
                        argv.AddRange(new[] { "read", ReqPath(a, "file", DocExt), "--format", format });
                        returnTextField = format != "json";
                        break;
                    }
                    case "hwp_create":
                    {
                        string file = ReqPath(a, "file", DocExt);
                        RefuseExisting(file, OptBool(a, "overwrite"));
                        argv.AddRange(new[] { "create", file });
                        // Free text goes as --name=value so the CLI never reads it as a flag (--force, -h, --json).
                        AddOpt(argv, "--text", Multiline(OptStr(a, "text")));
                        AddOpt(argv, "--table", Multiline(OptStr(a, "table")));
                        AddOpt(argv, "--template", OptStr(a, "template"));
                        break;
                    }
                    case "hwp_insert_text":
                        argv.AddRange(new[] { "insert-text", ReqPath(a, "file", DocExt) });
                        AddOpt(argv, "--text", Multiline(ReqStr(a, "text")));
                        AddOpt(argv, "--after", OptStr(a, "after"));
                        break;
                    case "hwp_replace":
                        argv.AddRange(new[] { "replace", ReqPath(a, "file", DocExt) });
                        AddOpt(argv, "--old", ReqStr(a, "old"));
                        AddOpt(argv, "--new", OptStr(a, "new") ?? "");
                        string nthOpt = OptIntText(a, "nth");
                        if (nthOpt != null) { argv.Add("--nth"); argv.Add(nthOpt); }
                        break;
                    case "hwp_fields":
                        argv.AddRange(new[] { "fields", ReqPath(a, "file", DocExt) });
                        break;
                    case "hwp_fill":
                    {
                        string file = ReqPath(a, "file", DocExt);
                        argv.AddRange(new[] { "fill", file });
                        JsonObject values = a["values"] as JsonObject;
                        if (values == null || values.Count == 0) throw new McpInvalidParamsException("values must be an object with at least one field.");
                        foreach (var kv in values)
                        {
                            if (kv.Key.Contains('=')) return ToolError("E_INVALID_OPTION", "Field name must not contain '=': " + kv.Key);
                            string v = kv.Value == null ? "" : (kv.Value.GetValueKind() == JsonValueKind.String ? (string)kv.Value : kv.Value.ToJsonString(WireJson));
                            argv.Add("--set");
                            argv.Add(kv.Key + "=" + Multiline(v));
                        }
                        string outPath = OptPath(a, "out", DocExt);
                        if (outPath != null)
                        {
                            if (!string.Equals(outPath, file, PathComparison()))
                                RefuseExisting(outPath, OptBool(a, "overwrite"));
                            argv.Add("--out");
                            argv.Add(outPath);
                        }
                        if (OptBool(a, "allow_missing")) argv.Add("--allow-missing");
                        break;
                    }
                    case "hwp_layout":
                        argv.AddRange(new[] { "layout", ReqPath(a, "file", DocExt) });
                        if (OptBool(a, "detail")) argv.Add("--detail");
                        break;
                    case "hwp_stats":
                        argv.AddRange(new[] { "stats", ReqPath(a, "file", DocExt) });
                        break;
                    case "hwp_export":
                    {
                        string file = ReqPath(a, "file", DocExt);
                        string outPath = ReqPath(a, "out", ExportExt);
                        string pageOpt = OptIntText(a, "page"), dpiOpt = OptIntText(a, "dpi");
                        bool overwrite = OptBool(a, "overwrite");
                        bool isPng = outPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
                        // Without page, PNG export writes name-1.png, name-2.png, ... next to out: none of them may be a link.
                        if (isPng)
                            RefuseLinkedPngSiblings(outPath);
                        if (!isPng || pageOpt != null)
                            RefuseExisting(outPath, overwrite);
                        argv.AddRange(new[] { "export", file, "--out", outPath });
                        if (pageOpt != null) { argv.Add("--page"); argv.Add(pageOpt); }
                        if (dpiOpt != null) { argv.Add("--dpi"); argv.Add(dpiOpt); }
                        if (!overwrite) argv.Add("--no-overwrite");
                        break;
                    }
                    case "hwp_command":
                    {
                        // Models often pass the whole command line as "command"
                        // (for example: format "C:\doc.hwpx" --size 20). Split it into
                        // command, file and args instead of failing.
                        string raw = OptStr(a, "command");
                        if (raw == null)
                            throw new McpInvalidParamsException("Missing required argument: command. hwp_command takes command (for example \"format\"), file and args (an array of option words).");
                        if ( raw.Trim().IndexOfAny(new[] { ' ', '\t', '\n' }) >= 0)
                        {
                            List<string> words = SplitCommandLine(raw);
                            if (words.Count > 0 && (words[0] == "hwp-ai" || words[0].EndsWith("hwp-ai.exe", StringComparison.OrdinalIgnoreCase))) words.RemoveAt(0);
                            if (words.Count > 0 && words[0] == "cli") words.RemoveAt(0);
                            if (words.Count > 0) { a["command"] = words[0]; words.RemoveAt(0); }
                            if (OptStr(a, "file") == null && words.Count > 0 && !words[0].StartsWith("--")) { a["file"] = words[0]; words.RemoveAt(0); }
                            var merged = new JsonArray(words.Select(w => (JsonNode)w).ToArray());
                            if (a["args"] is JsonArray given)
                                foreach (JsonNode n in given) merged.Add(n?.DeepClone());
                            a["args"] = merged;
                        }
                        string cmd = ReqStr(a, "command");
                        if (!GenericCommands.Contains(cmd))
                            return ToolError("E_USAGE", "Unknown command '" + cmd + "'. Use one of: " + string.Join(", ", GenericCommands) + ".");
                        string file = ReqPath(a, "file", DocExt);
                        // template writes a fresh document over the file.
                        if (cmd == "template") RefuseExisting(file, OptBool(a, "overwrite"));
                        argv.AddRange(new[] { cmd, file });
                        JsonArray extra = a["args"] as JsonArray;
                        if (a["args"] != null && extra == null) throw new McpInvalidParamsException("args must be an array of strings.");
                        if (extra != null)
                        {
                            var list = new List<string>();
                            foreach (JsonNode n in extra)
                            {
                                if (n == null || n.GetValueKind() != JsonValueKind.String) throw new McpInvalidParamsException("args must be an array of strings.");
                                list.Add((string)n);
                            }
                            for (int i = 0; i < list.Count; i++)
                            {
                                string w = list[i];
                                // The CLI matches option names ignoring case and also reads --name=value.
                                string opt = w, inlineValue = null;
                                int eq = w.StartsWith("--", StringComparison.Ordinal) ? w.IndexOf('=') : -1;
                                if (eq > 2) { opt = w.Substring(0, eq); inlineValue = w.Substring(eq + 1); }
                                if (opt.Equals("--json", StringComparison.OrdinalIgnoreCase)) continue;
                                if (opt.Equals("--force", StringComparison.OrdinalIgnoreCase))
                                    return ToolError("E_USAGE", "Use the force parameter instead of --force in args.");
                                if (IsHelpWord(opt))
                                    return ToolError("E_USAGE", "Use hwp_help for usage.");
                                if (opt.Equals("--image", StringComparison.OrdinalIgnoreCase))
                                    return ToolError("E_USAGE", "--image is not available through hwp_command.");
                                bool isOut = opt.Equals("--out", StringComparison.OrdinalIgnoreCase);
                                bool isFrom = opt.Equals("--from", StringComparison.OrdinalIgnoreCase);
                                // page-border --from is paper|body, not a path.
                                if ((isOut || isFrom) && cmd != "page-border")
                                {
                                    string value = inlineValue ?? (i + 1 < list.Count ? list[++i] : null);
                                    if (value == null)
                                        return ToolError("E_USAGE", opt + " needs a path.");
                                    string scoped = ScopedPath(value, opt, isOut ? DocExt : null);
                                    if (isOut && !string.Equals(scoped, file, PathComparison()))
                                        RefuseExisting(scoped, OptBool(a, "overwrite"));
                                    argv.Add(isOut ? "--out" : "--from");
                                    argv.Add(scoped);
                                    continue;
                                }
                                argv.Add(w.IndexOf('\n') >= 0 ? Multiline(w) : w);
                            }
                        }
                        break;
                    }
                    case "hwp_help":
                    {
                        argv.Add("help");
                        string cmd = OptStr(a, "command");
                        if (!string.IsNullOrEmpty(cmd)) argv.Add(cmd);
                        break;
                    }
                    default:
                        throw new McpInvalidParamsException("Unknown tool: " + name);
                }
            }
            catch (PathScopeException ex)
            {
                return ToolError("E_PATH_OUTSIDE_ROOT", ex.Message);
            }
            catch (McpToolException ex)
            {
                return ToolError(ex.Code, ex.Message);
            }

            if (OptBool(a, "force")) argv.Add("--force");
            argv.Add("--json");
            return RunChild(argv, returnTextField);
        }

        private static bool IsHelpWord(string w)
        {
            return w.Equals("--help", StringComparison.OrdinalIgnoreCase) || w.Equals("-h", StringComparison.OrdinalIgnoreCase) || w == "/?";
        }

        // Tools that write a new file do not replace an existing one unless the caller says so.
        private static void RefuseExisting(string path, bool overwrite)
        {
            if (overwrite) return;
            if (File.Exists(path) || Directory.Exists(path))
                throw new McpToolException("E_FILE_EXISTS", "The file already exists: " + DisplayPath(path) +
                    ". Ask the user before replacing it, then call again with overwrite=true, or choose a new file name.");
        }

        // PNG export without page writes name-1.png, name-2.png, ... in the folder of out.
        // Refuse when one of those names already exists as a link (it would be written through).
        private static void RefuseLinkedPngSiblings(string outPath)
        {
            string dir = Path.GetDirectoryName(outPath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            string prefix = Path.GetFileNameWithoutExtension(outPath) + "-";
            StringComparison cmp = PathComparison();
            try
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(dir))
                {
                    string entryName = Path.GetFileName(entry);
                    if (!entryName.StartsWith(prefix, cmp) || !entryName.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) continue;
                    if (LinkTargetOf(entry) != null)
                        throw new PathScopeException("An existing page file is a link and would be written through: " + DisplayPath(entry));
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                throw new PathScopeException("Could not check the output folder for links: " + DisplayPath(dir));
            }
        }

        private static JsonObject RunChild(List<string> argv, bool returnTextField)
        {
            string exe = Environment.ProcessPath;
            var psi = new ProcessStartInfo
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false),
                CreateNoWindow = true
            };
            // Running as "dotnet hwp-ai.dll": start the same assembly through the host.
            string exeName = Path.GetFileNameWithoutExtension(exe ?? "");
            if (exeName.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                psi.FileName = exe;
                psi.ArgumentList.Add(typeof(HwpMcpServer).Assembly.Location);
            }
            else
            {
                psi.FileName = exe;
            }
            foreach (string s in argv) psi.ArgumentList.Add(s);
            if (_root != null) psi.WorkingDirectory = _root;
            // Stack traces (HWPAI_DEBUG=1) must not reach the model through stderr.
            psi.Environment.Remove("HWPAI_DEBUG");

            string stdout, stderr;
            int exit;
            var overflow = new OutputLimit();
            using (var cts = new CancellationTokenSource())
            using (var proc = Process.Start(psi))
            {
                proc.StandardInput.Close();
                Task<string> outTask = ReadCappedAsync(proc, proc.StandardOutput, overflow, cts.Token);
                Task<string> errTask = ReadCappedAsync(proc, proc.StandardError, overflow, cts.Token);
                if (!proc.WaitForExit(ChildTimeoutMs))
                {
                    try { proc.Kill(true); } catch { }
                    bool exited = false;
                    try { exited = proc.WaitForExit(5000); } catch { }
                    cts.Cancel();
                    try { Task.WhenAll(outTask, errTask).Wait(2000); } catch { }
                    ObserveTask(outTask);
                    ObserveTask(errTask);
                    string suffix = exited ? " and was stopped." : " and could not be confirmed terminated after kill.";
                    return ToolError("E_IO", "The command did not finish within " + (ChildTimeoutMs / 1000) + " seconds" + suffix);
                }
                proc.WaitForExit();
                if (overflow.Exceeded)
                {
                    cts.Cancel();
                    try { Task.WhenAll(outTask, errTask).Wait(2000); } catch { }
                    ObserveTask(outTask);
                    ObserveTask(errTask);
                    return ToolError("E_IO", "The command wrote more than " + (MaxChildOutputChars / (1024 * 1024)) + " MB of output and was stopped.");
                }
                stdout = outTask.GetAwaiter().GetResult().Trim();
                stderr = errTask.GetAwaiter().GetResult().Trim();
                exit = proc.ExitCode;
            }
            if (overflow.Exceeded)
                return ToolError("E_IO", "The command wrote more than " + (MaxChildOutputChars / (1024 * 1024)) + " MB of output and was stopped.");

            var content = new JsonArray();
            string main = stdout;
            if (exit == 0 && returnTextField)
            {
                try
                {
                    var parsed = JsonNode.Parse(stdout) as JsonObject;
                    if (parsed != null && parsed["text"] != null) main = (string)parsed["text"];
                }
                catch (JsonException) { }
            }
            if (main.Length == 0) main = exit == 0 ? "{\"ok\":true}" : "{\"ok\":false,\"error\":{\"code\":\"E_IO\",\"message\":\"The command exited with code " + exit + " and no output.\"}}";
            content.Add(TextContent(main));
            if (stderr.Length > 0) content.Add(TextContent("stderr:\n" + stderr));

            return new JsonObject { ["content"] = content, ["isError"] = exit != 0 };
        }

        private sealed class OutputLimit
        {
            public volatile bool Exceeded;
        }

        private static void ObserveTask(Task t)
        {
            if (t == null) return;
            if (t.IsFaulted)
            {
                _ = t.Exception;
            }
            else if (!t.IsCompleted)
            {
                t.ContinueWith(x => { _ = x.Exception; }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            }
        }

        // Reads a child stream up to MaxChildOutputChars; past that the child is stopped and the rest dropped.
        private static async Task<string> ReadCappedAsync(Process proc, StreamReader reader, OutputLimit limit, CancellationToken ct)
        {
            var sb = new StringBuilder();
            char[] buf = new char[8192];
            try
            {
                int n;
                while ((n = await reader.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false)) > 0)
                {
                    if (limit.Exceeded) continue;
                    if (sb.Length + n > MaxChildOutputChars)
                    {
                        limit.Exceeded = true;
                        sb.Clear();
                        try { proc.Kill(true); } catch { }
                        continue;
                    }
                    sb.Append(buf, 0, n);
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (IOException) when (ct.IsCancellationRequested || limit.Exceeded) { }
            return sb.ToString();
        }

        private static JsonObject ToolError(string code, string message)
        {
            string json = new JsonObject
            {
                ["ok"] = false,
                ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
            }.ToJsonString(WireJson);
            return new JsonObject { ["content"] = new JsonArray { TextContent(json) }, ["isError"] = true };
        }

        private static JsonObject TextContent(string text)
        {
            return new JsonObject { ["type"] = "text", ["text"] = text };
        }

        // ------------------------------------------------------------ arguments

        // The CLI turns the two characters \n into a line break; JSON callers send real newlines.
        private static string Multiline(string s)
        {
            return s == null ? null : s.Replace("\r\n", "\n").Replace("\n", "\\n");
        }

        // Sent as one word, --flag=value: a value such as "--force", "-h" or "--json" can then
        // never be read by the CLI as an option of its own.
        private static void AddOpt(List<string> argv, string flag, string value)
        {
            if (value == null) return;
            argv.Add(flag + "=" + value);
        }

        private static string OptStr(JsonObject a, string key)
        {
            JsonNode n = a[key];
            if (n == null) return null;
            if (n.GetValueKind() != JsonValueKind.String) throw new McpInvalidParamsException(key + " must be a string.");
            return (string)n;
        }

        // Splits a command line into words. Double and single quotes group words;
        // a backslash is kept as is (Windows paths), except \" inside double quotes.
        private static List<string> SplitCommandLine(string line)
        {
            var words = new List<string>();
            var cur = new StringBuilder();
            bool inWord = false;
            char quote = '\0';
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (quote != '\0')
                {
                    if (c == quote) { quote = '\0'; continue; }
                    if (quote == '"' && c == '\\' && i + 1 < line.Length && line[i + 1] == '"') { cur.Append('"'); i++; continue; }
                    cur.Append(c);
                    continue;
                }
                if (c == '"' || c == '\'') { quote = c; inWord = true; continue; }
                if (char.IsWhiteSpace(c))
                {
                    if (inWord) { words.Add(cur.ToString()); cur.Clear(); inWord = false; }
                    continue;
                }
                cur.Append(c);
                inWord = true;
            }
            if (inWord) words.Add(cur.ToString());
            return words;
        }

        private static string ReqStr(JsonObject a, string key)
        {
            string s = OptStr(a, key);
            if (s == null) throw new McpInvalidParamsException("Missing required argument: " + key);
            return s;
        }

        private static bool OptBool(JsonObject a, string key)
        {
            JsonNode n = a[key];
            if (n == null) return false;
            JsonValueKind k = n.GetValueKind();
            if (k == JsonValueKind.True) return true;
            if (k == JsonValueKind.False) return false;
            throw new McpInvalidParamsException(key + " must be a boolean.");
        }

        private static string ReqPath(JsonObject a, string key, string[] allowedExt)
        {
            return ScopedPath(ReqStr(a, key), key, allowedExt);
        }

        private static string OptPath(JsonObject a, string key, string[] allowedExt)
        {
            string s = OptStr(a, key);
            return s == null ? null : ScopedPath(s, key, allowedExt);
        }

        // Windows and macOS (default APFS) compare paths ignoring case; Linux does not.
        private static StringComparison PathComparison()
        {
            return OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        }

        // macOS hands out decomposed (NFD) Korean names; compare in composed form (NFC).
        private static string ForCompare(string path)
        {
            return OperatingSystem.IsMacOS() ? path.Normalize(NormalizationForm.FormC) : path;
        }

        private static string WithSeparator(string dir)
        {
            return dir.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal) ? dir : dir + Path.DirectorySeparatorChar;
        }

        private static bool IsUnderRoot(string path)
        {
            return ForCompare(path).StartsWith(ForCompare(WithSeparator(_root)), PathComparison());
        }

        // Paths shown to the model are relative to the root when they are inside it.
        private static string DisplayPath(string path)
        {
            if (_root != null && path != null && IsUnderRoot(path)) return Path.GetRelativePath(_root, path);
            return path;
        }

        // CON, PRN, AUX, NUL, COM0-9 and LPT0-9 open devices on Windows, with or without an extension.
        private static bool IsWindowsDeviceName(string segment)
        {
            string stem = segment.TrimEnd(' ', '.');
            int dot = stem.IndexOf('.');
            if (dot >= 0) stem = stem.Substring(0, dot);
            stem = stem.TrimEnd(' ').ToUpperInvariant();
            if (stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL") return true;
            return stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                && (char.IsDigit(stem[3]) || stem[3] == '¹' || stem[3] == '²' || stem[3] == '³');
        }

        // With a root, every path must resolve inside it, after every link (also a dangling one)
        // is followed. Without a root, paths are passed through as absolute paths (relative ones
        // resolve against the server's folder). allowedExt null means any extension.
        private static string ScopedPath(string path, string what, string[] allowedExt)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new McpInvalidParamsException(what + " must not be empty.");
            if (path.StartsWith("-", StringComparison.Ordinal)) throw new McpInvalidParamsException(what + " must be a file path, not an option: " + path);
            // C:file (drive-relative) and \file (current-drive-relative) depend on hidden process state.
            if (Path.IsPathRooted(path) && !Path.IsPathFullyQualified(path))
                throw new PathScopeException(what + " must be a full path or a path relative to the root folder: " + path);

            string full = _root == null ? Path.GetFullPath(path) : Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(_root, path));
            if (!Path.IsPathFullyQualified(full))
                throw new PathScopeException(what + " must be a full path or a path relative to the root folder: " + path);

            if (OperatingSystem.IsWindows())
            {
                string pathRoot = Path.GetPathRoot(full) ?? "";
                string below = full.Substring(pathRoot.Length);
                // A colon after the drive part names an NTFS alternate data stream (doc.hwpx:hidden).
                if (below.IndexOf(':') >= 0)
                    throw new McpToolException("E_INVALID_OPTION", what + " must not contain ':' after the drive: " + path);
                foreach (string segment in below.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
                    if (IsWindowsDeviceName(segment))
                        throw new McpToolException("E_INVALID_OPTION", what + " uses a reserved device name (" + segment + "): " + path);
            }

            string result = full;
            if (_root != null)
            {
                if (HasLinkOutsideRoot(full, out string canonical))
                {
                    if (canonical == null)
                        throw new PathScopeException("Path could not be checked for links (too many links or no access): " + path);
                    if (IsUnderRoot(full))
                        throw new PathScopeException("Path goes through a link that leaves the root folder: " + path);
                    throw new PathScopeException("Path is outside the root folder " + _root + ": " + path);
                }
                // The child gets the resolved path, so it opens exactly what was checked.
                result = canonical;
            }

            if (allowedExt != null)
            {
                // Both the given name and the file a link resolves to must be a document.
                foreach (string candidate in new[] { full, result })
                {
                    string ext = (Path.GetExtension(candidate) ?? "").ToLowerInvariant();
                    if (!allowedExt.Contains(ext))
                        throw new McpToolException("E_INVALID_OPTION", what + " must end in " + string.Join(", ", allowedExt) + ": " + path);
                }
            }
            return result;
        }

        // True when the path, with every symbolic link and junction resolved (parent folders,
        // the final name, and dangling links included), is not inside the root. canonical
        // receives the resolved path, or null when it could not be resolved.
        private static bool HasLinkOutsideRoot(string full, out string canonical)
        {
            try
            {
                canonical = CanonicalPath(full, _root);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            {
                canonical = null;
            }
            return canonical == null || !IsUnderRoot(canonical);
        }

        // The link target of path (also of a dangling link), or null when path is not a link or does not exist.
        private static string LinkTargetOf(string path)
        {
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : (FileSystemInfo)new FileInfo(path);
            try
            {
                return info.LinkTarget;
            }
            catch (Exception ex) when (ex is FileNotFoundException || ex is DirectoryNotFoundException)
            {
                return null;
            }
        }

        // Resolves every link in the path from left to right with the managed file system API, so it
        // works the same on Linux, macOS and Windows. Each link target is resolved again (a link inside
        // a link target is followed too). knownPrefix, when the path starts with it, is a folder that is
        // already resolved and is not walked again. Returns null after MaxLinkHops links (a loop).
        private static string CanonicalPath(string path, string knownPrefix)
        {
            char[] seps = { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };
            // On macOS everything is kept in NFC; APFS and HFS+ open a file by either form.
            string full = ForCompare(Path.GetFullPath(path));
            string prefix = knownPrefix == null ? null : ForCompare(knownPrefix);
            string current;
            List<string> rest;
            if (prefix != null && full.StartsWith(WithSeparator(prefix), PathComparison()))
            {
                current = prefix;
                rest = full.Substring(WithSeparator(prefix).Length).Split(seps, StringSplitOptions.RemoveEmptyEntries).ToList();
            }
            else
            {
                current = Path.GetPathRoot(full);
                rest = full.Substring(current.Length).Split(seps, StringSplitOptions.RemoveEmptyEntries).ToList();
            }
            int hops = 0;
            for (int i = 0; i < rest.Count; i++)
            {
                string next = Path.Combine(current, rest[i]);
                string target = LinkTargetOf(next);
                if (target == null)
                {
                    current = next;
                    continue;
                }
                if (++hops > MaxLinkHops) return null;
                string resolved = ForCompare(Path.GetFullPath(Path.IsPathRooted(target) ? target : Path.Combine(current, target)));
                List<string> remaining = rest.Skip(i + 1).ToList();
                current = Path.GetPathRoot(resolved);
                rest = resolved.Substring(current.Length).Split(seps, StringSplitOptions.RemoveEmptyEntries).Concat(remaining).ToList();
                i = -1;
            }
            return current;
        }

        // ------------------------------------------------------------- output

        private static void WriteResult(JsonNode id, JsonNode result)
        {
            var o = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result };
            _out.WriteLine(o.ToJsonString(WireJson));
        }

        private static void WriteError(JsonNode id, int code, string message)
        {
            var o = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id?.DeepClone(),
                ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
            };
            _out.WriteLine(o.ToJsonString(WireJson));
        }

        private sealed class McpInvalidParamsException : Exception
        {
            public McpInvalidParamsException(string message) : base(message) { }
        }

        private sealed class PathScopeException : Exception
        {
            public PathScopeException(string message) : base(message) { }
        }

        // A tool error with its own code (E_FILE_EXISTS, E_INVALID_OPTION) raised while building the command.
        private sealed class McpToolException : Exception
        {
            public string Code { get; }
            public McpToolException(string code, string message) : base(message) { Code = code; }
        }
    }
}
