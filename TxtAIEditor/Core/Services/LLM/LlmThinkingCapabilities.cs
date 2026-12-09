using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

namespace TxtAIEditor.Core.Services.LLM
{
    /// <summary>API shape a provider uses when it sends the reasoning effort.</summary>
    internal enum LlmThinkingApiFormat
    {
        ChatCompletions,
        Responses,
        Gemini,
        AnthropicMessages
    }

    /// <summary>
    /// Result of resolving the user-selected thinking level against the effort
    /// levels a provider and model actually accept.
    /// </summary>
    internal readonly struct LlmThinkingResolution
    {
        public LlmThinkingResolution(string? effort, string? reason, bool disabledRequested)
        {
            Effort = effort;
            Reason = reason;
            DisabledRequested = disabledRequested;
        }

        /// <summary>Value to send to the API; null means the reasoning setting is omitted.</summary>
        public string? Effort { get; }

        /// <summary>Why the requested level was substituted; null when it was sent unchanged.</summary>
        public string? Reason { get; }

        /// <summary>True when None was selected but the API has no value that disables reasoning.</summary>
        public bool DisabledRequested { get; }

        public bool HasEffort => !string.IsNullOrEmpty(Effort);
    }

    /// <summary>
    /// Resolves thinking levels per provider, model, and API shape. Levels the
    /// model supports are sent unchanged; only levels the model is known not to
    /// accept are substituted, and every substitution is logged so a mismatch
    /// between the selected and effective level is visible.
    /// </summary>
    internal static class LlmThinkingCapabilities
    {
        private static readonly string[] AllLevels =
            { "none", "minimal", "low", "medium", "high", "xhigh", "max" };

        private static readonly string[] AllLevelsWithoutDisable =
            { "minimal", "low", "medium", "high", "xhigh", "max" };

        private sealed class ThinkingSupport
        {
            public ThinkingSupport(
                string[] levels,
                string? offValue = null,
                string? minimalValue = null,
                bool ignoresSetting = false,
                IReadOnlyDictionary<string, string>? aliases = null)
            {
                Levels = levels;
                OffValue = offValue;
                MinimalValue = minimalValue;
                IgnoresSetting = ignoresSetting;
                Aliases = aliases;
            }

            public string[] Levels { get; }

            /// <summary>Value sent for None when "none" itself is not accepted.</summary>
            public string? OffValue { get; }

            /// <summary>Value sent for Minimal when "minimal" itself is not accepted.</summary>
            public string? MinimalValue { get; }

            public bool IgnoresSetting { get; }

            /// <summary>Explicit mappings for levels the model accepts only as compatibility aliases.</summary>
            public IReadOnlyDictionary<string, string>? Aliases { get; }

            public bool Accepts(string level) => Array.IndexOf(Levels, level) >= 0;
        }

        private static ThinkingSupport Support(
            string[] levels,
            string? offValue = null,
            string? minimalValue = null,
            IReadOnlyDictionary<string, string>? aliases = null) =>
            new ThinkingSupport(levels, offValue, minimalValue, aliases: aliases);

        private static ThinkingSupport PassThrough() => new ThinkingSupport(AllLevels);

        private static ThinkingSupport Ignore() => new ThinkingSupport(Array.Empty<string>(), ignoresSetting: true);

        public static LlmThinkingResolution ResolveGemini(string model, string thinkingLevel) =>
            Resolve("Gemini", model, LlmThinkingApiFormat.Gemini, thinkingLevel,
                GetGeminiSupport(model) ?? new ThinkingSupport(AllLevelsWithoutDisable));

        public static LlmThinkingResolution ResolveOpenAI(
            string providerName, string model, LlmThinkingApiFormat api, string thinkingLevel)
        {
            ThinkingSupport? support = IsCustomProvider(providerName) ? null : GetOpenAISupport(model);
            return Resolve(providerName, model, api, thinkingLevel, support);
        }

        public static bool IsKnownOpenAIReasoningModel(string providerName, string model)
        {
            if (IsCustomProvider(providerName)) return false;
            ThinkingSupport? support = GetOpenAISupport(model);
            return support != null && !support.IgnoresSetting;
        }

