using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml.Linq;
using OpenMcdf;

namespace HwpAiAssistant
{
    public partial class StandaloneHwpDocument
    {
        internal static void CommitTempFileAtomically(string tempPath, string targetPath)
        {
            AtomicFileCommit.Commit(tempPath, targetPath);
        }

        private void SaveHwpx(string path)
        {
            string headerXml;
            SortedDictionary<int, string> losslessSections;
            bool useLossless = TryGetLosslessHwpxStrings(out headerXml, out losslessSections);
            string sectionXml = useLossless ? null : BuildHwpxSection0AndHeaderXml(out headerXml);
            string prvText = BuildPreviewText();

            string tempPath = path + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                var writtenEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                Action<ZipArchive, string, byte[], CompressionLevel> writeTracked = (zip, name, data, lvl) =>
                {
                    WriteZipEntry(zip, name, data, lvl);
                    writtenEntries.Add(name);
                };

                using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    writeTracked(zip, "mimetype", Encoding.ASCII.GetBytes("application/hwp+zip"), CompressionLevel.NoCompression);
                    writeTracked(zip, "version.xml", GetPreservedOrUtf8("version.xml", DefaultHwpxVersionXml), CompressionLevel.Fastest);
                    writeTracked(zip, "settings.xml", GetPreservedOrUtf8("settings.xml", DefaultHwpxSettingsXml), CompressionLevel.Fastest);
                    writeTracked(zip, "META-INF/container.xml", GetPreservedOrUtf8("META-INF/container.xml", DefaultHwpxContainerXml), CompressionLevel.Fastest);
                    writeTracked(zip, "META-INF/manifest.xml", GetPreservedOrUtf8("META-INF/manifest.xml", DefaultHwpxManifestXml), CompressionLevel.Fastest);
                    writeTracked(zip, "META-INF/container.rdf", GetPreservedOrUtf8("META-INF/container.rdf", DefaultHwpxContainerRdf), CompressionLevel.Fastest);
                    writeTracked(zip, "Contents/content.hpf", GetPreservedOrUtf8("Contents/content.hpf", BuildHwpxContentHpf()), CompressionLevel.Fastest);
                    writeTracked(zip, "Contents/header.xml", new UTF8Encoding(false).GetBytes(headerXml), CompressionLevel.Fastest);
                    if (useLossless)
                    {
                        foreach (var secKv in losslessSections)
                        {
                            writeTracked(zip, "Contents/section" + secKv.Key.ToString(CultureInfo.InvariantCulture) + ".xml", new UTF8Encoding(false).GetBytes(secKv.Value), CompressionLevel.Fastest);
                        }
                    }
                    else
                    {
                        writeTracked(zip, "Contents/section0.xml", new UTF8Encoding(false).GetBytes(sectionXml), CompressionLevel.Fastest);
                    }
                    writeTracked(zip, "Preview/PrvText.txt", new UTF8Encoding(false).GetBytes(prvText), CompressionLevel.Fastest);

                    // Preserve all additional package entries (e.g. BinData/* images, scripts, custom resources) from original HWPX
                    foreach (var kv in _preservedHwpxEntries)
                    {
                        if (writtenEntries.Contains(kv.Key) || kv.Value == null) continue;
                        // Skip additional sectionN.xml because all sections were merged into section0.xml on load
                        if (Regex.IsMatch(kv.Key, @"^Contents/section\d+\.xml$", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout)) continue;
                        writeTracked(zip, kv.Key, kv.Value, CompressionLevel.Fastest);
                    }
                }
                CommitTempFileAtomically(tempPath, path);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }

        private byte[] GetPreservedOrUtf8(string entryName, string fallbackXml)
        {
            byte[] existing;
            if (_preservedHwpxEntries.TryGetValue(entryName, out existing) && existing != null && existing.Length > 0)
                return existing;
            return new UTF8Encoding(false).GetBytes(fallbackXml);
        }

        private static void WriteZipEntry(ZipArchive zip, string entryName, byte[] data, CompressionLevel level)
        {
            var entry = zip.CreateEntry(entryName, level);
            using (var s = entry.Open())
            {
                s.Write(data, 0, data.Length);
            }
        }

        private string BuildPreviewText()
        {
            var sb = new StringBuilder();
            foreach (var b in Blocks)
            {
                if (b.Kind == StandaloneBlockKind.Paragraph)
                {
                    sb.AppendLine(b.Text ?? "");
                }
                else if (b.Kind == StandaloneBlockKind.Table && b.Rows != null)
                {
                    b.SyncRowsFromCellGrid();
                    foreach (var r in b.Rows)
                    {
                        foreach (var c in r)
                            sb.Append("<").Append(c ?? "").Append(">");
                        sb.AppendLine();
                    }
                    sb.AppendLine();
                }
            }
            return sb.ToString();
        }

        private int _hwpxFieldSeq;
        private readonly HashSet<int> _usedFieldIds = new HashSet<int>();
        private readonly HashSet<int> _usedFieldUids = new HashSet<int>();
        private int _pageBorderFillId = 1; // Set by SaveHwpx and used by BuildDynamicSecPrXml

        private void NextFieldIds(out int id, out int fid)
        {
            int seq = _hwpxFieldSeq;
            do
            {
                id = 100001 + seq;
                fid = 200001 + seq;
                seq++;
            } while (_usedFieldIds.Contains(id) || _usedFieldUids.Contains(fid));
            _hwpxFieldSeq = seq;
            _usedFieldIds.Add(id);
            _usedFieldUids.Add(fid);
        }

        // Emit text[from, from+len) as <hp:t> and CLICK_HERE controls. Field Start offsets are relative to text.
        private void AppendHwpxTextWithFields(StringBuilder sb, string text, List<StandaloneField> fields, int from, int len)
        {
            text = text ?? "";
            int end = Math.Min(text.Length, from + len);
            var inRange = StandaloneField.Normalize(fields, text.Length)
                .Where(f => f.Start >= from && f.Start + f.Length <= end)
                .ToList();
            int pos = from;
            foreach (var f in inRange)
            {
                if (f.Start > pos)
                    sb.Append("<hp:t>").Append(XmlEscape(text.Substring(pos, f.Start - pos))).Append("</hp:t>");
                string value = text.Substring(f.Start, f.Length);
                int id, fid;
                NextFieldIds(out id, out fid);
                string dir = f.Direction ?? "";
                string help = f.Help ?? "";
                string rest = "Direction:wstring:" + dir.Length + ":" + dir + " HelpState:wstring:" + help.Length + ":" + help + " ";
                string command = "Clickhere:set:" + rest.Length + ":" + rest + " ";
                sb.AppendFormat("<hp:ctrl><hp:fieldBegin id=\"{0}\" type=\"CLICK_HERE\" name=\"{1}\" editable=\"1\" dirty=\"{2}\" zorder=\"-1\" fieldid=\"{3}\" metaTag=\"\">",
                    id, XmlEscape(f.Name ?? ""), value.Length > 0 ? 1 : 0, fid);
                sb.Append("<hp:parameters cnt=\"4\" name=\"\"><hp:integerParam name=\"Prop\">9</hp:integerParam>");
                sb.Append("<hp:stringParam name=\"Command\" xml:space=\"preserve\">").Append(XmlEscape(command)).Append("</hp:stringParam>");
                sb.Append("<hp:stringParam name=\"Direction\">").Append(XmlEscape(dir)).Append("</hp:stringParam>");
                sb.Append("<hp:stringParam name=\"HelpState\">").Append(XmlEscape(help)).Append("</hp:stringParam>");
                sb.Append("</hp:parameters></hp:fieldBegin></hp:ctrl>");
                if (value.Length > 0)
                    sb.Append("<hp:t>").Append(XmlEscape(value)).Append("</hp:t>");
                sb.AppendFormat("<hp:ctrl><hp:fieldEnd beginIDRef=\"{0}\" fieldid=\"{1}\"/></hp:ctrl>", id, fid);
                pos = f.Start + f.Length;
            }
            if (end > pos || inRange.Count == 0)
                sb.Append("<hp:t>").Append(XmlEscape(text.Substring(pos, Math.Max(0, end - pos)))).Append("</hp:t>");
        }

