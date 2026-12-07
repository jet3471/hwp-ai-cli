using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using HwpAiAssistant.Layout;
using SkiaSharp;

namespace HwpAiAssistant.Render
{
    public static partial class HwpxRenderer
    {
        internal sealed class FontSet
        {
            private readonly Dictionary<string, SKTypeface> _byKey = new Dictionary<string, SKTypeface>(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, SKTypeface> _bundled = new Dictionary<string, SKTypeface>();
            private readonly Dictionary<string, SKFont> _fonts = new Dictionary<string, SKFont>();
            private readonly HashSet<string> _substituted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            private Dictionary<string, string> _linuxIndex;
            private readonly Dictionary<SKTypeface, HashSet<int>> _usage = new Dictionary<SKTypeface, HashSet<int>>();
            private Dictionary<SKTypeface, SKTypeface> _subsets;

            /// <summary>Replace every used typeface by a copy that holds only the drawn glyphs (PDF size).</summary>
            public void BuildSubsets()
            {
                _subsets = new Dictionary<SKTypeface, SKTypeface>();
                foreach (var kv in _usage)
                {
                    try
                    {
                        int index;
                        byte[] data;
                        using (var st = kv.Key.OpenStream(out index))
                        {
                            if (st == null || st.Length <= 0 || st.Length > HwpSecurity.MaxBinaryEntryBytes) continue;
                            data = new byte[st.Length];
                            int read = st.Read(data, data.Length);
                            if (read != data.Length) continue;
                        }
                        string text = string.Concat(kv.Value.Where(cp => Rune.IsValid(cp)).Select(char.ConvertFromUtf32));
                        ushort[] glyphs;
                        using (var f = new SKFont(kv.Key)) glyphs = f.GetGlyphs(text);
                        var sub = TrueTypeSubset.Subset(data, index, new HashSet<ushort>(glyphs));
                        if (sub == null) continue;
                        var tf = SKTypeface.FromData(SKData.CreateCopy(sub));
                        if (tf != null) _subsets[kv.Key] = tf;
                    }
                    catch (Exception) { }
                }
            }

            private static readonly string[] SerifHints = { "바탕", "명조", "궁서", "batang", "myeongjo", "gungsuh", "serif", "times", "신명", "hymjre", "hcr batang" };

            public static bool IsSerif(string face)
            {
                if (string.IsNullOrEmpty(face)) return true;
                string f = face.ToLowerInvariant();
                if (f.Contains("sans")) return false;
                return SerifHints.Any(h => f.Contains(h));
            }

            private SKTypeface Bundled(string file)
            {
                SKTypeface tf;
                if (_bundled.TryGetValue(file, out tf)) return tf;
                using (var s = typeof(HwpxRenderer).Assembly.GetManifestResourceStream("HwpAi.Core.Render.Fonts." + file))
                {
                    if (s == null) throw new InvalidOperationException("Bundled font missing: " + file);
                    using (var ms = new MemoryStream())
                    {
                        s.CopyTo(ms);
                        tf = SKTypeface.FromData(SKData.CreateCopy(ms.ToArray()));
                    }
                }
                _bundled[file] = tf;
                return tf;
            }

            private SKTypeface BundledFor(string face, bool bold)
            {
                return IsSerif(face)
                    ? Bundled(bold ? "NanumMyeongjo-Bold.ttf" : "NanumMyeongjo-Regular.ttf")
                    : Bundled(bold ? "NanumGothic-Bold.ttf" : "NanumGothic-Regular.ttf");
            }

            /// <summary>HWPAI_RENDER_FONTS=bundled draws every face with the bundled fonts, so output is the same on
            /// every machine (tests compare against stored pictures).</summary>
            private static readonly bool BundledOnly =
                string.Equals(Environment.GetEnvironmentVariable("HWPAI_RENDER_FONTS"), "bundled", StringComparison.OrdinalIgnoreCase);

            private SKTypeface Installed(string face, bool bold)
            {
                if (string.IsNullOrEmpty(face) || BundledOnly) return null;
                var style = bold ? SKFontStyle.Bold : SKFontStyle.Normal;
                var tf = SKFontManager.Default.MatchFamily(face, style);
                if (tf != null && string.Equals(tf.FamilyName, face, StringComparison.OrdinalIgnoreCase)) return tf;
                if (tf != null && !OperatingSystem.IsLinux()) return tf;   // localized family names (Windows, macOS) match by alias
                if (OperatingSystem.IsLinux())
                {
                    if (_linuxIndex == null) _linuxIndex = IndexLinuxFonts();
                    string file;
                    if (_linuxIndex.TryGetValue(face, out file)) return SKTypeface.FromFile(file);
                }
                string path;
                int faceIndex;
                if (FontMetrics.TryGetInstalledFontFile(face, out path, out faceIndex))
                {
                    try { var direct = SKTypeface.FromFile(path, faceIndex); if (direct != null) return direct; }
                    catch { }
                }
                return null;
            }

            private static Dictionary<string, string> IndexLinuxFonts()
            {
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                var dirs = new[] { "/usr/share/fonts", "/usr/local/share/fonts", Path.Combine(home, ".fonts"), Path.Combine(home, ".local/share/fonts") };
                int seen = 0;
                foreach (var d in dirs.Where(Directory.Exists))
                {
                    IEnumerable<string> files;
                    try { files = Directory.EnumerateFiles(d, "*.*", SearchOption.AllDirectories); }
                    catch (Exception) { continue; }
                    foreach (var f in files)
                    {
                        string e = Path.GetExtension(f).ToLowerInvariant();
                        if (e != ".ttf" && e != ".otf" && e != ".ttc") continue;
                        if (++seen > 3000) return map;
                        try
                        {
                            using (var tf = SKTypeface.FromFile(f))
                                if (tf != null && !map.ContainsKey(tf.FamilyName)) map[tf.FamilyName] = f;
                        }
                        catch (Exception) { }
                    }
                }
                return map;
            }

            private SKTypeface Typeface(string face, bool bold)
            {
                string key = (face ?? "") + "|" + (bold ? "b" : "r");
                SKTypeface tf;
                if (_byKey.TryGetValue(key, out tf)) return tf;
                tf = Installed(face, bold);
                if (tf == null)
                {
                    tf = BundledFor(face, bold);
                    if (!string.IsNullOrEmpty(face)) _substituted.Add(face);
                }
                _byKey[key] = tf;
                return tf;
            }

            public SKFont Get(string face, bool bold, string text)
            {
                var tf = Typeface(face, bold);
                int cp = DecodeFirstScalar(text);
                if (!tf.ContainsGlyph(cp))
                {
                    var b = BundledFor(face, bold);
                    if (b.ContainsGlyph(cp)) tf = b;
                    else
                    {
                        var other = IsSerif(face) ? Bundled(bold ? "NanumGothic-Bold.ttf" : "NanumGothic-Regular.ttf") : Bundled(bold ? "NanumMyeongjo-Bold.ttf" : "NanumMyeongjo-Regular.ttf");
                        if (other.ContainsGlyph(cp)) tf = other;
                        else
                        {
                            var m = SKFontManager.Default.MatchCharacter(cp);
                            if (m != null) tf = m;
                        }
                    }
                }
                HashSet<int> set;
                if (!_usage.TryGetValue(tf, out set)) _usage[tf] = set = new HashSet<int>();
                set.Add(cp);
                bool fakeBold = bold && tf.FontStyle.Weight < 600;
                SKTypeface small;
                if (_subsets != null && _subsets.TryGetValue(tf, out small)) tf = small;
                string key = tf.FamilyName + "|" + tf.FontStyle.Weight.ToString(CultureInfo.InvariantCulture) + "|" + tf.GetHashCode().ToString(CultureInfo.InvariantCulture) + (fakeBold ? "|fb" : "");
                SKFont font;
                if (!_fonts.TryGetValue(key, out font))
                {
                    font = new SKFont(tf) { Embolden = fakeBold, Subpixel = true, Edging = SKFontEdging.Antialias, LinearMetrics = true };
                    _fonts[key] = font;
                }
                return font;
            }

            public IEnumerable<string> Warnings()
            {
                if (_substituted.Count > 0)
                    yield return "W_FONT_SUBSTITUTED: not installed, drawn with bundled Nanum fonts at the original character positions: " + string.Join(", ", _substituted.OrderBy(x => x, StringComparer.Ordinal)) + ".";
            }
        }
    }
}
