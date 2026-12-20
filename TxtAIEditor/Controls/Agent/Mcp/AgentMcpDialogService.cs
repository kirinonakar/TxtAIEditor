using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using static TxtAIEditor.Controls.AgentMcpAuthTypes;

namespace TxtAIEditor.Controls
{
    internal sealed class AgentMcpDialogInput
    {
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string Transport { get; set; } = AgentMcpTransportTypes.Http;
        public bool Stateless { get; set; }
        public string Endpoint { get; set; } = string.Empty;
        public string Command { get; set; } = string.Empty;
        public string ArgumentsJson { get; set; } = "[]";
        public string WorkingDirectory { get; set; } = string.Empty;
        public string TargetDirectory { get; set; } = string.Empty;
        public string EnvironmentJson { get; set; } = "{}";
        public string AuthType { get; set; } = AuthTypeNone;
        public string HeaderName { get; set; } = string.Empty;
        public string ApiKey { get; set; } = string.Empty;
        public string OAuthAccessToken { get; set; } = string.Empty;
        public string OAuthClientId { get; set; } = string.Empty;
        public string OAuthClientSecret { get; set; } = string.Empty;
        public string OAuthAuthorizationEndpoint { get; set; } = string.Empty;
        public string OAuthTokenEndpoint { get; set; } = string.Empty;
        public string OAuthScopes { get; set; } = string.Empty;
    }

    internal sealed class AgentMcpComfyUiSettingsInput
    {
        public string LaunchPath { get; set; } = string.Empty;
        public string WorkflowDirectory { get; set; } = string.Empty;
        public List<string> RelatedSkillNames { get; set; } = new List<string>();
    }

    internal sealed class AgentMcpSkillOption
    {
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
    }

    internal sealed class AgentMcpBrowserUseSettingsInput
    {
        public bool AllowInteraction { get; set; } = true;
        public bool CaptureEnabled { get; set; } = true;
        public bool AutoCaptureAfterAction { get; set; }
        public bool ComputerUseEnabled { get; set; }
        public bool VoiceInputLive { get; set; }
        public bool UiaDirectExecution { get; set; }
    }

    internal enum AgentPluginImportSourceKind
    {
        ZipArchive,
        Folder,
        GitHub
    }

    internal sealed class AgentMcpDialogService
    {
        private readonly AgentPane _agentPane;
        private readonly Action<object> _initializePickerWindow;
        private readonly Func<string, string, string> _getString;
        private readonly Action? _beforeDialog;
        private readonly Action? _afterDialog;

        public AgentMcpDialogService(
            AgentPane agentPane,
            Action<object> initializePickerWindow,
            Func<string, string, string> getString,
            Action? beforeDialog,
            Action? afterDialog)
        {
            _agentPane = agentPane;
            _initializePickerWindow = initializePickerWindow;
            _getString = getString;
            _beforeDialog = beforeDialog;
            _afterDialog = afterDialog;
        }

        public Task<bool> ConfirmShellLaunchAsync(string target, string arguments, CancellationToken cancellationToken)
        {
            var queue = _agentPane.DispatcherQueue;
            return new AgentUiDispatcher(queue).RunAsync<bool>(async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var dialog = new ContentDialog
                {
                    Title = _getString("AgentShellLaunchTitle", "Computer Use에서 셸 실행을 허용할까요?"),
                    Content = new ScrollViewer
                    {
                        MaxHeight = 320,
                        Content = new TextBlock
                        {
                            Text = string.IsNullOrEmpty(arguments) ? target : $"{target}\n{arguments}",
                            TextWrapping = TextWrapping.Wrap,
                            IsTextSelectionEnabled = true
                        }
                    },
                    PrimaryButtonText = _getString("AgentShellLaunchAllow", "이번만 허용"),
                    CloseButtonText = _getString("AgentPresetSaveCancelButton", "취소"),
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = _agentPane.XamlRoot,
                    RequestedTheme = _agentPane.ActualTheme
                };
                using var registration = cancellationToken.Register(() => queue.TryEnqueue(() => dialog.Hide()));
                return await ShowDialogAsync(dialog) == ContentDialogResult.Primary;
            });
        }

        public Task<AgentMcpDialogInput?> ShowAddAsync()
        {
            return ShowAsync(
                new AgentMcpDialogInput { AuthType = AuthTypeNone },
                _getString("AgentMcpAddText", "MCP 추가"),
                _getString("AgentMcpSaveAddButton", "추가"),
                allowStandardPaste: true);
        }

        public Task<AgentMcpDialogInput?> ShowEditAsync(AgentMcpDialogInput initial)
        {
            return ShowAsync(
                initial,
                _getString("AgentMcpEditTitle", "MCP 수정"),
                _getString("AgentMcpEditSaveButton", "저장"));
        }

        public async Task<AgentPluginImportSourceKind?> ShowAgentPluginImportSourceAsync()
        {
            AgentPluginImportSourceKind? selectedSource = null;
            var dialog = new ContentDialog
            {
                Title = _getString("AgentPluginImportSourceTitle", "Agent Plugin 설치"),
                CloseButtonText = _getString("AgentPresetSaveCancelButton", "취소"),
                DefaultButton = ContentDialogButton.None,
                XamlRoot = _agentPane.XamlRoot,
                RequestedTheme = _agentPane.ActualTheme
            };

            var stack = new StackPanel { Spacing = 8, Width = 360 };
            stack.Children.Add(CreateInfoText(_getString(
                "AgentPluginImportSourceInfo",
                "ZIP 파일, 압축을 푼 Plugin 폴더 또는 GitHub 저장소에서 설치할 수 있습니다.")));

            AddSourceButton(
                _getString("AgentPluginImportZipButton", "ZIP 파일에서 설치"),
                AgentPluginImportSourceKind.ZipArchive);
            AddSourceButton(
                _getString("AgentPluginImportFolderButton", "폴더에서 설치"),
                AgentPluginImportSourceKind.Folder);
            AddSourceButton(
                _getString("AgentPluginGitHubInstallMenuText", "GitHub에서 설치"),
                AgentPluginImportSourceKind.GitHub);
            dialog.Content = stack;

            await ShowDialogAsync(dialog);
            return selectedSource;

            void AddSourceButton(string text, AgentPluginImportSourceKind source)
            {
                var button = new Button
                {
                    Content = text,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Height = 36
                };
                button.Click += (_, _) =>
                {
                    selectedSource = source;
                    dialog.Hide();
                };
                stack.Children.Add(button);
            }
        }

