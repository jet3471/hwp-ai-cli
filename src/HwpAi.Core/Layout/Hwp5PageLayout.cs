using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using OpenMcdf;

namespace HwpAiAssistant.Layout
{
    /// <summary>
    /// Page layout for .hwp (HWP 5.0 binary) from the line layout the word processor stores in
    /// HWPTAG_PARA_LINE_SEG records. Only the stored path exists for .hwp: DocInfo (fonts, shapes) is not parsed,
    /// so paragraphs without a stored layout add no height and are reported as estimates.
    /// Tables: row heights come from the cell headers (size, margins) and the stored extent of each cell's
    /// paragraphs; the rows are stacked from the anchor line to find the pages a top-level table spans.
    /// </summary>
    public static class Hwp5PageLayout
    {
        private const int TagParaHeader = 66;
        private const int TagParaLineSeg = 69;
        private const int TagCtrlHeader = 71;
        private const int TagListHeader = 72;
        private const int TagPageDef = 73;
        private const int TagTable = 77;
        private const uint CtrlTable = ((uint)'t' << 24) | ((uint)'b' << 16) | ((uint)'l' << 8) | (uint)' ';

        public static LayoutResult Analyze(string path)
        {
            // Decide by content, not extension: .hwp files are sometimes HWPX zips, HML text, or HWP 3.0.
            var head = new byte[17];
            int got;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) got = fs.Read(head, 0, head.Length);
            if (got >= 2 && head[0] == 'P' && head[1] == 'K') return HwpxPageLayout.Analyze(path);
            if (got >= 1 && (head[0] == '<' || (got >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF)))
                throw new NotSupportedException("This file is HML (XML) text, not HWP 5.0. Convert it with: hwp-ai export <file> --out <name>.hwpx, then run layout on the .hwpx.");
            if (got >= 17 && System.Text.Encoding.ASCII.GetString(head, 0, 17) == "HWP Document File")
                throw new NotSupportedException("This file is HWP 3.0 (an older binary format); layout supports HWP 5.0 .hwp and .hwpx.");
            RootStorage root;
            try { root = RootStorage.OpenRead(path); }
            catch (Exception ex) { throw new InvalidDataException("Not a valid HWP 5.0 OLE compound document.", ex); }
            using (root)
            {
                long remainingTotalBytes = HwpSecurity.MaxTotalDocumentBytes;
                bool compressed = true;
                CfbStream fh;
                if (root.TryOpenStream("FileHeader", out fh) && fh != null)
                {
                    using (fh)
                    {
                        var b = ReadStreamBounded(fh, HwpSecurity.MaxXmlBytes, ref remainingTotalBytes);
                        if (b.Length >= 40) compressed = (BitConverter.ToUInt32(b, 36) & 1u) != 0;
                        if (b.Length >= 40 && (BitConverter.ToUInt32(b, 36) & 2u) != 0)
                            throw new NotSupportedException("Password-protected .hwp files are not supported.");
                    }
                }
                Storage body;
                if (!root.TryOpenStorage("BodyText", out body) || body == null)
                    throw new InvalidDataException("BodyText storage not found in .hwp file.");
                var result = new LayoutResult();
                int page = 0;
                int estimated = 0;
                int totalParagraphs = 0;
                for (int si = 0; si < 256; si++)
                {
                    CfbStream cs;
                    if (!body.TryOpenStream("Section" + si.ToString(CultureInfo.InvariantCulture), out cs) || cs == null) break;
                    byte[] raw;
                    using (cs)
                    {
                        if (cs.Length < 0 || cs.Length > HwpSecurity.MaxXmlBytes)
                            throw new InvalidDataException("Section" + si.ToString(CultureInfo.InvariantCulture) + " stream exceeds maximum allowed size.");
                        raw = HwpSecurity.ReadStreamWithLimit(cs, HwpSecurity.MaxXmlBytes);
                    }
                    byte[] data = raw;
                    if (compressed && raw.Length > 0)
                    {
                        try
                        {
                            using (var ms = new MemoryStream(raw))
                            using (var ds = new DeflateStream(ms, CompressionMode.Decompress))
                            {
                                data = HwpSecurity.ReadStreamWithLimit(ds, HwpSecurity.MaxXmlBytes, ref remainingTotalBytes);
                            }
                        }
                        catch (IOException ex) { throw new InvalidDataException("Section" + si.ToString(CultureInfo.InvariantCulture) + " could not be decompressed.", ex); }
                    }
                    else
                    {
                        remainingTotalBytes -= raw.Length;
                        if (remainingTotalBytes < 0)
                            throw new InvalidDataException("HWP 5.0 document uncompressed size exceeds maximum allowed limit.");
                    }
                    page = LayoutSection(data, si, page, result, ref estimated, ref totalParagraphs);
                }
                if (result.Sections.Count == 0) throw new InvalidDataException("No BodyText/SectionN stream found.");
                result.Pages = page;
                if (result.StoredParagraphs == 0)
                    throw new NotSupportedException("This .hwp has no stored line layout (it was not last saved by the desktop word processor). Convert it with: hwp-ai export <file> --out <name>.hwpx, then run layout on the .hwpx.");
                result.ComputedParagraphs = estimated;
                if (estimated > 0)
                    result.Warnings.Add("W_LAYOUT_ESTIMATED: " + estimated.ToString(CultureInfo.InvariantCulture) +
                        " paragraph(s) have no stored layout; .hwp text is not measured, so they add no height and page breaks near them are estimates.");
                foreach (var t in result.Tables)
                    if (t.EndPage > t.StartPage)
                        result.Warnings.Add("W_TABLE_SPLIT: table in section " + t.Section.ToString(CultureInfo.InvariantCulture) +
                            ", paragraph " + t.Paragraph.ToString(CultureInfo.InvariantCulture) + " spans pages " +
                            t.StartPage.ToString(CultureInfo.InvariantCulture) + "-" + t.EndPage.ToString(CultureInfo.InvariantCulture) + ".");
                return result;
            }
        }

