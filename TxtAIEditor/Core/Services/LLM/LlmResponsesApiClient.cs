using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TxtAIEditor.Core.Services.LLM
{
    internal static class LlmResponsesApiClient
    {
        private static readonly string[] ConversationBoundaryPrefixes =
        {
            "[user]",
            "[assistant:",
            "[LLM API:",
            "[Agent tool call]",
            "[Tool result:",
            "[tool:",
            "[Subagent events]",
            "[Agent Response]:",
            "[Previous Tool Call]:",
            "[Previous Response]:",
            "[Retry detail:"
        };

        private static readonly ConcurrentDictionary<string, bool> _supportCache =
            new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<(string Url, string Model, string? Account), PromptCacheFeatures> CacheFeatures = new();

        [Flags]
        private enum PromptCacheFeatures
        {
            None = 0,
            MessageBreakpoints = 1,
            ToolResultBreakpoints = 2,
            ExplicitOnly = 4,
            All = MessageBreakpoints | ToolResultBreakpoints | ExplicitOnly
        }

        private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(8);

        public static bool IsDeepSeekModel(string model)
        {
            if (string.IsNullOrEmpty(model)) return false;
            return model.Contains("deepseek", StringComparison.OrdinalIgnoreCase);
        }

        public static async Task<bool> SupportsAsync(
            HttpClient httpClient,
            string endpoint,
            string apiKey,
            string model,
            CancellationToken cancellationToken = default,
            Action<HttpRequestMessage>? configureRequest = null)
        {
            // The LLM settings can force a specific API shape instead of probing.
            if (LlmRequestTuning.ForcesChatCompletions || LlmRequestTuning.ForcesMessages)
            {
                return false;
            }

            if (LlmRequestTuning.ForcesResponses)
            {
                return true;
            }

            // DeepSeek models always use Chat Completions; skip the Responses API probe.
            if (IsDeepSeekModel(model))
            {
                return false;
            }

            string requestUrl = BuildRequestUrl(endpoint);
            if (string.IsNullOrWhiteSpace(requestUrl))
            {
                return false;
            }

            string cacheKey = requestUrl + "\n" + (model ?? string.Empty);
            if (_supportCache.TryGetValue(cacheKey, out bool cachedResult))
            {
                return cachedResult;
            }

            using var probeCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            probeCancellation.CancelAfter(ProbeTimeout);

            using var request = new HttpRequestMessage(HttpMethod.Post, requestUrl);
            AddAuthorization(request, apiKey);
            configureRequest?.Invoke(request);

            // A null input is intentionally invalid. A valid Responses endpoint should
            // reject this request during validation without starting model generation.
            var probePayload = new Dictionary<string, object?>
            {
                ["model"] = model,
                ["input"] = null
            };
            request.Content = new StringContent(
                JsonSerializer.Serialize(probePayload),
                Encoding.UTF8,
                "application/json");

            try
            {
                using var response = await httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    probeCancellation.Token);
                string responseBody = await response.Content.ReadAsStringAsync(probeCancellation.Token);
                bool? supported = ClassifyProbeResponse(response.StatusCode, responseBody);
                if (supported.HasValue)
                {
                    _supportCache[cacheKey] = supported.Value;
                    return supported.Value;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return false;
            }
            catch (HttpRequestException)
            {
                return false;
            }

            return false;
        }

        public static async Task<string> GenerateCompletionAsync(
            HttpClient httpClient, LlmCompletionRequest completion, LlmResponsesOptions options)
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
            var outputLimit = options.OutputLimit;
            var reasoningEffort = options.ReasoningEffort;
            var errorMessageTemplate = options.ErrorMessageTemplate;
            var emptyResponseMessage = options.EmptyResponseMessage;
            bool allowExplicitPromptCaching = options.AllowExplicitPromptCaching && !options.UseAppendOnlyInput;
            cancellationToken.ThrowIfCancellationRequested();

            string requestUrl = BuildRequestUrl(endpoint);
            var payload = BuildPayload(
                model,
                systemPrompt,
                userContent,
                outputLimit,
                reasoningEffort,
                attachments,
                tools,
                stream: false,
                allowExplicitPromptCaching: allowExplicitPromptCaching);

            using var response = await SendCompletionAsync(httpClient, completion, requestUrl, payload, options);
            string responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new LlmHttpException(response, string.Format(
                    errorMessageTemplate,
                    response.StatusCode,
                    responseBody));
            }

            using var document = JsonDocument.Parse(responseBody);
            JsonElement root = document.RootElement;
            await ReportUsageIfPresentAsync(root, onUsage);
            ThrowIfResponseTruncated(root);

            string? contentText = null;
            string? outputTextFallback = null;
            string? reasoningText = null;
            JsonElement? functionCall = null;

            if (root.TryGetProperty("output_text", out var outputText) &&
                outputText.ValueKind == JsonValueKind.String)
            {
                outputTextFallback = outputText.GetString();
            }

            if (root.TryGetProperty("output", out var output) &&
                output.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in output.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object ||
                        !item.TryGetProperty("type", out var typeProperty))
                    {
                        continue;
                    }

                    string itemType = typeProperty.GetString() ?? string.Empty;
                    if (itemType == "function_call")
                    {
                        functionCall ??= item;
                    }
                    else if (itemType == "message")
                    {
                        string? text = ReadOutputText(item);
                        if (!string.IsNullOrEmpty(text))
                        {
                            contentText = (contentText ?? string.Empty) + text;
                        }
                    }
                    else if (itemType == "reasoning")
                    {
                        string? summary = ReadReasoningSummary(item);
                        if (!string.IsNullOrEmpty(summary))
                        {
                            reasoningText = (reasoningText ?? string.Empty) + summary;
                        }
                    }
                }
            }

            if (string.IsNullOrEmpty(contentText))
            {
                contentText = outputTextFallback;
            }

            LlmNativeTurn? nativeTurn = root.TryGetProperty("output", out var items) && items.ValueKind == JsonValueKind.Array
                ? CaptureTurn(completion, items.EnumerateArray()) : null;
            if (nativeTurn is { Calls.Count: > 0 })
            {
                if (onNativeToolCall != null) await onNativeToolCall();
                string calls = LlmNativeTurn.FormatCalls(nativeTurn.Calls);
                return string.IsNullOrEmpty(contentText) ? calls : contentText.TrimEnd() + "\n\n" + calls;
            }

            if (functionCall.HasValue)
            {
                if (onNativeToolCall != null)
                {
                    await onNativeToolCall();
                }

                string toolName = functionCall.Value.TryGetProperty("name", out var nameProperty)
                    ? nameProperty.GetString() ?? string.Empty
                    : string.Empty;
                string toolArguments = functionCall.Value.TryGetProperty("arguments", out var argumentsProperty)
                    ? argumentsProperty.GetString() ?? string.Empty
                    : string.Empty;
                string toolCallText = LlmToolCallTextFormatter.FormatFunctionToolCall(toolName, toolArguments);

                if (!string.IsNullOrEmpty(contentText))
                {
                    return contentText.TrimEnd() + Environment.NewLine + Environment.NewLine + toolCallText;
                }

                return toolCallText;
            }

            if (!string.IsNullOrEmpty(contentText))
            {
                return contentText;
            }

            if (!string.IsNullOrEmpty(reasoningText))
            {
                return reasoningText;
            }

            return emptyResponseMessage;
        }

        public static async Task GenerateCompletionStreamAsync(
            HttpClient httpClient, LlmCompletionRequest completion, LlmResponsesOptions options)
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
            var onReasoning = completion.OnReasoning;
            var outputLimit = options.OutputLimit;
            var reasoningEffort = options.ReasoningEffort;
            var errorMessageTemplate = options.ErrorMessageTemplate;
            var emptyResponseMessage = options.EmptyResponseMessage;
            var onChunk = completion.OnChunk ?? throw new ArgumentException("A streaming callback is required.", nameof(completion));
            bool usesChatGptPlan = options.UsesChatGptPlan;
            bool allowExplicitPromptCaching = options.AllowExplicitPromptCaching && !options.UseAppendOnlyInput && !usesChatGptPlan;
            cancellationToken.ThrowIfCancellationRequested();

            // SIWC puts tool definitions in the input prefix. Discovery order can vary across requests.
            if (usesChatGptPlan && tools is { Count: > 1 })
                tools = tools.OrderBy(tool => tool.Name, StringComparer.Ordinal).ToArray();

            string requestUrl = BuildRequestUrl(endpoint);
            var payload = BuildPayload(
                model,
                systemPrompt,
                userContent,
                outputLimit,
                reasoningEffort,
                attachments,
                tools,
                stream: true,
                allowExplicitPromptCaching: allowExplicitPromptCaching);

            if (usesChatGptPlan)
            {
                payload["store"] = false;
            }

            using var response = await SendCompletionAsync(httpClient, completion, requestUrl, payload, options);
            if (!response.IsSuccessStatusCode)
            {
                if (usesChatGptPlan)
                    throw await OpenAIChatGptSession.CreateInferenceErrorAsync(response, cancellationToken);

                string errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
                throw new LlmHttpException(response, string.Format(
                    errorMessageTemplate,
                    response.StatusCode,
                    errorBody));
            }

            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            // SIWC failures need their structured codes and request ID before they are translated.
            using var reader = new LlmSseReader(stream, validateCompletion: !usesChatGptPlan);
            var toolAccumulator = new StreamToolCallAccumulator();
            bool hasToolCalls = false;
            var completedItems = new SortedDictionary<int, JsonElement>();
            JsonElement[]? finalItems = null;
            bool canCapture = true;
            bool receivedCompletion = false;

            while (!usesChatGptPlan || !receivedCompletion)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? line = await reader.ReadLineAsync(cancellationToken);
                if (line == null)
                {
                    break;
                }

                string trimmed = line.Trim();
                if (string.IsNullOrEmpty(trimmed) ||
                    !trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string data = trimmed.Substring(5).Trim();
                if (data == "[DONE]")
                {
                    break;
                }

                try
                {
                    using var document = JsonDocument.Parse(data);
                    JsonElement root = document.RootElement;
                    string eventType = root.TryGetProperty("type", out var typeProperty)
                        ? typeProperty.GetString() ?? string.Empty
                        : string.Empty;

                    switch (eventType)
                    {
                        case "response.output_text.delta":
                            if (root.TryGetProperty("delta", out var textDelta) &&
                                textDelta.ValueKind == JsonValueKind.String)
                            {
                                string? text = textDelta.GetString();
                                if (!string.IsNullOrEmpty(text))
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    await onChunk(text);
                                }
                            }
                            break;

                        case "response.reasoning_summary_text.delta":
                        case "response.reasoning_text.delta":
                            if (onReasoning != null &&
                                root.TryGetProperty("delta", out var reasoningDelta) &&
                                reasoningDelta.ValueKind == JsonValueKind.String)
                            {
                                string? reasoningText = reasoningDelta.GetString();
                                if (!string.IsNullOrEmpty(reasoningText))
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    await onReasoning(reasoningText);
                                }
                            }
                            break;

                        case "response.output_item.added":
                            if (root.TryGetProperty("item", out var item) &&
                                item.ValueKind == JsonValueKind.Object &&
                                item.TryGetProperty("type", out var itemType) &&
                                itemType.GetString() == "function_call")
                            {
                                if (!hasToolCalls)
                                {
                                    hasToolCalls = true;
                                    if (onNativeToolCall != null)
                                    {
                                        await onNativeToolCall();
                                    }
                                }

                                if (completion.Reasoning != null || usesChatGptPlan) break;

                                string name = item.TryGetProperty("name", out var nameProperty)
                                    ? nameProperty.GetString() ?? string.Empty
                                    : string.Empty;
                                if (!string.IsNullOrEmpty(name))
                                {
                                    toolAccumulator.Name += name;
                                    if (!toolAccumulator.SentStartTag)
                                    {
                                        toolAccumulator.SentStartTag = true;
                                        await onChunk($"<tool_call>{{\"name\":{JsonSerializer.Serialize(name)}");
                                    }
                                    else
                                    {
                                        await onChunk(name);
                                    }
                                }
                            }
                            break;

                        case "response.output_item.done":
                            if ((completion.Reasoning != null || usesChatGptPlan) &&
                                root.TryGetProperty("output_index", out var outputIndex) && outputIndex.TryGetInt32(out int index) &&
                                root.TryGetProperty("item", out var completedItem))
                            {
                                completedItems[index] = completedItem.Clone();
                            }
                            break;

                        case "response.completed":
                            receivedCompletion = true;
                            if ((completion.Reasoning != null || usesChatGptPlan) && root.TryGetProperty("response", out var completed) &&
                                completed.TryGetProperty("output", out var finalOutput) && finalOutput.ValueKind == JsonValueKind.Array)
                            {
                                finalItems = finalOutput.EnumerateArray().Select(item => item.Clone()).ToArray();
                            }
                            await ReportUsageIfPresentAsync(root, onUsage);
                            break;

                        case "response.failed":
                        case "response.incomplete":
                            canCapture = false;
                            await ReportUsageIfPresentAsync(root, onUsage);
                            ThrowIfResponseTruncated(root);
                            if (usesChatGptPlan)
                                throw ChatGptStreamError(root, eventType, response);
                            break;

                        case "error" when usesChatGptPlan:
                            throw ChatGptStreamError(root, eventType, response);

                        case "response.function_call_arguments.delta":
                            if (completion.Reasoning != null || usesChatGptPlan)
                            {
                                if (completion.OnBufferedNativeToolCall is { } buffered &&
                                    root.TryGetProperty("delta", out var argumentChunk) && argumentChunk.ValueKind == JsonValueKind.String)
                                {
                                    await buffered(argumentChunk.GetString()!);
                                }
                                break;
                            }
                            if (root.TryGetProperty("delta", out var argumentsDelta) &&
                                argumentsDelta.ValueKind == JsonValueKind.String)
                            {
                                string argumentsChunk = argumentsDelta.GetString() ?? string.Empty;
                                if (!string.IsNullOrEmpty(argumentsChunk))
                                {
                                    toolAccumulator.Arguments.Append(argumentsChunk);
                                    if (!toolAccumulator.SentStartTag)
                                    {
                                        toolAccumulator.SentStartTag = true;
                                        await onChunk("<tool_call>{\"name\":\"\",\"arguments\":");
                                        toolAccumulator.SentArgumentsHeader = true;
                                    }
                                    else if (!toolAccumulator.SentArgumentsHeader)
                                    {
                                        toolAccumulator.SentArgumentsHeader = true;
                                        await onChunk("\",\"arguments\":");
                                    }

                                    await onChunk(argumentsChunk);
                                }
                            }
                            break;

                        default:
                            await ReportUsageIfPresentAsync(root, onUsage);
                            ThrowIfResponseTruncated(root);
                            break;
                    }
                }
                catch (JsonException)
                {
                }
            }

            if (usesChatGptPlan && !receivedCompletion)
                throw OpenAIChatGptOAuth.Error("ChatGptOAuthInterrupted", "The ChatGPT response stream ended before completion.");

            if (completion.Reasoning != null)
            {
                LlmNativeTurn? turn = canCapture
                    ? CaptureTurn(completion, ResolveOutput(finalItems, completedItems)) : null;
                if (turn is { Calls.Count: > 0 })
                {
                    if (!hasToolCalls && onNativeToolCall != null) await onNativeToolCall();
                    await onChunk("\n\n" + LlmNativeTurn.FormatCalls(turn.Calls));
                }
                return;
            }

            if (usesChatGptPlan)
            {
                var calls = (finalItems ?? completedItems.Values.ToArray())
                    .Where(item => LlmNativeCall.ReadString(item, "type") == "function_call")
                    .Select(item => LlmNativeCall.Read(completion.Tools, item, "call_id", "arguments"))
                    .OfType<LlmNativeCall>();
                string toolCalls = LlmNativeTurn.FormatCalls(calls);
                if (toolCalls.Length > 0)
                {
                    if (!hasToolCalls && onNativeToolCall != null) await onNativeToolCall();
                    await onChunk("\n\n" + toolCalls);
                }
                return;
            }

            if (hasToolCalls)
            {
                if (!toolAccumulator.SentStartTag)
                {
                    await onChunk("<tool_call>{\"name\":\"\",\"arguments\":{}");
                }
                else if (!toolAccumulator.SentArgumentsHeader)
                {
                    await onChunk("\",\"arguments\":{}");
                }

                await onChunk("}</tool_call>");
            }
        }

        public static string? GetReasoningEffort(string thinkingLevel)
        {
            string level = LlmThinkingLevelMapper.Normalize(thinkingLevel);
            if (level == LlmThinkingLevelMapper.DefaultLevel)
            {
                return null;
            }

            if (LlmThinkingLevelMapper.IsThinkingOff(level))
            {
                return "none";
            }

            return level switch
            {
                "minimal" or "low" or "medium" or "high" or "xhigh" or "max" => level,
                _ => null
            };
        }

        private static Task<HttpResponseMessage> SendCompletionAsync(HttpClient client, LlmCompletionRequest completion,
            string requestUrl, Dictionary<string, object> payload, LlmResponsesOptions options)
        {
            bool useAppendOnlyInput = options.UseAppendOnlyInput || options.UsesChatGptPlan;
            JsonElement? planTools = null;
            string currentTime = string.Empty;
            string requestSuffix = string.Empty;
            bool tryExplicitCache = useAppendOnlyInput && options.AllowExplicitPromptCaching &&
                SupportsExplicitPromptCaching(completion.Model);
            var cacheScope = (requestUrl, completion.Model, completion.CredentialScope);
            string history = completion.UserContent;
            if (options.UsesChatGptPlan && payload.Remove("tools", out var tools))
                planTools = JsonSerializer.SerializeToElement(new { type = "additional_tools", role = "developer", tools });

            if (useAppendOnlyInput)
            {
                payload.Remove("instructions");
                payload.Remove("prompt_cache_options");
                if (completion.AgentPromptBoundaries is { } boundaries)
                {
                    history = completion.UserContent[..boundaries.TimeStart];
                    currentTime = completion.UserContent[boundaries.TimeStart..boundaries.TimeEnd];
                    requestSuffix = completion.UserContent[boundaries.TimeEnd..];
                }
                payload["input"] = BuildAppendOnlyHistory(history, includeImages: true);
                payload["prompt_cache_key"] = BuildAppendOnlyCacheKey(completion);
            }

            JsonElement[] BuildAppendOnlyHistory(string text, bool includeImages)
            {
                var images = includeImages ? completion.Attachments : null;
                if (completion.AgentPromptBoundaries is { } boundaries && text == history)
                    return [..BuildInputArray(text[..boundaries.SnapshotStart], images), ..BuildInputArray(text[boundaries.SnapshotStart..], null)];

                return BuildInputArray(text, images);
            }

            async Task<HttpResponseMessage> SendRequestAsync(PromptCacheFeatures cacheFeatures)
            {
                var requestPayload = payload;
                if (useAppendOnlyInput)
                {
                    requestPayload = new(payload)
                    {
                        ["input"] = BuildAppendOnlyInput(completion, (JsonElement[])payload["input"], planTools,
                            requestSuffix, currentTime, cacheFeatures)
                    };
                    if (cacheFeatures.HasFlag(PromptCacheFeatures.ExplicitOnly))
                        requestPayload["prompt_cache_options"] = new { mode = "explicit" };
                }
                using var request = CreateRequest(requestUrl, completion.ApiKey, requestPayload, options.ConfigureRequest);
                if (options.UsesChatGptPlan && !string.IsNullOrWhiteSpace(completion.SessionId) &&
                    requestPayload.TryGetValue("prompt_cache_key", out var key) && key is string affinity)
                {
                    // ChatGPT uses the session header for cache affinity. Use the same opaque ID as the body key.
                    request.Headers.TryAddWithoutValidation("session-id", affinity);
                    request.Headers.TryAddWithoutValidation("thread-id", affinity);
                    request.Headers.TryAddWithoutValidation("x-client-request-id", affinity);
                }
                return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, completion.CancellationToken);
            }

            async Task<HttpResponseMessage> SendAsync()
            {
                PromptCacheFeatures initial = options.UsesChatGptPlan ? PromptCacheFeatures.All :
                    PromptCacheFeatures.MessageBreakpoints | PromptCacheFeatures.ExplicitOnly;
                PromptCacheFeatures features = tryExplicitCache
                    ? CacheFeatures.GetValueOrDefault(cacheScope, initial)
                    : PromptCacheFeatures.None;
                while (true)
                {
                    completion.CancellationToken.ThrowIfCancellationRequested();
                    HttpResponseMessage response = await SendRequestAsync(features);
                    if (features == PromptCacheFeatures.None || response.StatusCode != HttpStatusCode.BadRequest)
                        return response;

                    PromptCacheFeatures fallback;
                    try
                    {
                        string errorBody = await response.Content.ReadAsStringAsync(completion.CancellationToken);
                        fallback = GetPromptCacheFallback(errorBody, features);
                    }
                    catch
                    {
                        response.Dispose();
                        throw;
                    }

                    if (fallback == features) return response;

                    // The request was rejected before generation. Keep the exchange and cache key.
                    response.Dispose();
                    features = CacheFeatures.AddOrUpdate(cacheScope, fallback, (_, known) => known & fallback);
                }
            }

            JsonElement[]? cachedInput = completion.Reasoning != null && !useAppendOnlyInput && payload.ContainsKey("prompt_cache_options")
                ? JsonSerializer.SerializeToElement(payload["input"]).EnumerateArray().ToArray() : null;
            return options.RetryContextLengthWithSmallerOutput
                ? LlmContextLengthRetry.SendAsync(payload, "max_output_tokens", SendPreparedAsync, completion.CancellationToken)
                : SendPreparedAsync();

            Task<HttpResponseMessage> SendPreparedAsync()
            {
                if (completion.Reasoning is not { } reasoning) return SendAsync();

                // Keep workspace snapshots in their original messages and append a new one only when it changes.
                return reasoning.SendAsync(completion with { UserContent = history }, requestUrl, LlmApiTypes.Responses,
                    useAppendOnlyInput ? BuildAppendOnlyHistory : (text, images) => cachedInput != null && text == completion.UserContent
                        ? cachedInput : BuildInputArray(text, images ? completion.Attachments : null),
                    (exchange, include) =>
                    {
                        payload["input"] = exchange.Input;
                        if (include)
                        {
                            payload["include"] = new[] { "reasoning.encrypted_content" };
                        }
                        else
                        {
                            payload.Remove("include");
                        }
                        return SendAsync();
                    }, requestEncryptedContent: true, separateTransientContext: useAppendOnlyInput);
            }
        }

        private static PromptCacheFeatures GetPromptCacheFallback(string errorBody, PromptCacheFeatures features)
        {
            try
            {
                using var json = JsonDocument.Parse(errorBody);
                if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("error", out var error))
                    return features;

                string? parameter = LlmNativeCall.ReadString(error, "param");
                string? code = LlmNativeCall.ReadString(error, "code");
                string? message = LlmNativeCall.ReadString(error, "message");
                bool breakpoint = parameter is "prompt_cache_breakpoint" ||
                    parameter?.EndsWith(".prompt_cache_breakpoint", StringComparison.Ordinal) == true;
                bool unsupported = code is "unsupported_parameter" or "unknown_parameter" or "subscription_sharing_unsupported_capability" ||
                    code is "invalid_parameter" or "invalid_request_error" or null &&
                    (message?.Contains("not supported", StringComparison.OrdinalIgnoreCase) == true ||
                        message?.Contains("unsupported", StringComparison.OrdinalIgnoreCase) == true);

                if (features.HasFlag(PromptCacheFeatures.ToolResultBreakpoints) && parameter != null &&
                    (parameter.StartsWith("input[", StringComparison.Ordinal) || parameter.StartsWith("input.", StringComparison.Ordinal)) &&
                    (parameter.EndsWith(".output", StringComparison.Ordinal) || parameter.Contains(".output[", StringComparison.Ordinal) ||
                        parameter.Contains(".output.", StringComparison.Ordinal)) && (code == "invalid_type" || unsupported))
                {
                    // Implicit mode can still cache at the end of a tool result when its explicit marker is rejected.
                    return features & ~(PromptCacheFeatures.ToolResultBreakpoints | PromptCacheFeatures.ExplicitOnly);
                }

                if (!unsupported) return features;
                if (breakpoint) return PromptCacheFeatures.None;
                return parameter == "prompt_cache_options" ? features & ~PromptCacheFeatures.ExplicitOnly : features;
            }
            catch (JsonException)
            {
                return features;
            }
        }

        private static JsonElement[] BuildInputArray(string text, IReadOnlyList<LlmMessageAttachment>? attachments)
        {
            var input = BuildInput(text, attachments);
            return input is string plain
                ? [JsonSerializer.SerializeToElement(new { role = "user", content = plain })]
                : JsonSerializer.SerializeToElement(input).EnumerateArray().ToArray();
        }

        private static string BuildAppendOnlyCacheKey(LlmCompletionRequest completion)
        {
            string scope = completion.SessionId ?? completion.SystemPrompt;
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{completion.CredentialScope}\n{completion.Model}\n{scope}"));
            return "txtaieditor:" + Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
        }

        private static List<JsonElement> BuildAppendOnlyInput(LlmCompletionRequest completion, JsonElement[] history,
            JsonElement? tools, string requestSuffix, string currentTime, PromptCacheFeatures cacheFeatures)
        {
            bool addBreakpoints = cacheFeatures.HasFlag(PromptCacheFeatures.MessageBreakpoints);
            bool markToolResults = cacheFeatures.HasFlag(PromptCacheFeatures.ToolResultBreakpoints);
            var input = new List<JsonElement>(history.Length + 3);
            if (!string.IsNullOrWhiteSpace(completion.SystemPrompt))
                input.Add(BuildInputMessage("developer", (object[])[BuildPromptCachingTextBlock(completion.SystemPrompt, addBreakpoints)]));
            if (tools is { } declaration) input.Add(declaration);

            for (int itemIndex = 0; itemIndex < history.Length; itemIndex++)
            {
                JsonElement item = history[itemIndex];
                if (markToolResults && LlmNativeCall.ReadString(item, "type") == "function_call_output" &&
                    (itemIndex + 1 == history.Length || LlmNativeCall.ReadString(history[itemIndex + 1], "type") != "function_call_output") &&
                    LlmNativeCall.ReadString(item, "output") is { Length: > 0 } result)
                {
                    // Keep this boundary when the next assistant/user input is appended.
                    var marked = item.EnumerateObject().ToDictionary(property => property.Name, property => (object)property.Value);
                    marked["output"] = new[] { BuildPromptCachingTextBlock(result, addBreakpoint: true) };
                    input.Add(JsonSerializer.SerializeToElement(marked));
                    continue;
                }

                if (addBreakpoints && completion.AgentPromptBoundaries is { } boundaries &&
                    LlmNativeCall.ReadString(item, "role") == "user" && item.TryGetProperty("content", out var content))
                {
                    var textPart = content.ValueKind == JsonValueKind.Array ? content.EnumerateArray().FirstOrDefault() : content;
                    string? text = textPart.ValueKind == JsonValueKind.String ? textPart.GetString() : LlmNativeCall.ReadString(textPart, "text");
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        var blocks = new List<object>();
                        if (text.StartsWith("[Fixed prompt context]", StringComparison.Ordinal) && boundaries.HistoryStart <= text.Length)
                        {
                            blocks.Add(BuildPromptCachingTextBlock(text[..boundaries.HistoryStart], addBreakpoint: true));
                            text = text[boundaries.HistoryStart..];
                        }
                        else if (text.AsSpan().TrimStart().StartsWith("[Transient suffix]", StringComparison.Ordinal))
                        {
                            int headerEnd = text.IndexOf('\n', text.IndexOf("[Transient suffix]", StringComparison.Ordinal)) + 1;
                            if (headerEnd > 0)
                            {
                                blocks.Add(BuildPromptCachingTextBlock(text[..headerEnd], addBreakpoint: true));
                                text = text[headerEnd..];
                            }
                        }
                        var conversation = SplitConversationBlocks(text);
                        for (int index = 0; index < conversation.Count; index++)
                            blocks.Add(BuildPromptCachingTextBlock(conversation[index], addBreakpoint: index == 0 || index >= conversation.Count - 48));
                        if (content.ValueKind == JsonValueKind.Array)
                            blocks.AddRange(content.EnumerateArray().Skip(1).Select(part => (object)part));
                        input.Add(BuildInputMessage("user", blocks));
                        continue;
                    }
                }
                input.Add(item);
            }

            if (!string.IsNullOrWhiteSpace(requestSuffix))
                input.AddRange(BuildInputArray(requestSuffix, null));
            // A later developer message is outside the automatic cache boundary.
            if (currentTime.Length > 0)
                input.Add(BuildInputMessage("developer", (object[])[BuildPromptCachingTextBlock(currentTime, addBreakpoint: false)]));
            return input;
        }

        private static JsonElement BuildInputMessage(string role, IReadOnlyList<object> blocks) =>
            JsonSerializer.SerializeToElement(new { type = "message", role, content = blocks });

        private static LlmRequestException ChatGptStreamError(JsonElement root, string eventType, HttpResponseMessage response)
        {
            JsonElement details = root.TryGetProperty("response", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : root;
            JsonElement error = details.TryGetProperty("error", out var nestedError) ? nestedError : details;
            string? code = LlmNativeCall.ReadString(error, "code");
            string? message = LlmNativeCall.ReadString(error, "message");
            if (code == "subscription_sharing_usage_limit_exceeded")
                message = OpenAIChatGptSession.UsageLimitMessage();
            if (message == null && details.TryGetProperty("incomplete_details", out var incomplete))
                message = LlmNativeCall.ReadString(incomplete, "reason");
            string label = string.Format(LocalizedServiceMessages.Get("ChatGptOAuthStreamFailed", "ChatGPT response did not complete ({0})."), code ?? eventType);
            string requestId = response.Headers.TryGetValues("x-request-id", out var ids) ? ids.FirstOrDefault() ?? string.Empty : string.Empty;
            string diagnostic = string.IsNullOrEmpty(requestId) ? string.Empty : $" [request ID: {requestId}]";
            return new LlmRequestException($"{label} {message}{diagnostic}".TrimEnd());
        }

        private static IEnumerable<JsonElement> ResolveOutput(JsonElement[]? finalItems,
            SortedDictionary<int, JsonElement> completedItems)
        {
            if (finalItems is not { Length: > 0 }) return completedItems.Values;

            // Some compatible streams include the encrypted field only on the item event.
            for (int index = 0; index < finalItems.Length; index++)
            {
                JsonElement item = finalItems[index];
                if (LlmNativeCall.ReadString(item, "type") == "reasoning" &&
                    string.IsNullOrEmpty(LlmNativeCall.ReadString(item, "encrypted_content")) &&
                    completedItems.TryGetValue(index, out var completed) &&
                    LlmNativeCall.ReadString(item, "id") == LlmNativeCall.ReadString(completed, "id") &&
                    !string.IsNullOrEmpty(LlmNativeCall.ReadString(completed, "encrypted_content")))
                {
                    finalItems[index] = completed;
                }
            }
            return finalItems;
        }

        private static LlmNativeTurn? CaptureTurn(LlmCompletionRequest completion, IEnumerable<JsonElement> items)
        {
            if (completion.Reasoning is not { } reasoning) return null;

            var output = new List<JsonElement>();
            var calls = new List<LlmNativeCall>();
            foreach (JsonElement item in items)
            {
                if (item.TryGetProperty("type", out var type))
                {
                    if (type.ValueEquals("reasoning") &&
                        string.IsNullOrEmpty(LlmNativeCall.ReadString(item, "encrypted_content")))
                    {
                        continue;
                    }
                    if (type.ValueEquals("function_call"))
                    {
                        var call = LlmNativeCall.Read(completion.Tools, item, "call_id", "arguments");
                        if (call == null) return null;
                        calls.Add(call);
                    }
                }
                output.Add(item.Clone());
            }
            return reasoning.Capture(output.ToArray(), calls);
        }

        private static HttpRequestMessage CreateRequest(
            string requestUrl,
            string apiKey,
            Dictionary<string, object> payload,
            Action<HttpRequestMessage>? configureRequest)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, requestUrl);
            AddAuthorization(request, apiKey);
            configureRequest?.Invoke(request);
            request.Content = new StringContent(
                JsonSerializer.Serialize(payload),
                Encoding.UTF8,
                "application/json");
            return request;
        }

        private static Dictionary<string, object> BuildPayload(
            string model,
            string systemPrompt,
            string userContent,
            int outputLimit,
            string? reasoningEffort,
            IReadOnlyList<LlmMessageAttachment>? attachments,
            IReadOnlyList<LlmTool>? tools,
            bool stream,
            bool allowExplicitPromptCaching)
        {
            PromptSections promptSections = default;
            bool usePromptCaching = allowExplicitPromptCaching &&
                SupportsExplicitPromptCaching(model) &&
                TrySplitPromptSections(
                    userContent,
                    out promptSections);
            var payload = new Dictionary<string, object>
            {
                ["model"] = model,
                ["instructions"] = systemPrompt,
                ["input"] = usePromptCaching
                    ? BuildPromptCachingInput(promptSections, attachments)
                    : BuildInput(userContent, attachments),
                ["prompt_cache_key"] = BuildPromptCacheKey(
                    model,
                    systemPrompt,
                    userContent)
            };

            if (usePromptCaching)
            {
                payload["prompt_cache_options"] = new Dictionary<string, object>
                {
                    ["mode"] = "explicit"
                };
            }

            if (outputLimit > 0)
            {
                payload["max_output_tokens"] = outputLimit;
            }

            if (stream)
            {
                payload["stream"] = true;
            }

            if (!string.IsNullOrWhiteSpace(reasoningEffort))
            {
                payload["reasoning"] = new Dictionary<string, object>
                {
                    ["effort"] = reasoningEffort
                };
            }

            if (tools != null && tools.Count > 0)
            {
                var toolsList = new List<object>();
                foreach (var tool in tools)
                {
                    toolsList.Add(new
                    {
                        type = "function",
                        name = tool.Name,
                        description = tool.Description,
                        parameters = tool.Parameters
                    });
                }

                payload["tools"] = toolsList;
            }

            return payload;
        }

        private static object BuildPromptCachingInput(
            PromptSections sections,
            IReadOnlyList<LlmMessageAttachment>? attachments)
        {
            var parts = new List<object>
            {
                BuildPromptCachingTextBlock(sections.FixedContext, addBreakpoint: true)
            };

            foreach (string conversationBlock in SplitConversationBlocks(sections.Conversation))
            {
                parts.Add(BuildPromptCachingTextBlock(conversationBlock, addBreakpoint: true));
            }

            parts.Add(BuildPromptCachingTextBlock(
                sections.TransientSuffix,
                addBreakpoint: false));

            var images = attachments?.Where(a => a.IsImage && !string.IsNullOrWhiteSpace(a.Base64Data)).ToList();
            if (images != null)
            {
                foreach (var image in images)
                {
                    parts.Add(new
                    {
                        type = "input_image",
                        image_url = $"data:{image.MimeType};base64,{image.Base64Data}"
                    });
                }
            }

            return new[]
            {
                new { type = "message", role = "user", content = (object)parts }
            };
        }

        private static object BuildPromptCachingTextBlock(string text, bool addBreakpoint)
        {
            var block = new Dictionary<string, object>
            {
                ["type"] = "input_text",
                ["text"] = text
            };
            if (addBreakpoint)
            {
                block["prompt_cache_breakpoint"] = new Dictionary<string, object>
                {
                    ["mode"] = "explicit"
                };
            }

            return block;
        }

        private static IReadOnlyList<string> SplitConversationBlocks(string conversation)
        {
            var boundaryIndexes = new List<int> { 0 };
            int searchIndex = 0;
            while (TryFindConversationBoundary(conversation, searchIndex, out int boundaryIndex))
            {
                if (boundaryIndex > boundaryIndexes[^1])
                {
                    boundaryIndexes.Add(boundaryIndex);
                }

                searchIndex = boundaryIndex + 1;
            }

            var blocks = new List<string>(boundaryIndexes.Count);
            for (int i = 0; i < boundaryIndexes.Count; i++)
            {
                int startIndex = boundaryIndexes[i];
                int endIndex = i + 1 < boundaryIndexes.Count
                    ? boundaryIndexes[i + 1]
                    : conversation.Length;
                if (endIndex > startIndex)
                {
                    blocks.Add(conversation.Substring(startIndex, endIndex - startIndex));
                }
            }

            return blocks;
        }

        private static bool TryFindConversationBoundary(
            string conversation,
            int startIndex,
            out int boundaryIndex)
        {
            int lineStart = Math.Max(0, startIndex);
            if (lineStart > 0 && conversation[lineStart - 1] != '\n')
            {
                int nextLineIndex = conversation.IndexOf('\n', lineStart);
                lineStart = nextLineIndex < 0 ? conversation.Length : nextLineIndex + 1;
            }

            while (lineStart < conversation.Length)
            {
                if (IsConversationBoundaryLine(conversation, lineStart))
                {
                    boundaryIndex = lineStart;
                    return true;
                }

                int nextLineIndex = conversation.IndexOf('\n', lineStart);
                if (nextLineIndex < 0)
                {
                    break;
                }

                lineStart = nextLineIndex + 1;
            }

            boundaryIndex = -1;
            return false;
        }

        private static bool IsConversationBoundaryLine(string conversation, int lineStart)
        {
            foreach (string prefix in ConversationBoundaryPrefixes)
            {
                if (conversation.AsSpan(lineStart).StartsWith(
                    prefix.AsSpan(),
                    StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool TrySplitPromptSections(
            string userContent,
            out PromptSections sections)
        {
            const string appendOnlyMarker = "[Append-only conversation]";
            const string transientMarker = "[Transient suffix]";
            int appendOnlyIndex = userContent.IndexOf(appendOnlyMarker, StringComparison.Ordinal);
            int transientIndex = userContent.IndexOf(
                transientMarker,
                appendOnlyIndex < 0 ? 0 : appendOnlyIndex + appendOnlyMarker.Length,
                StringComparison.Ordinal);
            if (appendOnlyIndex < 0 || transientIndex < 0)
            {
                sections = default;
                return false;
            }

            sections = new PromptSections(
                userContent.Substring(0, appendOnlyIndex),
                userContent.Substring(appendOnlyIndex, transientIndex - appendOnlyIndex),
                userContent.Substring(transientIndex));
            return true;
        }

        private static bool SupportsExplicitPromptCaching(string model)
        {
            int modelIndex = model.IndexOf("gpt-", StringComparison.OrdinalIgnoreCase);
            if (modelIndex < 0)
            {
                return false;
            }

            string versionText = model.Substring(modelIndex + 4);
            int separatorIndex = versionText.IndexOfAny(new[] { '-', '/', ':' });
            if (separatorIndex >= 0)
            {
                versionText = versionText.Substring(0, separatorIndex);
            }

            string[] parts = versionText.Split('.');
            if (parts.Length == 0 || !int.TryParse(parts[0], out int major))
            {
                return false;
            }

            int minor = 0;
            if (parts.Length > 1 && !int.TryParse(parts[1], out minor))
            {
                return false;
            }

            return major > 5 || (major == 5 && minor >= 6);
        }

        private static string BuildPromptCacheKey(
            string model,
            string systemPrompt,
            PromptSections sections)
        {
            string conversationAnchor = GetInitialConversationAnchor(sections.Conversation);
            byte[] bytes = Encoding.UTF8.GetBytes(
                model + "\n" + systemPrompt + "\n" + sections.FixedContext + conversationAnchor);
            byte[] hash = SHA256.HashData(bytes);
            return "txtaieditor:" + Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
        }

        internal static string BuildPromptCacheKey(
            string model,
            string systemPrompt,
            string userContent)
        {
            if (TrySplitPromptSections(userContent, out PromptSections sections))
            {
                return BuildPromptCacheKey(model, systemPrompt, sections);
            }

            byte[] bytes = Encoding.UTF8.GetBytes(
                model + "\n" + systemPrompt + "\n" + userContent);
            byte[] hash = SHA256.HashData(bytes);
            return "txtaieditor:" + Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
        }

        private static string GetInitialConversationAnchor(string conversation)
        {
            int firstRoleIndex = FindRoleHeader(conversation, 0);
            if (firstRoleIndex < 0)
            {
                return conversation;
            }

            int nextRoleIndex = FindRoleHeader(conversation, firstRoleIndex + 1);
            string anchor = nextRoleIndex < 0
                ? conversation
                : conversation.Substring(0, nextRoleIndex);
            return anchor.TrimEnd();
        }

        private static int FindRoleHeader(string value, int startIndex)
        {
            string[] roleHeaders = { "[user]", "[assistant", "[tool" };
            int matchIndex = -1;
            foreach (string roleHeader in roleHeaders)
            {
                int candidate = value.IndexOf(roleHeader, startIndex, StringComparison.Ordinal);
                if (candidate >= 0 && (matchIndex < 0 || candidate < matchIndex))
                {
                    matchIndex = candidate;
                }
            }

            return matchIndex;
        }

        private readonly record struct PromptSections(
            string FixedContext,
            string Conversation,
            string TransientSuffix);

        private static object BuildInput(
            string userContent,
            IReadOnlyList<LlmMessageAttachment>? attachments)
        {
            var images = attachments?.Where(a => a.IsImage && !string.IsNullOrWhiteSpace(a.Base64Data)).ToList();
            if (images == null || images.Count == 0)
            {
                return userContent;
            }

            var parts = new List<object>
            {
                new { type = "input_text", text = userContent }
            };

            foreach (var image in images)
            {
                parts.Add(new
                {
                    type = "input_image",
                    image_url = $"data:{image.MimeType};base64,{image.Base64Data}"
                });
            }

            return new[]
            {
                new { role = "user", content = (object)parts }
            };
        }

        private static string BuildRequestUrl(string endpoint)
        {
            return string.IsNullOrWhiteSpace(endpoint)
                ? string.Empty
                : endpoint.Trim().TrimEnd('/') + "/responses";
        }

        private static void AddAuthorization(HttpRequestMessage request, string apiKey)
        {
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue(
                    "Bearer",
                    NormalizeBearerCredential(apiKey));
            }
        }

        private static bool? ClassifyProbeResponse(HttpStatusCode statusCode, string responseBody)
        {
            if (statusCode == HttpStatusCode.NotFound ||
                statusCode == HttpStatusCode.MethodNotAllowed ||
                statusCode == HttpStatusCode.NotImplemented)
            {
                return false;
            }

            if ((int)statusCode >= 200 && (int)statusCode < 300)
            {
                return true;
            }

            if (statusCode == HttpStatusCode.BadRequest ||
                statusCode == HttpStatusCode.UnprocessableEntity ||
                statusCode == HttpStatusCode.UnsupportedMediaType)
            {
                return true;
            }

            // Authentication, throttling, and server errors do not tell us whether
            // the route exists. Do not cache those results.
            _ = responseBody;
            return null;
        }

        private static async Task ReportUsageIfPresentAsync(
            JsonElement root,
            Func<LlmTokenUsage, Task>? onUsage)
        {
            await LlmUsageReporter.TryReportUsageAsync(root, onUsage);
            if (root.TryGetProperty("response", out var nested) &&
                nested.ValueKind == JsonValueKind.Object)
            {
                await LlmUsageReporter.TryReportUsageAsync(nested, onUsage);
            }
        }

        private static void ThrowIfResponseTruncated(JsonElement root)
        {
            JsonElement response = root;
            if (root.TryGetProperty("response", out var nested) &&
                nested.ValueKind == JsonValueKind.Object)
            {
                response = nested;
            }

            if (response.TryGetProperty("status", out var status) &&
                status.ValueKind == JsonValueKind.String &&
                status.GetString() == "incomplete" &&
                response.TryGetProperty("incomplete_details", out var details) &&
                details.ValueKind == JsonValueKind.Object &&
                details.TryGetProperty("reason", out var reason) &&
                reason.ValueKind == JsonValueKind.String &&
                reason.GetString() == "max_output_tokens")
            {
                throw new ResponseTruncatedException();
            }
        }

        private static string? ReadOutputText(JsonElement item)
        {
            if (!item.TryGetProperty("content", out var content))
            {
                return null;
            }

            if (content.ValueKind == JsonValueKind.String)
            {
                string plainText = content.GetString() ?? string.Empty;
                return string.IsNullOrEmpty(plainText) ? null : plainText;
            }

            if (content.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var builder = new StringBuilder();
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.Object ||
                    !part.TryGetProperty("type", out var typeProperty))
                {
                    continue;
                }

                string partType = typeProperty.GetString() ?? string.Empty;
                if ((partType == "output_text" || partType == "text") &&
                    part.TryGetProperty("text", out var textProperty) &&
                    textProperty.ValueKind == JsonValueKind.String)
                {
                    builder.Append(textProperty.GetString());
                }
            }

            return builder.Length > 0 ? builder.ToString() : null;
        }

        private static string? ReadReasoningSummary(JsonElement item)
        {
            if (!item.TryGetProperty("summary", out var summary))
            {
                return null;
            }

            if (summary.ValueKind == JsonValueKind.String)
            {
                return summary.GetString();
            }

            if (summary.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var builder = new StringBuilder();
            foreach (var entry in summary.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.Object &&
                    entry.TryGetProperty("type", out var typeProperty) &&
                    typeProperty.GetString() == "summary_text" &&
                    entry.TryGetProperty("text", out var textProperty) &&
                    textProperty.ValueKind == JsonValueKind.String)
                {
                    builder.Append(textProperty.GetString());
                }
            }

            return builder.Length > 0 ? builder.ToString() : null;
        }

        private static string NormalizeBearerCredential(string credential)
        {
            string value = (credential ?? string.Empty).Trim();
            const string bearerPrefix = "Bearer ";
            if (value.StartsWith(bearerPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return value.Substring(bearerPrefix.Length).Trim();
            }

            return value;
        }
    }
}
