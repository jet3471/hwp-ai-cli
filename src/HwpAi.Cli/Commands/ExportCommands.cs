using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace HwpAiAssistant
{
    public static partial class HwpStandaloneProgram
    {
        private static int RunExport(string[] args, bool jsonMode, bool forceMode)
        {
            if (args.Length < 2)
                return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai export <in.hwpx|.hwp|.hml> --out <out.hwpx|.hwp|.hml|.pdf|.png> [--page N] [--dpi N] [--no-overwrite]");
            string inFile = args[1];
            string outFile = GetOpt(args, "--out") ?? (args.Length >= 3 && !args[2].StartsWith("-") ? args[2] : null);
            if (string.IsNullOrEmpty(outFile))
                return Fail(jsonMode, CliErrorCodes.Usage, "Specify output file path with --out <out.hwpx|.hwp|.hml|.pdf|.png>.");
            bool noOverwrite = HasFlag(args, "--no-overwrite");
            string outExt = (Path.GetExtension(outFile) ?? "").ToLowerInvariant();
            if (outExt == ".pdf" || outExt == ".png")
                return ExportRendered(jsonMode, inFile, outFile, outExt, args, noOverwrite);
            // .txt is not an export format: the engine would write an .hwpx archive into it.
            if (outExt != ".hwpx" && outExt != ".hwp" && outExt != ".hml")
                return Fail(jsonMode, CliErrorCodes.InvalidOption, "Unsupported export extension '" + outExt + "' for '" + outFile + "'. Supported formats: .hwpx, .hwp, .hml, .pdf, .png.");
            string outFullPath = Path.GetFullPath(outFile);
            if (noOverwrite && HwpFileExistsException.PathEntryExists(outFullPath))
                return Fail(jsonMode, CliErrorCodes.FileExists, HwpFileExistsException.FormatDefaultMessage(outFullPath));
            var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
            doc.LoadFromFile(inFile);
            try
            {
                doc.SaveToFile(outFile, allowOverwrite: !noOverwrite);
            }
            catch (HwpFileExistsException fex)
            {
                return Fail(jsonMode, CliErrorCodes.FileExists, fex.Message);
            }
            string inFullPath = Path.GetFullPath(inFile);
            if (jsonMode)
            {
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "{{\"ok\":true,\"command\":\"export\",\"source\":\"{0}\",\"out\":\"{1}\",\"format\":\"{2}\"}}",
                    EscapeCliJson(inFullPath), EscapeCliJson(outFullPath), EscapeCliJson(outExt.TrimStart('.'))));
            }
            else
            {
                Console.WriteLine("[OK] Exported " + inFullPath + " -> " + outFullPath);
            }
            return CliExitCodes.Ok;
        }

        // export to .pdf or .png: draw the pages with the built-in renderer (no desktop word processor needed)
        private static int ExportRendered(bool jsonMode, string inFile, string outFile, string outExt, string[] args, bool noOverwrite)
        {
            if (!File.Exists(inFile))
                return Fail(jsonMode, CliErrorCodes.FileNotFound, "Document file not found: " + inFile);
            int page = 0, dpi = 150;
            string pageOpt = GetOpt(args, "--page"), dpiOpt = GetOpt(args, "--dpi");
            if (pageOpt != null && (!int.TryParse(pageOpt, NumberStyles.Integer, CultureInfo.InvariantCulture, out page) || page < 1))
                return Fail(jsonMode, CliErrorCodes.InvalidOption, "--page must be a page number (1 or more).");
            if (dpiOpt != null && (!int.TryParse(dpiOpt, NumberStyles.Integer, CultureInfo.InvariantCulture, out dpi) || dpi < 36 || dpi > 600))
                return Fail(jsonMode, CliErrorCodes.InvalidOption, "--dpi must be a number from 36 to 600.");
            string inExt = (Path.GetExtension(inFile) ?? "").ToLowerInvariant();
            if (inExt != ".hwpx" && inExt != ".hwp" && inExt != ".hml")
                return Fail(jsonMode, CliErrorCodes.Unsupported, "Drawing to " + outExt + " supports .hwpx, .hwp and .hml documents.");
            var warnings = new List<string>();
            string source = inFile, temp = null;
            try
            {
                if (inExt != ".hwpx")
                {
                    temp = Path.Combine(Path.GetTempPath(), "hwp-ai-render-" + Guid.NewGuid().ToString("N") + ".hwpx");
                    var conv = new StandaloneHwpDocument { AllowContentLoss = true };
                    conv.LoadFromFile(inFile);
                    conv.SaveToFile(temp);
                    StandaloneHwpDocument.TakeSaveWarnings();   // they describe the temporary copy, not the user's file
                    warnings.Add("W_RENDER_CONVERTED: " + inExt + " is drawn from a converted copy; formatting and objects the converter does not keep are simplified or missing. Convert to .hwpx first for the closest result.");
                    source = temp;
                }
                HwpAiAssistant.Render.RenderOutput r;
                try
                {
                    r = HwpAiAssistant.Render.HwpxRenderer.Render(source, outFile, new HwpAiAssistant.Render.RenderOptions { Dpi = dpi, Page = page, NoOverwrite = noOverwrite });
                }
                catch (HwpAiAssistant.Render.RenderFileExistsException fex)
                {
                    return Fail(jsonMode, CliErrorCodes.FileExists, fex.Message);
                }
                catch (HwpFileExistsException fex)
                {
                    return Fail(jsonMode, CliErrorCodes.FileExists, fex.Message);
                }
                catch (HwpAiAssistant.Render.RenderOptionException rex)
                {
                    return Fail(jsonMode, CliErrorCodes.InvalidOption, rex.Message);
                }
                warnings.AddRange(r.Warnings);
                foreach (var w in warnings) Console.Error.WriteLine("warning: " + w);
                string inFull = Path.GetFullPath(inFile);
                if (jsonMode)
                {
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "{{\"ok\":true,\"command\":\"export\",\"source\":\"{0}\",\"out\":\"{1}\",\"format\":\"{2}\",\"pages\":{3},\"writtenPages\":[{4}],\"files\":[{5}]{6}}}",
                        EscapeCliJson(inFull), EscapeCliJson(Path.GetFullPath(outFile)), outExt.TrimStart('.'), r.Pages,
                        string.Join(",", r.WrittenPages.Select(n => n.ToString(CultureInfo.InvariantCulture))),
                        string.Join(",", r.Files.Select(f => "\"" + EscapeCliJson(f) + "\"")),
                        outExt == ".png" ? ",\"dpi\":" + dpi.ToString(CultureInfo.InvariantCulture) : ""));
                }
                else
                {
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "[OK] Drew {0} of {1} page(s) from {2}", r.WrittenPages.Count, r.Pages, inFull));
                    foreach (var f in r.Files) Console.WriteLine("  -> " + f);
                }
                return CliExitCodes.Ok;
            }
            finally
            {
                if (temp != null && File.Exists(temp)) { try { File.Delete(temp); } catch (IOException) { } }
            }
        }
    }
}
