using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TxtAIEditor.Core.Interfaces;

namespace TxtAIEditor.Core.Services.LLM
{
    public class GoProvider : OpenAICompatibleProviderBase
    {
        private readonly ILocalizationService _localizationService;

        private const string ClientUserAgent = "TxtAIEditor/1.0.0";
        private readonly string _thinkingLevel;
        private readonly string _providerName;
        private readonly string _openCodeSessionId;

        public GoProvider(ILocalizationService localizationService, string thinkingLevel = "", string providerName = "OpenCode Go",
            string? sessionId = null, bool verbose = false)
        {
            _localizationService = localizationService;
            _thinkingLevel = thinkingLevel ?? "";
            _providerName = providerName ?? "OpenCode Go";
            _verbose = verbose;
            _openCodeSessionId = string.IsNullOrWhiteSpace(sessionId)
                ? Guid.NewGuid().ToString("N")
                : sessionId.Trim();
        }

        private readonly bool _verbose;

        private void ConfigureOpenCodeRequest(HttpRequestMessage request)
        {
            request.Headers.UserAgent.ParseAdd(ClientUserAgent);
            request.Headers.TryAddWithoutValidation("x-opencode-session", _openCodeSessionId);
        }

        private static int GetThinkingBudget(string level) => LlmThinkingLevelMapper.Normalize(level) switch
        {
            "minimal" => 1024,
            "low" => 1024,
            "medium" => 4096,
            "high" => 16384,
            "xhigh" => 32768,
            "max" => 65536,
            _ => 0
        };

        private bool HasThinking => LlmThinkingLevelMapper.HasThinking(_thinkingLevel);

        private async Task<(int context, int output)> GetTokenLimitsAsync(string model, CancellationToken cancellationToken)
        {
            var (context, output) = await ModelsDevCatalog.GetLimitsAsync(_providerName, model, cancellationToken);
            if (output > 0) return (context, output);

            int maxTokens = 8192;
            if (HasThinking)
            {
                int budget = GetThinkingBudget(_thinkingLevel);
                maxTokens = Math.Max(8192, Math.Min(budget + 8192, 32768));
            }
            return (context, maxTokens);
        }

