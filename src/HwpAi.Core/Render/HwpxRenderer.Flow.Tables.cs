using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using HwpAiAssistant.Layout;
using SkiaSharp;

namespace HwpAiAssistant.Render
{
    public static partial class HwpxRenderer
    {
        private sealed partial class Flow
        {
            private sealed class TableGeom
            {
                public List<int> Cols = new List<int>();
                public List<int> Rows = new List<int>();
                public List<XElement> Cells = new List<XElement>();
            }

            private readonly Dictionary<XElement, TableGeom> _geom = new Dictionary<XElement, TableGeom>();

            private List<int> TableGrid(XElement tbl, int depth = 0) { return TableLayout(tbl, depth).Cols; }

            private static int[] CellMargins(XElement tbl, XElement tc)
            {
                var m = X.Str(tc, "hasMargin", "0") == "1" ? X.Kid(tc, "cellMargin") : (X.Kid(tbl, "inMargin") ?? X.Kid(tc, "cellMargin"));
                return new[] { X.Int(m, "left", 510), X.Int(m, "right", 510), X.Int(m, "top", 141), X.Int(m, "bottom", 141) };
            }

            private TableGeom TableLayout(XElement tbl, int depth = 0)
            {
                if (depth > HwpSecurity.MaxNestingDepth)
                    throw new InvalidDataException("Document nesting exceeds maximum allowed depth.");
                TableGeom g;
                if (_geom.TryGetValue(tbl, out g)) return g;
                g = new TableGeom();
                int colCnt = Math.Max(1, X.Int(tbl, "colCnt", 1));
                var trList = X.Kids(tbl, "tr").ToList();
                if (trList.Count > HwpSecurity.MaxTableRows)
                    throw new InvalidDataException("Table row count exceeds maximum allowed limit.");
                var cells = trList.SelectMany(tr => X.Kids(tr, "tc")).ToList();
                if (cells.Count > HwpSecurity.MaxTableCells)
                    throw new InvalidDataException("Table cell count exceeds maximum allowed limit.");
                g.Cells = cells;
                int rowCnt = Math.Max(trList.Count, X.Int(tbl, "rowCnt", 1));
                HwpSecurity.ValidateTableDimensions(rowCnt, colCnt);
                foreach (var tc in cells)
                {
                    var addr = X.Kid(tc, "cellAddr");
                    var span = X.Kid(tc, "cellSpan");
                    int c0 = Math.Max(0, X.Int(addr, "colAddr"));
                    int r0 = Math.Max(0, X.Int(addr, "rowAddr"));
                    int cs = Math.Max(1, Math.Min(HwpSecurity.MaxTableCols, X.Int(span, "colSpan", 1)));
                    int rs = Math.Max(1, Math.Min(HwpSecurity.MaxTableRows, X.Int(span, "rowSpan", 1)));
                    long cEnd = (long)c0 + cs;
                    long rEnd = (long)r0 + rs;
                    if (cEnd > HwpSecurity.MaxTableCols || rEnd > HwpSecurity.MaxTableRows)
                        throw new InvalidDataException("Table cell address/span exceeds maximum allowed dimensions.");
                    colCnt = Math.Max(colCnt, (int)cEnd);
                    rowCnt = Math.Max(rowCnt, (int)rEnd);
                }
                HwpSecurity.ValidateTableDimensions(rowCnt, colCnt);
                var cols = new int?[colCnt];
                foreach (var tc in cells.Where(tc => X.Int(X.Kid(tc, "cellSpan"), "colSpan", 1) == 1))
                {
                    int c = X.Int(X.Kid(tc, "cellAddr"), "colAddr");
                    if (c >= 0 && c < colCnt && !cols[c].HasValue) cols[c] = Math.Max(0, X.Int(X.Kid(tc, "cellSz"), "width"));
                }
                // columns only covered by merged cells get the remaining width of those cells
                foreach (var tc in cells.OrderBy(tc => X.Int(X.Kid(tc, "cellSpan"), "colSpan", 1)))
                {
                    int c0 = Math.Max(0, X.Int(X.Kid(tc, "cellAddr"), "colAddr"));
                    int cs = Math.Max(1, Math.Min(HwpSecurity.MaxTableCols, X.Int(X.Kid(tc, "cellSpan"), "colSpan", 1)));
                    if (cs <= 1) continue;
                    long known = 0;
                    int unknown = 0;
                    int cLim = (int)Math.Min(colCnt, (long)c0 + cs);
                    for (int c = c0; c < cLim; c++) { if (cols[c].HasValue) known += cols[c].Value; else unknown++; }
                    if (unknown == 0) continue;
                    int each = (int)Math.Max(0L, Math.Min(int.MaxValue, ((long)X.Int(X.Kid(tc, "cellSz"), "width") - known) / unknown));
                    for (int c = c0; c < cLim; c++) if (!cols[c].HasValue) cols[c] = each;
                }
                g.Cols = cols.Select(c => c ?? 0).ToList();
                // row heights: the larger of the stored cell height and its content
                var rows = new int[rowCnt];
                var spans = new List<int[]>();
                foreach (var tc in cells)
                {
                    var addr = X.Kid(tc, "cellAddr");
                    var span = X.Kid(tc, "cellSpan");
                    int r0 = X.Int(addr, "rowAddr"), rs = Math.Max(1, Math.Min(HwpSecurity.MaxTableRows, X.Int(span, "rowSpan", 1)));
                    int c0 = Math.Max(0, X.Int(addr, "colAddr")), cs = Math.Max(1, Math.Min(HwpSecurity.MaxTableCols, X.Int(span, "colSpan", 1)));
                    var m = CellMargins(tbl, tc);
                    long wL = 0;
                    int cLim = (int)Math.Min(colCnt, (long)c0 + cs);
                    for (int c = c0; c < cLim; c++) wL += g.Cols[c];
                    int w = (int)Math.Min(int.MaxValue, wL);
                    if (w <= 0) w = X.Int(X.Kid(tc, "cellSz"), "width");
                    var sub = X.Kid(tc, "subList");
                    int content = sub != null ? SubListHeight(sub, w - m[0] - m[1], depth + 1) + m[2] + m[3] : 0;
                    int h = Math.Max(0, Math.Max(X.Int(X.Kid(tc, "cellSz"), "height"), content));
                    if (r0 < 0 || r0 >= rowCnt) continue;
                    if (rs == 1) rows[r0] = Math.Max(rows[r0], h);
                    else spans.Add(new[] { r0, rs, h });
                }
                foreach (var sp in spans)
                {
                    int a = sp[0], b = (int)Math.Min(rowCnt, (long)a + sp[1]);
                    long sum = 0;
                    for (int i = a; i < b; i++) sum += rows[i];
                    if (sp[2] > sum && b > a) rows[b - 1] = (int)Math.Min(int.MaxValue, (long)rows[b - 1] + (sp[2] - sum));
                }
                g.Rows = rows.ToList();
                _geom[tbl] = g;
                return g;
            }

