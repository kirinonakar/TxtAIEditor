using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using TxtAIEditor.Core.Interfaces;
using TxtAIEditor.Core.Models;
using TxtAIEditor.Core.Services;
using TxtAIEditor.Core.Services.LLM;

namespace TxtAIEditor.Controls
{
    internal sealed record AgentControllerCompositionCallbacks(
        Func<bool> IsCurrentSessionRunning,
        Action UpdateContextStats,
        Action UpdateContextStatsSlow,
        Action<bool> UpdateContextStatsImmediate,
        Func<string?> GetActiveRunWorkspaceRoot,
        Func<OpenedTab?> GetActiveTabForContext,
        Func<string> GetActiveSelectionText,
        Func<string> BuildActiveSelectionContext,
        Func<AgentSelectionSnapshot> CaptureActiveSelectionSnapshot,
        Func<EditorSettings> GetCurrentSessionSettings,
        Func<double> GetCurrentRunTranscriptTokens,
        Func<double> GetActualRequestTokens,
        Action<string, double, double> RestoreSessionHistoryState,
        Action<string> StopAgent,
        Action<LlmMessageAttachment> AddCurrentRunImageToolAttachment,
        Action<string> AppendActivity,
        Action<string, AgentRunContext?> AppendSessionActivity,
        Func<AgentRunContext?> GetActiveRunContext);

