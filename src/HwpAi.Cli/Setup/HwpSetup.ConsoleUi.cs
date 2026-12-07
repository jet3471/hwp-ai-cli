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
    }
}
