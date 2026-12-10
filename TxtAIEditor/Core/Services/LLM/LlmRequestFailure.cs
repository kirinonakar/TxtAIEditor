using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TxtAIEditor.Core.Services.LLM
{
    // Preserve HTTP metadata rather than parsing localized provider error messages.
    internal sealed class LlmHttpException : HttpRequestException
    {
        public TimeSpan? RetryAfter { get; }
        public bool IsImageInputError { get; init; }

        public LlmHttpException(HttpResponseMessage response, string message)
            : base(message, null, response.StatusCode)
        {
            var retryAfter = response.Headers.RetryAfter;
            RetryAfter = retryAfter?.Delta ?? (retryAfter?.Date - DateTimeOffset.UtcNow);
        }
    }

    internal sealed class LlmRequestException : Exception
    {
        public LlmRequestException(string message, Exception? innerException = null)
            : base(message, innerException) { }
    }

    internal static partial class LlmContextLengthRetry
    {
        [GeneratedRegex(@"maximum context length is (?<limit>[0-9,]+) tokens\. However, you requested [0-9,]+ tokens \((?<input>[0-9,]+) in the (?:messages|input), [0-9,]+ in the completion\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex ContextLengthError();

        internal static async Task<HttpResponseMessage> SendAsync(Dictionary<string, object> payload,
            string outputTokenField, Func<Task<HttpResponseMessage>> sendAsync, CancellationToken cancellationToken)
        {
            HttpResponseMessage response = await sendAsync();
            if (response.StatusCode != HttpStatusCode.BadRequest ||
                !payload.TryGetValue(outputTokenField, out var value) || value is not int outputLimit || outputLimit <= 1)
            {
                return response;
            }

            int retryLimit;
            try
            {
                string errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
                retryLimit = GetReducedOutputLimit(errorBody, outputLimit);
            }
            catch
            {
                response.Dispose();
                throw;
            }

            if (retryLimit >= outputLimit) return response;

            response.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            payload[outputTokenField] = retryLimit;
            return await sendAsync();
        }

        private static int GetReducedOutputLimit(string errorBody, int outputLimit)
        {
            try
            {
                using var json = JsonDocument.Parse(errorBody);
                if (json.RootElement.ValueKind == JsonValueKind.Object &&
                    json.RootElement.TryGetProperty("error", out var error) &&
                    LlmNativeCall.ReadString(error, "message") is { } message)
                {
                    Match match = ContextLengthError().Match(message);
                    if (match.Success &&
                        int.TryParse(match.Groups["limit"].ValueSpan, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out int limit) &&
                        int.TryParse(match.Groups["input"].ValueSpan, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out int input) &&
                        input > 0 && input < limit)
                    {
                        return LlmTokenBudget.GetSafeMaxOutputTokensForInput(limit, outputLimit, input);
                    }
                }
            }
            catch (JsonException) { }

            return outputLimit;
        }
    }

    internal static class LlmRequestRetryPolicy
    {
        internal const int MaxRetries = 3;

        internal static bool IsTransient(Exception exception) => exception switch
        {
            HttpRequestException http => http.StatusCode == null ||
                (int)http.StatusCode == 429 || (int)http.StatusCode >= 500,
            IOException => true,
            TimeoutException => true,
            OperationCanceledException => true, // Caller cancellation is checked separately.
            _ => false
        };

        internal static TimeSpan GetDelay(Exception exception, int retry)
        {
            TimeSpan backoff = TimeSpan.FromSeconds(Math.Pow(2, retry)) +
                TimeSpan.FromMilliseconds(Random.Shared.Next(250));
            return exception is LlmHttpException { RetryAfter: { } requested } && requested > backoff
                ? requested
                : backoff;
        }

        internal static async Task<T> ExecuteAsync<T>(
            Func<Task<T>> request,
            Func<bool> hasStartedResponse,
            CancellationToken cancellationToken,
            Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
        {
            delayAsync ??= Task.Delay;
            for (int retry = 0; ; retry++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    return await request();
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                    !hasStartedResponse() && retry < MaxRetries && IsTransient(ex))
                {
                    await delayAsync(GetDelay(ex, retry), cancellationToken);
                }
            }
        }
    }
}
