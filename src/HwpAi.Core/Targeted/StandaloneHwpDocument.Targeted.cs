using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using HwpAiAssistant.Layout;

namespace HwpAiAssistant
{
    /// <summary>
    /// Edits that target one occurrence of a text in an .hwpx document:
    /// replace only the Nth match, and place a signature picture over a matched text (for the seal or signature mark after a signer name).
    /// Both work on the lossless XML tree, so they need an .hwpx loaded with its original XML.
    /// </summary>
    public partial class StandaloneHwpDocument
    {
        private sealed class TextNodeSpan
        {
            public XText Node;
            public int Start;
            public int Length;
        }

        private sealed class TextHit
        {
            public XElement Paragraph;
            public XText Node;        // non-null when the match sits inside one XText node
            public int Offset;        // index of the match inside Node.Value (when Node != null)
            public int ParaOffset;    // index of the match inside the paragraph's plain text
            public string ParaText;   // the paragraph's plain text (direct runs only)
            public List<TextNodeSpan> Spans;
        }

        /// <summary>All occurrences of <paramref name="search"/> in document order (body and table cells),
        /// including matches split across adjacent runs within the same paragraph.</summary>
        private List<TextHit> FindTextHits(string search)
        {
            var hits = new List<TextHit>();
            if (!HasLosslessHwpxDom || string.IsNullOrEmpty(search)) return hits;
            foreach (var secDoc in _hwpxSectionDocs.Values)
            {
                foreach (var p in secDoc.Descendants(HpNs + "p"))
                {
                    var sb = new StringBuilder();
                    var spans = new List<TextNodeSpan>();
                    foreach (var t in p.Elements(HpNs + "run").Elements(HpNs + "t"))
                    {
                        foreach (var node in t.Nodes())
                        {
                            if (node is XText xt)
                            {
                                spans.Add(new TextNodeSpan { Node = xt, Start = sb.Length, Length = xt.Value.Length });
                                sb.Append(xt.Value);
                            }
                            else if (node is XElement el)
                            {
                                if (el.Name.LocalName == "lineBreak") sb.Append('\n');
                                else if (el.Name.LocalName == "tab") sb.Append('\t');
                            }
                        }
                    }
                    string paraText = sb.ToString();
                    int idx = 0;
                    while ((idx = paraText.IndexOf(search, idx, StringComparison.Ordinal)) >= 0)
                    {
                        XText singleNode = null;
                        int singleOffset = -1;
                        foreach (var sp in spans)
                        {
                            if (idx >= sp.Start && idx + search.Length <= sp.Start + sp.Length)
                            {
                                singleNode = sp.Node;
                                singleOffset = idx - sp.Start;
                                break;
                            }
                        }
                        hits.Add(new TextHit
                        {
                            Paragraph = p,
                            Node = singleNode,
                            Offset = singleOffset,
                            ParaOffset = idx,
                            ParaText = paraText,
                            Spans = spans
                        });
                        idx += search.Length;
                    }
                }
            }
            return hits;
        }

        /// <summary>Number of occurrences that <see cref="ReplaceNthTextInDocument"/> can target.</summary>
        public int CountTargetableTextOccurrences(string search)
        {
            return FindTextHits(search).Count;
        }

        /// <summary>Replace only the Nth (1-based) occurrence of <paramref name="oldText"/>.</summary>
        public bool ReplaceNthTextInDocument(string oldText, string newText, int nth, out string errorMsg)
        {
            errorMsg = null;
            if (!HasLosslessHwpxDom)
            {
                errorMsg = "--nth needs an .hwpx document.";
                return false;
            }
            string normOld = NormalizeSearchText(oldText);
            string normNew = NormalizeSearchText(newText ?? "");
            var hits = FindTextHits(normOld);
            if (hits.Count == 0)
            {
                errorMsg = "Target text was not found in the document.";
                return false;
            }
            if (nth < 1 || nth > hits.Count)
            {
                errorMsg = string.Format(CultureInfo.InvariantCulture,
                    "--nth {0} is out of range: the text occurs {1} time(s).", nth, hits.Count);
                return false;
            }
            var hit = hits[nth - 1];
            string rep = HwpSecurity.StripInvalidXmlChars(normNew);
            if (hit.Node != null)
            {
                string v = hit.Node.Value;
                hit.Node.Value = v.Substring(0, hit.Offset) + rep + v.Substring(hit.Offset + normOld.Length);
            }
            else
            {
                int matchStart = hit.ParaOffset;
                int matchEnd = hit.ParaOffset + normOld.Length;
                bool inserted = false;
                foreach (var sp in hit.Spans)
                {
                    int spEnd = sp.Start + sp.Length;
                    if (spEnd <= matchStart || sp.Start >= matchEnd) continue;
                    string v = sp.Node.Value;
                    string prefix = matchStart > sp.Start ? v.Substring(0, matchStart - sp.Start) : "";
                    string suffix = matchEnd < spEnd ? v.Substring(matchEnd - sp.Start) : "";
                    if (!inserted)
                    {
                        sp.Node.Value = prefix + rep + suffix;
                        inserted = true;
                    }
                    else
                    {
                        sp.Node.Value = suffix;
                    }
                }
            }
            hit.Paragraph.Element(HpNs + "linesegarray")?.Remove();
            SyncModelTextFromXml();
            NotifyChanged();
            return true;
        }

