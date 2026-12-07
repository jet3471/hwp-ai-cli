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
        private static int RunPageSetup(string[] args, bool jsonMode, bool forceMode)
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

        private static int RunColumns(string[] args, bool jsonMode, bool forceMode)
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

        private static int RunHeaderFooter(string[] args, bool jsonMode, bool forceMode)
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

        private static int RunPageBorder(string[] args, bool jsonMode, bool forceMode)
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

        private static int RunFormat(string[] args, bool jsonMode, bool forceMode)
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

        private static int RunLayout(string[] args, bool jsonMode, bool forceMode)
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
    }
}
