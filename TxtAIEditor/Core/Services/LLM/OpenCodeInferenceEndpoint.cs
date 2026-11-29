using System;

namespace TxtAIEditor.Core.Services.LLM
{
    internal static class OpenCodeInferenceEndpoint
    {
        internal static string Resolve(string endpoint, string apiFamily, string version, bool keepLegacy = false)
        {
            string url = endpoint.Trim().TrimEnd('/');
            if (!TryGetOfficialUrl(url, out var uri)) return url;

            string path = uri.AbsolutePath.TrimEnd('/');
            string? plan = path switch
            {
                "/zen/go/v1" when !keepLegacy => "/go",
                "/zen/v1" when !keepLegacy => string.Empty,
                "/inference" or "/inference/v1" => string.Empty,
                "/inference/go" or "/inference/go/v1" => "/go",
                _ => null
            };
            return plan == null ? url : $"https://opencode.ai/inference{plan}/{apiFamily}/{version}";
        }

        internal static bool IsInferenceUrl(string endpoint) =>
            TryGetOfficialUrl(endpoint, out var uri) && uri.AbsolutePath.StartsWith("/inference/", StringComparison.Ordinal);

        private static bool TryGetOfficialUrl(string value, out Uri uri)
        {
            if (Uri.TryCreate(value, UriKind.Absolute, out var parsed) && parsed.Scheme == "https" &&
                parsed.IsDefaultPort && parsed.Host.Equals("opencode.ai", StringComparison.OrdinalIgnoreCase))
            {
                uri = parsed;
                return true;
            }
            uri = null!;
            return false;
        }
    }
}
