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
    // =========================================================================
    // 1. KS X 6101 (OWPML) & Public HWP 5.0 Document Format Specifications & Models
    //    - HWPUNIT conversion: 1 inch = 7200 HWPUNIT, 1 mm = 283.4646 HWPUNIT, 1 pt = 100 HWPUNIT
    //    - Standard ISO/KS paper dimension presets in HWPUNIT
    //    - Styles & CharPr/ParaPr/SecPr matching KS X 6101 OWPML schema
    // =========================================================================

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

    public class StandaloneDocBlock
    {
        public StandaloneBlockKind Kind { get; set; }
        public string Text { get; set; }
        public bool IsHeading { get; set; }

        public string StyleName { get; set; }
        public string FontFamily { get; set; }
        public double FontSizePt { get; set; }
        public int CharRatio { get; set; }
        public int CharSpacing { get; set; }
        public bool Bold { get; set; }
        public bool Italic { get; set; }
        public bool Underline { get; set; }
        public bool Strikeout { get; set; }
        public bool Superscript { get; set; }
        public bool Subscript { get; set; }
        public string TextColor { get; set; }
        public string ShadeColor { get; set; }

        public string Alignment { get; set; }
        public double LineSpacingPercent { get; set; }
        public double SpaceBeforePt { get; set; }
        public double SpaceAfterPt { get; set; }
        public double LeftIndentPt { get; set; }
        public double RightIndentPt { get; set; }
        public double FirstLineIndentPt { get; set; }
        public string NumberingType { get; set; }
        public int OutlineLevel { get; set; }
        public bool PageBreakBefore { get; set; }
        public bool ColumnBreakBefore { get; set; }

        public bool HasLeadingRectBox { get; set; }
        public List<StandaloneInlineRun> InlineRuns { get; set; }
        public List<int> LineSegTextPositions { get; set; }
        public List<int> LineSegHorzPositions { get; set; }
        public int FirstLineVertPos { get; set; }
        public int LastLineVertPos { get; set; }

        public List<string[]> Rows { get; set; }
        public List<List<StandaloneTableCell>> CellGrid { get; set; }
        public string TableCaption { get; set; }
        public string TableStylePreset { get; set; }
        public double TableWidthMm { get; set; }
        public double TableHorzOffsetMm { get; set; }
        public double TableVertOffsetMm { get; set; }
        public bool TableTreatAsChar { get; set; }
        public bool RepeatHeader { get; set; }
        // Whether the first row is saved as a header row (bold, header=1). Disabled for form tables.
        public bool FirstRowIsHeader { get; set; }
        // Column widths and row heights in mm. Empty or 0 uses equal body width and default height.
        public List<double> ColumnWidthsMm { get; set; }
        public List<double> RowHeightsMm { get; set; }
        // Table horizontal alignment: LEFT, CENTER, RIGHT
        public string TableHorzAlign { get; set; }
        // Fields inside the paragraph
        public List<StandaloneField> Fields { get; set; }
        internal XElement SourceElement { get; set; }

        public string ImagePath { get; set; }
        public byte[] ImageBytes { get; set; }
        public double ImageWidthMm { get; set; }
        public double ImageHeightMm { get; set; }
        public string ImageCaption { get; set; }

        // Inline / Paragraph-level Signature or Signature Request metadata
        public byte[] SignatureImageBytes { get; set; }
        public double SignatureWidthMm { get; set; }
        public string SignatureSignerName { get; set; }
        public bool IsSignatureRequest { get; set; }
        public string SignatureRequestRecipient { get; set; }
        public string SignatureRequestRole { get; set; }
        public string SignatureRequestNote { get; set; }

        public StandaloneDocBlock()
        {
            StyleName = "바탕글";
            FontFamily = "함초롬바탕";
            FontSizePt = 10.0;
            CharRatio = 100;
            CharSpacing = 0;
            TextColor = "#000000";
            ShadeColor = "none";
            Alignment = "JUSTIFY";
            LineSpacingPercent = 160.0;
            NumberingType = "NONE";
            TableStylePreset = "default";
            TableTreatAsChar = true;
            RepeatHeader = true;
            FirstRowIsHeader = true;
            ColumnWidthsMm = new List<double>();
            RowHeightsMm = new List<double>();
            TableHorzAlign = "CENTER";
            Fields = new List<StandaloneField>();
            FirstLineVertPos = -1;
            LastLineVertPos = -1;
            InlineRuns = new List<StandaloneInlineRun>();
            LineSegTextPositions = new List<int>();
            LineSegHorzPositions = new List<int>();
        }

        public void ApplyStyleDef(HwpStyleDef style)
        {
            if (style == null) return;
            StyleName = style.Name;
            FontFamily = style.FontFamily;
            FontSizePt = style.FontSizePt;
            Bold = style.Bold;
            Italic = style.Italic;
            TextColor = style.TextColor;
            Alignment = style.Alignment;
            LineSpacingPercent = style.LineSpacingPercent;
            LeftIndentPt = style.LeftIndentPt;
            SpaceBeforePt = style.SpaceBeforePt;
            SpaceAfterPt = style.SpaceAfterPt;
            OutlineLevel = style.OutlineLevel;
            IsHeading = style.OutlineLevel > 0;
            if (style.OutlineLevel > 0) NumberingType = "OUTLINE";
        }

        public static StandaloneDocBlock CreateParagraph(string text = "", bool isHeading = false)
        {
            var b = new StandaloneDocBlock
            {
                Kind = StandaloneBlockKind.Paragraph,
                Text = text ?? "",
                IsHeading = isHeading
            };
            if (isHeading)
            {
                b.StyleName = "바탕글";
                b.FontFamily = "함초롬돋움";
                b.FontSizePt = 14.0;
                b.Bold = true;
                b.SpaceBeforePt = 6.0;
                b.SpaceAfterPt = 3.0;
            }
            return b;
        }

        public static StandaloneDocBlock CreatePageBreak()
        {
            return new StandaloneDocBlock
            {
                Kind = StandaloneBlockKind.PageBreak,
                Text = ""
            };
        }

        public static StandaloneDocBlock CreateImage(string path, byte[] bytes, double widthMm = 120.0, double heightMm = 80.0, string caption = "")
        {
            return new StandaloneDocBlock
            {
                Kind = StandaloneBlockKind.Image,
                ImagePath = path,
                ImageBytes = bytes,
                ImageWidthMm = widthMm,
                ImageHeightMm = heightMm,
                ImageCaption = caption ?? "",
                Alignment = "CENTER"
            };
        }

        public static StandaloneDocBlock CreateTable(List<string[]> rows, string stylePreset = "default")
        {
            var cleanRows = new List<string[]>();
            int maxCols = 0;
            if (rows != null)
            {
                foreach (var r in rows)
                {
                    if (r != null && r.Length > maxCols) maxCols = r.Length;
                }
                if (maxCols == 0) maxCols = 1;
                foreach (var r in rows)
                {
                    var rowArr = new string[maxCols];
                    for (int c = 0; c < maxCols; c++)
                        rowArr[c] = (r != null && c < r.Length && r[c] != null) ? r[c] : "";
                    cleanRows.Add(rowArr);
                }
            }
            if (cleanRows.Count == 0)
            {
                cleanRows.Add(new[] { "항목", "내용" });
                cleanRows.Add(new[] { "", "" });
            }
            HwpSecurity.ValidateTableDimensions(cleanRows.Count, maxCols > 0 ? maxCols : 2);

            var block = new StandaloneDocBlock
            {
                Kind = StandaloneBlockKind.Table,
                Rows = cleanRows,
                TableStylePreset = stylePreset ?? "default"
            };
            block.RebuildCellGridFromRows();
            block.ApplyTableStylePreset(block.TableStylePreset);
            return block;
        }

        public void RebuildCellGridFromRows()
        {
            if (Rows == null || Rows.Count == 0)
            {
                Rows = new List<string[]> { new[] { "" } };
            }
            int rCnt = Rows.Count;
            int cCnt = Rows.Max(r => r != null ? r.Length : 1);
            if (cCnt <= 0) cCnt = 1;
            HwpSecurity.ValidateTableDimensions(rCnt, cCnt);

            var newGrid = new List<List<StandaloneTableCell>>();
            for (int r = 0; r < rCnt; r++)
            {
                var rowList = new List<StandaloneTableCell>();
                var rArr = Rows[r] ?? new string[0];
                for (int c = 0; c < cCnt; c++)
                {
                    StandaloneTableCell existing = (CellGrid != null && r < CellGrid.Count && c < CellGrid[r].Count)
                        ? CellGrid[r][c]
                        : null;
                    var cell = existing != null ? existing.Clone() : new StandaloneTableCell();
                    cell.Text = c < rArr.Length ? (rArr[c] ?? "") : "";
                    if (existing == null && r == 0)
                    {
                        cell.BackgroundColor = "#F0F4F9";
                        cell.Bold = true;
                    }
                    rowList.Add(cell);
                }
                newGrid.Add(rowList);
            }
            CellGrid = newGrid;
        }

        public void SyncRowsFromCellGrid()
        {
            if (CellGrid == null || CellGrid.Count == 0) return;
            int rCnt = CellGrid.Count;
            int cCnt = CellGrid.Max(r => r.Count);
            var newRows = new List<string[]>();
            for (int r = 0; r < rCnt; r++)
            {
                var arr = new string[cCnt];
                for (int c = 0; c < cCnt; c++)
                {
                    arr[c] = c < CellGrid[r].Count ? (CellGrid[r][c].Text ?? "") : "";
                }
                newRows.Add(arr);
            }
            Rows = newRows;
        }

        public void EnsureCellGrid()
        {
            if (CellGrid == null || CellGrid.Count == 0 || (Rows != null && CellGrid.Count != Rows.Count))
            {
                RebuildCellGridFromRows();
            }
        }

        public void ApplyTableStylePreset(string preset)
        {
            EnsureCellGrid();
            TableStylePreset = preset ?? "default";
            string p = TableStylePreset.ToLowerInvariant();
            for (int r = 0; r < CellGrid.Count; r++)
            {
                for (int c = 0; c < CellGrid[r].Count; c++)
                {
                    var cell = CellGrid[r][c];
                    cell.ClearSideBorders();
                    if (p == "official" || p == "공문서")
                    {
                        cell.BackgroundColor = r == 0 ? "#EAEAEA" : "#FFFFFF";
                        cell.TextColor = "#000000";
                        cell.Bold = (r == 0);
                        cell.FontFamily = "함초롬바탕";
                        cell.BorderColor = "#000000";
                        cell.BorderWidthMm = (r == 0) ? 0.4 : 0.12;
                    }
                    else if (p == "blue" || p == "청색")
                    {
                        cell.BackgroundColor = r == 0 ? "#1F4E79" : (r % 2 == 1 ? "#FFFFFF" : "#F2F7FC");
                        cell.TextColor = r == 0 ? "#FFFFFF" : "#000000";
                        cell.Bold = (r == 0);
                        cell.BorderColor = "#9BC2E6";
                        cell.BorderWidthMm = 0.15;
                    }
                    else if (p == "gray" || p == "회색")
                    {
                        cell.BackgroundColor = r == 0 ? "#444B54" : (r % 2 == 1 ? "#FFFFFF" : "#F6F8FA");
                        cell.TextColor = r == 0 ? "#FFFFFF" : "#111111";
                        cell.Bold = (r == 0);
                        cell.BorderColor = "#ADB5BD";
                        cell.BorderWidthMm = 0.15;
                    }
                    else if (p == "academic" || p == "학술")
                    {
                        cell.BackgroundColor = "#FFFFFF";
                        cell.TextColor = "#000000";
                        cell.Bold = (r == 0);
                        cell.BorderColor = "#000000";
                        cell.BorderWidthMm = (r == 0 || r == CellGrid.Count - 1) ? 0.4 : 0.12;
                    }
                    else
                    {
                        cell.BackgroundColor = r == 0 ? "#F0F4F9" : "#FFFFFF";
                        cell.TextColor = "#000000";
                        cell.Bold = (r == 0);
                        cell.BorderColor = "#6E7781";
                        cell.BorderWidthMm = 0.12;
                    }
                }
            }
        }

        public bool MergeCells(int r1, int c1, int r2, int c2)
        {
            EnsureCellGrid();
            int minR = Math.Max(0, Math.Min(r1, r2));
            int maxR = Math.Min(CellGrid.Count - 1, Math.Max(r1, r2));
            int colCnt = CellGrid[0].Count;
            int minC = Math.Max(0, Math.Min(c1, c2));
            int maxC = Math.Min(colCnt - 1, Math.Max(c1, c2));
            if (minR == maxR && minC == maxC) return false;

            var texts = new List<string>();
            for (int r = minR; r <= maxR; r++)
            {
                for (int c = minC; c <= maxC; c++)
                {
                    var cell = CellGrid[r][c];
                    if (!cell.IsMergedHidden && !string.IsNullOrWhiteSpace(cell.Text))
                        texts.Add(cell.Text.Trim());
                    if (r == minR && c == minC)
                    {
                        cell.RowSpan = maxR - minR + 1;
                        cell.ColSpan = maxC - minC + 1;
                        cell.IsMergedHidden = false;
                        cell.MergedMasterRow = -1;
                        cell.MergedMasterCol = -1;
                    }
                    else
                    {
                        cell.RowSpan = 1;
                        cell.ColSpan = 1;
                        cell.IsMergedHidden = true;
                        cell.MergedMasterRow = minR;
                        cell.MergedMasterCol = minC;
                        cell.Text = "";
                    }
                }
            }
            CellGrid[minR][minC].Text = string.Join(" ", texts.ToArray());
            SyncRowsFromCellGrid();
            return true;
        }

        public bool SplitCell(int row, int col, int splitRows, int splitCols)
        {
            EnsureCellGrid();
            if (row < 0 || row >= CellGrid.Count || col < 0 || col >= CellGrid[0].Count) return false;
            var target = CellGrid[row][col];
            if (target.IsMergedHidden && target.MergedMasterRow >= 0 && target.MergedMasterCol >= 0)
            {
                row = target.MergedMasterRow;
                col = target.MergedMasterCol;
                target = CellGrid[row][col];
            }

            if (target.RowSpan > 1 || target.ColSpan > 1)
            {
                int rEnd = Math.Min(CellGrid.Count - 1, row + target.RowSpan - 1);
                int cEnd = Math.Min(CellGrid[0].Count - 1, col + target.ColSpan - 1);
                target.RowSpan = 1;
                target.ColSpan = 1;
                for (int r = row; r <= rEnd; r++)
                {
                    for (int c = col; c <= cEnd; c++)
                    {
                        CellGrid[r][c].IsMergedHidden = false;
                        CellGrid[r][c].MergedMasterRow = -1;
                        CellGrid[r][c].MergedMasterCol = -1;
                        CellGrid[r][c].RowSpan = 1;
                        CellGrid[r][c].ColSpan = 1;
                    }
                }
                SyncRowsFromCellGrid();
                return true;
            }

            bool changed = false;
            if (splitRows > 1)
            {
                for (int k = 1; k < splitRows; k++)
                {
                    InsertRowAt(row + k);
                    changed = true;
                }
            }
            if (splitCols > 1)
            {
                for (int k = 1; k < splitCols; k++)
                {
                    InsertColumnAt(col + k);
                    changed = true;
                }
            }
            SyncRowsFromCellGrid();
            return changed;
        }

        public void InsertRowAt(int idx)
        {
            EnsureCellGrid();
            int cCnt = CellGrid[0].Count;
            int clamped = Math.Max(0, Math.Min(CellGrid.Count, idx));
            var newRow = new List<StandaloneTableCell>();
            for (int c = 0; c < cCnt; c++)
            {
                var proto = CellGrid[Math.Max(0, clamped - 1)][c].Clone();
                proto.Text = "";
                proto.RowSpan = 1;
                proto.ColSpan = 1;
                proto.IsMergedHidden = false;
                proto.Bold = false;
                proto.BackgroundColor = "#FFFFFF";
                newRow.Add(proto);
            }
            CellGrid.Insert(clamped, newRow);
            SyncRowsFromCellGrid();
        }

        public void InsertColumnAt(int idx)
        {
            EnsureCellGrid();
            int cCnt = CellGrid[0].Count;
            int clamped = Math.Max(0, Math.Min(cCnt, idx));
            for (int r = 0; r < CellGrid.Count; r++)
            {
                var proto = CellGrid[r][Math.Max(0, clamped - 1)].Clone();
                proto.Text = "";
                proto.RowSpan = 1;
                proto.ColSpan = 1;
                proto.IsMergedHidden = false;
                CellGrid[r].Insert(clamped, proto);
            }
            SyncRowsFromCellGrid();
        }

        public void DeleteRowAt(int idx)
        {
            EnsureCellGrid();
            if (CellGrid.Count <= 1) return;
            int clamped = Math.Max(0, Math.Min(CellGrid.Count - 1, idx));
            CellGrid.RemoveAt(clamped);
            SyncRowsFromCellGrid();
        }

        public void DeleteColumnAt(int idx)
        {
            EnsureCellGrid();
            if (CellGrid[0].Count <= 1) return;
            int clamped = Math.Max(0, Math.Min(CellGrid[0].Count - 1, idx));
            for (int r = 0; r < CellGrid.Count; r++)
            {
                CellGrid[r].RemoveAt(clamped);
            }
            SyncRowsFromCellGrid();
        }

        public void ApplyFormulaRow(bool isAverage)
        {
            EnsureCellGrid();
            int rCnt = CellGrid.Count;
            int cCnt = CellGrid[0].Count;
            if (rCnt < 2) return;

            string label = isAverage ? "평균" : "합계";
            int targetRow = rCnt - 1;
            string firstCell = (CellGrid[targetRow][0].Text ?? "").Trim();
            if (!firstCell.Equals("합계") && !firstCell.Equals("평균") && !string.IsNullOrEmpty(firstCell))
            {
                InsertRowAt(rCnt);
                targetRow = CellGrid.Count - 1;
            }
            CellGrid[targetRow][0].Text = label;
            CellGrid[targetRow][0].Bold = true;
            CellGrid[targetRow][0].BackgroundColor = "#F0F4F9";

            for (int c = 1; c < cCnt; c++)
            {
                double sum = 0;
                int count = 0;
                for (int r = 0; r < targetRow; r++)
                {
                    string raw = (CellGrid[r][c].Text ?? "").Replace(",", "").Replace("원", "").Replace("%", "").Trim();
                    double v;
                    if (double.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out v))
                    {
                        sum += v;
                        count++;
                    }
                }
                if (count > 0)
                {
                    double val = isAverage ? (sum / count) : sum;
                    CellGrid[targetRow][c].Text = (Math.Abs(val - Math.Round(val)) < 0.001)
                        ? ((long)Math.Round(val)).ToString("N0")
                        : val.ToString("N2");
                    CellGrid[targetRow][c].Bold = true;
                    CellGrid[targetRow][c].BackgroundColor = "#F0F4F9";
                }
            }
            SyncRowsFromCellGrid();
        }
    }

    // =========================================================================
    // 2. StandaloneHwpDocument — Full HWP/HWPX/HML/PDF/PNG Engine & Host
    // =========================================================================

    public partial class StandaloneHwpDocument
    {
        public string FilePath { get; set; }
        public string Title
        {
            get { return string.IsNullOrEmpty(FilePath) ? "빈 문서 1.hwpx" : System.IO.Path.GetFileName(FilePath); }
        }

        public HwpPageSetup PageSetup { get; private set; }
        public List<HwpStyleDef> Styles { get; private set; }
        public List<StandaloneDocBlock> Blocks { get; private set; }
        public List<StandaloneFootnote> Footnotes { get; private set; }

        public string DocSummaryTitle { get; set; }
        public string DocSummarySubject { get; set; }
        public string DocSummaryAuthor { get; set; }
        public string DocSummaryKeywords { get; set; }

        public string SelectedText { get; set; }
        public int ActiveBlockIndex { get; set; }
        public int ActiveTableRow { get; set; }
        public int ActiveTableCol { get; set; }

        public event Action DocumentChanged;

        private readonly Dictionary<string, byte[]> _preservedHwpxEntries = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        private const int MaxUndoDepth = 50;
        private const string SnapshotDelim = "\n<!--__HWPAI_SNAP_SEP__-->\n";
        private readonly Stack<string> _undoStack = new Stack<string>();
        private readonly Stack<string> _redoStack = new Stack<string>();
        private bool _suppressUndoPush;

        static StandaloneHwpDocument()
        {
            try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { }
        }

        public StandaloneHwpDocument()
        {
            PageSetup = new HwpPageSetup();
            Styles = HwpStyleDef.CreateBuiltInStyles();
            Blocks = new List<StandaloneDocBlock>();
            Footnotes = new List<StandaloneFootnote>();
            DocSummaryAuthor = Environment.UserName ?? "사용자";
            ResetToNewDocument();
        }

        private string BuildFullUndoSnapshot()
        {
            string hdrXml;
            string secXml = BuildHwpxSection0AndHeaderXml(out hdrXml);
            return (hdrXml ?? "") + SnapshotDelim + (secXml ?? "");
        }

        private void RestoreFullUndoSnapshot(string snap)
        {
            if (string.IsNullOrEmpty(snap)) return;
            var backupBlocks = new List<StandaloneDocBlock>(Blocks);
            var backupNotes = new List<StandaloneFootnote>(Footnotes);
            try
            {
                Blocks.Clear();
                Footnotes.Clear();
                int sepIdx = snap.IndexOf(SnapshotDelim, StringComparison.Ordinal);
                if (sepIdx >= 0)
                {
                    string hdr = snap.Substring(0, sepIdx);
                    string sec = snap.Substring(sepIdx + SnapshotDelim.Length);
                    _loadedCharPrs.Clear();
                    _loadedParaPrs.Clear();
                    _loadedBorderFillBgs.Clear();
            _loadedBorderFills.Clear();
                    if (!string.IsNullOrEmpty(hdr)) ParseHwpxHeaderXml(hdr);
                    if (!string.IsNullOrEmpty(sec)) ParseHwpxSectionXml(sec);
                }
                else
                {
                    ParseHwpxSectionXml(snap);
                }
                if (Blocks.Count == 0) Blocks.Add(StandaloneDocBlock.CreateParagraph(""));
            }
            catch
            {
                Blocks.Clear();
                Blocks.AddRange(backupBlocks);
                Footnotes.Clear();
                Footnotes.AddRange(backupNotes);
                throw;
            }
        }

        private static void PushWithCap(Stack<string> stack, string item)
        {
            if (stack.Count >= MaxUndoDepth)
            {
                string[] arr = stack.ToArray(); // top-to-bottom
                stack.Clear();
                for (int i = Math.Min(arr.Length - 2, MaxUndoDepth - 2); i >= 0; i--)
                    stack.Push(arr[i]);
            }
            stack.Push(item);
        }

        public void PushUndoSnapshot()
        {
            if (_suppressUndoPush) return;
            try
            {
                string snap = BuildFullUndoSnapshot();
                if (_undoStack.Count == 0 || _undoStack.Peek() != snap)
                {
                    PushWithCap(_undoStack, snap);
                    _redoStack.Clear();
                }
            }
            catch { }
        }

        public bool Undo()
        {
            if (_undoStack.Count == 0) return false;
            try
            {
                _suppressUndoPush = true;
                string currentSnap = BuildFullUndoSnapshot();
                string prev = _undoStack.Pop();
                RestoreFullUndoSnapshot(prev);
                PushWithCap(_redoStack, currentSnap);
                NotifyChanged();
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                _suppressUndoPush = false;
            }
        }

        public bool Redo()
        {
            if (_redoStack.Count == 0) return false;
            try
            {
                _suppressUndoPush = true;
                string currentSnap = BuildFullUndoSnapshot();
                string next = _redoStack.Pop();
                RestoreFullUndoSnapshot(next);
                PushWithCap(_undoStack, currentSnap);
                NotifyChanged();
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                _suppressUndoPush = false;
            }
        }

        public void ResetToNewDocument(string initialText = "")
        {
            FilePath = null;
            _preservedHwpxEntries.Clear();
            ResetLosslessState();
            _undoStack.Clear();
            _redoStack.Clear();
            PageSetup.ResetToHwpDefault();
            Styles = HwpStyleDef.CreateBuiltInStyles();
            Blocks.Clear();
            Footnotes.Clear();
            ActiveBlockIndex = 0;
            ActiveTableRow = 0;
            ActiveTableCol = 0;

            if (!string.IsNullOrEmpty(initialText))
            {
                foreach (string line in initialText.Replace("\r\n", "\n").Split('\n'))
                {
                    Blocks.Add(StandaloneDocBlock.CreateParagraph(line));
                }
            }
            else
            {
                Blocks.Add(StandaloneDocBlock.CreateParagraph(""));
            }
            NotifyChanged();
        }

        public void ApplyDocumentTemplate(string templateKey)
        {
            PushUndoSnapshot();
            ResetLosslessState();
            Blocks.Clear();
            Footnotes.Clear();
            PageSetup.ResetToHwpDefault();
            string key = (templateKey ?? "official").ToLowerInvariant();

            if (key == "official" || key == "공문서")
            {
                PageSetup.ApplyMarginPreset("official");
                PageSetup.PageNumberPos = HwpPageNumberPosition.BottomCenter;
                PageSetup.PageNumberSideHyphen = true;

                var h1 = StandaloneDocBlock.CreateParagraph("행정기관명 / 기관 로고", true);
                h1.Alignment = "CENTER";
                h1.FontSizePt = 18.0;
                Blocks.Add(h1);

                var recv = StandaloneDocBlock.CreateParagraph("수신  내부결재");
                recv.FontSizePt = 11.0;
                Blocks.Add(recv);

                var title = StandaloneDocBlock.CreateParagraph("제목  2026년도 주요 업무 추진 계획 보고", true);
                title.FontSizePt = 13.0;
                Blocks.Add(title);

                Blocks.Add(StandaloneDocBlock.CreateParagraph("1. 관련 근거: 기획조정실-2026-0101호(2026. 10. 20.)"));
                Blocks.Add(StandaloneDocBlock.CreateParagraph("2. 위 호와 관련하여 세부 추진 계획 및 예산 편성 내역을 아래와 같이 보고합니다."));

                var tbl = StandaloneDocBlock.CreateTable(new List<string[]>
                {
                    new[] { "구분", "세부 사업명", "추진 일정", "소요 예산(천원)", "담당 부서" },
                    new[] { "1", "핵심 기술 고도화", "2026.10 ~ 2026.11", "45,000", "연구개발팀" },
                    new[] { "2", "시스템 통합 및 검증", "2026.11 ~ 2026.12", "30,000", "품질보증팀" },
                    new[] { "합계", "총 2개 과업", "-", "75,000", "-" }
                }, "official");
                tbl.TableCaption = "<표 1> 주요 세부 사업 및 소요 예산";
                Blocks.Add(tbl);

                Blocks.Add(StandaloneDocBlock.CreateParagraph("붙임  1. 세부 사업 추진 계획서 1부.  끝."));
            }
            else if (key == "report" || key == "보고서")
            {
                PageSetup.ApplyMarginPreset("report");
                PageSetup.HeaderText = "2026 연구개발 결과 보고서";
                PageSetup.PageNumberPos = HwpPageNumberPosition.BottomCenter;

                var t = StandaloneDocBlock.CreateParagraph("연구개발 최종 결과 보고서", true);
                t.Alignment = "CENTER";
                t.FontSizePt = 20.0;
                Blocks.Add(t);

                var s1 = StandaloneDocBlock.CreateParagraph("I. 연구 개요 및 목적", true);
                s1.ApplyStyleDef(Styles.FirstOrDefault(s => s.Name == "개요 1"));
                Blocks.Add(s1);
                Blocks.Add(StandaloneDocBlock.CreateParagraph("본 보고서는 차세대 독립 문서 엔진 아키텍처의 설계 및 성능 검증 결과를 기술한다."));

                var s2 = StandaloneDocBlock.CreateParagraph("II. 주요 성과 및 비교표", true);
                s2.ApplyStyleDef(Styles.FirstOrDefault(s => s.Name == "개요 1"));
                Blocks.Add(s2);

                var tbl = StandaloneDocBlock.CreateTable(new List<string[]>
                {
                    new[] { "평가 항목", "기존 방식", "개선 방식", "향상률" },
                    new[] { "초기 기동 시간", "3,200 ms", "180 ms", "94.3% 단축" },
                    new[] { "메모리 점유율", "420 MB", "48 MB", "88.5% 절감" }
                }, "blue");
                tbl.TableCaption = "<표 1> 아키텍처 개선 전후 성능 비교";
                Blocks.Add(tbl);

                AddFootnote("본 수치는 동일 하드웨어(Windows 11, 125% DPI) 환경에서 10회 반복 측정한 평균값임.", "FOOTNOTE");
            }
            else if (key == "minutes" || key == "회의록")
            {
                PageSetup.ApplyMarginPreset("default");
                PageSetup.PageNumberPos = HwpPageNumberPosition.BottomCenter;

                var t = StandaloneDocBlock.CreateParagraph("정기 추진위원회 회의록", true);
                t.Alignment = "CENTER";
                t.FontSizePt = 18.0;
                Blocks.Add(t);

                var infoTbl = StandaloneDocBlock.CreateTable(new List<string[]>
                {
                    new[] { "회의 일시", "2026년 10월 20일 (화) 14:00 ~ 16:00", "장소", "대회의실 (3층)" },
                    new[] { "참석 인원", "위원장 외 8명", "작성자", "간사" },
                    new[] { "회의 안건", "2026년 하반기 중점 과제 점검 및 의결", "비고", "정기회의" }
                }, "gray");
                Blocks.Add(infoTbl);

                Blocks.Add(StandaloneDocBlock.CreateParagraph("1. 주요 논의 사항", true));
                Blocks.Add(StandaloneDocBlock.CreateParagraph("가. 제1호 안건: 분과별 추진 실적 점검 및 보완 대책 논의"));
                Blocks.Add(StandaloneDocBlock.CreateParagraph("나. 제2호 안건: 차기 일정 및 예산 배분 확정"));
            }
            else if (key == "paper2col" || key == "학술논문")
            {
                PageSetup.ApplyMarginPreset("narrow");
                PageSetup.ColumnCount = 2;
                PageSetup.ColumnGapMm = 8.0;
                PageSetup.ColumnDivideLine = true;
                PageSetup.HeaderText = "한국컴퓨터정보학회 논문지 제31권 제10호";
                PageSetup.PageNumberPos = HwpPageNumberPosition.BottomCenter;

                var t = StandaloneDocBlock.CreateParagraph("클린룸 기반 독립 OWPML/HWP 5.0 문서 엔진 설계 및 구현", true);
                t.Alignment = "CENTER";
                t.FontSizePt = 15.0;
                Blocks.Add(t);

                Blocks.Add(StandaloneDocBlock.CreateParagraph("요약(Abstract): 본 논문에서는 상용 오피스 바이너리 의존성 없이 국가표준 HWPX(OWPML) 및 HWP 5.0 복합 문서를 완벽히 처리하는 독립 워드프로세서 엔진을 제안한다."));
                Blocks.Add(StandaloneDocBlock.CreateParagraph("1. 서론 (Introduction)", true));
                Blocks.Add(StandaloneDocBlock.CreateParagraph("전자문서 표준화와 경량 실행 환경의 중요성이 높아짐에 따라, 쪽 설정·다단·표 병합·각주 등 핵심 조판 기능을 내장한 독립 편집 시스템이 요구된다."));
                Blocks.Add(StandaloneDocBlock.CreateParagraph("2. 시스템 아키텍처 (Architecture)", true));
                Blocks.Add(StandaloneDocBlock.CreateParagraph("제안하는 시스템은 1/7200 인치 기반의 HWPUNIT 정밀 좌표계를 사용하며, 실시간 다단 레이아웃과 PDF 1.4 네이티브 출력을 지원한다."));
            }
            NotifyChanged();
        }

        public StandaloneFootnote AddFootnote(string text, string noteType = "FOOTNOTE", int ownerBlockIdx = -1)
        {
            PushUndoSnapshot();
            if (ownerBlockIdx < 0)
            {
                ownerBlockIdx = ActiveBlockIndex;
                if (ownerBlockIdx <= 0 || ownerBlockIdx >= Blocks.Count || Blocks[ownerBlockIdx].Kind != StandaloneBlockKind.Paragraph)
                {
                    for (int i = Blocks.Count - 1; i >= 0; i--)
                    {
                        if (Blocks[i].Kind == StandaloneBlockKind.Paragraph)
                        {
                            ownerBlockIdx = i;
                            break;
                        }
                    }
                }
            }
            var fn = new StandaloneFootnote
            {
                Number = Footnotes.Count + 1,
                NoteType = string.IsNullOrEmpty(noteType) ? "FOOTNOTE" : noteType.ToUpperInvariant(),
                Text = text ?? "",
                OwnerBlockIndex = Math.Max(0, ownerBlockIdx)
            };
            Footnotes.Add(fn);
            XmlAddFootnote(fn);
            NotifyChanged();
            return fn;
        }

        public void GetDocumentStatistics(out int charWithSpaces, out int charWithoutSpaces, out int wordCount, out int lineCount, out int paraCount, out int tableCount, out int pageEstimate, out double wongojiCount)
        {
            charWithSpaces = 0;
            charWithoutSpaces = 0;
            wordCount = 0;
            lineCount = 0;
            paraCount = 0;
            tableCount = 0;
            int manualPageBreaks = 0;

            foreach (var b in Blocks)
            {
                if (b.Kind == StandaloneBlockKind.PageBreak)
                {
                    manualPageBreaks++;
                    continue;
                }
                if (b.Kind == StandaloneBlockKind.Paragraph)
                {
                    paraCount++;
                    string t = b.Text ?? "";
                    charWithSpaces += t.Length;
                    charWithoutSpaces += t.Count(ch => !char.IsWhiteSpace(ch));
                    wordCount += Regex.Matches(t, @"\S+", RegexOptions.None, HwpSecurity.RegexTimeout).Count;
                    int lines = Math.Max(1, t.Split('\n').Length + (t.Length / 45));
                    lineCount += lines;
                    if (b.PageBreakBefore) manualPageBreaks++;
                }
                else if (b.Kind == StandaloneBlockKind.Table && b.Rows != null)
                {
                    tableCount++;
                    lineCount += b.Rows.Count * 2;
                    foreach (var r in b.Rows)
                    {
                        foreach (var c in r)
                        {
                            string ct = c ?? "";
                            charWithSpaces += ct.Length;
                            charWithoutSpaces += ct.Count(ch => !char.IsWhiteSpace(ch));
                            wordCount += Regex.Matches(ct, @"\S+", RegexOptions.None, HwpSecurity.RegexTimeout).Count;
                        }
                    }
                }
            }
            wongojiCount = Math.Round(charWithSpaces / 200.0, 1);
            int linesPerCol = Math.Max(15, (int)(PageSetup.ContentHeightMm / 6.5));
            int linesPerPage = linesPerCol * Math.Max(1, PageSetup.ColumnCount);
            pageEstimate = Math.Max(1, manualPageBreaks + (int)Math.Ceiling((double)Math.Max(1, lineCount) / linesPerPage));
        }

        public void NotifyChanged()
        {
            var handler = DocumentChanged;
            if (handler != null)
            {
                try { handler(); } catch { }
            }
        }

        private static string XmlEscape(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            string clean = HwpSecurity.StripInvalidXmlChars(s);
            return clean.Replace("&", "&amp;")
                        .Replace("<", "&lt;")
                        .Replace(">", "&gt;")
                        .Replace("\"", "&quot;")
                        .Replace("'", "&apos;");
        }

        // ==================== Document Operations ====================

        public string ReadDocumentContext(out bool isSelection, out string docTitle)
        {
            docTitle = Title;
            if (!string.IsNullOrEmpty(SelectedText))
            {
                isSelection = true;
                return SelectedText;
            }
            isSelection = false;
            return ToStructuredContextText();
        }

        public string ToStructuredContextText()
        {
            var sb = new StringBuilder();
            sb.AppendFormat(CultureInfo.InvariantCulture, "[Page Setup: {0} ({1:F1}x{2:F1}mm, {3}), margins T{4:F1}/B{5:F1}/L{6:F1}/R{7:F1}/H{8:F1}/F{9:F1}/G{10:F1}mm, {11} column(s)",
                PageSetup.PaperType, PageSetup.EffectiveWidthMm, PageSetup.EffectiveHeightMm,
                PageSetup.IsLandscape ? "landscape" : "portrait",
                PageSetup.MarginTopMm, PageSetup.MarginBottomMm, PageSetup.MarginLeftMm, PageSetup.MarginRightMm,
                PageSetup.MarginHeaderMm, PageSetup.MarginFooterMm, PageSetup.MarginGutterMm,
                PageSetup.ColumnCount);
            if (!string.IsNullOrEmpty(PageSetup.HeaderText))
                sb.AppendFormat(", header=\"{0}\"", PageSetup.HeaderText);
            if (!string.IsNullOrEmpty(PageSetup.FooterText))
                sb.AppendFormat(", footer=\"{0}\"", PageSetup.FooterText);
            if (PageSetup.PageNumberPos != HwpPageNumberPosition.None)
                sb.AppendFormat(", pageNumber={0}", PageSetup.PageNumberPos);
            sb.AppendLine("]");

            var tables = GetDocumentTablesSnapshot();
            if (tables.Count > 0)
            {
                foreach (var t in tables)
                {
                    int cols = t.Rows.Max(r => r.Length);
                    sb.AppendFormat("[Table #{0} ({1}x{2}, {3} empty cell(s))]{4}", t.Index, t.Rows.Count, cols, t.EmptyCellCount, Environment.NewLine);
                    foreach (var row in t.Rows)
                    {
                        string[] cells = row.Select(c => string.IsNullOrEmpty(c) ? "(empty)" : c).ToArray();
                        sb.AppendLine("| " + string.Join(" | ", cells) + " |");
                    }
                    sb.AppendLine();
                }
            }

            var paraLines = new List<string>();
            foreach (var b in Blocks)
            {
                if (b.Kind == StandaloneBlockKind.Paragraph && !string.IsNullOrEmpty(b.Text))
                {
                    paraLines.Add(b.Text);
                }
            }
            if (paraLines.Count > 0)
            {
                if (tables.Count > 0) sb.AppendLine("[Body Paragraphs]");
                sb.AppendLine(string.Join(Environment.NewLine, paraLines.ToArray()));
            }

            if (Footnotes.Count > 0)
            {
                sb.AppendLine("[Footnotes]");
                foreach (var fn in Footnotes)
                {
                    sb.AppendFormat("{0}) [{1}] {2}{3}", fn.Number, fn.NoteType, fn.Text, Environment.NewLine);
                }
            }
            return sb.ToString().Trim();
        }

        public string ToMarkdown()
        {
            var sb = new StringBuilder();
            foreach (var b in Blocks)
            {
                if (b.Kind == StandaloneBlockKind.Paragraph)
                {
                    if (!string.IsNullOrEmpty(b.Text))
                    {
                        if (b.IsHeading || b.OutlineLevel > 0)
                        {
                            int lvl = Math.Max(1, Math.Min(6, b.OutlineLevel > 0 ? b.OutlineLevel : 2));
                            sb.AppendLine(new string('#', lvl) + " " + b.Text);
                        }
                        else
                        {
                            sb.AppendLine(b.Text);
                        }
                    }
                    else
                    {
                        sb.AppendLine();
                    }
                }
                else if (b.Kind == StandaloneBlockKind.PageBreak)
                {
                    sb.AppendLine("\n---\n");
                }
                else if (b.Kind == StandaloneBlockKind.Table && b.Rows != null && b.Rows.Count > 0)
                {
                    if (!string.IsNullOrEmpty(b.TableCaption))
                        sb.AppendLine("*" + b.TableCaption + "*");
                    int cols = b.Rows.Max(r => r.Length);
                    for (int r = 0; r < b.Rows.Count; r++)
                    {
                        var row = b.Rows[r];
                        sb.AppendLine("| " + string.Join(" | ", row.Select(c => (c ?? "").Replace("|", "\\|")).ToArray()) + " |");
                        if (r == 0)
                        {
                            sb.AppendLine("| " + string.Join(" | ", Enumerable.Repeat("---", cols).ToArray()) + " |");
                        }
                    }
                    sb.AppendLine();
                }
            }
            if (Footnotes.Count > 0)
            {
                sb.AppendLine();
                foreach (var fn in Footnotes)
                {
                    sb.AppendFormat("[^{0}]: {1}{2}", fn.Number, fn.Text, Environment.NewLine);
                }
            }
            return sb.ToString().Trim();
        }

        public string ToJson()
        {
            var sb = new StringBuilder();
            sb.Append("{\"title\":\"").Append(EscapeJson(Title)).Append("\",");
            sb.Append("\"pageSetup\":{");
            sb.AppendFormat(CultureInfo.InvariantCulture,
                "\"paperType\":\"{0}\",\"widthMm\":{1:F1},\"heightMm\":{2:F1},\"landscape\":{3},\"topMm\":{4:F1},\"bottomMm\":{5:F1},\"leftMm\":{6:F1},\"rightMm\":{7:F1},\"headerMm\":{8:F1},\"footerMm\":{9:F1},\"gutterMm\":{10:F1},\"columns\":{11},\"headerText\":\"{12}\",\"footerText\":\"{13}\",\"pageNumberPos\":\"{14}\"",
                EscapeJson(PageSetup.PaperType), PageSetup.EffectiveWidthMm, PageSetup.EffectiveHeightMm,
                PageSetup.IsLandscape ? "true" : "false",
                PageSetup.MarginTopMm, PageSetup.MarginBottomMm, PageSetup.MarginLeftMm, PageSetup.MarginRightMm,
                PageSetup.MarginHeaderMm, PageSetup.MarginFooterMm, PageSetup.MarginGutterMm,
                PageSetup.ColumnCount, EscapeJson(PageSetup.HeaderText), EscapeJson(PageSetup.FooterText),
                PageSetup.PageNumberPos);
            sb.Append("},\"blocks\":[");
            for (int i = 0; i < Blocks.Count; i++)
            {
                var b = Blocks[i];
                if (i > 0) sb.Append(",");
                if (b.Kind == StandaloneBlockKind.Paragraph)
                {
                    var stDef = Styles.FirstOrDefault(s => s.Name == b.StyleName || s.EngName == b.StyleName);
                    string styleOut = (stDef != null && !string.IsNullOrEmpty(stDef.EngName)) ? stDef.EngName : b.StyleName;
                    sb.AppendFormat(CultureInfo.InvariantCulture,
                        "{{\"kind\":\"paragraph\",\"style\":\"{0}\",\"font\":\"{1}\",\"sizePt\":{2:F1},\"bold\":{3},\"align\":\"{4}\",\"text\":\"{5}\"}}",
                        EscapeJson(styleOut), EscapeJson(b.FontFamily), b.FontSizePt,
                        b.Bold ? "true" : "false", EscapeJson(b.Alignment), EscapeJson(b.Text ?? ""));
                }
                else if (b.Kind == StandaloneBlockKind.PageBreak)
                {
                    sb.Append("{\"kind\":\"pageBreak\"}");
                }
                else if (b.Kind == StandaloneBlockKind.Table && b.Rows != null)
                {
                    sb.Append("{\"kind\":\"table\",\"caption\":\"").Append(EscapeJson(b.TableCaption ?? "")).Append("\",\"rows\":[");
                    for (int r = 0; r < b.Rows.Count; r++)
                    {
                        if (r > 0) sb.Append(",");
                        sb.Append("[");
                        var row = b.Rows[r] ?? new string[0];
                        for (int c = 0; c < row.Length; c++)
                        {
                            if (c > 0) sb.Append(",");
                            sb.Append("\"").Append(EscapeJson(row[c] ?? "")).Append("\"");
                        }
                        sb.Append("]");
                    }
                    sb.Append("]}");
                }
            }
            sb.Append("],\"footnotes\":[");
            for (int i = 0; i < Footnotes.Count; i++)
            {
                if (i > 0) sb.Append(",");
                sb.AppendFormat("{{\"number\":{0},\"type\":\"{1}\",\"text\":\"{2}\"}}",
                    Footnotes[i].Number, EscapeJson(Footnotes[i].NoteType), EscapeJson(Footnotes[i].Text));
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private static string EscapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            foreach (char ch in s)
            {
                switch (ch)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    default:
                        if (ch < 0x20) sb.AppendFormat(CultureInfo.InvariantCulture, "\\u{0:x4}", (int)ch);
                        else sb.Append(ch);
                        break;
                }
            }
            return sb.ToString();
        }

        public List<HmlTableInfo> GetDocumentTablesSnapshot()
        {
            var list = new List<HmlTableInfo>();
            int idx = 1;
            foreach (var b in Blocks)
            {
                if (b.Kind == StandaloneBlockKind.Table && b.Rows != null && b.Rows.Count > 0)
                {
                    b.SyncRowsFromCellGrid();
                    var info = new HmlTableInfo
                    {
                        Index = idx++,
                        Rows = new List<string[]>(),
                        FirstNonEmptyCell = null,
                        EmptyCellCount = 0
                    };
                    foreach (var r in b.Rows)
                    {
                        var copy = new string[r.Length];
                        for (int c = 0; c < r.Length; c++)
                        {
                            string val = (r[c] ?? "").Trim();
                            copy[c] = val;
                            if (string.IsNullOrEmpty(val)) info.EmptyCellCount++;
                            else if (info.FirstNonEmptyCell == null) info.FirstNonEmptyCell = val;
                        }
                        info.Rows.Add(copy);
                    }
                    list.Add(info);
                }
            }
            return list;
        }

        public bool InsertTextAtCursor(string text, out string errorMsg, string targetHint, string promptToClean, bool hadSelectionBefore)
        {
            errorMsg = null;
            if (string.IsNullOrEmpty(text))
            {
                errorMsg = "Text to insert is empty.";
                return false;
            }
            PushUndoSnapshot();

            if (!string.IsNullOrEmpty(promptToClean))
            {
                RemoveAccidentalPromptParagraph(promptToClean);
            }

            if (hadSelectionBefore && !string.IsNullOrEmpty(SelectedText))
            {
                string err;
                if (ReplaceTextInDocument(SelectedText, text, out err))
                {
                    SelectedText = null;
                    return true;
                }
            }

            string[] lines = text.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');

            XElement reuseEmptyPEl = null;
            if (Blocks.Count == 1 && Blocks[0].Kind == StandaloneBlockKind.Paragraph && string.IsNullOrEmpty(Blocks[0].Text))
            {
                if (HasLosslessHwpxDom && Blocks[0].SourceElement != null &&
                    _hwpxSectionDocs.Values.Sum(d => d.Root != null ? d.Root.Elements(HpNs + "p").Count() : 0) == 1 &&
                    !Blocks[0].SourceElement.Descendants(HpNs + "rect").Any() &&
                    !Blocks[0].SourceElement.Descendants(HpNs + "pic").Any())
                {
                    reuseEmptyPEl = Blocks[0].SourceElement;
                }
                Blocks.Clear();
            }

            int insertIdx = Blocks.Count;
            XElement anchorPEl = null;
            if (!string.IsNullOrEmpty(targetHint) && targetHint.StartsWith("after:", StringComparison.OrdinalIgnoreCase))
            {
                string anchor = targetHint.Substring(6).Trim();
                if (!string.IsNullOrEmpty(anchor))
                {
                    for (int i = 0; i < Blocks.Count; i++)
                    {
                        if (Blocks[i].Kind == StandaloneBlockKind.Paragraph &&
                            (Blocks[i].Text ?? "").IndexOf(anchor, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            insertIdx = i + 1;
                            anchorPEl = Blocks[i].SourceElement;
                            break;
                        }
                    }
                }
            }

            var addedBlocks = new List<StandaloneDocBlock>(lines.Length);
            foreach (string line in lines)
            {
                var paraBlk = StandaloneDocBlock.CreateParagraph(line);
                Blocks.Insert(insertIdx++, paraBlk);
                addedBlocks.Add(paraBlk);
            }
            XmlInsertParagraphs(addedBlocks, anchorPEl, reuseEmptyPEl);
            NotifyChanged();
            return true;
        }

        private void RemoveAccidentalPromptParagraph(string prompt)
        {
            string trimmed = (prompt ?? "").Trim();
            if (trimmed.Length < 4) return;
            for (int i = Blocks.Count - 1; i >= 0; i--)
            {
                if (Blocks[i].Kind == StandaloneBlockKind.Paragraph &&
                    string.Equals((Blocks[i].Text ?? "").Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    Blocks.RemoveAt(i);
                }
            }
        }

        private static string NormalizeSearchText(string text)
        {
            return (text ?? "").Replace("\r\n", "\n").Replace("\r", "\n");
        }

        public int CountTextOccurrencesInDocument(string searchText)
        {
            if (string.IsNullOrEmpty(searchText)) return 0;
            string normSearch = NormalizeSearchText(searchText);
            if (string.IsNullOrEmpty(normSearch)) return 0;

            int count = 0;
            foreach (var b in Blocks)
            {
                if (b.Kind == StandaloneBlockKind.Paragraph && !string.IsNullOrEmpty(b.Text))
                {
                    count += CountInString(b.Text, normSearch);
                }
                else if (b.Kind == StandaloneBlockKind.Table && b.Rows != null)
                {
                    b.SyncRowsFromCellGrid();
                    foreach (var r in b.Rows)
                    {
                        for (int c = 0; c < r.Length; c++)
                        {
                            if (!string.IsNullOrEmpty(r[c]))
                                count += CountInString(r[c], normSearch);
                        }
                    }
                }
            }
            return count;
        }

        private static int CountInString(string source, string target)
        {
            if (string.IsNullOrEmpty(target)) return 0;
            string normSrc = NormalizeSearchText(source);
            int cnt = 0;
            int idx = 0;
            while ((idx = normSrc.IndexOf(target, idx, StringComparison.Ordinal)) >= 0)
            {
                cnt++;
                idx += target.Length;
            }
            return cnt;
        }

        public bool ReplaceTextInDocument(string oldText, string newText, out string errorMsg)
        {
            int ignoredCount;
            return ReplaceTextInDocument(oldText, newText, out ignoredCount, out errorMsg);
        }

        public bool ReplaceTextInDocument(string oldText, string newText, out int replacedCount, out string errorMsg)
        {
            replacedCount = 0;
            errorMsg = null;
            if (string.IsNullOrEmpty(oldText))
            {
                errorMsg = "Search text (--old) is empty.";
                return false;
            }
            string normOld = NormalizeSearchText(oldText);
            string rep = NormalizeSearchText(newText);
            PushUndoSnapshot();
            int xmlReplaced = 0;
            if (HasLosslessHwpxDom)
            {
                xmlReplaced = XmlReplaceText(normOld, rep);
                if (xmlReplaced <= 0)
                {
                    errorMsg = "Target text was not found in the document.";
                    return false;
                }
            }
            int modelFound = 0;
            foreach (var b in Blocks)
            {
                if (b.Kind == StandaloneBlockKind.Paragraph && !string.IsNullOrEmpty(b.Text))
                {
                    string normPara = NormalizeSearchText(b.Text);
                    if (normPara.Contains(normOld))
                    {
                        modelFound += CountInString(normPara, normOld);
                        b.Text = normPara.Replace(normOld, rep);
                    }
                }
                else if (b.Kind == StandaloneBlockKind.Table)
                {
                    b.EnsureCellGrid();
                    for (int r = 0; r < b.CellGrid.Count; r++)
                    {
                        for (int c = 0; c < b.CellGrid[r].Count; c++)
                        {
                            string cellTxt = NormalizeSearchText(b.CellGrid[r][c].Text);
                            if (!string.IsNullOrEmpty(cellTxt) && cellTxt.Contains(normOld))
                            {
                                modelFound += CountInString(cellTxt, normOld);
                                b.CellGrid[r][c].Text = cellTxt.Replace(normOld, rep);
                            }
                        }
                    }
                    b.SyncRowsFromCellGrid();
                }
            }
            if (!HasLosslessHwpxDom && modelFound <= 0)
            {
                errorMsg = "Target text was not found in the document.";
                return false;
            }
            replacedCount = HasLosslessHwpxDom ? xmlReplaced : modelFound;
            NotifyChanged();
            return true;
        }

        public bool CreateOrFillTableFromRows(List<string[]> rows, out string errorMsg, string targetHint, string promptToClean)
        {
            errorMsg = null;
            if (rows == null || rows.Count == 0)
            {
                errorMsg = "Table row data is empty.";
                return false;
            }
            PushUndoSnapshot();
            if (!string.IsNullOrEmpty(promptToClean))
            {
                RemoveAccidentalPromptParagraph(promptToClean);
            }

            int colCount = rows.Max(r => r != null ? r.Length : 0);
            if (colCount <= 0)
            {
                errorMsg = "Table column count is 0.";
                return false;
            }

            bool forceNew = !string.IsNullOrEmpty(targetHint) && targetHint.Equals("new_table", StringComparison.OrdinalIgnoreCase);
            if (!forceNew)
            {
                StandaloneDocBlock matchedBlock = FindMatchingTableBlock(rows, colCount, targetHint);
                if (matchedBlock != null)
                {
                    var normalized = StandaloneDocBlock.CreateTable(rows, matchedBlock.TableStylePreset);
                    matchedBlock.Rows = normalized.Rows;
                    matchedBlock.RebuildCellGridFromRows();
                    XmlAppendOrUpdateTable(matchedBlock, false, null);
                    NotifyChanged();
                    return true;
                }
            }

            XElement reuseEmptyPEl = null;
            if (Blocks.Count == 1 && Blocks[0].Kind == StandaloneBlockKind.Paragraph && string.IsNullOrEmpty(Blocks[0].Text))
            {
                if (HasLosslessHwpxDom && Blocks[0].SourceElement != null &&
                    _hwpxSectionDocs.Values.Sum(d => d.Root != null ? d.Root.Elements(HpNs + "p").Count() : 0) == 1 &&
                    !Blocks[0].SourceElement.Descendants(HpNs + "rect").Any() &&
                    !Blocks[0].SourceElement.Descendants(HpNs + "pic").Any())
                {
                    reuseEmptyPEl = Blocks[0].SourceElement;
                }
                Blocks.Clear();
            }

            var createdTbl = StandaloneDocBlock.CreateTable(rows);
            Blocks.Add(createdTbl);
            XmlAppendOrUpdateTable(createdTbl, true, reuseEmptyPEl);
            NotifyChanged();
            return true;
        }

        private StandaloneDocBlock FindMatchingTableBlock(List<string[]> newRows, int newCols, string targetHint)
        {
            string[] newHeader = newRows[0] ?? new string[0];
            foreach (var b in Blocks)
            {
                if (b.Kind != StandaloneBlockKind.Table || b.Rows == null || b.Rows.Count == 0) continue;
                int tblCols = b.Rows.Max(r => r.Length);
                string[] tblHeader = b.Rows[0];

                int headerMatches = 0;
                for (int c = 0; c < Math.Min(newHeader.Length, tblHeader.Length); c++)
                {
                    string a = (tblHeader[c] ?? "").Trim();
                    string n = (newHeader[c] ?? "").Trim();
                    if (!string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(n) &&
                        (string.Equals(a, n, StringComparison.OrdinalIgnoreCase) || a.Contains(n) || n.Contains(a)))
                    {
                        headerMatches++;
                    }
                }
                int emptyCells = b.Rows.Sum(r => r.Count(c => string.IsNullOrEmpty((c ?? "").Trim())));
                if (tblCols == newCols && (headerMatches >= 1 || emptyCells >= tblCols))
                {
                    return b;
                }
            }
            return null;
        }

        // ==================== File Load / Save (.hwpx, .hwp, .hml, .pdf, .png) ====================

        public void LoadFromFile(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                throw new FileNotFoundException("Document file not found: " + path, path);

            string ext = (System.IO.Path.GetExtension(path) ?? "").ToLowerInvariant();
            if (ext == ".pdf" || ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".bmp" || ext == ".gif")
                throw new NotSupportedException("PDF and image files are export-only. Open a source document (.hwpx, .hwp, .hml, .txt).");

            string prevSnap = BuildFullUndoSnapshot();
            string prevFilePath = FilePath;
            var prevPreserved = new Dictionary<string, byte[]>(_preservedHwpxEntries, StringComparer.OrdinalIgnoreCase);

            try
            {
                _preservedHwpxEntries.Clear();
                ResetLosslessState();
                Blocks.Clear();
                Footnotes.Clear();
                PageSetup.ResetToHwpDefault();

                if (ext == ".hwpx")
                {
                    LoadHwpx(path);
                }
                else if (ext == ".hwp")
                {
                    LoadHwp5(path);
                }
                else if (ext == ".hml" || ext == ".xml")
                {
                    string hml = HwpSecurity.ReadFileTextWithLimit(path, HwpSecurity.MaxXmlBytes);
                    LoadHmlString(hml);
                }
                else
                {
                    string txt = HwpSecurity.ReadFileTextWithLimit(path, HwpSecurity.MaxXmlBytes, inspectXmlDeclaration: false);
                    foreach (string line in txt.Replace("\r\n", "\n").Split('\n'))
                        Blocks.Add(StandaloneDocBlock.CreateParagraph(line));
                }

                if (Blocks.Count == 0)
                {
                    Blocks.Add(StandaloneDocBlock.CreateParagraph(""));
                    BindFallbackEmptyParagraphIfNeeded();
                }

                _undoStack.Clear();
                _redoStack.Clear();
                FilePath = System.IO.Path.GetFullPath(path);
                NotifyChanged();
            }
            catch
            {
                _preservedHwpxEntries.Clear();
                foreach (var kv in prevPreserved) _preservedHwpxEntries[kv.Key] = kv.Value;
                try { RestoreFullUndoSnapshot(prevSnap); } catch { }
                FilePath = prevFilePath;
                throw;
            }
        }

        public static readonly IReadOnlyList<string> SupportedDocumentExtensions = Array.AsReadOnly(new[] { ".hwpx", ".hwp", ".hml" });

        public static string ReadTextFileStrict(string path, string explicitEncoding = null, bool inspectXmlDeclaration = false)
        {
            return HwpSecurity.ReadFileTextWithLimit(path, HwpSecurity.MaxXmlBytes, inspectXmlDeclaration, explicitEncoding);
        }

        public static void ValidateTextEncoding(string encodingName)
        {
            HwpSecurity.ResolveEncodingStrict(encodingName);
        }

        public static bool IsSupportedDocumentExtension(string path)
        {
            string ext = (System.IO.Path.GetExtension(path ?? "") ?? "").ToLowerInvariant();
            return ext == ".hwpx" || ext == ".hwp" || ext == ".hml";
        }

        public void SaveToFile(string path)
        {
            if (string.IsNullOrEmpty(path))
                throw new ArgumentException("Output file path is empty.");

            string fullPath = System.IO.Path.GetFullPath(path);
            string ext = (System.IO.Path.GetExtension(fullPath) ?? "").ToLowerInvariant();
            if (ext != ".hwpx" && ext != ".hwp" && ext != ".hml")
                throw new ArgumentException("Unsupported document extension '" + ext + "'. Supported formats: .hwpx, .hwp, .hml.");

            string dir = System.IO.Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            if (ext == ".hwpx")
            {
                SaveHwpx(fullPath);
                FilePath = fullPath;
            }
            else if (ext == ".hwp")
            {
                SaveHwp5(fullPath);
                FilePath = fullPath;
            }
            else
            {
                SaveHml(fullPath);
                FilePath = fullPath;
            }
        }

        private void SaveHml(string path)
        {
            EnsureNoContentLossForModelSave(".hml");
            string content = BuildHml2XString();
            string tempPath = path + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var sw = new StreamWriter(fs, new UTF8Encoding(false)))
                {
                    sw.Write(content);
                }
                CommitTempFileAtomically(tempPath, path);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }

        // -------------------- 1. Standard OWPML (.hwpx) Reader & Writer --------------------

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

        private static byte[] ReadStreamWithLimit(Stream input, long maxBytes)
        {
            return HwpSecurity.ReadStreamWithLimit(input, maxBytes);
        }

        private void LoadHwpx(string path)
        {
            _loadedCharPrs.Clear();
            _loadedParaPrs.Clear();
            _loadedBorderFillBgs.Clear();
            _loadedBorderFills.Clear();
            _loadedStyleNames.Clear();

            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
            {
                if (zip.Entries.Count > HwpSecurity.MaxArchiveEntries)
                    throw new InvalidDataException("HWPX package contains too many entries.");

                var seenEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string headerXml = null;
                var sectionXmls = new SortedDictionary<int, string>();
                long remainingTotalBytes = MaxTotalArchiveBytes;

                foreach (var entry in zip.Entries)
                {
                    string normName;
                    if (!HwpSecurity.IsSafeZipEntryPath(entry.FullName, out normName))
                        throw new InvalidDataException("Unsafe archive entry path: " + entry.FullName);
                    if (normName.EndsWith("/"))
                    {
                        if (entry.Length == 0) continue;
                        throw new InvalidDataException("Invalid archive directory entry: " + normName);
                    }
                    if (!seenEntries.Add(normName))
                    {
                        if (HwpSecurity.IsCoreHwpxEntry(normName))
                            throw new InvalidDataException("Duplicate core archive entry: " + normName);
                        continue;
                    }

                    bool isXml = normName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) ||
                                 normName.EndsWith(".hpf", StringComparison.OrdinalIgnoreCase) ||
                                 normName.EndsWith(".rdf", StringComparison.OrdinalIgnoreCase);
                    long entryLimit = isXml ? HwpSecurity.MaxXmlBytes : HwpSecurity.MaxBinaryEntryBytes;
                    byte[] bytes = HwpSecurity.ReadArchiveEntryWithLimit(entry, entryLimit, ref remainingTotalBytes);

                    _preservedHwpxEntries[normName] = bytes;
                    if (normName.Equals("Contents/header.xml", StringComparison.OrdinalIgnoreCase))
                    {
                        headerXml = Encoding.UTF8.GetString(bytes);
                    }
                    else
                    {
                        var mSec = Regex.Match(normName, @"^Contents/section(\d+)\.xml$", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                        if (mSec.Success)
                        {
                            int secIdx;
                            if (int.TryParse(mSec.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out secIdx))
                                sectionXmls[secIdx] = Encoding.UTF8.GetString(bytes);
                        }
                    }
                }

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

        internal static void CommitTempFileAtomically(string tempPath, string targetPath)
        {
            // On Windows, ReplaceFileW with a null backup path replaces atomically while preserving
            // target metadata without creating or deleting any user .bak file.
            // On POSIX systems, File.Move(..., overwrite: true) executes an atomic rename(2) directly.
            if (OperatingSystem.IsWindows() && File.Exists(targetPath))
            {
                try
                {
                    File.Replace(tempPath, targetPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                    return;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (PlatformNotSupportedException) { }
            }
            try
            {
                File.Move(tempPath, targetPath, overwrite: true);
            }
            catch (IOException)
            {
                File.Copy(tempPath, targetPath, overwrite: true);
                File.Delete(tempPath);
            }
        }

        private void SaveHwpx(string path)
        {
            string headerXml;
            SortedDictionary<int, string> losslessSections;
            bool useLossless = TryGetLosslessHwpxStrings(out headerXml, out losslessSections);
            string sectionXml = useLossless ? null : BuildHwpxSection0AndHeaderXml(out headerXml);
            string prvText = BuildPreviewText();

            string tempPath = path + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                var writtenEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                Action<ZipArchive, string, byte[], CompressionLevel> writeTracked = (zip, name, data, lvl) =>
                {
                    WriteZipEntry(zip, name, data, lvl);
                    writtenEntries.Add(name);
                };

                using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    writeTracked(zip, "mimetype", Encoding.ASCII.GetBytes("application/hwp+zip"), CompressionLevel.NoCompression);
                    writeTracked(zip, "version.xml", GetPreservedOrUtf8("version.xml", DefaultHwpxVersionXml), CompressionLevel.Fastest);
                    writeTracked(zip, "settings.xml", GetPreservedOrUtf8("settings.xml", DefaultHwpxSettingsXml), CompressionLevel.Fastest);
                    writeTracked(zip, "META-INF/container.xml", GetPreservedOrUtf8("META-INF/container.xml", DefaultHwpxContainerXml), CompressionLevel.Fastest);
                    writeTracked(zip, "META-INF/manifest.xml", GetPreservedOrUtf8("META-INF/manifest.xml", DefaultHwpxManifestXml), CompressionLevel.Fastest);
                    writeTracked(zip, "META-INF/container.rdf", GetPreservedOrUtf8("META-INF/container.rdf", DefaultHwpxContainerRdf), CompressionLevel.Fastest);
                    writeTracked(zip, "Contents/content.hpf", GetPreservedOrUtf8("Contents/content.hpf", BuildHwpxContentHpf()), CompressionLevel.Fastest);
                    writeTracked(zip, "Contents/header.xml", new UTF8Encoding(false).GetBytes(headerXml), CompressionLevel.Fastest);
                    if (useLossless)
                    {
                        foreach (var secKv in losslessSections)
                        {
                            writeTracked(zip, "Contents/section" + secKv.Key.ToString(CultureInfo.InvariantCulture) + ".xml", new UTF8Encoding(false).GetBytes(secKv.Value), CompressionLevel.Fastest);
                        }
                    }
                    else
                    {
                        writeTracked(zip, "Contents/section0.xml", new UTF8Encoding(false).GetBytes(sectionXml), CompressionLevel.Fastest);
                    }
                    writeTracked(zip, "Preview/PrvText.txt", new UTF8Encoding(false).GetBytes(prvText), CompressionLevel.Fastest);

                    // Preserve all additional package entries (e.g. BinData/* images, scripts, custom resources) from original HWPX
                    foreach (var kv in _preservedHwpxEntries)
                    {
                        if (writtenEntries.Contains(kv.Key) || kv.Value == null) continue;
                        // Skip additional sectionN.xml because all sections were merged into section0.xml on load
                        if (Regex.IsMatch(kv.Key, @"^Contents/section\d+\.xml$", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout)) continue;
                        writeTracked(zip, kv.Key, kv.Value, CompressionLevel.Fastest);
                    }
                }
                CommitTempFileAtomically(tempPath, path);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }

        private byte[] GetPreservedOrUtf8(string entryName, string fallbackXml)
        {
            byte[] existing;
            if (_preservedHwpxEntries.TryGetValue(entryName, out existing) && existing != null && existing.Length > 0)
                return existing;
            return new UTF8Encoding(false).GetBytes(fallbackXml);
        }

        private static void WriteZipEntry(ZipArchive zip, string entryName, byte[] data, CompressionLevel level)
        {
            var entry = zip.CreateEntry(entryName, level);
            using (var s = entry.Open())
            {
                s.Write(data, 0, data.Length);
            }
        }

        private string BuildPreviewText()
        {
            var sb = new StringBuilder();
            foreach (var b in Blocks)
            {
                if (b.Kind == StandaloneBlockKind.Paragraph)
                {
                    sb.AppendLine(b.Text ?? "");
                }
                else if (b.Kind == StandaloneBlockKind.Table && b.Rows != null)
                {
                    b.SyncRowsFromCellGrid();
                    foreach (var r in b.Rows)
                    {
                        foreach (var c in r)
                            sb.Append("<").Append(c ?? "").Append(">");
                        sb.AppendLine();
                    }
                    sb.AppendLine();
                }
            }
            return sb.ToString();
        }

        private int _hwpxFieldSeq;
        private readonly HashSet<int> _usedFieldIds = new HashSet<int>();
        private readonly HashSet<int> _usedFieldUids = new HashSet<int>();
        private int _pageBorderFillId = 1; // Set by SaveHwpx and used by BuildDynamicSecPrXml

        private void NextFieldIds(out int id, out int fid)
        {
            int seq = _hwpxFieldSeq;
            do
            {
                id = 100001 + seq;
                fid = 200001 + seq;
                seq++;
            } while (_usedFieldIds.Contains(id) || _usedFieldUids.Contains(fid));
            _hwpxFieldSeq = seq;
            _usedFieldIds.Add(id);
            _usedFieldUids.Add(fid);
        }

        // Emit text[from, from+len) as <hp:t> and CLICK_HERE controls. Field Start offsets are relative to text.
        private void AppendHwpxTextWithFields(StringBuilder sb, string text, List<StandaloneField> fields, int from, int len)
        {
            text = text ?? "";
            int end = Math.Min(text.Length, from + len);
            var inRange = StandaloneField.Normalize(fields, text.Length)
                .Where(f => f.Start >= from && f.Start + f.Length <= end)
                .ToList();
            int pos = from;
            foreach (var f in inRange)
            {
                if (f.Start > pos)
                    sb.Append("<hp:t>").Append(XmlEscape(text.Substring(pos, f.Start - pos))).Append("</hp:t>");
                string value = text.Substring(f.Start, f.Length);
                int id, fid;
                NextFieldIds(out id, out fid);
                string dir = f.Direction ?? "";
                string help = f.Help ?? "";
                string rest = "Direction:wstring:" + dir.Length + ":" + dir + " HelpState:wstring:" + help.Length + ":" + help + " ";
                string command = "Clickhere:set:" + rest.Length + ":" + rest + " ";
                sb.AppendFormat("<hp:ctrl><hp:fieldBegin id=\"{0}\" type=\"CLICK_HERE\" name=\"{1}\" editable=\"1\" dirty=\"{2}\" zorder=\"-1\" fieldid=\"{3}\" metaTag=\"\">",
                    id, XmlEscape(f.Name ?? ""), value.Length > 0 ? 1 : 0, fid);
                sb.Append("<hp:parameters cnt=\"4\" name=\"\"><hp:integerParam name=\"Prop\">9</hp:integerParam>");
                sb.Append("<hp:stringParam name=\"Command\" xml:space=\"preserve\">").Append(XmlEscape(command)).Append("</hp:stringParam>");
                sb.Append("<hp:stringParam name=\"Direction\">").Append(XmlEscape(dir)).Append("</hp:stringParam>");
                sb.Append("<hp:stringParam name=\"HelpState\">").Append(XmlEscape(help)).Append("</hp:stringParam>");
                sb.Append("</hp:parameters></hp:fieldBegin></hp:ctrl>");
                if (value.Length > 0)
                    sb.Append("<hp:t>").Append(XmlEscape(value)).Append("</hp:t>");
                sb.AppendFormat("<hp:ctrl><hp:fieldEnd beginIDRef=\"{0}\" fieldid=\"{1}\"/></hp:ctrl>", id, fid);
                pos = f.Start + f.Length;
            }
            if (end > pos || inRange.Count == 0)
                sb.Append("<hp:t>").Append(XmlEscape(text.Substring(pos, Math.Max(0, end - pos)))).Append("</hp:t>");
        }

        private string BuildHwpxSection0Xml()
        {
            string dummyHeader;
            return BuildHwpxSection0AndHeaderXml(out dummyHeader);
        }

        private string BuildHwpxSection0AndHeaderXml(out string outHeaderXml)
        {
            // Dynamic builders for header.xml so every paragraph and table cell's exact font, size, bold, color, alignment, and background fill conforms to KS X 6101 (OWPML).
            var charPrList = new List<string>();
            var charPrKeyToId = new Dictionary<string, int>(StringComparer.Ordinal);

            var paraPrList = new List<string>();
            var paraPrKeyToId = new Dictionary<string, int>(StringComparer.Ordinal);

            var borderFillList = new List<string>
            {
                "<hh:borderFill id=\"1\" threeD=\"0\" shadow=\"0\" centerLine=\"NONE\" breakCellSeparateLine=\"0\"><hh:slash type=\"NONE\" Crooked=\"0\" isCounter=\"0\"/><hh:backSlash type=\"NONE\" Crooked=\"0\" isCounter=\"0\"/><hh:leftBorder type=\"NONE\" width=\"0.1 mm\" color=\"#000000\"/><hh:rightBorder type=\"NONE\" width=\"0.1 mm\" color=\"#000000\"/><hh:topBorder type=\"NONE\" width=\"0.1 mm\" color=\"#000000\"/><hh:bottomBorder type=\"NONE\" width=\"0.1 mm\" color=\"#000000\"/><hh:diagonal type=\"SOLID\" width=\"0.1 mm\" color=\"#000000\"/></hh:borderFill>",
                "<hh:borderFill id=\"2\" threeD=\"0\" shadow=\"0\" centerLine=\"NONE\" breakCellSeparateLine=\"0\"><hh:slash type=\"NONE\" Crooked=\"0\" isCounter=\"0\"/><hh:backSlash type=\"NONE\" Crooked=\"0\" isCounter=\"0\"/><hh:leftBorder type=\"NONE\" width=\"0.1 mm\" color=\"#000000\"/><hh:rightBorder type=\"NONE\" width=\"0.1 mm\" color=\"#000000\"/><hh:topBorder type=\"NONE\" width=\"0.1 mm\" color=\"#000000\"/><hh:bottomBorder type=\"NONE\" width=\"0.1 mm\" color=\"#000000\"/><hh:diagonal type=\"SOLID\" width=\"0.1 mm\" color=\"#000000\"/><hc:fillBrush><hc:winBrush faceColor=\"none\" hatchColor=\"#999999\" alpha=\"0\"/></hc:fillBrush></hh:borderFill>",
                "<hh:borderFill id=\"3\" threeD=\"0\" shadow=\"0\" centerLine=\"NONE\" breakCellSeparateLine=\"0\"><hh:slash type=\"NONE\" Crooked=\"0\" isCounter=\"0\"/><hh:backSlash type=\"NONE\" Crooked=\"0\" isCounter=\"0\"/><hh:leftBorder type=\"SOLID\" width=\"0.12 mm\" color=\"#000000\"/><hh:rightBorder type=\"SOLID\" width=\"0.12 mm\" color=\"#000000\"/><hh:topBorder type=\"SOLID\" width=\"0.12 mm\" color=\"#000000\"/><hh:bottomBorder type=\"SOLID\" width=\"0.12 mm\" color=\"#000000\"/><hh:diagonal type=\"SOLID\" width=\"0.1 mm\" color=\"#000000\"/></hh:borderFill>"
            };
            var borderFillKeyToId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            // Font list: 0 Hamchorom Dotum, 1 Hamchorom Batang, followed by additional fonts in order of use.
            var fontFaceList = new List<string> { "함초롬돋움", "함초롬바탕" };

            Func<string, double, bool, bool, bool, bool, string, string, int, int, int> getCharPrId =
                (fontName, sizePt, bold, italic, under, strike, textColor, shadeColor, ratio, spacing) =>
                {
                    string fn = (fontName ?? "").Trim();
                    int fontId = fontFaceList.IndexOf(fn);
                    if (fontId < 0 && fn == "") fontId = 1;
                    if (fontId < 0) { fontFaceList.Add(fn); fontId = fontFaceList.Count - 1; }
                    int heightHu = Math.Max(500, HwpUnits.PtToHwpUnit(sizePt <= 0 ? 10.0 : sizePt));
                    string tc = string.IsNullOrEmpty(textColor) ? "#000000" : textColor;
                    string sc = string.IsNullOrEmpty(shadeColor) ? "none" : shadeColor;
                    int rat = ratio <= 0 ? 100 : ratio;
                    string key = string.Format("{0}|{1}|{2}|{3}|{4}|{5}|{6}|{7}|{8}|{9}", fontId, heightHu, bold, italic, under, strike, tc, sc, rat, spacing);
                    int existingId;
                    if (charPrKeyToId.TryGetValue(key, out existingId))
                        return existingId;

                    int newId = charPrList.Count;
                    var csb = new StringBuilder();
                    csb.AppendFormat("<hh:charPr id=\"{0}\" height=\"{1}\" textColor=\"{2}\" shadeColor=\"{3}\" useFontSpace=\"0\" useKerning=\"0\" symMark=\"NONE\" borderFillIDRef=\"2\">",
                        newId, heightHu, XmlEscape(tc), XmlEscape(sc));
                    csb.AppendFormat("<hh:fontRef hangul=\"{0}\" latin=\"{0}\" hanja=\"{0}\" japanese=\"{0}\" other=\"{0}\" symbol=\"{0}\" user=\"{0}\"/>", fontId);
                    csb.AppendFormat("<hh:ratio hangul=\"{0}\" latin=\"{0}\" hanja=\"{0}\" japanese=\"{0}\" other=\"{0}\" symbol=\"{0}\" user=\"{0}\"/>", rat);
                    csb.AppendFormat("<hh:spacing hangul=\"{0}\" latin=\"{0}\" hanja=\"{0}\" japanese=\"{0}\" other=\"{0}\" symbol=\"{0}\" user=\"{0}\"/>", spacing);
                    csb.Append("<hh:relSz hangul=\"100\" latin=\"100\" hanja=\"100\" japanese=\"100\" other=\"100\" symbol=\"100\" user=\"100\"/>");
                    csb.Append("<hh:offset hangul=\"0\" latin=\"0\" hanja=\"0\" japanese=\"0\" other=\"0\" symbol=\"0\" user=\"0\"/>");
                    if (bold) csb.Append("<hh:bold/>");
                    if (italic) csb.Append("<hh:italic/>");
                    csb.AppendFormat("<hh:underline type=\"{0}\" shape=\"SOLID\" color=\"{1}\"/>", under ? "BOTTOM" : "NONE", XmlEscape(tc));
                    csb.AppendFormat("<hh:strikeout shape=\"{0}\" color=\"{1}\"/>", strike ? "CONTINUOUS" : "NONE", XmlEscape(tc));
                    csb.Append("<hh:outline type=\"NONE\"/><hh:shadow type=\"NONE\" color=\"#C0C0C0\" offsetX=\"10\" offsetY=\"10\"/></hh:charPr>");
                    charPrList.Add(csb.ToString());
                    charPrKeyToId[key] = newId;
                    return newId;
                };

            Func<string, double, double, double, double, double, bool, int, int, int> getParaPrIdBordered = null;
            Func<string, double, double, double, double, double, bool, int> getParaPrId =
                (align, lineSp, leftPt, rightPt, prevPt, nextPt, pageBreakBefore) =>
                    getParaPrIdBordered(align, lineSp, leftPt, rightPt, prevPt, nextPt, pageBreakBefore, 2, 0);
            getParaPrIdBordered =
                (align, lineSp, leftPt, rightPt, prevPt, nextPt, pageBreakBefore, paraBorderFillId, borderOffsetBottomHu) =>
                {
                    string hAlign = (align ?? "JUSTIFY").ToUpperInvariant();
                    if (hAlign != "LEFT" && hAlign != "CENTER" && hAlign != "RIGHT" && hAlign != "DISTRIBUTE" && hAlign != "DIVIDE")
                        hAlign = "JUSTIFY";
                    int ls = (int)Math.Round(lineSp <= 0 ? 160.0 : lineSp);
                    int leftHu = HwpUnits.PtToHwpUnit(leftPt);
                    int rightHu = HwpUnits.PtToHwpUnit(rightPt);
                    int prevHu = HwpUnits.PtToHwpUnit(prevPt);
                    int nextHu = HwpUnits.PtToHwpUnit(nextPt);
                    string key = string.Format("{0}|{1}|{2}|{3}|{4}|{5}|{6}|{7}|{8}", hAlign, ls, leftHu, rightHu, prevHu, nextHu, pageBreakBefore ? 1 : 0, paraBorderFillId, borderOffsetBottomHu);
                    int existingId;
                    if (paraPrKeyToId.TryGetValue(key, out existingId))
                        return existingId;

                    int newId = paraPrList.Count;
                    var psb = new StringBuilder();
                    psb.AppendFormat("<hh:paraPr id=\"{0}\" tabPrIDRef=\"0\" condense=\"0\" fontLineHeight=\"0\" snapToGrid=\"1\" suppressLineNumbers=\"0\" checked=\"0\" textDir=\"LTR\">", newId);
                    psb.AppendFormat("<hh:align horizontal=\"{0}\" vertical=\"BASELINE\"/>", hAlign);
                    psb.Append("<hh:heading type=\"NONE\" idRef=\"0\" level=\"0\"/>");
                    psb.AppendFormat("<hh:breakSetting breakLatinWord=\"KEEP_WORD\" breakNonLatinWord=\"KEEP_WORD\" widowOrphan=\"0\" keepWithNext=\"0\" keepLines=\"0\" pageBreakBefore=\"{0}\" lineWrap=\"BREAK\"/>", pageBreakBefore ? 1 : 0);
                    psb.Append("<hh:autoSpacing eAsianEng=\"0\" eAsianNum=\"0\"/>");
                    psb.AppendFormat("<hh:margin><hc:intent value=\"0\" unit=\"HWPUNIT\"/><hc:left value=\"{0}\" unit=\"HWPUNIT\"/><hc:right value=\"{1}\" unit=\"HWPUNIT\"/><hc:prev value=\"{2}\" unit=\"HWPUNIT\"/><hc:next value=\"{3}\" unit=\"HWPUNIT\"/></hh:margin>",
                        leftHu, rightHu, prevHu, nextHu);
                    psb.AppendFormat("<hh:lineSpacing type=\"PERCENT\" value=\"{0}\" unit=\"HWPUNIT\"/>", ls);
                    psb.AppendFormat("<hh:border borderFillIDRef=\"{0}\" offsetLeft=\"0\" offsetRight=\"0\" offsetTop=\"0\" offsetBottom=\"{1}\" connect=\"0\" ignoreMargin=\"0\"/></hh:paraPr>", paraBorderFillId, borderOffsetBottomHu);
                    paraPrList.Add(psb.ToString());
                    paraPrKeyToId[key] = newId;
                    return newId;
                };

            // Side order: left, right, top, bottom
            Func<string, string[], double[], string[], int> getSidesBorderFillId =
                (bgColor, types, widths, colors) =>
                {
                    string bg = string.IsNullOrEmpty(bgColor) ? "#FFFFFF" : bgColor.Trim();
                    var bt = new string[4];
                    var bw = new string[4];
                    var bc = new string[4];
                    bool isDefault = bg.Equals("#FFFFFF", StringComparison.OrdinalIgnoreCase) || bg.Equals("none", StringComparison.OrdinalIgnoreCase);
                    for (int s = 0; s < 4; s++)
                    {
                        bt[s] = HwpBorderSpec.NormalizeType(types[s]) ?? "SOLID";
                        bw[s] = HwpBorderSpec.WidthAttr(widths[s] > 0 ? widths[s] : 0.12);
                        bc[s] = string.IsNullOrEmpty(colors[s]) ? "#000000" : colors[s].Trim().ToUpperInvariant();
                        if (bt[s] != "SOLID" || bw[s] != "0.12 mm" || bc[s] != "#000000") isDefault = false;
                    }
                    if (isDefault)
                        return 3;

                    string key = string.Format("{0}|{1}|{2}|{3}", bg, string.Join(",", bt), string.Join(",", bw), string.Join(",", bc));
                    int existingId;
                    if (borderFillKeyToId.TryGetValue(key, out existingId))
                        return existingId;

                    int newId = borderFillList.Count + 1;
                    var bfsb = new StringBuilder();
                    bfsb.AppendFormat("<hh:borderFill id=\"{0}\" threeD=\"0\" shadow=\"0\" centerLine=\"NONE\" breakCellSeparateLine=\"0\">", newId);
                    bfsb.Append("<hh:slash type=\"NONE\" Crooked=\"0\" isCounter=\"0\"/><hh:backSlash type=\"NONE\" Crooked=\"0\" isCounter=\"0\"/>");
                    string[] tags = { "leftBorder", "rightBorder", "topBorder", "bottomBorder" };
                    for (int s = 0; s < 4; s++)
                        bfsb.AppendFormat("<hh:{0} type=\"{1}\" width=\"{2}\" color=\"{3}\"/>", tags[s], bt[s], bw[s], XmlEscape(bc[s]));
                    bfsb.Append("<hh:diagonal type=\"SOLID\" width=\"0.1 mm\" color=\"#000000\"/>");
                    if (!bg.Equals("#FFFFFF", StringComparison.OrdinalIgnoreCase) && !bg.Equals("none", StringComparison.OrdinalIgnoreCase))
                    {
                        bfsb.AppendFormat("<hc:fillBrush><hc:winBrush faceColor=\"{0}\" hatchColor=\"#999999\" alpha=\"0\"/></hc:fillBrush>", XmlEscape(bg));
                    }
                    bfsb.Append("</hh:borderFill>");
                    borderFillList.Add(bfsb.ToString());
                    borderFillKeyToId[key] = newId;
                    return newId;
                };

            // Seed base charPr (0..5) and paraPr (0..1) so built-in styles always have valid IDs
            getCharPrId("함초롬바탕", 10.0, false, false, false, false, "#000000", "none", 100, 0); // 0: Normal
            getCharPrId("함초롬돋움", 10.0, false, false, false, false, "#000000", "none", 100, 0); // 1: Page Number
            getCharPrId("함초롬돋움", 9.0, false, false, false, false, "#333333", "none", 100, 0);  // 2: Header/Footer
            getCharPrId("함초롬바탕", 9.0, false, false, false, false, "#000000", "none", 100, 0);  // 3: Footnote/Endnote
            getCharPrId("함초롬돋움", 9.0, false, false, false, false, "#000000", "none", 100, -5); // 4: Memo
            getCharPrId("함초롬돋움", 14.0, true, false, false, false, "#1F4E79", "none", 100, 0);  // 5: Outline heading

            getParaPrId("JUSTIFY", 160.0, 0, 0, 0, 0, false); // 0: Default justify
            getParaPrId("CENTER", 160.0, 0, 0, 0, 0, false);  // 1: Center align

            int hdrParaPrId = getParaPrId(PageSetup.HeaderAlign ?? "RIGHT", 150.0, 0, 0, 0, 0, false);
            string hlType, hlColor, hlErr;
            double hlWidth;
            if (!string.IsNullOrEmpty(PageSetup.HeaderLine) && HwpBorderSpec.TryParse(PageSetup.HeaderLine, out hlType, out hlWidth, out hlColor, out hlErr) && hlType != "NONE")
            {
                int hlBf = getSidesBorderFillId("none", new[] { "NONE", "NONE", "NONE", hlType }, new[] { 0.1, 0.1, 0.1, hlWidth }, new[] { "#000000", "#000000", "#000000", hlColor });
                hdrParaPrId = getParaPrIdBordered(PageSetup.HeaderAlign ?? "RIGHT", 150.0, 0, 0, 0, 0, false, hlBf, 283);
            }
            _pageBorderFillId = 1;
            string pbType = HwpBorderSpec.NormalizeType(PageSetup.PageBorderType) ?? "NONE";
            string pageBg = string.IsNullOrEmpty(PageSetup.PageBackgroundColor) ? "#FFFFFF" : PageSetup.PageBackgroundColor;
            if (pbType != "NONE" || !pageBg.Equals("#FFFFFF", StringComparison.OrdinalIgnoreCase))
            {
                // Legacy GUI value BOLD is saved as a thick solid line.
                double pbWidth = PageSetup.PageBorderType == "BOLD" ? Math.Max(0.4, PageSetup.PageBorderWidthMm) : PageSetup.PageBorderWidthMm;
                string pbColor = string.IsNullOrEmpty(PageSetup.PageBorderColor) ? "#000000" : PageSetup.PageBorderColor;
                _pageBorderFillId = getSidesBorderFillId(pageBg, new[] { pbType, pbType, pbType, pbType },
                    new[] { pbWidth, pbWidth, pbWidth, pbWidth }, new[] { pbColor, pbColor, pbColor, pbColor });
            }
            int ftrParaPrId = getParaPrId(PageSetup.FooterAlign ?? "CENTER", 150.0, 0, 0, 0, 0, false);
            _pageNumParaPrId = getParaPrId(PageNumberAlign(PageSetup.PageNumberPos), 150.0, 0, 0, 0, 0, false);
            int fnParaPrId = getParaPrId("JUSTIFY", 130.0, 0, 0, 0, 0, false);

            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\" ?>");
            sb.Append("<hs:sec xmlns:ha=\"http://www.hancom.co.kr/hwpml/2011/app\" ")
              .Append("xmlns:hp=\"http://www.hancom.co.kr/hwpml/2011/paragraph\" ")
              .Append("xmlns:hp10=\"http://www.hancom.co.kr/hwpml/2016/paragraph\" ")
              .Append("xmlns:hs=\"http://www.hancom.co.kr/hwpml/2011/section\" ")
              .Append("xmlns:hc=\"http://www.hancom.co.kr/hwpml/2011/core\" ")
              .Append("xmlns:hh=\"http://www.hancom.co.kr/hwpml/2011/head\" ")
              .Append("xmlns:hhs=\"http://www.hancom.co.kr/hwpml/2011/history\" ")
              .Append("xmlns:hm=\"http://www.hancom.co.kr/hwpml/2011/master-page\" ")
              .Append("xmlns:hpf=\"http://www.hancom.co.kr/schema/2011/hpf\" ")
              .Append("xmlns:dc=\"http://purl.org/dc/elements/1.1/\" ")
              .Append("xmlns:opf=\"http://www.idpf.org/2007/opf/\" ")
              .Append("xmlns:ooxmlchart=\"http://www.hancom.co.kr/hwpml/2016/ooxmlchart\" ")
              .Append("xmlns:hwpunitchar=\"http://www.hancom.co.kr/hwpml/2016/HwpUnitChar\" ")
              .Append("xmlns:epub=\"http://www.idpf.org/2007/ops\" ")
              .Append("xmlns:config=\"urn:oasis:names:tc:opendocument:xmlns:config:1.0\">");

            bool secPrWritten = false;
            uint nextId = 1000001;
            _hwpxFieldSeq = 0;
            _usedFieldIds.Clear();
            _usedFieldUids.Clear();
            int headerStyleId = (Styles.FirstOrDefault(s => s.EngName == "Header") ?? Styles.FirstOrDefault())?.Id ?? 0;
            int footnoteStyleId = (Styles.FirstOrDefault(s => s.EngName == "Footnote") ?? Styles.FirstOrDefault())?.Id ?? 0;

            if (Blocks.Count == 0)
            {
                Blocks.Add(StandaloneDocBlock.CreateParagraph(""));
            }

            int lastParaBlockIdx = Blocks.FindLastIndex(x => x.Kind == StandaloneBlockKind.Paragraph);
            if (lastParaBlockIdx < 0) lastParaBlockIdx = 0;

            for (int bIdx = 0; bIdx < Blocks.Count; bIdx++)
            {
                var b = Blocks[bIdx];
                if (b.Kind == StandaloneBlockKind.PageBreak)
                {
                    sb.AppendFormat("<hp:p id=\"{0}\" paraPrIDRef=\"0\" styleIDRef=\"0\" pageBreak=\"1\" columnBreak=\"0\" merged=\"0\"><hp:run charPrIDRef=\"0\"><hp:t/></hp:run></hp:p>", nextId++);
                    continue;
                }
                if (b.Kind == StandaloneBlockKind.Paragraph)
                {
                    var st = Styles.FirstOrDefault(s => s.Name == b.StyleName || s.EngName == b.StyleName);
                    int styleId = st != null ? st.Id : 0;
                    int paraPrId = getParaPrId(b.Alignment, b.LineSpacingPercent, b.LeftIndentPt, b.RightIndentPt, b.SpaceBeforePt, b.SpaceAfterPt, b.PageBreakBefore);
                    int charPrId = getCharPrId(b.FontFamily, b.FontSizePt, b.Bold || b.IsHeading, b.Italic, b.Underline, b.Strikeout, b.TextColor, b.ShadeColor, b.CharRatio, b.CharSpacing);

                    sb.AppendFormat("<hp:p id=\"{0}\" paraPrIDRef=\"{1}\" styleIDRef=\"{2}\" pageBreak=\"{3}\" columnBreak=\"{4}\" merged=\"0\">",
                        nextId++, paraPrId, styleId, b.PageBreakBefore ? 1 : 0, b.ColumnBreakBefore ? 1 : 0);
                    sb.AppendFormat("<hp:run charPrIDRef=\"{0}\">", charPrId);
                    if (!secPrWritten)
                    {
                        sb.Append(BuildDynamicSecPrXml(hdrParaPrId, ftrParaPrId, headerStyleId));
                        secPrWritten = true;
                    }
                    string cleanParaText = Regex.Replace(b.Text ?? "", @"\s*\[(?:각주|미주):\d+\]", "", RegexOptions.None, HwpSecurity.RegexTimeout);
                    AppendHwpxTextWithFields(sb, cleanParaText, b.Fields, 0, cleanParaText.Length);

                    // Attach any footnotes owned by this paragraph right after <hp:t> so Hwp.exe renders the superscript number at the end of the paragraph!
                    foreach (var fn in Footnotes)
                    {
                        int targetOwner = (fn.OwnerBlockIndex >= 0 && fn.OwnerBlockIndex < Blocks.Count && Blocks[fn.OwnerBlockIndex].Kind == StandaloneBlockKind.Paragraph)
                            ? fn.OwnerBlockIndex
                            : lastParaBlockIdx;
                        if (targetOwner == bIdx)
                        {
                            sb.AppendFormat("<hp:ctrl><hp:footNote id=\"{0}\" number=\"{0}\"><hp:subList id=\"\" textDirection=\"HORIZONTAL\" lineWrap=\"BREAK\" vertAlign=\"TOP\">", fn.Number);
                            sb.AppendFormat("<hp:p id=\"0\" paraPrIDRef=\"{0}\" styleIDRef=\"{1}\" pageBreak=\"0\" columnBreak=\"0\" merged=\"0\"><hp:run charPrIDRef=\"3\"><hp:t>", fnParaPrId, footnoteStyleId)
                              .Append(XmlEscape(fn.Text ?? "")).Append("</hp:t></hp:run></hp:p></hp:subList></hp:footNote></hp:ctrl>");
                        }
                    }

                    sb.Append(BuildHwpxSignatureComment(b.IsSignatureRequest, b.SignatureRequestRecipient, b.SignatureRequestRole, b.SignatureRequestNote, b.SignatureSignerName, b.SignatureWidthMm, b.SignatureImageBytes));
                    sb.Append("</hp:run></hp:p>");
                }
                else if (b.Kind == StandaloneBlockKind.Image && b.ImageBytes != null && b.ImageBytes.Length > 0)
                {
                    int paraPrId = getParaPrId(b.Alignment ?? "CENTER", 160.0, 0, 0, 0, 0, false);
                    sb.AppendFormat("<hp:p id=\"{0}\" paraPrIDRef=\"{1}\" styleIDRef=\"0\" pageBreak=\"0\" columnBreak=\"0\" merged=\"0\">", nextId++, paraPrId);
                    sb.Append("<hp:run charPrIDRef=\"0\">");
                    if (!secPrWritten)
                    {
                        sb.Append(BuildDynamicSecPrXml(hdrParaPrId, ftrParaPrId, headerStyleId));
                        secPrWritten = true;
                    }
                    sb.AppendFormat("<hp:t>{0}</hp:t>", XmlEscape(b.ImageCaption ?? ""));
                    double safeImgW = (double.IsFinite(b.ImageWidthMm) && b.ImageWidthMm > 0) ? b.ImageWidthMm : 40.0;
                    double safeImgH = (double.IsFinite(b.ImageHeightMm) && b.ImageHeightMm > 0) ? b.ImageHeightMm : 25.0;
                    sb.AppendFormat(CultureInfo.InvariantCulture, "<!--hwpimg:w={0:F1};h={1:F1};align={2};cap={3};png={4}-->",
                        safeImgW,
                        safeImgH,
                        EncodeXmlCommentParam(b.Alignment ?? "CENTER"),
                        EncodeXmlCommentParam(b.ImageCaption ?? ""),
                        Convert.ToBase64String(b.ImageBytes));
                    sb.Append("</hp:run></hp:p>");
                }
                else if (b.Kind == StandaloneBlockKind.Table && b.Rows != null && b.Rows.Count > 0)
                {
                    b.EnsureCellGrid();
                    int rowCnt = b.CellGrid.Count;
                    int colCnt = b.CellGrid[0].Count;
                    if (colCnt <= 0) colCnt = 1;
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
                    int tblParaPrId = tblAlign == "CENTER" ? 1 : getParaPrId(tblAlign, 160.0, 0, 0, 0, 0, false);

                    sb.AppendFormat("<hp:p id=\"{0}\" paraPrIDRef=\"{1}\" styleIDRef=\"0\" pageBreak=\"0\" columnBreak=\"0\" merged=\"0\">", nextId++, tblParaPrId);
                    sb.Append("<hp:run charPrIDRef=\"0\">");
                    if (!secPrWritten)
                    {
                        sb.Append(BuildDynamicSecPrXml(hdrParaPrId, ftrParaPrId, headerStyleId));
                        secPrWritten = true;
                    }

                    sb.AppendFormat("<hp:tbl id=\"{0}\" zOrder=\"0\" numberingType=\"TABLE\" textWrap=\"TOP_AND_BOTTOM\" textFlow=\"BOTH_SIDES\" lock=\"0\" dropcapstyle=\"None\" pageBreak=\"CELL\" repeatHeader=\"{1}\" rowCnt=\"{2}\" colCnt=\"{3}\" cellSpacing=\"0\" borderFillIDRef=\"3\" noAdjust=\"0\">",
                        nextId++, b.RepeatHeader ? 1 : 0, rowCnt, colCnt);
                    sb.AppendFormat("<hp:sz width=\"{0}\" widthRelTo=\"ABSOLUTE\" height=\"{1}\" heightRelTo=\"ABSOLUTE\" protect=\"0\"/>", totalWidth, totalHeight);
                    sb.AppendFormat("<hp:pos treatAsChar=\"1\" affectLSpacing=\"0\" flowWithText=\"1\" allowOverlap=\"0\" holdAnchorAndSO=\"0\" vertRelTo=\"PARA\" horzRelTo=\"COLUMN\" vertAlign=\"TOP\" horzAlign=\"{0}\" vertOffset=\"0\" horzOffset=\"0\"/>", tblAlign);
                    sb.Append("<hp:outMargin left=\"0\" right=\"0\" top=\"283\" bottom=\"283\"/>");
                    sb.Append("<hp:inMargin left=\"510\" right=\"510\" top=\"141\" bottom=\"141\"/>");

                    for (int r = 0; r < rowCnt; r++)
                    {
                        sb.Append("<hp:tr>");
                        for (int c = 0; c < colCnt; c++)
                        {
                            var cell = b.CellGrid[r][c];
                            if (cell.IsMergedHidden) continue;
                            string cellVal = cell.Text ?? "";
                            int bfId = getSidesBorderFillId(cell.BackgroundColor,
                                new[] { cell.SideBorderType(0), cell.SideBorderType(1), cell.SideBorderType(2), cell.SideBorderType(3) },
                                new[] { cell.SideBorderWidthMm(0), cell.SideBorderWidthMm(1), cell.SideBorderWidthMm(2), cell.SideBorderWidthMm(3) },
                                new[] { cell.SideBorderColor(0), cell.SideBorderColor(1), cell.SideBorderColor(2), cell.SideBorderColor(3) });
                            int cellParaPrId = getParaPrId(cell.HorzAlign ?? "CENTER", 130.0, 0, 0, 0, 0, false);
                            bool headerRow = r == 0 && b.FirstRowIsHeader;
                            int cellCharPrId = getCharPrId(cell.FontFamily ?? "함초롬돋움", cell.FontSizePt, cell.Bold || headerRow, cell.Italic, cell.Underline, false, cell.TextColor, "none", 100, 0);

                            sb.AppendFormat("<hp:tc name=\"\" header=\"{0}\" hasMargin=\"0\" protect=\"0\" editable=\"0\" dirty=\"0\" borderFillIDRef=\"{1}\">", headerRow ? 1 : 0, bfId);
                            sb.AppendFormat("<hp:subList id=\"\" textDirection=\"HORIZONTAL\" lineWrap=\"BREAK\" vertAlign=\"{0}\" linkListIDRef=\"0\" linkListNextIDRef=\"0\" textWidth=\"0\" textHeight=\"0\" hasTextRef=\"0\" hasNumRef=\"0\">",
                                XmlEscape(cell.VertAlign ?? "CENTER"));
                            // Split newlines (\n) inside cell text into separate paragraphs.
                            int lineStart = 0;
                            foreach (string line in cellVal.Split('\n'))
                            {
                                sb.AppendFormat("<hp:p id=\"0\" paraPrIDRef=\"{0}\" styleIDRef=\"0\" pageBreak=\"0\" columnBreak=\"0\" merged=\"0\">", cellParaPrId);
                                sb.AppendFormat("<hp:run charPrIDRef=\"{0}\">", cellCharPrId);
                                AppendHwpxTextWithFields(sb, cellVal, cell.Fields, lineStart, line.Length);
                                sb.Append("</hp:run></hp:p>");
                                lineStart += line.Length + 1;
                            }
                            sb.Append("</hp:subList>");
                            int spanW = 0, spanH = 0;
                            for (int k = c; k < Math.Min(colCnt, c + Math.Max(1, cell.ColSpan)); k++) spanW += colWidthsHu[k];
                            for (int k = r; k < Math.Min(rowCnt, r + Math.Max(1, cell.RowSpan)); k++) spanH += rowHeightsHu[k];
                            sb.AppendFormat("<hp:cellAddr colAddr=\"{0}\" rowAddr=\"{1}\"/>", c, r);
                            sb.AppendFormat("<hp:cellSpan colSpan=\"{0}\" rowSpan=\"{1}\"/>", Math.Max(1, cell.ColSpan), Math.Max(1, cell.RowSpan));
                            sb.AppendFormat("<hp:cellSz width=\"{0}\" height=\"{1}\"/>", spanW, spanH);
                            sb.Append("<hp:cellMargin left=\"510\" right=\"510\" top=\"141\" bottom=\"141\"/>");
                            sb.Append(BuildHwpxSignatureComment(cell.IsSignatureRequest, cell.SignatureRequestRecipient, cell.SignatureRequestRole, cell.SignatureRequestNote, cell.SignatureSignerName, cell.SignatureWidthMm, cell.SignatureImageBytes));
                            sb.Append("</hp:tc>");
                        }
                        sb.Append("</hp:tr>");
                    }
                    sb.Append("</hp:tbl></hp:run></hp:p>");
                }
            }

            sb.Append("</hs:sec>");

            // Assemble dynamic Contents/header.xml
            var hsb = new StringBuilder();
            hsb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\" ?>")
               .Append("<hh:head xmlns:ha=\"http://www.hancom.co.kr/hwpml/2011/app\" xmlns:hp=\"http://www.hancom.co.kr/hwpml/2011/paragraph\" xmlns:hp10=\"http://www.hancom.co.kr/hwpml/2016/paragraph\" xmlns:hs=\"http://www.hancom.co.kr/hwpml/2011/section\" xmlns:hc=\"http://www.hancom.co.kr/hwpml/2011/core\" xmlns:hh=\"http://www.hancom.co.kr/hwpml/2011/head\" xmlns:hhs=\"http://www.hancom.co.kr/hwpml/2011/history\" xmlns:hm=\"http://www.hancom.co.kr/hwpml/2011/master-page\" xmlns:hpf=\"http://www.hancom.co.kr/schema/2011/hpf\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:opf=\"http://www.idpf.org/2007/opf/\" xmlns:ooxmlchart=\"http://www.hancom.co.kr/hwpml/2016/ooxmlchart\" xmlns:hwpunitchar=\"http://www.hancom.co.kr/hwpml/2016/HwpUnitChar\" xmlns:epub=\"http://www.idpf.org/2007/ops\" xmlns:config=\"urn:oasis:names:tc:opendocument:xmlns:config:1.0\" version=\"1.5\" secCnt=\"1\">")
               .Append("<hh:beginNum page=\"1\" footnote=\"1\" endnote=\"1\" pic=\"1\" tbl=\"1\" equation=\"1\"/>")
               .Append("<hh:refList>")
               .Append("<hh:fontfaces itemCnt=\"7\">");
            foreach (string lang in new[] { "HANGUL", "LATIN", "HANJA", "JAPANESE", "OTHER", "SYMBOL", "USER" })
            {
                hsb.AppendFormat("<hh:fontface lang=\"{0}\" fontCnt=\"{1}\">", lang, fontFaceList.Count);
                for (int fi = 0; fi < fontFaceList.Count; fi++)
                    hsb.AppendFormat("<hh:font id=\"{0}\" face=\"{1}\" type=\"TTF\" isEmbedded=\"0\"/>", fi, XmlEscape(fontFaceList[fi]));
                hsb.Append("</hh:fontface>");
            }
            hsb.Append("</hh:fontfaces>");

            hsb.AppendFormat("<hh:borderFills itemCnt=\"{0}\">", borderFillList.Count);
            foreach (string bf in borderFillList) hsb.Append(bf);
            hsb.Append("</hh:borderFills>");

            hsb.AppendFormat("<hh:charProperties itemCnt=\"{0}\">", charPrList.Count);
            foreach (string cp in charPrList) hsb.Append(cp);
            hsb.Append("</hh:charProperties>");

            hsb.Append("<hh:tabProperties itemCnt=\"3\"><hh:tabPr id=\"0\" autoTabLeft=\"0\" autoTabRight=\"0\"/><hh:tabPr id=\"1\" autoTabLeft=\"1\" autoTabRight=\"0\"/><hh:tabPr id=\"2\" autoTabLeft=\"0\" autoTabRight=\"1\"/></hh:tabProperties>");
            hsb.Append("<hh:numberings itemCnt=\"1\"><hh:numbering id=\"1\" start=\"0\"><hh:paraHead start=\"1\" level=\"1\" align=\"LEFT\" useInstWidth=\"1\" autoIndent=\"1\" widthAdjust=\"0\" textOffsetType=\"PERCENT\" textOffset=\"50\" numFormat=\"DIGIT\" charPrIDRef=\"4294967295\" checkable=\"0\">^1.</hh:paraHead></hh:numbering></hh:numberings>");

            hsb.AppendFormat("<hh:paraProperties itemCnt=\"{0}\">", paraPrList.Count);
            foreach (string pp in paraPrList) hsb.Append(pp);
            hsb.Append("</hh:paraProperties>");

            hsb.AppendFormat("<hh:styles itemCnt=\"{0}\">", Styles.Count);
            foreach (var st in Styles)
            {
                int stCharPrId = st.EngName == "Page Number" ? 1
                    : st.EngName == "Header" ? 2
                    : (st.EngName == "Footnote" || st.EngName == "Endnote") ? 3
                    : st.EngName == "Memo" ? 4
                    : (st.EngName == "Outline 1" || st.EngName == "Outline 2" || st.EngName == "Outline 3") ? 5
                    : 0;
                int nextStyleId = string.Equals(st.StyleType, "CHAR", StringComparison.OrdinalIgnoreCase) ? 0 : st.Id;
                hsb.AppendFormat("<hh:style id=\"{0}\" type=\"{1}\" name=\"{2}\" engName=\"{3}\" paraPrIDRef=\"0\" charPrIDRef=\"{4}\" nextStyleIDRef=\"{5}\" langID=\"1042\" lockForm=\"0\"/>",
                    st.Id, XmlEscape(st.StyleType ?? "PARA"), XmlEscape(st.Name ?? ""), XmlEscape(st.EngName ?? ""), stCharPrId, nextStyleId);
            }
            hsb.Append("</hh:styles>")
               .Append("</hh:refList>")
               .Append("<hh:compatibleDocument targetProgram=\"HWP201X\"><hh:layoutCompatibility/></hh:compatibleDocument>")
               .Append("<hh:docOption><hh:linkinfo path=\"\" pageInherit=\"0\" footnoteInherit=\"0\"/></hh:docOption>")
               .Append("</hh:head>");

            outHeaderXml = hsb.ToString();
            return sb.ToString();
        }

        private string BuildDynamicSecPrXml(int hdrParaPrId, int ftrParaPrId, int headerStyleId)
        {
            int widthHwp = HwpUnits.MmToHwpUnit(PageSetup.EffectiveWidthMm);
            int heightHwp = HwpUnits.MmToHwpUnit(PageSetup.EffectiveHeightMm);
            string landscapeAttr = PageSetup.IsLandscape ? "NARROWLY" : "WIDELY";
            string gutterTypeAttr = PageSetup.GutterType == 1 ? "LEFT_RIGHT" : (PageSetup.GutterType == 2 ? "TOP_BOTTOM" : "LEFT_ONLY");

            int topHwp = HwpUnits.MmToHwpUnit(PageSetup.MarginTopMm);
            int bottomHwp = HwpUnits.MmToHwpUnit(PageSetup.MarginBottomMm);
            int leftHwp = HwpUnits.MmToHwpUnit(PageSetup.MarginLeftMm);
            int rightHwp = HwpUnits.MmToHwpUnit(PageSetup.MarginRightMm);
            int headerHwp = HwpUnits.MmToHwpUnit(PageSetup.MarginHeaderMm);
            int footerHwp = HwpUnits.MmToHwpUnit(PageSetup.MarginFooterMm);
            int gutterHwp = HwpUnits.MmToHwpUnit(PageSetup.MarginGutterMm);
            int colGapHwp = HwpUnits.MmToHwpUnit(PageSetup.ColumnGapMm);

            int lineGrid = (PageSetup.GridMode == HwpGridMode.LineGrid || PageSetup.GridMode == HwpGridMode.LineAndCharGrid) ? PageSetup.LinesPerPage : 0;
            int charGrid = (PageSetup.GridMode == HwpGridMode.LineAndCharGrid) ? PageSetup.CharsPerLine : 0;
            int wongoji = (PageSetup.GridMode == HwpGridMode.Wongoji200) ? 1 : 0;

            var sb = new StringBuilder();
            sb.AppendFormat("<hp:secPr id=\"\" textDirection=\"HORIZONTAL\" spaceColumns=\"{0}\" tabStop=\"8000\" tabStopVal=\"4000\" tabStopUnit=\"HWPUNIT\" outlineShapeIDRef=\"1\" memoShapeIDRef=\"0\" textVerticalWidthHead=\"0\" masterPageCnt=\"0\">", colGapHwp);
            sb.AppendFormat("<hp:grid lineGrid=\"{0}\" charGrid=\"{1}\" wonggojiFormat=\"{2}\"/>", lineGrid, charGrid, wongoji);
            sb.AppendFormat("<hp:startNum pageStartsOn=\"BOTH\" page=\"{0}\" pic=\"0\" tbl=\"0\" equation=\"0\"/>", PageSetup.StartPageNumber > 1 ? PageSetup.StartPageNumber : 0);
            sb.AppendFormat("<hp:visibility hideFirstHeader=\"{0}\" hideFirstFooter=\"{0}\" hideFirstMasterPage=\"0\" border=\"SHOW_ALL\" fill=\"SHOW_ALL\" hideFirstPageNum=\"{0}\" hideFirstEmptyLine=\"0\" showLineNumber=\"0\"/>",
                PageSetup.HideFirstPageHeaderFooter ? 1 : 0);
            sb.Append("<hp:lineNumberShape restartType=\"0\" countBy=\"0\" distance=\"0\" startNumber=\"0\"/>");
            sb.AppendFormat("<hp:pagePr landscape=\"{0}\" width=\"{1}\" height=\"{2}\" gutterType=\"{3}\">", landscapeAttr, widthHwp, heightHwp, gutterTypeAttr);
            sb.AppendFormat("<hp:margin header=\"{0}\" footer=\"{1}\" gutter=\"{2}\" left=\"{3}\" right=\"{4}\" top=\"{5}\" bottom=\"{6}\"/></hp:pagePr>",
                headerHwp, footerHwp, gutterHwp, leftHwp, rightHwp, topHwp, bottomHwp);
            sb.Append("<hp:footNotePr><hp:autoNumFormat type=\"DIGIT\" userChar=\"\" prefixChar=\"\" suffixChar=\")\" supscript=\"0\"/><hp:noteLine length=\"-1\" type=\"SOLID\" width=\"0.12 mm\" color=\"#000000\"/><hp:noteSpacing betweenNotes=\"283\" belowLine=\"567\" aboveLine=\"850\"/><hp:numbering type=\"CONTINUOUS\" newNum=\"1\"/><hp:placement place=\"EACH_COLUMN\" beneathText=\"0\"/></hp:footNotePr>");
            sb.Append("<hp:endNotePr><hp:autoNumFormat type=\"DIGIT\" userChar=\"\" prefixChar=\"\" suffixChar=\")\" supscript=\"0\"/><hp:noteLine length=\"-1\" type=\"SOLID\" width=\"0.12 mm\" color=\"#000000\"/><hp:noteSpacing betweenNotes=\"0\" belowLine=\"567\" aboveLine=\"850\"/><hp:numbering type=\"CONTINUOUS\" newNum=\"1\"/><hp:placement place=\"END_OF_DOCUMENT\" beneathText=\"0\"/></hp:endNotePr>");
            int bfRef = _pageBorderFillId;
            int pbOff = HwpUnits.MmToHwpUnit(PageSetup.PageBorderOffsetMm);
            string textBorder = PageSetup.PageBorderTextBorder == "CONTENT" ? "CONTENT" : "PAPER";
            foreach (string pageType in new[] { "BOTH", "EVEN", "ODD" })
                sb.AppendFormat("<hp:pageBorderFill type=\"{0}\" borderFillIDRef=\"{1}\" textBorder=\"{2}\" headerInside=\"{3}\" footerInside=\"{4}\" fillArea=\"PAPER\"><hp:offset left=\"{5}\" right=\"{5}\" top=\"{5}\" bottom=\"{5}\"/></hp:pageBorderFill>",
                    pageType, bfRef, textBorder, PageSetup.PageBorderHeaderInside ? 1 : 0, PageSetup.PageBorderFooterInside ? 1 : 0, pbOff);
            sb.Append("</hp:secPr>");

            sb.AppendFormat("<hp:ctrl><hp:colPr id=\"\" type=\"{0}\" layout=\"LEFT\" colCount=\"{1}\" sameSz=\"1\" sameGap=\"{2}\"/></hp:ctrl>",
                XmlEscape(PageSetup.ColumnType ?? "NEWSPAPER"), Math.Max(1, PageSetup.ColumnCount), PageSetup.ColumnCount > 1 ? colGapHwp : 0);

            // When header/footer text and page number share the same edge (top/bottom), HWP overlaps them.
            // In that case, emit the page number as a second paragraph (<hp:autoNum numType="PAGE">) inside the header/footer.
            bool numInHeader = !string.IsNullOrEmpty(PageSetup.HeaderText) && IsTopPageNumber(PageSetup.PageNumberPos);
            bool numInFooter = !string.IsNullOrEmpty(PageSetup.FooterText) && IsBottomPageNumber(PageSetup.PageNumberPos);
            if (!string.IsNullOrEmpty(PageSetup.HeaderText))
            {
                sb.Append("<hp:ctrl><hp:header id=\"1\" applyPageType=\"BOTH\"><hp:subList id=\"\" textDirection=\"HORIZONTAL\" lineWrap=\"BREAK\" vertAlign=\"TOP\">");
                if (numInHeader) sb.Append(BuildPageNumberParagraph(headerStyleId));
                sb.AppendFormat("<hp:p id=\"0\" paraPrIDRef=\"{0}\" styleIDRef=\"{1}\" pageBreak=\"0\" columnBreak=\"0\" merged=\"0\"><hp:run charPrIDRef=\"2\"><hp:t>", hdrParaPrId, headerStyleId)
                  .Append(XmlEscape(PageSetup.HeaderText)).Append("</hp:t></hp:run></hp:p></hp:subList></hp:header></hp:ctrl>");
            }
            if (!string.IsNullOrEmpty(PageSetup.FooterText))
            {
                sb.Append("<hp:ctrl><hp:footer id=\"2\" applyPageType=\"BOTH\"><hp:subList id=\"\" textDirection=\"HORIZONTAL\" lineWrap=\"BREAK\" vertAlign=\"BOTTOM\">");
                sb.AppendFormat("<hp:p id=\"0\" paraPrIDRef=\"{0}\" styleIDRef=\"{1}\" pageBreak=\"0\" columnBreak=\"0\" merged=\"0\"><hp:run charPrIDRef=\"2\"><hp:t>", ftrParaPrId, headerStyleId)
                  .Append(XmlEscape(PageSetup.FooterText)).Append("</hp:t></hp:run></hp:p>");
                if (numInFooter) sb.Append(BuildPageNumberParagraph(headerStyleId));
                sb.Append("</hp:subList></hp:footer></hp:ctrl>");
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
                sb.AppendFormat("<hp:ctrl><hp:pageNum pos=\"{0}\" formatType=\"{1}\" sideChar=\"{2}\"/></hp:ctrl>",
                    posName, XmlEscape(PageSetup.PageNumberFormat ?? "DIGIT"), PageSetup.PageNumberSideHyphen ? "-" : "");
            }

            return sb.ToString();
        }

        private int _pageNumParaPrId;

        private static bool IsTopPageNumber(HwpPageNumberPosition p)
        {
            return p == HwpPageNumberPosition.TopLeft || p == HwpPageNumberPosition.TopCenter || p == HwpPageNumberPosition.TopRight;
        }

        private static bool IsBottomPageNumber(HwpPageNumberPosition p)
        {
            return p == HwpPageNumberPosition.BottomLeft || p == HwpPageNumberPosition.BottomCenter || p == HwpPageNumberPosition.BottomRight;
        }

        private static string PageNumberAlign(HwpPageNumberPosition p)
        {
            if (p == HwpPageNumberPosition.TopLeft || p == HwpPageNumberPosition.BottomLeft) return "LEFT";
            if (p == HwpPageNumberPosition.TopRight || p == HwpPageNumberPosition.BottomRight) return "RIGHT";
            return "CENTER";
        }

        // Second paragraph for inline page number inside header/footer; restored to PageNumberPos on load.
        private string BuildPageNumberParagraph(int headerStyleId)
        {
            var sb = new StringBuilder();
            sb.AppendFormat("<hp:p id=\"0\" paraPrIDRef=\"{0}\" styleIDRef=\"{1}\" pageBreak=\"0\" columnBreak=\"0\" merged=\"0\"><hp:run charPrIDRef=\"2\">", _pageNumParaPrId, headerStyleId);
            if (PageSetup.PageNumberSideHyphen) sb.Append("<hp:t>- </hp:t>");
            sb.AppendFormat("<hp:ctrl><hp:autoNum num=\"1\" numType=\"PAGE\"><hp:autoNumFormat type=\"{0}\" userChar=\"\" prefixChar=\"\" suffixChar=\"\" supscript=\"0\"/></hp:autoNum></hp:ctrl>",
                XmlEscape(PageSetup.PageNumberFormat ?? "DIGIT"));
            if (PageSetup.PageNumberSideHyphen) sb.Append("<hp:t> -</hp:t>");
            sb.Append("</hp:run></hp:p>");
            return sb.ToString();
        }

        // Extract inline page number paragraph from header/footer XML, restore PageNumberPos, and return remaining XML.
        private string TakePageNumberParagraph(string segment, bool top)
        {
            foreach (Match pm in Regex.Matches(segment, @"<hp:p\b([^>]*)>[\s\S]*?</hp:p>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout))
            {
                if (pm.Value.IndexOf("numType=\"PAGE\"", StringComparison.OrdinalIgnoreCase) < 0) continue;
                string align = "CENTER";
                HwpxParsedParaPr pp;
                if (_loadedParaPrs.TryGetValue(ReadIntAttr(pm.Groups[1].Value, "paraPrIDRef", -1), out pp) && !string.IsNullOrEmpty(pp.Alignment))
                    align = pp.Alignment.ToUpperInvariant();
                if (align == "LEFT") PageSetup.PageNumberPos = top ? HwpPageNumberPosition.TopLeft : HwpPageNumberPosition.BottomLeft;
                else if (align == "RIGHT") PageSetup.PageNumberPos = top ? HwpPageNumberPosition.TopRight : HwpPageNumberPosition.BottomRight;
                else PageSetup.PageNumberPos = top ? HwpPageNumberPosition.TopCenter : HwpPageNumberPosition.BottomCenter;
                var mf = Regex.Match(pm.Value, @"<hp:autoNumFormat\b([^>]*)", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout);
                PageSetup.PageNumberFormat = mf.Success ? ReadStrAttr(mf.Groups[1].Value, "type", "DIGIT") : "DIGIT";
                PageSetup.PageNumberSideHyphen = pm.Value.Contains("<hp:t>- </hp:t>");
                return segment.Remove(pm.Index, pm.Length);
            }
            return segment;
        }


        // -------------------- 2. HWP 5.0 OLE Compound Document (.hwp) Reader & Writer --------------------

        private static readonly byte[] OleCompoundMagic = { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 };

        private static bool IsOleCompoundFile(string path)
        {
            byte[] head8 = new byte[8];
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                if (fs.Read(head8, 0, 8) < 8) return false;
            }
            for (int i = 0; i < 8; i++)
            {
                if (head8[i] != OleCompoundMagic[i]) return false;
            }
            return true;
        }

        private static byte[] ReadCfStream(CfbStream stream, ref long remainingTotalBytes)
        {
            if (stream.Length < 0 || stream.Length > MaxSingleArchiveEntryBytes)
                throw new InvalidDataException("OLE stream size exceeds maximum limit (64MB).");
            return HwpSecurity.ReadStreamWithLimit(stream, MaxSingleArchiveEntryBytes, ref remainingTotalBytes);
        }

        private void LoadHwp5(string path)
        {
            byte[] head4 = new byte[4];
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                fs.Read(head4, 0, (int)Math.Min(4L, fs.Length));
            }
            if (head4[0] == 'P' && head4[1] == 'K')
            {
                LoadHwpx(path);
                return;
            }
            if (head4[0] == '<' || (head4[0] == 0xEF && head4[1] == 0xBB && head4[2] == 0xBF))
            {
                LoadHmlString(HwpSecurity.ReadFileTextWithLimit(path, HwpSecurity.MaxXmlBytes));
                return;
            }

            if (!IsOleCompoundFile(path))
                throw new InvalidDataException("Not a valid HWP 5.0 OLE compound document.");

            RootStorage root;
            try
            {
                root = RootStorage.OpenRead(path);
            }
            catch (Exception ex)
            {
                throw new InvalidDataException("Not a valid HWP 5.0 OLE compound document.", ex);
            }

            using (root)
            {
                long remainingTotalBytes = MaxTotalArchiveBytes;
                bool compressed = true;
                bool encrypted = false;
                try
                {
                    CfbStream fhStream;
                    if (!root.TryOpenStream("FileHeader", out fhStream) || fhStream == null)
                        throw new InvalidDataException("Not a valid HWP 5.0 document: missing FileHeader stream.");
                    using (fhStream)
                    {
                        byte[] fh = ReadCfStream(fhStream, ref remainingTotalBytes);
                        if (fh.Length < 40)
                            throw new InvalidDataException("Not a valid HWP 5.0 document: truncated FileHeader stream.");
                        string sig = Encoding.ASCII.GetString(fh, 0, 17);
                        if (!string.Equals(sig, "HWP Document File", StringComparison.Ordinal))
                            throw new InvalidDataException("Not a valid HWP 5.0 document: unrecognized FileHeader signature.");
                        uint flags = BitConverter.ToUInt32(fh, 36);
                        compressed = (flags & 1u) != 0;
                        encrypted = (flags & 2u) != 0;
                    }
                }
                catch (InvalidDataException) { throw; }
                catch (Exception ex)
                {
                    throw new InvalidDataException("Failed to read HWP 5.0 FileHeader: " + ex.Message, ex);
                }

                if (encrypted)
                    throw new NotSupportedException("Password-protected .hwp files are not supported.");

                bool foundBodySection = false;
                try
                {
                    Storage bodyStg;
                    if (root.TryOpenStorage("BodyText", out bodyStg) && bodyStg != null)
                    {
                        for (int secIdx = 0; secIdx < 64; secIdx++)
                        {
                            CfbStream secStream;
                            if (!bodyStg.TryOpenStream("Section" + secIdx, out secStream) || secStream == null)
                                break;
                            foundBodySection = true;
                            byte[] rawSec;
                            using (secStream)
                            {
                                if (secStream.Length < 0 || secStream.Length > MaxSingleArchiveEntryBytes)
                                    throw new InvalidDataException("OLE stream size exceeds maximum limit (64MB).");
                                rawSec = ReadStreamWithLimit(secStream, MaxSingleArchiveEntryBytes);
                            }
                            if (rawSec == null) break;
                            byte[] recordBytes = rawSec;
                            if (compressed && rawSec.Length > 0)
                            {
                                using (var msIn = new MemoryStream(rawSec))
                                using (var ds = new DeflateStream(msIn, CompressionMode.Decompress))
                                {
                                    recordBytes = HwpSecurity.ReadStreamWithLimit(ds, MaxSingleArchiveEntryBytes, ref remainingTotalBytes);
                                }
                            }
                            else
                            {
                                remainingTotalBytes -= rawSec.Length;
                                if (remainingTotalBytes < 0)
                                    throw new InvalidDataException("HWP 5.0 document uncompressed size exceeds maximum limit (256MB).");
                            }
                            if (secIdx > 0 && Blocks.Count > 0)
                                Blocks.Add(StandaloneDocBlock.CreatePageBreak());
                            ParseHwp5SectionRecords(recordBytes);
                        }
                    }
                }
                catch (NotSupportedException) { throw; }
                catch (InvalidDataException) { throw; }
                catch (Exception ex)
                {
                    throw new InvalidDataException("Failed to parse HWP 5.0 BodyText section: " + ex.Message, ex);
                }

                if (!foundBodySection)
                {
                    Blocks.Clear();
                    try
                    {
                        CfbStream prvStream;
                        if (root.TryOpenStream("PrvText", out prvStream) && prvStream != null)
                        {
                            using (prvStream)
                            {
                                byte[] prvBytes = ReadCfStream(prvStream, ref remainingTotalBytes);
                                string prv = Encoding.Unicode.GetString(prvBytes);
                                ParsePreviewTextFallback(prv);
                                _loadedFromHwp5PreviewFallback = true;
                            }
                        }
                        else
                        {
                            throw new InvalidDataException("Not a valid HWP 5.0 document: missing BodyText and PrvText streams.");
                        }
                    }
                    catch (InvalidDataException) { throw; }
                    catch (Exception ex)
                    {
                        throw new InvalidDataException("Failed to read HWP 5.0 PrvText preview stream: " + ex.Message, ex);
                    }
                }
            }
        }

        private bool ParseHwp5SectionRecords(byte[] data)
        {
            if (data == null || data.Length == 0) return false;
            if (data.Length < 4)
                throw new InvalidDataException("Truncated HWP 5.0 section record header.");
            int pos = 0;
            const int HWPTAG_PARA_TEXT = 67;
            const int HWPTAG_PAGE_DEF = 73;
            const int HWPTAG_TABLE = 77;

            int pendingTableCells = 0;
            int pendingTableRows = 0;
            int pendingTableCols = 0;
            var currentTableCells = new List<string>();

            while (pos + 4 <= data.Length)
            {
                uint hdr = BitConverter.ToUInt32(data, pos);
                pos += 4;
                int tagId = (int)(hdr & 0x3FF);
                int level = (int)((hdr >> 10) & 0x3FF);
                uint size = (hdr >> 20) & 0xFFF;
                if (size == 0xFFF)
                {
                    if (pos + 4 > data.Length)
                        throw new InvalidDataException("Truncated HWP 5.0 extended record length header.");
                    size = BitConverter.ToUInt32(data, pos);
                    pos += 4;
                }
                if (pos + (long)size > data.Length)
                    throw new InvalidDataException("Truncated HWP 5.0 record payload exceeds section length.");

                RecordUnmodeledHwp5Record(tagId, data, pos, size);

                if (tagId == HWPTAG_PAGE_DEF && size >= 40)
                {
                    // HWP 5.0 HWPTAG_PAGE_DEF (Tag 73): width(4), height(4), left(4), right(4), top(4), bottom(4), header(4), footer(4), gutter(4), prop(4)
                    int w = BitConverter.ToInt32(data, pos + 0);
                    int h = BitConverter.ToInt32(data, pos + 4);
                    int left = BitConverter.ToInt32(data, pos + 8);
                    int right = BitConverter.ToInt32(data, pos + 12);
                    int top = BitConverter.ToInt32(data, pos + 16);
                    int bottom = BitConverter.ToInt32(data, pos + 20);
                    int header = BitConverter.ToInt32(data, pos + 24);
                    int footer = BitConverter.ToInt32(data, pos + 28);
                    int gutter = BitConverter.ToInt32(data, pos + 32);
                    uint prop = BitConverter.ToUInt32(data, pos + 36);

                    if (w > 1000 && h > 1000)
                    {
                        PageSetup.PaperWidthMm = HwpUnits.HwpUnitToMm(Math.Min(w, h));
                        PageSetup.PaperHeightMm = HwpUnits.HwpUnitToMm(Math.Max(w, h));
                        PageSetup.IsLandscape = (prop & 1u) != 0 || (w > h);
                        PageSetup.MarginLeftMm = HwpUnits.HwpUnitToMm(left);
                        PageSetup.MarginRightMm = HwpUnits.HwpUnitToMm(right);
                        PageSetup.MarginTopMm = HwpUnits.HwpUnitToMm(top);
                        PageSetup.MarginBottomMm = HwpUnits.HwpUnitToMm(bottom);
                        PageSetup.MarginHeaderMm = HwpUnits.HwpUnitToMm(header);
                        PageSetup.MarginFooterMm = HwpUnits.HwpUnitToMm(footer);
                        PageSetup.MarginGutterMm = HwpUnits.HwpUnitToMm(gutter);
                    }
                }
                else if (tagId == HWPTAG_TABLE && size >= 8)
                {
                    FlushPendingHwp5Table(ref pendingTableRows, ref pendingTableCols, ref pendingTableCells, currentTableCells);
                    pendingTableRows = BitConverter.ToUInt16(data, pos + 4);
                    pendingTableCols = BitConverter.ToUInt16(data, pos + 6);
                    HwpSecurity.ValidateTableDimensions(pendingTableRows, pendingTableCols);
                    pendingTableCells = checked(pendingTableRows * pendingTableCols);
                    currentTableCells.Clear();
                }
                else if (tagId == HWPTAG_PARA_TEXT)
                {
                    string paraText = DecodeHwp5ParaText(data, pos, (int)size);
                    if (pendingTableCells > 0 && level > 0)
                    {
                        currentTableCells.Add(paraText.Trim());
                        pendingTableCells--;
                        if (pendingTableCells == 0)
                        {
                            FlushPendingHwp5Table(ref pendingTableRows, ref pendingTableCols, ref pendingTableCells, currentTableCells);
                        }
                    }
                    else
                    {
                        FlushPendingHwp5Table(ref pendingTableRows, ref pendingTableCols, ref pendingTableCells, currentTableCells);
                        if (!string.IsNullOrEmpty(paraText))
                            Blocks.Add(StandaloneDocBlock.CreateParagraph(paraText));
                    }
                }
                pos += (int)size;
            }
            if (pos < data.Length)
                throw new InvalidDataException("Truncated HWP 5.0 record header at end of section.");
            FlushPendingHwp5Table(ref pendingTableRows, ref pendingTableCols, ref pendingTableCells, currentTableCells);
            return Blocks.Count > 0;
        }

        private void FlushPendingHwp5Table(ref int rows, ref int cols, ref int remaining, List<string> cells)
        {
            if (rows > 0 && cols > 0 && cells.Count > 0)
            {
                HwpSecurity.ValidateTableDimensions(rows, cols);
                var tblRows = new List<string[]>();
                int k = 0;
                for (int r = 0; r < rows; r++)
                {
                    var arr = new string[cols];
                    for (int c = 0; c < cols; c++)
                        arr[c] = k < cells.Count ? cells[k++] : "";
                    tblRows.Add(arr);
                }
                Blocks.Add(StandaloneDocBlock.CreateTable(tblRows));
            }
            rows = 0;
            cols = 0;
            remaining = 0;
            cells.Clear();
        }

        private static string DecodeHwp5ParaText(byte[] buf, int offset, int byteLen)
        {
            var sb = new StringBuilder();
            int end = offset + byteLen;
            int i = offset;
            while (i + 2 <= end)
            {
                ushort ch = BitConverter.ToUInt16(buf, i);
                i += 2;
                if (ch == 0 || ch == 13) break;
                if (ch == 9)
                {
                    sb.Append('\t');
                    // HWP 5.0 inline TAB control is 8 WCHARs (opening 0x0009 + 8-byte payload + 4 reserved zero bytes + closing 0x0009).
                    // Only skip the 14 trailing bytes when both the reserved bytes are zero and the closing marker matches; bare 2-byte tabs advance by 2 only.
                    if (i + 14 <= end && BitConverter.ToUInt32(buf, i + 8) == 0u && BitConverter.ToUInt16(buf, i + 12) == 9)
                        i += 14;
                    continue;
                }
                if (ch == 10) { sb.Append('\n'); continue; }
                if (ch == 4 || ch == 5 || ch == 6 || ch == 7 || ch == 8 || ch == 19 || ch == 20)
                {
                    if (i + 14 <= end && BitConverter.ToUInt16(buf, i + 12) == ch)
                        i += 14;
                    continue;
                }
                if (ch == 1 || ch == 2 || ch == 3 || ch == 11 || ch == 12 ||
                    ch == 14 || ch == 15 || ch == 16 || ch == 17 || ch == 18 ||
                    ch == 21 || ch == 22 || ch == 23)
                {
                    i += 14;
                    continue;
                }
                if (ch < 32) continue;
                sb.Append((char)ch);
            }
            return sb.ToString();
        }

        private void ParsePreviewTextFallback(string prv)
        {
            if (string.IsNullOrEmpty(prv)) return;
            var tableRows = new List<string[]>();
            foreach (string rawLine in prv.Replace("\r\n", "\n").Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.StartsWith("<") && line.EndsWith(">") && line.Contains("><"))
                {
                    var cells = new List<string>();
                    foreach (Match m in Regex.Matches(line, @"<([^>]*)>", RegexOptions.None, HwpSecurity.RegexTimeout))
                        cells.Add(m.Groups[1].Value);
                    if (cells.Count > 0) tableRows.Add(cells.ToArray());
                }
                else
                {
                    if (tableRows.Count > 0)
                    {
                        Blocks.Add(StandaloneDocBlock.CreateTable(tableRows));
                        tableRows.Clear();
                    }
                    if (!string.IsNullOrEmpty(line))
                        Blocks.Add(StandaloneDocBlock.CreateParagraph(line));
                }
            }
            if (tableRows.Count > 0)
                Blocks.Add(StandaloneDocBlock.CreateTable(tableRows));
        }

        private void SaveHwp5(string path)
        {
            EnsureNoContentLossForModelSave(".hwp");
            string tempPath = path + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                using (RootStorage root = RootStorage.Create(tempPath, OpenMcdf.Version.V3))
                {
                    byte[] fh = new byte[256];
                    byte[] sig = Encoding.ASCII.GetBytes("HWP Document File");
                    Array.Copy(sig, 0, fh, 0, sig.Length);
                    BitConverter.GetBytes((uint)0x05010001).CopyTo(fh, 32);
                    BitConverter.GetBytes((uint)0x00000000).CopyTo(fh, 36);
                    using (CfbStream fhStream = root.CreateStream("FileHeader"))
                    {
                        fhStream.Write(fh, 0, fh.Length);
                    }

                    byte[] prvBytes = Encoding.Unicode.GetBytes(BuildPreviewText());
                    using (CfbStream prvStream = root.CreateStream("PrvText"))
                    {
                        prvStream.Write(prvBytes, 0, prvBytes.Length);
                    }

                    using (var docInfoMs = new MemoryStream())
                    {
                        byte[] propData = new byte[26];
                        BitConverter.GetBytes((ushort)1).CopyTo(propData, 0);
                        BitConverter.GetBytes((ushort)PageSetup.StartPageNumber).CopyTo(propData, 2);
                        WriteHwp5Record(docInfoMs, 16, 0, propData);
                        byte[] diBytes = docInfoMs.ToArray();
                        using (CfbStream diStream = root.CreateStream("DocInfo"))
                        {
                            diStream.Write(diBytes, 0, diBytes.Length);
                        }
                    }

                    Storage bodyStg = root.CreateStorage("BodyText");
                    using (var secMs = new MemoryStream())
                    {
                        byte[] pageDef = new byte[40];
                        BitConverter.GetBytes(HwpUnits.MmToHwpUnit(PageSetup.EffectiveWidthMm)).CopyTo(pageDef, 0);
                        BitConverter.GetBytes(HwpUnits.MmToHwpUnit(PageSetup.EffectiveHeightMm)).CopyTo(pageDef, 4);
                        BitConverter.GetBytes(HwpUnits.MmToHwpUnit(PageSetup.MarginLeftMm)).CopyTo(pageDef, 8);
                        BitConverter.GetBytes(HwpUnits.MmToHwpUnit(PageSetup.MarginRightMm)).CopyTo(pageDef, 12);
                        BitConverter.GetBytes(HwpUnits.MmToHwpUnit(PageSetup.MarginTopMm)).CopyTo(pageDef, 16);
                        BitConverter.GetBytes(HwpUnits.MmToHwpUnit(PageSetup.MarginBottomMm)).CopyTo(pageDef, 20);
                        BitConverter.GetBytes(HwpUnits.MmToHwpUnit(PageSetup.MarginHeaderMm)).CopyTo(pageDef, 24);
                        BitConverter.GetBytes(HwpUnits.MmToHwpUnit(PageSetup.MarginFooterMm)).CopyTo(pageDef, 28);
                        BitConverter.GetBytes(HwpUnits.MmToHwpUnit(PageSetup.MarginGutterMm)).CopyTo(pageDef, 32);
                        BitConverter.GetBytes((uint)(PageSetup.IsLandscape ? 1u : 0u) | ((uint)PageSetup.GutterType << 1)).CopyTo(pageDef, 36);
                        WriteHwp5Record(secMs, 73, 1, pageDef);

                        foreach (var b in Blocks)
                        {
                            if (b.Kind == StandaloneBlockKind.Paragraph)
                            {
                                WriteHwp5Para(secMs, b.Text ?? "", 0);
                            }
                            else if (b.Kind == StandaloneBlockKind.Table && b.Rows != null && b.Rows.Count > 0)
                            {
                                b.SyncRowsFromCellGrid();
                                int rCnt = b.Rows.Count;
                                int cCnt = b.Rows.Max(r => r.Length);
                                byte[] tblProp = new byte[18];
                                BitConverter.GetBytes((ushort)rCnt).CopyTo(tblProp, 4);
                                BitConverter.GetBytes((ushort)cCnt).CopyTo(tblProp, 6);
                                WriteHwp5Record(secMs, 77, 1, tblProp);
                                for (int r = 0; r < rCnt; r++)
                                {
                                    var row = b.Rows[r];
                                    for (int c = 0; c < cCnt; c++)
                                    {
                                        string cellText = c < row.Length ? (row[c] ?? "") : "";
                                        WriteHwp5Para(secMs, cellText, 1);
                                    }
                                }
                            }
                        }
                        byte[] secBytes = secMs.ToArray();
                        using (CfbStream sec0 = bodyStg.CreateStream("Section0"))
                        {
                            sec0.Write(secBytes, 0, secBytes.Length);
                        }
                    }
                    root.Flush();
                }
                CommitTempFileAtomically(tempPath, path);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }

        private static void WriteHwp5Para(Stream s, string text, int level)
        {
            string norm = (text ?? "").Replace("\r\n", "\n").Replace("\r", "\n");
            using (var ms = new MemoryStream((norm.Length + 1) * 2))
            {
                for (int k = 0; k < norm.Length; k++)
                {
                    char c = norm[k];
                    if (c == '\t')
                    {
                        // HWP 5.0 inline TAB control: 8 WCHARs (0x0009 + 12 zero bytes + 0x0009)
                        ms.WriteByte(0x09); ms.WriteByte(0x00);
                        for (int z = 0; z < 12; z++) ms.WriteByte(0x00);
                        ms.WriteByte(0x09); ms.WriteByte(0x00);
                    }
                    else if (c == '\n')
                    {
                        ms.WriteByte(0x0A); ms.WriteByte(0x00);
                    }
                    else if (c >= 0x20)
                    {
                        ushort u = c;
                        ms.WriteByte((byte)(u & 0xFF));
                        ms.WriteByte((byte)(u >> 8));
                    }
                }
                ms.WriteByte(0x0D); ms.WriteByte(0x00);

                byte[] textBytes = ms.ToArray();
                uint wcharCount = (uint)(textBytes.Length / 2);
                byte[] paraHdr = new byte[22];
                BitConverter.GetBytes(wcharCount).CopyTo(paraHdr, 0);
                WriteHwp5Record(s, 66, level, paraHdr);
                WriteHwp5Record(s, 67, level, textBytes);
            }
        }

        private static void WriteHwp5Record(Stream s, int tagId, int level, byte[] payload)
        {
            uint len = (uint)(payload != null ? payload.Length : 0);
            if (len < 0xFFF)
            {
                uint hdr = (uint)(tagId & 0x3FF) | ((uint)(level & 0x3FF) << 10) | (len << 20);
                byte[] hb = BitConverter.GetBytes(hdr);
                s.Write(hb, 0, 4);
            }
            else
            {
                uint hdr = (uint)(tagId & 0x3FF) | ((uint)(level & 0x3FF) << 10) | (0xFFFu << 20);
                byte[] hb = BitConverter.GetBytes(hdr);
                byte[] lb = BitConverter.GetBytes(len);
                s.Write(hb, 0, 4);
                s.Write(lb, 0, 4);
            }
            if (payload != null && payload.Length > 0)
                s.Write(payload, 0, payload.Length);
        }

        // -------------------- 3. HWPML 2.x (.hml) Reader & Writer --------------------

        public void LoadHmlString(string hml)
        {
            if (string.IsNullOrEmpty(hml)) return;
            if (hml.Length > 64_000_000)
                throw new InvalidDataException("HML document exceeds maximum allowed size.");

            var doc = HwpSecurity.ParseXml(hml);
            if (doc.Root == null) return;
            VerifyMaxNestingDepth(doc.Root);

            var pageDefEl = doc.Descendants().FirstOrDefault(e => e.Name.LocalName.Equals("PAGEDEF", StringComparison.OrdinalIgnoreCase));
            if (pageDefEl != null)
            {
                PageSetup.PaperWidthMm = HwpUnits.HwpUnitToMm(ReadIntAttrIgnoreCase(pageDefEl, "Width", HwpUnits.MmToHwpUnit(210.0)));
                PageSetup.PaperHeightMm = HwpUnits.HwpUnitToMm(ReadIntAttrIgnoreCase(pageDefEl, "Height", HwpUnits.MmToHwpUnit(297.0)));
                PageSetup.IsLandscape = ReadIntAttrIgnoreCase(pageDefEl, "Landscape", 0) == 1;
            }
            var marginEl = doc.Descendants().FirstOrDefault(e => e.Name.LocalName.Equals("PAGEMARGIN", StringComparison.OrdinalIgnoreCase));
            if (marginEl != null)
            {
                PageSetup.MarginTopMm = HwpUnits.HwpUnitToMm(ReadIntAttrIgnoreCase(marginEl, "Top", HwpUnits.MmToHwpUnit(20.0)));
                PageSetup.MarginBottomMm = HwpUnits.HwpUnitToMm(ReadIntAttrIgnoreCase(marginEl, "Bottom", HwpUnits.MmToHwpUnit(15.0)));
                PageSetup.MarginLeftMm = HwpUnits.HwpUnitToMm(ReadIntAttrIgnoreCase(marginEl, "Left", HwpUnits.MmToHwpUnit(30.0)));
                PageSetup.MarginRightMm = HwpUnits.HwpUnitToMm(ReadIntAttrIgnoreCase(marginEl, "Right", HwpUnits.MmToHwpUnit(30.0)));
                PageSetup.MarginHeaderMm = HwpUnits.HwpUnitToMm(ReadIntAttrIgnoreCase(marginEl, "Header", HwpUnits.MmToHwpUnit(15.0)));
                PageSetup.MarginFooterMm = HwpUnits.HwpUnitToMm(ReadIntAttrIgnoreCase(marginEl, "Footer", HwpUnits.MmToHwpUnit(15.0)));
            }

            var bodyEl = doc.Root.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("BODY", StringComparison.OrdinalIgnoreCase));
            var sections = bodyEl != null
                ? bodyEl.Elements().Where(e => e.Name.LocalName.Equals("SECTION", StringComparison.OrdinalIgnoreCase)).ToList()
                : new List<XElement>();
            IEnumerable<XElement> containers = sections.Count > 0
                ? (IEnumerable<XElement>)sections
                : new[] { bodyEl ?? doc.Root };

            int tableIndex = 1;
            foreach (var container in containers)
            {
                foreach (var child in container.Elements())
                {
                    string local = child.Name.LocalName;
                    if (local.Equals("TABLE", StringComparison.OrdinalIgnoreCase))
                    {
                        var tInfo = HmlTableParser.ParseTableElement(child, tableIndex);
                        if (tInfo != null && tInfo.Rows.Count > 0)
                        {
                            Blocks.Add(StandaloneDocBlock.CreateTable(tInfo.Rows));
                            tableIndex++;
                        }
                    }
                    else if (local.Equals("P", StringComparison.OrdinalIgnoreCase))
                    {
                        var paraSb = new StringBuilder();
                        AppendHmlParagraphElementInOrder(child, paraSb, ref tableIndex);
                        if (paraSb.Length > 0)
                            Blocks.Add(StandaloneDocBlock.CreateParagraph(paraSb.ToString()));
                    }
                }
            }
        }

        private void AppendHmlParagraphElementInOrder(XElement container, StringBuilder paraSb, ref int tableIndex)
        {
            foreach (var child in container.Elements())
            {
                string local = child.Name.LocalName;
                if (local.Equals("CHAR", StringComparison.OrdinalIgnoreCase))
                {
                    paraSb.Append(HmlTableParser.ExtractHmlCharText(child));
                }
                else if (local.Equals("TABLE", StringComparison.OrdinalIgnoreCase))
                {
                    if (paraSb.Length > 0)
                    {
                        Blocks.Add(StandaloneDocBlock.CreateParagraph(paraSb.ToString()));
                        paraSb.Clear();
                    }
                    var tInfo = HmlTableParser.ParseTableElement(child, tableIndex);
                    if (tInfo != null && tInfo.Rows.Count > 0)
                    {
                        Blocks.Add(StandaloneDocBlock.CreateTable(tInfo.Rows));
                        tableIndex++;
                    }
                }
                else if (local.Equals("TEXT", StringComparison.OrdinalIgnoreCase))
                {
                    AppendHmlParagraphElementInOrder(child, paraSb, ref tableIndex);
                }
            }
        }

        private static int ReadIntAttrIgnoreCase(XElement el, string attrName, int defVal)
        {
            if (el == null) return defVal;
            var attr = el.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals(attrName, StringComparison.OrdinalIgnoreCase));
            int v;
            return (attr != null && int.TryParse(attr.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) ? v : defVal;
        }

        public string BuildHml2XString()
        {
            var sb = new StringBuilder();
            sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"no\" ?>");
            sb.AppendLine("<HWPML Version=\"2.8\" SubVersion=\"8.0.0.0\" Style=\"embed\">");
            sb.AppendLine("<HEAD SecCnt=\"1\"/><BODY><SECTION Id=\"0\">");
            sb.AppendFormat("<P><TEXT><SECDEF><PAGEDEF Landscape=\"{0}\" Width=\"{1}\" Height=\"{2}\" GutterType=\"{3}\">",
                PageSetup.IsLandscape ? 1 : 0,
                HwpUnits.MmToHwpUnit(PageSetup.EffectiveWidthMm),
                HwpUnits.MmToHwpUnit(PageSetup.EffectiveHeightMm),
                PageSetup.GutterType);
            sb.AppendFormat("<PAGEMARGIN Left=\"{0}\" Right=\"{1}\" Top=\"{2}\" Bottom=\"{3}\" Header=\"{4}\" Footer=\"{5}\" Gutter=\"{6}\"/>",
                HwpUnits.MmToHwpUnit(PageSetup.MarginLeftMm),
                HwpUnits.MmToHwpUnit(PageSetup.MarginRightMm),
                HwpUnits.MmToHwpUnit(PageSetup.MarginTopMm),
                HwpUnits.MmToHwpUnit(PageSetup.MarginBottomMm),
                HwpUnits.MmToHwpUnit(PageSetup.MarginHeaderMm),
                HwpUnits.MmToHwpUnit(PageSetup.MarginFooterMm),
                HwpUnits.MmToHwpUnit(PageSetup.MarginGutterMm));
            sb.AppendLine("</PAGEDEF></SECDEF></TEXT></P>");

            foreach (var b in Blocks)
            {
                if (b.Kind == StandaloneBlockKind.Paragraph)
                {
                    sb.Append("<P><TEXT><CHAR>").Append(XmlEscape(b.Text ?? "")).AppendLine("</CHAR></TEXT></P>");
                }
                else if (b.Kind == StandaloneBlockKind.Table && b.Rows != null && b.Rows.Count > 0)
                {
                    b.SyncRowsFromCellGrid();
                    int rCnt = b.Rows.Count;
                    int cCnt = b.Rows.Max(r => r.Length);
                    sb.AppendFormat("<P><TEXT><TABLE RowCount=\"{0}\" ColCount=\"{1}\">{2}", rCnt, cCnt, Environment.NewLine);
                    foreach (var r in b.Rows)
                    {
                        sb.Append("<ROW>");
                        for (int c = 0; c < cCnt; c++)
                        {
                            string v = c < r.Length ? (r[c] ?? "") : "";
                            sb.Append("<CELL><PARALIST><P><TEXT><CHAR>").Append(XmlEscape(v)).Append("</CHAR></TEXT></P></PARALIST></CELL>");
                        }
                        sb.AppendLine("</ROW>");
                    }
                    sb.AppendLine("</TABLE></TEXT></P>");
                }
            }
            sb.AppendLine("</SECTION></BODY></HWPML>");
            return sb.ToString();
        }

        // -------------------- OWPML (.hwpx) Standard XML Templates --------------------

        private const string DefaultHwpxVersionXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\" ?>" +
            "<hv:HCFVersion xmlns:hv=\"http://www.hancom.co.kr/hwpml/2011/version\" tagetApplication=\"WORDPROCESSOR\" major=\"5\" minor=\"1\" micro=\"1\" buildNumber=\"0\" os=\"1\" xmlVersion=\"1.5\" application=\"hwp-ai\" appVersion=\"0.4.0\"/>";

        private const string DefaultHwpxSettingsXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\" ?>" +
            "<ha:HWPApplicationSetting xmlns:ha=\"http://www.hancom.co.kr/hwpml/2011/app\" xmlns:config=\"urn:oasis:names:tc:opendocument:xmlns:config:1.0\">" +
            "<ha:CaretPosition listIDRef=\"0\" paraIDRef=\"0\" pos=\"0\"/></ha:HWPApplicationSetting>";

        private const string DefaultHwpxContainerXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\" ?>" +
            "<ocf:container xmlns:ocf=\"urn:oasis:names:tc:opendocument:xmlns:container\" xmlns:hpf=\"http://www.hancom.co.kr/schema/2011/hpf\">" +
            "<ocf:rootfiles>" +
            "<ocf:rootfile full-path=\"Contents/content.hpf\" media-type=\"application/hwpml-package+xml\"/>" +
            "<ocf:rootfile full-path=\"Preview/PrvText.txt\" media-type=\"text/plain\"/>" +
            "<ocf:rootfile full-path=\"META-INF/container.rdf\" media-type=\"application/rdf+xml\"/>" +
            "</ocf:rootfiles></ocf:container>";

        private const string DefaultHwpxManifestXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\" ?>" +
            "<odf:manifest xmlns:odf=\"urn:oasis:names:tc:opendocument:xmlns:manifest:1.0\"/>";

        private const string DefaultHwpxContainerRdf =
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\" ?>" +
            "<rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
            "<rdf:Description rdf:about=\"\"><rdf:type rdf:resource=\"http://www.hancom.co.kr/hwpml/2011/package/Package\"/></rdf:Description>" +
            "</rdf:RDF>";

        private static string BuildHwpxContentHpf()
        {
            string nowIso = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            return "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\" ?>" +
                "<opf:package xmlns:ha=\"http://www.hancom.co.kr/hwpml/2011/app\" xmlns:hp=\"http://www.hancom.co.kr/hwpml/2011/paragraph\" xmlns:hp10=\"http://www.hancom.co.kr/hwpml/2016/paragraph\" xmlns:hs=\"http://www.hancom.co.kr/hwpml/2011/section\" xmlns:hc=\"http://www.hancom.co.kr/hwpml/2011/core\" xmlns:hh=\"http://www.hancom.co.kr/hwpml/2011/head\" xmlns:hhs=\"http://www.hancom.co.kr/hwpml/2011/history\" xmlns:hm=\"http://www.hancom.co.kr/hwpml/2011/master-page\" xmlns:hpf=\"http://www.hancom.co.kr/schema/2011/hpf\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:opf=\"http://www.idpf.org/2007/opf/\" xmlns:ooxmlchart=\"http://www.hancom.co.kr/hwpml/2016/ooxmlchart\" xmlns:hwpunitchar=\"http://www.hancom.co.kr/hwpml/2016/HwpUnitChar\" xmlns:epub=\"http://www.idpf.org/2007/ops\" xmlns:config=\"urn:oasis:names:tc:opendocument:xmlns:config:1.0\" version=\"\" unique-identifier=\"\" id=\"\">" +
                "<opf:metadata><opf:title/><opf:language>ko</opf:language>" +
                "<opf:meta name=\"CreatedDate\" content=\"text\">" + nowIso + "</opf:meta>" +
                "<opf:meta name=\"ModifiedDate\" content=\"text\">" + nowIso + "</opf:meta>" +
                "</opf:metadata>" +
                "<opf:manifest>" +
                "<opf:item id=\"header\" href=\"Contents/header.xml\" media-type=\"application/xml\"/>" +
                "<opf:item id=\"section0\" href=\"Contents/section0.xml\" media-type=\"application/xml\"/>" +
                "<opf:item id=\"settings\" href=\"settings.xml\" media-type=\"application/xml\"/>" +
                "</opf:manifest>" +
                "<opf:spine><opf:itemref idref=\"header\" linear=\"yes\"/><opf:itemref idref=\"section0\" linear=\"yes\"/></opf:spine>" +
                "</opf:package>";
        }
    }
}
