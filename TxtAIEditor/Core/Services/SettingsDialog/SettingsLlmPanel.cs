using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TxtAIEditor.Core.Interfaces;
using TxtAIEditor.Core.Models;
using TxtAIEditor.Core.Services.LLM;

namespace TxtAIEditor.Core.Services
{
    internal sealed class SettingsLlmPanel : UserControl
    {
        private readonly EditorSettings _settings;
        private readonly ILLMService _llmService;
        private readonly Func<string, string, string> _getString;
        private readonly ComboBox _llmProviderCombo;
        private readonly TextBox _llmEndpointBox;
        private readonly ComboBox _llmModelCombo;
        private readonly ComboBox _visionFallbackProviderCombo;
        private readonly ComboBox _visionFallbackModelCombo;
        private readonly ComboBox _visionFallbackThinkingLevelCombo;
        private readonly PasswordBox _llmApiKeyBox;
        private readonly StackPanel _llmCredentialSettings = new() { Spacing = 6 };
        private readonly StackPanel _llmApiFormatSettings = new() { Spacing = 6 };
        private readonly SettingsChatGptAccountPanel _chatGptAccountPanel;
        private Task? _chatGptModelsLoad;
        private readonly ComboBox _webSearchProviderCombo;
        private readonly PasswordBox _exaApiKeyBox;
        private readonly PasswordBox _keenableApiKeyBox;
        private readonly TextBox _systemPromptBox;
        private readonly CheckBox _confirmBeforeSendingCheck;
        private readonly CheckBox _agentVerboseCheck;
        private readonly CheckBox _retainThinkingCheck;
        private readonly CheckBox _disableTemperatureCheck;
        private readonly CheckBox _voiceInputLiveCheck;
        private readonly CheckBox _agentAutoApproveGitEditsCheck;
        private readonly CheckBox _agentAutoApproveExternalReadsCheck;
        private readonly CheckBox _agentAutoApproveSafePowerShellCheck;
        private readonly CheckBox _agentAutoApprovePowerShellCheck;
        private readonly CheckBox _agentAutoApprovePlanningCheck;
        private readonly ComboBox _sourceLangCombo;
        private readonly ComboBox _targetLangCombo;
        private readonly ComboBox _llmThinkingLevelCombo;
        private readonly ComboBox _llmApiFormatCombo;
        private readonly ComboBox _llmMaxContextLengthCombo;
        private readonly Button _refreshModelsButton;
        private readonly Button _visionFallbackRefreshModelsButton;
        private readonly TextBlock _modelStatusText;
        private readonly Button _tokenUsageStatsButton;
        private readonly Button _tokenUsageHtmlButton;
        private readonly Button _tokenUsageResetButton;
        private readonly CheckBox _statusBarUsageCheck;
        private readonly TextBlock _tokenUsageSummaryHeaderTextBlock;
        private readonly TextBlock _tokenUsageSummaryText;
        private readonly Slider _maxToolCallsSlider;
        private readonly NumberBox _maxSubagentsBox;
        private readonly ComboBox _subagentProviderCombo;
        private readonly ComboBox _subagentModelCombo;
        private readonly ComboBox _subagentThinkingLevelCombo;
        private readonly Button _subagentRefreshModelsButton;
        private readonly ComboBox _autoReviewProviderCombo;
        private readonly ComboBox _autoReviewModelCombo;
        private readonly ComboBox _autoReviewThinkingLevelCombo;
        private readonly Button _autoReviewRefreshModelsButton;
        private Task? _secretsLoadTask;
        private bool _secretsLoadRequested;
        private string _lastSelectedProviderName = string.Empty;

