using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using TxtAIEditor.Core.Interfaces;
using TxtAIEditor.Core.Models;
using TxtAIEditor.Core.Services;
using TxtAIEditor.ViewModels;

namespace TxtAIEditor.Controls
{
    public sealed class MainWindowStartupController
    {
        private readonly Window _window;
        private readonly ISettingsService _settingsService;
        private readonly MainWindowViewModel _viewModel;
        private readonly EditorWorkspacePane _editorWorkspace;
        private readonly TopCommandBarPane _topToolbar;
        private readonly ToggleButton _leftPanelToggle;
        private readonly ToggleButton _rightPanelToggle;
        private readonly MarkdownToolbarControl _markdownToolbar;
        private readonly RightSidebarPane _rightSidebar;
        private readonly ComboBox _previewModeCombo;
        private readonly DispatcherTimer _gitAutoRefreshTimer;
        private readonly LivePreviewController _livePreviewController;
        private readonly SnippetsController _snippetsController;
        private readonly FavoritesRecentController _favoritesRecentController;
        private readonly Func<string> _getCurrentRepoPath;
        private readonly Func<string, bool, Task> _navigateExplorerToFolderAsync;
        private readonly Action<bool> _setExplorerTreeMode;
        private readonly Func<string, Task> _loadFileIntoTabAsync;
        private readonly Action _openNewTab;
        private readonly Action<bool> _applyLeftSidebarVisibility;
        private readonly Action<bool> _applyPreviewVisibility;
        private readonly Action<EditorSettings> _applySavedPanelWidths;
        private readonly Action<EditorSettings> _applyUiPersonalization;
        private readonly Action _localizeUi;
        private readonly Action<EditorSettings> _applyToolbarSettings;
        private readonly Action<EditorSettings> _applyStatusBarUsageSettings;
        private readonly Action _syncAgentSettingsAfterLoad;
        private readonly Func<Task> _refreshGitStatusUiAsync;
        private readonly Action _updateAutoSaveStatus;
        private readonly Func<string, string, string> _getString;
        private readonly Action<string, string> _showErrorMessage;
        private bool _initializePreviewAfterStartup;

        public MainWindowStartupController(
            Window window,
            ISettingsService settingsService,
            MainWindowViewModel viewModel,
            EditorWorkspacePane editorWorkspace,
            TopCommandBarPane topToolbar,
            ToggleButton leftPanelToggle,
            ToggleButton rightPanelToggle,
            MarkdownToolbarControl markdownToolbar,
            RightSidebarPane rightSidebar,
            ComboBox previewModeCombo,
            DispatcherTimer gitAutoRefreshTimer,
            LivePreviewController livePreviewController,
            SnippetsController snippetsController,
            FavoritesRecentController favoritesRecentController,
            Func<string> getCurrentRepoPath,
            Func<string, bool, Task> navigateExplorerToFolderAsync,
            Action<bool> setExplorerTreeMode,
            Func<string, Task> loadFileIntoTabAsync,
            Action openNewTab,
            Action<bool> applyLeftSidebarVisibility,
            Action<bool> applyPreviewVisibility,
            Action<EditorSettings> applySavedPanelWidths,
            Action<EditorSettings> applyUiPersonalization,
            Action localizeUi,
            Action<EditorSettings> applyToolbarSettings,
            Action<EditorSettings> applyStatusBarUsageSettings,
            Action syncAgentSettingsAfterLoad,
            Func<Task> refreshGitStatusUiAsync,
            Action updateAutoSaveStatus,
            Func<string, string, string> getString,
            Action<string, string> showErrorMessage)
        {
            _window = window;
            _settingsService = settingsService;
            _viewModel = viewModel;
            _editorWorkspace = editorWorkspace;
            _topToolbar = topToolbar;
            _leftPanelToggle = leftPanelToggle;
            _rightPanelToggle = rightPanelToggle;
            _markdownToolbar = markdownToolbar;
            _rightSidebar = rightSidebar;
            _previewModeCombo = previewModeCombo;
            _gitAutoRefreshTimer = gitAutoRefreshTimer;
            _livePreviewController = livePreviewController;
            _snippetsController = snippetsController;
            _favoritesRecentController = favoritesRecentController;
            _getCurrentRepoPath = getCurrentRepoPath;
            _navigateExplorerToFolderAsync = navigateExplorerToFolderAsync;
            _setExplorerTreeMode = setExplorerTreeMode;
            _loadFileIntoTabAsync = loadFileIntoTabAsync;
            _openNewTab = openNewTab;
            _applyLeftSidebarVisibility = applyLeftSidebarVisibility;
            _applyPreviewVisibility = applyPreviewVisibility;
            _applySavedPanelWidths = applySavedPanelWidths;
            _applyUiPersonalization = applyUiPersonalization;
            _localizeUi = localizeUi;
            _applyToolbarSettings = applyToolbarSettings;
            _applyStatusBarUsageSettings = applyStatusBarUsageSettings;
            _syncAgentSettingsAfterLoad = syncAgentSettingsAfterLoad;
            _refreshGitStatusUiAsync = refreshGitStatusUiAsync;
            _updateAutoSaveStatus = updateAutoSaveStatus;
            _getString = getString;
            _showErrorMessage = showErrorMessage;
        }

