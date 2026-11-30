using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.DataProtection;
using static TxtAIEditor.Core.Services.LLM.OpenAIChatGptOAuth;

namespace TxtAIEditor.Core.Services.LLM
{
    internal sealed record ChatGptAccount(string ClientId, string Label, bool IsSignedIn, bool HasPlanPermission)
    {
        public override string ToString() => Label;
    }

    internal sealed record ChatGptAccounts(string? ActiveClientId, ChatGptAccount[] Saved);
    internal sealed record ChatGptModel(string Slug, string DisplayName)
    {
        public override string ToString() => DisplayName;
    }

    internal sealed class OpenAIChatGptSession
    {
        // Multiple settings windows, agent runs, and scheduled jobs share the same rotating token.
        public static OpenAIChatGptSession Shared { get; } = new();

        internal event Action? SignInStateChanged;

        private readonly string _path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TxtAIEditor", "OpenAI", "chatgpt-session.dat");
        private readonly SemaphoreSlim _stateGate = new(1);
        private readonly SemaphoreSlim _accountActionGate = new(1);
        private CancellationTokenSource _activeSession = new();
        private Store? _store;

        internal async Task<bool> IsSignedInAsync()
        {
            await _stateGate.WaitAsync();
            try { return (await LoadAsync()).HasActiveSignIn(); }
            finally { _stateGate.Release(); }
        }

        public async Task<ChatGptAccounts> GetAccountsAsync()
        {
            await _stateGate.WaitAsync();
            try
            {
                var store = await LoadAsync();
                ChatGptAccount[] accounts = store.Accounts.Select(account => new ChatGptAccount(
                    account.ClientId, $"{account.Email ?? "ChatGPT"} · {account.ClientId[^Math.Min(8, account.ClientId.Length)..]}",
                    account.Tokens != null, HasPlanPermission(account.Tokens?.Scope))).ToArray();
                return new(store.ActiveClientId, accounts);
            }
            finally { _stateGate.Release(); }
        }

        public async Task UseAccountAsync(string clientId, CancellationToken cancellationToken)
        {
            await _accountActionGate.WaitAsync(cancellationToken);
            try
            {
                await _stateGate.WaitAsync(cancellationToken);
                try
                {
                    var store = await LoadAsync();
                    if (store.Accounts.Any(account => account.ClientId == clientId && account.Tokens != null))
                        await SaveAsync(store with { ActiveClientId = clientId });
                    else
                        throw SignInRequired();
                }
                finally { _stateGate.Release(); }
            }
            finally { _accountActionGate.Release(); }
        }