        private static bool IsDeepSeekOrGlm(string model)
        {
            if (string.IsNullOrEmpty(model)) return false;
            return model.Contains("deepseek", StringComparison.OrdinalIgnoreCase) ||
                   model.Contains("glm", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsHy3Model(string model)
        {
            if (string.IsNullOrEmpty(model)) return false;
            return model.StartsWith("hy3", StringComparison.OrdinalIgnoreCase);
        }

        private static bool UsesResponsesApi(string model)
        {
            if (string.IsNullOrEmpty(model)) return false;
            return IsGptModel(model) ||
                   model.StartsWith("grok-", StringComparison.OrdinalIgnoreCase) ||
                   model.StartsWith("muse-spark-", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsGptModel(string model) => model.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase);

        private static string? MapHy3ThinkingLevel(string thinkingLevel)
        {
            string level = LlmThinkingLevelMapper.Normalize(thinkingLevel);
            return level switch
            {
                "none" or "disabled" => "no_think",
                "minimal" or "low" or "medium" => "low",
                "high" or "xhigh" or "max" => "high",
                _ => null
            };
        }

        private static bool IsAnthropicModel(string model) =>
            model.StartsWith("claude-", StringComparison.OrdinalIgnoreCase) ||
            model.Equals("union-alpha", StringComparison.OrdinalIgnoreCase);

        private static bool IsNativeGeminiModel(string model) =>
            model.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase) &&
            GeminiProvider.SupportsFunctionCalling(model) &&
            !model.StartsWith("gemini-decision-", StringComparison.OrdinalIgnoreCase);

        private bool TryUseGemini(LlmCompletionRequest completion, out string endpoint)
        {
            endpoint = OpenCodeInferenceEndpoint.Resolve(completion.Endpoint, "google", "v1beta");
            return IsNativeGeminiModel(completion.Model) &&
                !LlmRequestTuning.ForcesChatCompletions && !LlmRequestTuning.ForcesResponses && !LlmRequestTuning.ForcesMessages;
        }

        private GeminiProvider CreateGeminiProvider() => new(_localizationService, _verbose, _thinkingLevel, _providerName)
        {
            ConfigureRequest = ConfigureOpenCodeRequest,
            UseBearerAuthentication = true
        };

        public override async Task<string> GenerateCompletionAsync(LlmCompletionRequest completion)
        {
            var endpoint = completion.Endpoint;
            var apiKey = completion.ApiKey;
            var model = completion.Model;
            var systemPrompt = completion.SystemPrompt;
            var userContent = completion.UserContent;
            var cancellationToken = completion.CancellationToken;
            var attachments = completion.Attachments;
            var tools = completion.Tools;
            var onUsage = completion.OnUsage;
            var onNativeToolCall = completion.OnNativeToolCall;
            var onApiType = completion.OnApiType;
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(apiKey))
                throw new ArgumentException(_localizationService.GetString("LlmErrorInvalidApiKey", "API Key가 유효하지 않습니다. 설정을 먼저 확인해 주십시오."));

            if (TryUseGemini(completion, out string geminiEndpoint))
            {
                return await CreateGeminiProvider().GenerateCompletionAsync(completion with { Endpoint = geminiEndpoint });
            }

            if (IsAnthropicModel(model) || LlmRequestTuning.ForcesMessages || IsDirectAnthropicEndpoint(endpoint))
            {
                await LlmApiTypeReporter.ReportAsync(onApiType, LlmApiTypes.AnthropicMessages);
                return await GenerateAnthropicCompletionAsync(completion);
            }

            var (contextLimit, outputLimit) = await GetTokenLimitsAsync(model, cancellationToken);
            outputLimit = LlmTokenBudget.GetSafeMaxOutputTokens(
                contextLimit,
                outputLimit,
                systemPrompt,
                userContent,
                attachments,
                tools);

            if (LlmRequestTuning.ForcesResponses ||
                (!LlmRequestTuning.ForcesChatCompletions && UsesResponsesApi(model)))
            {
                await LlmApiTypeReporter.ReportAsync(onApiType, LlmApiTypes.Responses);
                return await LlmResponsesApiClient.GenerateCompletionAsync(
                    _httpClient, completion with { Endpoint = OpenCodeInferenceEndpoint.Resolve(endpoint, "openai", "v1") }, new LlmResponsesOptions
                    {
                        OutputLimit = outputLimit,
                        ReasoningEffort = GetResponsesReasoningEffort(model),
                        ErrorMessageTemplate = _localizationService.GetString("GoErrorApiCallFailed", "OpenCode Go API 호출 실패 ({0}): {1}"),
                        EmptyResponseMessage = _localizationService.GetString("LlmErrorEmptyResponse", "AI로부터 빈 응답을 수신했습니다."),
                        ConfigureRequest = request => ConfigureOpenCodeRequest(request),
                        UseAppendOnlyInput = IsGptModel(model),
                    });
            }

            await LlmApiTypeReporter.ReportAsync(onApiType, LlmApiTypes.ChatCompletions);
            string requestUrl = OpenCodeInferenceEndpoint.Resolve(endpoint, "openai", "v1", keepLegacy: true) + "/chat/completions";

            var payloadDict = new Dictionary<string, object>
            {
                ["model"] = model,
                ["messages"] = new[]
                {
                    new { role = "system", content = (object)systemPrompt },
                    new { role = "user", content = BuildUserContent(userContent, attachments) }
                },
                ["max_tokens"] = outputLimit,
                ["prompt_cache_key"] = LlmResponsesApiClient.BuildPromptCacheKey(
                    model,
                    systemPrompt,
                    userContent)
            };
            LlmRequestTuning.SetTemperature(payloadDict, IsKimiModel(model) ? 1.0 : 0.5);

            if (tools != null && tools.Count > 0)
            {
                var toolsList = new List<object>();
                foreach (var tool in tools)
                {
                    toolsList.Add(new
                    {
                        type = "function",
                        function = new
                        {
                            name = tool.Name,
                            description = tool.Description,
                            parameters = tool.Parameters
                        }
                    });
                }
                payloadDict["tools"] = toolsList;
            }

            LlmThinkingResolution thinkingResolution = LlmThinkingCapabilities.ResolveOpenCode(
                _providerName, model, LlmThinkingApiFormat.ChatCompletions, _thinkingLevel);
            if (IsHy3Model(model))
            {
                string? hy3Effort = MapHy3ThinkingLevel(_thinkingLevel);
                if (hy3Effort != null)
                {
                    payloadDict["reasoning_effort"] = hy3Effort;
                }
            }
            else if (thinkingResolution.HasEffort)
            {
                payloadDict["reasoning_effort"] = thinkingResolution.Effort!;
            }
            else if (thinkingResolution.DisabledRequested && IsDeepSeekOrGlm(model))
            {
                payloadDict["thinking"] = new Dictionary<string, object>
                {
                    ["type"] = "disabled"
                };
            }
            else if (thinkingResolution.DisabledRequested && IsAnthropicModel(model))
            {
                // Claude models may enable thinking by default; disable it explicitly.
                payloadDict["thinking"] = new Dictionary<string, object>
                {
                    ["type"] = "disabled"
                };
            }

            string jsonPayload = JsonSerializer.Serialize(payloadDict);
            using (var request = new HttpRequestMessage(HttpMethod.Post, requestUrl))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                ConfigureOpenCodeRequest(request);
                request.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");

                using (var response = await _httpClient.SendAsync(request, cancellationToken))
                {
                    string responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
                    if (!response.IsSuccessStatusCode)
                    {
                        throw new LlmHttpException(response, string.Format(_localizationService.GetString("GoErrorApiCallFailed", "OpenCode Go API 호출 실패 ({0}): {1}"), response.StatusCode, responseBody));
                    }

                    using (var doc = JsonDocument.Parse(responseBody))
                    {
                        var root = doc.RootElement;
                        await LlmUsageReporter.TryReportUsageAsync(root, onUsage);
                        if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
                        {
                            var firstChoice = choices[0];
                            if (firstChoice.TryGetProperty("message", out var message))
                            {
                                string? contentText = null;
                                if (message.TryGetProperty("content", out var content) &&
                                    content.ValueKind == JsonValueKind.String)
                                {
                                    contentText = content.GetString();
                                }

                                if (message.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array && toolCalls.GetArrayLength() > 0)
                                {
                                    var firstToolCall = toolCalls[0];
                                    if (onNativeToolCall != null)
                                    {
                                        await onNativeToolCall();
                                    }
                                    return LlmToolCallTextFormatter.FormatAssistantResponseWithFunctionToolCall(contentText, firstToolCall);
                                }

                                if (contentText != null)
                                {
                                    if (!string.IsNullOrEmpty(contentText)) return contentText;
                                }

                                if (message.TryGetProperty("reasoning_content", out var reasoning) &&
                                    reasoning.ValueKind == JsonValueKind.String)
                                {
                                    string? reasoningText = reasoning.GetString();
                                    if (!string.IsNullOrEmpty(reasoningText)) return reasoningText;
                                }

                                if (message.TryGetProperty("reasoning", out var reasoningAlias) &&
                                    reasoningAlias.ValueKind == JsonValueKind.String)
                                {
                                    string? reasoningText = reasoningAlias.GetString();
                                    if (!string.IsNullOrEmpty(reasoningText)) return reasoningText;
                                }
                            }

                            if (firstChoice.TryGetProperty("finish_reason", out var fr) &&
                                fr.ValueKind == JsonValueKind.String &&
                                fr.GetString() == "length")
                            {
                                throw new ResponseTruncatedException();
                            }
                        }
                    }

                    return _localizationService.GetString("LlmErrorEmptyResponse", "AI로부터 빈 응답을 수신했습니다.");
                }
            }
        }

