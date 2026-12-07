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
        }
    }
}
