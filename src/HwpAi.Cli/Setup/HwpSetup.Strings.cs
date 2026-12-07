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
