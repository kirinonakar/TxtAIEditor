using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using static TxtAIEditor.Controls.AgentToolHelpers;

namespace TxtAIEditor.Controls
{
    // Live output hooks so the wait tool can show a countdown line in the output and chat tab.
    internal sealed record AgentWaitLiveActivity(Func<Func<string>, Task> Begin, Func<Task> End);

    // Built-in wait tool. The model waits once instead of polling with repeated tool calls.
    internal sealed class AgentWaitToolService
    {
        internal const int DefaultTimeoutSeconds = 60;
        internal const int MinimumSeconds = 1;
        internal const int MaximumTimeoutSeconds = 600;
        private const int PollIntervalMs = 200;

        internal const string InterruptedResult =
            "Wait interrupted by new user instructions. Consider the new instructions before waiting again.";

        private static readonly Task NeverComplete =
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;

        private enum WaitOutcome { Satisfied, TimedOut, Interrupted }

        private readonly record struct FileStamp(bool Exists, long Length, long LastWriteTicks);

        private sealed record WaitRequest(string Type, int Pid, string Path, TimeSpan Duration, string Description);

        private readonly AgentFileToolService _fileTools;
        private readonly Func<string, string, string> _getString;

        public AgentWaitToolService(AgentFileToolService fileTools, Func<string, string, string>? getString = null)
        {
            _fileTools = fileTools;
            _getString = getString ?? ((_, fallback) => fallback);
        }

        public static string? DescribeWait(JsonElement arguments) =>
            TryParse(arguments, out WaitRequest request, out _) ? request.Description : null;

        public async Task<string> WaitAsync(
            JsonElement arguments,
            Task? followUpRequested,
            CancellationToken cancellationToken,
            AgentWaitLiveActivity? liveActivity = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryParse(arguments, out WaitRequest request, out string parseError))
            {
                return "wait failed: " + parseError;
            }

            Func<bool> isSatisfied;
            if (request.Type == "sleep")
            {
                isSatisfied = static () => false;
            }
            else if (request.Type == "process_exit")
            {
                int pid = request.Pid;
                isSatisfied = () => !IsProcessAlive(pid);
            }
            else
            {
                string fullPath;
                try
                {
                    fullPath = await _fileTools.ResolveReadPathAsync(request.Path).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    return "wait failed: " + ex.Message;
                }

                if (request.Type == "file_exists")
                {
                    isSatisfied = () => File.Exists(fullPath) || Directory.Exists(fullPath);
                }
                else
                {
                    FileStamp baseline = ReadFileStamp(fullPath);
                    isSatisfied = () => ReadFileStamp(fullPath) != baseline;
                }
            }

            var stopwatch = Stopwatch.StartNew();
            bool completed = false;
            Func<string> liveLabel = () => BuildCountdownLabel(request, stopwatch, completed);
            if (liveActivity != null)
            {
                await liveActivity.Begin(liveLabel).ConfigureAwait(false);
            }

            WaitOutcome outcome;
            try
            {
                outcome = await WaitForConditionAsync(
                    isSatisfied, request.Duration, followUpRequested, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                completed = true;
                if (liveActivity != null)
                {
                    await liveActivity.End().ConfigureAwait(false);
                }
            }

            if (outcome == WaitOutcome.Interrupted)
            {
                return InterruptedResult;
            }

            string elapsed = FormatSeconds(stopwatch.Elapsed.TotalSeconds);
            if (request.Type == "sleep")
            {
                return $"Waited {elapsed}s.";
            }

            return outcome == WaitOutcome.Satisfied
                ? $"Wait satisfied after {elapsed}s: {request.Description}."
                : $"Wait finished after {elapsed}s without meeting the condition: {request.Description}.";
        }

        private string BuildCountdownLabel(WaitRequest request, Stopwatch stopwatch, bool completed)
        {
            if (completed)
            {
                return string.Format(
                    _getString("AgentWaitCountdownDoneFormat", "대기 완료: {0}"),
                    request.Description);
            }

            int remainingSeconds = Math.Max(0, (int)Math.Ceiling(request.Duration.TotalSeconds - stopwatch.Elapsed.TotalSeconds));
            return string.Format(
                _getString("AgentWaitCountdownFormat", "대기 중: {0} · 남은 시간 {1}초"),
                request.Description,
                remainingSeconds);
        }

