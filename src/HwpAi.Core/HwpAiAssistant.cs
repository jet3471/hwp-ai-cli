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

        public static string ReadFileTextWithLimit(string path, long maxBytes)
        {
            byte[] bytes = ReadFileBytesWithLimit(path, maxBytes);
            using (var ms = new MemoryStream(bytes, false))
            using (var sr = new StreamReader(ms, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            {
                return sr.ReadToEnd();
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

            int idx = 1;
            foreach (Match tm in Regex.Matches(hml, @"<TABLE\b[^>]*>([\s\S]*?)</TABLE>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout))
            {
                var tInfo = new HmlTableInfo
                {
                    Index = idx++,
                    Rows = new List<string[]>(),
                    FirstNonEmptyCell = null,
                    EmptyCellCount = 0
                };
                int totalCells = 0;
                foreach (Match rm in Regex.Matches(tm.Groups[1].Value, @"<ROW\b[^>]*>([\s\S]*?)</ROW>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout))
                {
                    if (tInfo.Rows.Count >= HwpSecurity.MaxTableRows)
                        throw new InvalidDataException("HML table row count exceeds maximum allowed limit.");
                    var cells = new List<string>();
                    foreach (Match cellMatch in Regex.Matches(rm.Groups[1].Value, @"<CELL\b[^>]*>([\s\S]*?)</CELL>", RegexOptions.IgnoreCase, HwpSecurity.RegexTimeout))
                    {
                        if (cells.Count >= HwpSecurity.MaxTableCols || totalCells >= HwpSecurity.MaxTableCells)
                            throw new InvalidDataException("HML table dimensions exceed maximum allowed limits.");
                        string cellText = ExtractPlainCharsFromHmlFragment(cellMatch.Groups[1].Value).Replace("\r\n", " ").Replace("\n", " ").Trim();
                        if (string.IsNullOrEmpty(cellText))
                        {
                            tInfo.EmptyCellCount++;
                        }
                        else if (tInfo.FirstNonEmptyCell == null)
                        {
                            tInfo.FirstNonEmptyCell = cellText;
                        }
                        cells.Add(cellText);
                        totalCells++;
                    }
                    if (cells.Count > 0)
                        tInfo.Rows.Add(cells.ToArray());
                }
                if (tInfo.Rows.Count > 0)
                    tables.Add(tInfo);
            }
            return tables;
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