        private static byte[] ReadStreamBounded(CfbStream s, long maxEntryBytes, ref long remainingTotalBytes)
        {
            if (s.Length < 0 || s.Length > maxEntryBytes)
                throw new InvalidDataException("HWP 5.0 stream exceeds maximum allowed size.");
            return HwpSecurity.ReadStreamWithLimit(s, maxEntryBytes, ref remainingTotalBytes);
        }

        private sealed class CellInfo
        {
            public int Row, RowSpan, Height, MarginTB, Banked, RunEnd;
            public int? Prev;
            public int Content
            {
                get
                {
                    long sum = (long)Banked + RunEnd;
                    return sum > int.MaxValue ? int.MaxValue : (sum < 0 ? 0 : (int)sum);
                }
            }
        }

        private sealed class TableState
        {
            public int ParaIndex, Level, StartPage, Rows, AnchorY, PageBreakMode = 1;
            public List<CellInfo> Cells = new List<CellInfo>();
        }

        /// <summary>Row heights from cell sizes and stored cell content; merged cells stretch the last row they cover.</summary>
        private static List<int> RowHeights(TableState t)
        {
            int maxCellRow = t.Cells.Count == 0 ? 0 : t.Cells.Max(c => c.Row + 1);
            int n = Math.Max(t.Rows, maxCellRow);
            if (n > HwpSecurity.MaxTableRows)
                throw new InvalidDataException("HWP 5.0 table row count exceeds maximum allowed limit.");
            var rows = new int[n];
            foreach (var c in t.Cells.Where(c => c.RowSpan <= 1 && c.Row >= 0 && c.Row < n))
            {
                long need = Math.Max((long)Math.Max(0, c.Height), (long)c.Content + Math.Max(0, c.MarginTB));
                rows[c.Row] = (int)Math.Min(int.MaxValue, Math.Max((long)rows[c.Row], need));
            }
            foreach (var c in t.Cells.Where(c => c.RowSpan > 1 && c.Row >= 0 && c.Row < n))
            {
                int b = (int)Math.Min(n, (long)c.Row + Math.Min(HwpSecurity.MaxTableRows, c.RowSpan));
                long sum = 0;
                for (int i = c.Row; i < b; i++) sum += rows[i];
                long need = Math.Max((long)Math.Max(0, c.Height), (long)c.Content + Math.Max(0, c.MarginTB));
                if (need > sum && b > c.Row)
                    rows[b - 1] = (int)Math.Min(int.MaxValue, (long)rows[b - 1] + (need - sum));
            }
            return rows.ToList();
        }

