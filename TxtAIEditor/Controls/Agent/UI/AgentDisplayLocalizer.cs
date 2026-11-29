using System;
using System.Collections.Generic;
using System.Linq;
using TxtAIEditor.Core.Services.LLM;

namespace TxtAIEditor.Controls
{
    internal sealed class AgentDisplayLocalizer
    {
        private static readonly string[] LegacyOutputPlaceholderPrefixes =
        {
            "대기 중...",
            "Waiting...",
            "待機中...",
            "等待中..."
        };

        private static readonly string[] LegacyActivityIdleValues =
        {
            "대기 중",
            "Idle",
            "待機中",
            "空闲",
            "闲置",
            "閒置"
        };

        private readonly Func<string, string, string> _getString;

        public AgentDisplayLocalizer(Func<string, string, string> getString)
        {
            _getString = getString;
        }

        public static AgentDisplayLocalizer CreateWithResourceLoader()
        {
            Microsoft.Windows.ApplicationModel.Resources.ResourceLoader? loader = null;
            try
            {
                loader = new Microsoft.Windows.ApplicationModel.Resources.ResourceLoader();
            }
            catch
            {
            }

            return new AgentDisplayLocalizer((key, fallback) =>
            {
                if (loader == null)
                {
                    return fallback;
                }

                try
                {
                    string value = loader.GetString(key);
                    return string.IsNullOrEmpty(value) ? fallback : value;
                }
                catch
                {
                    return fallback;
                }
            });
        }

        public string GetString(string key, string fallback) => _getString(key, fallback);

        public string LanguageCode
        {
            get
            {
                string code = GetString("AgentLanguageCode", "en-US").Trim();
                return string.IsNullOrWhiteSpace(code) ? "en-US" : code;
            }
        }

        public string OutputPlaceholder =>
            GetString("AgentOutputPlaceholder", "Waiting... Enter a task for the Agent.");

        public string ActivityIdle =>
            GetString("AgentActivityIdle", "Idle");

        public string FormatInlineTokenCount(long tokenCount)
        {
            return string.Format(
                GetString("AgentInlineTokenCountFormat", "{0:N0} tokens"),
                tokenCount);
        }

        public string FormatAttachmentCount(int count)
        {
            string key = count == 1
                ? "AgentAttachmentCountSingularFormat"
                : "AgentAttachmentCountFormat";
            string fallback = count == 1
                ? "{0:N0} attachment"
                : "{0:N0} attachments";

            return string.Format(GetString(key, fallback), count);
        }

        public string FormatCallingToolLabel(double estimatedTokens, TimeSpan elapsed) =>
            FormatActivityMetrics(GetString("AgentOutputCallingTool", "Calling tool"), estimatedTokens, elapsed);

        public string FormatThinkingLabel(double estimatedTokens, TimeSpan elapsed) =>
            FormatActivityMetrics(GetString("AgentActivityThinking", "생각중"), estimatedTokens, elapsed);

        private string FormatActivityMetrics(string label, double estimatedTokens, TimeSpan elapsed)
        {
            int tokenCount = (int)Math.Round(estimatedTokens);
            double seconds = elapsed.TotalSeconds;
            string rate = tokenCount > 0 && seconds > 0
                ? (estimatedTokens / seconds).ToString("0.0")
                : "—";
            return string.Format(
                GetString("AgentActivityThinkingMetricsFormat", "{0} ({1}, {2:0.0}s, {3} TPS)"),
                label,
                FormatInlineTokenCount(tokenCount),
                seconds,
                rate);
        }

        public string FormatLlmTokenUsage(LlmTokenUsage usage)
        {
            string prompt = FormatTokenValue(usage.PromptTokens);
            string completion = FormatTokenValue(usage.CompletionTokens);
            string total = FormatTokenValue(usage.TotalTokens);
            if (usage.CacheWriteTokens.HasValue)
            {
                return string.Format(
                    GetString("AgentLlmUsageWithCacheWritesFormat", "LLM usage: input {0} / output {1} / total {2} / cache read {3} / cache write {4} / cached {5}"),
                    prompt,
                    completion,
                    total,
                    FormatTokenValue(usage.CachedTokens),
                    FormatTokenValue(usage.CacheWriteTokens),
                    FormatTokenValue(usage.TotalCachedTokens));
            }

            if (usage.CachedTokens.HasValue)
            {
                return string.Format(
                    GetString("AgentLlmUsageWithCachedTokensFormat", "LLM usage: input {0} / output {1} / total {2} / cached {3}"),
                    prompt,
                    completion,
                    total,
                    FormatInlineTokenCount(usage.CachedTokens.Value));
            }

            return string.Format(
                GetString("AgentLlmUsageFormat", "LLM usage: input {0} / output {1} / total {2}"),
                prompt,
                completion,
                total);
        }

        private string FormatTokenValue(long? tokenCount)
        {
            return tokenCount.HasValue
                ? FormatInlineTokenCount(tokenCount.Value)
                : GetString("AgentUnknownTokenCount", "unknown");
        }

        public bool IsOutputPlaceholder(string text)
        {
            string trimmed = (text ?? string.Empty).TrimStart();
            return GetDelimitedValues("AgentOutputPlaceholderKnownPrefixes", OutputPlaceholder)
                .Concat(LegacyOutputPlaceholderPrefixes)
                .Distinct(StringComparer.Ordinal)
                .Any(prefix => trimmed.StartsWith(prefix, StringComparison.Ordinal));
        }

        public bool IsActivityIdle(string text)
        {
            string trimmed = (text ?? string.Empty).Trim();
            return GetDelimitedValues("AgentActivityIdleKnownValues", ActivityIdle)
                .Concat(LegacyActivityIdleValues)
                .Distinct(StringComparer.Ordinal)
                .Any(value => string.Equals(trimmed, value, StringComparison.Ordinal));
        }

        private IEnumerable<string> GetDelimitedValues(string key, string fallback)
        {
            string raw = GetString(key, fallback);
            return raw
                .Split('|', StringSplitOptions.RemoveEmptyEntries)
                .Select(value => value.Trim())
                .Where(value => value.Length > 0);
        }
    }
}
