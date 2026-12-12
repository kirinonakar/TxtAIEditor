using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TxtAIEditor.Core.Interfaces;
using TxtAIEditor.Core.Models;
using TxtAIEditor.Core.Services;
using TxtAIEditor.Editor;

namespace TxtAIEditor.Controls
{
    public sealed class TabSaveController
    {
        private readonly Window _owner;
        private readonly IFileService _fileService;
        private readonly IFileSaveDialogService _fileSaveDialogService;
        private readonly SecureNoteEncryptionService _secureNoteEncryptionService;
        private readonly RemoteWorkspaceService _remoteWorkspaceService;
        private readonly CompareTabController _compareTab;
        private readonly ILanguageDetectionService _languageDetectionService;
        private readonly StatusBarController _statusBarController;
        private readonly Func<OpenedTab, bool> _isTabOpen;
        private readonly Func<string, EditorDocumentSession?> _sessionProvider;
        private readonly Func<string, (WebView2 WebView, CustomEditorBridge Bridge)?> _bridgeProvider;
        private readonly Action<OpenedTab> _cleanDirtyStateOnOtherTabs;
        private readonly Action<OpenedTab> _updateLanguageUi;
        private readonly Func<Task> _refreshGitStatusAsync;
        private readonly Action _updateWindowTitle;
        private readonly Action<string> _addRecentFile;
        private readonly Func<string> _currentFolderProvider;
        private readonly Action<string> _reloadDirectoryRoot;
        private readonly Func<string, string, string> _getString;
        private readonly Action<string, string> _showErrorMessage;
        private readonly Func<OpenedTab, Task<bool>>? _saveNotebookAsync;
        private readonly SaveCoordinator _saveCoordinator = new();

        public TabSaveController(
            Window owner,
            IFileService fileService,
            IFileSaveDialogService fileSaveDialogService,
            SecureNoteEncryptionService secureNoteEncryptionService,
            RemoteWorkspaceService remoteWorkspaceService,
            CompareTabController compareTab,
            ILanguageDetectionService languageDetectionService,
            StatusBarController statusBarController,
            Func<OpenedTab, bool> isTabOpen,
            Func<string, EditorDocumentSession?> sessionProvider,
            Func<string, (WebView2 WebView, CustomEditorBridge Bridge)?> bridgeProvider,
            Action<OpenedTab> cleanDirtyStateOnOtherTabs,
            Action<OpenedTab> updateLanguageUi,
            Func<Task> refreshGitStatusAsync,
            Action updateWindowTitle,
            Action<string> addRecentFile,
            Func<string> currentFolderProvider,
            Action<string> reloadDirectoryRoot,
            Func<string, string, string> getString,
            Action<string, string> showErrorMessage,
            Func<OpenedTab, Task<bool>>? saveNotebookAsync = null)
        {
            _owner = owner;
            _fileService = fileService;
            _fileSaveDialogService = fileSaveDialogService;
            _secureNoteEncryptionService = secureNoteEncryptionService;
            _remoteWorkspaceService = remoteWorkspaceService;
            _compareTab = compareTab;
            _languageDetectionService = languageDetectionService;
            _statusBarController = statusBarController;
            _isTabOpen = isTabOpen;
            _sessionProvider = sessionProvider;
            _bridgeProvider = bridgeProvider;
            _cleanDirtyStateOnOtherTabs = cleanDirtyStateOnOtherTabs;
            _updateLanguageUi = updateLanguageUi;
            _refreshGitStatusAsync = refreshGitStatusAsync;
            _updateWindowTitle = updateWindowTitle;
            _addRecentFile = addRecentFile;
            _currentFolderProvider = currentFolderProvider;
            _reloadDirectoryRoot = reloadDirectoryRoot;
            _getString = getString;
            _showErrorMessage = showErrorMessage;
            _saveNotebookAsync = saveNotebookAsync;
        }

        public Task<bool> SaveAsync(OpenedTab tab) =>
            _saveCoordinator.RunAsync(tab, () => SaveCoreAsync(tab));