        public async Task SignInAsync(string? clientId, bool requestPlanConsent, CancellationToken cancellationToken)
        {
            await _accountActionGate.WaitAsync(cancellationToken);
            try
            {
                Store store;
                await _stateGate.WaitAsync(cancellationToken);
                try
                {
                    store = await LoadAsync();
                    if (!File.Exists(_path)) await SaveAsync(store);
                }
                finally { _stateGate.Release(); }

                var account = store.Accounts.Find(candidate => candidate.ClientId == clientId);
                if (clientId != null && account == null) throw SignInRequired();

                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(TimeSpan.FromMinutes(5));
                try
                {
                    await AuthorizeAsync(store.HostId, account, requestPlanConsent, deadline.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw Error("ChatGptOAuthTimedOut", "ChatGPT sign-in timed out. Try again.");
                }
            }
            finally { _accountActionGate.Release(); }
        }

        private async Task AuthorizeAsync(string hostId, Account? account, bool requestPlanConsent, CancellationToken cancellationToken)
        {
            using var callback = new OpenAIChatGptCallback();
            string state = RandomValue();
            string nonce = RandomValue();
            string verifier = RandomValue();
            string redirectUri = callback.RedirectUri.AbsoluteUri;
            var parameters = new Dictionary<string, string>
            {
                ["client_id"] = account?.ClientId ?? DynamicClient,
                ["ext_agent_host_id"] = hostId,
                ["response_type"] = "code",
                ["redirect_uri"] = redirectUri,
                ["resource"] = Resource,
                ["scope"] = Scope,
                ["state"] = state,
                ["nonce"] = nonce,
                ["code_challenge_method"] = "S256",
                ["code_challenge"] = System.Buffers.Text.Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
            };
            if (account == null) parameters.Add("agent_name_hint", "TxtAIEditor");
            if (account?.Tokens?.IdToken is { Length: > 0 } hint) parameters.Add("id_token_hint", hint);
            if (account?.Email is { Length: > 0 } email) parameters.Add("login_hint", email);
            if (account != null && requestPlanConsent) parameters.Add("prompt", "consent");

            string query = string.Join("&", parameters.Select(parameter => parameter.Key + "=" + Uri.EscapeDataString(parameter.Value)));
            try
            {
                Process.Start(new ProcessStartInfo(AuthorizeUrl + "?" + query) { UseShellExecute = true })?.Dispose();
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                throw Error("ChatGptOAuthBrowserFailedToOpen", "The default browser could not be opened for ChatGPT sign-in.");
            }

            await callback.CompleteAsync(state, async result =>
            {
                if (result.GetValues("error") != null)
                    throw Error("ChatGptOAuthDeclined", "ChatGPT sign-in was declined or could not be authorized.");

                string? issuedClientId = result["client_id"];
                string? clientId = account?.ClientId ?? issuedClientId;
                string? code = result["code"];
                if (string.IsNullOrWhiteSpace(clientId) || clientId == DynamicClient || string.IsNullOrWhiteSpace(code) ||
                    result.GetValues("code") is not { Length: 1 } || result.GetValues("client_id") is { Length: > 1 } ||
                    (issuedClientId != null && issuedClientId != clientId))
                    throw Error("ChatGptOAuthInvalidCallback", "Invalid sign-in callback.");

                var response = await ExchangeAsync(new()
                {
                    ["grant_type"] = "authorization_code",
                    ["client_id"] = clientId,
                    ["code"] = code,
                    ["code_verifier"] = verifier,
                    ["redirect_uri"] = redirectUri
                }, cancellationToken);
                var tokens = ReadTokens(response, null);
                var identity = await ValidateIdentityAsync(tokens.IdToken, clientId, nonce, cancellationToken);
                var updated = new Account(clientId, identity.Subject, identity.Email ?? account?.Email, tokens);

                await _stateGate.WaitAsync(cancellationToken);
                try
                {
                    var current = await LoadAsync();
                    var existing = current.Accounts.Find(candidate => candidate.ClientId == clientId);
                    if (existing != null && existing.Subject != identity.Subject)
                        throw Error("ChatGptOAuthDifferentAccount", "The signed-in ChatGPT account does not match this saved registration.");
                    await SaveAsync(ReplaceAccount(current, updated) with { ActiveClientId = clientId });
                }
                finally { _stateGate.Release(); }
            }, cancellationToken);
        }

        public async Task<bool> SignOutAsync(string clientId, CancellationToken cancellationToken)
        {
            await _accountActionGate.WaitAsync(cancellationToken);
            try
            {
                await _stateGate.WaitAsync(cancellationToken);
                try
                {
                    var store = await LoadAsync();
                    var account = store.Accounts.Find(candidate => candidate.ClientId == clientId);
                    if (account?.Tokens == null) return true;

                    bool revoked = account.Tokens.RefreshToken is { Length: > 0 } refresh && await RevokeAsync(clientId, refresh);
                    await SaveAsync(ReplaceAccount(store, account with { Tokens = null }) with
                    {
                        ActiveClientId = store.ActiveClientId == clientId ? null : store.ActiveClientId
                    });
                    return revoked;
                }
                finally { _stateGate.Release(); }
            }
            finally { _accountActionGate.Release(); }
        }

        public async Task<(string ClientId, string AccessToken, CancellationToken SessionEnded)> GetAccessAsync(CancellationToken cancellationToken)
        {
            await _stateGate.WaitAsync(cancellationToken);
            try
            {
                var store = await LoadAsync();
                var account = store.Accounts.Find(candidate => candidate.ClientId == store.ActiveClientId);
                if (account?.Tokens is not { } tokens) throw SignInRequired();
                EnsurePlanPermission(tokens);

                var now = DateTimeOffset.UtcNow;
                if (tokens.ExpiresAt <= now.AddMinutes(2) &&
                    (tokens.EarliestRefreshAt == null || tokens.EarliestRefreshAt <= now) &&
                    tokens.RefreshToken is { Length: > 0 } refresh)
                {
                    try
                    {
                        // Finish persisting a rotation even if the requesting agent is cancelled.
                        var response = await ExchangeAsync(new()
                        {
                            ["grant_type"] = "refresh_token",
                            ["client_id"] = account.ClientId,
                            ["refresh_token"] = refresh
                        }, CancellationToken.None);
                        var replacement = ReadTokens(response, tokens);
                        if (replacement.IdToken != null && replacement.IdToken != tokens.IdToken)
                        {
                            var identity = await ValidateIdentityAsync(replacement.IdToken, account.ClientId, null, CancellationToken.None);
                            if (identity.Subject != account.Subject)
                                throw Error("ChatGptOAuthDifferentAccount", "The signed-in ChatGPT account does not match this saved registration.");
                        }
                        tokens = replacement;
                        await SaveAsync(ReplaceAccount(store, account with { Tokens = tokens }));
                    }
                    catch (TokenException ex) when (ex.RefreshTokenUnusable)
                    {
                        await SaveAsync(ReplaceAccount(store, account with { Tokens = null }));
                        throw SignInRequired();
                    }
                    EnsurePlanPermission(tokens);
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (tokens.ExpiresAt <= DateTimeOffset.UtcNow) throw SignInRequired();
                return (account.ClientId, tokens.AccessToken, _activeSession.Token);
            }
            finally { _stateGate.Release(); }
        }

        public async Task<(string ClientId, IReadOnlyList<ChatGptModel> Models)> GetModelsAsync(CancellationToken cancellationToken)
        {
            var access = await GetAccessAsync(cancellationToken);
            using var requestLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, access.SessionEnded);
            cancellationToken = requestLifetime.Token;
            using var request = new HttpRequestMessage(HttpMethod.Get, Resource + "/models");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access.AccessToken);
            using var response = await Http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw await CreateInferenceErrorAsync(response, cancellationToken);

            using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var json = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken);
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array)
                throw Error("ChatGptOAuthInvalidModels", "OpenAI returned an invalid ChatGPT model catalog.");

