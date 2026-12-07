using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace HwpAiAssistant
{
    public class HmlTableInfo
    {
        public int Index { get; set; }
        public List<string[]> Rows { get; set; }
        public string FirstNonEmptyCell { get; set; }
        public int EmptyCellCount { get; set; }
        public int NestedTableCount { get; set; }
    }

    public static class HmlTableParser
    {
        public static List<HmlTableInfo> ParseTablesFromHml(string hml)
        {
            var tables = new List<HmlTableInfo>();
            if (string.IsNullOrEmpty(hml)) return tables;

            try
            {
                var doc = HwpSecurity.ParseXml(hml);
                if (doc.Root != null)
                {
                    int idx = 1;
                    CollectTopLevelTables(doc.Root, tables, ref idx);
                    return tables;
                }
            }
            catch (XmlException)
            {
                // Fallback to depth-balanced scan for non-document HML fragments
            }

            int fragIdx = 1;
            foreach (string tblBody in ExtractTopLevelTagBodies(hml, "TABLE"))
            {
                var tInfo = ParseTableFromBalancedMarkup(tblBody, fragIdx);
                if (tInfo != null && tInfo.Rows.Count > 0)
                {
                    tables.Add(tInfo);
                    fragIdx++;
                }
            }
            return tables;
        }

        private static void CollectTopLevelTables(XElement parent, List<HmlTableInfo> tables, ref int idx)
        {
            foreach (var child in parent.Elements())
            {
                if (child.Name.LocalName.Equals("TABLE", StringComparison.OrdinalIgnoreCase))
                {
                    var tInfo = ParseTableElement(child, idx);
                    if (tInfo != null && tInfo.Rows.Count > 0)
                    {
                        tables.Add(tInfo);
                        idx++;
                    }
                }
                else
                {
                    CollectTopLevelTables(child, tables, ref idx);
                }
            }
        }

        internal static HmlTableInfo ParseTableElement(XElement tblEl, int index)
        {
            if (tblEl == null) return null;
            var tInfo = new HmlTableInfo
            {
                Index = index,
                Rows = new List<string[]>(),
                FirstNonEmptyCell = null,
                EmptyCellCount = 0
            };
            int totalCells = 0;
            foreach (var rowEl in tblEl.Elements())
            {
                if (!rowEl.Name.LocalName.Equals("ROW", StringComparison.OrdinalIgnoreCase)) continue;
                if (tInfo.Rows.Count >= HwpSecurity.MaxTableRows)
                    throw new InvalidDataException("HML table row count exceeds maximum allowed limit.");
                var cells = new List<string>();
                foreach (var cellEl in rowEl.Elements())
                {
                    if (!cellEl.Name.LocalName.Equals("CELL", StringComparison.OrdinalIgnoreCase)) continue;
                    if (cells.Count >= HwpSecurity.MaxTableCols || totalCells >= HwpSecurity.MaxTableCells)
                        throw new InvalidDataException("HML table dimensions exceed maximum allowed limits.");
                    string cellText = ExtractPlainCharsFromHmlCellElement(cellEl).Replace("\r\n", " ").Replace("\n", " ").Trim();
                    if (string.IsNullOrEmpty(cellText))
                        tInfo.EmptyCellCount++;
                    else if (tInfo.FirstNonEmptyCell == null)
                        tInfo.FirstNonEmptyCell = cellText;
                    cells.Add(cellText);
                    totalCells++;
                }
                if (cells.Count > 0)
                    tInfo.Rows.Add(cells.ToArray());
            }
            tInfo.NestedTableCount = tblEl.Descendants()
                .Count(e => e.Name.LocalName.Equals("TABLE", StringComparison.OrdinalIgnoreCase));
            return tInfo;
        }

        internal static string ExtractHmlCharText(XElement charEl)
        {
            if (charEl == null) return "";
            var sb = new StringBuilder();
            foreach (var node in charEl.Nodes())
            {
                if (node is XText xt)
                {
                    sb.Append(xt.Value);
                }
                else if (node is XElement xe)
                {
                    if (xe.Name.LocalName.Equals("LINEBREAK", StringComparison.OrdinalIgnoreCase))
                        sb.Append('\n');
                    else
                        sb.Append('\t');
                }
            }
            return sb.ToString();
        }

        private static string ExtractPlainCharsFromHmlCellElement(XElement cellEl)
        {
            var sb = new StringBuilder();
            var paraLists = cellEl.Elements().Where(e => e.Name.LocalName.Equals("PARALIST", StringComparison.OrdinalIgnoreCase)).ToList();
            IEnumerable<XElement> paragraphs = paraLists.Count > 0
                ? paraLists.SelectMany(pl => pl.Elements().Where(e => e.Name.LocalName.Equals("P", StringComparison.OrdinalIgnoreCase)))
                : cellEl.Elements().Where(e => e.Name.LocalName.Equals("P", StringComparison.OrdinalIgnoreCase));

            foreach (var pEl in paragraphs)
            {
                var lineSb = new StringBuilder();
                AppendDirectHmlParagraphChars(pEl, lineSb);
                if (lineSb.Length > 0)
                {
                    if (sb.Length > 0) sb.AppendLine();
                    sb.Append(lineSb.ToString());
                }
            }
            return sb.ToString().Trim();
        }

        private static void AppendDirectHmlParagraphChars(XElement container, StringBuilder sb)
        {
            foreach (var child in container.Elements())
            {
                string local = child.Name.LocalName;
                if (local.Equals("CHAR", StringComparison.OrdinalIgnoreCase))
                {
                    sb.Append(ExtractHmlCharText(child));
                }
                else if (local.Equals("TEXT", StringComparison.OrdinalIgnoreCase))
                {
                    AppendDirectHmlParagraphChars(child, sb);
                }
            }
        }

        private static HmlTableInfo ParseTableFromBalancedMarkup(string tblBody, int index)
        {
            var tInfo = new HmlTableInfo
            {
                Index = index,
                Rows = new List<string[]>(),
                FirstNonEmptyCell = null,
                EmptyCellCount = 0
            };
            int totalCells = 0;
            foreach (string rowBody in ExtractTopLevelTagBodies(tblBody, "ROW"))
            {
                if (tInfo.Rows.Count >= HwpSecurity.MaxTableRows)
                    throw new InvalidDataException("HML table row count exceeds maximum allowed limit.");
                var cells = new List<string>();
                foreach (string cellBody in ExtractTopLevelTagBodies(rowBody, "CELL"))
                {
                    if (cells.Count >= HwpSecurity.MaxTableCols || totalCells >= HwpSecurity.MaxTableCells)
                        throw new InvalidDataException("HML table dimensions exceed maximum allowed limits.");
                    int nestedCount;
                    string cleanCell = StripBalancedTags(cellBody, "TABLE", out nestedCount);
                    tInfo.NestedTableCount += nestedCount;
                    string cellText = ExtractPlainCharsFromHmlFragment(cleanCell).Replace("\r\n", " ").Replace("\n", " ").Trim();
                    if (string.IsNullOrEmpty(cellText))
                        tInfo.EmptyCellCount++;
                    else if (tInfo.FirstNonEmptyCell == null)
                        tInfo.FirstNonEmptyCell = cellText;
                    cells.Add(cellText);
                    totalCells++;
                }
                if (cells.Count > 0)
                    tInfo.Rows.Add(cells.ToArray());
            }
            return tInfo;
        }

        private static List<string> ExtractTopLevelTagBodies(string xml, string tagName)
        {
            var results = new List<string>();
            if (string.IsNullOrEmpty(xml)) return results;
            int pos = 0;
            int len = xml.Length;
            int depth = 0;
            int bodyStart = -1;

            while (pos < len)
            {
                int lt = xml.IndexOf('<', pos);
                if (lt < 0) break;
                if (lt + 3 < len && xml[lt + 1] == '!' && xml[lt + 2] == '-' && xml[lt + 3] == '-')
                {
                    int endComment = xml.IndexOf("-->", lt + 4, StringComparison.Ordinal);
                    pos = endComment >= 0 ? endComment + 3 : len;
                    continue;
                }
                int gt = FindTagEnd(xml, lt + 1);
                if (gt < 0) break;

                bool isClose = lt + 1 < gt && xml[lt + 1] == '/';
                int nameStart = isClose ? lt + 2 : lt + 1;
                int nameEnd = nameStart;
                while (nameEnd < gt && !char.IsWhiteSpace(xml[nameEnd]) && xml[nameEnd] != '/' && xml[nameEnd] != '>')
                    nameEnd++;
                string name = xml.Substring(nameStart, nameEnd - nameStart);
                bool selfClosing = !isClose && gt > lt + 1 && xml[gt - 1] == '/';

                if (name.Equals(tagName, StringComparison.OrdinalIgnoreCase))
                {
                    if (!isClose && !selfClosing)
                    {
                        if (depth == 0) bodyStart = gt + 1;
                        depth++;
                        if (depth > HwpSecurity.MaxNestingDepth)
                            throw new InvalidDataException("HML tag nesting exceeds maximum allowed depth.");
                    }
                    else if (isClose && depth > 0)
                    {
                        depth--;
                        if (depth == 0 && bodyStart >= 0)
                        {
                            results.Add(xml.Substring(bodyStart, lt - bodyStart));
                            bodyStart = -1;
                        }
                    }
                }
                pos = gt + 1;
            }
            return results;
        }

        private static string StripBalancedTags(string xml, string tagName, out int strippedCount)
        {
            strippedCount = 0;
            if (string.IsNullOrEmpty(xml)) return "";
            var sb = new StringBuilder(xml.Length);
            int pos = 0;
            int len = xml.Length;
            int depth = 0;
            int lastEmit = 0;

            while (pos < len)
            {
                int lt = xml.IndexOf('<', pos);
                if (lt < 0) break;
                if (lt + 3 < len && xml[lt + 1] == '!' && xml[lt + 2] == '-' && xml[lt + 3] == '-')
                {
                    int endComment = xml.IndexOf("-->", lt + 4, StringComparison.Ordinal);
                    pos = endComment >= 0 ? endComment + 3 : len;
                    continue;
                }
                int gt = FindTagEnd(xml, lt + 1);
                if (gt < 0) break;

                bool isClose = lt + 1 < gt && xml[lt + 1] == '/';
                int nameStart = isClose ? lt + 2 : lt + 1;
                int nameEnd = nameStart;
                while (nameEnd < gt && !char.IsWhiteSpace(xml[nameEnd]) && xml[nameEnd] != '/' && xml[nameEnd] != '>')
                    nameEnd++;
                string name = xml.Substring(nameStart, nameEnd - nameStart);
                bool selfClosing = !isClose && gt > lt + 1 && xml[gt - 1] == '/';

                if (name.Equals(tagName, StringComparison.OrdinalIgnoreCase))
                {
                    if (!isClose && !selfClosing)
                    {
                        if (depth == 0) sb.Append(xml, lastEmit, lt - lastEmit);
                        depth++;
                        if (depth > HwpSecurity.MaxNestingDepth)
                            throw new InvalidDataException("HML tag nesting exceeds maximum allowed depth.");
                        strippedCount++;
                    }
                    else if (isClose && depth > 0)
                    {
                        depth--;
                        if (depth == 0) lastEmit = gt + 1;
                    }
                    else if (selfClosing)
                    {
                        if (depth == 0)
                        {
                            sb.Append(xml, lastEmit, lt - lastEmit);
                            lastEmit = gt + 1;
                        }
                        strippedCount++;
                    }
                }
                pos = gt + 1;
            }
            if (depth == 0 && lastEmit < len)
                sb.Append(xml, lastEmit, len - lastEmit);
            return sb.ToString();
        }

        private static int FindTagEnd(string xml, int start)
        {
            char quote = '\0';
            for (int i = start; i < xml.Length; i++)
            {
                char c = xml[i];
                if (quote != '\0')
                {
                    if (c == quote) quote = '\0';
                }
                else
                {
                    if (c == '"' || c == '\'') quote = c;
                    else if (c == '>') return i;
                }
            }
            return -1;
        }

        private static string ExtractPlainCharsFromHmlFragment(string frag)
        {
            var sb = new StringBuilder();
            foreach (Match pm in Regex.Matches(frag, @"<P\b[^>]*>([\s\S]*?)</P>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout))
            {
                var lineSb = new StringBuilder();
                foreach (Match cm in Regex.Matches(pm.Groups[1].Value, @"<CHAR\b[^>]*>([\s\S]*?)</CHAR>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout))
                {
                    string seg = WebUtility.HtmlDecode(cm.Groups[1].Value);
                    seg = Regex.Replace(seg, @"<[^>]+>", "\t", RegexOptions.None, HwpSecurity.RegexTimeout);
                    lineSb.Append(seg);
                }
                if (lineSb.Length > 0)
                {
                    if (sb.Length > 0) sb.AppendLine();
                    sb.Append(lineSb.ToString());
                }
            }
            return sb.ToString().Trim();
        }
    }
}
