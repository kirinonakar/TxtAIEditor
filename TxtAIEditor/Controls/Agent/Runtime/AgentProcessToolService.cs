using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using TxtAIEditor.Core.Services;
using static TxtAIEditor.Controls.AgentProcessJob;

namespace TxtAIEditor.Controls
{
    internal sealed class AgentProcessToolService
    {
        internal const int DefaultPowerShellTimeoutMs = 120000;
        internal const int MinimumProcessTimeoutMs = 1000;
        internal const int MaximumProcessTimeoutMs = 300000;

        private readonly AgentWorkspaceFileResolver _workspace;
        private readonly Func<string, int, CancellationToken, Task<string>> _searchTextFallbackAsync;
        private readonly Func<string, Task<bool>> _confirmPowerShellAsync;
        private readonly Action<string>? _reportActivity;
        private readonly Func<string, string, string> _getString;

        public AgentProcessToolService(
            AgentWorkspaceFileResolver workspace,
            Func<string, int, CancellationToken, Task<string>> searchTextFallbackAsync,
            Func<string, Task<bool>> confirmPowerShellAsync,
            Action<string>? reportActivity = null,
            Func<string, string, string>? getString = null)
        {
            _workspace = workspace;
            _searchTextFallbackAsync = searchTextFallbackAsync;
            _confirmPowerShellAsync = confirmPowerShellAsync;
            _reportActivity = reportActivity;
            _getString = getString ?? ((_, fallback) => fallback);
        }

        public async Task<string> RunRgAsync(string arguments, int timeoutMs, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(arguments))
            {
                return "run_rg failed: arguments are empty.";
            }

            string resolvedRg = ResolveExecutablePath("rg");
            string workspaceRoot = _workspace.ResolveWorkspaceRoot();
            int effectiveTimeoutMs = timeoutMs <= 0 ? 10000 : timeoutMs;

            RgCommandPlan plan;
            try { plan = RgCommandPlan.Parse(arguments, false); }
            catch (ArgumentException ex) { return "run_rg failed: " + ex.Message; }
            bool hasExternalPaths = await plan.AuthorizeReadPathsAsync(workspaceRoot, _workspace, cancellationToken);
            string result = await RunProcessAsync(resolvedRg, string.Empty, workspaceRoot, effectiveTimeoutMs,
                cancellationToken, argumentList: plan.Arguments, rgPlan: plan);

            if (!hasExternalPaths && (LooksLikeProcessStartFailure(result) || result.Contains("timed out after", StringComparison.OrdinalIgnoreCase)))
            {
                string query = ExtractQueryFromRgArguments(arguments);
                if (!string.IsNullOrWhiteSpace(query))
                {
                    string fallbackResult = await _searchTextFallbackAsync(query, 80, cancellationToken);
                    return $"[run_rg unavailable: fell back to search_text for query \"{query}\"]\n{fallbackResult}";
                }
            }

            // ripgrep exits with code 1 when no matches are found, which is normal
            // behavior and should not be treated as a tool failure by IsSuccessfulToolResult.
            var rgExitCodeMatch = Regex.Match(result, @"(?:^|\n)\[exit_code\]\s+(-?\d+)\s*$", RegexOptions.IgnoreCase);
            if (rgExitCodeMatch.Success &&
                int.TryParse(rgExitCodeMatch.Groups[1].Value, out int rgExitCode) &&
                rgExitCode == 1 &&
                !result.Contains("failed to start") &&
                !result.Contains("timed out"))
            {
                result += "\n[ripgrep_no_matches]";
            }

            return result;
        }

        public async Task<string> SearchDocumentAsync(string query, string path, string glob, bool useRegex,
            bool matchCase, int timeoutMs, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(query))
                return "search_document failed: query is empty.";

            string? executable = RSeekLite.FindExecutable();
            if (executable == null)
                return "search_document failed: rsl.exe was not found on PATH.";

