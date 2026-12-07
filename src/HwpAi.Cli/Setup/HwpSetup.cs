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

        // Entry points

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
    }
}
