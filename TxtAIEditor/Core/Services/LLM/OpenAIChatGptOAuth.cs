using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TxtAIEditor.Core.Services.LLM
{
    internal static class OpenAIChatGptOAuth
    {
        public const string ProviderName = "OpenAI OAuth";
        public const string Resource = "https://api.openai.com/v1";
        public const string UsageUrl = "https://chatgpt.com/settings/usage";
        public const string Scope = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct";
        public const string DynamicClient = "dynamic_agent_client";
        private const string Issuer = "https://auth.openai.com";
        public const string AuthorizeUrl = Issuer + "/api/accounts/authorize";
        private const string TokenUrl = Issuer + "/api/accounts/oauth/token";
        private const string DiscoveryUrl = Issuer + "/.well-known/openid-configuration";
        private const string JwksUrl = Issuer + "/.well-known/jwks.json";

        internal static HttpClient Http { get; } = new(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };

        public static bool IsProvider(string? name) => string.Equals(name, ProviderName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "OpenAIOAuth", StringComparison.OrdinalIgnoreCase);

        public static string RandomValue() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

        public static bool HasPlanPermission(string? scope)
        {
            string[] scopes = scope?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
            return scopes.Contains("chatgpt.tokens.use.direct", StringComparer.Ordinal) &&
                scopes.Contains("resource.invoke", StringComparer.Ordinal);
        }

        public static async Task<JsonElement> ExchangeAsync(Dictionary<string, string> parameters, CancellationToken cancellationToken)
        {
            parameters.Add("resource", Resource);
            using var form = new FormUrlEncodedContent(parameters);
            using var response = await Http.PostAsync(TokenUrl, form, cancellationToken);
            using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                string? code = null;
                try
                {
                    using var error = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken);
                    code = ReadString(error.RootElement, "error");
                    if (error.RootElement.ValueKind == JsonValueKind.Object &&
                        error.RootElement.TryGetProperty("error", out var details) && details.ValueKind == JsonValueKind.Object)
                        code = ReadString(details, "code");
                }
                catch (JsonException) { }
                throw new TokenException((int)response.StatusCode, code);
            }

            using var result = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken);
            return result.RootElement.Clone();
        }

        public static async Task<(string Subject, string? Email)> ValidateIdentityAsync(
            string? token, string clientId, string? nonce, CancellationToken cancellationToken)
        {
            try
            {
                string[] parts = token?.Split('.') ?? [];
                if (parts.Length != 3) throw InvalidIdentity();

                using var header = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[0]));
                string? keyId = ReadString(header.RootElement, "kid");
                if (ReadString(header.RootElement, "alg") != "RS256" || string.IsNullOrEmpty(keyId))
                    throw InvalidIdentity();

                using var keys = JsonDocument.Parse(await Http.GetByteArrayAsync(JwksUrl, cancellationToken));
                var key = keys.RootElement.GetProperty("keys").EnumerateArray().FirstOrDefault(candidate =>
                    ReadString(candidate, "kid") == keyId && ReadString(candidate, "kty") == "RSA" &&
                    ReadString(candidate, "alg") is null or "RS256" && ReadString(candidate, "use") is null or "sig");
                if (key.ValueKind == JsonValueKind.Undefined) throw InvalidIdentity();

                using var rsa = RSA.Create();
                rsa.ImportParameters(new RSAParameters
                {
                    Modulus = Base64Url.DecodeFromChars(ReadString(key, "n") ?? string.Empty),
                    Exponent = Base64Url.DecodeFromChars(ReadString(key, "e") ?? string.Empty)
                });
                if (rsa.KeySize < 2048 || !rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]),
                    Base64Url.DecodeFromChars(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                    throw InvalidIdentity();

                using var payload = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]));
                JsonElement claims = payload.RootElement;
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                string? subject = ReadString(claims, "sub");
                string? authorizedParty = ReadString(claims, "azp");
                var audience = claims.GetProperty("aud");
                bool matchesAudience = audience.ValueKind == JsonValueKind.String ? audience.ValueEquals(clientId) :
                    audience.ValueKind == JsonValueKind.Array && audience.EnumerateArray().Any(entry =>
                        entry.ValueKind == JsonValueKind.String && entry.ValueEquals(clientId)) &&
                    (audience.GetArrayLength() == 1 || authorizedParty == clientId);
                if (ReadString(claims, "iss") != Issuer || !matchesAudience || string.IsNullOrWhiteSpace(subject) ||
                    (authorizedParty != null && authorizedParty != clientId) || claims.GetProperty("exp").GetInt64() <= now ||
                    (claims.TryGetProperty("nbf", out var notBefore) && notBefore.GetInt64() > now + 60) ||
                    (nonce != null && ReadString(claims, "nonce") != nonce))
                    throw InvalidIdentity();

                return (subject, ReadString(claims, "email"));
            }
            catch (Exception ex) when (ex is FormatException or JsonException or CryptographicException or InvalidOperationException or KeyNotFoundException)
            {
                throw InvalidIdentity();
            }
        }

        public static async Task<bool> RevokeAsync(string clientId, string refreshToken)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using var metadata = JsonDocument.Parse(await Http.GetByteArrayAsync(DiscoveryUrl, deadline.Token));
                    if (ReadString(metadata.RootElement, "issuer") != Issuer ||
                        !Uri.TryCreate(ReadString(metadata.RootElement, "revocation_endpoint"), UriKind.Absolute, out var endpoint) ||
                        endpoint.GetLeftPart(UriPartial.Authority) != Issuer || !string.IsNullOrEmpty(endpoint.UserInfo))
                        return false;

                    using var form = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["token"] = refreshToken,
                        ["token_type_hint"] = "refresh_token",
                        ["client_id"] = clientId,
                    });
                    using var response = await Http.PostAsync(endpoint, form, deadline.Token);
                    if (response.IsSuccessStatusCode) return true;
                    if ((int)response.StatusCode < 500) return false;
                }
                catch (HttpRequestException) { }
                catch (OperationCanceledException) { return false; }
                catch (JsonException) { return false; }

                if (attempt < 2) await Task.Delay(TimeSpan.FromSeconds(attempt + 1));
            }
            return false;
        }

        public static string? ReadString(JsonElement json, string key) =>
            json.ValueKind == JsonValueKind.Object && json.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;

        public static LlmRequestException Error(string key, string fallback) => new(LocalizedServiceMessages.Get(key, fallback));

        private static LlmRequestException InvalidIdentity() => Error("ChatGptOAuthInvalidIdentity", "OpenAI did not return a valid ID token.");

        internal sealed class TokenException(int status, string? code) : Exception(string.Format(
            LocalizedServiceMessages.Get("ChatGptOAuthTokenFailed", "OpenAI could not issue ChatGPT credentials (HTTP {0})."), status))
        {
            public bool RefreshTokenUnusable { get; } = code is "invalid_grant" or "invalid_refresh_token" or "token_expired" or
                "refresh_token_expired" or "refresh_token_invalidated" or "refresh_token_reused";
        }
    }
}
