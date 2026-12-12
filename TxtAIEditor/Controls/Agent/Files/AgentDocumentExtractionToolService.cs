using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TxtAIEditor.Core.Services;

namespace TxtAIEditor.Controls
{
    internal sealed class AgentDocumentExtractionToolService
    {
        private readonly AgentWorkspaceFileResolver _workspace;
        private readonly DocumentTextExtractionService _documentTextExtractionService = new();
        private readonly Func<string, string, string> _getString;
        private readonly Func<string, Task> _notifyFileModifiedAsync;
        private readonly Func<Action<string>?> _activityReporterProvider;
        private readonly Func<CancellationToken> _cancellationToken;

        public AgentDocumentExtractionToolService(
            AgentWorkspaceFileResolver workspace,
            Func<string, string, string> getString,
            Func<string, Task> notifyFileModifiedAsync,
            Func<Action<string>?> activityReporterProvider,
            Func<CancellationToken> cancellationToken)
        {
            _workspace = workspace;
            _getString = getString;
            _notifyFileModifiedAsync = notifyFileModifiedAsync;
            _activityReporterProvider = activityReporterProvider;
            _cancellationToken = cancellationToken;
        }

        public async Task<string> ExtractDocumentAsync(string path, string outputPath, string sheet)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return Rdocs2mdConverter.IsAvailable
                    ? _getString("AgentExtractDocumentEmptyPathRdocs2md", "extract_document failed: path is empty. Provide a PDF, DOCX, PPTX, XLSX, HWPX, HWP, EPUB, DOC, XLS, PPT, or RTF file path.")
                    : _getString("AgentExtractDocumentEmptyPath", "extract_document failed: path is empty. Provide a PDF, DOCX, PPTX, XLSX, HWPX, DOC, XLS, PPT, or RTF file path.");
            }

            string fullPath;
            try
            {
                fullPath = await _workspace.ResolveReadPathAsync(path, _cancellationToken());
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return string.Format(_getString("AgentExtractDocumentFailedFormat", "extract_document failed: {0}"), ex.Message);
            }

            if (!File.Exists(fullPath))
            {
                return _workspace.BuildMissingFileMessage("extract_document", path);
            }

            if (!DocumentTextExtractionService.IsSupportedExtension(fullPath))
            {
                return string.Format(
                    Rdocs2mdConverter.IsAvailable
                        ? _getString("AgentExtractDocumentUnsupportedTypeFormatRdocs2md", "extract_document failed: unsupported file type '{0}'. Supported types: .pdf, .docx, .pptx, .xlsx, .hwpx, .hwp, .epub, .doc, .xls, .ppt, .rtf.")
                        : _getString("AgentExtractDocumentUnsupportedTypeFormat", "extract_document failed: unsupported file type '{0}'. Supported types: .pdf, .docx, .pptx, .xlsx, .hwpx, .doc, .xls, .ppt, .rtf."),
                    Path.GetExtension(fullPath));
            }

            int lastProgress = -5;
            var progress = new Progress<int>(percent =>
            {
                int clamped = Math.Clamp(percent, 0, 100);
                if (clamped < lastProgress + 5 && clamped != 100)
                {
                    return;
                }

                lastProgress = clamped;
                _activityReporterProvider()?.Invoke(string.Format(
                    _getString("AgentActivityExtractDocumentProgressFormat", "문서 텍스트 추출 중: {0}%"),
                    clamped));
            });

            string relativePath = _workspace.RelativePath(fullPath);
            string extension = Path.GetExtension(fullPath).ToLowerInvariant();
            IReadOnlyList<string> requestedSheets = SplitSheetSelection(sheet);
            bool useRdocs2mdSheets = requestedSheets.Count > 0 &&
                Rdocs2mdConverter.IsAvailable &&
                Rdocs2mdConverter.IsSpreadsheetExtension(fullPath);
            bool useMarkdown = !useRdocs2mdSheets && Rdocs2mdConverter.SupportsExtension(fullPath);
            if (requestedSheets.Count > 0 && !useRdocs2mdSheets && extension is not (".xlsx" or ".xls"))
            {
                return string.Format(
                    _getString("AgentExtractDocumentSheetUnsupportedFormat", "extract_document failed: sheet selection is supported only for Excel workbooks (.xlsx, .xls), not '{0}'."),
                    extension);
            }