        public static LlmThinkingResolution ResolveAnthropic(
            string model, LlmThinkingApiFormat api, string thinkingLevel) =>
            Resolve("Anthropic", model, api, thinkingLevel, GetAnthropicSupport(model) ?? PassThrough());

        public static LlmThinkingResolution ResolveOpenCode(
            string providerName, string model, LlmThinkingApiFormat api, string thinkingLevel)
        {
            string normalized = NormalizeModel(model);
            ThinkingSupport? support;
            if (normalized.StartsWith("claude", StringComparison.Ordinal) ||
                normalized.Equals("union-alpha", StringComparison.Ordinal))
            {
                support = GetAnthropicSupport(normalized) ?? PassThrough();
            }
            else if (IsOpenAIReasoningFamily(normalized))
            {
                support = GetOpenAISupport(normalized);
            }
            else if (normalized.Contains("deepseek"))
            {
                // DeepSeek V4 exposes low/high/max; medium and xhigh are compatibility aliases for high.
                support = Support(
                    new[] { "low", "high", "max" },
                    aliases: new Dictionary<string, string>
                    {
                        ["medium"] = "high",
                        ["xhigh"] = "high"
                    });
            }
            else if (normalized.Contains("glm-5-2"))
            {
                // GLM-5.2 exposes high/max; the lower levels are compatibility aliases for high.
                support = Support(
                    new[] { "high", "max" },
                    aliases: new Dictionary<string, string>
                    {
                        ["low"] = "high",
                        ["medium"] = "high",
                        ["xhigh"] = "high"
                    });
            }
            else if (normalized.Contains("glm-5-3"))
            {
                // GLM-5.3 exposes low/high/max; medium and xhigh are compatibility aliases for high.
                support = Support(
                    new[] { "low", "high", "max" },
                    aliases: new Dictionary<string, string>
                    {
                        ["medium"] = "high",
                        ["xhigh"] = "high"
                    });
            }
            else if (normalized.Contains("glm"))
            {
                support = Support(new[] { "low", "medium", "high" });
            }
            else
            {
                support = GetMimoSupport(normalized) ?? PassThrough();
            }

            return Resolve(providerName, model, api, thinkingLevel, support);
        }

        public static LlmThinkingResolution ResolveCerebras(string model, string thinkingLevel) =>
            Resolve("Cerebras", model, LlmThinkingApiFormat.ChatCompletions, thinkingLevel,
                GetCerebrasSupport(model) ?? PassThrough());

        public static LlmThinkingResolution ResolveUpstage(string model, string thinkingLevel) =>
            Resolve("Upstage", model, LlmThinkingApiFormat.ChatCompletions, thinkingLevel,
                GetUpstageSupport(model) ?? PassThrough());

        public static LlmThinkingResolution ResolveOpenRouter(string model, LlmThinkingApiFormat api, string thinkingLevel) =>
            Resolve("OpenRouter", model, api, thinkingLevel, GetMimoSupport(model) ?? PassThrough());

        public static LlmThinkingResolution ResolveLMStudio(string thinkingLevel) =>
            Resolve("LM Studio", string.Empty, LlmThinkingApiFormat.Responses, thinkingLevel,
                Support(new[] { "none", "low", "medium", "high" }, offValue: "none"));

        public static LlmThinkingResolution ResolveOllama(string model, LlmThinkingApiFormat api, string thinkingLevel) =>
            Resolve("Ollama", model, api, thinkingLevel, PassThrough());

        public static LlmThinkingResolution ResolveUnsloth(string model, string thinkingLevel) =>
            Resolve("Unsloth Desktop", model, LlmThinkingApiFormat.ChatCompletions, thinkingLevel, PassThrough());

