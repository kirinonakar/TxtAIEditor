using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace TxtAIEditor.Core.Services.LLM
{
    public sealed class LlmReasoningConversation
    {
        private readonly List<LlmReasoningTurn> _turns;

        public LlmReasoningConversation() => _turns = new();
        internal LlmReasoningConversation(IEnumerable<LlmReasoningTurn> turns) => _turns = turns.ToList();
        internal LlmReasoningTurn[] Snapshot() => _turns.ToArray();
        internal LlmNativeTurn? PendingTurn { get; set; }

        internal void AddTurn(int start, int end, LlmNativeTurn turn, JsonElement[] results)
        {
            if (start < end)
            {
                _turns.Add(new(Guid.NewGuid(), turn.Exchange.ParentId, turn.Exchange.Scope,
                    turn.Exchange.PromptStart, start, end, turn.Exchange.NewInput, turn.Output, results,
                    turn.Exchange.Context));
            }
        }

        internal void ReplaceTranscriptPrefix(int oldLength, int newLength)
        {
            _turns.RemoveAll(turn => turn.Start < oldLength);
            for (int index = 0; index < _turns.Count; index++)
            {
                LlmReasoningTurn turn = _turns[index];
                int offset = newLength - oldLength;
                _turns[index] = turn with
                {
                    PromptStart = Math.Max(turn.PromptStart, oldLength) + offset,
                    Start = turn.Start + offset,
                    End = turn.End + offset,
                    Input = turn.PromptStart < oldLength ? [] : turn.Input
                };
            }
        }

        internal string PrepareTranscript(string transcript, Func<string, string> prepare)
        {
            if (_turns.Count == 0)
            {
                return prepare(transcript);
            }

            // Apply the normal history cleanup while moving the stored transcript offsets.
            var positions = _turns.SelectMany(turn => new[] { turn.PromptStart, turn.Start, turn.End })
                .Append(0).Append(transcript.Length).Distinct().Order().ToArray();
            var offsets = new Dictionary<int, int>();
            var builder = new StringBuilder(transcript.Length);
            int cursor = 0;
            foreach (int position in positions)
            {
                if (position < cursor || position > transcript.Length)
                {
                    _turns.Clear();
                    return prepare(transcript);
                }
                string segment = transcript[cursor..position];
                builder.Append(prepare(segment));
                builder.Append(segment.AsSpan(segment.TrimEnd().Length));
                offsets[position] = builder.Length;
                cursor = position;
            }
            for (int index = 0; index < _turns.Count; index++)
            {
                LlmReasoningTurn turn = _turns[index];
                _turns[index] = turn with
                {
                    PromptStart = offsets[turn.PromptStart], Start = offsets[turn.Start], End = offsets[turn.End]
                };
            }
            return builder.ToString();
        }

        internal LlmReasoningExchange Build(LlmReasoningScope scope, string userContent, int transcriptStart,
            int transcriptLength, LlmReasoningContext context, Func<string, bool, JsonElement[]> buildUserInput, bool replay,
            bool separateTransientContext)
        {
            LlmReasoningTurn? last = replay
                ? _turns.FindLast(turn => turn.Scope == scope && turn.End <= transcriptLength)
                : null;
            if (last == null)
            {
                JsonElement[] input = buildUserInput(userContent, true);
                return new(scope, null, 0, input, input, false, context);
            }

            var history = new Stack<LlmReasoningTurn>();
            Guid? parent = last.Id;
            for (int index = _turns.Count - 1; index >= 0 && parent.HasValue; index--)
            {
                LlmReasoningTurn turn = _turns[index];
                if (turn.Id == parent && turn.Scope == scope)
                {
                    history.Push(turn);
                    parent = turn.ParentId;
                }
            }
            var items = new List<JsonElement>();
            // A compressed prefix can replace whole earlier turns. Keep the current summary
            // and any unsent text before the first surviving native item.
            LlmReasoningTurn first = history.Peek();
            int prefixEnd = parent.HasValue || first.Input.Length == 0 ? first.Start : first.PromptStart;
            if (prefixEnd > 0)
            {
                items.AddRange(buildUserInput(userContent[..(transcriptStart + prefixEnd)], false));
            }
            foreach (LlmReasoningTurn turn in history)
            {
                items.AddRange(turn.Input);
                items.AddRange(turn.Output);
                items.AddRange(turn.Results);
            }
            int transcriptEnd = transcriptStart + transcriptLength;
            string newText = userContent[(transcriptStart + last.End)..transcriptEnd].Trim();
            string newContext = string.Empty;
            if (context.Transient != last.Context?.Transient)
            {
                newContext = userContent[transcriptEnd..];
            }
            else if (separateTransientContext && prefixEnd > 0 && !HasTransientInput(items, userContent.AsSpan(transcriptEnd)))
            {
                // Compaction can remove the message that carried the unchanged snapshot.
                newContext = userContent[transcriptEnd..];
            }
            else if (!separateTransientContext && newText.Contains("[user]", StringComparison.Ordinal))
            {
                int clock = userContent.LastIndexOf("\n[Current time]", StringComparison.Ordinal);
                if (clock >= transcriptEnd) newContext = userContent[clock..];
            }
            string newInstructions = context.Fixed != last.Context?.Fixed ? userContent[..transcriptStart] : string.Empty;
            bool appendContext = separateTransientContext && !string.IsNullOrWhiteSpace(newContext);
            string freshText = (newInstructions + newText + (appendContext ? string.Empty : newContext)).Trim();
            bool includeImages = context.Images.Length > 0 && context.Images != last.Context?.Images;
            if (freshText.Length == 0 && (includeImages || (!appendContext && last.Results.Length == 0)))
            {
                freshText = includeImages ? "[Updated image attachments]" : "[Continue conversation]";
            }
            JsonElement[] fresh = freshText.Length > 0 ? buildUserInput(freshText, includeImages) : [];
            if (appendContext)
                fresh = [..fresh, ..buildUserInput(newContext, false)];
            items.AddRange(fresh);
            return new(scope, last.Id, last.End, fresh, items.ToArray(), true, context);
        }

        private static bool HasTransientInput(List<JsonElement> items, ReadOnlySpan<char> context)
        {
            context = context.Trim();
            for (int index = items.Count - 1; index >= 0; index--)
            {
                JsonElement item = items[index];
                if (LlmNativeCall.ReadString(item, "role") == "user" &&
                    LlmNativeCall.ReadString(item, "content") is { } text && text.AsSpan().Trim().SequenceEqual(context))
                    return true;
            }

            return false;
        }
    }

    internal sealed record LlmReasoningContext(string Fixed, string Transient, string Images)
    {
        internal static LlmReasoningContext Create(LlmCompletionRequest request, int transcriptStart, int transcriptEnd, bool separateTransientContext)
        {
            ReadOnlySpan<char> suffix = request.UserContent.AsSpan(transcriptEnd);
            int clock = separateTransientContext ? -1 : suffix.LastIndexOf("[Current time]", StringComparison.Ordinal);
            var images = request.Attachments?.Where(image => image.IsImage && !string.IsNullOrWhiteSpace(image.Base64Data))
                .Select(image => image.MimeType + ":" + Digest(image.Base64Data.AsSpan()));
            return new(Digest(request.UserContent.AsSpan(0, transcriptStart)),
                Digest((clock < 0 ? suffix : suffix[..clock]).Trim()),
                images == null ? string.Empty : string.Join(",", images));
        }

        private static string Digest(ReadOnlySpan<char> value) =>
            Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(value)));
    }

    internal sealed record LlmReasoningScope(string Provider, string Endpoint, string Model, string Protocol, string? CredentialScope = null);

    internal sealed record LlmReasoningTurn(Guid Id, Guid? ParentId, LlmReasoningScope Scope, int PromptStart,
        int Start, int End, JsonElement[] Input, JsonElement[] Output, JsonElement[] Results, LlmReasoningContext? Context);

    internal sealed record LlmReasoningExchange(LlmReasoningScope Scope, Guid? ParentId, int PromptStart,
        JsonElement[] NewInput, JsonElement[] Input, bool Replaying, LlmReasoningContext Context);

    internal sealed record LlmReasoningRequest(LlmReasoningConversation Conversation, int TranscriptStart, int TranscriptLength)
    {
        private static readonly ConcurrentDictionary<LlmReasoningScope, byte> UnsupportedIncludes = new();
        private static readonly ConcurrentDictionary<LlmReasoningScope, byte> UnsupportedReplay = new();

        internal async Task<HttpResponseMessage> SendAsync(LlmCompletionRequest completion, string endpoint, string protocol,
            Func<string, bool, JsonElement[]> buildUserInput, Func<LlmReasoningExchange, bool, Task<HttpResponseMessage>> send,
            bool requestEncryptedContent = false, bool separateTransientContext = false)
        {
            var scope = new LlmReasoningScope(completion.Provider, endpoint.Trim().TrimEnd('/'), completion.Model, protocol, completion.CredentialScope);
            bool include = requestEncryptedContent && !UnsupportedIncludes.ContainsKey(scope);
            bool replay = !UnsupportedReplay.ContainsKey(scope);
            bool rejectedInclude = false;
            bool rejectedReplay = false;
            Exchange = null;
            var context = LlmReasoningContext.Create(completion, TranscriptStart, TranscriptStart + TranscriptLength, separateTransientContext);
            while (true)
            {
                completion.CancellationToken.ThrowIfCancellationRequested();
                var exchange = Conversation.Build(scope, completion.UserContent, TranscriptStart, TranscriptLength,
                    context, buildUserInput, replay, separateTransientContext);
                HttpResponseMessage response = await send(exchange, include);
                if (response.IsSuccessStatusCode)
                {
                    Exchange = exchange;
                    if (rejectedInclude) UnsupportedIncludes.TryAdd(scope, 0);
                    if (rejectedReplay) UnsupportedReplay.TryAdd(scope, 0);
                    return response;
                }
                if (response.StatusCode != HttpStatusCode.BadRequest || (!include && !exchange.Replaying))
                {
                    return response;
                }

                string error;
                try { error = await response.Content.ReadAsStringAsync(completion.CancellationToken); }
                catch { response.Dispose(); throw; }
                if (include && (Contains(error, "include") ||
                    (!exchange.Replaying && Contains(error, "encrypted_content"))))
                {
                    include = false;
                    rejectedInclude = true;
                }
                else if (exchange.Replaying && (Contains(error, "reasoning") || Contains(error, "thinking") ||
                    Contains(error, "signature") || Contains(error, "encrypted_content") ||
                    Contains(error, "function_call_output") || Contains(error, "context_length_exceeded") ||
                    Contains(error, "bound to a different conversation")))
                {
                    replay = false;
                    // A prefix mismatch applies to the current history alone.
                    rejectedReplay = !Contains(error, "prefix") && !Contains(error, "bound to") &&
                        (Contains(error, "unsupported") || Contains(error, "unknown field") || Contains(error, "unrecognized"));
                }
                else
                {
                    return response;
                }
                response.Dispose();
            }
        }

        private LlmReasoningExchange? Exchange { get; set; }

        internal LlmNativeTurn? Capture(JsonElement[] output, IReadOnlyList<LlmNativeCall> calls)
        {
            if (Exchange is not { } exchange || output.Length == 0)
            {
                return null;
            }
            return Conversation.PendingTurn = new LlmNativeTurn(exchange, output, calls);
        }

        private static bool Contains(string text, string value) => text.Contains(value, StringComparison.OrdinalIgnoreCase);
    }

    internal sealed record LlmNativeCall(string WireName, string? ToolName, string? Id, JsonElement Arguments)
    {
        internal static LlmNativeCall? Read(IReadOnlyList<LlmTool>? tools, JsonElement item, string idKey,
            string argumentsKey)
        {
            string? id = ReadString(item, idKey);
            string? name = ReadString(item, "name");
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name)) return null;

            JsonElement arguments = default;
            if (item.TryGetProperty(argumentsKey, out JsonElement value))
            {
                arguments = value;
                if (value.ValueKind == JsonValueKind.String)
                {
                    try
                    {
                        using var parsed = JsonDocument.Parse(value.GetString()!);
                        arguments = parsed.RootElement.Clone();
                    }
                    catch (JsonException) { arguments = default; }
                }
            }
            string? toolName = arguments.ValueKind == JsonValueKind.Object &&
                tools?.Any(tool => tool.Name == name) == true ? name : null;
            return new LlmNativeCall(name, toolName, id, arguments);
        }

        internal static string? ReadString(JsonElement item, string key) =>
            item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    internal sealed record LlmNativeTurn(LlmReasoningExchange Exchange, JsonElement[] Output, IReadOnlyList<LlmNativeCall> Calls)
    {
        internal static string FormatCalls(IEnumerable<LlmNativeCall> calls) => string.Concat(calls
            .Where(call => call.ToolName != null)
            .Select(call => LlmToolCallTextFormatter.FormatFunctionToolCall(call.ToolName!, call.Arguments.GetRawText())));

        internal JsonElement[] BuildResults(IReadOnlyDictionary<int, (string Text, bool Success)> results)
        {
            if (Calls.Count == 0) return [];
            var parts = Calls.Select((call, index) =>
            {
                if (!results.TryGetValue(index, out var result))
                {
                    result = (call.ToolName == null ? "The function was not declared or its arguments were invalid."
                        : "The tool call was skipped before execution.", false);
                }
                if (Exchange.Scope.Protocol == LlmApiTypes.Responses)
                    return JsonSerializer.SerializeToElement(new { type = "function_call_output", call_id = call.Id, output = result.Text });
                if (Exchange.Scope.Protocol == LlmApiTypes.AnthropicMessages)
                    return JsonSerializer.SerializeToElement(new { type = "tool_result", tool_use_id = call.Id, content = result.Text, is_error = !result.Success });
                if (Exchange.Scope.Protocol == LlmApiTypes.ChatCompletions)
                    return JsonSerializer.SerializeToElement(new { role = "tool", tool_call_id = call.Id, content = result.Text });

                var response = new Dictionary<string, object>
                {
                    ["name"] = call.WireName,
                    ["response"] = new Dictionary<string, string> { [result.Success ? "output" : "error"] = result.Text }
                };
                if (!string.IsNullOrEmpty(call.Id)) response["id"] = call.Id;
                return JsonSerializer.SerializeToElement(new { functionResponse = response });
            }).ToArray();

            return Exchange.Scope.Protocol switch
            {
                LlmApiTypes.AnthropicMessages => [JsonSerializer.SerializeToElement(new { role = "user", content = parts })],
                LlmApiTypes.GeminiGenerateContent => [JsonSerializer.SerializeToElement(new { role = "user", parts })],
                _ => parts
            };
        }
    }
}
