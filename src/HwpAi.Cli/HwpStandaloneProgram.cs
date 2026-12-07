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
        private static void ConfigureConsoleUtf8Safe()
        {
            try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { }
            try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }
            try { Console.InputEncoding = Encoding.UTF8; } catch { }
            try
            {
                var stdOut = Console.OpenStandardOutput();
                if (stdOut != null && stdOut != Stream.Null)
                    Console.SetOut(new StreamWriter(stdOut, new UTF8Encoding(false)) { AutoFlush = true });
                var stdErr = Console.OpenStandardError();
                if (stdErr != null && stdErr != Stream.Null)
                    Console.SetError(new StreamWriter(stdErr, new UTF8Encoding(false)) { AutoFlush = true });
            }
            catch { }
        }

        public static int Main(string[] args)
        {
            ConfigureConsoleUtf8Safe();
            if (args != null && args.Length > 0 && args[0] != null && args[0].Equals("mcp", StringComparison.OrdinalIgnoreCase))
                return HwpMcpServer.Run(args.Skip(1).ToArray());
            if (args != null && args.Length > 0 && args[0] != null && args[0].Equals("setup", StringComparison.OrdinalIgnoreCase))
                return HwpSetup.Run(args.Skip(1).ToArray(), false);
            // Opened by double-click (no shell, no agent): run the setup wizard instead of printing help.
            if ((args == null || args.Length == 0) && HwpSetup.StartedByDoubleClick())
                return HwpSetup.Run(new string[0], true);
            bool jsonMode = false;
            string[] cleanArgs = StripJsonFlag(args ?? new string[0], out jsonMode);

            if (cleanArgs.Length == 0)
            {
                PrintCliHelp(null, jsonMode);
                return CliExitCodes.Ok;
            }

            string first = cleanArgs[0].Trim();
            string[] cliArgs = (first.Equals("cli", StringComparison.OrdinalIgnoreCase) || first.Equals("--cli", StringComparison.OrdinalIgnoreCase))
                ? cleanArgs.Skip(1).ToArray()
                : cleanArgs;
            int exitCode = RunCli(cliArgs, jsonMode);
            // Save warnings go to stderr in both modes so the single JSON line on stdout stays unchanged.
            foreach (string warning in StandaloneHwpDocument.TakeSaveWarnings())
                Console.Error.WriteLine("warning: " + warning);
            return exitCode;
        }


        private static int Fail(bool jsonMode, string code, string message)
        {
            int exitCode = CliErrorCodes.GetExitCode(code);
            if (jsonMode)
            {
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "{{\"ok\":false,\"error\":{{\"code\":\"{0}\",\"message\":\"{1}\"}}}}",
                    EscapeCliJson(code), EscapeCliJson(message)));
            }
            else
            {
                Console.Error.WriteLine("error: " + code + ": " + message);
            }
            return exitCode;
        }

        private static int RunCli(string[] args, bool jsonMode)
        {
            if (args == null || args.Length == 0 || IsCliHelpFlag(args[0]) || args[0].Equals("help", StringComparison.OrdinalIgnoreCase))
            {
                string topic = (args != null && args.Length >= 2) ? args[1].ToLowerInvariant() : null;
                PrintCliHelp(topic, jsonMode);
                return CliExitCodes.Ok;
            }

            string cmd = args[0].ToLowerInvariant();
            if (!KnownCliSubcommands.Contains(cmd))
            {
                return Fail(jsonMode, CliErrorCodes.Usage, "Unknown command '" + cmd + "'. Run 'hwp-ai help' for available commands.");
            }

            if (cmd == "sign" || cmd == "sign-stamp" || cmd == "sign-request" || cmd == "request-sign" || cmd == "ask")
            {
                return Fail(jsonMode, CliErrorCodes.Unsupported, "Command '" + cmd + "' is not supported in the CLI.");
            }

            bool[] isValue = ValuePositions(args, 0);
            for (int i = 1; i < args.Length; i++)
            {
                if (!isValue[i] && IsCliHelpFlag(args[i]))
                {
                    PrintCliHelp(cmd, jsonMode);
                    return CliExitCodes.Ok;
                }
            }

            bool forceMode = HasFlag(args, "--force");
            if (args.Length >= 2 && args[1].StartsWith("-"))
            {
                return Fail(jsonMode, CliErrorCodes.Usage, "File path must immediately follow the command. Example: hwp-ai " + cmd + " <file> [options]");
            }
            if (args.Length >= 2 && WriteInPlaceCommands.Contains(cmd) && !StandaloneHwpDocument.IsSupportedDocumentExtension(args[1]))
            {
                string badExt = Path.GetExtension(args[1]) ?? "";
                return Fail(jsonMode, CliErrorCodes.InvalidOption,
                    "Unsupported document extension '" + badExt + "'. Supported formats: .hwpx, .hwp, .hml.");
            }

            try
            {
                switch (cmd)
                {
                    case "create":        return RunCreate(args, jsonMode, forceMode);
                    case "template":      return RunTemplate(args, jsonMode, forceMode);
                    case "page-setup":    return RunPageSetup(args, jsonMode, forceMode);
                    case "columns":       return RunColumns(args, jsonMode, forceMode);
                    case "header-footer": return RunHeaderFooter(args, jsonMode, forceMode);
                    case "page-border":   return RunPageBorder(args, jsonMode, forceMode);
                    case "format":        return RunFormat(args, jsonMode, forceMode);
                    case "merge-cells":   return RunMergeCells(args, jsonMode, forceMode);
                    case "split-cell":    return RunSplitCell(args, jsonMode, forceMode);
                    case "style-table":   return RunStyleTable(args, jsonMode, forceMode);
                    case "footnote":      return RunFootnote(args, jsonMode, forceMode);
                    case "layout":        return RunLayout(args, jsonMode, forceMode);
                    case "stats":         return RunStats(args, jsonMode, forceMode);
                    case "read":          return RunRead(args, jsonMode, forceMode);
                    case "insert-text":   return RunInsertText(args, jsonMode, forceMode);
                    case "replace":       return RunReplace(args, jsonMode, forceMode);
                    case "sign-image":    return RunSignImage(args, jsonMode, forceMode);
                    case "set-table":     return RunSetTable(args, jsonMode, forceMode);
                    case "field":         return RunField(args, jsonMode, forceMode);
                    case "fields":        return RunFields(args, jsonMode, forceMode);
                    case "fill":          return RunFill(args, jsonMode, forceMode);
                    case "cell":          return RunCell(args, jsonMode, forceMode);
                    case "table-layout":  return RunTableLayout(args, jsonMode, forceMode);
                    case "export":        return RunExport(args, jsonMode, forceMode);
                    default:
                        return Fail(jsonMode, CliErrorCodes.Usage, "Unknown command '" + cmd + "'. Run 'hwp-ai help' for available commands.");
                }
            }
            catch (CliException cex)
            {
                return Fail(jsonMode, cex.Code, cex.Message);
            }
            catch (HwpContentLossException cle)
            {
                return Fail(jsonMode, CliErrorCodes.ContentLoss, cle.Message);
            }
            catch (FileNotFoundException fnf)
            {
                return Fail(jsonMode, CliErrorCodes.FileNotFound, fnf.Message);
            }
            catch (DirectoryNotFoundException dnf)
            {
                return Fail(jsonMode, CliErrorCodes.FileNotFound, dnf.Message);
            }
            catch (HwpFileExistsException fex)
            {
                return Fail(jsonMode, CliErrorCodes.FileExists, fex.Message);
            }
            catch (NotSupportedException nse)
            {
                return Fail(jsonMode, CliErrorCodes.Unsupported, nse.Message);
            }
            catch (InvalidDataException ide)
            {
                return Fail(jsonMode, CliErrorCodes.InvalidDocument, ide.Message);
            }
            catch (UnauthorizedAccessException uae)
            {
                return Fail(jsonMode, CliErrorCodes.IoError, uae.Message);
            }
            catch (IOException ioe)
            {
                return Fail(jsonMode, CliErrorCodes.IoError, ioe.Message);
            }
            catch (System.Xml.XmlException xe)
            {
                return Fail(jsonMode, CliErrorCodes.InvalidDocument, xe.Message);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is FormatException || ex is OverflowException)
            {
                if (Environment.GetEnvironmentVariable("HWPAI_DEBUG") == "1") Console.Error.WriteLine(ex.ToString());
                return Fail(jsonMode, CliErrorCodes.InvalidOption, ex.Message);
            }
            catch (Exception ex)
            {
                // Not a usage error: an unexpected failure while reading, editing or writing the document.
                if (Environment.GetEnvironmentVariable("HWPAI_DEBUG") == "1") Console.Error.WriteLine(ex.ToString());
                return Fail(jsonMode, CliErrorCodes.IoError, "Unexpected error (" + ex.GetType().Name + "): " + ex.Message);
            }
        }
    }
}
