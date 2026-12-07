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
            private sealed class SubItem
            {
                public ParaContent Pc;
                public Line L;           // a text line, or null for an object
                public XElement Obj;
                public bool Float;       // an object that does not move text
                public bool Break;       // the stored layout continued the cell on another page from here
                public int Top, Height, X;
            }

            private readonly Dictionary<XElement, Tuple<int, List<SubItem>, int>> _subCache = new Dictionary<XElement, Tuple<int, List<SubItem>, int>>();

            /// <summary>Lines and objects of a cell, text box or header, with positions from the top of its content.</summary>
            private List<SubItem> LayoutSubList(XElement sub, int w, out int contentH, int depth = 0)
            {
                if (depth > HwpSecurity.MaxNestingDepth)
                    throw new InvalidDataException("Document nesting exceeds maximum allowed depth.");
                Tuple<int, List<SubItem>, int> cached;
                if (_subCache.TryGetValue(sub, out cached) && cached.Item1 == w) { contentH = cached.Item3; return cached.Item2; }
                var items = new List<SubItem>();
                int yy = 0;
                bool storedOk = true;
                foreach (var p in X.Kids(sub, "p"))
                {
                    var pc = Collect(p, depth);
                    var segs = StoredSegs(p);
                    int firstTop = yy;
                    if (segs.Count > 0 && storedOk)
                    {
                        var lines = LinesFromStored(pc, segs);
                        int last = int.MinValue, shift = 0;
                        for (int i = 0; i < lines.Count; i++)
                        {
                            bool brk = false;
                            if (last != int.MinValue && segs[i].VertPos < last) { shift = yy - segs[i].VertPos; brk = true; }
                            if (i == 0 && items.Count > 0 && segs[0].VertPos + shift < yy - 4) { shift = yy - segs[0].VertPos; brk = true; }
                            last = segs[i].VertPos;
                            lines[i].Top = segs[i].VertPos + shift;
                            if (i == 0) firstTop = lines[i].Top;
                            items.Add(new SubItem { Pc = pc, L = lines[i], Top = lines[i].Top, Height = lines[i].Height, Break = brk });
                            yy = lines[i].Top + lines[i].Height + lines[i].Spacing;
                        }
                        foreach (var b in pc.Blocks)
                            items.Add(new SubItem { Pc = pc, Obj = b, Top = firstTop + X.Int(X.Kid(b, "pos"), "vertOffset") + Om(b, "top"), Height = ObjectHeight(b, depth), X = HorzOffsetIn(b, w, ObjectWidth(b, depth)) });
                    }
                    else
                    {
                        storedOk = false;
                        var lines = LinesComputed(pc, w);
                        if (yy > 0) yy += pc.Ps.Prev;
                        firstTop = yy;
                        foreach (var b in pc.Blocks)
                        {
                            items.Add(new SubItem { Pc = pc, Obj = b, Top = yy + Om(b, "top"), Height = ObjectHeight(b, depth) - Om(b, "top") - Om(b, "bottom"), X = HorzOffsetIn(b, w, ObjectWidth(b, depth)) });
                            yy += ObjectHeight(b, depth);
                        }
                        foreach (var L in lines)
                        {
                            L.Top = yy;
                            items.Add(new SubItem { Pc = pc, L = L, Top = yy, Height = L.Height });
                            yy += L.Height + L.Spacing;
                        }
                        yy += pc.Ps.Next;
                    }
                    foreach (var f in pc.Floats)
                        items.Add(new SubItem { Pc = pc, Obj = f, Float = true, Top = firstTop + X.Int(X.Kid(f, "pos"), "vertOffset"), Height = ObjectHeight(f, depth), X = HorzOffsetIn(f, w, ObjectWidth(f, depth)) });
                }
                contentH = items.Where(i => !i.Float).Select(i => i.Top + i.Height).DefaultIfEmpty(0).Max();
                _subCache[sub] = Tuple.Create(w, items, contentH);
                return items;
            }

            private int SubListHeight(XElement sub, int width, int depth = 0)
            {
                int h;
                LayoutSubList(sub, width, out h, depth);
                return h;
            }

            /// <summary>Draw the content range [from, to) of a sub list into the box (x, y, w, h).</summary>
            private void DrawSubList(XElement sub, int x, int y, int w, int h, Page page, int pageNumber = 0, int from = 0, int to = int.MaxValue, int depth = 0)
            {
                if (depth > HwpSecurity.MaxNestingDepth)
                    throw new InvalidDataException("Document nesting exceeds maximum allowed depth.");
                int content;
                var items = LayoutSubList(sub, w, out content, depth);
                bool whole = from == 0 && to == int.MaxValue;
                string va = X.Str(sub, "vertAlign", "TOP");
                int dy = !whole ? 0 : va == "CENTER" ? Math.Max(0, (h - content) / 2) : va == "BOTTOM" ? Math.Max(0, h - content) : 0;
                int oy = y + dy - from;
                foreach (var it in items)
                {
                    if (!whole && (it.Top < from || (to != int.MaxValue && it.Top >= to))) continue;
                    if (it.L != null) DrawLine(it.Pc, it.L, x, oy, page, pageNumber, depth);
                    else if (it.Obj.Name.LocalName == "tbl") DrawTableAt(it.Obj, x + it.X, oy + it.Top, page, depth + 1);
                    else DrawObject(it.Obj, x + it.X, oy + it.Top, page, depth + 1);
                }
            }

            public void DrawHeaderFooter(Page page, int total)
            {
                if (page.Header != null) DrawSubList(page.Header, page.BodyLeft, page.HeaderTop, page.BodyWidth, page.HeaderH, page, page.Number, 0, int.MaxValue, 1);
                if (page.Footer != null) DrawSubList(page.Footer, page.BodyLeft, page.FooterTop, page.BodyWidth, page.FooterH, page, page.Number, 0, int.MaxValue, 1);
                if (page.PageNum != null)
                {
                    string pos = X.Str(page.PageNum, "pos", "BOTTOM_CENTER");
                    if (pos == "NONE") return;
                    string side = X.Str(page.PageNum, "sideChar", "");
                    string num = FormatNumber(page.Number, X.Str(page.PageNum, "formatType", "DIGIT"));
                    string text = string.IsNullOrEmpty(side) ? num : side + " " + num + " " + side;
                    var cs = _d.DefaultChar;
                    var cs0 = _d.Chars.Values.FirstOrDefault();
                    if (cs0 != null) cs = cs0;
                    int width = 0;
                    foreach (string scalar in IterScalarStrings(text)) width += Advance(_d, scalar, cs);
                    int xx = pos.EndsWith("LEFT") ? page.BodyLeft : pos.EndsWith("RIGHT") ? page.BodyLeft + page.BodyWidth - width : page.BodyLeft + (page.BodyWidth - width) / 2;
                    int baseY = pos.StartsWith("TOP") ? page.HeaderTop + (int)(cs.Height * 0.85) : page.FooterTop + page.FooterH - (int)(cs.Height * 0.25);
                    foreach (string scalar in IterScalarStrings(text))
                    {
                        page.Ops.Add(new GlyphOp { X = xx, Y = baseY, Size = cs.Height, ScaleX = 1, Text = scalar, Style = cs, Lang = LangIndex(scalar) });
                        xx += Advance(_d, scalar, cs);
                    }
                }
            }

            private static string FormatNumber(int n, string fmt)
            {
                switch (fmt)
                {
                    case "CIRCLED_DIGIT": return n >= 1 && n <= 20 ? ((char)(0x2460 + n - 1)).ToString() : n.ToString(CultureInfo.InvariantCulture);
                    case "ROMAN_CAPITAL": return Roman(n).ToUpperInvariant();
                    case "ROMAN_SMALL": return Roman(n);
                    case "LATIN_CAPITAL": return n >= 1 && n <= 26 ? ((char)('A' + n - 1)).ToString() : n.ToString(CultureInfo.InvariantCulture);
                    case "LATIN_SMALL": return n >= 1 && n <= 26 ? ((char)('a' + n - 1)).ToString() : n.ToString(CultureInfo.InvariantCulture);
                    case "HANGUL_SYLLABLE": return n >= 1 && n <= 14 ? "가나다라마바사아자차카타파하".Substring(n - 1, 1) : n.ToString(CultureInfo.InvariantCulture);
                    default: return n.ToString(CultureInfo.InvariantCulture);
                }
            }

            private static string Roman(int n)
            {
                if (n <= 0 || n > 3999) return n.ToString(CultureInfo.InvariantCulture);
                var v = new[] { 1000, 900, 500, 400, 100, 90, 50, 40, 10, 9, 5, 4, 1 };
                var s = new[] { "m", "cm", "d", "cd", "c", "xc", "l", "xl", "x", "ix", "v", "iv", "i" };
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < v.Length; i++) while (n >= v[i]) { sb.Append(s[i]); n -= v[i]; }
                return sb.ToString();
            }


            private readonly Dictionary<XElement, Tuple<string, CharStyle>> _prefix = new Dictionary<XElement, Tuple<string, CharStyle>>();
            private readonly Dictionary<string, int[]> _counters = new Dictionary<string, int[]>();
            private string _outlineId;

            /// <summary>Number or bullet text of a paragraph; counters advance once per paragraph in document order.</summary>
            private Tuple<string, CharStyle> Prefix(XElement p, ParaStyle ps)
            {
                Tuple<string, CharStyle> t;
                if (_prefix.TryGetValue(p, out t)) return t;
                t = null;
                if (ps.HeadingType == "BULLET")
                {
                    NumHead b;
                    if (ps.HeadingId != null && _d.Bullets.TryGetValue(ps.HeadingId, out b))
                        t = Tuple.Create(BulletChar(b.Text), b.CharPr != null && b.CharPr != "4294967295" ? _d.Char(b.CharPr) : null);
                }
                else if (ps.HeadingType == "NUMBER" || ps.HeadingType == "OUTLINE")
                {
                    string id = ps.HeadingType == "OUTLINE" && (ps.HeadingId == null || ps.HeadingId == "0") ? _outlineId : ps.HeadingId;
                    List<NumHead> heads;
                    if (id != null && _d.Numberings.TryGetValue(id, out heads) && heads.Count > 0)
                    {
                        int lvl = Math.Max(0, Math.Min(9, ps.HeadingLevel));
                        int[] c;
                        if (!_counters.TryGetValue(id, out c)) _counters[id] = c = new int[11];
                        var head = heads.FirstOrDefault(h => h.Level == lvl + 1) ?? heads[Math.Min(lvl, heads.Count - 1)];
                        c[lvl] = c[lvl] == 0 ? head.Start : c[lvl] + 1;
                        for (int k = lvl + 1; k < c.Length; k++) c[k] = 0;
                        string text = System.Text.RegularExpressions.Regex.Replace(head.Text ?? "", @"\^(\d)", m =>
                        {
                            int l = m.Groups[1].Value[0] - '1';
                            if (l < 0 || l > 9) return "";
                            var hl = heads.FirstOrDefault(h => h.Level == l + 1);
                            int v = c[l] == 0 ? (hl != null ? hl.Start : 1) : c[l];
                            return FormatNumber(v, hl != null ? hl.Format : "DIGIT");
                        }, RegexOptions.None, HwpSecurity.RegexTimeout);
                        if (text.Length > 0) t = Tuple.Create(text, head.CharPr != null && head.CharPr != "4294967295" ? _d.Char(head.CharPr) : null);
                    }
                }
                _prefix[p] = t;
                return t;
            }

            // Bullet characters stored in the private use area come from symbol fonts; draw common look-alikes.
            private static string BulletChar(string s)
            {
                if (string.IsNullOrEmpty(s)) return "\u2022";
                char c = s[0];
                if (c < 0xE000 || c > 0xF8FF) return s.Substring(0, 1);
                switch (c & 0xFF)
                {
                    case 0x6C: return "\u25CF"; case 0x6E: return "\u25A0"; case 0x75: return "\u25C6"; case 0x76: return "\u2756";
                    case 0xA7: return "\u25AA"; case 0xD8: return "\u27A2"; case 0xFC: return "\u2713"; case 0xA1: return "\u25CB";
                    case 0x71: return "\u274D"; case 0x6F: return "\u25A1"; case 0xE8: return "\u2794";
                    default: return "\u2022";
                }
            }

            private ParaContent Collect(XElement p, int depth = 0)
            {
                if (depth > HwpSecurity.MaxNestingDepth)
                    throw new InvalidDataException("Document nesting exceeds maximum allowed depth.");
                var pc = new ParaContent { Ps = _d.Para(X.Str(p, "paraPrIDRef")) };
                if (pc.Ps.HeadingType != "NONE")
                {
                    var pre = Prefix(p, pc.Ps);
                    if (pre != null) { pc.Prefix = pre.Item1; pc.PrefixCs = pre.Item2; }
                }
                int pos = 0;
                foreach (var r in X.Kids(p, "run"))
                {
                    var cs = _d.Char(X.Str(r, "charPrIDRef"));
                    if (pc.FirstCs == null) pc.FirstCs = cs;
                    foreach (var e in r.Elements())
                    {
                        string t = e.Name.LocalName;
                        if (t == "t")
                        {
                            foreach (var node in e.Nodes())
                            {
                                var tx = node as XText;
                                if (tx != null)
                                {
                                    string val = tx.Value;
                                    int si = 0;
                                    while (si < val.Length)
                                    {
                                        Rune rune;
                                        int consumed;
                                        if (Rune.DecodeFromUtf16(val.AsSpan(si), out rune, out consumed) == OperationStatus.Done)
                                        {
                                            if (consumed == 1)
                                                pc.Items.Add(new Item { Kind = ItemKind.Char, Pos = pos, Ch = val[si], Cs = cs });
                                            else
                                                pc.Items.Add(new Item { Kind = ItemKind.Char, Pos = pos, Ch = '\uFFFD', Text = val.Substring(si, consumed), Cs = cs });
                                            si += consumed;
                                            pos += consumed;
                                        }
                                        else
                                        {
                                            pc.Items.Add(new Item { Kind = ItemKind.Char, Pos = pos, Ch = '\uFFFD', Text = "\uFFFD", Cs = cs });
                                            int step = Math.Max(1, consumed);
                                            si += step;
                                            pos += step;
                                        }
                                    }
                                    continue;
                                }
                                var el = node as XElement;
                                if (el == null) continue;
                                switch (el.Name.LocalName)
                                {
                                    case "tab": pc.Items.Add(new Item { Kind = ItemKind.Tab, Pos = pos, Ch = '\t', Cs = cs }); pos += 8; break;
                                    case "lineBreak": pc.Items.Add(new Item { Kind = ItemKind.Break, Pos = pos, Cs = cs }); pos += 1; break;
                                    case "nbSpace": pc.Items.Add(new Item { Kind = ItemKind.Char, Pos = pos, Ch = ' ', Cs = cs }); pos += 1; break;
                                    case "fwSpace": pc.Items.Add(new Item { Kind = ItemKind.Char, Pos = pos, Ch = '　', Cs = cs }); pos += 1; break;
                                    case "hyphen": pc.Items.Add(new Item { Kind = ItemKind.Char, Pos = pos, Ch = '-', Cs = cs }); pos += 1; break;
                                    default: pos += 8; break;
                                }
                            }
                        }
                        else if (ObjectTags.Contains(t))
                        {
                            var pos2 = X.Kid(e, "pos");
                            bool tac = X.Str(pos2, "treatAsChar", "0") == "1";
                            string wrap = X.Str(e, "textWrap", "TOP_AND_BOTTOM");
                            if (tac)
                                pc.Items.Add(new Item { Kind = ItemKind.Object, Pos = pos, Obj = e, Cs = cs, ObjW = ObjectWidth(e, depth), ObjH = ObjectHeight(e, depth) });
                            else if (wrap == "TOP_AND_BOTTOM") pc.Blocks.Add(e);
                            else pc.Floats.Add(e);
                            pos += 8;
                        }
                        else if (t == "ctrl")
                        {
                            foreach (var c in e.Elements())
                            {
                                if (c.Name.LocalName == "autoNum")
                                {
                                    string nt = X.Str(c, "numType", "PAGE");
                                    if (nt == "PAGE" || nt == "TOTAL_PAGE")
                                        pc.Items.Add(new Item { Kind = ItemKind.AutoNum, Pos = pos, Cs = cs, NumType = nt });
                                    else if (nt == "FOOTNOTE")
                                        pc.Items.Add(new Item { Kind = ItemKind.AutoNum, Pos = pos, Cs = cs, NumType = nt, Mark = NoteMark(X.Int(c, "num", 1)) });
                                }
                                if (c.Name.LocalName == "footNote")
                                {
                                    int num;
                                    if (!_noteNumbers.TryGetValue(c, out num))
                                    {
                                        num = X.Int(c, "number", _noteNumbers.Count + 1);
                                        _noteNumbers[c] = num;
                                    }
                                    pc.Items.Add(new Item { Kind = ItemKind.NoteRef, Pos = pos, Cs = cs, Obj = c, Mark = NoteMark(num) });
                                }
                                if (c.Name.LocalName == "endNote")
                                    _d.Warnings.Add("W_RENDER_NOTES_SKIPPED", "{n} endnote(s) were not drawn.");
                                pos += 8;
                            }
                        }
                        else pos += 8;
                    }
                }
                if (pc.FirstCs == null) pc.FirstCs = _d.DefaultChar;
                return pc;
            }

            private static List<StoredSeg> StoredSegs(XElement p)
            {
                var list = new List<StoredSeg>();
                var la = X.Kid(p, "linesegarray");
                if (la == null) return list;
                foreach (var s in X.Kids(la, "lineseg"))
                    list.Add(new StoredSeg
                    {
                        TextPos = X.Int(s, "textpos"), VertPos = X.Int(s, "vertpos"), VertSize = X.Int(s, "vertsize"),
                        TextHeight = X.Int(s, "textheight"), Baseline = X.Int(s, "baseline"), Spacing = X.Int(s, "spacing"),
                        HorzPos = X.Int(s, "horzpos"), HorzSize = X.Int(s, "horzsize"),
                    });
                return list;
            }

            private List<Line> LinesFromStored(ParaContent pc, List<StoredSeg> segs)
            {
                var lines = new List<Line>();
                int idx = 0;
                for (int i = 0; i < segs.Count; i++)
                {
                    int endPos = i + 1 < segs.Count ? segs[i + 1].TextPos : int.MaxValue;
                    int start = idx;
                    while (idx < pc.Items.Count && pc.Items[idx].Pos < endPos) idx++;
                    var s = segs[i];
                    lines.Add(new Line
                    {
                        Start = start, End = idx, Top = s.VertPos, Height = s.VertSize, Spacing = s.Spacing,
                        Baseline = s.Baseline > 0 ? s.Baseline : (int)(s.VertSize * 0.85),
                        X = s.HorzPos, Width = s.HorzSize > 0 ? s.HorzSize : _colW,
                        Last = i == segs.Count - 1 || (idx > 0 && pc.Items[idx - 1].Kind == ItemKind.Break),
                        First = i == 0,
                    });
                }
                return lines;
            }

            private int ItemWidth(Item it, int pen)
            {
                switch (it.Kind)
                {
                    case ItemKind.Char: return it.Text != null ? Advance(_d, it.Text, it.Cs) : Advance(_d, it.Ch, it.Cs);
                    case ItemKind.Tab: { int t = _d.TabStopVal > 0 ? _d.TabStopVal : 4000; return t - (pen % t); }
                    case ItemKind.Object: return it.ObjW;
                    case ItemKind.AutoNum:
                    {
                        if (it.Mark == null) return Advance(_d, '0', it.Cs) * 2;
                        int w = 0;
                        foreach (string s in IterScalarStrings(it.Mark)) w += Advance(_d, s, it.Cs);
                        return w;
                    }
                    case ItemKind.NoteRef:
                    {
                        int w = 0;
                        foreach (string s in IterScalarStrings(it.Mark ?? "")) w += Advance(_d, s, it.Cs.Superscript());
                        return w;
                    }
                    default: return 0;
                }
            }

            private List<Line> LinesComputed(ParaContent pc, int width)
            {
                var ps = pc.Ps;
                var items = pc.Items;
                int af = Math.Max(1000, width - ps.Left - ps.Right - Math.Max(ps.Indent, 0));
                int ar = Math.Max(1000, width - ps.Left - ps.Right - Math.Max(-ps.Indent, 0));
                var lines = new List<Line>();
                int s = 0;
                bool firstLine = true;
                while (true)
                {
                    int avail = firstLine ? af : ar;
                    int pen = 0, spaces = 0, lastOk = -1, j = s, end = -1, next = -1;
                    bool forced = false;
                    while (j < items.Count)
                    {
                        var it = items[j];
                        if (it.Kind == ItemKind.Break) { end = j; next = j + 1; forced = true; break; }
                        int w = ItemWidth(it, pen);
                        if (it.Kind == ItemKind.Char && it.Text == null && it.Ch == ' ')
                        {
                            pen += w;
                            if (j > s) spaces += w;
                            lastOk = j + 1; j++; continue;
                        }
                        int lg = it.Kind == ItemKind.Char ? (it.Text != null ? LangIndex(it.Text) : LangIndex(it.Ch)) : 5;
                        if (ps.CharBreakMode && lg == 0 && j > s && items[j - 1].Kind == ItemKind.Char &&
                            (items[j - 1].Text != null ? LangIndex(items[j - 1].Text) : LangIndex(items[j - 1].Ch)) == 1 &&
                            (items[j - 1].Text != null || items[j - 1].Ch != ' '))
                            lastOk = j;
                        if (pen + w - spaces * ps.Condense / 100 > avail && j > s)
                        {
                            int brk = lastOk > s ? lastOk : j;
                            while (brk < items.Count && items[brk].Kind == ItemKind.Char && items[brk].Text == null && HwpxTextMeasure.IsLineStartForbidden(items[brk].Ch) && brk - 1 > s) brk--;
                            while (brk - 1 > s && items[brk - 1].Kind == ItemKind.Char && items[brk - 1].Text == null && HwpxTextMeasure.IsLineEndForbidden(items[brk - 1].Ch)) brk--;
                            end = brk; next = brk;
                            break;
                        }
                        pen += w; j++;
                        if (it.Kind != ItemKind.Char || (ps.CharBreakMode && lg == 0) || lg == 2 || lg == 3 || lg == 5) lastOk = j;
                    }
                    if (end < 0) { end = items.Count; next = items.Count; }
                    if (next <= s && !forced) { next = s + 1; end = Math.Max(end, next); }
                    end = Math.Min(end, items.Count);
                    lines.Add(MakeLine(pc, s, end, firstLine, width, end >= items.Count || forced));
                    firstLine = false;
                    if (next >= items.Count)
                    {
                        if (forced) lines.Add(MakeLine(pc, items.Count, items.Count, false, width, true));
                        break;
                    }
                    s = next;
                }
                if (lines.Count == 0) lines.Add(MakeLine(pc, 0, 0, true, width, true));
                return lines;
            }

            private Line MakeLine(ParaContent pc, int start, int end, bool first, int width, bool last)
            {
                var line = MakeLineInner(pc, start, end, first, width, last);
                line.First = first;
                return line;
            }

            private Line MakeLineInner(ParaContent pc, int start, int end, bool first, int width, bool last)
            {
                var ps = pc.Ps;
                int textH = 0, objH = 0;
                for (int i = start; i < end; i++)
                {
                    var it = pc.Items[i];
                    if (it.Kind == ItemKind.Object) objH = Math.Max(objH, it.ObjH);
                    else textH = Math.Max(textH, it.Cs.Height);
                }
                if (textH == 0) textH = (start < pc.Items.Count ? pc.Items[start].Cs : pc.FirstCs).Height;
                if (objH > 0 && end - start == pc.Items.Skip(start).Take(end - start).Count(i => i.Kind == ItemKind.Object)) textH = Math.Min(textH, objH);
                int h = Math.Max(textH, objH);
                int lx = ps.Left + (first ? Math.Max(ps.Indent, 0) : Math.Max(-ps.Indent, 0));
                return new Line
                {
                    Start = start, End = end, Height = h, Spacing = LineSpacing(ps, textH),
                    Baseline = objH > textH ? objH : (int)Math.Round(textH * 0.85),
                    X = lx, Width = Math.Max(1000, width - ps.Right - lx), Last = last,
                };
            }

            private static int LineSpacing(ParaStyle ps, int lh)
            {
                return HwpxTextMeasure.LineSpacing(ps.LineSpacingType, ps.LineSpacingValue, lh);
            }

            private static XElement InlineTableOnly(ParaContent pc, Line L)
            {
                XElement t = null;
                for (int i = L.Start; i < L.End; i++)
                {
                    var it = pc.Items[i];
                    if (it.Kind == ItemKind.Object && it.Obj.Name.LocalName == "tbl") { if (t != null) return null; t = it.Obj; }
                    else if (!(it.Kind == ItemKind.Char && char.IsWhiteSpace(it.Ch))) return null;
                }
                return t;
            }

            private int NaturalWidth(ParaContent pc, Line L, out int trailing)
            {
                int pen = 0; trailing = 0;
                int lastNonSpace = L.End - 1;
                while (lastNonSpace >= L.Start && pc.Items[lastNonSpace].Kind == ItemKind.Char && pc.Items[lastNonSpace].Ch == ' ') lastNonSpace--;
                for (int i = L.Start; i <= lastNonSpace; i++) pen += ItemWidth(pc.Items[i], pen);
                return pen;
            }

            private int AlignOffset(ParaContent pc, Line L, int avail)
            {
                int trailing;
                int nat = NaturalWidth(pc, L, out trailing);
                int extra = avail - nat;
                if (extra <= 0) return 0;
                switch (pc.Ps.Align)
                {
                    case "CENTER": return extra / 2;
                    case "RIGHT": return extra;
                    default: return 0;
                }
            }

            private void DrawLine(ParaContent pc, Line L, int originX, int originY, Page page, int pageNumber = 0, int depth = 0)
            {
                if (L.First && !string.IsNullOrEmpty(pc.Prefix))
                {
                    var ncs = pc.PrefixCs ?? (L.Start < pc.Items.Count ? pc.Items[L.Start].Cs : pc.FirstCs);
                    int nw = 0;
                    foreach (string scalar in IterScalarStrings(pc.Prefix)) nw += Advance(_d, scalar, ncs);
                    int gap = ncs.Height / 4;
                    float nx = originX + L.X - nw - gap;
                    if (nx < originX) nx = originX;
                    int nb = originY + L.Top + L.Baseline;
                    foreach (string scalar in IterScalarStrings(pc.Prefix))
                    {
                        int adv = Advance(_d, scalar, ncs);
                        if (!string.IsNullOrWhiteSpace(scalar)) AddGlyph(page, scalar, ncs, nx, nb, adv);
                        nx += adv;
                    }
                }
                if (L.End <= L.Start) return;
                int trailing;
                int nat = NaturalWidth(pc, L, out trailing);
                int extra = L.Width - nat;
                string align = pc.Ps.Align;
                int x = originX + L.X;
                float spaceAdd = 0, charAdd = 0;
                int lastNonSpace = L.End - 1;
                while (lastNonSpace >= L.Start && pc.Items[lastNonSpace].Kind == ItemKind.Char && pc.Items[lastNonSpace].Text == null && pc.Items[lastNonSpace].Ch == ' ') lastNonSpace--;
                if (extra > 0)
                {
                    if (align == "CENTER") x += extra / 2;
                    else if (align == "RIGHT") x += extra;
                    else if ((align == "JUSTIFY" && !L.Last) || align == "DISTRIBUTE" || (align == "DISTRIBUTE_SPACE" && !L.Last))
                    {
                        int spaces = 0, gaps = 0;
                        for (int i = L.Start; i <= lastNonSpace; i++)
                        {
                            if (pc.Items[i].Kind == ItemKind.Char && pc.Items[i].Text == null && pc.Items[i].Ch == ' ') spaces++;
                            if (i > L.Start) gaps++;
                        }
                        if (align == "JUSTIFY" && spaces > 0) spaceAdd = (float)extra / spaces;
                        else if (gaps > 0) charAdd = (float)extra / gaps;
                    }
                }
                int baseY = originY + L.Top + L.Baseline;
                float pen = x;
                int penInt = 0;
                for (int i = L.Start; i < L.End; i++)
                {
                    var it = pc.Items[i];
                    int w = ItemWidth(it, penInt);
                    if (it.Kind == ItemKind.Char)
                    {
                        if (it.Text != null || (!char.IsWhiteSpace(it.Ch) && it.Ch != ' '))
                            AddGlyph(page, it.Text ?? (char.IsSurrogate(it.Ch) ? "\uFFFD" : it.Ch.ToString()), it.Cs, pen, baseY, w);
                        else
                        {
                            // an invisible space glyph keeps word gaps when text is copied out of the PDF
                            if (it.Ch == ' ' || it.Ch == ' ' || it.Ch == '　')
                                page.Ops.Add(new GlyphOp { X = pen, Y = baseY, Size = it.Cs.Height, ScaleX = 1, Text = " ", Style = it.Cs, Lang = 1 });
                            AddDecorations(page, it.Cs, pen, baseY, w);
                        }
                    }
                    else if (it.Kind == ItemKind.NoteRef)
                    {
                        // the number in the text is a raised small number (hp:autoNumFormat supscript is about the
                        // number inside the note, per the HWP 5.0 footnote shape description)
                        var sup = it.Cs.Superscript();
                        int rise = (int)Math.Round(it.Cs.Height * 0.35);
                        float px = pen;
                        foreach (string scalar in IterScalarStrings(it.Mark ?? ""))
                        {
                            int adv = Advance(_d, scalar, sup);
                            AddGlyph(page, scalar, sup, px, baseY - rise, adv);
                            px += adv;
                        }
                        if (!page.Notes.Any(n => n.Obj == it.Obj)) page.Notes.Add(it);
                    }
                    else if (it.Kind == ItemKind.AutoNum && it.Mark != null)
                    {
                        float px = pen;
                        foreach (string scalar in IterScalarStrings(it.Mark))
                        {
                            int adv = Advance(_d, scalar, it.Cs);
                            AddGlyph(page, scalar, it.Cs, px, baseY, adv);
                            px += adv;
                        }
                    }
                    else if (it.Kind == ItemKind.AutoNum)
                    {
                        string num = pageNumber > 0 ? (it.NumType == "TOTAL_PAGE" ? "" : pageNumber.ToString(CultureInfo.InvariantCulture)) : "";
                        if (it.NumType == "TOTAL_PAGE" && pageNumber > 0) num = _pages.Count.ToString(CultureInfo.InvariantCulture);
                        float px = pen;
                        foreach (string scalar in IterScalarStrings(num))
                        {
                            int adv = Advance(_d, scalar, it.Cs);
                            AddGlyph(page, scalar, it.Cs, px, baseY, adv);
                            px += adv;
                        }
                        w = (int)(px - pen);
                    }
                    else if (it.Kind == ItemKind.Object)
                    {
                        int ox = (int)pen + Om(it.Obj, "left");
                        int oy = originY + L.Top + Math.Max(0, L.Baseline - (it.ObjH - Om(it.Obj, "top") - Om(it.Obj, "bottom")) - Om(it.Obj, "bottom"));
                        if (it.Obj.Name.LocalName == "tbl") oy = originY + L.Top + Om(it.Obj, "top");
                        if (it.Obj.Name.LocalName == "tbl") DrawTableAt(it.Obj, ox, oy, page, depth);
                        else DrawObject(it.Obj, ox, oy, page, depth);
                    }
                    pen += w;
                    penInt += w;
                    if (i < lastNonSpace)
                    {
                        if (it.Kind == ItemKind.Char && it.Text == null && it.Ch == ' ') pen += spaceAdd;
                        pen += charAdd;
                    }
                }
            }

            private void AddGlyph(Page page, string text, CharStyle cs, float x, int baseY, int advance)
            {
                string safeText = string.IsNullOrEmpty(text) ? "\uFFFD" : text;
                int lang = LangIndex(safeText);
                float size = cs.Height * cs.RelSz[lang] / 100f;
                float y = baseY - cs.Height * cs.Offset[lang] / 100f;
                if (cs.Shade.HasValue) page.Ops.Add(new RectOp { X = x, Y = baseY - cs.Height * 0.85f, W = advance, H = cs.Height, Color = cs.Shade.Value });
                page.Ops.Add(new GlyphOp { X = x, Y = y, Size = size, ScaleX = cs.Ratio[lang] / 100f, Text = safeText, Style = cs, Lang = lang });
                AddDecorations(page, cs, x, baseY, advance);
            }

            private static void AddDecorations(Page page, CharStyle cs, float x, int baseY, int advance)
            {
                if (cs.Underline == "BOTTOM" || cs.Underline == "CENTER" || cs.Underline == "TOP")
                {
                    float uy = cs.Underline == "BOTTOM" ? baseY + cs.Height * 0.1f : cs.Underline == "TOP" ? baseY - cs.Height * 0.85f : baseY - cs.Height * 0.3f;
                    page.Ops.Add(new LineOp { X1 = x, Y1 = uy, X2 = x + advance, Y2 = uy, Width = Math.Max(20, cs.Height * 0.05f), Color = cs.UnderlineColor, Type = "SOLID" });
                }
                if (cs.Strike)
                {
                    float sy = baseY - cs.Height * 0.3f;
                    page.Ops.Add(new LineOp { X1 = x, Y1 = sy, X2 = x + advance, Y2 = sy, Width = Math.Max(20, cs.Height * 0.05f), Color = cs.StrikeColor, Type = "SOLID" });
                }
            }

            public List<Page> Pages { get { return _pages; } }
        }
    }
}
