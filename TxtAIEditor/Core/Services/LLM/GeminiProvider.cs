using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TxtAIEditor.Core.Interfaces;

namespace TxtAIEditor.Core.Services.LLM
{
    public class GeminiProvider : ILLMProvider
    {
        private readonly ILocalizationService _localizationService;

        private static readonly HttpClient _httpClient = AppHttpClients.Llm;

        private readonly bool _verbose;
        private readonly string _thinkingLevel;
        private readonly string _providerName;
        private string _accumulatedText = string.Empty;
        private int _lastProcessedIndex = 0;
        private bool _inThought = false;
        private string _thoughtBuffer = string.Empty;

        private static readonly Regex[] ThoughtRegexes = new[]
        {
            new Regex(@"<thought>(.*?)(?:</thought>|$)", RegexOptions.Singleline | RegexOptions.IgnoreCase),
            new Regex(@"<think>(.*?)(?:</think>|$)", RegexOptions.Singleline | RegexOptions.IgnoreCase),
            new Regex(@"<\|channel\>thought(.*?)(?:<channel\|>|$)", RegexOptions.Singleline | RegexOptions.IgnoreCase)
        };

        private bool HasThinking => !string.IsNullOrEmpty(_thinkingLevel) &&
                                    !_thinkingLevel.Equals("none", StringComparison.OrdinalIgnoreCase) &&
                                    !_thinkingLevel.Equals("default", StringComparison.OrdinalIgnoreCase) &&
                                    !_thinkingLevel.Equals("disabled", StringComparison.OrdinalIgnoreCase);

        public GeminiProvider(ILocalizationService localizationService, bool verbose = false, string thinkingLevel = "", string providerName = "Gemini")
        {
            _localizationService = localizationService;
            _verbose = verbose;
            _thinkingLevel = thinkingLevel ?? "";
            _providerName = providerName ?? "Gemini";
        }

        private async Task<(int context, int output)> GetTokenLimitsAsync(string model, CancellationToken cancellationToken)
        {
            var (context, output) = await ModelsDevCatalog.GetLimitsAsync(_providerName, model, cancellationToken);
            return (context, output > 0 ? output : 0);
        }

        private static bool IsGemma4(string model)
        {
            return !string.IsNullOrEmpty(model) && model.Contains("gemma-4", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsGeminiProvider(string? provider) =>
            provider?.Trim().ToLowerInvariant() is "google" or "gemini";

        internal static bool SupportsFunctionCalling(string? model)
        {
            string name = model?.Trim().ToLowerInvariant() ?? string.Empty;
            return (!name.Contains("gemma") || IsGemma4(name)) &&
                !name.Contains("-tts") && !name.Contains("-image") && !name.Contains("-live") && !name.Contains("-embedding");
        }

        private static GeminiFunctionCatalog? AddFunctionTools(
            Dictionary<string, object> payload, LlmCompletionRequest completion)
        {
            if (completion.Tools is not { Count: > 0 } tools)
            {
                return null;
            }

            var catalog = new GeminiFunctionCatalog(tools);
            payload["tools"] = catalog.GetTools();
            return catalog;
        }

        private static void CaptureTurn(LlmCompletionRequest completion, IReadOnlyList<JsonElement> parts,
            IReadOnlyList<LlmNativeCall> calls)
        {
            if (completion.Reasoning == null ||
                (calls.Count == 0 && parts.Any(part => part.TryGetProperty("functionCall", out _))))
            {
                return;
            }
            completion.Reasoning.Capture(
                [JsonSerializer.SerializeToElement(new { role = "model", parts })], calls);
        }

        internal Action<HttpRequestMessage>? ConfigureRequest { get; init; }
        internal bool UseBearerAuthentication { get; init; }

        private Task<HttpResponseMessage> SendCompletionAsync(LlmCompletionRequest completion, string baseUrl,
            string requestUrl, Dictionary<string, object> payload)
        {
            async Task<HttpResponseMessage> SendAsync()
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, requestUrl);
                if (UseBearerAuthentication)
                    request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", completion.ApiKey);
                else
                    request.Headers.Add("x-goog-api-key", completion.ApiKey);
                ConfigureRequest?.Invoke(request);
                request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, completion.CancellationToken);
            }