            try
            {
                _workspace.VerifyResolvedPath(fullPath);
                string target = string.IsNullOrWhiteSpace(outputPath)
                    ? GetDefaultExtractedTextPath(fullPath, useMarkdown, useRdocs2mdSheets)
                    : _workspace.ResolveInsideWorkspace(outputPath);
                if (string.IsNullOrWhiteSpace(Path.GetExtension(target)))
                    target += GetDefaultExtractedTextExtension(fullPath, useMarkdown, useRdocs2mdSheets);

                CancellationToken token = _cancellationToken();
                var results = new List<ExtractionResult>();
                // Only file metadata goes back to the agent. Always persist the entire conversion.
                if (useRdocs2mdSheets)
                {
                    for (int index = 0; index < requestedSheets.Count; index++)
                    {
                        string selection = requestedSheets[index];
                        bool numeric = TryParseSheetNumber(selection, out int number);
                        string destination = requestedSheets.Count == 1 ? target :
                            AddSheetSuffix(target, numeric ? number : index + 1);
                        results.Add(await SaveCliExtractionAsync(fullPath, destination, selection, token));
                    }
                }
                else if (useMarkdown)
                {
                    results.Add(await SaveCliExtractionAsync(fullPath, target, null, token));
                }
                else if (extension is ".xls" or ".xlsx")
                {
                    var sheets = await DocumentTextExtractionService.ExtractXlsxSheetsAsync(fullPath, int.MaxValue, progress, token);
                    if (requestedSheets.Count > 0)
                    {
                        var selected = SelectSheets(sheets, requestedSheets);
                        if (selected.Count == 0)
                        {
                            return string.Format(
                                _getString("AgentExtractDocumentSheetNotFoundFormat", "extract_document failed: sheet '{0}' was not found in {1}. Available sheets: {2}."),
                                string.Join(", ", requestedSheets), relativePath,
                                string.Join(", ", sheets.Select(candidate => $"{candidate.Index}: {candidate.Name}")));
                        }
                        sheets = selected;
                    }
                    foreach (var item in sheets)
                    {
                        if (string.IsNullOrWhiteSpace(item.CsvContent)) continue;
                        results.Add(await SaveBuiltInTextAsync(sheets.Count == 1 ? target : AddSheetSuffix(target, item.Index),
                            item.CsvContent, token));
                    }
                }
                else
                {
                    string text = await _documentTextExtractionService.ExtractTextAsync(
                        fullPath, int.MaxValue, progress, cancellationToken: token);
                    results.Add(await SaveBuiltInTextAsync(target, text, token));
                }

                if (results.Count == 0 || results.Any(item => item.status == "empty"))
                {
                    return string.Format(
                        _getString("AgentExtractDocumentNoTextFormat", "extract_document: no text extracted from {0}. If this is a scanned PDF or image-only document, OCR may be required."),
                        relativePath);
                }
                return JsonSerializer.Serialize(new
                {
                    status = results.All(item => item.status == "unchanged") ? "unchanged" : "success",
                    source = relativePath,
                    output = results[0].output,
                    truncated = false,
                    written_chars = results.Sum(item => item.written_chars),
                    complete = true,
                    outputs = results
                });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return string.Format(
                    _getString("AgentExtractDocumentReadFailedFormat", "extract_document failed: could not extract text from {0}: {1}"),
                    path, ex.Message);
            }
        }

        private sealed record ExtractionResult(string status, string output, long written_chars)
        {
            public bool truncated => false;
            public bool complete => status != "empty";
        }

        private async Task<ExtractionResult> SaveCliExtractionAsync(string source, string target,
            string? sheet, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            _workspace.VerifyWritablePath(target);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            // rdocs2md publishes its output itself. Give it the final, unused path.
            string output = _workspace.GetAvailableSiblingPath(target);
            using var reservation = AtomicFileWriter.ReserveCommit(output);
            _workspace.VerifyWritablePath(output);
            if (File.Exists(output)) throw new IOException($"Output file already exists: {output}");
            try
            {
                await Rdocs2mdConverter.SaveToFileAsync(source, output, sheet, null, token);
            }
            catch (InvalidOperationException) when (sheet != null && TryParseSheetNumber(sheet, out int number))
            {
                // Older converters may only accept numeric indexes through --pages.
                _workspace.VerifyWritablePath(output);
                if (File.Exists(output)) throw;
                await Rdocs2mdConverter.SaveToFileAsync(source, output, null, number.ToString(CultureInfo.InvariantCulture), token);
            }

            _workspace.VerifyWritablePath(output);
            long written = 0;
            bool hasText = false;
            await using (var file = new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                // Inspect the completed file for metadata without rewriting the CLI's bytes.
                using var reader = new StreamReader(file, Encoding.UTF8, leaveOpen: true);
                char[] buffer = new char[32768];
                int count;
                while ((count = await reader.ReadAsync(buffer.AsMemory(), token)) != 0)
                {
                    written += count;
                    hasText |= !buffer.AsSpan(0, count).Trim().IsEmpty;
                }

                bool unchanged = false;
                if (hasText && output != target && File.Exists(target))
                {
                    _workspace.VerifyWritablePath(target);
                    unchanged = await ExtractionTextWriter.MatchesAsync(target, file, token);
                }
                if (!hasText || unchanged)
                {
                    _workspace.VerifyWritablePath(output);
                    using var verified = AtomicFileWriter.OpenSameFile(output, file);
                    File.Delete(output);
                    return unchanged
                        ? new("unchanged", _workspace.RelativePath(target), 0)
                        : new("empty", string.Empty, 0);
                }
            }
            await _notifyFileModifiedAsync(output);
            return new("success", _workspace.RelativePath(output), written);
        }

        private async Task<ExtractionResult> SaveBuiltInTextAsync(string target, string text, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            _workspace.VerifyWritablePath(target);
            string directory = Path.GetDirectoryName(target)!;
            Directory.CreateDirectory(directory);
            string temp = Path.Combine(directory, $"._{Guid.NewGuid():N}.tmp");
            bool staged = false;
            ExtractionTextWriter output;
            try
            {
                _workspace.VerifyWritablePath(temp);
                await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite,
                    FileShare.Read | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    staged = true;
                    await using (var writer = new StreamWriter(stream, new UTF8Encoding(true, true), 65536, leaveOpen: true))
                    {
                        output = new ExtractionTextWriter(writer);
                        await output.WriteAsync(text.AsMemory(), token);
                    }
                    token.ThrowIfCancellationRequested();
                    if (!output.HasText)
                        return new("empty", string.Empty, 0);

                    _workspace.VerifyWritablePath(target);
                    if (File.Exists(target))
                    {
                        if (await ExtractionTextWriter.MatchesAsync(target, stream, token))
                            return new("unchanged", _workspace.RelativePath(target), 0);
                        target = _workspace.GetAvailableSiblingPath(target);
                    }

                    _workspace.VerifyWritablePath(temp);
                    _workspace.VerifyWritablePath(target);
                    token.ThrowIfCancellationRequested();
                    using var stagedFile = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    if (!WindowsFileMetadata.AreSameFile(stagedFile.SafeFileHandle, stream.SafeFileHandle))
                        throw new IOException("The staged extraction file changed during conversion.");
                    File.Move(temp, target);
                    staged = false;
                }
            }
            finally
            {
                if (staged) AtomicFileWriter.TryDeleteTemporaryFile(temp, AgentWorkspaceFileResolver.VerifyPhysicalPath);
            }
            await _notifyFileModifiedAsync(target);
            return new("success", _workspace.RelativePath(target), output.Written);
        }

        private const int MaxExpandedSheetSelections = 500;

        // Accepts sheet names, 1-based sheet numbers, and inclusive number ranges such as "2-4".
        private static IReadOnlyList<string> SplitSheetSelection(string selection)
        {
            if (string.IsNullOrWhiteSpace(selection))
            {
                return Array.Empty<string>();
            }

            var expanded = new List<string>();
            foreach (string token in selection.Split(
                new[] { ',', ';' },
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!TryExpandSheetRange(token, expanded))
                {
                    expanded.Add(token);
                }
            }

            return expanded
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        private static bool TryExpandSheetRange(string token, List<string> expanded)
        {
            int separatorIndex = token.IndexOf('-');
            if (separatorIndex <= 0 || separatorIndex == token.Length - 1)
            {
                return false;
            }

            if (!TryParseSheetNumber(token.Substring(0, separatorIndex), out int start) ||
                !TryParseSheetNumber(token.Substring(separatorIndex + 1), out int end))
            {
                return false;
            }

            if (start > end)
            {
                (start, end) = (end, start);
            }

            for (int number = start; number <= end && expanded.Count < MaxExpandedSheetSelections; number++)
            {
                expanded.Add(number.ToString(CultureInfo.InvariantCulture));
            }

            return true;
        }

        private static bool TryParseSheetNumber(string value, out int sheetNumber)
        {
            sheetNumber = 0;
            return !string.IsNullOrWhiteSpace(value) &&
                int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out sheetNumber) &&
                sheetNumber > 0;
        }

        // Sheet names win over numbers, so a numeric value selects the sheet with that name when one exists.
        private static IReadOnlyList<ExtractedSpreadsheetSheet> SelectSheets(
            IReadOnlyList<ExtractedSpreadsheetSheet> sheets,
            IReadOnlyList<string> selections)
        {
            var matched = new List<ExtractedSpreadsheetSheet>();
            foreach (string selection in selections)
            {
                bool matchedByName = false;
                foreach (ExtractedSpreadsheetSheet candidate in sheets)
                {
                    if (string.Equals(selection, candidate.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        AddIfMissing(matched, candidate);
                        matchedByName = true;
                    }
                }

                if (matchedByName || !TryParseSheetNumber(selection, out int sheetNumber))
                {
                    continue;
                }

                foreach (ExtractedSpreadsheetSheet candidate in sheets)
                {
                    if (candidate.Index == sheetNumber)
                    {
                        AddIfMissing(matched, candidate);
                        break;
                    }
                }
            }

            return matched;
        }

        private static void AddIfMissing(List<ExtractedSpreadsheetSheet> target, ExtractedSpreadsheetSheet sheet)
        {
            if (!target.Contains(sheet))
            {
                target.Add(sheet);
            }
        }

        private static string AddSheetSuffix(string fullPath, int sheetIndex)
        {
            string directory = Path.GetDirectoryName(fullPath) ?? string.Empty;
            string filenameWithoutExtension = Path.GetFileNameWithoutExtension(fullPath);
            string extension = Path.GetExtension(fullPath);
            return Path.Combine(directory, $"{filenameWithoutExtension}_sheet{sheetIndex}{extension}");
        }

        private string GetDefaultExtractedTextPath(string sourceFullPath, bool useMarkdown, bool useCsv = false)
        {
            string root = _workspace.ResolveWorkspaceRoot();
            string fileName = Path.GetFileNameWithoutExtension(sourceFullPath) + GetDefaultExtractedTextExtension(sourceFullPath, useMarkdown, useCsv: useCsv);
            if (AgentWorkspaceFileResolver.IsInsideRoot(root, sourceFullPath))
            {
                string directory = Path.GetDirectoryName(sourceFullPath) ?? root;
                return Path.Combine(directory, fileName);
            }

            return Path.Combine(root, fileName);
        }

        private static string GetDefaultExtractedTextExtension(string sourceFullPath, bool useMarkdown, bool useCsv = false)
        {
            if (useMarkdown)
            {
                return ".md";
            }

            if (useCsv)
            {
                return ".csv";
            }

            string extension = Path.GetExtension(sourceFullPath);
            return extension.Equals(".xlsx", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".xls", StringComparison.OrdinalIgnoreCase)
                ? ".csv"
                : ".txt";
        }
    }
}
