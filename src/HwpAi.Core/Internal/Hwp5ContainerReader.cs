using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using OpenMcdf;

namespace HwpAiAssistant
{
    internal sealed class Hwp5FileHeaderInfo
    {
        public bool Compressed = true;
        public bool Encrypted;
    }

    internal static class Hwp5ContainerReader
    {
        public static bool IsOleCompoundFile(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Length < 8) return false;
                    byte[] sig = new byte[8];
                    int n = fs.Read(sig, 0, 8);
                    if (n < 8) return false;
                    return sig[0] == 0xD0 && sig[1] == 0xCF && sig[2] == 0x11 && sig[3] == 0xE0 &&
                           sig[4] == 0xA1 && sig[5] == 0xB1 && sig[6] == 0x1A && sig[7] == 0xE1;
                }
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        public static byte[] ReadStreamBounded(CfbStream stream, long maxEntryBytes, ref long remainingTotalBytes)
        {
            if (stream == null) return new byte[0];
            if (stream.Length < 0 || stream.Length > maxEntryBytes)
                throw new InvalidDataException("OLE stream size exceeds maximum allowed limit.");
            return HwpSecurity.ReadStreamWithLimit(stream, maxEntryBytes, ref remainingTotalBytes);
        }

        public static Hwp5FileHeaderInfo ReadFileHeader(RootStorage root, ref long remainingTotalBytes, bool requireHeader)
        {
            var info = new Hwp5FileHeaderInfo();
            try
            {
                CfbStream fhStream;
                if (!root.TryOpenStream("FileHeader", out fhStream) || fhStream == null)
                {
                    if (requireHeader)
                        throw new InvalidDataException("Not a valid HWP 5.0 document: missing FileHeader stream.");
                    return info;
                }
                using (fhStream)
                {
                    byte[] fh = ReadStreamBounded(fhStream, HwpSecurity.MaxXmlBytes, ref remainingTotalBytes);
                    if (fh.Length < 40)
                    {
                        if (requireHeader)
                            throw new InvalidDataException("Not a valid HWP 5.0 document: truncated FileHeader stream.");
                        return info;
                    }
                    if (requireHeader)
                    {
                        string sig = Encoding.ASCII.GetString(fh, 0, 17);
                        if (!string.Equals(sig, "HWP Document File", StringComparison.Ordinal))
                            throw new InvalidDataException("Not a valid HWP 5.0 document: unrecognized FileHeader signature.");
                    }
                    uint flags = BitConverter.ToUInt32(fh, 36);
                    info.Compressed = (flags & 1u) != 0;
                    info.Encrypted = (flags & 2u) != 0;
                }
            }
            catch (InvalidDataException) { throw; }
            catch (Exception ex)
            {
                throw new InvalidDataException("Failed to read HWP 5.0 FileHeader: " + ex.Message, ex);
            }

            if (info.Encrypted)
                throw new NotSupportedException("Password-protected .hwp files are not supported.");
            return info;
        }

        public static List<byte[]> ReadBodySections(RootStorage root, bool compressed, int maxSections, ref long remainingTotalBytes)
        {
            var sections = new List<byte[]>();
            Storage bodyStg;
            if (!root.TryOpenStorage("BodyText", out bodyStg) || bodyStg == null)
                return sections;

            for (int secIdx = 0; secIdx < maxSections; secIdx++)
            {
                CfbStream secStream;
                string streamName = "Section" + secIdx.ToString(CultureInfo.InvariantCulture);
                if (!bodyStg.TryOpenStream(streamName, out secStream) || secStream == null)
                    break;
                byte[] rawSec;
                using (secStream)
                {
                    if (secStream.Length < 0 || secStream.Length > HwpSecurity.MaxXmlBytes)
                        throw new InvalidDataException(streamName + " stream exceeds maximum allowed size.");
                    rawSec = HwpSecurity.ReadStreamWithLimit(secStream, HwpSecurity.MaxXmlBytes);
                }
                if (rawSec == null) break;
                byte[] recordBytes = rawSec;
                if (compressed && rawSec.Length > 0)
                {
                    try
                    {
                        using (var msIn = new MemoryStream(rawSec))
                        using (var ds = new DeflateStream(msIn, CompressionMode.Decompress))
                        {
                            recordBytes = HwpSecurity.ReadStreamWithLimit(ds, HwpSecurity.MaxXmlBytes, ref remainingTotalBytes);
                        }
                    }
                    catch (IOException ex)
                    {
                        throw new InvalidDataException(streamName + " could not be decompressed.", ex);
                    }
                }
                else
                {
                    remainingTotalBytes -= rawSec.Length;
                    if (remainingTotalBytes < 0)
                        throw new InvalidDataException("HWP 5.0 document uncompressed size exceeds maximum allowed limit.");
                }
                sections.Add(recordBytes);
            }
            return sections;
        }
    }
}
