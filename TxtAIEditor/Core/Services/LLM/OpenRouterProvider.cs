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
    public class OpenRouterProvider : OpenAICompatibleProviderBase
    {
        private readonly ILocalizationService _localizationService;
        private readonly string _thinkingLevel;
        private readonly string _providerName;


        public OpenRouterProvider(ILocalizationService localizationService, string thinkingLevel = "", string providerName = "OpenRouter")
        {
            _localizationService = localizationService;
            _thinkingLevel = thinkingLevel ?? string.Empty;
            _providerName = providerName ?? "OpenRouter";
        }

        private bool HasThinking => !string.IsNullOrEmpty(_thinkingLevel) &&
                                    !_thinkingLevel.Equals("none", StringComparison.OrdinalIgnoreCase) &&
                                    !_thinkingLevel.Equals("default", StringComparison.OrdinalIgnoreCase) &&
                                    !_thinkingLevel.Equals("disabled", StringComparison.OrdinalIgnoreCase);

        private Task<(int context, int output)> GetTokenLimitsAsync(string model, CancellationToken cancellationToken) =>
            GetCatalogTokenLimitsAsync(_providerName, model, cancellationToken, bestLimits: true);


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

            var (contextLimit, outputLimit) = await GetTokenLimitsAsync(model, cancellationToken);
            outputLimit = LlmTokenBudget.GetSafeMaxOutputTokens(
                contextLimit,
                outputLimit,
                systemPrompt,
                userContent,
                attachments,
                tools);
            string sessionId = LlmResponsesApiClient.BuildPromptCacheKey(
                model,
                systemPrompt,
                userContent);

            if (await LlmResponsesApiClient.SupportsAsync(
                    _httpClient,
                    endpoint,
                    apiKey,
                    model,
                    cancellationToken,
                    request => ConfigureOpenRouterRequest(request)))
            {
                await LlmApiTypeReporter.ReportAsync(onApiType, LlmApiTypes.Responses);
                await LlmResponsesApiClient.GenerateCompletionStreamAsync(
                    _httpClient, completion, new LlmResponsesOptions
                    {
                        OutputLimit = outputLimit,
                        ReasoningEffort = GetResponsesReasoningEffort(model),
                        ErrorMessageTemplate = _localizationService.GetString("OpenRouterErrorStreamCallFailed", "OpenRouter API 스트리밍 호출 실패 ({0}): {1}"),
                        ConfigureRequest = request => ConfigureOpenRouterRequest(request, sessionId),
                    });
                return;
            }

            await LlmApiTypeReporter.ReportAsync(onApiType, LlmApiTypes.ChatCompletions);
            string requestUrl = endpoint.TrimEnd('/') + "/chat/completions";

            var payloadDict = new Dictionary<string, object>
            {
                ["model"] = model,
                ["messages"] = new[]
                {
                    new { role = "system", content = (object)systemPrompt },
                    new { role = "user", content = BuildUserContent(userContent, attachments) }
                },
                ["stream"] = true,
                ["stream_options"] = new Dictionary<string, object>
                {
                    ["include_usage"] = true
                },
                ["session_id"] = sessionId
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

            if (outputLimit > 0)
            {
                payloadDict["max_tokens"] = outputLimit;
            }

            if (HasThinking)
            {
                payloadDict["reasoning"] = new Dictionary<string, object>
                {
                    ["effort"] = LlmThinkingLevelMapper.MapEffort(model, _thinkingLevel)
                };
            }
            else if (_thinkingLevel.Equals("disabled", StringComparison.OrdinalIgnoreCase) ||
                     _thinkingLevel.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                payloadDict["reasoning"] = new Dictionary<string, object>
                {
                    ["effort"] = "none"
                };
            }

            {
                using (var response = await SendChatAsync(completion, requestUrl, payloadDict))
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        string errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
                        throw new LlmHttpException(response, string.Format(_localizationService.GetString("OpenRouterErrorStreamCallFailed", "OpenRouter API 스트리밍 호출 실패 ({0}): {1}"), response.StatusCode, errorBody));
                    }

                    var toolAccumulator = new StreamToolCallAccumulator();
                    bool hasToolCalls = false;
                    var native = completion.Reasoning == null ? null : new OpenRouterStreamMessage();

                    using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken))
                    using (var reader = new LlmSseReader(stream))
                    {
                        while (true)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            string? line = await reader.ReadLineAsync(cancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
                            if (line == null) break;
                            
                            string trimmed = line.Trim();
                            if (string.IsNullOrEmpty(trimmed)) continue;
                            if (!trimmed.StartsWith("data:")) continue;

                            string data = trimmed.Substring(5).Trim();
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
                                            if (onReasoning != null &&
                                                LlmReasoningContentReader.TryGetText(delta, out string reasoningText))
                                            {
                                                cancellationToken.ThrowIfCancellationRequested();
                                                await onReasoning(reasoningText);
                                            }

                                            if (native != null)
                                            {
                                                native.Append(delta, LlmNativeCall.ReadString(firstChoice, "finish_reason"));
                                                if (LlmNativeCall.ReadString(delta, "content") is { Length: > 0 } answer)
                                                {
                                                    await onChunk(answer);
                                                }
                                                if (delta.TryGetProperty("tool_calls", out var nativeCalls) &&
                                                    nativeCalls.ValueKind == JsonValueKind.Array && nativeCalls.GetArrayLength() > 0)
                                                {
                                                    if (!hasToolCalls)
                                                    {
                                                        hasToolCalls = true;
                                                        if (onNativeToolCall != null) await onNativeToolCall();
                                                    }
                                                    if (completion.OnBufferedNativeToolCall is { } buffered)
                                                    {
                                                        await buffered(nativeCalls.GetRawText());
                                                    }
                                                }
                                                continue;
                                            }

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
                                            else if (delta.TryGetProperty("content", out var content))
                                            {
                                                string? text = content.GetString();
                                                if (!string.IsNullOrEmpty(text))
                                                {
                                                    cancellationToken.ThrowIfCancellationRequested();
                                                    await onChunk(text);
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                            catch (JsonException)
                            {
                            }
                        }

                        if (native != null)
                        {
                            if (native.Capture(completion) is { Calls.Count: > 0 } turn)
                            {
                                await onChunk("\n\n" + LlmNativeTurn.FormatCalls(turn.Calls));
                            }
                        }
                        else if (hasToolCalls)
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
                    }
                }
            }
        }

        private Task<HttpResponseMessage> SendChatAsync(LlmCompletionRequest completion, string requestUrl,
            Dictionary<string, object> payload)
        {
            async Task<HttpResponseMessage> SendAsync()
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, requestUrl);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", completion.ApiKey);
                ConfigureOpenRouterRequest(request);
                request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, completion.CancellationToken);
            }

            return completion.Reasoning is not { } reasoning ? SendAsync() :
                reasoning.SendAsync(completion, requestUrl, LlmApiTypes.ChatCompletions,
                    (text, images) => [JsonSerializer.SerializeToElement(new { role = "user", content = BuildUserContent(text, images ? completion.Attachments : null) })],
                    (exchange, _) =>
                    {
                        payload["messages"] = exchange.Input.Prepend(
                            JsonSerializer.SerializeToElement(new { role = "system", content = completion.SystemPrompt })).ToArray();
                        return SendAsync();
                    });
        }

        private static bool IsKimiModel(string model)
        {
            if (string.IsNullOrEmpty(model)) return false;
            return model.Contains("kimi", StringComparison.OrdinalIgnoreCase) ||
                   model.Contains("moonshot", StringComparison.OrdinalIgnoreCase);
        }

        private string? GetResponsesReasoningEffort(string model)
        {
            if (HasThinking)
            {
                string effort = LlmThinkingLevelMapper.MapEffort(model, _thinkingLevel);
                return effort.Equals("xhigh", StringComparison.OrdinalIgnoreCase) ||
                       effort.Equals("max", StringComparison.OrdinalIgnoreCase)
                    ? "high"
                    : effort;
            }

            return _thinkingLevel.Equals("disabled", StringComparison.OrdinalIgnoreCase) ||
                   _thinkingLevel.Equals("none", StringComparison.OrdinalIgnoreCase)
                ? "none"
                : null;
        }

        private static void ConfigureOpenRouterRequest(HttpRequestMessage request, string? sessionId = null)
        {
            request.Headers.Add("User-Agent", "TxtAIEditor/1.0.0");
            request.Headers.Add("HTTP-Referer", "https://github.com/kirinonakar/TxtAIEditor");
            request.Headers.Add("X-Title", "TxtAIEditor");
            if (!string.IsNullOrWhiteSpace(sessionId))
            {
                request.Headers.Add("X-Session-Id", sessionId);
            }
        }

    }
}
