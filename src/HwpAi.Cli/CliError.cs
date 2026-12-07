using System;

namespace HwpAiAssistant
{
    public static class CliExitCodes
    {
        public const int Ok = 0;
        public const int Usage = 1;
        public const int Unsupported = 2;
        public const int FileError = 3;
        public const int TargetError = 4;
    }

    public static class CliErrorCodes
    {
        // Exit code 1: command-line usage and option validation errors
        public const string Usage = "E_USAGE";
        public const string InvalidOption = "E_INVALID_OPTION";

        // Exit code 2: unsupported commands or file formats
        public const string Unsupported = "E_UNSUPPORTED";

        // Exit code 3: file system and document format errors
        public const string FileNotFound = "E_FILE_NOT_FOUND";
        public const string FileExists = "E_FILE_EXISTS";
        public const string InvalidDocument = "E_INVALID_DOCUMENT";
        public const string IoError = "E_IO";

        // Exit code 4: target element lookup or document edit constraint errors
        public const string NoMatch = "E_NO_MATCH";
        public const string FieldNotFound = "E_FIELD_NOT_FOUND";
        public const string FieldConflict = "E_FIELD_CONFLICT";
        public const string TableIndex = "E_TABLE_INDEX";
        public const string CellIndex = "E_CELL_INDEX";
        public const string ParagraphIndex = "E_PARAGRAPH_INDEX";
        public const string ContentLoss = "E_CONTENT_LOSS";

        public static int GetExitCode(string code)
        {
            switch (code)
            {
                case Unsupported:
                    return CliExitCodes.Unsupported;
                case FileNotFound:
                case FileExists:
                case InvalidDocument:
                case IoError:
                    return CliExitCodes.FileError;
                case NoMatch:
                case FieldNotFound:
                case FieldConflict:
                case TableIndex:
                case CellIndex:
                case ParagraphIndex:
                case ContentLoss:
                    return CliExitCodes.TargetError;
                default:
                    return CliExitCodes.Usage;
            }
        }
    }

    public sealed class CliException : Exception
    {
        public string Code { get; private set; }

        public CliException(string code, string message)
            : base(message)
        {
            Code = code;
        }
    }
}
