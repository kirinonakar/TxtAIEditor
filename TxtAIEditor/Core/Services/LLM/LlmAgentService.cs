using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TxtAIEditor.Core.Interfaces;
using TxtAIEditor.Core.Models;

namespace TxtAIEditor.Core.Services.LLM
{
    internal sealed class LlmAgentService
    {
        private readonly ISettingsService _settingsService;
        private readonly LlmRequestExecutor _requestExecutor;

        public LlmAgentService(
            ISettingsService settingsService,
            LlmRequestExecutor requestExecutor)
        {
            _settingsService = settingsService;
            _requestExecutor = requestExecutor;
        }

        public async Task<string> RunAgentAsync(string instruction, string workspaceContext, string selectedText, string mode, Func<string, Task>? onChunk = null, CancellationToken cancellationToken = default, IReadOnlyList<LlmMessageAttachment>? attachments = null, bool isPlanningMode = false, Func<string, Task>? onReasoning = null, IReadOnlyList<LlmTool>? tools = null, bool hasEnabledSkills = false, bool hasEnabledMcp = false, Func<LlmTokenUsage, Task>? onUsage = null, bool allowVisionFallback = false, Func<string, Task<bool>>? onVisionFallbackResult = null, string fixedContext = "", Func<Task>? onNativeToolCall = null, Func<string, Task>? onApiType = null, string? sessionId = null)
        {
            EditorSettings settings = _settingsService.CurrentSettings;
            string langCode = LlmLanguageResolver.Resolve(settings);
            string targetLanguage = settings.LlmTargetLanguage ?? "Default";
            if (string.IsNullOrEmpty(targetLanguage) || targetLanguage.Equals("Default", StringComparison.OrdinalIgnoreCase))
            {
                targetLanguage = langCode switch
                {
                    "ko-KR" => "Korean",
                    "ja-JP" => "Japanese",
                    "zh-Hant" => "Chinese Traditional",
                    "zh-Hans" => "Chinese Simplified",
                    _ => "English"
                };
            }
            string systemPrompt = AgentPromptBuilder.BuildSystemPrompt(langCode, isPlanningMode, targetLanguage,
                hasEnabledSkills, hasEnabledMcp, settings.LlmSystemPrompt,
                tools is not { Count: > 0 } || AgentPromptBuilder.RequiresTextTools(settings));
            string userContent = AgentPromptBuilder.BuildUserContent(fixedContext, instruction, workspaceContext, selectedText,
                string.Empty, langCode, out _, out _, out var boundaries);
            return await _requestExecutor.ExecuteAsync(settings, systemPrompt, userContent, onChunk,
                cancellationToken, attachments, onReasoning, tools, onUsage, allowVisionFallback, onVisionFallbackResult,
                onNativeToolCall, onApiType, sessionId, agentPromptBoundaries: boundaries);
        }

        public async Task<string> RunAgentAsync(EditorSettings settings, string instruction, string workspaceContext, string selectedText, string mode, Func<string, Task>? onChunk = null, CancellationToken cancellationToken = default, IReadOnlyList<LlmMessageAttachment>? attachments = null, bool isPlanningMode = false, Func<string, Task>? onReasoning = null, IReadOnlyList<LlmTool>? tools = null, bool hasEnabledSkills = false, bool hasEnabledMcp = false, Func<LlmTokenUsage, Task>? onUsage = null, bool allowVisionFallback = false, Func<string, Task<bool>>? onVisionFallbackResult = null, string fixedContext = "", Func<Task>? onNativeToolCall = null, Func<string, Task>? onApiType = null, string? sessionId = null, LlmReasoningConversation? reasoningConversation = null, Func<string, Task>? onBufferedNativeToolCall = null)
        {
            string langCode = LlmLanguageResolver.Resolve(settings);
            string targetLanguage = settings.LlmTargetLanguage ?? "Default";
            if (string.IsNullOrEmpty(targetLanguage) || targetLanguage.Equals("Default", StringComparison.OrdinalIgnoreCase))
            {
                targetLanguage = langCode switch
                {
                    "ko-KR" => "Korean",
                    "ja-JP" => "Japanese",
                    "zh-Hant" => "Chinese Traditional",
                    "zh-Hans" => "Chinese Simplified",
                    _ => "English"
                };
            }
            string systemPrompt = AgentPromptBuilder.BuildSystemPrompt(langCode, isPlanningMode, targetLanguage,
                hasEnabledSkills, hasEnabledMcp, settings.LlmSystemPrompt,
                tools is not { Count: > 0 } || AgentPromptBuilder.RequiresTextTools(settings));
            string userContent = AgentPromptBuilder.BuildUserContent(fixedContext, instruction, workspaceContext, selectedText,
                string.Empty, langCode, out int transcriptStart, out int transcriptLength, out var boundaries);
            LlmReasoningRequest? reasoningRequest = reasoningConversation == null ? null :
                new LlmReasoningRequest(reasoningConversation, transcriptStart, transcriptLength);
            return await _requestExecutor.ExecuteAsync(settings, systemPrompt, userContent, onChunk, cancellationToken, attachments,
                onReasoning, tools, onUsage, allowVisionFallback, onVisionFallbackResult, onNativeToolCall, onApiType,
                sessionId, reasoningRequest, onBufferedNativeToolCall, boundaries);
        }

    }
}
