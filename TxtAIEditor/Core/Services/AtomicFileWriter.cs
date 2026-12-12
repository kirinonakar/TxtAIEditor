using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TxtAIEditor.Core.Services
{
    internal static class AtomicFileWriter
    {
        private const int SharingViolation = unchecked((int)0x80070020);
        private const int LockViolation = unchecked((int)0x80070021);
        private const int UnableToRemoveReplacedFile = unchecked((int)0x80070497);
        private const int UnableToMoveReplacementWithBackup = unchecked((int)0x80070499);
        private static readonly int[] ReplaceRetryDelaysMs = [50, 150, 350];

        // A null hash means create only. Never replace a file that appeared while staging.
        internal static async Task WriteAsync(string fullPath, byte[]? expectedHash, Func<FileStream, Task> write,
            CancellationToken token, Action? verifyPath = null, Action<string>? verifyPhysicalPath = null,
            Func<Task>? verifySaved = null)
        {
            string? directory = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrWhiteSpace(directory))
            {
                throw new IOException($"Cannot determine the target directory for '{fullPath}'.");
            }

            token.ThrowIfCancellationRequested();
            verifyPath?.Invoke();
            Directory.CreateDirectory(directory);
            string tempPath = Path.Combine(
                directory,
                $"._{Guid.NewGuid():N}.tmp");

            bool staged = false;
            long stagedLength;
            string? backupPath = null;
            try
            {
                verifyPath?.Invoke();
                await using (var stagingStream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    staged = true;
                    await write(stagingStream);
                    stagedLength = stagingStream.Length;
                }
                // Two writers can both verify the old file before either calls Replace.
                // Keep a named handle through verification, including across async continuations.
                using var reservation = ReserveCommit(fullPath);
                if (expectedHash != null)
                {
                    // On Windows, replacing without a backup can fail with 1175 even with no other readers.
                    // Keep the original under a unique sibling name until the new contents are verified.
                    backupPath = Path.Combine(directory, $"._{Guid.NewGuid():N}.bak");
                    await ReplaceExistingFileAsync(fullPath, tempPath, backupPath, expectedHash, verifyPath, verifyPhysicalPath, token);
                }
                else
                {
                    verifyPhysicalPath?.Invoke(tempPath);
                    token.ThrowIfCancellationRequested();
                    verifyPath?.Invoke();
                    try
                    {
                        File.Move(tempPath, fullPath);
                    }
                    catch (IOException) when (File.Exists(fullPath) || Directory.Exists(fullPath))
                    {
                        throw EditConflict(fullPath);
                    }
                }
                staged = false;

                verifyPath?.Invoke();
                if (verifySaved != null) await verifySaved();
                else if (new FileInfo(fullPath).Length != stagedLength)
                {
                    throw new IOException($"File size verification failed after writing '{fullPath}'.");
                }
                if (backupPath != null)
                {
                    TryDeleteTemporaryFile(backupPath, verifyPhysicalPath);
                }
            }
            catch (Exception ex) when (!staged && backupPath != null &&
                ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
            {
                throw new IOException($"Replaced '{fullPath}' but could not verify the saved content. " +
                    $"The original was backed up to '{backupPath}'. {ex.Message}", ex);
            }
            finally
            {
                if (staged)
                {
                    TryDeleteTemporaryFile(tempPath, verifyPhysicalPath);
                }
            }
        }

        internal static Semaphore ReserveCommit(string fullPath)
        {
            string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                Path.GetFullPath(fullPath).ToUpperInvariant())));
            var handle = new Semaphore(0, 1, @"Local\TxtAIEditor.Save." + key, out bool created);
            if (created) return handle;

            handle.Dispose();
            throw EditConflict(fullPath);
        }

        internal static void TryDeleteTemporaryFile(string path, Action<string>? verifyPhysicalPath = null)
        {
            try
            {
                verifyPhysicalPath?.Invoke(path);
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Cleanup must not turn a committed edit into a retry or mask the original failure.
            }
        }

        private static async Task ReplaceExistingFileAsync(string fullPath, string tempPath, string backupPath,
            byte[] expectedHash, Action? verifyPath, Action<string>? verifyPhysicalPath, CancellationToken token)
        {
            for (int attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                verifyPath?.Invoke();
                try
                {
                    // Recheck the original after each delay. Another writer may have saved in the meantime.
                    using FileStream original = await OpenUnchangedFileAsync(fullPath, expectedHash, token);
                    verifyPhysicalPath?.Invoke(tempPath);
                    verifyPhysicalPath?.Invoke(backupPath);
                    verifyPath?.Invoke();
                    using FileStream verifiedTarget = OpenSameFile(fullPath, original);
                    token.ThrowIfCancellationRequested();
                    File.Replace(tempPath, fullPath, backupPath);
                    return;
                }
                catch (IOException ex) when (ex.HResult == UnableToMoveReplacementWithBackup)
                {
                    throw new IOException($"Could not install the replacement for '{fullPath}' (Windows error 1177). " +
                        $"The original was moved to '{backupPath}'.", ex);
                }
                catch (IOException ex) when (ex.HResult is SharingViolation or LockViolation or UnableToRemoveReplacedFile)
                {
                    // These errors leave the original and the staged replacement in place.
                    if (attempt == ReplaceRetryDelaysMs.Length)
                    {
                        string reason = ex.HResult == UnableToRemoveReplacedFile
                            ? "Windows could not remove the original file."
                            : "Windows reported a sharing or lock violation.";
                        throw new IOException($"Could not replace '{fullPath}' after {attempt + 1} attempts (Windows error {ex.HResult & 0xffff}). " +
                            $"{reason} The original was kept. Re-read the file before retrying.", ex);
                    }
                }

                await Task.Delay(ReplaceRetryDelaysMs[attempt], token);
            }
        }

        internal static async Task<FileStream> OpenUnchangedFileAsync(string fullPath, byte[] expectedHash, CancellationToken token)
        {
            FileStream stream;
            try
            {
                // Keep the verified file open through replacement so an in-place writer
                // cannot change its bytes between hashing and committing.
                stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                    bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            }
            catch (IOException)
            {
                throw EditConflict(fullPath);
            }

            try
            {
                byte[] actualHash = await SHA256.HashDataAsync(stream, token);
                if (!expectedHash.AsSpan().SequenceEqual(actualHash))
                {
                    throw EditConflict(fullPath);
                }
                return stream;
            }
            catch
            {
                await stream.DisposeAsync();
                throw;
            }
        }

        private static IOException EditConflict(string path) =>
            new($"{LocalizedServiceMessages.Get("FileSaveChanged", "File edit conflict. Check for external changes before saving again.")} ({path})");

        internal static FileStream OpenSameFile(string path, FileStream original)
        {
            FileStream current;
            try
            {
                current = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            }
            catch (IOException)
            {
                throw EditConflict(path);
            }

            if (WindowsFileMetadata.AreSameFile(original.SafeFileHandle, current.SafeFileHandle))
            {
                return current;
            }

            current.Dispose();
            throw EditConflict(path);
        }
    }
}
