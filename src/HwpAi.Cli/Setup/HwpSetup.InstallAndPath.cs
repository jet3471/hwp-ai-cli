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

        // Step 1: copy the binary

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

        // Step 2: PATH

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

        // Step 3: document folder (--root, otherwise Documents)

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

        // Start menu entry (Windows): the easy way back to the scope question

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
    }
}