        private SettingsLlmPanel(EditorSettings settings, ILLMService llmService, Func<string, string, string> getString)
        {
            _settings = settings;
            _llmService = llmService;
            _getString = getString;

            _llmProviderCombo = CreateProviderCombo(settings);
            _lastSelectedProviderName = GetSelectedProviderName();
            _chatGptAccountPanel = new SettingsChatGptAccountPanel(getString, ReloadChatGptModelsAsync);
            string initialLlmEndpoint = settings.LlmProvider.Equals("Custom", StringComparison.OrdinalIgnoreCase)
                ? (settings.LlmEndpointCustom ?? string.Empty)
                : settings.LlmEndpoint;
            if (SettingsLlmModelCatalog.IsExaoneProvider(_lastSelectedProviderName))
            {
                initialLlmEndpoint = SettingsLlmModelCatalog.ExaoneEndpoint;
            }
            if (OpenAIChatGptOAuth.IsProvider(_lastSelectedProviderName))
                initialLlmEndpoint = OpenAIChatGptOAuth.Resource;
            _llmEndpointBox = new TextBox { PlaceholderText = getString("SettingsLlmEndpointPlaceholder", "예: http://localhost:1234/v1"), Text = initialLlmEndpoint, HorizontalAlignment = HorizontalAlignment.Stretch };
            _llmModelCombo = new ComboBox { PlaceholderText = getString("SettingsLlmSelectModel", "모델 선택"), HorizontalAlignment = HorizontalAlignment.Stretch, IsEditable = true, Tag = "LlmModelCombo" };
            _llmModelCombo.Loaded += (_, __) => SettingsDialogStyler.ApplyEditableComboBoxVisualStyles(_llmModelCombo);
            string visionFallbackProvider = string.IsNullOrWhiteSpace(settings.LlmVisionFallbackProvider)
                ? settings.LlmProvider
                : settings.LlmVisionFallbackProvider;
            _visionFallbackProviderCombo = CreateProviderCombo(visionFallbackProvider, visionFallback: true);
            _visionFallbackModelCombo = new ComboBox { PlaceholderText = getString("SettingsLlmSelectModel", "모델 선택"), HorizontalAlignment = HorizontalAlignment.Stretch, IsEditable = true, Tag = "LlmVisionFallbackModelCombo" };
            _visionFallbackModelCombo.Loaded += (_, __) => SettingsDialogStyler.ApplyEditableComboBoxVisualStyles(_visionFallbackModelCombo);
            _llmApiKeyBox = new PasswordBox { PasswordChar = "●", PlaceholderText = getString("SettingsLlmCredentialPlaceholder", "API Key 입력 (비워두면 저장된 자격 증명 삭제)"), HorizontalAlignment = HorizontalAlignment.Stretch };
            _webSearchProviderCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            _webSearchProviderCombo.Items.Add("Exa");
            _webSearchProviderCombo.Items.Add("Keenable");
            _webSearchProviderCombo.SelectedItem =
                string.Equals(settings.AgentWebSearchProvider, "Keenable", StringComparison.OrdinalIgnoreCase) ? "Keenable" : "Exa";
            _exaApiKeyBox = new PasswordBox { PasswordChar = "●", PlaceholderText = getString("SettingsExaApiKeyPlaceholder", "Exa API Key 입력 (비워두면 저장된 Key 삭제)"), HorizontalAlignment = HorizontalAlignment.Stretch };
            _keenableApiKeyBox = new PasswordBox
            {
                PasswordChar = "●",
                PlaceholderText = getString("SettingsKeenableApiKeyPlaceholder", "Keenable API Key 입력 (비워두면 저장된 Key 삭제)"),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };

            _systemPromptBox = new TextBox
            {
                Header = getString("SettingsLlmSystemPrompt", "시스템 프롬프트"),
                PlaceholderText = getString("SettingsLlmSystemPromptPlaceholder", "에이전트에 추가할 지침 (선택 사항)"),
                Text = settings.LlmSystemPrompt ?? string.Empty,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Height = 120
            };
            ScrollViewer.SetVerticalScrollBarVisibility(_systemPromptBox, ScrollBarVisibility.Auto);

            _confirmBeforeSendingCheck = new CheckBox { Content = getString("SettingsLlmConfirmBeforeSending", "전송 전 확인"), IsChecked = settings.LlmConfirmBeforeSending };
            _agentVerboseCheck = new CheckBox { Content = getString("SettingsLlmAgentVerbose", "Agent 상세 출력 활성화 (Verbose)"), IsChecked = settings.LlmAgentVerbose };
            _retainThinkingCheck = new CheckBox { Content = getString("SettingsLlmRetainThinking", "추론 유지 (Retain thinking)"), IsChecked = settings.LlmRetainThinking };
            _disableTemperatureCheck = new CheckBox { Content = getString("SettingsLlmDisableTemperature", "temperature 보내지 않기"), IsChecked = settings.LlmDisableTemperature };
            _voiceInputLiveCheck = new CheckBox { Content = getString("SettingsLlmVoiceInputLive", "Voice Input Live - 무음 1초 후 자동 전송"), IsChecked = settings.LlmVoiceInputLive };
            _agentAutoApproveGitEditsCheck = new CheckBox { Content = getString("SettingsLlmAgentAutoApproveGitEdits", "Git 폴더 내 파일 변경/생성 자동 승인"), IsChecked = settings.LlmAgentAutoApproveGitEdits };
            _agentAutoApproveExternalReadsCheck = new CheckBox
            {
                Content = getString("SettingsLlmAgentAutoApproveExternalReads", "워크스페이스 외부 파일 읽기 자동 승인"),
                IsChecked = settings.LlmAgentAutoApproveExternalReads
            };
            _agentAutoApproveSafePowerShellCheck = new CheckBox { Content = getString("SettingsLlmAgentAutoApproveSafePowerShell", "Safe PowerShell 명령 자동 승인"), IsChecked = settings.LlmAgentAutoApproveSafePowerShell };
            _agentAutoApprovePowerShellCheck = new CheckBox { Content = getString("SettingsLlmAgentAutoApprovePowerShell", "고위험 PowerShell 명령 외 AI 검토 후 승인"), IsChecked = settings.LlmAgentAutoApprovePowerShell };
            _agentAutoApprovePlanningCheck = new CheckBox { Content = getString("SettingsLlmAgentAutoApprovePlanning", "계획 실행 자동 승인"), IsChecked = settings.LlmAgentAutoApprovePlanning };
            _sourceLangCombo = CreateSourceLanguageCombo(settings, getString);
            _targetLangCombo = CreateTargetLanguageCombo(settings, getString);
            _llmThinkingLevelCombo = CreateThinkingLevelCombo(settings.LlmThinkingLevel, getString);
            _visionFallbackThinkingLevelCombo = CreateThinkingLevelCombo(settings.LlmVisionFallbackThinkingLevel, getString);
            _llmApiFormatCombo = CreateApiFormatCombo(settings.LlmApiFormat, getString);
            _llmMaxContextLengthCombo = CreateMaxContextLengthCombo(settings.LlmMaxContextLength, getString);
            _refreshModelsButton = new Button
            {
                Content = new FontIcon { Glyph = "\uE72C", FontSize = 12 },
                HorizontalAlignment = HorizontalAlignment.Right,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Width = 32,
                MinWidth = 32,
                Padding = new Thickness(0),
                Tag = "IconOnlyButton"
            };
            _visionFallbackRefreshModelsButton = new Button
            {
                Content = new FontIcon { Glyph = "\uE72C", FontSize = 12 },
                HorizontalAlignment = HorizontalAlignment.Right,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Width = 32,
                MinWidth = 32,
                Padding = new Thickness(0),
                Tag = "IconOnlyButton"
            };
            _modelStatusText = SettingsDialogUi.CreateMutedTextBlock(
                getString("SettingsLlmInfo", "LM Studio는 서버가 켜져 있을 때 http://localhost:1234/v1/models 에서 모델 목록을 불러옵니다."));
            _tokenUsageSummaryHeaderTextBlock = new TextBlock
            {
                Text = getString("SettingsLlmTokenUsageSummaryHeader", "사용량 요약"),
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                FontSize = 11
            };
            _tokenUsageSummaryText = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                FontSize = 11
            };
            _tokenUsageStatsButton = new Button
            {
                Content = getString("SettingsLlmTokenUsageStatsButton", "에디터에서 보기"),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            _tokenUsageHtmlButton = new Button
            {
                Content = getString("SettingsLlmTokenUsageHtmlButton", "HTML로 보기"),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            _tokenUsageResetButton = new Button
            {
                Content = getString("SettingsLlmTokenUsageStatsReset", "통계 초기화"),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            _statusBarUsageCheck = new CheckBox
            {
                Content = getString("SettingsLlmShowCodexUsageInStatusBar", "상태바에 표시"),
                IsChecked = settings.ShowCodexUsageInStatusBar,
                MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center
            };
            _maxToolCallsSlider = new Slider
            {
                Minimum = 50,
                Maximum = 1000,
                Value = Math.Clamp(settings.LlmMaxToolCalls, 50, 1000),
                StepFrequency = 1,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            _maxSubagentsBox = new NumberBox
            {
                Header = getString("SettingsLlmMaxSubagents", "서브에이전트 최대 개수"),
                Minimum = 1,
                Maximum = EditorSettings.MaxSubagentLimit,
                Value = Math.Clamp(settings.LlmMaxSubagents, 1, EditorSettings.MaxSubagentLimit),
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline
            };
            _subagentProviderCombo = CreateProviderCombo(settings.LlmSubagentProvider);
            _subagentProviderCombo.Items.Insert(0, getString("SettingsLlmSubagentInherit", "오케스트레이터와 동일"));
            _subagentProviderCombo.SelectedIndex = string.IsNullOrWhiteSpace(settings.LlmSubagentProvider)
                ? 0
                : SettingsLlmModelCatalog.GetProviderIndex(settings.LlmSubagentProvider) + 1;
            _subagentModelCombo = new ComboBox
            {
                PlaceholderText = getString("SettingsLlmSubagentInherit", "오케스트레이터와 동일"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                IsEditable = true,
                Tag = "LlmVisionFallbackModelCombo"
            };
            _subagentModelCombo.Loaded += (_, _) => SettingsDialogStyler.ApplyEditableComboBoxVisualStyles(_subagentModelCombo);
            _subagentThinkingLevelCombo = CreateThinkingLevelCombo(settings.LlmSubagentThinkingLevel, getString);
            _subagentRefreshModelsButton = CreateRefreshModelsButton();
            PopulateSubagentModels(settings.LlmSubagentModel ?? string.Empty);

            _autoReviewProviderCombo = CreateProviderCombo(settings.LlmAutoReviewProvider);
            _autoReviewProviderCombo.Items.Insert(0, getString("SettingsLlmAutoReviewInherit", "기본 모델과 동일"));
            _autoReviewProviderCombo.SelectedIndex = string.IsNullOrWhiteSpace(settings.LlmAutoReviewProvider)
                ? 0 : SettingsLlmModelCatalog.GetProviderIndex(settings.LlmAutoReviewProvider) + 1;
            _autoReviewModelCombo = new ComboBox
            {
                PlaceholderText = getString("SettingsLlmSelectModel", "모델 선택"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                IsEditable = true,
                Tag = "LlmVisionFallbackModelCombo"
            };
            _autoReviewModelCombo.Loaded += (_, _) => SettingsDialogStyler.ApplyEditableComboBoxVisualStyles(_autoReviewModelCombo);
            _autoReviewThinkingLevelCombo = CreateThinkingLevelCombo(settings.LlmAutoReviewThinkingLevel, getString);
            _autoReviewRefreshModelsButton = CreateRefreshModelsButton();
            PopulateAutoReviewModels(settings.LlmAutoReviewModel);

            PopulateModelChoices(GetSelectedProviderName(), settings.LlmModel);
            PopulateVisionFallbackModelChoices(
                GetSelectedVisionFallbackProviderName(),
                settings.LlmVisionFallbackModel);
            UpdateModelRefreshButtonVisibility();
            UpdateVisionFallbackRefreshButtonVisibility();
            RefreshTokenUsageStatsDisplay();
            AddEventHandlers();
            Content = CreateSection();
            UpdateChatGptVisibility();
        }

        public event Action<string, string>? OpenTextInEditorRequested;

        public static SettingsLlmPanel Create(
            EditorSettings settings,
            ILLMService llmService,
            Func<string, string, string> getString)
        {
            return new SettingsLlmPanel(settings, llmService, getString);
        }

        public Task EnsureSecretsLoadedAsync()
        {
            _secretsLoadRequested = true;
            if (_secretsLoadTask == null || _secretsLoadTask.IsCanceled || _secretsLoadTask.IsFaulted)
            {
                _secretsLoadTask = LoadSecretsAsync();
            }

            return _secretsLoadTask;
        }

        public void ApplyToSettings(EditorSettings settings)
        {
            settings.LlmProvider = GetSelectedProviderName();
            settings.LlmEndpoint = _llmEndpointBox.Text.Trim();
            if (GetSelectedProviderName().Equals("Custom", StringComparison.OrdinalIgnoreCase))
            {
                settings.LlmEndpointCustom = settings.LlmEndpoint;
            }
            settings.LlmModel = GetModelValue(_llmModelCombo, settings.LlmModel);
            settings.LlmVisionFallbackProvider = GetSelectedVisionFallbackProviderName();
            string selectedVisionFallbackModelText = _visionFallbackModelCombo.Text?.Trim() ?? string.Empty;
            settings.LlmVisionFallbackModel = !_visionFallbackModelCombo.IsEditable ? GetChatGptModelSlug(_visionFallbackModelCombo) : (!string.IsNullOrEmpty(selectedVisionFallbackModelText)
                ? selectedVisionFallbackModelText
                : (_visionFallbackModelCombo.SelectedItem as string ?? settings.LlmVisionFallbackModel)).Trim();
            settings.LlmVisionFallbackThinkingLevel = GetThinkingLevel(_visionFallbackThinkingLevelCombo);
            settings.LlmSystemPrompt = _systemPromptBox.Text;
            settings.LlmConfirmBeforeSending = _confirmBeforeSendingCheck.IsChecked == true;
            settings.LlmAgentVerbose = _agentVerboseCheck.IsChecked == true;
            settings.LlmRetainThinking = _retainThinkingCheck.IsChecked == true;
            settings.LlmDisableTemperature = _disableTemperatureCheck.IsChecked == true;
            settings.LlmVoiceInputLive = _voiceInputLiveCheck.IsChecked == true;
            settings.LlmAgentAutoApproveGitEdits = _agentAutoApproveGitEditsCheck.IsChecked == true;
            settings.LlmAgentAutoApproveExternalReads = _agentAutoApproveExternalReadsCheck.IsChecked == true;
            settings.LlmAgentAutoApproveSafePowerShell = _agentAutoApproveSafePowerShellCheck.IsChecked == true;
            settings.LlmAgentAutoApprovePowerShell = _agentAutoApprovePowerShellCheck.IsChecked == true;
            settings.LlmAgentAutoApprovePlanning = _agentAutoApprovePlanningCheck.IsChecked == true;
            settings.LlmMaxToolCalls = (int)Math.Clamp(_maxToolCallsSlider.Value, 50, 1000);
            if (!double.IsNaN(_maxSubagentsBox.Value))
            {
                settings.LlmMaxSubagents = Math.Clamp((int)_maxSubagentsBox.Value, 1, EditorSettings.MaxSubagentLimit);
            }
            settings.LlmSubagentProvider = _subagentProviderCombo.SelectedIndex == 0 ? string.Empty : GetEffectiveSubagentProvider();
            settings.LlmSubagentModel = !_subagentModelCombo.IsEditable ? GetChatGptModelSlug(_subagentModelCombo) : _subagentModelCombo.Text?.Trim() ?? string.Empty;
            settings.LlmSubagentThinkingLevel = GetThinkingLevel(_subagentThinkingLevelCombo);
            settings.LlmAutoReviewProvider = InheritReviewProvider ? string.Empty : GetEffectiveAutoReviewProvider();
            string reviewModel = GetModelValue(_autoReviewModelCombo, string.Empty);
            settings.LlmAutoReviewModel = InheritReviewProvider && reviewModel == _autoReviewModelCombo.PlaceholderText
                ? string.Empty : reviewModel;
            settings.LlmAutoReviewThinkingLevel = GetThinkingLevel(_autoReviewThinkingLevelCombo);
            settings.ShowCodexUsageInStatusBar = _statusBarUsageCheck.IsChecked == true;
            settings.LlmThinkingLevel = GetThinkingLevel(_llmThinkingLevelCombo);
            settings.LlmApiFormat = _llmApiFormatCombo.SelectedIndex switch
            {
                1 => LlmRequestTuning.ApiFormatChatCompletions,
                2 => LlmRequestTuning.ApiFormatResponses,
                3 => LlmRequestTuning.ApiFormatMessages,
                _ => LlmRequestTuning.ApiFormatAuto
            };
            settings.LlmMaxContextLength = _llmMaxContextLengthCombo.SelectedIndex == 0
                ? LlmRequestTuning.MaxContextLengthAuto
                : LlmRequestTuning.NormalizeMaxContextLength(_llmMaxContextLengthCombo.Text);
            settings.LlmSourceLanguage = _sourceLangCombo.SelectedIndex switch
            {
                1 => "Korean",
                2 => "English",
                3 => "Japanese",
                4 => "Chinese Simplified",
                5 => "Chinese Traditional",
                6 => "French",
                7 => "Spanish",
                8 => "German",
                _ => "Auto"
            };
            settings.LlmTargetLanguage = _targetLangCombo.SelectedIndex switch
            {
                1 => "Korean",
                2 => "English",
                3 => "Japanese",
                4 => "Chinese Simplified",
                5 => "Chinese Traditional",
                6 => "French",
                7 => "Spanish",
                8 => "German",
                _ => "Default"
            };
            SettingsLlmModelCatalog.SaveProviderModel(settings);
            settings.AgentWebSearchProvider = _webSearchProviderCombo.SelectedItem as string ?? "Exa";
        }

        public async Task SaveSecretsAsync(EditorSettings settings)
        {
            if (!_secretsLoadRequested)
            {
                return;
            }

            await EnsureSecretsLoadedAsync();
            if (!OpenAIChatGptOAuth.IsProvider(settings.LlmProvider))
                await _llmService.SaveApiKeyAsync(settings.LlmProvider, _llmApiKeyBox.Password.Trim());
            await _llmService.SaveApiKeyAsync("Exa", _exaApiKeyBox.Password.Trim());
            await _llmService.SaveApiKeyAsync("Keenable", _keenableApiKeyBox.Password.Trim());
        }

        public string CreateApiKeyStatusMessage(EditorSettings settings)
        {
            if (!_secretsLoadRequested || OpenAIChatGptOAuth.IsProvider(settings.LlmProvider))
            {
                return string.Empty;
            }

            string newApiKey = _llmApiKeyBox.Password.Trim();
            string credentialLabel = _getString("SettingsLlmApiKeyName", "API Key");
            string format = string.IsNullOrEmpty(newApiKey)
                ? _getString("SettingsLlmCredentialDeletedFormat", "{0} {1}가 Windows 자격 증명 저장소에서 삭제되었습니다.")
                : _getString("SettingsLlmCredentialSavedFormat", "{0} {1}가 Windows 자격 증명 저장소에 저장되었습니다.");
            return string.Format(format, settings.LlmProvider, credentialLabel);
        }

        private async Task LoadSecretsAsync()
        {
            string provider = GetSelectedProviderName();
            Task<string> llmApiKeyTask = OpenAIChatGptOAuth.IsProvider(provider) ? Task.FromResult(string.Empty) : _llmService.GetApiKeyAsync(provider);
            Task<string> exaApiKeyTask = _llmService.GetApiKeyAsync("Exa");
            Task<string> keenableApiKeyTask = _llmService.GetApiKeyAsync("Keenable");
            await Task.WhenAll(llmApiKeyTask, exaApiKeyTask, keenableApiKeyTask);

            if (provider.Equals(GetSelectedProviderName(), StringComparison.OrdinalIgnoreCase))
            {
                _llmApiKeyBox.Password = llmApiKeyTask.Result;
            }

            _exaApiKeyBox.Password = exaApiKeyTask.Result;
            _keenableApiKeyBox.Password = keenableApiKeyTask.Result;
            if (UpdateChatGptVisibility()) await LoadChatGptAccountAsync();
        }

        private StackPanel CreateSection()
        {
            var section = new StackPanel { Spacing = 10, Width = 460, Padding = new Thickness(2, 6, 2, 2) };
            section.Children.Add(CreateMainServiceCard());
            section.Children.Add(CreateVisionFallbackCard());
            section.Children.Add(CreateSubagentCard());
            section.Children.Add(CreateAutoReviewCard());
            section.Children.Add(CreateAgentPermissionsCard());
            section.Children.Add(CreateTranslationCard());
            section.Children.Add(CreateWebSearchCard());
            section.Children.Add(CreateTokenUsageCard());
            return section;
        }

        private static Border CreateCard(string title, UIElement content, string fontIconGlyph)
        {
            return SettingsDialogUi.CreateCard(title, content, fontIconGlyph);
        }

        private static Border CreateSubGroup(UIElement headerElement, UIElement content)
        {
            return SettingsDialogUi.CreateSubGroup(headerElement, content);
        }

        private static Border CreateSubGroup(string title, UIElement content)
        {
            return SettingsDialogUi.CreateSubGroup(title, content);
        }

        private Border CreateMainServiceCard()
        {
            var content = new StackPanel { Spacing = 6 };

            SettingsDialogUi.AddLabel(content, _getString("SettingsLlmProvider", "LLM 공급자"));
            content.Children.Add(_llmProviderCombo);

            SettingsDialogUi.AddLabel(content, _getString("SettingsLlmEndpoint", "LLM API Endpoint"));
            content.Children.Add(_llmEndpointBox);

            SettingsDialogUi.AddLabel(_llmCredentialSettings, _getString("SettingsLlmCredential", "LLM API Key"));
            _llmCredentialSettings.Children.Add(_llmApiKeyBox);
            _llmCredentialSettings.Children.Add(SettingsDialogUi.CreateMutedTextBlock(
                _getString("SettingsLlmCredentialInfo", "API Key는 설정 파일에 저장하지 않고 Windows 자격 증명 관리자에 저장합니다.")));
            content.Children.Add(_llmCredentialSettings);
            content.Children.Add(_chatGptAccountPanel);

            SettingsDialogUi.AddLabel(content, _getString("SettingsLlmModel", "LLM 모델명"));
            var modelGrid = new Grid();
            modelGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            modelGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _llmModelCombo.HorizontalAlignment = HorizontalAlignment.Stretch;
            _refreshModelsButton.HorizontalAlignment = HorizontalAlignment.Right;
            _refreshModelsButton.Margin = new Thickness(6, 0, 0, 0);
            Grid.SetColumn(_llmModelCombo, 0);
            Grid.SetColumn(_refreshModelsButton, 1);
            modelGrid.Children.Add(_llmModelCombo);
            modelGrid.Children.Add(_refreshModelsButton);
            content.Children.Add(modelGrid);

            content.Children.Add(_modelStatusText);

            SettingsDialogUi.AddLabel(content, _getString("SettingsLlmThinkingLevel", "Thinking Level"));
            content.Children.Add(_llmThinkingLevelCombo);

            SettingsDialogUi.AddLabel(_llmApiFormatSettings, _getString("SettingsLlmApiFormat", "API"));
            _llmApiFormatSettings.Children.Add(_llmApiFormatCombo);
            content.Children.Add(_llmApiFormatSettings);

            SettingsDialogUi.AddLabel(content, _getString("SettingsLlmMaxContextLength", "Max context length"));
            content.Children.Add(_llmMaxContextLengthCombo);

            return CreateCard(
                _getString("SettingsLlmGroupMain", "LLM 공급자 & 모델"),
                content,
                "\uE99A");
        }

        private Border CreateVisionFallbackCard()
        {
            var content = new StackPanel { Spacing = 6 };

            SettingsDialogUi.AddLabel(content, _getString("SettingsLlmVisionFallbackProvider", "Vision fallback 공급자"));
            content.Children.Add(_visionFallbackProviderCombo);

            SettingsDialogUi.AddLabel(content, _getString("SettingsLlmVisionFallbackModel", "Vision fallback 모델"));
            content.Children.Add(CreateSecondaryModelPicker(_visionFallbackModelCombo, _visionFallbackRefreshModelsButton));

            SettingsDialogUi.AddLabel(content, _getString("SettingsLlmThinkingLevel", "Thinking Level"));
            content.Children.Add(_visionFallbackThinkingLevelCombo);

            return CreateCard(
                _getString("SettingsLlmGroupVisionFallback", "비전 대체 모델"),
                content,
                "\uE8B9");
        }

        private Border CreateSubagentCard()
        {
            var content = new StackPanel { Spacing = 6 };
            SettingsDialogUi.AddLabel(content, _getString("SettingsLlmSubagentProvider", "서브에이전트 공급자"));
            content.Children.Add(_subagentProviderCombo);
            SettingsDialogUi.AddLabel(content, _getString("SettingsLlmSubagentModel", "서브에이전트 모델"));
            content.Children.Add(CreateSecondaryModelPicker(_subagentModelCombo, _subagentRefreshModelsButton));
            SettingsDialogUi.AddLabel(content, _getString("SettingsLlmThinkingLevel", "Thinking Level"));
            content.Children.Add(_subagentThinkingLevelCombo);
            content.Children.Add(_maxSubagentsBox);
            return CreateCard(_getString("AgentUseSubagents", "서브에이전트"), content, "\uE716");
        }

        private Border CreateAutoReviewCard()
        {
            var content = new StackPanel { Spacing = 6 };
            SettingsDialogUi.AddLabel(content, _getString("SettingsLlmProvider", "LLM 공급자"));
            content.Children.Add(_autoReviewProviderCombo);
            SettingsDialogUi.AddLabel(content, _getString("SettingsLlmModel", "LLM 모델명"));
            content.Children.Add(CreateSecondaryModelPicker(_autoReviewModelCombo, _autoReviewRefreshModelsButton));
            SettingsDialogUi.AddLabel(content, _getString("SettingsLlmThinkingLevel", "Thinking Level"));
            content.Children.Add(_autoReviewThinkingLevelCombo);
            return CreateCard(_getString("SettingsLlmAutoReview", "AI 자동리뷰"), content, "\uE9D5");
        }

        private Button CreateRefreshModelsButton()
        {
            var button = new Button
            {
                Content = new FontIcon { Glyph = "\uE72C", FontSize = 12 },
                Width = 32,
                Padding = new Thickness(0),
                Tag = "IconOnlyButton"
            };
            string label = _getString("SettingsLlmLoadModels", "모델 목록 불러오기");
            ToolTipService.SetToolTip(button, label);
            AutomationProperties.SetName(button, label);
            return button;
        }

        private static Grid CreateSecondaryModelPicker(ComboBox modelCombo, Button refreshButton)
        {
            var grid = new Grid { ColumnSpacing = 6 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(refreshButton, 1);
            grid.Children.Add(modelCombo);
            grid.Children.Add(refreshButton);
            return grid;
        }

        private Border CreateAgentPermissionsCard()
        {
            var content = new StackPanel { Spacing = 6 };

            content.Children.Add(_systemPromptBox);
            content.Children.Add(_confirmBeforeSendingCheck);
            content.Children.Add(_agentVerboseCheck);
            content.Children.Add(_retainThinkingCheck);
            content.Children.Add(_disableTemperatureCheck);
            content.Children.Add(_voiceInputLiveCheck);
            content.Children.Add(SettingsDialogUi.CreateMutedTextBlock(
                _getString(
                    "SettingsLlmVoiceInputLiveInfo",
                    "말을 멈추고 1초가 지나면 자동으로 전송합니다. 전송 후에도 음성 입력은 계속 켜지며, 마이크 버튼으로 직접 끌 수 있습니다.")));

            var maxToolCallsLabel = new TextBlock
            {
                Text = _getString("SettingsLlmMaxToolCalls", "도구 호출 최대 횟수 (Max Tool Calls)") + $" ({_maxToolCallsSlider.Value:0})",
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            };
            content.Children.Add(maxToolCallsLabel);
            content.Children.Add(_maxToolCallsSlider);
            _maxToolCallsSlider.ValueChanged += (_, args) =>
                maxToolCallsLabel.Text = _getString("SettingsLlmMaxToolCalls", "도구 호출 최대 횟수 (Max Tool Calls)") + $" ({args.NewValue:0})";

            var autoApprovePanel = new StackPanel { Spacing = 4 };
            autoApprovePanel.Children.Add(_agentAutoApproveGitEditsCheck);
            autoApprovePanel.Children.Add(_agentAutoApproveExternalReadsCheck);
            autoApprovePanel.Children.Add(_agentAutoApproveSafePowerShellCheck);
            autoApprovePanel.Children.Add(_agentAutoApprovePowerShellCheck);
            autoApprovePanel.Children.Add(_agentAutoApprovePlanningCheck);

            var autoApproveSubGroup = CreateSubGroup(
                _getString("SettingsLlmGroupAutoApprove", "자동 승인 권한"),
                autoApprovePanel);
            content.Children.Add(autoApproveSubGroup);

            return CreateCard(
                _getString("SettingsLlmGroupAgent", "에이전트 & 권한"),
                content,
                "\uE804");
        }

        private Border CreateTranslationCard()
        {
            var content = new Grid();
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12, GridUnitType.Pixel) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var sourcePanel = new StackPanel { Spacing = 4 };
            SettingsDialogUi.AddLabel(sourcePanel, _getString("SettingsLlmSourceLanguage", "번역 원본 언어"));
            sourcePanel.Children.Add(_sourceLangCombo);
            Grid.SetColumn(sourcePanel, 0);

            var targetPanel = new StackPanel { Spacing = 4 };
            SettingsDialogUi.AddLabel(targetPanel, _getString("SettingsLlmTargetLanguage", "번역 대상 언어"));
            targetPanel.Children.Add(_targetLangCombo);
            Grid.SetColumn(targetPanel, 2);

            content.Children.Add(sourcePanel);
            content.Children.Add(targetPanel);

            return CreateCard(
                _getString("SettingsLlmGroupTranslation", "번역 설정"),
                content,
                "\uE775");
        }

        private Border CreateWebSearchCard()
        {
            var content = new StackPanel { Spacing = 6 };

            string providerLabel = _getString("SettingsWebSearchProvider", "웹 검색 서비스");
            SettingsDialogUi.AddLabel(content, providerLabel);
            AutomationProperties.SetName(_webSearchProviderCombo, providerLabel);
            content.Children.Add(_webSearchProviderCombo);

            SettingsDialogUi.AddLabel(content, _getString("SettingsExaApiKey", "Exa API Key"));
            content.Children.Add(_exaApiKeyBox);
            SettingsDialogUi.AddLabel(content, _getString("SettingsKeenableApiKey", "Keenable API Key"));
            content.Children.Add(_keenableApiKeyBox);
            content.Children.Add(SettingsDialogUi.CreateMutedTextBlock(
                _getString("SettingsWebSearchApiKeyInfo", "검색 서비스의 API Key는 키 없는 검색이 실패했을 때 사용되며 Windows 자격 증명 관리자에 저장됩니다.")));

            return CreateCard(
                _getString("SettingsLlmGroupWebSearch", "웹 검색"),
                content,
                "\uE721");
        }

        private Border CreateTokenUsageCard()
        {
            var content = new StackPanel { Spacing = 8 };

            var summarySubGroup = CreateSubGroup(
                _tokenUsageSummaryHeaderTextBlock,
                _tokenUsageSummaryText);
            content.Children.Add(summarySubGroup);

            var buttonGrid = new Grid();
            buttonGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            buttonGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6, GridUnitType.Pixel) });
            buttonGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            buttonGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6, GridUnitType.Pixel) });
            buttonGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            Grid.SetColumn(_tokenUsageStatsButton, 0);
            Grid.SetColumn(_tokenUsageHtmlButton, 2);
            Grid.SetColumn(_tokenUsageResetButton, 4);

