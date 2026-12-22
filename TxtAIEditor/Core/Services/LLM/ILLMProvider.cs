using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TxtAIEditor.Core.Services.LLM
{
    public class ResponseTruncatedException : Exception
    {
        public ResponseTruncatedException() : base("Response truncated due to token limit.") { }
        public ResponseTruncatedException(string message) : base(message) { }
    }

    public class LlmTool
    {
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public object Parameters { get; set; } = new { type = "object", properties = new { } };
    }

    public sealed class LlmTokenUsage
    {
        public string Provider { get; init; } = string.Empty;
        public string Model { get; init; } = string.Empty;
        public DateTimeOffset? ObservedAt { get; init; }
        public int? PromptTokens { get; init; }
        public int? CompletionTokens { get; init; }
        public int? TotalTokens { get; init; }
        public int? CachedTokens { get; init; }
        public int? CacheWriteTokens { get; init; }

        public bool HasAny =>
            PromptTokens.HasValue ||
            CompletionTokens.HasValue ||
            TotalTokens.HasValue ||
            CachedTokens.HasValue ||
            CacheWriteTokens.HasValue;

        public static LlmTokenUsage? FromJson(JsonElement usage)
        {
            if (usage.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            int? promptTokens = GetInt32(usage, "prompt_tokens") ?? GetInt32(usage, "input_tokens") ??
                GetInt32(usage, "promptTokenCount");
            int? completionTokens = GetInt32(usage, "completion_tokens") ?? GetInt32(usage, "output_tokens") ??
                GetInt32(usage, "candidatesTokenCount");
            int? totalTokens = GetInt32(usage, "total_tokens") ?? GetInt32(usage, "totalTokenCount");
            int? openCodeCacheReads = null;
            if (usage.TryGetProperty("opencode", out var openCode) && openCode.ValueKind == JsonValueKind.Object &&
                openCode.TryGetProperty("tokens", out var tokens) && tokens.ValueKind == JsonValueKind.Object)
            {
                openCodeCacheReads = GetInt32(tokens, "cache_read");
                if (openCodeCacheReads is >= 0 && GetInt32(tokens, "input") is int uncached)
                {
                    // OpenCode's billed input excludes both reads and writes.
                    long meteredInput = (long)uncached + openCodeCacheReads.Value +
                        (GetInt32(tokens, "cache_write_5m") ?? 0) + (GetInt32(tokens, "cache_write_1h") ?? 0);
                    if (meteredInput is >= 0 and <= int.MaxValue && meteredInput > (promptTokens ?? -1))
                    {
                        promptTokens = (int)meteredInput;
                        if (completionTokens is >= 0 && meteredInput + completionTokens.Value <= int.MaxValue)
                            totalTokens = Math.Max(totalTokens ?? 0, (int)meteredInput + completionTokens.Value);
                    }
                }
            }

            var result = new LlmTokenUsage
            {
                PromptTokens = promptTokens,
                CompletionTokens = completionTokens,
                TotalTokens = totalTokens,
                CachedTokens =
                    openCodeCacheReads ??
                    GetNestedInt32(usage, "input_tokens_details", "cached_tokens") ??
                    GetNestedInt32(usage, "prompt_tokens_details", "cached_tokens") ??
                    GetNestedInt32(usage, "prompt_token_details", "cached_tokens") ??
                    GetInt32(usage, "cached_tokens") ??
                    GetInt32(usage, "prompt_cache_hit_tokens") ??
                    GetInt32(usage, "cache_read_input_tokens") ??
                    GetInt32(usage, "cachedContentTokenCount"),
                CacheWriteTokens =
                    GetNestedInt32(usage, "input_tokens_details", "cache_write_tokens") ??
                    GetNestedInt32(usage, "prompt_tokens_details", "cache_write_tokens")
            };

            return result.HasAny ? result : null;
        }

        public LlmTokenUsage WithContext(string provider, string model, DateTimeOffset observedAt)
        {
            return new LlmTokenUsage
            {
                Provider = provider ?? string.Empty,
                Model = model ?? string.Empty,
                ObservedAt = observedAt,
                PromptTokens = PromptTokens,
                CompletionTokens = CompletionTokens,
                TotalTokens = TotalTokens,
                CachedTokens = CachedTokens,
                CacheWriteTokens = CacheWriteTokens
            };
        }

        private static int? GetNestedInt32(JsonElement root, string objectName, string propertyName)
        {
            if (!root.TryGetProperty(objectName, out var container) ||
                container.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            return GetInt32(container, propertyName);
        }

        private static int? GetInt32(JsonElement root, string propertyName)
        {
            if (!root.TryGetProperty(propertyName, out var property))
            {
                return null;
            }

            if (property.ValueKind == JsonValueKind.Number &&
                property.TryGetInt32(out int value))
            {
                return value;
            }

            if (property.ValueKind == JsonValueKind.String &&
                int.TryParse(property.GetString(), out value))
            {
                return value;
            }

            return null;
        }
    }

    public sealed class LlmTokenUsageBucket
    {
        public string Provider { get; init; } = string.Empty;
        public string Model { get; init; } = string.Empty;
        public int RequestCount { get; init; }
        public long PromptTokens { get; init; }
        public long CacheEligiblePromptTokens { get; init; }
        public long CompletionTokens { get; init; }
        public long TotalTokens { get; init; }
        public long CachedTokens { get; init; }
    }

    public sealed class LlmTokenUsagePeriodBucket
    {
        public string Period { get; init; } = string.Empty;
        public int RequestCount { get; init; }
        public long PromptTokens { get; init; }
        public long CacheEligiblePromptTokens { get; init; }
        public long CompletionTokens { get; init; }
        public long TotalTokens { get; init; }
        public long CachedTokens { get; init; }
    }

    public sealed class LlmTokenUsageStats
    {
        public int RequestCount { get; init; }
        public long PromptTokens { get; init; }
        public long CacheEligiblePromptTokens { get; init; }
        public long CompletionTokens { get; init; }
        public long TotalTokens { get; init; }
        public long CachedTokens { get; init; }
        public LlmTokenUsage? LastUsage { get; init; }
        public IReadOnlyList<LlmTokenUsageBucket> ByProviderModel { get; init; } = Array.Empty<LlmTokenUsageBucket>();
        public IReadOnlyList<LlmTokenUsagePeriodBucket> ByDay { get; init; } = Array.Empty<LlmTokenUsagePeriodBucket>();
        public IReadOnlyList<LlmTokenUsagePeriodBucket> ByMonth { get; init; } = Array.Empty<LlmTokenUsagePeriodBucket>();

        public bool HasAny =>
            RequestCount > 0 ||
            PromptTokens > 0 ||
            CompletionTokens > 0 ||
            TotalTokens > 0 ||
            CachedTokens > 0;
    }

    internal static class LlmUsageReporter
    {
        public static async Task TryReportUsageAsync(JsonElement root, Func<LlmTokenUsage, Task>? onUsage)
        {
            if (onUsage == null ||
                root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (!root.TryGetProperty("usage", out var usageElement) &&
                !root.TryGetProperty("usageMetadata", out usageElement) &&
                root.TryGetProperty("message", out var messageElement) &&
                messageElement.ValueKind == JsonValueKind.Object)
            {
                messageElement.TryGetProperty("usage", out usageElement);
            }

            var usage = LlmTokenUsage.FromJson(usageElement);
            if (usage != null)
            {
                await onUsage(usage);
            }
        }
    }

    internal static class LlmApiTypes
    {
        public const string Responses = "/responses";
        public const string ChatCompletions = "/chat/completions";
        public const string AnthropicMessages = "/messages";
        public const string GeminiGenerateContent = "Gemini generateContent";
    }

    internal static class LlmApiTypeReporter
    {
        public static Task ReportAsync(Func<string, Task>? callback, string apiType)
        {
            return callback == null ? Task.CompletedTask : callback(apiType);
        }
    }

    public class StreamToolCallAccumulator
    {
        public string Name { get; set; } = string.Empty;
        public bool SentStartTag { get; set; }
        public bool SentArgumentsHeader { get; set; }
        public StringBuilder Arguments { get; } = new StringBuilder();
    }

    // Chat Completions can interleave fragments from several calls within and across deltas.
    internal sealed class ChatToolCallStream
    {
        private readonly SortedDictionary<int, StreamToolCallAccumulator> _calls = new();

        public void Append(JsonElement calls)
        {
            int position = 0;
            foreach (var call in calls.EnumerateArray())
            {
                int index = position++;
                if (call.TryGetProperty("index", out var key) && key.ValueKind == JsonValueKind.Number)
                {
                    index = key.GetInt32();
                }
                if (!call.TryGetProperty("function", out var function) || function.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                if (!_calls.TryGetValue(index, out var buffer))
                {
                    _calls[index] = buffer = new StreamToolCallAccumulator();
                }
                if (function.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                {
                    buffer.Name += name.GetString();
                }
                buffer.Arguments.Append(LlmToolCallTextFormatter.ReadArgumentsJson(function));
            }
        }

        public string Finish()
        {
            var result = new StringBuilder();
            foreach (var call in _calls.Values)
            {
                string args = call.Arguments.Length == 0 ? "{}" : call.Arguments.ToString();
                using var document = JsonDocument.Parse(args);
                if (string.IsNullOrWhiteSpace(call.Name) || document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw new JsonException("Invalid streamed function call.");
                }
                result.Append("<tool_call>{\"name\":").Append(JsonSerializer.Serialize(call.Name))
                    .Append(",\"arguments\":").Append(args).Append("}</tool_call>");
            }
            return result.ToString();
        }
    }

    internal static class LlmToolCallTextFormatter
    {
        public static string FormatFunctionToolCall(string functionName, string argumentsJson)
        {
            string nameJson = JsonSerializer.Serialize(functionName ?? string.Empty);
            string arguments = NormalizeArgumentsJson(argumentsJson);
            return $"<tool_call>{{\"name\":{nameJson},\"arguments\":{arguments}}}</tool_call>";
        }

        public static string FormatAssistantResponseWithFunctionToolCall(string? content, JsonElement toolCall)
        {
            if (!toolCall.TryGetProperty("function", out var function))
            {
                return content ?? string.Empty;
            }

            string functionName = function.TryGetProperty("name", out var nameProperty)
                ? nameProperty.GetString() ?? string.Empty
                : string.Empty;
            string argumentsJson = ReadArgumentsJson(function);
            string toolCallText = FormatFunctionToolCall(functionName, argumentsJson);

            if (string.IsNullOrWhiteSpace(content))
            {
                return toolCallText;
            }

            return content.TrimEnd() + Environment.NewLine + Environment.NewLine + toolCallText;
        }

        public static string ReadArgumentsJson(JsonElement function)
        {
            if (function.ValueKind != JsonValueKind.Object ||
                !function.TryGetProperty("arguments", out var argumentsProperty))
            {
                return string.Empty;
            }

            switch (argumentsProperty.ValueKind)
            {
                case JsonValueKind.String:
                    return argumentsProperty.GetString() ?? string.Empty;
                case JsonValueKind.Object:
                case JsonValueKind.Array:
                    return argumentsProperty.GetRawText();
                default:
                    return string.Empty;
            }
        }

        private static string NormalizeArgumentsJson(string argumentsJson)
        {
            string arguments = (argumentsJson ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(arguments))
            {
                return "{}";
            }

            try
            {
                using var document = JsonDocument.Parse(arguments);
                return document.RootElement.GetRawText();
            }
            catch
            {
                return "{}";
            }
        }
    }

    public interface ILLMProvider
    {
        Task<string> GenerateCompletionAsync(LlmCompletionRequest request);

        Task GenerateCompletionStreamAsync(LlmCompletionRequest request);
    }
}
