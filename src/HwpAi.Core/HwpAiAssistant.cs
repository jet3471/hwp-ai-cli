using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

[assembly: AssemblyTitle("hwp-ai Core")]
[assembly: AssemblyVersion("0.4.0.0")]
[assembly: AssemblyFileVersion("0.4.0.0")]

namespace HwpAiAssistant
{
    /// <summary>
    /// Shared security limits and safe XML/archive/stream helpers for HwpAi.Core.
    /// </summary>
    internal static class HwpSecurity
    {
        static HwpSecurity()
        {
            try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { }
        }

        public const int MaxArchiveEntries = 10_000;
        public const long MaxXmlBytes = 64L * 1024L * 1024L;
        public const long MaxBinaryEntryBytes = 128L * 1024L * 1024L;
        public const long MaxTotalDocumentBytes = 256L * 1024L * 1024L;
        public const long MaxImageFileBytes = 64L * 1024L * 1024L;
        public const int MaxNestingDepth = 64;
        public const int MaxXmlDepth = 512;
        public const int MaxTableRows = 20_000;
        public const int MaxTableCols = 500;
        public const int MaxTableCells = 50_000;
        public const int MaxPages = 10_000;
        public const int MaxImageDimension = 16_384;
        public const long MaxImagePixels = 100_000_000L;
        public static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

        public static XmlReaderSettings CreateSafeXmlReaderSettings()
        {
            return new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 64_000_000,
                MaxCharactersFromEntities = 1024
            };
        }

        public static XDocument ParseXml(string xml, LoadOptions options = LoadOptions.None)
        {
            if (xml == null) throw new ArgumentNullException(nameof(xml));
            if (xml.Length > 64_000_000)
                throw new InvalidDataException("XML document exceeds maximum character limit.");
            using (var sr = new StringReader(xml))
            using (var xr = XmlReader.Create(sr, CreateSafeXmlReaderSettings()))
            {
                return XDocument.Load(xr, options);
            }
        }

        public static XDocument LoadXml(byte[] bytes, LoadOptions options = LoadOptions.None)
        {
            if (bytes == null) throw new ArgumentNullException(nameof(bytes));
            if (bytes.Length > MaxXmlBytes)
                throw new InvalidDataException("XML entry exceeds maximum size limit (64MB).");
            using (var ms = new MemoryStream(bytes, false))
            using (var xr = XmlReader.Create(ms, CreateSafeXmlReaderSettings()))
            {
                return XDocument.Load(xr, options);
            }
        }

        public static bool IsSafeZipEntryPath(string fullName, out string normName)
        {
            normName = "";
            if (string.IsNullOrEmpty(fullName)) return false;
            if (fullName.IndexOf('\0') >= 0 || fullName.IndexOf(':') >= 0) return false;
            if (fullName[0] == '/' || fullName[0] == '\\') return false;
            normName = fullName.Replace('\\', '/');
            if (Path.IsPathRooted(normName) || Path.IsPathRooted(fullName)) return false;
            string trimmed = normName.EndsWith("/") ? normName.Substring(0, normName.Length - 1) : normName;
            if (trimmed.Length == 0) return false;
            string[] parts = trimmed.Split('/');
            foreach (string seg in parts)
            {
                if (seg.Length == 0 || seg == "." || seg == "..") return false;
            }
            return true;
        }

        public static bool IsCoreHwpxEntry(string normName)
        {
            if (string.IsNullOrEmpty(normName)) return false;
            if (normName.Equals("Contents/header.xml", StringComparison.OrdinalIgnoreCase) ||
                normName.Equals("Contents/content.hpf", StringComparison.OrdinalIgnoreCase))
                return true;
            return Regex.IsMatch(normName, @"^Contents/section\d+\.xml$", RegexOptions.IgnoreCase, RegexTimeout);
        }

