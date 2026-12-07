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
        // HML elements that carry document content the model cannot represent (nested tables, objects, notes, fields): saving blocks.
        private readonly Dictionary<string, int> _unmodeledHmlElementCounts = new Dictionary<string, int>(StringComparer.Ordinal);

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
            _unmodeledHmlElementCounts.Clear();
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

        private void RecordUnmodeledHmlElement(string name, int count = 1)
        {
            if (string.IsNullOrEmpty(name) || count <= 0)
                return;
            int cur;
            _unmodeledHmlElementCounts.TryGetValue(name, out cur);
            _unmodeledHmlElementCounts[name] = cur + count;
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
            foreach (var kv in _unmodeledHmlElementCounts.OrderBy(k => k.Key, StringComparer.Ordinal))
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
            if (_unmodeledHwp5RecordCounts.Count > 0 || _simplifiedHwp5RecordCounts.Count > 0 || _unmodeledHmlElementCounts.Count > 0)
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
    }
}
