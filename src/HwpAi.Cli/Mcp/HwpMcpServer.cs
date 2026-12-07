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
        private const string ServerName = "hwp-ai";
        private const string ServerVersion = "0.4.1";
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
