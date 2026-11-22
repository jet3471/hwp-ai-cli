using System;
using System.Globalization;

namespace HwpAiAssistant.Layout
{
    /// <summary>
    /// Shared clean-room character and line measurement primitives on the 1/1800-inch (4-HWPUNIT) grid
    /// with Unicode General Category line-break rules.
    /// </summary>
    internal static class HwpxTextMeasure
    {
        public static int LangIndex(int cp)
        {
            if ((cp >= 0xAC00 && cp <= 0xD7A3) || (cp >= 0x1100 && cp <= 0x11FF) || (cp >= 0x3130 && cp <= 0x318F))
                return 0;
            if ((cp >= 0x4E00 && cp <= 0x9FFF) || (cp >= 0x3400 && cp <= 0x4DBF) || (cp >= 0x20000 && cp <= 0x2FA1F))
                return 2;
            if ((cp >= 0x3040 && cp <= 0x30FF) || (cp >= 0xFF66 && cp <= 0xFF9F))
                return 3;
            if (cp >= 0 && cp < 0x2000)
                return 1;
            return 5;
        }

        public static int EmMilli(string face, int cp, int lang, out bool exact)
        {
            var m = FontMetrics.Find(face, out exact);
            if (cp == ' ' || cp == '\u00A0')
                return 500;
            int w;
            if (m != null && m.TryGetAdvanceMilli(cp, lang, out w))
                return w;
            return (lang == 0 || lang == 2 || lang == 3 || lang == 5) ? 1000 : 500;
        }

        public static int Advance(string face, int cp, int heightHu, int ratio, int spacing, out bool exact)
        {
            int lang = LangIndex(cp);
            int em = EmMilli(face, cp, lang, out exact);
            long deviceUnits = ((long)em * heightHu * ratio) / 400000L;
            long spacingUnits = spacing != 0 ? (deviceUnits * spacing) / 100L : 0L;
            return (int)Math.Max(deviceUnits + spacingUnits, deviceUnits / 2L) * 4;
        }

        public static bool IsLineStartForbidden(char ch)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat == UnicodeCategory.ClosePunctuation || cat == UnicodeCategory.FinalQuotePunctuation)
                return true;
            switch (ch)
            {
                case '.':
                case ',':
                case '!':
                case '?':
                case ':':
                case ';':
                case '%':
                case '\u2026':
                case '\u00B7':
                case '\u2030':
                case '\u2103':
                case '\u00B0':
                case '\u3001':
                case '\u3002':
                    return true;
                default:
                    return false;
            }
        }

        public static bool IsLineEndForbidden(char ch)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            return cat == UnicodeCategory.OpenPunctuation ||
                   cat == UnicodeCategory.InitialQuotePunctuation ||
                   cat == UnicodeCategory.CurrencySymbol;
        }

        public static int LineSpacing(string lineSpacingType, int lineSpacingValue, int lineHeightHu)
        {
            if (lineSpacingType == "FIXED" || lineSpacingType == "AT_LEAST")
                return Math.Max(lineSpacingValue - lineHeightHu, 0);
            if (lineSpacingType == "BETWEEN_LINES")
                return lineSpacingValue;
            int pct = lineSpacingType == "PERCENT" ? lineSpacingValue : 160;
            long num = (long)lineHeightHu * (pct - 100);
            return (int)((num >= 0 ? num + 200 : num - 200) / 400) * 4;
        }
    }
}
