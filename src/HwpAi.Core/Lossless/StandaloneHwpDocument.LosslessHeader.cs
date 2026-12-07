using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace HwpAiAssistant
{
    public partial class StandaloneHwpDocument
    {
        private Dictionary<string, int> EnsureFontInHeader(string fontName)
        {
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            string fn = string.IsNullOrWhiteSpace(fontName) ? "함초롬바탕" : fontName.Trim();
            if (_hwpxHeaderDoc == null || _hwpxHeaderDoc.Root == null)
            {
                foreach (string l in new[] { "HANGUL", "LATIN", "HANJA", "JAPANESE", "OTHER", "SYMBOL", "USER" })
                    map[l] = 0;
                return map;
            }

            var fontfacesEl = _hwpxHeaderDoc.Root.Element(HhNs + "refList")?.Element(HhNs + "fontfaces");
            if (fontfacesEl == null)
            {
                foreach (string l in new[] { "HANGUL", "LATIN", "HANJA", "JAPANESE", "OTHER", "SYMBOL", "USER" })
                    map[l] = 0;
                return map;
            }

            foreach (var ffEl in fontfacesEl.Elements(HhNs + "fontface"))
            {
                string lang = ReadStrAttr(ffEl, "lang", "HANGUL").ToUpperInvariant();
                var existing = ffEl.Elements(HhNs + "font")
                    .FirstOrDefault(f => string.Equals(ReadStrAttr(f, "face", ""), fn, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    map[lang] = ReadIntAttr(existing, "id", 0);
                }
                else
                {
                    int newId = ffEl.Elements(HhNs + "font").Select(f => ReadIntAttr(f, "id", -1)).DefaultIfEmpty(-1).Max() + 1;
                    ffEl.Add(new XElement(HhNs + "font",
                        new XAttribute("id", newId),
                        new XAttribute("face", fn),
                        new XAttribute("type", "TTF"),
                        new XAttribute("isEmbedded", 0)));
                    ffEl.SetAttributeValue("fontCnt", ffEl.Elements(HhNs + "font").Count());
                    map[lang] = newId;
                }
            }
            fontfacesEl.SetAttributeValue("itemCnt", fontfacesEl.Elements(HhNs + "fontface").Count());
            return map;
        }

        private int EnsureBorderFillInHeader(string bgColor, string[] types, double[] widths, string[] colors)
        {
            if (_hwpxHeaderDoc == null || _hwpxHeaderDoc.Root == null) return 3;
            var bfListEl = _hwpxHeaderDoc.Root.Element(HhNs + "refList")?.Element(HhNs + "borderFills");
            if (bfListEl == null) return 3;

            string bg = string.IsNullOrEmpty(bgColor) ? "none" : bgColor.Trim();
            bool hasBg = !bg.Equals("#FFFFFF", StringComparison.OrdinalIgnoreCase) && !bg.Equals("none", StringComparison.OrdinalIgnoreCase);

            var bt = new string[4];
            var bw = new string[4];
            var bwMm = new double[4];
            var bc = new string[4];
            for (int s = 0; s < 4; s++)
            {
                bt[s] = HwpBorderSpec.NormalizeType(types != null && s < types.Length ? types[s] : "SOLID") ?? "SOLID";
                bwMm[s] = (widths != null && s < widths.Length && widths[s] > 0) ? widths[s] : 0.12;
                bw[s] = HwpBorderSpec.WidthAttr(bwMm[s]);
                bc[s] = (colors != null && s < colors.Length && !string.IsNullOrEmpty(colors[s])) ? colors[s].Trim().ToUpperInvariant() : "#000000";
            }

            string[] sideNames = { "leftBorder", "rightBorder", "topBorder", "bottomBorder" };
            foreach (var bfEl in bfListEl.Elements(HhNs + "borderFill"))
            {
                bool match = true;
                for (int s = 0; s < 4; s++)
                {
                    var sideEl = bfEl.Element(HhNs + sideNames[s]);
                    if (sideEl == null) { match = false; break; }
                    string st = ReadStrAttr(sideEl, "type", "NONE").ToUpperInvariant();
                    if (st != bt[s]) { match = false; break; }
                    if (bt[s] != "NONE")
                    {
                        double sw = HwpBorderSpec.ParseWidthAttr(ReadStrAttr(sideEl, "width", "0.12 mm"), 0.12);
                        string sc = ReadStrAttr(sideEl, "color", "#000000").ToUpperInvariant();
                        if (Math.Abs(sw - bwMm[s]) > 0.005 || sc != bc[s]) { match = false; break; }
                    }
                }
                if (!match) continue;

                var winBrush = bfEl.Element(HcNs + "fillBrush")?.Element(HcNs + "winBrush");
                string existingBg = winBrush != null ? ReadStrAttr(winBrush, "faceColor", "none") : "none";
                bool existingHasBg = !string.IsNullOrEmpty(existingBg) &&
                                     !existingBg.Equals("none", StringComparison.OrdinalIgnoreCase) &&
                                     !existingBg.Equals("#FFFFFF", StringComparison.OrdinalIgnoreCase);
                if (hasBg != existingHasBg) continue;
                if (hasBg && !existingBg.Equals(bg, StringComparison.OrdinalIgnoreCase)) continue;

                return ReadIntAttr(bfEl, "id", 3);
            }

            int newId = bfListEl.Elements(HhNs + "borderFill").Select(e => ReadIntAttr(e, "id", 0)).DefaultIfEmpty(0).Max() + 1;
            var newBf = new XElement(HhNs + "borderFill",
                new XAttribute("id", newId),
                new XAttribute("threeD", 0),
                new XAttribute("shadow", 0),
                new XAttribute("centerLine", "NONE"),
                new XAttribute("breakCellSeparateLine", 0),
                new XElement(HhNs + "slash", new XAttribute("type", "NONE"), new XAttribute("Crooked", 0), new XAttribute("isCounter", 0)),
                new XElement(HhNs + "backSlash", new XAttribute("type", "NONE"), new XAttribute("Crooked", 0), new XAttribute("isCounter", 0)),
                new XElement(HhNs + "leftBorder", new XAttribute("type", bt[0]), new XAttribute("width", bw[0]), new XAttribute("color", bc[0])),
                new XElement(HhNs + "rightBorder", new XAttribute("type", bt[1]), new XAttribute("width", bw[1]), new XAttribute("color", bc[1])),
                new XElement(HhNs + "topBorder", new XAttribute("type", bt[2]), new XAttribute("width", bw[2]), new XAttribute("color", bc[2])),
                new XElement(HhNs + "bottomBorder", new XAttribute("type", bt[3]), new XAttribute("width", bw[3]), new XAttribute("color", bc[3])),
                new XElement(HhNs + "diagonal", new XAttribute("type", "SOLID"), new XAttribute("width", "0.1 mm"), new XAttribute("color", "#000000")));
            if (hasBg)
            {
                newBf.Add(new XElement(HcNs + "fillBrush",
                    new XElement(HcNs + "winBrush",
                        new XAttribute("faceColor", bg),
                        new XAttribute("hatchColor", "#999999"),
                        new XAttribute("alpha", 0))));
            }
            bfListEl.Add(newBf);
            bfListEl.SetAttributeValue("itemCnt", bfListEl.Elements(HhNs + "borderFill").Count());

            var parsedBf = new HwpxParsedBorderFill
            {
                BackgroundColor = hasBg ? bg : "none",
                LeftType = bt[0],
                RightType = bt[1],
                TopType = bt[2],
                BottomType = bt[3],
                Color = bc[0],
                Widths = new[] { bwMm[0], bwMm[1], bwMm[2], bwMm[3] },
                Colors = new[] { bc[0], bc[1], bc[2], bc[3] }
            };
            _loadedBorderFills[newId] = parsedBf;
            if (hasBg) _loadedBorderFillBgs[newId] = bg;

            return newId;
        }

        private XElement BuildStandardCharPrElement(int id, string fontName, double sizePt, bool bold, bool italic, bool underline, bool strikeout, string textColor, string shadeColor, int ratio, int spacing)
        {
            var langIds = EnsureFontInHeader(fontName);
            int heightHu = Math.Max(500, HwpUnits.PtToHwpUnit(sizePt <= 0 ? 10.0 : sizePt));
            string tc = string.IsNullOrEmpty(textColor) ? "#000000" : textColor;
            string sc = string.IsNullOrEmpty(shadeColor) ? "none" : shadeColor;
            int rat = ratio <= 0 ? 100 : ratio;

            Func<string, int> fid = l =>
            {
                int v;
                return langIds.TryGetValue(l, out v) ? v : (langIds.TryGetValue("HANGUL", out v) ? v : 0);
            };

            var cpEl = new XElement(HhNs + "charPr",
                new XAttribute("id", id),
                new XAttribute("height", heightHu),
                new XAttribute("textColor", tc),
                new XAttribute("shadeColor", sc),
                new XAttribute("useFontSpace", 0),
                new XAttribute("useKerning", 0),
                new XAttribute("symMark", "NONE"),
                new XAttribute("borderFillIDRef", 2),
                new XElement(HhNs + "fontRef",
                    new XAttribute("hangul", fid("HANGUL")),
                    new XAttribute("latin", fid("LATIN")),
                    new XAttribute("hanja", fid("HANJA")),
                    new XAttribute("japanese", fid("JAPANESE")),
                    new XAttribute("other", fid("OTHER")),
                    new XAttribute("symbol", fid("SYMBOL")),
                    new XAttribute("user", fid("USER"))),
                new XElement(HhNs + "ratio",
                    new XAttribute("hangul", rat), new XAttribute("latin", rat), new XAttribute("hanja", rat),
                    new XAttribute("japanese", rat), new XAttribute("other", rat), new XAttribute("symbol", rat), new XAttribute("user", rat)),
                new XElement(HhNs + "spacing",
                    new XAttribute("hangul", spacing), new XAttribute("latin", spacing), new XAttribute("hanja", spacing),
                    new XAttribute("japanese", spacing), new XAttribute("other", spacing), new XAttribute("symbol", spacing), new XAttribute("user", spacing)),
                new XElement(HhNs + "relSz",
                    new XAttribute("hangul", 100), new XAttribute("latin", 100), new XAttribute("hanja", 100),
                    new XAttribute("japanese", 100), new XAttribute("other", 100), new XAttribute("symbol", 100), new XAttribute("user", 100)),
                new XElement(HhNs + "offset",
                    new XAttribute("hangul", 0), new XAttribute("latin", 0), new XAttribute("hanja", 0),
                    new XAttribute("japanese", 0), new XAttribute("other", 0), new XAttribute("symbol", 0), new XAttribute("user", 0)));

            if (bold) cpEl.Add(new XElement(HhNs + "bold"));
            if (italic) cpEl.Add(new XElement(HhNs + "italic"));
            cpEl.Add(new XElement(HhNs + "underline", new XAttribute("type", underline ? "BOTTOM" : "NONE"), new XAttribute("shape", "SOLID"), new XAttribute("color", tc)));
            cpEl.Add(new XElement(HhNs + "strikeout", new XAttribute("shape", strikeout ? "CONTINUOUS" : "NONE"), new XAttribute("color", tc)));
            cpEl.Add(new XElement(HhNs + "outline", new XAttribute("type", "NONE")));
            cpEl.Add(new XElement(HhNs + "shadow", new XAttribute("type", "NONE"), new XAttribute("color", "#C0C0C0"), new XAttribute("offsetX", 10), new XAttribute("offsetY", 10)));
            return cpEl;
        }

        private static void InsertCharPrFlagElement(XElement charPrEl, XElement flagEl)
        {
            var anchor = charPrEl.Element(HhNs + "bold") ?? charPrEl.Element(HhNs + "offset") ?? charPrEl.Element(HhNs + "relSz");
            if (flagEl.Name.LocalName == "bold")
                anchor = charPrEl.Element(HhNs + "offset") ?? charPrEl.Element(HhNs + "relSz");
            if (anchor != null)
                anchor.AddAfterSelf(flagEl);
            else
                charPrEl.AddFirst(flagEl);
        }

        private int FindOrAppendCharPr(XElement candidate)
        {
            if (_hwpxHeaderDoc == null || _hwpxHeaderDoc.Root == null) return 0;
            var charPropsEl = _hwpxHeaderDoc.Root.Element(HhNs + "refList")?.Element(HhNs + "charProperties");
            if (charPropsEl == null) return 0;

            var normCandidate = new XElement(candidate);
            normCandidate.SetAttributeValue("id", "0");
            string candSig = normCandidate.ToString(SaveOptions.DisableFormatting);

            foreach (var cpEl in charPropsEl.Elements(HhNs + "charPr"))
            {
                int existingId = ReadIntAttr(cpEl, "id", 0);
                var copy = new XElement(cpEl);
                copy.SetAttributeValue("id", "0");
                if (copy.ToString(SaveOptions.DisableFormatting) == candSig)
                    return existingId;
            }

            int newId = charPropsEl.Elements(HhNs + "charPr").Select(e => ReadIntAttr(e, "id", -1)).DefaultIfEmpty(-1).Max() + 1;
            candidate.SetAttributeValue("id", newId);
            charPropsEl.Add(candidate);
            charPropsEl.SetAttributeValue("itemCnt", charPropsEl.Elements(HhNs + "charPr").Count());
            return newId;
        }

        private int GetOrCreateCharPrInHeader(string fontName, double sizePt, bool bold, bool italic, bool underline, bool strikeout, string textColor, string shadeColor, int ratio, int spacing)
        {
            var cand = BuildStandardCharPrElement(0, fontName, sizePt, bold, italic, underline, strikeout, textColor, shadeColor, ratio, spacing);
            return FindOrAppendCharPr(cand);
        }

        private int ModifyCharPrInHeader(int baseCharPrId, string fontName, double sizePt, string textColor, bool? bold, bool? italic, bool? underline)
        {
            if (_hwpxHeaderDoc == null || _hwpxHeaderDoc.Root == null) return baseCharPrId;
            var charPropsEl = _hwpxHeaderDoc.Root.Element(HhNs + "refList")?.Element(HhNs + "charProperties");
            if (charPropsEl == null) return baseCharPrId;

            var baseEl = charPropsEl.Elements(HhNs + "charPr").FirstOrDefault(e => ReadIntAttr(e, "id", -1) == baseCharPrId);
            XElement candidate = baseEl != null
                ? new XElement(baseEl)
                : BuildStandardCharPrElement(0, fontName ?? "함초롬바탕", sizePt > 0 ? sizePt : 10.0, bold ?? false, italic ?? false, underline ?? false, false, textColor ?? "#000000", "none", 100, 0);

            if (!string.IsNullOrEmpty(fontName))
            {
                var langIds = EnsureFontInHeader(fontName);
                var fontRefEl = candidate.Element(HhNs + "fontRef");
                if (fontRefEl != null)
                {
                    foreach (var kv in langIds)
                        fontRefEl.SetAttributeValue(kv.Key.ToLowerInvariant(), kv.Value);
                }
            }
            if (sizePt > 0)
            {
                int heightHu = Math.Max(500, HwpUnits.PtToHwpUnit(sizePt));
                candidate.SetAttributeValue("height", heightHu);
            }
            if (!string.IsNullOrEmpty(textColor))
            {
                candidate.SetAttributeValue("textColor", textColor);
                var ulEl = candidate.Element(HhNs + "underline");
                if (ulEl != null) ulEl.SetAttributeValue("color", textColor);
            }
            if (bold.HasValue)
            {
                var bEl = candidate.Element(HhNs + "bold");
                if (bold.Value && bEl == null) InsertCharPrFlagElement(candidate, new XElement(HhNs + "bold"));
                else if (!bold.Value && bEl != null) bEl.Remove();
            }
            if (italic.HasValue)
            {
                var iEl = candidate.Element(HhNs + "italic");
                if (italic.Value && iEl == null) InsertCharPrFlagElement(candidate, new XElement(HhNs + "italic"));
                else if (!italic.Value && iEl != null) iEl.Remove();
            }
            if (underline.HasValue)
            {
                var ulEl = candidate.Element(HhNs + "underline");
                if (ulEl != null) ulEl.SetAttributeValue("type", underline.Value ? "BOTTOM" : "NONE");
            }

            return FindOrAppendCharPr(candidate);
        }

        private XElement BuildStandardParaPrElement(int id, string align, double lineSp, double leftPt, double rightPt, double prevPt, double nextPt, bool pageBreakBefore, int paraBorderFillId, int borderOffsetBottomHu)
        {
            string hAlign = (align ?? "JUSTIFY").ToUpperInvariant();
            if (hAlign != "LEFT" && hAlign != "CENTER" && hAlign != "RIGHT" && hAlign != "DISTRIBUTE" && hAlign != "DIVIDE")
                hAlign = "JUSTIFY";
            int ls = (int)Math.Round(lineSp <= 0 ? 160.0 : lineSp);
            int leftHu = HwpUnits.PtToHwpUnit(leftPt);
            int rightHu = HwpUnits.PtToHwpUnit(rightPt);
            int prevHu = HwpUnits.PtToHwpUnit(prevPt);
            int nextHu = HwpUnits.PtToHwpUnit(nextPt);

            return new XElement(HhNs + "paraPr",
                new XAttribute("id", id),
                new XAttribute("tabPrIDRef", 0),
                new XAttribute("condense", 0),
                new XAttribute("fontLineHeight", 0),
                new XAttribute("snapToGrid", 1),
                new XAttribute("suppressLineNumbers", 0),
                new XAttribute("checked", 0),
                new XAttribute("textDir", "LTR"),
                new XElement(HhNs + "align", new XAttribute("horizontal", hAlign), new XAttribute("vertical", "BASELINE")),
                new XElement(HhNs + "heading", new XAttribute("type", "NONE"), new XAttribute("idRef", 0), new XAttribute("level", 0)),
                new XElement(HhNs + "breakSetting",
                    new XAttribute("breakLatinWord", "KEEP_WORD"),
                    new XAttribute("breakNonLatinWord", "KEEP_WORD"),
                    new XAttribute("widowOrphan", 0),
                    new XAttribute("keepWithNext", 0),
                    new XAttribute("keepLines", 0),
                    new XAttribute("pageBreakBefore", pageBreakBefore ? 1 : 0),
                    new XAttribute("lineWrap", "BREAK")),
                new XElement(HhNs + "autoSpacing", new XAttribute("eAsianEng", 0), new XAttribute("eAsianNum", 0)),
                new XElement(HhNs + "margin",
                    new XElement(HcNs + "intent", new XAttribute("value", 0), new XAttribute("unit", "HWPUNIT")),
                    new XElement(HcNs + "left", new XAttribute("value", leftHu), new XAttribute("unit", "HWPUNIT")),
                    new XElement(HcNs + "right", new XAttribute("value", rightHu), new XAttribute("unit", "HWPUNIT")),
                    new XElement(HcNs + "prev", new XAttribute("value", prevHu), new XAttribute("unit", "HWPUNIT")),
                    new XElement(HcNs + "next", new XAttribute("value", nextHu), new XAttribute("unit", "HWPUNIT"))),
                new XElement(HhNs + "lineSpacing", new XAttribute("type", "PERCENT"), new XAttribute("value", ls), new XAttribute("unit", "HWPUNIT")),
                new XElement(HhNs + "border",
                    new XAttribute("borderFillIDRef", paraBorderFillId > 0 ? paraBorderFillId : 2),
                    new XAttribute("offsetLeft", 0),
                    new XAttribute("offsetRight", 0),
                    new XAttribute("offsetTop", 0),
                    new XAttribute("offsetBottom", borderOffsetBottomHu >= 0 ? borderOffsetBottomHu : 0),
                    new XAttribute("connect", 0),
                    new XAttribute("ignoreMargin", 0)));
        }

        private int FindOrAppendParaPr(XElement candidate)
        {
            if (_hwpxHeaderDoc == null || _hwpxHeaderDoc.Root == null) return 0;
            var paraPropsEl = _hwpxHeaderDoc.Root.Element(HhNs + "refList")?.Element(HhNs + "paraProperties");
            if (paraPropsEl == null) return 0;

            var normCandidate = new XElement(candidate);
            normCandidate.SetAttributeValue("id", "0");
            string candSig = normCandidate.ToString(SaveOptions.DisableFormatting);

            foreach (var ppEl in paraPropsEl.Elements(HhNs + "paraPr"))
            {
                int existingId = ReadIntAttr(ppEl, "id", 0);
                var copy = new XElement(ppEl);
                copy.SetAttributeValue("id", "0");
                if (copy.ToString(SaveOptions.DisableFormatting) == candSig)
                    return existingId;
            }

            int newId = paraPropsEl.Elements(HhNs + "paraPr").Select(e => ReadIntAttr(e, "id", -1)).DefaultIfEmpty(-1).Max() + 1;
            candidate.SetAttributeValue("id", newId);
            paraPropsEl.Add(candidate);
            paraPropsEl.SetAttributeValue("itemCnt", paraPropsEl.Elements(HhNs + "paraPr").Count());
            return newId;
        }

        private int GetOrCreateParaPrInHeader(string align, double lineSp, double leftPt, double rightPt, double prevPt, double nextPt, bool pageBreakBefore, int paraBorderFillId, int borderOffsetBottomHu)
        {
            var cand = BuildStandardParaPrElement(0, align, lineSp, leftPt, rightPt, prevPt, nextPt, pageBreakBefore, paraBorderFillId, borderOffsetBottomHu);
            return FindOrAppendParaPr(cand);
        }

        private static void UpdateParaMarginDimension(XElement paraPrCandidate, XName dimName, int huValue)
        {
            foreach (var el in paraPrCandidate.Descendants(dimName))
            {
                bool inCase = el.Ancestors(HpNs + "case").Any();
                el.SetAttributeValue("value", inCase ? (huValue / 2) : huValue);
                el.SetAttributeValue("unit", "HWPUNIT");
            }
        }

        private int ModifyParaPrInHeader(int baseParaPrId, string align, double lineSp, double spaceBeforePt, double spaceAfterPt, double leftIndentPt, double rightIndentPt, bool? pageBreakBefore, int borderFillId, int borderOffsetBottomHu)
        {
            if (_hwpxHeaderDoc == null || _hwpxHeaderDoc.Root == null) return baseParaPrId;
            var paraPropsEl = _hwpxHeaderDoc.Root.Element(HhNs + "refList")?.Element(HhNs + "paraProperties");
            if (paraPropsEl == null) return baseParaPrId;

            var baseEl = paraPropsEl.Elements(HhNs + "paraPr").FirstOrDefault(e => ReadIntAttr(e, "id", -1) == baseParaPrId);
            XElement candidate = baseEl != null
                ? new XElement(baseEl)
                : BuildStandardParaPrElement(0, align ?? "JUSTIFY", lineSp > 0 ? lineSp : 160.0, leftIndentPt >= 0 ? leftIndentPt : 0, rightIndentPt >= 0 ? rightIndentPt : 0, spaceBeforePt >= 0 ? spaceBeforePt : 0, spaceAfterPt >= 0 ? spaceAfterPt : 0, pageBreakBefore ?? false, borderFillId > 0 ? borderFillId : 2, borderOffsetBottomHu >= 0 ? borderOffsetBottomHu : 0);

            if (!string.IsNullOrEmpty(align))
            {
                string hAlign = align.ToUpperInvariant();
                if (hAlign != "LEFT" && hAlign != "CENTER" && hAlign != "RIGHT" && hAlign != "DISTRIBUTE" && hAlign != "DIVIDE")
                    hAlign = "JUSTIFY";
                var alEl = candidate.Element(HhNs + "align");
                if (alEl != null) alEl.SetAttributeValue("horizontal", hAlign);
            }
            if (lineSp > 0)
            {
                int ls = (int)Math.Round(lineSp);
                foreach (var lsEl in candidate.Descendants(HhNs + "lineSpacing"))
                {
                    lsEl.SetAttributeValue("type", "PERCENT");
                    lsEl.SetAttributeValue("value", ls);
                }
            }
            if (spaceBeforePt >= 0)
                UpdateParaMarginDimension(candidate, HcNs + "prev", HwpUnits.PtToHwpUnit(spaceBeforePt));
            if (spaceAfterPt >= 0)
                UpdateParaMarginDimension(candidate, HcNs + "next", HwpUnits.PtToHwpUnit(spaceAfterPt));
            if (leftIndentPt >= 0)
                UpdateParaMarginDimension(candidate, HcNs + "left", HwpUnits.PtToHwpUnit(leftIndentPt));
            if (rightIndentPt >= 0)
                UpdateParaMarginDimension(candidate, HcNs + "right", HwpUnits.PtToHwpUnit(rightIndentPt));
            if (pageBreakBefore.HasValue)
            {
                var bsEl = candidate.Element(HhNs + "breakSetting");
                if (bsEl != null) bsEl.SetAttributeValue("pageBreakBefore", pageBreakBefore.Value ? 1 : 0);
            }
            if (borderFillId > 0)
            {
                var brdEl = candidate.Element(HhNs + "border");
                if (brdEl != null)
                {
                    brdEl.SetAttributeValue("borderFillIDRef", borderFillId);
                    if (borderOffsetBottomHu >= 0) brdEl.SetAttributeValue("offsetBottom", borderOffsetBottomHu);
                }
            }

            return FindOrAppendParaPr(candidate);
        }

        private XElement FindStyleElementInHeader(string query)
        {
            if (string.IsNullOrEmpty(query) || _hwpxHeaderDoc == null || _hwpxHeaderDoc.Root == null)
                return null;
            var stylesEl = _hwpxHeaderDoc.Root.Element(HhNs + "refList")?.Element(HhNs + "styles");
            if (stylesEl == null) return null;
            return stylesEl.Elements(HhNs + "style").FirstOrDefault(s =>
                string.Equals(ReadStrAttr(s, "name", ""), query, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ReadStrAttr(s, "engName", ""), query, StringComparison.OrdinalIgnoreCase));
        }
    }
}
