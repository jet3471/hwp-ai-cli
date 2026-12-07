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
    public static class HwpUnits
    {
        public const double HwpUnitsPerInch = 7200.0;
        public const double MmPerInch = 25.4;
        public const double HwpUnitsPerMm = HwpUnitsPerInch / MmPerInch; // 283.4645669...
        public const double DipPerInch = 96.0;
        public const double DipPerMm = DipPerInch / MmPerInch;           // 3.779527559...

        public static int MmToHwpUnit(double mm)
        {
            return (int)Math.Round(mm * HwpUnitsPerMm);
        }

        public static double HwpUnitToMm(int hwpUnit)
        {
            return Math.Round(hwpUnit / HwpUnitsPerMm, 1);
        }

        public static double MmToDip(double mm)
        {
            return mm * DipPerMm;
        }

        public static int PtToHwpUnit(double pt)
        {
            return (int)Math.Round(pt * 100.0);
        }

        public static double HwpUnitToPt(int hwpUnit)
        {
            return Math.Round(hwpUnit / 100.0, 1);
        }
    }

    public class HwpPaperSpec
    {
        public string Key { get; set; }
        public string DisplayName { get; set; }
        public int WidthHwp { get; set; }
        public int HeightHwp { get; set; }
        public int TopHwp { get; set; }
        public int BottomHwp { get; set; }
        public int LeftHwp { get; set; }
        public int RightHwp { get; set; }
        public int HeaderHwp { get; set; }
        public int FooterHwp { get; set; }
        public int GutterHwp { get; set; }

        public double WidthMm { get { return HwpUnits.HwpUnitToMm(WidthHwp); } }
        public double HeightMm { get { return HwpUnits.HwpUnitToMm(HeightHwp); } }

        private static HwpPaperSpec FromMm(string key, double widthMm, double heightMm, double topMm, double bottomMm, double leftMm, double rightMm, double headerMm, double footerMm)
        {
            return new HwpPaperSpec
            {
                Key = key,
                DisplayName = key == "CUSTOM" ? "Custom" : string.Format(CultureInfo.InvariantCulture, "{0} [{1:0.#} x {2:0.#} mm]", key, widthMm, heightMm),
                WidthHwp = HwpUnits.MmToHwpUnit(widthMm),
                HeightHwp = HwpUnits.MmToHwpUnit(heightMm),
                TopHwp = HwpUnits.MmToHwpUnit(topMm),
                BottomHwp = HwpUnits.MmToHwpUnit(bottomMm),
                LeftHwp = HwpUnits.MmToHwpUnit(leftMm),
                RightHwp = HwpUnits.MmToHwpUnit(rightMm),
                HeaderHwp = HwpUnits.MmToHwpUnit(headerMm),
                FooterHwp = HwpUnits.MmToHwpUnit(footerMm),
                GutterHwp = 0
            };
        }

        // Standard ISO 216, JIS B, and ANSI paper sizes computed from millimeter dimensions.
        public static readonly List<HwpPaperSpec> BuiltInPapers = new List<HwpPaperSpec>
        {
            FromMm("A4", 210.0, 297.0, 20.0, 15.0, 30.0, 30.0, 15.0, 15.0),
            FromMm("B5", 182.0, 257.0, 15.0, 15.0, 25.0, 25.0, 15.0, 15.0),
            FromMm("B4", 257.0, 364.0, 20.0, 15.0, 30.0, 30.0, 15.0, 15.0),
            FromMm("A3", 297.0, 420.0, 20.0, 15.0, 30.0, 30.0, 15.0, 15.0),
            FromMm("A5", 148.0, 210.0, 15.0, 15.0, 20.0, 20.0, 10.0, 10.0),
            FromMm("A6", 105.0, 148.0, 15.0, 15.0, 20.0, 20.0, 10.0, 10.0),
            FromMm("LETTER", 215.9, 279.4, 20.0, 15.0, 30.0, 30.0, 15.0, 15.0),
            FromMm("LEGAL", 215.9, 355.6, 20.0, 15.0, 30.0, 30.0, 15.0, 15.0),
            FromMm("EXECUTIVE", 184.1, 266.7, 15.0, 15.0, 25.0, 25.0, 15.0, 15.0),
            FromMm("CUSTOM", 210.0, 297.0, 20.0, 15.0, 30.0, 30.0, 15.0, 15.0)
        };

        public static HwpPaperSpec FindByKeyOrName(string query)
        {
            if (string.IsNullOrEmpty(query)) return BuiltInPapers[0];
            string q = query.Trim();
            foreach (var p in BuiltInPapers)
            {
                if (p.Key.Equals(q, StringComparison.OrdinalIgnoreCase) ||
                    p.DisplayName.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                    return p;
            }
            return BuiltInPapers[0];
        }
    }

    public enum HwpPageNumberPosition
    {
        None = 0,
        TopLeft = 1,
        TopCenter = 2,
        TopRight = 3,
        BottomLeft = 4,
        BottomCenter = 5,
        BottomRight = 6,
        OutsideTop = 7,
        OutsideBottom = 8
    }

    public enum HwpGridMode
    {
        None = 0,
        LineGrid = 1,
        LineAndCharGrid = 2,
        Wongoji200 = 3
    }

    /// <summary>
    /// KS X 6101 (OWPML) Page Setup, Section, Multi-Column, Header/Footer, Page Numbering, and Page Border/Fill model.
    /// Standard KS X 6101 (OWPML) <hp:secPr> & <hp:pagePr> page setup model.
    /// </summary>
    public class HwpPageSetup
    {
        public string PaperType { get; set; }
        public double PaperWidthMm { get; set; }
        public double PaperHeightMm { get; set; }
        public bool IsLandscape { get; set; }       // false = portrait, true = landscape
        public int GutterType { get; set; }         // 0 = LEFT_ONLY, 1 = LEFT_RIGHT, 2 = TOP_BOTTOM

        public double MarginTopMm { get; set; }
        public double MarginBottomMm { get; set; }
        public double MarginLeftMm { get; set; }
        public double MarginRightMm { get; set; }
        public double MarginHeaderMm { get; set; }
        public double MarginFooterMm { get; set; }
        public double MarginGutterMm { get; set; }

        // Multi-Column settings
        public int ColumnCount { get; set; }
        public string ColumnType { get; set; }      // NEWSPAPER, BALANCED_NEWSPAPER, PARALLEL
        public double ColumnGapMm { get; set; }
        public bool ColumnDivideLine { get; set; }
        public double ColumnLineWidthMm { get; set; }
        public string ColumnLineColor { get; set; }

        // Header / Footer
        public string HeaderText { get; set; }
        public string HeaderAlign { get; set; }     // LEFT, CENTER, RIGHT, BOTH
        public string FooterText { get; set; }
        public string FooterAlign { get; set; }

        // Page Numbering
        public HwpPageNumberPosition PageNumberPos { get; set; }
        public string PageNumberFormat { get; set; } // DIGIT(1,2,3), CIRCLED_DIGIT, ROMAN_CAPITAL(I,II,III), HANGUL_SYLLABLE
        public bool PageNumberSideHyphen { get; set; } // Side hyphens (- 1 -)
        public int StartPageNumber { get; set; }

        // Page Border & Background Fill
        public string PageBorderType { get; set; }  // NONE, SOLID, DASH, DOT, DOUBLE, BOLD
        public double PageBorderWidthMm { get; set; }
        public string PageBorderColor { get; set; }
        public double PageBorderOffsetMm { get; set; }
        public string PageBorderTextBorder { get; set; } // PAPER or CONTENT
        public bool PageBorderHeaderInside { get; set; }
        public bool PageBorderFooterInside { get; set; }
        public string PageBackgroundColor { get; set; } // #FFFFFF or custom
        public string HeaderLine { get; set; }       // Header bottom rule "TYPE:width:color", empty for none
        public bool HideFirstPageHeaderFooter { get; set; } // Hide header, footer, and page number on the first page

        // Line grid / manuscript-paper mode
        public HwpGridMode GridMode { get; set; }
        public int LinesPerPage { get; set; }
        public int CharsPerLine { get; set; }

        public double EffectiveWidthMm
        {
            get { return IsLandscape ? Math.Max(PaperWidthMm, PaperHeightMm) : Math.Min(PaperWidthMm, PaperHeightMm); }
        }

        public double EffectiveHeightMm
        {
            get { return IsLandscape ? Math.Min(PaperWidthMm, PaperHeightMm) : Math.Max(PaperWidthMm, PaperHeightMm); }
        }

        public double ContentWidthMm
        {
            get
            {
                double extraGutter = (GutterType == 0 || GutterType == 1) ? MarginGutterMm : 0.0;
                return Math.Max(30.0, EffectiveWidthMm - MarginLeftMm - MarginRightMm - extraGutter);
            }
        }

        public double ContentHeightMm
        {
            get
            {
                double extraGutter = (GutterType == 2) ? MarginGutterMm : 0.0;
                return Math.Max(40.0, EffectiveHeightMm - MarginTopMm - MarginBottomMm - MarginHeaderMm - MarginFooterMm - extraGutter);
            }
        }

        public HwpPageSetup()
        {
            ResetToHwpDefault();
        }

        public void ResetToHwpDefault()
        {
            PaperType = "A4";
            PaperWidthMm = 210.0;
            PaperHeightMm = 297.0;
            IsLandscape = false;
            GutterType = 0;

            MarginTopMm = 20.0;
            MarginBottomMm = 15.0;
            MarginLeftMm = 30.0;
            MarginRightMm = 30.0;
            MarginHeaderMm = 15.0;
            MarginFooterMm = 15.0;
            MarginGutterMm = 0.0;

            ColumnCount = 1;
            ColumnType = "NEWSPAPER";
            ColumnGapMm = 8.0;
            ColumnDivideLine = false;
            ColumnLineWidthMm = 0.12;
            ColumnLineColor = "#888888";

            HeaderText = "";
            HeaderAlign = "RIGHT";
            FooterText = "";
            FooterAlign = "CENTER";

            PageNumberPos = HwpPageNumberPosition.None;
            PageNumberFormat = "DIGIT";
            PageNumberSideHyphen = true;
            StartPageNumber = 1;

            PageBorderType = "NONE";
            PageBorderWidthMm = 0.12;
            PageBorderColor = "#000000";
            PageBorderOffsetMm = 5.0;
            PageBorderTextBorder = "PAPER";
            PageBorderHeaderInside = false;
            PageBorderFooterInside = false;
            PageBackgroundColor = "#FFFFFF";
            HeaderLine = "";

            GridMode = HwpGridMode.None;
            LinesPerPage = 20;
            CharsPerLine = 20;
        }

        public void ApplyPaperPreset(string paperKey)
        {
            var spec = HwpPaperSpec.FindByKeyOrName(paperKey);
            PaperType = spec.Key;
            if (spec.Key != "CUSTOM")
            {
                PaperWidthMm = spec.WidthMm;
                PaperHeightMm = spec.HeightMm;
                MarginTopMm = HwpUnits.HwpUnitToMm(spec.TopHwp);
                MarginBottomMm = HwpUnits.HwpUnitToMm(spec.BottomHwp);
                MarginLeftMm = HwpUnits.HwpUnitToMm(spec.LeftHwp);
                MarginRightMm = HwpUnits.HwpUnitToMm(spec.RightHwp);
                MarginHeaderMm = HwpUnits.HwpUnitToMm(spec.HeaderHwp);
                MarginFooterMm = HwpUnits.HwpUnitToMm(spec.FooterHwp);
                MarginGutterMm = HwpUnits.HwpUnitToMm(spec.GutterHwp);
            }
        }

        public void ApplyMarginPreset(string preset)
        {
            string p = (preset ?? "default").Trim().ToLowerInvariant();
            if (p == "narrow" || p == "좁게")
            {
                MarginTopMm = 15.0; MarginBottomMm = 15.0;
                MarginLeftMm = 20.0; MarginRightMm = 20.0;
                MarginHeaderMm = 10.0; MarginFooterMm = 10.0;
            }
            else if (p == "wide" || p == "넓게")
            {
                MarginTopMm = 25.4; MarginBottomMm = 25.4;
                MarginLeftMm = 38.1; MarginRightMm = 38.1;
                MarginHeaderMm = 12.7; MarginFooterMm = 12.7;
            }
            else if (p == "official" || p == "공문서")
            {
                MarginTopMm = 30.0; MarginBottomMm = 15.0;
                MarginLeftMm = 20.0; MarginRightMm = 20.0;
                MarginHeaderMm = 10.0; MarginFooterMm = 10.0;
            }
            else if (p == "report" || p == "보고서")
            {
                MarginTopMm = 25.0; MarginBottomMm = 20.0;
                MarginLeftMm = 25.0; MarginRightMm = 25.0;
                MarginHeaderMm = 12.0; MarginFooterMm = 12.0;
            }
            else
            {
                MarginTopMm = 20.0; MarginBottomMm = 15.0;
                MarginLeftMm = 30.0; MarginRightMm = 30.0;
                MarginHeaderMm = 15.0; MarginFooterMm = 15.0;
            }
        }

        public string FormatPageNumber(int pageNo)
        {
            int num = Math.Max(1, StartPageNumber + pageNo - 1);
            string core;
            if (PageNumberFormat == "CIRCLED_DIGIT")
            {
                string[] circled = { "①", "②", "③", "④", "⑤", "⑥", "⑦", "⑧", "⑨", "⑩", "⑪", "⑫", "⑬", "⑭", "⑮", "⑯", "⑰", "⑱", "⑲", "⑳" };
                core = (num >= 1 && num <= circled.Length) ? circled[num - 1] : num.ToString();
            }
            else if (PageNumberFormat == "ROMAN_CAPITAL")
            {
                string[] romans = { "I", "II", "III", "IV", "V", "VI", "VII", "VIII", "IX", "X", "XI", "XII", "XIII", "XIV", "XV", "XVI", "XVII", "XVIII", "XIX", "XX" };
                core = (num >= 1 && num <= romans.Length) ? romans[num - 1] : num.ToString();
            }
            else if (PageNumberFormat == "HANGUL_SYLLABLE")
            {
                string[] hangul = { "가", "나", "다", "라", "마", "바", "사", "아", "자", "차", "카", "타", "파", "하" };
                core = (num >= 1 && num <= hangul.Length) ? hangul[num - 1] : num.ToString();
            }
            else
            {
                core = num.ToString();
            }
            return PageNumberSideHyphen ? ("- " + core + " -") : core;
        }
    }

    public class HwpStyleDef
    {
        public int Id { get; set; }
        public string Name { get; set; }
        public string EngName { get; set; }
        public string StyleType { get; set; }
        public string FontFamily { get; set; }
        public double FontSizePt { get; set; }
        public bool Bold { get; set; }
        public bool Italic { get; set; }
        public string TextColor { get; set; }
        public string Alignment { get; set; }
        public double LineSpacingPercent { get; set; }
        public double LeftIndentPt { get; set; }
        public double SpaceBeforePt { get; set; }
        public double SpaceAfterPt { get; set; }
        public int OutlineLevel { get; set; }

        public static List<HwpStyleDef> CreateBuiltInStyles()
        {
            return new List<HwpStyleDef>
            {
                new HwpStyleDef { Id = 0, Name = "바탕글", EngName = "Normal", StyleType = "PARA", FontFamily = "함초롬바탕", FontSizePt = 10.0, Bold = false, TextColor = "#000000", Alignment = "JUSTIFY", LineSpacingPercent = 160.0 },
                new HwpStyleDef { Id = 1, Name = "본문", EngName = "Body", StyleType = "PARA", FontFamily = "함초롬바탕", FontSizePt = 10.0, Bold = false, TextColor = "#000000", Alignment = "JUSTIFY", LineSpacingPercent = 160.0, LeftIndentPt = 15.0 },
                new HwpStyleDef { Id = 2, Name = "개요 1", EngName = "Outline 1", StyleType = "PARA", FontFamily = "함초롬돋움", FontSizePt = 16.0, Bold = true, TextColor = "#1F4E79", Alignment = "LEFT", LineSpacingPercent = 160.0, SpaceBeforePt = 10.0, SpaceAfterPt = 4.0, OutlineLevel = 1 },
                new HwpStyleDef { Id = 3, Name = "개요 2", EngName = "Outline 2", StyleType = "PARA", FontFamily = "함초롬돋움", FontSizePt = 14.0, Bold = true, TextColor = "#2E74B5", Alignment = "LEFT", LineSpacingPercent = 160.0, LeftIndentPt = 10.0, SpaceBeforePt = 8.0, SpaceAfterPt = 3.0, OutlineLevel = 2 },
                new HwpStyleDef { Id = 4, Name = "개요 3", EngName = "Outline 3", StyleType = "PARA", FontFamily = "함초롬돋움", FontSizePt = 12.0, Bold = true, TextColor = "#000000", Alignment = "LEFT", LineSpacingPercent = 160.0, LeftIndentPt = 20.0, SpaceBeforePt = 6.0, SpaceAfterPt = 2.0, OutlineLevel = 3 },
                new HwpStyleDef { Id = 5, Name = "개요 4", EngName = "Outline 4", StyleType = "PARA", FontFamily = "함초롬바탕", FontSizePt = 11.0, Bold = true, TextColor = "#000000", Alignment = "JUSTIFY", LineSpacingPercent = 160.0, LeftIndentPt = 30.0, OutlineLevel = 4 },
                new HwpStyleDef { Id = 6, Name = "개요 5", EngName = "Outline 5", StyleType = "PARA", FontFamily = "함초롬바탕", FontSizePt = 10.0, Bold = false, TextColor = "#000000", Alignment = "JUSTIFY", LineSpacingPercent = 160.0, LeftIndentPt = 40.0, OutlineLevel = 5 },
                new HwpStyleDef { Id = 7, Name = "개요 6", EngName = "Outline 6", StyleType = "PARA", FontFamily = "함초롬바탕", FontSizePt = 10.0, Bold = false, TextColor = "#000000", Alignment = "JUSTIFY", LineSpacingPercent = 160.0, LeftIndentPt = 50.0, OutlineLevel = 6 },
                new HwpStyleDef { Id = 8, Name = "개요 7", EngName = "Outline 7", StyleType = "PARA", FontFamily = "함초롬바탕", FontSizePt = 10.0, Bold = false, TextColor = "#000000", Alignment = "JUSTIFY", LineSpacingPercent = 160.0, LeftIndentPt = 60.0, OutlineLevel = 7 },
                new HwpStyleDef { Id = 9, Name = "쪽 번호", EngName = "Page Number", StyleType = "CHAR", FontFamily = "함초롬돋움", FontSizePt = 10.0, Bold = false, TextColor = "#000000", Alignment = "CENTER", LineSpacingPercent = 160.0 },
                new HwpStyleDef { Id = 10, Name = "머리말", EngName = "Header", StyleType = "PARA", FontFamily = "함초롬돋움", FontSizePt = 9.0, Bold = false, TextColor = "#333333", Alignment = "JUSTIFY", LineSpacingPercent = 150.0 },
                new HwpStyleDef { Id = 11, Name = "각주", EngName = "Footnote", StyleType = "PARA", FontFamily = "함초롬바탕", FontSizePt = 9.0, Bold = false, TextColor = "#000000", Alignment = "JUSTIFY", LineSpacingPercent = 130.0 },
                new HwpStyleDef { Id = 12, Name = "미주", EngName = "Endnote", StyleType = "PARA", FontFamily = "함초롬바탕", FontSizePt = 9.0, Bold = false, TextColor = "#000000", Alignment = "JUSTIFY", LineSpacingPercent = 130.0 },
                new HwpStyleDef { Id = 13, Name = "메모", EngName = "Memo", StyleType = "PARA", FontFamily = "함초롬돋움", FontSizePt = 9.0, Bold = false, TextColor = "#000000", Alignment = "JUSTIFY", LineSpacingPercent = 130.0 },
                new HwpStyleDef { Id = 14, Name = "캡션", EngName = "Caption", StyleType = "PARA", FontFamily = "함초롬바탕", FontSizePt = 10.0, Bold = false, TextColor = "#000000", Alignment = "LEFT", LineSpacingPercent = 150.0 }
            };
        }
    }

    public class StandaloneFootnote
    {
        public int Number { get; set; }
        public string NoteType { get; set; } // FOOTNOTE or ENDNOTE
        public string Text { get; set; }
        public int OwnerBlockIndex { get; set; }
    }

    // Border spec "TYPE[:widthMm[:#RRGGBB]]" or "none", normalized to OWPML values.
    public static class HwpBorderSpec
    {
        public static readonly string[] Types = { "NONE", "SOLID", "DASH", "DOT", "DASH_DOT", "DASH_DOT_DOT", "LONG_DASH", "CIRCLE", "DOUBLE_SLIM", "SLIM_THICK", "THICK_SLIM", "SLIM_THICK_SLIM" };
        private static readonly double[] Widths = { 0.1, 0.12, 0.15, 0.2, 0.25, 0.3, 0.4, 0.5, 0.6, 0.7, 1.0, 1.5, 2.0, 3.0, 4.0, 5.0 };

        // Accepts legacy aliases (BOLD, DOUBLE). Returns null for unknown types.
        public static string NormalizeType(string t)
        {
            string u = (t ?? "").Trim().ToUpperInvariant().Replace('-', '_');
            if (u == "") return null;
            if (u == "BOLD" || u == "THICK") return "SOLID";
            if (u == "DOUBLE") return "DOUBLE_SLIM";
            return Types.Contains(u) ? u : null;
        }

        public static double NormalizeWidth(double mm)
        {
            double best = Widths[0];
            foreach (double w in Widths)
                if (Math.Abs(w - mm) < Math.Abs(best - mm)) best = w;
            return best;
        }

        public static string WidthAttr(double mm)
        {
            double w = NormalizeWidth(mm);
            return (w >= 1.0 ? w.ToString("0.0", CultureInfo.InvariantCulture) : w.ToString("0.0#", CultureInfo.InvariantCulture)) + " mm";
        }

        public static double ParseWidthAttr(string s, double fallback)
        {
            double v;
            string num = Regex.Replace(s ?? "", @"[^0-9.]", "", RegexOptions.None, HwpSecurity.RegexTimeout);
            return double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out v) && double.IsFinite(v) && v > 0 ? v : fallback;
        }

        public static string Format(string type, double widthMm, string color)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0}:{1}:{2}", type, NormalizeWidth(widthMm), color);
        }

        public static bool TryParse(string spec, out string type, out double widthMm, out string color, out string error)
        {
            type = "SOLID"; widthMm = 0.12; color = "#000000"; error = null;
            string[] parts = (spec ?? "").Split(':');
            string t = NormalizeType(parts[0]);
            if (t == null) { error = "Unknown border type: " + parts[0] + " (" + string.Join(", ", Types) + ")"; return false; }
            type = t;
            if (parts.Length > 1 && parts[1].Trim() != "")
            {
                double w;
                if (!double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out w) || !double.IsFinite(w) || w <= 0) { error = "Border width (mm) must be a positive number: " + parts[1]; return false; }
                widthMm = NormalizeWidth(w);
            }
            if (parts.Length > 2 && parts[2].Trim() != "")
            {
                string c = parts[2].Trim();
                if (!Regex.IsMatch(c, "^#[0-9A-Fa-f]{6}$", RegexOptions.None, HwpSecurity.RegexTimeout)) { error = "Border color must be #RRGGBB: " + c; return false; }
                color = c.ToUpperInvariant();
            }
            return true;
        }
    }

    public class StandaloneTableCell
    {
        public string Text { get; set; }
        public int RowSpan { get; set; }
        public int ColSpan { get; set; }
        public bool IsMergedHidden { get; set; }
        public int MergedMasterRow { get; set; }
        public int MergedMasterCol { get; set; }

        public string BackgroundColor { get; set; }
        public string TextColor { get; set; }
        public string FontFamily { get; set; }
        public double FontSizePt { get; set; }
        public bool Bold { get; set; }
        public bool Italic { get; set; }
        public bool Underline { get; set; }
        public string HorzAlign { get; set; }
        public string VertAlign { get; set; }
        public string BorderType { get; set; }
        public string BorderLeftType { get; set; }
        public string BorderRightType { get; set; }
        public string BorderTopType { get; set; }
        public string BorderBottomType { get; set; }
        public double BorderWidthMm { get; set; }
        public string BorderColor { get; set; }
        // Per-side width and color. 0 or null falls back to BorderWidthMm and BorderColor.
        public double BorderLeftWidthMm { get; set; }
        public double BorderRightWidthMm { get; set; }
        public double BorderTopWidthMm { get; set; }
        public double BorderBottomWidthMm { get; set; }
        public string BorderLeftColor { get; set; }
        public string BorderRightColor { get; set; }
        public string BorderTopColor { get; set; }
        public string BorderBottomColor { get; set; }
        public double PaddingMm { get; set; }
        public double WidthMm { get; set; }
        public double HeightMm { get; set; }
        public List<int> LineSegTextPositions { get; set; }
        // CLICK_HERE field spans recorded as character offsets within Text
        public List<StandaloneField> Fields { get; set; }
        internal XElement SourceTcElement { get; set; }

        // Electronic Signature / Seal
        public byte[] SignatureImageBytes { get; set; }
        public double SignatureWidthMm { get; set; }
        public string SignatureSignerName { get; set; }
        public bool IsSignatureRequest { get; set; }
        public string SignatureRequestRecipient { get; set; }
        public string SignatureRequestRole { get; set; }
        public string SignatureRequestNote { get; set; }

        public StandaloneTableCell()
        {
            Text = "";
            RowSpan = 1;
            ColSpan = 1;
            IsMergedHidden = false;
            MergedMasterRow = -1;
            MergedMasterCol = -1;
            BackgroundColor = "#FFFFFF";
            TextColor = "#000000";
            FontFamily = "함초롬돋움";
            FontSizePt = 10.0;
            Bold = false;
            Italic = false;
            Underline = false;
            HorzAlign = "CENTER";
            VertAlign = "CENTER";
            BorderType = "SOLID";
            BorderWidthMm = 0.12;
            BorderColor = "#000000";
            ClearSideBorders();
            PaddingMm = 1.8;
            SignatureWidthMm = 15.0;
            LineSegTextPositions = new List<int>();
            Fields = new List<StandaloneField>();
        }

        // side: 0 left, 1 right, 2 top, 3 bottom
        public string SideBorderType(int side)
        {
            string t = side == 0 ? BorderLeftType : side == 1 ? BorderRightType : side == 2 ? BorderTopType : BorderBottomType;
            return HwpBorderSpec.NormalizeType(t ?? BorderType) ?? "SOLID";
        }

        public double SideBorderWidthMm(int side)
        {
            double w = side == 0 ? BorderLeftWidthMm : side == 1 ? BorderRightWidthMm : side == 2 ? BorderTopWidthMm : BorderBottomWidthMm;
            return w > 0 ? w : (BorderWidthMm > 0 ? BorderWidthMm : 0.12);
        }

        public string SideBorderColor(int side)
        {
            string c = side == 0 ? BorderLeftColor : side == 1 ? BorderRightColor : side == 2 ? BorderTopColor : BorderBottomColor;
            return string.IsNullOrEmpty(c) ? (string.IsNullOrEmpty(BorderColor) ? "#000000" : BorderColor) : c;
        }

        public void SetSideBorder(int side, string type, double widthMm, string color)
        {
            if (side == 0) { BorderLeftType = type; BorderLeftWidthMm = widthMm; BorderLeftColor = color; }
            else if (side == 1) { BorderRightType = type; BorderRightWidthMm = widthMm; BorderRightColor = color; }
            else if (side == 2) { BorderTopType = type; BorderTopWidthMm = widthMm; BorderTopColor = color; }
            else { BorderBottomType = type; BorderBottomWidthMm = widthMm; BorderBottomColor = color; }
        }

        // Reset all four sides to follow BorderType, BorderWidthMm, and BorderColor.
        public void ClearSideBorders()
        {
            for (int s = 0; s < 4; s++) SetSideBorder(s, null, 0, null);
        }

        public StandaloneTableCell Clone()
        {
            var copy = (StandaloneTableCell)MemberwiseClone();
            copy.Fields = StandaloneField.CloneList(Fields);
            if (SignatureImageBytes != null)
            {
                copy.SignatureImageBytes = new byte[SignatureImageBytes.Length];
                Buffer.BlockCopy(SignatureImageBytes, 0, copy.SignatureImageBytes, 0, SignatureImageBytes.Length);
            }
            return copy;
        }
    }

    // CLICK_HERE field. Start and Length are character offsets within the owning paragraph or cell Text.
    public class StandaloneField
    {
        public string Name { get; set; }
        public string Direction { get; set; }
        public string Help { get; set; }
        public int Start { get; set; }
        public int Length { get; set; }

        public StandaloneField()
        {
            Name = "";
            Direction = "";
            Help = "";
        }

        public StandaloneField Clone()
        {
            return (StandaloneField)MemberwiseClone();
        }

        public static List<StandaloneField> CloneList(List<StandaloneField> src)
        {
            var list = new List<StandaloneField>();
            if (src != null)
                foreach (var f in src) list.Add(f.Clone());
            return list;
        }

        // Replace the value of field f in text and shift subsequent field offsets.
        public static string SetValue(string text, List<StandaloneField> fields, StandaloneField f, string value)
        {
            text = text ?? "";
            value = value ?? "";
            int start = Math.Max(0, Math.Min(text.Length, f.Start));
            int len = Math.Max(0, Math.Min(text.Length - start, f.Length));
            string res = text.Substring(0, start) + value + text.Substring(start + len);
            foreach (var o in fields)
                if (!ReferenceEquals(o, f) && o.Start >= start + len) o.Start += value.Length - len;
            f.Start = start;
            f.Length = value.Length;
            return res;
        }

        // Clamp field offsets to text bounds and sort non-overlapping before saving.
        public static List<StandaloneField> Normalize(List<StandaloneField> fields, int textLen)
        {
            var res = new List<StandaloneField>();
            if (fields == null) return res;
            int cursor = 0;
            foreach (var f in fields.OrderBy(x => x.Start))
            {
                var c = f.Clone();
                c.Start = Math.Max(cursor, Math.Min(textLen, c.Start));
                c.Length = Math.Max(0, Math.Min(textLen - c.Start, c.Length));
                cursor = c.Start + c.Length;
                res.Add(c);
            }
            return res;
        }
    }

    public class StandaloneInlineRun
    {
        public string Text { get; set; }
        public string FontFamily { get; set; }
        public double FontSizePt { get; set; }
        public int CharRatio { get; set; }
        public int CharSpacing { get; set; }
        public bool Bold { get; set; }
        public bool Italic { get; set; }
        public bool Underline { get; set; }
        public bool Strikeout { get; set; }
        public string TextColor { get; set; }
        public string ShadeColor { get; set; }

        public StandaloneInlineRun()
        {
            Text = "";
            FontFamily = "함초롬바탕";
            FontSizePt = 10.0;
            CharRatio = 100;
            CharSpacing = 0;
            TextColor = "#000000";
            ShadeColor = "none";
        }
    }

    public enum StandaloneBlockKind
    {
        Paragraph,
        Table,
        PageBreak,
        Image
    }
}
