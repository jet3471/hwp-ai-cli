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
    }
}
