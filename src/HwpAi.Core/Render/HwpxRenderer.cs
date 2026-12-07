using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using HwpAiAssistant.Layout;
using SkiaSharp;

namespace HwpAiAssistant.Render
{
    public sealed class RenderOptions
    {
        public int Dpi = 150;      // PNG only
        public int Page;           // 1-based page to write; 0 = every page
        public bool NoOverwrite;   // refuse if any actual output file already exists
    }

    /// <summary>An option that does not fit the document (for example a page number past the end).</summary>
    public sealed class RenderOptionException : Exception
    {
        public RenderOptionException(string message) : base(message) { }
    }

    /// <summary>An actual render output path already exists when NoOverwrite is set.</summary>
    public sealed class RenderFileExistsException : Exception
    {
        public string TargetPath { get; }
        public RenderFileExistsException(string targetPath, string message) : base(message)
        {
            TargetPath = targetPath;
        }
    }

    public sealed class RenderOutput
    {
        public int Pages;
        public List<int> WrittenPages = new List<int>();
        public List<string> Files = new List<string>();
        public List<string> Warnings = new List<string>();
    }

    /// <summary>
    /// Draws an .hwpx document to PDF or PNG without the desktop word processor.
    /// Pagination follows the same rules as <see cref="HwpxPageLayout"/>: the line layout the word processor
    /// stored in each paragraph (hp:linesegarray) is used where present, otherwise lines are measured with the
    /// embedded font advance tables. Glyphs are drawn at those measured positions, so line breaks do not depend on
    /// the font that happens to be installed; installed fonts are used by name, otherwise the bundled open fonts
    /// (Nanum Myeongjo for serif faces, Nanum Gothic for the rest).
    /// Units are HWPUNIT (1/7200 inch) until the canvas is scaled.
    /// </summary>
    public static partial class HwpxRenderer
    {

