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
