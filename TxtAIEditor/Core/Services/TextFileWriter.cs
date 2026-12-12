using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TxtAIEditor.Core.Services
{
    internal static class TextFileWriter
    {
        // Callers capture immutable strings before entering the worker. Even an
        // asynchronous FileStream opens, replaces and closes files synchronously.
        public static Task SaveAsync(
            string filePath,
            IReadOnlyList<string> lines,
            string lineEnding,
            Encoding encoding,
            CancellationToken cancellationToken = default,
            Action<int, int>? reportProgress = null) =>
            Task.Run(async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    string path = Path.GetFullPath(filePath);
                    byte[]? expectedHash = null;
                    if (File.Exists(path))
                    {
                        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        expectedHash = await SHA256.HashDataAsync(input, cancellationToken).ConfigureAwait(false);
                    }

                    await AtomicFileWriter.WriteAsync(path, expectedHash, async stream =>
                    {
                        await using var writer = new StreamWriter(stream, encoding, 128 * 1024, leaveOpen: true);
                        for (int i = 0; i < lines.Count; i++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (i % 512 == 0) reportProgress?.Invoke(i, lines.Count);
                            if (i > 0) await writer.WriteAsync(lineEnding.AsMemory(), cancellationToken).ConfigureAwait(false);
                            await writer.WriteAsync(lines[i].AsMemory(), cancellationToken).ConfigureAwait(false);
                        }
                    }, cancellationToken).ConfigureAwait(false);
                    reportProgress?.Invoke(lines.Count, lines.Count);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new IOException(string.Format(LocalizedServiceMessages.Get("FileSaveErrorFormat", "Failed to save the file: {0}"), ex.Message), ex);
                }
            }, cancellationToken);
    }
}
