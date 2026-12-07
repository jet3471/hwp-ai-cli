using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace HwpAiAssistant
{
    public sealed class HwpFileExistsException : IOException
    {
        public string TargetPath { get; }

        public HwpFileExistsException(string targetPath, string message = null, Exception innerException = null)
            : base(message ?? FormatDefaultMessage(targetPath), innerException)
        {
            TargetPath = targetPath;
        }

        public static string FormatDefaultMessage(string targetPath)
        {
            return "The file already exists: " + targetPath +
                ". Ask the user before replacing it, then call again with overwrite=true, or choose a new file name.";
        }

        public static bool PathEntryExists(string path)
        {
            return AtomicFileCommit.PathEntryExists(path);
        }
    }

    internal static class AtomicFileCommit
    {
        // Win32 HRESULTs (0x80070000 | Win32Error)
        private const int Win32HrNotSameDevice = unchecked((int)0x80070011); // ERROR_NOT_SAME_DEVICE (17)
        private const int Win32HrFileExists = unchecked((int)0x80070050);    // ERROR_FILE_EXISTS (80)
        private const int Win32HrAlreadyExists = unchecked((int)0x800700B7); // ERROR_ALREADY_EXISTS (183)

        // POSIX errno values shared across Linux, macOS, and BSD
        private const int PosixEperm = 1;
        private const int PosixEnoent = 2;
        private const int PosixEacces = 13;
        private const int PosixEexist = 17;
        private const int PosixExdev = 18;
        private const int PosixEinval = 22;
        private const int PosixEmlink = 31;

        // OS-specific POSIX errno values for filesystems without hard-link support
        private const int LinuxEnosys = 38;
        private const int LinuxEopnotsupp = 95;
        private const int DarwinBsdEnotsup = 45;
        private const int DarwinBsdEnosys = 78;
        private const int DarwinEopnotsupp = 102;

        // CoreCLR resolves "libc" to libc on Linux and libSystem.dylib on macOS.
        [DllImport("libc", EntryPoint = "link", SetLastError = true)]
        private static extern int PosixLink(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string oldPath,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string newPath);

        public static void Commit(string tempPath, string targetPath, bool allowOverwrite = true)
        {
            if (string.IsNullOrEmpty(tempPath))
                throw new ArgumentException("Temporary file path is empty.", nameof(tempPath));
            if (string.IsNullOrEmpty(targetPath))
                throw new ArgumentException("Target file path is empty.", nameof(targetPath));

            string fullTemp = Path.GetFullPath(tempPath);
            string fullTarget = Path.GetFullPath(targetPath);

            if (!allowOverwrite && PathEntryExists(fullTarget))
                throw new HwpFileExistsException(fullTarget);

            string stagedTemp = null;
            string sourcePath = fullTemp;
            try
            {
                // Stage into the target directory whenever tempPath lives elsewhere so the final commit
                // always runs on the target volume/directory and never copies directly over targetPath.
                if (!IsSameDirectory(fullTemp, fullTarget))
                {
                    stagedTemp = StageToSameDirectory(fullTemp, fullTarget);
                    sourcePath = stagedTemp;
                }

                if (allowOverwrite)
                    CommitOverwrite(sourcePath, fullTarget, alreadyStaged: stagedTemp != null);
                else
                    CommitNoOverwrite(sourcePath, fullTarget);
            }
            finally
            {
                if (stagedTemp != null)
                    TryDeleteTemp(stagedTemp);
            }

            if (stagedTemp != null)
                TryDeleteTemp(fullTemp);
        }

        private static void CommitOverwrite(string sourcePath, string fullTarget, bool alreadyStaged)
        {
            // On Windows, ReplaceFileW with a null backup path replaces atomically while preserving
            // target metadata without creating or deleting any user .bak file.
            // On POSIX systems, File.Move(..., overwrite: true) executes an atomic rename(2) directly.
            // Never fall back to File.Copy(tempPath, targetPath, overwrite: true), which truncates
            // targetPath in place and can corrupt an existing file if the copy fails mid-way.
            if (OperatingSystem.IsWindows())
            {
                if (File.Exists(fullTarget))
                {
                    try
                    {
                        File.Replace(sourcePath, fullTarget, destinationBackupFileName: null, ignoreMetadataErrors: true);
                        return;
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    catch (PlatformNotSupportedException) { }
                }
                File.Move(sourcePath, fullTarget, overwrite: true);
                return;
            }

            try
            {
                File.Move(sourcePath, fullTarget, overwrite: true);
            }
            catch (IOException ex) when (!alreadyStaged && IsCrossDeviceException(ex))
            {
                string retryStage = StageToSameDirectory(sourcePath, fullTarget);
                try
                {
                    File.Move(retryStage, fullTarget, overwrite: true);
                }
                finally
                {
                    TryDeleteTemp(retryStage);
                }
                TryDeleteTemp(sourcePath);
            }
        }

        private static void CommitNoOverwrite(string sourcePath, string fullTarget)
        {
            if (OperatingSystem.IsWindows())
            {
                CommitNoOverwriteWindows(sourcePath, fullTarget);
                return;
            }
            CommitNoOverwritePosix(sourcePath, fullTarget);
        }

        private static void CommitNoOverwriteWindows(string sourcePath, string fullTarget)
        {
            try
            {
                // Same-directory MoveFileExW without MOVEFILE_REPLACE_EXISTING fails atomically
                // in the kernel if fullTarget already exists.
                File.Move(sourcePath, fullTarget, overwrite: false);
            }
            catch (IOException ex) when (IsAlreadyExistsHResult(ex.HResult) || PathEntryExists(fullTarget))
            {
                throw new HwpFileExistsException(fullTarget, innerException: ex);
            }
            catch (UnauthorizedAccessException ex) when (PathEntryExists(fullTarget))
            {
                throw new HwpFileExistsException(fullTarget, innerException: ex);
            }
        }

        private static void CommitNoOverwritePosix(string sourcePath, string fullTarget)
        {
            // .NET's File.Move(..., overwrite: false) on Unix checks lstat then calls rename(2),
            // which still has a TOCTOU race window. POSIX link(2) fails atomically with EEXIST
            // without ever overwriting an existing file, directory, or symlink.
            int rc;
            int errno;
            try
            {
                rc = PosixLink(sourcePath, fullTarget);
                errno = rc == 0 ? 0 : Marshal.GetLastPInvokeError();
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException)
            {
                CopyNoOverwriteFallback(sourcePath, fullTarget);
                return;
            }

            if (rc == 0)
            {
                TryDeleteTemp(sourcePath);
                return;
            }

            if (errno == PosixEexist || PathEntryExists(fullTarget))
                throw new HwpFileExistsException(fullTarget);

            if (ShouldFallbackFromPosixLink(errno))
            {
                CopyNoOverwriteFallback(sourcePath, fullTarget);
                return;
            }

            throw CreatePosixIoException(errno, fullTarget);
        }

        private static void CopyNoOverwriteFallback(string sourcePath, string targetPath)
        {
            // Atomic O_CREAT | O_EXCL fallback for filesystems that do not support hard links.
            using (var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                bool created = false;
                try
                {
                    using (var dst = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        created = true;
                        src.CopyTo(dst);
                    }
                }
                catch (IOException ex) when (!created && (IsAlreadyExistsHResult(ex.HResult) || PathEntryExists(targetPath)))
                {
                    throw new HwpFileExistsException(targetPath, innerException: ex);
                }
                catch (UnauthorizedAccessException ex) when (!created && PathEntryExists(targetPath))
                {
                    throw new HwpFileExistsException(targetPath, innerException: ex);
                }
                catch
                {
                    if (created) TryDeleteTemp(targetPath);
                    throw;
                }
            }
            TryDeleteTemp(sourcePath);
        }

        private static string StageToSameDirectory(string sourcePath, string fullTarget)
        {
            string stagedPath = fullTarget + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                using (var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var dst = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    src.CopyTo(dst);
                }
                return stagedPath;
            }
            catch
            {
                TryDeleteTemp(stagedPath);
                throw;
            }
        }

        private static bool IsSameDirectory(string fullPathA, string fullPathB)
        {
            string dirA = (Path.GetDirectoryName(fullPathA) ?? "").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string dirB = (Path.GetDirectoryName(fullPathB) ?? "").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            StringComparison cmp = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            return string.Equals(dirA, dirB, cmp);
        }

        private static bool IsCrossDeviceException(IOException ex)
        {
            if (OperatingSystem.IsWindows())
                return ex.HResult == Win32HrNotSameDevice;
            return ex.HResult == PosixExdev;
        }

        private static bool IsAlreadyExistsHResult(int hresult)
        {
            if (OperatingSystem.IsWindows())
                return hresult == Win32HrFileExists || hresult == Win32HrAlreadyExists;
            return hresult == PosixEexist;
        }

        private static bool ShouldFallbackFromPosixLink(int errno)
        {
            if (errno == PosixEperm || errno == PosixEacces || errno == PosixExdev ||
                errno == PosixEinval || errno == PosixEmlink)
                return true;

            if (OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD())
                return errno == DarwinBsdEnotsup || errno == DarwinBsdEnosys || errno == DarwinEopnotsupp;

            return errno == LinuxEnosys || errno == LinuxEopnotsupp;
        }

        private static Exception CreatePosixIoException(int errno, string fullTarget)
        {
            string msg = "Failed to commit file '" + fullTarget + "': " + Marshal.GetPInvokeErrorMessage(errno);
            if (errno == PosixEnoent)
                return new FileNotFoundException(msg, fullTarget);
            return new IOException(msg, errno);
        }

        internal static bool PathEntryExists(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (File.Exists(path) || Directory.Exists(path)) return true;
            try
            {
                return new FileInfo(path).LinkTarget != null;
            }
            catch
            {
                return false;
            }
        }

        public static void WriteTextAtomically(string targetPath, string content, Encoding encoding, bool allowOverwrite = true)
        {
            string fullTarget = Path.GetFullPath(targetPath);
            if (!allowOverwrite && PathEntryExists(fullTarget))
                throw new HwpFileExistsException(fullTarget);

            string tempPath = fullTarget + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var sw = new StreamWriter(fs, encoding))
                {
                    sw.Write(content);
                }
                Commit(tempPath, fullTarget, allowOverwrite);
            }
            finally
            {
                TryDeleteTemp(tempPath);
            }
        }

        public static void TryDeleteTemp(string tempPath)
        {
            if (string.IsNullOrEmpty(tempPath)) return;
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
