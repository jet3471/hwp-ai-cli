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
        private static int RunSetTable(string[] args, bool jsonMode, bool forceMode)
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

        private static int RunMergeCells(string[] args, bool jsonMode, bool forceMode)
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

        private static int RunSplitCell(string[] args, bool jsonMode, bool forceMode)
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

        private static int RunStyleTable(string[] args, bool jsonMode, bool forceMode)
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

        private static int RunTableLayout(string[] args, bool jsonMode, bool forceMode)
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

        private static int RunCell(string[] args, bool jsonMode, bool forceMode)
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
    }
}
