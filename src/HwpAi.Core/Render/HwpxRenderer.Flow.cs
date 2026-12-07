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
        private sealed class Line
        {
            public int Start, End;     // item index range
            public int Top, Height, Baseline, Spacing;
            public int X, Width;       // relative to the text area left
            public bool Last;          // last line of the paragraph or before a forced break
            public bool First;         // first line of the paragraph (where a number or bullet goes)
        }

        private sealed partial class Flow
        {
            private readonly DocModel _d;
            private readonly List<Page> _pages = new List<Page>();
            private Page _page;
            private int _col, _cols, _colW, _gap, _bodyX, _bodyY, _bh, _bw;
            private int _W, _H;
            private int _y;
            private XElement _header, _footer, _pageNum;
            private int _secTop, _secHeaderH, _secBottom, _secFooterH;

            public Flow(DocModel d) { _d = d; }

            public List<Page> Run()
            {
                foreach (var sec in _d.Sections) RunSection(sec);
                foreach (var pg in _pages) { DrawHeaderFooter(pg, _pages.Count); DrawNotes(pg); }
                return _pages;
            }

            private void NewPage()
            {
                if (_pages.Count >= HwpSecurity.MaxPages)
                    throw new InvalidDataException("Document exceeds maximum page limit.");
                _page = new Page
                {
                    Width = _W, Height = _H, Number = _pages.Count + 1,
                    Header = _header, Footer = _footer, PageNum = _pageNum,
                    HeaderTop = _secTop, HeaderH = _secHeaderH,
                    FooterTop = _H - _secBottom - _secFooterH, FooterH = _secFooterH,
                    BodyLeft = _bodyX, BodyWidth = _bw,
                    BodyBottom = _bodyY + _bh, NoteWidth = _colW, NoteCfg = _noteCfg,
                };
                _pages.Add(_page);
                _col = 0;
                _y = 0;
                _noteRes = 0;
            }

            private NoteSettings _noteCfg = new NoteSettings();
            private int _noteRes;   // body height taken by the footnotes already placed on this page
            private readonly Dictionary<XElement, int> _noteNumbers = new Dictionary<XElement, int>();

            private string NoteMark(int number)
            {
                return _noteCfg.Prefix + FormatNumber(number, _noteCfg.Format) + _noteCfg.Suffix;
            }

            private int NoteHeight(Item it, int depth = 0)
            {
                if (depth > HwpSecurity.MaxNestingDepth)
                    throw new InvalidDataException("Document nesting exceeds maximum allowed depth.");
                var sub = X.Kid(it.Obj, "subList");
                return sub == null ? 0 : SubListHeight(sub, NoteTextWidth(it), depth + 1);
            }

            private int NoteTextWidth(Item it)
            {
                // without its own number control the note text starts after the number
                var sub = X.Kid(it.Obj, "subList");
                bool own = sub != null && sub.Descendants().Any(e => e.Name.LocalName == "autoNum" && X.Str(e, "numType") == "FOOTNOTE");
                return Math.Max(1000, _colW - (own ? 0 : NoteMarkWidth(it)));
            }

            private int NoteMarkWidth(Item it)
            {
                var cs = NoteTextStyle(it);
                int w = 0;
                foreach (string scalar in IterScalarStrings(it.Mark ?? ""))
                    w += Advance(_d, scalar, cs);
                return w + Advance(_d, ' ', cs);
            }

            private CharStyle NoteTextStyle(Item it)
            {
                var sub = X.Kid(it.Obj, "subList");
                var run = sub?.Descendants().FirstOrDefault(e => e.Name.LocalName == "run");
                return run != null ? _d.Char(X.Str(run, "charPrIDRef")) : it.Cs;
            }

            /// <summary>Height the footnotes referenced in a line add to this page (separator included for the first).</summary>
            private int LineNotesHeight(ParaContent pc, Line L, bool pageHasNotes)
            {
                int h = 0;
                bool any = pageHasNotes;
                for (int i = L.Start; i < L.End && i < pc.Items.Count; i++)
                {
                    var it = pc.Items[i];
                    if (it.Kind != ItemKind.NoteRef) continue;
                    h += (any ? _noteCfg.Between : _noteCfg.Above + _noteCfg.Below) + NoteHeight(it);
                    any = true;
                }
                return h;
            }

            /// <summary>Footnotes at the bottom of the page body: space, separator line, space, then each note.</summary>
            private void DrawNotes(Page page)
            {
                if (page.Notes.Count == 0) return;
                var cfg = page.NoteCfg ?? new NoteSettings();
                var heights = page.Notes.Select(n => NoteHeight(n)).ToList();
                int total = cfg.Above + cfg.Below + heights.Sum() + cfg.Between * (heights.Count - 1);
                int top = page.BodyBottom - total;
                int lineY = top + cfg.Above;
                if (cfg.Line.Type != "NONE")
                {
                    int len = cfg.LineLength > 0 ? cfg.LineLength : page.NoteWidth / 3;
                    page.Ops.Add(new LineOp { X1 = page.BodyLeft, Y1 = lineY, X2 = page.BodyLeft + len, Y2 = lineY, Width = cfg.Line.Width, Color = cfg.Line.Color, Type = cfg.Line.Type });
                }
                int y = lineY + cfg.Below;
                for (int k = 0; k < page.Notes.Count; k++)
                {
                    var it = page.Notes[k];
                    var sub = X.Kid(it.Obj, "subList");
                    int textW = NoteTextWidth(it);
                    int dx = page.NoteWidth - textW;
                    if (dx > 0)
                    {
                        // number in front of note text that has no number control of its own
                        var cs = NoteTextStyle(it);
                        float x = page.BodyLeft;
                        int baseY = y + (int)Math.Round(cs.Height * 0.85);
                        var ncs = cfg.Superscript ? cs.Superscript() : cs;
                        int rise = cfg.Superscript ? (int)Math.Round(cs.Height * 0.35) : 0;
                        foreach (string scalar in IterScalarStrings(it.Mark ?? ""))
                        {
                            int adv = Advance(_d, scalar, ncs);
                            AddGlyph(page, scalar, ncs, x, baseY - rise, adv);
                            x += adv;
                        }
                        // an invisible space keeps the number apart from the note when text is copied out of the PDF
                        page.Ops.Add(new GlyphOp { X = x, Y = baseY, Size = cs.Height, ScaleX = 1, Text = " ", Style = cs, Lang = 1 });
                    }
                    if (sub != null) DrawSubList(sub, page.BodyLeft + dx, y, textW, heights[k], page, page.Number, 0, int.MaxValue, 1);
                    y += heights[k] + cfg.Between;
                }
            }

            private void NextColumnOrPage()
            {
                _col++;
                if (_col >= _cols) NewPage();
                else _y = 0;
            }

            private int ColX { get { return _bodyX + _col * (_colW + _gap); } }

            private void RunSection(XElement root)
            {
                var secPr = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "secPr");
                var pagePr = secPr?.Descendants().FirstOrDefault(e => e.Name.LocalName == "pagePr");
                var mg = X.Kid(pagePr, "margin");
                _W = Math.Max(1000, Math.Min(1_000_000, X.Int(pagePr, "width", 59528)));
                _H = Math.Max(1000, Math.Min(1_000_000, X.Int(pagePr, "height", 84186)));
                if (X.Str(pagePr, "landscape") == "NARROWLY" && _W < _H) { int t = _W; _W = _H; _H = t; }
                int left = X.Int(mg, "left", 8504), right = X.Int(mg, "right", 8504), gutter = X.Int(mg, "gutter");
                _secTop = X.Int(mg, "top", 5668); _secBottom = X.Int(mg, "bottom", 4252);
                _secHeaderH = X.Int(mg, "header", 4252); _secFooterH = X.Int(mg, "footer", 4252);
                _bw = (int)Math.Max(1000L, Math.Min(1_000_000L, (long)_W - left - right - gutter));
                _bh = (int)Math.Max(1000L, Math.Min(1_000_000L, (long)_H - _secTop - _secBottom - _secHeaderH - _secFooterH));
                _bodyX = left + gutter;
                _bodyY = _secTop + _secHeaderH;
                _d.TabStopVal = X.Int(secPr, "tabStopVal", 4000);
                _outlineId = X.Str(secPr, "outlineShapeIDRef") ?? _outlineId;
                _noteCfg = NoteSettings.Parse(X.Kid(secPr, "footNotePr"));
                var colPr = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "colPr");
                _cols = Math.Max(1, Math.Min(32, X.Int(colPr, "colCount", 1)));
                long rawGap = Math.Max(0L, X.Int(colPr, "sameGap"));
                if (_cols > 1 && rawGap * (_cols - 1) > _bw - 1000L * _cols)
                    _gap = (int)Math.Max(0L, (_bw - 1000L * _cols) / (_cols - 1));
                else
                    _gap = (int)Math.Min(1_000_000L, rawGap);
                _colW = (int)Math.Max(1000L, Math.Min(1_000_000L, _cols > 1 ? ((long)_bw - (long)_gap * (_cols - 1)) / _cols : _bw));
                // header, footer and page number controls of this section (first occurrence wins for the whole section)
                foreach (var e in root.Descendants())
                {
                    string n = e.Name.LocalName;
                    if (n == "header" && _header == null) _header = X.Kid(e, "subList");
                    else if (n == "footer" && _footer == null) _footer = X.Kid(e, "subList");
                    else if (n == "pageNum" && _pageNum == null) _pageNum = e;
                }
                NewPage();

                int? prevVpos = null;
                int prevHorz = 0, pendingNext = 0;
                // set after a table was drawn row by row across pages: prevVpos then holds the row start on the table's last page,
                // so a next paragraph stored at that same position (both pages start at 0) is read as a new page
                bool afterFlow = false;
                bool dirty = false, first = true;
                var paras = X.Kids(root, "p").ToList();
                for (int pi = 0; pi < paras.Count; pi++)
                {
                    var p = paras[pi];
                    var pc = Collect(p);
                    if (!first && (X.Str(p, "pageBreak") == "1" || pc.Ps.PageBreakBefore)) { NewPage(); prevVpos = null; afterFlow = false; dirty = false; pendingNext = 0; }
                    else if (!first && X.Str(p, "columnBreak") == "1") { NextColumnOrPage(); prevVpos = null; afterFlow = false; }
                    first = false;
                    var segs = StoredSegs(p);
                    if (segs.Count > 0 && !dirty)
                    {
                        // stored layout: positions are exact; a drop in vertical position is a page or column break
                        var lines = LinesFromStored(pc, segs);
                        int paraTop = int.MinValue;
                        for (int i = 0; i < lines.Count; i++)
                        {
                            var s = segs[i];
                            if (prevVpos.HasValue && (s.VertPos < prevVpos.Value || (afterFlow && s.VertPos == prevVpos.Value)))
                            {
                                if (_cols > 1 && s.HorzPos < prevHorz) NewPage();
                                else NextColumnOrPage();
                            }
                            afterFlow = false;
                            prevVpos = s.VertPos; prevHorz = s.HorzPos;
                            if (paraTop == int.MinValue) paraTop = s.VertPos;
                            var tblOnly = InlineTableOnly(pc, lines[i]);
                            if (tblOnly != null && s.VertPos + s.VertSize > _bh)
                            {
                                // an inline table running past the page: draw it row by row across pages
                                int tx = ColX + lines[i].X + AlignOffset(pc, lines[i], lines[i].Width) + Om(tblOnly, "left");
                                DrawTableFlow(tblOnly, tx, s.VertPos + Om(tblOnly, "top"));
                                _y += s.Spacing;
                                prevVpos = _flowLastStartY; afterFlow = true;
                                continue;
                            }
                            DrawLine(pc, lines[i], ColX, _bodyY, _page);
                            _noteRes += LineNotesHeight(pc, lines[i], _noteRes > 0);
                            _y = s.VertPos + s.VertSize + s.Spacing;
                        }
                        pendingNext = pc.Ps.Next;
                        foreach (var b in pc.Blocks)
                        {
                            int top = (paraTop == int.MinValue ? _y : paraTop) + X.Int(X.Kid(b, "pos"), "vertOffset");
                            if (b.Name.LocalName == "tbl" && top + ObjectHeight(b) > _bh && X.Str(b, "pageBreak", "CELL") != "NONE")
                            {
                                DrawTableFlow(b, ColX + HorzOffsetIn(b, _colW, ObjectWidth(b)), top + Om(b, "top"));
                                prevVpos = _flowLastStartY; afterFlow = true;
                            }
                            else PlaceBlockStored(b, paraTop == int.MinValue ? _y : paraTop, pc);
                        }
                        foreach (var f in pc.Floats) PlaceFloat(f, paraTop == int.MinValue ? _y : paraTop, pc);
                    }
                    else
                    {
                        dirty = true;
                        List<Line> lines = segs.Count > 0 ? LinesFromStored(pc, segs) : LinesComputed(pc, _colW);
                        if (segs.Count > 0)
                        {
                            // stored line breaks and heights, positions accumulated
                            int acc = 0;
                            foreach (var L in lines) { L.Top = acc; acc += L.Height + L.Spacing; }
                        }
                        _y += (_y > 0 ? pendingNext : 0) + pc.Ps.Prev;   // the word processor keeps space-before at the top of a page too
                        pendingNext = 0;
                        int paraTop = _y;
                        bool placedAny = false;
                        // a paragraph that moves to the next page keeps its space-before there
                        Action moveOn = () => { NextColumnOrPage(); if (!placedAny) _y += pc.Ps.Prev; };
                        foreach (var b in pc.Blocks)
                        {
                            int h = ObjectHeight(b);
                            bool isTable = b.Name.LocalName == "tbl";
                            if (_y + h > _bh && _y > 0 && !(isTable && h > _bh)) moveOn();
                            paraTop = _y;
                            placedAny = true;
                            if (isTable) DrawTableFlow(b, ColX + HorzOffsetIn(b, _colW, ObjectWidth(b)), _y + Om(b, "top"));
                            else { DrawObject(b, ColX + HorzOffsetIn(b, _colW, ObjectWidth(b)), _bodyY + _y + Om(b, "top"), _page); _y += h; }
                        }
                        // keep-with-next and keep-lines follow the layout command's rules
                        int own = lines.Sum(l => l.Height + l.Spacing) - (lines.Count > 0 ? lines[lines.Count - 1].Spacing : 0);
                        if (_y > 0 && pc.Ps.KeepWithNext && pc.Blocks.Count == 0 && pi + 1 < paras.Count)
                        {
                            int nextFirst = FirstLineHeight(paras[pi + 1]);
                            if (_y + own <= _bh && _y + own + (lines.Count > 0 ? lines[lines.Count - 1].Spacing : 0) + pc.Ps.Next + nextFirst > _bh && own + nextFirst <= _bh)
                                moveOn();
                        }
                        if (_y > 0 && pc.Blocks.Count == 0 && lines.Count > 1)
                        {
                            int fit = 0, acc2 = _y;
                            foreach (var L0 in lines) { if (acc2 + L0.Height > _bh) break; acc2 += L0.Height + L0.Spacing; fit++; }
                            bool split = fit < lines.Count;
                            if (split && pc.Ps.KeepLines && own <= _bh) moveOn();
                            else if (split && pc.Ps.WidowOrphan && fit == 1 && lines.Count > 2) moveOn();
                        }
                        bool firstLine = true;
                        foreach (var L in lines)
                        {
                            var tbl = InlineTableOnly(pc, L);
                            if (tbl != null && L.Height > _bh)
                            {
                                if (_y > 0) moveOn();
                                int x = ColX + L.X + AlignOffset(pc, L, L.Width) + Om(tbl, "left");
                                DrawTableFlow(tbl, x, _y + Om(tbl, "top"));
                                _y += L.Spacing;
                                placedAny = true; firstLine = false;
                                continue;
                            }
                            // footnotes referenced in the line take their height from the bottom of this page
                            int nh = LineNotesHeight(pc, L, _noteRes > 0);
                            if (_y + L.Height > _bh - _noteRes - nh && _y > 0) { moveOn(); nh = LineNotesHeight(pc, L, false); }
                            _noteRes += nh;
                            if (firstLine) { paraTop = _y; firstLine = false; }
                            placedAny = true;
                            L.Top = _y;
                            DrawLine(pc, L, ColX, _bodyY, _page);
                            _y += L.Height + L.Spacing;
                        }
                        _y += pc.Ps.Next;
                        prevVpos = null; afterFlow = false;
                        foreach (var f in pc.Floats) PlaceFloat(f, paraTop, pc);
                    }
                }
            }

            private int FirstLineHeight(XElement p)
            {
                var segs = StoredSegs(p);
                if (segs.Count > 0) return segs[0].VertSize;
                var pc = Collect(p);
                var lines = LinesComputed(pc, _colW);
                return pc.Ps.Prev + pc.Blocks.Sum(b => ObjectHeight(b)) + (lines.Count > 0 ? lines[0].Height : 0);
            }


            private static int Om(XElement obj, string side) { return X.Int(X.Kid(obj, "outMargin"), side); }

            private int ObjectWidth(XElement obj, int depth = 0)
            {
                if (depth > HwpSecurity.MaxNestingDepth)
                    throw new InvalidDataException("Document nesting exceeds maximum allowed depth.");
                var sz = X.Kid(obj, "sz") ?? X.Kid(obj, "curSz");
                int w = Math.Max(0, X.Int(sz, "width"));
                if (obj.Name.LocalName == "tbl") w = Math.Max(w, TableGrid(obj, depth).Sum());
                return w + Om(obj, "left") + Om(obj, "right");
            }

            private int ObjectHeight(XElement obj, int depth = 0)
            {
                if (depth > HwpSecurity.MaxNestingDepth)
                    throw new InvalidDataException("Document nesting exceeds maximum allowed depth.");
                if (obj.Name.LocalName == "tbl") return TableLayout(obj, depth).Rows.Sum() + Om(obj, "top") + Om(obj, "bottom");
                var sz = X.Kid(obj, "sz") ?? X.Kid(obj, "curSz");
                return Math.Max(0, X.Int(sz, "height")) + Om(obj, "top") + Om(obj, "bottom");
            }

            private static int HorzOffsetIn(XElement obj, int areaW, int objW)
            {
                var pos = X.Kid(obj, "pos");
                string a = X.Str(pos, "horzAlign", "LEFT");
                int off = X.Int(pos, "horzOffset");
                int x = a == "CENTER" ? (areaW - objW) / 2 : a == "RIGHT" ? areaW - objW : 0;
                return x + (a == "RIGHT" ? -off : off) + Om(obj, "left");
            }

            private void PlaceBlockStored(XElement b, int paraTop, ParaContent pc)
            {
                int x = ColX + HorzOffsetIn(b, _colW, ObjectWidth(b));
                int y = paraTop + X.Int(X.Kid(b, "pos"), "vertOffset") + Om(b, "top");
                if (b.Name.LocalName == "tbl") DrawTableAt(b, x, _bodyY + y, _page);
                else DrawObject(b, x, _bodyY + y, _page);
            }

            private void PlaceFloat(XElement f, int paraTop, ParaContent pc)
            {
                var pos = X.Kid(f, "pos");
                string hr = X.Str(pos, "horzRelTo", "COLUMN"), vr = X.Str(pos, "vertRelTo", "PARA");
                int w = ObjectWidth(f), h = ObjectHeight(f);
                int ax, aw;
                switch (hr)
                {
                    case "PAPER": ax = 0; aw = _W; break;
                    case "PAGE": ax = _bodyX; aw = _bw; break;
                    case "PARA": ax = ColX + pc.Ps.Left; aw = _colW - pc.Ps.Left - pc.Ps.Right; break;
                    default: ax = ColX; aw = _colW; break;
                }
                int x = ax + HorzOffsetIn(f, aw, w);
                int ay, ah;
                switch (vr)
                {
                    case "PAPER": ay = 0; ah = _H; break;
                    case "PAGE": ay = _bodyY; ah = _bh; break;
                    default: ay = _bodyY + paraTop; ah = _bh; break;
                }
                string va = X.Str(pos, "vertAlign", "TOP");
                int voff = X.Int(pos, "vertOffset");
                int y = ay + (va == "CENTER" ? (ah - h) / 2 : va == "BOTTOM" ? ah - h - voff : voff) + Om(f, "top");
                if (f.Name.LocalName == "tbl") DrawTableAt(f, x, y, _page);
                else DrawObject(f, x, y, _page);
            }

            private void DrawObject(XElement obj, int x, int y, Page page, int depth = 0)
            {
                if (depth > HwpSecurity.MaxNestingDepth)
                    throw new InvalidDataException("Document nesting exceeds maximum allowed depth.");
                string tag = obj.Name.LocalName;
                if (tag == "pic")
                {
                    var img = obj.Descendants().FirstOrDefault(e => e.Name.LocalName == "img");
                    string id = X.Str(img, "binaryItemIDRef");
                    byte[] data;
                    var sz = X.Kid(obj, "curSz") ?? X.Kid(obj, "sz");
                    int w = X.Int(sz, "width"), h = X.Int(sz, "height");
                    if (id != null && _d.Bin.TryGetValue(id, out data) && w > 0 && h > 0)
                        page.Ops.Add(new ImageOp { X = x, Y = y, W = w, H = h, Data = data });
                    else _d.Warnings.Add("W_RENDER_IMAGE_MISSING", "{n} picture(s) were not drawn (image data missing or empty size).");
                    return;
                }
                if (tag == "tbl") { DrawTableAt(obj, x, y, page, depth); return; }
                if (ShapeTags.Contains(tag))
                {
                    var sz = X.Kid(obj, "sz");
                    DrawShape(obj, TopLevelMatrix(obj, x, y), page, x, y, X.Int(sz, "width"), X.Int(sz, "height"), depth);
                    return;
                }
                _d.Warnings.Add("W_RENDER_OBJECT_SKIPPED", "{n} drawing object(s) (equations, charts, OLE objects, text art) were not drawn.");
            }
        }
    }
}