        private async Task<bool> SaveCoreAsync(OpenedTab tab)
        {
            if (!_isTabOpen(tab))
            {
                return false;
            }

            if (tab.IsReadOnlyViewer && !tab.IsHexViewer && !tab.IsNotebookViewer)
            {
                return false;
            }

            if (tab.IsNotebookViewer)
            {
                if (_saveNotebookAsync != null && await _saveNotebookAsync(tab))
                {
                    tab.IsDirty = false;
                    _cleanDirtyStateOnOtherTabs(tab);
                    await CompleteSuccessfulSaveAsync(tab, syncLineEnding: false);
                    return true;
                }
                return false;
            }

            if (string.IsNullOrEmpty(tab.FilePath) && !TryChooseSavePath(tab, await GetSaveInitialDirectoryAsync()))
            {
                return false;
            }

            try
            {
                if (await SaveTabContentAndUploadAsync(tab))
                {
                    tab.IsDirty = false;
                    _cleanDirtyStateOnOtherTabs(tab);
                }
                await CompleteSuccessfulSaveAsync(tab, syncLineEnding: true);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                _showErrorMessage(_getString("SaveFailedTitle", "저장 실패"), ex.Message);
                return false;
            }
        }

        public Task<bool> SaveAsAsync(OpenedTab tab) =>
            _saveCoordinator.RunAsync(tab, () => SaveAsCoreAsync(tab));

        private async Task<bool> SaveAsCoreAsync(OpenedTab tab)
        {
            if (!_isTabOpen(tab))
            {
                return false;
            }

            if (tab.IsReadOnlyViewer && !tab.IsReadOnlyTextFile && !tab.IsHexViewer && !tab.IsNotebookViewer)
            {
                return false;
            }

            string? initialDir = await GetSaveInitialDirectoryAsync(tab);
            if (initialDir == null && !string.IsNullOrEmpty(tab.FilePath) && !tab.IsArchiveEntry)
            {
                initialDir = Path.GetDirectoryName(tab.FilePath);
            }

            string? oldFilePath = tab.FilePath;
            string oldTitle = tab.Title;
            string oldLanguage = tab.Language;
            string oldEncodingName = tab.EncodingName;
            bool oldIsReadOnlyTextFile = tab.IsReadOnlyTextFile;
            DocumentOrigin oldOrigin = tab.Origin;
            if (!TryChooseSavePath(tab, initialDir))
            {
                return false;
            }

            try
            {
                ClearArchiveReadOnlyState(tab);
                tab.SetLocalFileOrigin(tab.FilePath!);
                if (tab.IsNotebookViewer)
                {
                    if (_saveNotebookAsync != null && await _saveNotebookAsync(tab))
                    {
                        tab.IsDirty = false;
                        _cleanDirtyStateOnOtherTabs(tab);
                        await CompleteSuccessfulSaveAsync(tab, syncLineEnding: false);
                        return true;
                    }
                    return false;
                }

                if (await SaveTabContentAndUploadAsync(tab))
                {
                    tab.IsDirty = false;
                    _cleanDirtyStateOnOtherTabs(tab);
                }
                await CompleteSuccessfulSaveAsync(tab, syncLineEnding: false);
                return true;
            }
            catch (OperationCanceledException)
            {
                tab.FilePath = oldFilePath;
                tab.Title = oldTitle;
                tab.Language = oldLanguage;
                tab.EncodingName = oldEncodingName;
                tab.IsReadOnlyTextFile = oldIsReadOnlyTextFile;
                tab.SetOrigin(oldOrigin);
                return false;
            }
            catch (Exception ex)
            {
                tab.FilePath = oldFilePath;
                tab.Title = oldTitle;
                tab.Language = oldLanguage;
                tab.EncodingName = oldEncodingName;
                tab.IsReadOnlyTextFile = oldIsReadOnlyTextFile;
                tab.SetOrigin(oldOrigin);
                _showErrorMessage(
                    _getString("SaveFile", "저장") + " - " + _getString("SaveAsFile", "다른 이름으로 저장"),
                    ex.Message);
                return false;
            }
        }