    internal sealed record AgentControllerComposition(
        AgentUiDispatcher UiDispatcher,
        AgentDisplayLocalizer DisplayText,
        AgentAttachmentController AttachmentController,
        AgentPresetController PresetController,
        AgentSkillController SkillController,
        AgentMcpController McpController,
        AgentHistoryController HistoryController,
        AgentSessionEditController SessionEditController,
        AgentOpenSessionController OpenSessionController,
        AgentPromptContextService PromptContextService,
        AgentOutputInsertController OutputInsertController,
        AgentConfirmationController ConfirmationController,
        AgentTabToolController TabToolController,
        AgentSelectionContextController SelectionContextController,
        AgentFileToolController FileToolController,
        AgentToolExecutionController ToolExecutionController,
        AgentToolBatchExecutor ToolBatchExecutor,
        AgentModelRequestBuilder ModelRequestBuilder,
        AgentStepResponseHandler StepResponseHandler,
        AgentContextStatsController ContextStatsController,
        AgentPlanController PlanController,
        AgentSessionRewindController SessionRewindController,
        AgentRunOutputController RunOutputController,
        AgentRunTranscriptService RunTranscriptService,
        AgentRunWorkspaceResolver RunWorkspaceResolver,
        AgentRunTextFormatter RunTextFormatter,
        AgentResponseStreamService ResponseStreamService,
        AgentSessionHistoryCoordinator SessionHistoryCoordinator)
    {
        public static AgentControllerComposition Create(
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
            Dictionary<string, AgentRunContext> runningSessions,
            AgentToolExecutionGate toolExecutionSessionGate,
            Func<string> currentSessionIdProvider,
            Action<string> setCurrentSessionId,
            Func<string> sessionHistoryTextProvider,
            Func<double> sessionHistoryTokenCountProvider,
            Func<string, Task<string?>>? fileModifiedAsync,
            Func<string, Task<AgentOpenFileResult>>? openFileInEditorAsync,
            Action? beforeDialog,
            Action? afterDialog,
            Func<string, string, bool, Task>? revertTabOrFileAsync,
            Action<string>? closeTabById,
            Func<string, Task>? navigateToFolderAsync,
            Func<OpenedTab, string?, Task<bool>>? saveTabAsync,
            Func<OpenedTab, string, Task<bool>>? editTabAsync,
            Func<bool> isChatTabOpen,
            AgentControllerCompositionCallbacks callbacks)
        {
            var uiDispatcher = new AgentUiDispatcher(agentPane.DispatcherQueue);
            var displayText = new AgentDisplayLocalizer(getString);
            var runTextFormatter = new AgentRunTextFormatter();
            var runWorkspaceResolver = new AgentRunWorkspaceResolver(() => fileTools.WorkspaceRoot);
            var modelContextLimits = new AgentModelContextLimitProvider(credentialService);
            var llmToolCatalog = new AgentLlmToolCatalog();
            var responseInspector = new AgentResponseInspector();

            fileTools.WorkspaceRootOverrideProvider = callbacks.GetActiveRunWorkspaceRoot;
            fileTools.RunCancellationTokenProvider = () => callbacks.GetActiveRunContext()?.ToolCancellationToken ?? default;

            var attachmentController = new AgentAttachmentController(
                agentPane,
                initializePickerWindow,
                showError,
                getString,
                displayText,
                callbacks.IsCurrentSessionRunning,
                callbacks.UpdateContextStats,
                AgentTokenEstimator.Estimate,
                pdfTextExtractionService,
                beforeDialog,
                afterDialog);
            var selectionContextController = new AgentSelectionContextController(
                activeTabProvider,
                () => fileTools.WorkspaceRoot);
            var fileToolController = new AgentFileToolController(
                fileTools,
                selectionContextController,
                callbacks.GetActiveTabForContext,
                callbacks.IsCurrentSessionRunning,
                getString,
                openFileInEditorAsync);
            var sessionSelections = new AgentSessionSelectionContext();
            var historyController = new AgentHistoryController(agentPane);
            void SelectionChanged()
            {
                historyController.RememberSelections(currentSessionIdProvider(), sessionSelections.Visible);
                callbacks.UpdateContextStatsSlow();
            }

            var presetController = new AgentPresetController(
                agentPane,
                sessionSelections,
                initializePickerWindow,
                showError,
                getString,
                SelectionChanged,
                beforeDialog,
                afterDialog);
            var skillController = new AgentSkillController(
                agentPane,
                sessionSelections,
                getString,
                SelectionChanged);
            void ApplyApprovalPending(bool pending)
            {
                AppBadgeNotificationService.UpdateApprovalPending(pending);
                _ = uiDispatcher.RunAsync(() => agentPane.SetApprovalPending(pending));
            }

            var confirmationController = new AgentConfirmationController(
                settingsService,
                llmService,
                agentPane,
                fileTools,
                isGitRepoProvider,
                async action => await uiDispatcher.RunAsync(action),
                callbacks.AppendSessionActivity,
                getString,
                callbacks.GetActiveRunContext,
                ApplyApprovalPending);

            Func<string, Task>? notifyFileModifiedAsync = null;
            if (fileModifiedAsync != null)
            {
                notifyFileModifiedAsync = async path =>
                {
                    var context = callbacks.GetActiveRunContext();
                    string? warning = await uiDispatcher.RunAsync<string?>(() => fileModifiedAsync(path));
                    if (warning != null)
                    {
                        callbacks.AppendSessionActivity(warning, context);
                    }
                };
            }

            var mcpController = new AgentMcpController(
                agentPane,
                sessionSelections,
                initializePickerWindow,
                settingsService,
                credentialService,
                showError,
                getString,
                SelectionChanged,
                () => fileTools.WorkspaceRoot,
                notifyFileModifiedAsync,
                beforeDialog,
                afterDialog,
                skillController,
                confirmationController.ConfirmShellLaunchAsync,
                callbacks.AddCurrentRunImageToolAttachment,
                skillController.GetInstalledSkillOptionsAsync);
            var sessionEditController = new AgentSessionEditController(
                agentPane,
                async action => await uiDispatcher.RunAsync<bool>(async () =>
                {
                    await action();
                    return true;
                }),
                notifyFileModifiedAsync,
                revertTabOrFileAsync,
                closeTabById,
                callbacks.AppendActivity,
                showError,
                getString,
                currentSessionIdProvider,
                historyController,
                toolExecutionSessionGate);
            var openSessionController = new AgentOpenSessionController(
                settingsService,
                agentPane,
                fileTools,
                attachmentController,
                sessionEditController,
                historyController,
                sessionSelections,
                presetController,
                mcpController,
                displayText,
                runningSessions,
                currentSessionIdProvider,
                setCurrentSessionId,
                sessionHistoryTextProvider,
                sessionHistoryTokenCountProvider,
                callbacks.GetCurrentRunTranscriptTokens,
                callbacks.RestoreSessionHistoryState,
                callbacks.StopAgent,
                () => callbacks.UpdateContextStatsImmediate(true),
                AppBadgeNotificationService.UpdateBadge,
                getString,
                navigateToFolderAsync);
            sessionSelections.IsMcpServerInActiveSession = openSessionController.IsMcpServerInActiveSession;
            sessionEditController.BindOpenSessions(openSessionController);
            var sessionHistoryCoordinator = new AgentSessionHistoryCoordinator(
                agentPane,
                settingsService,
                historyController,
                openSessionController,
                callbacks.IsCurrentSessionRunning,
                currentSessionIdProvider,
                () => fileTools.WorkspaceRoot,
                getString);
            var runOutputController = new AgentRunOutputController(openSessionController);
            var responseStreamService = new AgentResponseStreamService(
                llmService,
                uiDispatcher,
                runOutputController,
                displayText,
                responseInspector,
                callbacks.UpdateContextStatsImmediate,
                getString);
            var sessionRewindController = new AgentSessionRewindController(
                toolExecutionSessionGate,
                currentSessionIdProvider,
                openSessionController.SaveActiveFromUI,
                openSessionController.EnsureSession,
                openSessionController.RestoreSession,
                openSessionController.ClearThinkingState,
                openSessionController.FinishSessionRewindAsync,
                sessionEditController,
                historyController,
                displayText,
                showError,
                getString);
            var workspaceContextBuilder = new AgentWorkspaceContextBuilder(
                () => fileTools.WorkspaceRoot,
                openTabsProvider,
                attachmentController);
            var promptContextService = new AgentPromptContextService(
                agentPane,
                fileTools,
                presetController,
                skillController,
                mcpController,
                workspaceContextBuilder,
                callbacks.GetActiveTabForContext,
                callbacks.CaptureActiveSelectionSnapshot,
                callbacks.GetCurrentSessionSettings,
                () =>
                {
                    // Use the same history as the next run, including any compression.
                    // The verbose history remains available separately for display/export.
                    var session = openSessionController.EnsureSession(currentSessionIdProvider());
                    return string.IsNullOrEmpty(session.ModelSessionHistoryText)
                        ? session.SessionHistoryText
                        : session.ModelSessionHistoryText;
                },
                getString);
            var contextStatsController = new AgentContextStatsController(
                settingsService,
                agentPane,
                displayText,
                attachmentController,
                callbacks.IsCurrentSessionRunning,
                callbacks.GetActiveTabForContext,
                callbacks.GetActiveSelectionText,
                callbacks.BuildActiveSelectionContext,
                () => promptContextService.BuildFixedPromptContextForRun(includeChatRendering: isChatTabOpen()),
                instruction => promptContextService.BuildConversationTurn(instruction).Model,
                promptContextService.BuildWorkspaceContext,
                promptContextService.BuildSessionHistoryForPrompt,
                callbacks.GetCurrentRunTranscriptTokens,
                callbacks.GetActualRequestTokens,
                sessionHistoryCoordinator.RefreshOutputDisplay,
                getString,
                modelContextLimits,
                promptContextService.EstimateToolCatalogTokens,
                skillController.HasSelectedSkills,
                mcpController.HasSelectedMcpServers,
                callbacks.GetCurrentSessionSettings);
            var outputInsertController = new AgentOutputInsertController(
                agentPane,
                openNewTabWithContent,
                openSessionController.GetCurrentLastAnswerText,
                showError,
                getString,
                displayText.IsOutputPlaceholder,
                () => uiDispatcher.RunAsync(() => { }));
            Task TrackFileEditAsync(AgentFileEditPreview preview)
            {
                string? sessionId = callbacks.GetActiveRunContext()?.SessionId;
                return uiDispatcher.RunAsync(() => sessionEditController.Track(preview, sessionId));
            }

            var tabToolController = new AgentTabToolController(
                callbacks.GetActiveTabForContext,
                activeTabProvider,
                openTabsProvider,
                getTabText,
                insertIntoActiveEditorAsync,
                openNewTabWithContent,
                saveTabAsync,
                editTabAsync,
                fileTools,
                TrackFileEditAsync,
                action => uiDispatcher.RunAsync(action),
                action => uiDispatcher.RunAsync(action));

            var planController = new AgentPlanController(
                callbacks.GetActiveRunContext,
                confirmationController,
                openTabsProvider,
                openFileInEditorAsync,
                saveTabAsync,
                action => uiDispatcher.RunAsync(action),
                async action => await uiDispatcher.RunAsync(action),
                async action => await uiDispatcher.RunAsync(action),
                runOutputController.AppendRunActivityAsync,
                (context, line) => runOutputController.AppendRunOutputLineAsync(context, line),
                showError,
                getString);
            var toolExecutionController = new AgentToolExecutionController(
                llmService,
                fileTools,
                fileToolController,
                tabToolController,
                skillController,
                mcpController,
                callbacks.AddCurrentRunImageToolAttachment,
                planController.MakePlanAsync,
                callbacks.AppendActivity,
                getString);
            var runTranscriptService = new AgentRunTranscriptService();
            var toolBatchExecutor = new AgentToolBatchExecutor(
                fileTools, fileToolController, toolExecutionController, toolExecutionSessionGate,
                sessionEditController, runOutputController, runTranscriptService, uiDispatcher);
            var modelRequestBuilder = new AgentModelRequestBuilder(
                uiDispatcher, mcpController, skillController, promptContextService, llmToolCatalog,
                new AgentContextCompressionService(llmService, modelContextLimits), runTranscriptService,
                runOutputController, isChatTabOpen, getString, callbacks.UpdateContextStatsImmediate);
            var stepResponseHandler = new AgentStepResponseHandler(
                responseInspector, runTranscriptService, runOutputController, uiDispatcher,
                getString, callbacks.UpdateContextStatsImmediate);

            fileTools.ConfirmFileEditAsync = confirmationController.ConfirmFileEditAsync;
            fileTools.ConfirmPowerShellAsync = confirmationController.ConfirmPowerShellAsync;
            fileTools.ReadAttachmentPathsProvider = fileToolController.GetReadAttachmentPaths;
            fileTools.ConfirmExternalReadAsync = confirmationController.ConfirmExternalReadAsync;
            fileTools.FileEditCommittedAsync = TrackFileEditAsync;
            fileTools.ActivityReporter = callbacks.AppendActivity;
            fileTools.FileModifiedAsync = notifyFileModifiedAsync;

            return new AgentControllerComposition(
                uiDispatcher,
                displayText,
                attachmentController,
                presetController,
                skillController,
                mcpController,
                historyController,
                sessionEditController,
                openSessionController,
                promptContextService,
                outputInsertController,
                confirmationController,
                tabToolController,
                selectionContextController,
                fileToolController,
                toolExecutionController,
                toolBatchExecutor,
                modelRequestBuilder,
                stepResponseHandler,
                contextStatsController,
                planController,
                sessionRewindController,
                runOutputController,
                runTranscriptService,
                runWorkspaceResolver,
                runTextFormatter,
                responseStreamService,
                sessionHistoryCoordinator);
        }
    }
}
