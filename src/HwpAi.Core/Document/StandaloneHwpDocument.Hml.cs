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
        private static readonly HashSet<string> UnmodeledHmlContentElements = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "PICTURE", "IMAGE", "RECTANGLE", "DRAWTEXT", "TEXTBOX", "EQUATION",
            "LINE", "ELLIPSE", "ARC", "POLYGON", "CURVE",
            "CONNECTLINE", "CONTAINER", "OLE", "CHART", "VIDEO",
            "DUTMAL", "COMPOSE", "BOOKMARK", "TEXTART", "UNKNOWNOBJECT",
            "HEADER", "FOOTER", "FOOTNOTE", "ENDNOTE", "MEMO",
            "HIDDENCOMMENT", "CAPTION", "MASTERPAGE", "FIELDBEGIN",
            "FORMOBJECT", "BUTTON", "RADIOBUTTON", "CHECKBUTTON",
            "COMBOBOX", "EDIT", "LISTBOX", "SCROLLBAR"
        };

        public void LoadHmlString(string hml)
        {
            if (string.IsNullOrEmpty(hml)) return;
            if (hml.Length > 64_000_000)
                throw new InvalidDataException("HML document exceeds maximum allowed size.");

            var doc = HwpSecurity.ParseXml(hml);
            if (doc.Root == null) return;
            VerifyMaxNestingDepth(doc.Root);

            var pageDefEl = doc.Descendants().FirstOrDefault(e => e.Name.LocalName.Equals("PAGEDEF", StringComparison.OrdinalIgnoreCase));
            if (pageDefEl != null)
            {
                PageSetup.PaperWidthMm = HwpUnits.HwpUnitToMm(ReadIntAttrIgnoreCase(pageDefEl, "Width", HwpUnits.MmToHwpUnit(210.0)));
                PageSetup.PaperHeightMm = HwpUnits.HwpUnitToMm(ReadIntAttrIgnoreCase(pageDefEl, "Height", HwpUnits.MmToHwpUnit(297.0)));
                PageSetup.IsLandscape = ReadIntAttrIgnoreCase(pageDefEl, "Landscape", 0) == 1;
            }
            var marginEl = doc.Descendants().FirstOrDefault(e => e.Name.LocalName.Equals("PAGEMARGIN", StringComparison.OrdinalIgnoreCase));
            if (marginEl != null)
            {
                PageSetup.MarginTopMm = HwpUnits.HwpUnitToMm(ReadIntAttrIgnoreCase(marginEl, "Top", HwpUnits.MmToHwpUnit(20.0)));
                PageSetup.MarginBottomMm = HwpUnits.HwpUnitToMm(ReadIntAttrIgnoreCase(marginEl, "Bottom", HwpUnits.MmToHwpUnit(15.0)));
                PageSetup.MarginLeftMm = HwpUnits.HwpUnitToMm(ReadIntAttrIgnoreCase(marginEl, "Left", HwpUnits.MmToHwpUnit(30.0)));
                PageSetup.MarginRightMm = HwpUnits.HwpUnitToMm(ReadIntAttrIgnoreCase(marginEl, "Right", HwpUnits.MmToHwpUnit(30.0)));
                PageSetup.MarginHeaderMm = HwpUnits.HwpUnitToMm(ReadIntAttrIgnoreCase(marginEl, "Header", HwpUnits.MmToHwpUnit(15.0)));
                PageSetup.MarginFooterMm = HwpUnits.HwpUnitToMm(ReadIntAttrIgnoreCase(marginEl, "Footer", HwpUnits.MmToHwpUnit(15.0)));
            }

            var bodyEl = doc.Root.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("BODY", StringComparison.OrdinalIgnoreCase));
            var sections = bodyEl != null
                ? bodyEl.Elements().Where(e => e.Name.LocalName.Equals("SECTION", StringComparison.OrdinalIgnoreCase)).ToList()
                : new List<XElement>();
            IEnumerable<XElement> containers = sections.Count > 0
                ? (IEnumerable<XElement>)sections
                : new[] { bodyEl ?? doc.Root };

            int tableIndex = 1;
            foreach (var container in containers)
            {
                foreach (var child in container.Elements())
                {
                    string local = child.Name.LocalName;
                    if (local.Equals("TABLE", StringComparison.OrdinalIgnoreCase))
                    {
                        var tInfo = HmlTableParser.ParseTableElement(child, tableIndex);
                        if (tInfo != null && tInfo.Rows.Count > 0)
                        {
                            Blocks.Add(StandaloneDocBlock.CreateTable(tInfo.Rows));
                            tableIndex++;
                        }
                        ScanHmlSubtreeForUnmodeledContent(child, includeSelf: false);
                    }
                    else if (local.Equals("P", StringComparison.OrdinalIgnoreCase))
                    {
                        var paraSb = new StringBuilder();
                        AppendHmlParagraphElementInOrder(child, paraSb, ref tableIndex);
                        if (paraSb.Length > 0)
                            Blocks.Add(StandaloneDocBlock.CreateParagraph(paraSb.ToString()));
                    }
                    else if (!local.Equals("HEAD", StringComparison.OrdinalIgnoreCase) &&
                             !local.Equals("TAIL", StringComparison.OrdinalIgnoreCase))
                    {
                        ScanHmlSubtreeForUnmodeledContent(child, includeSelf: true);
                    }
                }
            }
        }

        private void AppendHmlParagraphElementInOrder(XElement container, StringBuilder paraSb, ref int tableIndex)
        {
            foreach (var child in container.Elements())
            {
                string local = child.Name.LocalName;
                if (local.Equals("CHAR", StringComparison.OrdinalIgnoreCase))
                {
                    paraSb.Append(HmlTableParser.ExtractHmlCharText(child));
                    if (child.HasElements)
                        ScanHmlSubtreeForUnmodeledContent(child, includeSelf: false);
                }
                else if (local.Equals("TABLE", StringComparison.OrdinalIgnoreCase))
                {
                    if (paraSb.Length > 0)
                    {
                        Blocks.Add(StandaloneDocBlock.CreateParagraph(paraSb.ToString()));
                        paraSb.Clear();
                    }
                    var tInfo = HmlTableParser.ParseTableElement(child, tableIndex);
                    if (tInfo != null && tInfo.Rows.Count > 0)
                    {
                        Blocks.Add(StandaloneDocBlock.CreateTable(tInfo.Rows));
                        tableIndex++;
                    }
                    ScanHmlSubtreeForUnmodeledContent(child, includeSelf: false);
                }
                else if (local.Equals("TEXT", StringComparison.OrdinalIgnoreCase))
                {
                    AppendHmlParagraphElementInOrder(child, paraSb, ref tableIndex);
                }
                else
                {
                    ScanHmlSubtreeForUnmodeledContent(child, includeSelf: true);
                }
            }
        }

        private void ScanHmlSubtreeForUnmodeledContent(XElement root, bool includeSelf)
        {
            if (root == null) return;
            IEnumerable<XElement> nodes = includeSelf ? root.DescendantsAndSelf() : root.Descendants();
            foreach (var el in nodes)
            {
                RecordIfUnmodeledHmlElement(el);
            }
        }

        private void RecordIfUnmodeledHmlElement(XElement el)
        {
            string local = el.Name.LocalName;
            if (local.Equals("TABLE", StringComparison.OrdinalIgnoreCase))
            {
                RecordUnmodeledHmlElement("TABLE (nested)");
            }
            else if (UnmodeledHmlContentElements.Contains(local))
            {
                RecordUnmodeledHmlElement(local.ToUpperInvariant());
            }
        }

        private static int ReadIntAttrIgnoreCase(XElement el, string attrName, int defVal)
        {
            if (el == null) return defVal;
            var attr = el.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals(attrName, StringComparison.OrdinalIgnoreCase));
            int v;
            return (attr != null && int.TryParse(attr.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) ? v : defVal;
        }

        public string BuildHml2XString()
        {
            var sb = new StringBuilder();
            sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"no\" ?>");
            sb.AppendLine("<HWPML Version=\"2.8\" SubVersion=\"8.0.0.0\" Style=\"embed\">");
            sb.AppendLine("<HEAD SecCnt=\"1\"/><BODY><SECTION Id=\"0\">");
            sb.AppendFormat("<P><TEXT><SECDEF><PAGEDEF Landscape=\"{0}\" Width=\"{1}\" Height=\"{2}\" GutterType=\"{3}\">",
                PageSetup.IsLandscape ? 1 : 0,
                HwpUnits.MmToHwpUnit(PageSetup.EffectiveWidthMm),
                HwpUnits.MmToHwpUnit(PageSetup.EffectiveHeightMm),
                PageSetup.GutterType);
            sb.AppendFormat("<PAGEMARGIN Left=\"{0}\" Right=\"{1}\" Top=\"{2}\" Bottom=\"{3}\" Header=\"{4}\" Footer=\"{5}\" Gutter=\"{6}\"/>",
                HwpUnits.MmToHwpUnit(PageSetup.MarginLeftMm),
                HwpUnits.MmToHwpUnit(PageSetup.MarginRightMm),
                HwpUnits.MmToHwpUnit(PageSetup.MarginTopMm),
                HwpUnits.MmToHwpUnit(PageSetup.MarginBottomMm),
                HwpUnits.MmToHwpUnit(PageSetup.MarginHeaderMm),
                HwpUnits.MmToHwpUnit(PageSetup.MarginFooterMm),
                HwpUnits.MmToHwpUnit(PageSetup.MarginGutterMm));
            sb.AppendLine("</PAGEDEF></SECDEF></TEXT></P>");

            foreach (var b in Blocks)
            {
                if (b.Kind == StandaloneBlockKind.Paragraph)
                {
                    sb.Append("<P><TEXT><CHAR>").Append(XmlEscape(b.Text ?? "")).AppendLine("</CHAR></TEXT></P>");
                }
                else if (b.Kind == StandaloneBlockKind.Table && b.Rows != null && b.Rows.Count > 0)
                {
                    b.SyncRowsFromCellGrid();
                    int rCnt = b.Rows.Count;
                    int cCnt = b.Rows.Max(r => r.Length);
                    sb.AppendFormat("<P><TEXT><TABLE RowCount=\"{0}\" ColCount=\"{1}\">{2}", rCnt, cCnt, Environment.NewLine);
                    foreach (var r in b.Rows)
                    {
                        sb.Append("<ROW>");
                        for (int c = 0; c < cCnt; c++)
                        {
                            string v = c < r.Length ? (r[c] ?? "") : "";
                            sb.Append("<CELL><PARALIST><P><TEXT><CHAR>").Append(XmlEscape(v)).Append("</CHAR></TEXT></P></PARALIST></CELL>");
                        }
                        sb.AppendLine("</ROW>");
                    }
                    sb.AppendLine("</TABLE></TEXT></P>");
                }
            }
            sb.AppendLine("</SECTION></BODY></HWPML>");
            return sb.ToString();
        }
    }
}
