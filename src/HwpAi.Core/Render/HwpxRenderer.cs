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
    public sealed class RenderOptions
    {
        public int Dpi = 150;      // PNG only
        public int Page;           // 1-based page to write; 0 = every page
        public bool NoOverwrite;   // refuse if any actual output file already exists
    }

    /// <summary>An option that does not fit the document (for example a page number past the end).</summary>
    public sealed class RenderOptionException : Exception
    {
        public RenderOptionException(string message) : base(message) { }
    }

    /// <summary>An actual render output path already exists when NoOverwrite is set.</summary>
    public sealed class RenderFileExistsException : Exception
    {
        public string TargetPath { get; }
        public RenderFileExistsException(string targetPath, string message) : base(message)
        {
            TargetPath = targetPath;
        }
    }

    public sealed class RenderOutput
    {
        public int Pages;
        public List<int> WrittenPages = new List<int>();
        public List<string> Files = new List<string>();
        public List<string> Warnings = new List<string>();
    }

    /// <summary>
    /// Draws an .hwpx document to PDF or PNG without the desktop word processor.
    /// Pagination follows the same rules as <see cref="HwpxPageLayout"/>: the line layout the word processor
    /// stored in each paragraph (hp:linesegarray) is used where present, otherwise lines are measured with the
    /// embedded font advance tables. Glyphs are drawn at those measured positions, so line breaks do not depend on
    /// the font that happens to be installed; installed fonts are used by name, otherwise the bundled open fonts
    /// (Nanum Myeongjo for serif faces, Nanum Gothic for the rest).
    /// Units are HWPUNIT (1/7200 inch) until the canvas is scaled.
    /// </summary>
    public static class HwpxRenderer
    {
        // ---------------------------------------------------------------- public entry

        public static RenderOutput Render(string hwpxPath, string outPath, RenderOptions opt)
        {
            if (opt == null) opt = new RenderOptions();
            string ext = (Path.GetExtension(outPath) ?? "").ToLowerInvariant();
            if (ext != ".pdf" && ext != ".png") throw new ArgumentException("Render output must end in .pdf or .png.");
            var doc = DocModel.Load(hwpxPath);
            var pages = new Flow(doc).Run();
            var output = new RenderOutput { Pages = pages.Count };
            if (pages.Count == 0) throw new InvalidDataException("The document has no pages to draw.");
            if (opt.Page > pages.Count) throw new RenderOptionException("Page " + opt.Page.ToString(CultureInfo.InvariantCulture) + " does not exist; the document has " + pages.Count.ToString(CultureInfo.InvariantCulture) + " page(s).");
            var selected = opt.Page > 0 ? new List<int> { opt.Page } : Enumerable.Range(1, pages.Count).ToList();
            string full = Path.GetFullPath(outPath);
            string dir = Path.GetDirectoryName(full);
            int digits = pages.Count.ToString(CultureInfo.InvariantCulture).Length;
            var targetFiles = new List<string>(ext == ".pdf" ? 1 : selected.Count);
            if (ext == ".pdf")
            {
                targetFiles.Add(full);
            }
            else
            {
                string stem = Path.GetFileNameWithoutExtension(full);
                foreach (int n in selected)
                {
                    string file = selected.Count == 1 ? full
                        : Path.Combine(dir ?? "", stem + "-" + n.ToString(CultureInfo.InvariantCulture).PadLeft(digits, '0') + ".png");
                    targetFiles.Add(file);
                }
            }
            if (opt.NoOverwrite)
            {
                foreach (string target in targetFiles)
                {
                    if (File.Exists(target) || Directory.Exists(target))
                        throw new RenderFileExistsException(target,
                            "The file already exists: " + target +
                            ". Ask the user before replacing it, then call again with overwrite=true, or choose a new file name.");
                }
            }
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var fonts = new FontSet();
            if (ext == ".pdf")
            {
                string tmp = full + ".tmp" + Guid.NewGuid().ToString("N");
                try
                {
                    using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        var meta = new SKDocumentPdfMetadata
                        {
                            Title = Path.GetFileNameWithoutExtension(hwpxPath),
                            Creator = "hwp-ai",
                            Producer = "hwp-ai",
                            RasterDpi = 300,
                            EncodingQuality = 92,
                        };
                        // PDF: embed only the glyphs that are drawn
                        foreach (int n in selected) Painter.Collect(pages[n - 1], fonts);
                        fonts.BuildSubsets();
                        using (var pdf = SKDocument.CreatePdf(fs, meta))
                        {
                            if (pdf == null)
                                throw new InvalidOperationException("Failed to create PDF document.");
                            foreach (int n in selected)
                            {
                                var pg = pages[n - 1];
                                var canvas = pdf.BeginPage(pg.Width / 100f, pg.Height / 100f);
                                if (canvas == null)
                                    throw new InvalidOperationException("Failed to begin PDF page.");
                                canvas.Scale(0.01f);
                                Painter.Paint(canvas, pg, fonts, doc);
                                pdf.EndPage();
                            }
                            pdf.Close();
                        }
                    }
                    StandaloneHwpDocument.CommitTempFileAtomically(tmp, full);
                }
                finally
                {
                    if (File.Exists(tmp))
                    {
                        try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    }
                }
                output.Files.Add(full);
                output.WrittenPages.AddRange(selected);
            }
            else
            {
                int dpi = Math.Max(36, Math.Min(600, opt.Dpi));
                float s = dpi / 7200f;
                for (int idx = 0; idx < selected.Count; idx++)
                {
                    int n = selected[idx];
                    var pg = pages[n - 1];
                    int w = Math.Max(1, Math.Min(8192, (int)Math.Round(pg.Width * s)));
                    int h = Math.Max(1, Math.Min(8192, (int)Math.Round(pg.Height * s)));
                    string file = targetFiles[idx];
                    using (var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul)))
                    {
                        if (surface == null)
                            throw new InvalidOperationException("Failed to allocate rendering surface (" + w.ToString(CultureInfo.InvariantCulture) + "x" + h.ToString(CultureInfo.InvariantCulture) + ").");
                        var canvas = surface.Canvas;
                        canvas.Clear(SKColors.White);
                        canvas.Scale(s);
                        Painter.Paint(canvas, pg, fonts, doc);
                        canvas.Flush();
                        using (var img = surface.Snapshot())
                        using (var data = img != null ? img.Encode(SKEncodedImageFormat.Png, 100) : null)
                        {
                            if (data == null)
                                throw new InvalidOperationException("Failed to encode rendered page as PNG.");
                            string tmpPng = file + ".tmp." + Guid.NewGuid().ToString("N");
                            try
                            {
                                using (var fs = new FileStream(tmpPng, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                                    data.SaveTo(fs);
                                StandaloneHwpDocument.CommitTempFileAtomically(tmpPng, file);
                            }
                            finally
                            {
                                if (File.Exists(tmpPng))
                                {
                                    try { File.Delete(tmpPng); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                                }
                            }
                        }
                    }
                    output.Files.Add(file);
                    output.WrittenPages.Add(n);
                }
            }
            output.Warnings.AddRange(doc.Warnings.Summaries());
            output.Warnings.AddRange(fonts.Warnings());
            return output;
        }

        // ---------------------------------------------------------------- document model

        internal sealed class Warn
        {
            private readonly Dictionary<string, int> _counts = new Dictionary<string, int>();
            private readonly Dictionary<string, string> _text = new Dictionary<string, string>();
            public void Add(string code, string text) { int c; _counts.TryGetValue(code, out c); _counts[code] = c + 1; _text[code] = text; }
            public IEnumerable<string> Summaries()
            {
                foreach (var kv in _counts.OrderBy(k => k.Key, StringComparer.Ordinal))
                    yield return kv.Key + ": " + _text[kv.Key].Replace("{n}", kv.Value.ToString(CultureInfo.InvariantCulture));
            }
        }

        internal sealed class CharStyle
        {
            public int Height = 1000;
            public string[] Font = new string[7];
            public int[] Ratio = { 100, 100, 100, 100, 100, 100, 100 };
            public int[] Spacing = new int[7];
            public int[] RelSz = { 100, 100, 100, 100, 100, 100, 100 };
            public int[] Offset = new int[7];
            public SKColor Color = SKColors.Black;
            public bool Bold, Italic;
            public string Underline = "NONE";   // BOTTOM, CENTER, TOP, NONE
            public SKColor UnderlineColor = SKColors.Black;
            public bool Strike;
            public SKColor StrikeColor = SKColors.Black;
            public SKColor? Shade;
            private CharStyle _sup;

            /// <summary>The same style at the size of a footnote number in the text (superscript).</summary>
            public CharStyle Superscript()
            {
                if (_sup == null)
                {
                    _sup = (CharStyle)MemberwiseClone();
                    _sup.Height = (int)Math.Round(Height * 0.6);
                    _sup.Underline = "NONE";
                    _sup.Shade = null;
                    _sup._sup = _sup;
                }
                return _sup;
            }
        }

        internal sealed class ParaStyle
        {
            public string Align = "JUSTIFY";
            public int Indent, Left, Right, Prev, Next;
            public string LineSpacingType = "PERCENT";
            public int LineSpacingValue = 160;
            public bool CharBreakMode = true;
            public int Condense;
            public bool PageBreakBefore, KeepLines, WidowOrphan, KeepWithNext;
            public string HeadingType = "NONE";
            public string HeadingId;
            public int HeadingLevel;
        }

        internal sealed class NumHead
        {
            public int Level, Start = 1;
            public string Format = "DIGIT", Text = "", CharPr;
        }

        internal sealed class Border
        {
            public string Type = "NONE";
            public float Width;   // HWPUNIT
            public SKColor Color = SKColors.Black;
        }

        internal sealed class BorderFill
        {
            public Border Left = new Border(), Right = new Border(), Top = new Border(), Bottom = new Border();
            public SKColor? Fill;
        }

        internal sealed class DocModel
        {
            public Dictionary<string, Dictionary<string, string>> Faces = new Dictionary<string, Dictionary<string, string>>();
            public Dictionary<string, CharStyle> Chars = new Dictionary<string, CharStyle>();
            public Dictionary<string, ParaStyle> Paras = new Dictionary<string, ParaStyle>();
            public Dictionary<string, BorderFill> Fills = new Dictionary<string, BorderFill>();
            public Dictionary<string, byte[]> Bin = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            public List<XElement> Sections = new List<XElement>();
            public CharStyle DefaultChar = new CharStyle();
            public Dictionary<string, List<NumHead>> Numberings = new Dictionary<string, List<NumHead>>();
            public Dictionary<string, NumHead> Bullets = new Dictionary<string, NumHead>();
            public ParaStyle DefaultPara = new ParaStyle();
            public Warn Warnings = new Warn();
            public int TabStopVal = 4000;
            public readonly Dictionary<SKImage, bool> Images = new Dictionary<SKImage, bool>();

            public CharStyle Char(string id) { CharStyle c; return id != null && Chars.TryGetValue(id, out c) ? c : DefaultChar; }
            public ParaStyle Para(string id) { ParaStyle p; return id != null && Paras.TryGetValue(id, out p) ? p : DefaultPara; }
            public BorderFill Fill(string id) { BorderFill b; return id != null && Fills.TryGetValue(id, out b) ? b : null; }

            public static DocModel Load(string path)
            {
                var m = new DocModel();
                using (var zip = ZipFile.OpenRead(path))
                {
                    if (zip.Entries.Count > HwpSecurity.MaxArchiveEntries)
                        throw new InvalidDataException("HWPX package contains too many entries.");

                    var seenEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    byte[] headerBytes = null;
                    byte[] hpfBytes = null;
                    var sectionBytes = new SortedDictionary<int, byte[]>();
                    var binEntries = new List<KeyValuePair<string, byte[]>>();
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
                            headerBytes = HwpSecurity.ReadArchiveEntryWithLimit(entry, HwpSecurity.MaxXmlBytes, ref remainingTotalBytes);
                        }
                        else if (normName.Equals("Contents/content.hpf", StringComparison.OrdinalIgnoreCase))
                        {
                            hpfBytes = HwpSecurity.ReadArchiveEntryWithLimit(entry, HwpSecurity.MaxXmlBytes, ref remainingTotalBytes);
                        }
                        else
                        {
                            var secMatch = Regex.Match(normName, @"^Contents/section(\d+)\.xml$", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                            if (secMatch.Success)
                            {
                                int secIdx;
                                if (int.TryParse(secMatch.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out secIdx))
                                {
                                    sectionBytes[secIdx] = HwpSecurity.ReadArchiveEntryWithLimit(entry, HwpSecurity.MaxXmlBytes, ref remainingTotalBytes);
                                }
                            }
                            else if (normName.StartsWith("BinData/", StringComparison.OrdinalIgnoreCase) && entry.Length > 0)
                            {
                                byte[] bytes = HwpSecurity.ReadArchiveEntryWithLimit(entry, HwpSecurity.MaxBinaryEntryBytes, ref remainingTotalBytes);
                                binEntries.Add(new KeyValuePair<string, byte[]>(normName, bytes));
                            }
                        }
                    }

                    if (headerBytes == null) throw new InvalidDataException("Contents/header.xml not found; not an .hwpx document.");
                    if (sectionBytes.Count == 0) throw new InvalidDataException("No Contents/sectionN.xml found.");

                    m.ParseHeader(HwpSecurity.LoadXml(headerBytes));
                    foreach (var kv in sectionBytes)
                    {
                        var secDoc = HwpSecurity.LoadXml(kv.Value);
                        if (secDoc.Root != null) m.Sections.Add(secDoc.Root);
                    }
                    if (m.Sections.Count == 0) throw new InvalidDataException("No valid section root element found.");

                    // binary items: content.hpf maps ids to BinData paths; fall back to the file name without extension
                    var hrefs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    if (hpfBytes != null)
                    {
                        try
                        {
                            foreach (var it in HwpSecurity.LoadXml(hpfBytes).Descendants().Where(e => e.Name.LocalName == "item"))
                            {
                                string id = (string)it.Attribute("id"), href = (string)it.Attribute("href");
                                if (id != null && href != null) hrefs[id] = href;
                            }
                        }
                        catch (System.Xml.XmlException) { }
                    }
                    foreach (var be in binEntries)
                    {
                        string key = Path.GetFileNameWithoutExtension(be.Key);
                        if (!m.Bin.ContainsKey(key)) m.Bin[key] = be.Value;
                        foreach (var kv in hrefs.Where(k => string.Equals(k.Value, be.Key, StringComparison.OrdinalIgnoreCase)))
                        {
                            if (!m.Bin.ContainsKey(kv.Key)) m.Bin[kv.Key] = be.Value;
                        }
                    }
                }
                return m;
            }

            private static readonly string[] Langs = { "hangul", "latin", "hanja", "japanese", "other", "symbol", "user" };

            private void ParseHeader(XDocument doc)
            {
                foreach (var nb in doc.Descendants().Where(e => e.Name.LocalName == "numbering"))
                {
                    var heads = new List<NumHead>();
                    foreach (var ph in X.Kids(nb, "paraHead"))
                        heads.Add(new NumHead
                        {
                            Level = X.Int(ph, "level", 1), Format = X.Str(ph, "numFormat", "DIGIT"), Text = ph.Value ?? "",
                            Start = X.Int(ph, "start", 1), CharPr = X.Str(ph, "charPrIDRef"),
                        });
                    Numberings[X.Str(nb, "id", "")] = heads;
                }
                foreach (var bl in doc.Descendants().Where(e => e.Name.LocalName == "bullet"))
                    Bullets[X.Str(bl, "id", "")] = new NumHead { Text = X.Str(bl, "char", "\u2022"), CharPr = X.Str(bl, "charPrIDRef") };
                foreach (var ff in doc.Descendants().Where(e => e.Name.LocalName == "fontface"))
                {
                    string lang = (X.Str(ff, "lang", "") ?? "").ToLowerInvariant();
                    var map = new Dictionary<string, string>();
                    foreach (var f in X.Kids(ff, "font")) map[X.Str(f, "id", "")] = X.Str(f, "face", "");
                    Faces[lang] = map;
                }
                foreach (var bf in doc.Descendants().Where(e => e.Name.LocalName == "borderFill"))
                {
                    var b = new BorderFill
                    {
                        Left = ParseBorder(X.Kid(bf, "leftBorder")),
                        Right = ParseBorder(X.Kid(bf, "rightBorder")),
                        Top = ParseBorder(X.Kid(bf, "topBorder")),
                        Bottom = ParseBorder(X.Kid(bf, "bottomBorder")),
                    };
                    var wb = bf.Descendants().FirstOrDefault(e => e.Name.LocalName == "winBrush");
                    if (wb != null) b.Fill = X.Color(X.Str(wb, "faceColor"));
                    Fills[X.Str(bf, "id", "")] = b;
                }
                foreach (var c in doc.Descendants().Where(e => e.Name.LocalName == "charPr"))
                {
                    var cs = new CharStyle { Height = X.Int(c, "height", 1000) };
                    cs.Color = X.Color(X.Str(c, "textColor")) ?? SKColors.Black;
                    cs.Shade = X.Color(X.Str(c, "shadeColor"));
                    if (cs.Shade.HasValue && cs.Shade.Value == SKColors.White) cs.Shade = null;
                    var fr = X.Kid(c, "fontRef"); var ra = X.Kid(c, "ratio"); var sp = X.Kid(c, "spacing");
                    var rs = X.Kid(c, "relSz"); var of = X.Kid(c, "offset");
                    for (int i = 0; i < 7; i++)
                    {
                        string id = X.Str(fr, Langs[i]);
                        Dictionary<string, string> map;
                        string face;
                        if (id != null && Faces.TryGetValue(Langs[i], out map) && map.TryGetValue(id, out face)) cs.Font[i] = face;
                        cs.Ratio[i] = X.Int(ra, Langs[i], 100);
                        cs.Spacing[i] = X.Int(sp, Langs[i], 0);
                        cs.RelSz[i] = X.Int(rs, Langs[i], 100);
                        cs.Offset[i] = X.Int(of, Langs[i], 0);
                    }
                    cs.Bold = X.Kid(c, "bold") != null;
                    cs.Italic = X.Kid(c, "italic") != null;
                    var ul = X.Kid(c, "underline");
                    if (ul != null)
                    {
                        cs.Underline = X.Str(ul, "type", "NONE");
                        cs.UnderlineColor = X.Color(X.Str(ul, "color")) ?? cs.Color;
                    }
                    var so = X.Kid(c, "strikeout");
                    if (so != null)
                    {
                        string shape = X.Str(so, "shape", "NONE");
                        cs.Strike = shape != "NONE" && shape != "3D";
                        cs.StrikeColor = X.Color(X.Str(so, "color")) ?? cs.Color;
                    }
                    Chars[X.Str(c, "id", "")] = cs;
                }
                foreach (var p in doc.Descendants().Where(e => e.Name.LocalName == "paraPr"))
                {
                    XElement src = p;
                    foreach (var sw in X.Kids(p, "switch"))
                        src = X.Kid(sw, "case") ?? X.Kid(sw, "default") ?? p;
                    var mg = X.Kid(src, "margin") ?? X.Kid(p, "margin");
                    var ls = X.Kid(src, "lineSpacing") ?? X.Kid(p, "lineSpacing");
                    var bs = X.Kid(p, "breakSetting");
                    var al = X.Kid(p, "align");
                    var hd = X.Kid(p, "heading");
                    Func<string, int> g = n => X.Int(X.Kid(mg, n), "value", 0);
                    Paras[X.Str(p, "id", "")] = new ParaStyle
                    {
                        Align = X.Str(al, "horizontal", "JUSTIFY"),
                        Indent = g("intent"), Left = g("left"), Right = g("right"), Prev = g("prev"), Next = g("next"),
                        LineSpacingType = X.Str(ls, "type", "PERCENT"),
                        LineSpacingValue = X.Int(ls, "value", 160),
                        CharBreakMode = X.Str(bs, "breakNonLatinWord", "KEEP_WORD") == "KEEP_WORD",
                        Condense = Math.Max(0, Math.Min(75, X.Int(p, "condense", 0))),
                        PageBreakBefore = X.Str(bs, "pageBreakBefore", "0") == "1",
                        KeepLines = X.Str(bs, "keepLines", "0") == "1",
                        WidowOrphan = X.Str(bs, "widowOrphan", "0") == "1",
                        KeepWithNext = X.Str(bs, "keepWithNext", "0") == "1",
                        HeadingType = X.Str(hd, "type", "NONE"),
                        HeadingId = X.Str(hd, "idRef"),
                        HeadingLevel = X.Int(hd, "level"),
                    };
                }
            }

            private static Border ParseBorder(XElement e)
            {
                var b = new Border();
                if (e == null) return b;
                b.Type = X.Str(e, "type", "NONE");
                b.Color = X.Color(X.Str(e, "color")) ?? SKColors.Black;
                string w = X.Str(e, "width", "0.1 mm") ?? "0.1 mm";
                var m = Regex.Match(w, @"([0-9.]+)", RegexOptions.None, HwpSecurity.RegexTimeout);
                double mm;
                if (!m.Success || !double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out mm) || !double.IsFinite(mm) || mm < 0)
                    mm = 0.1;
                b.Width = (float)(mm * 7200.0 / 25.4);
                return b;
            }
        }

        internal static class X
        {
            public static IEnumerable<XElement> Kids(XElement e, string local) { return e == null ? Enumerable.Empty<XElement>() : e.Elements().Where(c => c.Name.LocalName == local); }
            public static XElement Kid(XElement e, string local) { return e == null ? null : e.Elements().FirstOrDefault(c => c.Name.LocalName == local); }
            public static int Int(XElement e, string attr, int def = 0)
            {
                if (e == null) return def;
                var a = e.Attribute(attr);
                int v;
                return a != null && int.TryParse(a.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : def;
            }
            public static string Str(XElement e, string attr, string def = null)
            {
                if (e == null) return def;
                var a = e.Attribute(attr);
                return a != null ? a.Value : def;
            }
            public static SKColor? Color(string s)
            {
                if (string.IsNullOrEmpty(s) || s == "none") return null;
                SKColor c;
                if (s.StartsWith("#") && s.Length == 9)
                {
                    // #AARRGGBB in HWPX, where AA is transparency (00 = opaque)
                    int t;
                    if (SKColor.TryParse("#" + s.Substring(3), out c) &&
                        int.TryParse(s.Substring(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out t))
                    {
                        return c.WithAlpha((byte)Math.Max(0, Math.Min(255, 255 - t)));
                    }
                    return null;
                }
                return SKColor.TryParse(s, out c) ? c : (SKColor?)null;
            }
        }

        // ---------------------------------------------------------------- page model

        internal abstract class Op { }
        internal sealed class GlyphOp : Op { public float X, Y, Size, ScaleX; public string Text; public CharStyle Style; public int Lang; }
        internal sealed class RectOp : Op { public float X, Y, W, H; public SKColor Color; }
        internal sealed class LineOp : Op { public float X1, Y1, X2, Y2, Width; public SKColor Color; public string Type; }
        internal sealed class ImageOp : Op { public float X, Y, W, H; public byte[] Data; }
        internal sealed class PathOp : Op { public SKPath Path; public SKColor? Fill, Stroke; public SKColor[] Gradient; public float GradientAngle, Width; public string Type; }

        internal sealed class Page
        {
            public int Width, Height;
            public int Number;       // 1-based across the document
            public List<Op> Ops = new List<Op>();
            public XElement Header, Footer;   // subLists in effect
            public XElement PageNum;          // hp:pageNum control in effect
            public int HeaderTop, HeaderH, FooterTop, FooterH, BodyLeft, BodyWidth;
            public int BodyBottom, NoteWidth;
            public NoteSettings NoteCfg;
            public List<Item> Notes = new List<Item>();   // footnote references drawn on this page, in order
        }

        /// <summary>Footnote shape of a section (hp:footNotePr).</summary>
        internal sealed class NoteSettings
        {
            public int Above = 850, Below = 567, Between = 283, LineLength = -1;
            public Border Line = new Border { Type = "SOLID", Width = 34 };
            public string Format = "DIGIT", Prefix = "", Suffix = ")";
            public bool Superscript;

            public static NoteSettings Parse(XElement fp)
            {
                var n = new NoteSettings();
                if (fp == null) return n;
                var an = X.Kid(fp, "autoNumFormat");
                n.Format = X.Str(an, "type", "DIGIT");
                n.Prefix = X.Str(an, "prefixChar", "") ?? "";
                n.Suffix = X.Str(an, "suffixChar", ")") ?? "";
                n.Superscript = X.Str(an, "supscript", "0") == "1";
                var sp = X.Kid(fp, "noteSpacing");
                n.Above = X.Int(sp, "aboveLine", 850);
                n.Below = X.Int(sp, "belowLine", 567);
                n.Between = X.Int(sp, "betweenNotes", 283);
                var nl = X.Kid(fp, "noteLine");
                if (nl != null)
                {
                    n.LineLength = X.Int(nl, "length", -1);
                    n.Line = new Border { Type = X.Str(nl, "type", "SOLID"), Color = X.Color(X.Str(nl, "color")) ?? SKColors.Black };
                    var m = Regex.Match(X.Str(nl, "width", "0.12 mm") ?? "0.12 mm", @"([0-9.]+)", RegexOptions.None, HwpSecurity.RegexTimeout);
                    double mm;
                    if (!m.Success || !double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out mm) || !double.IsFinite(mm) || mm < 0)
                        mm = 0.12;
                    n.Line.Width = (float)(mm * 7200.0 / 25.4);
                }
                return n;
            }
        }

        // ---------------------------------------------------------------- paragraph items

        internal enum ItemKind { Char, Tab, Break, Object, AutoNum, NoteRef }

        internal sealed class Item
        {
            public string Mark;       // footnote number text (NoteRef, and AutoNum inside a note)
            public ItemKind Kind;
            public int Pos;           // position in the word processor's units (characters 1, controls and objects 8)
            public char Ch;
            public string Text;       // non-null when the character is a surrogate pair or replacement scalar
            public CharStyle Cs;
            public XElement Obj;
            public int ObjW, ObjH;    // including outer margins
            public string NumType;    // PAGE, TOTAL_PAGE
        }

        private sealed class ParaContent
        {
            public ParaStyle Ps;
            public List<Item> Items = new List<Item>();
            public List<XElement> Blocks = new List<XElement>();     // top-and-bottom objects (flow)
            public List<XElement> Floats = new List<XElement>();     // objects that do not move text
            public string Prefix;                                    // automatic number or bullet text
            public CharStyle PrefixCs;
            public CharStyle FirstCs;
        }

        private static readonly HashSet<string> ObjectTags = new HashSet<string>
        {
            "tbl", "pic", "rect", "container", "equation", "ole", "ellipse", "line", "polygon", "arc", "curve", "textart", "connectLine", "chart"
        };

        private static int DecodeFirstScalar(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0xFFFD;
            Rune r;
            int consumed;
            return Rune.DecodeFromUtf16(s, out r, out consumed) == OperationStatus.Done ? r.Value : 0xFFFD;
        }

        private static IEnumerable<string> IterScalarStrings(string s)
        {
            if (string.IsNullOrEmpty(s)) yield break;
            int i = 0;
            while (i < s.Length)
            {
                Rune r;
                int consumed;
                if (Rune.DecodeFromUtf16(s.AsSpan(i), out r, out consumed) == OperationStatus.Done)
                {
                    yield return s.Substring(i, consumed);
                    i += consumed;
                }
                else
                {
                    yield return "\uFFFD";
                    i += Math.Max(1, consumed);
                }
            }
        }

        private static int LangIndex(int o)
        {
            return HwpxTextMeasure.LangIndex(o);
        }

        private static int LangIndex(string s)
        {
            return LangIndex(DecodeFirstScalar(s));
        }

        // ---------------------------------------------------------------- flow

        private sealed class Line
        {
            public int Start, End;     // item index range
            public int Top, Height, Baseline, Spacing;
            public int X, Width;       // relative to the text area left
            public bool Last;          // last line of the paragraph or before a forced break
            public bool First;         // first line of the paragraph (where a number or bullet goes)
        }

        private sealed class Flow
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

            // ------------------------------------------------ objects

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

            // ------------------------------------------------ shapes

            private static readonly HashSet<string> ShapeTags = new HashSet<string> { "rect", "ellipse", "line", "polygon", "arc", "curve", "container", "connectLine" };

            private static SKMatrix MatrixOf(XElement e)
            {
                Func<string, float> g = n =>
                {
                    float v;
                    return float.TryParse(X.Str(e, n, "0"), NumberStyles.Float, CultureInfo.InvariantCulture, out v) && float.IsFinite(v) ? v : 0f;
                };
                return new SKMatrix(g("e1"), g("e2"), g("e3"), g("e4"), g("e5"), g("e6"), 0, 0, 1);
            }

            /// <summary>The shape's own transform: translation, then each scale and rotation pair in stored order
            /// (p' = T * S1 * R1 * S2 * R2 ... * p), mapping its points to the coordinates of its parent.</summary>
            private static SKMatrix ShapeMatrix(XElement obj)
            {
                var m = SKMatrix.Identity;
                var ri = X.Kid(obj, "renderingInfo");
                if (ri != null)
                    foreach (var e in ri.Elements())
                    {
                        string n = e.Name.LocalName;
                        if (n == "transMatrix" || n == "scaMatrix" || n == "rotMatrix") m = m.PreConcat(MatrixOf(e));
                    }
                // a grouped shape whose translation is not in its matrix carries it in hp:offset
                var off = X.Kid(obj, "offset");
                if (off != null && Math.Abs(m.TransX) < 0.5f && Math.Abs(m.TransY) < 0.5f && (X.Int(off, "x") != 0 || X.Int(off, "y") != 0))
                    m = SKMatrix.CreateTranslation(X.Int(off, "x"), X.Int(off, "y")).PreConcat(m);
                return m;
            }

            /// <summary>Places a top-level shape: its transformed bounding box starts at the anchored position.
            /// Files whose matrices are all identity but whose current size differs from the original size are scaled.</summary>
            private static SKMatrix TopLevelMatrix(XElement obj, int x, int y)
            {
                var m = ShapeMatrix(obj);
                var org = X.Kid(obj, "orgSz");
                var sz = X.Kid(obj, "sz");
                float ow = X.Int(org, "width"), oh = X.Int(org, "height");
                float sw = X.Int(sz, "width"), sh = X.Int(sz, "height");
                if (ow <= 0) ow = sw;
                if (oh <= 0) oh = sh;
                if (m.IsIdentity && ow > 0 && oh > 0 && (Math.Abs(ow - sw) > 1 || Math.Abs(oh - sh) > 1) && sw > 0 && sh > 0)
                    m = SKMatrix.CreateScale(sw / ow, sh / oh);
                var box = m.MapRect(new SKRect(0, 0, Math.Max(ow, 1), Math.Max(oh, 1)));
                return SKMatrix.CreateTranslation(x - box.Left, y - box.Top).PreConcat(m);
            }

            private static SKPoint Pt(XElement e) { return new SKPoint(X.Int(e, "x"), X.Int(e, "y")); }

            private static SKColor? WithAlpha(SKColor? c, XElement e)
            {
                if (!c.HasValue) return null;
                int a = X.Int(e, "alpha", 0);   // 0 = opaque, 255 = fully transparent
                return a > 0 ? c.Value.WithAlpha((byte)Math.Max(0, 255 - Math.Min(255, a))) : c;
            }

            /// <summary>Outline of a shape in its own coordinates; open is true for lines and open curves.</summary>
            private static SKPath ShapePath(XElement obj, out bool open, out List<SKPoint> ends)
            {
                string tag = obj.Name.LocalName;
                var path = new SKPath();
                open = false;
                ends = null;
                var org = X.Kid(obj, "orgSz");
                float w = Math.Max(1, X.Int(org, "width", X.Int(X.Kid(obj, "sz"), "width"))), h = Math.Max(1, X.Int(org, "height", X.Int(X.Kid(obj, "sz"), "height")));
                switch (tag)
                {
                    case "rect":
                    {
                        var pts = new[] { "pt0", "pt1", "pt2", "pt3" }.Select(n => X.Kid(obj, n)).ToList();
                        int ratio = Math.Max(0, Math.Min(50, X.Int(obj, "ratio")));
                        SKRect r = pts.All(p => p != null)
                            ? new SKRect(pts.Min(p => (float)X.Int(p, "x")), pts.Min(p => (float)X.Int(p, "y")), pts.Max(p => (float)X.Int(p, "x")), pts.Max(p => (float)X.Int(p, "y")))
                            : new SKRect(0, 0, w, h);
                        if (r.Width <= 0 || r.Height <= 0) r = new SKRect(0, 0, w, h);
                        if (ratio > 0)
                        {
                            float rad = Math.Min(r.Width, r.Height) * ratio / 100f;
                            path.AddRoundRect(r, rad, rad);
                        }
                        else path.AddRect(r);
                        break;
                    }
                    case "ellipse":
                    case "arc":
                    {
                        var c = Pt(X.Kid(obj, "center"));
                        var a1 = Pt(X.Kid(obj, "ax1"));
                        var a2 = Pt(X.Kid(obj, "ax2"));
                        if (X.Kid(obj, "center") == null) { c = new SKPoint(w / 2, h / 2); a1 = new SKPoint(w, h / 2); a2 = new SKPoint(w / 2, 0); }
                        var u = a1 - c;
                        var v = a2 - c;
                        // points on the ellipse c + cos(t) u + sin(t) v; an arc runs from ax1 to ax2 (a quarter)
                        bool arc = tag == "arc";
                        string arcType = X.Str(obj, "type", "NORMAL");
                        int steps = arc ? 32 : 96;
                        double end = arc ? Math.PI / 2 : Math.PI * 2;
                        var pts = new List<SKPoint>();
                        for (int i = 0; i <= steps; i++)
                        {
                            double t = end * i / steps;
                            pts.Add(new SKPoint(c.X + (float)Math.Cos(t) * u.X + (float)Math.Sin(t) * v.X, c.Y + (float)Math.Cos(t) * u.Y + (float)Math.Sin(t) * v.Y));
                        }
                        path.MoveTo(pts[0]);
                        for (int i = 1; i < pts.Count; i++) path.LineTo(pts[i]);
                        if (!arc) path.Close();
                        else if (arcType == "PIE") { path.LineTo(c); path.Close(); }
                        else if (arcType == "CHORD") path.Close();
                        else { open = true; ends = pts; }
                        break;
                    }
                    case "line":
                    case "connectLine":
                    {
                        var s = Pt(X.Kid(obj, "startPt"));
                        var e = Pt(X.Kid(obj, "endPt"));
                        path.MoveTo(s);
                        path.LineTo(e);
                        open = true;
                        ends = new List<SKPoint> { s, e };
                        break;
                    }
                    case "polygon":
                    {
                        var pts = X.Kids(obj, "pt").Select(Pt).ToList();
                        if (pts.Count < 2) break;
                        path.MoveTo(pts[0]);
                        for (int i = 1; i < pts.Count; i++) path.LineTo(pts[i]);
                        bool closed = pts[0] == pts[pts.Count - 1];
                        if (closed || X.Kid(obj, "fillBrush") != null) path.Close();
                        else { open = true; ends = pts; }
                        break;
                    }
                    case "curve":
                    {
                        // segments carry their end points; three CURVE segments in a row are one cubic Bezier
                        // (start, two control points, end), as in the binary format's point and type arrays
                        var segs = X.Kids(obj, "seg").ToList();
                        if (segs.Count == 0) break;
                        var start = new SKPoint(X.Int(segs[0], "x1"), X.Int(segs[0], "y1"));
                        path.MoveTo(start);
                        var all = new List<SKPoint> { start };
                        for (int i = 0; i < segs.Count; i++)
                        {
                            var p2 = new SKPoint(X.Int(segs[i], "x2"), X.Int(segs[i], "y2"));
                            if (X.Str(segs[i], "type", "LINE") == "CURVE" && i + 2 < segs.Count
                                && X.Str(segs[i + 1], "type", "LINE") == "CURVE" && X.Str(segs[i + 2], "type", "LINE") == "CURVE")
                            {
                                var p3 = new SKPoint(X.Int(segs[i + 1], "x2"), X.Int(segs[i + 1], "y2"));
                                var p4 = new SKPoint(X.Int(segs[i + 2], "x2"), X.Int(segs[i + 2], "y2"));
                                path.CubicTo(p2, p3, p4);
                                all.Add(p2); all.Add(p3); all.Add(p4);
                                i += 2;
                            }
                            else { path.LineTo(p2); all.Add(p2); }
                        }
                        bool closed = all.Count > 2 && all[0] == all[all.Count - 1];
                        if (closed || X.Kid(obj, "fillBrush") != null) path.Close();
                        else { open = true; ends = all; }
                        break;
                    }
                }
                return path;
            }

            private void DrawShape(XElement obj, SKMatrix m, Page page, int boxX, int boxY, int boxW, int boxH, int depth = 0)
            {
                if (depth > HwpSecurity.MaxNestingDepth)
                    throw new InvalidDataException("Document nesting exceeds maximum allowed depth.");
                string tag = obj.Name.LocalName;
                if (tag == "container")
                {
                    foreach (var child in obj.Elements().Where(e => ShapeTags.Contains(e.Name.LocalName) || e.Name.LocalName == "pic"))
                    {
                        var cm = m.PreConcat(ShapeMatrix(child));
                        var corg = X.Kid(child, "orgSz");
                        var cbox = cm.MapRect(new SKRect(0, 0, Math.Max(1, X.Int(corg, "width")), Math.Max(1, X.Int(corg, "height"))));
                        if (child.Name.LocalName == "pic") DrawObject(child, (int)cbox.Left, (int)cbox.Top, page, depth + 1);
                        else DrawShape(child, cm, page, (int)cbox.Left, (int)cbox.Top, (int)cbox.Width, (int)cbox.Height, depth + 1);
                    }
                    return;
                }
                bool open;
                List<SKPoint> ends;
                var path = ShapePath(obj, out open, out ends);
                path.Transform(m);
                var ln = X.Kid(obj, "lineShape");
                string style = X.Str(ln, "style", ln == null ? "NONE" : "SOLID");
                SKColor? stroke = style != "NONE" ? WithAlpha(X.Color(X.Str(ln, "color")) ?? SKColors.Black, ln) : null;
                float lw = X.Int(ln, "width", 0);
                if (lw <= 0) lw = 28;   // the thinnest line (0.1 mm)
                var fb = X.Kid(obj, "fillBrush");
                SKColor? fill = null;
                SKColor[] grad = null;
                float angle = 0;
                if (fb != null && !open)
                {
                    var wb = X.Kid(fb, "winBrush");
                    var gr = X.Kid(fb, "gradation");
                    if (gr != null)
                    {
                        grad = X.Kids(gr, "color").Select(c => X.Color(X.Str(c, "value"))).Where(c => c.HasValue).Select(c => c.Value).ToArray();
                        if (grad.Length < 2) grad = null;
                        angle = X.Int(gr, "angle");
                    }
                    if (grad == null && wb != null) fill = WithAlpha(X.Color(X.Str(wb, "faceColor")), wb);
                }
                var sh = X.Kid(obj, "shadow");
                if (sh != null && X.Str(sh, "type", "NONE") != "NONE" && (fill.HasValue || grad != null))
                {
                    var shadow = new SKPath(path);
                    shadow.Offset(X.Int(sh, "offsetX"), X.Int(sh, "offsetY"));
                    page.Ops.Add(new PathOp { Path = shadow, Fill = WithAlpha(X.Color(X.Str(sh, "color")) ?? SKColors.Gray, sh) });
                }
                if (path.PointCount > 0)
                    page.Ops.Add(new PathOp { Path = path, Fill = fill, Gradient = grad, GradientAngle = angle, Stroke = stroke, Width = lw, Type = style });
                if (open && stroke.HasValue && ends != null && ends.Count >= 2)
                {
                    var mapped = ends.Select(p => m.MapPoint(p)).ToList();
                    AddArrow(page, X.Str(ln, "headStyle", "NORMAL"), X.Str(ln, "headSz", "MEDIUM_MEDIUM"), X.Str(ln, "headfill", "1") == "1", mapped[0], mapped[1], lw, stroke.Value);
                    AddArrow(page, X.Str(ln, "tailStyle", "NORMAL"), X.Str(ln, "tailSz", "MEDIUM_MEDIUM"), X.Str(ln, "tailfill", "1") == "1", mapped[mapped.Count - 1], mapped[mapped.Count - 2], lw, stroke.Value);
                }
                // text inside the shape, laid out in its box
                var sub = X.Kid(X.Kid(obj, "drawText"), "subList");
                if (sub != null)
                {
                    var tm = X.Kid(sub.Parent, "textMargin");
                    int l = X.Int(tm, "left", 283), r = X.Int(tm, "right", 283), t2 = X.Int(tm, "top", 283), b = X.Int(tm, "bottom", 283);
                    DrawSubList(sub, boxX + l, boxY + t2, boxW - l - r, boxH - t2 - b, page, 0, 0, int.MaxValue, depth + 1);
                }
            }

            /// <summary>Arrow head at tip, pointing away from the neighbouring point.</summary>
            private static void AddArrow(Page page, string style, string size, bool filled, SKPoint tip, SKPoint from, float lw, SKColor color)
            {
                if (style == "NORMAL" || string.IsNullOrEmpty(style)) return;
                var d = tip - from;
                float len = (float)Math.Sqrt(d.X * d.X + d.Y * d.Y);
                if (len < 1) return;
                var u = new SKPoint(d.X / len, d.Y / len);
                var n = new SKPoint(-u.Y, u.X);
                var parts = (size ?? "MEDIUM_MEDIUM").Split('_');
                Func<string, float> f = s => s == "SMALL" ? 1.5f : s == "LARGE" ? 3.5f : 2.5f;
                float unit = Math.Max(lw * 2.5f, 120f);
                float hw = unit * f(parts[0]) / 2, hl = unit * f(parts.Length > 1 ? parts[1] : parts[0]);
                var path = new SKPath();
                if (style.EndsWith("CIRCLE"))
                {
                    path.AddCircle(tip.X, tip.Y, hw);
                }
                else if (style.EndsWith("BOX"))
                {
                    path.MoveTo(tip + new SKPoint(n.X * hw - u.X * hw, n.Y * hw - u.Y * hw));
                    path.LineTo(tip + new SKPoint(n.X * hw + u.X * hw, n.Y * hw + u.Y * hw));
                    path.LineTo(tip + new SKPoint(-n.X * hw + u.X * hw, -n.Y * hw + u.Y * hw));
                    path.LineTo(tip + new SKPoint(-n.X * hw - u.X * hw, -n.Y * hw - u.Y * hw));
                    path.Close();
                }
                else if (style.EndsWith("DIAMOND"))
                {
                    path.MoveTo(tip + new SKPoint(u.X * hl / 2, u.Y * hl / 2));
                    path.LineTo(tip + new SKPoint(n.X * hw, n.Y * hw));
                    path.LineTo(tip - new SKPoint(u.X * hl / 2, u.Y * hl / 2));
                    path.LineTo(tip - new SKPoint(n.X * hw, n.Y * hw));
                    path.Close();
                }
                else
                {
                    // ARROW, SPEAR, CONCAVE_ARROW
                    var back = tip - new SKPoint(u.X * hl, u.Y * hl);
                    path.MoveTo(tip);
                    path.LineTo(back + new SKPoint(n.X * hw, n.Y * hw));
                    if (style == "SPEAR" || style == "CONCAVE_ARROW") path.LineTo(tip - new SKPoint(u.X * hl * 0.6f, u.Y * hl * 0.6f));
                    path.LineTo(back - new SKPoint(n.X * hw, n.Y * hw));
                    path.Close();
                }
                bool solid = filled && !style.StartsWith("EMPTY");
                page.Ops.Add(new PathOp { Path = path, Fill = solid ? color : (SKColor?)SKColors.White, Stroke = color, Width = lw, Type = "SOLID" });
            }

            // ------------------------------------------------ tables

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

            // ------------------------------------------------ sub lists (cells, text boxes, header and footer)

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

            // ------------------------------------------------ paragraphs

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

        private struct StoredSeg
        {
            public int TextPos, VertPos, VertSize, TextHeight, Baseline, Spacing, HorzPos, HorzSize;
        }

        // Advance width in HWPUNIT; same rules as HwpxPageLayout (4-HWPUNIT grid, half-em spaces).
        private static int Advance(DocModel d, string text, CharStyle cs)
        {
            return Advance(d, DecodeFirstScalar(text), cs);
        }

        private static int Advance(DocModel d, char ch, CharStyle cs)
        {
            return Advance(d, char.IsSurrogate(ch) ? 0xFFFD : (int)ch, cs);
        }

        private static int Advance(DocModel d, int cp, CharStyle cs)
        {
            int lang = LangIndex(cp);
            string face = cs.Font[lang] ?? cs.Font[0];
            bool exact;
            return HwpxTextMeasure.Advance(face, cp, cs.Height, cs.Ratio[lang], cs.Spacing[lang], out exact);
        }

        // ---------------------------------------------------------------- painting

        private static class Painter
        {
            public static void Collect(Page page, FontSet fonts)
            {
                foreach (var g in page.Ops.OfType<GlyphOp>()) fonts.Get(g.Style.Font[g.Lang] ?? g.Style.Font[0], g.Style.Bold, g.Text);
            }

            public static void Paint(SKCanvas canvas, Page page, FontSet fonts, DocModel doc)
            {
                using (var fill = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill })
                using (var stroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Butt })
                using (var text = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill })
                {
                    foreach (var op in page.Ops)
                    {
                        var r = op as RectOp;
                        if (r != null) { fill.Color = r.Color; canvas.DrawRect(r.X, r.Y, r.W, r.H, fill); continue; }
                        var im = op as ImageOp;
                        if (im != null)
                        {
                            using (var skData = SKData.CreateCopy(im.Data))
                            using (var codec = SKCodec.Create(skData))
                            {
                                if (codec == null)
                                {
                                    doc.Warnings.Add("W_RENDER_IMAGE_FORMAT", "{n} picture(s) are in a format that cannot be drawn (for example WMF or EMF).");
                                }
                                else
                                {
                                    var info = codec.Info;
                                    if (info.Width <= 0 || info.Height <= 0 ||
                                        info.Width > HwpSecurity.MaxImageDimension ||
                                        info.Height > HwpSecurity.MaxImageDimension ||
                                        (long)info.Width * info.Height > HwpSecurity.MaxImagePixels)
                                    {
                                        throw new InvalidDataException("Embedded image dimensions exceed maximum allowed limits.");
                                    }
                                    using (var img = SKImage.FromEncodedData(skData))
                                    {
                                        if (img != null) canvas.DrawImage(img, new SKRect(im.X, im.Y, im.X + im.W, im.Y + im.H), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                                        else doc.Warnings.Add("W_RENDER_IMAGE_FORMAT", "{n} picture(s) are in a format that cannot be drawn (for example WMF or EMF).");
                                    }
                                }
                            }
                            continue;
                        }
                        var g = op as GlyphOp;
                        if (g != null)
                        {
                            var font = fonts.Get(g.Style.Font[g.Lang] ?? g.Style.Font[0], g.Style.Bold, g.Text);
                            font.Size = g.Size;
                            font.ScaleX = g.ScaleX;
                            font.SkewX = g.Style.Italic ? -0.2f : 0f;
                            text.Color = g.Style.Color;
                            canvas.DrawText(g.Text, g.X, g.Y, SKTextAlign.Left, font, text);
                            continue;
                        }
                        var l = op as LineOp;
                        if (l != null) { DrawStroke(canvas, stroke, l); continue; }
                        var po = op as PathOp;
                        if (po != null) DrawPath(canvas, fill, stroke, po);
                    }
                }
            }

            private static void DrawPath(SKCanvas canvas, SKPaint fill, SKPaint stroke, PathOp po)
            {
                if (po.Gradient != null)
                {
                    var b = po.Path.Bounds;
                    double a = po.GradientAngle * Math.PI / 180.0;
                    var c = new SKPoint(b.MidX, b.MidY);
                    float r = Math.Max(b.Width, b.Height) / 2;
                    var d = new SKPoint((float)Math.Sin(a) * r, (float)Math.Cos(a) * r);
                    using (var shader = SKShader.CreateLinearGradient(c - d, c + d, po.Gradient, SKShaderTileMode.Clamp))
                    {
                        fill.Shader = shader;
                        fill.Color = SKColors.Black;
                        canvas.DrawPath(po.Path, fill);
                        fill.Shader = null;
                    }
                }
                else if (po.Fill.HasValue)
                {
                    fill.Color = po.Fill.Value;
                    canvas.DrawPath(po.Path, fill);
                }
                if (po.Stroke.HasValue)
                {
                    stroke.Color = po.Stroke.Value;
                    stroke.StrokeWidth = Math.Max(1f, po.Width);
                    string t = po.Type ?? "SOLID";
                    float w = stroke.StrokeWidth;
                    SKPathEffect pe = null;
                    if (t.StartsWith("DASH") || t == "LONG_DASH") pe = SKPathEffect.CreateDash(t == "LONG_DASH" ? new[] { w * 10, w * 4 } : t == "DASH" ? new[] { w * 6, w * 3 } : new[] { w * 6, w * 2, w, w * 2 }, 0);
                    else if (t == "DOT" || t == "CIRCLE") pe = SKPathEffect.CreateDash(new[] { w, w * 2 }, 0);
                    using (pe)
                    {
                        stroke.PathEffect = pe;
                        stroke.StrokeJoin = SKStrokeJoin.Miter;
                        canvas.DrawPath(po.Path, stroke);
                        stroke.PathEffect = null;
                    }
                }
            }

            private static void DrawStroke(SKCanvas canvas, SKPaint p, LineOp l)
            {
                p.Color = l.Color;
                p.StrokeWidth = Math.Max(1f, l.Width);
                string t = l.Type ?? "SOLID";
                float w = p.StrokeWidth;
                SKPathEffect pe = null;
                if (t.StartsWith("DASH") || t == "LONG_DASH") pe = SKPathEffect.CreateDash(new[] { w * 6, w * 3 }, 0);
                else if (t == "DOT" || t == "CIRCLE") pe = SKPathEffect.CreateDash(new[] { w, w * 2 }, 0);
                using (pe)
                {
                    p.PathEffect = pe;
                    if (t == "DOUBLE_SLIM" || t == "SLIM_THICK" || t == "THICK_SLIM" || t == "SLIM_THICK_SLIM")
                    {
                        bool horizontal = Math.Abs(l.Y1 - l.Y2) < Math.Abs(l.X1 - l.X2);
                        float dx = horizontal ? 0 : w, dy = horizontal ? w : 0;
                        p.StrokeWidth = Math.Max(1f, w / 2);
                        canvas.DrawLine(l.X1 - dx, l.Y1 - dy, l.X2 - dx, l.Y2 - dy, p);
                        canvas.DrawLine(l.X1 + dx, l.Y1 + dy, l.X2 + dx, l.Y2 + dy, p);
                    }
                    else
                    {
                        canvas.DrawLine(l.X1, l.Y1, l.X2, l.Y2, p);
                    }
                    p.PathEffect = null;
                }
            }
        }

        // ---------------------------------------------------------------- fonts

        internal sealed class FontSet
        {
            private readonly Dictionary<string, SKTypeface> _byKey = new Dictionary<string, SKTypeface>(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, SKTypeface> _bundled = new Dictionary<string, SKTypeface>();
            private readonly Dictionary<string, SKFont> _fonts = new Dictionary<string, SKFont>();
            private readonly HashSet<string> _substituted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            private Dictionary<string, string> _linuxIndex;
            private readonly Dictionary<SKTypeface, HashSet<int>> _usage = new Dictionary<SKTypeface, HashSet<int>>();
            private Dictionary<SKTypeface, SKTypeface> _subsets;

            /// <summary>Replace every used typeface by a copy that holds only the drawn glyphs (PDF size).</summary>
            public void BuildSubsets()
            {
                _subsets = new Dictionary<SKTypeface, SKTypeface>();
                foreach (var kv in _usage)
                {
                    try
                    {
                        int index;
                        byte[] data;
                        using (var st = kv.Key.OpenStream(out index))
                        {
                            if (st == null || st.Length <= 0 || st.Length > HwpSecurity.MaxBinaryEntryBytes) continue;
                            data = new byte[st.Length];
                            int read = st.Read(data, data.Length);
                            if (read != data.Length) continue;
                        }
                        string text = string.Concat(kv.Value.Where(cp => Rune.IsValid(cp)).Select(char.ConvertFromUtf32));
                        ushort[] glyphs;
                        using (var f = new SKFont(kv.Key)) glyphs = f.GetGlyphs(text);
                        var sub = TrueTypeSubset.Subset(data, index, new HashSet<ushort>(glyphs));
                        if (sub == null) continue;
                        var tf = SKTypeface.FromData(SKData.CreateCopy(sub));
                        if (tf != null) _subsets[kv.Key] = tf;
                    }
                    catch (Exception) { }
                }
            }

            private static readonly string[] SerifHints = { "바탕", "명조", "궁서", "batang", "myeongjo", "gungsuh", "serif", "times", "신명", "hymjre", "hcr batang" };

            public static bool IsSerif(string face)
            {
                if (string.IsNullOrEmpty(face)) return true;
                string f = face.ToLowerInvariant();
                if (f.Contains("sans")) return false;
                return SerifHints.Any(h => f.Contains(h));
            }

            private SKTypeface Bundled(string file)
            {
                SKTypeface tf;
                if (_bundled.TryGetValue(file, out tf)) return tf;
                using (var s = typeof(HwpxRenderer).Assembly.GetManifestResourceStream("HwpAi.Core.Render.Fonts." + file))
                {
                    if (s == null) throw new InvalidOperationException("Bundled font missing: " + file);
                    using (var ms = new MemoryStream())
                    {
                        s.CopyTo(ms);
                        tf = SKTypeface.FromData(SKData.CreateCopy(ms.ToArray()));
                    }
                }
                _bundled[file] = tf;
                return tf;
            }

            private SKTypeface BundledFor(string face, bool bold)
            {
                return IsSerif(face)
                    ? Bundled(bold ? "NanumMyeongjo-Bold.ttf" : "NanumMyeongjo-Regular.ttf")
                    : Bundled(bold ? "NanumGothic-Bold.ttf" : "NanumGothic-Regular.ttf");
            }

            /// <summary>HWPAI_RENDER_FONTS=bundled draws every face with the bundled fonts, so output is the same on
            /// every machine (tests compare against stored pictures).</summary>
            private static readonly bool BundledOnly =
                string.Equals(Environment.GetEnvironmentVariable("HWPAI_RENDER_FONTS"), "bundled", StringComparison.OrdinalIgnoreCase);

            private SKTypeface Installed(string face, bool bold)
            {
                if (string.IsNullOrEmpty(face) || BundledOnly) return null;
                var style = bold ? SKFontStyle.Bold : SKFontStyle.Normal;
                var tf = SKFontManager.Default.MatchFamily(face, style);
                if (tf != null && string.Equals(tf.FamilyName, face, StringComparison.OrdinalIgnoreCase)) return tf;
                if (tf != null && !OperatingSystem.IsLinux()) return tf;   // localized family names (Windows, macOS) match by alias
                if (OperatingSystem.IsLinux())
                {
                    if (_linuxIndex == null) _linuxIndex = IndexLinuxFonts();
                    string file;
                    if (_linuxIndex.TryGetValue(face, out file)) return SKTypeface.FromFile(file);
                }
                string path;
                int faceIndex;
                if (FontMetrics.TryGetInstalledFontFile(face, out path, out faceIndex))
                {
                    try { var direct = SKTypeface.FromFile(path, faceIndex); if (direct != null) return direct; }
                    catch { }
                }
                return null;
            }

            private static Dictionary<string, string> IndexLinuxFonts()
            {
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                var dirs = new[] { "/usr/share/fonts", "/usr/local/share/fonts", Path.Combine(home, ".fonts"), Path.Combine(home, ".local/share/fonts") };
                int seen = 0;
                foreach (var d in dirs.Where(Directory.Exists))
                {
                    IEnumerable<string> files;
                    try { files = Directory.EnumerateFiles(d, "*.*", SearchOption.AllDirectories); }
                    catch (Exception) { continue; }
                    foreach (var f in files)
                    {
                        string e = Path.GetExtension(f).ToLowerInvariant();
                        if (e != ".ttf" && e != ".otf" && e != ".ttc") continue;
                        if (++seen > 3000) return map;
                        try
                        {
                            using (var tf = SKTypeface.FromFile(f))
                                if (tf != null && !map.ContainsKey(tf.FamilyName)) map[tf.FamilyName] = f;
                        }
                        catch (Exception) { }
                    }
                }
                return map;
            }

            private SKTypeface Typeface(string face, bool bold)
            {
                string key = (face ?? "") + "|" + (bold ? "b" : "r");
                SKTypeface tf;
                if (_byKey.TryGetValue(key, out tf)) return tf;
                tf = Installed(face, bold);
                if (tf == null)
                {
                    tf = BundledFor(face, bold);
                    if (!string.IsNullOrEmpty(face)) _substituted.Add(face);
                }
                _byKey[key] = tf;
                return tf;
            }

            public SKFont Get(string face, bool bold, string text)
            {
                var tf = Typeface(face, bold);
                int cp = DecodeFirstScalar(text);
                if (!tf.ContainsGlyph(cp))
                {
                    var b = BundledFor(face, bold);
                    if (b.ContainsGlyph(cp)) tf = b;
                    else
                    {
                        var other = IsSerif(face) ? Bundled(bold ? "NanumGothic-Bold.ttf" : "NanumGothic-Regular.ttf") : Bundled(bold ? "NanumMyeongjo-Bold.ttf" : "NanumMyeongjo-Regular.ttf");
                        if (other.ContainsGlyph(cp)) tf = other;
                        else
                        {
                            var m = SKFontManager.Default.MatchCharacter(cp);
                            if (m != null) tf = m;
                        }
                    }
                }
                HashSet<int> set;
                if (!_usage.TryGetValue(tf, out set)) _usage[tf] = set = new HashSet<int>();
                set.Add(cp);
                bool fakeBold = bold && tf.FontStyle.Weight < 600;
                SKTypeface small;
                if (_subsets != null && _subsets.TryGetValue(tf, out small)) tf = small;
                string key = tf.FamilyName + "|" + tf.FontStyle.Weight.ToString(CultureInfo.InvariantCulture) + "|" + tf.GetHashCode().ToString(CultureInfo.InvariantCulture) + (fakeBold ? "|fb" : "");
                SKFont font;
                if (!_fonts.TryGetValue(key, out font))
                {
                    font = new SKFont(tf) { Embolden = fakeBold, Subpixel = true, Edging = SKFontEdging.Antialias, LinearMetrics = true };
                    _fonts[key] = font;
                }
                return font;
            }

            public IEnumerable<string> Warnings()
            {
                if (_substituted.Count > 0)
                    yield return "W_FONT_SUBSTITUTED: not installed, drawn with bundled Nanum fonts at the original character positions: " + string.Join(", ", _substituted.OrderBy(x => x, StringComparer.Ordinal)) + ".";
            }
        }
    }
}
