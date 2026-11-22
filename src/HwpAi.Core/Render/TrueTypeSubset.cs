using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace HwpAiAssistant.Render
{
    /// <summary>
    /// Shrinks a TrueType (glyf) font for PDF embedding: glyphs that are not used become empty, glyph ids and the
    /// character map stay the same, and tables a PDF viewer does not need (layout features, bitmaps, signatures)
    /// are dropped. The PDF writer in the bundled graphics library embeds whole font files, which made a
    /// one-page document tens of megabytes with Korean fonts. Fonts without a glyf table (CFF outlines) are
    /// returned unchanged.
    /// </summary>
    internal static class TrueTypeSubset
    {
        private static readonly HashSet<string> Drop = new HashSet<string>
        {
            "DSIG", "GSUB", "GPOS", "GDEF", "BASE", "JSTF", "MATH", "morx", "mort", "kerx", "kern", "hdmx", "LTSH", "VDMX",
            "EBDT", "EBLC", "EBSC", "CBDT", "CBLC", "sbix", "SVG ", "COLR", "CPAL", "PCLT", "feat", "prop", "trak", "Zapf",
            "meta", "STAT", "fvar", "gvar", "avar", "cvar", "HVAR", "VVAR", "MVAR"
        };

        private sealed class Table { public string Tag; public byte[] Data; }

        /// <summary>Returns a smaller font, or null when the font cannot be subset this way.</summary>
        public static byte[] Subset(byte[] file, int faceIndex, ISet<ushort> used)
        {
            if (file == null || used == null) return null;
            try
            {
                var tables = ReadTables(file, faceIndex);
                if (tables == null) return null;
                Table head = tables.FirstOrDefault(t => t.Tag == "head"), maxp = tables.FirstOrDefault(t => t.Tag == "maxp");
                Table loca = tables.FirstOrDefault(t => t.Tag == "loca"), glyf = tables.FirstOrDefault(t => t.Tag == "glyf");
                if (head == null || maxp == null || loca == null || glyf == null) return null;
                if (head.Data.Length < 54 || maxp.Data.Length < 6) return null;
                int numGlyphs = U16(maxp.Data, 4);
                if (numGlyphs <= 0) return null;
                bool longLoca = S16(head.Data, 50) == 1;
                long requiredLocaBytes = (long)(numGlyphs + 1) * (longLoca ? 4 : 2);
                if (loca.Data.Length < requiredLocaBytes) return null;
                var offsets = new uint[numGlyphs + 1];
                for (int i = 0; i <= numGlyphs; i++)
                    offsets[i] = longLoca ? U32(loca.Data, i * 4) : (uint)U16(loca.Data, i * 2) * 2;

                // glyph 0 plus every used glyph and the components of composite glyphs
                var keep = new HashSet<int> { 0 };
                var stack = new Stack<int>(used.Where(g => g < numGlyphs).Select(g => (int)g));
                while (stack.Count > 0)
                {
                    int g = stack.Pop();
                    if (!keep.Add(g) && g != 0) continue;
                    uint a = offsets[g], b = offsets[g + 1];
                    if (b <= a || b > (uint)glyf.Data.Length || b - a < 2) continue;
                    if (S16(glyf.Data, (int)a) >= 0) continue;
                    if (b - a < 10) continue;
                    int p = (int)a + 10;
                    while ((long)p + 4 <= b)
                    {
                        int flags = U16(glyf.Data, p), comp = U16(glyf.Data, p + 2);
                        if (comp < numGlyphs && !keep.Contains(comp)) stack.Push(comp);
                        p += 4 + ((flags & 0x0001) != 0 ? 4 : 2);
                        if ((flags & 0x0008) != 0) p += 2;
                        else if ((flags & 0x0040) != 0) p += 4;
                        else if ((flags & 0x0080) != 0) p += 8;
                        if ((flags & 0x0020) == 0) break;
                    }
                }

                using (var newGlyf = new MemoryStream())
                {
                    var newLoca = new byte[(numGlyphs + 1) * 4];
                    for (int g = 0; g < numGlyphs; g++)
                    {
                        PutU32(newLoca, g * 4, (uint)newGlyf.Length);
                        if (!keep.Contains(g)) continue;
                        uint a = offsets[g], b = offsets[g + 1];
                        if (b > a && b <= (uint)glyf.Data.Length)
                        {
                            newGlyf.Write(glyf.Data, (int)a, (int)(b - a));
                            while (newGlyf.Length % 4 != 0) newGlyf.WriteByte(0);
                        }
                    }
                    PutU32(newLoca, numGlyphs * 4, (uint)newGlyf.Length);
                    glyf.Data = newGlyf.ToArray();
                    loca.Data = newLoca;
                }
                head.Data = (byte[])head.Data.Clone();
                PutU16(head.Data, 50, 1);           // long loca offsets
                PutU32(head.Data, 8, 0);            // checkSumAdjustment, recomputed below
                var post = tables.FirstOrDefault(t => t.Tag == "post");
                if (post != null && post.Data.Length >= 32)
                {
                    var p3 = new byte[32];
                    Array.Copy(post.Data, p3, 32);
                    PutU32(p3, 0, 0x00030000);      // version 3: no glyph names
                    post.Data = p3;
                }
                tables = tables.Where(t => !Drop.Contains(t.Tag)).OrderBy(t => t.Tag, StringComparer.Ordinal).ToList();
                var font = Write(tables);
                // checkSumAdjustment = 0xB1B0AFBA - checksum of the whole font
                int headOffset = FindTableOffset(font, "head");
                if (headOffset >= 0 && (long)headOffset + 12 <= font.Length)
                    PutU32(font, headOffset + 8, unchecked(0xB1B0AFBAu - CheckSum(font, 0, font.Length)));
                return font;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static List<Table> ReadTables(byte[] f, int faceIndex)
        {
            if (f == null || f.Length < 12) return null;
            int start = 0;
            if (Encoding.ASCII.GetString(f, 0, 4) == "ttcf")
            {
                uint numFaces = U32(f, 8);
                if (numFaces == 0 || numFaces > 1024) return null;
                if (faceIndex < 0 || (uint)faceIndex >= numFaces) faceIndex = 0;
                long faceOffPos = 12L + (long)faceIndex * 4;
                if (faceOffPos + 4 > f.Length) return null;
                uint startU = U32(f, (int)faceOffPos);
                if ((long)startU + 12 > f.Length) return null;
                start = (int)startU;
            }
            if (start < 0 || (long)start + 12 > f.Length) return null;
            uint version = U32(f, start);
            if (version != 0x00010000 && version != 0x74727565) return null;   // TrueType outlines only
            int numTables = U16(f, start + 4);
            if (numTables <= 0 || numTables > 1024 || (long)start + 12 + (long)numTables * 16 > f.Length) return null;
            var list = new List<Table>(numTables);
            for (int i = 0; i < numTables; i++)
            {
                int r = start + 12 + i * 16;
                string tag = Encoding.ASCII.GetString(f, r, 4);
                uint offU = U32(f, r + 8), lenU = U32(f, r + 12);
                if ((long)offU + lenU > f.Length || lenU > int.MaxValue) return null;
                int off = (int)offU, len = (int)lenU;
                var data = new byte[len];
                Array.Copy(f, off, data, 0, len);
                list.Add(new Table { Tag = tag, Data = data });
            }
            return list;
        }

        private static byte[] Write(List<Table> tables)
        {
            int n = tables.Count;
            int es = 0;
            while ((1 << (es + 1)) <= n) es++;
            int sr = (1 << es) * 16;
            using (var ms = new MemoryStream())
            {
                var hdr = new byte[12 + n * 16];
                PutU32(hdr, 0, 0x00010000);
                PutU16(hdr, 4, n); PutU16(hdr, 6, sr); PutU16(hdr, 8, es); PutU16(hdr, 10, n * 16 - sr);
                int offset = hdr.Length;
                for (int i = 0; i < n; i++)
                {
                    var t = tables[i];
                    int r = 12 + i * 16;
                    Encoding.ASCII.GetBytes(t.Tag, 0, 4, hdr, r);
                    PutU32(hdr, r + 4, CheckSum(t.Data, 0, t.Data.Length));
                    PutU32(hdr, r + 8, (uint)offset);
                    PutU32(hdr, r + 12, (uint)t.Data.Length);
                    offset += (t.Data.Length + 3) & ~3;
                }
                ms.Write(hdr, 0, hdr.Length);
                foreach (var t in tables)
                {
                    ms.Write(t.Data, 0, t.Data.Length);
                    for (int pad = t.Data.Length; pad % 4 != 0; pad++) ms.WriteByte(0);
                }
                return ms.ToArray();
            }
        }

        private static int FindTableOffset(byte[] f, string tag)
        {
            if (f == null || f.Length < 12) return -1;
            int n = U16(f, 4);
            if ((long)12 + (long)n * 16 > f.Length) return -1;
            for (int i = 0; i < n; i++)
            {
                int r = 12 + i * 16;
                if (Encoding.ASCII.GetString(f, r, 4) == tag)
                {
                    uint offU = U32(f, r + 8);
                    return offU <= int.MaxValue ? (int)offU : -1;
                }
            }
            return -1;
        }

        private static uint CheckSum(byte[] d, int off, int len)
        {
            uint sum = 0;
            for (int i = 0; i < len; i += 4)
            {
                uint v = 0;
                for (int k = 0; k < 4; k++) v = (v << 8) | (i + k < len ? d[off + i + k] : (byte)0);
                sum = unchecked(sum + v);
            }
            return sum;
        }

        private static int U16(byte[] d, int o) { return (d[o] << 8) | d[o + 1]; }
        private static int S16(byte[] d, int o) { return (short)((d[o] << 8) | d[o + 1]); }
        private static uint U32(byte[] d, int o) { return ((uint)d[o] << 24) | ((uint)d[o + 1] << 16) | ((uint)d[o + 2] << 8) | d[o + 3]; }
        private static void PutU16(byte[] d, int o, int v) { d[o] = (byte)(v >> 8); d[o + 1] = (byte)v; }
        private static void PutU32(byte[] d, int o, uint v) { d[o] = (byte)(v >> 24); d[o + 1] = (byte)(v >> 16); d[o + 2] = (byte)(v >> 8); d[o + 3] = (byte)v; }
    }
}
