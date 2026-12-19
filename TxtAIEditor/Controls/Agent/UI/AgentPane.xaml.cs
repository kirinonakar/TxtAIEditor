using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.ApplicationModel.DataTransfer;
using TxtAIEditor.Core.Models;

namespace TxtAIEditor.Controls
{
    public sealed class AgentOutputWrapper
    {
        private readonly AgentPane _pane;
        public AgentOutputWrapper(AgentPane pane)
        {
            _pane = pane;
        }

        public string Text => _pane.GetRawOutputText();
        public string SelectedText => _pane.SelectedOutputText;
    }

    public sealed class AgentAttachmentItem
    {
        public string Id { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Detail { get; set; } = string.Empty;
        public Visibility DetailVisibility { get; set; } = Visibility.Visible;
        public string TokenText { get; set; } = string.Empty;
        public string RemoveTooltip { get; set; } = string.Empty;
        public string IconGlyph { get; set; } = "\uE8A5";
    }

    public sealed class AgentHistoryItemViewModel
    {
        public string Id { get; set; } = string.Empty;
        public string? OrchestratorSessionId { get; set; }
        public bool IsMissingOrchestrator { get; set; }
        public string Title { get; set; } = string.Empty;
        public string TimeText { get; set; } = string.Empty;
    }

    public sealed class AgentOpenSessionItemViewModel
    {
        public string Id { get; set; } = string.Empty;
        public string? OrchestratorSessionId { get; set; }
        public string Title { get; set; } = string.Empty;
        public bool IsSelected { get; set; }
        public bool IsRunning { get; set; }
        public int CompletedNotificationCount { get; set; }
        public bool CanSelect { get; set; } = true;
        public bool CanClose { get; set; } = true;
    }

    public sealed class AgentSkillItem
    {
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public bool CanDelete { get; set; }
    }

    public sealed partial class AgentPane : UserControl
    {
        private readonly AgentPaneOutputController _outputController;
        private AgentDisplayLocalizer _displayText = AgentDisplayLocalizer.CreateWithResourceLoader();
        private readonly AgentPaneMenuCoordinator _menuCoordinator;
        private readonly AgentPaneSessionMenuCoordinator _sessionMenuCoordinator;
        private readonly AgentPaneReviewController _reviewController;
        private Func<string, string, string>? _getString;
        private string? _installedMcpToReveal;
        private string? _installedSkillToReveal;
        private IReadOnlyList<AgentAttachmentItem> _attachments = Array.Empty<AgentAttachmentItem>();

        public string RawOutputText => GetRawOutputText();
        public string SelectedOutputText => _outputController.SelectedOutputText;

        public AgentPane()
        {
            InitializeComponent();
            AgentMcpFlyout.OverlayInputPassThroughElement = AgentPromptInput;
            AgentSkillFlyout.OverlayInputPassThroughElement = AgentPromptInput;
            AgentPresetFlyout.OverlayInputPassThroughElement = AgentPromptInput;
            AgentPromptInput.GotFocus += (_, _) =>
            {
                if (AgentMcpFlyout.IsOpen)
                {
                    AgentMcpFlyout.Hide();
                }

                if (AgentSkillFlyout.IsOpen)
                {
                    AgentSkillFlyout.Hide();
                }

                if (AgentPresetFlyout.IsOpen)
                {
                    AgentPresetFlyout.Hide();
                }
            };
            _menuCoordinator = new AgentPaneMenuCoordinator(
                this,
                AgentMcpListPanel,
                AgentMcpFlyout,
                AgentSkillListPanel,
                AgentPresetListPanel,
                AgentPresetFlyout,
                AgentSelectedPresetScrollViewer,
                AgentSelectedPresetPanel,
                AgentSelectedPresetScrollButtons,
                AgentSelectedPresetScrollLeftButton,
                AgentSelectedPresetScrollRightButton,
                AgentSelectedPresetClearAllButton,
                new AgentPaneMenuCallbacks
                {
                    AgentPresetToggled = name => AgentPresetToggled?.Invoke(this, name),
                    AgentPresetEdited = name => AgentPresetEdited?.Invoke(this, name),
                    AgentPresetDeleted = name => AgentPresetDeleted?.Invoke(this, name),
                    AgentPresetRemoved = name => AgentPresetRemoved?.Invoke(this, name),
                    AgentSkillToggled = name => AgentSkillToggled?.Invoke(this, name),
                    AgentSkillDeleted = name => AgentSkillDeleted?.Invoke(this, name),
                    AgentSkillRemoved = name => AgentSkillRemoved?.Invoke(this, name),
                    AgentMcpToggled = name => AgentMcpToggled?.Invoke(this, name),
                    AgentMcpEdited = name => AgentMcpEdited?.Invoke(this, name),
                    AgentMcpSettingsRequested = name => AgentMcpSettingsRequested?.Invoke(this, name),
                    AgentMcpDeleted = name => AgentMcpDeleted?.Invoke(this, name),
                    AgentMcpRemoved = name => AgentMcpRemoved?.Invoke(this, name),
                    AgentSelectedChipsCleared = () => AgentSelectedChipsCleared?.Invoke(this, EventArgs.Empty)
                });
            _outputController = new AgentPaneOutputController(
                AgentOutputPages,
                AgentOutputScrollViewer,
                this);
            _sessionMenuCoordinator = new AgentPaneSessionMenuCoordinator(
                this,
                AgentHistoryListPanel,
                AgentHistoryFlyout,
                AgentOpenSessionsListPanel,
                AgentOpenSessionsFlyout,
                AgentNewSessionButton,
                AgentNewSessionButtonText,
                AgentNewSessionBadge,
                AgentNewSessionBadgeText,
                AgentOpenSessionsButton,
                AgentRewindSessionButton,
                new AgentPaneSessionMenuCallbacks
                {
                    HistorySelected = id => HistorySelected?.Invoke(this, id),
                    HistoryDeleted = id => HistoryDeleted?.Invoke(this, id),
                    OpenSessionSelected = SelectOpenSession,
                    OpenSessionClosed = id => OpenSessionClosed?.Invoke(this, id)
                });
            _reviewController = new AgentPaneReviewController(
                this,
                AgentReviewPanelsHost,
                AgentDiffConfirmPanel,
                AgentDiffConfirmHeader,
                AgentDiffConfirmDescription,
                AgentPowerShellCommandPanel,
                AgentPowerShellConfirmCommand,
                AgentPowerShellCopyButton,
                AgentPowerShellReviewButton,
                AgentPowerShellReviewPanel,
                AgentPowerShellReviewText,
                AgentPowerShellReviewColumn,
                AgentModifiedFilesPanel,
                AgentModifiedFilesContent,
                AgentModifiedFilesList,
                AgentModifiedFilesToggleIcon,
                preview => FileDiffRequested?.Invoke(this, preview),
                preview => FileRevertRequested?.Invoke(this, preview));

            ResetOutput(_displayText.OutputPlaceholder);
            Localize(_displayText.GetString);
        }

