using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml.Linq;
using OpenMcdf;

namespace HwpAiAssistant
{
    public partial class StandaloneHwpDocument
    {
        private void LoadHwp5(string path)
        {
            byte[] head4 = new byte[4];
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                fs.Read(head4, 0, (int)Math.Min(4L, fs.Length));
            }
            if (head4[0] == 'P' && head4[1] == 'K')
            {
                LoadHwpx(path);
                return;
            }
            if (head4[0] == '<' || (head4[0] == 0xEF && head4[1] == 0xBB && head4[2] == 0xBF))
            {
                LoadHmlString(HwpSecurity.ReadFileTextWithLimit(path, HwpSecurity.MaxXmlBytes));
                return;
            }

            if (!Hwp5ContainerReader.IsOleCompoundFile(path))
                throw new InvalidDataException("Not a valid HWP 5.0 OLE compound document.");

            RootStorage root;
            try
            {
                root = RootStorage.OpenRead(path);
            }
            catch (Exception ex)
            {
                throw new InvalidDataException("Not a valid HWP 5.0 OLE compound document.", ex);
            }

            using (root)
            {
                long remainingTotalBytes = MaxTotalArchiveBytes;
                Hwp5FileHeaderInfo headerInfo = Hwp5ContainerReader.ReadFileHeader(root, ref remainingTotalBytes, requireHeader: true);

                List<byte[]> bodySections;
                try
                {
                    bodySections = Hwp5ContainerReader.ReadBodySections(root, headerInfo.Compressed, maxSections: 64, ref remainingTotalBytes);
                    for (int secIdx = 0; secIdx < bodySections.Count; secIdx++)
                    {
                        if (secIdx > 0 && Blocks.Count > 0)
                            Blocks.Add(StandaloneDocBlock.CreatePageBreak());
                        ParseHwp5SectionRecords(bodySections[secIdx]);
                    }
                }
                catch (NotSupportedException) { throw; }
                catch (InvalidDataException) { throw; }
                catch (Exception ex)
                {
                    throw new InvalidDataException("Failed to parse HWP 5.0 BodyText section: " + ex.Message, ex);
                }

                if (bodySections.Count == 0)
                {
                    Blocks.Clear();
                    try
                    {
                        CfbStream prvStream;
                        if (root.TryOpenStream("PrvText", out prvStream) && prvStream != null)
                        {
                            using (prvStream)
                            {
                                byte[] prvBytes = Hwp5ContainerReader.ReadStreamBounded(prvStream, MaxSingleArchiveEntryBytes, ref remainingTotalBytes);
                                string prv = Encoding.Unicode.GetString(prvBytes);
                                ParsePreviewTextFallback(prv);
                                _loadedFromHwp5PreviewFallback = true;
                            }
                        }
                        else
                        {
                            throw new InvalidDataException("Not a valid HWP 5.0 document: missing BodyText and PrvText streams.");
                        }
                    }
                    catch (InvalidDataException) { throw; }
                    catch (Exception ex)
                    {
                        throw new InvalidDataException("Failed to read HWP 5.0 PrvText preview stream: " + ex.Message, ex);
                    }
                }
            }
        }

