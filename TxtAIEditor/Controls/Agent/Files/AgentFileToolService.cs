using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TxtAIEditor.Core.Services.LLM;

namespace TxtAIEditor.Controls
{
    public sealed class AgentFileEditPreview
    {
        public string ActionName { get; init; } = string.Empty;
        public string RelativePath { get; init; } = string.Empty;
        public string FullPath { get; init; } = string.Empty;
        public string DisplayPath { get; set; } = string.Empty;
        public string OldContent { get; init; } = string.Empty;
        public string NewContent { get; init; } = string.Empty;
        public bool IsNewFile { get; init; }
        public long CommitOrder { get; init; }

        public int ModificationNumber { get; set; }
        public int TotalModifications { get; set; }

        public string DisplayRelativePath
        {
            get
            {
                string path = string.IsNullOrWhiteSpace(DisplayPath)
                    ? RelativePath
                    : DisplayPath;
                return TotalModifications > 1
                    ? $"({ModificationNumber}) {path}"
                    : path;
            }
        }

        public string DisplayFileName
        {
            get
            {
                string path = string.IsNullOrWhiteSpace(DisplayPath)
                    ? RelativePath
                    : DisplayPath;
                string fileName = Path.GetFileName(path);
                if (string.IsNullOrWhiteSpace(fileName))
                {
                    fileName = path;
                }

                return TotalModifications > 1
                    ? $"({ModificationNumber}) {fileName}"
                    : fileName;
            }
        }

        public string DisplayTooltipPath
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(FullPath))
                {
                    return FullPath;
                }

