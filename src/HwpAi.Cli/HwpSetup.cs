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
    // =========================================================================
    // Setup wizard (hwp-ai setup). Also starts when the binary is opened by
    // double-click on Windows or macOS. It shows the whole plan (install
    // folder, PATH, document folder, AI apps to connect over MCP), asks once,
    // then does every step without further questions.
    //
    // HWPAI_SETUP_HOME (tests): every path is taken under this folder, the
    // Windows registry PATH is not touched and Claude Code is not called.
    // =========================================================================

    internal static class HwpSetup
    {
        private const string ServerName = "hwp-ai";

        private sealed class Options
        {
            public bool Yes;
            public string Root;
            public bool NoPath;
            public bool NoApps;
            public bool NoRoot;
            public bool Pause;
        }

        private sealed class StepResult
        {
            public string Name;
            public string Status; // ok, skip, fail
            public string Detail;
        }

        private sealed class AiApp
        {
            public string Name;
            public string Where;
            public Action<string, string> Register; // (exe, root)
        }

        private static readonly List<StepResult> Results = new List<StepResult>();
        private static Options Opt = new Options();
        private static bool Fancy; // a real console on both ends: colours, boxes and arrow-key choice

        // ---------------------------------------------------------------------
        // Entry points
        // ---------------------------------------------------------------------

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint GetConsoleProcessList(uint[] processList, uint processCount);

        /// <summary>True when the binary was opened from the file manager rather than run from a shell or by an agent.</summary>
        public static bool StartedByDoubleClick()
        {
            if (Console.IsInputRedirected || Console.IsOutputRedirected) return false;
            if (OperatingSystem.IsWindows())
            {
                // A console that holds only this process was created for it by Explorer.
                try { return GetConsoleProcessList(new uint[4], 4) == 1; }
                catch { return false; }
            }
            // macOS Finder opens Terminal.app for a double-clicked binary and runs it in the home folder.
            // A run typed in a shell, over SSH or in CI is not a double-click. Linux file managers do not open a terminal.
            if (!OperatingSystem.IsMacOS()) return false;
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI"))) return false;
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SSH_CONNECTION"))) return false;
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SSH_TTY"))) return false;
            if (Environment.GetEnvironmentVariable("TERM_PROGRAM") != "Apple_Terminal") return false;
            return SamePath(Environment.CurrentDirectory, Home);
        }

        // System tools by full path: a bare name is searched in the program's own folder and the
        // current folder first on Windows (a planted Downloads\powershell.exe), and PATH order on macOS.
        private static string PowerShellExe => Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        private static string ExplorerExe => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        private static string CmdExe => Path.Combine(Environment.SystemDirectory, "cmd.exe");
        private const string OsaScript = "/usr/bin/osascript";
        private const string MacOpen = "/usr/bin/open";
        private const string MacXattr = "/usr/bin/xattr";

        public static int Run(string[] args, bool doubleClicked)
        {
            Results.Clear();
            Opt = new Options { Pause = doubleClicked };
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--yes" || a == "-y") Opt.Yes = true;
                else if (a == "--no-path") Opt.NoPath = true;
                else if (a == "--no-apps") Opt.NoApps = true;
                else if (a == "--no-root") Opt.NoRoot = true;
                else if (a == "--root" && i + 1 < args.Length) Opt.Root = args[++i];
                else if (a == "--help" || a == "-h")
                {
                    Console.WriteLine("Usage: " + SetupUsage);
                    return CliExitCodes.Ok;
                }
                else
                {
                    Console.Error.WriteLine("error: " + CliErrorCodes.InvalidOption + ": Unknown setup option '" + a + "'. Usage: " + SetupUsage);
                    return CliExitCodes.Usage;
                }
            }
            if (Opt.NoRoot && Opt.Root != null)
            {
                Console.Error.WriteLine("error: " + CliErrorCodes.InvalidOption + ": --root and --no-root cannot be used together. Usage: " + SetupUsage);
                return CliExitCodes.Usage;
            }
            // The test switch stays available in release builds (tests/setup_check.py runs the release binary),
            // but it is never silent: a leftover variable would otherwise report a real install as done.
            if (TestHome != null)
                Console.Error.WriteLine("note: HWPAI_SETUP_HOME is set: every path is taken under " + TestHome +
                    "; the real user profile, the registry PATH, Claude Code and running apps are not changed.");
            Fancy = !Console.IsInputRedirected && !Console.IsOutputRedirected;
            if (Fancy && OperatingSystem.IsWindows()) { try { Console.Title = T("title"); } catch { } }

            int code;
            try { code = Wizard(); }
            catch (Exception ex)
            {
                Console.ResetColor();
                Console.Error.WriteLine("error: " + CliErrorCodes.IoError + ": " + ex.Message);
                code = CliExitCodes.FileError;
            }
            if (Opt.Pause)
            {
                Console.WriteLine();
                Dim("  " + T("press_enter"), false);
                try { Console.ReadLine(); } catch { }
            }
            return code;
        }

        private const string SetupUsage = "hwp-ai setup [--yes] [--root <dir> | --no-root] [--no-path] [--no-apps]";

        private static int Wizard()
        {
            string installDir = InstallDir();
            // root: the document folder (sample report, first try); scope: the only folder the AI may open, null = anywhere
            string root = ResolveRoot(out string rootError);
            string scope = Opt.NoRoot ? null : root;
            List<AiApp> apps = new List<AiApp>();
            List<string> missing = new List<string>();
            if (!Opt.NoApps) DetectApps(apps, missing);

            Box(T("title"), T("subtitle"));
            // Attribution required by the terms of Hancom's public HWP format specification (see NOTICE).
            Dim("  " + HancomNotice.Text);
            Console.WriteLine();
            // the scope question only on a real console and only when no option chose it already
            if (rootError == null && Fancy && !Opt.Yes && Opt.Root == null && !Opt.NoRoot && !Opt.NoApps)
            {
                if (!ChooseScope(apps, ref root, ref scope))
                {
                    Line("  " + T("cancelled"));
                    return CliExitCodes.Ok;
                }
                Console.WriteLine();
            }
            ShowPlan(installDir, scope, rootError, apps, missing);
            if (rootError != null)
            {
                Add(T("step_root"), "fail", rootError);
                return Finish(null);
            }
            if (!Ask(T("q_start")))
            {
                Line("  " + T("cancelled"));
                return CliExitCodes.Ok;
            }
            Console.WriteLine();

            int total = 2 + (Opt.NoPath ? 0 : 1) + (Opt.NoApps ? 0 : 1);
            int n = 0;
            Progress(++n, total, T("step_copy"));
            string exe = InstallBinary(installDir);
            InstalledExe = exe;
            AddStartMenuEntry(exe);
            if (!Opt.NoPath)
            {
                Progress(++n, total, "PATH");
                AddToPath(Path.GetDirectoryName(exe));
            }
            Progress(++n, total, T("step_root"));
            Add(T("step_root"), "ok", scope ?? T("scope_all"));
            ShowLast();
            if (!Opt.NoApps)
            {
                Progress(++n, total, T("step_apps"));
                RegisterApps(apps, missing, exe, scope);
            }
            return Finish(root);
        }

        private static void ShowPlan(string installDir, string scope, string rootError, List<AiApp> apps, List<string> missing)
        {
            Line("  " + T("plan_head"));
            Bullet(T("plan_copy", installDir));
            if (!Opt.NoPath) Bullet(T("plan_path"));
            Bullet(rootError ?? (scope == null ? T("plan_noroot") : T("plan_root", scope)));
            if (!Opt.NoApps)
            {
                if (apps.Count > 0) Bullet(T("plan_apps", string.Join(", ", apps.Select(a => a.Name))));
                else Bullet(T("app_none"));
                if (missing.Count > 0) Dim("      " + T("plan_missing", string.Join(", ", missing)));
            }
            Console.WriteLine();
            Dim("  " + T("plan_change"));
            Console.WriteLine();
        }

        private static int Finish(string root)
        {
            Console.WriteLine();
            if (Fancy)
            {
                bool failed = Results.Any(r => r.Status == "fail");
                Color(failed ? ConsoleColor.Yellow : ConsoleColor.Green, "  " + T(failed ? "done_with_errors" : "done"));
                int w = Results.Max(r => Width(r.Name));
                foreach (var r in Results) ResultLine(r, w);
            }
            else
            {
                Console.WriteLine(T("summary"));
                foreach (var r in Results)
                    Console.WriteLine("  [" + T("status_" + r.Status) + "] " + r.Name + ": " + r.Detail);
            }
            var connected = Results.Where(r => r.Status == "ok" && r.Name.StartsWith("MCP ", StringComparison.Ordinal)).Select(r => r.Name.Substring(4)).ToList();
            if (root != null && connected.Count > 0)
            {
                Console.WriteLine();
                RestartApps(connected);
                Console.WriteLine();
                TryIt(root, connected);
            }
            if (root != null && !Opt.NoApps)
            {
                Console.WriteLine();
                Dim("  " + T(OperatingSystem.IsWindows() && StartMenuEntry != null ? "scope_change_win" : "scope_change"));
            }
            return Results.Any(r => r.Status == "fail") ? CliExitCodes.FileError : CliExitCodes.Ok;
        }

        // ---------------------------------------------------------------------
        // First try: a sample report in the document folder, summarized once by a connected AI app
        // ---------------------------------------------------------------------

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

        // ---------------------------------------------------------------------
        // Restarting the connected desktop apps (they read MCP settings only at start)
        // ---------------------------------------------------------------------

        private sealed class RunningApp
        {
            public string Name;
            public List<HeldProcess> Procs = new List<HeldProcess>();
            public string Exe;          // a program file of the app (Windows)
        }

        /// <summary>A process whose handle is opened when it is found, with its start time, so a later kill
        /// cannot hit a new process that got the same id after the yes/no question.</summary>
        private sealed class HeldProcess
        {
            public Process Proc;
            public DateTime Start;

            public static HeldProcess Hold(Process p)
            {
                try
                {
                    var h = new HeldProcess { Proc = p, Start = p.StartTime };
                    _ = p.SafeHandle;   // keeps the handle open from now on
                    return h;
                }
                catch { return null; }
            }

            public bool StillSame()
            {
                try { return !Proc.HasExited && Proc.StartTime == Start; }
                catch { return false; }
            }
        }

        /// <summary>Ids of the processes that started this setup (parent, grandparent, ...), Windows only.
        /// Setup never ends one of them: run from Cursor's terminal, ending Cursor would end setup itself.</summary>
        private static HashSet<int> AncestorIds()
        {
            var ids = new HashSet<int>();
            if (!OperatingSystem.IsWindows()) return ids;
            try
            {
                Process cur = Process.GetCurrentProcess();
                DateTime childStart = cur.StartTime;
                for (int depth = 0; depth < 64; depth++)
                {
                    var info = new ProcessBasicInformation();
                    if (NtQueryInformationProcess(cur.Handle, 0, ref info, Marshal.SizeOf(info), out _) != 0) break;
                    int parentId = info.InheritedFromUniqueProcessId.ToInt32();
                    if (parentId <= 0 || ids.Contains(parentId)) break;
                    Process parent;
                    try { parent = Process.GetProcessById(parentId); } catch { break; }
                    DateTime parentStart;
                    try { parentStart = parent.StartTime; } catch { ids.Add(parentId); break; }
                    // a parent that started after its child is a new process with a reused id
                    if (parentStart > childStart) break;
                    ids.Add(parentId);
                    cur = parent;
                    childStart = parentStart;
                }
            }
            catch { }
            return ids;
        }

        /// <summary>Asks the app to close (grace period), then ends what is left, whole process trees.</summary>
        private static void EndProcesses(List<HeldProcess> procs)
        {
            foreach (var h in procs) { try { if (h.StillSame()) h.Proc.CloseMainWindow(); } catch { } }
            DateTime until = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < until && procs.Any(h => h.StillSame())) System.Threading.Thread.Sleep(200);
            foreach (var h in procs) { try { if (h.StillSame()) h.Proc.Kill(true); } catch { } }
            foreach (var h in procs) { try { h.Proc.WaitForExit(10000); } catch { } }
        }

        private static void RestartApps(List<string> connected)
        {
            Color(ConsoleColor.Yellow, "  " + T("restart_needed", string.Join(", ", connected)));
            bool cli = connected.Contains("Claude Code") || connected.Contains("Codex");
            List<RunningApp> running = TestHome != null ? new List<RunningApp>() : FindRunningApps(connected);
            // an app that started this setup (setup typed in its terminal) is never closed by it
            HashSet<int> ancestors = AncestorIds();
            foreach (var app in running.Where(a => a.Procs.Any(h => ancestors.Contains(h.Proc.Id))).ToList())
            {
                running.Remove(app);
                Line("  " + T("restart_self", app.Name));
            }
            if (running.Count == 0)
            {
                Dim("  " + T("restart_none"));
            }
            else
            {
                string names = string.Join(", ", running.Select(a => a.Name));
                // never close someone's apps without a person saying yes on this screen
                if (Opt.Yes || Console.IsInputRedirected) Line("  " + T("restart_manual", names));
                else if (Ask(T("q_restart", names), T("choice_yes"), T("choice_no"), false))
                {
                    foreach (var app in running)
                    {
                        string err = Restart(app);
                        if (err == null) { Color(ConsoleColor.Green, "    ✔ ", false); Console.WriteLine(T("restart_ok", app.Name)); }
                        else { Color(ConsoleColor.Red, "    ✖ ", false); Console.WriteLine(T("restart_fail", app.Name, err)); }
                    }
                }
                else Line("  " + T("restart_later", names));
            }
            if (cli) Dim("  " + T("restart_cli"));
        }

        /// <summary>Desktop app a program file belongs to, or null (terminal tools such as Claude Code are not touched).</summary>
        private static string DesktopAppOf(string path)
        {
            // Matched against the apps' own install folders, not any folder that happens to have the same name.
            string localApps = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string anthropic = string.IsNullOrEmpty(localApps) ? null : Path.Combine(localApps, "AnthropicClaude") + Path.DirectorySeparatorChar;
            string cursorExe = string.IsNullOrEmpty(localApps) ? null : Path.Combine(localApps, "Programs", "cursor", "Cursor.exe");
            if (path.IndexOf(@"\WindowsApps\Claude_", StringComparison.OrdinalIgnoreCase) >= 0
                || (anthropic != null && path.StartsWith(anthropic, StringComparison.OrdinalIgnoreCase))) return "Claude Desktop";
            if (path.IndexOf(@"\WindowsApps\OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) >= 0) return "Codex";
            if (cursorExe != null && path.Equals(cursorExe, StringComparison.OrdinalIgnoreCase)) return "Cursor";
            return null;
        }

        private static readonly Dictionary<string, string> MacApps = new Dictionary<string, string> { ["Claude Desktop"] = "Claude", ["Codex"] = "Codex", ["Cursor"] = "Cursor" };

        private static List<RunningApp> FindRunningApps(List<string> connected)
        {
            var list = new List<RunningApp>();
            if (OperatingSystem.IsWindows())
            {
                foreach (var p in Process.GetProcesses())
                {
                    string path;
                    try { path = p.MainModule?.FileName; } catch { continue; }
                    if (string.IsNullOrEmpty(path)) continue;
                    string name = DesktopAppOf(path);
                    if (name == null || !connected.Contains(name)) continue;
                    HeldProcess held = HeldProcess.Hold(p);
                    if (held == null) continue;
                    var app = list.FirstOrDefault(a => a.Name == name);
                    if (app == null) list.Add(app = new RunningApp { Name = name, Exe = path });
                    app.Procs.Add(held);
                }
            }
            else if (OperatingSystem.IsMacOS())
            {
                foreach (var kv in MacApps)
                {
                    if (!connected.Contains(kv.Key)) continue;
                    if (Capture(OsaScript, new[] { "-e", "application \"" + kv.Value + "\" is running" }).Trim() == "true")
                        list.Add(new RunningApp { Name = kv.Key, Exe = kv.Value });
                }
            }
            return list;
        }

        /// <summary>Closes every process of the app, waits, and starts it again. Returns null or the problem.</summary>
        private static string Restart(RunningApp app)
        {
            try
            {
                if (OperatingSystem.IsMacOS())
                {
                    Capture(OsaScript, new[] { "-e", "quit app \"" + app.Exe + "\"" });
                    for (int i = 0; i < 40 && Capture(OsaScript, new[] { "-e", "application \"" + app.Exe + "\" is running" }).Trim() == "true"; i++) System.Threading.Thread.Sleep(250);
                    Capture(MacOpen, new[] { "-a", app.Exe });
                    return null;
                }
                // the window's close button often only hides these apps in the tray: ask first, then end what is left
                EndProcesses(app.Procs);
                var psi = LaunchInfo(app.Exe);
                if (psi == null) return T("restart_open_yourself");
                Process.Start(psi);
                return null;
            }
            catch (Exception ex) { return ex.Message; }
        }

        /// <summary>How to start a Windows app again: packaged (Store) apps through their app id, others by their program.</summary>
        private static ProcessStartInfo LaunchInfo(string exe)
        {
            int w = exe.IndexOf(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase);
            if (w >= 0)
            {
                string rest = exe.Substring(w + @"\WindowsApps\".Length);
                string folder = rest.Split('\\')[0];                       // Name_Version_Arch__PublisherId
                int dunder = folder.IndexOf("__", StringComparison.Ordinal);
                int first = folder.IndexOf('_');
                if (dunder < 0 || first < 0) return null;
                string family = folder.Substring(0, first) + "_" + folder.Substring(dunder + 2);
                string appId = "App";
                try
                {
                    var manifest = System.Xml.Linq.XDocument.Load(Path.Combine(exe.Substring(0, w + @"\WindowsApps\".Length), folder, "AppxManifest.xml"));
                    var first0 = manifest.Descendants().FirstOrDefault(e => e.Name.LocalName == "Application");
                    if (first0?.Attribute("Id") != null) appId = first0.Attribute("Id").Value;
                }
                catch { }
                return new ProcessStartInfo(ExplorerExe, "shell:AppsFolder\\" + family + "!" + appId) { UseShellExecute = false };
            }
            int a = exe.IndexOf(@"\AnthropicClaude\", StringComparison.OrdinalIgnoreCase);
            if (a >= 0)
            {
                string stub = Path.Combine(exe.Substring(0, a + @"\AnthropicClaude\".Length), "claude.exe");
                if (File.Exists(stub)) return new ProcessStartInfo(stub) { UseShellExecute = false };
            }
            return File.Exists(exe) ? new ProcessStartInfo(exe) { UseShellExecute = false } : null;
        }

        private static string Capture(string tool, string[] args)
        {
            try
            {
                var psi = new ProcessStartInfo(tool) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
                foreach (var x in args) psi.ArgumentList.Add(x);
                using (var p = Process.Start(psi))
                {
                    string o = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(15000);
                    return o;
                }
            }
            catch { return ""; }
        }

        private static void Add(string name, string status, string detail)
        {
            Results.Add(new StepResult { Name = name, Status = status, Detail = detail });
        }

        // ---------------------------------------------------------------------
        // Console drawing (plain text when input or output is redirected)
        // ---------------------------------------------------------------------

        private static int Width(string s)
        {
            int w = 0;
            foreach (char c in s)
            {
                bool wide = (c >= 0x1100 && c <= 0x115F) || (c >= 0x2E80 && c <= 0xA4CF) || (c >= 0xAC00 && c <= 0xD7A3) ||
                            (c >= 0xF900 && c <= 0xFAFF) || (c >= 0xFE30 && c <= 0xFE4F) || (c >= 0xFF00 && c <= 0xFF60) || (c >= 0xFFE0 && c <= 0xFFE6);
                w += wide ? 2 : 1;
            }
            return w;
        }

        private static string PadTo(string s, int width) => s + new string(' ', Math.Max(0, width - Width(s)));

        private static void Color(ConsoleColor c, string text, bool newline = true)
        {
            if (Fancy) Console.ForegroundColor = c;
            if (newline) Console.WriteLine(text); else Console.Write(text);
            if (Fancy) Console.ResetColor();
        }

        private static void Line(string text) => Console.WriteLine(text);

        private static void Dim(string text, bool newline = true) => Color(ConsoleColor.DarkGray, text, newline);

        private static void Bullet(string text)
        {
            if (!Fancy) { Console.WriteLine("    - " + text); return; }
            Color(ConsoleColor.Cyan, "    • ", false);
            Console.WriteLine(text);
        }

        private static void Box(string title, string subtitle)
        {
            if (!Fancy)
            {
                Console.WriteLine(title);
                Console.WriteLine(subtitle);
                return;
            }
            int inner = Math.Max(Width(title), Width(subtitle)) + 4;
            Color(ConsoleColor.Cyan, "  ╭" + new string('─', inner) + "╮");
            Color(ConsoleColor.Cyan, "  │", false); Color(ConsoleColor.White, "  " + PadTo(title, inner - 2), false); Color(ConsoleColor.Cyan, "│");
            Color(ConsoleColor.Cyan, "  │", false); Console.Write("  " + PadTo(subtitle, inner - 2)); Color(ConsoleColor.Cyan, "│");
            Color(ConsoleColor.Cyan, "  ╰" + new string('─', inner) + "╯");
        }

        private static void Progress(int n, int total, string name)
        {
            if (!Fancy) return;
            Dim("  [" + n + "/" + total + "] ", false);
            Console.WriteLine(name);
        }

        private static void ShowLast()
        {
            if (!Fancy || Results.Count == 0) return;
            ResultLine(Results[Results.Count - 1], 0, "        ");
        }

        private static void ResultLine(StepResult r, int nameWidth, string indent = "    ")
        {
            string mark = r.Status == "ok" ? "✔" : r.Status == "fail" ? "✖" : "–";
            ConsoleColor c = r.Status == "ok" ? ConsoleColor.Green : r.Status == "fail" ? ConsoleColor.Red : ConsoleColor.DarkGray;
            Color(c, indent + mark + " ", false);
            if (nameWidth > 0) Console.Write(PadTo(r.Name, nameWidth) + "  ");
            if (r.Status == "skip") Dim(r.Detail); else Console.WriteLine(r.Detail);
        }

        /// <summary>The one question of the wizard. Arrow keys in a console, a typed answer otherwise.</summary>
        private static bool Ask(string question) => Ask(question, T("choice_install"), T("choice_cancel"), true);

        private static bool Ask(string question, string yes, string no, bool defaultYes)
        {
            if (Opt.Yes) return true;
            if (!Fancy)
            {
                Console.Write(question + (defaultYes ? " [Y/n] " : " [y/N] "));
                string a = Console.ReadLine();
                if (a == null) return false; // no input available: change nothing
                a = a.Trim().ToLowerInvariant();
                // U+315B is what the y key types on a Korean keyboard layout.
                if (a.Length == 0) return defaultYes;
                return a == "y" || a == "yes" || a == ((char)0x315B).ToString();
            }

            string[] choices = { yes, no };
            int sel = defaultYes ? 0 : 1;
            bool cursor = true;
            try { cursor = OperatingSystem.IsWindows() && Console.CursorVisible; Console.CursorVisible = false; } catch { }
            try
            {
                while (true)
                {
                    Console.Write("\r  " + question + "  ");
                    for (int i = 0; i < choices.Length; i++)
                    {
                        if (i == sel)
                        {
                            Console.BackgroundColor = ConsoleColor.Cyan;
                            Console.ForegroundColor = ConsoleColor.Black;
                            Console.Write(" " + choices[i] + " ");
                            Console.ResetColor();
                        }
                        else Dim(" " + choices[i] + " ", false);
                        Console.Write("  ");
                    }
                    Dim(T("keys_hint"), false);
                    ConsoleKeyInfo k = Console.ReadKey(true);
                    if (k.Key == ConsoleKey.Enter) break;
                    if (k.Key == ConsoleKey.Escape) { sel = 1; break; }
                    if (k.Key == ConsoleKey.LeftArrow || k.Key == ConsoleKey.RightArrow || k.Key == ConsoleKey.Tab ||
                        k.Key == ConsoleKey.UpArrow || k.Key == ConsoleKey.DownArrow) sel = 1 - sel;
                    if (k.Key == ConsoleKey.Y || k.KeyChar == (char)0x315B) { sel = 0; break; }
                    if (k.Key == ConsoleKey.N || k.KeyChar == (char)0x315C) { sel = 1; break; }
                }
            }
            finally
            {
                try { Console.CursorVisible = cursor || !OperatingSystem.IsWindows(); } catch { }
            }
            Console.WriteLine();
            return sel == 0;
        }

        // ---------------------------------------------------------------------
        // Paths
        // ---------------------------------------------------------------------

        private static string TestHome
        {
            get
            {
                string v = Environment.GetEnvironmentVariable("HWPAI_SETUP_HOME");
                return string.IsNullOrEmpty(v) ? null : Path.GetFullPath(v);
            }
        }

        private static string Home => TestHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        private static string RoamingAppData => TestHome != null ? Path.Combine(TestHome, "AppData", "Roaming") : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        private static string LocalAppData => TestHome != null ? Path.Combine(TestHome, "AppData", "Local") : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        private static string InstallDir()
        {
            if (OperatingSystem.IsWindows()) return Path.Combine(LocalAppData, "Programs", "hwp-ai");
            return Path.Combine(Home, ".local", "bin");
        }

        private static bool SamePath(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            try
            {
                a = Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                b = Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch { return false; }
            return string.Equals(a, b, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
        }

        // ---------------------------------------------------------------------
        // Step 1: copy the binary
        // ---------------------------------------------------------------------

        private static string InstallBinary(string dir)
        {
            string name = T("step_copy");
            string self = Environment.ProcessPath;
            string target = Path.Combine(dir, OperatingSystem.IsWindows() ? "hwp-ai.exe" : "hwp-ai");
            try
            {
                if (SamePath(self, target))
                {
                    Add(name, "ok", T("copy_same", target));
                    return target;
                }
                try
                {
                    Directory.CreateDirectory(dir);
                    // Copy next to the target, finish it there, then rename over the target in one step: a running
                    // copy keeps its old file (no ETXTBSY on Linux, no stale code signature on macOS), a crash never
                    // leaves a half-written binary, and a link at the target is replaced, not written through.
                    string tmp = target + "." + Guid.NewGuid().ToString("N") + ".new";
                    try
                    {
                        File.Copy(self, tmp, false);
                        if (!OperatingSystem.IsWindows())
                        {
                            File.SetUnixFileMode(tmp,
                                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                        }
                        if (OperatingSystem.IsMacOS()) RunQuiet(MacXattr, new[] { "-d", "com.apple.quarantine", tmp });
                        try { File.Move(tmp, target, true); }
                        catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && OperatingSystem.IsWindows() && File.Exists(target))
                        {
                            // an AI app keeps the old copy running as its MCP server; offer to end it and replace again
                            if (!CloseHolders(target)) throw;
                            MoveAgain(tmp, target);
                        }
                    }
                    finally
                    {
                        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    }
                    Add(name, "ok", T("copy_ok", target));
                    return target;
                }
                catch (Exception ex)
                {
                    Add(name, "fail", T("copy_fail", target, ex.Message));
                    // An older copy that is in use is still a usable install; otherwise register the running file.
                    return File.Exists(target) ? target : self;
                }
            }
            finally { ShowLast(); }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessBasicInformation
        {
            public IntPtr Reserved1, PebBaseAddress, Reserved2a, Reserved2b, UniqueProcessId, InheritedFromUniqueProcessId;
        }

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(IntPtr process, int infoClass, ref ProcessBasicInformation info, int size, out int returned);

        /// <summary>Name of the program that started a process (the AI app behind an MCP server), or null.</summary>
        private static string ParentName(Process p)
        {
            try
            {
                var info = new ProcessBasicInformation();
                if (NtQueryInformationProcess(p.Handle, 0, ref info, Marshal.SizeOf(info), out _) != 0) return null;
                using (var parent = Process.GetProcessById(info.InheritedFromUniqueProcessId.ToInt32()))
                {
                    string path = null;
                    try { path = parent.MainModule?.FileName; } catch { }
                    if (path != null && DesktopAppOf(path) != null) return DesktopAppOf(path);
                    string n = parent.ProcessName;
                    if (n.Equals("claude", StringComparison.OrdinalIgnoreCase)) return "Claude Code";
                    if (n.StartsWith("codex", StringComparison.OrdinalIgnoreCase)) return "Codex";
                    if (n.Equals("cursor", StringComparison.OrdinalIgnoreCase)) return "Cursor";
                    return null;   // node, a shell: no name a person would recognise
                }
            }
            catch { return null; }
        }

        /// <summary>The installed copy is running (an AI app started it as its MCP server). Asks, and on yes ends
        /// those processes. True when they were ended. Never without a person saying yes on this screen.</summary>
        private static bool CloseHolders(string target)
        {
            if (Opt.Yes || TestHome != null || Console.IsInputRedirected || Console.IsOutputRedirected) return false;
            var holders = new List<HeldProcess>();
            HashSet<int> ancestors = AncestorIds();
            bool ancestorHolds = false;
            foreach (var p in Process.GetProcesses())
            {
                if (p.Id == Environment.ProcessId) continue;
                string path;
                try { path = p.MainModule?.FileName; } catch { continue; }
                if (!SamePath(path, target)) continue;
                // a process that started this setup is never ended by it
                if (ancestors.Contains(p.Id)) { ancestorHolds = true; continue; }
                HeldProcess held = HeldProcess.Hold(p);
                if (held != null) holders.Add(held);
            }
            if (ancestorHolds) Color(ConsoleColor.Yellow, "        " + T("inuse_self"));
            if (holders.Count == 0) return false;
            var owners = holders.Select(h => ParentName(h.Proc)).Where(n => !string.IsNullOrEmpty(n)).Distinct().ToList();
            string who = owners.Count > 0 ? string.Join(", ", owners) : T("inuse_someone");
            Color(ConsoleColor.Yellow, "        " + T("inuse", who, holders.Count));
            if (!Ask("      " + T("q_inuse"), T("choice_yes"), T("choice_no"), false)) return false;
            EndProcesses(holders);
            return true;
        }

        /// <summary>Renames the new copy over the target again after the running copy was ended; Windows can keep
        /// the file locked for a moment.</summary>
        private static void MoveAgain(string tmp, string target)
        {
            for (int i = 0; ; i++)
            {
                try { File.Move(tmp, target, true); return; }
                catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && i < 20) { System.Threading.Thread.Sleep(250); }
            }
        }

        // ---------------------------------------------------------------------
        // Step 2: PATH
        // ---------------------------------------------------------------------

        private static void AddToPath(string dir)
        {
            string name = "PATH";
            try
            {
                if (OperatingSystem.IsWindows()) AddToWindowsPath(name, dir);
                else AddToShellPath(name, dir);
            }
            catch (Exception ex)
            {
                Add(name, "fail", ex.Message);
            }
            ShowLast();
        }

        [SupportedOSPlatform("windows")]
        private static void AddToWindowsPath(string name, string dir)
        {
            if (TestHome != null)
            {
                Add(name, "skip", T("path_test"));
                return;
            }
            using (RegistryKey env = Registry.CurrentUser.CreateSubKey("Environment", true))
            {
                string cur = env.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
                RegistryValueKind kind = env.GetValueNames().Contains("Path", StringComparer.OrdinalIgnoreCase) ? env.GetValueKind("Path") : RegistryValueKind.ExpandString;
                bool present = cur.Split(';').Any(p => SamePath(Environment.ExpandEnvironmentVariables(p.Trim()), dir));
                if (present)
                {
                    Add(name, "ok", T("path_already", dir));
                    return;
                }
                string next = cur.Length == 0 ? dir : cur.TrimEnd(';') + ";" + dir;
                env.SetValue("Path", next, kind == RegistryValueKind.String ? RegistryValueKind.String : RegistryValueKind.ExpandString);
            }
            BroadcastEnvironmentChange();
            Add(name, "ok", T("path_ok_win", dir));
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, string lParam, uint flags, uint timeout, out IntPtr result);

        private static void BroadcastEnvironmentChange()
        {
            // WM_SETTINGCHANGE to all top-level windows so newly opened terminals see the new PATH.
            try { SendMessageTimeout((IntPtr)0xFFFF, 0x001A, IntPtr.Zero, "Environment", 0x0002, 3000, out _); }
            catch { }
        }

        private static void AddToShellPath(string name, string dir)
        {
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            if (TestHome == null && pathEnv.Split(':').Any(p => SamePath(p, dir)))
            {
                Add(name, "ok", T("path_already", dir));
                return;
            }
            string shell = Environment.GetEnvironmentVariable("SHELL") ?? "";
            bool zsh = shell.EndsWith("zsh", StringComparison.Ordinal) || (shell.Length == 0 && OperatingSystem.IsMacOS());
            string rc;
            if (zsh) rc = Path.Combine(Home, ".zshrc");
            else if (OperatingSystem.IsMacOS() && shell.EndsWith("bash", StringComparison.Ordinal))
            {
                // Terminal.app starts login shells: bash reads the first of .bash_profile, .bash_login and .profile, not .bashrc.
                rc = new[] { ".bash_profile", ".bash_login", ".profile" }.Select(f => Path.Combine(Home, f)).FirstOrDefault(File.Exists)
                     ?? Path.Combine(Home, ".bash_profile");
            }
            else rc = Path.Combine(Home, ".bashrc");
            // Inside double quotes the shell still expands \ " $ and `; a folder name with a backtick must not run a command.
            string line = "export PATH=\"" + dir.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("$", "\\$").Replace("`", "\\`") + ":$PATH\"";
            if (File.Exists(rc) && File.ReadAllLines(rc).Any(l => l.Trim() == line))
            {
                Add(name, "ok", T("path_rc_already", dir, rc));
                return;
            }
            string prefix = File.Exists(rc) && new FileInfo(rc).Length > 0 && !File.ReadAllText(rc).EndsWith("\n", StringComparison.Ordinal) ? "\n" : "";
            File.AppendAllText(rc, prefix + "\n# added by hwp-ai setup\n" + line + "\n", new UTF8Encoding(false));
            Add(name, "ok", T("path_ok_rc", dir, rc));
        }

        // ---------------------------------------------------------------------
        // Step 3: document folder (--root, otherwise Documents)
        // ---------------------------------------------------------------------

        private static string ResolveRoot(out string error)
        {
            error = null;
            if (!string.IsNullOrEmpty(Opt.Root))
            {
                string given = Path.GetFullPath(Opt.Root);
                string rootPart = Path.GetPathRoot(given);
                if (!string.IsNullOrEmpty(rootPart) && !string.Equals(given, rootPart, StringComparison.OrdinalIgnoreCase))
                    given = Path.TrimEndingDirectorySeparator(given);
                if (!Directory.Exists(given)) error = T("root_missing", given);
                return given;
            }
            string def = Path.Combine(Home, "Documents");
            if (TestHome == null && OperatingSystem.IsWindows())
            {
                string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                if (!string.IsNullOrEmpty(docs)) def = docs;
            }
            return Directory.Exists(def) ? def : Home;
        }

        /// <summary>Asks which folders the AI may open. The current registration is the preselected choice,
        /// so running setup again is also the way to change it. False when the person cancelled.</summary>
        private static bool ChooseScope(List<AiApp> apps, ref string root, ref string scope)
        {
            string docs = root;
            bool known = CurrentScope(apps, out string current);
            string[] choices =
            {
                T("scope_docs", docs),
                T("scope_home", Home),
                T("scope_pick") + (known && current != null && !SamePath(current, docs) && !SamePath(current, Home) ? "  " + T("scope_now", current) : ""),
                T("scope_none"),
            };
            int sel = !known ? 0 : current == null ? 3 : SamePath(current, docs) ? 0 : SamePath(current, Home) ? 1 : 2;
            while (true)
            {
                sel = Choose(T("q_scope"), choices, sel);
                if (sel < 0) return false;
                if (sel == 0) { scope = docs; return true; }
                if (sel == 1) { scope = Home; return true; }
                if (sel == 3) { scope = null; return true; }
                string picked = PickFolder(known && current != null ? current : docs);
                if (picked == null) { Dim("  " + T("scope_pick_none")); continue; }   // back to the list
                root = scope = picked;
                return true;
            }
        }

        /// <summary>The folder limit in an existing hwp-ai registration: true and null when it has none,
        /// false when hwp-ai is not registered in any app found.</summary>
        private static bool CurrentScope(List<AiApp> apps, out string scope)
        {
            scope = null;
            foreach (var app in apps)
            {
                try
                {
                    if (app.Where == null || !File.Exists(app.Where)) continue;
                    if (app.Where.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    {
                        var args = (JsonNode.Parse(File.ReadAllText(app.Where))?["mcpServers"]?[ServerName]?["args"] as JsonArray)?.Select(x => x?.ToString()).ToList();
                        if (args == null) continue;
                        int i = args.IndexOf("--root");
                        scope = i >= 0 && i + 1 < args.Count ? args[i + 1] : null;
                        return true;
                    }
                    if (app.Where.EndsWith(".toml", StringComparison.OrdinalIgnoreCase))
                    {
                        string text = File.ReadAllText(app.Where).Replace("\r\n", "\n");
                        var block = System.Text.RegularExpressions.Regex.Match(text, @"^[ \t]*\[\s*mcp_servers\s*\.\s*" + TomlOwnKey + @"\s*\][^\n]*\n(?:(?![ \t]*\[).*\n?)*", System.Text.RegularExpressions.RegexOptions.Multiline);
                        if (!block.Success) continue;
                        var m = System.Text.RegularExpressions.Regex.Match(block.Value, @"['""]--root['""]\s*,\s*(?:'([^']*)'|""((?:[^""\\]|\\.)*)"")");
                        scope = !m.Success ? null : m.Groups[1].Success ? m.Groups[1].Value : TomlUnescape(m.Groups[2].Value);
                        return true;
                    }
                }
                catch { }
            }
            return false;
        }

        /// <summary>A vertical list chosen with the arrow keys or its number. Returns the index, or -1 on Esc.</summary>
        private static int Choose(string question, string[] choices, int sel)
        {
            Line("  " + question);
            for (int i = 0; i <= choices.Length; i++) Console.WriteLine();
            int top = Math.Max(0, Console.CursorTop - choices.Length - 1);
            bool cursor = true;
            try { cursor = OperatingSystem.IsWindows() && Console.CursorVisible; Console.CursorVisible = false; } catch { }
            int width = Math.Max(20, (Console.BufferWidth > 0 ? Console.BufferWidth : 80) - 1);
            try
            {
                while (true)
                {
                    for (int i = 0; i < choices.Length; i++)
                    {
                        Console.SetCursorPosition(0, top + i);
                        string text = (i + 1) + ". " + choices[i];
                        if (i == sel)
                        {
                            Color(ConsoleColor.Cyan, "    ❯ ", false);
                            Console.BackgroundColor = ConsoleColor.Cyan;
                            Console.ForegroundColor = ConsoleColor.Black;
                            Console.Write(" " + text + " ");
                            Console.ResetColor();
                            Console.Write(new string(' ', Math.Max(0, width - 8 - Width(text))));
                        }
                        else Console.Write(PadTo("       " + text, width));
                    }
                    Console.SetCursorPosition(0, top + choices.Length);
                    Dim(PadTo("      " + T("keys_hint_list"), width), false);
                    ConsoleKeyInfo k = Console.ReadKey(true);
                    if (k.Key == ConsoleKey.Enter) break;
                    if (k.Key == ConsoleKey.Escape) { sel = -1; break; }
                    if (k.Key == ConsoleKey.UpArrow || k.Key == ConsoleKey.LeftArrow) sel = (sel + choices.Length - 1) % choices.Length;
                    if (k.Key == ConsoleKey.DownArrow || k.Key == ConsoleKey.RightArrow || k.Key == ConsoleKey.Tab) sel = (sel + 1) % choices.Length;
                    if (k.KeyChar >= '1' && k.KeyChar < '1' + choices.Length) { sel = k.KeyChar - '1'; break; }
                }
            }
            finally
            {
                try { Console.CursorVisible = cursor || !OperatingSystem.IsWindows(); } catch { }
                try { Console.SetCursorPosition(0, top + choices.Length + 1); } catch { }
            }
            return sel;
        }

        /// <summary>A PowerShell expression for a string value. The value travels as base64 and is decoded by
        /// PowerShell, so no quote in it (PowerShell also ends a string at U+2018..U+201B) can end the string.</summary>
        private static string PsString(string s)
        {
            return "[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('" + Convert.ToBase64String(Encoding.UTF8.GetBytes(s ?? "")) + "'))";
        }

        /// <summary>Lets the person pick a folder: the system folder window, otherwise a typed (or dropped) path.
        /// Null when nothing was chosen.</summary>
        private static string PickFolder(string start)
        {
            string picked = null;
            bool windowShown = false;
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    string ps = "Add-Type -AssemblyName System.Windows.Forms; [Console]::OutputEncoding = [Text.Encoding]::UTF8; " +
                                "$d = New-Object System.Windows.Forms.FolderBrowserDialog; $d.Description = " + PsString(T("scope_pick_title")) + "; " +
                                "$d.SelectedPath = " + PsString(start) + "; $d.ShowNewFolderButton = $true; " +
                                "$f = New-Object System.Windows.Forms.Form -Property @{ TopMost = $true }; " +
                                "if ($d.ShowDialog($f) -eq 'OK') { $d.SelectedPath }";
                    string enc = Convert.ToBase64String(Encoding.Unicode.GetBytes(ps));
                    Dim("  " + T("scope_pick_wait"));
                    var psi = new ProcessStartInfo(PowerShellExe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8 };
                    foreach (var a in new[] { "-NoProfile", "-STA", "-NonInteractive", "-EncodedCommand", enc }) psi.ArgumentList.Add(a);
                    using (var p = Process.Start(psi))
                    {
                        string o = p.StandardOutput.ReadToEnd();
                        p.StandardError.ReadToEnd();
                        p.WaitForExit();
                        windowShown = p.ExitCode == 0;
                        picked = o.Trim();
                    }
                }
                else if (OperatingSystem.IsMacOS())
                {
                    string o = Capture(OsaScript, new[] { "-e", "POSIX path of (choose folder with prompt \"" + T("scope_pick_title").Replace("\"", "'") + "\")" });
                    windowShown = true;
                    picked = o.Trim();
                }
            }
            catch { windowShown = false; }
            if (!windowShown)
            {
                // no folder window here (Linux, or it failed): a typed path; dropping a folder on the window types it too
                Console.Write("  " + T("scope_pick_type") + " ");
                try { picked = (Console.ReadLine() ?? "").Trim().Trim('"', '\''); } catch { picked = null; }
            }
            if (string.IsNullOrWhiteSpace(picked)) return null;
            try
            {
                picked = Path.GetFullPath(picked.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Length == 0 ? picked : picked.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }
            catch { picked = null; }
            if (picked == null || !Directory.Exists(picked))
            {
                Color(ConsoleColor.Yellow, "  " + T("root_missing", picked ?? ""));
                return null;
            }
            return picked;
        }

        // ---------------------------------------------------------------------
        // Start menu entry (Windows): the easy way back to the scope question
        // ---------------------------------------------------------------------

        private static string StartMenuEntry;

        private static void AddStartMenuEntry(string exe)
        {
            if (!OperatingSystem.IsWindows() || TestHome != null || exe == null || !File.Exists(exe)) return;
            try
            {
                string dir = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
                if (string.IsNullOrEmpty(dir)) return;
                string lnk = Path.Combine(dir, T("shortcut_name") + ".lnk");
                string ps = "$s = (New-Object -ComObject WScript.Shell).CreateShortcut(" + PsString(lnk) + "); $s.TargetPath = " + PsString(exe) + "; " +
                            "$s.WorkingDirectory = " + PsString(Path.GetDirectoryName(exe)) + "; $s.Description = " + PsString(T("subtitle")) + "; $s.Save()";
                var psi = new ProcessStartInfo(PowerShellExe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
                foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(ps)) }) psi.ArgumentList.Add(a);
                string err;
                using (var p = Process.Start(psi))
                {
                    p.StandardOutput.ReadToEnd();
                    err = p.StandardError.ReadToEnd().Trim();
                    p.WaitForExit(30000);
                }
                if (File.Exists(lnk))
                {
                    StartMenuEntry = lnk;
                    Add(T("step_shortcut"), "ok", T("shortcut_ok", T("shortcut_name")));
                }
                else Add(T("step_shortcut"), "skip", T("shortcut_fail", err.Split('\n')[0]));
            }
            catch (Exception ex) { Add(T("step_shortcut"), "skip", T("shortcut_fail", ex.Message)); }
            ShowLast();
        }

        // ---------------------------------------------------------------------
        // Step 4: AI apps (MCP)
        // ---------------------------------------------------------------------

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

        // ---------------------------------------------------------------------
        // Messages (English here, Korean in the embedded setup-ko.txt)
        // ---------------------------------------------------------------------

        private static readonly Dictionary<string, string> English = new Dictionary<string, string>
        {
            ["title"] = "hwp-ai setup",
            ["subtitle"] = "Lets your AI apps create and edit Korean documents (.hwpx, .hwp)",
            ["plan_head"] = "Setup will:",
            ["plan_copy"] = "put hwp-ai in {0}",
            ["plan_path"] = "add that folder to PATH so AI agents can run hwp-ai",
            ["plan_root"] = "let AI open documents only in {0}",
            ["plan_apps"] = "connect hwp-ai to these AI apps over MCP: {0}",
            ["plan_missing"] = "not installed here: {0}",
            ["plan_change"] = "To install without connecting AI apps: hwp-ai setup --no-apps in a terminal (see hwp-ai help)",
            ["q_start"] = "Continue?",
            ["choice_install"] = "Install",
            ["choice_cancel"] = "Cancel",
            ["keys_hint"] = "←→ move, Enter choose",
            ["cancelled"] = "Nothing was changed.",
            ["step_copy"] = "Program",
            ["step_root"] = "Folders the AI may open",
            ["plan_noroot"] = "The AI may open documents in any folder of this computer",
            ["scope_all"] = "any folder (no limit)",
            ["q_scope"] = "Which folders may the AI open?",
            ["scope_docs"] = "Documents only ({0})",
            ["scope_home"] = "My whole user folder ({0}: Desktop, Downloads and more)",
            ["scope_pick"] = "One folder I choose",
            ["scope_now"] = "(now: {0})",
            ["scope_none"] = "No limit (any folder on this computer)",
            ["scope_pick_title"] = "Choose the folder the AI may open",
            ["scope_pick_wait"] = "Choose a folder in the window that opened.",
            ["scope_pick_type"] = "Type the folder path and press Enter (or drop the folder on this window):",
            ["scope_pick_none"] = "No folder chosen. Choose again.",
            ["keys_hint_list"] = "↑↓ move, Enter or number choose, Esc cancel",
            ["step_shortcut"] = "Start menu",
            ["shortcut_name"] = "hwp-ai setup",
            ["shortcut_ok"] = "added \"{0}\"",
            ["shortcut_fail"] = "not added ({0})",
            ["scope_change_win"] = "To change which folders the AI may open: open \"hwp-ai setup\" from the Start menu and choose again.",
            ["scope_change"] = "To change which folders the AI may open: run hwp-ai setup in a terminal and choose again.",
            ["step_apps"] = "AI apps (MCP)",
            ["copy_same"] = "already installed at {0}",
            ["copy_ok"] = "copied to {0}",
            ["copy_fail"] = "could not copy to {0} ({1}). Close the AI apps that use hwp-ai and run setup again.",
            ["inuse"] = "{0} is running the installed hwp-ai ({1} running), so it cannot be replaced.",
            ["inuse_someone"] = "An AI app",
            ["q_inuse"] = "End the running hwp-ai and copy again?",
            ["path_already"] = "{0} is already on PATH",
            ["path_rc_already"] = "{0} is already added in {1}",
            ["path_ok_win"] = "added {0} to the user PATH (new terminals see it)",
            ["path_ok_rc"] = "added {0} in {1} (new terminals see it)",
            ["path_test"] = "not changed (test home)",
            ["root_missing"] = "Folder not found: {0}",
            ["app_ok"] = "registered in {0}",
            ["app_none"] = "no supported AI app found (Claude Desktop, Claude Code, Cursor, Codex); see the mcp section of docs/cli-reference.md to add it by hand",
            ["not_found_label"] = "Not installed",
            ["json_bad"] = "{0} is not plain JSON (or has comments), so it was not changed; add the hwp-ai entry by hand",
            ["summary"] = "Result:",
            ["done"] = "Done",
            ["done_with_errors"] = "Done, with problems (see below)",
            ["status_ok"] = "OK",
            ["status_skip"] = "SKIP",
            ["status_fail"] = "FAIL",
            ["next_head"] = "Next:",
            ["try_prompt"] = "Read {1} in {0} and summarize it.",
            ["try_file"] = "Sample document for a first try: {0}",
            ["try_say"] = "Say this to your AI app: \"{0}\"",
            ["try_sending"] = "Trying it once with {0}: \"{1}\" (takes up to a few minutes)",
            ["try_answer"] = "{0} answered:",
            ["try_ok"] = "hwp-ai works. Ask your AI app the same way about your own documents.",
            ["try_fail"] = "The automatic try with {0} did not finish ({1}).",
            ["try_timeout"] = "no answer in {0} seconds",
            ["try_hint"] = " Read the file with the hwp-ai MCP tool (hwp_read).",
            ["try_not_read"] = "the answer did not contain the document's text",
            ["try_login"] = "{0} is not logged in. Run {1} in a terminal and log in, then it works",
            ["sample_name"] = "report.hwpx",
            ["sample_text"] = "Weekly report\nThis week the team finished the sign-up page and fixed 12 bugs.\nNext week: payment page and a load test.",
            ["sample_table"] = "Item|Status|Owner\nSign-up page|Done|Alex\nPayment page|Next week|Sam",
            ["restart_needed"] = "{0} can use hwp-ai only after being fully closed and opened again.",
            ["restart_none"] = "None of them is open now, so hwp-ai is ready the next time you open them.",
            ["q_restart"] = "Close {0} now and open again?",
            ["choice_yes"] = "Yes (Y)",
            ["choice_no"] = "No (N)",
            ["restart_ok"] = "{0} closed and opened again",
            ["restart_fail"] = "{0} could not be restarted ({1}); quit it from the tray icon and open it again",
            ["restart_open_yourself"] = "closed; open it again yourself",
            ["restart_later"] = "Not restarted. Quit {0} completely (also from the tray icon) and open again before using hwp-ai.",
            ["restart_manual"] = "Open apps not restarted: {0}. Quit them completely and open again.",
            ["restart_cli"] = "Claude Code and Codex in a terminal pick up hwp-ai in a newly opened window.",
            ["restart_self"] = "{0} is running this setup, so it was not closed. After setup, quit {0} completely and open it again.",
            ["inuse_self"] = "The program that started this setup runs the installed hwp-ai; it is not ended. Close it and run setup again if the copy fails.",
            ["cmd_unsafe"] = "This path contains a character cmd.exe cannot pass safely (\" % !, a line break, or a trailing \\): {0}",
            ["toml_manual"] = "{0} defines hwp-ai in a form setup does not edit (dotted keys, an inline table or the table twice), so it was not changed; edit the hwp-ai entry by hand",
            ["press_enter"] = "Press Enter to close."
        };

        private static Dictionary<string, string> _local;

        private static Dictionary<string, string> Local()
        {
            if (_local != null) return _local;
            _local = new Dictionary<string, string>();
            if (!UseKorean()) return _local;
            try
            {
                using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("HwpAi.Cli.setup-ko.txt"))
                using (var r = new StreamReader(s, Encoding.UTF8))
                {
                    string line;
                    while ((line = r.ReadLine()) != null)
                    {
                        int eq = line.IndexOf('=');
                        if (line.StartsWith("#", StringComparison.Ordinal) || eq <= 0) continue;
                        _local[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Replace("\\n", "\n");
                    }
                }
            }
            catch { _local.Clear(); }
            return _local;
        }

        private static bool UseKorean()
        {
            string forced = Environment.GetEnvironmentVariable("HWPAI_LANG");
            if (!string.IsNullOrEmpty(forced)) return forced.StartsWith("ko", StringComparison.OrdinalIgnoreCase);
            if (CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ko") return true;
            string lang = Environment.GetEnvironmentVariable("LANG") ?? "";
            return lang.StartsWith("ko", StringComparison.OrdinalIgnoreCase);
        }

        private static string T(string key, params object[] args)
        {
            string fmt;
            if (!Local().TryGetValue(key, out fmt)) fmt = English[key];
            return args.Length == 0 ? fmt : string.Format(CultureInfo.InvariantCulture, fmt, args);
        }
    }
}