        public async Task InitializeAsync(bool openStartupTargets = true)
        {
            try
            {
                var startupPaths = ParseStartupPaths(Environment.GetCommandLineArgs());

                await LoadSettingsAsync();
                LoadRecentFilesForStartup();
                ApplyInitialShellState();

                if (openStartupTargets)
                {
                    await OpenStartupTargetsAsync(startupPaths);
                }
                QueueDeferredUserContentIndexes();

                if (!string.IsNullOrEmpty(_getCurrentRepoPath()))
                {
                    _ = _refreshGitStatusUiAsync();
                    _gitAutoRefreshTimer.Start();
                }

                _updateAutoSaveStatus();
                if (_initializePreviewAfterStartup)
                {
                    QueuePreviewInitialization();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Startup initialization failed: {ex.Message}");
                if (_viewModel.Tabs.Count == 0)
                {
                    _openNewTab();
                }

                _showErrorMessage(_getString("StartupOpenFailedTitle", "시작 파일 열기 실패"), ex.Message);
            }
        }

        private async Task LoadSettingsAsync()
        {
            if (!_settingsService.IsLoaded)
            {
                await _settingsService.LoadSettingsAsync();
                WindowPlacementService.ApplySavedWindowPlacement(_window.AppWindow, _settingsService.CurrentSettings);
            }

            _editorWorkspace.ApplyTerminalSettings(_settingsService.CurrentSettings);
            _rightSidebar.AgentPane.ApplySettings(_settingsService.CurrentSettings);
            _applyStatusBarUsageSettings(_settingsService.CurrentSettings);
            _syncAgentSettingsAfterLoad();
        }

        private void LoadRecentFilesForStartup()
        {
            _favoritesRecentController.LoadRecentFiles();
        }

        private void QueueDeferredUserContentIndexes()
        {
            async Task LoadDeferredIndexes()
            {
                try
                {
                    await _snippetsController.LoadAsync();
                    _favoritesRecentController.RefreshFavorites();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Deferred startup content load failed: {ex.Message}");
                }
            }

            if (!_window.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => _ = AppErrorHandler.RunAsync(LoadDeferredIndexes)))
            {
                _ = AppErrorHandler.RunAsync(LoadDeferredIndexes);
            }
        }

        private void ApplyInitialShellState()
        {
            var settings = _settingsService.CurrentSettings;
            if (_window is MainWindow mainWindow)
            {
                mainWindow.ScrollSyncEnabled = settings.ScrollSyncEnabled;
            }
            _topToolbar.WordWrapIsChecked = settings.WordWrap;
            _applySavedPanelWidths(settings);
            _leftPanelToggle.IsChecked = settings.LeftSidebarVisible;
            _applyLeftSidebarVisibility(settings.LeftSidebarVisible);

            bool rightPanelVisible = settings.RightSidebarVisible && settings.DefaultMarkdownEnabled;
            _initializePreviewAfterStartup = rightPanelVisible;
            _rightPanelToggle.IsChecked = rightPanelVisible;
            _applyPreviewVisibility(rightPanelVisible);

            _topToolbar.MarkdownToolbarIsChecked = settings.DefaultMarkdownToolbarEnabled;
            _markdownToolbar.Visibility = settings.DefaultMarkdownToolbarEnabled ? Visibility.Visible : Visibility.Collapsed;
            _rightSidebar.RestoreSelectedTab(settings.RightSidebarSelectedTab);
            _previewModeCombo.SelectedIndex = 0;

            _applyUiPersonalization(settings);
            _localizeUi();
            _applyToolbarSettings(settings);

            if (settings.StartInTreeMode)
            {
                _setExplorerTreeMode(true);
            }
        }