        public event RoutedEventHandler? RunRequested;
        public event RoutedEventHandler? StopRequested;
        public event EventHandler<string>? PromptQueued;
        public event RoutedEventHandler? NewSessionRequested;
        public event RoutedEventHandler? RewindSessionRequested;
        public event RoutedEventHandler? InsertOutputRequested;
        public event RoutedEventHandler? InsertNewTabOutputRequested;
        public event RoutedEventHandler? AddAttachmentRequested;
        public event EventHandler<AgentAttachmentItem>? RemoveAttachmentRequested;
        public event EventHandler<IEnumerable<string>>? FilesDropped;
        public event RoutedEventHandler? AgentPresetAddRequested;
        public event EventHandler<string>? AgentPresetToggled;
        public event EventHandler<string>? AgentPresetEdited;
        public event EventHandler<string>? AgentPresetDeleted;
        public event EventHandler<string>? AgentPresetRemoved;
        public event RoutedEventHandler? AgentPresetExportRequested;
        public event RoutedEventHandler? AgentPresetImportRequested;
        public event EventHandler? AgentSkillFlyoutOpened;
        public event EventHandler? AgentSkillRefreshRequested;
        public event EventHandler<string>? AgentSkillToggled;
        public event EventHandler<string>? AgentSkillDeleted;
        public event EventHandler<string>? AgentSkillRemoved;
        public event EventHandler? AgentMcpFlyoutOpened;
        public event RoutedEventHandler? AgentMcpAddRequested;
        public event RoutedEventHandler? AgentMcpExportRequested;
        public event RoutedEventHandler? AgentMcpImportRequested;
        public event RoutedEventHandler? AgentPluginImportRequested;
        public event EventHandler<string>? AgentMcpToggled;
        public event EventHandler<string>? AgentMcpEdited;
        public event EventHandler<string>? AgentMcpSettingsRequested;
        public event EventHandler<string>? AgentMcpDeleted;
        public event EventHandler<string>? AgentMcpRemoved;
        public event EventHandler? AgentSelectedChipsCleared;
        public event RoutedEventHandler? DiffApproved;
        internal event RoutedEventHandler? ExternalFolderApproved;
        public event RoutedEventHandler? DiffCancelled;
        public event EventHandler<string>? PowerShellReviewRequested;
        public event EventHandler<AgentFileEditPreview>? FileRevertRequested;
        public event EventHandler<AgentFileEditPreview>? FileDiffRequested;

        public event EventHandler<string>? HistorySelected;
        public event EventHandler<string>? HistoryDeleted;
        public event RoutedEventHandler? HistoryToolbarSaveClicked;
        public event RoutedEventHandler? HistoryToolbarDeleteClicked;
        public event EventHandler? OpenSessionsFlyoutOpened;
        public event EventHandler<string>? OpenSessionSelected;
        public event EventHandler<string>? OpenSessionClosed;
        public event EventHandler? AllOpenSessionsClosed;
        public event RoutedEventHandler? ModelNameClick;

        public AgentOutputWrapper Output => new AgentOutputWrapper(this);
        public TextBox Prompt => AgentPromptInput;
        public bool IsPromptInputFocused => AgentPromptInput.FocusState != FocusState.Unfocused;
        public TextBox Activity => AgentActivityText;
        public TextBlock ContextStats => AgentContextStatsText;
        public TextBlock TokenCount => AgentTokenCountText;
        internal (double Tokens, int Limit, string Text) ContextUsage => (_contextTokens, _contextTokenLimit, _contextTokenText);

        internal void SetContextUsage(double tokens, int limit, string text)
        {
            _contextTokens = tokens;
            _contextTokenLimit = limit;
            _contextTokenText = text;
        }

        public CheckBox PlanningModeCheckBox => AgentPlanningModeCheckBox;
        public bool PlanningMode => AgentPlanningModeCheckBox.IsChecked == true;
        public bool UseSubagents
        {
            get => AgentSubagentsCheckBox.IsChecked == true;
            set => AgentSubagentsCheckBox.IsChecked = value;
        }
        internal bool PlanningModeEnabled => AgentPlanningModeCheckBox.IsEnabled;
        internal bool SubagentsEnabled => AgentSubagentsCheckBox.IsEnabled;

        internal void TogglePlanningMode()
        {
            if (AgentPlanningModeCheckBox.IsEnabled)
            {
                AgentPlanningModeCheckBox.IsChecked = AgentPlanningModeCheckBox.IsChecked != true;
            }
        }