        public static byte[] ReadStreamWithLimit(Stream input, long maxBytes)
        {
            using (var ms = new MemoryStream())
            {
                byte[] buf = new byte[16384];
                long total = 0;
                int read;
                while ((read = input.Read(buf, 0, buf.Length)) > 0)
                {
                    total += read;
                    if (total > maxBytes)
                        throw new InvalidDataException("Document stream exceeds maximum allowed size.");
                    ms.Write(buf, 0, read);
                }
                return ms.ToArray();
            }
        }

        public static byte[] ReadStreamWithLimit(Stream input, long maxEntryBytes, ref long remainingTotalBytes)
        {
            using (var ms = new MemoryStream())
            {
                byte[] buf = new byte[16384];
                long entryTotal = 0;
                int read;
                while ((read = input.Read(buf, 0, buf.Length)) > 0)
                {
                    entryTotal += read;
                    remainingTotalBytes -= read;
                    if (entryTotal > maxEntryBytes || remainingTotalBytes < 0)
                        throw new InvalidDataException("Document uncompressed size exceeds maximum allowed limit.");
                    ms.Write(buf, 0, read);
                }
                return ms.ToArray();
            }
        }

        public static byte[] ReadArchiveEntryWithLimit(ZipArchiveEntry entry, long maxEntryBytes, ref long remainingTotalBytes)
        {
            if (entry.Length > maxEntryBytes)
                throw new InvalidDataException("Archive entry exceeds maximum allowed size.");
            using (var es = entry.Open())
            {
                return ReadStreamWithLimit(es, maxEntryBytes, ref remainingTotalBytes);
            }
        }

