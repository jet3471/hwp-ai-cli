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
    }
}
