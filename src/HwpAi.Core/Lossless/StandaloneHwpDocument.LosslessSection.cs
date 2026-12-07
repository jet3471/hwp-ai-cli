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
        public void XmlApplyPageSetup()
        {
            if (!HasLosslessHwpxDom) return;
            var secPr = _hwpxSectionDocs.Values.First().Root?.Descendants(HpNs + "secPr").FirstOrDefault();
            if (secPr == null) return;

            var pagePr = secPr.Element(HpNs + "pagePr");
            if (pagePr != null)
            {
                int widthHwp = HwpUnits.MmToHwpUnit(PageSetup.EffectiveWidthMm);
                int heightHwp = HwpUnits.MmToHwpUnit(PageSetup.EffectiveHeightMm);
                string landscapeAttr = PageSetup.IsLandscape ? "NARROWLY" : "WIDELY";
                string gutterTypeAttr = PageSetup.GutterType == 1 ? "LEFT_RIGHT" : (PageSetup.GutterType == 2 ? "TOP_BOTTOM" : "LEFT_ONLY");
                pagePr.SetAttributeValue("landscape", landscapeAttr);
                pagePr.SetAttributeValue("width", widthHwp);
                pagePr.SetAttributeValue("height", heightHwp);
                pagePr.SetAttributeValue("gutterType", gutterTypeAttr);

                var margin = pagePr.Element(HpNs + "margin");
                if (margin != null)
                {
                    margin.SetAttributeValue("header", HwpUnits.MmToHwpUnit(PageSetup.MarginHeaderMm));
                    margin.SetAttributeValue("footer", HwpUnits.MmToHwpUnit(PageSetup.MarginFooterMm));
                    margin.SetAttributeValue("gutter", HwpUnits.MmToHwpUnit(PageSetup.MarginGutterMm));
                    margin.SetAttributeValue("left", HwpUnits.MmToHwpUnit(PageSetup.MarginLeftMm));
                    margin.SetAttributeValue("right", HwpUnits.MmToHwpUnit(PageSetup.MarginRightMm));
                    margin.SetAttributeValue("top", HwpUnits.MmToHwpUnit(PageSetup.MarginTopMm));
                    margin.SetAttributeValue("bottom", HwpUnits.MmToHwpUnit(PageSetup.MarginBottomMm));
                }
            }
        }

        public void XmlApplyColumns()
        {
            if (!HasLosslessHwpxDom) return;
            var secRoot = _hwpxSectionDocs.Values.First().Root;
            if (secRoot == null) return;

            int colGapHwp = HwpUnits.MmToHwpUnit(PageSetup.ColumnGapMm);
            int colCount = Math.Max(1, PageSetup.ColumnCount);

            var secPr = secRoot.Descendants(HpNs + "secPr").FirstOrDefault();
            if (secPr != null)
                secPr.SetAttributeValue("spaceColumns", colGapHwp);

            var colPr = secRoot.Elements(HpNs + "p").Elements(HpNs + "run").Descendants(HpNs + "colPr")
                .FirstOrDefault(c => !c.Ancestors(HpNs + "tbl").Any());
            if (colPr != null)
            {
                colPr.SetAttributeValue("type", PageSetup.ColumnType ?? "NEWSPAPER");
                colPr.SetAttributeValue("layout", "LEFT");
                colPr.SetAttributeValue("colCount", colCount);
                colPr.SetAttributeValue("sameSz", 1);
                colPr.SetAttributeValue("sameGap", colCount > 1 ? colGapHwp : 0);
            }
        }

        public void XmlApplyPageBorder()
        {
            if (!HasLosslessHwpxDom) return;
            var secPr = _hwpxSectionDocs.Values.First().Root?.Descendants(HpNs + "secPr").FirstOrDefault();
            if (secPr == null) return;

            int bfRef = 1;
            string pbType = HwpBorderSpec.NormalizeType(PageSetup.PageBorderType) ?? "NONE";
            string pageBg = string.IsNullOrEmpty(PageSetup.PageBackgroundColor) ? "#FFFFFF" : PageSetup.PageBackgroundColor;
            if (pbType != "NONE" || !pageBg.Equals("#FFFFFF", StringComparison.OrdinalIgnoreCase))
            {
                double pbWidth = PageSetup.PageBorderType == "BOLD" ? Math.Max(0.4, PageSetup.PageBorderWidthMm) : PageSetup.PageBorderWidthMm;
                string pbColor = string.IsNullOrEmpty(PageSetup.PageBorderColor) ? "#000000" : PageSetup.PageBorderColor;
                bfRef = EnsureBorderFillInHeader(pageBg, new[] { pbType, pbType, pbType, pbType },
                    new[] { pbWidth, pbWidth, pbWidth, pbWidth }, new[] { pbColor, pbColor, pbColor, pbColor });
            }
            int pbOff = HwpUnits.MmToHwpUnit(PageSetup.PageBorderOffsetMm);
            string textBorder = PageSetup.PageBorderTextBorder == "CONTENT" ? "CONTENT" : "PAPER";

            foreach (var pbf in secPr.Elements(HpNs + "pageBorderFill"))
            {
                pbf.SetAttributeValue("borderFillIDRef", bfRef);
                pbf.SetAttributeValue("textBorder", textBorder);
                pbf.SetAttributeValue("headerInside", PageSetup.PageBorderHeaderInside ? 1 : 0);
                pbf.SetAttributeValue("footerInside", PageSetup.PageBorderFooterInside ? 1 : 0);
                pbf.SetAttributeValue("fillArea", "PAPER");
                var offEl = pbf.Element(HpNs + "offset");
                if (offEl != null)
                {
                    offEl.SetAttributeValue("left", pbOff);
                    offEl.SetAttributeValue("right", pbOff);
                    offEl.SetAttributeValue("top", pbOff);
                    offEl.SetAttributeValue("bottom", pbOff);
                }
            }
        }

        public void XmlApplyHeaderFooter()
        {
            if (!HasLosslessHwpxDom) return;
            var secRoot = _hwpxSectionDocs.Values.First().Root;
            if (secRoot == null) return;

            var secPr = secRoot.Descendants(HpNs + "secPr").FirstOrDefault();
            if (secPr != null)
            {
                var vis = secPr.Element(HpNs + "visibility");
                if (vis != null)
                {
                    int hide = PageSetup.HideFirstPageHeaderFooter ? 1 : 0;
                    vis.SetAttributeValue("hideFirstHeader", hide);
                    vis.SetAttributeValue("hideFirstFooter", hide);
                    vis.SetAttributeValue("hideFirstPageNum", hide);
                }
            }

            foreach (var ctrl in secRoot.Elements(HpNs + "p").Elements(HpNs + "run").Elements(HpNs + "ctrl").ToList())
            {
                if (ctrl.Element(HpNs + "header") != null || ctrl.Element(HpNs + "footer") != null || ctrl.Element(HpNs + "pageNum") != null)
                    ctrl.Remove();
            }

            int hdrBfId = 2;
            int hdrOffsetBottom = 0;
            string hlType, hlColor, hlErr;
            double hlWidth;
            if (!string.IsNullOrEmpty(PageSetup.HeaderLine) && HwpBorderSpec.TryParse(PageSetup.HeaderLine, out hlType, out hlWidth, out hlColor, out hlErr) && hlType != "NONE")
            {
                hdrBfId = EnsureBorderFillInHeader("none", new[] { "NONE", "NONE", "NONE", hlType }, new[] { 0.1, 0.1, 0.1, hlWidth }, new[] { "#000000", "#000000", "#000000", hlColor });
                hdrOffsetBottom = 283;
            }

            int hdrParaPrId = GetOrCreateParaPrInHeader(PageSetup.HeaderAlign ?? "RIGHT", 150.0, 0, 0, 0, 0, false, hdrBfId, hdrOffsetBottom);
            int ftrParaPrId = GetOrCreateParaPrInHeader(PageSetup.FooterAlign ?? "CENTER", 150.0, 0, 0, 0, 0, false, 2, 0);
            int pageNumParaPrId = GetOrCreateParaPrInHeader(PageNumberAlign(PageSetup.PageNumberPos), 150.0, 0, 0, 0, 0, false, 2, 0);

            var hdrStyleEl = FindStyleElementInHeader("Header") ?? FindStyleElementInHeader("머리말");
            int hdrStyleId = hdrStyleEl != null ? ReadIntAttr(hdrStyleEl, "id", 0) : 0;
            int hdrCharPrId = hdrStyleEl != null
                ? ReadIntAttr(hdrStyleEl, "charPrIDRef", 2)
                : GetOrCreateCharPrInHeader("함초롬돋움", 9.0, false, false, false, false, "#333333", "none", 100, 0);

            bool numInHeader = !string.IsNullOrEmpty(PageSetup.HeaderText) && IsTopPageNumber(PageSetup.PageNumberPos);
            bool numInFooter = !string.IsNullOrEmpty(PageSetup.FooterText) && IsBottomPageNumber(PageSetup.PageNumberPos);

            var newCtrls = new List<XElement>();
            if (!string.IsNullOrEmpty(PageSetup.HeaderText))
            {
                var subList = new XElement(HpNs + "subList",
                    new XAttribute("id", ""),
                    new XAttribute("textDirection", "HORIZONTAL"),
                    new XAttribute("lineWrap", "BREAK"),
                    new XAttribute("vertAlign", "TOP"));
                if (numInHeader)
                    subList.Add(BuildPageNumberParagraphXElement(pageNumParaPrId, hdrStyleId, hdrCharPrId));
                subList.Add(new XElement(HpNs + "p",
                    new XAttribute("id", 0),
                    new XAttribute("paraPrIDRef", hdrParaPrId),
                    new XAttribute("styleIDRef", hdrStyleId),
                    new XAttribute("pageBreak", 0),
                    new XAttribute("columnBreak", 0),
                    new XAttribute("merged", 0),
                    new XElement(HpNs + "run",
                        new XAttribute("charPrIDRef", hdrCharPrId),
                        CreateTextElementWithLineBreaks(PageSetup.HeaderText))));
                newCtrls.Add(new XElement(HpNs + "ctrl",
                    new XElement(HpNs + "header",
                        new XAttribute("id", 1),
                        new XAttribute("applyPageType", "BOTH"),
                        subList)));
            }
            if (!string.IsNullOrEmpty(PageSetup.FooterText))
            {
                var subList = new XElement(HpNs + "subList",
                    new XAttribute("id", ""),
                    new XAttribute("textDirection", "HORIZONTAL"),
                    new XAttribute("lineWrap", "BREAK"),
                    new XAttribute("vertAlign", "BOTTOM"),
                    new XElement(HpNs + "p",
                        new XAttribute("id", 0),
                        new XAttribute("paraPrIDRef", ftrParaPrId),
                        new XAttribute("styleIDRef", hdrStyleId),
                        new XAttribute("pageBreak", 0),
                        new XAttribute("columnBreak", 0),
                        new XAttribute("merged", 0),
                        new XElement(HpNs + "run",
                            new XAttribute("charPrIDRef", hdrCharPrId),
                            CreateTextElementWithLineBreaks(PageSetup.FooterText))));
                if (numInFooter)
                    subList.Add(BuildPageNumberParagraphXElement(pageNumParaPrId, hdrStyleId, hdrCharPrId));
                newCtrls.Add(new XElement(HpNs + "ctrl",
                    new XElement(HpNs + "footer",
                        new XAttribute("id", 2),
                        new XAttribute("applyPageType", "BOTH"),
                        subList)));
            }
            if (PageSetup.PageNumberPos != HwpPageNumberPosition.None && !numInHeader && !numInFooter)
            {
                string posName = "BOTTOM_CENTER";
                switch (PageSetup.PageNumberPos)
                {
                    case HwpPageNumberPosition.TopLeft: posName = "TOP_LEFT"; break;
                    case HwpPageNumberPosition.TopCenter: posName = "TOP_CENTER"; break;
                    case HwpPageNumberPosition.TopRight: posName = "TOP_RIGHT"; break;
                    case HwpPageNumberPosition.BottomLeft: posName = "BOTTOM_LEFT"; break;
                    case HwpPageNumberPosition.BottomRight: posName = "BOTTOM_RIGHT"; break;
                    default: posName = "BOTTOM_CENTER"; break;
                }
                newCtrls.Add(new XElement(HpNs + "ctrl",
                    new XElement(HpNs + "pageNum",
                        new XAttribute("pos", posName),
                        new XAttribute("formatType", PageSetup.PageNumberFormat ?? "DIGIT"),
                        new XAttribute("sideChar", PageSetup.PageNumberSideHyphen ? "-" : ""))));
            }

            if (newCtrls.Count > 0)
            {
                var colPrCtrl = secRoot.Elements(HpNs + "p").Elements(HpNs + "run").Elements(HpNs + "ctrl")
                    .FirstOrDefault(c => c.Element(HpNs + "colPr") != null);
                XElement anchor = colPrCtrl ?? secPr;
                if (anchor != null)
                {
                    foreach (var ctrl in newCtrls)
                    {
                        anchor.AddAfterSelf(ctrl);
                        anchor = ctrl;
                    }
                }
            }
        }

        private XElement BuildPageNumberParagraphXElement(int paraPrId, int styleId, int charPrId)
        {
            var runEl = new XElement(HpNs + "run", new XAttribute("charPrIDRef", charPrId));
            if (PageSetup.PageNumberSideHyphen)
                runEl.Add(new XElement(HpNs + "t", "- "));
            runEl.Add(new XElement(HpNs + "ctrl",
                new XElement(HpNs + "autoNum",
                    new XAttribute("num", 1),
                    new XAttribute("numType", "PAGE"),
                    new XElement(HpNs + "autoNumFormat",
                        new XAttribute("type", PageSetup.PageNumberFormat ?? "DIGIT"),
                        new XAttribute("userChar", ""),
                        new XAttribute("prefixChar", ""),
                        new XAttribute("suffixChar", ""),
                        new XAttribute("supscript", 0)))));
            if (PageSetup.PageNumberSideHyphen)
                runEl.Add(new XElement(HpNs + "t", " -"));
            return new XElement(HpNs + "p",
                new XAttribute("id", 0),
                new XAttribute("paraPrIDRef", paraPrId),
                new XAttribute("styleIDRef", styleId),
                new XAttribute("pageBreak", 0),
                new XAttribute("columnBreak", 0),
                new XAttribute("merged", 0),
                runEl);
        }

        public void XmlApplyFormat(
            List<StandaloneDocBlock> targets,
            bool hasStyle, string styleName,
            bool hasFont, bool hasSize, bool hasColor,
            bool hasAlign, bool hasLineSp,
            bool bold, bool italic, bool underline,
            bool hasSpBefore, bool hasSpAfter,
            bool hasPageBreak, bool hasNoPageBreak)
        {
            if (!HasLosslessHwpxDom || targets == null) return;

            XElement styleEl = hasStyle ? FindStyleElementInHeader(styleName) : null;
            int? matchedStyleId = styleEl != null ? (int?)ReadIntAttr(styleEl, "id", 0) : null;

            foreach (var b in targets)
            {
                var pEl = b.SourceElement;
                if (pEl == null) continue;

                if (hasPageBreak) pEl.SetAttributeValue("pageBreak", 1);
                if (hasNoPageBreak) pEl.SetAttributeValue("pageBreak", 0);
                if (matchedStyleId.HasValue)
                    pEl.SetAttributeValue("styleIDRef", matchedStyleId.Value);

                if (hasStyle || hasAlign || hasLineSp || hasSpBefore || hasSpAfter || hasPageBreak || hasNoPageBreak)
                {
                    int basePid = matchedStyleId.HasValue && styleEl != null
                        ? ReadIntAttr(styleEl, "paraPrIDRef", ReadIntAttr(pEl, "paraPrIDRef", 0))
                        : ReadIntAttr(pEl, "paraPrIDRef", 0);
                    int newPid = ModifyParaPrInHeader(
                        basePid,
                        (hasStyle || hasAlign) ? b.Alignment : null,
                        (hasStyle || hasLineSp) ? b.LineSpacingPercent : -1,
                        (hasStyle || hasSpBefore) ? b.SpaceBeforePt : -1,
                        (hasStyle || hasSpAfter) ? b.SpaceAfterPt : -1,
                        hasStyle ? b.LeftIndentPt : -1,
                        hasStyle ? b.RightIndentPt : -1,
                        (hasPageBreak || hasNoPageBreak) ? (bool?)b.PageBreakBefore : null,
                        -1, -1);
                    pEl.SetAttributeValue("paraPrIDRef", newPid);
                }

                if (hasStyle || hasFont || hasSize || hasColor || bold || italic || underline)
                {
                    foreach (var runEl in pEl.Elements(HpNs + "run"))
                    {
                        int baseCid = matchedStyleId.HasValue && styleEl != null
                            ? ReadIntAttr(styleEl, "charPrIDRef", ReadIntAttr(runEl, "charPrIDRef", 0))
                            : ReadIntAttr(runEl, "charPrIDRef", 0);
                        int newCid = ModifyCharPrInHeader(
                            baseCid,
                            (hasStyle || hasFont) ? b.FontFamily : null,
                            (hasStyle || hasSize) ? b.FontSizePt : -1,
                            (hasStyle || hasColor) ? b.TextColor : null,
                            (hasStyle || bold) ? (bool?)b.Bold : null,
                            (hasStyle || italic) ? (bool?)b.Italic : null,
                            underline ? (bool?)true : null);
                        runEl.SetAttributeValue("charPrIDRef", newCid);
                    }
                }
            }
        }

        private void XmlInsertParagraphs(List<StandaloneDocBlock> addedBlocks, XElement anchorPEl, XElement reuseSingleEmptyPEl)
        {
            if (!HasLosslessHwpxDom || addedBlocks == null || addedBlocks.Count == 0)
                return;

            int paraPrId = GetOrCreateParaPrInHeader("JUSTIFY", 160.0, 0, 0, 0, 0, false, 2, 0);
            int charPrId = GetOrCreateCharPrInHeader("함초롬바탕", 10.0, false, false, false, false, "#000000", "none", 100, 0);

            int startIdx = 0;
            if (reuseSingleEmptyPEl != null)
            {
                var runEl = reuseSingleEmptyPEl.Elements(HpNs + "run").LastOrDefault();
                if (runEl == null)
                {
                    runEl = new XElement(HpNs + "run", new XAttribute("charPrIDRef", charPrId));
                    reuseSingleEmptyPEl.Add(runEl);
                }
                var tEl = runEl.Elements(HpNs + "t").FirstOrDefault();
                if (tEl != null)
                    tEl.ReplaceWith(CreateTextElementWithLineBreaks(addedBlocks[0].Text ?? ""));
                else
                    runEl.Add(CreateTextElementWithLineBreaks(addedBlocks[0].Text ?? ""));
                reuseSingleEmptyPEl.Element(HpNs + "linesegarray")?.Remove();
                addedBlocks[0].SourceElement = reuseSingleEmptyPEl;
                anchorPEl = reuseSingleEmptyPEl;
                startIdx = 1;
            }

            var secRoot = _hwpxSectionDocs.Values.Last().Root;
            for (int i = startIdx; i < addedBlocks.Count; i++)
            {
                var blk = addedBlocks[i];
                var newPEl = new XElement(HpNs + "p",
                    new XAttribute("id", NextHwpxParaId()),
                    new XAttribute("paraPrIDRef", paraPrId),
                    new XAttribute("styleIDRef", 0),
                    new XAttribute("pageBreak", 0),
                    new XAttribute("columnBreak", 0),
                    new XAttribute("merged", 0),
                    new XElement(HpNs + "run",
                        new XAttribute("charPrIDRef", charPrId),
                        CreateTextElementWithLineBreaks(blk.Text ?? "")));
                blk.SourceElement = newPEl;
                if (anchorPEl != null && anchorPEl.Parent != null)
                {
                    anchorPEl.AddAfterSelf(newPEl);
                    anchorPEl = newPEl;
                }
                else
                {
                    secRoot.Add(newPEl);
                    anchorPEl = newPEl;
                }
            }
        }

        private int XmlReplaceText(string oldText, string newText)
        {
            if (!HasLosslessHwpxDom || string.IsNullOrEmpty(oldText))
                return 0;
            string rep = newText ?? "";
            int totalReplaced = 0;

            foreach (var b in Blocks)
            {
                if (b.Kind == StandaloneBlockKind.Paragraph && b.SourceElement != null)
                {
                    totalReplaced += ReplaceTextInParagraphElement(b.SourceElement, oldText, rep);
                }
                else if (b.Kind == StandaloneBlockKind.Table)
                {
                    b.EnsureCellGrid();
                    foreach (var cell in b.CellGrid.SelectMany(r => r))
                    {
                        if (cell.IsMergedHidden || cell.SourceTcElement == null) continue;
                        var subList = cell.SourceTcElement.Element(HpNs + "subList");
                        if (subList == null) continue;
                        totalReplaced += ReplaceTextInCellSubList(subList, oldText, rep);
                    }
                }
            }
            return totalReplaced;
        }

        private static int ReplaceTextInCellSubList(XElement subList, string oldText, string rep)
        {
            if (subList == null || string.IsNullOrEmpty(oldText)) return 0;
            var cellPs = subList.Elements(HpNs + "p").ToList();
            if (cellPs.Count == 0) return 0;

            var pTexts = cellPs.Select(ExtractDirectParagraphText).ToList();
            int inParaMatches = 0;
            for (int i = 0; i < pTexts.Count; i++)
                inParaMatches += CountInString(pTexts[i], oldText);

            string joinedNonEmpty = string.Join("\n", pTexts.Where(t => t.Length > 0).ToArray());
            string joinedAll = string.Join("\n", pTexts.ToArray());
            int nonEmptyMatches = CountInString(joinedNonEmpty, oldText);
            int allMatches = CountInString(joinedAll, oldText);

            if ((nonEmptyMatches > inParaMatches || allMatches > inParaMatches) && !HasDirectClickHereFieldInSubList(subList))
            {
                bool useNonEmpty = nonEmptyMatches >= allMatches;
                string beforeCell = useNonEmpty ? joinedNonEmpty : joinedAll;
                int cellMatches = CountInString(beforeCell, oldText);
                if (cellMatches <= 0) return 0;

                string updatedCell = beforeCell.Replace(oldText, HwpSecurity.StripInvalidXmlChars(rep ?? ""));
                SetSubListPlainTextPreservingObjects(subList, updatedCell);
                if (!string.Equals(oldText, rep, StringComparison.Ordinal))
                {
                    string afterCell = string.Join("\n", subList.Elements(HpNs + "p").Select(ExtractDirectParagraphText));
                    if (string.Equals(beforeCell, afterCell, StringComparison.Ordinal))
                        return 0;
                }
                return cellMatches;
            }

            if (inParaMatches <= 0) return 0;

            int replacedCount = 0;
            foreach (var cellP in cellPs)
            {
                replacedCount += ReplaceTextInParagraphElement(cellP, oldText, rep);
            }
            return replacedCount;
        }

        private static int ReplaceTextInParagraphElement(XElement pEl, string oldText, string rep)
        {
            if (pEl == null || string.IsNullOrEmpty(oldText)) return 0;
            rep = HwpSecurity.StripInvalidXmlChars(rep ?? "");
            var tEls = pEl.Elements(HpNs + "run").Elements(HpNs + "t").ToList();
            if (tEls.Count == 0) return 0;

            var combinedSb = new StringBuilder();
            foreach (var tEl in tEls)
                combinedSb.Append(DecodeHwpxTElement(tEl));
            string beforeText = combinedSb.ToString();
            int expected = CountInString(beforeText, oldText);
            if (expected <= 0) return 0;

            int inNodeMatches = 0;
            foreach (var tEl in tEls)
            {
                foreach (var xt in tEl.Nodes().OfType<XText>())
                {
                    if (xt.Value.Contains(oldText))
                        inNodeMatches += CountInString(xt.Value, oldText);
                    else
                    {
                        string normVal = NormalizeHwpPuaChars(xt.Value);
                        if (normVal.Contains(oldText))
                            inNodeMatches += CountInString(normVal, oldText);
                    }
                }
            }

            if (inNodeMatches == expected)
            {
                foreach (var tEl in tEls)
                {
                    foreach (var xt in tEl.Nodes().OfType<XText>().ToList())
                    {
                        if (xt.Value.Contains(oldText))
                        {
                            xt.Value = xt.Value.Replace(oldText, rep);
                        }
                        else
                        {
                            string normVal = NormalizeHwpPuaChars(xt.Value);
                            if (normVal.Contains(oldText))
                                xt.Value = normVal.Replace(oldText, rep);
                        }
                    }
                }
            }
            else
            {
                string updated = beforeText.Replace(oldText, rep);
                tEls[0].ReplaceWith(CreateTextElementWithLineBreaks(updated));
                for (int i = 1; i < tEls.Count; i++)
                    tEls[i].RemoveNodes();
            }

            pEl.Element(HpNs + "linesegarray")?.Remove();

            if (!string.Equals(oldText, rep, StringComparison.Ordinal))
            {
                var afterSb = new StringBuilder();
                foreach (var tEl in pEl.Elements(HpNs + "run").Elements(HpNs + "t"))
                    afterSb.Append(DecodeHwpxTElement(tEl));
                if (string.Equals(beforeText, afterSb.ToString(), StringComparison.Ordinal))
                    return 0;
            }
            return expected;
        }

        private void XmlAddFootnote(StandaloneFootnote fn)
        {
            if (!HasLosslessHwpxDom || fn == null) return;

            bool isEndnote = string.Equals(fn.NoteType, "ENDNOTE", StringComparison.OrdinalIgnoreCase);
            var stEl = isEndnote
                ? (FindStyleElementInHeader("Endnote") ?? FindStyleElementInHeader("미주"))
                : (FindStyleElementInHeader("Footnote") ?? FindStyleElementInHeader("각주"));
            int fnStyleId = stEl != null ? ReadIntAttr(stEl, "id", isEndnote ? 16 : 15) : (isEndnote ? 16 : 15);
            int fnParaPrId = GetOrCreateParaPrInHeader("JUSTIFY", 130.0, 0, 0, 0, 0, false, 2, 0);
            int fnCharPrId = stEl != null
                ? ReadIntAttr(stEl, "charPrIDRef", 3)
                : GetOrCreateCharPrInHeader("함초롬바탕", 9.0, false, false, false, false, "#000000", "none", 100, 0);

            var ctrlEl = new XElement(HpNs + "ctrl",
                new XElement(HpNs + "footNote",
                    new XAttribute("id", fn.Number),
                    new XAttribute("number", fn.Number),
                    new XElement(HpNs + "subList",
                        new XAttribute("id", ""),
                        new XAttribute("textDirection", "HORIZONTAL"),
                        new XAttribute("lineWrap", "BREAK"),
                        new XAttribute("vertAlign", "TOP"),
                        new XElement(HpNs + "p",
                            new XAttribute("id", 0),
                            new XAttribute("paraPrIDRef", fnParaPrId),
                            new XAttribute("styleIDRef", fnStyleId),
                            new XAttribute("pageBreak", 0),
                            new XAttribute("columnBreak", 0),
                            new XAttribute("merged", 0),
                            new XElement(HpNs + "run",
                                new XAttribute("charPrIDRef", fnCharPrId),
                                CreateTextElementWithLineBreaks(fn.Text ?? ""))))));

            XElement targetP = null;
            if (fn.OwnerBlockIndex >= 0 && fn.OwnerBlockIndex < Blocks.Count &&
                Blocks[fn.OwnerBlockIndex].Kind == StandaloneBlockKind.Paragraph &&
                Blocks[fn.OwnerBlockIndex].SourceElement != null)
            {
                targetP = Blocks[fn.OwnerBlockIndex].SourceElement;
            }
            if (targetP == null)
            {
                var lastParaBlk = Blocks.LastOrDefault(b => b.Kind == StandaloneBlockKind.Paragraph && b.SourceElement != null);
                if (lastParaBlk != null) targetP = lastParaBlk.SourceElement;
            }
            if (targetP == null)
            {
                targetP = _hwpxSectionDocs.Values.Last().Root?.Elements(HpNs + "p").LastOrDefault();
            }
            if (targetP != null)
            {
                var runEl = targetP.Elements(HpNs + "run").LastOrDefault();
                if (runEl == null)
                {
                    runEl = new XElement(HpNs + "run", new XAttribute("charPrIDRef", 0));
                    targetP.Add(runEl);
                }
                runEl.Add(ctrlEl);
            }
        }
    }
}