        public override async Task GenerateCompletionStreamAsync(LlmCompletionRequest completion)
        {
            var endpoint = completion.Endpoint;
            var apiKey = completion.ApiKey;
            var model = completion.Model;
            var systemPrompt = completion.SystemPrompt;
            var userContent = completion.UserContent;
            var cancellationToken = completion.CancellationToken;
            var attachments = completion.Attachments;
            var tools = completion.Tools;
            var onUsage = completion.OnUsage;
            var onNativeToolCall = completion.OnNativeToolCall;
            var onApiType = completion.OnApiType;
            var onReasoning = completion.OnReasoning;
            var onChunk = completion.OnChunk ?? throw new ArgumentException("A streaming callback is required.", nameof(completion));
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(apiKey))
                throw new ArgumentException(_localizationService.GetString("LlmErrorInvalidApiKey", "API Key가 유효하지 않습니다. 설정을 먼저 확인해 주십시오."));

            if (TryUseGemini(completion, out string geminiEndpoint))
            {
                await CreateGeminiProvider().GenerateCompletionStreamAsync(completion with { Endpoint = geminiEndpoint });
                return;
            }

            if (IsAnthropicModel(model) || LlmRequestTuning.ForcesMessages || IsDirectAnthropicEndpoint(endpoint))
            {
                await LlmApiTypeReporter.ReportAsync(onApiType, LlmApiTypes.AnthropicMessages);
                await GenerateAnthropicCompletionStreamAsync(completion);
                return;
            }

            var (contextLimit, outputLimit) = await GetTokenLimitsAsync(model, cancellationToken);
            outputLimit = LlmTokenBudget.GetSafeMaxOutputTokens(
                contextLimit,
                outputLimit,
                systemPrompt,
                userContent,
                attachments,
                tools);

            if (LlmRequestTuning.ForcesResponses ||
                (!LlmRequestTuning.ForcesChatCompletions && UsesResponsesApi(model)))
            {
                await LlmApiTypeReporter.ReportAsync(onApiType, LlmApiTypes.Responses);
                await LlmResponsesApiClient.GenerateCompletionStreamAsync(
                    _httpClient, completion with { Endpoint = OpenCodeInferenceEndpoint.Resolve(endpoint, "openai", "v1") }, new LlmResponsesOptions
                    {
                        OutputLimit = outputLimit,
                        ReasoningEffort = GetResponsesReasoningEffort(model),
                        ErrorMessageTemplate = _localizationService.GetString("GoErrorStreamCallFailed", "OpenCode Go API 스트리밍 호출 실패 ({0}): {1}"),
                        ConfigureRequest = request => ConfigureOpenCodeRequest(request),
                        UseAppendOnlyInput = IsGptModel(model),
                    });
                return;
            }

