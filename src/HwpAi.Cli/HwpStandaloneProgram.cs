using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace HwpAiAssistant
{
    // =========================================================================
    // Headless CLI Runner & Entry Point (hwp-ai)
    // =========================================================================

    public static class HwpStandaloneProgram
    {
        private static readonly HashSet<string> KnownCliSubcommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "cli", "--cli", "--help", "-h", "help",
            "create", "read", "insert-text", "replace", "set-table", "export", "ask",
            "page-setup", "columns", "header-footer", "format", "merge-cells", "split-cell", "style-table", "footnote", "template", "stats",
            "field", "fields", "fill", "cell", "table-layout", "page-border", "layout",
            "sign", "sign-stamp", "sign-image", "sign-request", "request-sign"
        };

        private static readonly HashSet<string> SupportedTemplates = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "official", "report", "minutes", "paper2col"
        };

        private static readonly HashSet<string> WriteInPlaceCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "create", "template", "page-setup", "columns", "header-footer", "page-border",
            "format", "insert-text", "replace", "sign-image", "footnote",
            "set-table", "style-table", "table-layout", "cell", "merge-cells", "split-cell", "field"
        };

        private static readonly HashSet<string> ValidParaAligns = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "LEFT", "CENTER", "RIGHT", "JUSTIFY"
        };

        private static readonly HashSet<string> ValidHorzAligns = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "LEFT", "CENTER", "RIGHT"
        };

        private static readonly HashSet<string> ValidVertAligns = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "TOP", "CENTER", "BOTTOM"
        };

        private static readonly HashSet<string> ValidPageNumberFormats = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "DIGIT", "CIRCLED_DIGIT", "ROMAN_CAPITAL", "ROMAN_SMALL",
            "LATIN_CAPITAL", "LATIN_SMALL", "CIRCLED_LATIN_CAPITAL", "CIRCLED_LATIN_SMALL",
            "HANGUL_SYLLABLE", "CIRCLED_HANGUL_SYLLABLE", "HANGUL_JAMO", "CIRCLED_HANGUL_JAMO",
            "HANGUL_PHONETIC", "IDEOGRAPH", "CIRCLED_IDEOGRAPH"
        };

        private static bool IsValidHexColor(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length != 7 || s[0] != '#') return false;
            for (int i = 1; i < 7; i++)
            {
                char c = s[i];
                bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!isHex) return false;
            }
            return true;
        }

        private static bool IsValidHexColorOrNone(string s)
        {
            return !string.IsNullOrEmpty(s) && (s.Equals("none", StringComparison.OrdinalIgnoreCase) || IsValidHexColor(s));
        }

        private static void ConfigureConsoleUtf8Safe()
        {
            try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { }
            try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }
            try { Console.InputEncoding = Encoding.UTF8; } catch { }
            try
            {
                var stdOut = Console.OpenStandardOutput();
                if (stdOut != null && stdOut != Stream.Null)
                    Console.SetOut(new StreamWriter(stdOut, new UTF8Encoding(false)) { AutoFlush = true });
                var stdErr = Console.OpenStandardError();
                if (stdErr != null && stdErr != Stream.Null)
                    Console.SetError(new StreamWriter(stdErr, new UTF8Encoding(false)) { AutoFlush = true });
            }
            catch { }
        }

        public static int Main(string[] args)
        {
            ConfigureConsoleUtf8Safe();
            if (args != null && args.Length > 0 && args[0] != null && args[0].Equals("mcp", StringComparison.OrdinalIgnoreCase))
                return HwpMcpServer.Run(args.Skip(1).ToArray());
            if (args != null && args.Length > 0 && args[0] != null && args[0].Equals("setup", StringComparison.OrdinalIgnoreCase))
                return HwpSetup.Run(args.Skip(1).ToArray(), false);
            // Opened by double-click (no shell, no agent): run the setup wizard instead of printing help.
            if ((args == null || args.Length == 0) && HwpSetup.StartedByDoubleClick())
                return HwpSetup.Run(new string[0], true);
            bool jsonMode = false;
            string[] cleanArgs = StripJsonFlag(args ?? new string[0], out jsonMode);

            if (cleanArgs.Length == 0)
            {
                PrintCliHelp(null, jsonMode);
                return CliExitCodes.Ok;
            }

            string first = cleanArgs[0].Trim();
            string[] cliArgs = (first.Equals("cli", StringComparison.OrdinalIgnoreCase) || first.Equals("--cli", StringComparison.OrdinalIgnoreCase))
                ? cleanArgs.Skip(1).ToArray()
                : cleanArgs;
            int exitCode = RunCli(cliArgs, jsonMode);
            // Save warnings go to stderr in both modes so the single JSON line on stdout stays unchanged.
            foreach (string warning in StandaloneHwpDocument.TakeSaveWarnings())
                Console.Error.WriteLine("warning: " + warning);
            return exitCode;
        }

        // Options that take a value. The word after them (or the part after '=' in --name=value) is
        // that value and is never read as a flag such as --json, --force or -h.
        private static readonly HashSet<string> ValueOptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "--text", "--table", "--template", "--type",
            "--paper", "--preset", "--orientation", "--top", "--bottom", "--left", "--right", "--header", "--footer", "--gutter",
            "--count", "--gap",
            "--page-number", "--num-format", "--header-align", "--footer-align", "--header-line",
            "--width", "--color", "--offset", "--from", "--bg",
            "--style", "--font", "--size", "--align", "--line-spacing", "--space-before", "--space-after", "--match", "--index",
            "--r1", "--c1", "--r2", "--c2", "--row", "--col", "--rows", "--cols",
            "--format", "--after", "--old", "--new", "--nth", "--image",
            "--name", "--value", "--direction", "--help-text", "--paragraph",
            "--set", "--out", "--valign", "--encoding",
            "--border", "--outline", "--border-left", "--border-right", "--border-top", "--border-bottom",
            "--widths", "--heights", "--page", "--dpi",
            "--recipient", "--prompt", "--agent"
        };

        // Whether an option takes a value in this command: set-table --new and table-layout --header are flags.
        private static bool TakesValue(string cmd, string option)
        {
            if (option == null || !ValueOptions.Contains(option)) return false;
            if (cmd == "set-table" && option.Equals("--new", StringComparison.OrdinalIgnoreCase)) return false;
            if (cmd == "table-layout" && option.Equals("--header", StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        private static bool IsJsonFlag(string a)
        {
            return a != null && a.Equals("--json", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsCliPrefix(string a)
        {
            return a != null && (a.Trim().Equals("cli", StringComparison.OrdinalIgnoreCase) || a.Trim().Equals("--cli", StringComparison.OrdinalIgnoreCase));
        }

        // Marks every word that is the value of the option before it. args[cmdIndex] is the command.
        private static bool[] ValuePositions(string[] args, int cmdIndex)
        {
            var isValue = new bool[args.Length];
            if (cmdIndex < 0 || cmdIndex >= args.Length || args[cmdIndex] == null) return isValue;
            string cmd = args[cmdIndex].Trim().ToLowerInvariant();
            for (int i = cmdIndex + 1; i < args.Length - 1; i++)
            {
                if (TakesValue(cmd, args[i]))
                {
                    isValue[i + 1] = true;
                    i++;
                }
            }
            return isValue;
        }

        private static string[] StripJsonFlag(string[] args, out bool jsonMode)
        {
            jsonMode = false;
            // The command is the first word that is neither --json nor the optional cli prefix.
            int cmdIndex = 0;
            while (cmdIndex < args.Length && (IsJsonFlag(args[cmdIndex]) || IsCliPrefix(args[cmdIndex]))) cmdIndex++;
            bool[] isValue = ValuePositions(args, cmdIndex);
            var list = new List<string>(args.Length);
            for (int i = 0; i < args.Length; i++)
            {
                if (!isValue[i] && IsJsonFlag(args[i]))
                {
                    jsonMode = true;
                }
                else
                {
                    list.Add(args[i]);
                }
            }
            return list.ToArray();
        }

        private static int Fail(bool jsonMode, string code, string message)
        {
            int exitCode = CliErrorCodes.GetExitCode(code);
            if (jsonMode)
            {
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "{{\"ok\":false,\"error\":{{\"code\":\"{0}\",\"message\":\"{1}\"}}}}",
                    EscapeCliJson(code), EscapeCliJson(message)));
            }
            else
            {
                Console.Error.WriteLine("error: " + code + ": " + message);
            }
            return exitCode;
        }

        private static int RunCli(string[] args, bool jsonMode)
        {
            if (args == null || args.Length == 0 || IsCliHelpFlag(args[0]) || args[0].Equals("help", StringComparison.OrdinalIgnoreCase))
            {
                string topic = (args != null && args.Length >= 2) ? args[1].ToLowerInvariant() : null;
                PrintCliHelp(topic, jsonMode);
                return CliExitCodes.Ok;
            }

            string cmd = args[0].ToLowerInvariant();
            if (!KnownCliSubcommands.Contains(cmd))
            {
                return Fail(jsonMode, CliErrorCodes.Usage, "Unknown command '" + cmd + "'. Run 'hwp-ai help' for available commands.");
            }

            if (cmd == "sign" || cmd == "sign-stamp" || cmd == "sign-request" || cmd == "request-sign" || cmd == "ask")
            {
                return Fail(jsonMode, CliErrorCodes.Unsupported, "Command '" + cmd + "' is not supported in the CLI.");
            }

            bool[] isValue = ValuePositions(args, 0);
            for (int i = 1; i < args.Length; i++)
            {
                if (!isValue[i] && IsCliHelpFlag(args[i]))
                {
                    PrintCliHelp(cmd, jsonMode);
                    return CliExitCodes.Ok;
                }
            }

            bool forceMode = HasFlag(args, "--force");
            if (args.Length >= 2 && args[1].StartsWith("-"))
            {
                return Fail(jsonMode, CliErrorCodes.Usage, "File path must immediately follow the command. Example: hwp-ai " + cmd + " <file> [options]");
            }
            if (args.Length >= 2 && WriteInPlaceCommands.Contains(cmd) && !StandaloneHwpDocument.IsSupportedDocumentExtension(args[1]))
            {
                string badExt = Path.GetExtension(args[1]) ?? "";
                return Fail(jsonMode, CliErrorCodes.InvalidOption,
                    "Unsupported document extension '" + badExt + "'. Supported formats: .hwpx, .hwp, .hml.");
            }

            try
            {
                if (cmd == "create")
                {
                    if (args.Length < 2)
                        return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai create <file> [options]");
                    string file = args[1];
                    string text = GetOpt(args, "--text");
                    string rowsSpec = GetOpt(args, "--table");
                    string tpl = GetOpt(args, "--template");

                    var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
                    if (!string.IsNullOrEmpty(tpl))
                    {
                        if (!SupportedTemplates.Contains(tpl))
                            return Fail(jsonMode, CliErrorCodes.InvalidOption, "Unknown template '" + tpl + "'. Supported templates: official, report, minutes, paper2col.");
                        doc.ApplyDocumentTemplate(tpl);
                    }
                    else
                    {
                        doc.Blocks.Clear();
                        if (!string.IsNullOrEmpty(text))
                        {
                            foreach (string line in text.Replace("\\n", "\n").Replace("\r\n", "\n").Split('\n'))
                                doc.Blocks.Add(StandaloneDocBlock.CreateParagraph(line));
                        }
                        if (!string.IsNullOrEmpty(rowsSpec))
                        {
                            doc.Blocks.Add(StandaloneDocBlock.CreateTable(ParseCliTableRows(rowsSpec)));
                        }
                        if (doc.Blocks.Count == 0)
                            doc.Blocks.Add(StandaloneDocBlock.CreateParagraph(""));
                    }

                    ApplyCliPageSetupOptions(doc, args);
                    doc.SaveToFile(file);
                    string fullPath = Path.GetFullPath(file);
                    if (jsonMode)
                    {
                        int pCount = doc.Blocks.Count(b => b.Kind == StandaloneBlockKind.Paragraph);
                        int tCount = doc.Blocks.Count(b => b.Kind == StandaloneBlockKind.Table);
                        string tplJson = string.IsNullOrEmpty(tpl) ? "null" : ("\"" + EscapeCliJson(tpl.ToLowerInvariant()) + "\"");
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "{{\"ok\":true,\"command\":\"create\",\"file\":\"{0}\",\"template\":{1},\"paragraphs\":{2},\"tables\":{3}}}",
                            EscapeCliJson(fullPath), tplJson, pCount, tCount));
                    }
                    else
                    {
                        Console.WriteLine("[OK] Created " + fullPath);
                    }
                    return CliExitCodes.Ok;
                }

                if (cmd == "template")
                {
                    if (args.Length < 2)
                        return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai template <file> --type <official|report|minutes|paper2col>");
                    string file = args[1];
                    string tpl = GetOpt(args, "--type") ?? "official";
                    if (!SupportedTemplates.Contains(tpl))
                        return Fail(jsonMode, CliErrorCodes.InvalidOption, "Unknown template type '" + tpl + "'. Supported types: official, report, minutes, paper2col.");
                    var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
                    doc.ApplyDocumentTemplate(tpl);
                    doc.SaveToFile(file);
                    string fullPath = Path.GetFullPath(file);
                    if (jsonMode)
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "{{\"ok\":true,\"command\":\"template\",\"file\":\"{0}\",\"type\":\"{1}\"}}",
                            EscapeCliJson(fullPath), EscapeCliJson(tpl.ToLowerInvariant())));
                    }
                    else
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "[OK] Applied template '{0}' -> {1}", tpl, fullPath));
                    }
                    return CliExitCodes.Ok;
                }

                if (cmd == "page-setup")
                {
                    if (args.Length < 2)
                        return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai page-setup <file> [options]");
                    string file = args[1];
                    var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
                    doc.LoadFromFile(file);
                    ApplyCliPageSetupOptions(doc, args);
                    doc.XmlApplyPageSetup();
                    doc.SaveToFile(file);
                    string fullPath = Path.GetFullPath(file);
                    string orientStr = doc.PageSetup.IsLandscape ? "landscape" : "portrait";
                    if (jsonMode)
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "{{\"ok\":true,\"command\":\"page-setup\",\"file\":\"{0}\",\"paper\":\"{1}\",\"orientation\":\"{2}\",\"widthMm\":{3:F1},\"heightMm\":{4:F1},\"marginsMm\":{{\"top\":{5:F1},\"bottom\":{6:F1},\"left\":{7:F1},\"right\":{8:F1},\"header\":{9:F1},\"footer\":{10:F1},\"gutter\":{11:F1}}}}}",
                            EscapeCliJson(fullPath), EscapeCliJson(doc.PageSetup.PaperType), orientStr,
                            doc.PageSetup.EffectiveWidthMm, doc.PageSetup.EffectiveHeightMm,
                            doc.PageSetup.MarginTopMm, doc.PageSetup.MarginBottomMm,
                            doc.PageSetup.MarginLeftMm, doc.PageSetup.MarginRightMm,
                            doc.PageSetup.MarginHeaderMm, doc.PageSetup.MarginFooterMm, doc.PageSetup.MarginGutterMm));
                    }
                    else
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "[OK] Updated page-setup ({0} {1}, {2:F1}x{3:F1}mm, margins T{4:F1}/B{5:F1}/L{6:F1}/R{7:F1}) in {8}",
                            doc.PageSetup.PaperType, orientStr,
                            doc.PageSetup.EffectiveWidthMm, doc.PageSetup.EffectiveHeightMm,
                            doc.PageSetup.MarginTopMm, doc.PageSetup.MarginBottomMm,
                            doc.PageSetup.MarginLeftMm, doc.PageSetup.MarginRightMm,
                            fullPath));
                    }
                    return CliExitCodes.Ok;
                }

                if (cmd == "columns")
                {
                    if (args.Length < 2)
                        return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai columns <file> --count <1..4> [--gap <mm>] [--line]");
                    string file = args[1];
                    int cnt = ParseIntOpt(args, "--count", 2);
                    if (cnt < 1 || cnt > 4)
                        return Fail(jsonMode, CliErrorCodes.InvalidOption, "--count must be an integer from 1 to 4.");
                    var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
                    doc.LoadFromFile(file);
                    double gap = ParseDoubleOpt(args, "--gap", doc.PageSetup.ColumnGapMm, 0, MaxGapMm);
                    doc.PageSetup.ColumnCount = cnt;
                    doc.PageSetup.ColumnGapMm = gap;
                    if (HasFlag(args, "--line")) doc.PageSetup.ColumnDivideLine = true;
                    doc.XmlApplyColumns();
                    doc.SaveToFile(file);
                    string fullPath = Path.GetFullPath(file);
                    if (jsonMode)
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "{{\"ok\":true,\"command\":\"columns\",\"file\":\"{0}\",\"count\":{1},\"gapMm\":{2:F1},\"line\":{3}}}",
                            EscapeCliJson(fullPath), doc.PageSetup.ColumnCount, doc.PageSetup.ColumnGapMm,
                            doc.PageSetup.ColumnDivideLine ? "true" : "false"));
                    }
                    else
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "[OK] Set {0} column(s) (gap={1:F1}mm) in {2}",
                            doc.PageSetup.ColumnCount, doc.PageSetup.ColumnGapMm, fullPath));
                    }
                    return CliExitCodes.Ok;
                }

                if (cmd == "header-footer")
                {
                    if (args.Length < 2)
                        return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai header-footer <file> [options]");
                    string file = args[1];
                    var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
                    doc.LoadFromFile(file);
                    string hdr = GetOpt(args, "--header");
                    string ftr = GetOpt(args, "--footer");
                    string pnum = GetOpt(args, "--page-number");
                    string fmt = GetOpt(args, "--num-format");
                    string hAlign = GetOpt(args, "--header-align");
                    string fAlign = GetOpt(args, "--footer-align");
                    string hLine = GetOpt(args, "--header-line");
                    if (hdr != null) doc.PageSetup.HeaderText = hdr;
                    if (ftr != null) doc.PageSetup.FooterText = ftr;
                    if (hAlign != null)
                    {
                        if (!ValidHorzAligns.Contains(hAlign))
                            return Fail(jsonMode, CliErrorCodes.InvalidOption, "Invalid --header-align '" + hAlign + "'. Valid values: left, center, right.");
                        doc.PageSetup.HeaderAlign = hAlign.ToUpperInvariant();
                    }
                    if (fAlign != null)
                    {
                        if (!ValidHorzAligns.Contains(fAlign))
                            return Fail(jsonMode, CliErrorCodes.InvalidOption, "Invalid --footer-align '" + fAlign + "'. Valid values: left, center, right.");
                        doc.PageSetup.FooterAlign = fAlign.ToUpperInvariant();
                    }
                    if (HasFlag(args, "--hide-first")) doc.PageSetup.HideFirstPageHeaderFooter = true;
                    if (HasFlag(args, "--show-first")) doc.PageSetup.HideFirstPageHeaderFooter = false;
                    if (hLine != null)
                    {
                        string lt, lc, lerr;
                        double lw;
                        if (!HwpBorderSpec.TryParse(hLine, out lt, out lw, out lc, out lerr))
                            return Fail(jsonMode, CliErrorCodes.InvalidOption, "--header-line: " + lerr);
                        doc.PageSetup.HeaderLine = lt == "NONE" ? "" : HwpBorderSpec.Format(lt, lw, lc);
                    }
                    if (pnum != null)
                    {
                        string p = pnum.ToLowerInvariant();
                        if (p == "none") doc.PageSetup.PageNumberPos = HwpPageNumberPosition.None;
                        else if (p == "top-left") doc.PageSetup.PageNumberPos = HwpPageNumberPosition.TopLeft;
                        else if (p == "top-center") doc.PageSetup.PageNumberPos = HwpPageNumberPosition.TopCenter;
                        else if (p == "top-right") doc.PageSetup.PageNumberPos = HwpPageNumberPosition.TopRight;
                        else if (p == "bottom-left") doc.PageSetup.PageNumberPos = HwpPageNumberPosition.BottomLeft;
                        else if (p == "bottom-right") doc.PageSetup.PageNumberPos = HwpPageNumberPosition.BottomRight;
                        else if (p == "bottom-center") doc.PageSetup.PageNumberPos = HwpPageNumberPosition.BottomCenter;
                        else return Fail(jsonMode, CliErrorCodes.InvalidOption, "Invalid --page-number value '" + pnum + "'. Valid values: none, top-left, top-center, top-right, bottom-left, bottom-center, bottom-right.");
                    }
                    if (fmt != null)
                    {
                        if (!ValidPageNumberFormats.Contains(fmt))
                            return Fail(jsonMode, CliErrorCodes.InvalidOption, "Invalid --num-format '" + fmt + "'. Valid values: DIGIT, CIRCLED_DIGIT, ROMAN_CAPITAL, HANGUL_SYLLABLE (and other KS X 6101 number formats).");
                        doc.PageSetup.PageNumberFormat = fmt.ToUpperInvariant();
                    }
                    doc.XmlApplyHeaderFooter();
                    doc.SaveToFile(file);
                    string fullPath = Path.GetFullPath(file);
                    if (jsonMode)
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "{{\"ok\":true,\"command\":\"header-footer\",\"file\":\"{0}\",\"headerText\":\"{1}\",\"footerText\":\"{2}\",\"headerAlign\":\"{3}\",\"footerAlign\":\"{4}\",\"headerLine\":\"{5}\",\"pageNumberPos\":\"{6}\",\"pageNumberFormat\":\"{7}\",\"hideFirstPage\":{8}}}",
                            EscapeCliJson(fullPath),
                            EscapeCliJson(doc.PageSetup.HeaderText ?? ""),
                            EscapeCliJson(doc.PageSetup.FooterText ?? ""),
                            EscapeCliJson(doc.PageSetup.HeaderAlign ?? "LEFT"),
                            EscapeCliJson(doc.PageSetup.FooterAlign ?? "LEFT"),
                            EscapeCliJson(doc.PageSetup.HeaderLine ?? ""),
                            doc.PageSetup.PageNumberPos,
                            EscapeCliJson(doc.PageSetup.PageNumberFormat ?? "DIGIT"),
                            doc.PageSetup.HideFirstPageHeaderFooter ? "true" : "false"));
                    }
                    else
                    {
                        Console.WriteLine("[OK] Updated header/footer/page-number in " + fullPath);
                    }
                    return CliExitCodes.Ok;
                }

                if (cmd == "page-border")
                {
                    if (args.Length < 2)
                        return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai page-border <file> [options]");
                    string file = args[1];
                    var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
                    doc.LoadFromFile(file);
                    var ps = doc.PageSetup;
                    string type = GetOpt(args, "--type");
                    if (type != null)
                    {
                        string nt = HwpBorderSpec.NormalizeType(type);
                        if (nt == null)
                            return Fail(jsonMode, CliErrorCodes.InvalidOption, "Unknown border type: " + type + " (" + string.Join(", ", HwpBorderSpec.Types) + ")");
                        ps.PageBorderType = nt;
                    }
                    double w = ParseDoubleOpt(args, "--width", -1, 0, MaxBorderWidthMm);
                    if (w > 0) ps.PageBorderWidthMm = HwpBorderSpec.NormalizeWidth(w);
                    string color = GetOpt(args, "--color");
                    if (color != null)
                    {
                        if (!IsValidHexColor(color))
                            return Fail(jsonMode, CliErrorCodes.InvalidOption, "--color must be in #RRGGBB format: " + color);
                        ps.PageBorderColor = color.ToUpperInvariant();
                    }
                    double off = ParseDoubleOpt(args, "--offset", -1, 0, MaxBorderOffsetMm);
                    if (off >= 0) ps.PageBorderOffsetMm = off;
                    string from = GetOpt(args, "--from");
                    if (from != null)
                    {
                        string f = from.ToLowerInvariant();
                        if (f != "paper" && f != "body")
                            return Fail(jsonMode, CliErrorCodes.InvalidOption, "--from must be 'paper' or 'body'.");
                        ps.PageBorderTextBorder = f == "body" ? "CONTENT" : "PAPER";
                    }
                    if (HasFlag(args, "--header-inside")) ps.PageBorderHeaderInside = true;
                    if (HasFlag(args, "--no-header-inside")) ps.PageBorderHeaderInside = false;
                    if (HasFlag(args, "--footer-inside")) ps.PageBorderFooterInside = true;
                    if (HasFlag(args, "--no-footer-inside")) ps.PageBorderFooterInside = false;
                    string bg = GetOpt(args, "--bg");
                    if (bg != null)
                    {
                        if (!IsValidHexColorOrNone(bg))
                            return Fail(jsonMode, CliErrorCodes.InvalidOption, "--bg must be in #RRGGBB format or 'none': " + bg);
                        ps.PageBackgroundColor = bg.Equals("none", StringComparison.OrdinalIgnoreCase) ? "none" : bg.ToUpperInvariant();
                    }
                    doc.XmlApplyPageBorder();
                    doc.SaveToFile(file);
                    string fullPath = Path.GetFullPath(file);
                    string fromStr = ps.PageBorderTextBorder == "CONTENT" ? "body" : "paper";
                    if (jsonMode)
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "{{\"ok\":true,\"command\":\"page-border\",\"file\":\"{0}\",\"type\":\"{1}\",\"widthMm\":{2},\"color\":\"{3}\",\"offsetMm\":{4},\"from\":\"{5}\",\"headerInside\":{6},\"footerInside\":{7},\"backgroundColor\":\"{8}\"}}",
                            EscapeCliJson(fullPath), EscapeCliJson(ps.PageBorderType), ps.PageBorderWidthMm,
                            EscapeCliJson(ps.PageBorderColor), ps.PageBorderOffsetMm, fromStr,
                            ps.PageBorderHeaderInside ? "true" : "false",
                            ps.PageBorderFooterInside ? "true" : "false",
                            EscapeCliJson(ps.PageBackgroundColor ?? "")));
                    }
                    else
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "[OK] Page border {0} {1}mm {2}, offset {3}mm from {4} -> {5}",
                            ps.PageBorderType, ps.PageBorderWidthMm, ps.PageBorderColor, ps.PageBorderOffsetMm,
                            fromStr, fullPath));
                    }
                    return CliExitCodes.Ok;
                }

                if (cmd == "format")
                {
                    if (args.Length < 2)
                        return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai format <file> [options]");
                    string file = args[1];
                    var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
                    doc.LoadFromFile(file);
                    string styleName = GetOpt(args, "--style");
                    string font = GetOpt(args, "--font");
                    double sizePt = ParseDoubleOpt(args, "--size", -1, MinFontPt, MaxFontPt);
                    string color = GetOpt(args, "--color");
                    if (color != null)
                    {
                        if (!IsValidHexColor(color))
                            return Fail(jsonMode, CliErrorCodes.InvalidOption, "--color must be in #RRGGBB format: " + color);
                        color = color.ToUpperInvariant();
                    }
                    string align = GetOpt(args, "--align");
                    if (align != null)
                    {
                        if (!ValidParaAligns.Contains(align))
                            return Fail(jsonMode, CliErrorCodes.InvalidOption, "Invalid --align '" + align + "'. Valid values: justify, left, center, right.");
                        align = align.ToUpperInvariant();
                    }
                    double lineSp = ParseDoubleOpt(args, "--line-spacing", -1, MinLineSpacingPercent, MaxLineSpacingPercent);
                    bool bold = HasFlag(args, "--bold");
                    bool italic = HasFlag(args, "--italic");
                    bool underline = HasFlag(args, "--underline");
                    double spBefore = ParseDoubleOpt(args, "--space-before", -1, 0, MaxParagraphSpacePt);
                    double spAfter = ParseDoubleOpt(args, "--space-after", -1, 0, MaxParagraphSpacePt);
                    string matchText = GetOpt(args, "--match");

                    var paraBlocks = doc.Blocks.Where(x => x.Kind == StandaloneBlockKind.Paragraph).ToList();
                    var targets = paraBlocks;
                    string idxSpec = GetOpt(args, "--index");
                    if (!string.IsNullOrEmpty(idxSpec))
                    {
                        List<int> idx;
                        string selErr;
                        bool outOfRange;
                        if (!TryParseIndexList(idxSpec, paraBlocks.Count, out idx, out selErr, out outOfRange))
                            return Fail(jsonMode, outOfRange ? CliErrorCodes.ParagraphIndex : CliErrorCodes.InvalidOption, "--index: " + selErr);
                        targets = idx.Select(i => paraBlocks[i]).ToList();
                    }
                    if (!string.IsNullOrEmpty(matchText))
                        targets = targets.Where(x => (x.Text ?? "").Contains(matchText)).ToList();
                    if (targets.Count == 0)
                        return Fail(jsonMode, CliErrorCodes.NoMatch, "No matching paragraphs found.");

                    foreach (var b in targets)
                    {
                        if (spBefore >= 0) b.SpaceBeforePt = spBefore;
                        if (spAfter >= 0) b.SpaceAfterPt = spAfter;
                        if (HasFlag(args, "--page-break-before")) b.PageBreakBefore = true;
                        if (HasFlag(args, "--no-page-break-before")) b.PageBreakBefore = false;
                        if (!string.IsNullOrEmpty(styleName))
                        {
                            var st = doc.Styles.FirstOrDefault(s => s.Name.Equals(styleName, StringComparison.OrdinalIgnoreCase) || s.EngName.Equals(styleName, StringComparison.OrdinalIgnoreCase));
                            if (st != null) b.ApplyStyleDef(st);
                        }
                        if (!string.IsNullOrEmpty(font)) b.FontFamily = font;
                        if (sizePt > 0) b.FontSizePt = sizePt;
                        if (!string.IsNullOrEmpty(color)) b.TextColor = color;
                        if (!string.IsNullOrEmpty(align)) b.Alignment = align.ToUpperInvariant();
                        if (lineSp > 0) b.LineSpacingPercent = lineSp;
                        if (bold) b.Bold = true;
                        if (italic) b.Italic = true;
                        if (underline) b.Underline = true;
                    }
                    doc.XmlApplyFormat(
                        targets,
                        !string.IsNullOrEmpty(styleName), styleName,
                        !string.IsNullOrEmpty(font), sizePt > 0, !string.IsNullOrEmpty(color),
                        !string.IsNullOrEmpty(align), lineSp > 0,
                        bold, italic, underline,
                        spBefore >= 0, spAfter >= 0,
                        HasFlag(args, "--page-break-before"), HasFlag(args, "--no-page-break-before"));
                    doc.SaveToFile(file);
                    string fullPath = Path.GetFullPath(file);
                    if (jsonMode)
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "{{\"ok\":true,\"command\":\"format\",\"file\":\"{0}\",\"formattedParagraphs\":{1}}}",
                            EscapeCliJson(fullPath), targets.Count));
                    }
                    else
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "[OK] Applied paragraph/character formatting to {0} paragraph(s) in {1}",
                            targets.Count, fullPath));
                    }
                    return CliExitCodes.Ok;
                }

                if (cmd == "merge-cells")
                {
                    if (args.Length < 2)
                        return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai merge-cells <file> [--table 0] --r1 <int> --c1 <int> --r2 <int> --c2 <int>");
                    string file = args[1];
                    var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
                    doc.LoadFromFile(file);
                    int tblIdx = ParseIntOpt(args, "--table", 0);
                    int r1 = ParseIntOpt(args, "--r1", 0);
                    int c1 = ParseIntOpt(args, "--c1", 0);
                    int r2 = ParseIntOpt(args, "--r2", 0);
                    int c2 = ParseIntOpt(args, "--c2", 1);
                    var tables = doc.Blocks.Where(b => b.Kind == StandaloneBlockKind.Table).ToList();
                    if (tblIdx < 0 || tblIdx >= tables.Count)
                        return Fail(jsonMode, CliErrorCodes.TableIndex, "Table index " + tblIdx + " is out of range (tables in document: " + tables.Count + ").");
                    var t = tables[tblIdx];
                    t.EnsureCellGrid();
                    int rowCnt = t.CellGrid.Count;
                    int colCnt = rowCnt > 0 ? t.CellGrid[0].Count : 0;
                    if (r1 < 0 || r1 >= rowCnt || r2 < 0 || r2 >= rowCnt || c1 < 0 || c1 >= colCnt || c2 < 0 || c2 >= colCnt)
                        return Fail(jsonMode, CliErrorCodes.CellIndex, string.Format(CultureInfo.InvariantCulture, "Cell range ({0},{1})..({2},{3}) is out of bounds for table[{4}] ({5}x{6}).", r1, c1, r2, c2, tblIdx, rowCnt, colCnt));
                    doc.XmlMergeCells(t, r1, c1, r2, c2);
                    t.MergeCells(r1, c1, r2, c2);
                    doc.SaveToFile(file);
                    string fullPath = Path.GetFullPath(file);
                    if (jsonMode)
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "{{\"ok\":true,\"command\":\"merge-cells\",\"file\":\"{0}\",\"table\":{1},\"r1\":{2},\"c1\":{3},\"r2\":{4},\"c2\":{5}}}",
                            EscapeCliJson(fullPath), tblIdx, r1, c1, r2, c2));
                    }
                    else
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "[OK] Merged cells ({0},{1})..({2},{3}) in {4}", r1, c1, r2, c2, fullPath));
                    }
                    return CliExitCodes.Ok;
                }

                if (cmd == "split-cell")
                {
                    if (args.Length < 2)
                        return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai split-cell <file> [--table 0] --row <int> --col <int> [--rows 2] [--cols 1]");
                    string file = args[1];
                    var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
                    doc.LoadFromFile(file);
                    int tblIdx = ParseIntOpt(args, "--table", 0);
                    int row = ParseIntOpt(args, "--row", 0);
                    int col = ParseIntOpt(args, "--col", 0);
                    int sr = ParseIntOpt(args, "--rows", 2);
                    int sc = ParseIntOpt(args, "--cols", 1);
                    if (sr < 1 || sr > MaxSplitParts || sc < 1 || sc > MaxSplitParts)
                        return Fail(jsonMode, CliErrorCodes.InvalidOption, "--rows and --cols must be whole numbers from 1 to " + MaxSplitParts + ".");
                    var tables = doc.Blocks.Where(b => b.Kind == StandaloneBlockKind.Table).ToList();
                    if (tblIdx < 0 || tblIdx >= tables.Count)
                        return Fail(jsonMode, CliErrorCodes.TableIndex, "Table index " + tblIdx + " is out of range (tables in document: " + tables.Count + ").");
                    var t = tables[tblIdx];
                    t.EnsureCellGrid();
                    int rowCnt = t.CellGrid.Count;
                    int colCnt = rowCnt > 0 ? t.CellGrid[0].Count : 0;
                    if (row < 0 || row >= rowCnt || col < 0 || col >= colCnt)
                        return Fail(jsonMode, CliErrorCodes.CellIndex, string.Format(CultureInfo.InvariantCulture, "Cell ({0},{1}) is out of bounds for table[{2}] ({3}x{4}).", row, col, tblIdx, rowCnt, colCnt));
                    doc.XmlSplitCell(t, row, col, sr, sc);
                    t.SplitCell(row, col, sr, sc);
                    doc.SaveToFile(file);
                    string fullPath = Path.GetFullPath(file);
                    if (jsonMode)
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "{{\"ok\":true,\"command\":\"split-cell\",\"file\":\"{0}\",\"table\":{1},\"row\":{2},\"col\":{3},\"rows\":{4},\"cols\":{5}}}",
                            EscapeCliJson(fullPath), tblIdx, row, col, sr, sc));
                    }
                    else
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "[OK] Split cell ({0},{1}) in {2}", row, col, fullPath));
                    }
                    return CliExitCodes.Ok;
                }

                if (cmd == "style-table")
                {
                    if (args.Length < 2)
                        return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai style-table <file> [--preset default|official|blue|gray|academic] [--sum] [--avg]");
                    string file = args[1];
                    var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
                    doc.LoadFromFile(file);
                    string preset = GetOpt(args, "--preset") ?? "official";
                    bool addSum = HasFlag(args, "--sum");
                    bool addAvg = HasFlag(args, "--avg");
                    var tables = doc.Blocks.Where(b => b.Kind == StandaloneBlockKind.Table).ToList();
                    foreach (var tbl in tables)
                    {
                        tbl.EnsureCellGrid();
                        int prevRows = tbl.CellGrid.Count;
                        tbl.ApplyTableStylePreset(preset);
                        if (addSum) tbl.ApplyFormulaRow(false);
                        if (addAvg) tbl.ApplyFormulaRow(true);
                        doc.XmlStyleTable(tbl, prevRows);
                    }
                    doc.SaveToFile(file);
                    string fullPath = Path.GetFullPath(file);
                    if (jsonMode)
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "{{\"ok\":true,\"command\":\"style-table\",\"file\":\"{0}\",\"preset\":\"{1}\",\"tables\":{2},\"sum\":{3},\"avg\":{4}}}",
                            EscapeCliJson(fullPath), EscapeCliJson(preset), tables.Count,
                            addSum ? "true" : "false", addAvg ? "true" : "false"));
                    }
                    else
                    {
                        Console.WriteLine("[OK] Styled table(s) in " + fullPath);
                    }
                    return CliExitCodes.Ok;
                }

                if (cmd == "footnote")
                {
                    if (args.Length < 2)
                        return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai footnote <file> --text \"...\" [--type FOOTNOTE|ENDNOTE]");
                    string file = args[1];
                    string text = GetOpt(args, "--text") ?? "";
                    string type = (GetOpt(args, "--type") ?? "FOOTNOTE").ToUpperInvariant();
                    if (type != "FOOTNOTE" && type != "ENDNOTE")
                        return Fail(jsonMode, CliErrorCodes.InvalidOption, "Invalid --type '" + type + "'. Valid values: FOOTNOTE, ENDNOTE.");
                    var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
                    doc.LoadFromFile(file);
                    var fn = doc.AddFootnote(text, type);
                    doc.SaveToFile(file);
                    string fullPath = Path.GetFullPath(file);
                    if (jsonMode)
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "{{\"ok\":true,\"command\":\"footnote\",\"file\":\"{0}\",\"number\":{1},\"type\":\"{2}\"}}",
                            EscapeCliJson(fullPath), fn != null ? fn.Number : doc.Footnotes.Count, EscapeCliJson(type)));
                    }
                    else
                    {
                        Console.WriteLine("[OK] Added footnote to " + fullPath);
                    }
                    return CliExitCodes.Ok;
                }

                if (cmd == "layout")
                {
                    if (args.Length < 2)
                        return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai layout <file> [--detail] [--verify]");
                    string file = args[1];
                    if (!File.Exists(file))
                        return Fail(jsonMode, CliErrorCodes.FileNotFound, "File not found: " + file);
                    string ext = (Path.GetExtension(file) ?? "").ToLowerInvariant();
                    if (ext != ".hwpx" && ext != ".hwp")
                        return Fail(jsonMode, CliErrorCodes.Unsupported, "layout supports .hwpx and .hwp. Convert other formats with: hwp-ai export <file> --out <name>.hwpx");
                    bool detail = HasFlag(args, "--detail");
                    bool verify = HasFlag(args, "--verify");
                    if (verify && ext == ".hwp")
                        return Fail(jsonMode, CliErrorCodes.Unsupported, "--verify needs an .hwpx file (text is not measured for .hwp). Convert with: hwp-ai export <file> --out <name>.hwpx");
                    var lr = ext == ".hwp"
                        ? HwpAiAssistant.Layout.Hwp5PageLayout.Analyze(file)
                        : HwpAiAssistant.Layout.HwpxPageLayout.Analyze(file, verify);
                    foreach (var w in lr.Warnings) Console.Error.WriteLine("warning: " + w);
                    string fullPath = Path.GetFullPath(file);
                    if (jsonMode)
                    {
                        Console.WriteLine(LayoutToJson(lr, fullPath, detail, verify));
                    }
                    else
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "pages: {0} (mode: {1}; stored paragraphs: {2}, measured paragraphs: {3})",
                            lr.Pages, lr.Mode, lr.StoredParagraphs, lr.ComputedParagraphs));
                        foreach (var sec in lr.Sections)
                            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "section {0}: pages {1}-{2}, paper {3:0.0}x{4:0.0} mm, body {5:0.0}x{6:0.0} mm, columns {7}",
                                sec.Index, sec.FirstPage, sec.LastPage, sec.PaperWidthHu * 25.4 / 7200, sec.PaperHeightHu * 25.4 / 7200,
                                sec.BodyWidthHu * 25.4 / 7200, sec.BodyHeightHu * 25.4 / 7200, sec.Columns));
                        if (verify)
                        {
                            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "verify: computed line breaks equal stored ones in {0}/{1} plain paragraphs ({2}/{3} with more than one line)",
                                lr.VerifyMatched, lr.VerifyChecked, lr.VerifyMultiLineMatched, lr.VerifyMultiLineChecked));
                            foreach (var v in lr.VerifySamples) Console.WriteLine("verify mismatch: " + v);
                        }
                        foreach (var t in lr.Tables)
                            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "table: section {0} paragraph {1}, {2} rows, pages {3}-{4}{5}",
                                t.Section, t.Paragraph, t.Rows, t.StartPage, t.EndPage, t.InlineObject ? " (inline)" : ""));
                        int lastPage = 0;
                        foreach (var lp in lr.Paragraphs)
                        {
                            if (detail)
                                Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "paragraph {0}.{1}: pages {2}-{3}, lines {4}, {5}: {6}",
                                    lp.Section, lp.Index, lp.StartPage, lp.EndPage, lp.Lines, lp.Source, lp.Preview));
                            else
                            {
                                for (int pg = Math.Max(lastPage + 1, lp.StartPage); pg <= lp.EndPage; pg++)
                                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "page {0} starts {1} paragraph {2}.{3}: {4}",
                                        pg, pg > lp.StartPage ? "inside" : "at", lp.Section, lp.Index, lp.Preview));
                            }
                            lastPage = Math.Max(lastPage, lp.EndPage);
                        }
                    }
                    return CliExitCodes.Ok;
                }

                if (cmd == "stats")
                {
                    if (args.Length < 2)
                        return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai stats <file>");
                    string file = args[1];
                    var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
                    doc.LoadFromFile(file);
                    int cWith, cNo, words, lines, paras, tbls, pages;
                    double wongoji;
                    doc.GetDocumentStatistics(out cWith, out cNo, out words, out lines, out paras, out tbls, out pages, out wongoji);
                    string fullPath = Path.GetFullPath(file);
                    if (jsonMode)
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "{{\"ok\":true,\"command\":\"stats\",\"file\":\"{0}\",\"charWithSpaces\":{1},\"charWithoutSpaces\":{2},\"words\":{3},\"lines\":{4},\"paragraphs\":{5},\"tables\":{6},\"footnotes\":{7},\"pages\":{8},\"wongoji200\":{9:0.0}}}",
                            EscapeCliJson(fullPath), cWith, cNo, words, lines, paras, tbls, doc.Footnotes.Count, pages, wongoji));
                    }
                    else
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "{{\"charWithSpaces\":{0},\"charWithoutSpaces\":{1},\"words\":{2},\"lines\":{3},\"paragraphs\":{4},\"tables\":{5},\"footnotes\":{6},\"pages\":{7},\"wongoji200\":{8:0.0} }}",
                            cWith, cNo, words, lines, paras, tbls, doc.Footnotes.Count, pages, wongoji));
                    }
                    return CliExitCodes.Ok;
                }

                if (cmd == "read")
                {
                    if (args.Length < 2)
                        return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai read <file> [--format context|markdown|json]");
                    string file = args[1];
                    string rawFmt = GetOpt(args, "--format");
                    string fmt = (rawFmt ?? (jsonMode ? "json" : "context")).ToLowerInvariant();
                    if (fmt != "context" && fmt != "markdown" && fmt != "md" && fmt != "json")
                        return Fail(jsonMode, CliErrorCodes.InvalidOption, "Invalid --format '" + rawFmt + "'. Supported formats: context, markdown, json.");
                    var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
                    doc.LoadFromFile(file);
                    string fullPath = Path.GetFullPath(file);
                    if (jsonMode)
                    {
                        string docJson = doc.ToJson();
                        string normFmt = fmt == "md" ? "markdown" : fmt;
                        string rendered = (normFmt == "markdown" ? doc.ToMarkdown() : doc.ToStructuredContextText()).Replace("\r\n", "\n");
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "{{\"ok\":true,\"command\":\"read\",\"file\":\"{0}\",\"format\":\"{1}\",\"text\":\"{2}\",{3}",
                            EscapeCliJson(fullPath), EscapeCliJson(normFmt), EscapeCliJson(rendered), docJson.Substring(1)));
                    }
                    else
                    {
                        if (fmt == "json") Console.WriteLine(doc.ToJson());
                        else if (fmt == "markdown" || fmt == "md") Console.WriteLine(doc.ToMarkdown());
                        else Console.WriteLine(doc.ToStructuredContextText());
                    }
                    return CliExitCodes.Ok;
                }

                if (cmd == "insert-text")
                {
                    if (args.Length < 2)
                        return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai insert-text <file> --text \"...\" [--after \"...\"]");
                    string file = args[1];
                    string text = GetOpt(args, "--text") ?? "";
                    string after = GetOpt(args, "--after");
                    var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
                    if (File.Exists(file)) doc.LoadFromFile(file);
                    string err;
                    string normText = text.Replace("\\n", "\n");
                    string hint = !string.IsNullOrEmpty(after) ? "after:" + after : null;
                    if (!doc.InsertTextAtCursor(normText, out err, hint, null, false))
                    {
                        return Fail(jsonMode, CliErrorCodes.Usage, err);
                    }
                    doc.SaveToFile(file);
                    string fullPath = Path.GetFullPath(file);
                    int addedLines = normText.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n').Length;
                    if (jsonMode)
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "{{\"ok\":true,\"command\":\"insert-text\",\"file\":\"{0}\",\"addedParagraphs\":{1}}}",
                            EscapeCliJson(fullPath), addedLines));
                    }
                    else
                    {
                        Console.WriteLine("[OK] Inserted text into " + fullPath);
                    }
                    return CliExitCodes.Ok;
                }

                if (cmd == "replace")
                {
                    if (args.Length < 2)
                        return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai replace <file> --old \"...\" --new \"...\"");
                    string file = args[1];
                    string oldText = GetOpt(args, "--old");
                    string newText = GetOpt(args, "--new") ?? "";
                    if (string.IsNullOrEmpty(oldText))
                        return Fail(jsonMode, CliErrorCodes.Usage, "Missing or empty --old search text.");
                    string nthOpt = GetOpt(args, "--nth");
                    int nth = 0;
                    if (nthOpt != null && (!int.TryParse(nthOpt, NumberStyles.Integer, CultureInfo.InvariantCulture, out nth) || nth < 1))
                        return Fail(jsonMode, CliErrorCodes.InvalidOption, "--nth must be a whole number of 1 or more.");
                    var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
                    doc.LoadFromFile(file);
                    int count;
                    string err;
                    if (nth > 0)
                    {
                        if (!doc.HasLosslessHwpxDom)
                            return Fail(jsonMode, CliErrorCodes.Unsupported, "--nth needs an .hwpx document.");
                        if (!doc.ReplaceNthTextInDocument(oldText, newText, nth, out err))
                            return Fail(jsonMode, CliErrorCodes.NoMatch, err);
                        count = 1;
                    }
                    else
                    {
                        if (!doc.ReplaceTextInDocument(oldText, newText, out count, out err))
                        {
                            return Fail(jsonMode, CliErrorCodes.NoMatch, err);
                        }
                    }
                    doc.SaveToFile(file);
                    string fullPath = Path.GetFullPath(file);
                    if (jsonMode)
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "{{\"ok\":true,\"command\":\"replace\",\"file\":\"{0}\",\"replaced\":{1}}}",
                            EscapeCliJson(fullPath), count));
                    }
                    else
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "[OK] Replaced {0} occurrence(s) in {1}", count, fullPath));
                    }
                    return CliExitCodes.Ok;
                }

                if (cmd == "sign-image")
                {
                    if (args.Length < 2)
                        return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai sign-image <file> --image <sign.png> --match \"TEXT\" [--nth 1] [--width 18] [--front]");
                    string file = args[1];
                    string image = GetOpt(args, "--image");
                    string match = GetOpt(args, "--match");
                    if (string.IsNullOrEmpty(image))
                        return Fail(jsonMode, CliErrorCodes.Usage, "Missing --image <sign.png>.");
                    if (string.IsNullOrEmpty(match))
                        return Fail(jsonMode, CliErrorCodes.Usage, "Missing --match \"text\": the text the signature covers, for example the seal mark after a signer name.");
                    if (!File.Exists(image))
                        return Fail(jsonMode, CliErrorCodes.FileNotFound, "Image file not found: " + image);
                    int nth = 1;
                    string nthOpt = GetOpt(args, "--nth");
                    if (nthOpt != null && (!int.TryParse(nthOpt, NumberStyles.Integer, CultureInfo.InvariantCulture, out nth) || nth < 1))
                        return Fail(jsonMode, CliErrorCodes.InvalidOption, "--nth must be a whole number of 1 or more.");
                    double widthMm = 18;
                    string widthOpt = GetOpt(args, "--width");
                    if (widthOpt != null && (!double.TryParse(widthOpt, NumberStyles.Float, CultureInfo.InvariantCulture, out widthMm) || !double.IsFinite(widthMm) || widthMm <= 0 || widthMm > 200))
                        return Fail(jsonMode, CliErrorCodes.InvalidOption, "--width must be a number of millimeters between 0 and 200.");
                    bool front = HasFlag(args, "--front");
                    var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
                    doc.LoadFromFile(file);
                    if (!doc.HasLosslessHwpxDom)
                        return Fail(jsonMode, CliErrorCodes.Unsupported, "sign-image supports .hwpx documents. Convert with: hwp-ai export <file> --out <name>.hwpx");
                    string err;
                    var placed = doc.PlaceSignatureOverText(image, match, nth, widthMm, !front, out err);
                    if (placed == null)
                        return Fail(jsonMode, err != null && err.StartsWith("Only PNG", StringComparison.Ordinal) ? CliErrorCodes.InvalidOption : CliErrorCodes.NoMatch, err);
                    doc.SaveToFile(file);
                    string fullPath = Path.GetFullPath(file);
                    if (jsonMode)
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "{{\"ok\":true,\"command\":\"sign-image\",\"file\":\"{0}\",\"match\":\"{1}\",\"nth\":{2},\"binaryItem\":\"{3}\",\"widthMm\":{4},\"heightMm\":{5},\"wrap\":\"{6}\",\"positionEstimated\":{7}}}",
                            EscapeCliJson(fullPath), EscapeCliJson(match), nth, placed.BinaryItemId,
                            (placed.WidthHu * 25.4 / 7200).ToString("0.0", CultureInfo.InvariantCulture),
                            (placed.HeightHu * 25.4 / 7200).ToString("0.0", CultureInfo.InvariantCulture),
                            front ? "IN_FRONT_OF_TEXT" : "BEHIND_TEXT", placed.Estimated ? "true" : "false"));
                    }
                    else
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "[OK] Placed signature over '{0}' (occurrence {1}, {2}) in {3}", match, nth, front ? "in front of text" : "behind text", fullPath));
                        if (placed.Estimated)
                            Console.Error.WriteLine("warning: W_LAYOUT_ESTIMATED: the paragraph has no stored line layout; the signature position is estimated from font metrics.");
                    }
                    return CliExitCodes.Ok;
                }

                if (cmd == "set-table")
                {
                    if (args.Length < 2)
                        return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai set-table <file> --rows \"col1|col2\\nval1|val2\" [--new]");
                    string file = args[1];
                    string rowsSpec = GetOpt(args, "--rows");
                    bool forceNew = HasFlag(args, "--new");
                    var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
                    doc.LoadFromFile(file);
                    var rows = ParseCliTableRows(rowsSpec);
                    string err;
                    if (!doc.CreateOrFillTableFromRows(rows, out err, forceNew ? "new_table" : null, null))
                    {
                        return Fail(jsonMode, CliErrorCodes.Usage, err);
                    }
                    doc.SaveToFile(file);
                    string fullPath = Path.GetFullPath(file);
                    int cols = rows.Count > 0 ? rows.Max(r => r.Length) : 0;
                    if (jsonMode)
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "{{\"ok\":true,\"command\":\"set-table\",\"file\":\"{0}\",\"rows\":{1},\"cols\":{2},\"newTable\":{3}}}",
                            EscapeCliJson(fullPath), rows.Count, cols, forceNew ? "true" : "false"));
                    }
                    else
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "[OK] Updated table ({0} rows) in {1}", rows.Count, fullPath));
                    }
                    return CliExitCodes.Ok;
                }

                if (cmd == "field")
                {
                    if (args.Length < 2)
                        return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai field <file> [options]");
                    string file = args[1];
                    string match = GetOpt(args, "--match");
                    string name = GetOpt(args, "--name");
                    if (string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(match))
                        name = match.Trim().TrimStart('@').Trim('{', '}', '[', ']').Trim();
                    if (string.IsNullOrEmpty(name))
                        return Fail(jsonMode, CliErrorCodes.Usage, "Specify --name <field-name> or --match <placeholder>.");
                    if (!string.IsNullOrEmpty(match) && (GetOpt(args, "--value") ?? "").Contains(match))
                        return Fail(jsonMode, CliErrorCodes.Usage, "--value must not contain the --match placeholder text.");
                    string direction = GetOpt(args, "--direction");
                    if (string.IsNullOrEmpty(direction))
                        return Fail(jsonMode, CliErrorCodes.Usage, "Missing required --direction <prompt> option. Write the prompt in the document's language.");
                    string help = GetOpt(args, "--help-text") ?? "";
                    string value = GetOpt(args, "--value") ?? "";
                    bool all = HasFlag(args, "--all");
                    int tblIdx = ParseIntOpt(args, "--table", -1);
                    int rowIdx = ParseIntOpt(args, "--row", -1);
                    int colIdx = ParseIntOpt(args, "--col", -1);
                    int paraIdx = ParseIntOpt(args, "--paragraph", -1);

                    var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
                    doc.LoadFromFile(file);
                    int added = 0;
                    var paras = doc.Blocks.Where(b => b.Kind == StandaloneBlockKind.Paragraph).ToList();
                    var tables = doc.Blocks.Where(b => b.Kind == StandaloneBlockKind.Table).ToList();

                    // Place a click-here field inside a paragraph or cell text. When at < 0, append at the end and replace replaceLen chars.
                    Func<string, List<StandaloneField>, int, int, string> place = (text, fields, at, replaceLen) =>
                    {
                        text = text ?? "";
                        if (at < 0) at = text.Length;
                        if (fields.Any(o => at < o.Start + o.Length && o.Start < at + Math.Max(1, replaceLen)))
                            throw new CliException(CliErrorCodes.FieldConflict, "Field position overlaps an existing field: " + name);
                        var f = new StandaloneField { Name = name, Direction = direction, Help = help, Start = at, Length = replaceLen };
                        fields.Add(f);
                        added++;
                        return StandaloneField.SetValue(text, fields, f, value);
                    };

                    if (tblIdx >= 0)
                    {
                        if (tblIdx >= tables.Count)
                            return Fail(jsonMode, CliErrorCodes.TableIndex, "Table index " + tblIdx + " is out of range (tables in document: " + tables.Count + ").");
                        var t = tables[tblIdx];
                        t.EnsureCellGrid();
                        if (rowIdx < 0 || rowIdx >= t.CellGrid.Count || colIdx < 0 || colIdx >= t.CellGrid[rowIdx].Count || t.CellGrid[rowIdx][colIdx].IsMergedHidden)
                            return Fail(jsonMode, CliErrorCodes.CellIndex, "No visible cell at (--row " + rowIdx + ", --col " + colIdx + ") in table[" + tblIdx + "].");
                        var cell = t.CellGrid[rowIdx][colIdx];
                        string ct = cell.Text ?? "";
                        int at = string.IsNullOrEmpty(match) ? 0 : ct.IndexOf(match, StringComparison.Ordinal);
                        if (at < 0)
                            return Fail(jsonMode, CliErrorCodes.NoMatch, "Placeholder '" + match + "' was not found in cell (" + rowIdx + "," + colIdx + ").");
                        if (string.IsNullOrEmpty(match)) { cell.Fields.Clear(); ct = ""; }
                        cell.Text = place(ct, cell.Fields, at, string.IsNullOrEmpty(match) ? 0 : match.Length);
                        doc.XmlPlaceFieldInCell(cell, match, name, direction, help, value);
                        t.SyncRowsFromCellGrid();
                    }
                    else if (paraIdx >= 0 && string.IsNullOrEmpty(match))
                    {
                        if (paraIdx >= paras.Count)
                            return Fail(jsonMode, CliErrorCodes.ParagraphIndex, "Paragraph index " + paraIdx + " is out of range (paragraphs in document: " + paras.Count + ").");
                        paras[paraIdx].Text = place(paras[paraIdx].Text, paras[paraIdx].Fields, -1, 0);
                        paras[paraIdx].InlineRuns = new List<StandaloneInlineRun>();
                        doc.XmlPlaceFieldInParagraph(paras[paraIdx], null, name, direction, help, value);
                    }
                    else if (!string.IsNullOrEmpty(match))
                    {
                        if (paraIdx >= paras.Count)
                            return Fail(jsonMode, CliErrorCodes.ParagraphIndex, "Paragraph index " + paraIdx + " is out of range (paragraphs in document: " + paras.Count + ").");
                        bool done = false;
                        for (int pi = 0; pi < paras.Count && !done; pi++)
                        {
                            if (paraIdx >= 0 && pi != paraIdx) continue;
                            var p = paras[pi];
                            int at;
                            while (!done && (at = (p.Text ?? "").IndexOf(match, StringComparison.Ordinal)) >= 0)
                            {
                                p.Text = place(p.Text, p.Fields, at, match.Length);
                                p.InlineRuns = new List<StandaloneInlineRun>();
                                doc.XmlPlaceFieldInParagraph(p, match, name, direction, help, value);
                                if (!all) done = true;
                            }
                        }
                        if (paraIdx < 0)
                        {
                            foreach (var t in tables)
                            {
                                if (done) break;
                                t.EnsureCellGrid();
                                foreach (var cell in t.CellGrid.SelectMany(r => r).Where(x => !x.IsMergedHidden))
                                {
                                    if (done) break;
                                    int at;
                                    while (!done && (at = (cell.Text ?? "").IndexOf(match, StringComparison.Ordinal)) >= 0)
                                    {
                                        cell.Text = place(cell.Text, cell.Fields, at, match.Length);
                                        doc.XmlPlaceFieldInCell(cell, match, name, direction, help, value);
                                        if (!all) done = true;
                                    }
                                }
                                t.SyncRowsFromCellGrid();
                            }
                        }
                        if (added == 0)
                            return Fail(jsonMode, CliErrorCodes.NoMatch, "Placeholder '" + match + "' was not found in the document.");
                    }
                    else
                    {
                        return Fail(jsonMode, CliErrorCodes.Usage, "Specify field target location using --match, --paragraph, or --table/--row/--col.");
                    }
                    doc.SaveToFile(file);
                    string fullPath = Path.GetFullPath(file);
                    if (jsonMode)
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "{{\"ok\":true,\"command\":\"field\",\"file\":\"{0}\",\"name\":\"{1}\",\"direction\":\"{2}\",\"added\":{3}}}",
                            EscapeCliJson(fullPath), EscapeCliJson(name), EscapeCliJson(direction), added));
                    }
                    else
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "[OK] Added {0} click-here field(s) '{1}' in {2}", added, name, fullPath));
                    }
                    return CliExitCodes.Ok;
                }

                if (cmd == "fields")
                {
                    if (args.Length < 2)
                        return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai fields <file>");
                    string file = args[1];
                    var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
                    doc.LoadFromFile(file);
                    var items = new List<string>();
                    Action<string, string, StandaloneField> emit = (where, text, f) =>
                    {
                        text = text ?? "";
                        int s = Math.Max(0, Math.Min(text.Length, f.Start));
                        string val = text.Substring(s, Math.Max(0, Math.Min(text.Length - s, f.Length)));
                        items.Add(string.Format(CultureInfo.InvariantCulture,
                            "{{\"name\":\"{0}\",\"value\":\"{1}\",\"direction\":\"{2}\",\"help\":\"{3}\",\"location\":\"{4}\"}}",
                            EscapeCliJson(f.Name), EscapeCliJson(val), EscapeCliJson(f.Direction), EscapeCliJson(f.Help), where));
                    };
                    int pIdx = 0, tIdx = 0;
                    foreach (var b in doc.Blocks)
                    {
                        if (b.Kind == StandaloneBlockKind.Paragraph)
                        {
                            foreach (var f in b.Fields) emit("paragraph " + pIdx, b.Text, f);
                            pIdx++;
                        }
                        else if (b.Kind == StandaloneBlockKind.Table)
                        {
                            b.EnsureCellGrid();
                            for (int r = 0; r < b.CellGrid.Count; r++)
                                for (int c = 0; c < b.CellGrid[r].Count; c++)
                                    foreach (var f in b.CellGrid[r][c].Fields) emit(string.Format(CultureInfo.InvariantCulture, "table {0} row {1} col {2}", tIdx, r, c), b.CellGrid[r][c].Text, f);
                            tIdx++;
                        }
                    }
                    string fullPath = Path.GetFullPath(file);
                    if (jsonMode)
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "{{\"ok\":true,\"command\":\"fields\",\"file\":\"{0}\",\"count\":{1},\"fields\":[{2}]}}",
                            EscapeCliJson(fullPath), items.Count, string.Join(",", items.ToArray())));
                    }
                    else
                    {
                        Console.WriteLine("[" + string.Join(",\n ", items.ToArray()) + "]");
                    }
                    return CliExitCodes.Ok;
                }

                if (cmd == "fill")
                {
                    if (args.Length < 2)
                        return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai fill <file> --set \"name=value\" [--from <values.txt>] [--out <out.hwpx>] [--allow-missing]");
                    string file = args[1];
                    string outFile = GetOpt(args, "--out") ?? file;
                    if (!StandaloneHwpDocument.IsSupportedDocumentExtension(outFile))
                    {
                        string badExt = Path.GetExtension(outFile) ?? "";
                        return Fail(jsonMode, CliErrorCodes.InvalidOption,
                            "Unsupported document extension '" + badExt + "'. Supported formats: .hwpx, .hwp, .hml.");
                    }
                    var values = new List<KeyValuePair<string, string>>();
                    var setSpecs = new List<string>(GetOpts(args, "--set"));
                    string fromFile = GetOpt(args, "--from");
                    string encodingOpt = GetOpt(args, "--encoding");
                    bool hasEncodingFlag = HasFlag(args, "--encoding") || encodingOpt != null;
                    if (hasEncodingFlag)
                    {
                        if (string.IsNullOrWhiteSpace(encodingOpt))
                            return Fail(jsonMode, CliErrorCodes.InvalidOption, "--encoding must specify a text encoding name (for example utf-8 or cp949).");
                        try
                        {
                            StandaloneHwpDocument.ValidateTextEncoding(encodingOpt);
                        }
                        catch (InvalidDataException ex)
                        {
                            return Fail(jsonMode, CliErrorCodes.InvalidOption, ex.Message);
                        }
                    }
                    if (!string.IsNullOrEmpty(fromFile))
                    {
                        if (!File.Exists(fromFile))
                            return Fail(jsonMode, CliErrorCodes.FileNotFound, "Values file not found: " + fromFile);
                        string fromContent = StandaloneHwpDocument.ReadTextFileStrict(fromFile, encodingOpt, inspectXmlDeclaration: false);
                        setSpecs.AddRange(fromContent.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n').Where(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith("#")));
                    }
                    foreach (string spec in setSpecs)
                    {
                        int eq = spec.IndexOf('=');
                        if (eq <= 0)
                            return Fail(jsonMode, CliErrorCodes.Usage, "Invalid field assignment (expected 'name=value'): " + spec);
                        values.Add(new KeyValuePair<string, string>(spec.Substring(0, eq).Trim(), spec.Substring(eq + 1).Replace("\\n", "\n")));
                    }
                    if (values.Count == 0)
                        return Fail(jsonMode, CliErrorCodes.Usage, "Specify at least one --set \"name=value\" or --from <values.txt>.");

                    var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
                    doc.LoadFromFile(file);
                    var hit = new Dictionary<string, int>(StringComparer.Ordinal);
                    foreach (var kv in values) hit[kv.Key] = 0;
                    foreach (var b in doc.Blocks)
                    {
                        if (b.Kind == StandaloneBlockKind.Paragraph)
                        {
                            foreach (var f in b.Fields.ToList())
                                foreach (var kv in values.Where(v => v.Key == f.Name))
                                {
                                    b.Text = StandaloneField.SetValue(b.Text, b.Fields, f, kv.Value.Replace("\n", " "));
                                    b.InlineRuns = new List<StandaloneInlineRun>();
                                    hit[kv.Key]++;
                                }
                        }
                        else if (b.Kind == StandaloneBlockKind.Table)
                        {
                            b.EnsureCellGrid();
                            foreach (var cell in b.CellGrid.SelectMany(r => r))
                                foreach (var f in cell.Fields.ToList())
                                    foreach (var kv in values.Where(v => v.Key == f.Name))
                                    {
                                        cell.Text = StandaloneField.SetValue(cell.Text, cell.Fields, f, kv.Value);
                                        hit[kv.Key]++;
                                    }
                            b.SyncRowsFromCellGrid();
                        }
                    }
                    var missing = hit.Where(h => h.Value == 0).Select(h => h.Key).ToList();
                    if (missing.Count > 0 && !HasFlag(args, "--allow-missing"))
                    {
                        return Fail(jsonMode, CliErrorCodes.FieldNotFound,
                            "Field(s) not found in document: " + string.Join(", ", missing.ToArray()) + " (pass --allow-missing to ignore).");
                    }
                    doc.XmlFillFields(values);
                    doc.SaveToFile(outFile);
                    string fullPath = Path.GetFullPath(file);
                    string outFullPath = Path.GetFullPath(outFile);
                    int filledCount = hit.Values.Sum();
                    if (jsonMode)
                    {
                        string missingJson = string.Join(",", missing.Select(m => "\"" + EscapeCliJson(m) + "\"").ToArray());
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "{{\"ok\":true,\"command\":\"fill\",\"file\":\"{0}\",\"out\":\"{1}\",\"filled\":{2},\"missing\":[{3}]}}",
                            EscapeCliJson(fullPath), EscapeCliJson(outFullPath), filledCount, missingJson));
                    }
                    else
                    {
                        foreach (string m in missing)
                            Console.Error.WriteLine("warning: field not found in document: " + m);
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "[OK] Filled {0} field(s) -> {1}", filledCount, outFullPath));
                    }
                    return CliExitCodes.Ok;
                }

                if (cmd == "cell")
                {
                    if (args.Length < 2)
                        return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai cell <file> [options]");
                    string file = args[1];
                    var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
                    doc.LoadFromFile(file);
                    int tblIdx = ParseIntOpt(args, "--table", 0);
                    var tables = doc.Blocks.Where(b => b.Kind == StandaloneBlockKind.Table).ToList();
                    if (tblIdx < 0 || tblIdx >= tables.Count)
                        return Fail(jsonMode, CliErrorCodes.TableIndex, "Table index " + tblIdx + " is out of range (tables in document: " + tables.Count + ").");
                    var t = tables[tblIdx];
                    t.EnsureCellGrid();
                    if (t.CellGrid.Count == 0 || t.CellGrid[0].Count == 0)
                        return Fail(jsonMode, CliErrorCodes.CellIndex, "Table[" + tblIdx + "] has no cells.");
                    List<int> rowsSel, colsSel;
                    string selErr;
                    bool outOfRange;
                    if (!TryParseIndexList(GetOpt(args, "--row") ?? "*", t.CellGrid.Count, out rowsSel, out selErr, out outOfRange))
                        return Fail(jsonMode, outOfRange ? CliErrorCodes.CellIndex : CliErrorCodes.InvalidOption, "--row: " + selErr);
                    if (!TryParseIndexList(GetOpt(args, "--col") ?? "*", t.CellGrid[0].Count, out colsSel, out selErr, out outOfRange))
                        return Fail(jsonMode, outOfRange ? CliErrorCodes.CellIndex : CliErrorCodes.InvalidOption, "--col: " + selErr);
                    string text = GetOpt(args, "--text");
                    string bg = GetOpt(args, "--bg");
                    if (bg != null)
                    {
                        if (!IsValidHexColorOrNone(bg))
                            return Fail(jsonMode, CliErrorCodes.InvalidOption, "--bg must be in #RRGGBB format or 'none': " + bg);
                        bg = bg.Equals("none", StringComparison.OrdinalIgnoreCase) ? "none" : bg.ToUpperInvariant();
                    }
                    string color = GetOpt(args, "--color");
                    if (color != null)
                    {
                        if (!IsValidHexColor(color))
                            return Fail(jsonMode, CliErrorCodes.InvalidOption, "--color must be in #RRGGBB format: " + color);
                        color = color.ToUpperInvariant();
                    }
                    string font = GetOpt(args, "--font");
                    string align = GetOpt(args, "--align");
                    if (align != null)
                    {
                        if (!ValidParaAligns.Contains(align))
                            return Fail(jsonMode, CliErrorCodes.InvalidOption, "Invalid --align '" + align + "'. Valid values: left, center, right, justify.");
                        align = align.ToUpperInvariant();
                    }
                    string valign = GetOpt(args, "--valign");
                    if (valign != null)
                    {
                        if (!ValidVertAligns.Contains(valign))
                            return Fail(jsonMode, CliErrorCodes.InvalidOption, "Invalid --valign '" + valign + "'. Valid values: top, center, bottom.");
                        valign = valign.ToUpperInvariant();
                    }
                    double size = ParseDoubleOpt(args, "--size", -1, MinFontPt, MaxFontPt);
                    // Borders: --border (all 4 sides), --outline (outer perimeter of selection), --border-left/right/top/bottom (single side). Later options override earlier ones.
                    string[] borderOpts = { "--border", "--outline", "--border-left", "--border-right", "--border-top", "--border-bottom" };
                    var borderSpecs = new Dictionary<string, Tuple<string, double, string>>();
                    foreach (string bo in borderOpts)
                    {
                        string spec = GetOpt(args, bo);
                        if (spec == null) continue;
                        string bt, bc, berr;
                        double bw;
                        if (!HwpBorderSpec.TryParse(spec, out bt, out bw, out bc, out berr))
                            return Fail(jsonMode, CliErrorCodes.InvalidOption, bo + ": " + berr);
                        borderSpecs[bo] = Tuple.Create(bt, bw, bc);
                    }
                    int rFirst = rowsSel.Min(), rLast = rowsSel.Max(), cFirst = colsSel.Min(), cLast = colsSel.Max();
                    int changed = 0;
                    foreach (int r in rowsSel)
                        foreach (int c in colsSel)
                        {
                            var cell = t.CellGrid[r][c];
                            if (cell.IsMergedHidden) continue;
                            Tuple<string, double, string> bs;
                            if (borderSpecs.TryGetValue("--border", out bs))
                                for (int s = 0; s < 4; s++) cell.SetSideBorder(s, bs.Item1, bs.Item2, bs.Item3);
                            if (borderSpecs.TryGetValue("--outline", out bs))
                            {
                                int lastC = c + Math.Max(1, cell.ColSpan) - 1, lastR = r + Math.Max(1, cell.RowSpan) - 1;
                                if (c == cFirst) cell.SetSideBorder(0, bs.Item1, bs.Item2, bs.Item3);
                                if (lastC >= cLast) cell.SetSideBorder(1, bs.Item1, bs.Item2, bs.Item3);
                                if (r == rFirst) cell.SetSideBorder(2, bs.Item1, bs.Item2, bs.Item3);
                                if (lastR >= rLast) cell.SetSideBorder(3, bs.Item1, bs.Item2, bs.Item3);
                            }
                            for (int s = 0; s < 4; s++)
                                if (borderSpecs.TryGetValue(borderOpts[s + 2], out bs)) cell.SetSideBorder(s, bs.Item1, bs.Item2, bs.Item3);
                            if (text != null)
                            {
                                if (cell.Fields.Count > 0)
                                    return Fail(jsonMode, CliErrorCodes.FieldConflict, string.Format(CultureInfo.InvariantCulture, "Cell ({0},{1}) contains a field and cannot be overwritten with --text; use 'fill' instead.", r, c));
                                cell.Text = text.Replace("\\n", "\n");
                            }
                            if (!string.IsNullOrEmpty(bg)) cell.BackgroundColor = bg;
                            if (!string.IsNullOrEmpty(color)) cell.TextColor = color;
                            if (!string.IsNullOrEmpty(font)) cell.FontFamily = font;
                            if (!string.IsNullOrEmpty(align)) cell.HorzAlign = align.ToUpperInvariant();
                            if (!string.IsNullOrEmpty(valign)) cell.VertAlign = valign.ToUpperInvariant();
                            if (size > 0) cell.FontSizePt = size;
                            bool hasBold = HasFlag(args, "--bold");
                            bool hasNoBold = HasFlag(args, "--no-bold");
                            if (hasBold) cell.Bold = true;
                            if (hasNoBold) cell.Bold = false;
                            doc.XmlUpdateCell(
                                cell,
                                borderSpecs.Count > 0 || !string.IsNullOrEmpty(bg),
                                !string.IsNullOrEmpty(valign),
                                text != null,
                                !string.IsNullOrEmpty(align),
                                !string.IsNullOrEmpty(font),
                                size > 0,
                                !string.IsNullOrEmpty(color),
                                hasBold ? (bool?)true : (hasNoBold ? (bool?)false : null));
                            changed++;
                        }
                    t.SyncRowsFromCellGrid();
                    doc.SaveToFile(file);
                    string fullPath = Path.GetFullPath(file);
                    if (jsonMode)
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "{{\"ok\":true,\"command\":\"cell\",\"file\":\"{0}\",\"table\":{1},\"updatedCells\":{2}}}",
                            EscapeCliJson(fullPath), tblIdx, changed));
                    }
                    else
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "[OK] Updated {0} cell(s) in table[{1}] -> {2}", changed, tblIdx, fullPath));
                    }
                    return CliExitCodes.Ok;
                }

                if (cmd == "table-layout")
                {
                    if (args.Length < 2)
                        return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai table-layout <file> [options]");
                    string file = args[1];
                    var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
                    doc.LoadFromFile(file);
                    int tblIdx = ParseIntOpt(args, "--table", 0);
                    var tables = doc.Blocks.Where(b => b.Kind == StandaloneBlockKind.Table).ToList();
                    if (tblIdx < 0 || tblIdx >= tables.Count)
                        return Fail(jsonMode, CliErrorCodes.TableIndex, "Table index " + tblIdx + " is out of range (tables in document: " + tables.Count + ").");
                    var t = tables[tblIdx];
                    t.EnsureCellGrid();
                    if (t.CellGrid.Count == 0 || t.CellGrid[0].Count == 0)
                        return Fail(jsonMode, CliErrorCodes.CellIndex, "Table[" + tblIdx + "] has no cells.");
                    string widths = GetOpt(args, "--widths");
                    string heights = GetOpt(args, "--heights");
                    string align = GetOpt(args, "--align");
                    List<double> list;
                    string err;
                    if (widths != null)
                    {
                        if (!TryParseMmList(widths, t.CellGrid[0].Count, out list, out err))
                            return Fail(jsonMode, CliErrorCodes.InvalidOption, "--widths: " + err);
                        t.ColumnWidthsMm = list;
                    }
                    if (heights != null)
                    {
                        if (!TryParseMmList(heights, t.CellGrid.Count, out list, out err))
                            return Fail(jsonMode, CliErrorCodes.InvalidOption, "--heights: " + err);
                        t.RowHeightsMm = list;
                    }
                    if (align != null)
                    {
                        if (!ValidHorzAligns.Contains(align))
                            return Fail(jsonMode, CliErrorCodes.InvalidOption, "Invalid --align '" + align + "'. Valid values: left, center, right.");
                        t.TableHorzAlign = align.ToUpperInvariant();
                    }
                    bool hasHeaderFlag = HasFlag(args, "--no-header") || HasFlag(args, "--header");
                    if (HasFlag(args, "--no-header")) t.FirstRowIsHeader = false;
                    if (HasFlag(args, "--header")) t.FirstRowIsHeader = true;
                    doc.XmlApplyTableLayout(t, widths != null, heights != null, !string.IsNullOrEmpty(align), hasHeaderFlag);
                    doc.SaveToFile(file);
                    string fullPath = Path.GetFullPath(file);
                    if (jsonMode)
                    {
                        string wJson = t.ColumnWidthsMm != null
                            ? string.Join(",", t.ColumnWidthsMm.Select(v => v.ToString("0.##", CultureInfo.InvariantCulture)).ToArray())
                            : "";
                        string hJson = t.RowHeightsMm != null
                            ? string.Join(",", t.RowHeightsMm.Select(v => v.ToString("0.##", CultureInfo.InvariantCulture)).ToArray())
                            : "";
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "{{\"ok\":true,\"command\":\"table-layout\",\"file\":\"{0}\",\"table\":{1},\"align\":\"{2}\",\"header\":{3},\"widthsMm\":[{4}],\"heightsMm\":[{5}]}}",
                            EscapeCliJson(fullPath), tblIdx, EscapeCliJson(t.TableHorzAlign ?? "LEFT"),
                            t.FirstRowIsHeader ? "true" : "false", wJson, hJson));
                    }
                    else
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "[OK] Updated layout of table[{0}] -> {1}", tblIdx, fullPath));
                    }
                    return CliExitCodes.Ok;
                }

                if (cmd == "export")
                {
                    if (args.Length < 2)
                        return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai export <in.hwpx|.hwp|.hml> --out <out.hwpx|.hwp|.hml|.pdf|.png> [--page N] [--dpi N] [--no-overwrite]");
                    string inFile = args[1];
                    string outFile = GetOpt(args, "--out") ?? (args.Length >= 3 && !args[2].StartsWith("-") ? args[2] : null);
                    if (string.IsNullOrEmpty(outFile))
                        return Fail(jsonMode, CliErrorCodes.Usage, "Specify output file path with --out <out.hwpx|.hwp|.hml|.pdf|.png>.");
                    bool noOverwrite = HasFlag(args, "--no-overwrite");
                    string outExt = (Path.GetExtension(outFile) ?? "").ToLowerInvariant();
                    if (outExt == ".pdf" || outExt == ".png")
                        return ExportRendered(jsonMode, inFile, outFile, outExt, args, noOverwrite);
                    // .txt is not an export format: the engine would write an .hwpx archive into it.
                    if (outExt != ".hwpx" && outExt != ".hwp" && outExt != ".hml")
                        return Fail(jsonMode, CliErrorCodes.InvalidOption, "Unsupported export extension '" + outExt + "' for '" + outFile + "'. Supported formats: .hwpx, .hwp, .hml, .pdf, .png.");
                    string outFullPath = Path.GetFullPath(outFile);
                    if (noOverwrite && (File.Exists(outFullPath) || Directory.Exists(outFullPath)))
                        return Fail(jsonMode, CliErrorCodes.FileExists,
                            "The file already exists: " + outFullPath +
                            ". Ask the user before replacing it, then call again with overwrite=true, or choose a new file name.");
                    var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
                    doc.LoadFromFile(inFile);
                    doc.SaveToFile(outFile);
                    string inFullPath = Path.GetFullPath(inFile);
                    if (jsonMode)
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "{{\"ok\":true,\"command\":\"export\",\"source\":\"{0}\",\"out\":\"{1}\",\"format\":\"{2}\"}}",
                            EscapeCliJson(inFullPath), EscapeCliJson(outFullPath), EscapeCliJson(outExt.TrimStart('.'))));
                    }
                    else
                    {
                        Console.WriteLine("[OK] Exported " + inFullPath + " -> " + outFullPath);
                    }
                    return CliExitCodes.Ok;
                }

                return Fail(jsonMode, CliErrorCodes.Usage, "Unknown command '" + cmd + "'. Run 'hwp-ai help' for available commands.");
            }
            catch (CliException cex)
            {
                return Fail(jsonMode, cex.Code, cex.Message);
            }
            catch (HwpContentLossException cle)
            {
                return Fail(jsonMode, CliErrorCodes.ContentLoss, cle.Message);
            }
            catch (FileNotFoundException fnf)
            {
                return Fail(jsonMode, CliErrorCodes.FileNotFound, fnf.Message);
            }
            catch (DirectoryNotFoundException dnf)
            {
                return Fail(jsonMode, CliErrorCodes.FileNotFound, dnf.Message);
            }
            catch (NotSupportedException nse)
            {
                return Fail(jsonMode, CliErrorCodes.Unsupported, nse.Message);
            }
            catch (InvalidDataException ide)
            {
                return Fail(jsonMode, CliErrorCodes.InvalidDocument, ide.Message);
            }
            catch (UnauthorizedAccessException uae)
            {
                return Fail(jsonMode, CliErrorCodes.IoError, uae.Message);
            }
            catch (IOException ioe)
            {
                return Fail(jsonMode, CliErrorCodes.IoError, ioe.Message);
            }
            catch (System.Xml.XmlException xe)
            {
                return Fail(jsonMode, CliErrorCodes.InvalidDocument, xe.Message);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is FormatException || ex is OverflowException)
            {
                if (Environment.GetEnvironmentVariable("HWPAI_DEBUG") == "1") Console.Error.WriteLine(ex.ToString());
                return Fail(jsonMode, CliErrorCodes.InvalidOption, ex.Message);
            }
            catch (Exception ex)
            {
                // Not a usage error: an unexpected failure while reading, editing or writing the document.
                if (Environment.GetEnvironmentVariable("HWPAI_DEBUG") == "1") Console.Error.WriteLine(ex.ToString());
                return Fail(jsonMode, CliErrorCodes.IoError, "Unexpected error (" + ex.GetType().Name + "): " + ex.Message);
            }
        }

        // export to .pdf or .png: draw the pages with the built-in renderer (no desktop word processor needed)
        private static int ExportRendered(bool jsonMode, string inFile, string outFile, string outExt, string[] args, bool noOverwrite)
        {
            if (!File.Exists(inFile))
                return Fail(jsonMode, CliErrorCodes.FileNotFound, "Document file not found: " + inFile);
            int page = 0, dpi = 150;
            string pageOpt = GetOpt(args, "--page"), dpiOpt = GetOpt(args, "--dpi");
            if (pageOpt != null && (!int.TryParse(pageOpt, NumberStyles.Integer, CultureInfo.InvariantCulture, out page) || page < 1))
                return Fail(jsonMode, CliErrorCodes.InvalidOption, "--page must be a page number (1 or more).");
            if (dpiOpt != null && (!int.TryParse(dpiOpt, NumberStyles.Integer, CultureInfo.InvariantCulture, out dpi) || dpi < 36 || dpi > 600))
                return Fail(jsonMode, CliErrorCodes.InvalidOption, "--dpi must be a number from 36 to 600.");
            string inExt = (Path.GetExtension(inFile) ?? "").ToLowerInvariant();
            if (inExt != ".hwpx" && inExt != ".hwp" && inExt != ".hml")
                return Fail(jsonMode, CliErrorCodes.Unsupported, "Drawing to " + outExt + " supports .hwpx, .hwp and .hml documents.");
            var warnings = new List<string>();
            string source = inFile, temp = null;
            try
            {
                if (inExt != ".hwpx")
                {
                    temp = Path.Combine(Path.GetTempPath(), "hwp-ai-render-" + Guid.NewGuid().ToString("N") + ".hwpx");
                    var conv = new StandaloneHwpDocument { AllowContentLoss = true };
                    conv.LoadFromFile(inFile);
                    conv.SaveToFile(temp);
                    StandaloneHwpDocument.TakeSaveWarnings();   // they describe the temporary copy, not the user's file
                    warnings.Add("W_RENDER_CONVERTED: " + inExt + " is drawn from a converted copy; formatting and objects the converter does not keep are simplified or missing. Convert to .hwpx first for the closest result.");
                    source = temp;
                }
                HwpAiAssistant.Render.RenderOutput r;
                try
                {
                    r = HwpAiAssistant.Render.HwpxRenderer.Render(source, outFile, new HwpAiAssistant.Render.RenderOptions { Dpi = dpi, Page = page, NoOverwrite = noOverwrite });
                }
                catch (HwpAiAssistant.Render.RenderFileExistsException fex)
                {
                    return Fail(jsonMode, CliErrorCodes.FileExists, fex.Message);
                }
                catch (HwpAiAssistant.Render.RenderOptionException rex)
                {
                    return Fail(jsonMode, CliErrorCodes.InvalidOption, rex.Message);
                }
                warnings.AddRange(r.Warnings);
                foreach (var w in warnings) Console.Error.WriteLine("warning: " + w);
                string inFull = Path.GetFullPath(inFile);
                if (jsonMode)
                {
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "{{\"ok\":true,\"command\":\"export\",\"source\":\"{0}\",\"out\":\"{1}\",\"format\":\"{2}\",\"pages\":{3},\"writtenPages\":[{4}],\"files\":[{5}]{6}}}",
                        EscapeCliJson(inFull), EscapeCliJson(Path.GetFullPath(outFile)), outExt.TrimStart('.'), r.Pages,
                        string.Join(",", r.WrittenPages.Select(n => n.ToString(CultureInfo.InvariantCulture))),
                        string.Join(",", r.Files.Select(f => "\"" + EscapeCliJson(f) + "\"")),
                        outExt == ".png" ? ",\"dpi\":" + dpi.ToString(CultureInfo.InvariantCulture) : ""));
                }
                else
                {
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "[OK] Drew {0} of {1} page(s) from {2}", r.WrittenPages.Count, r.Pages, inFull));
                    foreach (var f in r.Files) Console.WriteLine("  -> " + f);
                }
                return CliExitCodes.Ok;
            }
            finally
            {
                if (temp != null && File.Exists(temp)) { try { File.Delete(temp); } catch (IOException) { } }
            }
        }

        private static string LayoutToJson(HwpAiAssistant.Layout.LayoutResult lr, string fullPath, bool detail, bool verify)
        {
            var sb = new StringBuilder();
            var ci = CultureInfo.InvariantCulture;
            sb.Append("{\"ok\":true,\"command\":\"layout\",\"file\":\"").Append(EscapeCliJson(fullPath)).Append("\"");
            sb.Append(",\"pages\":").Append(lr.Pages.ToString(ci));
            sb.Append(",\"mode\":\"").Append(lr.Mode).Append("\"");
            sb.Append(",\"storedParagraphs\":").Append(lr.StoredParagraphs.ToString(ci));
            sb.Append(",\"measuredParagraphs\":").Append(lr.ComputedParagraphs.ToString(ci));
            sb.Append(",\"sections\":[");
            for (int i = 0; i < lr.Sections.Count; i++)
            {
                var s = lr.Sections[i];
                if (i > 0) sb.Append(',');
                sb.Append(string.Format(ci, "{{\"index\":{0},\"firstPage\":{1},\"lastPage\":{2},\"paperWidthMm\":{3:0.0},\"paperHeightMm\":{4:0.0},\"bodyWidthMm\":{5:0.0},\"bodyHeightMm\":{6:0.0},\"columns\":{7}}}",
                    s.Index, s.FirstPage, s.LastPage, s.PaperWidthHu * 25.4 / 7200, s.PaperHeightHu * 25.4 / 7200, s.BodyWidthHu * 25.4 / 7200, s.BodyHeightHu * 25.4 / 7200, s.Columns));
            }
            sb.Append("],\"pageStarts\":[");
            int last = 0; bool firstItem = true;
            foreach (var p in lr.Paragraphs)
            {
                for (int pg = Math.Max(last + 1, p.StartPage); pg <= p.EndPage; pg++)
                {
                    if (!firstItem) sb.Append(',');
                    firstItem = false;
                    sb.Append(string.Format(ci, "{{\"page\":{0},\"section\":{1},\"paragraph\":{2},\"continued\":{3},\"preview\":\"{4}\"}}",
                        pg, p.Section, p.Index, pg > p.StartPage ? "true" : "false", EscapeCliJson(p.Preview ?? "")));
                }
                last = Math.Max(last, p.EndPage);
            }
            sb.Append("],\"tables\":[");
            for (int i = 0; i < lr.Tables.Count; i++)
            {
                var t = lr.Tables[i];
                if (i > 0) sb.Append(',');
                sb.Append(string.Format(ci, "{{\"section\":{0},\"paragraph\":{1},\"rows\":{2},\"startPage\":{3},\"endPage\":{4},\"split\":{5},\"inline\":{6},\"heightMm\":{7:0.0}}}",
                    t.Section, t.Paragraph, t.Rows, t.StartPage, t.EndPage, t.EndPage > t.StartPage ? "true" : "false", t.InlineObject ? "true" : "false", t.HeightHu * 25.4 / 7200));
            }
            sb.Append("],\"warnings\":[");
            for (int i = 0; i < lr.Warnings.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('"').Append(EscapeCliJson(lr.Warnings[i])).Append('"');
            }
            sb.Append(']');
            if (verify)
            {
                sb.Append(string.Format(ci, ",\"verify\":{{\"checked\":{0},\"matched\":{1},\"multiLineChecked\":{2},\"multiLineMatched\":{3},\"mismatches\":[",
                    lr.VerifyChecked, lr.VerifyMatched, lr.VerifyMultiLineChecked, lr.VerifyMultiLineMatched));
                for (int i = 0; i < lr.VerifySamples.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append('"').Append(EscapeCliJson(lr.VerifySamples[i])).Append('"');
                }
                sb.Append("]}");
            }
            if (detail)
            {
                sb.Append(",\"paragraphs\":[");
                for (int i = 0; i < lr.Paragraphs.Count; i++)
                {
                    var p = lr.Paragraphs[i];
                    if (i > 0) sb.Append(',');
                    sb.Append(string.Format(ci, "{{\"section\":{0},\"index\":{1},\"startPage\":{2},\"endPage\":{3},\"lines\":{4},\"source\":\"{5}\",\"preview\":\"{6}\"}}",
                        p.Section, p.Index, p.StartPage, p.EndPage, p.Lines, p.Source, EscapeCliJson(p.Preview ?? "")));
                }
                sb.Append(']');
            }
            sb.Append('}');
            return sb.ToString();
        }

        private static void ApplyCliPageSetupOptions(StandaloneHwpDocument doc, string[] args)
        {
            string paper = GetOpt(args, "--paper");
            if (!string.IsNullOrEmpty(paper))
                doc.PageSetup.ApplyPaperPreset(paper);

            string preset = GetOpt(args, "--preset");
            if (!string.IsNullOrEmpty(preset))
                doc.PageSetup.ApplyMarginPreset(preset);

            string orient = GetOpt(args, "--orientation");
            if (orient != null)
            {
                if (orient.Equals("landscape", StringComparison.OrdinalIgnoreCase))
                    doc.PageSetup.IsLandscape = true;
                else if (orient.Equals("portrait", StringComparison.OrdinalIgnoreCase))
                    doc.PageSetup.IsLandscape = false;
                else
                    throw new CliException(CliErrorCodes.InvalidOption, "Invalid --orientation '" + orient + "'. Valid values: portrait, landscape.");
            }

            double top = ParseDoubleOpt(args, "--top", -1, 0, MaxMarginMm);
            double bottom = ParseDoubleOpt(args, "--bottom", -1, 0, MaxMarginMm);
            double left = ParseDoubleOpt(args, "--left", -1, 0, MaxMarginMm);
            double right = ParseDoubleOpt(args, "--right", -1, 0, MaxMarginMm);
            double header = ParseDoubleOpt(args, "--header", -1, 0, MaxMarginMm);
            double footer = ParseDoubleOpt(args, "--footer", -1, 0, MaxMarginMm);
            double gutter = ParseDoubleOpt(args, "--gutter", -1, 0, MaxMarginMm);

            if (top >= 0) doc.PageSetup.MarginTopMm = top;
            if (bottom >= 0) doc.PageSetup.MarginBottomMm = bottom;
            if (left >= 0) doc.PageSetup.MarginLeftMm = left;
            if (right >= 0) doc.PageSetup.MarginRightMm = right;
            if (header >= 0) doc.PageSetup.MarginHeaderMm = header;
            if (footer >= 0) doc.PageSetup.MarginFooterMm = footer;
            if (gutter >= 0) doc.PageSetup.MarginGutterMm = gutter;
        }

        // Limits for number options (CLI-1): values outside them would write a document the word processor rejects.
        private const double MaxMarginMm = 500;
        private const double MaxGapMm = 100;
        private const double MaxBorderWidthMm = 10;
        private const double MaxBorderOffsetMm = 100;
        private const double MinFontPt = 1;
        private const double MaxFontPt = 4096;
        private const double MinLineSpacingPercent = 1;
        private const double MaxLineSpacingPercent = 1000;
        private const double MaxParagraphSpacePt = 1000;
        private const double MaxCellSizeMm = 1000;
        private const int MaxSplitParts = 100;

        // args[0] is the command. Reads "--flag value" and "--flag=value"; a word that is the value of
        // another option is never taken as an option name.
        private static IEnumerable<string> GetOpts(string[] args, string flag)
        {
            bool[] isValue = ValuePositions(args, 0);
            string inlinePrefix = flag + "=";
            for (int i = 1; i < args.Length; i++)
            {
                if (isValue[i] || args[i] == null) continue;
                if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < args.Length) yield return args[i + 1];
                    i++;
                }
                else if (args[i].StartsWith(inlinePrefix, StringComparison.OrdinalIgnoreCase) && ValueOptions.Contains(flag))
                {
                    yield return args[i].Substring(inlinePrefix.Length);
                }
            }
        }

        private static string GetOpt(string[] args, string flag)
        {
            return GetOpts(args, flag).FirstOrDefault();
        }

        // Parse index selector list: "*", "2", "0,3", "1-4"
        private static bool TryParseIndexList(string spec, int count, out List<int> result, out string err, out bool outOfRange)
        {
            result = new List<int>();
            err = null;
            outOfRange = false;
            if (string.IsNullOrWhiteSpace(spec) || spec.Trim() == "*")
            {
                result.AddRange(Enumerable.Range(0, count));
                return true;
            }
            foreach (string part in spec.Split(','))
            {
                string p = part.Trim();
                var m = Regex.Match(p, @"^(\d+)(?:-(\d+))?$");
                if (!m.Success)
                {
                    err = "Invalid index selector syntax: " + spec;
                    return false;
                }
                int a, b = 0;
                if (!int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out a)
                    || (m.Groups[2].Success && !int.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out b)))
                {
                    err = "Index is too large: " + p;
                    return false;
                }
                if (!m.Groups[2].Success) b = a;
                if (a > b || b >= count)
                {
                    outOfRange = true;
                    err = string.Format(CultureInfo.InvariantCulture, "Index '{0}' is out of range (0..{1}).", p, Math.Max(0, count - 1));
                    return false;
                }
                for (int i = a; i <= b; i++) if (!result.Contains(i)) result.Add(i);
            }
            return true;
        }

        // Parse comma-separated millimeter list: "25,60,25,60". Empty or 0 uses default size.
        private static bool TryParseMmList(string spec, int count, out List<double> result, out string err)
        {
            result = new List<double>();
            err = null;
            string[] parts = (spec ?? "").Split(',');
            if (parts.Length != count)
            {
                err = string.Format(CultureInfo.InvariantCulture, "Expected {0} value(s), but got {1}.", count, parts.Length);
                return false;
            }
            foreach (string part in parts)
            {
                double v = 0;
                if (part.Trim().Length > 0 && !double.TryParse(part.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                {
                    err = "Not a valid number: " + part;
                    return false;
                }
                if (!double.IsFinite(v) || v < 0 || v > MaxCellSizeMm)
                {
                    err = string.Format(CultureInfo.InvariantCulture, "Each value must be a number from 0 to {0} mm: {1}", MaxCellSizeMm, part);
                    return false;
                }
                result.Add(v);
            }
            return true;
        }

        private static string EscapeCliJson(string s)
        {
            var sb = new StringBuilder();
            foreach (char ch in s ?? "")
            {
                if (ch == '"' || ch == '\\') sb.Append('\\').Append(ch);
                else if (ch == '\n') sb.Append("\\n");
                else if (ch == '\r') sb.Append("\\r");
                else if (ch == '\t') sb.Append("\\t");
                else if (ch < 0x20) sb.AppendFormat(CultureInfo.InvariantCulture, "\\u{0:x4}", (int)ch);
                else sb.Append(ch);
            }
            return sb.ToString();
        }

        // An option that is given must be a whole number; it no longer falls back to the default (CLI-3).
        private static int ParseIntOpt(string[] args, string flag, int defVal)
        {
            string s = GetOpt(args, flag);
            if (s == null) return defVal;
            int v;
            if (!int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v))
                throw new CliException(CliErrorCodes.InvalidOption, flag + " must be a whole number: '" + s + "'.");
            return v;
        }

        // A given number option must be a finite number from min to max (CLI-1). Absent: defVal.
        private static double ParseDoubleOpt(string[] args, string flag, double defVal, double min, double max)
        {
            string s = GetOpt(args, flag);
            if (s == null) return defVal;
            double v;
            if (!double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v) || !double.IsFinite(v) || v < min || v > max)
                throw new CliException(CliErrorCodes.InvalidOption, string.Format(CultureInfo.InvariantCulture,
                    "{0} must be a number from {1} to {2}: '{3}'.", flag, min, max, s));
            return v;
        }

        // args[0] is the command. The value of an option (--text "--force") never counts as a flag.
        private static bool HasFlag(string[] args, string flag)
        {
            bool[] isValue = ValuePositions(args, 0);
            for (int i = 1; i < args.Length; i++)
                if (!isValue[i] && args[i] != null && args[i].Equals(flag, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static List<string[]> ParseCliTableRows(string spec)
        {
            var list = new List<string[]>();
            if (string.IsNullOrEmpty(spec)) return list;
            string norm = spec.Replace("\\r\\n", "\n").Replace("\\n", "\n").Replace("\r\n", "\n");
            foreach (string raw in norm.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (string.IsNullOrEmpty(line)) continue;
                if (line.StartsWith("|")) line = line.Substring(1);
                if (line.EndsWith("|")) line = line.Substring(0, line.Length - 1);
                string[] cells = line.Split('|').Select(c => c.Trim()).ToArray();
                if (cells.Length > 0 && cells.All(c => Regex.IsMatch(c, @"^:?-{2,}:?$"))) continue;
                list.Add(cells);
            }
            return list;
        }

        private static readonly string[] CliUsageLines =
        {
            "  hwp-ai create <file> [--text \"...\"] [--table \"...\"] [--template official|report|minutes|paper2col] [--json]   # Create a new document (.hwpx/.hwp/.hml)",
            "  hwp-ai template <file> --type <official|report|minutes|paper2col> [--json]   # Create a document from a built-in template",
            "  hwp-ai page-setup <file> [--paper A4|B5|A3|Letter|...] [--orientation portrait|landscape] [--preset default|narrow|wide|official|report] [--top 20] [--bottom 15] [--left 30] [--right 30] [--header 15] [--footer 15] [--gutter 0] [--json]   # Configure paper size, orientation, and margins (mm)",
            "  hwp-ai columns <file> --count <1..4> [--gap 8.0] [--line] [--json]   # Configure multi-column layout (1..4 columns), gap (mm), and divider line",
            "  hwp-ai header-footer <file> [--header \"...\"] [--footer \"...\"] [--page-number bottom-center|bottom-right|top-right|none] [--num-format DIGIT|CIRCLED_DIGIT|ROMAN_CAPITAL|HANGUL_SYLLABLE] [--header-align left|center|right] [--footer-align left|center|right] [--header-line \"SOLID:0.4:#1F3864\"|none] [--hide-first|--show-first] [--json]   # Configure header, footer, and page numbering",
            "  hwp-ai page-border <file> [--type none|SOLID|DOUBLE_SLIM|THICK_SLIM|SLIM_THICK|SLIM_THICK_SLIM|DASH|DOT] [--width 0.5] [--color \"#1F3864\"] [--offset 10] [--from paper|body] [--header-inside|--no-header-inside] [--footer-inside|--no-footer-inside] [--bg \"#FFFFFF\"] [--json]   # Configure page border and background color",
            "  hwp-ai format <file> [--index \"0,2-4\"] [--match \"text\"] [--style \"Normal|Body|Outline 1\"] [--font \"Hamchorom Batang\"] [--size 10] [--bold] [--italic] [--underline] [--color \"#000000\"] [--align justify|left|center|right] [--line-spacing 160] [--space-before 0] [--space-after 0] [--page-break-before|--no-page-break-before] [--json]   # Format paragraphs and characters",
            "  hwp-ai set-table <file> --rows \"col1|col2\\nval1|val2\" [--new] [--json]   # Populate an existing table or append a new table (--new)",
            "  hwp-ai merge-cells <file> [--table 0] --r1 <int> --c1 <int> --r2 <int> --c2 <int> [--json]   # Merge table cells (0-based row and column indices)",
            "  hwp-ai split-cell <file> [--table 0] --row <int> --col <int> [--rows 2] [--cols 1] [--json]   # Unmerge a merged cell or split a cell into rows/columns",
            "  hwp-ai style-table <file> [--preset default|official|blue|gray|academic] [--sum] [--avg] [--json]   # Apply table style preset and optional sum/average formula row",
            "  hwp-ai table-layout <file> [--table 0] [--widths \"25,60,25,60\"] [--heights \"8,,30\"] [--align left|center|right] [--header|--no-header] [--json]   # Set table column widths and row heights (mm), alignment, and header row flag",
            "  hwp-ai cell <file> [--table 0] [--row \"*|0|1-3\"] [--col \"*|0,2\"] [--text \"...\"] [--bg \"#EEF3F8\"] [--bold|--no-bold] [--align left|center|right] [--valign top|center|bottom] [--size 10] [--color \"#000000\"] [--font \"...\"] [--border \"TYPE:width:#RRGGBB\"|none] [--outline \"...\"] [--border-left|--border-right|--border-top|--border-bottom \"...\"] [--json]   # Format selected table cells",
            "  hwp-ai field <file> (--match \"@placeholder\" [--all] [--paragraph N] | --table T --row R --col C [--match \"@placeholder\"] | --paragraph N) [--name \"fieldName\"] --direction \"prompt in the document language\" [--help-text \"help\"] [--value \"initial\"] [--json]   # Create HWP click-here (CLICK_HERE) fields",
            "  hwp-ai fields <file> [--json]                              # List click-here fields and values in the document",
            "  hwp-ai fill <file> --set \"name=value\" [--set ...] [--from values.txt] [--encoding utf-8|cp949] [--out filled.hwpx] [--allow-missing] [--json]   # Fill click-here fields with values",
            "  hwp-ai footnote <file> --text \"note text\" [--type FOOTNOTE|ENDNOTE] [--json]   # Append a footnote or endnote",
            "  hwp-ai insert-text <file> --text \"...\" [--after \"anchor\"] [--json]   # Insert paragraph(s) after matching anchor text or at the end",
            "  hwp-ai replace <file> --old \"search\" --new \"replacement\" [--nth N] [--json]   # Find and replace text across paragraphs and tables (--nth: only the Nth occurrence, .hwpx)",
            "  hwp-ai read <file> [--format context|markdown|json] [--json]   # Read document structure, tables, paragraphs, and footnotes",
            "  hwp-ai stats <file> [--json]                               # Compute character, word, line, paragraph, table, page, and wongoji counts",
            "  hwp-ai layout <file.hwpx|.hwp> [--detail] [--verify] [--json] # Page count, where each page starts, and which tables split across pages (no word processor needed)",
            "  hwp-ai export <in.hwpx|.hwp|.hml> --out <out.hwpx|.hwp|.hml|.pdf|.png> [--page N] [--dpi 150] [--no-overwrite] [--json]   # Convert format, or draw pages to PDF or PNG (one PNG per page: name-1.png, ...)",
            "  hwp-ai mcp [--root <dir>]                                   # Run an MCP server on stdio for MCP clients (HWPAI_ROOT limits file paths to one folder)",
            "  hwp-ai setup [--yes] [--root <dir> | --no-root] [--no-path] [--no-apps]   # Install for people: copy to a user folder, add to PATH, register the MCP server with AI apps (also runs on double-click)",
            "  hwp-ai sign-stamp <file> --name \"...\"                   # (Unsupported in CLI, E_UNSUPPORTED, exit code 2)",
            "  hwp-ai sign-image <file> --image <sign.png|.jpg> --match \"text\" [--nth 1] [--width 18] [--front] [--json]   # Place a signature picture over the Nth occurrence of a text (.hwpx), behind the text unless --front",
            "  hwp-ai sign-request <file> --recipient \"...\"               # (Unsupported in CLI, E_UNSUPPORTED, exit code 2)",
            "  hwp-ai ask <file> --agent <claude|codex|gemini> --prompt \"...\"   # (Unsupported in CLI, E_UNSUPPORTED, exit code 2)"
        };

        private static bool IsCliHelpFlag(string a)
        {
            return a == "--help" || a == "-h" || a == "/?";
        }

        private static void PrintCliHelp(string cmd, bool jsonMode)
        {
            string[] lines = CliUsageLines;
            if (!string.IsNullOrEmpty(cmd))
            {
                string name = cmd == "sign" ? "sign-stamp" : cmd == "request-sign" ? "sign-request" : cmd;
                string[] matched = CliUsageLines.Where(l => l.Contains(" " + name + " ")).ToArray();
                if (matched.Length > 0) lines = matched;
            }
            if (jsonMode)
            {
                string usageJson = string.Join(",", lines.Select(l => "\"" + EscapeCliJson(l.Trim()) + "\"").ToArray());
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "{{\"ok\":true,\"command\":\"help\",\"topic\":{0},\"usage\":[{1}]}}",
                    string.IsNullOrEmpty(cmd) ? "null" : ("\"" + EscapeCliJson(cmd) + "\""),
                    usageJson));
                return;
            }
            Console.WriteLine("hwp-ai (KS X 6101 .hwpx / .hwp / .hml command-line document tool for LLM agents)");
            Console.WriteLine();
            Console.WriteLine("Usage:");
            foreach (string line in lines) Console.WriteLine(line);
            Console.WriteLine();
            Console.WriteLine("Notes:");
            Console.WriteLine("  - The 'cli' prefix is optional (e.g., 'hwp-ai create a.hwpx' and 'hwp-ai cli create a.hwpx' are identical).");
            Console.WriteLine("  - <file> must immediately follow the command name.");
            Console.WriteLine("  - Pass --json to any command for a single structured JSON response on stdout.");
            Console.WriteLine("  - A save that would drop content the engine does not model (text boxes, shapes, pictures, unknown elements) fails with E_CONTENT_LOSS; pass --force to save anyway.");
            Console.WriteLine("  - Exit codes: 0=ok, 1=usage/invalid option, 2=unsupported, 3=file/document I/O error, 4=target/constraint error.");
            Console.WriteLine();
            // Hancom's HWP format specification terms require this sentence in the help (see NOTICE).
            // Only the text help for people prints it; --json and MCP output for agents leave it out.
            Console.WriteLine(HancomNotice.Text);
        }
    }
}
