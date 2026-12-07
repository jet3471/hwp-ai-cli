using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace HwpAiAssistant
{
    internal sealed class HwpxPackageContents
    {
        public string HeaderEntryName = "Contents/header.xml";
        public byte[] HeaderBytes;
        public byte[] ContentHpfBytes;
        public readonly SortedDictionary<int, KeyValuePair<string, byte[]>> Sections =
            new SortedDictionary<int, KeyValuePair<string, byte[]>>();
        public readonly List<KeyValuePair<string, byte[]>> BinEntries =
            new List<KeyValuePair<string, byte[]>>();
        public readonly Dictionary<string, byte[]> AllEntries =
            new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
    }

    internal static class HwpxPackageReader
    {
        public static HwpxPackageContents Read(string path, bool includeAllEntries = false, bool includeBinData = false, bool includeContentHpf = false)
        {
            var result = new HwpxPackageContents();
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
            {
                if (zip.Entries.Count > HwpSecurity.MaxArchiveEntries)
                    throw new InvalidDataException("HWPX package contains too many entries.");

                var seenEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                long remainingTotalBytes = HwpSecurity.MaxTotalDocumentBytes;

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

                    bool isHeader = normName.Equals("Contents/header.xml", StringComparison.OrdinalIgnoreCase);
                    bool isHpf = normName.Equals("Contents/content.hpf", StringComparison.OrdinalIgnoreCase);
                    int secIdx;
                    bool isSection = HwpSecurity.TryParseSectionEntryIndex(normName, out secIdx);
                    bool isBin = normName.StartsWith("BinData/", StringComparison.OrdinalIgnoreCase) && entry.Length > 0;

                    if (!includeAllEntries && !isHeader && !isSection && !(includeContentHpf && isHpf) && !(includeBinData && isBin))
                        continue;

                    bool isXml = normName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) ||
                                 normName.EndsWith(".hpf", StringComparison.OrdinalIgnoreCase) ||
                                 normName.EndsWith(".rdf", StringComparison.OrdinalIgnoreCase);
                    long entryLimit = isXml ? HwpSecurity.MaxXmlBytes : HwpSecurity.MaxBinaryEntryBytes;
                    byte[] bytes = HwpSecurity.ReadArchiveEntryWithLimit(entry, entryLimit, ref remainingTotalBytes);

                    if (includeAllEntries)
                        result.AllEntries[normName] = bytes;
                    if (isHeader)
                    {
                        result.HeaderEntryName = normName;
                        result.HeaderBytes = bytes;
                    }
                    else if (isHpf && includeContentHpf)
                    {
                        result.ContentHpfBytes = bytes;
                    }
                    else if (isSection)
                    {
                        result.Sections[secIdx] = new KeyValuePair<string, byte[]>(normName, bytes);
                    }
                    else if (isBin && includeBinData)
                    {
                        result.BinEntries.Add(new KeyValuePair<string, byte[]>(normName, bytes));
                    }
                }
            }
            return result;
        }
    }
}