        /// <summary>Copy paragraph and cell text back from the XML tree into the block model (used after XML-only edits).</summary>
        private void SyncModelTextFromXml()
        {
            foreach (var b in Blocks)
            {
                if (b.Kind == StandaloneBlockKind.Paragraph && b.SourceElement != null)
                {
                    b.Text = PlainTextOfParagraph(b.SourceElement);
                }
                else if (b.Kind == StandaloneBlockKind.Table && b.CellGrid != null)
                {
                    foreach (var cell in b.CellGrid.SelectMany(r => r))
                    {
                        if (cell.IsMergedHidden || cell.SourceTcElement == null) continue;
                        var subList = cell.SourceTcElement.Element(HpNs + "subList");
                        if (subList == null) continue;
                        cell.Text = string.Join("\n", subList.Elements(HpNs + "p").Select(PlainTextOfParagraph));
                    }
                    b.SyncRowsFromCellGrid();
                }
            }
        }

        private static string PlainTextOfParagraph(XElement p)
        {
            var sb = new StringBuilder();
            foreach (var t in p.Elements(HpNs + "run").Elements(HpNs + "t"))
                sb.Append(DecodeHwpxTElement(t));
            return sb.ToString();
        }

        /// <summary>Result of <see cref="PlaceSignatureOverText"/>.</summary>
        public sealed class SignaturePlacement
        {
            public string BinaryItemId;
            public int WidthHu;
            public int HeightHu;
            public int HorzOffsetHu;
            public int VertOffsetHu;
            public bool Estimated;   // true when the text position came from font metrics without a stored line layout
            public string Align;
        }