            buttonGrid.Children.Add(_tokenUsageStatsButton);
            buttonGrid.Children.Add(_tokenUsageHtmlButton);
            buttonGrid.Children.Add(_tokenUsageResetButton);

            content.Children.Add(buttonGrid);

            var usageRow = new Grid { ColumnSpacing = 6 };
            usageRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            usageRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var usageLink = SettingsChatGptAccountPanel.CreateUsageLink(_getString);
            usageLink.HorizontalAlignment = HorizontalAlignment.Left;
            Grid.SetColumn(usageLink, 0);
            Grid.SetColumn(_statusBarUsageCheck, 1);
            usageRow.Children.Add(usageLink);
            usageRow.Children.Add(_statusBarUsageCheck);
            content.Children.Add(usageRow);

            return CreateCard(
                _getString("SettingsLlmGroupTokenUsage", "토큰 사용량 통계"),
                content,
                "\uE9D2");
        }

        private void AddEventHandlers()
        {
            _llmProviderCombo.SelectionChanged += async (_, __) =>
            {
                string provider = GetSelectedProviderName();
                ApplyProviderDefaults(provider, _lastSelectedProviderName);
                _lastSelectedProviderName = provider;
                PopulateModelChoices(provider, SettingsLlmModelCatalog.GetModelForProviderChange(_settings, provider));
                UpdateModelRefreshButtonVisibility();
                if (_subagentProviderCombo.SelectedIndex == 0)
                {
                    PopulateSubagentModels(string.Empty);
                }
                if (InheritReviewProvider)
                {
                    PopulateAutoReviewModels(string.Empty);
                }

                if (UpdateChatGptVisibility()) await LoadChatGptAccountAsync();
                if (OpenAIChatGptOAuth.IsProvider(provider)) return;

                string apiKey = await _llmService.GetApiKeyAsync(provider);
                if (!provider.Equals(GetSelectedProviderName(), StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                _llmApiKeyBox.Password = apiKey;
                if (SettingsLlmModelCatalog.SupportsRemoteModelFetch(provider))
                {
                    await RefreshModelsAsync();
                }
            };

            _visionFallbackProviderCombo.SelectionChanged += async (_, __) =>
            {
                string provider = GetSelectedVisionFallbackProviderName();
                PopulateVisionFallbackModelChoices(
                    provider,
                    SettingsLlmModelCatalog.GetModelForProviderChange(_settings, provider));
                UpdateVisionFallbackRefreshButtonVisibility();
                if (UpdateChatGptVisibility() && OpenAIChatGptOAuth.IsProvider(provider)) await LoadChatGptAccountAsync();
            };

            _refreshModelsButton.Click += async (_, __) => await RefreshModelsAsync();
            _visionFallbackRefreshModelsButton.Click += async (_, __) => await RefreshSecondaryModelsAsync(
                GetSelectedVisionFallbackProviderName, _visionFallbackModelCombo, _visionFallbackRefreshModelsButton,
                preserveSelection: false);
            _subagentProviderCombo.SelectionChanged += async (_, _) =>
            {
                PopulateSubagentModels(string.Empty);
                if (UpdateChatGptVisibility() && OpenAIChatGptOAuth.IsProvider(GetEffectiveSubagentProvider()))
                    await LoadChatGptAccountAsync();
            };
            _subagentRefreshModelsButton.Click += async (_, _) => await RefreshSecondaryModelsAsync(
                GetEffectiveSubagentProvider, _subagentModelCombo, _subagentRefreshModelsButton,
                preserveSelection: true);
            _autoReviewProviderCombo.SelectionChanged += async (_, _) =>
            {
                PopulateAutoReviewModels(string.Empty);
                if (UpdateChatGptVisibility() && OpenAIChatGptOAuth.IsProvider(GetEffectiveAutoReviewProvider()))
                    await LoadChatGptAccountAsync();
            };
            _autoReviewRefreshModelsButton.Click += async (_, _) => await RefreshSecondaryModelsAsync(
                GetEffectiveAutoReviewProvider, _autoReviewModelCombo, _autoReviewRefreshModelsButton, preserveSelection: true);
            _tokenUsageStatsButton.Click += (_, __) => OpenTokenUsageStatsInEditor();
            _tokenUsageHtmlButton.Click += (_, __) => OpenTokenUsageStatsHtmlInEditor();
            _tokenUsageResetButton.Click += (_, __) =>
            {
                _llmService.ResetTokenUsageStats();
                RefreshTokenUsageStatsDisplay();
            };
        }

        private void OpenTokenUsageStatsInEditor()
        {
            string title = $"{_getString("SettingsLlmTokenUsageStatsLabel", "token 통계")}.txt";
            OpenTextInEditorRequested?.Invoke(title, BuildTokenUsageStatsDetails());
        }

        private void OpenTokenUsageStatsHtmlInEditor()
        {
            try
            {
                string title = $"{_getString("SettingsLlmTokenUsageStatsLabel", "token 통계")}.html";
                string html = LlmTokenUsageHtmlReportService.BuildHtml(
                    _llmService.TokenUsageStats,
                    _getString);
                OpenTextInEditorRequested?.Invoke(title, html);
            }
            catch (Exception ex)
            {
                _tokenUsageSummaryText.Text = string.Format(
                    _getString("SettingsLlmTokenUsageHtmlFailedFormat", "HTML 통계를 열 수 없습니다: {0}"),
                    ex.Message);
            }
        }

        private static string GetTokenUsagePeriodRange(LlmTokenUsageStats stats)
        {
            if (stats.ByDay != null && stats.ByDay.Count > 0)
            {
                var days = stats.ByDay.Select(b => b.Period).Where(p => !string.IsNullOrWhiteSpace(p)).OrderBy(p => p).ToList();
                if (days.Count > 0)
                {
                    string minDay = days.First();
                    string maxDay = days.Last();
                    if (string.Equals(minDay, maxDay, StringComparison.OrdinalIgnoreCase))
                    {
                        return minDay;
                    }
                    return $"{minDay} ~ {maxDay}";
                }
            }
            return DateTime.Now.ToString("yyyy-MM-dd");
        }

        private void RefreshTokenUsageStatsDisplay()
        {
            LlmTokenUsageStats stats = _llmService.TokenUsageStats;
            string periodStr = GetTokenUsagePeriodRange(stats);
            string baseHeader = _getString("SettingsLlmTokenUsageSummaryHeader", "사용량 요약");
            _tokenUsageSummaryHeaderTextBlock.Text = $"{baseHeader} ({periodStr})";

            if (!stats.HasAny)
            {
                string empty = _getString("SettingsLlmTokenUsageStatsEmpty", "아직 관측된 LLM token usage가 없습니다.");
                _tokenUsageSummaryText.Text = empty;
                return;
            }

            double cachedPct = stats.CacheEligiblePromptTokens > 0
                ? ((double)stats.CachedTokens / stats.CacheEligiblePromptTokens * 100)
                : 0;

            string summary = string.Format(
                _getString("SettingsLlmTokenUsageStatsSummaryFormat", "누적: 요청 {0:N0}회 · 입력 {1:N0} · 출력 {2:N0}\n전체 {3:N0} · cached {4:N0} 토큰 · 캐시 적중률 {5:0}%"),
                stats.RequestCount,
                stats.PromptTokens,
                stats.CompletionTokens,
                stats.TotalTokens,
                stats.CachedTokens,
                cachedPct);
            _tokenUsageSummaryText.Text = summary;
        }

        private string BuildTokenUsageStatsDetails()
        {
            LlmTokenUsageStats stats = _llmService.TokenUsageStats;
            if (!stats.HasAny)
            {
                return _getString("SettingsLlmTokenUsageStatsEmpty", "아직 관측된 LLM token usage가 없습니다.");
            }

            double cachedPct = stats.CacheEligiblePromptTokens > 0
                ? ((double)stats.CachedTokens / stats.CacheEligiblePromptTokens * 100)
                : 0;

            string summary = string.Format(
                _getString("SettingsLlmTokenUsageStatsSummaryFormat", "누적: 요청 {0:N0}회 · 입력 {1:N0} · 출력 {2:N0}\n전체 {3:N0} · cached {4:N0} 토큰 · 캐시 적중률 {5:0}%"),
                stats.RequestCount,
                stats.PromptTokens,
                stats.CompletionTokens,
                stats.TotalTokens,
                stats.CachedTokens,
                cachedPct);

            var details = new StringBuilder();
            details.AppendLine(summary);
            if (stats.LastUsage is { } last)
            {
                object cacheRead = last.CachedTokens is int read ? read : _getString("AgentUnknownTokenCount", "unknown");
                string lastUsageFormat = last.CacheWriteTokens.HasValue
                    ? _getString("SettingsLlmTokenUsageStatsLastWithCacheWritesFormat",
                        "Last: {0} / {1} · {2:N0} request · input {3:N0} · output {4:N0} · total {5:N0} · cache read {6:N0} · cache write {7:N0} · cached {6:N0} tokens")
                    : _getString("SettingsLlmTokenUsageStatsLastFormat",
                        "마지막: {0} / {1} · 요청 {2:N0}회 · 입력 {3:N0} · 출력 {4:N0} · 전체 {5:N0} · cached {6:N0} 토큰");
                details.AppendLine(string.Format(
                    lastUsageFormat,
                    string.IsNullOrWhiteSpace(last.Provider) ? _getString("SettingsLlmTokenUsageUnknownProvider", "알 수 없는 공급자") : last.Provider,
                    string.IsNullOrWhiteSpace(last.Model) ? _getString("SettingsLlmTokenUsageUnknownModel", "알 수 없는 모델") : last.Model,
                    1,
                    last.PromptTokens ?? 0,
                    last.CompletionTokens ?? 0,
                    last.TotalTokens ?? 0,
                    cacheRead,
                    last.CacheWriteTokens));
            }

            details.AppendLine();
            details.AppendLine(_getString("SettingsLlmTokenUsageStatsByProviderModel", "공급자/모델별"));
            foreach (var bucket in stats.ByProviderModel)
            {
                details.AppendLine(string.Format(
                    _getString("SettingsLlmTokenUsageStatsBucketLineFormat", "{0} / {1}: 요청 {2:N0}회 · 입력 {3:N0} · 출력 {4:N0} · 전체 {5:N0} · cached {6:N0} 토큰"),
                    bucket.Provider,
                    bucket.Model,
                    bucket.RequestCount,
                    bucket.PromptTokens,
                    bucket.CompletionTokens,
                    bucket.TotalTokens,
                    bucket.CachedTokens));
            }

            details.AppendLine();
            details.AppendLine(_getString("SettingsLlmTokenUsageStatsByDay", "일별"));
            foreach (var bucket in stats.ByDay)
            {
                details.AppendLine(string.Format(
                    _getString("SettingsLlmTokenUsageStatsPeriodLineFormat", "{0}: 요청 {1:N0}회 · 입력 {2:N0} · 출력 {3:N0} · 전체 {4:N0} · cached {5:N0} 토큰"),
                    bucket.Period,
                    bucket.RequestCount,
                    bucket.PromptTokens,
                    bucket.CompletionTokens,
                    bucket.TotalTokens,
                    bucket.CachedTokens));
            }

            details.AppendLine();
            details.AppendLine(_getString("SettingsLlmTokenUsageStatsByMonth", "월별"));
            foreach (var bucket in stats.ByMonth)
            {
                details.AppendLine(string.Format(
                    _getString("SettingsLlmTokenUsageStatsPeriodLineFormat", "{0}: 요청 {1:N0}회 · 입력 {2:N0} · 출력 {3:N0} · 전체 {4:N0} · cached {5:N0} 토큰"),
                    bucket.Period,
                    bucket.RequestCount,
                    bucket.PromptTokens,
                    bucket.CompletionTokens,
                    bucket.TotalTokens,
                    bucket.CachedTokens));
            }

            return details.ToString().TrimEnd();
        }

        private string GetSelectedProviderName()
        {
            return _llmProviderCombo.SelectedItem as string ?? "OpenAI";
        }

        private string GetSelectedVisionFallbackProviderName()
        {
            return _visionFallbackProviderCombo.SelectedItem as string ?? "OpenAI";
        }

        private static string GetModelValue(ComboBox combo, string fallback)
        {
            if (!combo.IsEditable) return GetChatGptModelSlug(combo);
            string text = combo.Text?.Trim() ?? string.Empty;
            return text.Length > 0 ? text : (combo.SelectedItem as string ?? fallback).Trim();
        }

        private bool InheritReviewProvider => _autoReviewProviderCombo.SelectedIndex <= 0;

        private string GetEffectiveAutoReviewProvider() =>
            InheritReviewProvider ? GetSelectedProviderName() : (string)_autoReviewProviderCombo.SelectedItem;

        private void PopulateAutoReviewModels(string selectedModel)
        {
            string provider = GetEffectiveAutoReviewProvider();
            _autoReviewModelCombo.PlaceholderText = InheritReviewProvider
                ? _getString("SettingsLlmAutoReviewInherit", "기본 모델과 동일")
                : _getString("SettingsLlmSelectModel", "모델 선택");
            if (!InheritReviewProvider && string.IsNullOrWhiteSpace(selectedModel))
                selectedModel = provider == GetSelectedProviderName() ? GetModelValue(_llmModelCombo, string.Empty)
                    : SettingsLlmModelCatalog.GetModelForProviderChange(_settings, provider);
            SetModelChoices(_autoReviewModelCombo, provider, selectedModel, allowInherit: InheritReviewProvider);
            _autoReviewRefreshModelsButton.Visibility = SettingsLlmModelCatalog.SupportsRemoteModelFetch(provider)
                ? Visibility.Visible : Visibility.Collapsed;
        }

        private string GetEffectiveSubagentProvider() =>
            _subagentProviderCombo.SelectedIndex > 0 ? (string)_subagentProviderCombo.SelectedItem : GetSelectedProviderName();

        private void PopulateSubagentModels(string selectedModel)
        {
            string provider = GetEffectiveSubagentProvider();
            bool inheritsMainModel = _subagentProviderCombo.SelectedIndex == 0;
            _subagentModelCombo.PlaceholderText = inheritsMainModel
                ? _getString("SettingsLlmSubagentInherit", "오케스트레이터와 동일")
                : _getString("SettingsLlmSelectModel", "모델 선택");
            string targetModel = string.IsNullOrWhiteSpace(selectedModel) && !inheritsMainModel
                ? SettingsLlmModelCatalog.GetModelForProviderChange(_settings, provider)
                : selectedModel;
            SetModelChoices(_subagentModelCombo, provider, targetModel, allowInherit: inheritsMainModel);
            _subagentRefreshModelsButton.Visibility = SettingsLlmModelCatalog.SupportsRemoteModelFetch(provider)
                ? Visibility.Visible : Visibility.Collapsed;
        }

        private void AddModelChoice(string model)
        {
            if (!string.IsNullOrWhiteSpace(model) && !_llmModelCombo.Items.Contains(model))
            {
                _llmModelCombo.Items.Add(model);
            }
        }

        private void SelectModelChoice(string model)
        {
            AddModelChoice(model);
            if (!string.IsNullOrWhiteSpace(model))
            {
                _llmModelCombo.SelectedItem = model;
            }
            else if (_llmModelCombo.Items.Count > 0)
            {
                _llmModelCombo.SelectedIndex = 0;
            }
        }

        private void PopulateModelChoices(string provider, string selectedModel)
        {
            _llmModelCombo.IsEditable = !OpenAIChatGptOAuth.IsProvider(provider);
            if (!_llmModelCombo.IsEditable)
            {
                SetChatGptModelChoices(_llmModelCombo, [], SettingsLlmModelCatalog.GetInitialModel(_settings, provider, selectedModel), keepSavedModel: true);
                return;
            }

            _llmModelCombo.Items.Clear();
            foreach (string model in SettingsLlmModelCatalog.GetStaticModels(provider))
            {
                AddModelChoice(model);
            }

            SelectModelChoice(SettingsLlmModelCatalog.GetInitialModel(_settings, provider, selectedModel));
        }

        private void PopulateVisionFallbackModelChoices(string provider, string selectedModel)
        {
            string targetModel = string.IsNullOrWhiteSpace(selectedModel)
                ? SettingsLlmModelCatalog.GetModelForProviderChange(_settings, provider)
                : selectedModel;
            var models = SettingsLlmModelCatalog.GetStaticModels(provider);
            SetModelChoices(_visionFallbackModelCombo, provider, string.IsNullOrWhiteSpace(targetModel)
                ? models.FirstOrDefault() ?? string.Empty : targetModel);
        }

        private void SetModelChoices(ComboBox combo, string provider, string model, bool allowInherit = false)
        {
            combo.IsEditable = !OpenAIChatGptOAuth.IsProvider(provider);
            if (combo.IsEditable)
                SetSecondaryModelChoices(combo, SettingsLlmModelCatalog.GetStaticModels(provider), model);
            else
                SetChatGptModelChoices(combo, [], model, allowInherit, keepSavedModel: true);
        }

        private static string GetChatGptModelSlug(ComboBox combo) => (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty;

        private static void SetChatGptModelChoices(ComboBox combo, IReadOnlyList<ChatGptModel> models, string model,
            bool allowInherit = false, bool keepSavedModel = false)
        {
            combo.Items.Clear();
            if (allowInherit) combo.Items.Add(new ComboBoxItem { Content = combo.PlaceholderText });
            foreach (var choice in models)
                combo.Items.Add(new ComboBoxItem { Content = choice.DisplayName, Tag = choice.Slug });
            var selected = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (item.Tag as string ?? string.Empty) == model);
            if (selected == null && keepSavedModel && !string.IsNullOrWhiteSpace(model))
            {
                selected = new ComboBoxItem { Content = model, Tag = model };
                combo.Items.Add(selected);
            }
            combo.SelectedItem = selected ?? combo.Items.FirstOrDefault();
        }

        private void SetSecondaryModelChoices(ComboBox combo, System.Collections.Generic.IEnumerable<string> models, string selectedModel)
        {
            combo.Items.Clear();
            if (combo == _autoReviewModelCombo && InheritReviewProvider)
            {
                models = models.Prepend(combo.PlaceholderText);
                if (string.IsNullOrWhiteSpace(selectedModel)) selectedModel = combo.PlaceholderText;
            }
            foreach (string model in models.Append(selectedModel).Where(model => !string.IsNullOrWhiteSpace(model)).Distinct())
            {
                combo.Items.Add(model);
            }
            combo.SelectedItem = string.IsNullOrWhiteSpace(selectedModel) ? null : selectedModel;
            combo.Text = selectedModel;
        }

        private void ApplyProviderDefaults(string provider, string previousProvider)
        {
            if (OpenAIChatGptOAuth.IsProvider(provider))
            {
                _llmEndpointBox.Text = OpenAIChatGptOAuth.Resource;
                return;
            }

            if (SettingsLlmModelCatalog.IsExaoneProvider(provider))
            {
                _llmEndpointBox.Text = SettingsLlmModelCatalog.ExaoneEndpoint;
                return;
            }

            if (provider.Equals("Custom", StringComparison.OrdinalIgnoreCase))
            {
                _llmEndpointBox.Text = _settings.LlmEndpointCustom ?? string.Empty;
                return;
            }

            // Leaving the Custom provider: the box still holds the custom endpoint,
            // which is not a known default, so always switch to the new provider's endpoint.
            bool previousWasCustom = previousProvider != null &&
                previousProvider.Equals("Custom", StringComparison.OrdinalIgnoreCase);
            if (!previousWasCustom &&
                !SettingsLlmModelCatalog.IsKnownDefaultEndpoint(_llmEndpointBox.Text.Trim()))
            {
                return;
            }

            _llmEndpointBox.Text = SettingsLlmModelCatalog.GetDefaultEndpoint(provider, _llmEndpointBox.Text);
        }

        private async Task RefreshModelsAsync()
        {
            string provider = GetSelectedProviderName();
            if (OpenAIChatGptOAuth.IsProvider(provider))
            {
                await LoadChatGptAccountAsync(forceRefresh: true);
                return;
            }

            if (!SettingsLlmModelCatalog.SupportsRemoteModelFetch(provider))
            {
                _modelStatusText.Text = _getString("SettingsLlmLoadModelsNotSupported", "해당 공급자는 모델 불러오기를 지원하지 않습니다.");
                return;
            }

            try
            {
                _refreshModelsButton.IsEnabled = false;
                _modelStatusText.Text = string.Format(_getString("SettingsLlmLoadingModelsFormat", "{0} 모델 목록을 불러오는 중입니다..."), provider);
                string apiKey = _llmApiKeyBox.Password.Trim();
                var models = await SettingsLlmModelFetcher.FetchModelsAsync(_llmEndpointBox.Text.Trim(), apiKey);
                if (provider != GetSelectedProviderName()) return;

                _llmModelCombo.Items.Clear();
                foreach (var model in models)
                {
                    AddModelChoice(model);
                }

                string targetModel = SettingsLlmModelCatalog.GetRemoteFetchSelection(_settings, provider);
                SelectModelChoice(models.Contains(targetModel) ? targetModel : models.FirstOrDefault() ?? targetModel);
                _modelStatusText.Text = models.Count > 0
                    ? string.Format(_getString("SettingsLlmModelsLoadedFormat", "{0}개 모델을 불러왔습니다."), models.Count)
                    : string.Format(_getString("SettingsLlmNoModelsFoundFormat", "{0}에서 사용 가능한 모델을 찾지 못했습니다."), provider);
            }
            catch (Exception ex)
            {
                if (provider != GetSelectedProviderName()) return;
                SelectModelChoice(SettingsLlmModelCatalog.GetRemoteFetchSelection(_settings, provider));
                _modelStatusText.Text = string.Format(_getString("SettingsLlmLoadModelsFailedFormat", "{0} 모델 목록을 불러오지 못했습니다: {1}"), provider, ex.Message);
            }
            finally
            {
                _refreshModelsButton.IsEnabled = true;
            }
        }

        private async Task RefreshSecondaryModelsAsync(
            Func<string> getProvider, ComboBox modelCombo, Button refreshButton, bool preserveSelection)
        {
            string provider = getProvider();
            if (OpenAIChatGptOAuth.IsProvider(provider))
            {
                await LoadChatGptAccountAsync(forceRefresh: true);
                return;
            }

            if (!SettingsLlmModelCatalog.SupportsRemoteModelFetch(provider))
            {
                return;
            }

            string currentModel = (modelCombo.Text ??
                modelCombo.SelectedItem as string ??
                string.Empty).Trim();

            try
            {
                refreshButton.IsEnabled = false;
                bool sameProvider = provider.Equals(GetSelectedProviderName(), StringComparison.OrdinalIgnoreCase);
                string endpoint = sameProvider
                    ? _llmEndpointBox.Text.Trim()
                    : SettingsLlmModelCatalog.GetDefaultEndpoint(provider, string.Empty);
                string apiKey = sameProvider
                    ? _llmApiKeyBox.Password.Trim()
                    : await _llmService.GetApiKeyAsync(provider);
                var models = await SettingsLlmModelFetcher.FetchModelsAsync(endpoint, apiKey);

                if (provider.Equals(getProvider(), StringComparison.OrdinalIgnoreCase))
                {
                    string selectedModel = preserveSelection || models.Contains(currentModel)
                        ? currentModel
                        : models.FirstOrDefault() ?? currentModel;
                    SetSecondaryModelChoices(modelCombo, models, selectedModel);
                }
            }
            catch
            {
                // Preserve the current selection and model list if fetching fails.
            }
            finally
            {
                refreshButton.IsEnabled = true;
            }
        }

        private void UpdateModelRefreshButtonVisibility()
        {
            string provider = GetSelectedProviderName();
            bool isExaone = SettingsLlmModelCatalog.IsExaoneProvider(provider);
            _llmEndpointBox.IsReadOnly = isExaone || OpenAIChatGptOAuth.IsProvider(provider);
            _llmThinkingLevelCombo.Visibility = SettingsLlmModelCatalog.SupportsThinkingLevel(provider) ? Visibility.Visible : Visibility.Collapsed;

            if (isExaone)
            {
                _refreshModelsButton.Visibility = Visibility.Collapsed;
                _modelStatusText.Text = _getString("SettingsLlmExaoneInfo", "K-EXAONE 2.5는 텍스트 전용 모델이며 항상 추론합니다. 추론 강도를 비활성화로 설정하면 낮음(Low)을 사용합니다.");
                _modelStatusText.Visibility = Visibility.Visible;
            }
            else if (provider.Equals("LM Studio", StringComparison.OrdinalIgnoreCase))
            {
                ToolTipService.SetToolTip(_refreshModelsButton, _getString("SettingsLlmLoadModels", "LM Studio 모델 불러오기"));
                _refreshModelsButton.Visibility = Visibility.Visible;
                _modelStatusText.Text = _getString("SettingsLlmInfo", "LM Studio는 서버가 켜져 있을 때 http://localhost:1234/v1/models 에서 모델 목록을 불러옵니다.");
                _modelStatusText.Visibility = Visibility.Visible;
            }
            else if (provider.Equals("OpenRouter", StringComparison.OrdinalIgnoreCase))
            {
                ToolTipService.SetToolTip(_refreshModelsButton, _getString("SettingsLlmLoadOpenRouterModels", "OpenRouter 모델 불러오기"));
                _refreshModelsButton.Visibility = Visibility.Visible;
                _modelStatusText.Text = _getString("SettingsLlmOpenRouterInfo", "OpenRouter는 https://openrouter.ai/api/v1/models 에서 모델 목록을 불러옵니다.");
                _modelStatusText.Visibility = Visibility.Visible;
            }
            else if (provider.Equals("Cerebras", StringComparison.OrdinalIgnoreCase))
            {
                ToolTipService.SetToolTip(_refreshModelsButton, _getString("SettingsLlmLoadCerebrasModels", "Cerebras 모델 불러오기"));
                _refreshModelsButton.Visibility = Visibility.Visible;
                _modelStatusText.Text = _getString("SettingsLlmCerebrasInfo", "Cerebras는 https://api.cerebras.ai/v1/models 에서 모델 목록을 불러옵니다.");
                _modelStatusText.Visibility = Visibility.Visible;
            }
            else if (provider.Equals("Upstage", StringComparison.OrdinalIgnoreCase))
            {
                ToolTipService.SetToolTip(_refreshModelsButton, _getString("SettingsLlmLoadUpstageModels", "Upstage 모델 불러오기"));
                _refreshModelsButton.Visibility = Visibility.Visible;
                _modelStatusText.Text = _getString("SettingsLlmUpstageInfo", "Upstage는 https://api.upstage.ai/v1/models 에서 모델 목록을 불러옵니다.");
                _modelStatusText.Visibility = Visibility.Visible;
            }
            else if (provider.Equals("OpenCode Go", StringComparison.OrdinalIgnoreCase))
            {
                ToolTipService.SetToolTip(_refreshModelsButton, _getString("SettingsLlmLoadOpenCodeGoModels", "OpenCode Go 모델 불러오기"));
                _refreshModelsButton.Visibility = Visibility.Visible;
                _modelStatusText.Text = _getString("SettingsLlmOpenCodeGoInfo", "OpenCode Go는 https://opencode.ai/zen/go/v1/models 에서 모델 목록을 불러옵니다.");
                _modelStatusText.Visibility = Visibility.Visible;
            }
            else if (provider.Equals("OpenCode Zen", StringComparison.OrdinalIgnoreCase))
            {
                ToolTipService.SetToolTip(_refreshModelsButton, _getString("SettingsLlmLoadOpenCodeZenModels", "OpenCode Zen 모델 불러오기"));
                _refreshModelsButton.Visibility = Visibility.Visible;
                _modelStatusText.Text = _getString("SettingsLlmOpenCodeZenInfo", "OpenCode Zen는 https://opencode.ai/zen/v1/models 에서 모델 목록을 불러옵니다.");
                _modelStatusText.Visibility = Visibility.Visible;
            }
            else if (provider.Equals("Ollama", StringComparison.OrdinalIgnoreCase))
            {
                ToolTipService.SetToolTip(_refreshModelsButton, _getString("SettingsLlmLoadOllamaModels", "Ollama 모델 불러오기"));
                _refreshModelsButton.Visibility = Visibility.Visible;
                _modelStatusText.Text = _getString("SettingsLlmOllamaInfo", "Ollama는 서버가 켜져 있을 때 http://localhost:11434/v1/models 에서 모델 목록을 불러옵니다.");
                _modelStatusText.Visibility = Visibility.Visible;
            }
            else if (provider.Equals("Ollama Cloud", StringComparison.OrdinalIgnoreCase))
            {
                ToolTipService.SetToolTip(_refreshModelsButton, _getString("SettingsLlmLoadOllamaCloudModels", "Ollama Cloud 모델 불러오기"));
                _refreshModelsButton.Visibility = Visibility.Visible;
                _modelStatusText.Text = _getString("SettingsLlmOllamaCloudInfo", "Ollama Cloud는 지정된 endpoint에서 모델 목록을 불러옵니다.");
                _modelStatusText.Visibility = Visibility.Visible;
            }
            else if (provider.Equals("Unsloth Desktop", StringComparison.OrdinalIgnoreCase))
            {
                ToolTipService.SetToolTip(_refreshModelsButton, _getString("SettingsLlmLoadUnslothModels", "Unsloth Desktop 모델 불러오기"));
                _refreshModelsButton.Visibility = Visibility.Visible;
                _modelStatusText.Text = _getString("SettingsLlmUnslothInfo", "Unsloth Desktop는 서버가 켜져 있을 때 http://localhost:8888/v1/models 에서 모델 목록을 불러옵니다.");
                _modelStatusText.Visibility = Visibility.Visible;
            }
            else if (SettingsLlmModelCatalog.IsGoogleProvider(provider))
            {
                ToolTipService.SetToolTip(_refreshModelsButton, _getString("SettingsLlmLoadGoogleModels", "Google 모델 불러오기"));
                _refreshModelsButton.Visibility = Visibility.Visible;
                _modelStatusText.Text = _getString("SettingsLlmGoogleInfo", "Google은 https://generativelanguage.googleapis.com/v1beta/models 에서 모델 목록을 불러옵니다.");
                _modelStatusText.Visibility = Visibility.Visible;
            }
            else if (provider.Equals("OpenAI", StringComparison.OrdinalIgnoreCase))
            {
                ToolTipService.SetToolTip(_refreshModelsButton, _getString("SettingsLlmLoadOpenAIModels", "OpenAI 모델 불러오기"));
                _refreshModelsButton.Visibility = Visibility.Visible;
                _modelStatusText.Text = _getString("SettingsLlmOpenAIInfo", "OpenAI는 https://api.openai.com/v1/models 에서 모델 목록을 불러옵니다.");
                _modelStatusText.Visibility = Visibility.Visible;
            }
            else if (provider.Equals("OpenAI OAuth", StringComparison.OrdinalIgnoreCase))
            {
                ToolTipService.SetToolTip(_refreshModelsButton, _getString("SettingsLlmLoadOpenAIOAuthModels", "OpenAI OAuth 모델 불러오기"));
                _refreshModelsButton.Visibility = Visibility.Visible;
                _modelStatusText.Text = string.Empty;
                _modelStatusText.Visibility = Visibility.Visible;
            }
            else
            {
                _refreshModelsButton.Visibility = Visibility.Collapsed;
                _modelStatusText.Visibility = Visibility.Collapsed;
            }
        }

        private bool UpdateChatGptVisibility()
        {
            bool isMain = OpenAIChatGptOAuth.IsProvider(GetSelectedProviderName());
            bool visible = isMain || OpenAIChatGptOAuth.IsProvider(GetSelectedVisionFallbackProviderName()) ||
                OpenAIChatGptOAuth.IsProvider(GetEffectiveSubagentProvider()) ||
                OpenAIChatGptOAuth.IsProvider(GetEffectiveAutoReviewProvider());
            _llmCredentialSettings.Visibility = isMain ? Visibility.Collapsed : Visibility.Visible;
            _llmApiFormatSettings.Visibility = isMain ? Visibility.Collapsed : Visibility.Visible;
            _chatGptAccountPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            return visible;
        }

        private async Task LoadChatGptAccountAsync(bool forceRefresh = false)
        {
            await _chatGptAccountPanel.UpdateAsync();
            if (_chatGptAccountPanel.CanUsePlan || forceRefresh) await LoadChatGptModelsAsync();
        }

        private async Task ReloadChatGptModelsAsync()
        {
            if (_chatGptModelsLoad != null) await _chatGptModelsLoad;
            ApplyChatGptModels([], keepSavedModel: true);
            if (_chatGptAccountPanel.CanUsePlan) await LoadChatGptModelsAsync();
        }

        private async Task LoadChatGptModelsAsync()
        {
            if (_chatGptModelsLoad != null)
            {
                await _chatGptModelsLoad;
                return;
            }
            _chatGptModelsLoad = FetchChatGptModelsAsync();
            try { await _chatGptModelsLoad; }
            finally { _chatGptModelsLoad = null; }
        }

        private async Task FetchChatGptModelsAsync()
        {
            try
            {
                var result = await OpenAIChatGptSession.Shared.GetModelsAsync(default);
                var accounts = await OpenAIChatGptSession.Shared.GetAccountsAsync();
                if (result.ClientId != accounts.ActiveClientId) return;

                ApplyChatGptModels(result.Models);
                if (OpenAIChatGptOAuth.IsProvider(GetSelectedProviderName()))
                    _modelStatusText.Text = result.Models.Count == 0
                        ? string.Format(_getString("SettingsLlmNoModelsFoundFormat", "No models available from {0}."), OpenAIChatGptOAuth.ProviderName)
                        : string.Format(_getString("SettingsLlmModelsLoadedFormat", "Loaded {0} models."), result.Models.Count);
            }
            catch (Exception ex)
            {
                await _chatGptAccountPanel.UpdateAsync();
                if (OpenAIChatGptOAuth.IsProvider(GetSelectedProviderName()))
                    _modelStatusText.Text = string.Format(_getString("SettingsLlmLoadModelsFailedFormat", "Could not load {0} models · {1}"), OpenAIChatGptOAuth.ProviderName, ex.Message);
                else if (_chatGptAccountPanel.Visibility == Visibility.Visible)
                    _chatGptAccountPanel.ShowModelError(ex.Message);
            }
        }

        private void ApplyChatGptModels(IReadOnlyList<ChatGptModel> models, bool keepSavedModel = false)
        {
            if (OpenAIChatGptOAuth.IsProvider(GetEffectiveAutoReviewProvider()))
                SetChatGptModelChoices(_autoReviewModelCombo, models, GetChatGptModelSlug(_autoReviewModelCombo),
                    allowInherit: InheritReviewProvider, keepSavedModel: keepSavedModel);
            if (OpenAIChatGptOAuth.IsProvider(GetSelectedProviderName()))
                SetChatGptModelChoices(_llmModelCombo, models, GetChatGptModelSlug(_llmModelCombo), keepSavedModel: keepSavedModel);
            if (OpenAIChatGptOAuth.IsProvider(GetSelectedVisionFallbackProviderName()))
                SetChatGptModelChoices(_visionFallbackModelCombo, models, GetChatGptModelSlug(_visionFallbackModelCombo), keepSavedModel: keepSavedModel);
            if (OpenAIChatGptOAuth.IsProvider(GetEffectiveSubagentProvider()))
                SetChatGptModelChoices(_subagentModelCombo, models, GetChatGptModelSlug(_subagentModelCombo),
                    allowInherit: _subagentProviderCombo.SelectedIndex == 0, keepSavedModel: keepSavedModel);
        }

        private void UpdateVisionFallbackRefreshButtonVisibility()
        {
            string provider = GetSelectedVisionFallbackProviderName();
            _visionFallbackThinkingLevelCombo.Visibility =
                SettingsLlmModelCatalog.SupportsThinkingLevel(provider)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            _visionFallbackRefreshModelsButton.Visibility =
                SettingsLlmModelCatalog.SupportsRemoteModelFetch(provider)
                    ? Visibility.Visible
                    : Visibility.Collapsed;

            if (provider.Equals("OpenRouter", StringComparison.OrdinalIgnoreCase))
            {
                ToolTipService.SetToolTip(_visionFallbackRefreshModelsButton, _getString("SettingsLlmLoadOpenRouterModels", "OpenRouter 모델 불러오기"));
            }
            else if (provider.Equals("Cerebras", StringComparison.OrdinalIgnoreCase))
            {
                ToolTipService.SetToolTip(_visionFallbackRefreshModelsButton, _getString("SettingsLlmLoadCerebrasModels", "Cerebras 모델 불러오기"));
            }
            else if (provider.Equals("Upstage", StringComparison.OrdinalIgnoreCase))
            {
                ToolTipService.SetToolTip(_visionFallbackRefreshModelsButton, _getString("SettingsLlmLoadUpstageModels", "Upstage 모델 불러오기"));
            }
            else if (provider.Equals("OpenCode Go", StringComparison.OrdinalIgnoreCase))
            {
                ToolTipService.SetToolTip(_visionFallbackRefreshModelsButton, _getString("SettingsLlmLoadOpenCodeGoModels", "OpenCode Go 모델 불러오기"));
            }
            else if (provider.Equals("OpenCode Zen", StringComparison.OrdinalIgnoreCase))
            {
                ToolTipService.SetToolTip(_visionFallbackRefreshModelsButton, _getString("SettingsLlmLoadOpenCodeZenModels", "OpenCode Zen 모델 불러오기"));
            }
            else if (provider.Equals("Ollama", StringComparison.OrdinalIgnoreCase))
            {
                ToolTipService.SetToolTip(_visionFallbackRefreshModelsButton, _getString("SettingsLlmLoadOllamaModels", "Ollama 모델 불러오기"));
            }
            else if (provider.Equals("Ollama Cloud", StringComparison.OrdinalIgnoreCase))
            {
                ToolTipService.SetToolTip(_visionFallbackRefreshModelsButton, _getString("SettingsLlmLoadOllamaCloudModels", "Ollama Cloud 모델 불러오기"));
            }
            else if (provider.Equals("Unsloth Desktop", StringComparison.OrdinalIgnoreCase))
            {
                ToolTipService.SetToolTip(_visionFallbackRefreshModelsButton, _getString("SettingsLlmLoadUnslothModels", "Unsloth Desktop 모델 불러오기"));
            }
            else if (SettingsLlmModelCatalog.IsGoogleProvider(provider))
            {
                ToolTipService.SetToolTip(_visionFallbackRefreshModelsButton, _getString("SettingsLlmLoadGoogleModels", "Google 모델 불러오기"));
            }
            else if (provider.Equals("OpenAI", StringComparison.OrdinalIgnoreCase))
            {
                ToolTipService.SetToolTip(_visionFallbackRefreshModelsButton, _getString("SettingsLlmLoadOpenAIModels", "OpenAI 모델 불러오기"));
            }
            else if (provider.Equals("OpenAI OAuth", StringComparison.OrdinalIgnoreCase))
            {
                ToolTipService.SetToolTip(_visionFallbackRefreshModelsButton, _getString("SettingsLlmLoadOpenAIOAuthModels", "OpenAI OAuth 모델 불러오기"));
            }
            else
            {
                ToolTipService.SetToolTip(_visionFallbackRefreshModelsButton, _getString("SettingsLlmLoadModels", "LM Studio 모델 불러오기"));
            }
        }

        private ComboBox CreateProviderCombo(EditorSettings settings)
        {
            return CreateProviderCombo(settings.LlmProvider);
        }

        private ComboBox CreateProviderCombo(string provider, bool visionFallback = false)
        {
            var comboBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var providerName in SettingsLlmModelCatalog.ProviderNames)
            {
                if (!visionFallback || !SettingsLlmModelCatalog.IsExaoneProvider(providerName))
                {
                    comboBox.Items.Add(providerName);
                }
            }

            string selectedProvider = SettingsLlmModelCatalog.ProviderNames[SettingsLlmModelCatalog.GetProviderIndex(provider)];
            comboBox.SelectedItem = comboBox.Items.Contains(selectedProvider) ? selectedProvider : "OpenAI";
            return comboBox;
        }

        private static ComboBox CreateSourceLanguageCombo(EditorSettings settings, Func<string, string, string> getString)
        {
            var comboBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            comboBox.Items.Add(getString("LlmLangAutoDetect", "자동 감지 (Auto Detect)"));
            comboBox.Items.Add(getString("LlmLangKorean", "한국어 (Korean)"));
            comboBox.Items.Add(getString("LlmLangEnglish", "영어 (English)"));
            comboBox.Items.Add(getString("LlmLangJapanese", "일본어 (Japanese)"));
            comboBox.Items.Add(getString("LlmLangChineseSimplified", "중국어 간체 (Simplified Chinese)"));
            comboBox.Items.Add(getString("LlmLangChineseTraditional", "중국어 번체 (Traditional Chinese)"));
            comboBox.Items.Add(getString("LlmLangFrench", "프랑스어 (French)"));
            comboBox.Items.Add(getString("LlmLangSpanish", "스페인어 (Spanish)"));
            comboBox.Items.Add(getString("LlmLangGerman", "독일어 (German)"));
            comboBox.SelectedIndex = settings.LlmSourceLanguage switch
            {
                "Korean" => 1,
                "English" => 2,
                "Japanese" => 3,
                "Chinese" => 4,
                "Chinese Simplified" => 4,
                "Chinese Traditional" => 5,
                "French" => 6,
                "Spanish" => 7,
                "German" => 8,
                _ => 0
            };
            return comboBox;
        }

        private static ComboBox CreateTargetLanguageCombo(EditorSettings settings, Func<string, string, string> getString)
        {
            var comboBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            comboBox.Items.Add(getString("LlmTargetLanguageDefault", "기본값 (UI 언어)"));
            comboBox.Items.Add(getString("LlmLangKorean", "한국어 (Korean)"));
            comboBox.Items.Add(getString("LlmLangEnglish", "영어 (English)"));
            comboBox.Items.Add(getString("LlmLangJapanese", "일본어 (Japanese)"));
            comboBox.Items.Add(getString("LlmLangChineseSimplified", "중국어 간체 (Simplified Chinese)"));
            comboBox.Items.Add(getString("LlmLangChineseTraditional", "중국어 번체 (Traditional Chinese)"));
            comboBox.Items.Add(getString("LlmLangFrench", "프랑스어 (French)"));
            comboBox.Items.Add(getString("LlmLangSpanish", "스페인어 (Spanish)"));
            comboBox.Items.Add(getString("LlmLangGerman", "독일어 (German)"));
            comboBox.SelectedIndex = settings.LlmTargetLanguage switch
            {
                "Korean" => 1,
                "English" => 2,
                "Japanese" => 3,
                "Chinese" => 4,
                "Chinese Simplified" => 4,
                "Chinese Traditional" => 5,
                "French" => 6,
                "Spanish" => 7,
                "German" => 8,
                _ => 0
            };
            return comboBox;
        }

        private static ComboBox CreateApiFormatCombo(string apiFormat, Func<string, string, string> getString)
        {
            var comboBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            comboBox.Items.Add(getString("SettingsLlmApiFormatAuto", "자동 (Auto)"));
            comboBox.Items.Add(getString("SettingsLlmApiFormatChat", "Chat completion"));
            comboBox.Items.Add(getString("SettingsLlmApiFormatResponses", "Responses"));
            comboBox.Items.Add(getString("SettingsLlmApiFormatMessages", "messages"));
            comboBox.SelectedIndex = LlmRequestTuning.NormalizeApiFormat(apiFormat) switch
            {
                LlmRequestTuning.ApiFormatChatCompletions => 1,
                LlmRequestTuning.ApiFormatResponses => 2,
                LlmRequestTuning.ApiFormatMessages => 3,
                _ => 0
            };
            return comboBox;
        }

        private static ComboBox CreateMaxContextLengthCombo(string maxContextLength, Func<string, string, string> getString)
        {
            var comboBox = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                IsEditable = true,
                PlaceholderText = getString("SettingsLlmMaxContextLengthPlaceholder", "예: 128k, 150k, 1m")
            };
            comboBox.Items.Add(getString("SettingsLlmMaxContextLengthAuto", "자동 (Auto)"));
            comboBox.Items.Add("128k");
            comboBox.Items.Add("256k");
            comboBox.Items.Add("512k");
            comboBox.Items.Add("768k");
            comboBox.Items.Add("1M");
            comboBox.Loaded += (_, __) => SettingsDialogStyler.ApplyEditableComboBoxVisualStyles(comboBox);
            ApplyMaxContextLengthSelection(comboBox, maxContextLength);
            return comboBox;
        }