        private bool ParseHwp5SectionRecords(byte[] data)
        {
            if (data == null || data.Length == 0) return false;
            if (data.Length < 4)
                throw new InvalidDataException("Truncated HWP 5.0 section record header.");
            int pos = 0;
            const int HWPTAG_PARA_TEXT = 67;
            const int HWPTAG_PAGE_DEF = 73;
            const int HWPTAG_TABLE = 77;

            int pendingTableCells = 0;
            int pendingTableRows = 0;
            int pendingTableCols = 0;
            var currentTableCells = new List<string>();

            while (pos + 4 <= data.Length)
            {
                uint hdr = BitConverter.ToUInt32(data, pos);
                pos += 4;
                int tagId = (int)(hdr & 0x3FF);
                int level = (int)((hdr >> 10) & 0x3FF);
                uint size = (hdr >> 20) & 0xFFF;
                if (size == 0xFFF)
                {
                    if (pos + 4 > data.Length)
                        throw new InvalidDataException("Truncated HWP 5.0 extended record length header.");
                    size = BitConverter.ToUInt32(data, pos);
                    pos += 4;
                }
                if (pos + (long)size > data.Length)
                    throw new InvalidDataException("Truncated HWP 5.0 record payload exceeds section length.");

                RecordUnmodeledHwp5Record(tagId, data, pos, size);

                if (tagId == HWPTAG_PAGE_DEF && size >= 40)
                {
                    // HWP 5.0 HWPTAG_PAGE_DEF (Tag 73): width(4), height(4), left(4), right(4), top(4), bottom(4), header(4), footer(4), gutter(4), prop(4)
                    int w = BitConverter.ToInt32(data, pos + 0);
                    int h = BitConverter.ToInt32(data, pos + 4);
                    int left = BitConverter.ToInt32(data, pos + 8);
                    int right = BitConverter.ToInt32(data, pos + 12);
                    int top = BitConverter.ToInt32(data, pos + 16);
                    int bottom = BitConverter.ToInt32(data, pos + 20);
                    int header = BitConverter.ToInt32(data, pos + 24);
                    int footer = BitConverter.ToInt32(data, pos + 28);
                    int gutter = BitConverter.ToInt32(data, pos + 32);
                    uint prop = BitConverter.ToUInt32(data, pos + 36);

                    if (w > 1000 && h > 1000)
                    {
                        PageSetup.PaperWidthMm = HwpUnits.HwpUnitToMm(Math.Min(w, h));
                        PageSetup.PaperHeightMm = HwpUnits.HwpUnitToMm(Math.Max(w, h));
                        PageSetup.IsLandscape = (prop & 1u) != 0 || (w > h);
                        PageSetup.MarginLeftMm = HwpUnits.HwpUnitToMm(left);
                        PageSetup.MarginRightMm = HwpUnits.HwpUnitToMm(right);
                        PageSetup.MarginTopMm = HwpUnits.HwpUnitToMm(top);
                        PageSetup.MarginBottomMm = HwpUnits.HwpUnitToMm(bottom);
                        PageSetup.MarginHeaderMm = HwpUnits.HwpUnitToMm(header);
                        PageSetup.MarginFooterMm = HwpUnits.HwpUnitToMm(footer);
                        PageSetup.MarginGutterMm = HwpUnits.HwpUnitToMm(gutter);
                    }
                }
                else if (tagId == HWPTAG_TABLE && size >= 8)
                {
                    FlushPendingHwp5Table(ref pendingTableRows, ref pendingTableCols, ref pendingTableCells, currentTableCells);
                    pendingTableRows = BitConverter.ToUInt16(data, pos + 4);
                    pendingTableCols = BitConverter.ToUInt16(data, pos + 6);
                    HwpSecurity.ValidateTableDimensions(pendingTableRows, pendingTableCols);
                    pendingTableCells = checked(pendingTableRows * pendingTableCols);
                    currentTableCells.Clear();
                }
                else if (tagId == HWPTAG_PARA_TEXT)
                {
                    string paraText = DecodeHwp5ParaText(data, pos, (int)size);
                    if (pendingTableCells > 0 && level > 0)
                    {
                        currentTableCells.Add(paraText.Trim());
                        pendingTableCells--;
                        if (pendingTableCells == 0)
                        {
                            FlushPendingHwp5Table(ref pendingTableRows, ref pendingTableCols, ref pendingTableCells, currentTableCells);
                        }
                    }
                    else
                    {
                        FlushPendingHwp5Table(ref pendingTableRows, ref pendingTableCols, ref pendingTableCells, currentTableCells);
                        if (!string.IsNullOrEmpty(paraText))
                            Blocks.Add(StandaloneDocBlock.CreateParagraph(paraText));
                    }
                }
                pos += (int)size;
            }
            if (pos < data.Length)
                throw new InvalidDataException("Truncated HWP 5.0 record header at end of section.");
            FlushPendingHwp5Table(ref pendingTableRows, ref pendingTableCols, ref pendingTableCells, currentTableCells);
            return Blocks.Count > 0;
        }

        private void FlushPendingHwp5Table(ref int rows, ref int cols, ref int remaining, List<string> cells)
        {
            if (rows > 0 && cols > 0 && cells.Count > 0)
            {
                HwpSecurity.ValidateTableDimensions(rows, cols);
                var tblRows = new List<string[]>();
                int k = 0;
                for (int r = 0; r < rows; r++)
                {
                    var arr = new string[cols];
                    for (int c = 0; c < cols; c++)
                        arr[c] = k < cells.Count ? cells[k++] : "";
                    tblRows.Add(arr);
                }
                Blocks.Add(StandaloneDocBlock.CreateTable(tblRows));
            }
            rows = 0;
            cols = 0;
            remaining = 0;
            cells.Clear();
        }