            await LlmApiTypeReporter.ReportAsync(onApiType, LlmApiTypes.ChatCompletions);
            string requestUrl = OpenCodeInferenceEndpoint.Resolve(endpoint, "openai", "v1", keepLegacy: true) + "/chat/completions";

            var payloadDict = new Dictionary<string, object>
            {
                ["model"] = model,
                ["messages"] = new[]
                {
                    new { role = "system", content = (object)systemPrompt },
                    new { role = "user", content = BuildUserContent(userContent, attachments) }
                },
                ["stream"] = true,
                ["max_tokens"] = outputLimit,
                ["stream_options"] = new Dictionary<string, object>
                {
                    ["include_usage"] = true
                },
                ["prompt_cache_key"] = LlmResponsesApiClient.BuildPromptCacheKey(
                    model,
                    systemPrompt,
                    userContent)
            };
            LlmRequestTuning.SetTemperature(payloadDict, IsKimiModel(model) ? 1.0 : 0.5);

            if (tools != null && tools.Count > 0)
            {
                var toolsList = new List<object>();
                foreach (var tool in tools)
                {
                    toolsList.Add(new
                    {
                        type = "function",
                        function = new
                        {
                            name = tool.Name,
                            description = tool.Description,
                            parameters = tool.Parameters
                        }
                    });
                }
                payloadDict["tools"] = toolsList;
            }

            LlmThinkingResolution thinkingResolution = LlmThinkingCapabilities.ResolveOpenCode(
                _providerName, model, LlmThinkingApiFormat.ChatCompletions, _thinkingLevel);
            if (IsHy3Model(model))
            {
                string? hy3Effort = MapHy3ThinkingLevel(_thinkingLevel);
                if (hy3Effort != null)
                {
                    payloadDict["reasoning_effort"] = hy3Effort;
                }
            }
            else if (thinkingResolution.HasEffort)
            {
                payloadDict["reasoning_effort"] = thinkingResolution.Effort!;
            }
            else if (thinkingResolution.DisabledRequested && IsDeepSeekOrGlm(model))
            {
                payloadDict["thinking"] = new Dictionary<string, object>
                {
                    ["type"] = "disabled"
                };
            }
            else if (thinkingResolution.DisabledRequested && IsAnthropicModel(model))
            {
                // Claude models may enable thinking by default; disable it explicitly.
                payloadDict["thinking"] = new Dictionary<string, object>
                {
                    ["type"] = "disabled"
                };
            }

            string jsonPayload = JsonSerializer.Serialize(payloadDict);
            using (var request = new HttpRequestMessage(HttpMethod.Post, requestUrl))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                ConfigureOpenCodeRequest(request);
                request.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");

                using (var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        string errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
                        throw new LlmHttpException(response, string.Format(_localizationService.GetString("GoErrorStreamCallFailed", "OpenCode Go API 스트리밍 호출 실패 ({0}): {1}"), response.StatusCode, errorBody));
                    }

                    var toolAccumulator = new StreamToolCallAccumulator();
                    bool hasToolCalls = false;