        private string BuildHwpxSection0AndHeaderXml(out string outHeaderXml)
        {
            // Dynamic builders for header.xml so every paragraph and table cell's exact font, size, bold, color, alignment, and background fill conforms to KS X 6101 (OWPML).
            var charPrList = new List<string>();
            var charPrKeyToId = new Dictionary<string, int>(StringComparer.Ordinal);

            var paraPrList = new List<string>();
            var paraPrKeyToId = new Dictionary<string, int>(StringComparer.Ordinal);

            var borderFillList = new List<string>
            {
                "<hh:borderFill id=\"1\" threeD=\"0\" shadow=\"0\" centerLine=\"NONE\" breakCellSeparateLine=\"0\"><hh:slash type=\"NONE\" Crooked=\"0\" isCounter=\"0\"/><hh:backSlash type=\"NONE\" Crooked=\"0\" isCounter=\"0\"/><hh:leftBorder type=\"NONE\" width=\"0.1 mm\" color=\"#000000\"/><hh:rightBorder type=\"NONE\" width=\"0.1 mm\" color=\"#000000\"/><hh:topBorder type=\"NONE\" width=\"0.1 mm\" color=\"#000000\"/><hh:bottomBorder type=\"NONE\" width=\"0.1 mm\" color=\"#000000\"/><hh:diagonal type=\"SOLID\" width=\"0.1 mm\" color=\"#000000\"/></hh:borderFill>",
                "<hh:borderFill id=\"2\" threeD=\"0\" shadow=\"0\" centerLine=\"NONE\" breakCellSeparateLine=\"0\"><hh:slash type=\"NONE\" Crooked=\"0\" isCounter=\"0\"/><hh:backSlash type=\"NONE\" Crooked=\"0\" isCounter=\"0\"/><hh:leftBorder type=\"NONE\" width=\"0.1 mm\" color=\"#000000\"/><hh:rightBorder type=\"NONE\" width=\"0.1 mm\" color=\"#000000\"/><hh:topBorder type=\"NONE\" width=\"0.1 mm\" color=\"#000000\"/><hh:bottomBorder type=\"NONE\" width=\"0.1 mm\" color=\"#000000\"/><hh:diagonal type=\"SOLID\" width=\"0.1 mm\" color=\"#000000\"/><hc:fillBrush><hc:winBrush faceColor=\"none\" hatchColor=\"#999999\" alpha=\"0\"/></hc:fillBrush></hh:borderFill>",
                "<hh:borderFill id=\"3\" threeD=\"0\" shadow=\"0\" centerLine=\"NONE\" breakCellSeparateLine=\"0\"><hh:slash type=\"NONE\" Crooked=\"0\" isCounter=\"0\"/><hh:backSlash type=\"NONE\" Crooked=\"0\" isCounter=\"0\"/><hh:leftBorder type=\"SOLID\" width=\"0.12 mm\" color=\"#000000\"/><hh:rightBorder type=\"SOLID\" width=\"0.12 mm\" color=\"#000000\"/><hh:topBorder type=\"SOLID\" width=\"0.12 mm\" color=\"#000000\"/><hh:bottomBorder type=\"SOLID\" width=\"0.12 mm\" color=\"#000000\"/><hh:diagonal type=\"SOLID\" width=\"0.1 mm\" color=\"#000000\"/></hh:borderFill>"
            };
            var borderFillKeyToId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            // Font list: 0 Hamchorom Dotum, 1 Hamchorom Batang, followed by additional fonts in order of use.
            var fontFaceList = new List<string> { "함초롬돋움", "함초롬바탕" };

            Func<string, double, bool, bool, bool, bool, string, string, int, int, int> getCharPrId =
                (fontName, sizePt, bold, italic, under, strike, textColor, shadeColor, ratio, spacing) =>
                {
                    string fn = (fontName ?? "").Trim();
                    int fontId = fontFaceList.IndexOf(fn);
                    if (fontId < 0 && fn == "") fontId = 1;
                    if (fontId < 0) { fontFaceList.Add(fn); fontId = fontFaceList.Count - 1; }
                    int heightHu = Math.Max(500, HwpUnits.PtToHwpUnit(sizePt <= 0 ? 10.0 : sizePt));
                    string tc = string.IsNullOrEmpty(textColor) ? "#000000" : textColor;
                    string sc = string.IsNullOrEmpty(shadeColor) ? "none" : shadeColor;
                    int rat = ratio <= 0 ? 100 : ratio;
                    string key = string.Format("{0}|{1}|{2}|{3}|{4}|{5}|{6}|{7}|{8}|{9}", fontId, heightHu, bold, italic, under, strike, tc, sc, rat, spacing);
                    int existingId;
                    if (charPrKeyToId.TryGetValue(key, out existingId))
                        return existingId;

                    int newId = charPrList.Count;
                    var csb = new StringBuilder();
                    csb.AppendFormat("<hh:charPr id=\"{0}\" height=\"{1}\" textColor=\"{2}\" shadeColor=\"{3}\" useFontSpace=\"0\" useKerning=\"0\" symMark=\"NONE\" borderFillIDRef=\"2\">",
                        newId, heightHu, XmlEscape(tc), XmlEscape(sc));
                    csb.AppendFormat("<hh:fontRef hangul=\"{0}\" latin=\"{0}\" hanja=\"{0}\" japanese=\"{0}\" other=\"{0}\" symbol=\"{0}\" user=\"{0}\"/>", fontId);
                    csb.AppendFormat("<hh:ratio hangul=\"{0}\" latin=\"{0}\" hanja=\"{0}\" japanese=\"{0}\" other=\"{0}\" symbol=\"{0}\" user=\"{0}\"/>", rat);
                    csb.AppendFormat("<hh:spacing hangul=\"{0}\" latin=\"{0}\" hanja=\"{0}\" japanese=\"{0}\" other=\"{0}\" symbol=\"{0}\" user=\"{0}\"/>", spacing);
                    csb.Append("<hh:relSz hangul=\"100\" latin=\"100\" hanja=\"100\" japanese=\"100\" other=\"100\" symbol=\"100\" user=\"100\"/>");
                    csb.Append("<hh:offset hangul=\"0\" latin=\"0\" hanja=\"0\" japanese=\"0\" other=\"0\" symbol=\"0\" user=\"0\"/>");
                    if (bold) csb.Append("<hh:bold/>");
                    if (italic) csb.Append("<hh:italic/>");
                    csb.AppendFormat("<hh:underline type=\"{0}\" shape=\"SOLID\" color=\"{1}\"/>", under ? "BOTTOM" : "NONE", XmlEscape(tc));
                    csb.AppendFormat("<hh:strikeout shape=\"{0}\" color=\"{1}\"/>", strike ? "CONTINUOUS" : "NONE", XmlEscape(tc));
                    csb.Append("<hh:outline type=\"NONE\"/><hh:shadow type=\"NONE\" color=\"#C0C0C0\" offsetX=\"10\" offsetY=\"10\"/></hh:charPr>");
                    charPrList.Add(csb.ToString());
                    charPrKeyToId[key] = newId;
                    return newId;
                };

            Func<string, double, double, double, double, double, bool, int, int, int> getParaPrIdBordered = null;
            Func<string, double, double, double, double, double, bool, int> getParaPrId =
                (align, lineSp, leftPt, rightPt, prevPt, nextPt, pageBreakBefore) =>
                    getParaPrIdBordered(align, lineSp, leftPt, rightPt, prevPt, nextPt, pageBreakBefore, 2, 0);
            getParaPrIdBordered =
                (align, lineSp, leftPt, rightPt, prevPt, nextPt, pageBreakBefore, paraBorderFillId, borderOffsetBottomHu) =>
                {
                    string hAlign = (align ?? "JUSTIFY").ToUpperInvariant();
                    if (hAlign != "LEFT" && hAlign != "CENTER" && hAlign != "RIGHT" && hAlign != "DISTRIBUTE" && hAlign != "DIVIDE")
                        hAlign = "JUSTIFY";
                    int ls = (int)Math.Round(lineSp <= 0 ? 160.0 : lineSp);
                    int leftHu = HwpUnits.PtToHwpUnit(leftPt);
                    int rightHu = HwpUnits.PtToHwpUnit(rightPt);
                    int prevHu = HwpUnits.PtToHwpUnit(prevPt);
                    int nextHu = HwpUnits.PtToHwpUnit(nextPt);
                    string key = string.Format("{0}|{1}|{2}|{3}|{4}|{5}|{6}|{7}|{8}", hAlign, ls, leftHu, rightHu, prevHu, nextHu, pageBreakBefore ? 1 : 0, paraBorderFillId, borderOffsetBottomHu);
                    int existingId;
                    if (paraPrKeyToId.TryGetValue(key, out existingId))
                        return existingId;

                    int newId = paraPrList.Count;
                    var psb = new StringBuilder();
                    psb.AppendFormat("<hh:paraPr id=\"{0}\" tabPrIDRef=\"0\" condense=\"0\" fontLineHeight=\"0\" snapToGrid=\"1\" suppressLineNumbers=\"0\" checked=\"0\" textDir=\"LTR\">", newId);
                    psb.AppendFormat("<hh:align horizontal=\"{0}\" vertical=\"BASELINE\"/>", hAlign);
                    psb.Append("<hh:heading type=\"NONE\" idRef=\"0\" level=\"0\"/>");
                    psb.AppendFormat("<hh:breakSetting breakLatinWord=\"KEEP_WORD\" breakNonLatinWord=\"KEEP_WORD\" widowOrphan=\"0\" keepWithNext=\"0\" keepLines=\"0\" pageBreakBefore=\"{0}\" lineWrap=\"BREAK\"/>", pageBreakBefore ? 1 : 0);
                    psb.Append("<hh:autoSpacing eAsianEng=\"0\" eAsianNum=\"0\"/>");
                    psb.AppendFormat("<hh:margin><hc:intent value=\"0\" unit=\"HWPUNIT\"/><hc:left value=\"{0}\" unit=\"HWPUNIT\"/><hc:right value=\"{1}\" unit=\"HWPUNIT\"/><hc:prev value=\"{2}\" unit=\"HWPUNIT\"/><hc:next value=\"{3}\" unit=\"HWPUNIT\"/></hh:margin>",
                        leftHu, rightHu, prevHu, nextHu);
                    psb.AppendFormat("<hh:lineSpacing type=\"PERCENT\" value=\"{0}\" unit=\"HWPUNIT\"/>", ls);
                    psb.AppendFormat("<hh:border borderFillIDRef=\"{0}\" offsetLeft=\"0\" offsetRight=\"0\" offsetTop=\"0\" offsetBottom=\"{1}\" connect=\"0\" ignoreMargin=\"0\"/></hh:paraPr>", paraBorderFillId, borderOffsetBottomHu);
                    paraPrList.Add(psb.ToString());
                    paraPrKeyToId[key] = newId;
                    return newId;
                };

            // Side order: left, right, top, bottom
            Func<string, string[], double[], string[], int> getSidesBorderFillId =
                (bgColor, types, widths, colors) =>
                {
                    string bg = string.IsNullOrEmpty(bgColor) ? "#FFFFFF" : bgColor.Trim();
                    var bt = new string[4];
                    var bw = new string[4];
                    var bc = new string[4];
                    bool isDefault = bg.Equals("#FFFFFF", StringComparison.OrdinalIgnoreCase) || bg.Equals("none", StringComparison.OrdinalIgnoreCase);
                    for (int s = 0; s < 4; s++)
                    {
                        bt[s] = HwpBorderSpec.NormalizeType(types[s]) ?? "SOLID";
                        bw[s] = HwpBorderSpec.WidthAttr(widths[s] > 0 ? widths[s] : 0.12);
                        bc[s] = string.IsNullOrEmpty(colors[s]) ? "#000000" : colors[s].Trim().ToUpperInvariant();
                        if (bt[s] != "SOLID" || bw[s] != "0.12 mm" || bc[s] != "#000000") isDefault = false;
                    }
                    if (isDefault)
                        return 3;

                    string key = string.Format("{0}|{1}|{2}|{3}", bg, string.Join(",", bt), string.Join(",", bw), string.Join(",", bc));
                    int existingId;
                    if (borderFillKeyToId.TryGetValue(key, out existingId))
                        return existingId;

                    int newId = borderFillList.Count + 1;
                    var bfsb = new StringBuilder();
                    bfsb.AppendFormat("<hh:borderFill id=\"{0}\" threeD=\"0\" shadow=\"0\" centerLine=\"NONE\" breakCellSeparateLine=\"0\">", newId);
                    bfsb.Append("<hh:slash type=\"NONE\" Crooked=\"0\" isCounter=\"0\"/><hh:backSlash type=\"NONE\" Crooked=\"0\" isCounter=\"0\"/>");
                    string[] tags = { "leftBorder", "rightBorder", "topBorder", "bottomBorder" };
                    for (int s = 0; s < 4; s++)
                        bfsb.AppendFormat("<hh:{0} type=\"{1}\" width=\"{2}\" color=\"{3}\"/>", tags[s], bt[s], bw[s], XmlEscape(bc[s]));
                    bfsb.Append("<hh:diagonal type=\"SOLID\" width=\"0.1 mm\" color=\"#000000\"/>");
                    if (!bg.Equals("#FFFFFF", StringComparison.OrdinalIgnoreCase) && !bg.Equals("none", StringComparison.OrdinalIgnoreCase))
                    {
                        bfsb.AppendFormat("<hc:fillBrush><hc:winBrush faceColor=\"{0}\" hatchColor=\"#999999\" alpha=\"0\"/></hc:fillBrush>", XmlEscape(bg));
                    }
                    bfsb.Append("</hh:borderFill>");
                    borderFillList.Add(bfsb.ToString());
                    borderFillKeyToId[key] = newId;
                    return newId;
                };

            // Seed base charPr (0..5) and paraPr (0..1) so built-in styles always have valid IDs
            getCharPrId("함초롬바탕", 10.0, false, false, false, false, "#000000", "none", 100, 0); // 0: Normal
            getCharPrId("함초롬돋움", 10.0, false, false, false, false, "#000000", "none", 100, 0); // 1: Page Number
            getCharPrId("함초롬돋움", 9.0, false, false, false, false, "#333333", "none", 100, 0);  // 2: Header/Footer
            getCharPrId("함초롬바탕", 9.0, false, false, false, false, "#000000", "none", 100, 0);  // 3: Footnote/Endnote
            getCharPrId("함초롬돋움", 9.0, false, false, false, false, "#000000", "none", 100, -5); // 4: Memo
            getCharPrId("함초롬돋움", 14.0, true, false, false, false, "#1F4E79", "none", 100, 0);  // 5: Outline heading

            getParaPrId("JUSTIFY", 160.0, 0, 0, 0, 0, false); // 0: Default justify
            getParaPrId("CENTER", 160.0, 0, 0, 0, 0, false);  // 1: Center align

            int hdrParaPrId = getParaPrId(PageSetup.HeaderAlign ?? "RIGHT", 150.0, 0, 0, 0, 0, false);
            string hlType, hlColor, hlErr;
            double hlWidth;
            if (!string.IsNullOrEmpty(PageSetup.HeaderLine) && HwpBorderSpec.TryParse(PageSetup.HeaderLine, out hlType, out hlWidth, out hlColor, out hlErr) && hlType != "NONE")
            {
                int hlBf = getSidesBorderFillId("none", new[] { "NONE", "NONE", "NONE", hlType }, new[] { 0.1, 0.1, 0.1, hlWidth }, new[] { "#000000", "#000000", "#000000", hlColor });
                hdrParaPrId = getParaPrIdBordered(PageSetup.HeaderAlign ?? "RIGHT", 150.0, 0, 0, 0, 0, false, hlBf, 283);
            }
            _pageBorderFillId = 1;
            string pbType = HwpBorderSpec.NormalizeType(PageSetup.PageBorderType) ?? "NONE";
            string pageBg = string.IsNullOrEmpty(PageSetup.PageBackgroundColor) ? "#FFFFFF" : PageSetup.PageBackgroundColor;
            if (pbType != "NONE" || !pageBg.Equals("#FFFFFF", StringComparison.OrdinalIgnoreCase))
            {
                // Legacy GUI value BOLD is saved as a thick solid line.
                double pbWidth = PageSetup.PageBorderType == "BOLD" ? Math.Max(0.4, PageSetup.PageBorderWidthMm) : PageSetup.PageBorderWidthMm;
                string pbColor = string.IsNullOrEmpty(PageSetup.PageBorderColor) ? "#000000" : PageSetup.PageBorderColor;
                _pageBorderFillId = getSidesBorderFillId(pageBg, new[] { pbType, pbType, pbType, pbType },
                    new[] { pbWidth, pbWidth, pbWidth, pbWidth }, new[] { pbColor, pbColor, pbColor, pbColor });
            }
            int ftrParaPrId = getParaPrId(PageSetup.FooterAlign ?? "CENTER", 150.0, 0, 0, 0, 0, false);
            _pageNumParaPrId = getParaPrId(PageNumberAlign(PageSetup.PageNumberPos), 150.0, 0, 0, 0, 0, false);
            int fnParaPrId = getParaPrId("JUSTIFY", 130.0, 0, 0, 0, 0, false);

            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\" ?>");
            sb.Append("<hs:sec xmlns:ha=\"http://www.hancom.co.kr/hwpml/2011/app\" ")
              .Append("xmlns:hp=\"http://www.hancom.co.kr/hwpml/2011/paragraph\" ")
              .Append("xmlns:hp10=\"http://www.hancom.co.kr/hwpml/2016/paragraph\" ")
              .Append("xmlns:hs=\"http://www.hancom.co.kr/hwpml/2011/section\" ")
              .Append("xmlns:hc=\"http://www.hancom.co.kr/hwpml/2011/core\" ")
              .Append("xmlns:hh=\"http://www.hancom.co.kr/hwpml/2011/head\" ")
              .Append("xmlns:hhs=\"http://www.hancom.co.kr/hwpml/2011/history\" ")
              .Append("xmlns:hm=\"http://www.hancom.co.kr/hwpml/2011/master-page\" ")
              .Append("xmlns:hpf=\"http://www.hancom.co.kr/schema/2011/hpf\" ")
              .Append("xmlns:dc=\"http://purl.org/dc/elements/1.1/\" ")
              .Append("xmlns:opf=\"http://www.idpf.org/2007/opf/\" ")
              .Append("xmlns:ooxmlchart=\"http://www.hancom.co.kr/hwpml/2016/ooxmlchart\" ")
              .Append("xmlns:hwpunitchar=\"http://www.hancom.co.kr/hwpml/2016/HwpUnitChar\" ")
              .Append("xmlns:epub=\"http://www.idpf.org/2007/ops\" ")
              .Append("xmlns:config=\"urn:oasis:names:tc:opendocument:xmlns:config:1.0\">");

