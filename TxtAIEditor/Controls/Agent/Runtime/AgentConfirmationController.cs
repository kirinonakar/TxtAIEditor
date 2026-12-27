using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TxtAIEditor.Core.Interfaces;
using TxtAIEditor.Core.Models;
using TxtAIEditor.Core.Services;
using TxtAIEditor.Core.Services.LLM;

namespace TxtAIEditor.Controls
{
    internal sealed class AgentConfirmationController
    {
        private readonly ISettingsService _settingsService;
        private readonly ILLMService _llmService;
        private readonly AgentPane _agentPane;
        private readonly AgentFileToolService _fileTools;
        private readonly Func<string, bool> _isGitRepoProvider;
        private readonly Func<Func<Task<bool>>, Task<bool>> _runOnUIThreadAsync;
        private readonly Action<string, AgentRunContext?> _appendActivity;
        private readonly Func<string, string, string> _getString;
        private readonly Func<AgentRunContext?> _activeRunContextProvider;
        private readonly Action<bool> _approvalPendingChanged;
        private readonly SemaphoreSlim _approvalGate = new(1, 1);
        private enum Approval { Cancel, Allow, AllowForSession }
        private sealed record CommandRequest(string[] Names, AgentRunContext Context)
        {
            internal bool CanReuse { get; init; } = true;
            internal bool IsAllowed => CanReuse && Names.Length > 0 && Context.PowerShellCommands is { } commands &&
                Array.TrueForAll(Names, commands.ContainsKey);
            internal string PendingNames => string.Join(", ", Array.FindAll(Names,
                name => Context.PowerShellCommands?.ContainsKey(name) != true));
        }
        private sealed record ExternalReadRequest(string Path, string? Folder, AgentExternalReadPermissions? Permissions,
            bool RememberPath = true)
        {
            internal bool IsAllowed => Permissions?.Allows(Path, RememberPath) == true;
        }
        private TaskCompletionSource<Approval>? _diffApprovalTcs;
        private string? _approvalSessionId;
        private CancellationTokenSource? _powerShellReviewCts;

        public AgentConfirmationController(
            ISettingsService settingsService,
            ILLMService llmService,
            AgentPane agentPane,
            AgentFileToolService fileTools,
            Func<string, bool> isGitRepoProvider,
            Func<Func<Task<bool>>, Task<bool>> runOnUIThreadAsync,
            Action<string, AgentRunContext?> appendActivity,
            Func<string, string, string> getString,
            Func<AgentRunContext?> activeRunContextProvider,
            Action<bool> approvalPendingChanged)
        {
            _settingsService = settingsService;
            _llmService = llmService;
            _agentPane = agentPane;
            _fileTools = fileTools;
            _isGitRepoProvider = isGitRepoProvider;
            _runOnUIThreadAsync = runOnUIThreadAsync;
            _appendActivity = appendActivity;
            _getString = getString;
            _activeRunContextProvider = activeRunContextProvider;
            _approvalPendingChanged = approvalPendingChanged;
        }

        public void ApprovePending()
        {
            _diffApprovalTcs?.TrySetResult(Approval.Allow);
        }

        public void ApproveForSession() => _diffApprovalTcs?.TrySetResult(Approval.AllowForSession);

        public void CancelPending(string? sessionId = null)
        {
            if (sessionId == null || string.Equals(sessionId, _approvalSessionId, StringComparison.Ordinal))
                _diffApprovalTcs?.TrySetResult(Approval.Cancel);
        }

