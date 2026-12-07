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
                        bool overwrite = OptBool(a, "overwrite");
                        RefuseExisting(file, overwrite);
                        argv.AddRange(new[] { "create", file });
                        // Free text goes as --name=value so the CLI never reads it as a flag (--force, -h, --json).
                        AddOpt(argv, "--text", Multiline(OptStr(a, "text")));
                        AddOpt(argv, "--table", Multiline(OptStr(a, "table")));
                        AddOpt(argv, "--template", OptStr(a, "template"));
                        if (!overwrite) argv.Add("--no-overwrite");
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
                            bool overwrite = OptBool(a, "overwrite");
                            if (!string.Equals(outPath, file, PathComparison()))
                            {
                                RefuseExisting(outPath, overwrite);
                                if (!overwrite) argv.Add("--no-overwrite");
                            }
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
                        bool overwrite = OptBool(a, "overwrite");
                        // template writes a fresh document over the file.
                        if (cmd == "template") RefuseExisting(file, overwrite);
                        argv.AddRange(new[] { cmd, file });
                        if (cmd == "template" && !overwrite) argv.Add("--no-overwrite");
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
#pragma warning disable IL3000 // Only reached when hosted under 'dotnet hwp-ai.dll', never in a single-file bundle.
                psi.ArgumentList.Add(typeof(HwpMcpServer).Assembly.Location);
#pragma warning restore IL3000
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
    }
}