        internal void ToggleSubagents()
        {
            if (AgentSubagentsCheckBox.IsEnabled)
            {
                AgentSubagentsCheckBox.IsChecked = AgentSubagentsCheckBox.IsChecked != true;
            }
        }
        public CheckBox SubagentsCheckBox => AgentSubagentsCheckBox;
        public ToggleButton StreamToTabToggleButton => AgentStreamToTabToggleButton;
        internal event Action? ChatTabToggleRequested;

        internal void ToggleChatTab() => ChatTabToggleRequested?.Invoke();

        internal void UpdateChatTabToggle(bool isActive, bool showOutline)
        {
            AgentStreamToTabToggleButton.IsChecked = isActive;
            ChatTabOutline.Visibility = showOutline ? Visibility.Visible : Visibility.Collapsed;
        }

        internal void RaiseDroppedFiles(IEnumerable<string> filePaths) => FilesDropped?.Invoke(this, filePaths);

        internal void RequestAddAttachment() => AddAttachmentRequested?.Invoke(this, new RoutedEventArgs());

        internal event Action? ClearAttachmentsRequested;

        internal void RequestClearAttachments() => ClearAttachmentsRequested?.Invoke();

        internal IReadOnlyList<AgentAttachmentItem> Attachments => _attachments;

        internal void RequestRemoveAttachment(string id)
        {
            foreach (var attachment in _attachments)
            {
                if (string.Equals(attachment.Id, id, StringComparison.Ordinal))
                {
                    RemoveAttachmentRequested?.Invoke(this, attachment);
                    return;
                }
            }
        }

        public bool HideHtmlCodeBlocks
        {
            get => _outputController.HideHtmlCodeBlocks;
            set => _outputController.HideHtmlCodeBlocks = value;
        }
        public bool IsThinkingActivityActive => _outputController.IsThinkingActivityActive;
        internal Func<string>? LiveThinkingLabel => _outputController.LiveThinkingLabel;

        private bool _isBusy;
        private bool _canRewindSession;
        private bool _isProgrammaticPromptClear;
        private double _contextTokens;
        private int _contextTokenLimit;
        private string _contextTokenText = string.Empty;
        private string _runButtonText = string.Empty;
        private string _stopButtonText = string.Empty;
        private string _sendButtonText = string.Empty;

        public void ApplySettings(EditorSettings settings)
        {
            _outputController.SetFont(
                string.IsNullOrWhiteSpace(settings.AgentFontFamily)
                    ? "Segoe UI, Segoe UI Emoji, Segoe UI Symbol"
                    : settings.AgentFontFamily.Trim(),
                Math.Clamp(settings.AgentFontSize, 8.0, 36.0));

            AgentPromptInput.FontFamily = new FontFamily(
                string.IsNullOrWhiteSpace(settings.AgentPromptFontFamily)
                    ? "Segoe UI, Malgun Gothic"
                    : settings.AgentPromptFontFamily.Trim());
            AgentPromptInput.FontSize = Math.Clamp(settings.AgentPromptFontSize, 8.0, 36.0);

            HideHtmlCodeBlocks = !settings.LlmAgentVerbose;
        }