        private async Task<bool> WaitForApprovalAsync(Action show, string? sessionId, CancellationToken cancellationToken,
            ExternalReadRequest? externalRead = null, AgentToolLeaseSuspension? leaseSuspension = null,
            CommandRequest? commandRequest = null)
        {
            // The prompt can stay open indefinitely; the workspace/file lease must not stay
            // held while waiting, or tool calls from other sessions block on the gate.
            leaseSuspension?.Suspend();
            bool approved = false;
            try
            {
                await _approvalGate.WaitAsync(cancellationToken);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (externalRead?.IsAllowed == true || commandRequest?.IsAllowed == true)
                    {
                        approved = true;
                        return true;
                    }

                    var approval = new TaskCompletionSource<Approval>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _approvalSessionId = sessionId;
                    _diffApprovalTcs = approval;
                    try
                    {
                        using var registration = cancellationToken.Register(() => approval.TrySetCanceled(cancellationToken));
                        _approvalPendingChanged(true);
                        show();
                        Approval decision = await approval.Task;
                        cancellationToken.ThrowIfCancellationRequested();
                        if (decision == Approval.AllowForSession)
                        {
                            if (commandRequest?.Context.PowerShellCommands is { } commands)
                            {
                                foreach (string name in commandRequest.Names) commands.TryAdd(name, 0);
                            }
                            else if (externalRead is { Folder: { } folder, Permissions: { } permissions })
                                permissions.AllowFolder(folder);
                            else return false;
                            approved = true;
                        }
                        else if (decision == Approval.Allow)
                        {
                            if (externalRead is { RememberPath: true })
                                externalRead.Permissions?.AllowPath(externalRead.Path);
                            approved = true;
                        }
                        return approved;
                    }
                    finally
                    {
                        _diffApprovalTcs = null;
                        _approvalSessionId = null;
                        _approvalPendingChanged(false);
                        CancelPowerShellReview();
                        _agentPane.HideDiffConfirm();
                    }
                }
                finally
                {
                    _approvalGate.Release();
                }
            }
            finally
            {
                if (approved && leaseSuspension != null)
                {
                    await leaseSuspension.ResumeAsync();
                }
            }
        }

        public async Task<bool> ConfirmFileEditAsync(AgentFileEditPreview preview)
        {
            var context = _activeRunContextProvider();
            AgentToolLeaseSuspension? leaseSuspension = AgentToolLeaseSuspension.Current;
            CancellationToken cancellationToken = context?.Cancellation?.Token ?? CancellationToken.None;
            cancellationToken.ThrowIfCancellationRequested();
            string displayPath = preview.RelativePath;
            await _runOnUIThreadAsync(() =>
            {
                displayPath = _fileTools.GetDisplayPath(preview.FullPath, preview.RelativePath);
                preview.DisplayPath = displayPath;
                return Task.FromResult(true);
            });
            var settings = _settingsService.CurrentSettings;
            string root = _fileTools.WorkspaceRoot;
            if (settings.LlmAgentAutoApproveGitEdits && await Task.Run(() => _isGitRepoProvider(root)))
            {
                _appendActivity(string.Format(
                    _getString("AgentActivityDiffAppliedFormat", "변경 적용 승인: {0}"),
                    displayPath), context);
                return true;
            }

            _appendActivity(string.Format(
                _getString("AgentActivityDiffReviewFormat", "파일 변경 승인 대기 중: {0}"),
                displayPath), context);

            return await _runOnUIThreadAsync(async () =>
            {
                string titleKey = preview.ActionName switch
                {
                    "create_file" => "AgentCreateDialogTitle",
                    _ => "AgentEditDialogTitle"
                };

                string defaultTitle = preview.ActionName switch
                {
                    "create_file" => "Agent 파일 생성 확인: {0}",
                    _ => "Agent 파일 수정 확인: {0}"
                };

                string summaryText = preview.IsNewFile
                    ? string.Format(_getString("AgentCreateSummaryFormat", "파일을 생성하시겠습니까? 경로: {0}"), displayPath)
                    : string.Format(_getString("AgentEditSummaryFormat", "파일을 수정하시겠습니까? 경로: {0}"), displayPath);

                string headerText = string.Format(
                    _getString(titleKey, defaultTitle),
                    Path.GetFileName(preview.RelativePath));

                bool approved = await WaitForApprovalAsync(
                    () => _agentPane.ShowDiffConfirm(headerText, summaryText), context?.SessionId, cancellationToken,
                    leaseSuspension: leaseSuspension);

                _appendActivity(approved
                    ? string.Format(_getString("AgentActivityDiffAppliedFormat", "변경 적용 승인: {0}"), displayPath)
                    : string.Format(_getString("AgentActivityDiffCancelledFormat", "변경 적용 취소: {0}"), displayPath), context);

                return approved;
            });
        }

