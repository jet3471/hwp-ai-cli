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
        public string ReadDocumentContext(out bool isSelection, out string docTitle)
        {
            docTitle = Title;
            if (!string.IsNullOrEmpty(SelectedText))
            {
                isSelection = true;
                return SelectedText;
            }
            isSelection = false;
            return ToStructuredContextText();
        }

        public string ToStructuredContextText()
        {
            var sb = new StringBuilder();
            sb.AppendFormat(CultureInfo.InvariantCulture, "[Page Setup: {0} ({1:F1}x{2:F1}mm, {3}), margins T{4:F1}/B{5:F1}/L{6:F1}/R{7:F1}/H{8:F1}/F{9:F1}/G{10:F1}mm, {11} column(s)",
                PageSetup.PaperType, PageSetup.EffectiveWidthMm, PageSetup.EffectiveHeightMm,
                PageSetup.IsLandscape ? "landscape" : "portrait",
                PageSetup.MarginTopMm, PageSetup.MarginBottomMm, PageSetup.MarginLeftMm, PageSetup.MarginRightMm,
                PageSetup.MarginHeaderMm, PageSetup.MarginFooterMm, PageSetup.MarginGutterMm,
                PageSetup.ColumnCount);
            if (!string.IsNullOrEmpty(PageSetup.HeaderText))
                sb.AppendFormat(", header=\"{0}\"", PageSetup.HeaderText);
            if (!string.IsNullOrEmpty(PageSetup.FooterText))
                sb.AppendFormat(", footer=\"{0}\"", PageSetup.FooterText);
            if (PageSetup.PageNumberPos != HwpPageNumberPosition.None)
                sb.AppendFormat(", pageNumber={0}", PageSetup.PageNumberPos);
            sb.AppendLine("]");

            var tables = GetDocumentTablesSnapshot();
            if (tables.Count > 0)
            {
                foreach (var t in tables)
                {
                    int cols = t.Rows.Max(r => r.Length);
                    sb.AppendFormat("[Table #{0} ({1}x{2}, {3} empty cell(s))]{4}", t.Index, t.Rows.Count, cols, t.EmptyCellCount, Environment.NewLine);
                    foreach (var row in t.Rows)
                    {
                        string[] cells = row.Select(c => string.IsNullOrEmpty(c) ? "(empty)" : c).ToArray();
                        sb.AppendLine("| " + string.Join(" | ", cells) + " |");
                    }
                    sb.AppendLine();
                }
            }

            var paraLines = new List<string>();
            foreach (var b in Blocks)
            {
                if (b.Kind == StandaloneBlockKind.Paragraph && !string.IsNullOrEmpty(b.Text))
                {
                    paraLines.Add(b.Text);
                }
            }
            if (paraLines.Count > 0)
            {
                if (tables.Count > 0) sb.AppendLine("[Body Paragraphs]");
                sb.AppendLine(string.Join(Environment.NewLine, paraLines.ToArray()));
            }

            if (Footnotes.Count > 0)
            {
                sb.AppendLine("[Footnotes]");
                foreach (var fn in Footnotes)
                {
                    sb.AppendFormat("{0}) [{1}] {2}{3}", fn.Number, fn.NoteType, fn.Text, Environment.NewLine);
                }
            }
            return sb.ToString().Trim();
        }

        public string ToMarkdown()
        {
            var sb = new StringBuilder();
            foreach (var b in Blocks)
            {
                if (b.Kind == StandaloneBlockKind.Paragraph)
                {
                    if (!string.IsNullOrEmpty(b.Text))
                    {
                        if (b.IsHeading || b.OutlineLevel > 0)
                        {
                            int lvl = Math.Max(1, Math.Min(6, b.OutlineLevel > 0 ? b.OutlineLevel : 2));
                            sb.AppendLine(new string('#', lvl) + " " + b.Text);
                        }
                        else
                        {
                            sb.AppendLine(b.Text);
                        }
                    }
                    else
                    {
                        sb.AppendLine();
                    }
                }
                else if (b.Kind == StandaloneBlockKind.PageBreak)
                {
                    sb.AppendLine("\n---\n");
                }
                else if (b.Kind == StandaloneBlockKind.Table && b.Rows != null && b.Rows.Count > 0)
                {
                    if (!string.IsNullOrEmpty(b.TableCaption))
                        sb.AppendLine("*" + b.TableCaption + "*");
                    int cols = b.Rows.Max(r => r.Length);
                    for (int r = 0; r < b.Rows.Count; r++)
                    {
                        var row = b.Rows[r];
                        sb.AppendLine("| " + string.Join(" | ", row.Select(c => (c ?? "").Replace("|", "\\|")).ToArray()) + " |");
                        if (r == 0)
                        {
                            sb.AppendLine("| " + string.Join(" | ", Enumerable.Repeat("---", cols).ToArray()) + " |");
                        }
                    }
                    sb.AppendLine();
                }
            }
            if (Footnotes.Count > 0)
            {
                sb.AppendLine();
                foreach (var fn in Footnotes)
                {
                    sb.AppendFormat("[^{0}]: {1}{2}", fn.Number, fn.Text, Environment.NewLine);
                }
            }
            return sb.ToString().Trim();
        }

        public string ToJson()
        {
            var sb = new StringBuilder();
            sb.Append("{\"title\":\"").Append(EscapeJson(Title)).Append("\",");
            sb.Append("\"pageSetup\":{");
            sb.AppendFormat(CultureInfo.InvariantCulture,
                "\"paperType\":\"{0}\",\"widthMm\":{1:F1},\"heightMm\":{2:F1},\"landscape\":{3},\"topMm\":{4:F1},\"bottomMm\":{5:F1},\"leftMm\":{6:F1},\"rightMm\":{7:F1},\"headerMm\":{8:F1},\"footerMm\":{9:F1},\"gutterMm\":{10:F1},\"columns\":{11},\"headerText\":\"{12}\",\"footerText\":\"{13}\",\"pageNumberPos\":\"{14}\"",
                EscapeJson(PageSetup.PaperType), PageSetup.EffectiveWidthMm, PageSetup.EffectiveHeightMm,
                PageSetup.IsLandscape ? "true" : "false",
                PageSetup.MarginTopMm, PageSetup.MarginBottomMm, PageSetup.MarginLeftMm, PageSetup.MarginRightMm,
                PageSetup.MarginHeaderMm, PageSetup.MarginFooterMm, PageSetup.MarginGutterMm,
                PageSetup.ColumnCount, EscapeJson(PageSetup.HeaderText), EscapeJson(PageSetup.FooterText),
                PageSetup.PageNumberPos);
            sb.Append("},\"blocks\":[");
            for (int i = 0; i < Blocks.Count; i++)
            {
                var b = Blocks[i];
                if (i > 0) sb.Append(",");
                if (b.Kind == StandaloneBlockKind.Paragraph)
                {
                    var stDef = Styles.FirstOrDefault(s => s.Name == b.StyleName || s.EngName == b.StyleName);
                    string styleOut = (stDef != null && !string.IsNullOrEmpty(stDef.EngName)) ? stDef.EngName : b.StyleName;
                    sb.AppendFormat(CultureInfo.InvariantCulture,
                        "{{\"kind\":\"paragraph\",\"style\":\"{0}\",\"font\":\"{1}\",\"sizePt\":{2:F1},\"bold\":{3},\"align\":\"{4}\",\"text\":\"{5}\"}}",
                        EscapeJson(styleOut), EscapeJson(b.FontFamily), b.FontSizePt,
                        b.Bold ? "true" : "false", EscapeJson(b.Alignment), EscapeJson(b.Text ?? ""));
                }
                else if (b.Kind == StandaloneBlockKind.PageBreak)
                {
                    sb.Append("{\"kind\":\"pageBreak\"}");
                }
                else if (b.Kind == StandaloneBlockKind.Table && b.Rows != null)
                {
                    sb.Append("{\"kind\":\"table\",\"caption\":\"").Append(EscapeJson(b.TableCaption ?? "")).Append("\",\"rows\":[");
                    for (int r = 0; r < b.Rows.Count; r++)
                    {
                        if (r > 0) sb.Append(",");
                        sb.Append("[");
                        var row = b.Rows[r] ?? new string[0];
                        for (int c = 0; c < row.Length; c++)
                        {
                            if (c > 0) sb.Append(",");
                            sb.Append("\"").Append(EscapeJson(row[c] ?? "")).Append("\"");
                        }
                        sb.Append("]");
                    }
                    sb.Append("]}");
                }
            }
            sb.Append("],\"footnotes\":[");
            for (int i = 0; i < Footnotes.Count; i++)
            {
                if (i > 0) sb.Append(",");
                sb.AppendFormat("{{\"number\":{0},\"type\":\"{1}\",\"text\":\"{2}\"}}",
                    Footnotes[i].Number, EscapeJson(Footnotes[i].NoteType), EscapeJson(Footnotes[i].Text));
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private static string EscapeJson(string s)
        {
            return HwpJsonEscape.Escape(s);
        }

        public List<HmlTableInfo> GetDocumentTablesSnapshot()
        {
            var list = new List<HmlTableInfo>();
            int idx = 1;
            foreach (var b in Blocks)
            {
                if (b.Kind == StandaloneBlockKind.Table && b.Rows != null && b.Rows.Count > 0)
                {
                    b.SyncRowsFromCellGrid();
                    var info = new HmlTableInfo
                    {
                        Index = idx++,
                        Rows = new List<string[]>(),
                        FirstNonEmptyCell = null,
                        EmptyCellCount = 0
                    };
                    foreach (var r in b.Rows)
                    {
                        var copy = new string[r.Length];
                        for (int c = 0; c < r.Length; c++)
                        {
                            string val = (r[c] ?? "").Trim();
                            copy[c] = val;
                            if (string.IsNullOrEmpty(val)) info.EmptyCellCount++;
                            else if (info.FirstNonEmptyCell == null) info.FirstNonEmptyCell = val;
                        }
                        info.Rows.Add(copy);
                    }
                    list.Add(info);
                }
            }
            return list;
        }

        public bool InsertTextAtCursor(string text, out string errorMsg, string targetHint, string promptToClean, bool hadSelectionBefore)
        {
            errorMsg = null;
            if (string.IsNullOrEmpty(text))
            {
                errorMsg = "Text to insert is empty.";
                return false;
            }
            PushUndoSnapshot();

            if (!string.IsNullOrEmpty(promptToClean))
            {
                RemoveAccidentalPromptParagraph(promptToClean);
            }

            if (hadSelectionBefore && !string.IsNullOrEmpty(SelectedText))
            {
                string err;
                if (ReplaceTextInDocument(SelectedText, text, out err))
                {
                    SelectedText = null;
                    return true;
                }
            }

            string[] lines = text.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');

            XElement reuseEmptyPEl = null;
            if (Blocks.Count == 1 && Blocks[0].Kind == StandaloneBlockKind.Paragraph && string.IsNullOrEmpty(Blocks[0].Text))
            {
                if (HasLosslessHwpxDom && Blocks[0].SourceElement != null &&
                    _hwpxSectionDocs.Values.Sum(d => d.Root != null ? d.Root.Elements(HpNs + "p").Count() : 0) == 1 &&
                    !Blocks[0].SourceElement.Descendants(HpNs + "rect").Any() &&
                    !Blocks[0].SourceElement.Descendants(HpNs + "pic").Any())
                {
                    reuseEmptyPEl = Blocks[0].SourceElement;
                }
                Blocks.Clear();
            }

            int insertIdx = Blocks.Count;
            XElement anchorPEl = null;
            if (!string.IsNullOrEmpty(targetHint) && targetHint.StartsWith("after:", StringComparison.OrdinalIgnoreCase))
            {
                string anchor = targetHint.Substring(6).Trim();
                if (!string.IsNullOrEmpty(anchor))
                {
                    for (int i = 0; i < Blocks.Count; i++)
                    {
                        if (Blocks[i].Kind == StandaloneBlockKind.Paragraph &&
                            (Blocks[i].Text ?? "").IndexOf(anchor, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            insertIdx = i + 1;
                            anchorPEl = Blocks[i].SourceElement;
                            break;
                        }
                    }
                }
            }

            var addedBlocks = new List<StandaloneDocBlock>(lines.Length);
            foreach (string line in lines)
            {
                var paraBlk = StandaloneDocBlock.CreateParagraph(line);
                Blocks.Insert(insertIdx++, paraBlk);
                addedBlocks.Add(paraBlk);
            }
            XmlInsertParagraphs(addedBlocks, anchorPEl, reuseEmptyPEl);
            NotifyChanged();
            return true;
        }

        private void RemoveAccidentalPromptParagraph(string prompt)
        {
            string trimmed = (prompt ?? "").Trim();
            if (trimmed.Length < 4) return;
            for (int i = Blocks.Count - 1; i >= 0; i--)
            {
                if (Blocks[i].Kind == StandaloneBlockKind.Paragraph &&
                    string.Equals((Blocks[i].Text ?? "").Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    Blocks.RemoveAt(i);
                }
            }
        }

        private static string NormalizeSearchText(string text)
        {
            return (text ?? "").Replace("\r\n", "\n").Replace("\r", "\n");
        }

        public int CountTextOccurrencesInDocument(string searchText)
        {
            if (string.IsNullOrEmpty(searchText)) return 0;
            string normSearch = NormalizeSearchText(searchText);
            if (string.IsNullOrEmpty(normSearch)) return 0;

            int count = 0;
            foreach (var b in Blocks)
            {
                if (b.Kind == StandaloneBlockKind.Paragraph && !string.IsNullOrEmpty(b.Text))
                {
                    count += CountInString(b.Text, normSearch);
                }
                else if (b.Kind == StandaloneBlockKind.Table && b.Rows != null)
                {
                    b.SyncRowsFromCellGrid();
                    foreach (var r in b.Rows)
                    {
                        for (int c = 0; c < r.Length; c++)
                        {
                            if (!string.IsNullOrEmpty(r[c]))
                                count += CountInString(r[c], normSearch);
                        }
                    }
                }
            }
            return count;
        }

        private static int CountInString(string source, string target)
        {
            if (string.IsNullOrEmpty(target)) return 0;
            string normSrc = NormalizeSearchText(source);
            int cnt = 0;
            int idx = 0;
            while ((idx = normSrc.IndexOf(target, idx, StringComparison.Ordinal)) >= 0)
            {
                cnt++;
                idx += target.Length;
            }
            return cnt;
        }

        public bool ReplaceTextInDocument(string oldText, string newText, out string errorMsg)
        {
            int ignoredCount;
            return ReplaceTextInDocument(oldText, newText, out ignoredCount, out errorMsg);
        }

        public bool ReplaceTextInDocument(string oldText, string newText, out int replacedCount, out string errorMsg)
        {
            replacedCount = 0;
            errorMsg = null;
            if (string.IsNullOrEmpty(oldText))
            {
                errorMsg = "Search text (--old) is empty.";
                return false;
            }
            string normOld = NormalizeSearchText(oldText);
            string rep = NormalizeSearchText(newText);
            PushUndoSnapshot();
            int xmlReplaced = 0;
            if (HasLosslessHwpxDom)
            {
                xmlReplaced = XmlReplaceText(normOld, rep);
                if (xmlReplaced <= 0)
                {
                    errorMsg = "Target text was not found in the document.";
                    return false;
                }
            }
            int modelFound = 0;
            foreach (var b in Blocks)
            {
                if (b.Kind == StandaloneBlockKind.Paragraph && !string.IsNullOrEmpty(b.Text))
                {
                    string normPara = NormalizeSearchText(b.Text);
                    if (normPara.Contains(normOld))
                    {
                        modelFound += CountInString(normPara, normOld);
                        b.Text = normPara.Replace(normOld, rep);
                    }
                }
                else if (b.Kind == StandaloneBlockKind.Table)
                {
                    b.EnsureCellGrid();
                    for (int r = 0; r < b.CellGrid.Count; r++)
                    {
                        for (int c = 0; c < b.CellGrid[r].Count; c++)
                        {
                            string cellTxt = NormalizeSearchText(b.CellGrid[r][c].Text);
                            if (!string.IsNullOrEmpty(cellTxt) && cellTxt.Contains(normOld))
                            {
                                modelFound += CountInString(cellTxt, normOld);
                                b.CellGrid[r][c].Text = cellTxt.Replace(normOld, rep);
                            }
                        }
                    }
                    b.SyncRowsFromCellGrid();
                }
            }
            if (!HasLosslessHwpxDom && modelFound <= 0)
            {
                errorMsg = "Target text was not found in the document.";
                return false;
            }
            replacedCount = HasLosslessHwpxDom ? xmlReplaced : modelFound;
            NotifyChanged();
            return true;
        }

        public bool CreateOrFillTableFromRows(List<string[]> rows, out string errorMsg, string targetHint, string promptToClean)
        {
            errorMsg = null;
            if (rows == null || rows.Count == 0)
            {
                errorMsg = "Table row data is empty.";
                return false;
            }
            PushUndoSnapshot();
            if (!string.IsNullOrEmpty(promptToClean))
            {
                RemoveAccidentalPromptParagraph(promptToClean);
            }

            int colCount = rows.Max(r => r != null ? r.Length : 0);
            if (colCount <= 0)
            {
                errorMsg = "Table column count is 0.";
                return false;
            }

            bool forceNew = !string.IsNullOrEmpty(targetHint) && targetHint.Equals("new_table", StringComparison.OrdinalIgnoreCase);
            if (!forceNew)
            {
                StandaloneDocBlock matchedBlock = FindMatchingTableBlock(rows, colCount, targetHint);
                if (matchedBlock != null)
                {
                    var normalized = StandaloneDocBlock.CreateTable(rows, matchedBlock.TableStylePreset);
                    matchedBlock.Rows = normalized.Rows;
                    matchedBlock.RebuildCellGridFromRows();
                    XmlAppendOrUpdateTable(matchedBlock, false, null);
                    NotifyChanged();
                    return true;
                }
            }

            XElement reuseEmptyPEl = null;
            if (Blocks.Count == 1 && Blocks[0].Kind == StandaloneBlockKind.Paragraph && string.IsNullOrEmpty(Blocks[0].Text))
            {
                if (HasLosslessHwpxDom && Blocks[0].SourceElement != null &&
                    _hwpxSectionDocs.Values.Sum(d => d.Root != null ? d.Root.Elements(HpNs + "p").Count() : 0) == 1 &&
                    !Blocks[0].SourceElement.Descendants(HpNs + "rect").Any() &&
                    !Blocks[0].SourceElement.Descendants(HpNs + "pic").Any())
                {
                    reuseEmptyPEl = Blocks[0].SourceElement;
                }
                Blocks.Clear();
            }

            var createdTbl = StandaloneDocBlock.CreateTable(rows);
            Blocks.Add(createdTbl);
            XmlAppendOrUpdateTable(createdTbl, true, reuseEmptyPEl);
            NotifyChanged();
            return true;
        }

        private StandaloneDocBlock FindMatchingTableBlock(List<string[]> newRows, int newCols, string targetHint)
        {
            string[] newHeader = newRows[0] ?? new string[0];
            foreach (var b in Blocks)
            {
                if (b.Kind != StandaloneBlockKind.Table || b.Rows == null || b.Rows.Count == 0) continue;
                int tblCols = b.Rows.Max(r => r.Length);
                string[] tblHeader = b.Rows[0];

                int headerMatches = 0;
                for (int c = 0; c < Math.Min(newHeader.Length, tblHeader.Length); c++)
                {
                    string a = (tblHeader[c] ?? "").Trim();
                    string n = (newHeader[c] ?? "").Trim();
                    if (!string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(n) &&
                        (string.Equals(a, n, StringComparison.OrdinalIgnoreCase) || a.Contains(n) || n.Contains(a)))
                    {
                        headerMatches++;
                    }
                }
                int emptyCells = b.Rows.Sum(r => r.Count(c => string.IsNullOrEmpty((c ?? "").Trim())));
                if (tblCols == newCols && (headerMatches >= 1 || emptyCells >= tblCols))
                {
                    return b;
                }
            }
            return null;
        }
    }
}