            return completion.Reasoning is not { } reasoning ? SendAsync() :
                reasoning.SendAsync(completion, baseUrl, LlmApiTypes.GeminiGenerateContent,
                    (text, images) => [JsonSerializer.SerializeToElement(new { role = "user", parts = BuildUserParts(text, images ? completion.Attachments : null) })],
                    (exchange, _) =>
                    {
                        payload["contents"] = exchange.Input;
                        return SendAsync();
                    });
        }

        private static bool IsTruncated(JsonElement candidate) =>
            candidate.TryGetProperty("finishReason", out var reason) && reason.ValueEquals("MAX_TOKENS");

        private static bool IsThought(JsonElement part) =>
            part.TryGetProperty("thought", out var thought) && thought.ValueKind == JsonValueKind.True;

        private static int EstimateTokenCount(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return 0;

            int cjkCount = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if ((c >= 0x3000 && c <= 0x9FFF) || (c >= 0xAC00 && c <= 0xD7AF))
                {
                    cjkCount++;
                }
            }

            int nonCjkLength = text.Length - cjkCount;
            double estimatedTokens = (cjkCount * 1.2) + (nonCjkLength / 4.0);
            return Math.Max(1, (int)Math.Round(estimatedTokens));
        }

        private string ProcessGemma4Thoughts(string text)
        {
            if (_verbose) return text;

            string result = text;
            foreach (var regex in ThoughtRegexes)
            {
                result = regex.Replace(result, match =>
                {
                    string thoughtContent = match.Groups[1].Value;
                    int tokenCount = EstimateTokenCount(thoughtContent);
                    return string.Format(_localizationService.GetString("GeminiThinkingFormat", "[Thinking: {0} tokens]\n\n"), tokenCount);
                });
            }
            return result;
        }

        private async Task ProcessGemma4StreamChunkAsync(
            string chunkText,
            Func<string, Task> onChunk,
            Func<string, Task>? onReasoning)
        {
            _accumulatedText += chunkText;

            string[] startTags = { "<thought>", "<think>", "<|channel>thought" };
            string[] endTags = { "</thought>", "</think>", "<channel|>" };

            while (_lastProcessedIndex < _accumulatedText.Length)
            {
                if (!_inThought)
                {
                    int earliestStartPos = -1;
                    int matchingTagLength = 0;

                    foreach (var tag in startTags)
                    {
                        int pos = _accumulatedText.IndexOf(tag, _lastProcessedIndex, StringComparison.OrdinalIgnoreCase);
                        if (pos >= 0)
                        {
                            if (earliestStartPos == -1 || pos < earliestStartPos)
                            {
                                earliestStartPos = pos;
                                matchingTagLength = tag.Length;
                            }
                        }
                    }

                    if (earliestStartPos >= 0)
                    {
                        if (earliestStartPos > _lastProcessedIndex)
                        {
                            string normalText = _accumulatedText.Substring(_lastProcessedIndex, earliestStartPos - _lastProcessedIndex);
                            await onChunk(normalText);
                        }

                        _inThought = true;
                        _thoughtBuffer = string.Empty;
                        _lastProcessedIndex = earliestStartPos + matchingTagLength;
                    }
                    else
                    {
                        int safeLength = _accumulatedText.Length - _lastProcessedIndex;
                        int holdBack = 0;
                        for (int i = 1; i <= Math.Min(17, safeLength); i++)
                        {
                            string endSubstring = _accumulatedText.Substring(_accumulatedText.Length - i);
                            if (startTags.Any(tag => tag.StartsWith(endSubstring, StringComparison.OrdinalIgnoreCase)))
                            {
                                holdBack = i;
                            }
                        }

                        int processEnd = _accumulatedText.Length - holdBack;
                        if (processEnd > _lastProcessedIndex)
                        {
                            string normalText = _accumulatedText.Substring(_lastProcessedIndex, processEnd - _lastProcessedIndex);
                            await onChunk(normalText);
                            _lastProcessedIndex = processEnd;
                        }
                        break;
                    }
                }
                else
                {
                    int earliestEndPos = -1;
                    int matchingTagLength = 0;

                    foreach (var tag in endTags)
                    {
                        int pos = _accumulatedText.IndexOf(tag, _lastProcessedIndex, StringComparison.OrdinalIgnoreCase);
                        if (pos >= 0)
                        {
                            if (earliestEndPos == -1 || pos < earliestEndPos)
                            {
                                earliestEndPos = pos;
                                matchingTagLength = tag.Length;
                            }
                        }
                    }

                    if (earliestEndPos >= 0)
                    {
                        _thoughtBuffer += _accumulatedText.Substring(_lastProcessedIndex, earliestEndPos - _lastProcessedIndex);
                        if (onReasoning != null && !string.IsNullOrEmpty(_thoughtBuffer))
                        {
                            await onReasoning(_thoughtBuffer);
                        }

                        _inThought = false;
                        _thoughtBuffer = string.Empty;
                        _lastProcessedIndex = earliestEndPos + matchingTagLength;
                    }
                    else
                    {
                        int safeLength = _accumulatedText.Length - _lastProcessedIndex;
                        int holdBack = 0;
                        for (int i = 1; i <= Math.Min(11, safeLength); i++)
                        {
                            string endSubstring = _accumulatedText.Substring(_accumulatedText.Length - i);
                            if (endTags.Any(tag => tag.StartsWith(endSubstring, StringComparison.OrdinalIgnoreCase)))
                            {
                                holdBack = i;
                            }
                        }

                        int processEnd = _accumulatedText.Length - holdBack;
                        if (processEnd > _lastProcessedIndex)
                        {
                            _thoughtBuffer += _accumulatedText.Substring(_lastProcessedIndex, processEnd - _lastProcessedIndex);
                            _lastProcessedIndex = processEnd;
                        }
                        break;
                    }
                }
            }
        }

        private async Task ProcessGemma4StreamPartsAsync(
            JsonElement parts,
            Func<string, Task> onChunk,
            Func<string, Task>? onReasoning)
        {
            foreach (var part in parts.EnumerateArray())
            {
                bool isThoughtPart = part.TryGetProperty("thought", out var thoughtProp) && thoughtProp.ValueKind == JsonValueKind.True;
                string partText = part.TryGetProperty("text", out var textProp) ? textProp.GetString() ?? string.Empty : string.Empty;

                if (string.IsNullOrEmpty(partText)) continue;

                if (isThoughtPart)
                {
                    if (onReasoning != null)
                    {
                        await onReasoning(partText);
                    }
                }
                else
                {
                    await ProcessGemma4StreamChunkAsync(partText, onChunk, onReasoning);
                }
            }
        }

        private async Task FlushGemma4StreamAsync(
            Func<string, Task> onChunk,
            Func<string, Task>? onReasoning)
        {
            if (_inThought)
            {
                if (_lastProcessedIndex < _accumulatedText.Length)
                {
                    _thoughtBuffer += _accumulatedText.Substring(_lastProcessedIndex);
                }
                if (onReasoning != null && !string.IsNullOrEmpty(_thoughtBuffer))
                {
                    await onReasoning(_thoughtBuffer);
                }
            }
            else
            {
                if (_lastProcessedIndex < _accumulatedText.Length)
                {
                    string normalText = _accumulatedText.Substring(_lastProcessedIndex);
                    await onChunk(normalText);
                }
            }
        }

        private string BuildGeminiUrl(string baseUrl, string model, bool stream)
        {
            string url;
            if (baseUrl.Contains("/v1beta/models") || baseUrl.Contains("/v1/models"))
            {
                url = $"{baseUrl}/{model}:{(stream ? "streamGenerateContent" : "generateContent")}";
            }
            else if (baseUrl.Contains("/v1beta") || baseUrl.Contains("/v1"))
            {
                url = $"{baseUrl}/models/{model}:{(stream ? "streamGenerateContent" : "generateContent")}";
            }
            else
            {
                url = $"{baseUrl}/v1beta/models/{model}:{(stream ? "streamGenerateContent" : "generateContent")}";
            }
            if (stream) url += "?alt=sse";
            return url;
        }

        private async Task<(Dictionary<string, object> Payload, GeminiFunctionCatalog? Functions)> BuildPayloadAsync(
            LlmCompletionRequest completion)
        {
            var model = completion.Model;
            bool supportsTools = SupportsFunctionCalling(model);
            var (contextLimit, outputLimit) = await GetTokenLimitsAsync(model, completion.CancellationToken);
            if (outputLimit <= 0) outputLimit = 65536;
            outputLimit = LlmTokenBudget.GetSafeMaxOutputTokens(
                contextLimit,
                outputLimit,
                completion.SystemPrompt,
                completion.UserContent,
                completion.Attachments,
                supportsTools ? completion.Tools : null);

            var generationConfigDict = new Dictionary<string, object>
            {
                ["maxOutputTokens"] = outputLimit
            };
            LlmRequestTuning.SetTemperature(generationConfigDict, 0.5);

            if (HasThinking)
            {
                string levelStr = _thinkingLevel.ToUpperInvariant();
                if (model.Contains("gemma", StringComparison.OrdinalIgnoreCase) && levelStr == "LOW")
                {
                    levelStr = "MINIMAL";
                }
                else if (levelStr == "XHIGH" || levelStr == "MAX")
                {
                    levelStr = "HIGH";
                }

                generationConfigDict["thinkingConfig"] = new Dictionary<string, object>
                {
                    ["thinkingLevel"] = levelStr
                };
            }

            var payload = new Dictionary<string, object>
            {
                ["contents"] = new[]
                {
                    new
                    {
                        role = "user",
                        parts = BuildUserParts(completion.UserContent, completion.Attachments)
                    }
                },
                ["systemInstruction"] = new
                {
                    parts = new[]
                    {
                        new { text = completion.SystemPrompt }
                    }
                },
                ["generationConfig"] = generationConfigDict
            };
            return (payload, supportsTools ? AddFunctionTools(payload, completion) : null);
        }

        public async Task<string> GenerateCompletionAsync(LlmCompletionRequest completion)
        {
            var endpoint = completion.Endpoint;
            var apiKey = completion.ApiKey;
            var model = completion.Model;
            var cancellationToken = completion.CancellationToken;
            var onUsage = completion.OnUsage;
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(apiKey))
                throw new ArgumentException(_localizationService.GetString("LlmErrorInvalidApiKey", "API Key가 유효하지 않습니다. 설정을 먼저 확인해 주십시오."));

            string baseUrl = string.IsNullOrWhiteSpace(endpoint) ? "https://generativelanguage.googleapis.com" : endpoint.TrimEnd('/');
            await LlmApiTypeReporter.ReportAsync(completion.OnApiType, LlmApiTypes.GeminiGenerateContent);
            string requestUrl = BuildGeminiUrl(baseUrl, model, false);
            var (payload, functionCatalog) = await BuildPayloadAsync(completion);

            {
                using (var response = await SendCompletionAsync(completion, baseUrl, requestUrl, payload))
                {
                    string responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
                    if (!response.IsSuccessStatusCode)
                    {
                        throw new LlmHttpException(response, string.Format(_localizationService.GetString("GeminiErrorApiCallFailed", "Google Gemini API 호출 실패 ({0}): {1}"), response.StatusCode, responseBody));
                    }

                    using (var doc = JsonDocument.Parse(responseBody))
                    {
                        var root = doc.RootElement;
                        await LlmUsageReporter.TryReportUsageAsync(root, onUsage);
                        if (root.TryGetProperty("candidates", out var candidates) && candidates.GetArrayLength() > 0)
                        {
                            var firstCandidate = candidates[0];
                            if (functionCatalog != null && IsTruncated(firstCandidate))
                            {
                                throw new ResponseTruncatedException();
                            }
                            if (firstCandidate.TryGetProperty("content", out var candidateContent) &&
                                candidateContent.TryGetProperty("parts", out var parts) && parts.GetArrayLength() > 0)
                            {
                                JsonElement[] modelParts = parts.EnumerateArray().ToArray();
                                IReadOnlyList<LlmNativeCall> nativeCalls = functionCatalog?.ReadCalls(modelParts) ?? [];
                                if (!IsTruncated(firstCandidate))
                                {
                                    CaptureTurn(completion, modelParts, nativeCalls);
                                }
                                if (nativeCalls.Count > 0)
                                {
                                    if (completion.OnNativeToolCall is { } notify) await notify();
                                    string text = string.Concat(modelParts.Where(part => !IsThought(part) &&
                                        part.TryGetProperty("text", out _)).Select(part => part.GetProperty("text").GetString()));
                                    string calls = LlmNativeTurn.FormatCalls(nativeCalls);
                                    return string.IsNullOrWhiteSpace(text) ? calls : text.TrimEnd() + "\n\n" + calls;
                                }

                                if (IsGemma4(model))
                                {
                                    var sb = new StringBuilder();
                                    var nativeThoughtSb = new StringBuilder();
                                    foreach (var part in parts.EnumerateArray())
                                    {
                                        bool isThoughtPart = part.TryGetProperty("thought", out var thoughtProp) && thoughtProp.ValueKind == JsonValueKind.True;
                                        string partText = part.TryGetProperty("text", out var textProp) ? textProp.GetString() ?? string.Empty : string.Empty;

                                        if (isThoughtPart)
                                        {
                                            if (_verbose)
                                            {
                                                sb.Append(partText);
                                            }
                                            else
                                            {
                                                nativeThoughtSb.Append(partText);
                                            }
                                        }
                                        else
                                        {
                                            if (nativeThoughtSb.Length > 0)
                                            {
                                                int tokenCount = EstimateTokenCount(nativeThoughtSb.ToString());
                                                sb.Append(string.Format(_localizationService.GetString("GeminiThinkingFormat", "[Thinking: {0} tokens]\n\n"), tokenCount));
                                                nativeThoughtSb.Clear();
                                            }
                                            sb.Append(partText);
                                        }
                                    }
                                    if (nativeThoughtSb.Length > 0)
                                    {
                                        int tokenCount = EstimateTokenCount(nativeThoughtSb.ToString());
                                        sb.Append(string.Format(_localizationService.GetString("GeminiThinkingFormat", "[Thinking: {0} tokens]\n\n"), tokenCount));
                                    }
                                    return ProcessGemma4Thoughts(sb.ToString());
                                }
                                else
                                {
                                    var answer = new StringBuilder();
                                    foreach (JsonElement part in parts.EnumerateArray())
                                    {
                                        if (!IsThought(part) && part.TryGetProperty("text", out var text))
                                        {
                                            answer.Append(text.GetString());
                                        }
                                    }
                                    if (answer.Length > 0)
                                    {
                                        return answer.ToString();
                                    }
                                }
                            }
                        }
                    }
                    
                    return _localizationService.GetString("GeminiErrorEmptyResponse", "Gemini AI로부터 빈 응답을 수신했습니다.");
                }
            }
        }

        public async Task GenerateCompletionStreamAsync(LlmCompletionRequest completion)
        {
            var endpoint = completion.Endpoint;
            var apiKey = completion.ApiKey;
            var model = completion.Model;
            var cancellationToken = completion.CancellationToken;
            var onUsage = completion.OnUsage;
            var onApiType = completion.OnApiType;
            var onReasoning = completion.OnReasoning;
            var onChunk = completion.OnChunk ?? throw new ArgumentException("A streaming callback is required.", nameof(completion));
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(apiKey))
                throw new ArgumentException(_localizationService.GetString("LlmErrorInvalidApiKey", "API Key가 유효하지 않습니다. 설정을 먼저 확인해 주십시오."));

            string baseUrl = string.IsNullOrWhiteSpace(endpoint) ? "https://generativelanguage.googleapis.com" : endpoint.TrimEnd('/');
            await LlmApiTypeReporter.ReportAsync(onApiType, LlmApiTypes.GeminiGenerateContent);
            string requestUrl = BuildGeminiUrl(baseUrl, model, true);

            var (payload, functionCatalog) = await BuildPayloadAsync(completion);

            {
                using (var response = await SendCompletionAsync(completion, baseUrl, requestUrl, payload))
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        string errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
                        throw new LlmHttpException(response, string.Format(_localizationService.GetString("GeminiErrorStreamCallFailed", "Google Gemini API 스트리밍 호출 실패 ({0}): {1}"), response.StatusCode, errorBody));
                    }

                    using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken))
                    using (var reader = new LlmSseReader(stream))
                    {
                        _accumulatedText = string.Empty;
                        _lastProcessedIndex = 0;
                        _inThought = false;
                        _thoughtBuffer = string.Empty;
                        bool usedThoughtAwareProcessing = false;
                        var modelParts = functionCatalog != null || completion.Reasoning != null ? new List<JsonElement>() : null;
                        bool hasAnswerText = false;
                        async Task EmitTextAsync(string text)
                        {
                            hasAnswerText |= !string.IsNullOrWhiteSpace(text);
                            await onChunk(text);
                        }
                        while (true)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            string? line = await reader.ReadLineAsync(cancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
                            if (line == null) break;
                            if (string.IsNullOrEmpty(line)) continue;
                            if (!line.StartsWith("data: ")) continue;

                            string data = line.Substring(6);

                            try
                            {
                                using (var doc = JsonDocument.Parse(data))
                                {
                                    var root = doc.RootElement;
                                    await LlmUsageReporter.TryReportUsageAsync(root, onUsage);
                                    if (root.TryGetProperty("candidates", out var candidates) && candidates.GetArrayLength() > 0)
                                    {
                                        var firstCandidate = candidates[0];
                                        if (modelParts != null && IsTruncated(firstCandidate))
                                        {
                                            throw new ResponseTruncatedException();
                                        }
                                        if (firstCandidate.TryGetProperty("content", out var candidateContent) &&
                                            candidateContent.TryGetProperty("parts", out var parts) && parts.GetArrayLength() > 0)
                                        {
                                            if (modelParts != null)
                                            {
                                                modelParts.AddRange(parts.EnumerateArray().Select(part => part.Clone()));
                                            }
                                            if (IsGemma4(model))
                                            {
                                                usedThoughtAwareProcessing = true;
                                                cancellationToken.ThrowIfCancellationRequested();
                                                await ProcessGemma4StreamPartsAsync(parts, EmitTextAsync, onReasoning);
                                            }
                                            else
                                            {
                                                foreach (JsonElement part in parts.EnumerateArray())
                                                {
                                                    if (!part.TryGetProperty("text", out var text) ||
                                                        text.GetString() is not { Length: > 0 } chunk)
                                                    {
                                                        continue;
                                                    }
                                                    cancellationToken.ThrowIfCancellationRequested();
                                                    if (!IsThought(part))
                                                    {
                                                        await EmitTextAsync(chunk);
                                                    }
                                                    else if (onReasoning != null)
                                                    {
                                                        await onReasoning(chunk);
                                                    }
                                                }
                                            }

                                            if (modelParts != null && completion.OnBufferedNativeToolCall is { } onBufferedNativeToolCall)
                                            {
                                                foreach (JsonElement part in parts.EnumerateArray())
                                                {
                                                    if (part.TryGetProperty("functionCall", out var call) &&
                                                        call.ValueKind == JsonValueKind.Object)
                                                    {
                                                        await onBufferedNativeToolCall(call.GetRawText());
                                                    }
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

                        if (usedThoughtAwareProcessing)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            await FlushGemma4StreamAsync(EmitTextAsync, onReasoning);
                        }
                        if (modelParts is { Count: > 0 })
                        {
                            IReadOnlyList<LlmNativeCall> calls = functionCatalog?.ReadCalls(modelParts) ?? [];
                            CaptureTurn(completion, modelParts, calls);
                            if (calls.Count > 0)
                            {
                                if (completion.OnNativeToolCall is { } notify) await notify();
                                await onChunk((hasAnswerText ? "\n\n" : string.Empty) + LlmNativeTurn.FormatCalls(calls));
                            }
                        }
                    }
                }
            }
        }

        private static object[] BuildUserParts(string userContent, IReadOnlyList<LlmMessageAttachment>? attachments)
        {
            var parts = new List<object>
            {
                new { text = userContent }
            };

            foreach (var image in attachments?.Where(a => a.IsImage && !string.IsNullOrWhiteSpace(a.Base64Data)) ?? Enumerable.Empty<LlmMessageAttachment>())
            {
                parts.Add(new
                {
                    inline_data = new
                    {
                        mime_type = image.MimeType,
                        data = image.Base64Data
                    }
                });
            }

            return parts.ToArray();
        }
    }
}