        public void Localize(Func<string, string, string> getString)
        {
            _getString = getString;
            _displayText = new AgentDisplayLocalizer(getString);
            _menuCoordinator.Localize(getString);
            _outputController.Localize(getString);

            AgentContextStatsText.Text = getString("AgentContextStatsDefault", "현재 탭과 선택 영역을 맥락으로 사용");
            AgentPlanningModeCheckBox.Content = getString("AgentIncludeActiveFile", "계획 모드 (Planning mode)");
            AgentSubagentsCheckBox.Content = getString("AgentUseSubagents", "서브에이전트");
            string chatTabText = getString("AgentStreamToTab", "채팅 탭");
            ToolTipService.SetToolTip(AgentStreamToTabToggleButton, chatTabText + " (Ctrl+4)");
            AutomationProperties.SetName(AgentStreamToTabToggleButton, chatTabText);
            AgentPromptInput.PlaceholderText = getString("AgentPromptPlaceholder", "Agent에게 맡길 작업 입력...");
            ToolTipService.SetToolTip(AgentMcpButton, getString("AgentMcpButtonTooltip", "MCP 서버"));
            AgentMcpTitleText.Text = getString("AgentMcpTitle", "MCP");
            AgentMcpFilterTextBox.PlaceholderText = getString("AgentMcpFilterPlaceholder", "MCP 검색...");
            AgentAddMcpText.Text = getString("AgentMcpAddText", "MCP 추가");
            AgentExportMcpText.Text = getString("PresetExportText", "내보내기");
            AgentImportMcpText.Text = getString("PresetImportText", "가져오기");
            AgentImportPluginText.Text = getString("AgentPluginImportText", "Agent Plugin 설치");
            ToolTipService.SetToolTip(AgentAddAttachmentButton, getString("AgentAddAttachmentTooltip", "이미지 또는 파일 추가"));
            ToolTipService.SetToolTip(AgentSkillButton, getString("AgentSkillButtonTooltip", "스킬"));
            AgentSkillFilterTextBox.PlaceholderText = getString("AgentSkillFilterPlaceholder", "스킬 검색...");
            AgentSkillTitleText.Text = getString("AgentSkillTitle", "스킬");
            ToolTipService.SetToolTip(AgentSkillOpenFolderButton, getString("AgentSkillOpenFolderTooltip", "스킬 폴더 열기"));
            ToolTipService.SetToolTip(AgentPresetButton, getString("AgentPresetButtonTooltip", "페르소나/지침 프리셋"));
            ToolTipService.SetToolTip(AgentSkillRefreshButton, getString("AgentSkillRefreshTooltip", "스킬 디렉터리를 다시 스캔"));
            AgentAddPresetText.Text = getString("AgentPresetAddText", "프리셋 추가");
            AgentExportPresetText.Text = getString("PresetExportText", "내보내기");
            AgentImportPresetText.Text = getString("PresetImportText", "가져오기");
            _runButtonText = getString("AgentRunButton", "실행");
            _stopButtonText = getString("AgentStopButton", "중단");
            _sendButtonText = getString("AgentSendButton", "전송");
            UpdateRunButtonContent();
            string newSessionButtonText = getString("AgentNewSessionButton", "새 세션");
            ToolTipService.SetToolTip(AgentRewindSessionButton, getString("AgentRewindSessionTooltip", "이전 프롬프트 입력 전으로 되감기"));
            ToolTipService.SetToolTip(AgentOpenSessionsButton, getString("AgentOpenSessionsTooltip", "열린 세션"));
            AgentApprovalPendingBadgeText.Text = getString("AgentApprovalPendingBadgeText", "승인 대기");
            string approvalPendingTooltip = getString("AgentApprovalPendingBadgeTooltip", "에이전트가 사용자 승인을 기다리고 있습니다.");
            ToolTipService.SetToolTip(AgentApprovalPendingBadge, approvalPendingTooltip);
            AutomationProperties.SetName(AgentApprovalPendingBadge, approvalPendingTooltip);
            AgentOpenSessionsTitleText.Text = getString("AgentOpenSessionsTitle", "열린 세션");
            AgentCloseAllOpenSessionsButton.Content = getString("AgentOpenSessionsCloseAllText", "모두 닫기");
            ToolTipService.SetToolTip(AgentHistoryButton, getString("AgentHistoryTooltip", "세션 히스토리"));
            AgentHistoryTitleText.Text = string.Format(getString("AgentHistoryTitle", "세션 히스토리 (최근 {0}개)"),
                AgentHistoryStore.MaxGroups);
            string saveHistoryTooltip = getString("AgentSaveHistoryTooltip", "현재 세션의 verbose 히스토리를 현재 폴더에 저장");
            ToolTipService.SetToolTip(AgentSaveHistoryButton, saveHistoryTooltip);
            AutomationProperties.SetName(AgentSaveHistoryButton, saveHistoryTooltip);
            ToolTipService.SetToolTip(AgentDeleteHistoryButton, getString("AgentDeleteHistoryTooltip", "히스토리 삭제"));
            AgentInsertOutputButton.Content = getString("AgentLastAnswerButtonText", "마지막 답변");
            AgentActivityHeaderText.Text = getString("AgentActivityHeader", "진행 상황");
            if (_displayText.IsActivityIdle(AgentActivityText.Text))
            {
                AgentActivityText.Text = _displayText.ActivityIdle;
            }
            ToolTipService.SetToolTip(AgentInsertOutputButton, getString("AgentLastAnswerNewTabTooltip", "마지막 Agent 답변을 새 탭에 입력"));
            AgentInsertNewTabOutputButton.Content = getString("AgentInsertNewTabOutputButtonText", "새 탭에 입력");
            ToolTipService.SetToolTip(AgentInsertNewTabOutputButton, getString("AgentInsertNewTabOutputTooltip", "Agent 응답을 새 탭에 입력 (선택한 경우 선택부위만)"));
            ToolTipService.SetToolTip(AgentSelectedPresetScrollLeftButton, getString("AgentSelectedChipsScrollLeftTooltip", "선택 칩 왼쪽으로 스크롤"));
            ToolTipService.SetToolTip(AgentSelectedPresetScrollRightButton, getString("AgentSelectedChipsScrollRightTooltip", "선택 칩 오른쪽으로 스크롤"));
            ToolTipService.SetToolTip(AgentSelectedPresetClearAllButton, getString("AgentSelectedChipsClearAllTooltip", "모든 선택 칩 삭제"));

            AgentDiffCancelButton.Content = getString("AgentDiffCancelButton", "취소");
            string powerShellCopyTooltip = getString("AgentPowerShellCopyTooltip", "명령 복사");
            ToolTipService.SetToolTip(AgentPowerShellCopyButton, powerShellCopyTooltip);
            AutomationProperties.SetName(AgentPowerShellCopyButton, powerShellCopyTooltip);
            AgentPowerShellReviewButton.Content = getString("AgentPowerShellReviewButton", "리뷰");
            if (AgentDiffConfirmPanel.Visibility != Visibility.Visible)
            {
                AgentDiffApproveButton.Content = getString("AgentDiffApplyButton", "승인");
                AgentDiffConfirmHeader.Text = getString("AgentDiffConfirmHeaderDefault", "파일 변경 확인");
                AgentDiffConfirmDescription.Text = getString("AgentDiffConfirmDescriptionDefault", "파일을 수정하시겠습니까?");
            }
            AgentModifiedFilesHeader.Text = getString("AgentModifiedFilesHeader", "변경됨 (클릭 시 비교)");
            AgentModifiedFilesDescription.Text = getString("AgentModifiedFilesDescription", "수정된 파일 목록입니다. 되돌리려면 우측 아이콘을 클릭하세요.");
            ToolTipService.SetToolTip(AgentModifiedFilesCloseButton, getString("AgentModifiedFilesCloseTooltip", "목록 닫기"));
            UpdateModifiedFilesToggleAccessibility();
            _menuCoordinator.RebuildAll();
            _sessionMenuCoordinator.Localize(getString, newSessionButtonText);
        }

