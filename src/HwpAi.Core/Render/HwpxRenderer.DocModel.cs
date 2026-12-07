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
                HwpxPackageContents pkg = HwpxPackageReader.Read(path, includeAllEntries: false, includeBinData: true, includeContentHpf: true);

                if (pkg.HeaderBytes == null) throw new InvalidDataException("Contents/header.xml not found; not an .hwpx document.");
                if (pkg.Sections.Count == 0) throw new InvalidDataException("No Contents/sectionN.xml found.");

                m.ParseHeader(HwpSecurity.LoadXml(pkg.HeaderBytes));
                foreach (var kv in pkg.Sections)
                {
                    var secDoc = HwpSecurity.LoadXml(kv.Value.Value);
                    if (secDoc.Root != null) m.Sections.Add(secDoc.Root);
                }
                if (m.Sections.Count == 0) throw new InvalidDataException("No valid section root element found.");

                // binary items: content.hpf maps ids to BinData paths; fall back to the file name without extension
                var hrefs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (pkg.ContentHpfBytes != null)
                {
                    try
                    {
                        foreach (var it in HwpSecurity.LoadXml(pkg.ContentHpfBytes).Descendants().Where(e => e.Name.LocalName == "item"))
                        {
                            string id = (string)it.Attribute("id"), href = (string)it.Attribute("href");
                            if (id != null && href != null) hrefs[id] = href;
                        }
                    }
                    catch (System.Xml.XmlException) { }
                }
                foreach (var be in pkg.BinEntries)
                {
                    string key = Path.GetFileNameWithoutExtension(be.Key);
                    if (!m.Bin.ContainsKey(key)) m.Bin[key] = be.Value;
                    foreach (var kv in hrefs.Where(k => string.Equals(k.Value, be.Key, StringComparison.OrdinalIgnoreCase)))
                    {
                        if (!m.Bin.ContainsKey(kv.Key)) m.Bin[kv.Key] = be.Value;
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
            public static IEnumerable<XElement> Kids(XElement e, string local) => HwpxXmlHelpers.Kids(e, local);
            public static XElement Kid(XElement e, string local) => HwpxXmlHelpers.Kid(e, local);
            public static int Int(XElement e, string attr, int def = 0) => HwpxXmlHelpers.Int(e, attr, def);
            public static string Str(XElement e, string attr, string def = null) => HwpxXmlHelpers.Str(e, attr, def);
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
    }
}