        public async Task<string?> ShowAgentPluginGitHubInstallAsync()
        {
            var urlBox = CreateTextBox(_getString(
                "AgentPluginGitHubUrlPlaceholder",
                "https://github.com/owner/repository"));
            var stack = new StackPanel { Spacing = 10, Width = 460 };
            stack.Children.Add(CreateLabel(_getString("AgentPluginGitHubUrlLabel", "GitHub 저장소 URL")));
            stack.Children.Add(urlBox);
            stack.Children.Add(CreateInfoText(_getString(
                "AgentPluginGitHubInstallInfo",
                "공개 GitHub 저장소, 태그(#v1.0.0), 또는 /tree/<ref>/<path> 주소를 지원합니다. Plugin을 활성화하면 포함된 MCP와 Skills가 함께 활성화됩니다.")));

            var dialog = new ContentDialog
            {
                Title = _getString("AgentPluginGitHubInstallTitle", "GitHub에서 Agent Plugin 설치"),
                Content = stack,
                PrimaryButtonText = _getString("AgentPluginGitHubInstallButton", "설치"),
                CloseButtonText = _getString("AgentPresetSaveCancelButton", "취소"),
                DefaultButton = ContentDialogButton.Primary,
                IsPrimaryButtonEnabled = false,
                XamlRoot = _agentPane.XamlRoot,
                RequestedTheme = _agentPane.ActualTheme
            };
            urlBox.TextChanged += (_, _) =>
                dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(urlBox.Text);

            ContentDialogResult result = await ShowDialogAsync(dialog);
            return result == ContentDialogResult.Primary
                ? urlBox.Text?.Trim()
                : null;
        }

        public async Task ShowAgentPluginInstallResultAsync(
            string repository,
            int pluginCount,
            int mcpServerCount,
            int skillCount,
            IReadOnlyList<string> warnings)
        {
            string summary = string.Format(
                _getString(
                    "AgentPluginGitHubInstallSuccessFormat",
                    "{0} 설치 완료\nPlugin {1}개 · MCP {2}개 · Skill {3}개"),
                repository,
                pluginCount,
                mcpServerCount,
                skillCount);
            if (warnings.Count > 0)
            {
                summary += Environment.NewLine + Environment.NewLine +
                    _getString("AgentPluginInstallWarningsLabel", "경고:") + Environment.NewLine +
                    string.Join(Environment.NewLine, warnings);
            }

            var dialog = new ContentDialog
            {
                Title = _getString("AgentPluginGitHubInstallCompleteTitle", "Agent Plugin 설치 완료"),
                Content = new TextBlock
                {
                    Text = summary,
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = 520
                },
                CloseButtonText = _getString("DialogOk", "확인"),
                XamlRoot = _agentPane.XamlRoot,
                RequestedTheme = _agentPane.ActualTheme
            };
            await ShowDialogAsync(dialog);
        }

        public async Task<AgentMcpComfyUiSettingsInput?> ShowComfyUiSettingsAsync(
            AgentMcpComfyUiSettingsInput initial,
            IReadOnlyList<AgentMcpSkillOption>? availableSkills = null)
        {
            var launchPathBox = CreateTextBox(_getString("AgentMcpComfyUiLaunchPathPlaceholder", "run_nvidia_gpu.bat 경로"));
            launchPathBox.Text = initial.LaunchPath;
            var workflowDirectoryBox = CreateTextBox(_getString("AgentMcpComfyUiWorkflowDirectoryPlaceholder", "ComfyUI API workflow 폴더"));
            workflowDirectoryBox.Text = initial.WorkflowDirectory;

            var launchBrowseButton = CreateBrowseButton();
            launchBrowseButton.Click += async (_, _) =>
            {
                var picker = new FileOpenPicker
                {
                    ViewMode = PickerViewMode.List,
                    SuggestedStartLocation = PickerLocationId.Desktop
                };
                _initializePickerWindow(picker);
                picker.FileTypeFilter.Add(".bat");
                picker.FileTypeFilter.Add(".cmd");
                picker.FileTypeFilter.Add(".exe");

                var file = await picker.PickSingleFileAsync();
                if (file != null)
                {
                    launchPathBox.Text = file.Path;
                }
            };

            var workflowBrowseButton = CreateBrowseButton();
            workflowBrowseButton.Click += async (_, _) =>
            {
                var picker = new FolderPicker
                {
                    SuggestedStartLocation = PickerLocationId.DocumentsLibrary
                };
                _initializePickerWindow(picker);
                picker.FileTypeFilter.Add("*");

                var folder = await picker.PickSingleFolderAsync();
                if (folder != null)
                {
                    workflowDirectoryBox.Text = folder.Path;
                }
            };

            var workflowExplorerButton = CreateExplorerButton(workflowDirectoryBox);

            var relatedSkillPanel = new StackPanel { Spacing = 0 };
            if (availableSkills == null || availableSkills.Count == 0)
            {
                relatedSkillPanel.Children.Add(CreateInfoText(_getString(
                    "AgentMcpComfyUiRelatedSkillsEmpty",
                    "설치된 스킬 없음")));
            }
            else
            {
                var relatedSkillNames = new HashSet<string>(
                    initial.RelatedSkillNames ?? new List<string>(),
                    StringComparer.OrdinalIgnoreCase);
                foreach (AgentMcpSkillOption skill in availableSkills)
                {
                    var skillCheckBox = new CheckBox
                    {
                        Content = skill.Name,
                        IsChecked = relatedSkillNames.Contains(skill.Name),
                        Tag = skill.Name,
                        FontSize = 12,
                    };

                    relatedSkillPanel.Children.Add(skillCheckBox);
                }
            }

            var relatedSkillScrollViewer = new ScrollViewer
            {
                Content = relatedSkillPanel,
                MaxHeight = 160,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };

            var stack = new StackPanel { Spacing = 10, Width = 460 };
            stack.Children.Add(CreateLabel(_getString("AgentMcpComfyUiLaunchPathLabel", "ComfyUI 실행 파일")));
            stack.Children.Add(CreatePickerRow(launchPathBox, launchBrowseButton));
            stack.Children.Add(CreateLabel(_getString("AgentMcpComfyUiWorkflowDirectoryLabel", "워크플로우(API) 폴더")));
            stack.Children.Add(CreatePickerRow(workflowDirectoryBox, workflowBrowseButton, workflowExplorerButton));
            stack.Children.Add(CreateLabel(_getString("AgentMcpComfyUiRelatedSkillsLabel", "연관 스킬")));
            stack.Children.Add(relatedSkillScrollViewer);
            stack.Children.Add(CreateInfoText(_getString(
                "AgentMcpComfyUiRelatedSkillsInfo",
                "선택한 스킬은 ComfyUI 플러그인을 활성화할 때 함께 활성화됩니다.")));
            stack.Children.Add(CreateInfoText(_getString(
                "AgentMcpComfyUiSettingsInfo",
                "ComfyUI 플러그인을 활성화하면 실행 파일 경로로 서버를 자동 실행하고, 지정한 API 워크플로우 폴더의 JSON 목록을 Agent에게 제공합니다.")));

            var dialog = new ContentDialog
            {
                Title = _getString("AgentMcpComfyUiSettingsTitle", "ComfyUI 설정"),
                Content = stack,
                PrimaryButtonText = _getString("SettingsSave", "저장"),
                CloseButtonText = _getString("AgentPresetSaveCancelButton", "취소"),
                DefaultButton = ContentDialogButton.None,
                XamlRoot = _agentPane.XamlRoot,
                RequestedTheme = _agentPane.ActualTheme
            };

            var result = await ShowDialogAsync(dialog);
            if (result != ContentDialogResult.Primary)
            {
                return null;
            }

            return new AgentMcpComfyUiSettingsInput
            {
                LaunchPath = launchPathBox.Text?.Trim() ?? string.Empty,
                WorkflowDirectory = workflowDirectoryBox.Text?.Trim() ?? string.Empty,
                RelatedSkillNames = relatedSkillPanel.Children
                    .OfType<CheckBox>()
                    .Where(checkBox => checkBox.IsChecked == true && checkBox.Tag is string)
                    .Select(checkBox => (string)checkBox.Tag)
                    .ToList()
            };
        }