        private static void ApplyMaxContextLengthSelection(ComboBox comboBox, string maxContextLength)
        {
            string normalized = LlmRequestTuning.NormalizeMaxContextLength(maxContextLength);
            if (normalized.Equals(LlmRequestTuning.MaxContextLengthAuto, StringComparison.OrdinalIgnoreCase))
            {
                comboBox.SelectedIndex = 0;
                return;
            }

            for (int i = 0; i < comboBox.Items.Count; i++)
            {
                if (string.Equals(comboBox.Items[i] as string, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    comboBox.SelectedIndex = i;
                    return;
                }
            }

            comboBox.Text = normalized;
        }

        private static string GetThinkingLevel(ComboBox combo) => combo.SelectedIndex switch
        {
            1 => "none",
            2 => "minimal",
            3 => "low",
            4 => "medium",
            5 => "high",
            6 => "xhigh",
            7 => "max",
            _ => "default"
        };

        private static ComboBox CreateThinkingLevelCombo(string thinkingLevel, Func<string, string, string> getString)
        {
            var comboBox = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Tag = SettingsDialogStyler.ThinkingLevelComboTag
            };
            AutomationProperties.SetName(comboBox, getString("SettingsLlmThinkingLevel", "Thinking Level"));
            comboBox.Items.Add(getString("SettingsLlmThinkingLevelDefault", "기본값 (Default)"));
            comboBox.Items.Add(getString("SettingsLlmThinkingLevelNone", "없음 (None)"));
            comboBox.Items.Add(getString("SettingsLlmThinkingLevelMinimal", "최소 (Minimal)"));
            comboBox.Items.Add(getString("SettingsLlmThinkingLevelLow", "낮음 (Low)"));
            comboBox.Items.Add(getString("SettingsLlmThinkingLevelMedium", "중간 (Medium)"));
            comboBox.Items.Add(getString("SettingsLlmThinkingLevelHigh", "높음 (High)"));
            comboBox.Items.Add(getString("SettingsLlmThinkingLevelXHigh", "매우 높음 (xhigh)"));
            comboBox.Items.Add(getString("SettingsLlmThinkingLevelMax", "최대 (Max)"));
            comboBox.SelectedIndex = LlmThinkingLevelMapper.Normalize(thinkingLevel) switch
            {
                "none" or "disabled" => 1,
                "minimal" => 2,
                "low" => 3,
                "medium" => 4,
                "high" => 5,
                "xhigh" => 6,
                "max" => 7,
                _ => 0
            };
            return comboBox;
        }
    }
}
