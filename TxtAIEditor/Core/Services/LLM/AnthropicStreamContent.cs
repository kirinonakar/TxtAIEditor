using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace TxtAIEditor.Core.Services.LLM
{
    internal sealed class AnthropicStreamContent
    {
        private readonly SortedDictionary<int, Block> _blocks = new();
        private bool _failed;

        internal void Append(string? eventName, JsonElement root)
        {
            if (eventName == "error") _failed = true;
            if (eventName == "message_delta" && root.TryGetProperty("delta", out var messageDelta) &&
                LlmNativeCall.ReadString(messageDelta, "stop_reason") == "max_tokens")
            {
                throw new ResponseTruncatedException();
            }
            if (!root.TryGetProperty("index", out var blockIndex) || !blockIndex.TryGetInt32(out int index)) return;

            if (eventName == "content_block_start" && root.TryGetProperty("content_block", out var startedBlock))
            {
                _blocks[index] = new Block(startedBlock);
            }
            else if (_blocks.TryGetValue(index, out var block))
            {
                if (eventName == "content_block_delta" && root.TryGetProperty("delta", out var delta))
                    block.Append(delta);
                else if (eventName == "content_block_stop")
                    block.Completed = true;
            }
        }

        internal JsonElement[] Build()
        {
            if (_failed || _blocks.Values.Any(block => !block.Completed)) return [];
            try { return _blocks.Values.Select(block => block.Build()).ToArray(); }
            catch (JsonException) { throw new ResponseTruncatedException(); }
        }

        private sealed class Block(JsonElement start)
        {
            private readonly Dictionary<string, JsonElement> _fields = start.EnumerateObject()
                .ToDictionary(property => property.Name, property => property.Value.Clone(), StringComparer.Ordinal);
            private readonly Dictionary<string, StringBuilder> _deltas = new(StringComparer.Ordinal);
            public bool Completed { get; set; }

            public void Append(JsonElement delta)
            {
                string? key = LlmNativeCall.ReadString(delta, "type") switch
                {
                    "text_delta" => "text",
                    "thinking_delta" => "thinking",
                    "signature_delta" => "signature",
                    "input_json_delta" => "partial_json",
                    _ => null
                };
                if (key == null || LlmNativeCall.ReadString(delta, key) is not { Length: > 0 } fragment) return;
                if (!_deltas.TryGetValue(key, out var builder))
                {
                    _deltas[key] = builder = new StringBuilder();
                    if (_fields.TryGetValue(key, out var initial) && initial.ValueKind == JsonValueKind.String)
                    {
                        builder.Append(initial.GetString());
                    }
                }
                builder.Append(fragment);
            }

            public JsonElement Build()
            {
                foreach (var (key, value) in _deltas)
                {
                    if (key == "partial_json")
                    {
                        using var document = JsonDocument.Parse(value.ToString());
                        _fields["input"] = document.RootElement.Clone();
                    }
                    else
                    {
                        _fields[key] = JsonSerializer.SerializeToElement(value.ToString());
                    }
                }
                return JsonSerializer.SerializeToElement(_fields);
            }
        }
    }
}