            /// <summary>One row (or the part of a row) drawn on the current page.</summary>
            private sealed class Slice
            {
                public int Row, Height;
                public Dictionary<XElement, int[]> Windows;   // cell -> [from, to] content range when the row is split
            }

            private static int HeaderRows(XElement tbl, TableGeom g)
            {
                if (X.Str(tbl, "repeatHeader", "0") != "1") return 0;
                int n = 0;
                foreach (var tr in X.Kids(tbl, "tr"))
                {
                    var cells = X.Kids(tr, "tc").ToList();
                    if (cells.Count == 0 || cells.Any(c => X.Str(c, "header", "0") != "1")) break;
                    n++;
                }
                return Math.Min(n, g.Rows.Count - 1);
            }

            private static bool RowHasSpan(TableGeom g, int r)
            {
                foreach (var tc in g.Cells)
                {
                    int rr = X.Int(X.Kid(tc, "cellAddr"), "rowAddr"), rs = Math.Max(1, Math.Min(HwpSecurity.MaxTableRows, X.Int(X.Kid(tc, "cellSpan"), "rowSpan", 1)));
                    if (rs > 1 && r >= rr && r < (long)rr + rs) return true;
                }
                return false;
            }

            private static IEnumerable<XElement> RowCells(TableGeom g, int r)
            {
                return g.Cells.Where(tc => X.Int(X.Kid(tc, "cellAddr"), "rowAddr") == r);
            }

