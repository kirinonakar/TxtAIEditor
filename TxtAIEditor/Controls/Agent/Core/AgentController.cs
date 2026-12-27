using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using TxtAIEditor.Core.Interfaces;
using TxtAIEditor.Core.Models;
using TxtAIEditor.Core.Services;
using TxtAIEditor.Core.Services.LLM;

namespace TxtAIEditor.Controls
{
    public sealed class AgentController
    {
        private const int DefaultContextStatsDelayMs = 250;
        private const int SlowContextStatsDelayMs = 900;

        private readonly AgentPane _agentPane;
        private readonly ISettingsService _settingsService;
        private readonly AgentAttachmentController _attachmentController;
        private readonly AgentPresetController _presetController;
        private readonly AgentSkillController _skillController;
        private readonly AgentMcpController _mcpController;
        private readonly AgentHistoryController _historyController;
        private readonly AgentSessionEditController _sessionEditController;
        private readonly AgentOpenSessionController _openSessionController;
        private readonly AgentOutputInsertController _outputInsertController;
        private readonly AgentConfirmationController _confirmationController;
        private readonly AgentSelectionContextController _selectionContextController;
        private readonly AgentContextStatsController _contextStatsController;
        private readonly AgentSessionRewindController _sessionRewindController;
        private readonly AgentSessionHistoryCoordinator _sessionHistoryCoordinator;
        private readonly AgentRunCoordinator? _runCoordinator;
        private readonly TaskCompletionSource _startupData = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly AgentFileToolService _fileTools;
        private readonly Func<string, string, string> _getString;
        private string _currentSessionId = Guid.NewGuid().ToString();

        private readonly StringBuilder _sessionHistory = new();
        private double _sessionHistoryTokenCount;
        private readonly DispatcherTimer _statsDebounceTimer;