        private static LlmThinkingResolution Resolve(
            string provider, string model, LlmThinkingApiFormat api, string thinkingLevel, ThinkingSupport? support)
        {
            string requested = LlmThinkingLevelMapper.Normalize(thinkingLevel);
            LlmThinkingResolution resolution;

            if (requested.Equals(LlmThinkingLevelMapper.DefaultLevel, StringComparison.Ordinal))
            {
                resolution = new LlmThinkingResolution(null, null, false);
            }
            else if (support?.IgnoresSetting == true)
            {
                resolution = new LlmThinkingResolution(null, "Model ignores reasoning settings", true);
            }
            else if (LlmThinkingLevelMapper.IsThinkingOff(requested))
            {
                resolution = ResolveDisabled(support);
            }
            else if (support == null)
            {
                // Support is unknown; send the API-shaped value instead of guessing a cap.
                resolution = new LlmThinkingResolution(requested, null, false);
            }
            else if (support.Accepts(requested))
            {
                resolution = new LlmThinkingResolution(requested, null, false);
            }
            else if (support.Aliases != null &&
                     support.Aliases.TryGetValue(requested, out string? alias) &&
                     support.Accepts(alias))
            {
                resolution = new LlmThinkingResolution(alias, $"Model maps {requested} to {alias}", false);
            }
            else if (requested.Equals(LlmThinkingLevelMapper.MinimalLevel, StringComparison.Ordinal) &&
                     !string.IsNullOrEmpty(support.MinimalValue))
            {
                resolution = new LlmThinkingResolution(
                    support.MinimalValue, "Model has no minimal level; the closest level is used", false);
            }
            else if (support.Levels.Length == 0)
            {
                resolution = new LlmThinkingResolution(null, "Model does not support reasoning effort", false);
            }
            else
            {
                resolution = new LlmThinkingResolution(
                    Nearest(support.Levels, requested),
                    $"Model supports {string.Join('/', support.Levels)} only",
                    false);
            }

            return Log(provider, model, api, requested, resolution);
        }

        private static LlmThinkingResolution ResolveDisabled(ThinkingSupport? support)
        {
            if (support == null)
            {
                return new LlmThinkingResolution("none", null, false);
            }

            if (support.Accepts(LlmThinkingLevelMapper.NoneLevel))
            {
                return new LlmThinkingResolution("none", null, false);
            }

            if (!string.IsNullOrEmpty(support.OffValue))
            {
                return new LlmThinkingResolution(
                    support.OffValue, $"Model cannot disable reasoning; {support.OffValue} is the lowest supported level", false);
            }

            return new LlmThinkingResolution(
                null, "Model has no value that disables reasoning; reasoning setting omitted", true);
        }

        private static string Nearest(string[] levels, string requested)
        {
            int target = Rank(requested);
            string best = levels[0];
            int bestDistance = int.MaxValue;
            foreach (string level in levels)
            {
                int distance = Math.Abs(Rank(level) - target);
                if (distance < bestDistance || (distance == bestDistance && Rank(level) > Rank(best)))
                {
                    best = level;
                    bestDistance = distance;
                }
            }

            return best;
        }

        private static int Rank(string level) => level switch
        {
            "none" => 0,
            "minimal" => 1,
            "low" => 2,
            "medium" => 3,
            "high" => 4,
            "xhigh" => 5,
            "max" => 6,
            _ => 3
        };

        private static LlmThinkingResolution Log(
            string provider, string model, LlmThinkingApiFormat api, string requested, LlmThinkingResolution resolution)
        {
            var builder = new StringBuilder();
            builder.Append("[LLM] Provider: ").Append(provider);
            builder.Append(" | API: ").Append(api);
            builder.Append(" | Model: ").Append(string.IsNullOrEmpty(model) ? "(default)" : model);
            builder.Append(" | Thinking requested: ").Append(requested);
            builder.Append(" | Thinking effective: ").Append(resolution.Effort ?? "(omitted)");
            if (!string.IsNullOrEmpty(resolution.Reason))
            {
                builder.Append(" | Reason: ").Append(resolution.Reason);
            }

            // Trace (unlike Debug) is compiled into Release builds, so the
            // requested/effective mismatch stays visible in production logs.
            Trace.WriteLine(builder.ToString());
            return resolution;
        }

        private static string NormalizeModel(string model) =>
            string.IsNullOrWhiteSpace(model)
                ? string.Empty
                : model.Trim().ToLowerInvariant().Replace('.', '-').Replace('_', '-');

        private static bool IsCustomProvider(string providerName) =>
            providerName.Equals("Custom", StringComparison.OrdinalIgnoreCase);

        private static bool IsOpenAIReasoningFamily(string model) =>
            model.StartsWith("gpt-", StringComparison.Ordinal) ||
            model.StartsWith("o1", StringComparison.Ordinal) ||
            model.StartsWith("o3", StringComparison.Ordinal) ||
            model.StartsWith("o4", StringComparison.Ordinal) ||
            model.StartsWith("o5", StringComparison.Ordinal);

