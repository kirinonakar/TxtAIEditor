using System;
using System.Collections.Generic;
using System.Text;

namespace TxtAIEditor.Controls
{
    internal enum AgentRetryReason
    {
        EmptyResponse, Truncation, ToolCallFormat, MakePlan
    }

    internal sealed class AgentStepRetryPolicy
    {
        private readonly Dictionary<AgentRetryReason, int> _counts = new();
        private readonly StringBuilder _truncatedAnswer = new();
        private string? _lastTruncatedPart;
        private string? _lastTruncatedReasoning;

        internal bool TryContinueTruncatedAnswer(string part)
        {
            if (string.IsNullOrWhiteSpace(part) || string.Equals(part, _lastTruncatedPart, StringComparison.Ordinal))
            {
                return false;
            }

            _truncatedAnswer.Append(part);
            _lastTruncatedPart = part;
            Reset(AgentRetryReason.Truncation);
            return true;
        }

        internal bool TryContinueTruncatedReasoning(string reasoning)
        {
            if (string.IsNullOrWhiteSpace(reasoning) || string.Equals(reasoning, _lastTruncatedReasoning, StringComparison.Ordinal))
            {
                return false;
            }

            _lastTruncatedReasoning = reasoning;
            Reset(AgentRetryReason.Truncation);
            return true;
        }

        internal string TakeTruncatedAnswer()
        {
            string answer = _truncatedAnswer.ToString();
            _truncatedAnswer.Clear();
            _lastTruncatedPart = null;
            _lastTruncatedReasoning = null;
            return answer;
        }

        internal bool TryRetry(AgentRetryReason reason)
        {
            int limit = reason switch
            {
                AgentRetryReason.EmptyResponse => 1,
                AgentRetryReason.Truncation => 3,
                _ => 2
            };
            _counts.TryGetValue(reason, out int count);
            if (count >= limit) return false;
            _counts[reason] = count + 1;
            return true;
        }

        internal void Reset(AgentRetryReason reason) => _counts.Remove(reason);
    }
}
