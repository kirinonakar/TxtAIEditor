using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using WinRT.Interop;
using TxtAIEditor.Controls;
using TxtAIEditor.Core.Models;
using TxtAIEditor.Core.Services;
using TxtAIEditor.Editor;
using TxtAIEditor.ViewModels;

namespace TxtAIEditor.Composition
{
    internal sealed class MainWindowRuntimeOperations :
        IMainWindowShellFacade,
        IMainWindowEditorFacade,
        IMainWindowDocumentFacade,
        IMainWindowPreviewFacade,
        IMainWindowAgentFacade,
        IMainWindowWorkspaceFacade,
        IMainWindowLifecycleFacade
    {
        private readonly MainWindow _window;
        private readonly MainWindowUiRefs _ui;
        private readonly MainWindowCommonServices _commonServices;
        private readonly MainWindowEditorServices _editorServices;
        private readonly MainWindowViewModel _viewModel;
        private readonly MainWindowState _state;
        private readonly Func<MainWindowControllers> _getControllers;
        private bool _startupInitializationComplete;

        public MainWindowRuntimeOperations(
            MainWindow window,
            MainWindowUiRefs ui,
            MainWindowCommonServices commonServices,
            MainWindowEditorServices editorServices,
            MainWindowViewModel viewModel,
            MainWindowState state,
            Func<MainWindowControllers> getControllers)
        {
            _window = window;
            _ui = ui;
            _commonServices = commonServices;
            _editorServices = editorServices;
            _viewModel = viewModel;
            _state = state;
            _getControllers = getControllers;
        }

        public bool IsStartupInitializationComplete => _startupInitializationComplete;

        public bool ScrollSyncEnabled
        {
            get => _state.ScrollSyncEnabled;
            set => _state.ScrollSyncEnabled = value;
        }

        private MainWindowControllers Controllers => _getControllers();

        public MainWindowHostFacades CreateHostFacades()
        {
            return new MainWindowHostFacades(
                this,
                this,
                this,
                this,
                this,
                this,
                this);
        }

        public async Task PrepareForInitialActivationAsync()
        {
            try
            {
                if (!_commonServices.SettingsService.IsLoaded)
                {
                    await _commonServices.SettingsService.LoadSettingsAsync();
                }

                WindowPlacementService.ApplySavedWindowPlacement(_window.AppWindow, _commonServices.SettingsService.CurrentSettings);
                SyncAgentSettingsAfterLoad();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to prepare initial window placement: {ex.Message}");
            }
        }

        public async Task InitializeStartupAsync(bool openStartupTargets = true)
        {
            try
            {
                await Controllers.Lifecycle.Startup.InitializeAsync(openStartupTargets);
            }
            finally
            {
                _startupInitializationComplete = true;
            }
        }

        public void SetCurrentFolderPath(string folderPath)
        {
            if (_state.CurrentFolderPath == folderPath)
            {
                return;
            }

            _state.CurrentFolderPath = folderPath;
            Controllers.Editor.HandleSearchFolderChanged();
            UpdateAutoSaveStatus();
            UpdateAllTabWorkspaceIndicators();
            Controllers.Agents.Composition.Agent.NotifyWorkspaceChanged();
            Controllers.Workspace.QueueGitStatusRefresh();

            if (!string.IsNullOrWhiteSpace(folderPath) && Directory.Exists(folderPath))
            {
                Controllers.Workspace.AddRecentFolder(folderPath);
            }
        }

        public Task NavigateExplorerToFolderAsync(string folderPath, bool revealInLeftPanel = true) =>
            Controllers.Workspace.NavigateExplorerToFolderAsync(folderPath, revealInLeftPanel);

        public void SetCurrentRepoPath(string repoPath)
        {
            if (_state.CurrentRepoPath == repoPath)
            {
                return;
            }

            _state.CurrentRepoPath = repoPath;
            UpdateAutoSaveStatus();
        }

        public OpenedTab OpenNewTab(
            string? filePath = null,
            string content = "",
            bool isReadOnly = false,
            string encodingName = "UTF-8",
            bool encodingWasAutoDetected = true,
            ITextModel? textModel = null,
            bool isEncrypted = false,
            string? encryptionPassword = null,
            string? language = null,
            bool isConvertedDocumentHtml = false)
        {
            return Controllers.Editor.OpenNewTab(
                filePath,
                content,
                isReadOnly,
                encodingName,
                encodingWasAutoDetected,
                textModel,
                isEncrypted,
                encryptionPassword,
                language: language,
                isConvertedDocumentHtml: isConvertedDocumentHtml);
        }

        public OpenedTab OpenNewTab(FileTabOpenRequest request)
        {
            return OpenNewTab(
                request.FilePath,
                request.Content,
                request.IsReadOnly,
                request.EncodingName,
                request.EncodingWasAutoDetected,
                request.TextModel,
                request.IsEncrypted,
                request.EncryptionPassword,
                request.Language,
                request.IsConvertedDocumentHtml);
        }

        public OpenedTab OpenGeneratedTab(string content) => OpenNewTab(null, content);

        public OpenedTab OpenEmptyTab() => OpenNewTab();

        public Task<bool> PrepareTabForTransferAsync(OpenedTab tab) =>
            Controllers.Editor.PrepareTabForTransferAsync(tab);

        public bool TryDetachTabForTransfer(OpenedTab tab, out EditorTabTransfer? transfer) =>
            Controllers.Editor.TryDetachTabForTransfer(tab, out transfer);

        public void AdoptTransferredTab(EditorTabTransfer transfer) =>
            Controllers.Editor.AdoptTransferredTab(transfer);

        public OpenedTab OpenPdfTab(string filePath) => Controllers.Editor.OpenPdfTab(filePath);

        public OpenedTab OpenOfficeDocumentTab(string filePath) => Controllers.Editor.OpenOfficeDocumentTab(filePath);

        public OpenedTab OpenHexTab(string filePath) => Controllers.Editor.OpenHexTab(filePath);

        public OpenedTab OpenNotebookTab(string filePath) => Controllers.Editor.OpenNotebookTab(filePath);

        public async Task OpenNotebookSourceTabAsync(string filePath) => await Controllers.Editor.OpenNotebookSourceTabAsync(filePath);

        public async Task OpenNotebookViewerTabAsync(string filePath) => await Controllers.Editor.OpenNotebookViewerTabAsync(filePath);

        public OpenedTab OpenImageTab(string filePath) => Controllers.Editor.OpenImageTab(filePath);

        public OpenedTab OpenMediaTab(string filePath) => Controllers.Editor.OpenMediaTab(filePath);

        public async Task SetHexViewModeAsync(OpenedTab tab, bool enabled)
        {
            try
            {
                await Controllers.Editor.SetHexViewModeAsync(tab, enabled);
            }
            catch (Exception ex)
            {
                Controllers.Shell.ShowErrorMessage(
                    GetLocalizedString("HexViewOpenFailedTitle", "Hex 보기 실패"),
                    ex.Message);
            }
        }

        public void SchedulePreview(OpenedTab tab) => Controllers.Preview.Schedule(tab);

        public void UpdateLivePreview(OpenedTab tab) => Controllers.Preview.Render(tab);

        public string GetPreviewBaseHref(OpenedTab tab) => Controllers.Preview.GetPreviewBaseHref(tab);

        public Task LoadFileIntoTabAsync(string filePath) => LoadFileIntoTabAsync(filePath, 0);

        public Task LoadFileIntoTabAsync(string filePath, int lineNumber) =>
            LoadFileIntoTabCoreAsync(filePath, lineNumber, preserveWorkspace: false);

        public Task LoadSearchResultIntoTabAsync(string filePath) =>
            LoadFileIntoTabCoreAsync(filePath, 0, preserveWorkspace: true);

        private async Task LoadFileIntoTabCoreAsync(string filePath, int lineNumber, bool preserveWorkspace)
        {
            if (!preserveWorkspace && Controllers.Workspace.TryOpenArchive(filePath))
            {
                return;
            }

            var loadedTab = await Controllers.Workspace.LoadFileAsync(filePath, preserveWorkspace);
            if (loadedTab != null)
            {
                ActivateLoadedTab(loadedTab);
            }

            if (lineNumber >= 1)
            {
                await Task.Delay(250);
                await Controllers.Preview.RevealFileLineAsync(filePath, lineNumber);
            }
        }

        public async Task<AgentOpenFileResult> LoadFileIntoTabForAgentAsync(string filePath)
        {
            var loadResult = await Controllers.Workspace.LoadFileWithResultAsync(filePath);
            if (!loadResult.Success || loadResult.Tab == null)
            {
                return AgentOpenFileResult.Failed(
                    filePath,
                    string.IsNullOrWhiteSpace(loadResult.ErrorMessage)
                        ? "file could not be opened in the editor."
                        : loadResult.ErrorMessage);
            }

            ActivateLoadedTab(loadResult.Tab);

            return loadResult.ActivatedExistingTab
                ? AgentOpenFileResult.ActivatedExisting(loadResult.FullPath)
                : AgentOpenFileResult.Opened(loadResult.FullPath);
        }

        public void UpdateRightPanelSelectionContext(string selectedText, OpenedTab tab, int startLine, int endLine)
        {
            Controllers.Agents.SetSelectionContext(selectedText, tab, startLine, endLine);
            if (string.IsNullOrEmpty(selectedText))
            {
                _ui.PreviewGrid.SelectionStats.Text = GetLocalizedString("SelectionNoneBlocked", "선택 영역: 없음 (전체 파일의 경우 파일 추가 사용)");
            }
            else
            {
                string fmt = GetLocalizedString("SelectionStats", "선택 영역: {0} 글자 수 (약 {1} 토큰)");
                _ui.PreviewGrid.SelectionStats.Text = string.Format(fmt, selectedText.Length.ToString("N0"), StatusBarController.EstimateTokenCount(selectedText).ToString("N0"));
            }

            Controllers.Shell.UpdateSelectionStats(selectedText);
        }

        public void ShowLeftSidebarPage(int index) => Controllers.Editor.ShowLeftSidebarPage(index);

        public void EnsureLeftPanelVisible() => Controllers.Editor.EnsureLeftPanelVisible();

        public void FocusSearchPanel() => Controllers.Editor.FocusSearchPanel();

        public void ToggleMaximize() => MainWindowLayoutOperations.ToggleMaximize(_window.AppWindow);

        public string GetLocalizedString(string key, string fallback)
        {
            return _commonServices.LocalizationService.GetString(key, fallback);
        }

        public void LocalizeUi() => Controllers.Lifecycle.Settings.LocalizeUi();

        public async Task SyncSnippetsToOpenEditorsAsync()
        {
            var snippets = _editorServices.SnippetService.GetSnippets();
            var autocompleteWords = _editorServices.SnippetService.GetAutocompleteWords();
            foreach (var grp in _state.TabBridges.Values)
            {
                if (grp.Bridge != null)
                {
                    await grp.Bridge.UpdateSnippetsAsync(snippets, autocompleteWords);
                }
            }
        }

        public void RefreshActivePreview() => Controllers.Preview.RefreshActivePreview();

        public Task OpenShellPathAsync(string path)
        {
            return Controllers.Workspace.OpenShellPathAsync(
                path,
                Controllers.Shell,
                LoadFileIntoTabAsync);
        }

        public IReadOnlyList<AgentFileEditPreview> GetAgentSessionEdits()
        {
            return Controllers.Agents.GetSessionEdits();
        }

        public void CloseTabAndCleanup(OpenedTab tab, TabViewItem tabItem)
        {
            Controllers.Editor.ForgetHexViewState(tab.Id);
            Controllers.Documents.CloseAndCleanup(tab, tabItem);
        }

        public void CloseReadOnlyViewer(string tabId)
        {
            Controllers.Preview.CloseReadOnlyViewer(tabId);
        }

        public void MarkTabDirtyFromStatusBar(OpenedTab tab)
        {
            var tabItem = _ui.EditorTabView.TabItems.Cast<TabViewItem>().FirstOrDefault(t => t.Tag as string == tab.Id)
                       ?? _ui.EditorTabView2.TabItems.Cast<TabViewItem>().FirstOrDefault(t => t.Tag as string == tab.Id);
            if (tabItem != null)
            {
                Controllers.Editor.MarkTabDirty(tab, tabItem);
            }
            else
            {
                tab.IsDirty = true;
            }
        }

        public async Task ReloadTabWithEncodingAsync(OpenedTab tab, string encodingName)
        {
            if (tab.IsReadOnlyViewer && !tab.IsReadOnlyTextFile)
            {
                Controllers.Shell.UpdateReadOnlyTabStatus(tab);
                UpdateLanguageUi(tab);
                UpdateWindowTitle();
                return;
            }

            await Controllers.Editor.ReloadWithEncodingAsync(tab, encodingName);
        }

        public void HandleGitFileRestored(object? sender, string filePath)
        {
            _window.DispatcherQueue.TryEnqueue(async () =>
            {
                var tabsToProcess = _viewModel.Tabs.Where(t =>
                    !string.IsNullOrEmpty(t.FilePath) &&
                    (
                        (!string.IsNullOrEmpty(filePath) && t.FilePath.Equals(filePath, StringComparison.OrdinalIgnoreCase)) ||
                        (string.IsNullOrEmpty(filePath) && !string.IsNullOrEmpty(_state.CurrentRepoPath) && t.FilePath.StartsWith(_state.CurrentRepoPath, StringComparison.OrdinalIgnoreCase))
                    )
                ).ToList();

                foreach (var tab in tabsToProcess)
                {
                    if (!File.Exists(tab.FilePath))
                    {
                        var tabItem = _ui.EditorTabView.TabItems.Cast<TabViewItem>().FirstOrDefault(t => t.Tag as string == tab.Id)
                                   ?? _ui.EditorTabView2.TabItems.Cast<TabViewItem>().FirstOrDefault(t => t.Tag as string == tab.Id);
                        if (tabItem != null)
                        {
                            CloseTabAndCleanup(tab, tabItem);
                        }
                    }
                    else
                    {
                        await ReloadTabWithEncodingAsync(tab, tab.EncodingName);
                    }
                }

                if (!string.IsNullOrEmpty(_state.CurrentFolderPath) && Directory.Exists(_state.CurrentFolderPath))
                {
                    Controllers.Workspace.RefreshCurrentFolder(_state.CurrentFolderPath);
                }
            });
        }

        public void InitializePickerWindow(object picker)
        {
            IntPtr hwnd = WindowNative.GetWindowHandle(_window);
            InitializeWithWindow.Initialize(picker, hwnd);
        }

        public void UpdateWindowTitle() => Controllers.Shell.UpdateWindowTitle();

        public Task<bool> SaveTabAsync(OpenedTab tab) => Controllers.Documents.SaveAsync(tab);

        public void CloseActiveTab()
        {
            Controllers.Documents.CloseActive(Controllers.Shell.GetCurrentActiveTabView());
        }

        public void MoveActiveTabLeft()
        {
            Controllers.Documents.MoveActiveTabLeft();
            FocusActiveTabBody();
        }

        public void MoveActiveTabRight()
        {
            Controllers.Documents.MoveActiveTabRight();
            FocusActiveTabBody();
        }

        private void FocusActiveTabBody()
        {
            var activeTabView = Controllers.Shell.GetCurrentActiveTabView();
            if (activeTabView.SelectedItem is not TabViewItem tabItem ||
                tabItem.Tag is not string tabId)
            {
                return;
            }

            FocusTabBody(activeTabView, tabItem, tabId);
            _window.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                FocusTabBody(activeTabView, tabItem, tabId);
                _window.DispatcherQueue.TryEnqueue(
                    DispatcherQueuePriority.Low,
                    () => FocusTabBody(activeTabView, tabItem, tabId));
            });
        }

        private void FocusTabBody(TabView tabView, TabViewItem tabItem, string tabId)
        {
            if (!ReferenceEquals(tabView.SelectedItem, tabItem) ||
                tabItem.Tag is not string selectedTabId ||
                !string.Equals(selectedTabId, tabId, StringComparison.Ordinal))
            {
                return;
            }

            if (_state.TabBridges.TryGetValue(tabId, out var bridgeGroup))
            {
                if (bridgeGroup.WebView.IsLoaded && bridgeGroup.WebView.CoreWebView2 != null)
                {
                    bridgeGroup.WebView.Focus(FocusState.Programmatic);
                    _ = bridgeGroup.Bridge?.FocusAsync();
                }
                return;
            }

            if (tabItem.Content is DependencyObject content && FindWebView(content) is WebView2 webView)
            {
                webView.Focus(FocusState.Programmatic);
            }
        }

        private static WebView2? FindWebView(DependencyObject root)
        {
            if (root is WebView2 webView)
            {
                return webView;
            }

            int childCount = VisualTreeHelper.GetChildrenCount(root);
            for (int index = 0; index < childCount; index++)
            {
                if (FindWebView(VisualTreeHelper.GetChild(root, index)) is WebView2 childWebView)
                {
                    return childWebView;
                }
            }

            return null;
        }

        public void SetTrayMemoryMode(bool enabled)
        {
            var level = enabled ? CoreWebView2MemoryUsageTargetLevel.Low : CoreWebView2MemoryUsageTargetLevel.Normal;
            foreach (TabView tabView in new[] { _ui.EditorTabView, _ui.EditorTabView2 })
            {
                // Inactive tabs can be disconnected from the window's visual tree.
                foreach (object item in tabView.TabItems)
                {
                    if (item is not TabViewItem tab) continue;
                    if (tab.Tag is string tabId && _state.TabBridges.TryGetValue(tabId, out var editor))
                    {
                        if (enabled) editor.Bridge?.ReleaseHighlightCache();
                        SetMemoryTarget(editor.WebView, level);
                    }
                    else if (tab.Content is DependencyObject content)
                    {
                        SetMemoryTarget(FindWebView(content), level);
                    }
                }
            }

            SetMemoryTarget(_ui.PreviewGrid.PreviewWebViewControlIfCreated, level);
            SetMemoryTarget(_ui.TerminalPane.TerminalWebViewControl, level);
        }

        private static void SetMemoryTarget(WebView2? view, CoreWebView2MemoryUsageTargetLevel level)
        {
            if (view == null) return;

            try
            {
                view.CoreWebView2Initialized -= ApplyLowMemoryTargetOnInitialization;
                if (view.CoreWebView2 is { } core)
                {
                    core.MemoryUsageTargetLevel = level;
                }
                else if (level == CoreWebView2MemoryUsageTargetLevel.Low)
                {
                    view.CoreWebView2Initialized += ApplyLowMemoryTargetOnInitialization;
                }
            }
            catch (Exception ex) when (AppErrorHandler.IsRecoverable(ex))
            {
                System.Diagnostics.Debug.WriteLine($"Failed to set WebView2 memory target: {ex.Message}");
            }
        }

        private static void ApplyLowMemoryTargetOnInitialization(WebView2 view, CoreWebView2InitializedEventArgs args)
        {
            if (args.Exception == null)
            {
                SetMemoryTarget(view, CoreWebView2MemoryUsageTargetLevel.Low);
            }
        }

        public async Task HandleAppWindowClosingAsync(
            Microsoft.UI.Windowing.AppWindowClosingEventArgs args,
            bool saveUiLayoutSettings = true)
        {
            await Controllers.Documents.HandleWindowClosingAsync(args, saveUiLayoutSettings);
        }

        public Task SaveUiLayoutSettingsAsync() => Controllers.Shell.SaveUiLayoutSettingsAsync();

        public bool HasUnsavedChanges() => Controllers.Documents.HasUnsavedChanges();

        public Task RequestWindowCloseAsync(bool saveUiLayoutSettings = true) =>
            Controllers.Documents.RequestWindowCloseAsync(saveUiLayoutSettings);

        public EditorSettings CurrentSettings => _commonServices.SettingsService.CurrentSettings;

        public ElementTheme GetCurrentElementTheme()
        {
            if (string.Equals(_commonServices.SettingsService.CurrentSettings.Theme, "Light", StringComparison.OrdinalIgnoreCase))
            {
                return ElementTheme.Light;
            }

            if (string.Equals(_commonServices.SettingsService.CurrentSettings.Theme, "Dark", StringComparison.OrdinalIgnoreCase))
            {
                return ElementTheme.Dark;
            }

            return _window.Content is FrameworkElement element
                ? element.ActualTheme
                : ElementTheme.Default;
        }

        public void UpdateLanguageUi(OpenedTab tab) => Controllers.Shell.UpdateLanguage(tab);

        public async Task PerformLineNavigationAsync(string tabId, int targetLine)
        {
            await Controllers.Preview.RevealTabLineAsync(tabId, targetLine);
        }

        public void SyncAgentSettingsAfterLoad()
        {
            Controllers.Agents.SyncSettingsAfterLoad();
        }

        public void UpdateAutoSaveStatus()
        {
            Controllers.Documents.UpdateAutoSaveStatus();
        }

        public ExplorerItem? GetSelectedExplorerItem()
        {
            return _ui.LeftSidebar.FileList.SelectedItem as ExplorerItem;
        }

        private void ActivateLoadedTab(OpenedTab tab)
        {
            var tabView = Controllers.Shell.GetTabView(tab);
            var tabItem = tabView != null ? TabNavigationController.FindItem(tabView, tab.Id) : null;

            if (tabView != null && tabItem != null)
            {
                _ui.EditorWorkspace.ActiveTabView = tabView;
                if (!ReferenceEquals(tabView.SelectedItem, tabItem))
                {
                    tabView.SelectedItem = tabItem;
                }

                Controllers.Editor.QueueTabSelectionChanged(tabView, tabItem);
            }

            Controllers.Preview.Render(tab);
        }

        private void UpdateAllTabWorkspaceIndicators()
        {
            var folderPath = _state.CurrentFolderPath;
            UpdateTabViewWorkspaceIndicators(_ui.EditorTabView, folderPath);
            UpdateTabViewWorkspaceIndicators(_ui.EditorTabView2, folderPath);
        }

        private static void UpdateTabViewWorkspaceIndicators(TabView tabView, string folderPath)
        {
            foreach (var item in tabView.TabItems)
            {
                if (item is TabViewItem tabItem && tabItem.Header is TabHeaderControl header)
                {
                    header.SetWorkspaceFolderPath(folderPath);
                }
            }
        }
    }
}
