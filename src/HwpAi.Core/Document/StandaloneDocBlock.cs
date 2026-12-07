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
    public class StandaloneDocBlock
    {
        public StandaloneBlockKind Kind { get; set; }
        public string Text { get; set; }
        public bool IsHeading { get; set; }

        public string StyleName { get; set; }
        public string FontFamily { get; set; }
        public double FontSizePt { get; set; }
        public int CharRatio { get; set; }
        public int CharSpacing { get; set; }
        public bool Bold { get; set; }
        public bool Italic { get; set; }
        public bool Underline { get; set; }
        public bool Strikeout { get; set; }
        public bool Superscript { get; set; }
        public bool Subscript { get; set; }
        public string TextColor { get; set; }
        public string ShadeColor { get; set; }

        public string Alignment { get; set; }
        public double LineSpacingPercent { get; set; }
        public double SpaceBeforePt { get; set; }
        public double SpaceAfterPt { get; set; }
        public double LeftIndentPt { get; set; }
        public double RightIndentPt { get; set; }
        public double FirstLineIndentPt { get; set; }
        public string NumberingType { get; set; }
        public int OutlineLevel { get; set; }
        public bool PageBreakBefore { get; set; }
        public bool ColumnBreakBefore { get; set; }

        public bool HasLeadingRectBox { get; set; }
        public List<StandaloneInlineRun> InlineRuns { get; set; }
        public List<int> LineSegTextPositions { get; set; }
        public List<int> LineSegHorzPositions { get; set; }
        public int FirstLineVertPos { get; set; }
        public int LastLineVertPos { get; set; }

        public List<string[]> Rows { get; set; }
        public List<List<StandaloneTableCell>> CellGrid { get; set; }
        public string TableCaption { get; set; }
        public string TableStylePreset { get; set; }
        public double TableWidthMm { get; set; }
        public double TableHorzOffsetMm { get; set; }
        public double TableVertOffsetMm { get; set; }
        public bool TableTreatAsChar { get; set; }
        public bool RepeatHeader { get; set; }
        // Whether the first row is saved as a header row (bold, header=1). Disabled for form tables.
        public bool FirstRowIsHeader { get; set; }
        // Column widths and row heights in mm. Empty or 0 uses equal body width and default height.
        public List<double> ColumnWidthsMm { get; set; }
        public List<double> RowHeightsMm { get; set; }
        // Table horizontal alignment: LEFT, CENTER, RIGHT
        public string TableHorzAlign { get; set; }
        // Fields inside the paragraph
        public List<StandaloneField> Fields { get; set; }
        internal XElement SourceElement { get; set; }

        public string ImagePath { get; set; }
        public byte[] ImageBytes { get; set; }
        public double ImageWidthMm { get; set; }
        public double ImageHeightMm { get; set; }
        public string ImageCaption { get; set; }

        // Inline / Paragraph-level Signature or Signature Request metadata
        public byte[] SignatureImageBytes { get; set; }
        public double SignatureWidthMm { get; set; }
        public string SignatureSignerName { get; set; }
        public bool IsSignatureRequest { get; set; }
        public string SignatureRequestRecipient { get; set; }
        public string SignatureRequestRole { get; set; }
        public string SignatureRequestNote { get; set; }

        public StandaloneDocBlock()
        {
            StyleName = "바탕글";
            FontFamily = "함초롬바탕";
            FontSizePt = 10.0;
            CharRatio = 100;
            CharSpacing = 0;
            TextColor = "#000000";
            ShadeColor = "none";
            Alignment = "JUSTIFY";
            LineSpacingPercent = 160.0;
            NumberingType = "NONE";
            TableStylePreset = "default";
            TableTreatAsChar = true;
            RepeatHeader = true;
            FirstRowIsHeader = true;
            ColumnWidthsMm = new List<double>();
            RowHeightsMm = new List<double>();
            TableHorzAlign = "CENTER";
            Fields = new List<StandaloneField>();
            FirstLineVertPos = -1;
            LastLineVertPos = -1;
            InlineRuns = new List<StandaloneInlineRun>();
            LineSegTextPositions = new List<int>();
            LineSegHorzPositions = new List<int>();
        }

        public void ApplyStyleDef(HwpStyleDef style)
        {
            if (style == null) return;
            StyleName = style.Name;
            FontFamily = style.FontFamily;
            FontSizePt = style.FontSizePt;
            Bold = style.Bold;
            Italic = style.Italic;
            TextColor = style.TextColor;
            Alignment = style.Alignment;
            LineSpacingPercent = style.LineSpacingPercent;
            LeftIndentPt = style.LeftIndentPt;
            SpaceBeforePt = style.SpaceBeforePt;
            SpaceAfterPt = style.SpaceAfterPt;
            OutlineLevel = style.OutlineLevel;
            IsHeading = style.OutlineLevel > 0;
            if (style.OutlineLevel > 0) NumberingType = "OUTLINE";
        }

        public static StandaloneDocBlock CreateParagraph(string text = "", bool isHeading = false)
        {
            var b = new StandaloneDocBlock
            {
                Kind = StandaloneBlockKind.Paragraph,
                Text = text ?? "",
                IsHeading = isHeading
            };
            if (isHeading)
            {
                b.StyleName = "바탕글";
                b.FontFamily = "함초롬돋움";
                b.FontSizePt = 14.0;
                b.Bold = true;
                b.SpaceBeforePt = 6.0;
                b.SpaceAfterPt = 3.0;
            }
            return b;
        }

        public static StandaloneDocBlock CreatePageBreak()
        {
            return new StandaloneDocBlock
            {
                Kind = StandaloneBlockKind.PageBreak,
                Text = ""
            };
        }

        public static StandaloneDocBlock CreateImage(string path, byte[] bytes, double widthMm = 120.0, double heightMm = 80.0, string caption = "")
        {
            return new StandaloneDocBlock
            {
                Kind = StandaloneBlockKind.Image,
                ImagePath = path,
                ImageBytes = bytes,
                ImageWidthMm = widthMm,
                ImageHeightMm = heightMm,
                ImageCaption = caption ?? "",
                Alignment = "CENTER"
            };
        }

        public static StandaloneDocBlock CreateTable(List<string[]> rows, string stylePreset = "default")
        {
            var cleanRows = new List<string[]>();
            int maxCols = 0;
            if (rows != null)
            {
                foreach (var r in rows)
                {
                    if (r != null && r.Length > maxCols) maxCols = r.Length;
                }
                if (maxCols == 0) maxCols = 1;
                foreach (var r in rows)
                {
                    var rowArr = new string[maxCols];
                    for (int c = 0; c < maxCols; c++)
                        rowArr[c] = (r != null && c < r.Length && r[c] != null) ? r[c] : "";
                    cleanRows.Add(rowArr);
                }
            }
            if (cleanRows.Count == 0)
            {
                cleanRows.Add(new[] { "항목", "내용" });
                cleanRows.Add(new[] { "", "" });
            }
            HwpSecurity.ValidateTableDimensions(cleanRows.Count, maxCols > 0 ? maxCols : 2);

            var block = new StandaloneDocBlock
            {
                Kind = StandaloneBlockKind.Table,
                Rows = cleanRows,
                TableStylePreset = stylePreset ?? "default"
            };
            block.RebuildCellGridFromRows();
            block.ApplyTableStylePreset(block.TableStylePreset);
            return block;
        }

        public void RebuildCellGridFromRows()
        {
            if (Rows == null || Rows.Count == 0)
            {
                Rows = new List<string[]> { new[] { "" } };
            }
            int rCnt = Rows.Count;
            int cCnt = Rows.Max(r => r != null ? r.Length : 1);
            if (cCnt <= 0) cCnt = 1;
            HwpSecurity.ValidateTableDimensions(rCnt, cCnt);

            var newGrid = new List<List<StandaloneTableCell>>();
            for (int r = 0; r < rCnt; r++)
            {
                var rowList = new List<StandaloneTableCell>();
                var rArr = Rows[r] ?? new string[0];
                for (int c = 0; c < cCnt; c++)
                {
                    StandaloneTableCell existing = (CellGrid != null && r < CellGrid.Count && c < CellGrid[r].Count)
                        ? CellGrid[r][c]
                        : null;
                    var cell = existing != null ? existing.Clone() : new StandaloneTableCell();
                    cell.Text = c < rArr.Length ? (rArr[c] ?? "") : "";
                    if (existing == null && r == 0)
                    {
                        cell.BackgroundColor = "#F0F4F9";
                        cell.Bold = true;
                    }
                    rowList.Add(cell);
                }
                newGrid.Add(rowList);
            }
            CellGrid = newGrid;
        }

        public void SyncRowsFromCellGrid()
        {
            if (CellGrid == null || CellGrid.Count == 0) return;
            int rCnt = CellGrid.Count;
            int cCnt = CellGrid.Max(r => r.Count);
            var newRows = new List<string[]>();
            for (int r = 0; r < rCnt; r++)
            {
                var arr = new string[cCnt];
                for (int c = 0; c < cCnt; c++)
                {
                    arr[c] = c < CellGrid[r].Count ? (CellGrid[r][c].Text ?? "") : "";
                }
                newRows.Add(arr);
            }
            Rows = newRows;
        }

        public void EnsureCellGrid()
        {
            if (CellGrid == null || CellGrid.Count == 0 || (Rows != null && CellGrid.Count != Rows.Count))
            {
                RebuildCellGridFromRows();
            }
        }

        public void ApplyTableStylePreset(string preset)
        {
            EnsureCellGrid();
            TableStylePreset = preset ?? "default";
            string p = TableStylePreset.ToLowerInvariant();
            for (int r = 0; r < CellGrid.Count; r++)
            {
                for (int c = 0; c < CellGrid[r].Count; c++)
                {
                    var cell = CellGrid[r][c];
                    cell.ClearSideBorders();
                    if (p == "official" || p == "공문서")
                    {
                        cell.BackgroundColor = r == 0 ? "#EAEAEA" : "#FFFFFF";
                        cell.TextColor = "#000000";
                        cell.Bold = (r == 0);
                        cell.FontFamily = "함초롬바탕";
                        cell.BorderColor = "#000000";
                        cell.BorderWidthMm = (r == 0) ? 0.4 : 0.12;
                    }
                    else if (p == "blue" || p == "청색")
                    {
                        cell.BackgroundColor = r == 0 ? "#1F4E79" : (r % 2 == 1 ? "#FFFFFF" : "#F2F7FC");
                        cell.TextColor = r == 0 ? "#FFFFFF" : "#000000";
                        cell.Bold = (r == 0);
                        cell.BorderColor = "#9BC2E6";
                        cell.BorderWidthMm = 0.15;
                    }
                    else if (p == "gray" || p == "회색")
                    {
                        cell.BackgroundColor = r == 0 ? "#444B54" : (r % 2 == 1 ? "#FFFFFF" : "#F6F8FA");
                        cell.TextColor = r == 0 ? "#FFFFFF" : "#111111";
                        cell.Bold = (r == 0);
                        cell.BorderColor = "#ADB5BD";
                        cell.BorderWidthMm = 0.15;
                    }
                    else if (p == "academic" || p == "학술")
                    {
                        cell.BackgroundColor = "#FFFFFF";
                        cell.TextColor = "#000000";
                        cell.Bold = (r == 0);
                        cell.BorderColor = "#000000";
                        cell.BorderWidthMm = (r == 0 || r == CellGrid.Count - 1) ? 0.4 : 0.12;
                    }
                    else
                    {
                        cell.BackgroundColor = r == 0 ? "#F0F4F9" : "#FFFFFF";
                        cell.TextColor = "#000000";
                        cell.Bold = (r == 0);
                        cell.BorderColor = "#6E7781";
                        cell.BorderWidthMm = 0.12;
                    }
                }
            }
        }

        public bool MergeCells(int r1, int c1, int r2, int c2)
        {
            EnsureCellGrid();
            int minR = Math.Max(0, Math.Min(r1, r2));
            int maxR = Math.Min(CellGrid.Count - 1, Math.Max(r1, r2));
            int colCnt = CellGrid[0].Count;
            int minC = Math.Max(0, Math.Min(c1, c2));
            int maxC = Math.Min(colCnt - 1, Math.Max(c1, c2));
            if (minR == maxR && minC == maxC) return false;

            var texts = new List<string>();
            for (int r = minR; r <= maxR; r++)
            {
                for (int c = minC; c <= maxC; c++)
                {
                    var cell = CellGrid[r][c];
                    if (!cell.IsMergedHidden && !string.IsNullOrWhiteSpace(cell.Text))
                        texts.Add(cell.Text.Trim());
                    if (r == minR && c == minC)
                    {
                        cell.RowSpan = maxR - minR + 1;
                        cell.ColSpan = maxC - minC + 1;
                        cell.IsMergedHidden = false;
                        cell.MergedMasterRow = -1;
                        cell.MergedMasterCol = -1;
                    }
                    else
                    {
                        cell.RowSpan = 1;
                        cell.ColSpan = 1;
                        cell.IsMergedHidden = true;
                        cell.MergedMasterRow = minR;
                        cell.MergedMasterCol = minC;
                        cell.Text = "";
                    }
                }
            }
            CellGrid[minR][minC].Text = string.Join(" ", texts.ToArray());
            SyncRowsFromCellGrid();
            return true;
        }

        public bool SplitCell(int row, int col, int splitRows, int splitCols)
        {
            EnsureCellGrid();
            if (row < 0 || row >= CellGrid.Count || col < 0 || col >= CellGrid[0].Count) return false;
            var target = CellGrid[row][col];
            if (target.IsMergedHidden && target.MergedMasterRow >= 0 && target.MergedMasterCol >= 0)
            {
                row = target.MergedMasterRow;
                col = target.MergedMasterCol;
                target = CellGrid[row][col];
            }

            if (target.RowSpan > 1 || target.ColSpan > 1)
            {
                int rEnd = Math.Min(CellGrid.Count - 1, row + target.RowSpan - 1);
                int cEnd = Math.Min(CellGrid[0].Count - 1, col + target.ColSpan - 1);
                target.RowSpan = 1;
                target.ColSpan = 1;
                for (int r = row; r <= rEnd; r++)
                {
                    for (int c = col; c <= cEnd; c++)
                    {
                        CellGrid[r][c].IsMergedHidden = false;
                        CellGrid[r][c].MergedMasterRow = -1;
                        CellGrid[r][c].MergedMasterCol = -1;
                        CellGrid[r][c].RowSpan = 1;
                        CellGrid[r][c].ColSpan = 1;
                    }
                }
                SyncRowsFromCellGrid();
                return true;
            }

            bool changed = false;
            if (splitRows > 1)
            {
                for (int k = 1; k < splitRows; k++)
                {
                    InsertRowAt(row + k);
                    changed = true;
                }
            }
            if (splitCols > 1)
            {
                for (int k = 1; k < splitCols; k++)
                {
                    InsertColumnAt(col + k);
                    changed = true;
                }
            }
            SyncRowsFromCellGrid();
            return changed;
        }

        public void InsertRowAt(int idx)
        {
            EnsureCellGrid();
            int cCnt = CellGrid[0].Count;
            int clamped = Math.Max(0, Math.Min(CellGrid.Count, idx));
            var newRow = new List<StandaloneTableCell>();
            for (int c = 0; c < cCnt; c++)
            {
                var proto = CellGrid[Math.Max(0, clamped - 1)][c].Clone();
                proto.Text = "";
                proto.RowSpan = 1;
                proto.ColSpan = 1;
                proto.IsMergedHidden = false;
                proto.Bold = false;
                proto.BackgroundColor = "#FFFFFF";
                newRow.Add(proto);
            }
            CellGrid.Insert(clamped, newRow);
            SyncRowsFromCellGrid();
        }

        public void InsertColumnAt(int idx)
        {
            EnsureCellGrid();
            int cCnt = CellGrid[0].Count;
            int clamped = Math.Max(0, Math.Min(cCnt, idx));
            for (int r = 0; r < CellGrid.Count; r++)
            {
                var proto = CellGrid[r][Math.Max(0, clamped - 1)].Clone();
                proto.Text = "";
                proto.RowSpan = 1;
                proto.ColSpan = 1;
                proto.IsMergedHidden = false;
                CellGrid[r].Insert(clamped, proto);
            }
            SyncRowsFromCellGrid();
        }

        public void DeleteRowAt(int idx)
        {
            EnsureCellGrid();
            if (CellGrid.Count <= 1) return;
            int clamped = Math.Max(0, Math.Min(CellGrid.Count - 1, idx));
            CellGrid.RemoveAt(clamped);
            SyncRowsFromCellGrid();
        }

        public void DeleteColumnAt(int idx)
        {
            EnsureCellGrid();
            if (CellGrid[0].Count <= 1) return;
            int clamped = Math.Max(0, Math.Min(CellGrid[0].Count - 1, idx));
            for (int r = 0; r < CellGrid.Count; r++)
            {
                CellGrid[r].RemoveAt(clamped);
            }
            SyncRowsFromCellGrid();
        }

        public void ApplyFormulaRow(bool isAverage)
        {
            EnsureCellGrid();
            int rCnt = CellGrid.Count;
            int cCnt = CellGrid[0].Count;
            if (rCnt < 2) return;

            string label = isAverage ? "평균" : "합계";
            int targetRow = rCnt - 1;
            string firstCell = (CellGrid[targetRow][0].Text ?? "").Trim();
            if (!firstCell.Equals("합계") && !firstCell.Equals("평균") && !string.IsNullOrEmpty(firstCell))
            {
                InsertRowAt(rCnt);
                targetRow = CellGrid.Count - 1;
            }
            CellGrid[targetRow][0].Text = label;
            CellGrid[targetRow][0].Bold = true;
            CellGrid[targetRow][0].BackgroundColor = "#F0F4F9";

            for (int c = 1; c < cCnt; c++)
            {
                double sum = 0;
                int count = 0;
                for (int r = 0; r < targetRow; r++)
                {
                    string raw = (CellGrid[r][c].Text ?? "").Replace(",", "").Replace("원", "").Replace("%", "").Trim();
                    double v;
                    if (double.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out v))
                    {
                        sum += v;
                        count++;
                    }
                }
                if (count > 0)
                {
                    double val = isAverage ? (sum / count) : sum;
                    CellGrid[targetRow][c].Text = (Math.Abs(val - Math.Round(val)) < 0.001)
                        ? ((long)Math.Round(val)).ToString("N0")
                        : val.ToString("N2");
                    CellGrid[targetRow][c].Bold = true;
                    CellGrid[targetRow][c].BackgroundColor = "#F0F4F9";
                }
            }
            SyncRowsFromCellGrid();
        }
    }
}