            var result = new List<ChatGptModel>();
            var slugs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var model in models.EnumerateArray())
            {
                if (ReadString(model, "visibility") != "list" || ReadString(model, "slug") is not { Length: > 0 } slug || !slugs.Add(slug))
                    continue;
                result.Add(new(slug, ReadString(model, "display_name") is { Length: > 0 } name ? name : slug));
            }
            return (access.ClientId, result);
        }

        internal static async Task<Exception> CreateInferenceErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
        {
            string body = await response.Content.ReadAsStringAsync(cancellationToken);
            string requestId = response.Headers.TryGetValues("x-request-id", out var ids) ? ids.FirstOrDefault() ?? string.Empty : string.Empty;
            string details = string.IsNullOrEmpty(requestId) ? body : $"{body} [request ID: {requestId}]";
            string message = string.Format(LocalizedServiceMessages.Get("OpenAIErrorApiCallFailed", "OpenAI API request failed ({0}): {1}"),
                response.StatusCode, details);
            bool isImageInputError = false;
            try
            {
                using var json = JsonDocument.Parse(body);
                if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("error", out var error))
                {
                    string? code = ReadString(error, "code");
                    if (code == "subscription_sharing_usage_limit_exceeded")
                        return new LlmRequestException(UsageLimitMessage() + " " + message);
                    isImageInputError = (int)response.StatusCode is 400 or 413 or 422 &&
                        (code?.Contains("image", StringComparison.OrdinalIgnoreCase) == true ||
                            ReadString(error, "param")?.Contains("image", StringComparison.OrdinalIgnoreCase) == true);
                }
            }
            catch (JsonException) { }
            return new LlmHttpException(response, message) { IsImageInputError = isImageInputError };
        }

        internal static string UsageLimitMessage() => string.Format(LocalizedServiceMessages.Get("ChatGptOAuthUsageLimit",
            "ChatGPT usage limit reached. Manage your usage at {0}."), UsageUrl);

        private static Tokens ReadTokens(JsonElement response, Tokens? previous)
        {
            string? access = ReadString(response, "access_token");
            string? refresh = ReadString(response, "refresh_token");
            string? scope = ReadString(response, "scope") ?? previous?.Scope;
            if (string.IsNullOrWhiteSpace(access) || !string.Equals(ReadString(response, "token_type"), "Bearer", StringComparison.OrdinalIgnoreCase) ||
                !response.TryGetProperty("expires_in", out var expiration) || expiration.ValueKind != JsonValueKind.Number ||
                !expiration.TryGetInt32(out int expiresIn) || expiresIn <= 0 ||
                ((previous != null || HasPlanPermission(scope)) && string.IsNullOrWhiteSpace(refresh)))
                throw Error("ChatGptOAuthInvalidTokens", "OpenAI returned an incomplete ChatGPT token response.");

            return new(access, refresh, ReadString(response, "id_token") ?? previous?.IdToken,
                scope ?? string.Empty, DateTimeOffset.UtcNow.AddSeconds(expiresIn), ReadEarliestRefreshAt(response));
        }

        private static DateTimeOffset? ReadEarliestRefreshAt(JsonElement response)
        {
            if (!response.TryGetProperty("earliest_refresh_at", out var value)) return null;
            if (value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var date)) return date;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long epoch) && epoch >= 0 && epoch <= 253402300799999)
                return epoch > 253402300799 ? DateTimeOffset.FromUnixTimeMilliseconds(epoch) : DateTimeOffset.FromUnixTimeSeconds(epoch);
            return null;
        }

        private static void EnsurePlanPermission(Tokens tokens)
        {
            if (!HasPlanPermission(tokens.Scope))
                throw Error("ChatGptOAuthPlanDisabled", "Enable ChatGPT plan usage in the OpenAI OAuth settings to use this account.");
        }

        internal static LlmRequestException SignInRequired() => Error("ChatGptOAuthSignInRequired", "Connect a ChatGPT account in the OpenAI OAuth settings.");

        private async Task<Store> LoadAsync()
        {
            if (_store != null) return _store;
            if (!File.Exists(_path)) return _store = new("urn:uuid:" + Guid.NewGuid(), null, []);

            byte[] encrypted = await File.ReadAllBytesAsync(_path);
            var decrypted = await new DataProtectionProvider().UnprotectAsync(CryptographicBuffer.CreateFromByteArray(encrypted));
            CryptographicBuffer.CopyToByteArray(decrypted, out byte[] data);
            try { return _store = JsonSerializer.Deserialize<Store>(data) ?? throw new InvalidDataException(); }
            finally { CryptographicOperations.ZeroMemory(data); }
        }

        private async Task SaveAsync(Store store)
        {
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(store);
            try
            {
                var encrypted = await new DataProtectionProvider("LOCAL=user").ProtectAsync(CryptographicBuffer.CreateFromByteArray(data));
                CryptographicBuffer.CopyToByteArray(encrypted, out byte[] bytes);
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                string temporary = _path + ".tmp";
                try
                {
                    await File.WriteAllBytesAsync(temporary, bytes);
                    File.Move(temporary, _path, overwrite: true);
                    bool sessionChanged = _store?.ActiveClientId != store.ActiveClientId ||
                        (store.ActiveClientId != null && !store.Accounts.Any(account =>
                            account.ClientId == store.ActiveClientId && HasPlanPermission(account.Tokens?.Scope)));
                    bool signInChanged = (_store?.HasActiveSignIn() ?? false) != store.HasActiveSignIn();
                    _store = store;
                    if (signInChanged) SignInStateChanged?.Invoke();
                    if (sessionChanged)
                    {
                        var previousSession = _activeSession;
                        _activeSession = new();
                        await previousSession.CancelAsync();
                    }
                }
                finally { File.Delete(temporary); }
            }
            finally { CryptographicOperations.ZeroMemory(data); }
        }

        private static Store ReplaceAccount(Store store, Account account)
        {
            var accounts = new List<Account>(store.Accounts);
            int index = accounts.FindIndex(candidate => candidate.ClientId == account.ClientId);
            if (index < 0) accounts.Add(account);
            else accounts[index] = account;
            return store with { Accounts = accounts };
        }

        private sealed record Store(string HostId, string? ActiveClientId, List<Account> Accounts)
        {
            public bool HasActiveSignIn() =>
                Accounts.Exists(account => account.ClientId == ActiveClientId && account.Tokens != null);
        }
        private sealed record Account(string ClientId, string Subject, string? Email, Tokens? Tokens);
        private sealed record Tokens(string AccessToken, string? RefreshToken, string? IdToken, string Scope,
            DateTimeOffset ExpiresAt, DateTimeOffset? EarliestRefreshAt = null);
    }
}
