using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace TxtAIEditor.Controls
{
    // Some chat servers switch from reasoning to content at the first </think>,
    // even when it is part of a quoted template such as "<think>\n\n</think>\n\n".
    internal sealed class AgentThinkingBoundary
    {
        private const string EndTag = "</think>";
        // Templates also occur inside JSON examples, with each backslash doubled.
        internal const string TemplatePrefix = """(?:(?:<think>|thinking|思考)(?:\\n\\n|\\\\n\\\\n)|`\\")""";
        private static readonly Regex TemplateSuffix = new(TemplatePrefix + @"\z", RegexOptions.IgnoreCase);
        private const int PrefixWindow = 16; // "thinking" plus two JSON-escaped newlines
        private bool checkedStart;
        private bool recovering;
        private string pending = string.Empty;

        private static bool IsTemplatePrefix(ReadOnlySpan<char> text) =>
            TemplateSuffix.IsMatch(text[Math.Max(0, text.Length - PrefixWindow)..]);

        public static int FindEnd(string text, string tag, int position, int thoughtLength)
        {
            int index = text.IndexOf(tag, position, StringComparison.OrdinalIgnoreCase);
            if (tag == EndTag)
            {
                int blockStart = position - thoughtLength;
                while (index >= 0 && IsTemplatePrefix(text.AsSpan(blockStart, index - blockStart)))
                {
                    index = text.IndexOf(tag, index + tag.Length, StringComparison.OrdinalIgnoreCase);
                }
            }
            return index;
        }

        public (string Reasoning, string Content) Split(string reasoning, string chunk, bool nativeCall)
        {
            if (nativeCall)
            {
                return (Flush(), chunk);
            }

            if (!checkedStart && chunk.Length > 0)
            {
                checkedStart = true;
                recovering = IsTemplatePrefix(reasoning) && chunk[0] == '\\';
            }
            if (!recovering)
            {
                return (string.Empty, chunk);
            }

            string text = pending + chunk;
            pending = string.Empty;
            int start = 0;
            while ((start = text.IndexOf('<', start)) >= 0)
            {
                ReadOnlySpan<char> tail = text.AsSpan(start);
                if (tail.Length < EndTag.Length && EndTag.AsSpan().StartsWith(tail, StringComparison.OrdinalIgnoreCase))
                {
                    pending = text[start..];
                    return (text[..start], string.Empty);
                }
                if (tail.StartsWith(EndTag, StringComparison.OrdinalIgnoreCase))
                {
                    // A second quoted template can itself span several deltas.
                    string prefix = reasoning[Math.Max(0, reasoning.Length - PrefixWindow)..] + text[Math.Max(0, start - PrefixWindow)..start];
                    if (!IsTemplatePrefix(prefix))
                    {
                        recovering = false;
                        return (text[..start], text[(start + EndTag.Length)..]);
                    }
                }
                start++;
            }
            return (text, string.Empty);
        }

        public string Flush()
        {
            recovering = false;
            string remainder = pending;
            pending = string.Empty;
            return remainder;
        }
    }

    internal static class AgentThinkingTranscriptFormatter
    {
        private static readonly Regex ThoughtBlockRegex = new(
            @"<think>(?<thinking>(?>" + AgentThinkingBoundary.TemplatePrefix + @"</think>|.)*?)(?:</think>|$)|" +
            @"<thought>(?<thinking>.*?)(?:</thought>|$)|" +
            @"<\|channel\>thought(?<thinking>.*?)(?:<channel\|>|$)",
            RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex RetainedThinkingSectionRegex = new(
            @"^\[assistant: thinking\]\r?\n.*?(?=" +
            @"^\[(?:assistant: (?:tool call|final answer|response)|tool:|user\]|Retry detail:|Retry instruction\])|\z)",
            RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static string RemoveInlineThinking(string response)
        {
            if (string.IsNullOrEmpty(response))
            {
                return string.Empty;
            }

            return ThoughtBlockRegex.Replace(response, string.Empty);
        }

        public static string RemoveRetainedThinkingSections(string transcript)
        {
            if (string.IsNullOrEmpty(transcript))
            {
                return string.Empty;
            }

            return RetainedThinkingSectionRegex.Replace(transcript, string.Empty);
        }

        public static string CollectThinking(string streamedReasoning, string response)
        {
            var parts = new List<string>();
            AddIfPresent(parts, streamedReasoning);

            if (!string.IsNullOrEmpty(response))
            {
                foreach (Match match in ThoughtBlockRegex.Matches(response))
                {
                    AddIfPresent(parts, match.Groups["thinking"].Value);
                }
            }

            return string.Join(Environment.NewLine + Environment.NewLine, parts);
        }

        public static string BuildThinkingSection(string thinking)
        {
            if (string.IsNullOrWhiteSpace(thinking))
            {
                return string.Empty;
            }

            return $"[assistant: thinking]{Environment.NewLine}{thinking.Trim()}";
        }

        public static string BuildResponsePayload(string responseWithoutThinking, string thinking)
        {
            string thinkingSection = BuildThinkingSection(thinking);
            string response = responseWithoutThinking?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(thinkingSection))
            {
                return response;
            }

            if (string.IsNullOrEmpty(response))
            {
                return thinkingSection;
            }

            var builder = new StringBuilder();
            builder.AppendLine(thinkingSection);
            builder.AppendLine();
            builder.AppendLine("[assistant: response]");
            builder.Append(response);
            return builder.ToString();
        }

        public static string BuildFinalAnswerLog(string responseWithoutThinking, string thinking)
        {
            var builder = new StringBuilder();
            string thinkingSection = BuildThinkingSection(thinking);
            if (!string.IsNullOrEmpty(thinkingSection))
            {
                builder.AppendLine(thinkingSection);
                builder.AppendLine();
            }

            builder.AppendLine("[assistant: final answer]");
            builder.Append(responseWithoutThinking?.Trim() ?? string.Empty);
            return builder.ToString();
        }

        private static void AddIfPresent(List<string> parts, string? value)
        {
            string normalized = value?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(normalized))
            {
                parts.Add(normalized);
            }
        }
    }
}