        public void SetBusy(bool isBusy, bool isSubagent)
        {
            if (!isBusy)
            {
                _outputController.FlushPendingOutput();
                _outputController.ResumeDeferredOutputRendering();
            }

            _isBusy = isBusy;
            AgentRunButton.IsEnabled = isBusy || !isSubagent;
            AgentPromptInput.IsReadOnly = isSubagent;
            AgentPlanningModeCheckBox.IsEnabled = !isSubagent;
            AgentSubagentsCheckBox.IsEnabled = !isBusy && !isSubagent;
            UpdateRunButtonContent();
            AgentNewSessionButton.IsEnabled = true;
            UpdateRewindSessionButtonEnabled();
            AgentOpenSessionsButton.IsEnabled = true;
            AgentHistoryButton.IsEnabled = true;
            AgentSaveHistoryButton.IsEnabled = !isBusy;
            AgentDeleteHistoryButton.IsEnabled = !isBusy;
            _sessionMenuCoordinator.SetBusy(isBusy);

            if (!isBusy)
            {
                _outputController.ScrollToEnd(true);
            }
        }

        public void SetCanRewindSession(bool canRewind)
        {
            _canRewindSession = canRewind;
            UpdateRewindSessionButtonEnabled();
        }

        public void SetSessionTitle(string title)
        {
            string text = title ?? string.Empty;
            AgentSessionTitleText.Text = text;
            ToolTipService.SetToolTip(AgentSessionTitleText, text);
        }

        public void SetApprovalPending(bool pending)
        {
            AgentApprovalPendingBadge.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
        }

        private void UpdateRewindSessionButtonEnabled()
        {
            if (AgentRewindSessionButton == null)
            {
                return;
            }

            AgentRewindSessionButton.IsEnabled = !_isBusy && _canRewindSession;
}

private Style? _accentRunButtonStyle;

        private void UpdateRunButtonContent()
        {
            _accentRunButtonStyle ??= AgentRunButton.Style;
            if (!_isBusy)
            {
                AgentRunButton.Content = _runButtonText;
                AgentRunButton.Style = _accentRunButtonStyle;
                return;
            }

            bool hasPendingPrompt = !string.IsNullOrWhiteSpace(AgentPromptInput.Text);
            AgentRunButton.Content = hasPendingPrompt ? _sendButtonText : _stopButtonText;
            AgentRunButton.Style = hasPendingPrompt
                ? _accentRunButtonStyle
                : (Style)Application.Current.Resources["StopButtonStyle"];
        }

        public void ClearActivity(string idleText)
        {
            AgentActivityText.Text = idleText;
        }

        public void AppendActivity(string message)
        {
            string timestamp = DateTime.Now.ToString("HH:mm:ss");
            AppendOutputLine($"{timestamp}  {message}");
            AppendActivityTextLine(timestamp, message);
        }

        public void AppendActivityPreservingThinking(string message)
        {
            string timestamp = DateTime.Now.ToString("HH:mm:ss");
            _outputController.AppendActivityLinePreservingThinking($"{timestamp}  {message}");
            AppendActivityTextLine(timestamp, message);
        }

        private void AppendActivityTextLine(string timestamp, string message)
        {
            string line = $"{timestamp}  {message}";
            if (string.IsNullOrWhiteSpace(AgentActivityText.Text) ||
                _displayText.IsActivityIdle(AgentActivityText.Text))
            {
                AgentActivityText.Text = line;
            }
            else
            {
                AgentActivityText.Text += Environment.NewLine + line;
            }

            AgentActivityText.SelectionStart = AgentActivityText.Text.Length;
            AgentActivityText.SelectionLength = 0;
        }

        public void AppendOutputText(string text)
        {
            _outputController.AppendOutputText(text);
        }

        public int AppendOutputLine(string line) => _outputController.AppendOutputLine(line);

        public int BeginOutputBlock(string title) => _outputController.BeginOutputBlock(title);

        public void BeginThinkingActivity(string label, Func<string>? liveLabel = null)
        {
            _outputController.BeginThinkingActivity(label, liveLabel);
        }

        public void UpdateThinkingActivity(string label)
        {
            _outputController.UpdateThinkingActivity(label);
        }

        public void StopThinkingActivity()
        {
            _outputController.StopThinkingActivity();
        }

        public void ResumeThinkingActivityFromOutput(string timestamp = "", Func<string>? liveLabel = null)
        {
            _outputController.ResumeThinkingActivityFromOutput(timestamp, liveLabel);
        }

        public void ResetOutput(string text)
        {
            _outputController.ResetOutput(text);
        }

        public string GetRawOutputText()
        {
            return _outputController.RawOutputText;
        }

        private void OnAgentOutputScrollViewerViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
        {
            _outputController.OnScrollViewerViewChanged();
        }
        private bool IsControlDown()
        {
            return IsKeyDown(VirtualKey.Control) ||
                   IsKeyDown(VirtualKey.LeftControl) ||
                   IsKeyDown(VirtualKey.RightControl);
        }

        private static bool IsKeyDown(VirtualKey key)
        {
            return (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key) &
                    Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
        }

        private void RequestRunFromPrompt()
        {
            if (AgentPromptInput.IsReadOnly)
            {
                return;
            }

            if (_isBusy)
            {
                if (!string.IsNullOrWhiteSpace(AgentPromptInput.Text))
                {
                    QueueFollowUpPrompt();
                }

                return;
            }

            RunRequested?.Invoke(AgentPromptInput, new RoutedEventArgs());
        }

        private void OnRunClick(object sender, RoutedEventArgs e)
        {
            if (_isBusy)
            {
                if (!string.IsNullOrWhiteSpace(AgentPromptInput.Text))
                {
                    QueueFollowUpPrompt();
                    return;
                }

                StopRequested?.Invoke(sender, e);
                return;
            }

            RunRequested?.Invoke(sender, e);
        }

        private void OnNewSessionClick(object sender, RoutedEventArgs e)
        {
            NewSessionRequested?.Invoke(sender, e);
        }

        private void OnRewindSessionClick(object sender, RoutedEventArgs e)
        {
            RewindSessionRequested?.Invoke(sender, e);
        }

        private void OnClearPromptClick(object sender, RoutedEventArgs e)
        {
            AgentPromptInput.Text = string.Empty;
            AgentPromptInput.Focus(FocusState.Programmatic);
        }