        public async Task<AgentMcpBrowserUseSettingsInput?> ShowBrowserUseSettingsAsync(AgentMcpBrowserUseSettingsInput initial)
        {
            var interactionToggle = new ToggleSwitch
            {
                Header = _getString("AgentMcpBrowserUseAllowInteractionLabel", "클릭, 키 입력 및 스크롤 허용"),
                IsOn = initial.AllowInteraction
            };
            var captureToggle = new ToggleSwitch
            {
                Header = _getString("AgentMcpBrowserUseCaptureEnabledLabel", "이미지 캡처 사용"),
                IsOn = initial.CaptureEnabled
            };
            var autoCaptureToggle = new ToggleSwitch
            {
                Header = _getString("AgentMcpBrowserUseAutoCaptureAfterActionLabel", "액션 후 자동 캡처"),
                IsOn = initial.AutoCaptureAfterAction
            };
            var computerUseToggle = new ToggleSwitch
            {
                Header = _getString("AgentMcpBrowserUseComputerUseEnabledLabel", "Computer Use - 다른 프로그램 조작"),
                IsOn = initial.ComputerUseEnabled
            };
            var voiceInputLiveToggle = new ToggleSwitch
            {
                Header = _getString("AgentMcpBrowserUseVoiceInputLiveLabel", "Voice Input Live - 무음 1초 후 자동 전송"),
                IsOn = initial.VoiceInputLive
            };
            var uiaDirectToggle = new ToggleSwitch
            {
                Header = _getString("AgentMcpBrowserUseUiaDirectLabel", "UIA 백그라운드 실행"),
                IsOn = initial.UiaDirectExecution
            };

            var stack = new StackPanel { Spacing = 12, Width = 460 };
            stack.Children.Add(captureToggle);
            stack.Children.Add(autoCaptureToggle);
            stack.Children.Add(interactionToggle);
            stack.Children.Add(computerUseToggle);
            stack.Children.Add(voiceInputLiveToggle);
            stack.Children.Add(uiaDirectToggle);
            stack.Children.Add(CreateInfoText(_getString(
                "AgentMcpBrowserUseUiaDirectInfo",
                "다른 창에서 작업하는 동안 UIA로 조작하고 가려진 창도 캡처합니다. 실제 포인터가 필요한 작업은 대상 창을 전경으로 활성화합니다.")));
            stack.Children.Add(CreateInfoText(_getString(
                "AgentMcpBrowserUseAutoCaptureAfterActionInfo",
                "각 조작이 끝나면 대상 창을 자동 캡처해 도구 결과에 첨부합니다. 이미지 캡처가 필요합니다.")));
            stack.Children.Add(CreateInfoText(_getString(
                "AgentMcpBrowserUseSettingsInfo",
                "상태 확인과 텍스트 읽기는 입력 허용과 관계없이 사용할 수 있습니다.")));
            stack.Children.Add(CreateInfoText(_getString(
                "AgentMcpBrowserUseComputerUseInfo",
                "Agent가 다른 프로그램 창을 선택하거나 실행해 캡처·클릭·키 입력으로 조작합니다.")));
            stack.Children.Add(CreateInfoText(_getString(
                "AgentMcpBrowserUseVoiceInputLiveInfo",
                "Computer Use가 켜져 있을 때 말을 멈추고 1초가 지나면 자동으로 전송합니다. 전송 후에도 음성 입력은 계속 켜지며, 마이크 버튼으로 직접 끌 수 있습니다.")));

            var dialog = new ContentDialog
            {
                Title = _getString("AgentMcpBrowserUseSettingsTitle", "Browser Use 설정"),
                Content = stack,
                PrimaryButtonText = _getString("SettingsSave", "저장"),
                CloseButtonText = _getString("AgentPresetSaveCancelButton", "취소"),
                DefaultButton = ContentDialogButton.None,
                XamlRoot = _agentPane.XamlRoot,
                RequestedTheme = _agentPane.ActualTheme
            };

            var result = await ShowDialogAsync(dialog);
            if (result != ContentDialogResult.Primary)
            {
                return null;
            }

            return new AgentMcpBrowserUseSettingsInput
            {
                AllowInteraction = interactionToggle.IsOn,
                CaptureEnabled = captureToggle.IsOn,
                AutoCaptureAfterAction = autoCaptureToggle.IsOn,
                ComputerUseEnabled = computerUseToggle.IsOn,
                VoiceInputLive = voiceInputLiveToggle.IsOn,
                UiaDirectExecution = uiaDirectToggle.IsOn
            };
        }

