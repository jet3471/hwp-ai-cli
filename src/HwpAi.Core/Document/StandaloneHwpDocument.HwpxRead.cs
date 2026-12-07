using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml.Linq;
using OpenMcdf;

namespace HwpAiAssistant
{
    public partial class StandaloneHwpDocument
    {
        private class HwpxParsedCharPr
        {
            public string FontFamily = "함초롬바탕";
            public double SizePt = 10.0;
            public bool Bold;
            public bool Italic;
            public bool Underline;
            public bool Strikeout;
            public string TextColor = "#000000";
            public string ShadeColor = "none";
            public int Ratio = 100;
            public int Spacing = 0;
        }

        private class HwpxParsedParaPr
        {
            public string Alignment = "JUSTIFY";
            public double LineSpacingPercent = 160.0;
            public double LeftIndentPt = 0.0;
            public double RightIndentPt = 0.0;
            public double FirstLineIndentPt = 0.0;
            public double SpaceBeforePt = 0.0;
            public double SpaceAfterPt = 0.0;
            public int BorderFillId = 2;
        }

        private class HwpxParsedBorderFill
        {
            public string BackgroundColor = "none";
            public string LeftType = "SOLID";
            public string RightType = "SOLID";
            public string TopType = "SOLID";
            public string BottomType = "SOLID";
            public string Color = "#000000";
            // 0 left, 1 right, 2 top, 3 bottom
            public double[] Widths = { 0.12, 0.12, 0.12, 0.12 };
            public string[] Colors = { "#000000", "#000000", "#000000", "#000000" };

            public string SideType(int s) { return s == 0 ? LeftType : s == 1 ? RightType : s == 2 ? TopType : BottomType; }
        }

        private readonly Dictionary<int, HwpxParsedCharPr> _loadedCharPrs = new Dictionary<int, HwpxParsedCharPr>();
        private readonly Dictionary<int, HwpxParsedParaPr> _loadedParaPrs = new Dictionary<int, HwpxParsedParaPr>();
        private readonly Dictionary<int, string> _loadedBorderFillBgs = new Dictionary<int, string>();
        private readonly Dictionary<int, HwpxParsedBorderFill> _loadedBorderFills = new Dictionary<int, HwpxParsedBorderFill>();
        private readonly Dictionary<int, string> _loadedStyleNames = new Dictionary<int, string>();

        private const long MaxSingleArchiveEntryBytes = HwpSecurity.MaxXmlBytes;
        private const long MaxTotalArchiveBytes = HwpSecurity.MaxTotalDocumentBytes;

        private void LoadHwpx(string path)
        {
            _loadedCharPrs.Clear();
            _loadedParaPrs.Clear();
            _loadedBorderFillBgs.Clear();
            _loadedBorderFills.Clear();
            _loadedStyleNames.Clear();

            HwpxPackageContents pkg = HwpxPackageReader.Read(path, includeAllEntries: true);
            foreach (var kv in pkg.AllEntries)
                _preservedHwpxEntries[kv.Key] = kv.Value;

            string headerXml = pkg.HeaderBytes != null ? Encoding.UTF8.GetString(pkg.HeaderBytes) : null;
            var sectionXmls = new SortedDictionary<int, string>();
            foreach (var kv in pkg.Sections)
                sectionXmls[kv.Key] = Encoding.UTF8.GetString(kv.Value.Value);

            if (!string.IsNullOrEmpty(headerXml))
            {
                ParseHwpxHeaderXml(headerXml);
            }
            bool firstSec = true;
            var sectionBlockStarts = new List<int>();
            var parsedSections = new SortedDictionary<int, XDocument>();
            foreach (var kv in sectionXmls)
            {
                var secDoc = HwpSecurity.ParseXml(kv.Value, LoadOptions.PreserveWhitespace);
                VerifyMaxNestingDepth(secDoc.Root);
                parsedSections[kv.Key] = secDoc;

                if (!firstSec && Blocks.Count > 0)
                    Blocks.Add(StandaloneDocBlock.CreatePageBreak());
                sectionBlockStarts.Add(Blocks.Count);
                ParseHwpxSectionXml(kv.Value, secDoc);
                firstSec = false;
            }
            InitLosslessHwpxDom(headerXml, sectionXmls, sectionBlockStarts, parsedSections);
        }