            bool secPrWritten = false;
            uint nextId = 1000001;
            _hwpxFieldSeq = 0;
            _usedFieldIds.Clear();
            _usedFieldUids.Clear();
            int headerStyleId = (Styles.FirstOrDefault(s => s.EngName == "Header") ?? Styles.FirstOrDefault())?.Id ?? 0;
            int footnoteStyleId = (Styles.FirstOrDefault(s => s.EngName == "Footnote") ?? Styles.FirstOrDefault())?.Id ?? 0;

            if (Blocks.Count == 0)
            {
                Blocks.Add(StandaloneDocBlock.CreateParagraph(""));
            }

            int lastParaBlockIdx = Blocks.FindLastIndex(x => x.Kind == StandaloneBlockKind.Paragraph);
            if (lastParaBlockIdx < 0) lastParaBlockIdx = 0;

            for (int bIdx = 0; bIdx < Blocks.Count; bIdx++)
            {
                var b = Blocks[bIdx];
                if (b.Kind == StandaloneBlockKind.PageBreak)
                {
                    sb.AppendFormat("<hp:p id=\"{0}\" paraPrIDRef=\"0\" styleIDRef=\"0\" pageBreak=\"1\" columnBreak=\"0\" merged=\"0\"><hp:run charPrIDRef=\"0\"><hp:t/></hp:run></hp:p>", nextId++);
                    continue;
                }
                if (b.Kind == StandaloneBlockKind.Paragraph)
                {
                    var st = Styles.FirstOrDefault(s => s.Name == b.StyleName || s.EngName == b.StyleName);
                    int styleId = st != null ? st.Id : 0;
                    int paraPrId = getParaPrId(b.Alignment, b.LineSpacingPercent, b.LeftIndentPt, b.RightIndentPt, b.SpaceBeforePt, b.SpaceAfterPt, b.PageBreakBefore);
                    int charPrId = getCharPrId(b.FontFamily, b.FontSizePt, b.Bold || b.IsHeading, b.Italic, b.Underline, b.Strikeout, b.TextColor, b.ShadeColor, b.CharRatio, b.CharSpacing);

                    sb.AppendFormat("<hp:p id=\"{0}\" paraPrIDRef=\"{1}\" styleIDRef=\"{2}\" pageBreak=\"{3}\" columnBreak=\"{4}\" merged=\"0\">",
                        nextId++, paraPrId, styleId, b.PageBreakBefore ? 1 : 0, b.ColumnBreakBefore ? 1 : 0);
                    sb.AppendFormat("<hp:run charPrIDRef=\"{0}\">", charPrId);
                    if (!secPrWritten)
                    {
                        sb.Append(BuildDynamicSecPrXml(hdrParaPrId, ftrParaPrId, headerStyleId));
                        secPrWritten = true;
                    }
                    string cleanParaText = Regex.Replace(b.Text ?? "", @"\s*\[(?:각주|미주):\d+\]", "", RegexOptions.None, HwpSecurity.RegexTimeout);
                    AppendHwpxTextWithFields(sb, cleanParaText, b.Fields, 0, cleanParaText.Length);

                    // Attach any footnotes owned by this paragraph right after <hp:t> so Hwp.exe renders the superscript number at the end of the paragraph!
                    foreach (var fn in Footnotes)
                    {
                        int targetOwner = (fn.OwnerBlockIndex >= 0 && fn.OwnerBlockIndex < Blocks.Count && Blocks[fn.OwnerBlockIndex].Kind == StandaloneBlockKind.Paragraph)
                            ? fn.OwnerBlockIndex
                            : lastParaBlockIdx;
                        if (targetOwner == bIdx)
                        {
                            sb.AppendFormat("<hp:ctrl><hp:footNote id=\"{0}\" number=\"{0}\"><hp:subList id=\"\" textDirection=\"HORIZONTAL\" lineWrap=\"BREAK\" vertAlign=\"TOP\">", fn.Number);
                            sb.AppendFormat("<hp:p id=\"0\" paraPrIDRef=\"{0}\" styleIDRef=\"{1}\" pageBreak=\"0\" columnBreak=\"0\" merged=\"0\"><hp:run charPrIDRef=\"3\"><hp:t>", fnParaPrId, footnoteStyleId)
                              .Append(XmlEscape(fn.Text ?? "")).Append("</hp:t></hp:run></hp:p></hp:subList></hp:footNote></hp:ctrl>");
                        }
                    }

                    sb.Append(BuildHwpxSignatureComment(b.IsSignatureRequest, b.SignatureRequestRecipient, b.SignatureRequestRole, b.SignatureRequestNote, b.SignatureSignerName, b.SignatureWidthMm, b.SignatureImageBytes));
                    sb.Append("</hp:run></hp:p>");
                }
                else if (b.Kind == StandaloneBlockKind.Image && b.ImageBytes != null && b.ImageBytes.Length > 0)
                {
                    int paraPrId = getParaPrId(b.Alignment ?? "CENTER", 160.0, 0, 0, 0, 0, false);
                    sb.AppendFormat("<hp:p id=\"{0}\" paraPrIDRef=\"{1}\" styleIDRef=\"0\" pageBreak=\"0\" columnBreak=\"0\" merged=\"0\">", nextId++, paraPrId);
                    sb.Append("<hp:run charPrIDRef=\"0\">");
                    if (!secPrWritten)
                    {
                        sb.Append(BuildDynamicSecPrXml(hdrParaPrId, ftrParaPrId, headerStyleId));
                        secPrWritten = true;
                    }
                    sb.AppendFormat("<hp:t>{0}</hp:t>", XmlEscape(b.ImageCaption ?? ""));
                    double safeImgW = (double.IsFinite(b.ImageWidthMm) && b.ImageWidthMm > 0) ? b.ImageWidthMm : 40.0;
                    double safeImgH = (double.IsFinite(b.ImageHeightMm) && b.ImageHeightMm > 0) ? b.ImageHeightMm : 25.0;
                    sb.AppendFormat(CultureInfo.InvariantCulture, "<!--hwpimg:w={0:F1};h={1:F1};align={2};cap={3};png={4}-->",
                        safeImgW,
                        safeImgH,
                        EncodeXmlCommentParam(b.Alignment ?? "CENTER"),
                        EncodeXmlCommentParam(b.ImageCaption ?? ""),
                        Convert.ToBase64String(b.ImageBytes));
                    sb.Append("</hp:run></hp:p>");
                }
                else if (b.Kind == StandaloneBlockKind.Table && b.Rows != null && b.Rows.Count > 0)
                {
                    b.EnsureCellGrid();
                    int rowCnt = b.CellGrid.Count;
                    int colCnt = b.CellGrid[0].Count;
                    if (colCnt <= 0) colCnt = 1;
                    int cellWidth = HwpUnits.MmToHwpUnit(PageSetup.ContentWidthMm) / colCnt;
                    int rowHeight = 1100;
                    var colWidthsHu = new int[colCnt];
                    for (int c = 0; c < colCnt; c++)
                    {
                        double wMm = (b.ColumnWidthsMm != null && c < b.ColumnWidthsMm.Count) ? b.ColumnWidthsMm[c] : 0;
                        colWidthsHu[c] = wMm > 0 ? HwpUnits.MmToHwpUnit(wMm) : cellWidth;
                    }
                    var rowHeightsHu = new int[rowCnt];
                    for (int r = 0; r < rowCnt; r++)
                    {
                        double hMm = (b.RowHeightsMm != null && r < b.RowHeightsMm.Count) ? b.RowHeightsMm[r] : 0;
                        rowHeightsHu[r] = hMm > 0 ? HwpUnits.MmToHwpUnit(hMm) : rowHeight;
                    }
                    int totalWidth = colWidthsHu.Sum();
                    int totalHeight = rowHeightsHu.Sum();
                    string tblAlign = (b.TableHorzAlign ?? "CENTER").ToUpperInvariant();
                    if (tblAlign != "LEFT" && tblAlign != "RIGHT") tblAlign = "CENTER";
                    int tblParaPrId = tblAlign == "CENTER" ? 1 : getParaPrId(tblAlign, 160.0, 0, 0, 0, 0, false);

                    sb.AppendFormat("<hp:p id=\"{0}\" paraPrIDRef=\"{1}\" styleIDRef=\"0\" pageBreak=\"0\" columnBreak=\"0\" merged=\"0\">", nextId++, tblParaPrId);
                    sb.Append("<hp:run charPrIDRef=\"0\">");
                    if (!secPrWritten)
                    {
                        sb.Append(BuildDynamicSecPrXml(hdrParaPrId, ftrParaPrId, headerStyleId));
                        secPrWritten = true;
                    }

                    sb.AppendFormat("<hp:tbl id=\"{0}\" zOrder=\"0\" numberingType=\"TABLE\" textWrap=\"TOP_AND_BOTTOM\" textFlow=\"BOTH_SIDES\" lock=\"0\" dropcapstyle=\"None\" pageBreak=\"CELL\" repeatHeader=\"{1}\" rowCnt=\"{2}\" colCnt=\"{3}\" cellSpacing=\"0\" borderFillIDRef=\"3\" noAdjust=\"0\">",
                        nextId++, b.RepeatHeader ? 1 : 0, rowCnt, colCnt);
                    sb.AppendFormat("<hp:sz width=\"{0}\" widthRelTo=\"ABSOLUTE\" height=\"{1}\" heightRelTo=\"ABSOLUTE\" protect=\"0\"/>", totalWidth, totalHeight);
                    sb.AppendFormat("<hp:pos treatAsChar=\"1\" affectLSpacing=\"0\" flowWithText=\"1\" allowOverlap=\"0\" holdAnchorAndSO=\"0\" vertRelTo=\"PARA\" horzRelTo=\"COLUMN\" vertAlign=\"TOP\" horzAlign=\"{0}\" vertOffset=\"0\" horzOffset=\"0\"/>", tblAlign);
                    sb.Append("<hp:outMargin left=\"0\" right=\"0\" top=\"283\" bottom=\"283\"/>");
                    sb.Append("<hp:inMargin left=\"510\" right=\"510\" top=\"141\" bottom=\"141\"/>");

                    for (int r = 0; r < rowCnt; r++)
                    {
                        sb.Append("<hp:tr>");
                        for (int c = 0; c < colCnt; c++)
                        {
                            var cell = b.CellGrid[r][c];
                            if (cell.IsMergedHidden) continue;
                            string cellVal = cell.Text ?? "";
                            int bfId = getSidesBorderFillId(cell.BackgroundColor,
                                new[] { cell.SideBorderType(0), cell.SideBorderType(1), cell.SideBorderType(2), cell.SideBorderType(3) },
                                new[] { cell.SideBorderWidthMm(0), cell.SideBorderWidthMm(1), cell.SideBorderWidthMm(2), cell.SideBorderWidthMm(3) },
                                new[] { cell.SideBorderColor(0), cell.SideBorderColor(1), cell.SideBorderColor(2), cell.SideBorderColor(3) });
                            int cellParaPrId = getParaPrId(cell.HorzAlign ?? "CENTER", 130.0, 0, 0, 0, 0, false);
                            bool headerRow = r == 0 && b.FirstRowIsHeader;
                            int cellCharPrId = getCharPrId(cell.FontFamily ?? "함초롬돋움", cell.FontSizePt, cell.Bold || headerRow, cell.Italic, cell.Underline, false, cell.TextColor, "none", 100, 0);

                            sb.AppendFormat("<hp:tc name=\"\" header=\"{0}\" hasMargin=\"0\" protect=\"0\" editable=\"0\" dirty=\"0\" borderFillIDRef=\"{1}\">", headerRow ? 1 : 0, bfId);
                            sb.AppendFormat("<hp:subList id=\"\" textDirection=\"HORIZONTAL\" lineWrap=\"BREAK\" vertAlign=\"{0}\" linkListIDRef=\"0\" linkListNextIDRef=\"0\" textWidth=\"0\" textHeight=\"0\" hasTextRef=\"0\" hasNumRef=\"0\">",
                                XmlEscape(cell.VertAlign ?? "CENTER"));
                            // Split newlines (\n) inside cell text into separate paragraphs.
                            int lineStart = 0;
                            foreach (string line in cellVal.Split('\n'))
                            {
                                sb.AppendFormat("<hp:p id=\"0\" paraPrIDRef=\"{0}\" styleIDRef=\"0\" pageBreak=\"0\" columnBreak=\"0\" merged=\"0\">", cellParaPrId);
                                sb.AppendFormat("<hp:run charPrIDRef=\"{0}\">", cellCharPrId);
                                AppendHwpxTextWithFields(sb, cellVal, cell.Fields, lineStart, line.Length);
                                sb.Append("</hp:run></hp:p>");
                                lineStart += line.Length + 1;
                            }
                            sb.Append("</hp:subList>");
                            int spanW = 0, spanH = 0;
                            for (int k = c; k < Math.Min(colCnt, c + Math.Max(1, cell.ColSpan)); k++) spanW += colWidthsHu[k];
                            for (int k = r; k < Math.Min(rowCnt, r + Math.Max(1, cell.RowSpan)); k++) spanH += rowHeightsHu[k];
                            sb.AppendFormat("<hp:cellAddr colAddr=\"{0}\" rowAddr=\"{1}\"/>", c, r);
                            sb.AppendFormat("<hp:cellSpan colSpan=\"{0}\" rowSpan=\"{1}\"/>", Math.Max(1, cell.ColSpan), Math.Max(1, cell.RowSpan));
                            sb.AppendFormat("<hp:cellSz width=\"{0}\" height=\"{1}\"/>", spanW, spanH);
                            sb.Append("<hp:cellMargin left=\"510\" right=\"510\" top=\"141\" bottom=\"141\"/>");
                            sb.Append(BuildHwpxSignatureComment(cell.IsSignatureRequest, cell.SignatureRequestRecipient, cell.SignatureRequestRole, cell.SignatureRequestNote, cell.SignatureSignerName, cell.SignatureWidthMm, cell.SignatureImageBytes));
                            sb.Append("</hp:tc>");
                        }
                        sb.Append("</hp:tr>");
                    }
                    sb.Append("</hp:tbl></hp:run></hp:p>");
                }
            }

