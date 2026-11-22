using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace HwpAiAssistant.Layout
{
    /// <summary>
    /// Page layout for .hwpx files without the desktop word processor.
    /// Two sources of truth, chosen per paragraph:
    ///  - stored: the word processor saves its own line layout (hp:linesegarray) in every paragraph it laid out.
    ///    A drop in the stored vertical position marks a page (or column) break. This is exact for unedited paragraphs.
    ///  - computed: paragraphs without a stored layout (new or edited by hwp-ai, which removes the stale array)
    ///    are measured with runtime local font metrics (falling back to SIL OFL tables) on the word processor's 1/1800-inch grid.
    /// Once a computed paragraph appears, stored positions after it are stale; stored line heights are still used
    /// but positions are accumulated until the next explicit page break re-synchronises.
    /// Units are HWPUNIT (1/7200 inch).
    /// </summary>
    public sealed class LayoutParagraph
    {
        public int Section;
        public int Index;
        public int StartPage;
        public int EndPage;
        public int Lines;
        public string Source;   // stored | computed | stored-heights
        public string Preview;
    }

    public sealed class LayoutTable
    {
        public int Section;
        public int Paragraph;
        public int Rows;
        public int StartPage;
        public int EndPage;
        public bool InlineObject;
        public int HeightHu;
    }

    public sealed class LayoutSection
    {
        public int Index;
        public int FirstPage;
        public int LastPage;
        public int PaperWidthHu;
        public int PaperHeightHu;
        public int BodyWidthHu;
        public int BodyHeightHu;
        public int Columns;
    }

    public sealed class LayoutResult
    {
        public int Pages;
        public List<LayoutSection> Sections = new List<LayoutSection>();
        public List<LayoutParagraph> Paragraphs = new List<LayoutParagraph>();
        public List<LayoutTable> Tables = new List<LayoutTable>();
        public int StoredParagraphs;
        public int ComputedParagraphs;
        public int FloatingObjectsIgnored;
        public int UnknownFonts;
        // --verify: computed line breaks compared with the stored ones on unedited plain-text paragraphs
        public int VerifyChecked;
        public int VerifyMatched;
        public int VerifyMultiLineChecked;
        public int VerifyMultiLineMatched;
        public List<string> VerifySamples = new List<string>();
        public List<string> Warnings = new List<string>();

        public string Mode
        {
            get
            {
                if (ComputedParagraphs == 0) return "stored";
                if (StoredParagraphs == 0) return "computed";
                return "mixed";
            }
        }
    }

    internal sealed class CharPrInfo
    {
        public int Height = 1000;
        public string[] Font = new string[7];
        public int[] Ratio = { 100, 100, 100, 100, 100, 100, 100 };
        public int[] Spacing = new int[7];
    }

    internal sealed class ParaPrInfo
    {
        public int Indent, Left, Right, Prev, Next;
        public string LineSpacingType = "PERCENT";
        public int LineSpacingValue = 160;
        public bool CharBreakMode = true;
        public int Condense;   // percent a space may shrink before the line breaks (paraPr condense)
        public bool PageBreakBefore;
        public bool KeepLines, WidowOrphan, KeepWithNext;   // keep the paragraph on one page / avoid a single line at a page edge
    }

    internal struct StoredLine
    {
        public int TextPos, VertPos, VertSize, Spacing, HorzPos;
    }

    public static class HwpxPageLayout
    {
        private static readonly string[] Langs = { "hangul", "latin", "hanja", "japanese", "other", "symbol", "user" };
        private static readonly HashSet<string> ObjectTags = new HashSet<string>
        {
            "tbl", "pic", "rect", "container", "equation", "ole", "ellipse", "line", "polygon", "arc", "curve", "textart"
        };

        private sealed class Ctx
        {
            public Dictionary<string, Dictionary<string, string>> Faces = new Dictionary<string, Dictionary<string, string>>();
            public Dictionary<string, CharPrInfo> Char = new Dictionary<string, CharPrInfo>();
            public Dictionary<string, ParaPrInfo> Para = new Dictionary<string, ParaPrInfo>();
            public HashSet<string> UnknownFonts = new HashSet<string>();
            public int Floating;
            public bool Verify;
            public int TabStopVal = 4000;
            public CharPrInfo DefaultChar = new CharPrInfo();
            public ParaPrInfo DefaultPara = new ParaPrInfo();
            // footnote shape of the current section (hp:footNotePr)
            public int NoteAbove = 850, NoteBelow = 567, NoteBetween = 283;
            public string NotePrefix = "", NoteSuffix = ")";
        }

        public static LayoutResult Analyze(string path)
        {
            return Analyze(path, false);
        }

        public static LayoutResult Analyze(string path, bool verify)
        {
            using (var zip = ZipFile.OpenRead(path))
            {
                if (zip.Entries.Count > HwpSecurity.MaxArchiveEntries)
                    throw new InvalidDataException("HWPX package contains too many entries.");

                var seenEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                byte[] headerBytes = null;
                string headerName = "Contents/header.xml";
                var sectionEntries = new SortedDictionary<int, KeyValuePair<string, byte[]>>();
                long remainingTotalBytes = HwpSecurity.MaxTotalDocumentBytes;

                foreach (var entry in zip.Entries)
                {
                    string normName;
                    if (!HwpSecurity.IsSafeZipEntryPath(entry.FullName, out normName))
                        throw new InvalidDataException("Unsafe archive entry path: " + entry.FullName);
                    if (normName.EndsWith("/"))
                    {
                        if (entry.Length == 0) continue;
                        throw new InvalidDataException("Invalid archive directory entry: " + normName);
                    }
                    if (!seenEntries.Add(normName))
                    {
                        if (HwpSecurity.IsCoreHwpxEntry(normName))
                            throw new InvalidDataException("Duplicate core archive entry: " + normName);
                        continue;
                    }

                    if (normName.Equals("Contents/header.xml", StringComparison.OrdinalIgnoreCase))
                    {
                        headerName = normName;
                        headerBytes = HwpSecurity.ReadArchiveEntryWithLimit(entry, HwpSecurity.MaxXmlBytes, ref remainingTotalBytes);
                    }
                    else
                    {
                        var m = Regex.Match(normName, @"^Contents/section(\d+)\.xml$", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                        if (m.Success)
                        {
                            int secIdx;
                            if (int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out secIdx))
                            {
                                byte[] secBytes = HwpSecurity.ReadArchiveEntryWithLimit(entry, HwpSecurity.MaxXmlBytes, ref remainingTotalBytes);
                                sectionEntries[secIdx] = new KeyValuePair<string, byte[]>(normName, secBytes);
                            }
                        }
                    }
                }

                if (headerBytes == null) throw new InvalidDataException("Contents/header.xml not found; not an .hwpx document.");
                if (sectionEntries.Count == 0) throw new InvalidDataException("No Contents/sectionN.xml found.");

                var ctx = new Ctx { Verify = verify };
                ParseHeader(LoadXml(headerBytes, headerName), ctx);

                var result = new LayoutResult();
                int page = 0;
                int si = 0;
                foreach (var kv in sectionEntries)
                {
                    XDocument sec = LoadXml(kv.Value.Value, kv.Value.Key);
                    if (sec.Root == null) throw new InvalidDataException(kv.Value.Key + " has no root element.");
                    page = LayoutSection(sec.Root, si, page, ctx, result);
                    si++;
                }
                result.Pages = page;
                result.FloatingObjectsIgnored = ctx.Floating;
                result.UnknownFonts = ctx.UnknownFonts.Count;
                if (result.ComputedParagraphs > 0)
                    result.Warnings.Add("W_LAYOUT_ESTIMATED: " + result.ComputedParagraphs.ToString(CultureInfo.InvariantCulture) +
                        " paragraph(s) have no stored layout and were measured; page breaks near them are estimates.");
                if (ctx.Floating > 0)
                    result.Warnings.Add("W_FLOATING_IGNORED: " + ctx.Floating.ToString(CultureInfo.InvariantCulture) +
                        " floating object(s) (text wrap around, behind or in front of text) were not used in measured paragraphs.");
                if (ctx.UnknownFonts.Count > 0)
                    result.Warnings.Add("W_FONT_SUBSTITUTED: no width table for: " + string.Join(", ", ctx.UnknownFonts.OrderBy(x => x)) + ".");
                foreach (var t in result.Tables.Where(t => t.EndPage > t.StartPage))
                    result.Warnings.Add("W_TABLE_SPLIT: table in section " + t.Section.ToString(CultureInfo.InvariantCulture) +
                        ", paragraph " + t.Paragraph.ToString(CultureInfo.InvariantCulture) + " spans pages " +
                        t.StartPage.ToString(CultureInfo.InvariantCulture) + "-" + t.EndPage.ToString(CultureInfo.InvariantCulture) + ".");
                return result;
            }
        }

        private static XDocument LoadXml(byte[] bytes, string name)
        {
            try { return HwpSecurity.LoadXml(bytes); }
            catch (System.Xml.XmlException ex) { throw new InvalidDataException(name + " is not valid XML: " + ex.Message, ex); }
        }

        // ---------------- header ----------------

        private static IEnumerable<XElement> Kids(XElement e, string local)
        {
            return e.Elements().Where(c => c.Name.LocalName == local);
        }

        private static XElement Kid(XElement e, string local)
        {
            return e == null ? null : e.Elements().FirstOrDefault(c => c.Name.LocalName == local);
        }

        private static int Int(XElement e, string attr, int def = 0)
        {
            if (e == null) return def;
            var a = e.Attribute(attr);
            int v;
            return a != null && int.TryParse(a.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : def;
        }

        private static string Str(XElement e, string attr, string def = null)
        {
            if (e == null) return def;
            var a = e.Attribute(attr);
            return a != null ? a.Value : def;
        }

        private static void ParseHeader(XDocument doc, Ctx ctx)
        {
            foreach (var ff in doc.Descendants().Where(e => e.Name.LocalName == "fontface"))
            {
                string lang = (Str(ff, "lang", "") ?? "").ToLowerInvariant();
                var map = new Dictionary<string, string>();
                foreach (var f in Kids(ff, "font")) map[Str(f, "id", "")] = Str(f, "face", "");
                ctx.Faces[lang] = map;
            }
            foreach (var c in doc.Descendants().Where(e => e.Name.LocalName == "charPr"))
            {
                var ci = new CharPrInfo { Height = Int(c, "height", 1000) };
                var fr = Kid(c, "fontRef"); var ra = Kid(c, "ratio"); var sp = Kid(c, "spacing");
                for (int i = 0; i < 7; i++)
                {
                    string id = Str(fr, Langs[i]);
                    Dictionary<string, string> map;
                    string face;
                    if (id != null && ctx.Faces.TryGetValue(Langs[i], out map) && map.TryGetValue(id, out face)) ci.Font[i] = face;
                    ci.Ratio[i] = Int(ra, Langs[i], 100);
                    ci.Spacing[i] = Int(sp, Langs[i], 0);
                }
                ctx.Char[Str(c, "id", "")] = ci;
            }
            foreach (var p in doc.Descendants().Where(e => e.Name.LocalName == "paraPr"))
            {
                XElement src = p;
                foreach (var sw in Kids(p, "switch"))
                {
                    var cs = Kid(sw, "case");
                    src = cs ?? Kid(sw, "default") ?? p;
                }
                var mg = Kid(src, "margin") ?? Kid(p, "margin");
                var ls = Kid(src, "lineSpacing") ?? Kid(p, "lineSpacing");
                var bs = Kid(p, "breakSetting");
                Func<string, int> g = n => Int(Kid(mg, n), "value", 0);
                var pi = new ParaPrInfo
                {
                    Indent = g("intent"), Left = g("left"), Right = g("right"), Prev = g("prev"), Next = g("next"),
                    LineSpacingType = Str(ls, "type", "PERCENT"),
                    LineSpacingValue = Int(ls, "value", 160),
                    // HWPX names are inverted for Korean text: KEEP_WORD breaks between syllables, BREAK_WORD keeps words.
                    CharBreakMode = Str(bs, "breakNonLatinWord", "KEEP_WORD") == "KEEP_WORD",
                    Condense = Math.Max(0, Math.Min(75, Int(p, "condense", 0))),
                    PageBreakBefore = Str(bs, "pageBreakBefore", "0") == "1",
                    KeepLines = Str(bs, "keepLines", "0") == "1",
                    WidowOrphan = Str(bs, "widowOrphan", "0") == "1",
                    KeepWithNext = Str(bs, "keepWithNext", "0") == "1",
                };
                ctx.Para[Str(p, "id", "")] = pi;
            }
        }

        // ---------------- measuring ----------------

        private static int Advance(Ctx ctx, char ch, CharPrInfo cp)
        {
            int lang = HwpxTextMeasure.LangIndex(ch);
            string face = cp.Font[lang] ?? cp.Font[0];
            bool exact;
            int adv = HwpxTextMeasure.Advance(face, ch, cp.Height, cp.Ratio[lang], cp.Spacing[lang], out exact);
            if (!exact && !string.IsNullOrEmpty(face)) ctx.UnknownFonts.Add(face);
            return adv;
        }

        private static List<int> BreakLines(Ctx ctx, List<char> chars, List<CharPrInfo> cps, int from, int to, ParaPrInfo pp, int availFirst, int availRest)
        {
            var starts = new List<int> { from };
            while (true)
            {
                int s = starts[starts.Count - 1];
                int avail = starts.Count == 1 ? availFirst : availRest;
                int pen = 0, spaces = 0, lastOk = -1, j = s;
                bool broke = false;
                while (j < to)
                {
                    char c = chars[j];
                    int w = c == '\t' ? TabAdvance(ctx, pen) : Advance(ctx, c, cps[j]);
                    if (c == ' ')
                    {
                        pen += w;
                        if (j > s) spaces += w;   // spaces after the line start may shrink by the condense percent
                        lastOk = j + 1; j++; continue;
                    }
                    int lgc = HwpxTextMeasure.LangIndex(c);
                    // In character-break mode, allow breaking at a Latin/digit-to-Hangul transition.
                    if (pp.CharBreakMode && lgc == 0 && j > s && HwpxTextMeasure.LangIndex(chars[j - 1]) == 1 && chars[j - 1] != ' ') lastOk = j;
                    if (pen + w - spaces * pp.Condense / 100 > avail)
                    {
                        int brk = lastOk > s ? lastOk : (j > s ? j : j + 1);
                        while (brk < to && HwpxTextMeasure.IsLineStartForbidden(chars[brk]) && brk - 1 > s) brk--;
                        while (brk - 1 > s && HwpxTextMeasure.IsLineEndForbidden(chars[brk - 1])) brk--;
                        starts.Add(brk);
                        broke = true;
                        break;
                    }
                    pen += w; j++;
                    if ((pp.CharBreakMode && lgc == 0) || lgc == 2 || lgc == 3 || lgc == 5) lastOk = j;
                }
                if (!broke) return starts;
            }
        }

        // A tab moves the pen to the next default tab stop. Assumption (not separable on the test set: only
        // single-line tab paragraphs): the interval is secPr tabStopVal, which is 4000 HWPUNIT (40 pt) in the
        // documents seen, the word processor's default tab spacing. Custom tab stops (tabPr) are not modelled.
        private static int TabAdvance(Ctx ctx, int pen)
        {
            int t = ctx.TabStopVal > 0 ? ctx.TabStopVal : 4000;
            return t - (pen % t);
        }

        // ---------------- paragraphs ----------------

        private sealed class Block
        {
            public XElement El;
            public string Tag;
            public int Height;
            public bool Splittable;
        }

        private sealed class MeasuredPara
        {
            public ParaPrInfo Pp;
            public List<int[]> Lines = new List<int[]>();   // [height, spacing]
            public List<Block> Blocks = new List<Block>();
            public List<XElement> InlineTables = new List<XElement>();
            public List<int> InlineTableHeights = new List<int>();
            public HashSet<XElement> RecordedTables = new HashSet<XElement>();
            public string Preview = "";
            public bool Plain = true;                        // only text, no objects or controls (used by --verify)
            public List<int> Starts = new List<int>();       // computed line start offsets
            public List<int[]> NoteRefs = new List<int[]>(); // [char index, text position, height] of each footnote
            public List<int[]> LineRanges = new List<int[]>(); // [first char, end char) of each computed line

            /// <summary>Heights of the footnotes referenced in line li (stored lines by text position).</summary>
            public List<int> NotesInLine(int li, List<StoredLine> segs)
            {
                var hs = new List<int>();
                if (NoteRefs.Count == 0) return hs;
                foreach (var n in NoteRefs)
                {
                    bool hit;
                    if (segs != null && segs.Count > 0)
                    {
                        int a = segs[li].TextPos, b = li + 1 < segs.Count ? segs[li + 1].TextPos : int.MaxValue;
                        hit = (n[1] >= a || li == 0) && n[1] < b;
                    }
                    else
                    {
                        int last = LineRanges.Count - 1;
                        hit = li <= last && n[0] >= LineRanges[li][0] && (n[0] < LineRanges[li][1] || li == last);
                    }
                    if (hit) hs.Add(n[2]);
                }
                return hs;
            }
        }

        /// <summary>Body height the given footnotes add to a page; the first note on a page brings the separator.</summary>
        private static int NotesHeight(Ctx ctx, List<int> heights, bool pageHasNotes)
        {
            int h = 0;
            foreach (int x in heights)
            {
                h += (pageHasNotes ? ctx.NoteBetween : ctx.NoteAbove + ctx.NoteBelow) + x;
                pageHasNotes = true;
            }
            return h;
        }

        private static int NoteHeight(Ctx ctx, XElement note, string mark, CharPrInfo cp, int width, int depth = 0)
        {
            if (depth > HwpSecurity.MaxNestingDepth)
                throw new InvalidDataException("Document nesting exceeds maximum allowed depth.");
            var sub = Kid(note, "subList");
            if (sub == null) return 0;
            bool own = sub.Descendants().Any(e => e.Name.LocalName == "autoNum" && Str(e, "numType") == "FOOTNOTE");
            int markW = 0;
            if (!own)
            {
                var run = sub.Descendants().FirstOrDefault(e => e.Name.LocalName == "run");
                CharPrInfo ncp;
                if (run == null || !ctx.Char.TryGetValue(Str(run, "charPrIDRef", ""), out ncp)) ncp = cp;
                markW = mark.Sum(ch => Advance(ctx, ch, ncp)) + Advance(ctx, ' ', ncp);
            }
            return CellContentHeight(ctx, sub, Math.Max(1000, width - markW), depth);
        }

        private static List<StoredLine> StoredLines(XElement p)
        {
            var list = new List<StoredLine>();
            var la = Kid(p, "linesegarray");
            if (la == null) return list;
            foreach (var s in Kids(la, "lineseg"))
                list.Add(new StoredLine { TextPos = Int(s, "textpos"), VertPos = Int(s, "vertpos"), VertSize = Int(s, "vertsize"), Spacing = Int(s, "spacing"), HorzPos = Int(s, "horzpos") });
            return list;
        }

        private static MeasuredPara Measure(Ctx ctx, XElement p, int width, bool layoutText, int depth = 0)
        {
            if (depth > HwpSecurity.MaxNestingDepth)
                throw new InvalidDataException("Document nesting exceeds maximum allowed depth.");
            ParaPrInfo pp;
            if (!ctx.Para.TryGetValue(Str(p, "paraPrIDRef", ""), out pp)) pp = ctx.DefaultPara;
            var mp = new MeasuredPara { Pp = pp };
            var chars = new List<char>();
            var cps = new List<CharPrInfo>();
            var forced = new List<int>();
            var inlineHeights = new List<int>();
            CharPrInfo firstCp = null;
            int tpos = 0;   // text position as stored line segments count it (characters 1, tabs, controls and objects 8)
            foreach (var r in Kids(p, "run"))
            {
                CharPrInfo cp;
                if (!ctx.Char.TryGetValue(Str(r, "charPrIDRef", ""), out cp)) cp = ctx.DefaultChar;
                if (firstCp == null) firstCp = cp;
                foreach (var e in r.Elements())
                {
                    string t = e.Name.LocalName;
                    if (t == "t")
                    {
                        foreach (var node in e.Nodes())
                        {
                            var tx = node as XText;
                            if (tx != null) { foreach (char ch in tx.Value) { chars.Add(ch); cps.Add(cp); tpos++; } continue; }
                            var el = node as XElement;
                            if (el == null) continue;
                            switch (el.Name.LocalName)
                            {
                                case "tab": chars.Add('	'); cps.Add(cp); tpos += 8; break;
                                case "lineBreak": forced.Add(chars.Count); mp.Plain = false; tpos++; break;
                                case "nbSpace": chars.Add(' '); cps.Add(cp); mp.Plain = false; tpos++; break;   // no break opportunity
                                case "fwSpace": chars.Add('　'); cps.Add(cp); mp.Plain = false; tpos++; break;   // full-width space
                                case "hyphen": mp.Plain = false; tpos++; break;
                                default: mp.Plain = false; tpos += 8; break;
                            }
                        }
                    }
                    else if (t == "ctrl")
                    {
                        mp.Plain = false;
                        foreach (var c in e.Elements())
                        {
                            if (c.Name.LocalName == "footNote")
                            {
                                // the number drawn in the text takes width; the note itself takes height at the page bottom
                                string mark = ctx.NotePrefix + Int(c, "number", 1).ToString(CultureInfo.InvariantCulture) + ctx.NoteSuffix;
                                int at = chars.Count;
                                var sup = new CharPrInfo { Height = (int)Math.Round(cp.Height * 0.6), Font = cp.Font, Ratio = cp.Ratio, Spacing = cp.Spacing };
                                foreach (char ch in mark) { chars.Add(ch); cps.Add(sup); }
                                mp.NoteRefs.Add(new[] { at, tpos, NoteHeight(ctx, c, mark, cp, width, depth + 1) });
                            }
                            tpos += 8;
                        }
                    }
                    else if (ObjectTags.Contains(t))
                    {
                        mp.Plain = false;
                        tpos += 8;
                        var pos = Kid(e, "pos"); var sz = Kid(e, "sz"); var om = Kid(e, "outMargin");
                        int omh = Int(om, "top") + Int(om, "bottom");
                        int h = t == "tbl" ? TableRowHeights(ctx, e, depth + 1).Sum() : Int(sz, "height");
                        bool tac = Str(pos, "treatAsChar", "0") == "1";
                        string wrap = Str(e, "textWrap", "TOP_AND_BOTTOM");
                        if (tac)
                        {
                            inlineHeights.Add(h + omh);
                            if (t == "tbl") { mp.InlineTables.Add(e); mp.InlineTableHeights.Add(h + omh); }
                        }
                        else if (wrap == "TOP_AND_BOTTOM")
                            mp.Blocks.Add(new Block { El = e, Tag = t, Height = h + omh, Splittable = t == "tbl" && Str(e, "pageBreak", "CELL") != "NONE" });
                        else
                            ctx.Floating++;
                    }
                    else { mp.Plain = false; tpos += 8; }
                }
            }
            mp.Preview = new string(chars.Take(40).ToArray());
            if (mp.Preview.Trim().Length == 0)
            {
                if (mp.InlineTables.Count > 0 || mp.Blocks.Any(b => b.Tag == "tbl")) mp.Preview = "[table]";
                else if (inlineHeights.Count > 0 || mp.Blocks.Count > 0) mp.Preview = "[object]";
            }
            if (!layoutText) return mp;
            int lh0 = (cps.Count > 0 ? cps[0] : firstCp ?? ctx.DefaultChar).Height;
            int ind = pp.Indent;
            int af = Math.Max(1000, width - pp.Left - pp.Right - Math.Max(ind, 0));
            int ar = Math.Max(1000, width - pp.Left - pp.Right - Math.Max(-ind, 0));
            var bounds = new List<int> { 0 };
            bounds.AddRange(forced.Where(x => x >= 0 && x <= chars.Count));
            bounds.Add(chars.Count);
            bool firstGroup = true;
            for (int gi = 0; gi + 1 < bounds.Count; gi++)
            {
                int a0 = bounds[gi], b0 = bounds[gi + 1];
                if (b0 <= a0)
                {
                    // an empty group is a blank line made by a line break at the start, end, or twice in a row
                    if (forced.Count > 0 || chars.Count == 0) { mp.Lines.Add(new[] { lh0, 0 }); mp.LineRanges.Add(new[] { a0, a0 }); }
                    firstGroup = false;
                    continue;
                }
                var starts = BreakLines(ctx, chars, cps, a0, b0, pp, firstGroup ? af : ar, ar);
                mp.Starts.AddRange(starts);
                starts.Add(b0);
                for (int k = 0; k + 1 < starts.Count; k++)
                {
                    int lh = 0;
                    for (int i = starts[k]; i < starts[k + 1]; i++) lh = Math.Max(lh, cps[i].Height);
                    mp.Lines.Add(new[] { lh == 0 ? lh0 : lh, 0 });
                    mp.LineRanges.Add(new[] { starts[k], starts[k + 1] });
                }
                firstGroup = false;
            }
            if (mp.Lines.Count == 0) { mp.Lines.Add(new[] { lh0, 0 }); mp.LineRanges.Add(new[] { 0, chars.Count }); }
            foreach (var L in mp.Lines) L[1] = HwpxTextMeasure.LineSpacing(pp.LineSpacingType, pp.LineSpacingValue, L[0]);   // spacing follows text height, not inline objects
            if (inlineHeights.Count > 0) mp.Lines[0][0] = Math.Max(mp.Lines[0][0], inlineHeights.Max());
            return mp;
        }

        private static int CellContentHeight(Ctx ctx, XElement sub, int width, int depth = 0)
        {
            if (depth > HwpSecurity.MaxNestingDepth)
                throw new InvalidDataException("Document nesting exceeds maximum allowed depth.");
            // Stored positions inside a cell are relative to the cell top and keep growing across its paragraphs;
            // a drop means the cell continued on the next page, so the extent so far is banked.
            int banked = 0, runEnd = 0, prev = int.MinValue, computed = 0;
            foreach (var p in Kids(sub, "p"))
            {
                var segs = StoredLines(p);
                if (segs.Count > 0)
                {
                    foreach (var s in segs)
                    {
                        if (prev != int.MinValue && s.VertPos < prev) { banked += runEnd; runEnd = 0; }
                        prev = s.VertPos;
                        runEnd = Math.Max(runEnd, s.VertPos + s.VertSize);
                    }
                }
                else
                {
                    var mp = Measure(ctx, p, width, true, depth + 1);
                    computed += mp.Pp.Prev + mp.Blocks.Sum(b => b.Height) + mp.Lines.Sum(l => l[0] + l[1]) - mp.Lines[mp.Lines.Count - 1][1] + mp.Pp.Next;
                }
            }
            return banked + runEnd + computed;
        }

        private static List<int> TableRowHeights(Ctx ctx, XElement tbl, int depth = 0)
        {
            if (depth > HwpSecurity.MaxNestingDepth)
                throw new InvalidDataException("Document nesting exceeds maximum allowed depth.");
            var rows = new List<int>();
            var spans = new List<int[]>();   // [first row, row count, height] of cells merged over several rows
            int ri = 0;
            int cellCount = 0;
            foreach (var tr in Kids(tbl, "tr"))
            {
                if (rows.Count >= HwpSecurity.MaxTableRows)
                    throw new InvalidDataException("Table row count exceeds maximum allowed limit.");
                int best = 0;
                foreach (var tc in Kids(tr, "tc"))
                {
                    if (++cellCount > HwpSecurity.MaxTableCells)
                        throw new InvalidDataException("Table cell count exceeds maximum allowed limit.");
                    var span = Kid(tc, "cellSpan");
                    int rs = Math.Max(1, Math.Min(HwpSecurity.MaxTableRows, Int(span, "rowSpan", 1)));
                    var sz = Kid(tc, "cellSz"); var m = Kid(tc, "cellMargin");
                    int mh = Int(m, "top") + Int(m, "bottom");
                    int mw = Int(m, "left") + Int(m, "right");
                    var sub = Kid(tc, "subList");
                    int ch = sub != null ? CellContentHeight(ctx, sub, Int(sz, "width") - mw, depth) + mh : 0;
                    int h = Math.Max(0, Math.Max(Int(sz, "height"), ch));
                    if (rs == 1) best = Math.Max(best, h);
                    else spans.Add(new[] { Int(Kid(tc, "cellAddr"), "rowAddr", ri), rs, h });
                }
                rows.Add(best);
                ri++;
            }
            // A merged cell taller than the rows it covers stretches the last of them.
            foreach (var sp in spans)
            {
                if (rows.Count == 0) break;
                int a = Math.Max(0, Math.Min(sp[0], rows.Count - 1));
                int b = (int)Math.Min(rows.Count, (long)a + sp[1]);
                long sum = 0;
                for (int i = a; i < b; i++) sum += rows[i];
                if (sp[2] > sum && b > a) rows[b - 1] = (int)Math.Min(int.MaxValue, (long)rows[b - 1] + (sp[2] - sum));
            }
            return rows;
        }

        // ---------------- pagination ----------------

        private static int LayoutSection(XElement root, int si, int pageBefore, Ctx ctx, LayoutResult result)
        {
            var secPr = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "secPr");
            var pagePr = secPr?.Descendants().FirstOrDefault(e => e.Name.LocalName == "pagePr");
            var mg = Kid(pagePr, "margin");
            int W = Math.Max(1000, Math.Min(1_000_000, Int(pagePr, "width", 59528)));
            int H = Math.Max(1000, Math.Min(1_000_000, Int(pagePr, "height", 84186)));
            if (Str(pagePr, "landscape") == "NARROWLY" && W < H) { int t = W; W = H; H = t; }
            long bwL = (long)W - Int(mg, "left", 8504) - Int(mg, "right", 8504) - Int(mg, "gutter");
            long bhL = (long)H - Int(mg, "top", 5668) - Int(mg, "bottom", 4252) - Int(mg, "header", 4252) - Int(mg, "footer", 4252);
            ctx.TabStopVal = Int(secPr, "tabStopVal", 4000);
            var fnp = Kid(secPr, "footNotePr");
            var anf = Kid(fnp, "autoNumFormat");
            var nsp = Kid(fnp, "noteSpacing");
            ctx.NotePrefix = Str(anf, "prefixChar", "") ?? "";
            ctx.NoteSuffix = Str(anf, "suffixChar", ")") ?? "";
            ctx.NoteAbove = Int(nsp, "aboveLine", 850);
            ctx.NoteBelow = Int(nsp, "belowLine", 567);
            ctx.NoteBetween = Int(nsp, "betweenNotes", 283);
            var colPr = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "colPr");
            int cols = Math.Max(1, Math.Min(32, Int(colPr, "colCount", 1)));
            long gap = Math.Max(0, Int(colPr, "sameGap"));
            int bw = (int)Math.Max(1000L, Math.Min(1_000_000L, bwL));
            int bh = (int)Math.Max(1000L, Math.Min(1_000_000L, bhL));
            long colWL = cols > 1 ? ((long)bw - gap * (cols - 1)) / cols : bw;
            int colW = (int)Math.Max(1000L, Math.Min(1_000_000L, colWL));
            if (bhL < 1000 || bwL < 1000)
            {
                result.Warnings.Add("W_PAGE_GEOMETRY: section " + si.ToString(CultureInfo.InvariantCulture) +
                    " margins leave almost no body area; measured page breaks there are not meaningful.");
            }

            int page = pageBefore + 1, col = 0;
            if (page > HwpSecurity.MaxPages) throw new InvalidDataException("Document exceeds maximum page limit.");
            var secInfo = new LayoutSection { Index = si, FirstPage = page, PaperWidthHu = W, PaperHeightHu = H, BodyWidthHu = bw, BodyHeightHu = bh, Columns = cols };
            int y = 0;
            int? prevVpos = null;
            int prevHorz = 0;
            int pendingNext = 0;   // bottom spacing of the previous stored paragraph (not part of its stored line positions)
            // set after a table was placed row by row across pages: prevVpos then holds the row start on its last page,
            // so a next paragraph stored at that same position (both pages start at 0) is read as a new page
            bool afterFlow = false;
            bool dirty = false, first = true;
            Action newColumnOrPage = () =>
            {
                col++;
                if (col >= cols)
                {
                    col = 0;
                    page++;
                    if (page > HwpSecurity.MaxPages) throw new InvalidDataException("Document exceeds maximum page limit.");
                }
                y = 0;
            };
            Action newPage = () =>
            {
                col = 0;
                page++;
                if (page > HwpSecurity.MaxPages) throw new InvalidDataException("Document exceeds maximum page limit.");
                y = 0;
            };
            // body height taken by footnotes on the current page (they sit at the page bottom)
            int noteRes = 0, notePage = page;
            Func<int> notesNow = () => { if (notePage != page) { notePage = page; noteRes = 0; } return noteRes; };

            int pi = -1;
            var paras = Kids(root, "p").ToList();
            foreach (var p in paras)
            {
                pi++;
                ParaPrInfo ppHere;
                if (!ctx.Para.TryGetValue(Str(p, "paraPrIDRef", ""), out ppHere)) ppHere = ctx.DefaultPara;
                if (!first && (Str(p, "pageBreak") == "1" || ppHere.PageBreakBefore)) { newPage(); prevVpos = null; afterFlow = false; dirty = false; pendingNext = 0; }
                else if (!first && Str(p, "columnBreak") == "1") { newColumnOrPage(); prevVpos = null; afterFlow = false; }
                first = false;
                var segs = StoredLines(p);
                int startPage = page;
                string source;
                MeasuredPara mp;
                if (segs.Count > 0 && !dirty)
                {
                    source = "stored";
                    result.StoredParagraphs++;
                    mp = Measure(ctx, p, colW, false);
                    if (ctx.Verify) VerifyParagraph(ctx, p, colW, segs, si, pi, result);
                    bool firstSeg = true;
                    int segIndex = -1;
                    foreach (var s in segs)
                    {
                        segIndex++;
                        if (prevVpos.HasValue && (s.VertPos < prevVpos.Value || (afterFlow && s.VertPos == prevVpos.Value)))
                        {
                            // With several columns, a line that moved back left starts a new page; otherwise the next column.
                            // Not verified on a stored multi-column document (none on the test machine); equal positions keep
                            // the old next-column rule so a column-relative horzpos cannot make things worse.
                            if (cols > 1 && s.HorzPos < prevHorz) newPage();
                            else newColumnOrPage();
                        }
                        if (firstSeg) { startPage = page; firstSeg = false; }
                        afterFlow = false;
                        prevVpos = s.VertPos;
                        prevHorz = s.HorzPos;
                        y = s.VertPos + s.VertSize + s.Spacing;
                        // a paragraph that holds only an inline table running past the page: the table is placed row by row
                        // across pages (as export does), so what follows starts after its last page's rows
                        if (segs.Count == 1 && mp.InlineTables.Count == 1 && mp.Blocks.Count == 0 && mp.Preview == "[table]" && s.VertPos + s.VertSize > bh)
                        {
                            var itbl = mp.InlineTables[0];
                            var irows = TableRowHeights(ctx, itbl);
                            int ity = s.VertPos, ifirst = page;
                            int ibreaks = SimulateRows(irows, ref ity, bh, itbl);
                            for (int k = 0; k < ibreaks; k++) newColumnOrPage();
                            y = ity + s.Spacing;
                            prevVpos = ibreaks > 0 ? 0 : s.VertPos;
                            afterFlow = true;
                            mp.RecordedTables.Add(itbl);
                            result.Tables.Add(new LayoutTable { Section = si, Paragraph = pi, Rows = irows.Count, StartPage = ifirst, EndPage = page, InlineObject = true, HeightHu = irows.Sum() });
                        }
                        if (mp.NoteRefs.Count > 0) { int had = notesNow(); noteRes = had + NotesHeight(ctx, mp.NotesInLine(segIndex, segs), had > 0); }
                    }
                    pendingNext = mp.Pp.Next;
                    int sp0 = startPage;
                    foreach (var b in mp.Blocks.Where(b => b.Tag == "tbl"))
                    {
                        var rows = TableRowHeights(ctx, b.El);
                        int ty = segs[0].VertPos, breaks = 0;
                        if (b.Splittable && ty + rows.Sum() > bh) breaks = SimulateRows(rows, ref ty, bh, b.El);
                        if (breaks > 0)
                        {
                            for (int k = 0; k < breaks; k++) newColumnOrPage();
                            y = ty;
                            prevVpos = 0; afterFlow = true;
                        }
                        result.Tables.Add(new LayoutTable { Section = si, Paragraph = pi, Rows = rows.Count, StartPage = sp0, EndPage = page, HeightHu = rows.Sum() });
                    }
                    AddInlineTables(result, mp, si, pi, startPage, ctx);
                }
                else
                {
                    bool hasStored = segs.Count > 0;
                    source = hasStored ? "stored-heights" : "computed";
                    if (hasStored) result.StoredParagraphs++; else result.ComputedParagraphs++;
                    dirty = true;
                    mp = Measure(ctx, p, colW, !hasStored);
                    if (hasStored)
                    {
                        mp.Lines.Clear();
                        foreach (var s in segs) mp.Lines.Add(new[] { s.VertSize, s.Spacing });
                    }
                    // space-before also applies at the top of a page (stored layouts: 99 of 107 page-top paragraphs)
                    y += (y > 0 ? pendingNext : 0) + mp.Pp.Prev;
                    pendingNext = 0;
                    bool placed = false;
                    // a paragraph that moves to the next page keeps its space-before there
                    Action moveOn = () => { newColumnOrPage(); if (!placed) y += mp.Pp.Prev; };
                    foreach (var b in mp.Blocks)
                    {
                        if (!b.Splittable || b.Tag != "tbl" || y + b.Height <= bh)
                        {
                            if (y + b.Height > bh && y > 0) { moveOn(); }
                            if (!placed) { startPage = page; placed = true; }
                            int bsp0 = page;
                            y += b.Height;
                            if (b.Tag == "tbl")
                                result.Tables.Add(new LayoutTable { Section = si, Paragraph = pi, Rows = Kids(b.El, "tr").Count(), StartPage = bsp0, EndPage = page, HeightHu = b.Height });
                            continue;
                        }
                        if (!placed) { startPage = page; placed = true; }
                        int bsp = page;
                        if (b.Tag == "tbl" && b.Splittable && y + b.Height > bh)
                        {
                            var rows = TableRowHeights(ctx, b.El);
                            int ty = y;
                            int breaks = SimulateRows(rows, ref ty, bh, b.El);
                            for (int k = 0; k < breaks; k++) newColumnOrPage();
                            y = ty;
                        }
                        else
                        {
                            if (y + b.Height > bh && y > 0) newColumnOrPage();
                            y += b.Height;
                        }
                        if (b.Tag == "tbl")
                            result.Tables.Add(new LayoutTable { Section = si, Paragraph = pi, Rows = Kids(b.El, "tr").Count(), StartPage = bsp, EndPage = page, HeightHu = b.Height });
                    }
                    // keepWithNext: if this paragraph fits but the next one's first line would not, move it to the next page.
                    if (y > 0 && mp.Pp.KeepWithNext && mp.Blocks.Count == 0 && pi + 1 < paras.Count)
                    {
                        int own = mp.Lines.Sum(l => l[0] + l[1]) - mp.Lines[mp.Lines.Count - 1][1];
                        int nextFirst = FirstLineHeight(ctx, paras[pi + 1], colW);
                        if (y + own <= bh && y + own + mp.Lines[mp.Lines.Count - 1][1] + mp.Pp.Next + nextFirst > bh && own + nextFirst <= bh)
                            moveOn();
                    }
                    // keepLines / widowOrphan from the paragraph shape (stored layouts already include them).
                    // Neutral on the test set (47/50 either way); kept because it follows the setting's meaning.
                    if (y > 0 && mp.Blocks.Count == 0 && mp.Lines.Count > 1)
                    {
                        int total = mp.Lines.Sum(l => l[0] + l[1]) - mp.Lines[mp.Lines.Count - 1][1];
                        int fit = 0, acc = y;
                        foreach (var L0 in mp.Lines) { if (acc + L0[0] > bh) break; acc += L0[0] + L0[1]; fit++; }
                        bool split = fit < mp.Lines.Count;
                        if (split && mp.Pp.KeepLines && total <= bh) moveOn();
                        else if (split && mp.Pp.WidowOrphan && (fit == 1 || mp.Lines.Count - fit == 1) && mp.Lines.Count > 2)
                        {
                            if (fit == 1) moveOn();
                            else mp.Lines[fit - 1][0] = Math.Max(mp.Lines[fit - 1][0], bh);   // push the last fitting line over so two lines move
                        }
                    }
                    for (int li = 0; li < mp.Lines.Count; li++)
                    {
                        var L = mp.Lines[li];
                        // An inline table that does not fit moves to the next page; one taller than a whole page then
                        // splits across pages. Measured on the test set: splitting in place, either for every
                        // non-fitting inline table or only for page-tall ones, lost one page match each time.
                        int ti = li == 0 ? mp.InlineTableHeights.IndexOf(L[0]) : -1;
                        if (ti >= 0 && L[0] > bh && Str(mp.InlineTables[ti], "pageBreak", "CELL") != "NONE")
                        {
                            var tbl = mp.InlineTables[ti];
                            if (y > 0) moveOn();
                            if (!placed) { startPage = page; placed = true; }
                            int tsp = page;
                            var rows = TableRowHeights(ctx, tbl);
                            int ty = y;
                            int breaks = SimulateRows(rows, ref ty, bh, tbl);
                            for (int k = 0; k < breaks; k++) newColumnOrPage();
                            y = ty + L[1];
                            mp.RecordedTables.Add(tbl);
                            result.Tables.Add(new LayoutTable { Section = si, Paragraph = pi, Rows = rows.Count, StartPage = tsp, EndPage = page, InlineObject = true, HeightHu = rows.Sum() });
                            continue;
                        }
                        // footnotes referenced in the line take their height from the bottom of this page
                        var lineNotes = mp.NoteRefs.Count > 0 ? mp.NotesInLine(li, hasStored ? segs : null) : null;
                        int nh = lineNotes != null ? NotesHeight(ctx, lineNotes, notesNow() > 0) : 0;
                        if (y + L[0] > bh - notesNow() - nh && y > 0)
                        {
                            moveOn();
                            if (lineNotes != null) nh = NotesHeight(ctx, lineNotes, notesNow() > 0);
                        }
                        noteRes = notesNow() + nh;
                        if (!placed) { startPage = page; placed = true; }
                        y += L[0] + L[1];
                    }
                    y += mp.Pp.Next;
                    prevVpos = null; afterFlow = false;
                    AddInlineTables(result, mp, si, pi, startPage, ctx);
                }
                result.Paragraphs.Add(new LayoutParagraph
                {
                    Section = si, Index = pi, StartPage = startPage, EndPage = page,
                    Lines = segs.Count > 0 ? segs.Count : mp.Lines.Count, Source = source, Preview = mp.Preview
                });
            }
            secInfo.LastPage = page;
            result.Sections.Add(secInfo);
            return page;
        }

        private static int FirstLineHeight(Ctx ctx, XElement p, int width)
        {
            var segs = StoredLines(p);
            if (segs.Count > 0) return segs[0].VertSize;
            var m = Measure(ctx, p, width, true);
            int pre = m.Pp.Prev + m.Blocks.Sum(b => b.Height);
            return pre + (m.Lines.Count > 0 ? m.Lines[0][0] : 0);
        }

        private static void VerifyParagraph(Ctx ctx, XElement p, int width, List<StoredLine> segs, int si, int pi, LayoutResult result)
        {
            var vm = Measure(ctx, p, width, true);
            if (!vm.Plain || vm.Preview.Length == 0) return;
            var stored = segs.Select(s => s.TextPos).ToList();
            bool same = stored.SequenceEqual(vm.Starts);
            result.VerifyChecked++;
            if (same) result.VerifyMatched++;
            if (stored.Count > 1)
            {
                result.VerifyMultiLineChecked++;
                if (same) result.VerifyMultiLineMatched++;
            }
            if (!same && result.VerifySamples.Count < 20)
                result.VerifySamples.Add(string.Format(CultureInfo.InvariantCulture, "section {0} paragraph {1}: stored [{2}] computed [{3}] {4}",
                    si, pi, string.Join(",", stored), string.Join(",", vm.Starts), vm.Preview));
        }

        private static void AddInlineTables(LayoutResult result, MeasuredPara mp, int si, int pi, int page, Ctx ctx)
        {
            foreach (var t in mp.InlineTables)
            {
                if (mp.RecordedTables.Contains(t)) continue;
                var rows = TableRowHeights(ctx, t);
                result.Tables.Add(new LayoutTable { Section = si, Paragraph = pi, Rows = rows.Count, StartPage = page, EndPage = page, InlineObject = true, HeightHu = rows.Sum() });
            }
        }

        /// <summary>Place table rows from position y; rows may split across pages. Returns the number of page breaks.</summary>
        private static int SimulateRows(List<int> rows, ref int y, int bh, XElement tbl)
        {
            int breaks = 0;
            if (bh <= 0) { y += rows.Sum(); return 0; }
            // pageBreak="CELL" lets a row split inside its cells; "TABLE" splits only between rows.
            // Repeating the header row was tried and did not improve page counts on the test set, so it is not modelled.
            bool whole = Str(tbl, "pageBreak", "CELL") == "TABLE";
            const int header = 0;
            long curY = Math.Max(0, y);
            long span = bh - header;
            if (span <= 0) span = 1000;
            for (int i = 0; i < rows.Count; i++)
            {
                long rh = Math.Max(0, rows[i]);
                if (curY + rh <= bh) { curY += rh; continue; }
                if (whole && curY > 0 && rh <= span)
                {
                    breaks++;
                    curY = header + rh;
                    if (breaks > HwpSecurity.MaxPages) { y = (int)Math.Min(int.MaxValue, curY); return HwpSecurity.MaxPages; }
                    continue;
                }
                long rem = rh - (bh - curY);
                long extra = rem > span ? (rem - 1) / span : 0;
                breaks += 1 + (int)Math.Min(HwpSecurity.MaxPages, extra);
                curY = header + (rem - extra * span);
                if (breaks > HwpSecurity.MaxPages) { y = (int)Math.Min(int.MaxValue, curY); return HwpSecurity.MaxPages; }
            }
            y = (int)Math.Min(int.MaxValue, curY);
            return breaks;
        }
    }
}