        private async Task<AgentMcpDialogInput?> ShowAsync(
            AgentMcpDialogInput initial,
            string title,
            string primaryButtonText,
            bool allowStandardPaste = false)
        {
            var nameBox = CreateTextBox(_getString("AgentMcpNamePlaceholder", "MCP 이름 입력..."));
            nameBox.Text = initial.Name;
            var descriptionBox = new TextBox
            {
                Header = _getString("AgentMcpDescriptionLabel", "설명 (선택)"),
                Text = initial.Description,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                MinHeight = 56,
                MaxHeight = 110,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap
            };
            var transportBox = CreateTransportComboBox(initial.Transport);
            var endpointLabel = CreateLabel(_getString("AgentMcpEndpointLabel", "MCP 주소"));
            var endpointBox = CreateTextBox(_getString("AgentMcpEndpointPlaceholder", "https://server.example/mcp"));
            endpointBox.Text = initial.Endpoint;
            var statelessCheckBox = new CheckBox
            {
                Content = _getString("AgentMcpStatelessLabel", "Stateless HTTP (세션 사용 안 함)"),
                IsChecked = initial.Stateless,
                Margin = new Thickness(0, 4, 0, 0)
            };
            var statelessInfo = CreateInfoText(_getString(
                "AgentMcpStatelessInfo",
                "Stateless 모드는 MCP 세션 ID를 사용하지 않고 요청을 독립적으로 전송합니다. 세션 상태나 서버→클라이언트 요청이 필요한 서버에는 사용하지 마세요."));
            var commandLabel = CreateLabel(_getString("AgentMcpCommandLabel", "실행 명령 (전체 명령줄 입력 가능)"));
            var commandBox = CreateTextBox(_getString("AgentMcpCommandPlaceholder", "npx -y @modelcontextprotocol/server-memory"));
            commandBox.Text = initial.Command;
            var argumentsLabel = CreateLabel(_getString("AgentMcpArgumentsLabel", "서버 인수 (JSON 배열)"));
            var argumentsBox = CreateJsonTextBox(_getString("AgentMcpArgumentsPlaceholder", "[\"-y\", \"@modelcontextprotocol/server-memory\"]"));
            argumentsBox.Text = initial.ArgumentsJson;
            var workingDirectoryLabel = CreateLabel(_getString("AgentMcpWorkingDirectoryLabel", "프로세스 실행 폴더 (cwd, 선택)"));
            var workingDirectoryBox = CreateTextBox(_getString("AgentMcpWorkingDirectoryPlaceholder", "비워두면 현재 작업 영역에서 실행"));
            workingDirectoryBox.Text = initial.WorkingDirectory;
            var workingDirectoryBrowseButton = CreateBrowseButton();
            workingDirectoryBrowseButton.Click += async (_, _) =>
            {
                var picker = new FolderPicker
                {
                    SuggestedStartLocation = PickerLocationId.DocumentsLibrary
                };
                _initializePickerWindow(picker);
                picker.FileTypeFilter.Add("*");

                var folder = await picker.PickSingleFolderAsync();
                if (folder != null)
                {
                    workingDirectoryBox.Text = folder.Path;
                }
            };
            var workingDirectoryRow = CreatePickerRow(workingDirectoryBox, workingDirectoryBrowseButton);
            var targetDirectoryLabel = CreateLabel(_getString("AgentMcpTargetDirectoryLabel", "서버 대상 폴더 (선택)"));
            var targetDirectoryBox = CreateTextBox(_getString("AgentMcpTargetDirectoryPlaceholder", "memory, filesystem 서버 등이 사용할 폴더"));
            targetDirectoryBox.Text = initial.TargetDirectory;
            var targetDirectoryBrowseButton = CreateBrowseButton();
            targetDirectoryBrowseButton.Click += async (_, _) =>
            {
                var picker = new FolderPicker
                {
                    SuggestedStartLocation = PickerLocationId.DocumentsLibrary
                };
                _initializePickerWindow(picker);
                picker.FileTypeFilter.Add("*");

                var folder = await picker.PickSingleFolderAsync();
                if (folder != null)
                {
                    targetDirectoryBox.Text = folder.Path;
                }
            };
            var targetDirectoryRow = CreatePickerRow(targetDirectoryBox, targetDirectoryBrowseButton);
            var environmentLabel = CreateLabel(_getString("AgentMcpEnvironmentLabel", "환경 변수 (JSON 객체, 선택)"));
            var environmentBox = CreateJsonTextBox(_getString("AgentMcpEnvironmentPlaceholder", "{\"KEY\": \"value\"}"));
            environmentBox.Text = initial.EnvironmentJson;
            var stdioInfo = CreateInfoText(_getString(
                "AgentMcpStdioInfo",
                "명령 칸에 전체 명령줄을 입력했다면 서버 인수는 []로 두세요. cwd는 프로세스 실행 위치입니다. 대상 폴더는 memory 서버에서 memory.jsonl 경로로, 그 외 서버에서는 마지막 위치 인수로 전달됩니다."));
            var authTypeBox = CreateAuthTypeComboBox(initial.AuthType);
            var authTypeLabel = CreateLabel(_getString("AgentMcpAuthTypeLabel", "인증 방식"));
            var headerNameLabel = CreateLabel(_getString("AgentMcpHeaderNameLabel", "API Key Header 이름"));
            var headerNameBox = CreateTextBox(_getString("AgentMcpHeaderNamePlaceholder", "Authorization"));
            headerNameBox.Text = initial.HeaderName;
            var apiKeyLabel = CreateLabel(_getString("AgentMcpApiKeyLabel", "API Key"));
            var apiKeyBox = CreatePasswordBox(_getString("AgentMcpApiKeyPlaceholder", "API Key 입력..."));
            apiKeyBox.Password = initial.ApiKey;
            var oauthTokenLabel = CreateLabel(_getString("AgentMcpOAuthTokenLabel", "OAuth Access Token"));
            var oauthTokenBox = CreatePasswordBox(_getString("AgentMcpOAuthTokenPlaceholder", "OAuth Access Token 입력..."));
            oauthTokenBox.Password = initial.OAuthAccessToken;
            var oauthClientIdLabel = CreateLabel(_getString("AgentMcpOAuthClientIdLabel", "OAuth Client ID"));
            var oauthClientIdBox = CreateTextBox(_getString("AgentMcpOAuthClientIdPlaceholder", "OAuth Client ID 입력..."));
            oauthClientIdBox.Text = initial.OAuthClientId;
            var oauthClientSecretLabel = CreateLabel(_getString("AgentMcpOAuthClientSecretLabel", "OAuth Client Secret"));
            var oauthClientSecretBox = CreatePasswordBox(_getString("AgentMcpOAuthClientSecretPlaceholder", "OAuth Client Secret 입력..."));
            oauthClientSecretBox.Password = initial.OAuthClientSecret;
            var oauthAuthorizationEndpointLabel = CreateLabel(_getString("AgentMcpOAuthAuthorizationEndpointLabel", "Authorization URL"));
            var oauthAuthorizationEndpointBox = CreateTextBox(_getString("AgentMcpOAuthAuthorizationEndpointPlaceholder", "https://auth.example.com/oauth/authorize"));
            oauthAuthorizationEndpointBox.Text = initial.OAuthAuthorizationEndpoint;
            var oauthTokenEndpointLabel = CreateLabel(_getString("AgentMcpOAuthTokenEndpointLabel", "Token URL"));
            var oauthTokenEndpointBox = CreateTextBox(_getString("AgentMcpOAuthTokenEndpointPlaceholder", "https://auth.example.com/oauth/token"));
            oauthTokenEndpointBox.Text = initial.OAuthTokenEndpoint;
            var oauthScopesLabel = CreateLabel(_getString("AgentMcpOAuthScopesLabel", "OAuth Scope"));
            var oauthScopesBox = CreateTextBox(_getString("AgentMcpOAuthScopesPlaceholder", "scope1 scope2"));
            oauthScopesBox.Text = initial.OAuthScopes;
            var oauthManualSettingsPanel = new StackPanel { Spacing = 10 };
            oauthManualSettingsPanel.Children.Add(oauthClientIdLabel);
            oauthManualSettingsPanel.Children.Add(oauthClientIdBox);
            oauthManualSettingsPanel.Children.Add(oauthClientSecretLabel);
            oauthManualSettingsPanel.Children.Add(oauthClientSecretBox);
            oauthManualSettingsPanel.Children.Add(oauthAuthorizationEndpointLabel);
            oauthManualSettingsPanel.Children.Add(oauthAuthorizationEndpointBox);
            oauthManualSettingsPanel.Children.Add(oauthTokenEndpointLabel);
            oauthManualSettingsPanel.Children.Add(oauthTokenEndpointBox);
            oauthManualSettingsPanel.Children.Add(oauthScopesLabel);
            oauthManualSettingsPanel.Children.Add(oauthScopesBox);
            bool oauthManualSettingsExpanded = false;
            var oauthManualSettingsButton = new Button
            {
                Content = _getString("AgentMcpOAuthManualSettingsButton", "수동 OAuth 설정"),
                HorizontalAlignment = HorizontalAlignment.Left,
                Height = 32
            };

            void UpdateFieldVisibility()
            {
                bool isStdio = GetSelectedTransport(transportBox).Equals(AgentMcpTransportTypes.Stdio, StringComparison.OrdinalIgnoreCase);
                SetVisible(endpointLabel, !isStdio);
                SetVisible(endpointBox, !isStdio);
                SetVisible(statelessCheckBox, !isStdio);
                SetVisible(statelessInfo, !isStdio);
                SetVisible(commandLabel, isStdio);
                SetVisible(commandBox, isStdio);
                SetVisible(argumentsLabel, isStdio);
                SetVisible(argumentsBox, isStdio);
                SetVisible(workingDirectoryLabel, isStdio);
                SetVisible(workingDirectoryRow, isStdio);
                SetVisible(targetDirectoryLabel, isStdio);
                SetVisible(targetDirectoryRow, isStdio);
                SetVisible(environmentLabel, isStdio);
                SetVisible(environmentBox, isStdio);
                SetVisible(stdioInfo, isStdio);
                SetVisible(authTypeLabel, !isStdio);
                SetVisible(authTypeBox, !isStdio);
                UpdateAuthFieldVisibility(
                authTypeBox,
                !isStdio,
                headerNameLabel,
                headerNameBox,
                apiKeyLabel,
                apiKeyBox,
                oauthTokenLabel,
                oauthTokenBox,
                oauthClientIdLabel,
                oauthClientIdBox,
                oauthClientSecretLabel,
                oauthClientSecretBox,
                oauthAuthorizationEndpointLabel,
                oauthAuthorizationEndpointBox,
                oauthTokenEndpointLabel,
                oauthTokenEndpointBox,
                oauthScopesLabel,
                oauthScopesBox,
                oauthManualSettingsButton,
                oauthManualSettingsPanel,
                oauthManualSettingsExpanded);
            }

            oauthManualSettingsButton.Click += (_, _) =>
            {
                oauthManualSettingsExpanded = !oauthManualSettingsExpanded;
                oauthManualSettingsButton.Content = _getString(
                    oauthManualSettingsExpanded
                        ? "AgentMcpOAuthManualSettingsHideButton"
                        : "AgentMcpOAuthManualSettingsButton",
                    oauthManualSettingsExpanded ? "수동 OAuth 설정 숨기기" : "수동 OAuth 설정");
                UpdateFieldVisibility();
            };

            transportBox.SelectionChanged += (_, _) => UpdateFieldVisibility();
            authTypeBox.SelectionChanged += (_, _) => UpdateFieldVisibility();
            UpdateFieldVisibility();

            var stack = new StackPanel
            {
                Spacing = 10,
                Width = 420,
                Margin = new Thickness(0, 0, 16, 0)
            };
            var standardPasteButton = new Button
            {
                Content = _getString("AgentMcpStandardPasteButton", "표준양식 붙여넣기"),
                HorizontalAlignment = HorizontalAlignment.Left,
                Visibility = allowStandardPaste ? Visibility.Visible : Visibility.Collapsed
            };
            var standardJsonBox = CreateJsonTextBox(_getString("AgentMcpStandardPastePlaceholder", "mcpServers가 포함된 JSON 설정을 붙여넣으세요."));
            standardJsonBox.MinHeight = 120;
            standardJsonBox.MaxHeight = 180;
            var standardServerBox = new ComboBox
            {
                Header = _getString("AgentMcpStandardPasteServerLabel", "입력할 서버 선택"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Visibility = Visibility.Collapsed
            };
            var standardPasteStatus = CreateInfoText(_getString(
                "AgentMcpStandardPasteInfo",
                "JSON 설정을 붙여넣고 적용을 누르면 아래 항목이 자동 입력됩니다."));
            var standardApplyButton = new Button
            {
                Content = _getString("AgentMcpStandardPasteApplyButton", "적용"),
                IsEnabled = false
            };
            var standardCancelButton = new Button
            {
                Content = _getString("AgentPresetSaveCancelButton", "취소")
            };
            var standardPasteActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            standardPasteActions.Children.Add(standardApplyButton);
            standardPasteActions.Children.Add(standardCancelButton);
            var standardPastePanel = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
            standardPastePanel.Children.Add(standardJsonBox);
            standardPastePanel.Children.Add(standardServerBox);
            standardPastePanel.Children.Add(standardPasteStatus);
            standardPastePanel.Children.Add(standardPasteActions);
            stack.Children.Add(standardPasteButton);
            stack.Children.Add(standardPastePanel);
            stack.Children.Add(CreateLabel(_getString("AgentMcpNameLabel", "MCP 이름")));
            stack.Children.Add(nameBox);
            stack.Children.Add(descriptionBox);
            stack.Children.Add(CreateLabel(_getString("AgentMcpTransportLabel", "연결 방식")));
            stack.Children.Add(transportBox);
            stack.Children.Add(endpointLabel);
            stack.Children.Add(endpointBox);
            stack.Children.Add(statelessCheckBox);
            stack.Children.Add(statelessInfo);
            stack.Children.Add(commandLabel);
            stack.Children.Add(commandBox);
            stack.Children.Add(argumentsLabel);
            stack.Children.Add(argumentsBox);
            stack.Children.Add(workingDirectoryLabel);
            stack.Children.Add(workingDirectoryRow);
            stack.Children.Add(targetDirectoryLabel);
            stack.Children.Add(targetDirectoryRow);
            stack.Children.Add(environmentLabel);
            stack.Children.Add(environmentBox);
            stack.Children.Add(stdioInfo);
            stack.Children.Add(authTypeLabel);
            stack.Children.Add(authTypeBox);
            stack.Children.Add(headerNameLabel);
            stack.Children.Add(headerNameBox);
            stack.Children.Add(apiKeyLabel);
            stack.Children.Add(apiKeyBox);
            stack.Children.Add(oauthTokenLabel);
            stack.Children.Add(oauthTokenBox);
            stack.Children.Add(oauthManualSettingsButton);
            stack.Children.Add(oauthManualSettingsPanel);
            stack.Children.Add(CreateInfoText(_getString("AgentMcpCredentialInfo", "API Key, OAuth Client Secret, OAuth 토큰, stdio 환경 변수는 설정 파일에 저장하지 않고 Windows 자격 증명 관리자에 저장합니다.")));

            double availableHeight = _agentPane.XamlRoot?.Size.Height ?? 720;
            double contentHeight = Math.Clamp(availableHeight - 360, 280, 460);
            var scrollViewer = new ScrollViewer
            {
                Content = stack,
                Height = contentHeight,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollMode = ScrollMode.Auto
            };

            var dialog = new ContentDialog
            {
                Title = title,
                Content = scrollViewer,
                PrimaryButtonText = primaryButtonText,
                CloseButtonText = _getString("AgentPresetSaveCancelButton", "취소"),
                DefaultButton = ContentDialogButton.None,
                XamlRoot = _agentPane.XamlRoot,
                RequestedTheme = _agentPane.ActualTheme
            };

            standardPasteButton.Click += (_, _) =>
            {
                standardPastePanel.Visibility = Visibility.Visible;
                dialog.IsPrimaryButtonEnabled = false;
                standardJsonBox.Focus(FocusState.Programmatic);
            };

            void CloseStandardPaste()
            {
                standardPastePanel.Visibility = Visibility.Collapsed;
                standardJsonBox.Text = string.Empty;
                dialog.IsPrimaryButtonEnabled = true;
                standardPasteButton.Focus(FocusState.Programmatic);
            }

            standardCancelButton.Click += (_, _) => CloseStandardPaste();
            standardApplyButton.Click += (_, _) =>
            {
                if (standardServerBox.SelectedItem is not ComboBoxItem { Tag: AgentMcpServer server })
                {
                    return;
                }

                nameBox.Text = server.Name;
                descriptionBox.Text = server.Description;
                transportBox.SelectedItem = transportBox.Items.OfType<ComboBoxItem>()
                    .First(item => string.Equals(item.Tag as string, server.Transport, StringComparison.OrdinalIgnoreCase));
                endpointBox.Text = server.Endpoint;
                statelessCheckBox.IsChecked = server.Stateless;
                commandBox.Text = server.Command;
                argumentsBox.Text = JsonSerializer.Serialize(server.Arguments);
                workingDirectoryBox.Text = server.WorkingDirectory;
                targetDirectoryBox.Text = server.TargetDirectory;
                environmentBox.Text = JsonSerializer.Serialize(server.Environment);
                var header = server.Headers.FirstOrDefault();
                authTypeBox.SelectedItem = authTypeBox.Items.OfType<ComboBoxItem>()
                    .First(item => string.Equals(item.Tag as string,
                        server.Headers.Count > 0 ? AuthTypeApiKey : AuthTypeNone, StringComparison.OrdinalIgnoreCase));
                headerNameBox.Text = header.Key ?? string.Empty;
                apiKeyBox.Password = header.Value ?? string.Empty;
                oauthTokenBox.Password = string.Empty;
                oauthClientIdBox.Text = string.Empty;
                oauthClientSecretBox.Password = string.Empty;
                oauthAuthorizationEndpointBox.Text = string.Empty;
                oauthTokenEndpointBox.Text = string.Empty;
                oauthScopesBox.Text = string.Empty;
                UpdateFieldVisibility();
                CloseStandardPaste();
            };
            standardJsonBox.TextChanged += (_, _) =>
            {
                standardServerBox.Items.Clear();
                standardServerBox.Visibility = Visibility.Collapsed;
                standardApplyButton.IsEnabled = false;
                if (string.IsNullOrWhiteSpace(standardJsonBox.Text))
                {
                    standardPasteStatus.Text = _getString("AgentMcpStandardPasteInfo", "JSON 설정을 붙여넣고 적용을 누르면 아래 항목이 자동 입력됩니다.");
                    return;
                }

                try
                {
                    List<AgentMcpServer> servers = AgentMcpConfigurationService.DeserializeStandardServers(standardJsonBox.Text);
                    foreach (AgentMcpServer server in servers)
                    {
                        standardServerBox.Items.Add(new ComboBoxItem { Content = server.Name, Tag = server });
                    }
                    standardServerBox.Visibility = servers.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
                    standardServerBox.SelectedIndex = 0;
                    standardApplyButton.IsEnabled = true;
                    standardPasteStatus.Text = _getString("AgentMcpStandardPasteInfo", "JSON 설정을 붙여넣고 적용을 누르면 아래 항목이 자동 입력됩니다.");
                }
                catch (JsonException)
                {
                    standardPasteStatus.Text = _getString("AgentMcpStandardPasteInvalid", "올바른 mcpServers JSON을 입력해주세요. 서버에는 command 또는 HTTP URL이 필요하며, args는 문자열 배열, env와 headers는 문자열 값의 객체여야 합니다.");
                }
                catch (NotSupportedException)
                {
                    standardPasteStatus.Text = _getString("AgentMcpStandardPasteHeadersUnsupported", "이 입력창은 인증 헤더 1개까지 지원합니다. 여러 헤더가 필요한 설정은 MCP 가져오기를 사용해주세요.");
                }
            };

            var result = await ShowDialogAsync(dialog);
            if (result != ContentDialogResult.Primary)
            {
                return null;
            }

            return new AgentMcpDialogInput
            {
                Name = nameBox.Text?.Trim() ?? string.Empty,
                Description = descriptionBox.Text.Trim(),
                Transport = GetSelectedTransport(transportBox),
                Stateless = statelessCheckBox.IsChecked == true,
                Endpoint = endpointBox.Text?.Trim() ?? string.Empty,
                Command = commandBox.Text?.Trim() ?? string.Empty,
                ArgumentsJson = argumentsBox.Text?.Trim() ?? "[]",
                WorkingDirectory = workingDirectoryBox.Text?.Trim() ?? string.Empty,
                TargetDirectory = targetDirectoryBox.Text?.Trim() ?? string.Empty,
                EnvironmentJson = environmentBox.Text?.Trim() ?? "{}",
                AuthType = GetSelectedAuthType(authTypeBox),
                HeaderName = headerNameBox.Text,
                ApiKey = apiKeyBox.Password,
                OAuthAccessToken = oauthTokenBox.Password,
                OAuthClientId = oauthClientIdBox.Text,
                OAuthClientSecret = oauthClientSecretBox.Password,
                OAuthAuthorizationEndpoint = oauthAuthorizationEndpointBox.Text,
                OAuthTokenEndpoint = oauthTokenEndpointBox.Text,
                OAuthScopes = oauthScopesBox.Text
            };
        }

        private ComboBox CreateTransportComboBox(string selectedTransport)
        {
            var comboBox = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Height = 32
            };
            comboBox.Items.Add(CreateTransportItem(AgentMcpTransportTypes.Http, _getString("AgentMcpTransportHttp", "HTTP / SSE")));
            comboBox.Items.Add(CreateTransportItem(AgentMcpTransportTypes.Stdio, _getString("AgentMcpTransportStdio", "stdio (로컬 프로세스)")));

            selectedTransport = AgentMcpTransportTypes.Normalize(selectedTransport, null);
            comboBox.SelectedItem = comboBox.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => string.Equals(item.Tag as string, selectedTransport, StringComparison.OrdinalIgnoreCase));
            comboBox.SelectedIndex = comboBox.SelectedIndex < 0 ? 0 : comboBox.SelectedIndex;
            return comboBox;
        }

        private static ComboBoxItem CreateTransportItem(string transport, string label)
        {
            return new ComboBoxItem { Tag = transport, Content = label };
        }

        private static string GetSelectedTransport(ComboBox comboBox)
        {
            return comboBox.SelectedItem is ComboBoxItem item && item.Tag is string transport
                ? transport
                : AgentMcpTransportTypes.Http;
        }

        private ComboBox CreateAuthTypeComboBox(string selectedAuthType)
        {
            var comboBox = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Height = 32
            };
            comboBox.Items.Add(CreateAuthTypeItem(AuthTypeNone, _getString("AgentMcpAuthTypeNone", "없음")));
            comboBox.Items.Add(CreateAuthTypeItem(AuthTypeApiKey, _getString("AgentMcpAuthTypeApiKey", "API Key Header")));
            comboBox.Items.Add(CreateAuthTypeItem(AuthTypeOAuthBearer, _getString("AgentMcpAuthTypeOAuthBearer", "OAuth Access Token")));
            comboBox.Items.Add(CreateAuthTypeItem(AuthTypeOAuthAuthorizationCode, _getString("AgentMcpAuthTypeOAuthBrowser", "OAuth 브라우저 로그인")));

            selectedAuthType = NormalizeAuthType(selectedAuthType, null);
            foreach (var item in comboBox.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(item.Tag as string, selectedAuthType, StringComparison.OrdinalIgnoreCase))
                {
                    comboBox.SelectedItem = item;
                    break;
                }
            }

            comboBox.SelectedIndex = comboBox.SelectedIndex < 0 ? 0 : comboBox.SelectedIndex;
            return comboBox;
        }

        private static ComboBoxItem CreateAuthTypeItem(string authType, string label)
        {
            return new ComboBoxItem
            {
                Tag = authType,
                Content = label
            };
        }

        private static string GetSelectedAuthType(ComboBox comboBox)
        {
            return comboBox.SelectedItem is ComboBoxItem item && item.Tag is string authType
                ? authType
                : AuthTypeNone;
        }

        private static void UpdateAuthFieldVisibility(
            ComboBox authTypeBox,
            bool authEnabled,
            TextBlock headerNameLabel,
            TextBox headerNameBox,
            TextBlock apiKeyLabel,
            PasswordBox apiKeyBox,
            TextBlock oauthTokenLabel,
            PasswordBox oauthTokenBox,
            TextBlock oauthClientIdLabel,
            TextBox oauthClientIdBox,
            TextBlock oauthClientSecretLabel,
            PasswordBox oauthClientSecretBox,
            TextBlock oauthAuthorizationEndpointLabel,
            TextBox oauthAuthorizationEndpointBox,
            TextBlock oauthTokenEndpointLabel,
            TextBox oauthTokenEndpointBox,
            TextBlock oauthScopesLabel,
            TextBox oauthScopesBox,
            Button oauthManualSettingsButton,
            StackPanel oauthManualSettingsPanel,
            bool oauthManualSettingsExpanded)
        {
            string authType = GetSelectedAuthType(authTypeBox);
            bool showApiKey = authEnabled && authType.Equals(AuthTypeApiKey, StringComparison.OrdinalIgnoreCase);
            bool showBearer = authEnabled && authType.Equals(AuthTypeOAuthBearer, StringComparison.OrdinalIgnoreCase);
            bool showBrowserOAuth = authEnabled && authType.Equals(AuthTypeOAuthAuthorizationCode, StringComparison.OrdinalIgnoreCase);
            bool showManualOAuth = showBrowserOAuth && oauthManualSettingsExpanded;

            SetVisible(headerNameLabel, showApiKey);
            SetVisible(headerNameBox, showApiKey);
            SetVisible(apiKeyLabel, showApiKey);
            SetVisible(apiKeyBox, showApiKey);
            SetVisible(oauthTokenLabel, showBearer);
            SetVisible(oauthTokenBox, showBearer);
            SetVisible(oauthManualSettingsButton, showBrowserOAuth);
            SetVisible(oauthManualSettingsPanel, showManualOAuth);
            SetVisible(oauthClientIdLabel, showManualOAuth);
            SetVisible(oauthClientIdBox, showManualOAuth);
            SetVisible(oauthClientSecretLabel, showManualOAuth);
            SetVisible(oauthClientSecretBox, showManualOAuth);
            SetVisible(oauthAuthorizationEndpointLabel, showManualOAuth);
            SetVisible(oauthAuthorizationEndpointBox, showManualOAuth);
            SetVisible(oauthTokenEndpointLabel, showManualOAuth);
            SetVisible(oauthTokenEndpointBox, showManualOAuth);
            SetVisible(oauthScopesLabel, showManualOAuth);
            SetVisible(oauthScopesBox, showManualOAuth);
        }

        private static void SetVisible(UIElement element, bool isVisible)
        {
            element.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
        }

        private static TextBlock CreateLabel(string text)
        {
            return new TextBlock
            {
                Text = text
            };
        }

        private static TextBox CreateTextBox(string placeholder)
        {
            return new TextBox
            {
                PlaceholderText = placeholder,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Height = 32,
                IsSpellCheckEnabled = false,
                IsTextPredictionEnabled = false,
                FontFamily = new FontFamily("Segoe UI, Malgun Gothic"),
                VerticalContentAlignment = VerticalAlignment.Center
            };
        }

        private static TextBox CreateJsonTextBox(string placeholder)
        {
            return new TextBox
            {
                PlaceholderText = placeholder,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                MinHeight = 56,
                MaxHeight = 110,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                IsSpellCheckEnabled = false,
                IsTextPredictionEnabled = false,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                VerticalContentAlignment = VerticalAlignment.Top
            };
        }

        private Button CreateBrowseButton()
        {
            var button = new Button
            {
                Content = new FontIcon { Glyph = "\uE8B7", FontSize = 12 },
                Width = 34,
                Height = 32,
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Right
            };
            ToolTipService.SetToolTip(button, _getString("AgentMcpComfyUiBrowseButton", "찾아보기"));
            return button;
        }

        private Button CreateExplorerButton(TextBox pathBox)
        {
            var button = new Button
            {
                Content = new FontIcon { Glyph = "\uE8DA", FontSize = 12 },
                Width = 34,
                Height = 32,
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Right
            };
            ToolTipService.SetToolTip(button, _getString("AgentMcpComfyUiOpenFolderTooltip", "Windows 탐색기에서 열기"));
            button.Click += (_, _) =>
            {
                string path = pathBox.Text?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(path) || !System.IO.Directory.Exists(path))
                {
                    return;
                }

                try
                {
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
                    System.Diagnostics.Debug.WriteLine($"Failed to open directory: {ex.Message}");
                }
            };
            return button;
        }

        private static Grid CreatePickerRow(TextBox pathBox, Button browseButton, Button? actionButton = null)
        {
            var grid = new Grid { ColumnSpacing = 6 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            if (actionButton != null)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            }
            Grid.SetColumn(pathBox, 0);
            Grid.SetColumn(browseButton, 1);
            grid.Children.Add(pathBox);
            grid.Children.Add(browseButton);
            if (actionButton != null)
            {
                Grid.SetColumn(actionButton, 2);
                grid.Children.Add(actionButton);
            }
            return grid;
        }

        private static PasswordBox CreatePasswordBox(string placeholder)
        {
            return new PasswordBox
            {
                PlaceholderText = placeholder,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Height = 32,
                FontFamily = new FontFamily("Segoe UI, Malgun Gothic"),
                VerticalContentAlignment = VerticalAlignment.Center
            };
        }

        private TextBlock CreateInfoText(string text)
        {
            return new TextBlock
            {
                Text = text,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Foreground = CreateSecondaryTextBrush()
            };
        }

        private Brush CreateSecondaryTextBrush()
        {
            bool isLightTheme = _agentPane.ActualTheme == ElementTheme.Light ||
                (_agentPane.ActualTheme == ElementTheme.Default &&
                    Application.Current.RequestedTheme == ApplicationTheme.Light);

            return new SolidColorBrush(isLightTheme
                ? Windows.UI.Color.FromArgb(255, 75, 85, 99)
                : Windows.UI.Color.FromArgb(255, 229, 231, 235));
        }

        private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
        {
            _beforeDialog?.Invoke();
            try
            {
                return await dialog.ShowAsync();
            }
            finally
            {
                _afterDialog?.Invoke();
            }
        }
    }
}
