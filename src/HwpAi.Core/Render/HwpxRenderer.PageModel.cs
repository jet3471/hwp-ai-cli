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
    }
}
