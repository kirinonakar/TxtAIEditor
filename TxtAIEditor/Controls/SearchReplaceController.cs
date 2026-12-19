using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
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
    public sealed class SearchReplaceController
    {
        private readonly IFileSearchService _fileSearchService;
        private readonly MainWindowViewModel _viewModel;
        private readonly TextBox _searchQueryInput;
        private readonly TextBox _replaceQueryInput;
        private readonly ToggleButton _matchCaseToggle;
        private readonly ToggleButton _wholeWordToggle;
        private readonly ToggleButton _regexToggle;
        private readonly ToggleButton _includeHiddenToggle;
        private readonly ListView _searchResultsList;
        private readonly TextBlock _searchHeaderLabel;
        private readonly FrameworkElement _searchProgressIndicator;
        private readonly Func<string> _searchRootProvider;
        private readonly Func<long> _largeFileThresholdBytesProvider;
        private readonly Func<XamlRoot> _xamlRootProvider;
        private readonly Action<string, string> _showError;
        private readonly Func<SearchResultItem, string, Task> _loadAndHighlightResultAsync;
        private readonly Func<Task> _refreshGitStatusAsync;
        private readonly Func<string, string, string> _getString;
        private readonly Action? _beforeDialog;
        private readonly Action? _afterDialog;
        private readonly Func<bool> _searchOpenedFileOnlyProvider;
        private readonly Func<OpenedTab?> _activeTabProvider;
        private readonly SearchReplaceTabSyncController? _tabSyncController;
        private OpenedTab? _searchedTab;
        private string _lastSearchQuery = string.Empty;
        private FileSearchOptions? _lastOptions;
        private CancellationTokenSource? _searchCancellationTokenSource;
        private SearchResultDispatcher<SearchResultItem>? _resultDispatcher;
        private int _searchVersion;
        private bool _resultLimitReached;
        private bool _folderSearchCompleted;
        private bool _replacing;
        private readonly Dictionary<string, SearchResultGroup> _resultGroups = new(StringComparer.OrdinalIgnoreCase);
        public event Func<string, Task>? FileModified;

        public SearchReplaceController(
            IFileSearchService fileSearchService,
            MainWindowViewModel viewModel,
            TextBox searchQueryInput,
            TextBox replaceQueryInput,
            ToggleButton matchCaseToggle,
            ToggleButton wholeWordToggle,
            ToggleButton regexToggle,
            ToggleButton includeHiddenToggle,
            ListView searchResultsList,
            TextBlock searchHeaderLabel,
            FrameworkElement searchProgressIndicator,
            Func<string> searchRootProvider,
            Func<long> largeFileThresholdBytesProvider,
            Func<XamlRoot> xamlRootProvider,
            Action<string, string> showError,
            Func<SearchResultItem, string, Task> loadAndHighlightResultAsync,
            Func<Task> refreshGitStatusAsync,
            Func<string, string, string>? getString = null,
            Action? beforeDialog = null,
            Action? afterDialog = null,
            Func<bool>? searchOpenedFileOnlyProvider = null,
            Func<OpenedTab?>? activeTabProvider = null,
            SearchReplaceTabSyncController? tabSyncController = null)
        {
            _fileSearchService = fileSearchService;
            _viewModel = viewModel;
            _searchQueryInput = searchQueryInput;
            _replaceQueryInput = replaceQueryInput;
            _matchCaseToggle = matchCaseToggle;
            _wholeWordToggle = wholeWordToggle;
            _regexToggle = regexToggle;
            _includeHiddenToggle = includeHiddenToggle;
            _searchResultsList = searchResultsList;
            _searchHeaderLabel = searchHeaderLabel;
            _searchProgressIndicator = searchProgressIndicator;
            _searchRootProvider = searchRootProvider;
            _largeFileThresholdBytesProvider = largeFileThresholdBytesProvider;
            _xamlRootProvider = xamlRootProvider;
            _showError = showError;
            _loadAndHighlightResultAsync = loadAndHighlightResultAsync;
            _refreshGitStatusAsync = refreshGitStatusAsync;
            _getString = getString ?? ((_, fallback) => fallback);
            _beforeDialog = beforeDialog;
            _afterDialog = afterDialog;
            _searchOpenedFileOnlyProvider = searchOpenedFileOnlyProvider ?? (() => false);
            _activeTabProvider = activeTabProvider ?? (() => null);
            _tabSyncController = tabSyncController;
        }

        public async Task SearchAllFilesAsync()
        {
            if (_replacing) return;
            string query = _searchQueryInput.Text;
            if (string.IsNullOrWhiteSpace(query))
            {
                CancelActiveSearch();
                return;
            }

            string searchRoot = _searchRootProvider();
            bool searchOpenedFileOnly = _searchOpenedFileOnlyProvider();
            OpenedTab? searchTab = searchOpenedFileOnly ? _activeTabProvider() : null;
            if (searchOpenedFileOnly && (searchTab == null || _tabSyncController == null))
            {
                CancelActiveSearch();
                _viewModel.SearchResults.Clear();
                _viewModel.SearchResultsGrouped.Clear();
                _showError(
                    _getString("SearchFailedTitle", "검색 실패"),
                    _getString("SearchNoOpenedFileMessage", "먼저 검색할 파일을 여십시오."));
                return;
            }

            if (!searchOpenedFileOnly && (string.IsNullOrEmpty(searchRoot) || searchRoot == ExplorerDirectoryService.LocalRootPath))
            {
                CancelActiveSearch();
                _showError(
                    _getString("SearchFailedTitle", "검색 실패"),
                    _getString("SearchNoFolderSelectedMessage", "먼저 탐색기에서 작업할 폴더를 선택하십시오."));
                return;
            }

            // Cancel any active search and reset state
            CancelActiveSearch();

            _lastSearchQuery = query;
            _lastOptions = GetSearchOptions();
            _resultLimitReached = false;
            _folderSearchCompleted = false;
            _viewModel.SearchResults.Clear();
            _viewModel.SearchResultsGrouped.Clear();
            _searchedTab = searchTab;
            _resultGroups.Clear();

            var searchCancellationTokenSource = new CancellationTokenSource();
            _searchCancellationTokenSource = searchCancellationTokenSource;
            int searchVersion = unchecked(++_searchVersion);
            CancellationToken cancellationToken = searchCancellationTokenSource.Token;
            var resultDispatcher = new SearchResultDispatcher<SearchResultItem>(
                callback => _searchResultsList.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => callback()),
                item =>
                {
                    if (!cancellationToken.IsCancellationRequested && searchVersion == _searchVersion)
                    {
                        AppendSearchResult(item);
                    }
                },
                cancellationToken);
            _resultDispatcher = resultDispatcher;
            SetSearchHeaderIsSearching(searchVersion, true);

            FileSearchSummary summary;
            try
            {
                summary = searchTab != null
                    ? await _tabSyncController!.SearchOpenedFileAsync(
                        searchTab,
                        query,
                        _lastOptions,
                        _fileSearchService,
                        resultDispatcher.Publish,
                        cancellationToken)
                    : await _fileSearchService.SearchAsync(
                    searchRoot,
                    query,
                    _largeFileThresholdBytesProvider(),
                    _lastOptions,
                    resultDispatcher.Publish,
                    cancellationToken);
                await resultDispatcher.CompleteAsync();
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ArgumentException ex)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                _showError(
                    _getString("SearchFailedTitle", "검색 실패"),
                    string.Format(_getString("SearchInvalidRegexMessageFormat", "정규식이 올바르지 않습니다.\n{0}"), ex.Message));
                return;
            }
            catch (Exception ex)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                _showError(
                    _getString("SearchFailedTitle", "검색 실패"),
                    string.Format(_getString("SearchErrorMessageFormat", "검색 중 오류가 발생했습니다.\n{0}"), ex.Message));
                return;
            }
            finally
            {
                resultDispatcher.Cancel();
                if (ReferenceEquals(_resultDispatcher, resultDispatcher)) _resultDispatcher = null;
                if (ReferenceEquals(_searchCancellationTokenSource, searchCancellationTokenSource) || _searchCancellationTokenSource == null)
                {
                    _searchCancellationTokenSource = null;
                    SetSearchHeaderText(isSearching: false);
                }

                searchCancellationTokenSource.Dispose();
            }

            if (cancellationToken.IsCancellationRequested || searchVersion != _searchVersion)
            {
                return;
            }

            _resultLimitReached = summary.ResultLimitReached;
            _folderSearchCompleted = searchTab == null;
            SetSearchHeaderText(isSearching: false);
            if (summary.FoundCount == 0 && summary.SkippedFiles > 0)
            {
                _showError(
                    _getString("SearchCompletedTitle", "검색 완료"),
                    string.Format(_getString("SearchNoResultsSkippedFormat", "검색 결과가 없습니다.\n읽을 수 없어 건너뛴 파일: {0:N0}개"), summary.SkippedFiles));
            }
        }

        public async Task ReplaceAllAsync()
        {
            if (_replacing) return;
            _replacing = true;
            try { await ReplaceAllCoreAsync(); }
            finally
            {
                _replacing = false;
                SetSearchHeaderText(_searchCancellationTokenSource != null);
            }
        }

        private async Task ReplaceAllCoreAsync()
        {
            int version = _searchVersion;
            if (_searchCancellationTokenSource != null || _resultLimitReached)
            {
                return;
            }

            OpenedTab? searchedTab = _searchedTab;
            string query = _searchQueryInput.Text;
            string replace = _replaceQueryInput.Text;
            if (string.IsNullOrEmpty(query) || _viewModel.SearchResults.Count == 0)
            {
                return;
            }

            var editableResults = _viewModel.SearchResults.Where(r => r.CanReplace).ToList();
            if (editableResults.Count == 0)
            {
                _showError(
                    _getString("SearchReplaceReadOnlyTitle", "바꾸기 불가"),
                    _getString("SearchReplaceReadOnlyContent", "문서 파일의 검색 결과는 내용 검색 전용이라 바꾸기할 수 없습니다."));
                return;
            }

            var options = GetSearchOptions();
            if (!MatchesLastSearch(query, options)) return;

            _beforeDialog?.Invoke();
            var dialog = new ContentDialog
            {
                Title = _getString("ReplaceAllWarningTitle", "전체 바꾸기 경고"),
                Content = string.Format(_getString("ReplaceAllWarningContentFormat", "{0:N0}개의 일치 항목을 '{1}'(으)로 일괄 바꾸기하시겠습니까?"), editableResults.Count, replace),
                PrimaryButtonText = _getString("ReplaceAllConfirmButton", "바꾸기 실행"),
                CloseButtonText = _getString("UnsavedChangesCancel", "취소"),
                XamlRoot = _xamlRootProvider()
            };

            ContentDialogResult result;
            try { result = await dialog.ShowAsync(); }
            finally { _afterDialog?.Invoke(); }
            if (result != ContentDialogResult.Primary || version != _searchVersion)
            {
                return;
            }

            if (searchedTab != null)
            {
                try
                {
                    await _tabSyncController!.ReplaceOpenedFileAsync(
                        searchedTab, editableResults, query, replace, options, _fileSearchService);
                    _replacing = false;
                    await SearchAllFilesAsync();
                }
                catch (Exception ex)
                {
                    _showError(_getString("ReplaceFailedTitle", "바꾸기 실패"),
                        string.Format(_getString("ReplaceOneFailureFormat", "대체 실패: {0}"), ex.Message));
                }

                return;
            }

            var groups = editableResults.GroupBy(r => r.Path, StringComparer.OrdinalIgnoreCase).ToList();
            var succeeded = new HashSet<SearchResultItem>();
            var details = new List<string>();
            int saved = 0, skipped = 0, failed = 0, warnings = 0;
            _searchProgressIndicator.Visibility = Visibility.Visible;
            foreach (var group in groups)
            {
                if (version != _searchVersion) break;
                _searchHeaderLabel.Text = string.Format(_getString("ReplaceProgressFormat", "{0}/{1}"),
                    saved + skipped + failed + 1, groups.Count);
                try
                {
                    if (!await CanReplaceFileAsync(group.Key))
                    {
                        skipped++;
                        details.Add($"{group.Key} — {_getString("ReplaceTabSkipped", "Unsaved changes")}");
                        continue;
                    }
                    if (version != _searchVersion) break;
                    await _fileSearchService.ReplaceInFileAsync(group.Key, group, query, replace, options);
                    saved++;
                    succeeded.UnionWith(group);
                }
                catch (Exception ex)
                {
                    failed++;
                    details.Add($"{group.Key} — {ex.Message}");
                    continue;
                }

                try
                {
                    if (FileModified != null) await FileModified.Invoke(group.Key);
                }
                catch (Exception ex)
                {
                    warnings++;
                    details.Add($"{group.Key} — {_getString("ReplaceReloadFailed", "Saved, reload failed")} {ex.Message}");
                }
            }

            if (version == _searchVersion)
            {
                for (int i = _viewModel.SearchResults.Count - 1; i >= 0; i--)
                    if (succeeded.Contains(_viewModel.SearchResults[i])) _viewModel.SearchResults.RemoveAt(i);
                UpdateGroupedResults();
            }
            int remaining = groups.Count - saved - skipped - failed;
            string summary = string.Format(_getString("ReplaceSummaryFormat", "{0}/{1}/{2}/{3}/{4}"),
                saved, skipped, failed, remaining, warnings);
            _showError(_getString("ReplaceCompletedTitle", "바꾸기 완료"),
                string.Join(Environment.NewLine, details.Take(10).Prepend(summary)));
            if (saved > 0) await _refreshGitStatusAsync();
        }

        private Task<bool> CanReplaceFileAsync(string path) =>
            _tabSyncController?.CanReloadAsync(path) ??
            Task.FromResult(!_viewModel.Tabs.Any(t => t.IsDirty && string.Equals(t.FilePath, path, StringComparison.OrdinalIgnoreCase)));

        public async Task ReplaceOneAsync(SearchResultItem item)
        {
            if (_replacing || _searchCancellationTokenSource != null) return;
            _replacing = true;
            try { await ReplaceOneCoreAsync(item); }
            finally { _replacing = false; }
        }

        private async Task ReplaceOneCoreAsync(SearchResultItem item)
        {
            if (item == null)
            {
                return;
            }

            string query = _searchQueryInput.Text;
            string replace = _replaceQueryInput.Text;
            if (string.IsNullOrEmpty(query))
            {
                return;
            }

            if (!item.CanReplace)
            {
                _showError(
                    _getString("SearchReplaceReadOnlyTitle", "바꾸기 불가"),
                    _getString("SearchReplaceReadOnlyContent", "문서 파일의 검색 결과는 내용 검색 전용이라 바꾸기할 수 없습니다."));
                return;
            }

            var options = GetSearchOptions();
            if (!MatchesLastSearch(query, options) || !_viewModel.SearchResults.Contains(item)) return;

            string filePath = item.Path;
            try
            {
                if (_searchedTab != null)
                {
                    await _tabSyncController!.ReplaceOpenedFileAsync(
                        _searchedTab, new[] { item }, query, replace, options, _fileSearchService);
                    _replacing = false;
                    await SearchAllFilesAsync();
                    return;
                }

                if (!await CanReplaceFileAsync(filePath))
                {
                    _showError(_getString("ReplaceFailedTitle", "바꾸기 실패"), _getString("ReplaceTabSkipped", "Unsaved changes"));
                    return;
                }
                await _fileSearchService.ReplaceInFileAsync(filePath, new[] { item }, query, replace, options);
                _viewModel.SearchResults.Remove(item);
                UpdateGroupedResults();
                try
                {
                    if (FileModified != null) await FileModified.Invoke(filePath);
                }
                catch (Exception ex)
                {
                    _showError(_getString("ReplaceReloadFailed", "Saved, reload failed"), ex.Message);
                }
                await _refreshGitStatusAsync();
            }
            catch (Exception ex)
            {
                _showError(
                    _getString("ReplaceFailedTitle", "바꾸기 실패"),
                    string.Format(_getString("ReplaceOneFailureFormat", "대체 실패: {0}"), ex.Message));
            }
        }

        public Task OpenSearchResultFileAsync(string path) =>
            _tabSyncController?.OpenSearchResultFileAsync(path, _searchedTab) ?? Task.CompletedTask;

        public async Task OpenSearchResultAsync(SearchResultItem item)
        {
            if (item != null)
            {
                _searchResultsList.SelectedItem = item;
                if (_searchedTab != null)
                {
                    await _tabSyncController!.HighlightOpenedFileResultAsync(_searchedTab, item, _lastSearchQuery);
                }
                else
                {
                    await _loadAndHighlightResultAsync(item, _lastSearchQuery);
                }
            }
        }

        public async Task HandleSearchQueryEnterAsync()
        {
            await SearchAllFilesAsync();
        }

        private bool MatchesLastSearch(string query, FileSearchOptions options)
        {
            if (_lastSearchQuery == query && _lastOptions != null &&
                _lastOptions.MatchCase == options.MatchCase && _lastOptions.IsRegex == options.IsRegex &&
                _lastOptions.WholeWord == options.WholeWord && _lastOptions.IncludeHiddenFiles == options.IncludeHiddenFiles &&
                _searchOpenedFileOnlyProvider() == (_searchedTab != null) &&
                (_searchedTab == null || _activeTabProvider() == _searchedTab)) return true;

            _showError(_getString("ReplaceFailedTitle", "바꾸기 실패"), _getString("ReplaceSearchAgain", "Search again before replacing."));
            return false;
        }

        private FileSearchOptions GetSearchOptions()
        {
            return new FileSearchOptions
            {
                IsRegex = _regexToggle.IsChecked == true,
                MatchCase = _matchCaseToggle.IsChecked == true,
                WholeWord = _wholeWordToggle.IsChecked == true,
                IncludeHiddenFiles = _includeHiddenToggle.IsChecked == true
            };
        }

        public void CancelActiveSearch()
        {
            _resultDispatcher?.Cancel();
            _resultDispatcher = null;
            CancellationTokenSource? cancellationTokenSource = _searchCancellationTokenSource;
            cancellationTokenSource?.Cancel();
            if (cancellationTokenSource != null)
            {
                _searchCancellationTokenSource = null;
            }

            unchecked
            {
                _searchVersion++;
            }

            SetSearchHeaderText(isSearching: false);
        }

        public void ClearSearchResults()
        {
            ResetSearchResults();
            _searchQueryInput.Text = string.Empty;
            SetSearchHeaderText(isSearching: false);
        }

        public void HandleSearchFolderChanged()
        {
            _fileSearchService.ClearFolderSearchCache();
            ResetSearchResults();
            SetSearchHeaderText(isSearching: false);
        }

        private void ResetSearchResults()
        {
            CancelActiveSearch();
            _searchResultsList.SelectedItem = null;
            _viewModel.SearchResults.Clear();
            _viewModel.SearchResultsGrouped.Clear();
            _resultGroups.Clear();
            _searchedTab = null;
            _lastSearchQuery = string.Empty;
            _resultLimitReached = false;
            _folderSearchCompleted = false;
        }

        private void SetSearchHeaderIsSearching(int searchVersion, bool isSearching)
        {
            QueueSearchHeaderText(isSearching, searchVersion);
        }

        private void SetSearchHeaderText(bool isSearching)
        {
            QueueSearchHeaderText(isSearching, expectedSearchVersion: null);
        }

        private void QueueSearchHeaderText(bool isSearching, int? expectedSearchVersion)
        {
            void ApplyIfCurrent()
            {
                if (expectedSearchVersion.HasValue && expectedSearchVersion.Value != _searchVersion)
                {
                    return;
                }

                ApplySearchHeaderText(isSearching);
            }

            if (_searchHeaderLabel.DispatcherQueue.HasThreadAccess)
            {
                ApplyIfCurrent();
                return;
            }

            _searchHeaderLabel.DispatcherQueue.TryEnqueue(ApplyIfCurrent);
        }

        private void ApplySearchHeaderText(bool isSearching)
        {
            bool openedFileOnly = _searchOpenedFileOnlyProvider();
            string title = openedFileOnly
                ? _getString("SearchOpenedFileHeader", "현재 파일 검색 및 바꾸기")
                : _getString("SearchHeader", "파일 내용 검색 및 바꾸기");
            if (!openedFileOnly && _folderSearchCompleted)
            {
                string count = _resultLimitReached
                    ? _getString("SearchResultLimitLabel", "(10000개 초과)")
                    : string.Format(_getString("SearchResultCountFormat", "({0} 항목)"), _viewModel.SearchResults.Count);
                title = $"{title} {count}";
            }
            _searchHeaderLabel.Text = title;
            _searchProgressIndicator.Visibility = isSearching ? Visibility.Visible : Visibility.Collapsed;
            _includeHiddenToggle.IsEnabled = !openedFileOnly;
        }

        private void AppendSearchResult(SearchResultItem item)
        {
            _viewModel.SearchResults.Add(item);
            if (!_resultGroups.TryGetValue(item.Path, out SearchResultGroup? group))
            {
                group = new SearchResultGroup(item.Path, new[] { item }, GetRelativeDirectory(item.Path));
                _resultGroups.Add(item.Path, group);
                _viewModel.SearchResultsGrouped.Add(group);
                return;
            }

            // Incremental additions preserve the selected row while more results arrive.
            group.Add(item);
        }

        private void UpdateGroupedResults()
        {
            SynchronizeGroupedResults();
            SetSearchHeaderText(isSearching: _searchCancellationTokenSource != null);
        }

        private void SynchronizeGroupedResults()
        {
            var currentItemsByPath = _viewModel.SearchResults
                .GroupBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.OrdinalIgnoreCase);

            for (int groupIndex = _viewModel.SearchResultsGrouped.Count - 1; groupIndex >= 0; groupIndex--)
            {
                SearchResultGroup group = _viewModel.SearchResultsGrouped[groupIndex];
                if (!currentItemsByPath.TryGetValue(group.Path, out var currentItems))
                {
                    _viewModel.SearchResultsGrouped.RemoveAt(groupIndex);
                    _resultGroups.Remove(group.Path);
                    continue;
                }

                for (int itemIndex = group.Count - 1; itemIndex >= 0; itemIndex--)
                {
                    if (!currentItems.Contains(group[itemIndex]))
                    {
                        group.RemoveAt(itemIndex);
                    }
                }

                foreach (SearchResultItem item in currentItems)
                {
                    if (!group.Contains(item))
                    {
                        group.Add(item);
                    }
                }

                currentItemsByPath.Remove(group.Path);
            }

            foreach (var remainingGroup in currentItemsByPath)
            {
                var group = new SearchResultGroup(
                    remainingGroup.Key,
                    remainingGroup.Value,
                    GetRelativeDirectory(remainingGroup.Key));
                _resultGroups[group.Path] = group;
                _viewModel.SearchResultsGrouped.Add(group);
            }
        }

        private string GetRelativeDirectory(string path)
        {
            if (_searchedTab != null)
            {
                return string.Empty;
            }

            string searchRoot = _searchRootProvider();
            try
            {
                if (!string.IsNullOrEmpty(searchRoot) && path.StartsWith(searchRoot, StringComparison.OrdinalIgnoreCase))
                {
                    string relPath = Path.GetRelativePath(searchRoot, path);
                    string? directory = Path.GetDirectoryName(relPath);
                    return string.IsNullOrEmpty(directory) || directory == "." ? "" : directory.Replace('\\', '/');
                }

                string? fullDirectory = Path.GetDirectoryName(path);
                return string.IsNullOrEmpty(fullDirectory) ? "" : fullDirectory.Replace('\\', '/');
            }
            catch
            {
                return Path.GetDirectoryName(path) ?? "";
            }
        }
    }
}