            private static int CellInnerWidth(XElement tbl, TableGeom g, XElement tc)
            {
                int cc = X.Int(X.Kid(tc, "cellAddr"), "colAddr"), cs = Math.Max(1, Math.Min(HwpSecurity.MaxTableCols, X.Int(X.Kid(tc, "cellSpan"), "colSpan", 1)));
                int w = 0;
                int cEnd = (int)Math.Min(g.Cols.Count, (long)cc + cs);
                for (int c = Math.Max(0, cc); c < cEnd; c++) w += g.Cols[c];
                var m = CellMargins(tbl, tc);
                return w - m[0] - m[1];
            }

            /// <summary>
            /// Draw a table in the body flow starting at body-relative y. Rows that do not fit move to the next page;
            /// with pageBreak="CELL" a row is split inside its cells at line boundaries, and header rows repeat
            /// on following pages when the table asks for it (repeatHeader="1").
            /// </summary>
            private int _flowLastStartY;   // body-relative y where the last DrawTableFlow table began on its final page

            private void DrawTableFlow(XElement tbl, int x, int y)
            {
                var g = TableLayout(tbl);
                _y = y;
                _flowLastStartY = y;
                int dx = x - ColX;   // keep the table's offset inside its column when it moves on
                bool splitCells = X.Str(tbl, "pageBreak", "CELL") == "CELL";
                int header = HeaderRows(tbl, g);
                var from = new Dictionary<XElement, int>();   // content already drawn of the row being continued
                int used = 0;                                   // height of that row already drawn on earlier pages
                bool continuing = false, firstChunk = true;
                int r = 0;
                int iterations = 0;
                while (r < g.Rows.Count)
                {
                    if (++iterations > HwpSecurity.MaxPages * 2)
                        throw new InvalidDataException("Table pagination exceeded maximum page iterations.");
                    int prevR = r;
                    long prevFromSum = 0;
                    foreach (int fv in from.Values) prevFromSum += fv;

                    var slices = new List<Slice>();
                    int acc = 0;
                    if (!firstChunk && header > 0 && r >= header)
                        for (int hr = 0; hr < header; hr++) { slices.Add(new Slice { Row = hr, Height = g.Rows[hr] }); acc += g.Rows[hr]; }
                    int bodyStart = slices.Count;
                    while (r < g.Rows.Count)
                    {
                        int rh = continuing ? RemainingRowHeight(tbl, g, r, from, used) : g.Rows[r];
                        if (_y + acc + rh <= _bh)
                        {
                            slices.Add(continuing ? ContinuedSlice(g, r, from, rh) : new Slice { Row = r, Height = rh });
                            acc += rh; r++; continuing = false; from.Clear(); used = 0;
                            continue;
                        }
                        int avail = _bh - _y - acc;
                        if (splitCells && !RowHasSpan(g, r) && avail >= 1400)
                        {
                            var sl = SplitSlice(tbl, g, r, from, avail);
                            if (sl != null)
                            {
                                slices.Add(sl);
                                acc += avail; used += avail; continuing = true;
                                break;
                            }
                        }
                        if (slices.Count == bodyStart && _y == 0)
                        {
                            // a row that cannot be split and is taller than a page: draw it on its own page (clipped)
                            slices.Add(continuing ? ContinuedSlice(g, r, from, rh) : new Slice { Row = r, Height = rh });
                            acc += rh; r++; continuing = false; from.Clear(); used = 0;
                        }
                        break;
                    }
                    if (slices.Count > bodyStart)
                    {
                        DrawSlices(tbl, g, slices, ColX + dx, _bodyY + _y, _page);
                        _y += acc;
                    }
                    firstChunk = false;
                    if (r < g.Rows.Count)
                    {
                        long curFromSum = 0;
                        foreach (int fv in from.Values) curFromSum += fv;
                        if (r == prevR && (!continuing || curFromSum <= prevFromSum) && _y == 0)
                        {
                            // Force forward progress if a row cannot split or advance
                            r++;
                            continuing = false;
                            from.Clear();
                            used = 0;
                            if (r >= g.Rows.Count) break;
                        }
                        NextColumnOrPage();
                        _flowLastStartY = 0;
                    }
                }
                _y += Om(tbl, "bottom");
            }

