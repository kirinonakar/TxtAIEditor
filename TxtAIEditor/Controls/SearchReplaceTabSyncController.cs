using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TxtAIEditor.Core.Models;
using TxtAIEditor.Core.Interfaces;
using TxtAIEditor.Editor;
using TxtAIEditor.ViewModels;

namespace TxtAIEditor.Controls
{
    public sealed class SearchReplaceTabSyncController
    {
        private readonly MainWindowViewModel _viewModel;
        private readonly TabView _primaryTabView;
        private readonly TabView _secondaryTabView;
        private readonly Dictionary<string, (WebView2 WebView, CustomEditorBridge Bridge)> _tabBridges;
        private readonly Dictionary<string, EditorDocumentSession> _editorSessions;
        private readonly TabDirtyStateController _tabDirtyStateController;
        private readonly Func<OpenedTab?> _activeTabProvider;
        private readonly Func<string, Task> _loadSearchResultFileAsync;
        private readonly Action<OpenedTab> _updateLivePreview;
        private readonly EditorLineNavigationController _lineNavigationController;
        private readonly Func<OpenedTab, Task> _syncEditsToOtherTabsAsync;

        public SearchReplaceTabSyncController(
            MainWindowViewModel viewModel,
            TabView primaryTabView,
            TabView secondaryTabView,
            Dictionary<string, (WebView2 WebView, CustomEditorBridge Bridge)> tabBridges,
            Dictionary<string, EditorDocumentSession> editorSessions,
            TabDirtyStateController tabDirtyStateController,
            Func<OpenedTab?> activeTabProvider,
            Func<string, Task> loadSearchResultFileAsync,
            Action<OpenedTab> updateLivePreview,
            EditorLineNavigationController lineNavigationController,
            Func<OpenedTab, Task> syncEditsToOtherTabsAsync)
        {
            _viewModel = viewModel;
            _primaryTabView = primaryTabView;
            _secondaryTabView = secondaryTabView;
            _tabBridges = tabBridges;
            _editorSessions = editorSessions;
            _tabDirtyStateController = tabDirtyStateController;
            _activeTabProvider = activeTabProvider;
            _loadSearchResultFileAsync = loadSearchResultFileAsync;
            _updateLivePreview = updateLivePreview;
            _lineNavigationController = lineNavigationController;
            _syncEditsToOtherTabsAsync = syncEditsToOtherTabsAsync;
        }