        /// <summary>
        /// Put a picture over the Nth occurrence of <paramref name="match"/> as a floating object
        /// (behind the text by default, like a seal stamped on the seal mark).
        /// The horizontal position comes from the paragraph's stored line layout and font metrics.
        /// </summary>
        public SignaturePlacement PlaceSignatureOverText(string imagePath, string match, int nth, double widthMm, bool behindText, out string errorMsg)
        {
            errorMsg = null;
            if (!HasLosslessHwpxDom)
            {
                errorMsg = "sign-image needs an .hwpx document.";
                return null;
            }
            if (!double.IsFinite(widthMm) || widthMm <= 0)
            {
                errorMsg = "Signature width must be a positive finite number.";
                return null;
            }
            byte[] img;
            int pxW, pxH;
            string ext, mediaType;
            if (!ReadImageInfo(imagePath, out img, out pxW, out pxH, out ext, out mediaType, out errorMsg))
                return null;

            var hits = FindTextHits(match);
            if (hits.Count == 0)
            {
                errorMsg = "Text '" + match + "' was not found in the document.";
                return null;
            }
            if (nth < 1 || nth > hits.Count)
            {
                errorMsg = string.Format(CultureInfo.InvariantCulture,
                    "--nth {0} is out of range: '{1}' occurs {2} time(s).", nth, match, hits.Count);
                return null;
            }
            var hit = hits[nth - 1];
            var p = hit.Paragraph;

            int widthHu = (int)Math.Round(widthMm * 7200.0 / 25.4);
            int heightHu = (int)Math.Round(widthHu * (double)pxH / pxW);

            // Paragraph geometry: alignment from paraPr, line box from the stored lineseg when present.
            string paraPrId = (string)p.Attribute("paraPrIDRef") ?? "0";
            var paraPr = _hwpxHeaderDoc.Descendants(HhNs + "paraPr").FirstOrDefault(e => (string)e.Attribute("id") == paraPrId);
            string align = (string)paraPr?.Element(HhNs + "align")?.Attribute("horizontal") ?? "JUSTIFY";

            // Width of each character run before and inside the match, with the run's character shape.
            var runs = p.Elements(HpNs + "run").ToList();
            int prefixW = 0, matchW = 0, totalW = 0, lineHeight = 1000;
            int pos = 0;
            foreach (var run in runs)
            {
                string cpr = (string)run.Attribute("charPrIDRef") ?? "0";
                CharShapeMetrics cm = GetCharShapeMetrics(cpr);
                foreach (var t in run.Elements(HpNs + "t"))
                {
                    foreach (var node in t.Nodes())
                    {
                        if (node is XText xt)
                        {
                            foreach (char ch in xt.Value)
                            {
                                int w = cm.Width(ch);
                                if (pos < hit.ParaOffset) prefixW += w;
                                else if (pos < hit.ParaOffset + match.Length) { matchW += w; lineHeight = Math.Max(lineHeight, cm.Height); }
                                totalW += w;
                                pos++;
                            }
                        }
                        else if (node is XElement el && (el.Name.LocalName == "lineBreak" || el.Name.LocalName == "tab"))
                        {
                            if (el.Name.LocalName == "tab")
                            {
                                int w = cm.Width('\t');
                                if (pos < hit.ParaOffset) prefixW += w;
                                else if (pos < hit.ParaOffset + match.Length) matchW += w;
                                totalW += w;
                            }
                            pos++;
                        }
                    }
                }
            }

            var seg = p.Element(HpNs + "linesegarray")?.Elements(HpNs + "lineseg").FirstOrDefault();
            bool estimated = seg == null;
            int lineStart = seg != null ? ReadIntAttr(seg, "horzpos", 0) : 0;
            int lineWidth = seg != null ? ReadIntAttr(seg, "horzsize", 0) : 0;
            int textHeight = seg != null ? ReadIntAttr(seg, "textheight", lineHeight) : lineHeight;
            if (lineWidth <= 0)
            {
                lineWidth = EstimateParagraphWidth(p);
                estimated = true;
            }

            int textStart;
            switch (align)
            {
                case "RIGHT": textStart = lineStart + lineWidth - totalW; break;
                case "CENTER": textStart = lineStart + (lineWidth - totalW) / 2; break;
                default: textStart = lineStart; break;
            }
            int centerX = textStart + prefixW + matchW / 2;
            int horzOffset = centerX - widthHu / 2;
            int vertOffset = (textHeight - heightHu) / 2;

            // Package entry and manifest item.
            string itemId = NextBinaryItemId();
            string href = "BinData/" + itemId + "." + ext;
            _preservedHwpxEntries[href] = img;
            AddManifestItem(itemId, href, mediaType);

            XText anchorNode = hit.Node ?? hit.Spans?.FirstOrDefault(sp => sp.Start + sp.Length > hit.ParaOffset)?.Node;
            var run0 = anchorNode?.Parent?.Parent ?? p.Elements(HpNs + "run").FirstOrDefault();   // hp:t -> hp:run
            if (run0 == null || run0.Name != HpNs + "run")
            {
                errorMsg = "Could not find the run that holds the matched text.";
                return null;
            }
            var pic = BuildFloatingPicture(itemId, pxW, pxH, widthHu, heightHu, horzOffset, vertOffset, behindText, Path.GetFileName(imagePath));
            run0.AddFirst(pic);
            // Keep the stored line layout: a floating picture behind or in front of the text does not move the text.

            NotifyChanged();
            return new SignaturePlacement
            {
                BinaryItemId = itemId,
                WidthHu = widthHu,
                HeightHu = heightHu,
                HorzOffsetHu = horzOffset,
                VertOffsetHu = vertOffset,
                Estimated = estimated,
                Align = align
            };
        }

        private sealed class CharShapeMetrics
        {
            public int Height = 1000;         // HWPUNIT (1/100 pt)
            public FontMetric HangulFont;
            public FontMetric LatinFont;
            public int HangulRatio = 100, LatinRatio = 100;
            public int HangulSpacing, LatinSpacing;   // percent of the font size