        public AgentController(
            ILLMService llmService,
            ISettingsService settingsService,
            ICredentialService credentialService,
            AgentPane agentPane,
            Func<OpenedTab?> activeTabProvider,
            Func<IReadOnlyList<OpenedTab>> openTabsProvider,
            Func<OpenedTab, int, string> getTabText,
            Func<string, Task<bool>> insertIntoActiveEditorAsync,
            Func<string?, string, OpenedTab> openNewTabWithContent,
            Action<string, string> showError,
            Func<string, string, string> getString,
            AgentFileToolService fileTools,
            PdfTextExtractionService pdfTextExtractionService,
            Action<object> initializePickerWindow,
            Func<string, bool> isGitRepoProvider,
            Func<AgentFileEditPreview, Task> openDiffViewAsync,
            Func<string, Task<string?>>? fileModifiedAsync = null,
            Func<string, Task<AgentOpenFileResult>>? openFileInEditorAsync = null,
            Action? beforeDialog = null,
            Action? afterDialog = null,
            Func<string, string, bool, Task>? revertTabOrFileAsync = null,
            Action<string>? closeTabById = null,
            Func<string, Task>? navigateToFolderAsync = null,
            Func<OpenedTab, string?, Task<bool>>? saveTabAsync = null,
            Func<OpenedTab, string, Task<bool>>? editTabAsync = null,
            Func<bool>? isChatTabOpen = null)
        {
            _agentPane = agentPane;
            _fileTools = fileTools;
            _getString = getString;
            _settingsService = settingsService;
            var runningSessions = new Dictionary<string, AgentRunContext>(StringComparer.Ordinal);
            var toolExecutionSessionGate = new AgentToolExecutionGate();

            var composition = AgentControllerComposition.Create(
                llmService,
                settingsService,
                credentialService,
                agentPane,
                activeTabProvider,
                openTabsProvider,
                getTabText,
                insertIntoActiveEditorAsync,
                openNewTabWithContent,
                showError,
                getString,
                fileTools,
                pdfTextExtractionService,
                initializePickerWindow,
                isGitRepoProvider,
                runningSessions,
                toolExecutionSessionGate,
                () => _currentSessionId,
                value => _currentSessionId = value,
                () => _sessionHistory.ToString(),
                () => _sessionHistoryTokenCount,
                fileModifiedAsync,
                openFileInEditorAsync,
                beforeDialog,
                afterDialog,
                revertTabOrFileAsync,
                closeTabById,
                navigateToFolderAsync,
                saveTabAsync,
                editTabAsync,
                isChatTabOpen ?? (() => false),
                new AgentControllerCompositionCallbacks(
                    IsCurrentSessionRunning,
                    UpdateContextStats,
                    UpdateContextStatsSlow,
                    force => UpdateContextStatsImmediate(force),
                    () => _runCoordinator?.GetActiveRunWorkspaceRoot(),
                    GetActiveTabForContext,
                    GetActiveSelectionText,
                    BuildActiveSelectionContext,
                    CaptureActiveSelectionSnapshot,
                    GetCurrentSessionSettings,
                    () => _runCoordinator?.GetCurrentRunTranscriptTokens() ?? 0,
                    () => _runCoordinator?.GetActualRequestTokens() ?? 0,
                    RestoreSessionHistoryState,
                    sessionId => _runCoordinator?.StopAgent(sessionId),
                    attachment => _runCoordinator?.AddCurrentRunImageToolAttachment(attachment),
                    message => _runCoordinator?.AppendActivity(message),
                    (message, context) => _runCoordinator?.AppendSessionActivity(message, context),
                    () => _runCoordinator?.GetActiveRunContext()));

            _attachmentController = composition.AttachmentController;
            _presetController = composition.PresetController;
            _skillController = composition.SkillController;
            _mcpController = composition.McpController;
            _historyController = composition.HistoryController;
            _sessionEditController = composition.SessionEditController;
            _openSessionController = composition.OpenSessionController;
            _outputInsertController = composition.OutputInsertController;
            _confirmationController = composition.ConfirmationController;
            _selectionContextController = composition.SelectionContextController;
            _contextStatsController = composition.ContextStatsController;
            _sessionRewindController = composition.SessionRewindController;
            _sessionHistoryCoordinator = composition.SessionHistoryCoordinator;
            _runCoordinator = new AgentRunCoordinator(
                settingsService,
                agentPane,
                composition.UiDispatcher,
                showError,
                getString,
                fileTools,
                composition.DisplayText,
                composition.SkillController,
                composition.McpController,
                composition.OpenSessionController,
                composition.PromptContextService,
                composition.ConfirmationController,
                composition.SelectionContextController,
                composition.FileToolController,
                composition.ToolExecutionController,
                composition.ToolBatchExecutor,
                composition.ModelRequestBuilder,
                composition.StepResponseHandler,
                composition.PlanController,
                composition.RunOutputController,
                composition.RunTranscriptService,
                composition.RunWorkspaceResolver,
                composition.RunTextFormatter,
                composition.ResponseStreamService,
                composition.SessionHistoryCoordinator,
                runningSessions,
                () => _currentSessionId,
                RestoreSessionHistoryState,
                force => UpdateContextStatsImmediate(force));

            _statsDebounceTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(DefaultContextStatsDelayMs)
            };
            _statsDebounceTimer.Tick += (s, e) =>
            {
                _statsDebounceTimer.Stop();
                if (_agentPane.IsPromptInputFocused)
                {
                    return;
                }

                UpdateContextStatsImmediate();
            };

            _agentPane.HideHtmlCodeBlocks = !settingsService.CurrentSettings.LlmAgentVerbose;
            AgentControllerEventBinder.Wire(
                agentPane,
                _runCoordinator.RunAgentAsync,
                _runCoordinator.StopAgent,
                prompt => _runCoordinator.QueueFollowUpPrompt(prompt),
                _openSessionController,
                _sessionRewindController,
                _sessionHistoryCoordinator,
                _outputInsertController,
                _attachmentController,
                _presetController,
                _mcpController,
                _skillController,
                _sessionEditController,
                _confirmationController,
                openDiffViewAsync,
                UpdateContextStats,
                UpdatePromptTokenEstimate);
            _openSessionController.EnsureSession(_currentSessionId);
            _openSessionController.UpdateUI();
            UpdateContextStatsImmediate();
            QueueDeferredStartupDataLoad();
        }

        public IReadOnlyList<AgentFileEditPreview> SessionEdits => _sessionEditController.SessionEdits;

        internal AgentChatSnapshot GetChatSnapshot() => _openSessionController.GetChatSnapshot();

        internal async Task<IReadOnlyList<AgentChatCommandItem>> GetChatCommandItemsAsync()
        {
            await _startupData.Task;
            var items = new List<AgentChatCommandItem>();
            foreach (AgentPluginEntry entry in await _mcpController.GetInstalledEntriesSnapshotAsync())
            {
                items.Add(new AgentChatCommandItem(entry.Id, entry.Type, entry.Name, entry.Description ?? string.Empty, entry.Active));
            }

            foreach ((string name, bool active) in _presetController.GetPresetStateSnapshot())
            {
                items.Add(new AgentChatCommandItem("preset:" + name, "preset", name, string.Empty, active));
            }

            return items;
        }

