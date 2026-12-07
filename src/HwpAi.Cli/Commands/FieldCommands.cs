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
        private static int RunField(string[] args, bool jsonMode, bool forceMode)
        {
            if (args.Length < 2)
                return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai field <file> [options]");
            string file = args[1];
            string match = GetOpt(args, "--match");
            string name = GetOpt(args, "--name");
            if (string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(match))
                name = match.Trim().TrimStart('@').Trim('{', '}', '[', ']').Trim();
            if (string.IsNullOrEmpty(name))
                return Fail(jsonMode, CliErrorCodes.Usage, "Specify --name <field-name> or --match <placeholder>.");
            if (!string.IsNullOrEmpty(match) && (GetOpt(args, "--value") ?? "").Contains(match))
                return Fail(jsonMode, CliErrorCodes.Usage, "--value must not contain the --match placeholder text.");
            string direction = GetOpt(args, "--direction");
            if (string.IsNullOrEmpty(direction))
                return Fail(jsonMode, CliErrorCodes.Usage, "Missing required --direction <prompt> option. Write the prompt in the document's language.");
            string help = GetOpt(args, "--help-text") ?? "";
            string value = GetOpt(args, "--value") ?? "";
            bool all = HasFlag(args, "--all");
            int tblIdx = ParseIntOpt(args, "--table", -1);
            int rowIdx = ParseIntOpt(args, "--row", -1);
            int colIdx = ParseIntOpt(args, "--col", -1);
            int paraIdx = ParseIntOpt(args, "--paragraph", -1);

            var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
            doc.LoadFromFile(file);
            int added = 0;
            var paras = doc.Blocks.Where(b => b.Kind == StandaloneBlockKind.Paragraph).ToList();
            var tables = doc.Blocks.Where(b => b.Kind == StandaloneBlockKind.Table).ToList();

            // Place a click-here field inside a paragraph or cell text. When at < 0, append at the end and replace replaceLen chars.
            Func<string, List<StandaloneField>, int, int, string> place = (text, fields, at, replaceLen) =>
            {
                text = text ?? "";
                if (at < 0) at = text.Length;
                if (fields.Any(o => at < o.Start + o.Length && o.Start < at + Math.Max(1, replaceLen)))
                    throw new CliException(CliErrorCodes.FieldConflict, "Field position overlaps an existing field: " + name);
                var f = new StandaloneField { Name = name, Direction = direction, Help = help, Start = at, Length = replaceLen };
                fields.Add(f);
                added++;
                return StandaloneField.SetValue(text, fields, f, value);
            };

            if (tblIdx >= 0)
            {
                if (tblIdx >= tables.Count)
                    return Fail(jsonMode, CliErrorCodes.TableIndex, "Table index " + tblIdx + " is out of range (tables in document: " + tables.Count + ").");
                var t = tables[tblIdx];
                t.EnsureCellGrid();
                if (rowIdx < 0 || rowIdx >= t.CellGrid.Count || colIdx < 0 || colIdx >= t.CellGrid[rowIdx].Count || t.CellGrid[rowIdx][colIdx].IsMergedHidden)
                    return Fail(jsonMode, CliErrorCodes.CellIndex, "No visible cell at (--row " + rowIdx + ", --col " + colIdx + ") in table[" + tblIdx + "].");
                var cell = t.CellGrid[rowIdx][colIdx];
                string ct = cell.Text ?? "";
                int at = string.IsNullOrEmpty(match) ? 0 : ct.IndexOf(match, StringComparison.Ordinal);
                if (at < 0)
                    return Fail(jsonMode, CliErrorCodes.NoMatch, "Placeholder '" + match + "' was not found in cell (" + rowIdx + "," + colIdx + ").");
                if (string.IsNullOrEmpty(match)) { cell.Fields.Clear(); ct = ""; }
                cell.Text = place(ct, cell.Fields, at, string.IsNullOrEmpty(match) ? 0 : match.Length);
                doc.XmlPlaceFieldInCell(cell, match, name, direction, help, value);
                t.SyncRowsFromCellGrid();
            }
            else if (paraIdx >= 0 && string.IsNullOrEmpty(match))
            {
                if (paraIdx >= paras.Count)
                    return Fail(jsonMode, CliErrorCodes.ParagraphIndex, "Paragraph index " + paraIdx + " is out of range (paragraphs in document: " + paras.Count + ").");
                paras[paraIdx].Text = place(paras[paraIdx].Text, paras[paraIdx].Fields, -1, 0);
                paras[paraIdx].InlineRuns = new List<StandaloneInlineRun>();
                doc.XmlPlaceFieldInParagraph(paras[paraIdx], null, name, direction, help, value);
            }
            else if (!string.IsNullOrEmpty(match))
            {
                if (paraIdx >= paras.Count)
                    return Fail(jsonMode, CliErrorCodes.ParagraphIndex, "Paragraph index " + paraIdx + " is out of range (paragraphs in document: " + paras.Count + ").");
                bool done = false;
                for (int pi = 0; pi < paras.Count && !done; pi++)
                {
                    if (paraIdx >= 0 && pi != paraIdx) continue;
                    var p = paras[pi];
                    int at;
                    while (!done && (at = (p.Text ?? "").IndexOf(match, StringComparison.Ordinal)) >= 0)
                    {
                        p.Text = place(p.Text, p.Fields, at, match.Length);
                        p.InlineRuns = new List<StandaloneInlineRun>();
                        doc.XmlPlaceFieldInParagraph(p, match, name, direction, help, value);
                        if (!all) done = true;
                    }
                }
                if (paraIdx < 0)
                {
                    foreach (var t in tables)
                    {
                        if (done) break;
                        t.EnsureCellGrid();
                        foreach (var cell in t.CellGrid.SelectMany(r => r).Where(x => !x.IsMergedHidden))
                        {
                            if (done) break;
                            int at;
                            while (!done && (at = (cell.Text ?? "").IndexOf(match, StringComparison.Ordinal)) >= 0)
                            {
                                cell.Text = place(cell.Text, cell.Fields, at, match.Length);
                                doc.XmlPlaceFieldInCell(cell, match, name, direction, help, value);
                                if (!all) done = true;
                            }
                        }
                        t.SyncRowsFromCellGrid();
                    }
                }
                if (added == 0)
                    return Fail(jsonMode, CliErrorCodes.NoMatch, "Placeholder '" + match + "' was not found in the document.");
            }
            else
            {
                return Fail(jsonMode, CliErrorCodes.Usage, "Specify field target location using --match, --paragraph, or --table/--row/--col.");
            }
            doc.SaveToFile(file);
            string fullPath = Path.GetFullPath(file);
            if (jsonMode)
            {
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "{{\"ok\":true,\"command\":\"field\",\"file\":\"{0}\",\"name\":\"{1}\",\"direction\":\"{2}\",\"added\":{3}}}",
                    EscapeCliJson(fullPath), EscapeCliJson(name), EscapeCliJson(direction), added));
            }
            else
            {
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "[OK] Added {0} click-here field(s) '{1}' in {2}", added, name, fullPath));
            }
            return CliExitCodes.Ok;
        }

        private static int RunFields(string[] args, bool jsonMode, bool forceMode)
        {
            if (args.Length < 2)
                return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai fields <file>");
            string file = args[1];
            var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
            doc.LoadFromFile(file);
            var items = new List<string>();
            Action<string, string, StandaloneField> emit = (where, text, f) =>
            {
                text = text ?? "";
                int s = Math.Max(0, Math.Min(text.Length, f.Start));
                string val = text.Substring(s, Math.Max(0, Math.Min(text.Length - s, f.Length)));
                items.Add(string.Format(CultureInfo.InvariantCulture,
                    "{{\"name\":\"{0}\",\"value\":\"{1}\",\"direction\":\"{2}\",\"help\":\"{3}\",\"location\":\"{4}\"}}",
                    EscapeCliJson(f.Name), EscapeCliJson(val), EscapeCliJson(f.Direction), EscapeCliJson(f.Help), where));
            };
            int pIdx = 0, tIdx = 0;
            foreach (var b in doc.Blocks)
            {
                if (b.Kind == StandaloneBlockKind.Paragraph)
                {
                    foreach (var f in b.Fields) emit("paragraph " + pIdx, b.Text, f);
                    pIdx++;
                }
                else if (b.Kind == StandaloneBlockKind.Table)
                {
                    b.EnsureCellGrid();
                    for (int r = 0; r < b.CellGrid.Count; r++)
                        for (int c = 0; c < b.CellGrid[r].Count; c++)
                            foreach (var f in b.CellGrid[r][c].Fields) emit(string.Format(CultureInfo.InvariantCulture, "table {0} row {1} col {2}", tIdx, r, c), b.CellGrid[r][c].Text, f);
                    tIdx++;
                }
            }
            string fullPath = Path.GetFullPath(file);
            if (jsonMode)
            {
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "{{\"ok\":true,\"command\":\"fields\",\"file\":\"{0}\",\"count\":{1},\"fields\":[{2}]}}",
                    EscapeCliJson(fullPath), items.Count, string.Join(",", items.ToArray())));
            }
            else
            {
                Console.WriteLine("[" + string.Join(",\n ", items.ToArray()) + "]");
            }
            return CliExitCodes.Ok;
        }

        private static int RunFill(string[] args, bool jsonMode, bool forceMode)
        {
            if (args.Length < 2)
                return Fail(jsonMode, CliErrorCodes.Usage, "Missing <file> argument. Usage: hwp-ai fill <file> --set \"name=value\" [--from <values.txt>] [--out <out.hwpx>] [--no-overwrite] [--allow-missing]");
            string file = args[1];
            string outFile = GetOpt(args, "--out") ?? file;
            bool noOverwrite = HasFlag(args, "--no-overwrite");
            if (!StandaloneHwpDocument.IsSupportedDocumentExtension(outFile))
            {
                string badExt = Path.GetExtension(outFile) ?? "";
                return Fail(jsonMode, CliErrorCodes.InvalidOption,
                    "Unsupported document extension '" + badExt + "'. Supported formats: .hwpx, .hwp, .hml.");
            }
            var values = new List<KeyValuePair<string, string>>();
            var setSpecs = new List<string>(GetOpts(args, "--set"));
            string fromFile = GetOpt(args, "--from");
            string encodingOpt = GetOpt(args, "--encoding");
            bool hasEncodingFlag = HasFlag(args, "--encoding") || encodingOpt != null;
            if (hasEncodingFlag)
            {
                if (string.IsNullOrWhiteSpace(encodingOpt))
                    return Fail(jsonMode, CliErrorCodes.InvalidOption, "--encoding must specify a text encoding name (for example utf-8 or cp949).");
                try
                {
                    StandaloneHwpDocument.ValidateTextEncoding(encodingOpt);
                }
                catch (InvalidDataException ex)
                {
                    return Fail(jsonMode, CliErrorCodes.InvalidOption, ex.Message);
                }
            }
            if (!string.IsNullOrEmpty(fromFile))
            {
                if (!File.Exists(fromFile))
                    return Fail(jsonMode, CliErrorCodes.FileNotFound, "Values file not found: " + fromFile);
                string fromContent = StandaloneHwpDocument.ReadTextFileStrict(fromFile, encodingOpt, inspectXmlDeclaration: false);
                setSpecs.AddRange(fromContent.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n').Where(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith("#")));
            }
            foreach (string spec in setSpecs)
            {
                int eq = spec.IndexOf('=');
                if (eq <= 0)
                    return Fail(jsonMode, CliErrorCodes.Usage, "Invalid field assignment (expected 'name=value'): " + spec);
                values.Add(new KeyValuePair<string, string>(spec.Substring(0, eq).Trim(), spec.Substring(eq + 1).Replace("\\n", "\n")));
            }
            if (values.Count == 0)
                return Fail(jsonMode, CliErrorCodes.Usage, "Specify at least one --set \"name=value\" or --from <values.txt>.");

            string outFullPath = Path.GetFullPath(outFile);
            if (noOverwrite && HwpFileExistsException.PathEntryExists(outFullPath))
                return Fail(jsonMode, CliErrorCodes.FileExists, HwpFileExistsException.FormatDefaultMessage(outFullPath));

            var doc = new StandaloneHwpDocument { AllowContentLoss = forceMode };
            doc.LoadFromFile(file);
            var hit = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var kv in values) hit[kv.Key] = 0;
            foreach (var b in doc.Blocks)
            {
                if (b.Kind == StandaloneBlockKind.Paragraph)
                {
                    foreach (var f in b.Fields.ToList())
                        foreach (var kv in values.Where(v => v.Key == f.Name))
                        {
                            b.Text = StandaloneField.SetValue(b.Text, b.Fields, f, kv.Value.Replace("\n", " "));
                            b.InlineRuns = new List<StandaloneInlineRun>();
                            hit[kv.Key]++;
                        }
                }
                else if (b.Kind == StandaloneBlockKind.Table)
                {
                    b.EnsureCellGrid();
                    foreach (var cell in b.CellGrid.SelectMany(r => r))
                        foreach (var f in cell.Fields.ToList())
                            foreach (var kv in values.Where(v => v.Key == f.Name))
                            {
                                cell.Text = StandaloneField.SetValue(cell.Text, cell.Fields, f, kv.Value);
                                hit[kv.Key]++;
                            }
                    b.SyncRowsFromCellGrid();
                }
            }
            var missing = hit.Where(h => h.Value == 0).Select(h => h.Key).ToList();
            if (missing.Count > 0 && !HasFlag(args, "--allow-missing"))
            {
                return Fail(jsonMode, CliErrorCodes.FieldNotFound,
                    "Field(s) not found in document: " + string.Join(", ", missing.ToArray()) + " (pass --allow-missing to ignore).");
            }
            doc.XmlFillFields(values);
            doc.SaveToFile(outFile, allowOverwrite: !noOverwrite);
            string fullPath = Path.GetFullPath(file);
            int filledCount = hit.Values.Sum();
            if (jsonMode)
            {
                string missingJson = string.Join(",", missing.Select(m => "\"" + EscapeCliJson(m) + "\"").ToArray());
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "{{\"ok\":true,\"command\":\"fill\",\"file\":\"{0}\",\"out\":\"{1}\",\"filled\":{2},\"missing\":[{3}]}}",
                    EscapeCliJson(fullPath), EscapeCliJson(outFullPath), filledCount, missingJson));
            }
            else
            {
                foreach (string m in missing)
                    Console.Error.WriteLine("warning: field not found in document: " + m);
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "[OK] Filled {0} field(s) -> {1}", filledCount, outFullPath));
            }
            return CliExitCodes.Ok;
        }
    }
}