            // RSeekLite consumes --data-dir anywhere in argv, even in a pattern or glob.
            if (glob == "--data-dir")
                return "search_document failed: --data-dir is reserved by RSeekLite.";
            if (query == "--data-dir")
            {
                query = "(?:--data-dir)";
                useRegex = true;
            }

            string workspaceRoot = _workspace.ResolveWorkspaceRoot();
            string target = string.IsNullOrWhiteSpace(path) ? workspaceRoot
                : await _workspace.ResolveSearchReadPathAsync(path, cancellationToken);

            // Explicit form of 'rsl PATTERN PATH' also accepts patterns beginning with '-'.
            var arguments = new List<string> { "--content", query, "--rg" };
            if (!useRegex) arguments.Add("-F");
            if (matchCase) arguments.Add("-s");
            if (!string.IsNullOrWhiteSpace(glob))
            {
                arguments.Add("-g");
                arguments.Add(glob);
            }
            arguments.Add("--");
            arguments.Add(target);

            string result = await RunProcessAsync(executable, string.Empty, workspaceRoot,
                timeoutMs <= 0 ? RSeekLite.DefaultTimeoutMs : timeoutMs, cancellationToken,
                argumentList: arguments, searchPath: target);
            // Older rsl versions return 0 for no matches. Some also return 1 for
            // errors, so only classify a completely silent exit as an empty search.
            return result switch
            {
                "\n[exit_code] 0" => "No matches found." + result,
                "\n[exit_code] 1" => AgentToolHelpers.DocumentNoMatchMessage + result + "\n[ripgrep_no_matches]",
                _ => result
            };
        }

        public async Task<string> RunRgaAsync(string arguments, int timeoutMs, CancellationToken cancellationToken = default,
            bool includeNotebooks = false, bool includeArchives = false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (RSeekLite.FindExecutable() != null)
                return "run_rga failed: use search_document with a query and optional path instead.";

            if (string.IsNullOrWhiteSpace(arguments))
            {
                return "run_rga failed: arguments are empty.";
            }

            string resolvedRga = ResolveExecutablePath("rga");
            string workspaceRoot = _workspace.ResolveWorkspaceRoot();
            int effectiveTimeoutMs = timeoutMs <= 0 ? 10000 : timeoutMs;

            RgCommandPlan plan;
            try
            {
                plan = RgCommandPlan.Parse(arguments, true, includeNotebooks, includeArchives);
            }
            catch (ArgumentException ex) { return "run_rga failed: " + ex.Message; }
            string result = await RunProcessAsync(resolvedRga, string.Empty, workspaceRoot, effectiveTimeoutMs,
                cancellationToken, argumentList: plan.Arguments, rgPlan: plan);

            if (LooksLikeProcessStartFailure(result))
            {
                return $"{result}\nNote: Make sure 'ripgrep-all' (rga) is installed and available in the system PATH.";
            }

            // ripgrep-all also exits with code 1 when no matches are found.
            var rgaExitCodeMatch = Regex.Match(result, @"(?:^|\n)\[exit_code\]\s+(-?\d+)\s*$", RegexOptions.IgnoreCase);
            if (rgaExitCodeMatch.Success &&
                int.TryParse(rgaExitCodeMatch.Groups[1].Value, out int rgaExitCode) &&
                rgaExitCode == 1 &&
                !result.Contains("failed to start"))
            {
                result += "\n[ripgrep_no_matches]";
            }

            return result;
        }

        public async Task<string> RunPowerShellAsync(string command, int timeoutMs, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(command))
            {
                return "run_powershell failed: command is empty.";
            }

            command = NormalizePowerShellTextWriteSafety(command);

            bool isDangerous = AgentToolHelpers.IsDangerousPowerShellCommand(command);
            if ((isDangerous || !IsClearlySafePowerShell(command)) && !await _confirmPowerShellAsync(command))
            {
                return "run_powershell cancelled by user.";
            }

            var profile = TerminalShellProfile.Resolve("PowerShell");
            string shellPath = profile.ExecutablePath;
            string encodedCommand = BuildEncodedPowerShellCommand(shellPath, "$env:PYTHONUTF8 = '1'; $env:PYTHONIOENCODING = 'utf-8'; " + command);

            var environmentVariables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["PYTHONUTF8"] = "1",
                ["PYTHONIOENCODING"] = "utf-8"
            };

            return await RunProcessAsync(
                shellPath,
                $"-NoLogo -NoProfile -ExecutionPolicy Bypass -EncodedCommand {encodedCommand}",
                _workspace.ResolveWorkspaceRoot(),
                timeoutMs <= 0 ? DefaultPowerShellTimeoutMs : timeoutMs,
                cancellationToken,
                Encoding.UTF8,
                environmentVariables);
        }

        [DllImport("kernel32.dll")]
        private static extern uint GetACP();

        private static Encoding GetSystemAnsiEncoding()
        {
            try
            {
                int acp = (int)GetACP();
                if (acp > 0)
                {
                    return Encoding.GetEncoding(acp);
                }
            }
            catch
            {
            }
            return Encoding.UTF8;
        }

        private static string DecodeBytes(byte[] bytes, Encoding preferredEncoding)
        {
            if (bytes == null || bytes.Length == 0)
            {
                return string.Empty;
            }

            if (TextEncodingService.IsValidUtf8(bytes))
            {
                return Encoding.UTF8.GetString(bytes);
            }

            try
            {
                var systemEncoding = GetSystemAnsiEncoding();
                return systemEncoding.GetString(bytes);
            }
            catch
            {
                return preferredEncoding.GetString(bytes);
            }
        }

        private static string DecodeTruncatedBytes(byte[] bytes, bool tail, Encoding preferredEncoding)
        {
            // A byte capture can split a UTF-8 scalar at the omitted boundary. Do not
            // mistake that single partial scalar for an ANSI-encoded entire stream.
            for (int trim = 0; trim <= 3 && trim < bytes.Length; trim++)
            {
                byte[] candidate = tail ? bytes.AsSpan(trim).ToArray() : bytes.AsSpan(0, bytes.Length - trim).ToArray();
                if (TextEncodingService.IsValidUtf8(candidate)) return Encoding.UTF8.GetString(candidate);
            }
            return DecodeBytes(bytes, preferredEncoding);
        }

        private static string ParseCliXml(string clixml)
        {
            if (string.IsNullOrWhiteSpace(clixml) || !clixml.StartsWith("#< CLIXML"))
            {
                return clixml;
            }

            try
            {
                string xmlContent = clixml.Substring("#< CLIXML".Length).Trim();
                var doc = System.Xml.Linq.XDocument.Parse(xmlContent);
                var ns = doc.Root?.Name.Namespace ?? System.Xml.Linq.XNamespace.None;

                var lines = new List<string>();

                var sElements = doc.Descendants(ns + "S").ToList();
                foreach (var s in sElements)
                {
                    string? sAttr = s.Attribute("S")?.Value;
                    string? nAttr = s.Attribute("N")?.Value;

                    if (sAttr == "Error" || sAttr == "Warning")
                    {
                        lines.Add(DecodeCliXmlString(s.Value));
                    }
                    else if (nAttr == "Message")
                    {
                        lines.Add(DecodeCliXmlString(s.Value));
                    }
                }

                if (lines.Count > 0)
                {
                    return string.Join("", lines).Trim();
                }

                var toStrings = doc.Descendants(ns + "ToString").Select(x => x.Value).ToList();
                if (toStrings.Count > 0)
                {
                    return string.Join(Environment.NewLine, toStrings.Select(DecodeCliXmlString)).Trim();
                }
            }
            catch
            {
            }

            try
            {
                var matches = Regex.Matches(clixml, @"<S\b[^>]*>([^<]*)</S>");
                var fallbackLines = new List<string>();
                foreach (Match m in matches)
                {
                    string val = m.Groups[1].Value;
                    fallbackLines.Add(DecodeCliXmlString(val));
                }
                if (fallbackLines.Count > 0)
                {
                    return string.Join("", fallbackLines).Trim();
                }
            }
            catch
            {
            }

            return clixml;
        }

        private static string DecodeCliXmlString(string input)
        {
            if (string.IsNullOrEmpty(input)) return string.Empty;
            string decoded = Regex.Replace(input, @"_x([0-9a-fA-F]{4})_", m =>
            {
                return ((char)Convert.ToUInt16(m.Groups[1].Value, 16)).ToString();
            });
            decoded = Regex.Replace(decoded, @"\x1B\[[0-9;]*[a-zA-Z]", "");
            return decoded;
        }

        private static async Task ObserveProcessCompletionAsync(Task completion)
        {
            try { await completion; }
            catch (Exception ex) { Debug.WriteLine(ex); }
        }

        private static AgentProcessTreeFallback? TryTrackProcessTree(Process process)
        {
            try { return new AgentProcessTreeFallback(process); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                Trace.TraceWarning("Agent could not retain the launcher process handle: {0}", ex.Message);
                return null;
            }
        }

        private static async Task WaitForProcessAsync(
            Task completion, TimeSpan timeout, AgentProcessTreeFallback? fallback, CancellationToken token)
        {
            if (fallback == null)
            {
                await completion.WaitAsync(timeout, token);
                return;
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(timeout);
            try
            {
                while (!completion.IsCompleted)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    fallback.CaptureDescendants();
                    await Task.WhenAny(completion, Task.Delay(100, deadline.Token));
                }
                await completion.WaitAsync(deadline.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                throw new TimeoutException();
            }
        }

        private void ReportProcessWarning(string key, string fallback, params object[] arguments)
        {
            Trace.TraceWarning(fallback, arguments);
            try { _reportActivity?.Invoke(string.Format(_getString(key, fallback), arguments)); }
            catch (Exception ex) { Trace.TraceWarning("Agent could not report process warning: {0}", ex.Message); }
        }

        private async Task<string> RunProcessAsync(
            string fileName,
            string arguments,
            string workingDirectory,
            int timeoutMs,
            CancellationToken cancellationToken,
            Encoding? outputEncoding = null,
            IReadOnlyDictionary<string, string>? environmentVariables = null,
            IReadOnlyList<string>? argumentList = null,
            RgCommandPlan? rgPlan = null,
            string? searchPath = null)
        {
            using var process = new Process();
            using SafeFileHandle job = CreateJobObjectW(IntPtr.Zero, null);
            string? jobFailure = job.IsInvalid ? $"CreateJobObject (Win32 {Marshal.GetLastWin32Error()})" : null;
            var encoding = outputEncoding ?? Encoding.UTF8;
            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = encoding,
                StandardErrorEncoding = encoding
            };

            if (argumentList != null)
            {
                foreach (string argument in argumentList) startInfo.ArgumentList.Add(argument);
                startInfo.Environment.Remove("RIPGREP_CONFIG_PATH");
                startInfo.Environment.Remove("RGA_CONFIG");
            }

            if (environmentVariables != null)
            {
                foreach (var pair in environmentVariables)
                {
                    startInfo.Environment[pair.Key] = pair.Value;
                }
            }

            process.StartInfo = startInfo;

            AgentWorkspaceFileResolver.VerifyPinnedWorkspace(workingDirectory);
            if (searchPath != null) AgentWorkspaceFileResolver.VerifyPhysicalPath(searchPath);
            rgPlan?.ValidateExplicitPaths(workingDirectory, path => _workspace.ResolveInsideWorkspace(path));
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                process.Start();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return $"{fileName} failed to start: {ex.Message}";
            }
            if (jobFailure == null)
            {
                try
                {
                    if (!AssignProcessToJobObject(job, process.SafeHandle))
                    {
                        jobFailure = $"AssignProcessToJobObject (Win32 {Marshal.GetLastWin32Error()})";
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                    jobFailure = $"AssignProcessToJobObject ({ex.Message})";
                }
            }
            using AgentProcessTreeFallback? fallback = jobFailure != null ? TryTrackProcessTree(process) : null;
            if (jobFailure != null)
            {
                ReportProcessWarning("AgentProcessJobFallbackFormat",
                    "Could not contain {0} in a Job Object. Descendant cleanup will be attempted. {1}",
                    Path.GetFileName(fileName), jobFailure);
            }

            using var captureCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var stdoutTask = AgentProcessOutputCapture.ReadAsync(process.StandardOutput.BaseStream, captureCancellation.Token);
            var stderrTask = AgentProcessOutputCapture.ReadAsync(process.StandardError.BaseStream, captureCancellation.Token);
            Task exitTask = process.WaitForExitAsync(captureCancellation.Token);
            Task completion = Task.WhenAll(exitTask, stdoutTask, stderrTask);

            int effectiveTimeoutMs = Math.Clamp(timeoutMs, MinimumProcessTimeoutMs, MaximumProcessTimeoutMs);
            try
            {
                await WaitForProcessAsync(completion, TimeSpan.FromMilliseconds(effectiveTimeoutMs), fallback, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                try
                {
                    if (jobFailure != null || !TerminateJobObject(job, 1))
                    {
                        if (jobFailure == null)
                        {
                            Trace.TraceWarning("Agent TerminateJobObject failed (Win32 {0}).", Marshal.GetLastWin32Error());
                        }
                        using AgentProcessTreeFallback? cleanupOnly = fallback == null ? TryTrackProcessTree(process) : null;
                        if ((fallback ?? cleanupOnly)?.Terminate() != true)
                        {
                            if (!process.HasExited)
                            {
                                process.Kill(entireProcessTree: true);
                            }
                            ReportProcessWarning("AgentProcessCleanupIncompleteFormat",
                                "Could not confirm cleanup for all descendants of {0}.", Path.GetFileName(fileName));
                        }
                    }
                }
                catch (Exception killError)
                {
                    ReportProcessWarning("AgentProcessCleanupFailedFormat",
                        "Process cleanup failed for {0}. {1}", Path.GetFileName(fileName), killError.Message);
                }

                captureCancellation.Cancel();
                process.StandardOutput.Dispose();
                process.StandardError.Dispose();
                Task shutdown = Task.WhenAll(process.WaitForExitAsync(), ObserveProcessCompletionAsync(completion));
                try { await shutdown.WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (TimeoutException)
                {
                    _ = ObserveProcessCompletionAsync(shutdown);
                    ReportProcessWarning("AgentProcessCleanupIncompleteFormat",
                        "Could not confirm cleanup for all descendants of {0}.", Path.GetFileName(fileName));
                }
                catch (Exception shutdownError) { Debug.WriteLine(shutdownError); }
                cancellationToken.ThrowIfCancellationRequested();
                return $"{fileName} timed out after {effectiveTimeoutMs}ms.";
            }

            string DecodeCapture((byte[] Head, byte[] Tail, bool Truncated) capture)
            {
                if (capture.Truncated)
                    return DecodeTruncatedBytes(capture.Head, false, encoding) + "\n[output truncated in middle]\n" + DecodeTruncatedBytes(capture.Tail, true, encoding);
                byte[] bytes = new byte[capture.Head.Length + capture.Tail.Length];
                capture.Head.CopyTo(bytes, 0);
                capture.Tail.CopyTo(bytes, capture.Head.Length);
                return DecodeBytes(bytes, encoding);
            }

            var stdoutCapture = await stdoutTask;
            if (rgPlan?.HasFilters == true && stdoutCapture.Truncated)
                return "Search failed: output exceeds the capture limit; narrow the search or use run_powershell to evaluate the pipeline. No partial filter result was returned.";

            string stdout = DecodeCapture(stdoutCapture);
            string stderr = ParseCliXml(DecodeCapture(await stderrTask));

            string filteredOutput = rgPlan?.ApplyFilters(stdout) ?? stdout;
            if (rgPlan?.ScopeNote != null) filteredOutput = rgPlan.ScopeNote + "\n" + filteredOutput;
            return AgentProcessOutputCapture.FormatOutput(filteredOutput, stderr, process.ExitCode);
        }

        private static string ResolveExecutablePath(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return fileName;
            }

            string candidate = string.Empty;
            if (Path.IsPathRooted(fileName))
            {
                candidate = fileName;
            }
            else
            {
                string? pathValue = Environment.GetEnvironmentVariable("PATH");
                if (!string.IsNullOrWhiteSpace(pathValue))
                {
                    string searchName = fileName;
                    if (!searchName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        searchName += ".exe";
                    }

                    foreach (string directory in pathValue.Split(Path.PathSeparator))
                    {
                        if (string.IsNullOrWhiteSpace(directory))
                        {
                            continue;
                        }

                        try
                        {
                            string path = Path.Combine(directory.Trim(), searchName);
                            if (File.Exists(path))
                            {
                                candidate = path;
                                break;
                            }
                        }
                        catch
                        {
                        }
                    }
                }
            }

            if (string.IsNullOrEmpty(candidate) || !File.Exists(candidate))
            {
                return fileName;
            }

            try
            {
                var fileInfo = new FileInfo(candidate);
                if (fileInfo.Exists)
                {
                    var target = fileInfo.ResolveLinkTarget(returnFinalTarget: true);
                    if (target != null)
                    {
                        return target.FullName;
                    }
                }
            }
            catch
            {
            }

            return candidate;
        }

        private static string ExtractQueryFromRgArguments(string arguments)
        {
            if (string.IsNullOrWhiteSpace(arguments))
            {
                return string.Empty;
            }

            var match = Regex.Match(arguments, @"(?:-e|--regexp|-F|--fixed-strings)\s+""([^""]+)""");
            if (match.Success) return match.Groups[1].Value;

            match = Regex.Match(arguments, @"(?:-e|--regexp|-F|--fixed-strings)\s+'([^']+)'");
            if (match.Success) return match.Groups[1].Value;

            match = Regex.Match(arguments, @"(?:-e|--regexp|-F|--fixed-strings)\s+(\S+)");
            if (match.Success) return match.Groups[1].Value;

            var quotedMatches = Regex.Matches(arguments, @"""([^""]+)""");
            if (quotedMatches.Count > 0)
            {
                foreach (Match m in quotedMatches)
                {
                    string val = m.Groups[1].Value;
                    if (!val.StartsWith('-'))
                    {
                        return val;
                    }
                }
            }

            quotedMatches = Regex.Matches(arguments, @"'([^']+)'");
            if (quotedMatches.Count > 0)
            {
                foreach (Match m in quotedMatches)
                {
                    string val = m.Groups[1].Value;
                    if (!val.StartsWith('-'))
                    {
                        return val;
                    }
                }
            }

            string[] tokens = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            for (int i = tokens.Length - 1; i >= 0; i--)
            {
                string token = tokens[i];
                if (!token.StartsWith('-'))
                {
                    if (i > 0 && (tokens[i - 1] == "-g" || tokens[i - 1] == "-t" || tokens[i - 1] == "--type" || tokens[i - 1] == "-e"))
                    {
                        continue;
                    }
                    return token;
                }
            }

            string cleaned = Regex.Replace(arguments, @"-[a-zA-Z0-9\-]+", "").Trim();
            cleaned = cleaned.Replace("\"", "").Replace("'", "").Trim();
            return cleaned;
        }

        private static bool LooksLikeProcessStartFailure(string result)
        {
            return result.Contains("failed to start", StringComparison.OrdinalIgnoreCase) ||
                   result.Contains("is not recognized as the name of a cmdlet", StringComparison.OrdinalIgnoreCase);
        }


        private static string BuildEncodedPowerShellCommand(string shellPath, string scriptBody)
        {
            string normalizedBody = scriptBody.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n");
            string utf8Command = "$utf8NoBom = [System.Text.UTF8Encoding]::new($false); $OutputEncoding = $utf8NoBom; " +
                "try { [Console]::OutputEncoding = $utf8NoBom; [Console]::InputEncoding = $utf8NoBom } catch {}; " +
                "try { $PSDefaultParameterValues['*:Encoding'] = 'utf8' } catch {}; " +
                BuildPowerShell7RedirectPrelude(shellPath) +
                normalizedBody;
            return Convert.ToBase64String(Encoding.Unicode.GetBytes(utf8Command));
        }


        private static bool IsClearlySafePowerShell(string command)
        {
            if (string.IsNullOrWhiteSpace(command))
            {
                return false;
            }

            string normalized = command.Trim().ToLowerInvariant();

            string[] riskyOperators = { ";", "&&", "||", "|", ">", ">>", "$(", "@(", "&", "\n", "\r", "`" };
            if (riskyOperators.Any(op => normalized.Contains(op, StringComparison.Ordinal)))
            {
                return false;
            }

            string[] safePrefixes =
            {
                "get-childitem",
                "gci",
                "dir",
                "ls",
                "get-content",
                "gc",
                "select-string",
                "test-path",
                "get-item",
                "get-command",
                "where.exe",
                "git status",
                "git diff",
                "git log",
                "dotnet --info"
            };

            bool startsWithSafePrefix = safePrefixes.Any(prefix =>
            {
                if (normalized == prefix) return true;
                if (normalized.StartsWith(prefix + " ", StringComparison.Ordinal)) return true;
                return false;
            });

            if (!startsWithSafePrefix)
            {
                return false;
            }

            string[] risky =
            {
                "set-content", "add-content", "out-file",
                "new-item", "remove-item", "move-item", "rename-item", "copy-item",
                "invoke-expression", "iex", "invoke-webrequest", "iwr", "curl",
                "start-process", "cmd ", "cmd.exe", "powershell", "pwsh",
                "reg ", "schtasks", "icacls", "takeown"
            };

            if (risky.Any(x => normalized.Contains(x, StringComparison.Ordinal)))
            {
                return false;
            }

            return true;
        }

        private static string BuildPowerShell7RedirectPrelude(string shellPath)
        {
            if (!string.Equals(Path.GetFileName(shellPath), "pwsh.exe", StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }

            string escapedShellPath = shellPath.Replace("'", "''", StringComparison.Ordinal);
            return $"try {{ Set-Alias -Name powershell -Value '{escapedShellPath}' -Scope Script; Set-Alias -Name powershell.exe -Value '{escapedShellPath}' -Scope Script }} catch {{}}; ";
        }

        private static string NormalizePowerShellTextWriteSafety(string command)
        {
            bool writesText = Regex.IsMatch(command, @"(?i)\bSet-Content\b");
            if (!writesText)
            {
                return command;
            }

            if (Regex.IsMatch(command, @"(?i)\bGet-Content\b"))
            {
                command = AddMissingPowerShellSwitch(command, "Get-Content", "-Raw");
            }

            return AddMissingPowerShellSwitch(command, "Set-Content", "-NoNewline");
        }

        private static string AddMissingPowerShellSwitch(string command, string cmdletName, string switchName)
        {
            string invocationPattern = $@"(?is)\b{Regex.Escape(cmdletName)}\b(?<arguments>.*?)(?=(?:[;|\r\n]|$))";
            string escapedSwitch = Regex.Escape(switchName);

            return Regex.Replace(command, invocationPattern, match =>
            {
                if (Regex.IsMatch(match.Value, $@"(?i)(?<![\p{{L}}\p{{N}}_]){escapedSwitch}\b"))
                {
                    return match.Value;
                }

                return match.Value.Insert(cmdletName.Length, " " + switchName);
            });
        }
    }
}