        private async Task<string?> GetSaveInitialDirectoryAsync()
        {
            string? currentFolderPath = _currentFolderProvider();
            if (!string.IsNullOrEmpty(currentFolderPath) && await Task.Run(() => Directory.Exists(currentFolderPath)))
            {
                return currentFolderPath;
            }

            return null;
        }

        private async Task<string?> GetSaveInitialDirectoryAsync(OpenedTab tab)
        {
            if (tab.IsArchiveEntry &&
                !string.IsNullOrWhiteSpace(tab.ArchiveSourcePath))
            {
                string? archiveDirectory = Path.GetDirectoryName(tab.ArchiveSourcePath);
                if (!string.IsNullOrWhiteSpace(archiveDirectory) && await Task.Run(() => Directory.Exists(archiveDirectory)))
                {
                    return archiveDirectory;
                }
            }

            return await GetSaveInitialDirectoryAsync();
        }

        private bool TryChooseSavePath(OpenedTab tab, string? initialDir)
        {
            string suggestedName = GetSuggestedSaveName(tab);
            string? selectedPath = _fileSaveDialogService.ShowSaveDialog(_owner, suggestedName, initialDir);
            if (string.IsNullOrEmpty(selectedPath))
            {
                return false;
            }

            ApplySavePathToTab(tab, selectedPath);
            return true;
        }

        private static string GetSuggestedSaveName(OpenedTab tab)
        {
            if (tab.IsArchiveEntry &&
                !string.IsNullOrWhiteSpace(tab.ArchiveEntryPath))
            {
                string archiveEntryFileName = Path.GetFileName(tab.ArchiveEntryPath.Replace('/', Path.DirectorySeparatorChar));
                if (!string.IsNullOrWhiteSpace(archiveEntryFileName))
                {
                    return archiveEntryFileName;
                }
            }

return tab.FilePath != null
                ? Path.GetFileName(tab.FilePath)
                : tab.Title;
        }

        private void ApplySavePathToTab(OpenedTab tab, string selectedPath)
        {
            tab.FilePath = selectedPath;
            tab.Title = Path.GetFileName(selectedPath);
            tab.Language = _languageDetectionService.GetEditorLanguageName(selectedPath);
            tab.IsLanguageManuallySelected = false;
            if (string.IsNullOrWhiteSpace(tab.EncodingName))
            {
                tab.EncodingName = "UTF-8";
            }
        }

        private static void ClearArchiveReadOnlyState(OpenedTab tab)
        {
            if (!tab.IsReadOnlyTextFile)
            {
                return;
            }

            tab.IsReadOnlyTextFile = false;
        }

        private async Task<long?> FlushTabEditorBeforeSaveAsync(OpenedTab tab)
        {
            var bridgeGroup = _bridgeProvider(tab.Id);
            if (bridgeGroup?.Bridge != null)
            {
                long? version = await bridgeGroup.Value.Bridge.FlushPendingEditForSaveAsync();
                if (version == null)
                {
                    throw new InvalidOperationException(_getString(
                        "SaveEditorFlushFailed",
                        "편집 입력을 확정하지 못해 저장을 취소했습니다. 다시 시도해 주세요."));
                }
                return version;
            }
            return null;
        }