            private int RemainingRowHeight(XElement tbl, TableGeom g, int r, Dictionary<XElement, int> from, int used)
            {
                int best = 0;
                foreach (var tc in RowCells(g, r))
                {
                    var sub = X.Kid(tc, "subList");
                    var m = CellMargins(tbl, tc);
                    int content = 0, f;
                    if (sub != null) LayoutSubList(sub, CellInnerWidth(tbl, g, tc), out content, 1);
                    from.TryGetValue(tc, out f);
                    best = Math.Max(best, Math.Max(0, content - f) + m[2] + m[3]);
                }
                return Math.Max(best, g.Rows[r] - used);
            }

            private static Slice ContinuedSlice(TableGeom g, int r, Dictionary<XElement, int> from, int h)
            {
                var sl = new Slice { Row = r, Height = h, Windows = new Dictionary<XElement, int[]>() };
                foreach (var tc in RowCells(g, r))
                {
                    int f;
                    from.TryGetValue(tc, out f);
                    sl.Windows[tc] = new[] { f, int.MaxValue };
                }
                return sl;
            }

            /// <summary>Split row r so its first part fills avail; null when no cell has a line that fits.</summary>
            private Slice SplitSlice(XElement tbl, TableGeom g, int r, Dictionary<XElement, int> from, int avail)
            {
                var sl = new Slice { Row = r, Height = avail, Windows = new Dictionary<XElement, int[]>() };
                var next = new Dictionary<XElement, int>();
                bool any = false;
                foreach (var tc in RowCells(g, r))
                {
                    var sub = X.Kid(tc, "subList");
                    var m = CellMargins(tbl, tc);
                    int f;
                    from.TryGetValue(tc, out f);
                    if (sub == null) { sl.Windows[tc] = new[] { f, f }; next[tc] = f; continue; }
                    int content;
                    var items = LayoutSubList(sub, CellInnerWidth(tbl, g, tc), out content, 1);
                    int cut = NextCut(items, f, avail - m[2] - m[3]);
                    int nextPos = cut == int.MaxValue ? content : cut;
                    if (nextPos > f) any = true;
                    sl.Windows[tc] = new[] { f, cut };
                    next[tc] = nextPos;
                }
                if (!any) return null;
                from.Clear();
                foreach (var kv in next) from[kv.Key] = kv.Value;
                return sl;
            }

            /// <summary>Content position where the part of a cell that fits in avail ends (int.MaxValue: all of it fits).</summary>
            private static int NextCut(List<SubItem> items, int from, int avail)
            {
                foreach (var it in items.Where(i => !i.Float).OrderBy(i => i.Top))
                {
                    if (it.Top < from) continue;
                    if (it.Break && it.Top > from) return it.Top;   // the word processor split the cell here
                    if (it.Top + it.Height > from + avail) return it.Top;
                }
                return int.MaxValue;
            }

