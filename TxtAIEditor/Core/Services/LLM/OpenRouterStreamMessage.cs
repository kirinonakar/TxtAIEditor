using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TxtAIEditor.Core.Services.LLM
{
    internal sealed class OpenRouterStreamMessage
    {
        private readonly StringBuilder _content = new();
        private readonly StringBuilder _reasoning = new();
        private readonly Dictionary<(int Index, string Type), JsonObject> _details = new();
        private readonly SortedDictionary<int, JsonObject> _tools = new();
        private string? _finishReason;

        internal void Append(JsonElement delta, string? finishReason)
        {
            _finishReason = finishReason ?? _finishReason;
            _content.Append(LlmNativeCall.ReadString(delta, "content"));
            _reasoning.Append(LlmNativeCall.ReadString(delta, "reasoning") ?? LlmNativeCall.ReadString(delta, "reasoning_content"));
            if (delta.TryGetProperty("reasoning_details", out var details) && details.ValueKind == JsonValueKind.Array)
            {
                int position = 0;
                foreach (JsonElement detail in details.EnumerateArray())
                {
                    int index = ReadIndex(detail, position++);
                    string type = LlmNativeCall.ReadString(detail, "type") ?? string.Empty;
                    var key = (index, type);
                    if (!_details.TryGetValue(key, out var target)) _details[key] = target = new JsonObject();
                    Merge(target, detail, "text", "summary", "signature", "data");
                }
            }
            if (delta.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
            {
                int position = 0;
                foreach (JsonElement call in calls.EnumerateArray())
                {
                    JsonObject tool = GetItem(_tools, ReadIndex(call, position++));
                    foreach (var field in call.EnumerateObject())
                    {
                        if (field.Name == "function" && field.Value.ValueKind == JsonValueKind.Object)
                        {
                            if (tool["function"] is not JsonObject function)
                            {
                                function = new JsonObject();
                                tool["function"] = function;
                            }
                            Merge(function, field.Value, "name", "arguments");
                        }
                        else if (field.Name is "id" or "type" && field.Value.ValueKind == JsonValueKind.String &&
                            field.Value.GetString() is { Length: > 0 } value)
                        {
                            tool[field.Name] = value;
                        }
                    }
                }
            }
        }

        internal LlmNativeTurn? Capture(LlmCompletionRequest completion)
        {
            if (_finishReason == "length") throw new ResponseTruncatedException();
            if (_finishReason is "error" or "content_filter") return null;
            if (_content.Length == 0 && _reasoning.Length == 0 && _details.Count == 0 && _tools.Count == 0) return null;

            var output = new JsonObject { ["role"] = "assistant", ["content"] = _content.ToString() };
            var calls = new List<LlmNativeCall>();
            foreach (var tool in _tools.Values)
            {
                if (tool["function"] is not JsonObject function || tool["id"] is not JsonValue id) return null;
                var call = new JsonObject
                {
                    ["id"] = id.DeepClone(),
                    ["name"] = function["name"]?.DeepClone(),
                    ["arguments"] = function["arguments"]?.DeepClone() ?? JsonValue.Create("{}")
                };
                LlmNativeCall? nativeCall = LlmNativeCall.Read(completion.Tools, JsonSerializer.SerializeToElement(call),
                    "id", "arguments");
                if (nativeCall == null) return null;
                tool["type"] ??= "function";
                function["arguments"] ??= "{}";
                calls.Add(nativeCall);
            }
            if (_details.Count > 0)
                output["reasoning_details"] = new JsonArray(_details.OrderBy(detail => detail.Key.Index)
                    .Select(detail => (JsonNode?)detail.Value).ToArray());
            else if (_reasoning.Length > 0)
                output["reasoning"] = _reasoning.ToString();
            if (_tools.Count > 0)
                output["tool_calls"] = new JsonArray(_tools.Values.Select(tool => (JsonNode?)tool).ToArray());
            return completion.Reasoning?.Capture([JsonSerializer.SerializeToElement(output)], calls);
        }

        private static int ReadIndex(JsonElement item, int fallback) =>
            item.TryGetProperty("index", out var index) && index.ValueKind == JsonValueKind.Number &&
            index.TryGetInt32(out int parsed) ? parsed : fallback;

        private static JsonObject GetItem(SortedDictionary<int, JsonObject> items, int index)
        {
            if (!items.TryGetValue(index, out var item)) items[index] = item = new JsonObject();
            return item;
        }

        private static void Merge(JsonObject target, JsonElement fragment, params string[] appendFields)
        {
            foreach (var field in fragment.EnumerateObject())
            {
                if (field.Value.ValueKind == JsonValueKind.Null && target.ContainsKey(field.Name)) continue;
                target[field.Name] = field.Value.ValueKind == JsonValueKind.String &&
                    appendFields.Contains(field.Name, StringComparer.Ordinal) && target[field.Name] is JsonValue previous
                        ? JsonValue.Create(previous.GetValue<string>() + field.Value.GetString())
                        : JsonNode.Parse(field.Value.GetRawText());
            }
        }
    }
}
