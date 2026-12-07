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
        private static string InstalledExe;

        /// <summary>Writes the sample report unless a file of that name is already there (then that file is used).</summary>
        private static string SampleReport(string root)
        {
            string file = Path.Combine(root, T("sample_name"));
            // A link at that name (also a dangling one) would be written through: leave it alone.
            try { if (new FileInfo(file).LinkTarget != null) return null; } catch { return null; }
            if (File.Exists(file)) return file;
            if (InstalledExe == null || !File.Exists(InstalledExe)) return null;
            WroteSample = true;
            var psi = new ProcessStartInfo(InstalledExe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var a in new[] { "create", file, "--text", T("sample_text").Replace("\n", "\\n"), "--table", T("sample_table").Replace("\n", "\\n"), "--json" }) psi.ArgumentList.Add(a);
            try
            {
                using (var p = Process.Start(psi))
                {
                    // both streams at once (no pipe deadlock), and a hung child is stopped
                    var outTask = p.StandardOutput.ReadToEndAsync();
                    var errTask = p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(30000))
                    {
                        try { p.Kill(true); } catch { }
                        return null;
                    }
                    p.WaitForExit();
                }
            }
            catch { return null; }
            return File.Exists(file) ? file : null;
        }

        private static void TryIt(string root, List<string> connected)
        {
            string file = SampleReport(root);
            string name = file != null ? Path.GetFileName(file) : T("sample_name");
            string prompt = T("try_prompt", root, name);
            Line("  " + T("next_head"));
            if (file != null) Line("    " + T("try_file", file));
            // the automatic try spends the person's AI usage once; scripts and tests never trigger it
            // only right after the sample was written: running setup again to change the scope does not ask the AI again
            bool auto = file != null && WroteSample && TestHome == null && !Opt.Yes && !Console.IsInputRedirected && !Console.IsOutputRedirected;
            bool ours = file != null && WroteSample;
            // Claude Code first, then Codex when Claude Code is missing, not logged in or did not read the file
            var tries = new List<KeyValuePair<string, string>>();
            if (auto && connected.Contains("Claude Code"))
            {
                string c = FindOnPath(OperatingSystem.IsWindows() ? new[] { "claude.exe", "claude.cmd" } : new[] { "claude" });
                if (c != null) tries.Add(new KeyValuePair<string, string>("Claude Code", c));
            }
            if (auto && connected.Contains("Codex"))
            {
                string c = FindOnPath(OperatingSystem.IsWindows() ? new[] { "codex.exe", "codex.cmd" } : new[] { "codex" });
                if (c != null) tries.Add(new KeyValuePair<string, string>("Codex", c));
            }
            // asking for the tool by name keeps agents from trying shell commands on the zip file first
            string sent = prompt + T("try_hint");
            foreach (var t in tries)
            {
                Line("    " + T("try_sending", t.Key, sent));
                string[] args = t.Key == "Claude Code"
                    ? new[] { "-p", sent, "--allowedTools", "mcp__" + ServerName }
                    : new[] { "exec", "--skip-git-repo-check", "-C", root, sent };
                string err;
                string answer = RunAi(t.Value, args, root, 240, out err);
                // our sample says 12 bugs were fixed; an answer without it did not read the file
                if (!string.IsNullOrWhiteSpace(answer) && (!ours || answer.Contains("12")))
                {
                    Console.WriteLine();
                    Color(ConsoleColor.Cyan, "    " + T("try_answer", t.Key));
                    foreach (string l in answer.Trim().Replace("\r\n", "\n").Split('\n')) MarkdownLine("    │ ", l);
                    Console.WriteLine();
                    Color(ConsoleColor.Green, "    " + T("try_ok"));
                    return;
                }
                string why = err ?? T("try_not_read");
                if ((err ?? "").IndexOf("/login", StringComparison.OrdinalIgnoreCase) >= 0 || (err ?? "").IndexOf("Not logged in", StringComparison.OrdinalIgnoreCase) >= 0
                    || (err ?? "").IndexOf("codex login", StringComparison.OrdinalIgnoreCase) >= 0)
                    why = T("try_login", t.Key, t.Key == "Claude Code" ? "claude" : "codex login");
                Color(ConsoleColor.Yellow, "    " + T("try_fail", t.Key, why));
            }
            Line("    " + T("try_say", prompt));
        }

        private static bool WroteSample;

        /// <summary>Prints one line of an AI answer written in Markdown the way a reader expects: headings and
        /// **bold** in bright white, list dashes as bullets, links as their text, code marks removed.</summary>
        private static void MarkdownLine(string prefix, string line)
        {
            string s = line;
            bool heading = false;
            var h = System.Text.RegularExpressions.Regex.Match(s, @"^\s{0,3}#{1,6}\s+(.*)$");
            if (h.Success) { s = h.Groups[1].Value; heading = true; }
            s = System.Text.RegularExpressions.Regex.Replace(s, @"^(\s*)[-*+]\s+", "$1• ");
            s = System.Text.RegularExpressions.Regex.Replace(s, @"!?\[([^\]]*)\]\([^)]*\)", "$1");
            s = System.Text.RegularExpressions.Regex.Replace(s, @"`([^`]*)`", "$1");
            if (System.Text.RegularExpressions.Regex.IsMatch(s, @"^\s*\|?\s*:?-{3,}"))   // table rule |---|---|
            {
                Dim(prefix + s.Replace('|', ' ').Replace(':', ' ').Replace('-', '─'));
                return;
            }
            Console.Write(prefix);
            // split on **bold** (and __bold__); odd parts are bold
            string[] parts = System.Text.RegularExpressions.Regex.Split(s, @"\*\*|__");
            if (parts.Length % 2 == 0) parts = new[] { s.Replace("**", "") };   // unbalanced marks: print plain
            for (int i = 0; i < parts.Length; i++)
            {
                if (heading || i % 2 == 1) Color(ConsoleColor.White, parts[i], false);
                else Console.Write(parts[i]);
            }
            Console.WriteLine();
        }

        private static string RunAi(string tool, string[] args, string cwd, int seconds, out string error)
        {
            error = null;
            try
            {
                var psi = new ProcessStartInfo
                {
                    UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                    CreateNoWindow = true, WorkingDirectory = cwd, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                };
                SetCommand(psi, tool, args);
                using (var p = Process.Start(psi))
                {
                    p.StandardInput.Close();
                    var outTask = p.StandardOutput.ReadToEndAsync();
                    var errTask = p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(seconds * 1000))
                    {
                        try { p.Kill(true); } catch { }
                        error = T("try_timeout", seconds);
                        return null;
                    }
                    string o = outTask.Result;
                    if (p.ExitCode != 0)
                    {
                        // tools print the reason on either stream (Claude Code: "Not logged in" on stdout)
                        string e = (errTask.Result + "\n" + o).Trim();
                        string last = e.Split('\n').Select(x => x.Trim()).LastOrDefault(x => x.Length > 0 && !x.StartsWith("Warning:", StringComparison.Ordinal)) ?? "";
                        error = "exit " + p.ExitCode + (last.Length > 0 ? ": " + last : "");
                        return null;
                    }
                    return o;
                }
            }
            catch (Exception ex) { error = ex.Message; return null; }
        }
    }
}