        internal string ScheduleWorkspace => _fileTools.WorkspaceRoot;

        internal async Task<AgentScheduleResult> RunScheduledAsync(AgentSchedule schedule, Func<bool> isWindowOpen)
        {
            if (!Directory.Exists(schedule.Workspace))
            {
                return new(AgentScheduleStatus.Failed, string.Format(
                    _getString("AgentScheduleMissingWorkspace", "예약 워크스페이스를 열 수 없습니다. {0}"), schedule.Workspace));
            }

            var items = await GetChatCommandItemsAsync();
            if (!isWindowOpen() || _runCoordinator == null)
            {
                return new(AgentScheduleStatus.Interrupted);
            }

            var selections = new AgentSessionSelections();
            foreach (string id in schedule.ItemIds)
            {
                var item = items.FirstOrDefault(item => item.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
                if (item == null)
                {
                    return new(AgentScheduleStatus.Failed, string.Format(
                        _getString("AgentScheduleMissingItem", "예약에 선택된 항목을 사용할 수 없습니다. {0}"), id));
                }

                switch (item.Category)
                {
                    case "plugin":
                        selections.McpPlugins.Add(item.Id["plugin:".Length..]);
                        break;
                    case "mcp":
                        selections.McpServers.Add(item.Id["mcp:".Length..]);
                        break;
                    case "skill":
                        selections.Skills.Add(item.Name);
                        break;
                    case "preset":
                        selections.Presets.Add(item.Name);
                        break;
                }
            }

            return await _runCoordinator.RunScheduledAsync(schedule, selections);
        }

        internal async Task<bool> SetChatCommandItemActiveAsync(string id, bool active)
        {
            if (id.StartsWith("preset:", StringComparison.Ordinal))
            {
                return _presetController.SetPresetActive(id["preset:".Length..], active);
            }

            AgentPluginEntry? entry = (await _mcpController.GetInstalledEntriesSnapshotAsync())
                .FirstOrDefault(item => item.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (entry == null)
            {
                return false;
            }

            await _mcpController.SetEntryActiveAsync(entry, active);
            return true;
        }

        internal void SubmitChatPrompt(string sessionId, string prompt, Action<bool> completed)
        {
            if (_currentSessionId != sessionId || string.IsNullOrWhiteSpace(prompt) ||
                !_openSessionController.CanSubmitChatPrompt || _runCoordinator == null)
            {
                completed(false);
                return;
            }

            _ = _runCoordinator.SubmitChatPromptAsync(sessionId, prompt.Trim(), completed);
        }

        internal void StopChatPrompt(string sessionId)
        {
            if (!string.Equals(_currentSessionId, sessionId, StringComparison.Ordinal))
            {
                return;
            }

            _runCoordinator?.StopAgent(sessionId);
        }

        internal bool BranchChatSession(string sessionId, int outputOffset)
        {
            if (!string.Equals(_currentSessionId, sessionId, StringComparison.Ordinal))
            {
                return false;
            }

            return _openSessionController.BranchSession(outputOffset);
        }

        internal void ResendChatPrompt(string sessionId, int outputOffset, string prompt, Action<bool> completed)
        {
            if (!string.Equals(_currentSessionId, sessionId, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(prompt) ||
                !_openSessionController.CanSubmitChatPrompt)
            {
                completed(false);
                return;
            }

            _ = ResendChatPromptAsync(outputOffset, prompt.Trim(), completed);
        }

        internal Task<bool> RewindChatPromptAsync(string sessionId, int outputOffset)
        {
            if (!string.Equals(_currentSessionId, sessionId, StringComparison.Ordinal))
            {
                return Task.FromResult(false);
            }

            return _sessionRewindController.RewindToOffsetAsync(outputOffset);
        }

        private async Task ResendChatPromptAsync(int outputOffset, string prompt, Action<bool> completed)
        {
            if (!await _sessionRewindController.RewindToOffsetAsync(outputOffset))
            {
                completed(false);
                return;
            }

            SubmitChatPrompt(_currentSessionId, prompt, completed);
        }

        private void RestoreSessionHistoryState(
            string sessionHistoryText,
            double sessionHistoryTokenCount,
            double currentRunTranscriptTokens)
        {
            _sessionHistory.Clear();
            _sessionHistory.Append(sessionHistoryText ?? string.Empty);
            _sessionHistoryTokenCount = sessionHistoryTokenCount;
            _runCoordinator?.RestoreCurrentRunTranscriptTokens(currentRunTranscriptTokens);
        }

        private void QueueDeferredStartupDataLoad()
        {
            var dispatcher = _agentPane.DispatcherQueue ?? Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            if (dispatcher?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _ = LoadStartupDataAsync()) == true)
            {
                return;
            }

            _ = LoadStartupDataAsync();
        }

        private async Task LoadStartupDataAsync()
        {
            try
            {
                await _presetController.LoadAsync();
                await _mcpController.LoadAsync();
                await _skillController.LoadAsync();
                await _historyController.LoadAsync(_currentSessionId);
                _startupData.TrySetResult();
            }
            catch (Exception ex)
            {
                AppErrorHandler.Report(ex);
                _startupData.TrySetException(ex);
            }
        }

        public void SetActiveTab(OpenedTab? activeTab)
        {
            _selectionContextController.SetActiveTab(activeTab);
            UpdateContextStats();
        }

        public void SetSelectionText(string selectedText, OpenedTab? sourceTab = null, int startLine = 0, int endLine = 0)
        {
            _selectionContextController.SetSelectionText(selectedText, sourceTab, startLine, endLine);
            UpdateContextStats();
        }

        public void ClearSelection()
        {
            _selectionContextController.ClearSelection();
            UpdateContextStats();
        }

        public void NotifyWorkspaceChanged()
        {
            _openSessionController.NotifyWorkspaceChanged();
        }

        private bool IsCurrentSessionRunning()
        {
            return _openSessionController.IsCurrentSessionRunning();
        }

        private EditorSettings GetCurrentSessionSettings()
        {
            return _openSessionController.GetCurrentSessionSettings();
        }

        private OpenedTab? GetActiveTabForContext()
        {
            return _selectionContextController.GetActiveTabForContext(IsCurrentSessionRunning());
        }

        private string GetActiveSelectionText()
        {
            return _selectionContextController.GetActiveSelectionText(IsCurrentSessionRunning());
        }

        private string BuildActiveSelectionContext()
        {
            return _selectionContextController.BuildActiveSelectionContext(IsCurrentSessionRunning());
        }

        internal void CloseMcpSessions()
        {
            if (_openSessionController.FindOpenSession(_currentSessionId) is { } session)
            {
                _historyController.RememberSelections(session.Id, session.Selections);
            }
            _historyController.FlushPendingWrites();
            _mcpController.Close();
        }

        private AgentSelectionSnapshot CaptureActiveSelectionSnapshot()
        {
            return _selectionContextController.CaptureActiveSelectionSnapshot(IsCurrentSessionRunning());
        }

        public void UpdateContextStats()
        {
            RefreshContextSummaryImmediate();
            UpdateContextStatsAfterDelay(DefaultContextStatsDelayMs);
        }

        // The context summary line (active tab, selection) is cheap, so refresh it right away
        // instead of letting the debounce/focus guard drop it. The debounced update that
        // follows recomputes the heavier token estimate.
        private void RefreshContextSummaryImmediate()
        {
            if (IsCurrentSessionRunning())
            {
                return;
            }

            _contextStatsController.UpdateContextSummary();
        }

        private void UpdatePromptTokenEstimate()
        {
            if (IsCurrentSessionRunning())
            {
                return;
            }

            _contextStatsController.UpdatePromptTokenEstimate();
        }

        private void UpdateContextStatsSlow()
        {
            UpdateContextStatsAfterDelay(SlowContextStatsDelayMs);
        }

        private void UpdateContextStatsAfterDelay(int delayMilliseconds)
        {
            if (IsCurrentSessionRunning())
            {
                return;
            }

            _statsDebounceTimer.Stop();
            if (_agentPane.IsPromptInputFocused)
            {
                return;
            }

            _statsDebounceTimer.Interval = TimeSpan.FromMilliseconds(delayMilliseconds);
            _statsDebounceTimer.Start();
        }

        private void UpdateContextStatsImmediate(bool force = false)
        {
            // The focus guard keeps heavy context calculations out of keystroke handling.
            // Forced updates (streaming thinking, step commits, run completion, session
            // restore) must pass through even when the prompt input still has focus,
            // otherwise the token/context display stays stale until focus leaves the prompt.
            if (!force && _agentPane.IsPromptInputFocused)
            {
                return;
            }

            _contextStatsController.Update(force);
        }

        public void UpdateModelDisplay(bool forceClearCache = false)
        {
            if (forceClearCache)
            {
                _openSessionController.EnsureSession(_currentSessionId).LlmSettings =
                    _openSessionController.CreateSessionSettingsSnapshot();
            }

            _contextStatsController.UpdateModelDisplay(forceClearCache);
        }

    }
}
