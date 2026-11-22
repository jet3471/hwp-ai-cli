using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace HwpAiAssistant.Layout
{
    /// <summary>
    /// Advance widths (per 1000 em units). Embedded FontMetrics.tsv contains SIL OFL fallback
    /// metrics only; installed system and office fonts are measured at runtime from local font files.
    /// </summary>
    internal sealed class FontMetric
    {
        public string Name;
        public int Hangul;
        public int Hanja;
        public Dictionary<int, int> Widths = new Dictionary<int, int>();
        public OpenTypeAdvanceMap OtfMap;

        public bool TryGetAdvanceMilli(int codePoint, int lang, out int milli)
        {
            if (OtfMap != null) return OtfMap.TryGetAdvanceMilli(codePoint, out milli);
            if (lang == 0 && codePoint >= 0xAC00 && codePoint <= 0xD7A3 && Hangul > 0) { milli = Hangul; return true; }
            if (lang == 2 && Hanja > 0) { milli = Hanja; return true; }
            return Widths.TryGetValue(codePoint, out milli);
        }
    }

    internal static class FontMetrics
    {
        private struct FontEntry
        {
            public string Path;
            public int FaceIndex;
            public bool IsRegular;
        }

        private const int MaxScannedFontFiles = 4000;
        private static Dictionary<string, FontMetric> _oflTable;
        private static Dictionary<string, FontEntry> _installedIndex;
        private static readonly Dictionary<string, FontMetric> RuntimeCache = new Dictionary<string, FontMetric>(StringComparer.OrdinalIgnoreCase);
        private static readonly object Gate = new object();

        private static readonly Dictionary<string, string> OflAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "나눔고딕", "NanumGothic" },
            { "나눔명조", "NanumMyeongjo" },
        };

        // Family aliases resolved only against font files installed on the user's machine.
        private static readonly Dictionary<string, string> InstalledFamilyAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "한양신명조", "HY신명조" },
            { "한양중고딕", "HY중고딕" },
            { "한양견고딕", "HY견고딕" },
            { "한양견명조", "HY견명조" },
        };

        private const string SerifDefault = "Noto Serif KR";
        private const string SansDefault = "Noto Sans KR";

        private static Dictionary<string, FontMetric> OflTable
        {
            get
            {
                if (_oflTable != null) return _oflTable;
                lock (Gate)
                {
                    if (_oflTable == null) _oflTable = LoadOflTable();
                }
                return _oflTable;
            }
        }

        private static bool IsBundledOnly()
        {
            return string.Equals(Environment.GetEnvironmentVariable("HWPAI_RENDER_FONTS"), "bundled", StringComparison.OrdinalIgnoreCase);
        }

        private static Dictionary<string, FontMetric> LoadOflTable()
        {
            var t = new Dictionary<string, FontMetric>(StringComparer.OrdinalIgnoreCase);
            var asm = typeof(FontMetrics).GetTypeInfo().Assembly;
            string resName = null;
            foreach (var n in asm.GetManifestResourceNames())
            {
                if (n.EndsWith("FontMetrics.tsv", StringComparison.OrdinalIgnoreCase)) { resName = n; break; }
            }
            if (resName == null) return t;
            using (var s = asm.GetManifestResourceStream(resName))
            using (var r = new StreamReader(s))
            {
                string line;
                while ((line = r.ReadLine()) != null)
                {
                    if (line.Length == 0 || line[0] == '#') continue;
                    var cols = line.Split('\t');
                    if (cols.Length < 4) continue;
                    var m = new FontMetric { Name = cols[0] };
                    int.TryParse(cols[1], out m.Hangul);
                    int.TryParse(cols[2], out m.Hanja);
                    foreach (var pair in cols[3].Split(' '))
                    {
                        int c = pair.IndexOf(':');
                        if (c <= 0) continue;
                        int cp, w;
                        if (int.TryParse(pair.Substring(0, c), System.Globalization.NumberStyles.HexNumber, null, out cp) &&
                            int.TryParse(pair.Substring(c + 1), out w))
                            m.Widths[cp] = w;
                    }
                    t[m.Name] = m;
                }
            }
            return t;
        }

        private static List<string> GetFontDirectories()
        {
            var dirs = new List<string>();
            string envDirs = Environment.GetEnvironmentVariable("HWPAI_FONTS_DIR");
            if (!string.IsNullOrEmpty(envDirs))
            {
                foreach (var d in envDirs.Split(Path.PathSeparator))
                {
                    if (!string.IsNullOrWhiteSpace(d)) dirs.Add(d.Trim());
                }
            }

            if (OperatingSystem.IsWindows())
            {
                string winFonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
                if (!string.IsNullOrEmpty(winFonts)) dirs.Add(winFonts);

                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrEmpty(localAppData))
                    dirs.Add(Path.Combine(localAppData, "Microsoft", "Windows", "Fonts"));

                foreach (var pf in new[]
                {
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
                })
                {
                    if (string.IsNullOrEmpty(pf)) continue;
                    string hncDir = Path.Combine(pf, "Hnc");
                    if (!Directory.Exists(hncDir)) continue;
                    try
                    {
                        foreach (var officeDir in Directory.EnumerateDirectories(hncDir, "Office*"))
                        {
                            foreach (var hoDir in Directory.EnumerateDirectories(officeDir, "HOffice*"))
                            {
                                string sharedTtf = Path.Combine(hoDir, "Shared", "TTF");
                                if (Directory.Exists(sharedTtf)) dirs.Add(sharedTtf);
                            }
                        }
                    }
                    catch { }
                }
            }
            else if (OperatingSystem.IsMacOS())
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                dirs.Add("/System/Library/Fonts");
                dirs.Add("/Library/Fonts");
                if (!string.IsNullOrEmpty(home))
                    dirs.Add(Path.Combine(home, "Library", "Fonts"));
            }
            else if (OperatingSystem.IsLinux())
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                dirs.Add("/usr/share/fonts");
                dirs.Add("/usr/local/share/fonts");
                if (!string.IsNullOrEmpty(home))
                {
                    dirs.Add(Path.Combine(home, ".fonts"));
                    dirs.Add(Path.Combine(home, ".local", "share", "fonts"));
                }
            }

            return dirs;
        }

        private static Dictionary<string, FontEntry> IndexInstalledFonts()
        {
            var map = new Dictionary<string, FontEntry>(StringComparer.OrdinalIgnoreCase);
            int seen = 0;

            foreach (var dir in GetFontDirectories())
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories); }
                catch { continue; }

                foreach (var f in files)
                {
                    string ext = Path.GetExtension(f).ToLowerInvariant();
                    if (ext != ".ttf" && ext != ".otf" && ext != ".ttc") continue;
                    if (++seen > MaxScannedFontFiles) return map;

                    foreach (var face in OpenTypeMetrics.ReadFontNames(f))
                    {
                        var candidate = new FontEntry
                        {
                            Path = face.Path,
                            FaceIndex = face.FaceIndex,
                            IsRegular = face.IsRegular
                        };
                        foreach (var name in face.Names)
                        {
                            FontEntry existing;
                            if (!map.TryGetValue(name, out existing) || (!existing.IsRegular && candidate.IsRegular))
                                map[name] = candidate;
                        }
                    }
                }
            }

            return map;
        }

        private static bool TryGetInstalledEntry(string face, out FontEntry entry)
        {
            entry = default(FontEntry);
            Dictionary<string, FontEntry> idx;
            lock (Gate)
            {
                if (_installedIndex == null) _installedIndex = IndexInstalledFonts();
                idx = _installedIndex;
            }
            if (idx.TryGetValue(face, out entry)) return true;
            string alias;
            if (InstalledFamilyAliases.TryGetValue(face, out alias) && idx.TryGetValue(alias, out entry)) return true;
            return false;
        }

        private static FontMetric FindInstalledMetric(string face)
        {
            lock (Gate)
            {
                FontMetric cached;
                if (RuntimeCache.TryGetValue(face, out cached)) return cached;
            }

            FontMetric loaded = null;
            FontEntry entry;
            if (TryGetInstalledEntry(face, out entry))
            {
                var otfMap = OpenTypeMetrics.LoadAdvanceMap(entry.Path, entry.FaceIndex);
                if (otfMap != null)
                    loaded = new FontMetric { Name = face, OtfMap = otfMap };
            }

            lock (Gate)
            {
                FontMetric existing;
                if (RuntimeCache.TryGetValue(face, out existing)) return existing;
                RuntimeCache[face] = loaded;
            }
            return loaded;
        }

        public static bool TryGetInstalledFontFile(string face, out string path, out int faceIndex)
        {
            path = null;
            faceIndex = 0;
            if (string.IsNullOrEmpty(face) || IsBundledOnly()) return false;
            FontEntry entry;
            if (!TryGetInstalledEntry(face, out entry)) return false;
            path = entry.Path;
            faceIndex = entry.FaceIndex;
            return !string.IsNullOrEmpty(path);
        }

        /// <summary>Find metrics for a face name; unknown faces fall back to OFL serif/sans defaults.</summary>
        public static FontMetric Find(string face, out bool exact)
        {
            exact = false;
            var t = OflTable;
            if (string.IsNullOrEmpty(face)) return t.TryGetValue(SerifDefault, out var d0) ? d0 : null;

            FontMetric m;
            if (t.TryGetValue(face, out m)) { exact = true; return m; }
            string oflAlias;
            if (OflAliases.TryGetValue(face, out oflAlias) && t.TryGetValue(oflAlias, out m)) { exact = true; return m; }

            if (!IsBundledOnly())
            {
                m = FindInstalledMetric(face);
                if (m != null) { exact = true; return m; }
            }

            bool sans = face.IndexOf("고딕", StringComparison.Ordinal) >= 0 ||
                        face.IndexOf("돋움", StringComparison.Ordinal) >= 0 ||
                        face.IndexOf("굴림", StringComparison.Ordinal) >= 0 ||
                        face.IndexOf("헤드라인", StringComparison.Ordinal) >= 0 ||
                        face.IndexOf("그래픽", StringComparison.Ordinal) >= 0 ||
                        face.IndexOf("Gothic", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        face.IndexOf("Dotum", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        face.IndexOf("Gulim", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        face.IndexOf("Sans", StringComparison.OrdinalIgnoreCase) >= 0;
            return t.TryGetValue(sans ? SansDefault : SerifDefault, out m) ? m : null;
        }

        public static int Count { get { return OflTable.Count; } }
    }
}