        private static async Task<WaitOutcome> WaitForConditionAsync(
            Func<bool> isSatisfied, TimeSpan timeout, Task? followUpRequested, CancellationToken cancellationToken)
        {
            var stopwatch = Stopwatch.StartNew();
            while (true)
            {
                if (isSatisfied())
                {
                    return WaitOutcome.Satisfied;
                }

                TimeSpan remaining = timeout - stopwatch.Elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    return WaitOutcome.TimedOut;
                }

                TimeSpan delay = remaining < TimeSpan.FromMilliseconds(PollIntervalMs)
                    ? remaining
                    : TimeSpan.FromMilliseconds(PollIntervalMs);
                await DelayOrInterruptAsync(delay, followUpRequested, cancellationToken).ConfigureAwait(false);
                if (followUpRequested?.IsCompleted == true)
                {
                    return WaitOutcome.Interrupted;
                }

                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        private static async Task DelayOrInterruptAsync(TimeSpan delay, Task? followUpRequested, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The delay task ignores cancellation so an interrupted wait cannot leave an
            // unobserved faulted task behind; WaitAsync surfaces cancellation instead.
            Task delayTask = Task.Delay(delay);
            Task interruptTask = followUpRequested ?? NeverComplete;
            if (interruptTask.IsCompleted)
            {
                return;
            }

            await Task.WhenAny(delayTask, interruptTask).WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        private static bool IsProcessAlive(int pid)
        {
            try
            {
                using Process process = Process.GetProcessById(pid);
                return !process.HasExited;
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
            catch (Win32Exception)
            {
                // The process exists but cannot be inspected; treat it as running.
                return true;
            }
        }

        private static FileStamp ReadFileStamp(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    return new FileStamp(true, 0, new DirectoryInfo(path).LastWriteTimeUtc.Ticks);
                }

                var info = new FileInfo(path);
                return info.Exists
                    ? new FileStamp(true, info.Length, info.LastWriteTimeUtc.Ticks)
                    : default;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return default;
            }
        }

        private static string FormatSeconds(double seconds) =>
            seconds.ToString("0.0", CultureInfo.InvariantCulture);

        private static bool TryParse(JsonElement arguments, out WaitRequest request, out string error)
        {
            request = null!;
            error = string.Empty;

            if (arguments.ValueKind != JsonValueKind.Object)
            {
                error = "arguments must be an object with seconds or condition.";
                return false;
            }

            string type = "sleep";
            int pid = TryGetPositiveInt(arguments, "pid", "process_id", "processId");
            string path = GetFirstStringArgument(arguments, "path", "file", "filePath", "file_path");
            int? seconds = TryGetSeconds(arguments, "seconds", "duration_seconds", "durationSeconds", "duration");
            int? timeoutSeconds = TryGetSeconds(arguments, "timeout_seconds", "timeoutSeconds", "timeout");

            if (arguments.TryGetProperty("condition", out JsonElement condition))
            {
                if (condition.ValueKind == JsonValueKind.String)
                {
                    type = condition.GetString() ?? string.Empty;
                }
                else if (condition.ValueKind == JsonValueKind.Object)
                {
                    type = GetFirstStringArgument(condition, "type", "condition", "kind", "name");
                    if (pid == 0)
                    {
                        pid = TryGetPositiveInt(condition, "pid", "process_id", "processId");
                    }
                    if (path.Length == 0)
                    {
                        path = GetFirstStringArgument(condition, "path", "file", "filePath", "file_path", "target");
                    }
                    seconds ??= TryGetSeconds(condition, "seconds", "duration_seconds", "durationSeconds", "duration");
                    timeoutSeconds ??= TryGetSeconds(condition, "timeout_seconds", "timeoutSeconds", "timeout");
                }
                else
                {
                    error = "condition must be an object or a condition type string.";
                    return false;
                }
            }

            type = type.Trim().Replace('-', '_').Replace(' ', '_').ToLowerInvariant();
            if (type.Length == 0)
            {
                type = "sleep";
            }

            if (type == "sleep")
            {
                int sleepSeconds = seconds ?? timeoutSeconds ?? DefaultTimeoutSeconds;
                if (sleepSeconds is < MinimumSeconds or > MaximumTimeoutSeconds)
                {
                    error = $"seconds must be an integer from {MinimumSeconds} to {MaximumTimeoutSeconds}.";
                    return false;
                }

                request = new WaitRequest(type, 0, string.Empty, TimeSpan.FromSeconds(sleepSeconds), $"{sleepSeconds}s");
                return true;
            }

            if (type == "job_completed")
            {
                error = "job_completed is not available. Use wait_subagent for subagent jobs, or process_exit and file_exists for processes and files.";
                return false;
            }

            if (type is not ("process_exit" or "file_exists" or "file_changed"))
            {
                error = $"unknown condition type '{type}'. Supported: sleep, process_exit, file_exists, file_changed.";
                return false;
            }

            if (type == "process_exit" && pid <= 0)
            {
                error = "process_exit requires an integer pid.";
                return false;
            }

            if (type != "process_exit" && string.IsNullOrWhiteSpace(path))
            {
                error = $"{type} requires a path.";
                return false;
            }

            int waitSeconds = timeoutSeconds ?? DefaultTimeoutSeconds;
            if (waitSeconds is < MinimumSeconds or > MaximumTimeoutSeconds)
            {
                error = $"timeout_seconds must be an integer from {MinimumSeconds} to {MaximumTimeoutSeconds}.";
                return false;
            }

            string description = type == "process_exit"
                ? $"process_exit (pid {pid})"
                : $"{type} ({path})";
            request = new WaitRequest(type, pid, path, TimeSpan.FromSeconds(waitSeconds), description);
            return true;
        }

        private static int? TryGetSeconds(JsonElement arguments, params string[] names)
        {
            if (arguments.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (string name in names)
            {
                if (!arguments.TryGetProperty(name, out JsonElement property))
                {
                    continue;
                }

                if (property.ValueKind == JsonValueKind.Number && property.TryGetDouble(out double number))
                {
                    return (int)Math.Round(number);
                }

                if (property.ValueKind == JsonValueKind.String &&
                    double.TryParse(property.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                {
                    return (int)Math.Round(parsed);
                }
            }

            return null;
        }

        private static int TryGetPositiveInt(JsonElement arguments, params string[] names)
        {
            if (arguments.ValueKind != JsonValueKind.Object)
            {
                return 0;
            }

            foreach (string name in names)
            {
                if (TryGetIntArgument(arguments, name, out int value) && value > 0)
                {
                    return value;
                }
            }

            return 0;
        }
    }
}
