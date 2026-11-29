using System;
using System.Collections.Specialized;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace TxtAIEditor.Core.Services.LLM
{
    internal sealed class OpenAIChatGptCallback : IDisposable
    {
        private const string CallbackPath = "/auth/callback";
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        public OpenAIChatGptCallback()
        {
            // A socket binds only to loopback and needs no Windows HTTP.sys URL reservation.
            _listener.ExclusiveAddressUse = true;
            _listener.Start();
            RedirectUri = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}{CallbackPath}");
        }

        public Uri RedirectUri { get; }

        public async Task CompleteAsync(string state, Func<NameValueCollection, Task> exchange, CancellationToken cancellationToken)
        {
            while (true)
            {
                using var client = await _listener.AcceptTcpClientAsync(cancellationToken);
                using var stream = client.GetStream();
                NameValueCollection? query;
                using (var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    readTimeout.CancelAfter(TimeSpan.FromSeconds(3));
                    try { query = await ReadRequestAsync(stream, readTimeout.Token); }
                    catch (IOException) { continue; }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { continue; }
                }

                string[]? states = query?.GetValues("state");
                if (states is not { Length: 1 } || !CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(state), Encoding.UTF8.GetBytes(states[0])))
                {
                    await ReplyAsync(stream, "400 Bad Request", "ChatGptOAuthInvalidCallback", "Invalid sign-in callback.", cancellationToken);
                    continue;
                }

                try
                {
                    await exchange(query!);
                    await ReplyAsync(stream, "200 OK", "ChatGptOAuthBrowserComplete", "Sign-in complete. Return to TxtAIEditor.", cancellationToken);
                }
                catch
                {
                    await ReplyAsync(stream, "400 Bad Request", "ChatGptOAuthBrowserFailed", "Sign-in did not complete. Return to TxtAIEditor for details.", cancellationToken);
                    throw;
                }
                return;
            }
        }

        private async Task<NameValueCollection?> ReadRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
        {
            var buffer = new byte[16 * 1024];
            int length = 0;
            while (length < buffer.Length)
            {
                int received = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken);
                if (received == 0) return null;
                length += received;
                var headers = Encoding.ASCII.GetString(buffer, 0, length);
                int end = headers.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (end < 0) continue;

                string[] lines = headers[..end].Split("\r\n");
                string[] request = lines[0].Split(' ');
                if (request.Length != 3 || request[0] != "GET" || !request[1].StartsWith(CallbackPath + "?", StringComparison.Ordinal))
                    return null;

                string expectedHost = "Host: " + RedirectUri.Authority;
                if (!Array.Exists(lines, line => string.Equals(line, expectedHost, StringComparison.OrdinalIgnoreCase)))
                    return null;

                return HttpUtility.ParseQueryString(request[1][CallbackPath.Length..]);
            }
            return null;
        }

        private static async Task ReplyAsync(NetworkStream stream, string status, string resource, string fallback, CancellationToken cancellationToken)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            string message = LocalizedServiceMessages.Get(resource, fallback);
            int size = Encoding.UTF8.GetByteCount(message);
            string response = $"HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {size}\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n{message}";
            try { await stream.WriteAsync(Encoding.UTF8.GetBytes(response), timeout.Token); }
            catch (IOException) { }
            catch (OperationCanceledException) { }
        }

        public void Dispose() => _listener.Stop();
    }
}
