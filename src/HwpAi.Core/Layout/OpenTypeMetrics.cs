using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace HwpAiAssistant.Layout
{
    internal sealed class OpenTypeFaceInfo
    {
        public string Path;
        public int FaceIndex;
        public List<string> Names;
        public bool IsRegular;
    }

    internal sealed class OpenTypeAdvanceMap
    {
        private readonly int _unitsPerEm;
        private readonly ushort[] _advanceWidths;
        private readonly uint[] _f12Start;
        private readonly uint[] _f12End;
        private readonly uint[] _f12Glyph;
        private readonly ushort[] _f4Start;
        private readonly ushort[] _f4End;
        private readonly short[] _f4Delta;
        private readonly ushort[] _f4RangeOffset;
        private readonly byte[] _f4Data;
        private readonly int _f4RangeOffsetPos;

        private OpenTypeAdvanceMap(
            int unitsPerEm,
            ushort[] advanceWidths,
            uint[] f12Start,
            uint[] f12End,
            uint[] f12Glyph)
        {
            _unitsPerEm = unitsPerEm;
            _advanceWidths = advanceWidths;
            _f12Start = f12Start;
            _f12End = f12End;
            _f12Glyph = f12Glyph;
        }

        private OpenTypeAdvanceMap(
            int unitsPerEm,
            ushort[] advanceWidths,
            ushort[] f4Start,
            ushort[] f4End,
            short[] f4Delta,
            ushort[] f4RangeOffset,
            byte[] f4Data,
            int f4RangeOffsetPos)
        {
            _unitsPerEm = unitsPerEm;
            _advanceWidths = advanceWidths;
            _f4Start = f4Start;
            _f4End = f4End;
            _f4Delta = f4Delta;
            _f4RangeOffset = f4RangeOffset;
            _f4Data = f4Data;
            _f4RangeOffsetPos = f4RangeOffsetPos;
        }

        public bool TryGetAdvanceMilli(int codePoint, out int milli)
        {
            milli = 0;
            if (codePoint < 0 || _unitsPerEm <= 0 || _advanceWidths == null || _advanceWidths.Length == 0)
                return false;

            int gid = 0;
            if (_f12Start != null)
            {
                if (!TryLookupFormat12((uint)codePoint, out gid))
                    return false;
            }
            else if (_f4Start != null)
            {
                if (codePoint > 0xFFFF || !TryLookupFormat4((ushort)codePoint, out gid))
                    return false;
            }
            else
            {
                return false;
            }

            if (gid == 0)
                return false;

            int adv = gid < _advanceWidths.Length ? _advanceWidths[gid] : _advanceWidths[_advanceWidths.Length - 1];
            milli = (int)Math.Round(adv * 1000.0 / _unitsPerEm, MidpointRounding.AwayFromZero);
            return true;
        }

        private bool TryLookupFormat12(uint cp, out int gid)
        {
            gid = 0;
            int lo = 0, hi = _f12Start.Length - 1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (cp < _f12Start[mid])
                    hi = mid - 1;
                else if (cp > _f12End[mid])
                    lo = mid + 1;
                else
                {
                    ulong val = _f12Glyph[mid] + (ulong)(cp - _f12Start[mid]);
                    if (val > int.MaxValue) return false;
                    gid = (int)val;
                    return gid != 0;
                }
            }
            return false;
        }

        private bool TryLookupFormat4(ushort cp, out int gid)
        {
            gid = 0;
            int lo = 0, hi = _f4End.Length - 1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (cp < _f4Start[mid])
                    hi = mid - 1;
                else if (cp > _f4End[mid])
                    lo = mid + 1;
                else
                {
                    ushort ro = _f4RangeOffset[mid];
                    if (ro == 0)
                    {
                        gid = (cp + _f4Delta[mid]) & 0xFFFF;
                    }
                    else
                    {
                        int pos = _f4RangeOffsetPos + 2 * mid + ro + 2 * (cp - _f4Start[mid]);
                        if (pos < 0 || pos + 2 > _f4Data.Length)
                            return false;
                        ushort raw = OpenTypeMetrics.U16(_f4Data, pos);
                        gid = raw == 0 ? 0 : (raw + _f4Delta[mid]) & 0xFFFF;
                    }
                    return gid != 0;
                }
            }
            return false;
        }

        internal static OpenTypeAdvanceMap FromFormat12(int unitsPerEm, ushort[] widths, uint[] s, uint[] e, uint[] g)
        {
            return new OpenTypeAdvanceMap(unitsPerEm, widths, s, e, g);
        }

        internal static OpenTypeAdvanceMap FromFormat4(int unitsPerEm, ushort[] widths, ushort[] s, ushort[] e, short[] d, ushort[] ro, byte[] data, int roPos)
        {
            return new OpenTypeAdvanceMap(unitsPerEm, widths, s, e, d, ro, data, roPos);
        }
    }

    internal static class OpenTypeMetrics
    {
        private const long MaxFontFileBytes = 64L * 1024 * 1024;
        private const int MaxTtcFaces = 32;
        private const int MaxTablesPerFace = 256;
        private const int MaxNameTableBytes = 2 * 1024 * 1024;
        private const int MaxCmapTableBytes = 16 * 1024 * 1024;
        private const int MaxHmtxTableBytes = 16 * 1024 * 1024;

        private struct TableSlice
        {
            public uint Offset;
            public uint Length;
        }

        public static List<OpenTypeFaceInfo> ReadFontNames(string path)
        {
            var result = new List<OpenTypeFaceInfo>();
            if (string.IsNullOrEmpty(path)) return result;

            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (fs.Length < 12 || fs.Length > MaxFontFileBytes) return result;
                    var offsets = ReadFaceOffsets(fs);
                    for (int fi = 0; fi < offsets.Count; fi++)
                    {
                        var tables = ReadTableDirectory(fs, offsets[fi]);
                        TableSlice nameSlice;
                        if (tables == null || !tables.TryGetValue("name", out nameSlice))
                            continue;
                        if (nameSlice.Length < 6 || nameSlice.Length > MaxNameTableBytes || (long)nameSlice.Offset + nameSlice.Length > fs.Length)
                            continue;

                        byte[] nameBytes = ReadBytesAt(fs, nameSlice.Offset, (int)nameSlice.Length);
                        if (nameBytes == null) continue;

                        List<string> names;
                        bool isRegular;
                        ParseNameTable(nameBytes, out names, out isRegular);
                        if (names.Count > 0)
                        {
                            result.Add(new OpenTypeFaceInfo
                            {
                                Path = path,
                                FaceIndex = fi,
                                Names = names,
                                IsRegular = isRegular
                            });
                        }
                    }
                }
            }
            catch
            {
                // Ignore unreadable or malformed font files.
            }

            return result;
        }

        public static OpenTypeAdvanceMap LoadAdvanceMap(string path, int faceIndex)
        {
            if (string.IsNullOrEmpty(path) || faceIndex < 0) return null;

            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (fs.Length < 12 || fs.Length > MaxFontFileBytes) return null;
                    var offsets = ReadFaceOffsets(fs);
                    if (faceIndex >= offsets.Count) return null;

                    var tables = ReadTableDirectory(fs, offsets[faceIndex]);
                    TableSlice headSlice, hheaSlice, hmtxSlice, cmapSlice;
                    if (tables == null ||
                        !tables.TryGetValue("head", out headSlice) ||
                        !tables.TryGetValue("hhea", out hheaSlice) ||
                        !tables.TryGetValue("hmtx", out hmtxSlice) ||
                        !tables.TryGetValue("cmap", out cmapSlice))
                    {
                        return null;
                    }

                    if (headSlice.Length < 54 || (long)headSlice.Offset + 54 > fs.Length ||
                        hheaSlice.Length < 36 || (long)hheaSlice.Offset + 36 > fs.Length ||
                        hmtxSlice.Length < 4 || hmtxSlice.Length > MaxHmtxTableBytes || (long)hmtxSlice.Offset + hmtxSlice.Length > fs.Length ||
                        cmapSlice.Length < 4 || cmapSlice.Length > MaxCmapTableBytes || (long)cmapSlice.Offset + cmapSlice.Length > fs.Length)
                    {
                        return null;
                    }

                    byte[] headBytes = ReadBytesAt(fs, headSlice.Offset, 54);
                    byte[] hheaBytes = ReadBytesAt(fs, hheaSlice.Offset, 36);
                    if (headBytes == null || hheaBytes == null) return null;

                    int unitsPerEm = U16(headBytes, 18);
                    int numHMetrics = U16(hheaBytes, 34);
                    if (unitsPerEm < 16 || unitsPerEm > 16384 || numHMetrics <= 0) return null;
                    if ((long)numHMetrics * 4 > hmtxSlice.Length) return null;

                    byte[] hmtxBytes = ReadBytesAt(fs, hmtxSlice.Offset, numHMetrics * 4);
                    byte[] cmapBytes = ReadBytesAt(fs, cmapSlice.Offset, (int)cmapSlice.Length);
                    if (hmtxBytes == null || cmapBytes == null) return null;

                    var widths = new ushort[numHMetrics];
                    for (int i = 0; i < numHMetrics; i++)
                        widths[i] = U16(hmtxBytes, i * 4);

                    return ParseBestCmap(cmapBytes, unitsPerEm, widths);
                }
            }
            catch
            {
                return null;
            }
        }

        private static List<uint> ReadFaceOffsets(FileStream fs)
        {
            var result = new List<uint>();
            byte[] header = ReadBytesAt(fs, 0, 12);
            if (header == null) return result;

            uint tag = U32(header, 0);
            if (tag == 0x74746366u) // "ttcf"
            {
                uint numFonts = U32(header, 8);
                int count = (int)Math.Min(numFonts, MaxTtcFaces);
                if (count <= 0 || 12L + (long)count * 4 > fs.Length) return result;
                byte[] buf = ReadBytesAt(fs, 12, count * 4);
                if (buf == null) return result;
                for (int i = 0; i < count; i++)
                {
                    uint off = U32(buf, i * 4);
                    if (off + 12 <= fs.Length) result.Add(off);
                }
                return result;
            }

            if (tag == 0x00010000u || tag == 0x4F54544Fu || tag == 0x74727565u)
            {
                result.Add(0u);
            }
            return result;
        }

        private static Dictionary<string, TableSlice> ReadTableDirectory(FileStream fs, uint faceOffset)
        {
            byte[] hdr = ReadBytesAt(fs, faceOffset, 12);
            if (hdr == null) return null;
            ushort numTables = U16(hdr, 4);
            if (numTables == 0 || numTables > MaxTablesPerFace) return null;
            long dirOffset = (long)faceOffset + 12;
            int dirBytesLen = numTables * 16;
            if (dirOffset + dirBytesLen > fs.Length) return null;

            byte[] dir = ReadBytesAt(fs, dirOffset, dirBytesLen);
            if (dir == null) return null;

            var dict = new Dictionary<string, TableSlice>(numTables, StringComparer.Ordinal);
            for (int i = 0; i < numTables; i++)
            {
                int p = i * 16;
                string tag = Encoding.ASCII.GetString(dir, p, 4);
                dict[tag] = new TableSlice
                {
                    Offset = U32(dir, p + 8),
                    Length = U32(dir, p + 12)
                };
            }
            return dict;
        }

        private static void ParseNameTable(byte[] data, out List<string> familyNames, out bool isRegular)
        {
            familyNames = new List<string>();
            isRegular = false;
            if (data.Length < 6) return;

            int count = U16(data, 2);
            int stringOffset = U16(data, 4);
            if (6L + (long)count * 12 > data.Length || stringOffset > data.Length) return;

            var nameSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool sawSubfamily = false;
            bool sawRegularSubfamily = false;

            for (int i = 0; i < count; i++)
            {
                int p = 6 + i * 12;
                ushort pid = U16(data, p);
                ushort eid = U16(data, p + 2);
                ushort nid = U16(data, p + 6);
                ushort len = U16(data, p + 8);
                ushort off = U16(data, p + 10);

                if (nid != 1 && nid != 2 && nid != 4 && nid != 16 && nid != 17)
                    continue;
                int strPos = stringOffset + off;
                if (len == 0 || strPos < 0 || (long)strPos + len > data.Length)
                    continue;

                string val = DecodeNameString(data, strPos, len, pid, eid);
                if (string.IsNullOrEmpty(val)) continue;

                if (nid == 1 || nid == 4 || nid == 16)
                {
                    if (nameSet.Add(val)) familyNames.Add(val);
                }
                else
                {
                    sawSubfamily = true;
                    if (IsRegularSubfamily(val))
                        sawRegularSubfamily = true;
                }
            }

            isRegular = !sawSubfamily || sawRegularSubfamily;
        }

        private static bool IsRegularSubfamily(string s)
        {
            return s.Equals("Regular", StringComparison.OrdinalIgnoreCase) ||
                   s.Equals("Normal", StringComparison.OrdinalIgnoreCase) ||
                   s.Equals("Standard", StringComparison.OrdinalIgnoreCase) ||
                   s.Equals("Roman", StringComparison.OrdinalIgnoreCase) ||
                   s.Equals("\uBCF4\uD1B5", StringComparison.Ordinal);
        }

        private static string DecodeNameString(byte[] data, int offset, int length, ushort pid, ushort eid)
        {
            string raw;
            if (pid == 0 || (pid == 3 && (eid == 0 || eid == 1 || eid == 10)))
                raw = Encoding.BigEndianUnicode.GetString(data, offset, length);
            else if (pid == 1 && eid == 0)
                raw = Encoding.Latin1.GetString(data, offset, length);
            else
                return null;

            return raw.Replace("\0", "").Trim();
        }

        private static OpenTypeAdvanceMap ParseBestCmap(byte[] cmap, int unitsPerEm, ushort[] widths)
        {
            int numSubtables = U16(cmap, 2);
            if (4L + (long)numSubtables * 8 > cmap.Length) return null;

            int bestScore = 0;
            uint bestOffset = 0;
            int bestFormat = 0;

            for (int i = 0; i < numSubtables; i++)
            {
                int p = 4 + i * 8;
                ushort pid = U16(cmap, p);
                ushort eid = U16(cmap, p + 2);
                uint subOff = U32(cmap, p + 4);
                if (subOff + 4 > cmap.Length) continue;

                ushort fmt = U16(cmap, (int)subOff);
                int score = ScoreCmapSubtable(pid, eid, fmt);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestOffset = subOff;
                    bestFormat = fmt;
                }
            }

            if (bestScore == 0) return null;
            if (bestFormat == 12) return ParseCmapFormat12(cmap, (int)bestOffset, unitsPerEm, widths);
            if (bestFormat == 4) return ParseCmapFormat4(cmap, (int)bestOffset, unitsPerEm, widths);
            return null;
        }

        private static int ScoreCmapSubtable(ushort pid, ushort eid, ushort fmt)
        {
            if (fmt == 12)
            {
                if (pid == 3 && eid == 10) return 40;
                if (pid == 0) return 35;
                if (pid == 3 && eid == 1) return 30;
            }
            else if (fmt == 4)
            {
                if (pid == 3 && eid == 1) return 20;
                if (pid == 0) return 15;
            }
            return 0;
        }

        private static OpenTypeAdvanceMap ParseCmapFormat12(byte[] cmap, int subOff, int unitsPerEm, ushort[] widths)
        {
            if (subOff + 16 > cmap.Length) return null;
            uint subLen = U32(cmap, subOff + 4);
            uint numGroups = U32(cmap, subOff + 12);
            if (subLen < 16 || (long)subOff + subLen > cmap.Length || numGroups > 2000000u) return null;
            if (16L + (long)numGroups * 12 > subLen) return null;

            int n = (int)numGroups;
            var starts = new uint[n];
            var ends = new uint[n];
            var glyphs = new uint[n];
            for (int i = 0; i < n; i++)
            {
                int p = subOff + 16 + i * 12;
                starts[i] = U32(cmap, p);
                ends[i] = U32(cmap, p + 4);
                glyphs[i] = U32(cmap, p + 8);
            }
            return OpenTypeAdvanceMap.FromFormat12(unitsPerEm, widths, starts, ends, glyphs);
        }

        private static OpenTypeAdvanceMap ParseCmapFormat4(byte[] cmap, int subOff, int unitsPerEm, ushort[] widths)
        {
            if (subOff + 16 > cmap.Length) return null;
            ushort subLen = U16(cmap, subOff + 2);
            int segCount = U16(cmap, subOff + 6) / 2;
            if (subLen < 16 || (long)subOff + subLen > cmap.Length || segCount <= 0) return null;
            if (16 + 8 * segCount > subLen) return null;

            var ends = new ushort[segCount];
            var starts = new ushort[segCount];
            var deltas = new short[segCount];
            var rangeOffsets = new ushort[segCount];

            int endPos = subOff + 14;
            int startPos = subOff + 16 + 2 * segCount;
            int deltaPos = subOff + 16 + 4 * segCount;
            int roPos = subOff + 16 + 6 * segCount;

            for (int i = 0; i < segCount; i++)
            {
                ends[i] = U16(cmap, endPos + 2 * i);
                starts[i] = U16(cmap, startPos + 2 * i);
                deltas[i] = S16(cmap, deltaPos + 2 * i);
                rangeOffsets[i] = U16(cmap, roPos + 2 * i);
            }
            return OpenTypeAdvanceMap.FromFormat4(unitsPerEm, widths, starts, ends, deltas, rangeOffsets, cmap, roPos);
        }

        private static byte[] ReadBytesAt(FileStream fs, long offset, int count)
        {
            if (offset < 0 || count < 0 || offset + count > fs.Length) return null;
            fs.Seek(offset, SeekOrigin.Begin);
            var buf = new byte[count];
            int total = 0;
            while (total < count)
            {
                int n = fs.Read(buf, total, count - total);
                if (n <= 0) return null;
                total += n;
            }
            return buf;
        }

        internal static ushort U16(byte[] b, int o)
        {
            return (ushort)((b[o] << 8) | b[o + 1]);
        }

        private static short S16(byte[] b, int o)
        {
            return (short)((b[o] << 8) | b[o + 1]);
        }

        private static uint U32(byte[] b, int o)
        {
            return ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];
        }
    }
}
