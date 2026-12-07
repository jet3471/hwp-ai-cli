using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace HwpAiAssistant
{
    public static partial class HwpStandaloneProgram
    {
        private static readonly HashSet<string> KnownCliSubcommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "cli", "--cli", "--help", "-h", "help",
            "create", "read", "insert-text", "replace", "set-table", "export", "ask",
            "page-setup", "columns", "header-footer", "format", "merge-cells", "split-cell", "style-table", "footnote", "template", "stats",
            "field", "fields", "fill", "cell", "table-layout", "page-border", "layout",
            "sign", "sign-stamp", "sign-image", "sign-request", "request-sign"
        };

        private static readonly HashSet<string> SupportedTemplates = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "official", "report", "minutes", "paper2col"
        };

        private static readonly HashSet<string> WriteInPlaceCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "create", "template", "page-setup", "columns", "header-footer", "page-border",
            "format", "insert-text", "replace", "sign-image", "footnote",
            "set-table", "style-table", "table-layout", "cell", "merge-cells", "split-cell", "field"
        };

        private static readonly HashSet<string> ValidParaAligns = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "LEFT", "CENTER", "RIGHT", "JUSTIFY"
        };

        private static readonly HashSet<string> ValidHorzAligns = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "LEFT", "CENTER", "RIGHT"
        };

        private static readonly HashSet<string> ValidVertAligns = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "TOP", "CENTER", "BOTTOM"
        };

        private static readonly HashSet<string> ValidPageNumberFormats = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "DIGIT", "CIRCLED_DIGIT", "ROMAN_CAPITAL", "ROMAN_SMALL",
            "LATIN_CAPITAL", "LATIN_SMALL", "CIRCLED_LATIN_CAPITAL", "CIRCLED_LATIN_SMALL",
            "HANGUL_SYLLABLE", "CIRCLED_HANGUL_SYLLABLE", "HANGUL_JAMO", "CIRCLED_HANGUL_JAMO",
            "HANGUL_PHONETIC", "IDEOGRAPH", "CIRCLED_IDEOGRAPH"
        };

        private static bool IsValidHexColor(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length != 7 || s[0] != '#') return false;
            for (int i = 1; i < 7; i++)
            {
                char c = s[i];
                bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!isHex) return false;
            }
            return true;
        }

        private static bool IsValidHexColorOrNone(string s)
        {
            return !string.IsNullOrEmpty(s) && (s.Equals("none", StringComparison.OrdinalIgnoreCase) || IsValidHexColor(s));
        }


        // Options that take a value. The word after them (or the part after '=' in --name=value) is
        // that value and is never read as a flag such as --json, --force or -h.
        private static readonly HashSet<string> ValueOptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "--text", "--table", "--template", "--type",
            "--paper", "--preset", "--orientation", "--top", "--bottom", "--left", "--right", "--header", "--footer", "--gutter",
            "--count", "--gap",
            "--page-number", "--num-format", "--header-align", "--footer-align", "--header-line",
            "--width", "--color", "--offset", "--from", "--bg",
            "--style", "--font", "--size", "--align", "--line-spacing", "--space-before", "--space-after", "--match", "--index",
            "--r1", "--c1", "--r2", "--c2", "--row", "--col", "--rows", "--cols",
            "--format", "--after", "--old", "--new", "--nth", "--image",
            "--name", "--value", "--direction", "--help-text", "--paragraph",
            "--set", "--out", "--valign", "--encoding",
            "--border", "--outline", "--border-left", "--border-right", "--border-top", "--border-bottom",
            "--widths", "--heights", "--page", "--dpi",
            "--recipient", "--prompt", "--agent"
        };

        // Whether an option takes a value in this command: set-table --new and table-layout --header are flags.
        private static bool TakesValue(string cmd, string option)
        {
            if (option == null || !ValueOptions.Contains(option)) return false;
            if (cmd == "set-table" && option.Equals("--new", StringComparison.OrdinalIgnoreCase)) return false;
            if (cmd == "table-layout" && option.Equals("--header", StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        private static bool IsJsonFlag(string a)
        {
            return a != null && a.Equals("--json", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsCliPrefix(string a)
        {
            return a != null && (a.Trim().Equals("cli", StringComparison.OrdinalIgnoreCase) || a.Trim().Equals("--cli", StringComparison.OrdinalIgnoreCase));
        }

        // Marks every word that is the value of the option before it. args[cmdIndex] is the command.
        [ThreadStatic] private static string[] _cachedPosArgs;
        [ThreadStatic] private static int _cachedPosCmdIdx;
        [ThreadStatic] private static bool[] _cachedPosResult;

        private static bool[] ValuePositions(string[] args, int cmdIndex)
        {
            if (ReferenceEquals(_cachedPosArgs, args) && _cachedPosCmdIdx == cmdIndex && _cachedPosResult != null)
                return _cachedPosResult;
            var isValue = new bool[args.Length];
            if (cmdIndex < 0 || cmdIndex >= args.Length || args[cmdIndex] == null) return isValue;
            string cmd = args[cmdIndex].Trim().ToLowerInvariant();
            for (int i = cmdIndex + 1; i < args.Length - 1; i++)
            {
                if (TakesValue(cmd, args[i]))
                {
                    isValue[i + 1] = true;
                    i++;
                }
            }
            _cachedPosArgs = args;
            _cachedPosCmdIdx = cmdIndex;
            _cachedPosResult = isValue;
            return isValue;
        }

        private static string[] StripJsonFlag(string[] args, out bool jsonMode)
        {
            jsonMode = false;
            // The command is the first word that is neither --json nor the optional cli prefix.
            int cmdIndex = 0;
            while (cmdIndex < args.Length && (IsJsonFlag(args[cmdIndex]) || IsCliPrefix(args[cmdIndex]))) cmdIndex++;
            bool[] isValue = ValuePositions(args, cmdIndex);
            var list = new List<string>(args.Length);
            for (int i = 0; i < args.Length; i++)
            {
                if (!isValue[i] && IsJsonFlag(args[i]))
                {
                    jsonMode = true;
                }
                else
                {
                    list.Add(args[i]);
                }
            }
            return list.ToArray();
        }


        // Limits for number options (CLI-1): values outside them would write a document the word processor rejects.
        private const double MaxMarginMm = 500;
        private const double MaxGapMm = 100;
        private const double MaxBorderWidthMm = 10;
        private const double MaxBorderOffsetMm = 100;
        private const double MinFontPt = 1;
        private const double MaxFontPt = 4096;
        private const double MinLineSpacingPercent = 1;
        private const double MaxLineSpacingPercent = 1000;
        private const double MaxParagraphSpacePt = 1000;
        private const double MaxCellSizeMm = 1000;
        private const int MaxSplitParts = 100;

        // args[0] is the command. Reads "--flag value" and "--flag=value"; a word that is the value of
        // another option is never taken as an option name.
        private static IEnumerable<string> GetOpts(string[] args, string flag)
        {
            bool[] isValue = ValuePositions(args, 0);
            string inlinePrefix = flag + "=";
            for (int i = 1; i < args.Length; i++)
            {
                if (isValue[i] || args[i] == null) continue;
                if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < args.Length) yield return args[i + 1];
                    i++;
                }
                else if (args[i].StartsWith(inlinePrefix, StringComparison.OrdinalIgnoreCase) && ValueOptions.Contains(flag))
                {
                    yield return args[i].Substring(inlinePrefix.Length);
                }
            }
        }

        private static string GetOpt(string[] args, string flag)
        {
            return GetOpts(args, flag).FirstOrDefault();
        }

        // Parse index selector list: "*", "2", "0,3", "1-4"
        private static bool TryParseIndexList(string spec, int count, out List<int> result, out string err, out bool outOfRange)
        {
            result = new List<int>();
            err = null;
            outOfRange = false;
            if (string.IsNullOrWhiteSpace(spec) || spec.Trim() == "*")
            {
                result.AddRange(Enumerable.Range(0, count));
                return true;
            }
            foreach (string part in spec.Split(','))
            {
                string p = part.Trim();
                var m = Regex.Match(p, @"^(\d+)(?:-(\d+))?$");
                if (!m.Success)
                {
                    err = "Invalid index selector syntax: " + spec;
                    return false;
                }
                int a, b = 0;
                if (!int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out a)
                    || (m.Groups[2].Success && !int.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out b)))
                {
                    err = "Index is too large: " + p;
                    return false;
                }
                if (!m.Groups[2].Success) b = a;
                if (a > b || b >= count)
                {
                    outOfRange = true;
                    err = string.Format(CultureInfo.InvariantCulture, "Index '{0}' is out of range (0..{1}).", p, Math.Max(0, count - 1));
                    return false;
                }
                for (int i = a; i <= b; i++) if (!result.Contains(i)) result.Add(i);
            }
            return true;
        }

        // Parse comma-separated millimeter list: "25,60,25,60". Empty or 0 uses default size.
        private static bool TryParseMmList(string spec, int count, out List<double> result, out string err)
        {
            result = new List<double>();
            err = null;
            string[] parts = (spec ?? "").Split(',');
            if (parts.Length != count)
            {
                err = string.Format(CultureInfo.InvariantCulture, "Expected {0} value(s), but got {1}.", count, parts.Length);
                return false;
            }
            foreach (string part in parts)
            {
                double v = 0;
                if (part.Trim().Length > 0 && !double.TryParse(part.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                {
                    err = "Not a valid number: " + part;
                    return false;
                }
                if (!double.IsFinite(v) || v < 0 || v > MaxCellSizeMm)
                {
                    err = string.Format(CultureInfo.InvariantCulture, "Each value must be a number from 0 to {0} mm: {1}", MaxCellSizeMm, part);
                    return false;
                }
                result.Add(v);
            }
            return true;
        }

        private static string EscapeCliJson(string s) => HwpJsonEscape.Escape(s);

        // An option that is given must be a whole number; it no longer falls back to the default (CLI-3).
        private static int ParseIntOpt(string[] args, string flag, int defVal)
        {
            string s = GetOpt(args, flag);
            if (s == null) return defVal;
            int v;
            if (!int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v))
                throw new CliException(CliErrorCodes.InvalidOption, flag + " must be a whole number: '" + s + "'.");
            return v;
        }

        // A given number option must be a finite number from min to max (CLI-1). Absent: defVal.
        private static double ParseDoubleOpt(string[] args, string flag, double defVal, double min, double max)
        {
            string s = GetOpt(args, flag);
            if (s == null) return defVal;
            double v;
            if (!double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v) || !double.IsFinite(v) || v < min || v > max)
                throw new CliException(CliErrorCodes.InvalidOption, string.Format(CultureInfo.InvariantCulture,
                    "{0} must be a number from {1} to {2}: '{3}'.", flag, min, max, s));
            return v;
        }

        // args[0] is the command. The value of an option (--text "--force") never counts as a flag.
        private static bool HasFlag(string[] args, string flag)
        {
            bool[] isValue = ValuePositions(args, 0);
            for (int i = 1; i < args.Length; i++)
                if (!isValue[i] && args[i] != null && args[i].Equals(flag, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static List<string[]> ParseCliTableRows(string spec)
        {
            var list = new List<string[]>();
            if (string.IsNullOrEmpty(spec)) return list;
            string norm = spec.Replace("\\r\\n", "\n").Replace("\\n", "\n").Replace("\r\n", "\n");
            foreach (string raw in norm.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (string.IsNullOrEmpty(line)) continue;
                if (line.StartsWith("|")) line = line.Substring(1);
                if (line.EndsWith("|")) line = line.Substring(0, line.Length - 1);
                string[] cells = line.Split('|').Select(c => c.Trim()).ToArray();
                if (cells.Length > 0 && cells.All(c => Regex.IsMatch(c, @"^:?-{2,}:?$"))) continue;
                list.Add(cells);
            }
            return list;
        }
    }
}