        public async Task<bool> ConfirmExternalReadAsync(string fullPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AgentToolLeaseSuspension? leaseSuspension = AgentToolLeaseSuspension.Current;
            if (_settingsService.CurrentSettings.LlmAgentAutoApproveExternalReads)
            {
                return true;
            }

            var context = _activeRunContextProvider();
            var permissions = context?.ExternalReads;
            if (permissions?.Allows(fullPath) == true)
            {
                return true;
            }

            string? folder = permissions == null ? null : AgentExternalReadPermissions.FolderFor(fullPath);
            var request = new ExternalReadRequest(fullPath, folder, permissions);
            return await _runOnUIThreadAsync(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_agentPane.XamlRoot == null && _agentPane.ChatApproval.XamlRoot == null)
                {
                    return Task.FromResult(false);
                }

                return WaitForApprovalAsync(() =>
                {
                    string header = _getString("AgentExternalReadTitle", "작업 공간 밖 읽기 허가");
                    string description = string.Format(
                        _getString("AgentExternalReadDescriptionFormat", "작업 공간 밖의 이 파일 또는 폴더(하위 파일 포함)를 에이전트가 읽도록 허용하시겠습니까? 이 세션에서는 같은 경로를 다시 묻지 않습니다.\n\n{0}"),
                        fullPath);
                    string approveText = _getString("AgentExternalReadAllowSession", "이 경로만 허용");
                    _agentPane.ShowExternalReadConfirm(header, description, approveText, FolderButtonText(folder));
                }, context?.SessionId, cancellationToken, externalRead: request, leaseSuspension: leaseSuspension);
            }).ConfigureAwait(false);
        }

        private string? FolderButtonText(string? folder) => folder == null ? null : string.Format(
            _getString("AgentExternalReadAllowFolderFormat", "현재 세션에서 이 폴더와 하위 폴더 읽기 허용\n{0}"), folder);

        public async Task<bool> ConfirmShellLaunchAsync(string target, string arguments, CancellationToken toolToken)
        {
            var context = _activeRunContextProvider();
            var lease = AgentToolLeaseSuspension.Current;
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(
                toolToken, context?.Cancellation?.Token ?? CancellationToken.None);
            string details = string.IsNullOrEmpty(arguments) ? target : $"{target}\n{arguments}";
            // Computer Use always requires a one-time decision, independent of PowerShell auto-approval.
            return await _runOnUIThreadAsync(() => WaitForApprovalAsync(
                () => _agentPane.ShowPowerShellConfirm(
                    _getString("AgentShellLaunchTitle", "Computer Use에서 셸 실행을 허용할까요?"),
                    _getString("AgentShellLaunchDescription", "아래 동작으로 셸이 열리거나 명령이 실행될 수 있습니다. 이번 동작만 승인합니다."),
                    details, [], null, allowReview: false),
                context?.SessionId, lifetime.Token, leaseSuspension: lease));
        }

        public async Task<PowerShellApproval> ConfirmPowerShellAsync(string command, string workspaceRoot, CancellationToken toolToken)
        {
            var context = _activeRunContextProvider();
            AgentToolLeaseSuspension? leaseSuspension = AgentToolLeaseSuspension.Current;
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(
                toolToken, context?.Cancellation?.Token ?? CancellationToken.None);
            CancellationToken cancellationToken = lifetime.Token;
            cancellationToken.ThrowIfCancellationRequested();
            var settings = _settingsService.CurrentSettings;
            var (risks, sessionCommands, grantOnly) = await AgentPowerShellRisk.AnalyzeAsync(command, workspaceRoot, cancellationToken,
                settings.LlmAgentAutoApprovePowerShell);
            cancellationToken.ThrowIfCancellationRequested();
            var route = AgentPowerShellSafety.ChooseRoute(risks, command, workspaceRoot,
                settings.LlmAgentAutoApproveSafePowerShell, settings.LlmAgentAutoApprovePowerShell, out var native);
            if (route == PowerShellApprovalRoute.Safe)
            {
                return new(true, native);
            }

            // Verified external reads retain the narrower folder approval.
            ExternalReadRequest? externalRead = null;
            AgentPowerShellListing? listing = null;
            if (risks.Length == 0 && context?.ExternalReads is { } permissions)
            {
                if (AgentPowerShellSafety.ExternalReadPath(command, workspaceRoot, out var readNative) is { } readPath &&
                    AgentExternalReadPermissions.FolderFor(readPath) is { } folder)
                {
                    externalRead = new(readPath, folder, permissions, RememberPath: false);
                    native = readNative;
                }
                else
                {
                    listing = await AgentPowerShellListing.TryCreateAsync(command, workspaceRoot, cancellationToken);
                    if (listing != null)
                        externalRead = new(listing.Folder, listing.Folder, permissions, RememberPath: false);
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (externalRead?.IsAllowed == true) return new(true, native, externalRead.Path, listing);
            }

            bool canReuse = sessionCommands.Length > 0;
            string[] names = canReuse ? sessionCommands : grantOnly;
            CommandRequest? commandRequest = externalRead == null && names.Length > 0 && context?.PowerShellCommands != null
                ? new(names, context) { CanReuse = canReuse } : null;
            if (commandRequest?.IsAllowed == true)
            {
                _appendActivity(_getString("AgentActivityPowerShellApproved", "PowerShell 실행 승인됨"), context);
                return new(true, native);
            }

            string? reviewText = null;
            if (route == PowerShellApprovalRoute.Review)
            {
                _appendActivity(_getString("AgentPowerShellSafetyPending", "PowerShell 명령 AI 안전 검토 중"), context);
                string? verdict = null;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(60));
                try
                {
                    string response = await _llmService.ReviewPowerShellSafetyAsync(
                        CreateAutoReviewSettings(settings), command, workspaceRoot, timeout.Token).WaitAsync(timeout.Token);
                    timeout.Token.ThrowIfCancellationRequested();
                    verdict = response.Trim();
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    // A timeout or provider failure requires explicit user approval.
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (verdict == "SAFE" && _settingsService.CurrentSettings.LlmAgentAutoApprovePowerShell)
                {
                    _appendActivity(_getString("AgentActivityPowerShellApproved", "PowerShell 실행 승인됨"), context);
                    return new(true, native, externalRead?.Path, listing);
                }

                reviewText = verdict != null && verdict.StartsWith("REVIEW ", StringComparison.Ordinal)
                    ? verdict["REVIEW ".Length..].Trim()
                    : _getString("AgentPowerShellSafetyUnconfirmed", "AI가 명령의 안전성을 확인하지 못했습니다. 직접 검토해 주세요.");
            }

            _appendActivity(_getString("AgentActivityPowerShellConfirmationPending", "PowerShell 실행 승인 대기 중"), context);

            bool confirmed = await _runOnUIThreadAsync(async () =>
            {
                string headerText = route == PowerShellApprovalRoute.HighRisk
                    ? _getString("AgentPowerShellRiskHeader", "고위험 PowerShell 명령 실행 확인")
                    : _getString("AgentPowerShellConfirmHeader", "PowerShell 실행 확인");
                var reasons = Array.ConvertAll(risks, risk =>
                    (Reason: _getString("AgentPowerShellRisk" + risk.Kind, risk.Kind switch
                    {
                        PowerShellRiskKind.Delete => "데이터 삭제·이동 또는 덮어쓰기 위험",
                        PowerShellRiskKind.Disk => "디스크 또는 부팅 설정 변경 가능",
                        PowerShellRiskKind.Network => "네트워크 연결 또는 외부 데이터 전송 가능",
                        PowerShellRiskKind.Execution => "스크립트나 외부 코드 실행 가능",
                        PowerShellRiskKind.SystemChange => "시스템 설정·권한 또는 프로세스 변경 가능",
                        PowerShellRiskKind.SensitiveData => "인증 정보 또는 민감한 데이터에 접근 가능",
                        PowerShellRiskKind.Home => "사용자 홈 디렉터리 변수 참조",
                        PowerShellRiskKind.Write => "쓰기 대상이 작업 공간 밖이거나 안전성을 확인할 수 없음",
                        PowerShellRiskKind.Git => "Git 변경 사항이 사라지거나 저장소 상태가 바뀔 수 있음",
                        PowerShellRiskKind.Dynamic => "실행할 명령이나 인수를 확정할 수 없음",
                        _ => "명령 구문 또는 경로를 확인할 수 없어 직접 승인이 필요합니다."
                    }), Risk: risk));
                string summaryText = string.Format(
                    _getString("AgentPowerShellConfirmSummaryFormat", "아래 명령을 실행하시겠습니까?\n\n{0}"),
                    string.Empty).TrimEnd();

                bool approved = await WaitForApprovalAsync(
                    () =>
                    {
                        string? sessionText = FolderButtonText(externalRead?.Folder);
                        if (commandRequest?.PendingNames is { Length: > 0 } pending)
                        {
                            string format = commandRequest.CanReuse
                                ? _getString("AgentPowerShellAllowSessionFormat", "이 세션에서 {0} 명령 자동 승인 (모든 로컬 경로 및 인수)")
                                : _getString("AgentPowerShellRememberOnlyFormat", "이번 실행 승인 및 {0} 자동 승인 저장 (이 세션의 모든 로컬 경로 및 인수)\n이 스크립트는 다음에도 확인합니다.");
                            sessionText = string.Format(format, pending);
                        }
                        else if (commandRequest is { CanReuse: false })
                        {
                            summaryText = _getString("AgentPowerShellSessionReviewRequired",
                                "명령 키워드는 이미 승인했지만 이 스크립트에는 별도 확인이 필요한 구문이 있습니다.") + "\n" + summaryText;
                        }
                        _agentPane.ShowPowerShellConfirm(headerText, summaryText, command, reasons, sessionText);
                        if (reviewText != null)
                        {
                            _agentPane.ShowPowerShellReview(reviewText, false);
                        }
                    }, context?.SessionId, cancellationToken,
                    externalRead: externalRead, leaseSuspension: leaseSuspension, commandRequest: commandRequest);

                _appendActivity(approved
                    ? _getString("AgentActivityPowerShellApproved", "PowerShell 실행 승인됨")
                    : _getString("AgentActivityPowerShellCancelled", "PowerShell 실행 취소됨"), context);

                return approved;
            });
            return new(confirmed, native, externalRead?.Path, listing);
        }

        internal static EditorSettings CreateAutoReviewSettings(EditorSettings preferences)
        {
            var settings = AgentOpenSessionController.CloneSessionSettings(preferences);
            settings.LlmThinkingLevel = LlmThinkingLevelMapper.Normalize(preferences.LlmAutoReviewThinkingLevel);
            string provider = preferences.LlmAutoReviewProvider?.Trim() ?? string.Empty;
            bool providerChanged = provider.Length > 0 && !provider.Equals(settings.LlmProvider, StringComparison.OrdinalIgnoreCase);
            if (providerChanged)
            {
                settings.LlmProvider = provider;
                settings.LlmEndpoint = SettingsLlmModelCatalog.GetDefaultEndpoint(provider, preferences.LlmEndpointCustom);
                settings.LlmApiFormat = LlmRequestTuning.ApiFormatAuto;
            }
            string model = preferences.LlmAutoReviewModel?.Trim() ?? string.Empty;
            if (model.Length == 0 && providerChanged)
                model = SettingsLlmModelCatalog.GetModelForProviderChange(preferences, provider);
            if (model.Length > 0 || providerChanged) settings.LlmModel = model;
            if (providerChanged || !string.Equals(settings.LlmModel, preferences.LlmModel, StringComparison.OrdinalIgnoreCase))
                settings.LlmMaxContextLength = LlmRequestTuning.MaxContextLengthAuto;
            return settings;
        }

        public async Task ReviewPowerShellAsync(string command)
        {
            if (string.IsNullOrWhiteSpace(command))
            {
                return;
            }

            CancelPowerShellReview();
            var reviewCts = CancellationTokenSource.CreateLinkedTokenSource(
                _activeRunContextProvider()?.Cancellation?.Token ?? CancellationToken.None);
            _powerShellReviewCts = reviewCts;
            CancellationToken cancellationToken = reviewCts.Token;
            try
            {
                await RunOnUIThreadAsync(() => _agentPane.ShowPowerShellReview(
                    _getString("AgentPowerShellReviewPending", "리뷰 중..."), true));

                string review = await _llmService.ReviewPowerShellAsync(
                    CreateAutoReviewSettings(_settingsService.CurrentSettings), command, cancellationToken);
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                string reviewText = string.IsNullOrWhiteSpace(review)
                    ? _getString("AgentPowerShellReviewEmpty", "리뷰 결과가 없습니다.")
                    : review.Trim();
                await RunOnUIThreadAsync(() => _agentPane.ShowPowerShellReview(reviewText, false));
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                await RunOnUIThreadAsync(() => _agentPane.ShowPowerShellReview(
                    string.Format(_getString("AgentPowerShellReviewFailedFormat", "리뷰 실패: {0}"), ex.Message), false));
            }
            finally
            {
                if (ReferenceEquals(_powerShellReviewCts, reviewCts))
                {
                    _powerShellReviewCts = null;
                }
                reviewCts.Dispose();
            }
        }

        private Task RunOnUIThreadAsync(Action action)
        {
            return _runOnUIThreadAsync(() =>
            {
                action();
                return Task.FromResult(true);
            });
        }

        private void CancelPowerShellReview()
        {
            var reviewCts = _powerShellReviewCts;
            _powerShellReviewCts = null;
            reviewCts?.Cancel();
        }

        public async Task<bool> ConfirmPlanExecutionAsync(string planPath, CancellationToken cancellationToken = default)
        {
            AgentRunContext? context = _activeRunContextProvider();
            string? sessionId = context?.SessionId;
            AgentToolLeaseSuspension? leaseSuspension = AgentToolLeaseSuspension.Current;
            var settings = _settingsService.CurrentSettings;
            if (settings.LlmAgentAutoApprovePlanning)
            {
                _appendActivity(_getString("AgentActivityPlanApproved", "계획 실행 승인됨"), context);
                return true;
            }

            _appendActivity(_getString("AgentActivityPlanApprovalPending", "계획 실행 승인 대기 중"), context);

            return await _runOnUIThreadAsync(async () =>
            {
                string headerText = _getString("AgentPlanApprovalHeader", "계획 실행 승인");
                string summaryText = string.Format(
                    _getString(
                        "AgentPlanApprovalDescriptionFormat",
                        "열린 계획서를 검토, 수정, 저장한 뒤 승인하면 새 세션에서 계획을 실행합니다.\n\n계획서: {0}"),
                    planPath);

                bool approved = await WaitForApprovalAsync(
                    () => _agentPane.ShowDiffConfirm(headerText, summaryText), sessionId, cancellationToken,
                    leaseSuspension: leaseSuspension);

                _appendActivity(approved
                    ? _getString("AgentActivityPlanApproved", "계획 실행 승인됨")
                    : _getString("AgentActivityPlanCancelled", "계획 실행 취소됨"), context);

                return approved;
            });
        }
    }
}