            sb.Append("</hs:sec>");

            // Assemble dynamic Contents/header.xml
            var hsb = new StringBuilder();
            hsb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\" ?>")
               .Append("<hh:head xmlns:ha=\"http://www.hancom.co.kr/hwpml/2011/app\" xmlns:hp=\"http://www.hancom.co.kr/hwpml/2011/paragraph\" xmlns:hp10=\"http://www.hancom.co.kr/hwpml/2016/paragraph\" xmlns:hs=\"http://www.hancom.co.kr/hwpml/2011/section\" xmlns:hc=\"http://www.hancom.co.kr/hwpml/2011/core\" xmlns:hh=\"http://www.hancom.co.kr/hwpml/2011/head\" xmlns:hhs=\"http://www.hancom.co.kr/hwpml/2011/history\" xmlns:hm=\"http://www.hancom.co.kr/hwpml/2011/master-page\" xmlns:hpf=\"http://www.hancom.co.kr/schema/2011/hpf\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:opf=\"http://www.idpf.org/2007/opf/\" xmlns:ooxmlchart=\"http://www.hancom.co.kr/hwpml/2016/ooxmlchart\" xmlns:hwpunitchar=\"http://www.hancom.co.kr/hwpml/2016/HwpUnitChar\" xmlns:epub=\"http://www.idpf.org/2007/ops\" xmlns:config=\"urn:oasis:names:tc:opendocument:xmlns:config:1.0\" version=\"1.5\" secCnt=\"1\">")
               .Append("<hh:beginNum page=\"1\" footnote=\"1\" endnote=\"1\" pic=\"1\" tbl=\"1\" equation=\"1\"/>")
               .Append("<hh:refList>")
               .Append("<hh:fontfaces itemCnt=\"7\">");
            foreach (string lang in new[] { "HANGUL", "LATIN", "HANJA", "JAPANESE", "OTHER", "SYMBOL", "USER" })
            {
                hsb.AppendFormat("<hh:fontface lang=\"{0}\" fontCnt=\"{1}\">", lang, fontFaceList.Count);
                for (int fi = 0; fi < fontFaceList.Count; fi++)
                    hsb.AppendFormat("<hh:font id=\"{0}\" face=\"{1}\" type=\"TTF\" isEmbedded=\"0\"/>", fi, XmlEscape(fontFaceList[fi]));
                hsb.Append("</hh:fontface>");
            }
            hsb.Append("</hh:fontfaces>");

            hsb.AppendFormat("<hh:borderFills itemCnt=\"{0}\">", borderFillList.Count);
            foreach (string bf in borderFillList) hsb.Append(bf);
            hsb.Append("</hh:borderFills>");

            hsb.AppendFormat("<hh:charProperties itemCnt=\"{0}\">", charPrList.Count);
            foreach (string cp in charPrList) hsb.Append(cp);
            hsb.Append("</hh:charProperties>");

            hsb.Append("<hh:tabProperties itemCnt=\"3\"><hh:tabPr id=\"0\" autoTabLeft=\"0\" autoTabRight=\"0\"/><hh:tabPr id=\"1\" autoTabLeft=\"1\" autoTabRight=\"0\"/><hh:tabPr id=\"2\" autoTabLeft=\"0\" autoTabRight=\"1\"/></hh:tabProperties>");
            hsb.Append("<hh:numberings itemCnt=\"1\"><hh:numbering id=\"1\" start=\"0\"><hh:paraHead start=\"1\" level=\"1\" align=\"LEFT\" useInstWidth=\"1\" autoIndent=\"1\" widthAdjust=\"0\" textOffsetType=\"PERCENT\" textOffset=\"50\" numFormat=\"DIGIT\" charPrIDRef=\"4294967295\" checkable=\"0\">^1.</hh:paraHead></hh:numbering></hh:numberings>");

            hsb.AppendFormat("<hh:paraProperties itemCnt=\"{0}\">", paraPrList.Count);
            foreach (string pp in paraPrList) hsb.Append(pp);
            hsb.Append("</hh:paraProperties>");

            hsb.AppendFormat("<hh:styles itemCnt=\"{0}\">", Styles.Count);
            foreach (var st in Styles)
            {
                int stCharPrId = st.EngName == "Page Number" ? 1
                    : st.EngName == "Header" ? 2
                    : (st.EngName == "Footnote" || st.EngName == "Endnote") ? 3
                    : st.EngName == "Memo" ? 4
                    : (st.EngName == "Outline 1" || st.EngName == "Outline 2" || st.EngName == "Outline 3") ? 5
                    : 0;
                int nextStyleId = string.Equals(st.StyleType, "CHAR", StringComparison.OrdinalIgnoreCase) ? 0 : st.Id;
                hsb.AppendFormat("<hh:style id=\"{0}\" type=\"{1}\" name=\"{2}\" engName=\"{3}\" paraPrIDRef=\"0\" charPrIDRef=\"{4}\" nextStyleIDRef=\"{5}\" langID=\"1042\" lockForm=\"0\"/>",
                    st.Id, XmlEscape(st.StyleType ?? "PARA"), XmlEscape(st.Name ?? ""), XmlEscape(st.EngName ?? ""), stCharPrId, nextStyleId);
            }
            hsb.Append("</hh:styles>")
               .Append("</hh:refList>")
               .Append("<hh:compatibleDocument targetProgram=\"HWP201X\"><hh:layoutCompatibility/></hh:compatibleDocument>")
               .Append("<hh:docOption><hh:linkinfo path=\"\" pageInherit=\"0\" footnoteInherit=\"0\"/></hh:docOption>")
               .Append("</hh:head>");

            outHeaderXml = hsb.ToString();
            return sb.ToString();
        }

        private string BuildDynamicSecPrXml(int hdrParaPrId, int ftrParaPrId, int headerStyleId)
        {
            int widthHwp = HwpUnits.MmToHwpUnit(PageSetup.EffectiveWidthMm);
            int heightHwp = HwpUnits.MmToHwpUnit(PageSetup.EffectiveHeightMm);
            string landscapeAttr = PageSetup.IsLandscape ? "NARROWLY" : "WIDELY";
            string gutterTypeAttr = PageSetup.GutterType == 1 ? "LEFT_RIGHT" : (PageSetup.GutterType == 2 ? "TOP_BOTTOM" : "LEFT_ONLY");

            int topHwp = HwpUnits.MmToHwpUnit(PageSetup.MarginTopMm);
            int bottomHwp = HwpUnits.MmToHwpUnit(PageSetup.MarginBottomMm);
            int leftHwp = HwpUnits.MmToHwpUnit(PageSetup.MarginLeftMm);
            int rightHwp = HwpUnits.MmToHwpUnit(PageSetup.MarginRightMm);
            int headerHwp = HwpUnits.MmToHwpUnit(PageSetup.MarginHeaderMm);
            int footerHwp = HwpUnits.MmToHwpUnit(PageSetup.MarginFooterMm);
            int gutterHwp = HwpUnits.MmToHwpUnit(PageSetup.MarginGutterMm);
            int colGapHwp = HwpUnits.MmToHwpUnit(PageSetup.ColumnGapMm);

            int lineGrid = (PageSetup.GridMode == HwpGridMode.LineGrid || PageSetup.GridMode == HwpGridMode.LineAndCharGrid) ? PageSetup.LinesPerPage : 0;
            int charGrid = (PageSetup.GridMode == HwpGridMode.LineAndCharGrid) ? PageSetup.CharsPerLine : 0;
            int wongoji = (PageSetup.GridMode == HwpGridMode.Wongoji200) ? 1 : 0;

            var sb = new StringBuilder();
            sb.AppendFormat("<hp:secPr id=\"\" textDirection=\"HORIZONTAL\" spaceColumns=\"{0}\" tabStop=\"8000\" tabStopVal=\"4000\" tabStopUnit=\"HWPUNIT\" outlineShapeIDRef=\"1\" memoShapeIDRef=\"0\" textVerticalWidthHead=\"0\" masterPageCnt=\"0\">", colGapHwp);
            sb.AppendFormat("<hp:grid lineGrid=\"{0}\" charGrid=\"{1}\" wonggojiFormat=\"{2}\"/>", lineGrid, charGrid, wongoji);
            sb.AppendFormat("<hp:startNum pageStartsOn=\"BOTH\" page=\"{0}\" pic=\"0\" tbl=\"0\" equation=\"0\"/>", PageSetup.StartPageNumber > 1 ? PageSetup.StartPageNumber : 0);
            sb.AppendFormat("<hp:visibility hideFirstHeader=\"{0}\" hideFirstFooter=\"{0}\" hideFirstMasterPage=\"0\" border=\"SHOW_ALL\" fill=\"SHOW_ALL\" hideFirstPageNum=\"{0}\" hideFirstEmptyLine=\"0\" showLineNumber=\"0\"/>",
                PageSetup.HideFirstPageHeaderFooter ? 1 : 0);
            sb.Append("<hp:lineNumberShape restartType=\"0\" countBy=\"0\" distance=\"0\" startNumber=\"0\"/>");
            sb.AppendFormat("<hp:pagePr landscape=\"{0}\" width=\"{1}\" height=\"{2}\" gutterType=\"{3}\">", landscapeAttr, widthHwp, heightHwp, gutterTypeAttr);
            sb.AppendFormat("<hp:margin header=\"{0}\" footer=\"{1}\" gutter=\"{2}\" left=\"{3}\" right=\"{4}\" top=\"{5}\" bottom=\"{6}\"/></hp:pagePr>",
                headerHwp, footerHwp, gutterHwp, leftHwp, rightHwp, topHwp, bottomHwp);
            sb.Append("<hp:footNotePr><hp:autoNumFormat type=\"DIGIT\" userChar=\"\" prefixChar=\"\" suffixChar=\")\" supscript=\"0\"/><hp:noteLine length=\"-1\" type=\"SOLID\" width=\"0.12 mm\" color=\"#000000\"/><hp:noteSpacing betweenNotes=\"283\" belowLine=\"567\" aboveLine=\"850\"/><hp:numbering type=\"CONTINUOUS\" newNum=\"1\"/><hp:placement place=\"EACH_COLUMN\" beneathText=\"0\"/></hp:footNotePr>");
            sb.Append("<hp:endNotePr><hp:autoNumFormat type=\"DIGIT\" userChar=\"\" prefixChar=\"\" suffixChar=\")\" supscript=\"0\"/><hp:noteLine length=\"-1\" type=\"SOLID\" width=\"0.12 mm\" color=\"#000000\"/><hp:noteSpacing betweenNotes=\"0\" belowLine=\"567\" aboveLine=\"850\"/><hp:numbering type=\"CONTINUOUS\" newNum=\"1\"/><hp:placement place=\"END_OF_DOCUMENT\" beneathText=\"0\"/></hp:endNotePr>");
            int bfRef = _pageBorderFillId;
            int pbOff = HwpUnits.MmToHwpUnit(PageSetup.PageBorderOffsetMm);
            string textBorder = PageSetup.PageBorderTextBorder == "CONTENT" ? "CONTENT" : "PAPER";
            foreach (string pageType in new[] { "BOTH", "EVEN", "ODD" })
                sb.AppendFormat("<hp:pageBorderFill type=\"{0}\" borderFillIDRef=\"{1}\" textBorder=\"{2}\" headerInside=\"{3}\" footerInside=\"{4}\" fillArea=\"PAPER\"><hp:offset left=\"{5}\" right=\"{5}\" top=\"{5}\" bottom=\"{5}\"/></hp:pageBorderFill>",
                    pageType, bfRef, textBorder, PageSetup.PageBorderHeaderInside ? 1 : 0, PageSetup.PageBorderFooterInside ? 1 : 0, pbOff);
            sb.Append("</hp:secPr>");

            sb.AppendFormat("<hp:ctrl><hp:colPr id=\"\" type=\"{0}\" layout=\"LEFT\" colCount=\"{1}\" sameSz=\"1\" sameGap=\"{2}\"/></hp:ctrl>",
                XmlEscape(PageSetup.ColumnType ?? "NEWSPAPER"), Math.Max(1, PageSetup.ColumnCount), PageSetup.ColumnCount > 1 ? colGapHwp : 0);

            // When header/footer text and page number share the same edge (top/bottom), HWP overlaps them.
            // In that case, emit the page number as a second paragraph (<hp:autoNum numType="PAGE">) inside the header/footer.
            bool numInHeader = !string.IsNullOrEmpty(PageSetup.HeaderText) && IsTopPageNumber(PageSetup.PageNumberPos);
            bool numInFooter = !string.IsNullOrEmpty(PageSetup.FooterText) && IsBottomPageNumber(PageSetup.PageNumberPos);
            if (!string.IsNullOrEmpty(PageSetup.HeaderText))
            {
                sb.Append("<hp:ctrl><hp:header id=\"1\" applyPageType=\"BOTH\"><hp:subList id=\"\" textDirection=\"HORIZONTAL\" lineWrap=\"BREAK\" vertAlign=\"TOP\">");
                if (numInHeader) sb.Append(BuildPageNumberParagraph(headerStyleId));
                sb.AppendFormat("<hp:p id=\"0\" paraPrIDRef=\"{0}\" styleIDRef=\"{1}\" pageBreak=\"0\" columnBreak=\"0\" merged=\"0\"><hp:run charPrIDRef=\"2\"><hp:t>", hdrParaPrId, headerStyleId)
                  .Append(XmlEscape(PageSetup.HeaderText)).Append("</hp:t></hp:run></hp:p></hp:subList></hp:header></hp:ctrl>");
            }
            if (!string.IsNullOrEmpty(PageSetup.FooterText))
            {
                sb.Append("<hp:ctrl><hp:footer id=\"2\" applyPageType=\"BOTH\"><hp:subList id=\"\" textDirection=\"HORIZONTAL\" lineWrap=\"BREAK\" vertAlign=\"BOTTOM\">");
                sb.AppendFormat("<hp:p id=\"0\" paraPrIDRef=\"{0}\" styleIDRef=\"{1}\" pageBreak=\"0\" columnBreak=\"0\" merged=\"0\"><hp:run charPrIDRef=\"2\"><hp:t>", ftrParaPrId, headerStyleId)
                  .Append(XmlEscape(PageSetup.FooterText)).Append("</hp:t></hp:run></hp:p>");
                if (numInFooter) sb.Append(BuildPageNumberParagraph(headerStyleId));
                sb.Append("</hp:subList></hp:footer></hp:ctrl>");
            }
            if (PageSetup.PageNumberPos != HwpPageNumberPosition.None && !numInHeader && !numInFooter)
            {
                string posName = "BOTTOM_CENTER";
                switch (PageSetup.PageNumberPos)
                {
                    case HwpPageNumberPosition.TopLeft: posName = "TOP_LEFT"; break;
                    case HwpPageNumberPosition.TopCenter: posName = "TOP_CENTER"; break;
                    case HwpPageNumberPosition.TopRight: posName = "TOP_RIGHT"; break;
                    case HwpPageNumberPosition.BottomLeft: posName = "BOTTOM_LEFT"; break;
                    case HwpPageNumberPosition.BottomRight: posName = "BOTTOM_RIGHT"; break;
                    default: posName = "BOTTOM_CENTER"; break;
                }
                sb.AppendFormat("<hp:ctrl><hp:pageNum pos=\"{0}\" formatType=\"{1}\" sideChar=\"{2}\"/></hp:ctrl>",
                    posName, XmlEscape(PageSetup.PageNumberFormat ?? "DIGIT"), PageSetup.PageNumberSideHyphen ? "-" : "");
            }

            return sb.ToString();
        }

        private int _pageNumParaPrId;

        private static bool IsTopPageNumber(HwpPageNumberPosition p)
        {
            return p == HwpPageNumberPosition.TopLeft || p == HwpPageNumberPosition.TopCenter || p == HwpPageNumberPosition.TopRight;
        }

        private static bool IsBottomPageNumber(HwpPageNumberPosition p)
        {
            return p == HwpPageNumberPosition.BottomLeft || p == HwpPageNumberPosition.BottomCenter || p == HwpPageNumberPosition.BottomRight;
        }

        private static string PageNumberAlign(HwpPageNumberPosition p)
        {
            if (p == HwpPageNumberPosition.TopLeft || p == HwpPageNumberPosition.BottomLeft) return "LEFT";
            if (p == HwpPageNumberPosition.TopRight || p == HwpPageNumberPosition.BottomRight) return "RIGHT";
            return "CENTER";
        }

        // Second paragraph for inline page number inside header/footer; restored to PageNumberPos on load.
        private string BuildPageNumberParagraph(int headerStyleId)
        {
            var sb = new StringBuilder();
            sb.AppendFormat("<hp:p id=\"0\" paraPrIDRef=\"{0}\" styleIDRef=\"{1}\" pageBreak=\"0\" columnBreak=\"0\" merged=\"0\"><hp:run charPrIDRef=\"2\">", _pageNumParaPrId, headerStyleId);
            if (PageSetup.PageNumberSideHyphen) sb.Append("<hp:t>- </hp:t>");
            sb.AppendFormat("<hp:ctrl><hp:autoNum num=\"1\" numType=\"PAGE\"><hp:autoNumFormat type=\"{0}\" userChar=\"\" prefixChar=\"\" suffixChar=\"\" supscript=\"0\"/></hp:autoNum></hp:ctrl>",
                XmlEscape(PageSetup.PageNumberFormat ?? "DIGIT"));
            if (PageSetup.PageNumberSideHyphen) sb.Append("<hp:t> -</hp:t>");
            sb.Append("</hp:run></hp:p>");
            return sb.ToString();
        }

        // Extract inline page number paragraph from header/footer XML, restore PageNumberPos, and return remaining XML.
        private string TakePageNumberParagraph(string segment, bool top)
        {
            foreach (Match pm in Regex.Matches(segment, @"<hp:p\b([^>]*)>[\s\S]*?</hp:p>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout))
            {
                if (pm.Value.IndexOf("numType=\"PAGE\"", StringComparison.OrdinalIgnoreCase) < 0) continue;
                string align = "CENTER";
                HwpxParsedParaPr pp;
                if (_loadedParaPrs.TryGetValue(ReadIntAttr(pm.Groups[1].Value, "paraPrIDRef", -1), out pp) && !string.IsNullOrEmpty(pp.Alignment))
                    align = pp.Alignment.ToUpperInvariant();
                if (align == "LEFT") PageSetup.PageNumberPos = top ? HwpPageNumberPosition.TopLeft : HwpPageNumberPosition.BottomLeft;
                else if (align == "RIGHT") PageSetup.PageNumberPos = top ? HwpPageNumberPosition.TopRight : HwpPageNumberPosition.BottomRight;
                else PageSetup.PageNumberPos = top ? HwpPageNumberPosition.TopCenter : HwpPageNumberPosition.BottomCenter;
                var mf = Regex.Match(pm.Value, @"<hp:autoNumFormat\b([^>]*)", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                PageSetup.PageNumberFormat = mf.Success ? ReadStrAttr(mf.Groups[1].Value, "type", "DIGIT") : "DIGIT";
                PageSetup.PageNumberSideHyphen = pm.Value.Contains("<hp:t>- </hp:t>");
                return segment.Remove(pm.Index, pm.Length);
            }
            return segment;
        }



        private const string DefaultHwpxVersionXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\" ?>" +
            "<hv:HCFVersion xmlns:hv=\"http://www.hancom.co.kr/hwpml/2011/version\" tagetApplication=\"WORDPROCESSOR\" major=\"5\" minor=\"1\" micro=\"1\" buildNumber=\"0\" os=\"1\" xmlVersion=\"1.5\" application=\"hwp-ai\" appVersion=\"0.4.0\"/>";

        private const string DefaultHwpxSettingsXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\" ?>" +
            "<ha:HWPApplicationSetting xmlns:ha=\"http://www.hancom.co.kr/hwpml/2011/app\" xmlns:config=\"urn:oasis:names:tc:opendocument:xmlns:config:1.0\">" +
            "<ha:CaretPosition listIDRef=\"0\" paraIDRef=\"0\" pos=\"0\"/></ha:HWPApplicationSetting>";

        private const string DefaultHwpxContainerXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\" ?>" +
            "<ocf:container xmlns:ocf=\"urn:oasis:names:tc:opendocument:xmlns:container\" xmlns:hpf=\"http://www.hancom.co.kr/schema/2011/hpf\">" +
            "<ocf:rootfiles>" +
            "<ocf:rootfile full-path=\"Contents/content.hpf\" media-type=\"application/hwpml-package+xml\"/>" +
            "<ocf:rootfile full-path=\"Preview/PrvText.txt\" media-type=\"text/plain\"/>" +
            "<ocf:rootfile full-path=\"META-INF/container.rdf\" media-type=\"application/rdf+xml\"/>" +
            "</ocf:rootfiles></ocf:container>";

        private const string DefaultHwpxManifestXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\" ?>" +
            "<odf:manifest xmlns:odf=\"urn:oasis:names:tc:opendocument:xmlns:manifest:1.0\"/>";

        private const string DefaultHwpxContainerRdf =
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\" ?>" +
            "<rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
            "<rdf:Description rdf:about=\"\"><rdf:type rdf:resource=\"http://www.hancom.co.kr/hwpml/2011/package/Package\"/></rdf:Description>" +
            "</rdf:RDF>";

        private static string BuildHwpxContentHpf()
        {
            string nowIso = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            return "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\" ?>" +
                "<opf:package xmlns:ha=\"http://www.hancom.co.kr/hwpml/2011/app\" xmlns:hp=\"http://www.hancom.co.kr/hwpml/2011/paragraph\" xmlns:hp10=\"http://www.hancom.co.kr/hwpml/2016/paragraph\" xmlns:hs=\"http://www.hancom.co.kr/hwpml/2011/section\" xmlns:hc=\"http://www.hancom.co.kr/hwpml/2011/core\" xmlns:hh=\"http://www.hancom.co.kr/hwpml/2011/head\" xmlns:hhs=\"http://www.hancom.co.kr/hwpml/2011/history\" xmlns:hm=\"http://www.hancom.co.kr/hwpml/2011/master-page\" xmlns:hpf=\"http://www.hancom.co.kr/schema/2011/hpf\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:opf=\"http://www.idpf.org/2007/opf/\" xmlns:ooxmlchart=\"http://www.hancom.co.kr/hwpml/2016/ooxmlchart\" xmlns:hwpunitchar=\"http://www.hancom.co.kr/hwpml/2016/HwpUnitChar\" xmlns:epub=\"http://www.idpf.org/2007/ops\" xmlns:config=\"urn:oasis:names:tc:opendocument:xmlns:config:1.0\" version=\"\" unique-identifier=\"\" id=\"\">" +
                "<opf:metadata><opf:title/><opf:language>ko</opf:language>" +
                "<opf:meta name=\"CreatedDate\" content=\"text\">" + nowIso + "</opf:meta>" +
                "<opf:meta name=\"ModifiedDate\" content=\"text\">" + nowIso + "</opf:meta>" +
                "</opf:metadata>" +
                "<opf:manifest>" +
                "<opf:item id=\"header\" href=\"Contents/header.xml\" media-type=\"application/xml\"/>" +
                "<opf:item id=\"section0\" href=\"Contents/section0.xml\" media-type=\"application/xml\"/>" +
                "<opf:item id=\"settings\" href=\"settings.xml\" media-type=\"application/xml\"/>" +
                "</opf:manifest>" +
                "<opf:spine><opf:itemref idref=\"header\" linear=\"yes\"/><opf:itemref idref=\"section0\" linear=\"yes\"/></opf:spine>" +
                "</opf:package>";
        }
    }
}
