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
    public sealed class HwpContentLossException : InvalidOperationException
    {
        public HwpContentLossException(string message)
            : base(message)
        {
        }
    }

    public partial class StandaloneHwpDocument
    {
        private static readonly XNamespace HpNs = "http://www.hancom.co.kr/hwpml/2011/paragraph";
        private static readonly XNamespace HsNs = "http://www.hancom.co.kr/hwpml/2011/section";
        private static readonly XNamespace HcNs = "http://www.hancom.co.kr/hwpml/2011/core";
        private static readonly XNamespace HhNs = "http://www.hancom.co.kr/hwpml/2011/head";

        private static readonly HashSet<string> UnmodeledHwpxElementNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "hp:rect", "hp:drawText", "hp:pic", "hc:img", "hp:equation",
            "hp:line", "hp:ellipse", "hp:arc", "hp:polygon", "hp:curve",
            "hp:connectLine", "hp:container", "hp:ole", "hp:chart", "hp:video",
            "hp:dutmal", "hp:compose", "hp:bookmark", "hp:textart"
        };

        public bool AllowContentLoss { get; set; }

        private XDocument _hwpxHeaderDoc;
        private readonly SortedDictionary<int, XDocument> _hwpxSectionDocs = new SortedDictionary<int, XDocument>();
        private readonly Dictionary<string, int> _loadedHwpxElementCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        // HWP 5.0 records that carry document content the model cannot represent (objects, notes, fields): saving blocks.
        private readonly Dictionary<string, int> _unmodeledHwp5RecordCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        // HWP 5.0 records that only carry formatting the model simplifies (char shapes, section/column definitions): saving warns.
        private readonly Dictionary<string, int> _simplifiedHwp5RecordCounts = new Dictionary<string, int>(StringComparer.Ordinal);

        [ThreadStatic] private static List<string> _saveWarnings;

        /// <summary>Warnings produced by saves on this thread since the last call; the list is cleared.</summary>
        public static List<string> TakeSaveWarnings()
        {
            var w = _saveWarnings ?? new List<string>();
            _saveWarnings = null;
            return w;
        }

        private static void AddSaveWarning(string message)
        {
            if (_saveWarnings == null) _saveWarnings = new List<string>();
            if (!_saveWarnings.Contains(message)) _saveWarnings.Add(message);
        }
        private uint _nextHwpxParaId = 1000001;
        private string _hwpxBindingMismatchReason;
        private bool _loadedFromHwp5PreviewFallback;
        private bool _hasSyntheticEmptyFallback;

        public bool HasLosslessHwpxDom
        {
            get { return _hwpxHeaderDoc != null && _hwpxSectionDocs.Count > 0; }
        }

        private void ResetLosslessState()
        {
            _hwpxHeaderDoc = null;
            _hwpxSectionDocs.Clear();
            _loadedHwpxElementCounts.Clear();
            _unmodeledHwp5RecordCounts.Clear();
            _simplifiedHwp5RecordCounts.Clear();
            _nextHwpxParaId = 1000001;
            _hwpxBindingMismatchReason = null;
            _loadedFromHwp5PreviewFallback = false;
            _hasSyntheticEmptyFallback = false;
        }

        private uint NextHwpxParaId()
        {
            return _nextHwpxParaId++;
        }

        private void InitLosslessHwpxDom(string headerXml, SortedDictionary<int, string> sectionXmls, List<int> sectionBlockStarts, SortedDictionary<int, XDocument> parsedSections = null)
        {
            _hwpxHeaderDoc = null;
            _hwpxSectionDocs.Clear();
            _loadedHwpxElementCounts.Clear();
            _hwpxBindingMismatchReason = null;

            if (string.IsNullOrEmpty(headerXml) || sectionXmls == null || sectionXmls.Count == 0)
                return;

            _hwpxHeaderDoc = HwpSecurity.ParseXml(headerXml, LoadOptions.PreserveWhitespace);

            int idx = 0;
            _hwpxFieldSeq = 0;
            _usedFieldIds.Clear();
            _usedFieldUids.Clear();
            foreach (var kv in sectionXmls)
            {
                XDocument secDoc;
                if (parsedSections == null || !parsedSections.TryGetValue(kv.Key, out secDoc) || secDoc == null)
                {
                    secDoc = HwpSecurity.ParseXml(kv.Value, LoadOptions.PreserveWhitespace);
                    VerifyMaxNestingDepth(secDoc.Root);
                }
                _hwpxSectionDocs[kv.Key] = secDoc;
                int startBlockIdx = (sectionBlockStarts != null && idx < sectionBlockStarts.Count) ? sectionBlockStarts[idx] : 0;
                int endBlockIdx = (sectionBlockStarts != null && idx + 1 < sectionBlockStarts.Count) ? sectionBlockStarts[idx + 1] : Blocks.Count;
                BindHwpxSectionElements(secDoc, startBlockIdx, endBlockIdx);

                foreach (var fb in secDoc.Descendants(HpNs + "fieldBegin"))
                {
                    int fidAttr = ReadIntAttr(fb, "id", 0);
                    if (fidAttr > 0) _usedFieldIds.Add(fidAttr);
                    int fuidAttr = ReadIntAttr(fb, "fieldid", 0);
                    if (fuidAttr > 0) _usedFieldUids.Add(fuidAttr);
                }
                idx++;
            }

            CountSectionElementsInto(_hwpxSectionDocs.Values, _loadedHwpxElementCounts);
        }

        private static void VerifyMaxNestingDepth(XElement root)
        {
            if (root == null) return;
            var stack = new Stack<KeyValuePair<XElement, int>>();
            // Pack xmlDepth in low 16 bits, object nesting depth in high 16 bits
            stack.Push(new KeyValuePair<XElement, int>(root, 0));
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                XElement el = cur.Key;
                int xmlDepth = cur.Value & 0xFFFF;
                int objDepth = (cur.Value >> 16) & 0xFFFF;
                if (xmlDepth > HwpSecurity.MaxXmlDepth || objDepth > HwpSecurity.MaxNestingDepth)
                    throw new InvalidDataException("Document XML nesting exceeds maximum allowed depth.");
                string local = el.Name.LocalName;
                bool isNestedObj = local == "tbl" || local == "container" || local == "footNote" || local == "endNote" || local == "rect" ||
                                   local.Equals("TABLE", StringComparison.OrdinalIgnoreCase);
                int nextObj = objDepth + (isNestedObj ? 1 : 0);
                int packed = (nextObj << 16) | (xmlDepth + 1);
                foreach (var child in el.Elements())
                    stack.Push(new KeyValuePair<XElement, int>(child, packed));
            }
        }

        private void BindFallbackEmptyParagraphIfNeeded()
        {
            if (!HasLosslessHwpxDom || Blocks.Count != 1 || Blocks[0].Kind != StandaloneBlockKind.Paragraph || Blocks[0].SourceElement != null)
                return;
            var firstP = _hwpxSectionDocs.Values.First().Root.Elements(HpNs + "p")
                .FirstOrDefault(p => !p.Elements(HpNs + "run").Elements(HpNs + "tbl").Any());
            Blocks[0].SourceElement = firstP;
            _hasSyntheticEmptyFallback = (firstP == null);
        }

        private void BindHwpxSectionElements(XDocument secDoc, int startBlockIdx, int endBlockIdx)
        {
            if (secDoc == null || secDoc.Root == null) return;
            var slice = Blocks.Skip(startBlockIdx).Take(Math.Max(0, endBlockIdx - startBlockIdx)).ToList();
            var tblBlocks = new Queue<StandaloneDocBlock>(slice.Where(b => b.Kind == StandaloneBlockKind.Table));
            var nonTblBlocks = new Queue<StandaloneDocBlock>(slice.Where(b => b.Kind == StandaloneBlockKind.Paragraph || b.Kind == StandaloneBlockKind.Image));
            int modelTblCount = tblBlocks.Count;
            int modelNonTblCount = nonTblBlocks.Count;
            int xmlTblCount = 0;
            int xmlNonTblCount = 0;

            foreach (var pEl in secDoc.Root.Elements(HpNs + "p"))
            {
                var tblEls = pEl.Elements(HpNs + "run").Elements(HpNs + "tbl").ToList();
                if (tblEls.Count > 0)
                {
                    foreach (var tblEl in tblEls)
                    {
                        int declaredRows = ReadIntAttr(tblEl, "rowCnt", 0);
                        int trCount = tblEl.Elements(HpNs + "tr").Count();
                        if (Math.Max(declaredRows, trCount) > 0)
                        {
                            xmlTblCount++;
                            if (tblBlocks.Count > 0)
                            {
                                var tb = tblBlocks.Dequeue();
                                tb.SourceElement = tblEl;
                                BindHwpxTableCells(tb, tblEl);
                            }
                        }
                    }
                    continue;
                }

                if (IsBindableHwpxParagraph(pEl))
                {
                    xmlNonTblCount++;
                    if (nonTblBlocks.Count > 0)
                    {
                        var pb = nonTblBlocks.Dequeue();
                        pb.SourceElement = pEl;
                    }
                }
            }

            if (xmlTblCount != modelTblCount || xmlNonTblCount != modelNonTblCount || tblBlocks.Count > 0 || nonTblBlocks.Count > 0)
            {
                _hwpxBindingMismatchReason = string.Format(CultureInfo.InvariantCulture,
                    "HWPX section XML does not match parsed model blocks (tables: model {0} vs xml {1}; paragraphs: model {2} vs xml {3}).",
                    modelTblCount, xmlTblCount, modelNonTblCount, xmlNonTblCount);
            }
        }

        private void BindHwpxTableCells(StandaloneDocBlock tb, XElement tblEl)
        {
            if (tb == null || tblEl == null) return;
            tb.EnsureCellGrid();
            int rCount = tb.CellGrid.Count;
            int cCount = rCount > 0 ? tb.CellGrid[0].Count : 0;
            for (int r = 0; r < rCount; r++)
                for (int c = 0; c < cCount; c++)
                    tb.CellGrid[r][c].SourceTcElement = null;

            int rIdx = 0;
            foreach (var trEl in tblEl.Elements(HpNs + "tr"))
            {
                int cFallback = 0;
                foreach (var tcEl in trEl.Elements(HpNs + "tc"))
                {
                    int targetR = rIdx;
                    int targetC = cFallback;
                    var addrEl = tcEl.Element(HpNs + "cellAddr");
                    if (addrEl != null)
                    {
                        targetC = ReadIntAttr(addrEl, "colAddr", targetC);
                        targetR = ReadIntAttr(addrEl, "rowAddr", targetR);
                    }
                    else
                    {
                        while (targetR < rCount && targetC < cCount && tb.CellGrid[targetR][targetC].IsMergedHidden)
                            targetC++;
                    }
                    int colSpan = 1;
                    var spanEl = tcEl.Element(HpNs + "cellSpan");
                    if (spanEl != null)
                        colSpan = Math.Max(1, Math.Min(HwpSecurity.MaxTableCols, ReadIntAttr(spanEl, "colSpan", 1)));

                    if (targetR >= 0 && targetR < rCount && targetC >= 0 && targetC < cCount)
                    {
                        tb.CellGrid[targetR][targetC].SourceTcElement = tcEl;
                    }
                    cFallback = targetC + colSpan;
                }
                rIdx++;
            }
        }

        private static string FindDirectCommentPayload(XElement root, string prefix)
        {
            if (root == null) return null;
            var stack = new Stack<XElement>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                var children = new List<XElement>();
                foreach (var node in cur.Nodes())
                {
                    if (node is XComment xc)
                    {
                        string val = (xc.Value ?? "").TrimStart();
                        if (val.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                            return val.Substring(prefix.Length);
                    }
                    else if (node is XElement child)
                    {
                        string local = child.Name.LocalName;
                        if (local == "tbl" || local == "header" || local == "footer" || local == "footNote" || local == "endNote" ||
                            local == "rect" || local == "ctrl" || local == "pic" || local == "container" || local == "ellipse" ||
                            local == "arc" || local == "polygon" || local == "curve" || local == "line" || local == "connectLine" ||
                            local == "drawText" || local == "textart")
                            continue;
                        children.Add(child);
                    }
                }
                for (int i = children.Count - 1; i >= 0; i--)
                    stack.Push(children[i]);
            }
            return null;
        }

        private static bool HasDirectBodyRectBox(XElement pEl)
        {
            if (pEl == null) return false;
            foreach (var runEl in pEl.Elements(HpNs + "run"))
            {
                foreach (var child in runEl.Elements())
                {
                    if (child.Name == HpNs + "ctrl" || child.Name == HpNs + "tbl") continue;
                    if (child.DescendantsAndSelf(HpNs + "rect").Any()) return true;
                }
            }
            return false;
        }

        private static bool HasDirectClickHereField(XElement pEl)
        {
            if (pEl == null) return false;
            foreach (var runEl in pEl.Elements(HpNs + "run"))
            {
                foreach (var ctrlEl in runEl.Elements(HpNs + "ctrl"))
                {
                    foreach (var fb in ctrlEl.Elements(HpNs + "fieldBegin"))
                    {
                        if (string.Equals(ReadStrAttr(fb, "type", ""), "CLICK_HERE", StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
            }
            return false;
        }

        private static bool IsBindableHwpxParagraph(XElement pEl)
        {
            if (pEl == null) return false;
            string imgMeta = FindDirectCommentPayload(pEl, "hwpimg:");
            if (imgMeta != null && ParseHwpxImageCommentBlock(imgMeta) != null)
                return true;
            bool hasSigMeta = FindDirectCommentPayload(pEl, "hwpsign:") != null;
            bool hasRectBox = HasDirectBodyRectBox(pEl);
            bool pageBrk = ReadIntAttr(pEl, "pageBreak", 0) == 1;
            bool hasFields = HasDirectClickHereField(pEl);
            string text = ExtractDirectParagraphText(pEl);
            return !string.IsNullOrEmpty(text) || pageBrk || hasSigMeta || hasRectBox || hasFields;
        }

        private static string ExtractDirectParagraphText(XElement pEl)
        {
            var sb = new StringBuilder();
            foreach (var runEl in pEl.Elements(HpNs + "run"))
            {
                foreach (var tEl in runEl.Elements(HpNs + "t"))
                {
                    sb.Append(DecodeHwpxTElement(tEl));
                }
            }
            return Regex.Replace(sb.ToString(), @"\s*\[(?:각주|미주):\d+\]", "", RegexOptions.None, HwpSecurity.RegexTimeout);
        }

        private static string DecodeHwpxTElement(XElement tEl)
        {
            if (tEl == null) return "";
            var sb = new StringBuilder();
            foreach (var node in tEl.Nodes())
            {
                if (node is XText xt)
                {
                    sb.Append(NormalizeHwpPuaChars(xt.Value));
                }
                else if (node is XElement xe)
                {
                    string local = xe.Name.LocalName;
                    if (local.Equals("lineBreak", StringComparison.OrdinalIgnoreCase))
                        sb.Append('\n');
                    else if (local.Equals("tab", StringComparison.OrdinalIgnoreCase))
                        sb.Append('\t');
                }
            }
            return sb.ToString();
        }

        private static XElement CreateTextElementWithLineBreaks(string text)
        {
            var tEl = new XElement(HpNs + "t");
            if (string.IsNullOrEmpty(text))
                return tEl;
            string clean = HwpSecurity.StripInvalidXmlChars(text);
            string norm = clean.Replace("\r\n", "\n").Replace("\r", "\n");
            string[] lines = norm.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (i > 0)
                    tEl.Add(new XElement(HpNs + "lineBreak"));
                if (lines[i].Length > 0)
                    tEl.Add(new XText(lines[i]));
            }
            return tEl;
        }

        private static int ReadIntAttr(XElement el, string attrName, int defVal)
        {
            if (el == null) return defVal;
            var attr = el.Attribute(attrName);
            int v;
            return (attr != null && int.TryParse(attr.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) ? v : defVal;
        }

        private static string ReadStrAttr(XElement el, string attrName, string defVal)
        {
            if (el == null) return defVal;
            var attr = el.Attribute(attrName);
            return attr != null ? attr.Value : defVal;
        }

        private static string ClassifyHwpxElementTag(XName name)
        {
            string uri = name.NamespaceName ?? "";
            string local = name.LocalName;
            if (uri.IndexOf("paragraph", StringComparison.OrdinalIgnoreCase) >= 0) return "hp:" + local;
            if (uri.IndexOf("section", StringComparison.OrdinalIgnoreCase) >= 0) return "hs:" + local;
            if (uri.IndexOf("head", StringComparison.OrdinalIgnoreCase) >= 0) return "hh:" + local;
            if (uri.IndexOf("core", StringComparison.OrdinalIgnoreCase) >= 0) return "hc:" + local;
            return local;
        }

        private static void CountSectionElementsInto(IEnumerable<XDocument> docs, Dictionary<string, int> target)
        {
            target.Clear();
            foreach (var doc in docs)
            {
                if (doc == null || doc.Root == null) continue;
                foreach (var el in doc.Root.DescendantsAndSelf())
                {
                    string tag = ClassifyHwpxElementTag(el.Name);
                    if (tag == "hp:linesegarray" || tag == "hp:lineseg") continue;
                    int cur;
                    target.TryGetValue(tag, out cur);
                    target[tag] = cur + 1;
                }
            }
        }

        // Control ids (CTRL_HEADER) that only describe layout or numbering; any other control is treated as content.
        private static readonly HashSet<string> FormattingHwp5CtrlIds = new HashSet<string>(StringComparer.Ordinal)
        {
            "secd", "cold", "pghd", "pgct", "pgnp", "nwno", "atno", "idxm"
        };

        // Record tags that only carry formatting or layout data (simplified on save, not content).
        private static readonly HashSet<int> FormattingHwp5Tags = new HashSet<int>
        {
            68, // PARA_CHAR_SHAPE
            70, // PARA_RANGE_TAG
            72, // LIST_HEADER (paragraph list settings of cells, headers, notes, text boxes)
            74, // FOOTNOTE_SHAPE
            75, // PAGE_BORDER_FILL
            87  // CTRL_DATA (parameter sets attached to controls)
        };

        private void RecordUnmodeledHwp5Record(int tagId, byte[] data, int pos, uint size)
        {
            // Model-supported HWP 5.0 section tags: 66 (PARA_HEADER), 67 (PARA_TEXT), 69 (PARA_LINE_SEG layout cache), 73 (PAGE_DEF), 77 (TABLE)
            if (tagId == 66 || tagId == 67 || tagId == 69 || tagId == 73 || tagId == 77)
                return;
            string name = GetHwp5RecordTagName(tagId);
            bool formatting = FormattingHwp5Tags.Contains(tagId);
            if (tagId == 71 && size >= 4 && data != null && pos + 4 <= data.Length)
            {
                string ctrlId = ReadHwp5CtrlId(data, pos);
                if (ctrlId == "tbl ")
                    return; // tables are modeled through HWPTAG_TABLE
                formatting = FormattingHwp5CtrlIds.Contains(ctrlId);
                name = "HWPTAG_CTRL_HEADER(" + ctrlId.Trim() + ")";
            }
            var target = formatting ? _simplifiedHwp5RecordCounts : _unmodeledHwp5RecordCounts;
            int cur;
            target.TryGetValue(name, out cur);
            target[name] = cur + 1;
        }

        private static string ReadHwp5CtrlId(byte[] data, int pos)
        {
            // The control id is a FOURCC stored as a little-endian UINT32, so its characters are reversed in the bytes.
            var chars = new char[4];
            for (int k = 0; k < 4; k++)
            {
                byte b = data[pos + 3 - k];
                chars[k] = (b >= 0x20 && b < 0x7F) ? (char)b : '?';
            }
            return new string(chars);
        }

        private static string GetHwp5RecordTagName(int tagId)
        {
            switch (tagId)
            {
                case 68: return "HWPTAG_PARA_CHAR_SHAPE";
                case 70: return "HWPTAG_PARA_RANGE_TAG";
                case 71: return "HWPTAG_CTRL_HEADER";
                case 72: return "HWPTAG_LIST_HEADER";
                case 74: return "HWPTAG_FOOTNOTE_SHAPE";
                case 75: return "HWPTAG_PAGE_BORDER_FILL";
                case 76: return "HWPTAG_SHAPE_COMPONENT";
                case 78: return "HWPTAG_SHAPE_COMPONENT_LINE";
                case 79: return "HWPTAG_SHAPE_COMPONENT_RECTANGLE";
                case 80: return "HWPTAG_SHAPE_COMPONENT_ELLIPSE";
                case 81: return "HWPTAG_SHAPE_COMPONENT_ARC";
                case 82: return "HWPTAG_SHAPE_COMPONENT_POLYGON";
                case 83: return "HWPTAG_SHAPE_COMPONENT_CURVE";
                case 84: return "HWPTAG_SHAPE_COMPONENT_OLE";
                case 85: return "HWPTAG_SHAPE_COMPONENT_PICTURE";
                case 86: return "HWPTAG_SHAPE_COMPONENT_CONTAINER";
                case 87: return "HWPTAG_CTRL_DATA";
                case 88: return "HWPTAG_EQEDIT";
                case 90: return "HWPTAG_SHAPE_COMPONENT_TEXTART";
                case 91: return "HWPTAG_FORM_OBJECT";
                case 92: return "HWPTAG_MEMO_SHAPE";
                case 93: return "HWPTAG_MEMO_LIST";
                case 95: return "HWPTAG_CHART_DATA";
                case 96: return "HWPTAG_VIDEO_DATA";
                case 99: return "HWPTAG_SHAPE_COMPONENT_UNKNOWN";
                default: return "HWPTAG_" + tagId.ToString(CultureInfo.InvariantCulture);
            }
        }

        private void EnsureNoContentLossForModelSave(string targetFormatLabel)
        {
            if (_loadedFromHwp5PreviewFallback)
            {
                throw new InvalidDataException("Cannot save a .hwp document loaded from its PrvText preview fallback only.");
            }
            var losses = new List<string>();
            foreach (var kv in _loadedHwpxElementCounts.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                if (UnmodeledHwpxElementNames.Contains(kv.Key) && kv.Value > 0)
                    losses.Add(kv.Key + ": " + kv.Value.ToString(CultureInfo.InvariantCulture));
            }
            foreach (var kv in _unmodeledHwp5RecordCounts.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                if (kv.Value > 0)
                    losses.Add(kv.Key + ": " + kv.Value.ToString(CultureInfo.InvariantCulture));
            }

            var simplified = _simplifiedHwp5RecordCounts.OrderBy(k => k.Key, StringComparer.Ordinal)
                .Where(k => k.Value > 0)
                .Select(k => k.Key + ": " + k.Value.ToString(CultureInfo.InvariantCulture)).ToArray();

            if (losses.Count > 0 && !AllowContentLoss)
            {
                throw new HwpContentLossException(string.Format(CultureInfo.InvariantCulture,
                    "Saving to {0} would lose unmodeled document content ({1}). Pass --force to overwrite anyway.",
                    targetFormatLabel, string.Join(", ", losses.ToArray())));
            }
            if (losses.Count > 0)
            {
                AddSaveWarning(string.Format(CultureInfo.InvariantCulture,
                    "W_CONTENT_DROPPED: --force saved {0} without unmodeled content ({1}).",
                    targetFormatLabel, string.Join(", ", losses.ToArray())));
            }
            if (simplified.Length > 0)
            {
                AddSaveWarning(string.Format(CultureInfo.InvariantCulture,
                    "W_FORMAT_SIMPLIFIED: saved {0} with simplified formatting; these source records were not kept ({1}).",
                    targetFormatLabel, string.Join(", ", simplified)));
            }
        }

        private void VerifyNoUnmodeledHwpxElementLoss()
        {
            if (AllowContentLoss || !HasLosslessHwpxDom)
                return;

            var currentCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            CountSectionElementsInto(_hwpxSectionDocs.Values, currentCounts);

            var losses = new List<string>();
            foreach (var kv in _loadedHwpxElementCounts.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                if (!UnmodeledHwpxElementNames.Contains(kv.Key))
                    continue;
                int after;
                currentCounts.TryGetValue(kv.Key, out after);
                if (after < kv.Value)
                {
                    losses.Add(string.Format(CultureInfo.InvariantCulture, "{0}: {1} -> {2} (-{3})",
                        kv.Key, kv.Value, after, kv.Value - after));
                }
            }

            if (losses.Count > 0)
            {
                throw new HwpContentLossException(string.Format(CultureInfo.InvariantCulture,
                    "Saving would lose unmodeled HWPX elements ({0}). Pass --force to overwrite anyway.",
                    string.Join(", ", losses.ToArray())));
            }
        }

        private bool TryGetLosslessHwpxStrings(out string headerXml, out SortedDictionary<int, string> sectionXmls)
        {
            headerXml = null;
            sectionXmls = null;
            if (!HasLosslessHwpxDom)
            {
                EnsureNoContentLossForModelSave(".hwpx");
                return false;
            }
            if (!string.IsNullOrEmpty(_hwpxBindingMismatchReason))
                throw new InvalidDataException(_hwpxBindingMismatchReason);
            for (int i = 0; i < Blocks.Count; i++)
            {
                var b = Blocks[i];
                if (b.Kind != StandaloneBlockKind.PageBreak && b.SourceElement == null)
                {
                    if (_hasSyntheticEmptyFallback && Blocks.Count == 1 && b.Kind == StandaloneBlockKind.Paragraph && string.IsNullOrEmpty(b.Text))
                        continue;
                    throw new InvalidDataException(string.Format(CultureInfo.InvariantCulture,
                        "Model block {0} ({1}) is not bound to HWPX section XML; refusing to save.", i, b.Kind));
                }
            }
            if (_unmodeledHwp5RecordCounts.Count > 0 || _simplifiedHwp5RecordCounts.Count > 0)
            {
                EnsureNoContentLossForModelSave(".hwpx");
            }
            VerifyNoUnmodeledHwpxElementLoss();

            headerXml = SerializeHwpxXDocument(_hwpxHeaderDoc);
            sectionXmls = new SortedDictionary<int, string>();
            foreach (var kv in _hwpxSectionDocs)
            {
                sectionXmls[kv.Key] = SerializeHwpxXDocument(kv.Value);
            }
            return true;
        }

        private static string SerializeHwpxXDocument(XDocument doc)
        {
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\" ?>");
            using (var sw = new StringWriter(sb, CultureInfo.InvariantCulture))
            {
                var settings = new XmlWriterSettings
                {
                    OmitXmlDeclaration = true,
                    Indent = false,
                    NewLineHandling = NewLineHandling.None
                };
                using (var xw = XmlWriter.Create(sw, settings))
                {
                    doc.Root.WriteTo(xw);
                }
            }
            return Regex.Replace(sb.ToString(), @"(<[A-Za-z0-9_:]+(?:\s+[A-Za-z0-9_:-]+=""[^""]*"")*)\s+/>", "$1/>", RegexOptions.None, HwpSecurity.RegexTimeout);
        }

        // ==================== header.xml Appenders (Font, BorderFill, CharPr, ParaPr) ====================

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

        // ==================== section*.xml Lossless Mutators ====================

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

        // ==================== Table Lossless Mutators ====================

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

        // ==================== Click-Here Field Lossless Mutators ====================

        private void CreateFieldCtrlElements(string name, string direction, string help, string value, out XElement beginCtrl, out XElement valT, out XElement endCtrl)
        {
            string val = value ?? "";
            int id, fid;
            NextFieldIds(out id, out fid);
            string dir = direction ?? "";
            string hlp = help ?? "";
            string rest = "Direction:wstring:" + dir.Length + ":" + dir + " HelpState:wstring:" + hlp.Length + ":" + hlp + " ";
            string command = "Clickhere:set:" + rest.Length + ":" + rest + " ";

            beginCtrl = new XElement(HpNs + "ctrl",
                new XElement(HpNs + "fieldBegin",
                    new XAttribute("id", id),
                    new XAttribute("type", "CLICK_HERE"),
                    new XAttribute("name", name ?? ""),
                    new XAttribute("editable", 1),
                    new XAttribute("dirty", val.Length > 0 ? 1 : 0),
                    new XAttribute("zorder", -1),
                    new XAttribute("fieldid", fid),
                    new XAttribute("metaTag", ""),
                    new XElement(HpNs + "parameters",
                        new XAttribute("cnt", 4),
                        new XAttribute("name", ""),
                        new XElement(HpNs + "integerParam", new XAttribute("name", "Prop"), "9"),
                        new XElement(HpNs + "stringParam", new XAttribute("name", "Command"), new XAttribute(XNamespace.Xml + "space", "preserve"), command),
                        new XElement(HpNs + "stringParam", new XAttribute("name", "Direction"), dir),
                        new XElement(HpNs + "stringParam", new XAttribute("name", "HelpState"), hlp))));

            valT = val.Length > 0 ? CreateTextElementWithLineBreaks(val) : null;

            endCtrl = new XElement(HpNs + "ctrl",
                new XElement(HpNs + "fieldEnd",
                    new XAttribute("beginIDRef", id),
                    new XAttribute("fieldid", fid)));
        }

        public void XmlPlaceFieldInParagraph(StandaloneDocBlock para, string match, string name, string direction, string help, string value)
        {
            if (!HasLosslessHwpxDom || para == null || para.SourceElement == null) return;
            PlaceFieldInParagraphElement(para.SourceElement, match, name, direction, help, value);
        }

        public void XmlPlaceFieldInCell(StandaloneTableCell cell, string match, string name, string direction, string help, string value)
        {
            if (!HasLosslessHwpxDom || cell == null || cell.SourceTcElement == null) return;
            var subList = cell.SourceTcElement.Element(HpNs + "subList");
            if (subList == null) return;

            if (string.IsNullOrEmpty(match))
            {
                SetSubListPlainTextPreservingObjects(subList, "");
                var firstP = subList.Elements(HpNs + "p").FirstOrDefault();
                if (firstP != null)
                {
                    var runEl = firstP.Elements(HpNs + "run").FirstOrDefault();
                    if (runEl != null)
                    {
                        runEl.Elements(HpNs + "t").Remove();
                        XElement beginCtrl, valT, endCtrl;
                        CreateFieldCtrlElements(name, direction, help, value, out beginCtrl, out valT, out endCtrl);
                        runEl.Add(beginCtrl);
                        if (valT != null) runEl.Add(valT);
                        runEl.Add(endCtrl);
                    }
                    firstP.Element(HpNs + "linesegarray")?.Remove();
                }
                return;
            }

            foreach (var pEl in subList.Elements(HpNs + "p"))
            {
                if (PlaceFieldInParagraphElement(pEl, match, name, direction, help, value))
                    return;
            }
        }

        private bool PlaceFieldInParagraphElement(XElement pEl, string match, string name, string direction, string help, string value)
        {
            if (pEl == null) return false;
            XElement beginCtrl, valT, endCtrl;

            if (string.IsNullOrEmpty(match))
            {
                CreateFieldCtrlElements(name, direction, help, value, out beginCtrl, out valT, out endCtrl);
                var runEl = pEl.Elements(HpNs + "run").LastOrDefault();
                if (runEl == null)
                {
                    runEl = new XElement(HpNs + "run", new XAttribute("charPrIDRef", 0));
                    pEl.Add(runEl);
                }
                runEl.Add(beginCtrl);
                if (valT != null) runEl.Add(valT);
                runEl.Add(endCtrl);
                pEl.Element(HpNs + "linesegarray")?.Remove();
                return true;
            }

            foreach (var runEl in pEl.Elements(HpNs + "run"))
            {
                foreach (var tEl in runEl.Elements(HpNs + "t").ToList())
                {
                    string decoded = DecodeHwpxTElement(tEl);
                    int idx = decoded.IndexOf(match, StringComparison.Ordinal);
                    if (idx >= 0)
                    {
                        string before = decoded.Substring(0, idx);
                        string after = decoded.Substring(idx + match.Length);
                        CreateFieldCtrlElements(name, direction, help, value, out beginCtrl, out valT, out endCtrl);

                        if (before.Length > 0)
                            tEl.AddBeforeSelf(CreateTextElementWithLineBreaks(before));
                        tEl.AddBeforeSelf(beginCtrl);
                        if (valT != null)
                            tEl.AddBeforeSelf(valT);
                        tEl.AddBeforeSelf(endCtrl);
                        if (after.Length > 0)
                            tEl.AddBeforeSelf(CreateTextElementWithLineBreaks(after));
                        tEl.Remove();
                        pEl.Element(HpNs + "linesegarray")?.Remove();
                        return true;
                    }
                }
            }
            return false;
        }

        public void XmlFillFields(List<KeyValuePair<string, string>> values)
        {
            if (!HasLosslessHwpxDom || values == null || values.Count == 0) return;

            foreach (var secDoc in _hwpxSectionDocs.Values)
            {
                if (secDoc == null || secDoc.Root == null) continue;
                var endMap = new Dictionary<string, XElement>(StringComparer.Ordinal);
                foreach (var fe in secDoc.Root.Descendants(HpNs + "fieldEnd"))
                {
                    string bRef = ReadStrAttr(fe, "beginIDRef", "");
                    if (!string.IsNullOrEmpty(bRef))
                        endMap[bRef] = fe;
                }

                foreach (var fb in secDoc.Root.Descendants(HpNs + "fieldBegin").ToList())
                {
                    if (!string.Equals(ReadStrAttr(fb, "type", ""), "CLICK_HERE", StringComparison.OrdinalIgnoreCase))
                        continue;
                    string fname = ReadStrAttr(fb, "name", "");
                    string beginId = ReadStrAttr(fb, "id", "");
                    if (string.IsNullOrEmpty(fname) || string.IsNullOrEmpty(beginId))
                        continue;

                    var matchingValues = values.Where(v => v.Key == fname).ToList();
                    if (matchingValues.Count == 0)
                        continue;

                    string rawVal = matchingValues.Last().Value ?? "";
                    bool inTable = fb.Ancestors(HpNs + "tc").Any();
                    string finalVal = inTable ? rawVal : rawVal.Replace("\n", " ");

                    fb.SetAttributeValue("dirty", finalVal.Length > 0 ? 1 : 0);

                    XElement fe;
                    if (!endMap.TryGetValue(beginId, out fe) || fe == null)
                        continue;

                    var beginCtrl = fb.Parent;
                    var endCtrl = fe.Parent;
                    if (beginCtrl != null && endCtrl != null && beginCtrl.Parent == endCtrl.Parent)
                    {
                        var between = new List<XNode>();
                        for (XNode n = beginCtrl.NextNode; n != null && n != endCtrl; n = n.NextNode)
                            between.Add(n);
                        foreach (var n in between)
                            n.Remove();

                        if (finalVal.Length > 0)
                            beginCtrl.AddAfterSelf(CreateTextElementWithLineBreaks(finalVal));

                        var pEl = beginCtrl.Ancestors(HpNs + "p").FirstOrDefault();
                        pEl?.Element(HpNs + "linesegarray")?.Remove();
                    }
                }
            }
        }
    }
}
