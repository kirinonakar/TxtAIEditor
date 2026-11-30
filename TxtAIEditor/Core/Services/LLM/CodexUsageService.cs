using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TxtAIEditor.Core.Services.LLM
{
    internal sealed record CodexUsageWindow(int DurationMinutes, double RemainingPercent, DateTimeOffset? ResetsAt);

    internal sealed record CodexUsageLimits(CodexUsageWindow? FiveHour, CodexUsageWindow? Weekly);

    internal static class CodexUsageService
    {
        public const string UsageUrl = "https://chatgpt.com/codex/settings/usage";

        public static async Task<CodexUsageLimits?> ReadAsync(CancellationToken cancellationToken)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            var token = deadline.Token;
            bool signedIn = false;
            try
            {
                token.ThrowIfCancellationRequested();
                using var process = StartAppServer();
                if (process == null) return null;
                try
                {
                    process.BeginErrorReadLine();
                    await SendAsync(process, """{"id":1,"method":"initialize","params":{"clientInfo":{"name":"txtaieditor","title":"TxtAIEditor","version":"1.0"}}}""", token);
                    if ((await ReadResultAsync(process, 1, token)).ValueKind != JsonValueKind.Object) return null;
                    await SendAsync(process, """{"method":"initialized"}""", token);
                    await SendAsync(process, """{"id":2,"method":"account/read","params":{"refreshToken":false}}""", token);
                    var result = await ReadResultAsync(process, 2, token);
                    var accountType = ReadProperty(ReadProperty(result, "account"), "type");
                    signedIn = accountType.ValueKind == JsonValueKind.String && accountType.GetString() == "chatgpt";
                    if (!signedIn) return null;

                    await SendAsync(process, """{"id":3,"method":"account/rateLimits/read"}""", token);
                    return ParseLimits(await ReadResultAsync(process, 3, token));
                }
                finally
                {
                    await StopAppServerAsync(process);
                }
            }
            catch (Exception ex) when (ex is Win32Exception or IOException or JsonException or InvalidOperationException or OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Debug.WriteLine($"Could not read Codex limits: {ex.GetType().Name}");
                return signedIn ? new(null, null) : null;
            }
        }

        private static Process? StartAppServer()
        {
            foreach (var (file, npmScript) in GetLaunchCandidates())
            {
                var startInfo = new ProcessStartInfo(file)
                {
                    WorkingDirectory = Path.GetTempPath(),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardInputEncoding = new UTF8Encoding(false),
                    StandardOutputEncoding = Encoding.UTF8
                };
                if (npmScript != null) startInfo.ArgumentList.Add(npmScript);
                startInfo.ArgumentList.Add("app-server");
                startInfo.ArgumentList.Add("--listen");
                startInfo.ArgumentList.Add("stdio://");
                try
                {
                    if (Process.Start(startInfo) is { } process) return process;
                }
                catch (Win32Exception)
                {
                    // Continue to other installed distributions if this launcher is unavailable.
                }
            }
            return null;
        }

        private static IEnumerable<(string File, string? NpmScript)> GetLaunchCandidates()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string npmDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm");
            var directories = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rawDirectory in (string[])[
                Path.Combine(localAppData, "OpenAI", "Codex", "bin"),
                Path.Combine(localAppData, "Programs", "OpenAI", "Codex", "bin"),
                npmDirectory, .. directories])
            {
                string directory = rawDirectory.Trim().Trim('"');
                if (!Path.IsPathFullyQualified(directory) || !seen.Add(directory)) continue;

                string executable = Path.Combine(directory, "codex.exe");
                if (File.Exists(executable)) yield return (executable, null);

                string npmScript = Path.Combine(directory, "node_modules", "@openai", "codex", "bin", "codex.js");
                if (File.Exists(npmScript)) yield return ("node.exe", npmScript);
            }
        }

        private static async Task SendAsync(Process process, string message, CancellationToken token)
        {
            await process.StandardInput.WriteLineAsync(message.AsMemory(), token);
            await process.StandardInput.FlushAsync(token);
        }

        private static async Task<JsonElement> ReadResultAsync(Process process, int requestId, CancellationToken token)
        {
            while (await process.StandardOutput.ReadLineAsync(token) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var reply = JsonDocument.Parse(line);
                JsonElement id = ReadProperty(reply.RootElement, "id");
                if (id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out int actualId) && actualId == requestId)
                    return ReadProperty(reply.RootElement, "result").Clone();
            }
            return default;
        }

        private static async Task StopAppServerAsync(Process process)
        {
            try { process.StandardInput.Close(); }
            catch (IOException) { }

            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try { await process.WaitForExitAsync(shutdown.Token); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
            }
        }

        internal static CodexUsageLimits ParseLimits(JsonElement result)
        {
            JsonElement limits = ReadProperty(ReadProperty(result, "rateLimitsByLimitId"), "codex");
            if (limits.ValueKind != JsonValueKind.Object)
                limits = ReadProperty(result, "rateLimits");

            var primary = ParseWindow(ReadProperty(limits, "primary"));
            var secondary = ParseWindow(ReadProperty(limits, "secondary"));
            return new(
                primary is { DurationMinutes: 300 } ? primary : secondary is { DurationMinutes: 300 } ? secondary : null,
                primary is { DurationMinutes: 10080 } ? primary : secondary is { DurationMinutes: 10080 } ? secondary : null);
        }

        private static CodexUsageWindow? ParseWindow(JsonElement window)
        {
            JsonElement duration = ReadProperty(window, "windowDurationMins");
            JsonElement used = ReadProperty(window, "usedPercent");
            if (duration.ValueKind != JsonValueKind.Number || !duration.TryGetInt32(out int minutes) ||
                used.ValueKind != JsonValueKind.Number || !used.TryGetDouble(out double usedPercent) ||
                !double.IsFinite(usedPercent) || usedPercent < 0)
                return null;

            JsonElement reset = ReadProperty(window, "resetsAt");
            DateTimeOffset? resetsAt = reset.ValueKind == JsonValueKind.Number && reset.TryGetInt64(out long seconds)
                && seconds is > 0 and <= 253402300799 ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
            return new(minutes, Math.Max(0, 100 - usedPercent), resetsAt);
        }

        private static JsonElement ReadProperty(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;
    }
}
