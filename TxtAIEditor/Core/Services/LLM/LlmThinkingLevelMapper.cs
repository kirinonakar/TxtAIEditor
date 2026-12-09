using System;

namespace TxtAIEditor.Core.Services.LLM
{
    /// <summary>
    /// Normalizes user-selected thinking levels and maps them to the effective
    /// effort value sent to each model family. Legacy values such as "disable"
    /// are treated as "none". Model-by-model capability checks live in
    /// <see cref="LlmThinkingCapabilities"/>; this mapper only performs the
    /// conversions an individual provider explicitly asks for.
    /// </summary>
    internal static class LlmThinkingLevelMapper
    {
        public const string DefaultLevel = "default";
        public const string NoneLevel = "none";
        public const string DisabledLevel = "disabled";
        public const string MinimalLevel = "minimal";

        /// <summary>
        /// Returns the canonical value stored in settings. Empty means default and
        /// the legacy "disable" value is folded into "none".
        /// </summary>
        public static string Normalize(string thinkingLevel)
        {
            string level = (thinkingLevel ?? string.Empty).Trim().ToLowerInvariant();
            return level switch
            {
                "" => DefaultLevel,
                "disable" or "off" or "false" => NoneLevel,
                _ => level
            };
        }

        public static bool IsDefault(string thinkingLevel) =>
            Normalize(thinkingLevel).Equals(DefaultLevel, StringComparison.Ordinal);

        public static bool IsThinkingOff(string thinkingLevel)
        {
            string level = Normalize(thinkingLevel);
            return level.Equals(NoneLevel, StringComparison.Ordinal) ||
                level.Equals(DisabledLevel, StringComparison.Ordinal);
        }

        public static bool HasThinking(string thinkingLevel) =>
            !IsDefault(thinkingLevel) && !IsThinkingOff(thinkingLevel);

        /// <summary>
        /// Maps a thinking level to the effort value sent to an API.
        /// Pass <paramref name="supportsMinimal"/> = false for APIs that only
        /// accept none/low/medium/high so "minimal" is downgraded to "low".
        /// </summary>
        public static string MapEffort(string model, string thinkingLevel, bool supportsMinimal = true)
        {
            string effort = Normalize(thinkingLevel);
            if (effort.Equals(DisabledLevel, StringComparison.Ordinal))
            {
                effort = NoneLevel;
            }

            if (!supportsMinimal && effort.Equals(MinimalLevel, StringComparison.Ordinal))
            {
                effort = "low";
            }

            return effort;
        }
    }
}
