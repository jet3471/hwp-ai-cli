using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace HwpAiAssistant
{
    public static partial class HwpStandaloneProgram
    {
        private static int RunCreate(string[] args, bool jsonMode, bool forceMode)
        {
            if (args.Length < 2)
                return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai create <file> [options]");
            string file = args[1];
            string text = GetOpt(args, "--text");
            string rowsSpec = GetOpt(args, "--table");
            string tpl = GetOpt(args, "--template");
            bool noOverwrite = HasFlag(args, "--no-overwrite");
            if (!string.IsNullOrEmpty(tpl) && !SupportedTemplates.Contains(tpl))
                return Fail(jsonMode, CliErrorCodes.InvalidOption, "Unknown template '" + tpl + "'. Supported templates: official, report, minutes, paper2col.");
            string fullPath = Path.GetFullPath(file);
            if (noOverwrite && HwpFileExistsException.PathEntryExists(fullPath))
                return Fail(jsonMode, CliErrorCodes.FileExists, HwpFileExistsException.FormatDefaultMessage(fullPath));

            var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
            if (!string.IsNullOrEmpty(tpl))
            {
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
            doc.SaveToFile(file, allowOverwrite: !noOverwrite);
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

        private static int RunTemplate(string[] args, bool jsonMode, bool forceMode)
        {
            if (args.Length < 2)
                return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai template <file> --type <official|report|minutes|paper2col> [--no-overwrite]");
            string file = args[1];
            string tpl = GetOpt(args, "--type") ?? "official";
            bool noOverwrite = HasFlag(args, "--no-overwrite");
            if (!SupportedTemplates.Contains(tpl))
                return Fail(jsonMode, CliErrorCodes.InvalidOption, "Unknown template type '" + tpl + "'. Supported types: official, report, minutes, paper2col.");
            string fullPath = Path.GetFullPath(file);
            if (noOverwrite && HwpFileExistsException.PathEntryExists(fullPath))
                return Fail(jsonMode, CliErrorCodes.FileExists, HwpFileExistsException.FormatDefaultMessage(fullPath));
            var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
            doc.ApplyDocumentTemplate(tpl);
            doc.SaveToFile(file, allowOverwrite: !noOverwrite);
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

        private static int RunFootnote(string[] args, bool jsonMode, bool forceMode)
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

        private static int RunStats(string[] args, bool jsonMode, bool forceMode)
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

        private static int RunRead(string[] args, bool jsonMode, bool forceMode)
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

        private static int RunInsertText(string[] args, bool jsonMode, bool forceMode)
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

        private static int RunReplace(string[] args, bool jsonMode, bool forceMode)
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

        private static int RunSignImage(string[] args, bool jsonMode, bool forceMode)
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
    }
}