            public int Width(char ch)
            {
                bool hangul = ch >= 0x1100 && (ch <= 0x11FF || (ch >= 0x3130 && ch <= 0x318F) || (ch >= 0xAC00 && ch <= 0xD7A3));
                bool wide = hangul || ch >= 0x2E80;
                FontMetric f = wide ? HangulFont : LatinFont;
                int ratio = wide ? HangulRatio : LatinRatio;
                int spacing = wide ? HangulSpacing : LatinSpacing;
                int em;
                if (f == null) em = wide ? 1000 : (ch == ' ' ? 300 : 550);
                else
                {
                    int w;
                    int lang = hangul ? 0 : (wide ? 2 : 1);
                    if (!f.TryGetAdvanceMilli(ch, lang, out w)) w = hangul ? 1000 : (wide ? 1000 : 550);
                    em = w;
                }
                double adv = Height * em / 1000.0 * ratio / 100.0 + Height * spacing / 100.0;
                return (int)Math.Round(adv);
            }
        }

        private CharShapeMetrics GetCharShapeMetrics(string charPrId)
        {
            var m = new CharShapeMetrics();
            var cpr = _hwpxHeaderDoc.Descendants(HhNs + "charPr").FirstOrDefault(e => (string)e.Attribute("id") == charPrId);
            if (cpr == null) return m;
            m.Height = ReadIntAttr(cpr, "height", 1000);
            var fontRef = cpr.Element(HhNs + "fontRef");
            var ratio = cpr.Element(HhNs + "ratio");
            var spacing = cpr.Element(HhNs + "spacing");
            m.HangulFont = FindFaceMetric("HANGUL", (string)fontRef?.Attribute("hangul"));
            m.LatinFont = FindFaceMetric("LATIN", (string)fontRef?.Attribute("latin"));
            if (ratio != null) { m.HangulRatio = ReadIntAttr(ratio, "hangul", 100); m.LatinRatio = ReadIntAttr(ratio, "latin", 100); }
            if (spacing != null) { m.HangulSpacing = ReadIntAttr(spacing, "hangul", 0); m.LatinSpacing = ReadIntAttr(spacing, "latin", 0); }
            return m;
        }

        private FontMetric FindFaceMetric(string lang, string fontId)
        {
            var face = _hwpxHeaderDoc.Descendants(HhNs + "fontface").FirstOrDefault(e => (string)e.Attribute("lang") == lang);
            var font = face?.Elements(HhNs + "font").FirstOrDefault(e => (string)e.Attribute("id") == (fontId ?? "0"));
            bool exact;
            return FontMetrics.Find((string)font?.Attribute("face"), out exact);
        }

        /// <summary>Width available to a paragraph without a stored line layout: cell width minus cell margins, or the page body width.</summary>
        private int EstimateParagraphWidth(XElement p)
        {
            var tc = p.Ancestors(HpNs + "tc").FirstOrDefault();
            if (tc != null)
            {
                int w = ReadIntAttr(tc.Element(HpNs + "cellSz"), "width", 0);
                var mg = tc.Element(HpNs + "cellMargin");
                if (mg != null) w -= ReadIntAttr(mg, "left", 0) + ReadIntAttr(mg, "right", 0);
                if (w > 0) return w;
            }
            var pagePr = _hwpxSectionDocs.Values.First().Descendants(HpNs + "pagePr").FirstOrDefault();
            var margin = pagePr?.Element(HpNs + "margin");
            int pw = ReadIntAttr(pagePr, "width", HwpUnits.MmToHwpUnit(210.0));
            if (margin != null) pw -= ReadIntAttr(margin, "left", HwpUnits.MmToHwpUnit(30.0)) + ReadIntAttr(margin, "right", HwpUnits.MmToHwpUnit(30.0));
            return pw;
        }

