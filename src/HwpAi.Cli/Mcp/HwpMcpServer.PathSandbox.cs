using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace HwpAiAssistant
{
    public static partial class HwpMcpServer
    {
        // Tools that write a new file do not replace an existing one unless the caller says so.
        private static void RefuseExisting(string path, bool overwrite)
        {
            if (overwrite) return;
            if (HwpFileExistsException.PathEntryExists(path))
                throw new McpToolException("E_FILE_EXISTS", "The file already exists: " + DisplayPath(path) +
                    ". Ask the user before replacing it, then call again with overwrite=true, or choose a new file name.");
        }

        // PNG export without page writes name-1.png, name-2.png, ... in the folder of out.
        // Refuse when one of those names already exists as a link (it would be written through).
        private static void RefuseLinkedPngSiblings(string outPath)
        {
            string dir = Path.GetDirectoryName(outPath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            string prefix = Path.GetFileNameWithoutExtension(outPath) + "-";
            StringComparison cmp = PathComparison();
            try
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(dir))
                {
                    string entryName = Path.GetFileName(entry);
                    if (!entryName.StartsWith(prefix, cmp) || !entryName.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) continue;
                    if (LinkTargetOf(entry) != null)
                        throw new PathScopeException("An existing page file is a link and would be written through: " + DisplayPath(entry));
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                throw new PathScopeException("Could not check the output folder for links: " + DisplayPath(dir));
            }
        }


        // The CLI turns the two characters \n into a line break; JSON callers send real newlines.
        private static string Multiline(string s)
        {
            return s == null ? null : s.Replace("\r\n", "\n").Replace("\n", "\\n");
        }

        // Sent as one word, --flag=value: a value such as "--force", "-h" or "--json" can then
        // never be read by the CLI as an option of its own.
        private static void AddOpt(List<string> argv, string flag, string value)
        {
            if (value == null) return;
            argv.Add(flag + "=" + value);
        }

        private static string OptStr(JsonObject a, string key)
        {
            JsonNode n = a[key];
            if (n == null) return null;
            if (n.GetValueKind() != JsonValueKind.String) throw new McpInvalidParamsException(key + " must be a string.");
            return (string)n;
        }

        // Splits a command line into words. Double and single quotes group words;
        // a backslash is kept as is (Windows paths), except \" inside double quotes.
        private static List<string> SplitCommandLine(string line)
        {
            var words = new List<string>();
            var cur = new StringBuilder();
            bool inWord = false;
            char quote = '\0';
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (quote != '\0')
                {
                    if (c == quote) { quote = '\0'; continue; }
                    if (quote == '"' && c == '\\' && i + 1 < line.Length && line[i + 1] == '"') { cur.Append('"'); i++; continue; }
                    cur.Append(c);
                    continue;
                }
                if (c == '"' || c == '\'') { quote = c; inWord = true; continue; }
                if (char.IsWhiteSpace(c))
                {
                    if (inWord) { words.Add(cur.ToString()); cur.Clear(); inWord = false; }
                    continue;
                }
                cur.Append(c);
                inWord = true;
            }
            if (inWord) words.Add(cur.ToString());
            return words;
        }

        private static string ReqStr(JsonObject a, string key)
        {
            string s = OptStr(a, key);
            if (s == null) throw new McpInvalidParamsException("Missing required argument: " + key);
            return s;
        }

        private static bool OptBool(JsonObject a, string key)
        {
            JsonNode n = a[key];
            if (n == null) return false;
            JsonValueKind k = n.GetValueKind();
            if (k == JsonValueKind.True) return true;
            if (k == JsonValueKind.False) return false;
            throw new McpInvalidParamsException(key + " must be a boolean.");
        }

        private static string ReqPath(JsonObject a, string key, string[] allowedExt)
        {
            return ScopedPath(ReqStr(a, key), key, allowedExt);
        }

        private static string OptPath(JsonObject a, string key, string[] allowedExt)
        {
            string s = OptStr(a, key);
            return s == null ? null : ScopedPath(s, key, allowedExt);
        }

        // Windows and macOS (default APFS) compare paths ignoring case; Linux does not.
        private static StringComparison PathComparison()
        {
            return OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        }

        // macOS hands out decomposed (NFD) Korean names; compare in composed form (NFC).
        private static string ForCompare(string path)
        {
            return OperatingSystem.IsMacOS() ? path.Normalize(NormalizationForm.FormC) : path;
        }

        private static string WithSeparator(string dir)
        {
            return dir.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal) ? dir : dir + Path.DirectorySeparatorChar;
        }

        private static bool IsUnderRoot(string path)
        {
            return ForCompare(path).StartsWith(ForCompare(WithSeparator(_root)), PathComparison());
        }

        // Paths shown to the model are relative to the root when they are inside it.
        private static string DisplayPath(string path)
        {
            if (_root != null && path != null && IsUnderRoot(path)) return Path.GetRelativePath(_root, path);
            return path;
        }

        // CON, PRN, AUX, NUL, COM0-9 and LPT0-9 open devices on Windows, with or without an extension.
        private static bool IsWindowsDeviceName(string segment)
        {
            string stem = segment.TrimEnd(' ', '.');
            int dot = stem.IndexOf('.');
            if (dot >= 0) stem = stem.Substring(0, dot);
            stem = stem.TrimEnd(' ').ToUpperInvariant();
            if (stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL") return true;
            return stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                && (char.IsDigit(stem[3]) || stem[3] == '¹' || stem[3] == '²' || stem[3] == '³');
        }

        // With a root, every path must resolve inside it, after every link (also a dangling one)
        // is followed. Without a root, paths are passed through as absolute paths (relative ones
        // resolve against the server's folder). allowedExt null means any extension.
        private static string ScopedPath(string path, string what, string[] allowedExt)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new McpInvalidParamsException(what + " must not be empty.");
            if (path.StartsWith("-", StringComparison.Ordinal)) throw new McpInvalidParamsException(what + " must be a file path, not an option: " + path);
            // C:file (drive-relative) and \file (current-drive-relative) depend on hidden process state.
            if (Path.IsPathRooted(path) && !Path.IsPathFullyQualified(path))
                throw new PathScopeException(what + " must be a full path or a path relative to the root folder: " + path);

            string full = _root == null ? Path.GetFullPath(path) : Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(_root, path));
            if (!Path.IsPathFullyQualified(full))
                throw new PathScopeException(what + " must be a full path or a path relative to the root folder: " + path);

            if (OperatingSystem.IsWindows())
            {
                string pathRoot = Path.GetPathRoot(full) ?? "";
                string below = full.Substring(pathRoot.Length);
                // A colon after the drive part names an NTFS alternate data stream (doc.hwpx:hidden).
                if (below.IndexOf(':') >= 0)
                    throw new McpToolException("E_INVALID_OPTION", what + " must not contain ':' after the drive: " + path);
                foreach (string segment in below.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
                    if (IsWindowsDeviceName(segment))
                        throw new McpToolException("E_INVALID_OPTION", what + " uses a reserved device name (" + segment + "): " + path);
            }

            string result = full;
            if (_root != null)
            {
                if (HasLinkOutsideRoot(full, out string canonical))
                {
                    if (canonical == null)
                        throw new PathScopeException("Path could not be checked for links (too many links or no access): " + path);
                    if (IsUnderRoot(full))
                        throw new PathScopeException("Path goes through a link that leaves the root folder: " + path);
                    throw new PathScopeException("Path is outside the root folder " + _root + ": " + path);
                }
                // The child gets the resolved path, so it opens exactly what was checked.
                result = canonical;
            }

            if (allowedExt != null)
            {
                // Both the given name and the file a link resolves to must be a document.
                foreach (string candidate in new[] { full, result })
                {
                    string ext = (Path.GetExtension(candidate) ?? "").ToLowerInvariant();
                    if (!allowedExt.Contains(ext))
                        throw new McpToolException("E_INVALID_OPTION", what + " must end in " + string.Join(", ", allowedExt) + ": " + path);
                }
            }
            return result;
        }

        // True when the path, with every symbolic link and junction resolved (parent folders,
        // the final name, and dangling links included), is not inside the root. canonical
        // receives the resolved path, or null when it could not be resolved.
        private static bool HasLinkOutsideRoot(string full, out string canonical)
        {
            try
            {
                canonical = CanonicalPath(full, _root);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            {
                canonical = null;
            }
            return canonical == null || !IsUnderRoot(canonical);
        }

        // The link target of path (also of a dangling link), or null when path is not a link or does not exist.
        private static string LinkTargetOf(string path)
        {
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : (FileSystemInfo)new FileInfo(path);
            try
            {
                return info.LinkTarget;
            }
            catch (Exception ex) when (ex is FileNotFoundException || ex is DirectoryNotFoundException)
            {
                return null;
            }
        }

        // Resolves every link in the path from left to right with the managed file system API, so it
        // works the same on Linux, macOS and Windows. Each link target is resolved again (a link inside
        // a link target is followed too). knownPrefix, when the path starts with it, is a folder that is
        // already resolved and is not walked again. Returns null after MaxLinkHops links (a loop).
        private static string CanonicalPath(string path, string knownPrefix)
        {
            char[] seps = { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };
            // On macOS everything is kept in NFC; APFS and HFS+ open a file by either form.
            string full = ForCompare(Path.GetFullPath(path));
            string prefix = knownPrefix == null ? null : ForCompare(knownPrefix);
            string current;
            List<string> rest;
            if (prefix != null && full.StartsWith(WithSeparator(prefix), PathComparison()))
            {
                current = prefix;
                rest = full.Substring(WithSeparator(prefix).Length).Split(seps, StringSplitOptions.RemoveEmptyEntries).ToList();
            }
            else
            {
                current = Path.GetPathRoot(full);
                rest = full.Substring(current.Length).Split(seps, StringSplitOptions.RemoveEmptyEntries).ToList();
            }
            int hops = 0;
            for (int i = 0; i < rest.Count; i++)
            {
                string next = Path.Combine(current, rest[i]);
                string target = LinkTargetOf(next);
                if (target == null)
                {
                    current = next;
                    continue;
                }
                if (++hops > MaxLinkHops) return null;
                string resolved = ForCompare(Path.GetFullPath(Path.IsPathRooted(target) ? target : Path.Combine(current, target)));
                List<string> remaining = rest.Skip(i + 1).ToList();
                current = Path.GetPathRoot(resolved);
                rest = resolved.Substring(current.Length).Split(seps, StringSplitOptions.RemoveEmptyEntries).Concat(remaining).ToList();
                i = -1;
            }
            return current;
        }
    }
}
