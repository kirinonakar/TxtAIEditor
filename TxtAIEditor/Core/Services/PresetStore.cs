using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TxtAIEditor.Core.Services
{
    internal sealed class PresetStore<T>(string path, Func<T, bool> valid)
    {
        private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
        private readonly string _backup = path + ".previous.json";
        private byte[]? _expected;
        private byte[]? _lastGood;
        private bool _recovered;

        private List<T> Parse(byte[] bytes)
        {
            var content = bytes.AsSpan();
            if (content.StartsWith(System.Text.Encoding.UTF8.Preamble)) content = content[3..];
            var items = JsonSerializer.Deserialize<List<T>>(content);
            if (items == null || items.Any(item => item is null || !valid(item)))
                throw new JsonException(LocalizedServiceMessages.Get("PresetImportInvalidFile", "Invalid preset data."));
            return items;
        }

        public async Task<(List<T> Items, bool Recovered)> LoadAsync()
        {
            byte[]? current = File.Exists(path) ? await File.ReadAllBytesAsync(path) : null;
            _expected = current == null ? null : SHA256.HashData(current);
            try
            {
                if (current != null)
                {
                    var items = Parse(current);
                    _lastGood = current;
                    return (items, false);
                }
                if (!File.Exists(_backup)) return (new(), false);
            }
            catch (JsonException) when (File.Exists(_backup)) { }

            byte[] previous = await File.ReadAllBytesAsync(_backup);
            var restored = Parse(previous);
            _recovered = true;
            _lastGood = previous;
            return (restored, true);
        }

        // The controller queues complete edits, including their read and UI commit.
        public async Task SaveAsync(List<T> items)
        {
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(items, Options);
            if (!_recovered && _lastGood != null)
            {
                // A stale window must not roll back the recovery copy either.
                using var original = await AtomicFileWriter.OpenUnchangedFileAsync(path, _expected!, CancellationToken.None);
                byte[]? previous = File.Exists(_backup) ? SHA256.HashData(await File.ReadAllBytesAsync(_backup)) : null;
                await WriteAsync(_backup, previous, _lastGood);
            }
            await WriteAsync(path, _expected, data);
            _expected = SHA256.HashData(data);
            _lastGood = data;
            _recovered = false;
        }

        private static Task WriteAsync(string file, byte[]? expected, byte[] data) =>
            AtomicFileWriter.WriteAsync(file, expected, stream => stream.WriteAsync(data).AsTask(), CancellationToken.None);
    }
}