        public async Task<FileSearchSummary> SearchOpenedFileAsync(
            OpenedTab tab,
            string query,
            FileSearchOptions options,
            IFileSearchService fileSearchService,
            Action<IReadOnlyList<SearchResultItem>> publishResults,
            CancellationToken cancellationToken)
        {
            if (!_editorSessions.TryGetValue(tab.Id, out var session))
            {
                return new FileSearchSummary();
            }

            if (_tabBridges.TryGetValue(tab.Id, out var bridgeGroup))
            {
                await bridgeGroup.Bridge.FlushPendingEditForSaveAsync();
            }

            cancellationToken.ThrowIfCancellationRequested();
            var regex = fileSearchService.BuildSearchRegex(query, options);
            string[] lines = session.Model.GetLines(1, session.Model.LineCount).ToArray();
            string path = tab.FilePath ?? tab.RemotePath ?? tab.Title;
            return await Task.Run(() =>
            {
                var results = new List<SearchResultItem>();
                int foundCount = 0;
                for (int index = 0; index < lines.Length; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var match = regex.Match(lines[index]);
                    if (!match.Success)
                    {
                        continue;
                    }

                    results.Add(new SearchResultItem
                    {
                        Path = path,
                        LineNumber = index + 1,
                        LineContent = lines[index],
                        IndexOfMatch = match.Index,
                        MatchLength = match.Length,
                        CanReplace = !tab.IsReadOnlyViewer
                    });
                    foundCount++;
                    if (results.Count >= 100)
                    {
                        publishResults(results.ToArray());
                        results.Clear();
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (results.Count > 0)
                {
                    publishResults(results.ToArray());
                }

                return new FileSearchSummary { FoundCount = foundCount };
            }, cancellationToken);
        }

        public async Task ReplaceOpenedFileAsync(
            OpenedTab tab,
            IReadOnlyList<SearchResultItem> results,
            string query,
            string replacement,
            FileSearchOptions options,
            IFileSearchService fileSearchService)
        {
            if (tab.IsReadOnlyViewer || !_editorSessions.TryGetValue(tab.Id, out var session) ||
                !_tabBridges.TryGetValue(tab.Id, out var bridgeGroup))
            {
                throw new InvalidOperationException();
            }

            if (await bridgeGroup.Bridge.FlushPendingEditForSaveAsync() == null)
                throw new InvalidOperationException(Core.Services.LocalizedServiceMessages.Get("ReplaceTabSkipped", "Pending edits."));
            if (results.Any(item => item.LineNumber < 1 || item.LineNumber > session.Model.LineCount ||
                session.Model.GetLine(item.LineNumber) != item.LineContent))
                throw new InvalidOperationException(Core.Services.LocalizedServiceMessages.Get("ReplaceDocumentChanged", "Document changed."));
            var replacements = results.GroupBy(item => item.LineNumber)
                .Select(group => group.First())
                .Select(item => new LineReplacement(item.LineNumber, item.LineContent,
                    fileSearchService.ReplaceSearchMatches(item.LineContent, query, replacement, options)))
                .Where(item => item.BeforeText != item.AfterText)
                .OrderByDescending(item => item.LineNumber)
                .ToList();

            session.BeginUndoGroup();
            try
            {
                foreach (LineReplacement item in replacements)
                {
                    session.ApplyRangeEdit(item.LineNumber, 1, item.LineNumber, item.BeforeText.Length + 1, item.AfterText);
                }
            }
            finally
            {
                session.EndUndoGroup();
            }

            if (replacements.Count > 0)
            {
                session.RefreshTabContentPreview();
                _tabDirtyStateController.MarkTabDirty(tab);
                await bridgeGroup.Bridge.ResynchronizeModelAsync(session);
                await _syncEditsToOtherTabsAsync(tab);
                _updateLivePreview(tab);
            }
        }

        public Task OpenSearchResultFileAsync(string path, OpenedTab? searchedTab)
        {
            if (searchedTab == null)
            {
                return _loadSearchResultFileAsync(path);
            }

            if (TrySelectOpenedTab(searchedTab.Id) || searchedTab.FilePath is not string filePath)
            {
                return Task.CompletedTask;
            }

            return _loadSearchResultFileAsync(filePath);
        }

        public async Task HighlightOpenedFileResultAsync(OpenedTab tab, SearchResultItem item, string query)
        {
            TrySelectOpenedTab(tab.Id);
            await _lineNavigationController.RevealTabLineAsync(
                tab.Id, item.LineNumber, item.IndexOfMatch, item.MatchLength, query);
        }

        private bool TrySelectOpenedTab(string tabId)
        {
            TabViewItem? tabItem = FindTabItem(tabId);
            if (tabItem == null)
            {
                return false;
            }

            var tabView = _primaryTabView.TabItems.Contains(tabItem) ? _primaryTabView : _secondaryTabView;
            tabView.SelectedItem = tabItem;
            return true;
        }

        private List<OpenedTab> MatchingTabs(string filePath) => _viewModel.Tabs
            .Where(t => string.Equals(t.FilePath, filePath, StringComparison.OrdinalIgnoreCase)).ToList();

        public async Task<bool> CanReloadAsync(string path)
        {
            var tabs = MatchingTabs(path);
            foreach (var tab in tabs)
            {
                if (tab.IsDirty || tab.IsEncrypted || tab.IsReadOnlyViewer) return false;
                if (IsTabCurrentlyVisible(tab) && _tabBridges.TryGetValue(tab.Id, out var group) &&
                    await group.Bridge.FlushPendingEditForSaveAsync() == null) return false;
            }
            return tabs.SequenceEqual(MatchingTabs(path)) && tabs.All(t => !t.IsDirty);
        }

        public async Task HandleFileModifiedAsync(string filePath)
        {
            if (string.IsNullOrEmpty(filePath))
            {
                return;
            }

            var matchedTabs = MatchingTabs(filePath);
            if (matchedTabs.Count == 0)
            {
                return;
            }

            var readResult = await LineArrayTextModel.LoadFromFileAsync(filePath, "Auto");
            if (!await CanReloadAsync(filePath) || !matchedTabs.SequenceEqual(MatchingTabs(filePath)))
                throw new InvalidOperationException(Core.Services.LocalizedServiceMessages.Get("ReplaceTabSkipped", "Pending edits."));
            var refreshes = new List<(CustomEditorBridge Bridge, EditorDocumentSession Session)>();
            EditorDocumentSession? sharedSession = matchedTabs
                .Select(tab => _editorSessions.TryGetValue(tab.Id, out var session) ? session : null)
                .FirstOrDefault(session => session != null);
            sharedSession?.UpdateModelFromSync(readResult.Model);

            foreach (var tab in matchedTabs)
            {
                EditorDocumentSession? session = null;
                if (_editorSessions.TryGetValue(tab.Id, out session))
                {
                    if (sharedSession != null &&
                        !session.SharesDocumentWith(sharedSession))
                    {
                        session.ShareDocumentWith(
                            sharedSession,
                            markViewSynchronized: false);
                    }
                    else
                    {
                        session.RefreshTabContentPreview();
                    }
                }

                tab.IsDirty = false;

                if (IsTabCurrentlyVisible(tab))
                {
                    tab.IsPendingReload = false;
                    if (_tabBridges.TryGetValue(tab.Id, out var bridgeGroup) && bridgeGroup.Bridge != null)
                    {
                        if (session != null)
                        {
                            refreshes.Add((bridgeGroup.Bridge, session));
                        }
                    }
                }
                else
                {
                    tab.IsPendingReload = true;
                }

                if (FindTabItem(tab.Id) != null)
                {
                    _tabDirtyStateController.CleanDirtyStateOnOtherTabs(tab);
                }

                if (tab == _activeTabProvider())
                {
                    _updateLivePreview(tab);
                }
            }
            foreach (var refresh in refreshes)
                await refresh.Bridge.ResynchronizeModelAsync(refresh.Session);
        }

        public async Task LoadAndHighlightAsync(SearchResultItem item, string query)
        {
            await _loadSearchResultFileAsync(item.Path);
            await Task.Delay(250);
            await _lineNavigationController.RevealFileLineAsync(
                item.Path,
                item.LineNumber,
                item.IndexOfMatch,
                item.MatchLength,
                query);
        }

        private bool IsTabCurrentlyVisible(OpenedTab tab)
        {
            if (_primaryTabView.SelectedItem is TabViewItem primaryItem &&
                string.Equals(primaryItem.Tag as string, tab.Id, StringComparison.Ordinal))
            {
                return true;
            }

            if (_secondaryTabView.Visibility == Visibility.Visible &&
                _secondaryTabView.SelectedItem is TabViewItem secondaryItem &&
                string.Equals(secondaryItem.Tag as string, tab.Id, StringComparison.Ordinal))
            {
                return true;
            }

            return false;
        }

        private TabViewItem? FindTabItem(string tabId)
        {
            return _primaryTabView.TabItems.Cast<TabViewItem>().FirstOrDefault(t => t.Tag as string == tabId)
                ?? _secondaryTabView.TabItems.Cast<TabViewItem>().FirstOrDefault(t => t.Tag as string == tabId);
        }
    }
}