            private void DrawTableAt(XElement tbl, int x, int y, Page page, int depth = 0)
            {
                if (depth > HwpSecurity.MaxNestingDepth)
                    throw new InvalidDataException("Document nesting exceeds maximum allowed depth.");
                var g = TableLayout(tbl, depth);
                DrawSlices(tbl, g, Enumerable.Range(0, g.Rows.Count).Select(r => new Slice { Row = r, Height = g.Rows[r] }).ToList(), x, y, page, depth);
            }

            private void DrawSlices(XElement tbl, TableGeom g, List<Slice> slices, int x, int y, Page page, int depth = 0)
            {
                if (depth > HwpSecurity.MaxNestingDepth)
                    throw new InvalidDataException("Document nesting exceeds maximum allowed depth.");
                var colX = new int[g.Cols.Count + 1];
                for (int i = 0; i < g.Cols.Count; i++) colX[i + 1] = colX[i] + Math.Max(0, g.Cols[i]);
                var top = new Dictionary<int, int>();
                var height = new Dictionary<int, int>();
                int cy0 = 0;
                foreach (var sl in slices)
                {
                    if (!top.ContainsKey(sl.Row)) { top[sl.Row] = cy0; height[sl.Row] = sl.Height; }
                    cy0 += sl.Height;
                }
                var borders = new List<LineOp>();
                foreach (var sl in slices)
                {
                    foreach (var tc in g.Cells)
                    {
                        int rr = X.Int(X.Kid(tc, "cellAddr"), "rowAddr"), rs = Math.Max(1, Math.Min(HwpSecurity.MaxTableRows, X.Int(X.Kid(tc, "cellSpan"), "rowSpan", 1)));
                        int cc = X.Int(X.Kid(tc, "cellAddr"), "colAddr"), cs = Math.Max(1, Math.Min(HwpSecurity.MaxTableCols, X.Int(X.Kid(tc, "cellSpan"), "colSpan", 1)));
                        if (rr != sl.Row || cc < 0 || cc >= g.Cols.Count) continue;
                        int cEnd = (int)Math.Min(g.Cols.Count, (long)cc + cs);
                        float cx = x + colX[cc], cy = y + top[sl.Row];
                        float cw = colX[cEnd] - colX[cc];
                        float ch = 0;
                        long rEnd = Math.Min(g.Rows.Count, (long)rr + rs);
                        for (int k = rr; k < rEnd; k++)
                        {
                            int hh;
                            if (height.TryGetValue(k, out hh)) ch += hh;
                            else if (k > rr) break;
                        }
                        var bf = _d.Fill(X.Str(tc, "borderFillIDRef")) ?? _d.Fill(X.Str(tbl, "borderFillIDRef"));
                        if (bf != null && bf.Fill.HasValue) page.Ops.Add(new RectOp { X = cx, Y = cy, W = cw, H = ch, Color = bf.Fill.Value });
                        var sub = X.Kid(tc, "subList");
                        if (sub != null)
                        {
                            var m = CellMargins(tbl, tc);
                            int[] win = null;
                            if (sl.Windows != null) sl.Windows.TryGetValue(tc, out win);
                            DrawSubList(sub, (int)cx + m[0], (int)cy + m[2], (int)cw - m[0] - m[1], (int)ch - m[2] - m[3], page, 0,
                                win != null ? win[0] : 0, win != null ? win[1] : int.MaxValue, depth + 1);
                        }
                        if (bf != null)
                        {
                            AddBorder(borders, bf.Top, cx, cy, cx + cw, cy);
                            AddBorder(borders, bf.Bottom, cx, cy + ch, cx + cw, cy + ch);
                            AddBorder(borders, bf.Left, cx, cy, cx, cy + ch);
                            AddBorder(borders, bf.Right, cx + cw, cy, cx + cw, cy + ch);
                        }
                    }
                }
                page.Ops.AddRange(borders);
            }

            private static void AddBorder(List<LineOp> list, Border b, float x1, float y1, float x2, float y2)
            {
                if (b == null || b.Type == "NONE" || b.Width <= 0) return;
                list.Add(new LineOp { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Width = b.Width, Color = b.Color, Type = b.Type });
            }
        }
    }
}