        private static ThinkingSupport? GetGeminiSupport(string model)
        {
            string m = NormalizeModel(model);
            if (m.Length == 0) return null;

            if (m.Contains("gemma-4"))
            {
                // Gemma 4: MINIMAL disables thinking, HIGH enables it.
                return Support(new[] { "minimal", "high" }, offValue: "minimal");
            }

            if (m.Contains("gemma"))
            {
                // Older Gemma models do not accept thinkingConfig.
                return Ignore();
            }

            if (!m.Contains("gemini")) return null;

            if (m.Contains("robotics") || m.Contains("gemini-2-5"))
            {
                // Gemini 2.5 and Robotics ER expose low/medium/high thinking levels.
                return Support(new[] { "low", "medium", "high" }, offValue: "low");
            }

            if (m.Contains("gemini-4"))
            {
                if (m.Contains("neon") || m.Contains("hydrogen"))
                {
                    return Support(new[] { "low", "medium", "high", "xhigh" }, offValue: "low");
                }

                if (m.Contains("carbon") || m.Contains("argon"))
                {
                    return Support(new[] { "low", "medium", "high" }, offValue: "low");
                }

                return null;
            }

            if (m.Contains("gemini-3-8")) return Support(new[] { "low", "medium", "high" }, offValue: "low");
            if (m.Contains("gemini-3-6")) return Support(new[] { "minimal", "low", "medium", "high" }, offValue: "minimal");
            if (m.Contains("gemini-3-5")) return Support(new[] { "minimal", "low", "medium", "high" }, offValue: "minimal");
            if (m.Contains("gemini-3-1"))
            {
                if (m.Contains("pro")) return Support(new[] { "low", "medium", "high" }, offValue: "low");
                if (m.Contains("image")) return Support(new[] { "minimal", "high" }, offValue: "minimal");
                return Support(new[] { "minimal", "low", "medium", "high" }, offValue: "minimal");
            }

            if (m.Contains("gemini-3"))
            {
                return m.Contains("pro")
                    ? Support(new[] { "low", "high" }, offValue: "low")
                    : Support(new[] { "minimal", "low", "medium", "high" }, offValue: "minimal");
            }

            return null;
        }

        private static ThinkingSupport? GetOpenAISupport(string model)
        {
            string m = NormalizeModel(model);
            if (m.Length == 0) return null;

            if (m.StartsWith("gpt-4", StringComparison.Ordinal) ||
                m.StartsWith("gpt-3", StringComparison.Ordinal) ||
                m.StartsWith("chatgpt-", StringComparison.Ordinal))
            {
                return Ignore();
            }

            if (m.StartsWith("gpt-6-2", StringComparison.Ordinal))
            {
                return Support(new[] { "low", "medium", "high", "xhigh", "max" }, offValue: "low");
            }

            if (m.StartsWith("gpt-6-1-sol", StringComparison.Ordinal) ||
                m.StartsWith("gpt-6-astra", StringComparison.Ordinal))
            {
                // Astra and 6.1 Sol cannot disable reasoning; None falls back to low.
                return Support(new[] { "low", "medium", "high", "xhigh", "max" }, offValue: "low");
            }

            if (m.StartsWith("gpt-6", StringComparison.Ordinal))
            {
                return Support(new[] { "none", "low", "medium", "high", "xhigh", "max" });
            }

            if (m.StartsWith("gpt-5-2-pro", StringComparison.Ordinal) ||
                m.StartsWith("gpt-5-4-pro", StringComparison.Ordinal) ||
                m.StartsWith("gpt-5-5-pro", StringComparison.Ordinal) ||
                m.StartsWith("gpt-5-6-pro", StringComparison.Ordinal))
            {
                // Pro variants expose medium/high/xhigh only.
                return Support(new[] { "medium", "high", "xhigh" });
            }

            if (m.StartsWith("gpt-5-4", StringComparison.Ordinal))
            {
                return Support(new[] { "none", "low", "medium", "high", "xhigh" });
            }

            if (m.StartsWith("gpt-5-6", StringComparison.Ordinal))
            {
                return Support(new[] { "none", "low", "medium", "high", "xhigh", "max" });
            }

            if (m.StartsWith("gpt-5-5", StringComparison.Ordinal) ||
                m.StartsWith("gpt-5-2", StringComparison.Ordinal))
            {
                return Support(new[] { "none", "low", "medium", "high", "xhigh" });
            }

            if (m.StartsWith("gpt-5-1", StringComparison.Ordinal))
            {
                return Support(new[] { "none", "low", "medium", "high" });
            }

            if (m.StartsWith("gpt-5-pro", StringComparison.Ordinal))
            {
                return Support(new[] { "high" });
            }

            if (m.StartsWith("gpt-5", StringComparison.Ordinal))
            {
                return Support(new[] { "minimal", "low", "medium", "high" }, offValue: "minimal");
            }

            if (m.StartsWith("o1", StringComparison.Ordinal) ||
                m.StartsWith("o3", StringComparison.Ordinal) ||
                m.StartsWith("o4", StringComparison.Ordinal) ||
                m.StartsWith("o5", StringComparison.Ordinal))
            {
                return Support(new[] { "low", "medium", "high" }, offValue: "low");
            }

            return null;
        }