        private async Task<EditorSaveCheckpoint?> SaveTabContentAsync(OpenedTab tab)
        {
            long? flushedDocumentVersion = await FlushTabEditorBeforeSaveAsync(tab);

            var session = _sessionProvider(tab.Id);
            if (session != null && flushedDocumentVersion is long expectedVersion)
            {
                bool reachedVersion = await session.WaitForDocumentVersionAsync(expectedVersion);
                if (!reachedVersion)
                {
                    throw new InvalidOperationException(_getString(
                        "SaveEditorFlushFailed",
                        "편집 입력을 확정하지 못해 저장을 취소했습니다. 다시 시도해 주세요."));
                }
            }
            EditorSaveCheckpoint? checkpoint = session?.CaptureSaveCheckpoint();
            if (tab.IsEncrypted)
            {
                string? password = tab.EncryptionPassword;
                if (string.IsNullOrWhiteSpace(password))
                {
                    throw new InvalidOperationException(_getString("EncryptedTabMissingPassword", "암호화된 탭의 암호가 없습니다. 파일을 다시 열어 암호를 입력해 주세요."));
                }

                string text = session != null ? (session.Model is HexDumpTextModel ? string.Empty : session.GetText()) : tab.ContentPreview;
                await _secureNoteEncryptionService.SaveEncryptedTextFileAsync(tab.FilePath!, text, password);
                tab.ContentPreview = session != null && session.Model is HexDumpTextModel
                    ? string.Empty
                    : session?.GetText(120_000) ?? tab.ContentPreview;
                return checkpoint;
            }

            if (session != null)
            {
                using var cancellation = new CancellationTokenSource();
                bool saveProgressActive = true;
                var progress = new Progress<TextOperationProgress>(value =>
                {
                    if (saveProgressActive)
                    {
                        _statusBarController.ShowTextOperationProgress(
                            "save",
                            value,
                            cancellation.Cancel);
                    }
                });
                try
                {
                    await session.SaveAsync(
                        tab.FilePath!,
                        tab.EncodingName,
                        cancellation.Token,
                        progress);
                }
                finally
                {
                    saveProgressActive = false;
                    _statusBarController.HideTextOperationProgress();
                }
                tab.ContentPreview = session.Model is HexDumpTextModel ? string.Empty : session.GetText(120_000);
                return checkpoint;
            }

            await _fileService.SaveTextFileAsync(tab.FilePath!, tab.ContentPreview, tab.EncodingName);
            return checkpoint;
        }

        private async Task<bool> SaveTabContentAndUploadAsync(OpenedTab tab)
        {
            var session = _sessionProvider(tab.Id);
            string? filePath = tab.FilePath;
            string encodingName = tab.EncodingName;
            string? lineEnding = session?.Model.LineEnding;
            EditorSaveCheckpoint? checkpoint = await SaveTabContentAsync(tab);
            if (!string.IsNullOrWhiteSpace(tab.RemotePath))
            {
                string remotePath = tab.RemotePath;
                try
                {
                    await _remoteWorkspaceService.SaveRemoteFileAsync(filePath!, remotePath);
                }
                catch (RemoteFileConflictException) when (!tab.IsEncrypted && !tab.IsHexViewer)
                {
                    await _compareTab.ShowRemoteConflictAsync(_remoteWorkspaceService, remotePath, filePath!);
                    throw;
                }
            }
            if (session != null && checkpoint != null && ReferenceEquals(session, _sessionProvider(tab.Id)) &&
                tab.FilePath == filePath)
            {
                session.CompleteSaveCheckpoint(checkpoint);
            }
            // Input can continue while cloud I/O is pending. Never mark those
            // newer edits (including edits in a shared view) as already saved.
            return ReferenceEquals(session, _sessionProvider(tab.Id)) &&
                session?.DocumentVersion == checkpoint?.Version &&
                tab.FilePath == filePath && tab.EncodingName == encodingName &&
                session?.Model.LineEnding == lineEnding;
        }

        private async Task CompleteSuccessfulSaveAsync(OpenedTab tab, bool syncLineEnding)
        {
            _statusBarController.UpdateFileStats(tab);
            _statusBarController.UpdateTotalLines(tab);
            _updateLanguageUi(tab);
            _statusBarController.SyncEncodingCombo(tab);
            if (syncLineEnding)
            {
                _statusBarController.SyncLineEndingText(tab);
            }

            await _refreshGitStatusAsync();
            _updateWindowTitle();

            if (!string.IsNullOrEmpty(tab.FilePath))
            {
                _addRecentFile(tab.RemotePath ?? tab.FilePath);
            }

            string currentFolderPath = _currentFolderProvider();
            if (!string.IsNullOrEmpty(currentFolderPath) &&
                await Task.Run(() => Directory.Exists(currentFolderPath)) &&
                string.Equals(currentFolderPath, _currentFolderProvider(), StringComparison.OrdinalIgnoreCase))
            {
                _reloadDirectoryRoot(currentFolderPath);
            }
        }
    }
}