                    using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken))
                    using (var reader = new LlmSseReader(stream))
                    {
                        bool truncated = false;
                        while (true)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            string? line = await reader.ReadLineAsync(cancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
                            if (line == null) break;
                            if (string.IsNullOrEmpty(line)) continue;
                            if (!line.StartsWith("data: ")) continue;

                            string data = line.Substring(6);
                            if (data == "[DONE]") break;

                            try
                            {
                                using (var doc = JsonDocument.Parse(data))
                                {
                                    var root = doc.RootElement;
                                    await LlmUsageReporter.TryReportUsageAsync(root, onUsage);
                                    if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
                                    {
                                        var firstChoice = choices[0];
                                        if (firstChoice.TryGetProperty("delta", out var delta))
                                        {
                                            if (delta.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array && toolCalls.GetArrayLength() > 0)
                                            {
                                                if (!hasToolCalls)
                                                {
                                                    hasToolCalls = true;
                                                    if (onNativeToolCall != null)
                                                    {
                                                        await onNativeToolCall();
                                                    }
                                                }
                                                var tc = toolCalls[0];
                                                if (tc.TryGetProperty("function", out var func))
                                                {
                                                    if (func.TryGetProperty("name", out var nameProp))
                                                    {
                                                        string nameChunk = nameProp.GetString() ?? string.Empty;
                                                        if (!string.IsNullOrEmpty(nameChunk))
                                                        {
                                                            toolAccumulator.Name += nameChunk;
                                                            if (!toolAccumulator.SentStartTag)
                                                            {
                                                                toolAccumulator.SentStartTag = true;
                                                                await onChunk($"<tool_call>{{\"name\":\"{nameChunk}");
                                                            }
                                                            else
                                                            {
                                                                await onChunk(nameChunk);
                                                            }
                                                        }
                                                    }
                                                    if (func.TryGetProperty("arguments", out var argsProp))
                                                    {
                                                        string argsChunk = argsProp.GetString() ?? string.Empty;
                                                        if (!string.IsNullOrEmpty(argsChunk))
                                                        {
                                                            toolAccumulator.Arguments.Append(argsChunk);
                                                            if (!toolAccumulator.SentStartTag)
                                                            {
                                                                toolAccumulator.SentStartTag = true;
                                                                await onChunk($"<tool_call>{{\"name\":\"\",\"arguments\":");
                                                                toolAccumulator.SentArgumentsHeader = true;
                                                            }
                                                            else if (!toolAccumulator.SentArgumentsHeader)
                                                            {
                                                                toolAccumulator.SentArgumentsHeader = true;
                                                                await onChunk($"\",\"arguments\":");
                                                            }
                                                            await onChunk(argsChunk);
                                                        }
                                                    }
                                                }
                                            }
                                            else if (delta.TryGetProperty("content", out var content) &&
                                                     content.ValueKind == JsonValueKind.String)
                                            {
                                                string? text = content.GetString();
                                                if (!string.IsNullOrEmpty(text))
                                                {
                                                    cancellationToken.ThrowIfCancellationRequested();
                                                    await onChunk(text);
                                                }
                                            }

                                            if (onReasoning != null)
                                            {
                                                string? reasoningText = null;
                                                if (delta.TryGetProperty("reasoning_content", out var rc) && rc.ValueKind == JsonValueKind.String)
                                                    reasoningText = rc.GetString();
                                                else if (delta.TryGetProperty("reasoning", out var r) && r.ValueKind == JsonValueKind.String)
                                                    reasoningText = r.GetString();

                                                if (!string.IsNullOrEmpty(reasoningText))
                                                {
                                                    cancellationToken.ThrowIfCancellationRequested();
                                                    await onReasoning(reasoningText);
                                                }
                                            }
                                        }

                                        if (firstChoice.TryGetProperty("finish_reason", out var fr) &&
                                            fr.ValueKind == JsonValueKind.String &&
                                            fr.GetString() == "length")
                                        {
                                            truncated = true;
                                        }
                                    }
                                }
                            }
                            catch (JsonException)
                            {
                            }
                        }

                        if (hasToolCalls)
                        {
                            if (!toolAccumulator.SentStartTag)
                            {
                                await onChunk($"<tool_call>{{\"name\":\"\",\"arguments\":{{}}");
                            }
                            else if (!toolAccumulator.SentArgumentsHeader)
                            {
                                await onChunk($"\",\"arguments\":{{}}");
                            }
                            await onChunk("}</tool_call>");
                        }

                        if (truncated) throw new ResponseTruncatedException();
                    }
                }
            }
        }

        private async Task<string> GenerateAnthropicCompletionAsync(LlmCompletionRequest completion)
        {
            var (requestUrl, payloadDict) = await BuildAnthropicPayloadAsync(completion, stream: false);
            var cancellationToken = completion.CancellationToken;
            var onUsage = completion.OnUsage;
            var onNativeToolCall = completion.OnNativeToolCall;
            using var response = await SendAnthropicAsync(completion, requestUrl, payloadDict);
            string responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new LlmHttpException(response, string.Format(_localizationService.GetString("GoErrorAnthropicApiCallFailed", "Anthropic API 호출 실패 ({0}): {1}"), response.StatusCode, responseBody));
            }

            using (var doc = JsonDocument.Parse(responseBody))
            {
                var root = doc.RootElement;
                await LlmUsageReporter.TryReportUsageAsync(root, onUsage);
                if (root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array && content.GetArrayLength() > 0)
                {
                    LlmNativeTurn? native = CaptureAnthropicTurn(completion, content.EnumerateArray().ToArray());
                    if (native is { Calls.Count: > 0 })
                    {
                        if (onNativeToolCall != null) await onNativeToolCall();
                        string text = string.Concat(content.EnumerateArray()
                            .Where(block => LlmNativeCall.ReadString(block, "type") == "text")
                            .Select(block => LlmNativeCall.ReadString(block, "text")));
                        return text + "\n\n" + LlmNativeTurn.FormatCalls(native.Calls);
                    }
                    string? textResult = null;
                    string? toolCallText = null;
                    foreach (var block in content.EnumerateArray())
                    {
                        if (!block.TryGetProperty("type", out var blockType) ||
                            blockType.ValueKind != JsonValueKind.String)
                        {
                            continue;
                        }

                        string? blockTypeName = blockType.GetString();
                        if (blockTypeName == "text" && block.TryGetProperty("text", out var text))
                        {
                            string? textValue = text.GetString();
                            if (textResult == null && !string.IsNullOrEmpty(textValue))
                            {
                                textResult = textValue;
                            }
                        }
                        else if (blockTypeName == "tool_use" && toolCallText == null)
                        {
                            string toolName = block.TryGetProperty("name", out var nameProperty) &&
                                              nameProperty.ValueKind == JsonValueKind.String
                                ? nameProperty.GetString() ?? string.Empty
                                : string.Empty;
                            string inputJson = block.TryGetProperty("input", out var inputProperty) &&
                                               inputProperty.ValueKind != JsonValueKind.Null &&
                                               inputProperty.ValueKind != JsonValueKind.Undefined
                                ? inputProperty.GetRawText()
                                : "{}";
                            toolCallText = LlmToolCallTextFormatter.FormatFunctionToolCall(toolName, inputJson);
                        }
                    }

                    if (!string.IsNullOrEmpty(toolCallText))
                    {
                        if (onNativeToolCall != null)
                        {
                            await onNativeToolCall();
                        }

                        if (string.IsNullOrWhiteSpace(textResult))
                        {
                            return toolCallText;
                        }

                        return textResult.TrimEnd() + Environment.NewLine + Environment.NewLine + toolCallText;
                    }

                    if (!string.IsNullOrEmpty(textResult))
                    {
                        return textResult;
                    }

                    var firstBlock = content[0];
                    if (firstBlock.TryGetProperty("text", out var fallbackText))
                    {
                        return fallbackText.GetString() ?? string.Empty;
                    }
                }
            }

            return _localizationService.GetString("LlmErrorEmptyResponse", "AI로부터 빈 응답을 수신했습니다.");
        }

        private async Task GenerateAnthropicCompletionStreamAsync(LlmCompletionRequest completion)
        {
            var (requestUrl, payloadDict) = await BuildAnthropicPayloadAsync(completion, stream: true);
            var cancellationToken = completion.CancellationToken;
            var onUsage = completion.OnUsage;
            var onNativeToolCall = completion.OnNativeToolCall;
            var onChunk = completion.OnChunk!;
            var onReasoning = completion.OnReasoning;
            using var response = await SendAnthropicAsync(completion, requestUrl, payloadDict);
            if (!response.IsSuccessStatusCode)
            {
                string errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
                throw new LlmHttpException(response, string.Format(_localizationService.GetString("GoErrorAnthropicStreamCallFailed", "Anthropic API 스트리밍 호출 실패 ({0}): {1}"), response.StatusCode, errorBody));
            }

            using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken))
            using (var reader = new LlmSseReader(stream))
            {
                string? currentEvent = null;
                bool hasNativeToolCall = false;
                int? toolUseBlockIndex = null;
                bool toolArgumentsEmitted = false;
                var blocks = new AnthropicStreamContent();
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string? line = await reader.ReadLineAsync(cancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
                    if (line == null) break;

                    if (line.StartsWith("event: "))
                    {
                        currentEvent = line.Substring(7);
                        continue;
                    }

                    if (line.StartsWith("data: "))
                    {
                        string data = line.Substring(6);
                        if (string.IsNullOrEmpty(data)) continue;

                        try
                        {
                            using (var doc = JsonDocument.Parse(data))
                            {
                                var root = doc.RootElement;
                                await LlmUsageReporter.TryReportUsageAsync(root, onUsage);

                                string? eventName = currentEvent;
                                if (eventName == null &&
                                    root.TryGetProperty("type", out var eventTypeProperty) &&
                                    eventTypeProperty.ValueKind == JsonValueKind.String)
                                {
                                    eventName = eventTypeProperty.GetString();
                                }

                                if (completion.Reasoning != null)
                                {
                                    blocks.Append(eventName, root);
                                    if (eventName == "content_block_start" &&
                                        root.TryGetProperty("content_block", out var startedBlock) &&
                                        LlmNativeCall.ReadString(startedBlock, "type") == "tool_use" &&
                                        !hasNativeToolCall)
                                    {
                                        hasNativeToolCall = true;
                                        if (onNativeToolCall != null) await onNativeToolCall();
                                    }
                                    if (eventName == "content_block_delta" && completion.OnBufferedNativeToolCall is { } buffered &&
                                        root.TryGetProperty("delta", out var argsDelta) &&
                                        LlmNativeCall.ReadString(argsDelta, "partial_json") is { Length: > 0 } partial)
                                    {
                                        await buffered(partial);
                                    }
                                }

                                if (completion.Reasoning == null && eventName == "content_block_start" &&
                                    root.TryGetProperty("content_block", out var contentBlock) &&
                                    contentBlock.TryGetProperty("type", out var contentBlockType) &&
                                    contentBlockType.ValueKind == JsonValueKind.String &&
                                    contentBlockType.GetString() == "tool_use")
                                {
                                    toolUseBlockIndex = root.TryGetProperty("index", out var startIndex) && startIndex.ValueKind == JsonValueKind.Number
                                        ? startIndex.GetInt32()
                                        : (int?)null;
                                    toolArgumentsEmitted = false;

                                    string toolName = contentBlock.TryGetProperty("name", out var toolNameProperty) &&
                                                      toolNameProperty.ValueKind == JsonValueKind.String
                                        ? toolNameProperty.GetString() ?? string.Empty
                                        : string.Empty;

                                    if (!hasNativeToolCall)
                                    {
                                        hasNativeToolCall = true;
                                        if (onNativeToolCall != null)
                                        {
                                            await onNativeToolCall();
                                        }
                                    }

                                    await onChunk($"<tool_call>{{\"name\":{JsonSerializer.Serialize(toolName)},\"arguments\":");
                                }
                                else if (eventName == "content_block_delta" &&
                                    root.TryGetProperty("delta", out var delta))
                                {
                                    string? deltaType = delta.TryGetProperty("type", out var dt) && dt.ValueKind == JsonValueKind.String
                                        ? dt.GetString()
                                        : null;

                                    if (completion.Reasoning == null && deltaType == "input_json_delta" &&
                                        delta.TryGetProperty("partial_json", out var partialJson))
                                    {
                                        string? argsChunk = partialJson.GetString();
                                        if (!string.IsNullOrEmpty(argsChunk))
                                        {
                                            cancellationToken.ThrowIfCancellationRequested();
                                            toolArgumentsEmitted = true;
                                            await onChunk(argsChunk);
                                        }
                                    }
                                    else if (deltaType == "text_delta" &&
                                        delta.TryGetProperty("text", out var text))
                                    {
                                        string? chunk = text.GetString();
                                        if (!string.IsNullOrEmpty(chunk))
                                        {
                                            cancellationToken.ThrowIfCancellationRequested();
                                            await onChunk(chunk);
                                        }
                                    }
                                    else if (deltaType == "thinking_delta" &&
                                             delta.TryGetProperty("thinking", out var thinking) &&
                                             onReasoning != null)
                                    {
                                        string? chunk = thinking.GetString();
                                        if (!string.IsNullOrEmpty(chunk))
                                        {
                                            cancellationToken.ThrowIfCancellationRequested();
                                            await onReasoning(chunk);
                                        }
                                    }
                                    else if (deltaType == null &&
                                             delta.TryGetProperty("text", out var fallbackText))
                                    {
                                        string? chunk = fallbackText.GetString();
                                        if (!string.IsNullOrEmpty(chunk))
                                        {
                                            cancellationToken.ThrowIfCancellationRequested();
                                            await onChunk(chunk);
                                        }
                                    }
                                }
                                else if (eventName == "content_block_stop" &&
                                    toolUseBlockIndex.HasValue &&
                                    (!root.TryGetProperty("index", out var stopIndex) ||
                                     (stopIndex.ValueKind == JsonValueKind.Number &&
                                      stopIndex.GetInt32() == toolUseBlockIndex.Value)))
                                {
                                    if (!toolArgumentsEmitted)
                                    {
                                        await onChunk("{}");
                                    }

                                    await onChunk("}</tool_call>");
                                    toolUseBlockIndex = null;
                                }
                            }
                        }
                        catch (JsonException) { }
                        continue;
                    }
                }

                if (completion.Reasoning != null &&
                    CaptureAnthropicTurn(completion, blocks.Build()) is { Calls.Count: > 0 } turn)
                {
                    await onChunk("\n\n" + LlmNativeTurn.FormatCalls(turn.Calls));
                }
            }
        }

        internal static bool IsDirectAnthropicEndpoint(string? endpoint) =>
            Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) &&
            uri.Host.Equals("api.anthropic.com", StringComparison.OrdinalIgnoreCase);

        private async Task<(string Url, Dictionary<string, object> Payload)> BuildAnthropicPayloadAsync(
            LlmCompletionRequest completion, bool stream)
        {
            string endpoint = OpenCodeInferenceEndpoint.Resolve(completion.Endpoint, "anthropic", "v1");
            if (IsDirectAnthropicEndpoint(endpoint) && new Uri(endpoint).AbsolutePath == "/")
            {
                endpoint += "/v1";
            }
            string requestUrl = endpoint.EndsWith("/messages", StringComparison.OrdinalIgnoreCase)
                ? endpoint : endpoint + "/messages";
            var (contextLimit, outputLimit) = await GetTokenLimitsAsync(completion.Model, completion.CancellationToken);
            if (outputLimit <= 0) outputLimit = 8192;
            outputLimit = LlmTokenBudget.GetSafeMaxOutputTokens(contextLimit, outputLimit,
                completion.SystemPrompt, completion.UserContent, completion.Attachments, completion.Tools);

            var payload = new Dictionary<string, object>
            {
                ["model"] = completion.Model,
                ["max_tokens"] = outputLimit,
                ["messages"] = new[] { new { role = "user", content = completion.UserContent } }
            };
            if (stream) payload["stream"] = true;
            if (completion.Tools is { Count: > 0 } tools) payload["tools"] = BuildAnthropicTools(tools);
            if (!string.IsNullOrEmpty(completion.SystemPrompt))
                payload["system"] = BuildAnthropicCachedSystemPrompt(completion.SystemPrompt);

            LlmThinkingResolution anthropicThinking = LlmThinkingCapabilities.ResolveAnthropic(
                completion.Model, LlmThinkingApiFormat.AnthropicMessages, _thinkingLevel);
            if (SupportsAdaptiveThinking(completion.Model))
            {
                if (anthropicThinking.HasEffort)
                {
                    payload["thinking"] = new { type = "adaptive" };
                    payload["output_config"] = new
                    {
                        effort = anthropicThinking.Effort!
                    };
                }
                else if (anthropicThinking.DisabledRequested)
                {
                    // Some Claude models enable thinking by default; turn it off explicitly.
                    payload["thinking"] = new { type = "disabled" };
                }
            }
            else if (HasThinking)
            {
                int budget = Math.Min(GetThinkingBudget(_thinkingLevel), outputLimit - 1024);
                if (budget >= 1024)
                {
                    payload["thinking"] = new { type = "enabled", budget_tokens = budget };
                }
            }
            return (requestUrl, payload);
        }

        private static bool SupportsAdaptiveThinking(string model)
        {
            string[] parts = model.ToLowerInvariant().Replace('.', '-').Split('-');
            return parts.Length >= 3 && parts[0] == "claude" &&
                int.TryParse(parts[2], out int major) &&
                (major >= 5 || (major == 4 && parts[1] is "opus" or "sonnet" &&
                    parts.Length >= 4 && int.TryParse(parts[3], out int minor) && minor >= 6));
        }

        private Task<HttpResponseMessage> SendAnthropicAsync(LlmCompletionRequest completion, string requestUrl,
            Dictionary<string, object> payload)
        {
            async Task<HttpResponseMessage> SendAsync()
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, requestUrl);
                if (OpenCodeInferenceEndpoint.IsInferenceUrl(requestUrl))
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", completion.ApiKey);
                else
                    request.Headers.Add("x-api-key", completion.ApiKey);
                request.Headers.Add("anthropic-version", "2023-06-01");
                if (!IsDirectAnthropicEndpoint(requestUrl)) ConfigureOpenCodeRequest(request);
                request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, completion.CancellationToken);
            }

            return completion.Reasoning is not { } reasoning ? SendAsync() :
                reasoning.SendAsync(completion, requestUrl, LlmApiTypes.AnthropicMessages,
                    (text, _) => [JsonSerializer.SerializeToElement(new { role = "user", content = text })],
                    (exchange, _) =>
                    {
                        payload["messages"] = exchange.Input;
                        return SendAsync();
                    });
        }

        private static LlmNativeTurn? CaptureAnthropicTurn(LlmCompletionRequest completion, JsonElement[] blocks)
        {
            if (completion.Reasoning is not { } reasoning || blocks.Length == 0) return null;
            var calls = new List<LlmNativeCall>();
            foreach (JsonElement block in blocks)
            {
                if (LlmNativeCall.ReadString(block, "type") == "tool_use")
                {
                    var call = LlmNativeCall.Read(completion.Tools, block, "id", "input");
                    if (call == null) return null;
                    calls.Add(call);
                }
            }
            return reasoning.Capture([JsonSerializer.SerializeToElement(new { role = "assistant", content = blocks })], calls);
        }

        private static bool IsKimiModel(string model)
        {
            if (string.IsNullOrEmpty(model)) return false;
            return model.Contains("kimi", StringComparison.OrdinalIgnoreCase) ||
                   model.Contains("moonshot", StringComparison.OrdinalIgnoreCase);
        }

        private string? GetResponsesReasoningEffort(string model) =>
            LlmThinkingCapabilities.ResolveOpenCode(
                _providerName, model, LlmThinkingApiFormat.Responses, _thinkingLevel).Effort;

        private static List<object> BuildAnthropicTools(IReadOnlyList<LlmTool> tools)
        {
            var toolsList = new List<object>();
            foreach (var tool in tools)
            {
                toolsList.Add(new
                {
                    name = tool.Name,
                    description = tool.Description,
                    input_schema = tool.Parameters
                });
            }

            return toolsList;
        }

        private static object BuildAnthropicCachedSystemPrompt(string systemPrompt)
        {
            return new[]
            {
                new
                {
                    type = "text",
                    text = systemPrompt,
                    cache_control = new { type = "ephemeral" }
                }
            };
        }

    }
}