        private static ThinkingSupport? GetAnthropicSupport(string model)
        {
            string m = NormalizeModel(model);
            if (m.Length == 0 || !m.StartsWith("claude", StringComparison.Ordinal)) return null;

            string[] parts = m.Split('-');
            if (parts.Length < 3 || !int.TryParse(parts[2], out int major)) return null;

            int minor = parts.Length >= 4 && int.TryParse(parts[3], out int parsedMinor) ? parsedMinor : 0;
            bool adaptive = major >= 5 ||
                (major == 4 && (parts[1] == "opus" || parts[1] == "sonnet") && minor >= 6);

            if (!adaptive) return null;

            // Adaptive thinking does not imply every effort is accepted; the 4.6
            // revision stops at max while 4.7+ and 5.x expose xhigh as well.
            if (major == 4 && minor == 6)
            {
                return Support(new[] { "low", "medium", "high", "max" });
            }

            return Support(new[] { "low", "medium", "high", "xhigh", "max" });
        }

        private static ThinkingSupport? GetCerebrasSupport(string model)
        {
            string m = NormalizeModel(model);
            if (m.Length == 0) return null;

            if (m.Contains("kimi") && m.Contains("code")) return Ignore();
            if (m.Contains("kimi") && m.Contains("3-1")) return Support(new[] { "low", "medium", "high", "max" });
            if (m.Contains("kimi") && m.Contains("k3")) return Support(new[] { "low", "high", "max" });
            if (m.Contains("glm")) return Support(new[] { "low", "high", "max" });
            if (m.Contains("gpt-oss")) return Support(new[] { "low", "medium", "high" }, offValue: "low");
            if (m.Contains("gemma-4"))
            {
                // Cerebras Gemma 4 disables thinking with "none"; low/medium/high all enable it.
                return Support(new[] { "none", "low", "medium", "high" }, minimalValue: "none");
            }

            if (m.Contains("qwen") && m.Contains("3-8")) return Support(new[] { "none", "low", "medium", "high" });

            return null;
        }

        private static ThinkingSupport? GetMimoSupport(string model)
        {
            string m = NormalizeModel(model);
            if (!m.Contains("mimo")) return null;

            if (m.Contains("2-6"))
            {
                // MiMo V2.6 exposes low/medium/high/max; xhigh is not accepted.
                return Support(
                    new[] { "low", "medium", "high", "max" },
                    aliases: new Dictionary<string, string> { ["xhigh"] = "high" });
            }

            if (m.Contains("2-5"))
            {
                return Support(new[] { "low", "medium", "high" });
            }

            return null;
        }

        private static ThinkingSupport? GetUpstageSupport(string model)
        {
            string m = NormalizeModel(model);
            if (m.Length == 0) return null;

            bool isSolarMini45 = m.Contains("solar-mini-4") || m.Contains("solar-mini4");
            if (m.Contains("solar-mini") && !isSolarMini45)
            {
                // Legacy solar-mini rejects reasoning_effort with HTTP 400.
                return Ignore();
            }

            if (m.Contains("solar"))
            {
                return Support(new[] { "none", "minimal", "low", "medium", "high", "xhigh", "max" });
            }

            return null;
        }
    }
}