                return string.IsNullOrWhiteSpace(DisplayPath)
                    ? RelativePath
                    : DisplayPath;
            }
        }
    }

    public sealed class AgentReadImageResult
    {
        public string TranscriptText { get; init; } = string.Empty;
        public LlmMessageAttachment? Attachment { get; init; }
    }

    public sealed class AgentOpenFileResult
    {
        public string FullPath { get; init; } = string.Empty;
        public bool Success { get; init; }
        public bool ActivatedExistingTab { get; init; }
        public string? ErrorMessage { get; init; }

        public static AgentOpenFileResult Opened(string fullPath)
        {
            return new AgentOpenFileResult
            {
                FullPath = fullPath,
                Success = true
            };
        }

        public static AgentOpenFileResult ActivatedExisting(string fullPath)
        {
            return new AgentOpenFileResult
            {
                FullPath = fullPath,
                Success = true,
                ActivatedExistingTab = true
            };
        }

        public static AgentOpenFileResult Failed(string fullPath, string errorMessage)
        {
            return new AgentOpenFileResult
            {
                FullPath = fullPath,
                ErrorMessage = errorMessage
            };
        }
    }

    public sealed class AgentFileToolService
    {
        private readonly AgentWorkspaceFileResolver _workspace;
        private readonly AgentWorkspaceFileToolService _workspaceFiles;
        private readonly AgentImageToolService _images;
        private readonly AgentDocumentExtractionToolService _documents;
        private readonly AgentProcessToolService _processes;
        private readonly AgentFileEditToolService _edits;
        private readonly Func<string, string, string> _getString;
        private readonly Func<string> _workspaceRootProvider;
        private readonly AsyncLocal<string?> _backgroundWorkspaceRoot = new();

        public AgentFileToolService(
            Func<string> workspaceRootProvider,
            Func<string, string, string>? getString = null)
        {
            _getString = getString ?? ((_, fallback) => fallback);
            _workspaceRootProvider = workspaceRootProvider;
            _workspace = new AgentWorkspaceFileResolver(
                ResolveWorkspaceRoot,
                () => ReadAttachmentPathsProvider?.Invoke() ?? [],
                (path, token) => ConfirmExternalReadAsync?.Invoke(path, token) ?? Task.FromResult(false));
            _workspaceFiles = new AgentWorkspaceFileToolService(_workspace);
            _images = new AgentImageToolService(_workspace);
            _documents = new AgentDocumentExtractionToolService(
                _workspace,
                _getString,
                NotifyFileModifiedAsync,
                () => ActivityReporter,
                () => RunCancellationTokenProvider?.Invoke() ?? default);
            _processes = new AgentProcessToolService(
                _workspace,
                (query, maxResults, token) => _workspaceFiles.SearchTextAsync(query, null, maxResults, token),
                ConfirmPowerShellCommandAsync,
                message => ActivityReporter?.Invoke(message),
                _getString);
            _edits = new AgentFileEditToolService(
                _workspace,
                ConfirmEditAsync,
                NotifyFileModifiedAsync,
                NotifyFileEditCommittedAsync,
                () => RunCancellationTokenProvider?.Invoke() ?? default);
        }

        public Func<AgentFileEditPreview, Task<bool>>? ConfirmFileEditAsync { get; set; }
        internal Func<string, string, CancellationToken, Task<PowerShellApproval>>? ConfirmPowerShellAsync { get; set; }
        public Func<string, Task>? FileModifiedAsync { get; set; }
        public Func<AgentFileEditPreview, Task>? FileEditCommittedAsync { get; set; }
        public Func<string, string?>? FileDisplayPathProvider { get; set; }
        public Action<string>? ActivityReporter { get; set; }
        public Func<string?>? WorkspaceRootOverrideProvider { get; set; }
        internal Func<CancellationToken>? RunCancellationTokenProvider { get; set; }
        internal Func<IReadOnlyList<string>>? ReadAttachmentPathsProvider { get; set; }
        internal Func<string, CancellationToken, Task<bool>>? ConfirmExternalReadAsync { get; set; }

        public string WorkspaceRoot => _workspace.WorkspaceRoot;
        internal string ResolveToolPath(string path) => _workspace.ResolveInsideWorkspace(path);
        internal Task<string> ResolveReadPathAsync(string path) =>
            _workspace.ResolveReadPathAsync(path, RunCancellationTokenProvider?.Invoke() ?? default);
        internal void VerifyToolPath(string fullPath) => _workspace.VerifyResolvedPath(fullPath);
        internal void VerifyWorkspaceWritePath(string fullPath) => _workspace.VerifyWritablePath(fullPath, allowSkills: false);

        public string GetDisplayPath(string fullPath, string fallbackPath)
        {
            string? displayPath = FileDisplayPathProvider?.Invoke(fullPath);
            return string.IsNullOrWhiteSpace(displayPath)
                ? fallbackPath
                : displayPath;
        }

        private string ResolveWorkspaceRoot()
        {
            string? overrideRoot = WorkspaceRootOverrideProvider?.Invoke();
            return overrideRoot ?? _backgroundWorkspaceRoot.Value ?? _workspaceRootProvider();
        }

        private Task<T> RunInBackgroundAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken = default)
        {
            // Snapshot the run's root before queuing work: a tab/session switch must
            // not redirect an in-flight tool, and workers must not query UI providers.
            string? root = WorkspaceRootOverrideProvider?.Invoke();
            string capturedRoot = string.IsNullOrWhiteSpace(root) ? _workspaceRootProvider() : root;
            return Task.Run(async () =>
            {
                _backgroundWorkspaceRoot.Value = capturedRoot;
                try
                {
                    return await action().ConfigureAwait(false);
                }
                finally
                {
                    _backgroundWorkspaceRoot.Value = null;
                }
            }, cancellationToken);
        }

        public Task<string> ListFilesAsync(string? glob, int maxResults, CancellationToken cancellationToken = default)
        {
            return RunInBackgroundAsync(() => _workspaceFiles.ListFilesAsync(glob, maxResults, cancellationToken), cancellationToken);
        }

        public Task<string> SearchTextAsync(string query, string? glob, int maxResults, CancellationToken cancellationToken = default)
        {
            return RunInBackgroundAsync(() => _workspaceFiles.SearchTextAsync(query, glob, maxResults, cancellationToken), cancellationToken);
        }

        public Task<string> ReadFileAsync(string path, int startLine, int lineCount, CancellationToken cancellationToken = default)
        {
            return RunInBackgroundAsync(() => _workspaceFiles.ReadFileAsync(path, startLine, lineCount, cancellationToken), cancellationToken);
        }

        public Task<AgentReadImageResult> ReadImageAsync(string path, bool original = false)
        {
            CancellationToken token = RunCancellationTokenProvider?.Invoke() ?? default;
            return RunInBackgroundAsync(() => _images.ReadImageAsync(path, original, token), token);
        }

        public Task<string> ExtractDocumentAsync(string path, string outputPath, string sheet)
        {
            return RunInBackgroundAsync(() => _documents.ExtractDocumentAsync(path, outputPath, sheet));
        }

        public Task<string> RunRgAsync(string arguments, int timeoutMs, CancellationToken cancellationToken = default)
        {
            return RunInBackgroundAsync(() => _processes.RunRgAsync(arguments, timeoutMs, cancellationToken), cancellationToken);
        }

        public Task<string> SearchDocumentAsync(string query, string path, string glob, bool useRegex,
            bool matchCase, int timeoutMs, CancellationToken cancellationToken)
        {
            return RunInBackgroundAsync(() => _processes.SearchDocumentAsync(query, path, glob, useRegex,
                matchCase, timeoutMs, cancellationToken), cancellationToken);
        }

        public Task<string> RunRgaAsync(string arguments, int timeoutMs, CancellationToken cancellationToken = default,
            bool includeNotebooks = false, bool includeArchives = false)
        {
            return RunInBackgroundAsync(() => _processes.RunRgaAsync(arguments, timeoutMs, cancellationToken,
                includeNotebooks, includeArchives), cancellationToken);
        }

        public Task<string> RunPowerShellAsync(string command, int timeoutMs, CancellationToken cancellationToken = default)
        {
            return RunInBackgroundAsync(() => _processes.RunPowerShellAsync(command, timeoutMs, cancellationToken), cancellationToken);
        }

        public Task<string> CreateFileAsync(string path, string content)
        {
            return RunInBackgroundAsync(() => _edits.CreateFileAsync(path, content));
        }

        public Task<string> SearchReplaceAsync(
            string path,
            string searchText,
            string replacementText,
            bool useRegex,
            bool matchCase,
            bool wholeWord,
            int maxReplacements,
            int startLine,
            int endLine,
            int? allowedStartLine = null,
            int? allowedEndLine = null)
        {
            return RunInBackgroundAsync(() => _edits.SearchReplaceAsync(
                path,
                searchText,
                replacementText,
                useRegex,
                matchCase,
                wholeWord,
                maxReplacements,
                startLine,
                endLine,
                allowedStartLine,
                allowedEndLine));
        }

        public Task<string> ReplaceRangeAsync(
            string path,
            int startLine,
            int endLine,
            string newText,
            string? expectedStartLine,
            string? expectedEndLine,
            int? allowedStartLine = null,
            int? allowedEndLine = null)
        {
            return RunInBackgroundAsync(() => _edits.ReplaceRangeAsync(
                path,
                startLine,
                endLine,
                newText,
                expectedStartLine,
                expectedEndLine,
                allowedStartLine,
                allowedEndLine));
        }

        public string ResolveEditLockPath(string path) => _workspace.ResolveInsideWorkspace(path);

        public Task<string> ApplyPatchAsync(string? path, string patchText)
        {
            return RunInBackgroundAsync(() => _edits.ApplyPatchAsync(path, patchText));
        }

        public Task<string> OverwriteFileAsync(string path, string content)
        {
            return RunInBackgroundAsync(() => _edits.OverwriteFileAsync(path, content));
        }

        public Task<string> AppendToFileAsync(string path, string content)
        {
            return RunInBackgroundAsync(() => _edits.AppendToFileAsync(path, content));
        }

        public Task<string> MergeFilesAsync(string[] paths, string targetPath)
        {
            return RunInBackgroundAsync(() => _edits.MergeFilesAsync(paths, targetPath));
        }

        public Task<string> InsertIntoFileAsync(string path, string content, string before, string after)
        {
            return RunInBackgroundAsync(() => _edits.InsertIntoFileAsync(path, content, before, after));
        }

        public Task<string> SplitFileAsync(string path, List<SplitRange> ranges, int linesPerFile)
        {
            return RunInBackgroundAsync(() => _edits.SplitFileAsync(path, ranges, linesPerFile));
        }

        private async Task<bool> ConfirmEditAsync(AgentFileEditPreview preview)
        {
            if (ConfirmFileEditAsync == null)
            {
                return false;
            }

            return await ConfirmFileEditAsync(preview);
        }

        private Task<PowerShellApproval> ConfirmPowerShellCommandAsync(string command, string workspaceRoot, CancellationToken cancellationToken)
        {
            return ConfirmPowerShellAsync?.Invoke(command, workspaceRoot, cancellationToken)
                ?? Task.FromResult(default(PowerShellApproval));
        }

        private async Task NotifyFileModifiedAsync(string fullPath)
        {
            if (FileModifiedAsync != null)
            {
                await FileModifiedAsync(fullPath);
            }
        }

        private async Task NotifyFileEditCommittedAsync(AgentFileEditPreview preview)
        {
            if (FileEditCommittedAsync != null)
            {
                await FileEditCommittedAsync(preview);
            }
        }

        public class SplitRange
        {
            public string Path { get; set; } = string.Empty;
            public int StartLine { get; set; }
            public int EndLine { get; set; }
            public int LineCount { get; set; }
        }
    }
}