        private static int SimulateRows(List<int> rows, int y, int bh)
        {
            if (bh <= 0) return 0;
            long breaks = 0;
            long curY = Math.Max(0, y);
            foreach (int rawRh in rows)
            {
                long rh = Math.Max(0, rawRh);
                if (curY + rh <= bh) { curY += rh; continue; }
                long rem = rh - (bh - curY);
                long extra = (rem - 1) / bh;
                breaks += 1 + extra;
                curY = rem - extra * bh;
                if (breaks > HwpSecurity.MaxPages) return HwpSecurity.MaxPages;
            }
            return (int)breaks;
        }

        private static int LayoutSection(byte[] data, int si, int pageBefore, LayoutResult result, ref int estimated, ref int totalParagraphs)
        {
            const int MaxParagraphs = 500_000;
            int page = pageBefore + 1;
            if (page > HwpSecurity.MaxPages) throw new InvalidDataException("Document exceeds maximum page limit.");
            var sec = new LayoutSection { Index = si, FirstPage = page, Columns = 1 };
            int? prevVpos = null;
            int curFirstVpos = 0;
            int pi = -1;
            LayoutParagraph cur = null;
            bool curHasSeg = false;
            TableState tbl = null;
            int pos = 0;
            int est = 0;

            Action finishParagraph = () =>
            {
                if (cur == null) return;
                if (!curHasSeg) { est++; }
                cur.EndPage = page;
                result.Paragraphs.Add(cur);
                cur = null;
            };
            Action finishTable = () =>
            {
                if (tbl == null) return;
                var rows = RowHeights(tbl);
                int start = page;
                int breaks = 0;
                long totalRowHeight = rows.Sum(x => (long)x);
                if (tbl.PageBreakMode != 0 && tbl.AnchorY + totalRowHeight > sec.BodyHeightHu)
                    breaks = SimulateRows(rows, tbl.AnchorY, sec.BodyHeightHu);
                page += breaks;
                if (page > HwpSecurity.MaxPages) throw new InvalidDataException("Document exceeds maximum page limit.");
                if (breaks > 0) prevVpos = null;
                result.Tables.Add(new LayoutTable { Section = si, Paragraph = tbl.ParaIndex, Rows = rows.Count, StartPage = start, EndPage = page, HeightHu = (int)Math.Min(int.MaxValue, totalRowHeight) });
                if (cur != null) cur.EndPage = page;
                tbl = null;
            };

            while (pos + 4 <= data.Length)
            {
                uint hdr = BitConverter.ToUInt32(data, pos); pos += 4;
                int tag = (int)(hdr & 0x3FF);
                int level = (int)((hdr >> 10) & 0x3FF);
                uint size = (hdr >> 20) & 0xFFF;
                if (size == 0xFFF)
                {
                    if (pos + 4 > data.Length) break;
                    size = BitConverter.ToUInt32(data, pos); pos += 4;
                }
                if ((long)pos + size > data.Length) break;

                if (tbl != null && level <= tbl.Level) finishTable();

                if (tag == TagPageDef && size >= 40)
                {
                    int w = Math.Max(1000, Math.Min(1_000_000, BitConverter.ToInt32(data, pos)));
                    int h = Math.Max(1000, Math.Min(1_000_000, BitConverter.ToInt32(data, pos + 4)));
                    int l = BitConverter.ToInt32(data, pos + 8), r = BitConverter.ToInt32(data, pos + 12);
                    int t = BitConverter.ToInt32(data, pos + 16), b = BitConverter.ToInt32(data, pos + 20);
                    int hd = BitConverter.ToInt32(data, pos + 24), ft = BitConverter.ToInt32(data, pos + 28);
                    int g = BitConverter.ToInt32(data, pos + 32);
                    uint prop = BitConverter.ToUInt32(data, pos + 36);
                    if ((prop & 1u) != 0 && w < h) { int x = w; w = h; h = x; }
                    sec.PaperWidthHu = w; sec.PaperHeightHu = h;
                    long bw = (long)w - l - r - g;
                    long bh = (long)h - t - b - hd - ft;
                    sec.BodyWidthHu = (int)Math.Max(1000L, Math.Min(1_000_000L, bw));
                    sec.BodyHeightHu = (int)Math.Max(1000L, Math.Min(1_000_000L, bh));
                }
                else if (tag == TagParaHeader && level == 0)
                {
                    finishParagraph();
                    if (++totalParagraphs > MaxParagraphs)
                        throw new InvalidDataException("HWP 5.0 document exceeds maximum paragraph limit.");
                    pi++;
                    byte breakType = size >= 12 ? data[pos + 11] : (byte)0;
                    if (pi > 0 && (breakType & 0x04) != 0)
                    {
                        page++;
                        if (page > HwpSecurity.MaxPages) throw new InvalidDataException("Document exceeds maximum page limit.");
                        prevVpos = null;
                    }   // page break before
                    cur = new LayoutParagraph { Section = si, Index = pi, StartPage = page, Source = "stored", Preview = "" };
                    curHasSeg = false;
                }
                else if (tag == TagCtrlHeader && size >= 4 && cur != null && level == 1)
                {
                    uint id = BitConverter.ToUInt32(data, pos);
                    if (id == CtrlTable) tbl = new TableState { ParaIndex = pi, Level = level, StartPage = page, AnchorY = curFirstVpos };
                }
                else if (tag == TagTable && tbl != null && level == tbl.Level + 1 && size >= 8)
                {
                    tbl.PageBreakMode = (int)(BitConverter.ToUInt32(data, pos) & 3u);
                    int tRows = BitConverter.ToUInt16(data, pos + 4);
                    int tCols = BitConverter.ToUInt16(data, pos + 6);
                    HwpSecurity.ValidateTableDimensions(tRows, tCols);
                    tbl.Rows = tRows;
                }
                else if (tag == TagListHeader && tbl != null && level == tbl.Level + 1 && size >= 32)
                {
                    if (tbl.Cells.Count >= HwpSecurity.MaxTableCells)
                        throw new InvalidDataException("HWP 5.0 table cell count exceeds maximum allowed limit.");
                    // cell: paragraph count(4) attr(4) col(2) row(2) colSpan(2) rowSpan(2) width(4) height(4) margins l,r,t,b(2 each)
                    tbl.Cells.Add(new CellInfo
                    {
                        Row = BitConverter.ToUInt16(data, pos + 10),
                        RowSpan = BitConverter.ToUInt16(data, pos + 14),
                        Height = BitConverter.ToInt32(data, pos + 20),
                        MarginTB = BitConverter.ToUInt16(data, pos + 28) + BitConverter.ToUInt16(data, pos + 30),
                    });
                }
                else if (tag == TagParaLineSeg)
                {
                    int n = (int)(size / 36);
                    if (tbl != null && level > tbl.Level + 1)
                    {
                        if (level != tbl.Level + 2) { pos += (int)size; continue; }   // nested tables keep their own positions
                        var cell = tbl.Cells.Count > 0 ? tbl.Cells[tbl.Cells.Count - 1] : null;
                        for (int k = 0; cell != null && k < n; k++)
                        {
                            int v = BitConverter.ToInt32(data, pos + k * 36 + 4);
                            int vs = BitConverter.ToInt32(data, pos + k * 36 + 8);
                            if (cell.Prev.HasValue && v < cell.Prev.Value) { cell.Banked = (int)Math.Min(int.MaxValue, (long)cell.Banked + cell.RunEnd); cell.RunEnd = 0; }
                            cell.Prev = v;
                            cell.RunEnd = Math.Max(cell.RunEnd, (int)Math.Min(int.MaxValue, (long)v + vs));
                        }
                    }
                    else if (level == 1 && cur != null)
                    {
                        curHasSeg = true;
                        result.StoredParagraphs++;
                        for (int k = 0; k < n; k++)
                        {
                            int v = BitConverter.ToInt32(data, pos + k * 36 + 4);
                            if (prevVpos.HasValue && v < prevVpos.Value)
                            {
                                page++;
                                if (page > HwpSecurity.MaxPages) throw new InvalidDataException("Document exceeds maximum page limit.");
                            }
                            if (k == 0) { cur.StartPage = page; curFirstVpos = v; }
                            prevVpos = v;
                        }
                        cur.Lines = n;
                    }
                }
                pos += (int)size;
            }
            finishTable();
            finishParagraph();
            estimated += est;
            sec.LastPage = page;
            result.Sections.Add(sec);
            return page;
        }
    }
}