        private async Task OpenStartupTargetsAsync(StartupPaths startupPaths)
        {
            bool hasArchive = startupPaths.Files.Any(ArchiveExplorerService.IsSupportedArchivePath);

            if (startupPaths.Folders.Count > 0 && !hasArchive)
            {
                NavigateStartupFolderWithoutBlocking(startupPaths.Folders[0]);
            }

            if (startupPaths.Files.Count > 0)
            {
                if (startupPaths.Folders.Count == 0 && !hasArchive)
                {
                    NavigateToFirstFileFolder(startupPaths.Files[0]);
                }

                foreach (string filePath in startupPaths.Files)
                {
                    await _loadFileIntoTabAsync(filePath);
                }
            }
            else if (startupPaths.Folders.Count == 0)
            {
                if (_viewModel.Tabs.Count == 0)
                {
                    _openNewTab();
                }

                string homeFolder = _settingsService.CurrentSettings.HomeFolderPath;
                if (string.IsNullOrWhiteSpace(homeFolder) || !Directory.Exists(homeFolder))
                {
                    homeFolder = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                }
                NavigateStartupFolderWithoutBlocking(homeFolder);
            }
        }

        private void NavigateToFirstFileFolder(string filePath)
        {
            string? folderPath = Path.GetDirectoryName(filePath);
            if (string.IsNullOrEmpty(folderPath))
            {
                return;
            }

            try
            {
                if (Directory.Exists(folderPath))
                {
                    NavigateStartupFolderWithoutBlocking(folderPath);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to navigate startup folder '{folderPath}': {ex.Message}");
            }
        }

        private void NavigateStartupFolderWithoutBlocking(string folderPath)
        {
            bool revealInLeftPanel = _settingsService.CurrentSettings.LeftSidebarVisible;

            async Task NavigateAsync()
            {
                try
                {
                    await _navigateExplorerToFolderAsync(folderPath, revealInLeftPanel);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Startup folder navigation failed for '{folderPath}': {ex.Message}");
                }
            }

            if (!_window.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => _ = AppErrorHandler.RunAsync(NavigateAsync)))
            {
                _ = AppErrorHandler.RunAsync(NavigateAsync);
            }
        }

        private void QueuePreviewInitialization()
        {
            async Task InitializePreview()
            {
                try
                {
                    await Task.Delay(150);
                    await _livePreviewController.InitializeAsync();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Deferred preview initialization failed: {ex.Message}");
                }
            }

            if (!_window.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => _ = AppErrorHandler.RunAsync(InitializePreview)))
            {
                _ = AppErrorHandler.RunAsync(InitializePreview);
            }
        }

        private static StartupPaths ParseStartupPaths(string[]? args)
        {
            var files = new List<string>();
            var folders = new List<string>();

            if (args == null || args.Length <= 1)
            {
                return new StartupPaths(files, folders);
            }

            for (int i = 1; i < args.Length; i++)
            {
                string arg = args[i];
                if (arg.StartsWith("-") || arg.StartsWith("/"))
                {
                    continue;
                }

                try
                {
                    string path = arg.Trim('"', '\'');
                    if (string.IsNullOrWhiteSpace(path))
                    {
                        continue;
                    }

                    if (File.Exists(path))
                    {
                        files.Add(path);
                    }
                    else if (Directory.Exists(path))
                    {
                        folders.Add(path);
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Failed to pre-check command-line path '{arg}': {ex.Message}");
                }
            }

            return new StartupPaths(files, folders);
        }

        private sealed record StartupPaths(IReadOnlyList<string> Files, IReadOnlyList<string> Folders);
    }
}