        private void ParseHwpxHeaderXml(string hdrXml)
        {
            // 1. Parse font map from HANGUL fontface
            var fontMap = new Dictionary<int, string>();
            var mHangulFace = Regex.Match(hdrXml, @"<hh:fontface\b[^>]*lang\s*=\s*""HANGUL""[^>]*>([\s\S]*?)</hh:fontface>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
            if (mHangulFace.Success)
            {
                foreach (Match fm in Regex.Matches(mHangulFace.Groups[1].Value, @"<hh:font\b([^>]*)/?>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout))
                {
                    int fid = ReadIntAttr(fm.Groups[1].Value, "id", 0);
                    string face = ReadStrAttr(fm.Groups[1].Value, "face", "함초롬바탕");
                    fontMap[fid] = face;
                }
            }

            // 2. Parse borderFills for cell background colors and 4-side border types
            foreach (Match bfm in Regex.Matches(hdrXml, @"<(?:hh|ns\d+):borderFill\b([^>]*)>([\s\S]*?)</(?:hh|ns\d+):borderFill>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout))
            {
                int bfid = ReadIntAttr(bfm.Groups[1].Value, "id", 0);
                string bfBody = bfm.Groups[2].Value;
                var bfObj = new HwpxParsedBorderFill();

                var mLeftB = Regex.Match(bfBody, @"<(?:hh|ns\d+):leftBorder\b([^>]*)/?>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                if (mLeftB.Success) bfObj.LeftType = ReadStrAttr(mLeftB.Groups[1].Value, "type", "SOLID").ToUpperInvariant();
                var mRightB = Regex.Match(bfBody, @"<(?:hh|ns\d+):rightBorder\b([^>]*)/?>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                if (mRightB.Success) bfObj.RightType = ReadStrAttr(mRightB.Groups[1].Value, "type", "SOLID").ToUpperInvariant();
                var mTopB = Regex.Match(bfBody, @"<(?:hh|ns\d+):topBorder\b([^>]*)/?>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                if (mTopB.Success) bfObj.TopType = ReadStrAttr(mTopB.Groups[1].Value, "type", "SOLID").ToUpperInvariant();
                var mBottomB = Regex.Match(bfBody, @"<(?:hh|ns\d+):bottomBorder\b([^>]*)/?>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                if (mBottomB.Success) bfObj.BottomType = ReadStrAttr(mBottomB.Groups[1].Value, "type", "SOLID").ToUpperInvariant();
                Match[] sides = { mLeftB, mRightB, mTopB, mBottomB };
                for (int s = 0; s < 4; s++)
                {
                    if (!sides[s].Success) continue;
                    bfObj.Widths[s] = HwpBorderSpec.ParseWidthAttr(ReadStrAttr(sides[s].Groups[1].Value, "width", "0.12 mm"), 0.12);
                    bfObj.Colors[s] = ReadStrAttr(sides[s].Groups[1].Value, "color", "#000000");
                }
                bfObj.Color = bfObj.Colors[0];

                var mBrush = Regex.Match(bfBody, @"<(?:hc|ns\d+):winBrush\b([^>]*)/?>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                if (mBrush.Success)
                {
                    string fc = ReadStrAttr(mBrush.Groups[1].Value, "faceColor", "none");
                    if (!string.IsNullOrEmpty(fc) && !fc.Equals("none", StringComparison.OrdinalIgnoreCase) && !fc.Equals("#FFFFFF", StringComparison.OrdinalIgnoreCase))
                    {
                        _loadedBorderFillBgs[bfid] = fc;
                        bfObj.BackgroundColor = fc;
                    }
                }
                _loadedBorderFills[bfid] = bfObj;
            }

            // 3. Parse charProperties
            foreach (Match cpm in Regex.Matches(hdrXml, @"<(?:hh|ns\d+):charPr\b([^>]*)>([\s\S]*?)</(?:hh|ns\d+):charPr>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout))
            {
                string ca = cpm.Groups[1].Value;
                string cb = cpm.Groups[2].Value;
                int id = ReadIntAttr(ca, "id", 0);
                int heightHu = ReadIntAttr(ca, "height", 1000);
                var cp = new HwpxParsedCharPr
                {
                    SizePt = HwpUnits.HwpUnitToPt(heightHu),
                    TextColor = ReadStrAttr(ca, "textColor", "#000000"),
                    ShadeColor = ReadStrAttr(ca, "shadeColor", "none"),
                    Bold = Regex.IsMatch(cb, @"<(?:hh|ns\d+):bold\b", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout),
                    Italic = Regex.IsMatch(cb, @"<(?:hh|ns\d+):italic\b", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout),
                    Underline = Regex.IsMatch(cb, @"<(?:hh|ns\d+):underline\b[^>]*type\s*=\s*""(?!NONE)[^""]+""", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout),
                    Strikeout = Regex.IsMatch(cb, @"<(?:hh|ns\d+):strikeout\b[^>]*shape\s*=\s*""(?!NONE)[^""]+""", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout)
                };
                var mRatio = Regex.Match(cb, @"<(?:hh|ns\d+):ratio\b([^>]*)/?>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                if (mRatio.Success) cp.Ratio = ReadIntAttr(mRatio.Groups[1].Value, "hangul", 100);
                var mSpacing = Regex.Match(cb, @"<(?:hh|ns\d+):spacing\b([^>]*)/?>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                if (mSpacing.Success) cp.Spacing = ReadIntAttr(mSpacing.Groups[1].Value, "hangul", 0);

                var mFontRef = Regex.Match(cb, @"<(?:hh|ns\d+):fontRef\b([^>]*)/?>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                if (mFontRef.Success)
                {
                    int hRef = ReadIntAttr(mFontRef.Groups[1].Value, "hangul", 1);
                    string fName;
                    if (fontMap.TryGetValue(hRef, out fName)) cp.FontFamily = fName;
                    else cp.FontFamily = (hRef == 0) ? "함초롬돋움" : "함초롬바탕";
                }
                _loadedCharPrs[id] = cp;
            }

            // 4. Parse paraProperties (prefer <hp:default> inside <hp:switch> because it stores true HWPUNIT values)
            foreach (Match ppm in Regex.Matches(hdrXml, @"<(?:hh|ns\d+):paraPr\b([^>]*)>([\s\S]*?)</(?:hh|ns\d+):paraPr>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout))
            {
                string pa = ppm.Groups[1].Value;
                string pb = ppm.Groups[2].Value;
                int id = ReadIntAttr(pa, "id", 0);
                var pp = new HwpxParsedParaPr();
                var mAlign = Regex.Match(pb, @"<(?:hh|ns\d+):align\b([^>]*)/?>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                if (mAlign.Success)
                    pp.Alignment = ReadStrAttr(mAlign.Groups[1].Value, "horizontal", "JUSTIFY").ToUpperInvariant();

                string marginScope = pb;
                var mDefault = Regex.Match(pb, @"<(?:hp|hh|ns\d+):default\b[^>]*>([\s\S]*?)</(?:hp|hh|ns\d+):default>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                if (mDefault.Success) marginScope = mDefault.Groups[1].Value;

                var mLs = Regex.Match(marginScope, @"<(?:hh|ns\d+):lineSpacing\b([^>]*)/?>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                if (!mLs.Success) mLs = Regex.Match(pb, @"<(?:hh|ns\d+):lineSpacing\b([^>]*)/?>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                if (mLs.Success)
                    pp.LineSpacingPercent = ReadIntAttr(mLs.Groups[1].Value, "value", 160);

                var mIntent = Regex.Match(marginScope, @"<(?:hc|ns\d+):intent\b([^>]*)/?>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                if (mIntent.Success)
                    pp.FirstLineIndentPt = HwpUnits.HwpUnitToPt(ReadIntAttr(mIntent.Groups[1].Value, "value", 0));

                var mLeft = Regex.Match(marginScope, @"<(?:hc|ns\d+):left\b([^>]*)/?>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                if (mLeft.Success)
                    pp.LeftIndentPt = HwpUnits.HwpUnitToPt(ReadIntAttr(mLeft.Groups[1].Value, "value", 0));

                var mRight = Regex.Match(marginScope, @"<(?:hc|ns\d+):right\b([^>]*)/?>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                if (mRight.Success)
                    pp.RightIndentPt = HwpUnits.HwpUnitToPt(ReadIntAttr(mRight.Groups[1].Value, "value", 0));

                var mPrev = Regex.Match(marginScope, @"<(?:hc|ns\d+):prev\b([^>]*)/?>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                if (mPrev.Success)
                    pp.SpaceBeforePt = HwpUnits.HwpUnitToPt(ReadIntAttr(mPrev.Groups[1].Value, "value", 0));

                var mNext = Regex.Match(marginScope, @"<(?:hc|ns\d+):next\b([^>]*)/?>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                if (mNext.Success)
                    pp.SpaceAfterPt = HwpUnits.HwpUnitToPt(ReadIntAttr(mNext.Groups[1].Value, "value", 0));

                var mPBorder = Regex.Match(pb, @"<(?:hh|ns\d+):border\b([^>]*)/?>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                if (mPBorder.Success)
                    pp.BorderFillId = ReadIntAttr(mPBorder.Groups[1].Value, "borderFillIDRef", 2);

                _loadedParaPrs[id] = pp;
            }

            // 5. Parse styles so paragraphs can resolve loaded styleIDRef by name
            foreach (Match sm in Regex.Matches(hdrXml, @"<(?:hh|ns\d+):style\b([^>]*)/?>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout))
            {
                string sa = sm.Groups[1].Value;
                int sid = ReadIntAttr(sa, "id", -1);
                if (sid >= 0)
                {
                    string name = ReadStrAttr(sa, "engName", "");
                    if (string.IsNullOrEmpty(name)) name = ReadStrAttr(sa, "name", "");
                    if (!string.IsNullOrEmpty(name)) _loadedStyleNames[sid] = name;
                }
            }
        }

        private void ParseHwpxSectionXml(string xml, XDocument parsedDoc = null)
        {
            // 1. Parse <hp:pagePr> & <hp:margin>
            var mPagePr = Regex.Match(xml, @"<hp:pagePr\b([^>]*)>([\s\S]*?)</hp:pagePr>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
            if (mPagePr.Success)
            {
                string attrs = mPagePr.Groups[1].Value;
                string inner = mPagePr.Groups[2].Value;
                int w = ReadIntAttr(attrs, "width", HwpUnits.MmToHwpUnit(210.0));
                int h = ReadIntAttr(attrs, "height", HwpUnits.MmToHwpUnit(297.0));
                string land = ReadStrAttr(attrs, "landscape", "WIDELY");
                bool isLand = land.Equals("NARROWLY", StringComparison.OrdinalIgnoreCase) ||
                              land.Equals("LANDSCAPE", StringComparison.OrdinalIgnoreCase) ||
                              (w > h);
                PageSetup.IsLandscape = isLand;
                PageSetup.PaperWidthMm = HwpUnits.HwpUnitToMm(Math.Min(w, h));
                PageSetup.PaperHeightMm = HwpUnits.HwpUnitToMm(Math.Max(w, h));

                var mMarg = Regex.Match(inner, @"<hp:margin\b([^>]*)/?>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                if (mMarg.Success)
                {
                    string ma = mMarg.Groups[1].Value;
                    PageSetup.MarginTopMm = HwpUnits.HwpUnitToMm(ReadIntAttr(ma, "top", HwpUnits.MmToHwpUnit(20.0)));
                    PageSetup.MarginBottomMm = HwpUnits.HwpUnitToMm(ReadIntAttr(ma, "bottom", HwpUnits.MmToHwpUnit(15.0)));
                    PageSetup.MarginLeftMm = HwpUnits.HwpUnitToMm(ReadIntAttr(ma, "left", HwpUnits.MmToHwpUnit(30.0)));
                    PageSetup.MarginRightMm = HwpUnits.HwpUnitToMm(ReadIntAttr(ma, "right", HwpUnits.MmToHwpUnit(30.0)));
                    PageSetup.MarginHeaderMm = HwpUnits.HwpUnitToMm(ReadIntAttr(ma, "header", HwpUnits.MmToHwpUnit(15.0)));
                    PageSetup.MarginFooterMm = HwpUnits.HwpUnitToMm(ReadIntAttr(ma, "footer", HwpUnits.MmToHwpUnit(15.0)));
                    PageSetup.MarginGutterMm = HwpUnits.HwpUnitToMm(ReadIntAttr(ma, "gutter", 0));
                }
            }

            // 2. Parse <hp:colPr>
            var mColPr = Regex.Match(xml, @"<hp:colPr\b([^>]*)/?>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
            if (mColPr.Success)
            {
                string ca = mColPr.Groups[1].Value;
                PageSetup.ColumnCount = Math.Max(1, ReadIntAttr(ca, "colCount", 1));
                PageSetup.ColumnType = ReadStrAttr(ca, "type", "NEWSPAPER");
                int gap = ReadIntAttr(ca, "sameGap", 0);
                if (gap > 0) PageSetup.ColumnGapMm = HwpUnits.HwpUnitToMm(gap);
            }

            var mVis = Regex.Match(xml, @"<hp:visibility\b([^>]*)/?>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
            if (mVis.Success)
                PageSetup.HideFirstPageHeaderFooter = ReadIntAttr(mVis.Groups[1].Value, "hideFirstHeader", 0) == 1;

            // 2-1. Page border <hp:pageBorderFill type="BOTH">
            var mPbf = Regex.Match(xml, @"<hp:pageBorderFill\b([^>]*type\s*=\s*""BOTH""[^>]*)>([\s\S]*?)</hp:pageBorderFill>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
            if (mPbf.Success)
            {
                string pa = mPbf.Groups[1].Value;
                HwpxParsedBorderFill pbf;
                if (_loadedBorderFills.TryGetValue(ReadIntAttr(pa, "borderFillIDRef", 1), out pbf))
                {
                    PageSetup.PageBorderType = HwpBorderSpec.NormalizeType(pbf.LeftType) ?? "NONE";
                    PageSetup.PageBorderWidthMm = pbf.Widths[0];
                    PageSetup.PageBorderColor = pbf.Colors[0];
                    if (!string.IsNullOrEmpty(pbf.BackgroundColor) && !pbf.BackgroundColor.Equals("none", StringComparison.OrdinalIgnoreCase))
                        PageSetup.PageBackgroundColor = pbf.BackgroundColor;
                }
                PageSetup.PageBorderTextBorder = ReadStrAttr(pa, "textBorder", "PAPER").ToUpperInvariant() == "CONTENT" ? "CONTENT" : "PAPER";
                PageSetup.PageBorderHeaderInside = ReadIntAttr(pa, "headerInside", 0) == 1;
                PageSetup.PageBorderFooterInside = ReadIntAttr(pa, "footerInside", 0) == 1;
                var mOff = Regex.Match(mPbf.Groups[2].Value, @"<hp:offset\b([^>]*)/?>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                if (mOff.Success)
                    PageSetup.PageBorderOffsetMm = HwpUnits.HwpUnitToMm(ReadIntAttr(mOff.Groups[1].Value, "left", 1417));
            }

            // 3. Parse <hp:header> / <hp:footer> / <hp:pageNum>
            var mHeader = Regex.Match(xml, @"<hp:header\b[^>]*>([\s\S]*?)</hp:header>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
            if (mHeader.Success)
            {
                string hdrSeg = TakePageNumberParagraph(mHeader.Groups[1].Value, true);
                PageSetup.HeaderText = ExtractPlainTextFromXmlSegment(hdrSeg).Trim();
                var mHp = Regex.Match(hdrSeg, @"<hp:p\b([^>]*)", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                if (mHp.Success)
                {
                    int pid = ReadIntAttr(mHp.Groups[1].Value, "paraPrIDRef", -1);
                    HwpxParsedParaPr pp;
                    if (_loadedParaPrs.TryGetValue(pid, out pp))
                    {
                        PageSetup.HeaderAlign = pp.Alignment;
                        HwpxParsedBorderFill hbf;
                        PageSetup.HeaderLine = "";
                        if (pp.BorderFillId != 2 && _loadedBorderFills.TryGetValue(pp.BorderFillId, out hbf) && hbf.BottomType != "NONE")
                            PageSetup.HeaderLine = HwpBorderSpec.Format(hbf.BottomType, hbf.Widths[3], hbf.Colors[3]);
                    }
                }
            }

            var mFooter = Regex.Match(xml, @"<hp:footer\b[^>]*>([\s\S]*?)</hp:footer>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
            if (mFooter.Success)
            {
                string ftrSeg = TakePageNumberParagraph(mFooter.Groups[1].Value, false);
                PageSetup.FooterText = ExtractPlainTextFromXmlSegment(ftrSeg).Trim();
                var mFp = Regex.Match(ftrSeg, @"<hp:p\b([^>]*)", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                if (mFp.Success)
                {
                    int pid = ReadIntAttr(mFp.Groups[1].Value, "paraPrIDRef", -1);
                    HwpxParsedParaPr pp;
                    if (_loadedParaPrs.TryGetValue(pid, out pp))
                        PageSetup.FooterAlign = pp.Alignment;
                }
            }

            var mPageNum = Regex.Match(xml, @"<hp:pageNum\b([^>]*)/?>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
            if (mPageNum.Success)
            {
                string pna = mPageNum.Groups[1].Value;
                string posStr = ReadStrAttr(pna, "pos", "BOTTOM_CENTER").ToUpperInvariant();
                if (posStr.Contains("TOP_LEFT")) PageSetup.PageNumberPos = HwpPageNumberPosition.TopLeft;
                else if (posStr.Contains("TOP_CENTER")) PageSetup.PageNumberPos = HwpPageNumberPosition.TopCenter;
                else if (posStr.Contains("TOP_RIGHT")) PageSetup.PageNumberPos = HwpPageNumberPosition.TopRight;
                else if (posStr.Contains("BOTTOM_LEFT")) PageSetup.PageNumberPos = HwpPageNumberPosition.BottomLeft;
                else if (posStr.Contains("BOTTOM_RIGHT")) PageSetup.PageNumberPos = HwpPageNumberPosition.BottomRight;
                else PageSetup.PageNumberPos = HwpPageNumberPosition.BottomCenter;
                PageSetup.PageNumberFormat = ReadStrAttr(pna, "formatType", "DIGIT");
                PageSetup.PageNumberSideHyphen = !string.IsNullOrEmpty(ReadStrAttr(pna, "sideChar", "-"));
            }

            // 4. Parse <hp:footNote>
            foreach (Match fnm in Regex.Matches(xml, @"<hp:footNote\b[^>]*>([\s\S]*?)</hp:footNote>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout))
            {
                string fnTxt = ExtractPlainTextFromXmlSegment(fnm.Groups[1].Value).Trim();
                if (!string.IsNullOrEmpty(fnTxt))
                {
                    Footnotes.Add(new StandaloneFootnote
                    {
                        Number = Footnotes.Count + 1,
                        NoteType = "FOOTNOTE",
                        Text = fnTxt,
                        OwnerBlockIndex = -1
                    });
                }
            }

            XDocument secDoc = parsedDoc ?? HwpSecurity.ParseXml(xml, LoadOptions.PreserveWhitespace);
            if (parsedDoc == null && secDoc.Root != null)
                VerifyMaxNestingDepth(secDoc.Root);

            if (secDoc.Root != null)
            {
                foreach (var pEl in secDoc.Root.Elements(HpNs + "p"))
                {
                    var tblEls = pEl.Elements(HpNs + "run").Elements(HpNs + "tbl").ToList();
                    if (tblEls.Count > 0)
                    {
                        foreach (var tblEl in tblEls)
                        {
                            var tblBlock = ParseHwpxTableElement(tblEl);
                            if (tblBlock != null)
                                Blocks.Add(tblBlock);
                        }
                        continue;
                    }

                    AppendHwpxParagraphFromElement(pEl);
                }
            }

            // Assign any unlinked footnotes to the last paragraph block
            int lastParaIdx = Blocks.FindLastIndex(b => b.Kind == StandaloneBlockKind.Paragraph);
            if (lastParaIdx >= 0)
            {
                foreach (var fn in Footnotes)
                {
                    if (fn.OwnerBlockIndex < 0 || fn.OwnerBlockIndex >= Blocks.Count)
                        fn.OwnerBlockIndex = lastParaIdx;
                }
            }
        }

        private static string NormalizeHwpPuaChars(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            foreach (char ch in s)
            {
                if (ch == '\uF06D') sb.Append('○');
                else if (ch == '\uF06E' || ch == '\uF06C') sb.Append('●');
                else if (ch == '\uF0A7' || ch == '\uF075' || ch == '\uF076') sb.Append('▪');
                else if (ch == '\uF0FC') sb.Append('✓');
                else if (ch == '\uF0FE') sb.Append('☑');
                else if (ch >= '\uF000' && ch <= '\uF0FF') sb.Append('○');
                else sb.Append(ch);
            }
            return sb.ToString();
        }

        private static long ReadLongAttr(XElement el, string attrName, long defVal)
        {
            if (el == null) return defVal;
            var attr = el.Attribute(attrName);
            long v;
            return (attr != null && long.TryParse(attr.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) ? v : defVal;
        }

        private StandaloneDocBlock ParseHwpxTableElement(XElement tblEl)
        {
            if (tblEl == null) return null;
            int declaredRows = ReadIntAttr(tblEl, "rowCnt", 0);
            int declaredCols = ReadIntAttr(tblEl, "colCnt", 0);
            int tblBfId = ReadIntAttr(tblEl, "borderFillIDRef", 3);

            double tblWidthMm = 0.0;
            double tblHorzOffsetMm = 0.0;
            double tblVertOffsetMm = 0.0;
            bool tblTreatAsChar = true;
            string tblHorzAlign = "CENTER";

            var szEl = tblEl.Element(HpNs + "sz");
            if (szEl != null)
            {
                int wHu = ReadIntAttr(szEl, "width", 0);
                if (wHu > 0) tblWidthMm = HwpUnits.HwpUnitToMm(wHu);
            }
            var posEl = tblEl.Element(HpNs + "pos");
            if (posEl != null)
            {
                tblTreatAsChar = ReadIntAttr(posEl, "treatAsChar", 1) == 1;
                tblHorzAlign = ReadStrAttr(posEl, "horzAlign", "CENTER").ToUpperInvariant();
                long hOffRaw = ReadLongAttr(posEl, "horzOffset", 0);
                long vOffRaw = ReadLongAttr(posEl, "vertOffset", 0);
                int hOffSigned = unchecked((int)(uint)hOffRaw);
                int vOffSigned = unchecked((int)(uint)vOffRaw);
                tblHorzOffsetMm = HwpUnits.HwpUnitToMm(hOffSigned);
                tblVertOffsetMm = HwpUnits.HwpUnitToMm(vOffSigned);
            }

            var trEls = tblEl.Elements(HpNs + "tr").ToList();
            if (declaredRows < 0 || declaredCols < 0)
                throw new InvalidDataException("HWPX table dimensions cannot be negative.");
            int rCount = Math.Max(declaredRows, trEls.Count);
            if (rCount <= 0) return null;

            int cCount = Math.Max(1, declaredCols);
            foreach (var trEl in trEls)
            {
                int tcCnt = trEl.Elements(HpNs + "tc").Count();
                if (tcCnt > cCount) cCount = tcCnt;
            }
            HwpSecurity.ValidateTableDimensions(rCount, cCount);

            var grid = new List<List<StandaloneTableCell>>();
            for (int r = 0; r < rCount; r++)
            {
                var row = new List<StandaloneTableCell>();
                for (int c = 0; c < cCount; c++)
                {
                    var cell = new StandaloneTableCell();
                    row.Add(cell);
                }
                grid.Add(row);
            }

            bool firstRowHeader = true;
            int rIdx = 0;
            foreach (var trEl in trEls)
            {
                int cFallback = 0;
                foreach (var tcEl in trEl.Elements(HpNs + "tc"))
                {
                    var subListEl = tcEl.Element(HpNs + "subList");
                    string cellText = ExtractPlainTextFromCellElement(tcEl).Trim();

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
                        while (targetR >= 0 && targetR < rCount && targetC >= 0 && targetC < cCount && grid[targetR][targetC].IsMergedHidden) targetC++;
                    }

                    int colSpan = 1, rowSpan = 1;
                    var spanEl = tcEl.Element(HpNs + "cellSpan");
                    if (spanEl != null)
                    {
                        colSpan = Math.Max(1, Math.Min(HwpSecurity.MaxTableCols, ReadIntAttr(spanEl, "colSpan", 1)));
                        rowSpan = Math.Max(1, Math.Min(HwpSecurity.MaxTableRows, ReadIntAttr(spanEl, "rowSpan", 1)));
                    }

                    if (targetR >= 0 && targetR < rCount && targetC >= 0 && targetC < cCount)
                    {
                        var master = grid[targetR][targetC];
                        master.Text = cellText;
                        if (subListEl != null && HasDirectClickHereFieldInSubList(subListEl))
                        {
                            var cellFields = new List<StandaloneField>();
                            string fieldText = ParseHwpxCellTextWithFields(subListEl, cellFields);
                            if (cellFields.Count > 0)
                            {
                                master.Text = fieldText;
                                master.Fields = cellFields;
                            }
                        }
                        if (targetR == 0 && ReadIntAttr(tcEl, "header", 0) == 0) firstRowHeader = false;
                        if (subListEl != null) master.VertAlign = ReadStrAttr(subListEl, "vertAlign", "CENTER").ToUpperInvariant();
                        master.ColSpan = colSpan;
                        master.RowSpan = rowSpan;
                        master.IsMergedHidden = false;
                        master.BackgroundColor = "#FFFFFF";
                        master.Bold = ReadIntAttr(tcEl, "header", 0) == 1;

                        var cellSzEl = tcEl.Element(HpNs + "cellSz");
                        if (cellSzEl != null)
                        {
                            int cwHu = ReadIntAttr(cellSzEl, "width", 0);
                            int chHu = ReadIntAttr(cellSzEl, "height", 0);
                            if (cwHu > 0) master.WidthMm = HwpUnits.HwpUnitToMm(cwHu);
                            if (chHu > 0) master.HeightMm = HwpUnits.HwpUnitToMm(chHu);
                        }

                        int bfId = ReadIntAttr(tcEl, "borderFillIDRef", tblBfId);
                        HwpxParsedBorderFill bfInfo;
                        if (_loadedBorderFills.TryGetValue(bfId, out bfInfo))
                        {
                            bool sameSides = true;
                            for (int s = 1; s < 4; s++)
                                if (bfInfo.SideType(s) != bfInfo.SideType(0) || Math.Abs(bfInfo.Widths[s] - bfInfo.Widths[0]) > 0.001 ||
                                    !bfInfo.Colors[s].Equals(bfInfo.Colors[0], StringComparison.OrdinalIgnoreCase)) sameSides = false;
                            master.BorderType = bfInfo.SideType(0);
                            master.BorderWidthMm = bfInfo.Widths[0];
                            master.BorderColor = bfInfo.Colors[0];
                            master.ClearSideBorders();
                            if (!sameSides)
                                for (int s = 0; s < 4; s++)
                                    master.SetSideBorder(s, bfInfo.SideType(s), bfInfo.Widths[s], bfInfo.Colors[s]);
                            if (!string.IsNullOrEmpty(bfInfo.BackgroundColor) && !bfInfo.BackgroundColor.Equals("none", StringComparison.OrdinalIgnoreCase))
                                master.BackgroundColor = bfInfo.BackgroundColor;
                        }
                        else
                        {
                            string bgHex;
                            if (_loadedBorderFillBgs.TryGetValue(bfId, out bgHex))
                                master.BackgroundColor = bgHex;
                        }

                        var pContainer = subListEl ?? tcEl;
                        var firstCellP = pContainer.Elements(HpNs + "p").FirstOrDefault();
                        if (firstCellP != null)
                        {
                            int pid = ReadIntAttr(firstCellP, "paraPrIDRef", -1);
                            HwpxParsedParaPr pp;
                            if (_loadedParaPrs.TryGetValue(pid, out pp))
                                master.HorzAlign = pp.Alignment;

                            var firstCellRun = pContainer.Elements(HpNs + "p")
                                .SelectMany(p => p.Elements(HpNs + "run"))
                                .FirstOrDefault();
                            if (firstCellRun != null)
                            {
                                int cid = ReadIntAttr(firstCellRun, "charPrIDRef", -1);
                                HwpxParsedCharPr cp;
                                if (_loadedCharPrs.TryGetValue(cid, out cp))
                                {
                                    master.FontFamily = cp.FontFamily;
                                    master.FontSizePt = cp.SizePt;
                                    master.Bold = cp.Bold;
                                    master.Italic = cp.Italic;
                                    master.Underline = cp.Underline;
                                    master.TextColor = cp.TextColor;
                                }
                            }
                        }
                        foreach (var cellP in pContainer.Elements(HpNs + "p"))
                        {
                            foreach (var lsaEl in cellP.Elements(HpNs + "linesegarray"))
                            {
                                foreach (var lsEl in lsaEl.Elements(HpNs + "lineseg"))
                                {
                                    int tp = ReadIntAttr(lsEl, "textpos", -1);
                                    if (tp >= 0) master.LineSegTextPositions.Add(tp);
                                }
                            }
                        }
                        string sigMeta = FindDirectCommentPayload(tcEl, "hwpsign:");
                        if (sigMeta != null)
                            ParseHwpxSignatureMetaIntoCell(sigMeta, master);

                        if (rowSpan > 1 || colSpan > 1)
                        {
                            long rLim = Math.Min(rCount, (long)targetR + rowSpan);
                            long cLim = Math.Min(cCount, (long)targetC + colSpan);
                            for (int rr = targetR; rr < rLim; rr++)
                            {
                                for (int cc = targetC; cc < cLim; cc++)
                                {
                                    if (rr == targetR && cc == targetC) continue;
                                    grid[rr][cc].IsMergedHidden = true;
                                    grid[rr][cc].MergedMasterRow = targetR;
                                    grid[rr][cc].MergedMasterCol = targetC;
                                    grid[rr][cc].Text = "";
                                }
                            }
                        }
                    }
                    cFallback = targetC + colSpan;
                }
                rIdx++;
            }

            var block = new StandaloneDocBlock
            {
                Kind = StandaloneBlockKind.Table,
                CellGrid = grid,
                TableWidthMm = tblWidthMm,
                TableHorzOffsetMm = tblHorzOffsetMm,
                TableVertOffsetMm = tblVertOffsetMm,
                TableTreatAsChar = tblTreatAsChar,
                TableHorzAlign = tblHorzAlign,
                FirstRowIsHeader = firstRowHeader
            };
            // Reconstruct column widths and row heights from unmerged cellSz elements.
            var colW = new List<double>();
            for (int c = 0; c < cCount; c++)
            {
                var src = Enumerable.Range(0, rCount).Select(r => grid[r][c]).FirstOrDefault(x => !x.IsMergedHidden && x.ColSpan == 1 && x.WidthMm > 0);
                colW.Add(src != null ? src.WidthMm : 0);
            }
            var rowH = new List<double>();
            for (int r = 0; r < rCount; r++)
            {
                var src = grid[r].FirstOrDefault(x => !x.IsMergedHidden && x.RowSpan == 1 && x.HeightMm > 0);
                rowH.Add(src != null ? src.HeightMm : 0);
            }
            if (colW.All(w => w > 0)) block.ColumnWidthsMm = colW;
            if (rowH.Any(h => h > 0)) block.RowHeightsMm = rowH;
            block.SyncRowsFromCellGrid();
            return block;
        }

        private static string ExtractPlainTextFromCellElement(XElement tcEl)
        {
            if (tcEl == null) return "";
            var pContainer = tcEl.Element(HpNs + "subList") ?? tcEl;
            var pLines = new List<string>();
            foreach (var cellP in pContainer.Elements(HpNs + "p"))
            {
                var lineSb = new StringBuilder();
                foreach (var runEl in cellP.Elements(HpNs + "run"))
                {
                    foreach (var tEl in runEl.Elements(HpNs + "t"))
                    {
                        string decoded = DecodeHwpxTElement(tEl);
                        if (!string.IsNullOrEmpty(decoded))
                            lineSb.Append(decoded);
                    }
                }
                if (lineSb.Length > 0)
                    pLines.Add(lineSb.ToString());
            }
            return string.Join("\n", pLines.ToArray());
        }

        private static bool HasDirectClickHereFieldInSubList(XElement subListEl)
        {
            if (subListEl == null) return false;
            foreach (var cellP in subListEl.Elements(HpNs + "p"))
            {
                if (HasDirectClickHereField(cellP)) return true;
            }
            return false;
        }

        private static string ExtractPlainTextFromXmlSegment(string xmlSeg)
        {
            if (string.IsNullOrEmpty(xmlSeg)) return "";
            // Remove nested drawText inside <hp:rect> so shape placeholders don't pollute plain text
            string cleaned = Regex.Replace(xmlSeg, @"<(?:hp|ns\d+):rect\b[\s\S]*?</(?:hp|ns\d+):rect>", "", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
            var paraMatches = Regex.Matches(cleaned, @"<(?:hp|ns\d+):p\b[^>]*>([\s\S]*?)</(?:hp|ns\d+):p>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
            if (paraMatches.Count > 0)
            {
                var pLines = new List<string>();
                foreach (Match pm in paraMatches)
                {
                    var lineSb = new StringBuilder();
                    foreach (Match t in Regex.Matches(pm.Groups[1].Value, @"<(?:hp|ns\d+):t\b[^>]*>([\s\S]*?)</(?:hp|ns\d+):t>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout))
                    {
                        string raw = t.Groups[1].Value;
                        raw = Regex.Replace(raw, @"<(?:hp|ns\d+):lineBreak\s*/?>", "\n", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                        raw = Regex.Replace(raw, @"<(?:hp|ns\d+):tab\s*/?>", "\t", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                        raw = Regex.Replace(raw, @"<[^>]+>", "", RegexOptions.None, HwpSecurity.RegexTimeout);
                        string decoded = NormalizeHwpPuaChars(WebUtility.HtmlDecode(raw));
                        if (!string.IsNullOrEmpty(decoded))
                            lineSb.Append(decoded);
                    }
                    if (lineSb.Length > 0)
                        pLines.Add(lineSb.ToString());
                }
                return string.Join("\n", pLines.ToArray());
            }

            var sb = new StringBuilder();
            foreach (Match t in Regex.Matches(cleaned, @"<(?:hp|ns\d+):t\b[^>]*>([\s\S]*?)</(?:hp|ns\d+):t>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout))
            {
                string raw = t.Groups[1].Value;
                raw = Regex.Replace(raw, @"<(?:hp|ns\d+):lineBreak\s*/?>", "\n", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                raw = Regex.Replace(raw, @"<(?:hp|ns\d+):tab\s*/?>", "\t", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                raw = Regex.Replace(raw, @"<[^>]+>", "", RegexOptions.None, HwpSecurity.RegexTimeout);
                string decoded = NormalizeHwpPuaChars(WebUtility.HtmlDecode(raw));
                if (!string.IsNullOrEmpty(decoded))
                    sb.Append(decoded);
            }
            return sb.ToString();
        }

        // Parse plain text and CLICK_HERE field positions from a paragraph XElement (direct runs only).
        private static string ParseHwpxTextWithFields(XElement pEl, List<StandaloneField> fields)
        {
            var sb = new StringBuilder();
            if (pEl == null) return "";
            var open = new Dictionary<string, StandaloneField>(StringComparer.Ordinal);
            foreach (var runEl in pEl.Elements(HpNs + "run"))
            {
                foreach (var child in runEl.Elements())
                {
                    if (child.Name == HpNs + "t")
                    {
                        sb.Append(DecodeHwpxTElement(child));
                    }
                    else if (child.Name == HpNs + "ctrl")
                    {
                        foreach (var ctrlChild in child.Elements())
                        {
                            if (ctrlChild.Name == HpNs + "fieldBegin")
                            {
                                if (!ReadStrAttr(ctrlChild, "type", "").Equals("CLICK_HERE", StringComparison.OrdinalIgnoreCase))
                                    continue;
                                var f = new StandaloneField
                                {
                                    Name = ReadStrAttr(ctrlChild, "name", ""),
                                    Start = sb.Length
                                };
                                bool foundDir = false;
                                string cmdVal = null;
                                foreach (var sp in ctrlChild.Descendants(HpNs + "stringParam"))
                                {
                                    string spName = ReadStrAttr(sp, "name", "");
                                    if (spName.Equals("Direction", StringComparison.OrdinalIgnoreCase))
                                    {
                                        f.Direction = sp.Value;
                                        foundDir = true;
                                    }
                                    else if (spName.Equals("HelpState", StringComparison.OrdinalIgnoreCase))
                                    {
                                        f.Help = sp.Value;
                                    }
                                    else if (spName.Equals("Command", StringComparison.OrdinalIgnoreCase))
                                    {
                                        cmdVal = sp.Value;
                                    }
                                }
                                if (!foundDir && !string.IsNullOrEmpty(cmdVal))
                                {
                                    var mc = Regex.Match(cmdVal, @"Direction:wstring:(\d+):", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                                    if (mc.Success)
                                    {
                                        string cmd = cmdVal.Substring(mc.Index + mc.Length);
                                        int n;
                                        if (int.TryParse(mc.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out n) && n >= 0)
                                            f.Direction = cmd.Substring(0, Math.Min(n, cmd.Length));
                                    }
                                }
                                string id = ReadStrAttr(ctrlChild, "id", "");
                                open[id] = f;
                                fields.Add(f);
                            }
                            else if (ctrlChild.Name == HpNs + "fieldEnd")
                            {
                                string beginId = ReadStrAttr(ctrlChild, "beginIDRef", "");
                                StandaloneField f;
                                if (open.TryGetValue(beginId, out f))
                                {
                                    f.Length = sb.Length - f.Start;
                                    open.Remove(beginId);
                                }
                            }
                        }
                    }
                }
            }
            return sb.ToString();
        }

        // Join multi-paragraph cell content with "\n" while tracking field positions.
        private static string ParseHwpxCellTextWithFields(XElement subListEl, List<StandaloneField> fields)
        {
            if (subListEl == null) return "";
            var parts = new List<string>();
            int offset = 0;
            foreach (var cellP in subListEl.Elements(HpNs + "p"))
            {
                var local = new List<StandaloneField>();
                string t = ParseHwpxTextWithFields(cellP, local);
                if (parts.Count > 0) offset += 1;
                foreach (var f in local) { f.Start += offset; fields.Add(f); }
                parts.Add(t);
                offset += t.Length;
            }
            return string.Join("\n", parts.ToArray());
        }

        private void AppendHwpxParagraphFromElement(XElement pEl)
        {
            if (pEl == null) return;

            bool hasRectBox = HasDirectBodyRectBox(pEl);
            bool pageBrk = ReadIntAttr(pEl, "pageBreak", 0) == 1;
            int styleId = ReadIntAttr(pEl, "styleIDRef", 0);
            int paraPrId = ReadIntAttr(pEl, "paraPrIDRef", 0);

            int firstCharPrId = -1;
            var inlineRuns = new List<StandaloneInlineRun>();
            var sb = new StringBuilder();

            foreach (var runEl in pEl.Elements(HpNs + "run"))
            {
                int runCid = ReadIntAttr(runEl, "charPrIDRef", 0);
                if (firstCharPrId < 0) firstCharPrId = runCid;

                var runTextSb = new StringBuilder();
                foreach (var tEl in runEl.Elements(HpNs + "t"))
                {
                    runTextSb.Append(DecodeHwpxTElement(tEl));
                }
                string runTxt = runTextSb.ToString();
                if (!string.IsNullOrEmpty(runTxt))
                {
                    sb.Append(runTxt);
                    var ir = new StandaloneInlineRun { Text = runTxt };
                    HwpxParsedCharPr rcp;
                    if (_loadedCharPrs.TryGetValue(runCid, out rcp))
                    {
                        ir.FontFamily = rcp.FontFamily;
                        ir.FontSizePt = rcp.SizePt;
                        ir.CharRatio = rcp.Ratio;
                        ir.CharSpacing = rcp.Spacing;
                        ir.Bold = rcp.Bold;
                        ir.Italic = rcp.Italic;
                        ir.Underline = rcp.Underline;
                        ir.Strikeout = rcp.Strikeout;
                        ir.TextColor = rcp.TextColor;
                        ir.ShadeColor = rcp.ShadeColor;
                    }
                    inlineRuns.Add(ir);
                }
            }
            if (firstCharPrId < 0) firstCharPrId = 0;

            string imgMeta = FindDirectCommentPayload(pEl, "hwpimg:");
            if (imgMeta != null)
            {
                var imgBlock = ParseHwpxImageCommentBlock(imgMeta);
                if (imgBlock != null)
                {
                    Blocks.Add(imgBlock);
                    return;
                }
            }

            string text = Regex.Replace(sb.ToString(), @"\s*\[(?:각주|미주):\d+\]", "", RegexOptions.None, HwpSecurity.RegexTimeout);
            var paraFields = new List<StandaloneField>();
            if (HasDirectClickHereField(pEl))
            {
                string fieldText = ParseHwpxTextWithFields(pEl, paraFields);
                if (paraFields.Count > 0) text = fieldText;
            }
            string sigMeta = FindDirectCommentPayload(pEl, "hwpsign:");
            bool hasSigMeta = sigMeta != null;
            if (!string.IsNullOrEmpty(text) || pageBrk || hasSigMeta || hasRectBox || paraFields.Count > 0)
            {
                var para = StandaloneDocBlock.CreateParagraph(text);
                para.Fields = paraFields;
                para.HasLeadingRectBox = hasRectBox;
                para.InlineRuns = inlineRuns;
                if (hasSigMeta)
                    ParseHwpxSignatureMetaIntoBlock(sigMeta, para);
                para.PageBreakBefore = pageBrk;

                // Parse direct <hp:linesegarray> for exact HWP line-break positions and vertical page positions
                foreach (var lsaEl in pEl.Elements(HpNs + "linesegarray"))
                {
                    foreach (var lsEl in lsaEl.Elements(HpNs + "lineseg"))
                    {
                        int tpos = ReadIntAttr(lsEl, "textpos", -1);
                        int vpos = ReadIntAttr(lsEl, "vertpos", -1);
                        int hpos = ReadIntAttr(lsEl, "horzpos", 0);
                        if (tpos >= 0)
                        {
                            para.LineSegTextPositions.Add(tpos);
                            para.LineSegHorzPositions.Add(hpos);
                        }
                        if (vpos >= 0)
                        {
                            if (para.FirstLineVertPos < 0) para.FirstLineVertPos = vpos;
                            para.LastLineVertPos = vpos;
                        }
                    }
                }

                string loadedStyleName;
                var st = _loadedStyleNames.TryGetValue(styleId, out loadedStyleName)
                    ? Styles.FirstOrDefault(s => string.Equals(s.EngName, loadedStyleName, StringComparison.OrdinalIgnoreCase) || s.Name == loadedStyleName)
                    : Styles.FirstOrDefault(s => s.Id == styleId);
                if (st != null && st.Id > 0)
                    para.ApplyStyleDef(st);

                HwpxParsedParaPr pp;
                if (_loadedParaPrs.TryGetValue(paraPrId, out pp))
                {
                    para.Alignment = pp.Alignment;
                    para.LineSpacingPercent = pp.LineSpacingPercent;
                    para.LeftIndentPt = pp.LeftIndentPt;
                    para.RightIndentPt = pp.RightIndentPt;
                    para.FirstLineIndentPt = pp.FirstLineIndentPt;
                    para.SpaceBeforePt = pp.SpaceBeforePt;
                    para.SpaceAfterPt = pp.SpaceAfterPt;
                }
                HwpxParsedCharPr cp;
                if (_loadedCharPrs.TryGetValue(firstCharPrId, out cp))
                {
                    para.FontFamily = cp.FontFamily;
                    para.FontSizePt = cp.SizePt;
                    para.CharRatio = cp.Ratio;
                    para.CharSpacing = cp.Spacing;
                    para.Bold = cp.Bold;
                    para.Italic = cp.Italic;
                    para.Underline = cp.Underline;
                    para.Strikeout = cp.Strikeout;
                    para.TextColor = cp.TextColor;
                    para.ShadeColor = cp.ShadeColor;
                    para.IsHeading = (cp.Bold && cp.SizePt >= 13.0) || hasRectBox;
                }
                Blocks.Add(para);
            }
        }

        private static int ReadIntAttr(string attrs, string name, int defVal)
        {
            var m = Regex.Match(attrs ?? "", @"\b" + Regex.Escape(name) + @"\s*=\s*""(-?\d+)""", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
            int v;
            return (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) ? v : defVal;
        }

        private static string ReadStrAttr(string attrs, string name, string defVal)
        {
            var m = Regex.Match(attrs ?? "", @"\b" + Regex.Escape(name) + @"\s*=\s*""([^""]*)""", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
            return m.Success ? m.Groups[1].Value : defVal;
        }

        private static string EncodeXmlCommentParam(string s)
        {
            return Uri.EscapeDataString(HwpSecurity.StripInvalidXmlChars(s ?? "")).Replace("-", "%2D");
        }

        private static string BuildHwpxSignatureComment(bool isReq, string recipient, string role, string note, string signerName, double widthMm, byte[] pngBytes)
        {
            if (!isReq && (pngBytes == null || pngBytes.Length == 0)) return "";
            string b64 = (pngBytes != null && pngBytes.Length > 0) ? Convert.ToBase64String(pngBytes) : "";
            double safeW = (double.IsFinite(widthMm) && widthMm > 0) ? widthMm : 16.0;
            return string.Format(CultureInfo.InvariantCulture,
                "<!--hwpsign:req={0};rec={1};role={2};note={3};signer={4};w={5:F1};png={6}-->",
                isReq ? 1 : 0,
                EncodeXmlCommentParam(recipient),
                EncodeXmlCommentParam(role),
                EncodeXmlCommentParam(note),
                EncodeXmlCommentParam(signerName),
                safeW,
                b64);
        }

        private static void ParseHwpxSignatureMetaIntoCell(string meta, StandaloneTableCell cell)
        {
            if (string.IsNullOrEmpty(meta) || cell == null) return;
            var dict = ParseKeyValMeta(meta);
            string v;
            if (dict.TryGetValue("req", out v)) cell.IsSignatureRequest = (v == "1");
            if (dict.TryGetValue("rec", out v)) cell.SignatureRequestRecipient = Uri.UnescapeDataString(v);
            if (dict.TryGetValue("role", out v)) cell.SignatureRequestRole = Uri.UnescapeDataString(v);
            if (dict.TryGetValue("note", out v)) cell.SignatureRequestNote = Uri.UnescapeDataString(v);
            if (dict.TryGetValue("signer", out v)) cell.SignatureSignerName = Uri.UnescapeDataString(v);
            if (dict.TryGetValue("w", out v))
            {
                double w;
                if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out w) && double.IsFinite(w) && w > 2)
                    cell.SignatureWidthMm = w;
            }
            if (dict.TryGetValue("png", out v) && !string.IsNullOrEmpty(v))
            {
                try { cell.SignatureImageBytes = Convert.FromBase64String(v); } catch (FormatException) { }
            }
        }

        private static void ParseHwpxSignatureMetaIntoBlock(string meta, StandaloneDocBlock block)
        {
            if (string.IsNullOrEmpty(meta) || block == null) return;
            var dict = ParseKeyValMeta(meta);
            string v;
            if (dict.TryGetValue("req", out v)) block.IsSignatureRequest = (v == "1");
            if (dict.TryGetValue("rec", out v)) block.SignatureRequestRecipient = Uri.UnescapeDataString(v);
            if (dict.TryGetValue("role", out v)) block.SignatureRequestRole = Uri.UnescapeDataString(v);
            if (dict.TryGetValue("note", out v)) block.SignatureRequestNote = Uri.UnescapeDataString(v);
            if (dict.TryGetValue("signer", out v)) block.SignatureSignerName = Uri.UnescapeDataString(v);
            if (dict.TryGetValue("w", out v))
            {
                double w;
                if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out w) && double.IsFinite(w) && w > 2)
                    block.SignatureWidthMm = w;
            }
            if (dict.TryGetValue("png", out v) && !string.IsNullOrEmpty(v))
            {
                try { block.SignatureImageBytes = Convert.FromBase64String(v); } catch (FormatException) { }
            }
        }

        private static StandaloneDocBlock ParseHwpxImageCommentBlock(string meta)
        {
            var dict = ParseKeyValMeta(meta);
            string b64;
            if (!dict.TryGetValue("png", out b64) || string.IsNullOrEmpty(b64)) return null;
            try
            {
                byte[] bytes = Convert.FromBase64String(b64);
                double w = 40.0, h = 25.0;
                string vs;
                double parsedW, parsedH;
                if (dict.TryGetValue("w", out vs) && double.TryParse(vs, NumberStyles.Float, CultureInfo.InvariantCulture, out parsedW) && double.IsFinite(parsedW) && parsedW > 0)
                    w = parsedW;
                if (dict.TryGetValue("h", out vs) && double.TryParse(vs, NumberStyles.Float, CultureInfo.InvariantCulture, out parsedH) && double.IsFinite(parsedH) && parsedH > 0)
                    h = parsedH;
                string cap = dict.TryGetValue("cap", out vs) ? Uri.UnescapeDataString(vs) : "";
                string align = dict.TryGetValue("align", out vs) ? Uri.UnescapeDataString(vs) : "CENTER";
                var blk = StandaloneDocBlock.CreateImage(null, bytes, w, h, cap);
                blk.Alignment = align;
                return blk;
            }
            catch { return null; }
        }

        private static Dictionary<string, string> ParseKeyValMeta(string meta)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(meta)) return d;
            foreach (string part in meta.Split(';'))
            {
                int eq = part.IndexOf('=');
                if (eq > 0)
                {
                    d[part.Substring(0, eq).Trim()] = part.Substring(eq + 1).Trim();
                }
            }
            return d;
        }
    }
}
