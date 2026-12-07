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
        public string FilePath { get; set; }
        public string Title
        {
            get { return string.IsNullOrEmpty(FilePath) ? "빈 문서 1.hwpx" : System.IO.Path.GetFileName(FilePath); }
        }

        public HwpPageSetup PageSetup { get; private set; }
        public List<HwpStyleDef> Styles { get; private set; }
        public List<StandaloneDocBlock> Blocks { get; private set; }
        public List<StandaloneFootnote> Footnotes { get; private set; }

        public string DocSummaryTitle { get; set; }
        public string DocSummarySubject { get; set; }
        public string DocSummaryAuthor { get; set; }
        public string DocSummaryKeywords { get; set; }

        public string SelectedText { get; set; }
        public int ActiveBlockIndex { get; set; }
        public int ActiveTableRow { get; set; }
        public int ActiveTableCol { get; set; }

        public event Action DocumentChanged;

        private readonly Dictionary<string, byte[]> _preservedHwpxEntries = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        private const int MaxUndoDepth = 50;
        private const string SnapshotDelim = "\n<!--__HWPAI_SNAP_SEP__-->\n";
        private readonly Stack<string> _undoStack = new Stack<string>();
        private readonly Stack<string> _redoStack = new Stack<string>();
        private bool _suppressUndoPush;

        static StandaloneHwpDocument()
        {
            try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { }
        }

        public StandaloneHwpDocument()
        {
            PageSetup = new HwpPageSetup();
            Styles = HwpStyleDef.CreateBuiltInStyles();
            Blocks = new List<StandaloneDocBlock>();
            Footnotes = new List<StandaloneFootnote>();
            DocSummaryAuthor = Environment.UserName ?? "사용자";
            ResetToNewDocument();
        }

        private string BuildFullUndoSnapshot()
        {
            string hdrXml;
            string secXml = BuildHwpxSection0AndHeaderXml(out hdrXml);
            return (hdrXml ?? "") + SnapshotDelim + (secXml ?? "");
        }

        private void RestoreFullUndoSnapshot(string snap)
        {
            if (string.IsNullOrEmpty(snap)) return;
            var backupBlocks = new List<StandaloneDocBlock>(Blocks);
            var backupNotes = new List<StandaloneFootnote>(Footnotes);
            try
            {
                Blocks.Clear();
                Footnotes.Clear();
                int sepIdx = snap.IndexOf(SnapshotDelim, StringComparison.Ordinal);
                if (sepIdx >= 0)
                {
                    string hdr = snap.Substring(0, sepIdx);
                    string sec = snap.Substring(sepIdx + SnapshotDelim.Length);
                    _loadedCharPrs.Clear();
                    _loadedParaPrs.Clear();
                    _loadedBorderFillBgs.Clear();
            _loadedBorderFills.Clear();
                    if (!string.IsNullOrEmpty(hdr)) ParseHwpxHeaderXml(hdr);
                    if (!string.IsNullOrEmpty(sec)) ParseHwpxSectionXml(sec);
                }
                else
                {
                    ParseHwpxSectionXml(snap);
                }
                if (Blocks.Count == 0) Blocks.Add(StandaloneDocBlock.CreateParagraph(""));
            }
            catch
            {
                Blocks.Clear();
                Blocks.AddRange(backupBlocks);
                Footnotes.Clear();
                Footnotes.AddRange(backupNotes);
                throw;
            }
        }

        private static void PushWithCap(Stack<string> stack, string item)
        {
            if (stack.Count >= MaxUndoDepth)
            {
                string[] arr = stack.ToArray(); // top-to-bottom
                stack.Clear();
                for (int i = Math.Min(arr.Length - 2, MaxUndoDepth - 2); i >= 0; i--)
                    stack.Push(arr[i]);
            }
            stack.Push(item);
        }

        public void PushUndoSnapshot()
        {
            if (_suppressUndoPush) return;
            try
            {
                string snap = BuildFullUndoSnapshot();
                if (_undoStack.Count == 0 || _undoStack.Peek() != snap)
                {
                    PushWithCap(_undoStack, snap);
                    _redoStack.Clear();
                }
            }
            catch { }
        }

        public bool Undo()
        {
            if (_undoStack.Count == 0) return false;
            try
            {
                _suppressUndoPush = true;
                string currentSnap = BuildFullUndoSnapshot();
                string prev = _undoStack.Pop();
                RestoreFullUndoSnapshot(prev);
                PushWithCap(_redoStack, currentSnap);
                NotifyChanged();
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                _suppressUndoPush = false;
            }
        }

        public bool Redo()
        {
            if (_redoStack.Count == 0) return false;
            try
            {
                _suppressUndoPush = true;
                string currentSnap = BuildFullUndoSnapshot();
                string next = _redoStack.Pop();
                RestoreFullUndoSnapshot(next);
                PushWithCap(_undoStack, currentSnap);
                NotifyChanged();
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                _suppressUndoPush = false;
            }
        }

        public void ResetToNewDocument(string initialText = "")
        {
            FilePath = null;
            _preservedHwpxEntries.Clear();
            ResetLosslessState();
            _undoStack.Clear();
            _redoStack.Clear();
            PageSetup.ResetToHwpDefault();
            Styles = HwpStyleDef.CreateBuiltInStyles();
            Blocks.Clear();
            Footnotes.Clear();
            ActiveBlockIndex = 0;
            ActiveTableRow = 0;
            ActiveTableCol = 0;

            if (!string.IsNullOrEmpty(initialText))
            {
                foreach (string line in initialText.Replace("\r\n", "\n").Split('\n'))
                {
                    Blocks.Add(StandaloneDocBlock.CreateParagraph(line));
                }
            }
            else
            {
                Blocks.Add(StandaloneDocBlock.CreateParagraph(""));
            }
            NotifyChanged();
        }

        public void ApplyDocumentTemplate(string templateKey)
        {
            PushUndoSnapshot();
            ResetLosslessState();
            Blocks.Clear();
            Footnotes.Clear();
            PageSetup.ResetToHwpDefault();
            string key = (templateKey ?? "official").ToLowerInvariant();

            if (key == "official" || key == "공문서")
            {
                PageSetup.ApplyMarginPreset("official");
                PageSetup.PageNumberPos = HwpPageNumberPosition.BottomCenter;
                PageSetup.PageNumberSideHyphen = true;

                var h1 = StandaloneDocBlock.CreateParagraph("행정기관명 / 기관 로고", true);
                h1.Alignment = "CENTER";
                h1.FontSizePt = 18.0;
                Blocks.Add(h1);

                var recv = StandaloneDocBlock.CreateParagraph("수신  내부결재");
                recv.FontSizePt = 11.0;
                Blocks.Add(recv);

                var title = StandaloneDocBlock.CreateParagraph("제목  2026년도 주요 업무 추진 계획 보고", true);
                title.FontSizePt = 13.0;
                Blocks.Add(title);

                Blocks.Add(StandaloneDocBlock.CreateParagraph("1. 관련 근거: 기획조정실-2026-0101호(2026. 10. 20.)"));
                Blocks.Add(StandaloneDocBlock.CreateParagraph("2. 위 호와 관련하여 세부 추진 계획 및 예산 편성 내역을 아래와 같이 보고합니다."));

                var tbl = StandaloneDocBlock.CreateTable(new List<string[]>
                {
                    new[] { "구분", "세부 사업명", "추진 일정", "소요 예산(천원)", "담당 부서" },
                    new[] { "1", "핵심 기술 고도화", "2026.10 ~ 2026.11", "45,000", "연구개발팀" },
                    new[] { "2", "시스템 통합 및 검증", "2026.11 ~ 2026.12", "30,000", "품질보증팀" },
                    new[] { "합계", "총 2개 과업", "-", "75,000", "-" }
                }, "official");
                tbl.TableCaption = "<표 1> 주요 세부 사업 및 소요 예산";
                Blocks.Add(tbl);

                Blocks.Add(StandaloneDocBlock.CreateParagraph("붙임  1. 세부 사업 추진 계획서 1부.  끝."));
            }
            else if (key == "report" || key == "보고서")
            {
                PageSetup.ApplyMarginPreset("report");
                PageSetup.HeaderText = "2026 연구개발 결과 보고서";
                PageSetup.PageNumberPos = HwpPageNumberPosition.BottomCenter;

                var t = StandaloneDocBlock.CreateParagraph("연구개발 최종 결과 보고서", true);
                t.Alignment = "CENTER";
                t.FontSizePt = 20.0;
                Blocks.Add(t);

                var s1 = StandaloneDocBlock.CreateParagraph("I. 연구 개요 및 목적", true);
                s1.ApplyStyleDef(Styles.FirstOrDefault(s => s.Name == "개요 1"));
                Blocks.Add(s1);
                Blocks.Add(StandaloneDocBlock.CreateParagraph("본 보고서는 차세대 독립 문서 엔진 아키텍처의 설계 및 성능 검증 결과를 기술한다."));

                var s2 = StandaloneDocBlock.CreateParagraph("II. 주요 성과 및 비교표", true);
                s2.ApplyStyleDef(Styles.FirstOrDefault(s => s.Name == "개요 1"));
                Blocks.Add(s2);

                var tbl = StandaloneDocBlock.CreateTable(new List<string[]>
                {
                    new[] { "평가 항목", "기존 방식", "개선 방식", "향상률" },
                    new[] { "초기 기동 시간", "3,200 ms", "180 ms", "94.3% 단축" },
                    new[] { "메모리 점유율", "420 MB", "48 MB", "88.5% 절감" }
                }, "blue");
                tbl.TableCaption = "<표 1> 아키텍처 개선 전후 성능 비교";
                Blocks.Add(tbl);

                AddFootnote("본 수치는 동일 하드웨어(Windows 11, 125% DPI) 환경에서 10회 반복 측정한 평균값임.", "FOOTNOTE");
            }
            else if (key == "minutes" || key == "회의록")
            {
                PageSetup.ApplyMarginPreset("default");
                PageSetup.PageNumberPos = HwpPageNumberPosition.BottomCenter;

                var t = StandaloneDocBlock.CreateParagraph("정기 추진위원회 회의록", true);
                t.Alignment = "CENTER";
                t.FontSizePt = 18.0;
                Blocks.Add(t);

                var infoTbl = StandaloneDocBlock.CreateTable(new List<string[]>
                {
                    new[] { "회의 일시", "2026년 10월 20일 (화) 14:00 ~ 16:00", "장소", "대회의실 (3층)" },
                    new[] { "참석 인원", "위원장 외 8명", "작성자", "간사" },
                    new[] { "회의 안건", "2026년 하반기 중점 과제 점검 및 의결", "비고", "정기회의" }
                }, "gray");
                Blocks.Add(infoTbl);

                Blocks.Add(StandaloneDocBlock.CreateParagraph("1. 주요 논의 사항", true));
                Blocks.Add(StandaloneDocBlock.CreateParagraph("가. 제1호 안건: 분과별 추진 실적 점검 및 보완 대책 논의"));
                Blocks.Add(StandaloneDocBlock.CreateParagraph("나. 제2호 안건: 차기 일정 및 예산 배분 확정"));
            }
            else if (key == "paper2col" || key == "학술논문")
            {
                PageSetup.ApplyMarginPreset("narrow");
                PageSetup.ColumnCount = 2;
                PageSetup.ColumnGapMm = 8.0;
                PageSetup.ColumnDivideLine = true;
                PageSetup.HeaderText = "한국컴퓨터정보학회 논문지 제31권 제10호";
                PageSetup.PageNumberPos = HwpPageNumberPosition.BottomCenter;

                var t = StandaloneDocBlock.CreateParagraph("클린룸 기반 독립 OWPML/HWP 5.0 문서 엔진 설계 및 구현", true);
                t.Alignment = "CENTER";
                t.FontSizePt = 15.0;
                Blocks.Add(t);

                Blocks.Add(StandaloneDocBlock.CreateParagraph("요약(Abstract): 본 논문에서는 상용 오피스 바이너리 의존성 없이 국가표준 HWPX(OWPML) 및 HWP 5.0 복합 문서를 완벽히 처리하는 독립 워드프로세서 엔진을 제안한다."));
                Blocks.Add(StandaloneDocBlock.CreateParagraph("1. 서론 (Introduction)", true));
                Blocks.Add(StandaloneDocBlock.CreateParagraph("전자문서 표준화와 경량 실행 환경의 중요성이 높아짐에 따라, 쪽 설정·다단·표 병합·각주 등 핵심 조판 기능을 내장한 독립 편집 시스템이 요구된다."));
                Blocks.Add(StandaloneDocBlock.CreateParagraph("2. 시스템 아키텍처 (Architecture)", true));
                Blocks.Add(StandaloneDocBlock.CreateParagraph("제안하는 시스템은 1/7200 인치 기반의 HWPUNIT 정밀 좌표계를 사용하며, 실시간 다단 레이아웃과 PDF 1.4 네이티브 출력을 지원한다."));
            }
            NotifyChanged();
        }

        public StandaloneFootnote AddFootnote(string text, string noteType = "FOOTNOTE", int ownerBlockIdx = -1)
        {
            PushUndoSnapshot();
            if (ownerBlockIdx < 0)
            {
                ownerBlockIdx = ActiveBlockIndex;
                if (ownerBlockIdx <= 0 || ownerBlockIdx >= Blocks.Count || Blocks[ownerBlockIdx].Kind != StandaloneBlockKind.Paragraph)
                {
                    for (int i = Blocks.Count - 1; i >= 0; i--)
                    {
                        if (Blocks[i].Kind == StandaloneBlockKind.Paragraph)
                        {
                            ownerBlockIdx = i;
                            break;
                        }
                    }
                }
            }
            var fn = new StandaloneFootnote
            {
                Number = Footnotes.Count + 1,
                NoteType = string.IsNullOrEmpty(noteType) ? "FOOTNOTE" : noteType.ToUpperInvariant(),
                Text = text ?? "",
                OwnerBlockIndex = Math.Max(0, ownerBlockIdx)
            };
            Footnotes.Add(fn);
            XmlAddFootnote(fn);
            NotifyChanged();
            return fn;
        }

        public void GetDocumentStatistics(out int charWithSpaces, out int charWithoutSpaces, out int wordCount, out int lineCount, out int paraCount, out int tableCount, out int pageEstimate, out double wongojiCount)
        {
            charWithSpaces = 0;
            charWithoutSpaces = 0;
            wordCount = 0;
            lineCount = 0;
            paraCount = 0;
            tableCount = 0;
            int manualPageBreaks = 0;

            foreach (var b in Blocks)
            {
                if (b.Kind == StandaloneBlockKind.PageBreak)
                {
                    manualPageBreaks++;
                    continue;
                }
                if (b.Kind == StandaloneBlockKind.Paragraph)
                {
                    paraCount++;
                    string t = b.Text ?? "";
                    charWithSpaces += t.Length;
                    charWithoutSpaces += t.Count(ch => !char.IsWhiteSpace(ch));
                    wordCount += Regex.Matches(t, @"\S+", RegexOptions.None, HwpSecurity.RegexTimeout).Count;
                    int lines = Math.Max(1, t.Split('\n').Length + (t.Length / 45));
                    lineCount += lines;
                    if (b.PageBreakBefore) manualPageBreaks++;
                }
                else if (b.Kind == StandaloneBlockKind.Table && b.Rows != null)
                {
                    tableCount++;
                    lineCount += b.Rows.Count * 2;
                    foreach (var r in b.Rows)
                    {
                        foreach (var c in r)
                        {
                            string ct = c ?? "";
                            charWithSpaces += ct.Length;
                            charWithoutSpaces += ct.Count(ch => !char.IsWhiteSpace(ch));
                            wordCount += Regex.Matches(ct, @"\S+", RegexOptions.None, HwpSecurity.RegexTimeout).Count;
                        }
                    }
                }
            }
            wongojiCount = Math.Round(charWithSpaces / 200.0, 1);
            int linesPerCol = Math.Max(15, (int)(PageSetup.ContentHeightMm / 6.5));
            int linesPerPage = linesPerCol * Math.Max(1, PageSetup.ColumnCount);
            pageEstimate = Math.Max(1, manualPageBreaks + (int)Math.Ceiling((double)Math.Max(1, lineCount) / linesPerPage));
        }

        public void NotifyChanged()
        {
            var handler = DocumentChanged;
            if (handler != null)
            {
                try { handler(); } catch { }
            }
        }

        private static string XmlEscape(string s)
        {
            return HwpxXmlHelpers.XmlEscape(s);
        }


        public void LoadFromFile(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                throw new FileNotFoundException("Document file not found: " + path, path);

            string ext = (System.IO.Path.GetExtension(path) ?? "").ToLowerInvariant();
            if (ext == ".pdf" || ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".bmp" || ext == ".gif")
                throw new NotSupportedException("PDF and image files are export-only. Open a source document (.hwpx, .hwp, .hml, .txt).");

            bool hasPriorState = !string.IsNullOrEmpty(FilePath) || _preservedHwpxEntries.Count > 0 || Footnotes.Count > 0 ||
                Blocks.Count > 1 || (Blocks.Count == 1 && (Blocks[0].Kind != StandaloneBlockKind.Paragraph || !string.IsNullOrEmpty(Blocks[0].Text)));
            string prevSnap = hasPriorState ? BuildFullUndoSnapshot() : null;
            string prevFilePath = FilePath;
            var prevPreserved = hasPriorState
                ? new Dictionary<string, byte[]>(_preservedHwpxEntries, StringComparer.OrdinalIgnoreCase)
                : null;

            try
            {
                _preservedHwpxEntries.Clear();
                ResetLosslessState();
                Blocks.Clear();
                Footnotes.Clear();
                PageSetup.ResetToHwpDefault();

                if (ext == ".hwpx")
                {
                    LoadHwpx(path);
                }
                else if (ext == ".hwp")
                {
                    LoadHwp5(path);
                }
                else if (ext == ".hml" || ext == ".xml")
                {
                    string hml = HwpSecurity.ReadFileTextWithLimit(path, HwpSecurity.MaxXmlBytes);
                    LoadHmlString(hml);
                }
                else
                {
                    string txt = HwpSecurity.ReadFileTextWithLimit(path, HwpSecurity.MaxXmlBytes, inspectXmlDeclaration: false);
                    foreach (string line in txt.Replace("\r\n", "\n").Split('\n'))
                        Blocks.Add(StandaloneDocBlock.CreateParagraph(line));
                }

                if (Blocks.Count == 0)
                {
                    Blocks.Add(StandaloneDocBlock.CreateParagraph(""));
                    BindFallbackEmptyParagraphIfNeeded();
                }

                _undoStack.Clear();
                _redoStack.Clear();
                FilePath = System.IO.Path.GetFullPath(path);
                NotifyChanged();
            }
            catch
            {
                _preservedHwpxEntries.Clear();
                if (prevPreserved != null)
                {
                    foreach (var kv in prevPreserved) _preservedHwpxEntries[kv.Key] = kv.Value;
                }
                if (prevSnap != null)
                {
                    try { RestoreFullUndoSnapshot(prevSnap); } catch { }
                }
                else
                {
                    ResetToNewDocument();
                }
                FilePath = prevFilePath;
                throw;
            }
        }

        public static readonly IReadOnlyList<string> SupportedDocumentExtensions = Array.AsReadOnly(new[] { ".hwpx", ".hwp", ".hml" });

        public static string ReadTextFileStrict(string path, string explicitEncoding = null, bool inspectXmlDeclaration = false)
        {
            return HwpSecurity.ReadFileTextWithLimit(path, HwpSecurity.MaxXmlBytes, inspectXmlDeclaration, explicitEncoding);
        }

        public static void ValidateTextEncoding(string encodingName)
        {
            HwpSecurity.ResolveEncodingStrict(encodingName);
        }

        public static bool IsSupportedDocumentExtension(string path)
        {
            string ext = (System.IO.Path.GetExtension(path ?? "") ?? "").ToLowerInvariant();
            return ext == ".hwpx" || ext == ".hwp" || ext == ".hml";
        }

        public void SaveToFile(string path)
        {
            SaveToFile(path, allowOverwrite: true);
        }

        public void SaveToFile(string path, bool allowOverwrite)
        {
            if (string.IsNullOrEmpty(path))
                throw new ArgumentException("Output file path is empty.");

            string fullPath = System.IO.Path.GetFullPath(path);
            string ext = (System.IO.Path.GetExtension(fullPath) ?? "").ToLowerInvariant();
            if (ext != ".hwpx" && ext != ".hwp" && ext != ".hml")
                throw new ArgumentException("Unsupported document extension '" + ext + "'. Supported formats: .hwpx, .hwp, .hml.");

            if (!allowOverwrite && AtomicFileCommit.PathEntryExists(fullPath))
                throw new HwpFileExistsException(fullPath);

            string dir = System.IO.Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            if (ext == ".hwpx")
            {
                SaveHwpx(fullPath, allowOverwrite);
                FilePath = fullPath;
            }
            else if (ext == ".hwp")
            {
                SaveHwp5(fullPath, allowOverwrite);
                FilePath = fullPath;
            }
            else
            {
                SaveHml(fullPath, allowOverwrite);
                FilePath = fullPath;
            }
        }

        private void SaveHml(string path, bool allowOverwrite)
        {
            EnsureNoContentLossForModelSave(".hml");
            AtomicFileCommit.WriteTextAtomically(path, BuildHml2XString(), new UTF8Encoding(false), allowOverwrite);
        }
    }
}
