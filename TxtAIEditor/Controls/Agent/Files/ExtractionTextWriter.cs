using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TxtAIEditor.Controls
{
    // Normalize CRLF across read boundaries and count the UTF-16 units written to disk.
    internal sealed class ExtractionTextWriter(StreamWriter output) : TextWriter
    {
        private readonly char[] _buffer = new char[8192];
        private bool _afterCr;
        internal long Written { get; private set; }
        internal bool HasText { get; private set; }
        public override Encoding Encoding => output.Encoding;

        public override async Task WriteAsync(ReadOnlyMemory<char> text, CancellationToken cancellationToken = default)
        {
            while (!text.IsEmpty)
            {
                int size = Math.Min(text.Length, _buffer.Length);
                int count = Normalize(text.Span[..size]);
                if (count > 0)
                {
                    await output.WriteAsync(_buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                }
                text = text[size..];
            }
        }

        private int Normalize(ReadOnlySpan<char> text)
        {
            int count = 0;
            foreach (char ch in text)
            {
                bool skip = _afterCr && ch == '\n';
                _afterCr = ch == '\r';
                if (skip) continue;
                HasText |= !char.IsWhiteSpace(ch);
                _buffer[count++] = _afterCr ? '\n' : ch;
                Written++;
            }
            return count;
        }

        internal static async Task<bool> MatchesAsync(string path, Stream staged, CancellationToken token)
        {
            staged.Position = 0;
            using var expected = new StreamReader(staged, Encoding.UTF8, leaveOpen: true);
            using var existing = new StreamReader(path);
            char[] input = new char[8192];
            char[] saved = new char[input.Length];
            bool afterCr = false;
            int read;
            while ((read = await existing.ReadAsync(input.AsMemory(), token)) != 0)
            {
                int count = 0;
                for (int i = 0; i < read; i++)
                {
                    char ch = input[i];
                    bool skip = afterCr && ch == '\n';
                    afterCr = ch == '\r';
                    if (!skip) input[count++] = afterCr ? '\n' : ch;
                }
                if (await expected.ReadBlockAsync(saved.AsMemory(0, count), token) != count ||
                    !input.AsSpan(0, count).SequenceEqual(saved.AsSpan(0, count))) return false;
            }
            return expected.Peek() == -1;
        }
    }
}