        private static string DecodeHwp5ParaText(byte[] buf, int offset, int byteLen)
        {
            var sb = new StringBuilder();
            int end = offset + byteLen;
            int i = offset;
            while (i + 2 <= end)
            {
                ushort ch = BitConverter.ToUInt16(buf, i);
                i += 2;
                if (ch == 0 || ch == 13) break;
                if (ch == 9)
                {
                    sb.Append('\t');
                    // HWP 5.0 inline TAB control is 8 WCHARs (opening 0x0009 + 8-byte payload + 4 reserved zero bytes + closing 0x0009).
                    // Only skip the 14 trailing bytes when both the reserved bytes are zero and the closing marker matches; bare 2-byte tabs advance by 2 only.
                    if (i + 14 <= end && BitConverter.ToUInt32(buf, i + 8) == 0u && BitConverter.ToUInt16(buf, i + 12) == 9)
                        i += 14;
                    continue;
                }
                if (ch == 10) { sb.Append('\n'); continue; }
                if (ch == 4 || ch == 5 || ch == 6 || ch == 7 || ch == 8 || ch == 19 || ch == 20)
                {
                    if (i + 14 <= end && BitConverter.ToUInt16(buf, i + 12) == ch)
                        i += 14;
                    continue;
                }
                if (ch == 1 || ch == 2 || ch == 3 || ch == 11 || ch == 12 ||
                    ch == 14 || ch == 15 || ch == 16 || ch == 17 || ch == 18 ||
                    ch == 21 || ch == 22 || ch == 23)
                {
                    i += 14;
                    continue;
                }
                if (ch < 32) continue;
                sb.Append((char)ch);
            }
            return sb.ToString();
        }