        private static bool ReadImageInfo(string path, out byte[] data, out int w, out int h, out string ext, out string mediaType, out string error)
        {
            data = null; w = h = 0; ext = null; mediaType = null; error = null;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                error = "Image file not found: " + path;
                return false;
            }
            data = HwpSecurity.ReadFileBytesWithLimit(path, HwpSecurity.MaxImageFileBytes);
            if (data.Length >= 24 &&
                data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 &&
                data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A &&
                data[12] == 'I' && data[13] == 'H' && data[14] == 'D' && data[15] == 'R')
            {
                uint uw = ((uint)data[16] << 24) | ((uint)data[17] << 16) | ((uint)data[18] << 8) | data[19];
                uint uh = ((uint)data[20] << 24) | ((uint)data[21] << 16) | ((uint)data[22] << 8) | data[23];
                if (uw == 0 || uh == 0 || uw > HwpSecurity.MaxImageDimension || uh > HwpSecurity.MaxImageDimension || (ulong)uw * uh > (ulong)HwpSecurity.MaxImagePixels)
                {
                    error = "Image dimensions exceed maximum allowed limits: " + path;
                    return false;
                }
                w = (int)uw;
                h = (int)uh;
                ext = "png"; mediaType = "image/png";
            }
            else if (data.Length > 4 && data[0] == 0xFF && data[1] == 0xD8)
            {
                int i = 2;
                while (i + 1 < data.Length)
                {
                    if (data[i] != 0xFF) { i++; continue; }
                    while (i + 1 < data.Length && data[i + 1] == 0xFF) i++;
                    if (i + 1 >= data.Length) break;
                    byte marker = data[i + 1];
                    if (marker == 0x00 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD9))
                    {
                        if (marker == 0xD9) break;
                        i += 2;
                        continue;
                    }
                    if (marker == 0xDA) break;
                    if (i + 3 >= data.Length) break;
                    int len = (data[i + 2] << 8) | data[i + 3];
                    if (len < 2 || i + 2 + len > data.Length) break;
                    if (marker >= 0xC0 && marker <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC)
                    {
                        if (len < 7 || i + 8 >= data.Length) break;
                        h = (data[i + 5] << 8) | data[i + 6];
                        w = (data[i + 7] << 8) | data[i + 8];
                        break;
                    }
                    i += 2 + len;
                }
                if (w > HwpSecurity.MaxImageDimension || h > HwpSecurity.MaxImageDimension || (long)w * h > HwpSecurity.MaxImagePixels)
                {
                    error = "Image dimensions exceed maximum allowed limits: " + path;
                    return false;
                }
                ext = "jpg"; mediaType = "image/jpeg";
            }
            if (w <= 0 || h <= 0)
            {
                error = "Only PNG and JPEG images are supported: " + path;
                return false;
            }
            return true;
        }

        private string NextBinaryItemId()
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var key in _preservedHwpxEntries.Keys)
            {
                if (key.StartsWith("BinData/", StringComparison.OrdinalIgnoreCase))
                    used.Add(Path.GetFileNameWithoutExtension(key));
            }
            foreach (var img in _hwpxSectionDocs.Values.SelectMany(d => d.Descendants(HcNs + "img")))
            {
                string id = (string)img.Attribute("binaryItemIDRef");
                if (!string.IsNullOrEmpty(id)) used.Add(id);
            }
            int n = 1;
            while (used.Contains("image" + n.ToString(CultureInfo.InvariantCulture))) n++;
            return "image" + n.ToString(CultureInfo.InvariantCulture);
        }

        private void AddManifestItem(string id, string href, string mediaType)
        {
            const string hpf = "Contents/content.hpf";
            byte[] bytes;
            string xml = _preservedHwpxEntries.TryGetValue(hpf, out bytes) && bytes != null && bytes.Length > 0
                ? new UTF8Encoding(false).GetString(bytes)
                : BuildHwpxContentHpf();
            string item = "<opf:item id=\"" + id + "\" href=\"" + href + "\" media-type=\"" + mediaType + "\" isEmbeded=\"1\"/>";
            int close = xml.IndexOf("</opf:manifest>", StringComparison.Ordinal);
            if (close < 0) return;
            xml = xml.Substring(0, close) + item + xml.Substring(close);
            _preservedHwpxEntries[hpf] = new UTF8Encoding(false).GetBytes(xml);
        }

        private static string U32(int v)
        {
            return ((uint)v).ToString(CultureInfo.InvariantCulture);
        }

        private XElement BuildFloatingPicture(string itemId, int pxW, int pxH, int widthHu, int heightHu, int horzOffset, int vertOffset, bool behindText, string fileName)
        {
            // Original size in HWPUNIT at 96 dpi (75 HWPUNIT per pixel), the way Hangul records inserted pictures.
            int orgW = pxW * 75, orgH = pxH * 75;
            double sx = (double)widthHu / orgW, sy = (double)heightHu / orgH;
            uint picId = 1800000000u + (uint)(Math.Abs(Guid.NewGuid().GetHashCode()) % 90000000);
            XNamespace hp = HpNs, hc = HcNs;
            return new XElement(hp + "pic",
                new XAttribute("id", picId.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("zOrder", "100"),
                new XAttribute("numberingType", "PICTURE"),
                new XAttribute("textWrap", behindText ? "BEHIND_TEXT" : "IN_FRONT_OF_TEXT"),
                new XAttribute("textFlow", "BOTH_SIDES"),
                new XAttribute("lock", "0"),
                new XAttribute("dropcapstyle", "None"),
                new XAttribute("href", ""),
                new XAttribute("groupLevel", "0"),
                new XAttribute("instid", (picId - 1000000u).ToString(CultureInfo.InvariantCulture)),
                new XAttribute("reverse", "0"),
                new XElement(hp + "offset", new XAttribute("x", "0"), new XAttribute("y", "0")),
                new XElement(hp + "orgSz", new XAttribute("width", orgW), new XAttribute("height", orgH)),
                new XElement(hp + "curSz", new XAttribute("width", widthHu), new XAttribute("height", heightHu)),
                new XElement(hp + "flip", new XAttribute("horizontal", "0"), new XAttribute("vertical", "0")),
                new XElement(hp + "rotationInfo", new XAttribute("angle", "0"), new XAttribute("centerX", widthHu / 2), new XAttribute("centerY", heightHu / 2), new XAttribute("rotateimage", "1")),
                new XElement(hp + "renderingInfo",
                    new XElement(hc + "transMatrix", new XAttribute("e1", "1"), new XAttribute("e2", "0"), new XAttribute("e3", "0"), new XAttribute("e4", "0"), new XAttribute("e5", "1"), new XAttribute("e6", "0")),
                    new XElement(hc + "scaMatrix", new XAttribute("e1", sx.ToString("0.######", CultureInfo.InvariantCulture)), new XAttribute("e2", "0"), new XAttribute("e3", "0"), new XAttribute("e4", "0"), new XAttribute("e5", sy.ToString("0.######", CultureInfo.InvariantCulture)), new XAttribute("e6", "0")),
                    new XElement(hc + "rotMatrix", new XAttribute("e1", "1"), new XAttribute("e2", "0"), new XAttribute("e3", "0"), new XAttribute("e4", "0"), new XAttribute("e5", "1"), new XAttribute("e6", "0"))),
                new XElement(hp + "imgRect",
                    new XElement(hc + "pt0", new XAttribute("x", 0), new XAttribute("y", 0)),
                    new XElement(hc + "pt1", new XAttribute("x", orgW), new XAttribute("y", 0)),
                    new XElement(hc + "pt2", new XAttribute("x", orgW), new XAttribute("y", orgH)),
                    new XElement(hc + "pt3", new XAttribute("x", 0), new XAttribute("y", orgH))),
                new XElement(hp + "imgClip", new XAttribute("left", 0), new XAttribute("right", orgW), new XAttribute("top", 0), new XAttribute("bottom", orgH)),
                new XElement(hp + "inMargin", new XAttribute("left", 0), new XAttribute("right", 0), new XAttribute("top", 0), new XAttribute("bottom", 0)),
                new XElement(hp + "imgDim", new XAttribute("dimwidth", orgW), new XAttribute("dimheight", orgH)),
                new XElement(hc + "img", new XAttribute("binaryItemIDRef", itemId), new XAttribute("bright", "0"), new XAttribute("contrast", "0"), new XAttribute("effect", "REAL_PIC"), new XAttribute("alpha", "0")),
                new XElement(hp + "effects"),
                new XElement(hp + "sz", new XAttribute("width", widthHu), new XAttribute("widthRelTo", "ABSOLUTE"), new XAttribute("height", heightHu), new XAttribute("heightRelTo", "ABSOLUTE"), new XAttribute("protect", "0")),
                new XElement(hp + "pos",
                    new XAttribute("treatAsChar", "0"),
                    new XAttribute("affectLSpacing", "0"),
                    new XAttribute("flowWithText", "1"),
                    new XAttribute("allowOverlap", "1"),
                    new XAttribute("holdAnchorAndSO", "0"),
                    new XAttribute("vertRelTo", "PARA"),
                    new XAttribute("horzRelTo", "PARA"),
                    new XAttribute("vertAlign", "TOP"),
                    new XAttribute("horzAlign", "LEFT"),
                    new XAttribute("vertOffset", U32(vertOffset)),
                    new XAttribute("horzOffset", U32(horzOffset))),
                new XElement(hp + "outMargin", new XAttribute("left", 0), new XAttribute("right", 0), new XAttribute("top", 0), new XAttribute("bottom", 0)),
                new XElement(hp + "shapeComment", "signature: " + HwpSecurity.StripInvalidXmlChars(fileName ?? "")));
        }
    }
}

