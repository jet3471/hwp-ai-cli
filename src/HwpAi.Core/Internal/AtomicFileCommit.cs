using System;
using System.IO;
using System.Text;

namespace HwpAiAssistant
{
    internal static class AtomicFileCommit
    {
        public static void Commit(string tempPath, string targetPath)
        {
            // On Windows, ReplaceFileW with a null backup path replaces atomically while preserving
            // target metadata without creating or deleting any user .bak file.
            // On POSIX systems, File.Move(..., overwrite: true) executes an atomic rename(2) directly.
            if (OperatingSystem.IsWindows() && File.Exists(targetPath))
            {
                try
                {
                    File.Replace(tempPath, targetPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                    return;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (PlatformNotSupportedException) { }
            }
            try
            {
                File.Move(tempPath, targetPath, overwrite: true);
            }
            catch (IOException)
            {
                File.Copy(tempPath, targetPath, overwrite: true);
                File.Delete(tempPath);
            }
        }

        public static void WriteTextAtomically(string targetPath, string content, Encoding encoding)
        {
            string tempPath = targetPath + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var sw = new StreamWriter(fs, encoding))
                {
                    sw.Write(content);
                }
                Commit(tempPath, targetPath);
            }
            finally
            {
                TryDeleteTemp(tempPath);
            }
        }

        public static void TryDeleteTemp(string tempPath)
        {
            if (string.IsNullOrEmpty(tempPath) || !File.Exists(tempPath)) return;
            try { File.Delete(tempPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