        public bool IsProgrammaticPromptClear => _isProgrammaticPromptClear;

        public void ClearPromptForRun()
        {
            _isProgrammaticPromptClear = true;
            try
            {
                AgentPromptInput.Text = string.Empty;
            }
            finally
            {
                _isProgrammaticPromptClear = false;
            }

            UpdateRunButtonContent();
        }

        private void QueueFollowUpPrompt()
        {
            string prompt = AgentPromptInput.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(prompt))
            {
                return;
            }

            ClearPromptForRun();
            PromptQueued?.Invoke(this, prompt);
        }

        private void OnPromptTextChanged(object sender, TextChangedEventArgs e)
        {
            Visibility visibility = string.IsNullOrEmpty(AgentPromptInput.Text)
                ? Visibility.Collapsed
                : Visibility.Visible;
            if (AgentClearPromptButton.Visibility != visibility)
            {
                AgentClearPromptButton.Visibility = visibility;
            }

            UpdateRunButtonContent();
        }

        private void OnAgentHistoryFlyoutOpened(object sender, object e)
        {
            _sessionMenuCoordinator.RebuildHistoryMenu();
        }

        private void OnAgentOpenSessionsFlyoutOpened(object sender, object e)
        {
            OpenSessionsFlyoutOpened?.Invoke(this, EventArgs.Empty);
            _sessionMenuCoordinator.RebuildOpenSessionMenu();
        }

        private void OnAgentCloseAllOpenSessionsClick(object sender, RoutedEventArgs e)
        {
            AgentOpenSessionsFlyout.Hide();
            RequestCloseAllSessions();
        }

        private void OnDeleteHistoryClick(object sender, RoutedEventArgs e)
        {
            HistoryToolbarDeleteClicked?.Invoke(this, e);
        }

        private void OnSaveHistoryClick(object sender, RoutedEventArgs e)
        {
            HistoryToolbarSaveClicked?.Invoke(this, e);
        }

        private void OnInsertOutputClick(object sender, RoutedEventArgs e)
        {
            InsertOutputRequested?.Invoke(sender, e);
        }

        private void OnInsertNewTabOutputClick(object sender, RoutedEventArgs e)
        {
            InsertNewTabOutputRequested?.Invoke(sender, e);
        }

        private void OnAddAttachmentClick(object sender, RoutedEventArgs e)
        {
            AddAttachmentRequested?.Invoke(sender, e);
        }

        private void OnAgentGridDragOver(object sender, DragEventArgs e)
        {
            if (e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
            {
                e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
                e.DragUIOverride.Caption = _getString?.Invoke("AgentAttachFileCaption", "파일 첨부") ?? "파일 첨부";
                e.DragUIOverride.IsCaptionVisible = true;
                e.DragUIOverride.IsContentVisible = true;
                e.Handled = true;
            }
            else
            {
                e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;
                e.Handled = true;
            }
        }

        private async void OnAgentGridDrop(object sender, DragEventArgs e)
        {
            if (!e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
            {
                return;
            }

            e.Handled = true;
            try
            {
                var items = await e.DataView.GetStorageItemsAsync();
                var filePaths = new List<string>();
                foreach (var item in items)
                {
                    if (!string.IsNullOrWhiteSpace(item.Path) && System.IO.File.Exists(item.Path))
                    {
                        filePaths.Add(item.Path);
                    }
                }

                if (filePaths.Count > 0)
                {
                    FilesDropped?.Invoke(this, filePaths);
                }
            }
            catch
            {
                // 드롭 처리 중 오류 무시
            }
        }

        private void OnAgentAddPresetClickInPanel(object sender, RoutedEventArgs e)
        {
            AgentPresetFlyout.Hide();
            AgentPresetAddRequested?.Invoke(sender, e);
        }

        private void OnAgentExportPresetClickInPanel(object sender, RoutedEventArgs e)
        {
            AgentPresetExportRequested?.Invoke(sender, e);
            AgentPresetFlyout.Hide();
        }

        private void OnAgentImportPresetClickInPanel(object sender, RoutedEventArgs e)
        {
            AgentPresetImportRequested?.Invoke(sender, e);
            AgentPresetFlyout.Hide();
        }

        private void OnAgentAddMcpClickInPanel(object sender, RoutedEventArgs e)
        {
            AgentMcpAddRequested?.Invoke(sender, e);
            AgentMcpFlyout.Hide();
        }

        private void OnAgentExportMcpClickInPanel(object sender, RoutedEventArgs e)
        {
            AgentMcpExportRequested?.Invoke(sender, e);
            AgentMcpFlyout.Hide();
        }

        private void OnAgentImportMcpClickInPanel(object sender, RoutedEventArgs e)
        {
            AgentMcpImportRequested?.Invoke(sender, e);
            AgentMcpFlyout.Hide();
        }

        private void OnAgentImportPluginClickInPanel(object sender, RoutedEventArgs e)
        {
            AgentPluginImportRequested?.Invoke(sender, e);
            AgentMcpFlyout.Hide();
        }

        private void OnAgentMcpFlyoutOpened(object sender, object e)
        {
            AgentMcpFlyoutOpened?.Invoke(this, EventArgs.Empty);
            _menuCoordinator.RebuildAgentMcpMenu();
            RevealInstalledRow(AgentMcpFlyout, AgentMcpListPanel, AgentMcpFilterTextBox, ref _installedMcpToReveal);
        }

        private void OnAgentMcpFilterTextChanged(object sender, TextChangedEventArgs e)
        {
            _menuCoordinator.SetAgentMcpFilter(AgentMcpFilterTextBox.Text);
        }

        private void OnAgentPresetFlyoutOpened(object sender, object e)
        {
            _menuCoordinator.RebuildAgentPresetMenu();
        }

        private void OnAgentSkillFlyoutOpened(object sender, object e)
        {
            AgentSkillFlyoutOpened?.Invoke(this, EventArgs.Empty);
            _menuCoordinator.RebuildAgentSkillMenu();
            RevealInstalledRow(AgentSkillFlyout, AgentSkillListPanel, AgentSkillFilterTextBox, ref _installedSkillToReveal);
        }

        private void OnAgentSkillFilterTextChanged(object sender, TextChangedEventArgs e)
        {
            _menuCoordinator.SetAgentSkillFilter(AgentSkillFilterTextBox.Text);
        }

        private void OnAgentSkillRefreshClick(object sender, TappedRoutedEventArgs e)
        {
            AgentSkillRefreshRequested?.Invoke(this, EventArgs.Empty);
            AgentSkillFlyout.Hide();
        }

        private void OnAgentSkillOpenFolderClick(object sender, TappedRoutedEventArgs e)
        {
            try
            {
                string path = AgentSkillDirectories.UserSkillsDirectory;
                if (!System.IO.Directory.Exists(path))
                {
                    System.IO.Directory.CreateDirectory(path);
                }

                var startInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    UseShellExecute = false
                };
                startInfo.ArgumentList.Add(path);
                System.Diagnostics.Process.Start(startInfo);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to open skills directory: {ex.Message}");
            }
            AgentSkillFlyout.Hide();
        }

        private void OnRemoveAttachmentClick(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is AgentAttachmentItem item)
            {
                RemoveAttachmentRequested?.Invoke(this, item);
            }
        }