        public static RenderOutput Render(string hwpxPath, string outPath, RenderOptions opt)
        {
            if (opt == null) opt = new RenderOptions();
            string ext = (Path.GetExtension(outPath) ?? "").ToLowerInvariant();
            if (ext != ".pdf" && ext != ".png") throw new ArgumentException("Render output must end in .pdf or .png.");
            var doc = DocModel.Load(hwpxPath);
            var pages = new Flow(doc).Run();
            var output = new RenderOutput { Pages = pages.Count };
            if (pages.Count == 0) throw new InvalidDataException("The document has no pages to draw.");
            if (opt.Page > pages.Count) throw new RenderOptionException("Page " + opt.Page.ToString(CultureInfo.InvariantCulture) + " does not exist; the document has " + pages.Count.ToString(CultureInfo.InvariantCulture) + " page(s).");
            var selected = opt.Page > 0 ? new List<int> { opt.Page } : Enumerable.Range(1, pages.Count).ToList();
            string full = Path.GetFullPath(outPath);
            string dir = Path.GetDirectoryName(full);
            int digits = pages.Count.ToString(CultureInfo.InvariantCulture).Length;
            var targetFiles = new List<string>(ext == ".pdf" ? 1 : selected.Count);
            if (ext == ".pdf")
            {
                targetFiles.Add(full);
            }
            else
            {
                string stem = Path.GetFileNameWithoutExtension(full);
                foreach (int n in selected)
                {
                    string file = selected.Count == 1 ? full
                        : Path.Combine(dir ?? "", stem + "-" + n.ToString(CultureInfo.InvariantCulture).PadLeft(digits, '0') + ".png");
                    targetFiles.Add(file);
                }
            }
            if (opt.NoOverwrite)
            {
                foreach (string target in targetFiles)
                {
                    if (File.Exists(target) || Directory.Exists(target))
                        throw new RenderFileExistsException(target,
                            "The file already exists: " + target +
                            ". Ask the user before replacing it, then call again with overwrite=true, or choose a new file name.");
                }
            }
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var fonts = new FontSet();
            if (ext == ".pdf")
            {
                string tmp = full + ".tmp" + Guid.NewGuid().ToString("N");
                try
                {
                    using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        var meta = new SKDocumentPdfMetadata
                        {
                            Title = Path.GetFileNameWithoutExtension(hwpxPath),
                            Creator = "hwp-ai",
                            Producer = "hwp-ai",
                            RasterDpi = 300,
                            EncodingQuality = 92,
                        };
                        // PDF: embed only the glyphs that are drawn
                        foreach (int n in selected) Painter.Collect(pages[n - 1], fonts);
                        fonts.BuildSubsets();
                        using (var pdf = SKDocument.CreatePdf(fs, meta))
                        {
                            if (pdf == null)
                                throw new InvalidOperationException("Failed to create PDF document.");
                            foreach (int n in selected)
                            {
                                var pg = pages[n - 1];
                                var canvas = pdf.BeginPage(pg.Width / 100f, pg.Height / 100f);
                                if (canvas == null)
                                    throw new InvalidOperationException("Failed to begin PDF page.");
                                canvas.Scale(0.01f);
                                Painter.Paint(canvas, pg, fonts, doc);
                                pdf.EndPage();
                            }
                            pdf.Close();
                        }
                    }
                    AtomicFileCommit.Commit(tmp, full);
                }
                finally
                {
                    AtomicFileCommit.TryDeleteTemp(tmp);
                }
                output.Files.Add(full);
                output.WrittenPages.AddRange(selected);
            }
            else
            {
                int dpi = Math.Max(36, Math.Min(600, opt.Dpi));
                float s = dpi / 7200f;
                for (int idx = 0; idx < selected.Count; idx++)
                {
                    int n = selected[idx];
                    var pg = pages[n - 1];
                    int w = Math.Max(1, Math.Min(8192, (int)Math.Round(pg.Width * s)));
                    int h = Math.Max(1, Math.Min(8192, (int)Math.Round(pg.Height * s)));
                    string file = targetFiles[idx];
                    using (var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul)))
                    {
                        if (surface == null)
                            throw new InvalidOperationException("Failed to allocate rendering surface (" + w.ToString(CultureInfo.InvariantCulture) + "x" + h.ToString(CultureInfo.InvariantCulture) + ").");
                        var canvas = surface.Canvas;
                        canvas.Clear(SKColors.White);
                        canvas.Scale(s);
                        Painter.Paint(canvas, pg, fonts, doc);
                        canvas.Flush();
                        using (var img = surface.Snapshot())
                        using (var data = img != null ? img.Encode(SKEncodedImageFormat.Png, 100) : null)
                        {
                            if (data == null)
                                throw new InvalidOperationException("Failed to encode rendered page as PNG.");
                            string tmpPng = file + ".tmp." + Guid.NewGuid().ToString("N");
                            try
                            {
                                using (var fs = new FileStream(tmpPng, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                                    data.SaveTo(fs);
                                AtomicFileCommit.Commit(tmpPng, file);
                            }
                            finally
                            {
                                AtomicFileCommit.TryDeleteTemp(tmpPng);
                            }
                        }
                    }
                    output.Files.Add(file);
                    output.WrittenPages.Add(n);
                }
            }
            output.Warnings.AddRange(doc.Warnings.Summaries());
            output.Warnings.AddRange(fonts.Warnings());
            return output;
        }

        private struct StoredSeg
        {
            public int TextPos, VertPos, VertSize, TextHeight, Baseline, Spacing, HorzPos, HorzSize;
        }

        // Advance width in HWPUNIT; same rules as HwpxPageLayout (4-HWPUNIT grid, half-em spaces).
        private static int Advance(DocModel d, string text, CharStyle cs)
        {
            return Advance(d, DecodeFirstScalar(text), cs);
        }

        private static int Advance(DocModel d, char ch, CharStyle cs)
        {
            return Advance(d, char.IsSurrogate(ch) ? 0xFFFD : (int)ch, cs);
        }

        private static int Advance(DocModel d, int cp, CharStyle cs)
        {
            int lang = LangIndex(cp);
            string face = cs.Font[lang] ?? cs.Font[0];
            bool exact;
            return HwpxTextMeasure.Advance(face, cp, cs.Height, cs.Ratio[lang], cs.Spacing[lang], out exact);
        }
    }
}
