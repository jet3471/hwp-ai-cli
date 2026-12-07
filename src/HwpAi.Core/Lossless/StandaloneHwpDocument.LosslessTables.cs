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
        private XElement BuildHwpxTableElementFromBlock(StandaloneDocBlock b)
        {
            b.EnsureCellGrid();
            int rowCnt = b.CellGrid.Count;
            int colCnt = b.CellGrid[0].Count;
            if (colCnt <= 0) colCnt = 1;
            HwpSecurity.ValidateTableDimensions(rowCnt, colCnt);
            int cellWidth = HwpUnits.MmToHwpUnit(PageSetup.ContentWidthMm) / colCnt;
            int rowHeight = 1100;
            var colWidthsHu = new int[colCnt];
            for (int c = 0; c < colCnt; c++)
            {
                double wMm = (b.ColumnWidthsMm != null && c < b.ColumnWidthsMm.Count) ? b.ColumnWidthsMm[c] : 0;
                colWidthsHu[c] = wMm > 0 ? HwpUnits.MmToHwpUnit(wMm) : cellWidth;
            }
            var rowHeightsHu = new int[rowCnt];
            for (int r = 0; r < rowCnt; r++)
            {
                double hMm = (b.RowHeightsMm != null && r < b.RowHeightsMm.Count) ? b.RowHeightsMm[r] : 0;
                rowHeightsHu[r] = hMm > 0 ? HwpUnits.MmToHwpUnit(hMm) : rowHeight;
            }
            int totalWidth = colWidthsHu.Sum();
            int totalHeight = rowHeightsHu.Sum();
            string tblAlign = (b.TableHorzAlign ?? "CENTER").ToUpperInvariant();
            if (tblAlign != "LEFT" && tblAlign != "RIGHT") tblAlign = "CENTER";

            int defaultTblBfId = EnsureBorderFillInHeader("#FFFFFF",
                new[] { "SOLID", "SOLID", "SOLID", "SOLID" },
                new[] { 0.12, 0.12, 0.12, 0.12 },
                new[] { "#000000", "#000000", "#000000", "#000000" });

            var tblEl = new XElement(HpNs + "tbl",
                new XAttribute("id", NextHwpxParaId()),
                new XAttribute("zOrder", 0),
                new XAttribute("numberingType", "TABLE"),
                new XAttribute("textWrap", "TOP_AND_BOTTOM"),
                new XAttribute("textFlow", "BOTH_SIDES"),
                new XAttribute("lock", 0),
                new XAttribute("dropcapstyle", "None"),
                new XAttribute("pageBreak", "CELL"),
                new XAttribute("repeatHeader", b.RepeatHeader ? 1 : 0),
                new XAttribute("rowCnt", rowCnt),
                new XAttribute("colCnt", colCnt),
                new XAttribute("cellSpacing", 0),
                new XAttribute("borderFillIDRef", defaultTblBfId),
                new XAttribute("noAdjust", 0),
                new XElement(HpNs + "sz",
                    new XAttribute("width", totalWidth),
                    new XAttribute("widthRelTo", "ABSOLUTE"),
                    new XAttribute("height", totalHeight),
                    new XAttribute("heightRelTo", "ABSOLUTE"),
                    new XAttribute("protect", 0)),
                new XElement(HpNs + "pos",
                    new XAttribute("treatAsChar", 1),
                    new XAttribute("affectLSpacing", 0),
                    new XAttribute("flowWithText", 1),
                    new XAttribute("allowOverlap", 0),
                    new XAttribute("holdAnchorAndSO", 0),
                    new XAttribute("vertRelTo", "PARA"),
                    new XAttribute("horzRelTo", "COLUMN"),
                    new XAttribute("vertAlign", "TOP"),
                    new XAttribute("horzAlign", tblAlign),
                    new XAttribute("vertOffset", 0),
                    new XAttribute("horzOffset", 0)),
                new XElement(HpNs + "outMargin", new XAttribute("left", 0), new XAttribute("right", 0), new XAttribute("top", 283), new XAttribute("bottom", 283)),
                new XElement(HpNs + "inMargin", new XAttribute("left", 510), new XAttribute("right", 510), new XAttribute("top", 141), new XAttribute("bottom", 141)));

            for (int r = 0; r < rowCnt; r++)
            {
                var trEl = new XElement(HpNs + "tr");
                for (int c = 0; c < colCnt; c++)
                {
                    var cell = b.CellGrid[r][c];
                    if (cell.IsMergedHidden) continue;
                    string cellVal = cell.Text ?? "";
                    int bfId = EnsureBorderFillInHeader(cell.BackgroundColor,
                        new[] { cell.SideBorderType(0), cell.SideBorderType(1), cell.SideBorderType(2), cell.SideBorderType(3) },
                        new[] { cell.SideBorderWidthMm(0), cell.SideBorderWidthMm(1), cell.SideBorderWidthMm(2), cell.SideBorderWidthMm(3) },
                        new[] { cell.SideBorderColor(0), cell.SideBorderColor(1), cell.SideBorderColor(2), cell.SideBorderColor(3) });
                    int cellParaPrId = GetOrCreateParaPrInHeader(cell.HorzAlign ?? "CENTER", 130.0, 0, 0, 0, 0, false, 2, 0);
                    bool headerRow = r == 0 && b.FirstRowIsHeader;
                    int cellCharPrId = GetOrCreateCharPrInHeader(cell.FontFamily ?? "함초롬돋움", cell.FontSizePt, cell.Bold || headerRow, cell.Italic, cell.Underline, false, cell.TextColor, "none", 100, 0);

                    var subList = new XElement(HpNs + "subList",
                        new XAttribute("id", ""),
                        new XAttribute("textDirection", "HORIZONTAL"),
                        new XAttribute("lineWrap", "BREAK"),
                        new XAttribute("vertAlign", cell.VertAlign ?? "CENTER"),
                        new XAttribute("linkListIDRef", 0),
                        new XAttribute("linkListNextIDRef", 0),
                        new XAttribute("textWidth", 0),
                        new XAttribute("textHeight", 0),
                        new XAttribute("hasTextRef", 0),
                        new XAttribute("hasNumRef", 0));

                    foreach (string line in cellVal.Split('\n'))
                    {
                        subList.Add(new XElement(HpNs + "p",
                            new XAttribute("id", 0),
                            new XAttribute("paraPrIDRef", cellParaPrId),
                            new XAttribute("styleIDRef", 0),
                            new XAttribute("pageBreak", 0),
                            new XAttribute("columnBreak", 0),
                            new XAttribute("merged", 0),
                            new XElement(HpNs + "run",
                                new XAttribute("charPrIDRef", cellCharPrId),
                                new XElement(HpNs + "t", line))));
                    }

                    int spanW = 0, spanH = 0;
                    for (int k = c; k < Math.Min(colCnt, c + Math.Max(1, cell.ColSpan)); k++) spanW += colWidthsHu[k];
                    for (int k = r; k < Math.Min(rowCnt, r + Math.Max(1, cell.RowSpan)); k++) spanH += rowHeightsHu[k];

                    var tcEl = new XElement(HpNs + "tc",
                        new XAttribute("name", ""),
                        new XAttribute("header", headerRow ? 1 : 0),
                        new XAttribute("hasMargin", 0),
                        new XAttribute("protect", 0),
                        new XAttribute("editable", 0),
                        new XAttribute("dirty", 0),
                        new XAttribute("borderFillIDRef", bfId),
                        subList,
                        new XElement(HpNs + "cellAddr", new XAttribute("colAddr", c), new XAttribute("rowAddr", r)),
                        new XElement(HpNs + "cellSpan", new XAttribute("colSpan", Math.Max(1, cell.ColSpan)), new XAttribute("rowSpan", Math.Max(1, cell.RowSpan))),
                        new XElement(HpNs + "cellSz", new XAttribute("width", spanW), new XAttribute("height", spanH)),
                        new XElement(HpNs + "cellMargin", new XAttribute("left", 510), new XAttribute("right", 510), new XAttribute("top", 141), new XAttribute("bottom", 141)));
                    cell.SourceTcElement = tcEl;
                    trEl.Add(tcEl);
                }
                tblEl.Add(trEl);
            }
            b.SourceElement = tblEl;
            return tblEl;
        }

        private void XmlAppendOrUpdateTable(StandaloneDocBlock tblBlock, bool isNewTable, XElement reuseSingleEmptyPEl)
        {
            if (!HasLosslessHwpxDom || tblBlock == null) return;

            if (isNewTable || tblBlock.SourceElement == null)
            {
                string tblAlign = (tblBlock.TableHorzAlign ?? "CENTER").ToUpperInvariant();
                if (tblAlign != "LEFT" && tblAlign != "RIGHT") tblAlign = "CENTER";
                int tblParaPrId = GetOrCreateParaPrInHeader(tblAlign, 160.0, 0, 0, 0, 0, false, 2, 0);
                int charPrId = GetOrCreateCharPrInHeader("함초롬바탕", 10.0, false, false, false, false, "#000000", "none", 100, 0);
                var tblEl = BuildHwpxTableElementFromBlock(tblBlock);

                if (reuseSingleEmptyPEl != null)
                {
                    reuseSingleEmptyPEl.SetAttributeValue("paraPrIDRef", tblParaPrId);
                    var runEl = reuseSingleEmptyPEl.Elements(HpNs + "run").LastOrDefault();
                    if (runEl == null)
                    {
                        runEl = new XElement(HpNs + "run", new XAttribute("charPrIDRef", charPrId));
                        reuseSingleEmptyPEl.Add(runEl);
                    }
                    runEl.Elements(HpNs + "t").Remove();
                    runEl.Add(tblEl);
                    reuseSingleEmptyPEl.Element(HpNs + "linesegarray")?.Remove();
                }
                else
                {
                    var newP = new XElement(HpNs + "p",
                        new XAttribute("id", NextHwpxParaId()),
                        new XAttribute("paraPrIDRef", tblParaPrId),
                        new XAttribute("styleIDRef", 0),
                        new XAttribute("pageBreak", 0),
                        new XAttribute("columnBreak", 0),
                        new XAttribute("merged", 0),
                        new XElement(HpNs + "run",
                            new XAttribute("charPrIDRef", charPrId),
                            tblEl));
                    _hwpxSectionDocs.Values.Last().Root?.Add(newP);
                }
                return;
            }

            // Updating an existing table in place while preserving any embedded objects inside cells
            var existingTblEl = tblBlock.SourceElement;
            tblBlock.EnsureCellGrid();
            int newRowCnt = tblBlock.CellGrid.Count;
            int colCnt = tblBlock.CellGrid[0].Count;
            var trList = existingTblEl.Elements(HpNs + "tr").ToList();

            for (int r = 0; r < newRowCnt; r++)
            {
                if (r >= trList.Count && trList.Count > 0)
                {
                    var protoTr = new XElement(trList[trList.Count - 1]);
                    foreach (var tc in protoTr.Elements(HpNs + "tc"))
                    {
                        var addr = tc.Element(HpNs + "cellAddr");
                        if (addr != null) addr.SetAttributeValue("rowAddr", r);
                        var span = tc.Element(HpNs + "cellSpan");
                        if (span != null) { span.SetAttributeValue("colSpan", 1); span.SetAttributeValue("rowSpan", 1); }
                        var sub = tc.Element(HpNs + "subList");
                        if (sub != null) SetSubListPlainTextPreservingObjects(sub, "");
                    }
                    existingTblEl.Add(protoTr);
                    trList.Add(protoTr);
                }
            }
            existingTblEl.SetAttributeValue("rowCnt", trList.Count);
            BindHwpxTableCells(tblBlock, existingTblEl);

            for (int r = 0; r < newRowCnt; r++)
            {
                for (int c = 0; c < colCnt; c++)
                {
                    var cell = tblBlock.CellGrid[r][c];
                    if (cell.IsMergedHidden || cell.SourceTcElement == null) continue;
                    var sub = cell.SourceTcElement.Element(HpNs + "subList");
                    if (sub != null)
                        SetSubListPlainTextPreservingObjects(sub, cell.Text ?? "");
                }
            }
        }

        private static void SetSubListPlainTextPreservingObjects(XElement subList, string newText)
        {
            if (subList == null) return;
            var pList = subList.Elements(HpNs + "p").ToList();
            var firstP = pList.FirstOrDefault();
            int paraPrId = firstP != null ? ReadIntAttr(firstP, "paraPrIDRef", 0) : 0;
            int styleId = firstP != null ? ReadIntAttr(firstP, "styleIDRef", 0) : 0;
            var firstRun = firstP != null ? firstP.Elements(HpNs + "run").FirstOrDefault() : null;
            int charPrId = firstRun != null ? ReadIntAttr(firstRun, "charPrIDRef", 0) : 0;

            var preservedObjects = pList
                .SelectMany(p => p.Elements(HpNs + "run"))
                .SelectMany(r => r.Elements())
                .Where(e => e.Name != HpNs + "t")
                .Select(e => new XElement(e))
                .ToList();

            foreach (var p in pList) p.Remove();

            string[] lines = (newText ?? "").Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                var runEl = new XElement(HpNs + "run", new XAttribute("charPrIDRef", charPrId));
                if (i == 0 && preservedObjects.Count > 0)
                {
                    foreach (var obj in preservedObjects)
                        runEl.Add(obj);
                }
                runEl.Add(new XElement(HpNs + "t", HwpSecurity.StripInvalidXmlChars(lines[i])));
                subList.Add(new XElement(HpNs + "p",
                    new XAttribute("id", 0),
                    new XAttribute("paraPrIDRef", paraPrId),
                    new XAttribute("styleIDRef", styleId),
                    new XAttribute("pageBreak", 0),
                    new XAttribute("columnBreak", 0),
                    new XAttribute("merged", 0),
                    runEl));
            }
        }

        public void XmlStyleTable(StandaloneDocBlock tbl, int prevRowCount)
        {
            if (!HasLosslessHwpxDom || tbl == null || tbl.SourceElement == null) return;
            var tblEl = tbl.SourceElement;
            tbl.EnsureCellGrid();
            int rowCnt = tbl.CellGrid.Count;
            int colCnt = tbl.CellGrid[0].Count;

            var trList = tblEl.Elements(HpNs + "tr").ToList();
            while (trList.Count < rowCnt && trList.Count > 0)
            {
                int newRowIdx = trList.Count;
                var lastTr = trList[trList.Count - 1];
                var newTr = new XElement(HpNs + "tr");
                for (int c = 0; c < colCnt; c++)
                {
                    var sampleTc = lastTr.Elements(HpNs + "tc").FirstOrDefault()
                                   ?? tblEl.Descendants(HpNs + "tc").FirstOrDefault();
                    if (sampleTc == null) break;
                    var cloneTc = new XElement(sampleTc);
                    cloneTc.SetAttributeValue("header", 0);
                    var addr = cloneTc.Element(HpNs + "cellAddr");
                    if (addr != null) { addr.SetAttributeValue("colAddr", c); addr.SetAttributeValue("rowAddr", newRowIdx); }
                    var span = cloneTc.Element(HpNs + "cellSpan");
                    if (span != null) { span.SetAttributeValue("colSpan", 1); span.SetAttributeValue("rowSpan", 1); }
                    var sub = cloneTc.Element(HpNs + "subList");
                    if (sub != null)
                    {
                        foreach (var obj in sub.Descendants().Where(e => e.Name == HpNs + "pic" || e.Name == HpNs + "rect").ToList())
                            obj.Remove();
                        SetSubListPlainTextPreservingObjects(sub, tbl.CellGrid[newRowIdx][c].Text ?? "");
                    }
                    tbl.CellGrid[newRowIdx][c].SourceTcElement = cloneTc;
                    newTr.Add(cloneTc);
                }
                tblEl.Add(newTr);
                trList.Add(newTr);
                tblEl.SetAttributeValue("rowCnt", trList.Count);
            }

            if (rowCnt == prevRowCount && rowCnt >= 2)
            {
                int lastR = rowCnt - 1;
                string firstTxt = (tbl.CellGrid[lastR][0].Text ?? "").Trim();
                if (firstTxt == "합계" || firstTxt == "평균")
                {
                    for (int c = 0; c < colCnt; c++)
                    {
                        var cell = tbl.CellGrid[lastR][c];
                        if (cell.IsMergedHidden || cell.SourceTcElement == null) continue;
                        var sub = cell.SourceTcElement.Element(HpNs + "subList");
                        if (sub != null)
                            SetSubListPlainTextPreservingObjects(sub, cell.Text ?? "");
                    }
                }
            }

            string preset = (tbl.TableStylePreset ?? "default").ToLowerInvariant();
            bool isOfficial = (preset == "official" || preset == "공문서");

            for (int r = 0; r < rowCnt; r++)
            {
                for (int c = 0; c < colCnt; c++)
                {
                    var cell = tbl.CellGrid[r][c];
                    if (cell.IsMergedHidden || cell.SourceTcElement == null) continue;
                    var tcEl = cell.SourceTcElement;
                    int bfId = EnsureBorderFillInHeader(cell.BackgroundColor,
                        new[] { cell.SideBorderType(0), cell.SideBorderType(1), cell.SideBorderType(2), cell.SideBorderType(3) },
                        new[] { cell.SideBorderWidthMm(0), cell.SideBorderWidthMm(1), cell.SideBorderWidthMm(2), cell.SideBorderWidthMm(3) },
                        new[] { cell.SideBorderColor(0), cell.SideBorderColor(1), cell.SideBorderColor(2), cell.SideBorderColor(3) });
                    tcEl.SetAttributeValue("borderFillIDRef", bfId);

                    var subList = tcEl.Element(HpNs + "subList");
                    if (subList != null)
                    {
                        foreach (var pEl in subList.Elements(HpNs + "p"))
                        {
                            foreach (var runEl in pEl.Elements(HpNs + "run"))
                            {
                                int baseCid = ReadIntAttr(runEl, "charPrIDRef", 0);
                                int newCid = ModifyCharPrInHeader(baseCid, isOfficial ? cell.FontFamily : null, -1, cell.TextColor, cell.Bold, null, null);
                                runEl.SetAttributeValue("charPrIDRef", newCid);
                            }
                        }
                    }
                }
            }
        }

        public void XmlApplyTableLayout(StandaloneDocBlock tbl, bool hasWidths, bool hasHeights, bool hasAlign, bool hasHeaderFlag)
        {
            if (!HasLosslessHwpxDom || tbl == null || tbl.SourceElement == null) return;
            var tblEl = tbl.SourceElement;
            tbl.EnsureCellGrid();
            int rowCnt = tbl.CellGrid.Count;
            int colCnt = tbl.CellGrid[0].Count;
            if (colCnt <= 0) colCnt = 1;

            if (hasAlign)
            {
                string tblAlign = (tbl.TableHorzAlign ?? "CENTER").ToUpperInvariant();
                if (tblAlign != "LEFT" && tblAlign != "RIGHT") tblAlign = "CENTER";
                var posEl = tblEl.Element(HpNs + "pos");
                if (posEl != null)
                    posEl.SetAttributeValue("horzAlign", tblAlign);
                var parentP = tblEl.Ancestors(HpNs + "p").FirstOrDefault();
                if (parentP != null && parentP.Parent != null && parentP.Parent.Name == HsNs + "sec")
                {
                    int basePid = ReadIntAttr(parentP, "paraPrIDRef", 0);
                    int newPid = ModifyParaPrInHeader(basePid, tblAlign, -1, -1, -1, -1, -1, null, -1, -1);
                    parentP.SetAttributeValue("paraPrIDRef", newPid);
                }
            }

            if (hasHeaderFlag)
            {
                tblEl.SetAttributeValue("repeatHeader", tbl.FirstRowIsHeader ? 1 : 0);
                for (int c = 0; c < colCnt; c++)
                {
                    var tcEl = tbl.CellGrid[0][c].SourceTcElement;
                    if (tcEl != null)
                        tcEl.SetAttributeValue("header", tbl.FirstRowIsHeader ? 1 : 0);
                }
            }

            if (hasWidths || hasHeights)
            {
                int defaultColWidthHu = HwpUnits.MmToHwpUnit(PageSetup.ContentWidthMm) / colCnt;
                int defaultRowHeightHu = 1100;
                var colWidthsHu = new int[colCnt];
                for (int c = 0; c < colCnt; c++)
                {
                    double wMm = (tbl.ColumnWidthsMm != null && c < tbl.ColumnWidthsMm.Count) ? tbl.ColumnWidthsMm[c] : 0;
                    colWidthsHu[c] = wMm > 0 ? HwpUnits.MmToHwpUnit(wMm) : defaultColWidthHu;
                }
                var rowHeightsHu = new int[rowCnt];
                for (int r = 0; r < rowCnt; r++)
                {
                    double hMm = (tbl.RowHeightsMm != null && r < tbl.RowHeightsMm.Count) ? tbl.RowHeightsMm[r] : 0;
                    rowHeightsHu[r] = hMm > 0 ? HwpUnits.MmToHwpUnit(hMm) : defaultRowHeightHu;
                }

                for (int r = 0; r < rowCnt; r++)
                {
                    for (int c = 0; c < colCnt; c++)
                    {
                        var cell = tbl.CellGrid[r][c];
                        if (cell.IsMergedHidden || cell.SourceTcElement == null) continue;
                        var szEl = cell.SourceTcElement.Element(HpNs + "cellSz");
                        if (szEl == null) continue;
                        if (hasWidths)
                        {
                            int spanW = 0;
                            for (int k = c; k < Math.Min(colCnt, c + Math.Max(1, cell.ColSpan)); k++) spanW += colWidthsHu[k];
                            szEl.SetAttributeValue("width", spanW);
                        }
                        if (hasHeights)
                        {
                            int spanH = 0;
                            for (int k = r; k < Math.Min(rowCnt, r + Math.Max(1, cell.RowSpan)); k++) spanH += rowHeightsHu[k];
                            szEl.SetAttributeValue("height", spanH);
                        }
                    }
                }

                var tblSzEl = tblEl.Element(HpNs + "sz");
                if (tblSzEl != null)
                {
                    if (hasWidths) tblSzEl.SetAttributeValue("width", colWidthsHu.Sum());
                    if (hasHeights) tblSzEl.SetAttributeValue("height", rowHeightsHu.Sum());
                }
            }
        }

        public void XmlUpdateCell(
            StandaloneTableCell cell,
            bool hasBorderOrBg,
            bool hasValign,
            bool hasText,
            bool hasAlign,
            bool hasFont,
            bool hasSize,
            bool hasColor,
            bool? boldToggle)
        {
            if (!HasLosslessHwpxDom || cell == null || cell.SourceTcElement == null) return;
            var tcEl = cell.SourceTcElement;

            if (hasBorderOrBg)
            {
                int bfId = EnsureBorderFillInHeader(cell.BackgroundColor,
                    new[] { cell.SideBorderType(0), cell.SideBorderType(1), cell.SideBorderType(2), cell.SideBorderType(3) },
                    new[] { cell.SideBorderWidthMm(0), cell.SideBorderWidthMm(1), cell.SideBorderWidthMm(2), cell.SideBorderWidthMm(3) },
                    new[] { cell.SideBorderColor(0), cell.SideBorderColor(1), cell.SideBorderColor(2), cell.SideBorderColor(3) });
                tcEl.SetAttributeValue("borderFillIDRef", bfId);
            }

            var subList = tcEl.Element(HpNs + "subList");
            if (subList == null) return;

            if (hasValign)
                subList.SetAttributeValue("vertAlign", cell.VertAlign ?? "CENTER");

            if (hasText)
                SetSubListPlainTextPreservingObjects(subList, cell.Text ?? "");

            if (hasAlign)
            {
                foreach (var pEl in subList.Elements(HpNs + "p"))
                {
                    int basePid = ReadIntAttr(pEl, "paraPrIDRef", 0);
                    int newPid = ModifyParaPrInHeader(basePid, cell.HorzAlign ?? "CENTER", -1, -1, -1, -1, -1, null, -1, -1);
                    pEl.SetAttributeValue("paraPrIDRef", newPid);
                }
            }

            if (hasFont || hasSize || hasColor || boldToggle.HasValue)
            {
                foreach (var pEl in subList.Elements(HpNs + "p"))
                {
                    foreach (var runEl in pEl.Elements(HpNs + "run"))
                    {
                        int baseCid = ReadIntAttr(runEl, "charPrIDRef", 0);
                        int newCid = ModifyCharPrInHeader(
                            baseCid,
                            hasFont ? cell.FontFamily : null,
                            hasSize ? cell.FontSizePt : -1,
                            hasColor ? cell.TextColor : null,
                            boldToggle,
                            null,
                            null);
                        runEl.SetAttributeValue("charPrIDRef", newCid);
                    }
                }
            }
        }

        public void XmlMergeCells(StandaloneDocBlock tbl, int r1, int c1, int r2, int c2)
        {
            if (!HasLosslessHwpxDom || tbl == null || tbl.SourceElement == null) return;
            tbl.EnsureCellGrid();
            int rowCnt = tbl.CellGrid.Count;
            int colCnt = tbl.CellGrid[0].Count;
            int minR = Math.Max(0, Math.Min(r1, r2));
            int maxR = Math.Min(rowCnt - 1, Math.Max(r1, r2));
            int minC = Math.Max(0, Math.Min(c1, c2));
            int maxC = Math.Min(colCnt - 1, Math.Max(c1, c2));
            if (minR == maxR && minC == maxC) return;

            var masterCell = tbl.CellGrid[minR][minC];
            if (masterCell.IsMergedHidden && masterCell.MergedMasterRow >= 0 && masterCell.MergedMasterCol >= 0)
                masterCell = tbl.CellGrid[masterCell.MergedMasterRow][masterCell.MergedMasterCol];
            var masterTc = masterCell.SourceTcElement;
            if (masterTc == null) return;

            int spanW = 0;
            for (int c = minC; c <= maxC; )
            {
                var cell = tbl.CellGrid[minR][c];
                var tc = cell.SourceTcElement;
                var sz = tc != null ? tc.Element(HpNs + "cellSz") : null;
                int w = sz != null ? ReadIntAttr(sz, "width", 0) : 0;
                spanW += w;
                c += Math.Max(1, cell.ColSpan);
            }
            int spanH = 0;
            for (int r = minR; r <= maxR; )
            {
                var cell = tbl.CellGrid[r][minC];
                var tc = cell.SourceTcElement;
                var sz = tc != null ? tc.Element(HpNs + "cellSz") : null;
                int h = sz != null ? ReadIntAttr(sz, "height", 0) : 0;
                spanH += h;
                r += Math.Max(1, cell.RowSpan);
            }

            var texts = new List<string>();
            var extraObjects = new List<XElement>();
            for (int r = minR; r <= maxR; r++)
            {
                for (int c = minC; c <= maxC; c++)
                {
                    var cell = tbl.CellGrid[r][c];
                    if (!cell.IsMergedHidden && !string.IsNullOrWhiteSpace(cell.Text))
                        texts.Add(cell.Text.Trim());

                    var tc = cell.SourceTcElement;
                    if (tc != null && tc != masterTc)
                    {
                        var sub = tc.Element(HpNs + "subList");
                        if (sub != null)
                        {
                            foreach (var obj in sub.Elements(HpNs + "p").Elements(HpNs + "run").Elements().Where(e => e.Name != HpNs + "t"))
                                extraObjects.Add(new XElement(obj));
                        }
                        tc.Remove();
                        cell.SourceTcElement = null;
                    }
                }
            }

            var masterSub = masterTc.Element(HpNs + "subList");
            if (masterSub != null)
            {
                SetSubListPlainTextPreservingObjects(masterSub, string.Join(" ", texts.ToArray()));
                if (extraObjects.Count > 0)
                {
                    var firstRun = masterSub.Elements(HpNs + "p").Elements(HpNs + "run").FirstOrDefault();
                    if (firstRun != null)
                    {
                        foreach (var obj in extraObjects)
                            firstRun.AddFirst(obj);
                    }
                }
            }

            var spanEl = masterTc.Element(HpNs + "cellSpan");
            if (spanEl != null)
            {
                spanEl.SetAttributeValue("colSpan", maxC - minC + 1);
                spanEl.SetAttributeValue("rowSpan", maxR - minR + 1);
            }
            var szEl = masterTc.Element(HpNs + "cellSz");
            if (szEl != null)
            {
                if (spanW > 0) szEl.SetAttributeValue("width", spanW);
                if (spanH > 0) szEl.SetAttributeValue("height", spanH);
            }
        }

        public void XmlSplitCell(StandaloneDocBlock tbl, int row, int col, int splitRows, int splitCols)
        {
            if (!HasLosslessHwpxDom || tbl == null || tbl.SourceElement == null) return;
            var tblEl = tbl.SourceElement;
            tbl.EnsureCellGrid();
            if (row < 0 || row >= tbl.CellGrid.Count || col < 0 || col >= tbl.CellGrid[0].Count) return;

            var target = tbl.CellGrid[row][col];
            if (target.IsMergedHidden && target.MergedMasterRow >= 0 && target.MergedMasterCol >= 0)
            {
                row = target.MergedMasterRow;
                col = target.MergedMasterCol;
                target = tbl.CellGrid[row][col];
            }
            var masterTc = target.SourceTcElement;
            if (masterTc == null) return;

            var trList = tblEl.Elements(HpNs + "tr").ToList();

            // Case 1: Unmerging a previously merged cell
            if (target.RowSpan > 1 || target.ColSpan > 1)
            {
                int rEnd = Math.Min(tbl.CellGrid.Count - 1, row + target.RowSpan - 1);
                int cEnd = Math.Min(tbl.CellGrid[0].Count - 1, col + target.ColSpan - 1);
                int spanR = Math.Max(1, rEnd - row + 1);
                int spanC = Math.Max(1, cEnd - col + 1);

                var masterSz = masterTc.Element(HpNs + "cellSz");
                int totalW = masterSz != null ? ReadIntAttr(masterSz, "width", 5000) : 5000;
                int totalH = masterSz != null ? ReadIntAttr(masterSz, "height", 1100) : 1100;
                int unitW = totalW / spanC;
                int unitH = totalH / spanR;

                var masterSpan = masterTc.Element(HpNs + "cellSpan");
                if (masterSpan != null)
                {
                    masterSpan.SetAttributeValue("colSpan", 1);
                    masterSpan.SetAttributeValue("rowSpan", 1);
                }
                if (masterSz != null)
                {
                    masterSz.SetAttributeValue("width", unitW);
                    masterSz.SetAttributeValue("height", unitH);
                }

                for (int r = row; r <= rEnd; r++)
                {
                    if (r >= trList.Count) break;
                    var trEl = trList[r];
                    for (int c = col; c <= cEnd; c++)
                    {
                        if (r == row && c == col) continue;
                        var newTc = CloneEmptyCellFromTemplate(masterTc, r, c, unitW, unitH);
                        InsertTcSortedByColAddr(trEl, newTc, c);
                        tbl.CellGrid[r][c].SourceTcElement = newTc;
                    }
                }
                return;
            }

            // Case 2: Splitting a 1x1 cell by inserting row(s) and/or column(s)
            if (splitRows > 1)
            {
                for (int k = 1; k < splitRows; k++)
                {
                    XmlInsertTableRowAt(tblEl, row + k);
                }
            }
            if (splitCols > 1)
            {
                for (int k = 1; k < splitCols; k++)
                {
                    XmlInsertTableColumnAt(tblEl, col + k);
                }
            }
        }

        private static XElement CloneEmptyCellFromTemplate(XElement templateTc, int rowAddr, int colAddr, int widthHu, int heightHu)
        {
            var clone = new XElement(templateTc);
            var sub = clone.Element(HpNs + "subList");
            if (sub != null)
            {
                foreach (var obj in sub.Descendants().Where(e => e.Name == HpNs + "pic" || e.Name == HpNs + "rect" || e.Name == HpNs + "ctrl").ToList())
                    obj.Remove();
                SetSubListPlainTextPreservingObjects(sub, "");
            }
            var addr = clone.Element(HpNs + "cellAddr");
            if (addr != null)
            {
                addr.SetAttributeValue("colAddr", colAddr);
                addr.SetAttributeValue("rowAddr", rowAddr);
            }
            var span = clone.Element(HpNs + "cellSpan");
            if (span != null)
            {
                span.SetAttributeValue("colSpan", 1);
                span.SetAttributeValue("rowSpan", 1);
            }
            var sz = clone.Element(HpNs + "cellSz");
            if (sz != null)
            {
                if (widthHu > 0) sz.SetAttributeValue("width", widthHu);
                if (heightHu > 0) sz.SetAttributeValue("height", heightHu);
            }
            return clone;
        }

        private static void InsertTcSortedByColAddr(XElement trEl, XElement newTc, int colAddr)
        {
            foreach (var tc in trEl.Elements(HpNs + "tc"))
            {
                int ca = ReadIntAttr(tc.Element(HpNs + "cellAddr"), "colAddr", -1);
                if (ca > colAddr)
                {
                    tc.AddBeforeSelf(newTc);
                    return;
                }
            }
            trEl.Add(newTc);
        }

        private static void XmlInsertTableRowAt(XElement tblEl, int insertR)
        {
            var trList = tblEl.Elements(HpNs + "tr").ToList();
            if (trList.Count == 0) return;
            int clampedR = Math.Max(0, Math.Min(trList.Count, insertR));
            int colCnt = Math.Max(1, ReadIntAttr(tblEl, "colCnt", 1));
            HwpSecurity.ValidateTableDimensions(trList.Count + 1, colCnt);

            // Shift rowAddr for existing cells at or below clampedR, and expand rowSpan for cells spanning across clampedR
            var coveredCols = new HashSet<int>();
            foreach (var tc in tblEl.Elements(HpNs + "tr").Elements(HpNs + "tc"))
            {
                var addr = tc.Element(HpNs + "cellAddr");
                var span = tc.Element(HpNs + "cellSpan");
                int ra = ReadIntAttr(addr, "rowAddr", 0);
                int ca = ReadIntAttr(addr, "colAddr", 0);
                int rs = Math.Max(1, Math.Min(HwpSecurity.MaxTableRows, ReadIntAttr(span, "rowSpan", 1)));
                int cs = Math.Max(1, Math.Min(HwpSecurity.MaxTableCols, ReadIntAttr(span, "colSpan", 1)));

                if (ra >= clampedR)
                {
                    if (addr != null) addr.SetAttributeValue("rowAddr", ra + 1);
                }
                else if (ra + rs > clampedR)
                {
                    if (span != null) span.SetAttributeValue("rowSpan", rs + 1);
                    for (int c = ca; c < Math.Min(colCnt, ca + cs); c++) coveredCols.Add(c);
                }
            }

            var refTr = trList[Math.Max(0, clampedR - 1)];
            var refTcs = refTr.Elements(HpNs + "tc").ToList();
            var fallbackTc = refTcs.FirstOrDefault() ?? tblEl.Descendants(HpNs + "tc").FirstOrDefault();

            var newTr = new XElement(HpNs + "tr");
            for (int c = 0; c < colCnt; c++)
            {
                if (coveredCols.Contains(c) || fallbackTc == null) continue;
                var protoTc = refTcs.FirstOrDefault(t => ReadIntAttr(t.Element(HpNs + "cellAddr"), "colAddr", -1) == c) ?? fallbackTc;
                int w = ReadIntAttr(protoTc.Element(HpNs + "cellSz"), "width", 5000);
                int h = ReadIntAttr(protoTc.Element(HpNs + "cellSz"), "height", 1100);
                var newTc = CloneEmptyCellFromTemplate(protoTc, clampedR, c, w, h);
                newTc.SetAttributeValue("header", 0);
                newTr.Add(newTc);
            }

            if (clampedR < trList.Count)
                trList[clampedR].AddBeforeSelf(newTr);
            else
                tblEl.Add(newTr);

            tblEl.SetAttributeValue("rowCnt", trList.Count + 1);
        }

        private static void XmlInsertTableColumnAt(XElement tblEl, int insertC)
        {
            var trList = tblEl.Elements(HpNs + "tr").ToList();
            if (trList.Count == 0) return;
            int colCnt = Math.Max(1, ReadIntAttr(tblEl, "colCnt", 1));
            HwpSecurity.ValidateTableDimensions(trList.Count, colCnt + 1);
            int clampedC = Math.Max(0, Math.Min(colCnt, insertC));

            var coveredRows = new HashSet<int>();
            foreach (var tc in tblEl.Elements(HpNs + "tr").Elements(HpNs + "tc"))
            {
                var addr = tc.Element(HpNs + "cellAddr");
                var span = tc.Element(HpNs + "cellSpan");
                int ra = ReadIntAttr(addr, "rowAddr", 0);
                int ca = ReadIntAttr(addr, "colAddr", 0);
                int rs = Math.Max(1, Math.Min(HwpSecurity.MaxTableRows, ReadIntAttr(span, "rowSpan", 1)));
                int cs = Math.Max(1, Math.Min(HwpSecurity.MaxTableCols, ReadIntAttr(span, "colSpan", 1)));

                if (ca >= clampedC)
                {
                    if (addr != null) addr.SetAttributeValue("colAddr", ca + 1);
                }
                else if (ca + cs > clampedC)
                {
                    if (span != null) span.SetAttributeValue("colSpan", cs + 1);
                    for (int r = ra; r < Math.Min(trList.Count, ra + rs); r++) coveredRows.Add(r);
                }
            }

            var fallbackTc = tblEl.Descendants(HpNs + "tc").FirstOrDefault();
            for (int r = 0; r < trList.Count; r++)
            {
                if (coveredRows.Contains(r) || fallbackTc == null) continue;
                var trEl = trList[r];
                var protoTc = trEl.Elements(HpNs + "tc")
                    .LastOrDefault(t => ReadIntAttr(t.Element(HpNs + "cellAddr"), "colAddr", 0) < clampedC)
                    ?? trEl.Elements(HpNs + "tc").FirstOrDefault()
                    ?? fallbackTc;
                int w = ReadIntAttr(protoTc.Element(HpNs + "cellSz"), "width", 5000);
                int h = ReadIntAttr(protoTc.Element(HpNs + "cellSz"), "height", 1100);
                var newTc = CloneEmptyCellFromTemplate(protoTc, r, clampedC, w, h);
                InsertTcSortedByColAddr(trEl, newTc, clampedC);
            }

            tblEl.SetAttributeValue("colCnt", colCnt + 1);
        }
    }
}