        private void OnPromptInputKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key != VirtualKey.Enter)
            {
                return;
            }

            if (!IsControlDown())
            {
                return;
            }

            e.Handled = true;
            RequestRunFromPrompt();
        }

        private void OnPromptRunKeyboardAcceleratorInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
        {
            args.Handled = true;
            RequestRunFromPrompt();
        }

        private void OnDiffApproveClick(object sender, RoutedEventArgs e)
        {
            DiffApproved?.Invoke(sender, e);
        }

        private void OnExternalFolderApproveClick(object sender, RoutedEventArgs e)
        {
            ExternalFolderApproved?.Invoke(sender, e);
        }

        private void OnModelNameClick(object sender, RoutedEventArgs e)
        {
            ModelNameClick?.Invoke(sender, e);
        }

        private void OnDiffCancelClick(object sender, RoutedEventArgs e)
        {
            DiffCancelled?.Invoke(sender, e);
        }

        private void OnPowerShellCopyClick(object sender, RoutedEventArgs e)
        {
            string command = _reviewController.PowerShellCommand;
            if (string.IsNullOrEmpty(command))
            {
                return;
            }

            var package = new DataPackage();
            package.SetText(command);
            Clipboard.SetContent(package);
            Clipboard.Flush();
        }

        private void OnPowerShellReviewClick(object sender, RoutedEventArgs e)
        {
            string command = _reviewController.PowerShellCommand;
            if (string.IsNullOrWhiteSpace(command))
            {
                return;
            }

            PowerShellReviewRequested?.Invoke(this, command);
        }

        public void UpdateAgentPresetsMenu(
            IReadOnlyList<string> presetNames,
            IReadOnlyCollection<string> selectedPresetNames,
            Func<string, string, string> getString)
        {
            _menuCoordinator.UpdateAgentPresetsMenu(presetNames, selectedPresetNames, getString);
        }

        public void UpdateAgentSkillsMenu(
            IReadOnlyList<AgentSkillItem> skills,
            IReadOnlyCollection<string> selectedSkillNames,
            Func<string, string, string> getString)
        {
            _menuCoordinator.UpdateAgentSkillsMenu(skills, selectedSkillNames, getString);
        }

        public void UpdateAgentSkillSelection(
            IReadOnlyCollection<string> selectedSkillNames,
            Func<string, string, string> getString)
        {
            _menuCoordinator.UpdateAgentSkillSelection(selectedSkillNames, getString);
        }

        public void UpdateAgentMcpMenu(
            IReadOnlyList<AgentMcpItem> mcpItems,
            IReadOnlyCollection<string> selectedMcpNames,
            Func<string, string, string> getString)
        {
            _menuCoordinator.UpdateAgentMcpMenu(mcpItems, selectedMcpNames, getString);
        }

        internal IReadOnlyList<AgentSelectedChip> SelectedChips => _menuCoordinator.GetSelectedChips();

        internal void RequestRemoveSelectedChip(string kind, string name)
        {
            switch (kind)
            {
                case AgentSelectedChipKinds.Preset:
                    AgentPresetRemoved?.Invoke(this, name);
                    break;
                case AgentSelectedChipKinds.Skill:
                    AgentSkillRemoved?.Invoke(this, name);
                    break;
                case AgentSelectedChipKinds.Mcp:
                    AgentMcpRemoved?.Invoke(this, name);
                    break;
            }
        }

        internal void RequestClearSelectedChips() => AgentSelectedChipsCleared?.Invoke(this, EventArgs.Empty);

        internal void RevealInstalledAgentItem(AgentPluginEntry entry)
        {
            if (entry.Type == "skill")
            {
                _installedSkillToReveal = entry.Name;
                RevealInstalledRow(AgentSkillFlyout, AgentSkillListPanel, AgentSkillFilterTextBox, ref _installedSkillToReveal);
            }
            else
            {
                _installedMcpToReveal = entry.Name;
                RevealInstalledRow(AgentMcpFlyout, AgentMcpListPanel, AgentMcpFilterTextBox, ref _installedMcpToReveal);
            }
        }

        private void RevealInstalledRow(Flyout flyout, StackPanel list, TextBox filter, ref string? pendingName)
        {
            if (!flyout.IsOpen || pendingName is not string name)
            {
                return;
            }

            pendingName = null;
            if (FindInstalledRow(list, name) == null && !string.IsNullOrWhiteSpace(filter.Text))
            {
                filter.Text = string.Empty;
            }

            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (flyout.IsOpen)
                {
                    FindInstalledRow(list, name)?.StartBringIntoView();
                }
            });
        }

        private static FrameworkElement? FindInstalledRow(StackPanel list, string name)
        {
            foreach (UIElement child in list.Children)
            {
                if (child is FrameworkElement { Tag: string itemName } row &&
                    itemName.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    return row;
                }
            }
            return null;
        }

        private void OnSelectedPresetScrollViewerViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
        {
            _menuCoordinator.OnSelectedPresetScrollViewerViewChanged();
        }

        private void OnSelectedPresetScrollViewerSizeChanged(object sender, SizeChangedEventArgs e)
        {
            _menuCoordinator.OnSelectedPresetScrollViewerSizeChanged();
        }

        private void OnSelectedPresetPanelSizeChanged(object sender, SizeChangedEventArgs e)
        {
            _menuCoordinator.OnSelectedPresetPanelSizeChanged();
        }

        private void OnSelectedPresetScrollLeftClick(object sender, RoutedEventArgs e)
        {
            _menuCoordinator.OnSelectedPresetScrollLeftClick();
        }

        private void OnSelectedPresetScrollRightClick(object sender, RoutedEventArgs e)
        {
            _menuCoordinator.OnSelectedPresetScrollRightClick();
        }

        private void OnSelectedPresetClearAllClick(object sender, RoutedEventArgs e)
        {
            _menuCoordinator.OnSelectedPresetClearAllClick();
        }

        public void ShowDiffConfirm(string header, string description)
        {
            _reviewController.ShowDiffConfirm(header, description);
        }

        internal void ShowExternalReadConfirm(string header, string description, string approveText, string? folderText)
        {
            AgentDiffApproveButton.Content = approveText;
            AgentDiffConfirmDescription.IsTextSelectionEnabled = true;
            SetExternalFolderButton(folderText);
            _reviewController.ShowDiffConfirm(header, description);
        }

        internal void ShowPowerShellConfirm(string header, string description, string command,
            IReadOnlyList<(string Reason, PowerShellRisk Risk)> reasons, string? folderText)
        {
            SetExternalFolderButton(folderText);
            _reviewController.ShowPowerShellConfirm(header, description, command, reasons);
        }

        private void SetExternalFolderButton(string? text)
        {
            AgentExternalFolderText.Text = text ?? string.Empty;
            AgentExternalFolderButton.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
        }

        internal void ShowPowerShellReview(string? text, bool busy)
        {
            _reviewController.ShowPowerShellReview(text, busy);
        }

        public void HideDiffConfirm()
        {
            _reviewController.HideDiffConfirm();
            SetExternalFolderButton(null);
            AgentDiffApproveButton.Content = _getString?.Invoke("AgentDiffApplyButton", "승인") ?? "승인";
            AgentDiffConfirmDescription.IsTextSelectionEnabled = false;
        }

        public void UpdateModifiedFiles(IReadOnlyList<AgentFileEditPreview> edits)
        {
            _reviewController.UpdateModifiedFiles(edits);
        }

        public void UpdateAttachments(IReadOnlyList<AgentAttachmentItem> attachments)
        {
            _attachments = attachments;
            AgentAttachmentsList.ItemsSource = attachments;
            AgentAttachmentsList.Visibility = attachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void OnModifiedFilesListItemClick(object sender, ItemClickEventArgs e)
        {
            _reviewController.OpenFileDiff(e.ClickedItem);
        }

        private void OnRevertFileClick(object sender, RoutedEventArgs e)
        {
            _reviewController.RevertFile(sender);
        }

        private void OnModifiedFilesCloseClick(object sender, RoutedEventArgs e)
        {
            _reviewController.CloseModifiedFiles();
        }

        private void OnModifiedFilesToggleClick(object sender, RoutedEventArgs e)
        {
            _reviewController.ToggleModifiedFiles();
            UpdateModifiedFilesToggleAccessibility();
        }

        private void UpdateModifiedFilesToggleAccessibility()
        {
            if (_getString == null)
            {
                return;
            }

            string text = _reviewController.IsModifiedFilesMinimized
                ? _getString("AgentModifiedFilesRestoreTooltip", "변경 파일 목록 복구")
                : _getString("AgentModifiedFilesMinimizeTooltip", "변경 파일 목록 최소화");
            ToolTipService.SetToolTip(AgentModifiedFilesToggleButton, text);
            AutomationProperties.SetName(AgentModifiedFilesToggleButton, text);
        }

        public void UpdateModelName(string text)
        {
            if (!string.Equals(AgentModelNameText.Text, text, StringComparison.Ordinal))
            {
                AgentModelNameText.Text = text;
            }
        }

        public void UpdateHistoryItems(List<AgentHistoryItemViewModel> items, string? selectedId)
        {
            _sessionMenuCoordinator.UpdateHistoryItems(items, selectedId);
        }

        public void UpdateOpenSessionItems(List<AgentOpenSessionItemViewModel> items, string? selectedId)
        {
            _sessionMenuCoordinator.UpdateOpenSessionItems(items);
        }

        internal IReadOnlyList<AgentOpenSessionItemViewModel> OpenSessionItems => _sessionMenuCoordinator.OpenSessionItems;

        internal void SelectOpenSession(string sessionId) => OpenSessionSelected?.Invoke(this, sessionId);

        internal void RequestNewSession() => NewSessionRequested?.Invoke(AgentNewSessionButton, new RoutedEventArgs());

        internal void RequestCloseAllSessions() => AllOpenSessionsClosed?.Invoke(this, EventArgs.Empty);

    }
}
