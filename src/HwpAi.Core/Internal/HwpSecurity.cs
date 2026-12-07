using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace HwpAiAssistant
{
    /// <summary>
    /// Shared security limits and safe XML, archive, stream, and text-decoding helpers for HwpAi.Core.
    /// </summary>
    internal static class HwpSecurity
    {
        static HwpSecurity()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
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
            foreach (string seg in trimmed.Split('/'))
            {
                if (seg.Length == 0 || seg == "." || seg == "..") return false;
            }
            return true;
        }

        public static bool TryParseSectionEntryIndex(string normName, out int sectionIndex)
        {
            sectionIndex = -1;
            if (string.IsNullOrEmpty(normName)) return false;
            const string prefix = "Contents/section";
            const string suffix = ".xml";
            if (!normName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                !normName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return false;
            int numLen = normName.Length - prefix.Length - suffix.Length;
            if (numLen <= 0) return false;
            string digits = normName.Substring(prefix.Length, numLen);
            return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out sectionIndex);
        }

        public static bool IsCoreHwpxEntry(string normName)
        {
            if (string.IsNullOrEmpty(normName)) return false;
            if (normName.Equals("Contents/header.xml", StringComparison.OrdinalIgnoreCase) ||
                normName.Equals("Contents/content.hpf", StringComparison.OrdinalIgnoreCase))
                return true;
            int unused;
            return TryParseSectionEntryIndex(normName, out unused);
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
                    int start = GetMatchingBomLength(bytes, enc);
                    return enc.GetString(bytes, start, bytes.Length - start);
                }

                // Check UTF-32 BOMs before UTF-16 because UTF-32LE begins with FF FE.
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

                return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
            }
            catch (DecoderFallbackException ex)
            {
                throw new InvalidDataException("File contains invalid byte sequences for its text encoding.", ex);
            }
        }

        private static int GetMatchingBomLength(byte[] bytes, Encoding enc)
        {
            if (enc is UTF8Encoding && bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                return 3;
            if (enc is UTF32Encoding)
            {
                bool be = enc.CodePage == 12001;
                if (!be && bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
                    return 4;
                if (be && bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF)
                    return 4;
            }
            else if (enc is UnicodeEncoding)
            {
                bool be = enc.CodePage == 1201;
                if (!be && bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                    return 2;
                if (be && bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                    return 2;
            }
            return 0;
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
}