        private void ParsePreviewTextFallback(string prv)
        {
            if (string.IsNullOrEmpty(prv)) return;
            var tableRows = new List<string[]>();
            foreach (string rawLine in prv.Replace("\r\n", "\n").Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.StartsWith("<") && line.EndsWith(">") && line.Contains("><"))
                {
                    var cells = new List<string>();
                    foreach (Match m in Regex.Matches(line, @"<([^>]*)>", RegexOptions.None, HwpSecurity.RegexTimeout))
                        cells.Add(m.Groups[1].Value);
                    if (cells.Count > 0) tableRows.Add(cells.ToArray());
                }
                else
                {
                    if (tableRows.Count > 0)
                    {
                        Blocks.Add(StandaloneDocBlock.CreateTable(tableRows));
                        tableRows.Clear();
                    }
                    if (!string.IsNullOrEmpty(line))
                        Blocks.Add(StandaloneDocBlock.CreateParagraph(line));
                }
            }
            if (tableRows.Count > 0)
                Blocks.Add(StandaloneDocBlock.CreateTable(tableRows));
        }

        private void SaveHwp5(string path)
        {
            EnsureNoContentLossForModelSave(".hwp");
            string tempPath = path + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                using (RootStorage root = RootStorage.Create(tempPath, OpenMcdf.Version.V3))
                {
                    byte[] fh = new byte[256];
                    byte[] sig = Encoding.ASCII.GetBytes("HWP Document File");
                    Array.Copy(sig, 0, fh, 0, sig.Length);
                    BitConverter.GetBytes((uint)0x05010001).CopyTo(fh, 32);
                    BitConverter.GetBytes((uint)0x00000000).CopyTo(fh, 36);
                    using (CfbStream fhStream = root.CreateStream("FileHeader"))
                    {
                        fhStream.Write(fh, 0, fh.Length);
                    }

                    byte[] prvBytes = Encoding.Unicode.GetBytes(BuildPreviewText());
                    using (CfbStream prvStream = root.CreateStream("PrvText"))
                    {
                        prvStream.Write(prvBytes, 0, prvBytes.Length);
                    }

                    using (var docInfoMs = new MemoryStream())
                    {
                        byte[] propData = new byte[26];
                        BitConverter.GetBytes((ushort)1).CopyTo(propData, 0);
                        BitConverter.GetBytes((ushort)PageSetup.StartPageNumber).CopyTo(propData, 2);
                        WriteHwp5Record(docInfoMs, 16, 0, propData);
                        byte[] diBytes = docInfoMs.ToArray();
                        using (CfbStream diStream = root.CreateStream("DocInfo"))
                        {
                            diStream.Write(diBytes, 0, diBytes.Length);
                        }
                    }

                    Storage bodyStg = root.CreateStorage("BodyText");
                    using (var secMs = new MemoryStream())
                    {
                        byte[] pageDef = new byte[40];
                        BitConverter.GetBytes(HwpUnits.MmToHwpUnit(PageSetup.EffectiveWidthMm)).CopyTo(pageDef, 0);
                        BitConverter.GetBytes(HwpUnits.MmToHwpUnit(PageSetup.EffectiveHeightMm)).CopyTo(pageDef, 4);
                        BitConverter.GetBytes(HwpUnits.MmToHwpUnit(PageSetup.MarginLeftMm)).CopyTo(pageDef, 8);
                        BitConverter.GetBytes(HwpUnits.MmToHwpUnit(PageSetup.MarginRightMm)).CopyTo(pageDef, 12);
                        BitConverter.GetBytes(HwpUnits.MmToHwpUnit(PageSetup.MarginTopMm)).CopyTo(pageDef, 16);
                        BitConverter.GetBytes(HwpUnits.MmToHwpUnit(PageSetup.MarginBottomMm)).CopyTo(pageDef, 20);
                        BitConverter.GetBytes(HwpUnits.MmToHwpUnit(PageSetup.MarginHeaderMm)).CopyTo(pageDef, 24);
                        BitConverter.GetBytes(HwpUnits.MmToHwpUnit(PageSetup.MarginFooterMm)).CopyTo(pageDef, 28);
                        BitConverter.GetBytes(HwpUnits.MmToHwpUnit(PageSetup.MarginGutterMm)).CopyTo(pageDef, 32);
                        BitConverter.GetBytes((uint)(PageSetup.IsLandscape ? 1u : 0u) | ((uint)PageSetup.GutterType << 1)).CopyTo(pageDef, 36);
                        WriteHwp5Record(secMs, 73, 1, pageDef);

                        foreach (var b in Blocks)
                        {
                            if (b.Kind == StandaloneBlockKind.Paragraph)
                            {
                                WriteHwp5Para(secMs, b.Text ?? "", 0);
                            }
                            else if (b.Kind == StandaloneBlockKind.Table && b.Rows != null && b.Rows.Count > 0)
                            {
                                b.SyncRowsFromCellGrid();
                                int rCnt = b.Rows.Count;
                                int cCnt = b.Rows.Max(r => r.Length);
                                byte[] tblProp = new byte[18];
                                BitConverter.GetBytes((ushort)rCnt).CopyTo(tblProp, 4);
                                BitConverter.GetBytes((ushort)cCnt).CopyTo(tblProp, 6);
                                WriteHwp5Record(secMs, 77, 1, tblProp);
                                for (int r = 0; r < rCnt; r++)
                                {
                                    var row = b.Rows[r];
                                    for (int c = 0; c < cCnt; c++)
                                    {
                                        string cellText = c < row.Length ? (row[c] ?? "") : "";
                                        WriteHwp5Para(secMs, cellText, 1);
                                    }
                                }
                            }
                        }
                        byte[] secBytes = secMs.ToArray();
                        using (CfbStream sec0 = bodyStg.CreateStream("Section0"))
                        {
                            sec0.Write(secBytes, 0, secBytes.Length);
                        }
                    }
                    root.Flush();
                }
                CommitTempFileAtomically(tempPath, path);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }

        private static void WriteHwp5Para(Stream s, string text, int level)
        {
            string norm = (text ?? "").Replace("\r\n", "\n").Replace("\r", "\n");
            using (var ms = new MemoryStream((norm.Length + 1) * 2))
            {
                for (int k = 0; k < norm.Length; k++)
                {
                    char c = norm[k];
                    if (c == '\t')
                    {
                        // HWP 5.0 inline TAB control: 8 WCHARs (0x0009 + 12 zero bytes + 0x0009)
                        ms.WriteByte(0x09); ms.WriteByte(0x00);
                        for (int z = 0; z < 12; z++) ms.WriteByte(0x00);
                        ms.WriteByte(0x09); ms.WriteByte(0x00);
                    }
                    else if (c == '\n')
                    {
                        ms.WriteByte(0x0A); ms.WriteByte(0x00);
                    }
                    else if (c >= 0x20)
                    {
                        ushort u = c;
                        ms.WriteByte((byte)(u & 0xFF));
                        ms.WriteByte((byte)(u >> 8));
                    }
                }
                ms.WriteByte(0x0D); ms.WriteByte(0x00);

                byte[] textBytes = ms.ToArray();
                uint wcharCount = (uint)(textBytes.Length / 2);
                byte[] paraHdr = new byte[22];
                BitConverter.GetBytes(wcharCount).CopyTo(paraHdr, 0);
                WriteHwp5Record(s, 66, level, paraHdr);
                WriteHwp5Record(s, 67, level, textBytes);
            }
        }

        private static void WriteHwp5Record(Stream s, int tagId, int level, byte[] payload)
        {
            uint len = (uint)(payload != null ? payload.Length : 0);
            if (len < 0xFFF)
            {
                uint hdr = (uint)(tagId & 0x3FF) | ((uint)(level & 0x3FF) << 10) | (len << 20);
                byte[] hb = BitConverter.GetBytes(hdr);
                s.Write(hb, 0, 4);
            }
            else
            {
                uint hdr = (uint)(tagId & 0x3FF) | ((uint)(level & 0x3FF) << 10) | (0xFFFu << 20);
                byte[] hb = BitConverter.GetBytes(hdr);
                byte[] lb = BitConverter.GetBytes(len);
                s.Write(hb, 0, 4);
                s.Write(lb, 0, 4);
            }
            if (payload != null && payload.Length > 0)
                s.Write(payload, 0, payload.Length);
        }
    }
}
