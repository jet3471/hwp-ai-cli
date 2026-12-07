using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace HwpAiAssistant
{
    internal static partial class HwpSetup
    {
        private static void DetectApps(List<AiApp> found, List<string> missing)
        {
            string desktop = ClaudeDesktopConfig();
            if (desktop != null) found.Add(new AiApp { Name = "Claude Desktop", Where = desktop, Register = (e, r) => SetJsonServer(desktop, e, r) });
            else missing.Add("Claude Desktop");

            string claudeCli = TestHome != null ? null : FindOnPath(OperatingSystem.IsWindows() ? new[] { "claude.exe", "claude.cmd" } : new[] { "claude" });
            if (claudeCli != null) found.Add(new AiApp { Name = "Claude Code", Where = "claude mcp add --scope user", Register = (e, r) => RegisterClaudeCode(claudeCli, e, r) });
            else missing.Add("Claude Code");

            string cursorDir = Path.Combine(Home, ".cursor");
            if (Directory.Exists(cursorDir))
            {
                string f = Path.Combine(cursorDir, "mcp.json");
                found.Add(new AiApp { Name = "Cursor", Where = f, Register = (e, r) => SetJsonServer(f, e, r) });
            }
            else missing.Add("Cursor");

            string codexHome = TestHome != null ? null : Environment.GetEnvironmentVariable("CODEX_HOME");
            if (string.IsNullOrEmpty(codexHome)) codexHome = Path.Combine(Home, ".codex");
            if (Directory.Exists(codexHome))
            {
                string f = Path.Combine(codexHome, "config.toml");
                found.Add(new AiApp { Name = "Codex", Where = f, Register = (e, r) => SetCodexServer(f, e, r) });
            }
            else missing.Add("Codex");
        }

        private static void RegisterApps(List<AiApp> found, List<string> missing, string exe, string root)
        {
            if (found.Count == 0)
            {
                Add("MCP", "skip", T("app_none"));
                ShowLast();
                return;
            }
            foreach (var app in found)
            {
                string label = "MCP " + app.Name;
                try
                {
                    app.Register(exe, root);
                    Add(label, "ok", T("app_ok", app.Where));
                }
                catch (Exception ex)
                {
                    Add(label, "fail", ex.Message);
                }
                ShowLast();
            }
            if (missing.Count > 0) Add(T("not_found_label"), "skip", string.Join(", ", missing));
        }

        private static string ClaudeDesktopConfig()
        {
            const string file = "claude_desktop_config.json";
            if (OperatingSystem.IsWindows())
            {
                // Store (MSIX) builds can keep their data outside the package in Claude-Data\<package id>.
                string dataRoot = Path.Combine(LocalAppData, "Claude-Data");
                if (Directory.Exists(dataRoot))
                {
                    foreach (string sub in Directory.GetDirectories(dataRoot))
                    {
                        string f = Path.Combine(sub, file);
                        if (File.Exists(f)) return f;
                    }
                }
                string roaming = Path.Combine(RoamingAppData, "Claude");
                if (File.Exists(Path.Combine(roaming, file))) return Path.Combine(roaming, file);
                string packages = Path.Combine(LocalAppData, "Packages");
                if (Directory.Exists(packages))
                {
                    foreach (string pkg in Directory.GetDirectories(packages, "Claude_*"))
                    {
                        string dir = Path.Combine(pkg, "LocalCache", "Roaming", "Claude");
                        if (Directory.Exists(dir)) return Path.Combine(dir, file);
                    }
                }
                if (Directory.Exists(roaming)) return Path.Combine(roaming, file);
                return null;
            }
            string d = OperatingSystem.IsMacOS()
                ? Path.Combine(Home, "Library", "Application Support", "Claude")
                : Path.Combine(Home, ".config", "Claude");
            return Directory.Exists(d) ? Path.Combine(d, file) : null;
        }

        private static string FindOnPath(string[] names)
        {
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string dir in pathEnv.Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                string d = dir.Trim().Trim('"');
                // a relative entry (".", "bin") would resolve against the folder setup was started from
                if (!Path.IsPathFullyQualified(d)) continue;
                foreach (string n in names)
                {
                    try
                    {
                        string f = Path.Combine(d, n);
                        if (File.Exists(f)) return f;
                    }
                    catch { }
                }
            }
            return null;
        }

        private static readonly JsonSerializerOptions JsonOut = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private static void SetJsonServer(string file, string exe, string root)
        {
            JsonObject doc;
            if (File.Exists(file) && new FileInfo(file).Length > 0 && File.ReadAllText(file).Trim().Length > 0)
            {
                JsonNode parsed;
                try { parsed = JsonNode.Parse(File.ReadAllText(file)); }
                catch (JsonException) { throw new InvalidDataException(T("json_bad", file)); }
                doc = parsed as JsonObject;
                if (doc == null) throw new InvalidDataException(T("json_bad", file));
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                doc = new JsonObject();
            }
            JsonNode serversNode = doc["mcpServers"];
            JsonObject servers = serversNode as JsonObject;
            if (servers == null)
            {
                if (serversNode != null) throw new InvalidDataException(T("json_bad", file));
                servers = new JsonObject();
                doc["mcpServers"] = servers;
            }
            // Only command and args are ours; keys the person added (env, disabled, ...) stay.
            JsonObject entry = servers[ServerName] as JsonObject;
            if (entry == null)
            {
                entry = new JsonObject();
                servers[ServerName] = entry;
            }
            entry["command"] = exe;
            entry["args"] = root == null ? new JsonArray("mcp") : new JsonArray("mcp", "--root", root);
            WriteAtomic(file, doc.ToJsonString(JsonOut) + "\n");
        }

        private static void SetCodexServer(string file, string exe, string root)
        {
            string text = File.Exists(file) ? File.ReadAllText(file) : "";
            string nl = text.Contains("\r\n") ? "\r\n" : "\n";
            string block =
                "[mcp_servers." + ServerName + "]" + nl +
                "command = " + TomlString(exe) + nl +
                "args = [" + TomlString("mcp") + (root == null ? "" : ", " + TomlString("--root") + ", " + TomlString(root)) + "]" + nl;

            var lines = new List<string>(text.Length == 0 ? new string[0] : text.Replace("\r\n", "\n").Split('\n'));
            // Forms this line editor cannot replace safely (dotted keys, an inline table, the table twice) are left
            // for the person: writing a second definition would make the whole file invalid for Codex.
            if (lines.Count(l => IsOwnTomlHeader(l.Trim(), false)) > 1 || HasOtherTomlDefinition(lines))
                throw new InvalidDataException(T("toml_manual", file));
            int start = lines.FindIndex(l => IsOwnTomlHeader(l.Trim(), false));
            if (start >= 0)
            {
                int end = start + 1;
                while (end < lines.Count)
                {
                    string t = lines[end].Trim();
                    if (t.StartsWith("[", StringComparison.Ordinal) && !IsOwnTomlHeader(t, true)) break;
                    end++;
                }
                // Keep one blank line before the next table.
                while (end > start + 1 && lines[end - 1].Trim().Length == 0) end--;
                lines.RemoveRange(start, end - start);
                lines.InsertRange(start, block.TrimEnd('\n', '\r').Replace("\r\n", "\n").Split('\n'));
                text = string.Join(nl, lines);
            }
            else
            {
                if (text.Length > 0 && !text.EndsWith("\n", StringComparison.Ordinal)) text += nl;
                if (text.Length > 0) text += nl;
                text += block;
            }
            if (!File.Exists(file)) Directory.CreateDirectory(Path.GetDirectoryName(file));
            WriteAtomic(file, text);
        }

        // The key hwp-ai bare, "quoted" or 'quoted'.
        private static readonly string TomlOwnKey = "(?:" + System.Text.RegularExpressions.Regex.Escape(ServerName) + "|\"" + System.Text.RegularExpressions.Regex.Escape(ServerName) + "\"|'" + System.Text.RegularExpressions.Regex.Escape(ServerName) + "')";

        // [mcp_servers.hwp-ai], [ mcp_servers . 'hwp-ai' ], [mcp_servers."hwp-ai".env] (sub group), with an optional comment.
        private static readonly System.Text.RegularExpressions.Regex TomlOwnHeader = new System.Text.RegularExpressions.Regex(
            @"^\[\s*mcp_servers\s*\.\s*" + TomlOwnKey + @"\s*(?<sub>\.[^\]]*)?\]\s*(?:#.*)?$");

        private static bool IsOwnTomlHeader(string t, bool allowSubTable)
        {
            var m = TomlOwnHeader.Match(t);
            if (!m.Success) return false;
            return !m.Groups["sub"].Success || allowSubTable;
        }

        /// <summary>True when hwp-ai is also defined outside a [mcp_servers.hwp-ai] table: a dotted key at the top
        /// level (mcp_servers.hwp-ai.command = ...) or a key or inline table inside [mcp_servers].</summary>
        private static bool HasOtherTomlDefinition(List<string> lines)
        {
            var topLevel = new System.Text.RegularExpressions.Regex(@"^mcp_servers\s*\.\s*" + TomlOwnKey + @"\s*[.=]");
            var inServers = new System.Text.RegularExpressions.Regex(@"^" + TomlOwnKey + @"\s*[.=]");
            var serversHeader = new System.Text.RegularExpressions.Regex(@"^\[\s*mcp_servers\s*\]\s*(?:#.*)?$");
            bool atTop = true, inServersTable = false;
            foreach (string raw in lines)
            {
                string t = raw.Trim();
                if (t.Length == 0 || t.StartsWith("#", StringComparison.Ordinal)) continue;
                if (t.StartsWith("[", StringComparison.Ordinal))
                {
                    atTop = false;
                    inServersTable = serversHeader.IsMatch(t);
                    continue;
                }
                if (atTop && topLevel.IsMatch(t)) return true;
                if (inServersTable && inServers.IsMatch(t)) return true;
            }
            return false;
        }

        /// <summary>A TOML basic string with every character TOML requires escaped (control characters included),
        /// so no path can make the file invalid for Codex.</summary>
        private static string TomlString(string s)
        {
            var sb = new StringBuilder("\"");
            foreach (char c in s)
            {
                switch (c)
                {
                    case '\b': sb.Append("\\b"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    default:
                        if (c < 0x20 || c == 0x7F) sb.AppendFormat(CultureInfo.InvariantCulture, "\\u{0:X4}", (int)c);
                        else sb.Append(c);
                        break;
                }
            }
            return sb.Append('"').ToString();
        }

        /// <summary>Reverses the escapes of a TOML basic string (the part between the quotes).</summary>
        private static string TomlUnescape(string s)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c != '\\' || i + 1 >= s.Length) { sb.Append(c); continue; }
                char e = s[++i];
                switch (e)
                {
                    case 'b': sb.Append('\b'); break;
                    case 't': sb.Append('\t'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'r': sb.Append('\r'); break;
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case 'u':
                    case 'U':
                        int len = e == 'u' ? 4 : 8;
                        int code;
                        if (i + len < s.Length
                            && int.TryParse(s.Substring(i + 1, len), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out code)
                            && code >= 0 && code <= 0x10FFFF && (code < 0xD800 || code > 0xDFFF))
                        {
                            sb.Append(char.ConvertFromUtf32(code));
                            i += len;
                        }
                        else sb.Append('\\').Append(e);
                        break;
                    default: sb.Append('\\').Append(e); break;
                }
            }
            return sb.ToString();
        }

        /// <summary>Replaces a config file in one step. A linked config (dotfile manager) is updated at its target;
        /// the new file keeps the old permissions (a 0600 file holding tokens stays 0600) and is flushed to disk
        /// before the rename; a failed write leaves no temporary file behind.</summary>
        private static void WriteAtomic(string file, string content)
        {
            string real = file;
            var fi = new FileInfo(file);
            if (fi.LinkTarget != null) real = fi.ResolveLinkTarget(true)?.FullName ?? file;
            string dir = Path.GetDirectoryName(Path.GetFullPath(real));
            string tmp = Path.Combine(dir, "." + Path.GetFileName(real) + "." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    using (var w = new StreamWriter(fs, new UTF8Encoding(false), 4096, true))
                    {
                        w.Write(content);
                        w.Flush();
                    }
                    fs.Flush(true);
                }
                if (!OperatingSystem.IsWindows() && File.Exists(real))
                    File.SetUnixFileMode(tmp, File.GetUnixFileMode(real));
                File.Move(tmp, real, true);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        private static void RegisterClaudeCode(string claude, string exe, string root)
        {
            // Replace an earlier registration; a missing one makes `remove` fail, which is fine.
            RunTool(claude, new[] { "mcp", "remove", "--scope", "user", ServerName }, false);
            RunTool(claude, root == null
                ? new[] { "mcp", "add", "--scope", "user", ServerName, "--", exe, "mcp" }
                : new[] { "mcp", "add", "--scope", "user", ServerName, "--", exe, "mcp", "--root", root }, true);
        }

        private static void RunTool(string tool, string[] args, bool mustSucceed)
        {
            var psi = new ProcessStartInfo
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            SetCommand(psi, tool, args);
            using (var p = Process.Start(psi))
            {
                p.StandardInput.Close();
                var err = p.StandardError.ReadToEndAsync();
                var outp = p.StandardOutput.ReadToEndAsync();
                if (!p.WaitForExit(60000))
                {
                    try { p.Kill(true); } catch { }
                    if (mustSucceed) throw new TimeoutException(Path.GetFileName(tool) + " " + string.Join(" ", args.Take(3)) + ": no answer in 60 s");
                    return;
                }
                if (mustSucceed && p.ExitCode != 0)
                {
                    string msg = (err.Result + " " + outp.Result).Trim();
                    throw new InvalidOperationException(Path.GetFileName(tool) + " exit " + p.ExitCode + (msg.Length > 0 ? ": " + msg : ""));
                }
            }
        }

        private static void RunQuiet(string tool, string[] args)
        {
            try { RunTool(tool, args, false); } catch { }
        }

        /// <summary>Sets the program and arguments. A Windows batch file (.cmd, .bat; npm installs claude.cmd) runs through
        /// cmd.exe, which does not read the quoting .NET writes: every word is quoted for cmd.exe instead, so
        /// &amp; | &lt; &gt; ^ in a path stay literal, and words cmd.exe cannot pass safely are refused.</summary>
        private static void SetCommand(ProcessStartInfo psi, string tool, string[] args)
        {
            if (OperatingSystem.IsWindows() && (tool.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || tool.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)))
            {
                psi.FileName = CmdExe;
                // /d: no AutoRun commands; /s: only the outer quote pair is removed
                psi.Arguments = "/d /s /c \"" + string.Join(" ", new[] { tool }.Concat(args).Select(CmdArg)) + "\"";
                return;
            }
            psi.FileName = tool;
            foreach (string a in args) psi.ArgumentList.Add(a);
        }

        private static string CmdArg(string s)
        {
            if (s.IndexOfAny(new[] { '"', '%', '!', '\r', '\n' }) >= 0 || s.EndsWith("\\", StringComparison.Ordinal))
                throw new InvalidOperationException(T("cmd_unsafe", s));
            return "\"" + s + "\"";
        }
    }
}