        public static byte[] ReadFileBytesWithLimit(string path, long maxBytes)
        {
            var fi = new FileInfo(path);
            if (fi.Exists && fi.Length > maxBytes)
                throw new InvalidDataException("File exceeds maximum allowed size.");
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                return ReadStreamWithLimit(fs, maxBytes);
            }
        }

        public static string ReadFileTextWithLimit(string path, long maxBytes, bool inspectXmlDeclaration = true, string explicitEncoding = null)
        {
            byte[] bytes = ReadFileBytesWithLimit(path, maxBytes);
            return DecodeTextBytes(bytes, inspectXmlDeclaration, explicitEncoding);
        }

        internal static Encoding ResolveEncodingStrict(string encodingName)
        {
            if (string.IsNullOrWhiteSpace(encodingName))
                throw new InvalidDataException("Text encoding name is empty.");
            string norm = encodingName.Trim().ToLowerInvariant();
            if (norm == "utf-8" || norm == "utf8")
                return new UTF8Encoding(false, throwOnInvalidBytes: true);
            if (norm == "utf-16" || norm == "utf-16le" || norm == "utf16" || norm == "ucs-2")
                return new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
            if (norm == "utf-16be")
                return new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true);
            if (norm == "utf-32" || norm == "utf-32le")
                return new UTF32Encoding(bigEndian: false, byteOrderMark: false, throwOnInvalidCharacters: true);
            if (norm == "utf-32be")
                return new UTF32Encoding(bigEndian: true, byteOrderMark: false, throwOnInvalidCharacters: true);
            try
            {
                if (norm == "cp949" || norm == "ms949" || norm == "windows-949" || norm == "x-windows-949" ||
                    norm == "uhc" || norm == "euc-kr" || norm == "euckr" ||
                    norm == "ks_c_5601-1987" || norm == "ksc5601" || norm == "ksc_5601" || norm == "korean")
                {
                    return Encoding.GetEncoding(949, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
                }
                return Encoding.GetEncoding(encodingName.Trim(), EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            }
            catch (Exception ex)
            {
                throw new InvalidDataException("Unsupported text encoding '" + encodingName + "': " + ex.Message, ex);
            }
        }

        internal static string DecodeTextBytes(byte[] bytes, bool inspectXmlDeclaration, string explicitEncoding = null)
        {
            if (bytes == null || bytes.Length == 0) return "";
            try
            {
                if (!string.IsNullOrEmpty(explicitEncoding))
                {
                    Encoding enc = ResolveEncodingStrict(explicitEncoding);
                    int start = 0;
                    if (enc is UTF8Encoding && bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                        start = 3;
                    else if (enc is UTF32Encoding)
                    {
                        bool be = enc.CodePage == 12001;
                        if (!be && bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
                            start = 4;
                        else if (be && bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF)
                            start = 4;
                    }
                    else if (enc is UnicodeEncoding)
                    {
                        bool be = enc.CodePage == 1201;
                        if (!be && bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                            start = 2;
                        else if (be && bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                            start = 2;
                    }
                    return enc.GetString(bytes, start, bytes.Length - start);
                }

                // 1. Byte Order Mark detection (check UTF-32 before UTF-16 because UTF-32LE starts with FF FE)
                if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                    return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes, 3, bytes.Length - 3);
                if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
                    return new UTF32Encoding(bigEndian: false, byteOrderMark: false, throwOnInvalidCharacters: true).GetString(bytes, 4, bytes.Length - 4);
                if (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF)
                    return new UTF32Encoding(bigEndian: true, byteOrderMark: false, throwOnInvalidCharacters: true).GetString(bytes, 4, bytes.Length - 4);
                if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                    return new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true).GetString(bytes, 2, bytes.Length - 2);
                if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                    return new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true).GetString(bytes, 2, bytes.Length - 2);

                // 2. XML declaration encoding="..." (e.g., EUC-KR / CP949 HML)
                if (inspectXmlDeclaration)
                {
                    int probeLen = Math.Min(bytes.Length, 512);
                    string head = Encoding.ASCII.GetString(bytes, 0, probeLen).TrimStart();
                    if (head.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase))
                    {
                        int declEnd = head.IndexOf("?>", StringComparison.Ordinal);
                        if (declEnd > 0)
                        {
                            string decl = head.Substring(0, declEnd);
                            var mEnc = Regex.Match(decl, @"\bencoding\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase, RegexTimeout);
                            if (mEnc.Success)
                            {
                                Encoding declaredEnc = ResolveEncodingStrict(mEnc.Groups[1].Value);
                                return declaredEnc.GetString(bytes);
                            }
                        }
                    }
                }

                // 3. Default to strict UTF-8 (fail on invalid byte sequences rather than silently corrupting characters)
                return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
            }
            catch (DecoderFallbackException ex)
            {
                throw new InvalidDataException("File contains invalid byte sequences for its text encoding.", ex);
            }
        }

        public static string StripInvalidXmlChars(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            StringBuilder sb = null;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                bool valid = (c >= 0x20 && c != 0xFFFE && c != 0xFFFF) || c == '\t' || c == '\n' || c == '\r';
                if (!valid)
                {
                    if (sb == null)
                    {
                        sb = new StringBuilder(s.Length);
                        sb.Append(s, 0, i);
                    }
                }
                else if (sb != null)
                {
                    sb.Append(c);
                }
            }
            return sb != null ? sb.ToString() : s;
        }

        public static void ValidateTableDimensions(int rows, int cols)
        {
            if (rows < 0 || cols < 0 || rows > MaxTableRows || cols > MaxTableCols || (long)rows * cols > MaxTableCells)
                throw new InvalidDataException("Table dimensions exceed maximum allowed limits.");
        }
    }
    public class HmlTableInfo
    {
        public int Index { get; set; }
        public List<string[]> Rows { get; set; }
        public string FirstNonEmptyCell { get; set; }
        public int EmptyCellCount { get; set; }
    }

    public static class HmlTableParser
    {
        public static List<HmlTableInfo> ParseTablesFromHml(string hml)
        {
            var tables = new List<HmlTableInfo>();
            if (string.IsNullOrEmpty(hml)) return tables;

            try
            {
                var doc = HwpSecurity.ParseXml(hml);
                if (doc.Root != null)
                {
                    int idx = 1;
                    CollectTopLevelTables(doc.Root, tables, ref idx);
                    return tables;
                }
            }
            catch (XmlException)
            {
                // Fallback to depth-balanced scan for non-document HML fragments
            }

            int fragIdx = 1;
            foreach (string tblBody in ExtractTopLevelTagBodies(hml, "TABLE"))
            {
                var tInfo = ParseTableFromBalancedMarkup(tblBody, fragIdx);
                if (tInfo != null && tInfo.Rows.Count > 0)
                {
                    tables.Add(tInfo);
                    fragIdx++;
                }
            }
            return tables;
        }

        private static void CollectTopLevelTables(XElement parent, List<HmlTableInfo> tables, ref int idx)
        {
            foreach (var child in parent.Elements())
            {
                if (child.Name.LocalName.Equals("TABLE", StringComparison.OrdinalIgnoreCase))
                {
                    var tInfo = ParseTableElement(child, idx);
                    if (tInfo != null && tInfo.Rows.Count > 0)
                    {
                        tables.Add(tInfo);
                        idx++;
                    }
                }
                else
                {
                    CollectTopLevelTables(child, tables, ref idx);
                }
            }
        }

        internal static HmlTableInfo ParseTableElement(XElement tblEl, int index)
        {
            if (tblEl == null) return null;
            var tInfo = new HmlTableInfo
            {
                Index = index,
                Rows = new List<string[]>(),
                FirstNonEmptyCell = null,
                EmptyCellCount = 0
            };
            int totalCells = 0;
            foreach (var rowEl in tblEl.Elements())
            {
                if (!rowEl.Name.LocalName.Equals("ROW", StringComparison.OrdinalIgnoreCase)) continue;
                if (tInfo.Rows.Count >= HwpSecurity.MaxTableRows)
                    throw new InvalidDataException("HML table row count exceeds maximum allowed limit.");
                var cells = new List<string>();
                foreach (var cellEl in rowEl.Elements())
                {
                    if (!cellEl.Name.LocalName.Equals("CELL", StringComparison.OrdinalIgnoreCase)) continue;
                    if (cells.Count >= HwpSecurity.MaxTableCols || totalCells >= HwpSecurity.MaxTableCells)
                        throw new InvalidDataException("HML table dimensions exceed maximum allowed limits.");
                    string cellText = ExtractPlainCharsFromHmlCellElement(cellEl).Replace("\r\n", " ").Replace("\n", " ").Trim();
                    if (string.IsNullOrEmpty(cellText))
                        tInfo.EmptyCellCount++;
                    else if (tInfo.FirstNonEmptyCell == null)
                        tInfo.FirstNonEmptyCell = cellText;
                    cells.Add(cellText);
                    totalCells++;
                }
                if (cells.Count > 0)
                    tInfo.Rows.Add(cells.ToArray());
            }
            return tInfo;
        }

        internal static string ExtractHmlCharText(XElement charEl)
        {
            if (charEl == null) return "";
            var sb = new StringBuilder();
            foreach (var node in charEl.Nodes())
            {
                if (node is XText xt)
                {
                    sb.Append(xt.Value);
                }
                else if (node is XElement xe)
                {
                    if (xe.Name.LocalName.Equals("LINEBREAK", StringComparison.OrdinalIgnoreCase))
                        sb.Append('\n');
                    else
                        sb.Append('\t');
                }
            }
            return sb.ToString();
        }

        private static string ExtractPlainCharsFromHmlCellElement(XElement cellEl)
        {
            var sb = new StringBuilder();
            var paraLists = cellEl.Elements().Where(e => e.Name.LocalName.Equals("PARALIST", StringComparison.OrdinalIgnoreCase)).ToList();
            IEnumerable<XElement> paragraphs = paraLists.Count > 0
                ? paraLists.SelectMany(pl => pl.Elements().Where(e => e.Name.LocalName.Equals("P", StringComparison.OrdinalIgnoreCase)))
                : cellEl.Elements().Where(e => e.Name.LocalName.Equals("P", StringComparison.OrdinalIgnoreCase));

            foreach (var pEl in paragraphs)
            {
                var lineSb = new StringBuilder();
                AppendDirectHmlParagraphChars(pEl, lineSb);
                if (lineSb.Length > 0)
                {
                    if (sb.Length > 0) sb.AppendLine();
                    sb.Append(lineSb.ToString());
                }
            }
            return sb.ToString().Trim();
        }

        private static void AppendDirectHmlParagraphChars(XElement container, StringBuilder sb)
        {
            foreach (var child in container.Elements())
            {
                string local = child.Name.LocalName;
                if (local.Equals("CHAR", StringComparison.OrdinalIgnoreCase))
                {
                    sb.Append(ExtractHmlCharText(child));
                }
                else if (local.Equals("TEXT", StringComparison.OrdinalIgnoreCase))
                {
                    AppendDirectHmlParagraphChars(child, sb);
                }
            }
        }

        private static HmlTableInfo ParseTableFromBalancedMarkup(string tblBody, int index)
        {
            var tInfo = new HmlTableInfo
            {
                Index = index,
                Rows = new List<string[]>(),
                FirstNonEmptyCell = null,
                EmptyCellCount = 0
            };
            int totalCells = 0;
            foreach (string rowBody in ExtractTopLevelTagBodies(tblBody, "ROW"))
            {
                if (tInfo.Rows.Count >= HwpSecurity.MaxTableRows)
                    throw new InvalidDataException("HML table row count exceeds maximum allowed limit.");
                var cells = new List<string>();
                foreach (string cellBody in ExtractTopLevelTagBodies(rowBody, "CELL"))
                {
                    if (cells.Count >= HwpSecurity.MaxTableCols || totalCells >= HwpSecurity.MaxTableCells)
                        throw new InvalidDataException("HML table dimensions exceed maximum allowed limits.");
                    string cleanCell = StripBalancedTags(cellBody, "TABLE");
                    string cellText = ExtractPlainCharsFromHmlFragment(cleanCell).Replace("\r\n", " ").Replace("\n", " ").Trim();
                    if (string.IsNullOrEmpty(cellText))
                        tInfo.EmptyCellCount++;
                    else if (tInfo.FirstNonEmptyCell == null)
                        tInfo.FirstNonEmptyCell = cellText;
                    cells.Add(cellText);
                    totalCells++;
                }
                if (cells.Count > 0)
                    tInfo.Rows.Add(cells.ToArray());
            }
            return tInfo;
        }

        private static List<string> ExtractTopLevelTagBodies(string xml, string tagName)
        {
            var results = new List<string>();
            if (string.IsNullOrEmpty(xml)) return results;
            int pos = 0;
            int len = xml.Length;
            int depth = 0;
            int bodyStart = -1;

            while (pos < len)
            {
                int lt = xml.IndexOf('<', pos);
                if (lt < 0) break;
                if (lt + 3 < len && xml[lt + 1] == '!' && xml[lt + 2] == '-' && xml[lt + 3] == '-')
                {
                    int endComment = xml.IndexOf("-->", lt + 4, StringComparison.Ordinal);
                    pos = endComment >= 0 ? endComment + 3 : len;
                    continue;
                }
                int gt = FindTagEnd(xml, lt + 1);
                if (gt < 0) break;

                bool isClose = lt + 1 < gt && xml[lt + 1] == '/';
                int nameStart = isClose ? lt + 2 : lt + 1;
                int nameEnd = nameStart;
                while (nameEnd < gt && !char.IsWhiteSpace(xml[nameEnd]) && xml[nameEnd] != '/' && xml[nameEnd] != '>')
                    nameEnd++;
                string name = xml.Substring(nameStart, nameEnd - nameStart);
                bool selfClosing = !isClose && gt > lt + 1 && xml[gt - 1] == '/';

                if (name.Equals(tagName, StringComparison.OrdinalIgnoreCase))
                {
                    if (!isClose && !selfClosing)
                    {
                        if (depth == 0) bodyStart = gt + 1;
                        depth++;
                        if (depth > HwpSecurity.MaxNestingDepth)
                            throw new InvalidDataException("HML tag nesting exceeds maximum allowed depth.");
                    }
                    else if (isClose && depth > 0)
                    {
                        depth--;
                        if (depth == 0 && bodyStart >= 0)
                        {
                            results.Add(xml.Substring(bodyStart, lt - bodyStart));
                            bodyStart = -1;
                        }
                    }
                }
                pos = gt + 1;
            }
            return results;
        }

        private static string StripBalancedTags(string xml, string tagName)
        {
            if (string.IsNullOrEmpty(xml)) return "";
            var sb = new StringBuilder(xml.Length);
            int pos = 0;
            int len = xml.Length;
            int depth = 0;
            int lastEmit = 0;

            while (pos < len)
            {
                int lt = xml.IndexOf('<', pos);
                if (lt < 0) break;
                if (lt + 3 < len && xml[lt + 1] == '!' && xml[lt + 2] == '-' && xml[lt + 3] == '-')
                {
                    int endComment = xml.IndexOf("-->", lt + 4, StringComparison.Ordinal);
                    pos = endComment >= 0 ? endComment + 3 : len;
                    continue;
                }
                int gt = FindTagEnd(xml, lt + 1);
                if (gt < 0) break;

                bool isClose = lt + 1 < gt && xml[lt + 1] == '/';
                int nameStart = isClose ? lt + 2 : lt + 1;
                int nameEnd = nameStart;
                while (nameEnd < gt && !char.IsWhiteSpace(xml[nameEnd]) && xml[nameEnd] != '/' && xml[nameEnd] != '>')
                    nameEnd++;
                string name = xml.Substring(nameStart, nameEnd - nameStart);
                bool selfClosing = !isClose && gt > lt + 1 && xml[gt - 1] == '/';

                if (name.Equals(tagName, StringComparison.OrdinalIgnoreCase))
                {
                    if (!isClose && !selfClosing)
                    {
                        if (depth == 0) sb.Append(xml, lastEmit, lt - lastEmit);
                        depth++;
                    }
                    else if (isClose && depth > 0)
                    {
                        depth--;
                        if (depth == 0) lastEmit = gt + 1;
                    }
                    else if (selfClosing && depth == 0)
                    {
                        sb.Append(xml, lastEmit, lt - lastEmit);
                        lastEmit = gt + 1;
                    }
                }
                pos = gt + 1;
            }
            if (depth == 0 && lastEmit < len)
                sb.Append(xml, lastEmit, len - lastEmit);
            return sb.ToString();
        }

        private static int FindTagEnd(string xml, int start)
        {
            char quote = '\0';
            for (int i = start; i < xml.Length; i++)
            {
                char c = xml[i];
                if (quote != '\0')
                {
                    if (c == quote) quote = '\0';
                }
                else
                {
                    if (c == '"' || c == '\'') quote = c;
                    else if (c == '>') return i;
                }
            }
            return -1;
        }

        private static string ExtractPlainCharsFromHmlFragment(string frag)
        {
            var sb = new StringBuilder();
            foreach (Match pm in Regex.Matches(frag, @"<P\b[^>]*>([\s\S]*?)</P>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout))
            {
                var lineSb = new StringBuilder();
                foreach (Match cm in Regex.Matches(pm.Groups[1].Value, @"<CHAR\b[^>]*>([\s\S]*?)</CHAR>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout))
                {
                    string seg = WebUtility.HtmlDecode(cm.Groups[1].Value);
                    seg = Regex.Replace(seg, @"<[^>]+>", "\t", RegexOptions.None, HwpSecurity.RegexTimeout);
                    lineSb.Append(seg);
                }
                if (lineSb.Length > 0)
                {
                    if (sb.Length > 0) sb.AppendLine();
                    sb.Append(lineSb.ToString());
                }
            }
            return sb.ToString().Trim();
        }
    }
}
