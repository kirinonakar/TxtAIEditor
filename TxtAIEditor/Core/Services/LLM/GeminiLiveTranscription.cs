using System;
using System.IO;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using NAudio.Wave;

namespace TxtAIEditor.Core.Services.LLM
{
    internal sealed class GeminiLiveTranscription : IDisposable
    {
        private static readonly Uri Endpoint = new(
            "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent");
        private readonly CancellationTokenSource _stop = new();
        private readonly CancellationTokenSource _abort = new();

        public void Stop() => _stop.Cancel();
        public void Cancel() => _abort.Cancel();

        public async Task RunAsync(string apiKey, Action listening, Action<string, bool> transcript)
        {
            using var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("x-goog-api-key", apiKey);
            using var setup = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, _abort.Token);
            setup.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                await socket.ConnectAsync(Endpoint, setup.Token);
                await SendAsync(socket, new
                {
                    setup = new
                    {
                        model = "models/gemini-transcribe-live-1",
                        generationConfig = new { responseModalities = new[] { "TEXT" } },
                        inputAudioTranscription = new { languageCodes = Array.Empty<string>() }
                    }
                }, setup.Token);
                using var reply = await ReadAsync(socket, setup.Token);
                if (!reply.RootElement.TryGetProperty("setupComplete", out _))
                    throw new InvalidDataException();
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                return;
            }

            if (_stop.IsCancellationRequested) return;
            _abort.Token.ThrowIfCancellationRequested();
            using var microphone = new WaveIn
            {
                DeviceNumber = -1, // WAVE_MAPPER selects the Windows default input.
                WaveFormat = new WaveFormat(16000, 16, 1),
                BufferMilliseconds = 50
            };
            await StreamAsync(socket, microphone, listening, transcript);
        }

        internal async Task StreamAsync(WebSocket socket, IWaveIn microphone, Action listening, Action<string, bool> transcript)
        {
            // WinMM reuses each buffer when DataAvailable returns. Keep network I/O off its callback.
            var audio = Channel.CreateBounded<byte[]>(60);
            microphone.DataAvailable += (_, args) =>
            {
                if (args.BytesRecorded > 0 && !audio.Writer.TryWrite(args.BufferSpan.ToArray()))
                    audio.Writer.TryComplete(new IOException());
            };
            microphone.RecordingStopped += (_, args) =>
                audio.Writer.TryComplete(args.Exception ?? (_stop.IsCancellationRequested ? null : new IOException()));

            using var io = CancellationTokenSource.CreateLinkedTokenSource(_abort.Token);
            using var capture = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, io.Token);
            var stopped = Task.Delay(Timeout.Infinite, capture.Token);
            using var tail = CancellationTokenSource.CreateLinkedTokenSource(io.Token);
            microphone.StartRecording();
            listening();
            var receive = ReceiveAsync(socket, transcript, tail, io.Token);
            var send = SendAudioAsync(socket, audio.Reader, io.Token);
            try
            {
                await Task.WhenAny(stopped, send, receive);
                microphone.StopRecording();
                if (receive.IsCompleted) await receive;
                // RecordingStopped closes the channel after the last partial buffer.
                io.CancelAfter(TimeSpan.FromSeconds(5));
                await send;
                await SendAsync(socket, new { realtimeInput = new { audioStreamEnd = true } }, io.Token);
                // A silent recording may never emit a transcript or a turn boundary.
                await Task.WhenAny(receive, Task.Delay(2200, tail.Token));
                if (receive.IsCompleted) await receive;
            }
            finally
            {
                io.Cancel();
                await Task.WhenAll(send, receive).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        private static async Task SendAudioAsync(WebSocket socket, ChannelReader<byte[]> audio, CancellationToken token)
        {
            await foreach (var data in audio.ReadAllAsync(token))
            {
                await SendAsync(socket, new { realtimeInput = new { audio = new { mimeType = "audio/pcm;rate=16000", data } } }, token);
            }
        }

        private async Task ReceiveAsync(WebSocket socket, Action<string, bool> transcript, CancellationTokenSource tail,
            CancellationToken token)
        {
            while (true)
            {
                using var reply = await ReadAsync(socket, token);
                if (!reply.RootElement.TryGetProperty("serverContent", out var content)) continue;
                bool final = content.TryGetProperty("inputTranscription", out var part);
                if (!final && !content.TryGetProperty("interimInputTranscription", out part)) continue;
                if (part.TryGetProperty("text", out var text) && text.GetString() is { Length: > 0 } value)
                {
                    transcript(value, final);
                    // One utterance can finish while the last audio buffer is still in flight.
                    // Leave room for a second final, or a longer wait if a new partial arrives.
                    if (_stop.IsCancellationRequested) tail.CancelAfter(final ? 350 : 2200);
                }
            }
        }

        private static async Task SendAsync(WebSocket socket, object message, CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message).AsMemory(),
                WebSocketMessageType.Text, true, timeout.Token);
        }

        private static async Task<JsonDocument> ReadAsync(WebSocket socket, CancellationToken token)
        {
            using var message = new MemoryStream();
            byte[] buffer = new byte[8192];
            ValueWebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer.AsMemory(), token);
                if (result.MessageType == WebSocketMessageType.Close || message.Length + result.Count > 1024 * 1024)
                    throw new InvalidDataException();
                message.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            var reply = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length));
            if (!reply.RootElement.TryGetProperty("error", out _)) return reply;
            reply.Dispose();
            throw new InvalidDataException();
        }

        public void Dispose()
        {
            _stop.Dispose();
            _abort.Dispose();
        }
    }
}
