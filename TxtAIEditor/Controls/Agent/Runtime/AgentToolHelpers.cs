using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TxtAIEditor.Controls
{
    internal static class AgentToolHelpers
    {
        public const string EditFailureContextStartMarker = "[Edit failure context]";
        public const string EditFailureContextEndMarker = "[End edit failure context]";
        private const string ApplyPatchEndMarker = "*** End Patch";

        private static readonly Regex DangerousPowerShellCommandRegex = new(
            @"(?:\$home\b|(?<!\$)\b(Remove\w*|rm(?:dir|i)?|Clear-Content|Clear-Disk|Initialize-Disk|Resize-Partition|Set-Disk|(?<!message-)format(?!-(?:table|list)\b|=)|diskpart|del|delete|erase|rd|ri|mv|curl|wget|iwr|irm|Invoke-WebRequest|Invoke-RestMethod|Invoke-Expression|iex|EncodedCommand|mshta|bitsadmin|Start-BitsTransfer|Download(?:File|String|Data)\w*|Upload(?:File|String|Data|Values)\w*|certutil)\b|(?<![A-Za-z0-9_])-enc\w*\b)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex PowerShellPathTokenRegex = new(
            @"[^\s""'`;|&(){}\[\],]*[\\/][^\s""'`;|&(){}\[\],]*",
            RegexOptions.CultureInvariant);

        private static readonly Regex PowerShellStringEvaluatingCommandRegex = new(
            @"\b(?:iex|Invoke-Expression|Invoke-Command|icm|powershell|pwsh|cmd|scriptblock)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static string SanitizeApplyPatchText(string patchText)
        {
            string[] lines = patchText
                .Replace("\r\n", "\n", StringComparison.Ordinal)
                .Replace('\r', '\n')
                .Split('\n');

            for (int i = 0; i < lines.Length; i++)
            {
                if (!lines[i].StartsWith(ApplyPatchEndMarker, StringComparison.Ordinal))
                {
                    continue;
                }

                var sanitizedLines = lines.Take(i).ToList();
                sanitizedLines.Add(ApplyPatchEndMarker);
                return string.Join("\n", sanitizedLines);
            }

            return patchText;
        }

        public static JsonElement SanitizeApplyPatchArguments(JsonElement arguments)
        {
            if (arguments.ValueKind != JsonValueKind.Object)
            {
                return arguments;
            }

            bool changed = false;
            var sanitizedProperties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (JsonProperty property in arguments.EnumerateObject())
            {
                JsonElement value = property.Value.Clone();
                if (property.Value.ValueKind == JsonValueKind.String &&
                    property.Name is "patch" or "patchText" or "diff" or "content")
                {
                    string original = property.Value.GetString() ?? string.Empty;
                    string sanitized = SanitizeApplyPatchText(original);
                    if (!string.Equals(original, sanitized, StringComparison.Ordinal))
                    {
                        value = JsonSerializer.SerializeToElement(sanitized);
                        changed = true;
                    }
                }

                sanitizedProperties[property.Name] = value;
            }

            return changed
                ? JsonSerializer.SerializeToElement(sanitizedProperties)
                : arguments;
        }

        public static bool IsDangerousPowerShellCommand(string? command)
        {
            if (string.IsNullOrWhiteSpace(command))
            {
                return false;
            }

            // Paths and quoted literals contain data, not commands, so mask them before matching.
            string pathMaskedCommand = PowerShellPathTokenRegex.Replace(command, match => new string(' ', match.Length));
            string literalMaskedCommand = MaskPowerShellStringLiterals(pathMaskedCommand);
            if (DangerousPowerShellCommandRegex.IsMatch(literalMaskedCommand))
            {
                return true;
            }

            // Commands such as iex or powershell evaluate their string argument as code.
            return PowerShellStringEvaluatingCommandRegex.IsMatch(literalMaskedCommand) &&
                DangerousPowerShellCommandRegex.IsMatch(pathMaskedCommand);
        }

        public static bool IsUnchangedFileEditResult(string normalizedToolName, string toolResult)
        {
            if (!IsFileEditingTool(normalizedToolName))
            {
                return false;
            }

            string unchangedPrefix = $"{normalizedToolName} unchanged: ";
            if (toolResult.StartsWith(unchangedPrefix, StringComparison.Ordinal))
            {
                return true;
            }

            const string multiFilePatchHeader = "apply_patch multi-file results:";
            if (normalizedToolName != "apply_patch" ||
                !toolResult.StartsWith(multiFilePatchHeader, StringComparison.Ordinal))
            {
                return false;
            }

            string[] lines = toolResult.Split('\n');
            string unchangedItemPrefix = "- " + unchangedPrefix;
            return lines.Length > 1 &&
                lines[0].TrimEnd('\r') == multiFilePatchHeader &&
                lines.Skip(1).All(line => line.StartsWith(unchangedItemPrefix, StringComparison.Ordinal));
        }

        public static string TruncateForActivity(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return "(empty)";
            }

            value = value.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\n', ' ').Replace('\r', ' ');
            return value.Length > 120 ? value.Substring(0, 120) + "..." : value;
        }

        public static string TruncateForConfirmation(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return "(empty)";
            }

            value = value.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\n', ' ').Replace('\r', ' ');
            const int maxConfirmationChars = 40;
            return value.Length > maxConfirmationChars ? value.Substring(0, maxConfirmationChars) + "..." : value;
        }

        public static string WrapForConfirmation(string value, int maxCharsPerLine = 50)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return "(empty)";
            }

            if (maxCharsPerLine <= 0)
            {
                maxCharsPerLine = 100;
            }

            string normalized = value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            var outputLines = new List<string>();
            foreach (string rawLine in normalized.Split('\n'))
            {
                string line = rawLine;
                if (line.Length <= maxCharsPerLine)
                {
                    outputLines.Add(line);
                    continue;
                }

                int currentIndex = 0;
                while (currentIndex < line.Length)
                {
                    int remaining = line.Length - currentIndex;
                    if (remaining <= maxCharsPerLine)
                    {
                        outputLines.Add(line.Substring(currentIndex));
                        break;
                    }

                    int breakOffset = maxCharsPerLine;
                    int lastSpace = line.LastIndexOf(' ', currentIndex + maxCharsPerLine, maxCharsPerLine);
                    if (lastSpace > currentIndex)
                    {
                        breakOffset = lastSpace - currentIndex;
                    }

                    outputLines.Add(line.Substring(currentIndex, breakOffset).TrimEnd());
                    currentIndex += breakOffset;
                    while (currentIndex < line.Length && line[currentIndex] == ' ')
                    {
                        currentIndex++;
                    }
                }
            }

            return string.Join("\n", outputLines);
        }
        public static string GetStringArgument(JsonElement arguments, string name)
        {
            if (arguments.ValueKind == JsonValueKind.String)
            {
                return IsSingleStringArgumentName(name)
                    ? arguments.GetString() ?? string.Empty
                    : string.Empty;
            }

            if (arguments.ValueKind != JsonValueKind.Object)
            {
                return string.Empty;
            }

            if (!arguments.TryGetProperty(name, out var value))
            {
                return string.Empty;
            }

            return value.ValueKind switch
            {
                JsonValueKind.String => value.GetString() ?? string.Empty,
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
                _ => string.Empty
            };
        }

        public static string[] GetUrlsArgument(JsonElement arguments)
        {
            if (arguments.ValueKind == JsonValueKind.String)
            {
                string singleUrl = arguments.GetString() ?? string.Empty;
                return string.IsNullOrWhiteSpace(singleUrl)
                    ? Array.Empty<string>()
                    : new[] { singleUrl };
            }

            if (arguments.ValueKind != JsonValueKind.Object)
            {
                return Array.Empty<string>();
            }

            if (arguments.TryGetProperty("urls", out var urlsProp))
            {
                if (urlsProp.ValueKind == JsonValueKind.Array)
                {
                    var list = new List<string>();
                    foreach (var item in urlsProp.EnumerateArray())
                    {
                        string val = item.GetString() ?? "";
                        if (!string.IsNullOrEmpty(val))
                        {
                            list.Add(val);
                        }
                    }
                    if (list.Count > 0)
                    {
                        return list.ToArray();
                    }
                }
                else if (urlsProp.ValueKind == JsonValueKind.String)
                {
                    string singleUrl = urlsProp.GetString() ?? "";
                    if (!string.IsNullOrEmpty(singleUrl))
                    {
                        return new[] { singleUrl };
                    }
                }
            }

            string fallbackUrl = GetFirstStringArgument(arguments, "url", "uri", "address");
            if (!string.IsNullOrEmpty(fallbackUrl))
            {
                return new[] { fallbackUrl };
            }

            return Array.Empty<string>();
        }

        public static bool IsMutatingTool(string normalizedToolName)
        {
            return AgentMcpPluginManagerTool.IsInstallAlias(normalizedToolName) || normalizedToolName is "create_file"
                or "extract_document"
                or "overwrite_file"
                or "search_replace"
                or "replace_range"
                or "apply_patch"
                or "insert_text"
                or "create_tab"
                or "edit_tab"
                or "save_tab"
                or "append_to_file"
                or "merge_files"
                or "split_file"
                or "insert_to_file"
                or "make_plan";
        }

        public static void ClearCachedToolResults(Dictionary<string, string> toolResults, string normalizedToolName)
        {
            string prefix = normalizedToolName + ":";
            foreach (string key in toolResults.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            {
                toolResults.Remove(key);
            }
        }

        public static bool IsFileEditingTool(string normalizedToolName)
        {
            return normalizedToolName is "overwrite_file"
                or "search_replace"
                or "replace_range"
                or "apply_patch"
                or "append_to_file"
                or "merge_files"
                or "split_file"
                or "insert_to_file";
        }

        public static bool IsPlanRevisionEditTool(string normalizedToolName)
        {
            return normalizedToolName is "overwrite_file"
                or "search_replace"
                or "replace_range"
                or "apply_patch"
                or "append_to_file"
                or "insert_to_file";
        }

        public static string ResolveFullPath(string? path, string? workspaceRoot)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            try
            {
                string resolved = Path.IsPathRooted(path)
                    ? path
                    : string.IsNullOrWhiteSpace(workspaceRoot)
                        ? path
                        : Path.Combine(workspaceRoot, path);
                return Path.GetFullPath(resolved);
            }
            catch
            {
                return path;
            }
        }

        public static bool AreSameFile(string? pathA, string? pathB, string? workspaceRoot)
        {
            if (string.IsNullOrWhiteSpace(pathA) || string.IsNullOrWhiteSpace(pathB))
            {
                return false;
            }

            return string.Equals(
                ResolveFullPath(pathA, workspaceRoot),
                ResolveFullPath(pathB, workspaceRoot),
                StringComparison.OrdinalIgnoreCase);
        }

        internal const string DocumentNoMatchMessage = "No matches found (exit code 1).";

        internal static bool IsDocumentNoMatch(string toolName, string result) =>
            toolName.Equals("search_document", StringComparison.OrdinalIgnoreCase) &&
            (result.StartsWith(DocumentNoMatchMessage, StringComparison.Ordinal) ||
             // Older transcripts only recorded the exit status for a silent search.
             result.AsSpan().Trim().SequenceEqual("[exit_code] 1"));

        public static bool IsSuccessfulToolResult(string result)
        {
            if (string.IsNullOrWhiteSpace(result))
            {
                return false;
            }

            // A process may print arbitrary text, including file headers and failure
            // phrases. Its terminal exit status takes precedence over those contents.
            var exitCodeMatch = Regex.Match(result, @"(?:^|\r?\n)\[exit_code\]\s+(-?\d+)\s*(?:\r?\n\[ripgrep_no_matches\]\s*)?$", RegexOptions.IgnoreCase);
            if (exitCodeMatch.Success)
            {
                return int.TryParse(exitCodeMatch.Groups[1].Value, out int exitCode) &&
                    (exitCode == 0 || (exitCode == 1 && result.TrimEnd().EndsWith("[ripgrep_no_matches]", StringComparison.OrdinalIgnoreCase)));
            }

            // Tool-generated failure messages always start at the beginning of the
            // result string. Only check the first line so that file content or search
            // results containing these substrings deeper in the body are not mistaken
            // for failures (which would bypass non-verbose summarisation).
            string firstLine = result;
            int newlineIndex = result.IndexOf('\n');
            if (newlineIndex >= 0)
            {
                firstLine = result.Substring(0, newlineIndex);
            }
            firstLine = firstLine.TrimEnd('\r');

            // Internal file/search tools returning standard header blocks are successful
            if (firstLine.StartsWith("[File: ", StringComparison.OrdinalIgnoreCase) ||
                firstLine.StartsWith("[Files in ", StringComparison.OrdinalIgnoreCase) ||
                firstLine.StartsWith("[Matching files ", StringComparison.OrdinalIgnoreCase) ||
                firstLine.StartsWith("[Search results ", StringComparison.OrdinalIgnoreCase) ||
                firstLine.StartsWith("[Matches in ", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (firstLine.StartsWith("Tool failed:", StringComparison.OrdinalIgnoreCase) ||
                firstLine.StartsWith("Unknown tool:", StringComparison.OrdinalIgnoreCase) ||
                firstLine.StartsWith("blocked:", StringComparison.OrdinalIgnoreCase) ||
                firstLine.Contains(" failed to start:", StringComparison.OrdinalIgnoreCase) ||
                firstLine.Contains(" failed:", StringComparison.OrdinalIgnoreCase) ||
                firstLine.Contains(" cancelled", StringComparison.OrdinalIgnoreCase) ||
                firstLine.Contains(" timed out", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return true;
        }

        public static string ExtractPartialApplyPatchSummary(string result)
        {
            if (string.IsNullOrWhiteSpace(result))
            {
                return string.Empty;
            }

            const string marker = "apply_patch partial:";
            var summaries = new List<string>();
            foreach (string line in result.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
            {
                int markerIndex = line.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (markerIndex < 0)
                {
                    continue;
                }

                string summary = line.Substring(markerIndex).Trim();
                if (summary.Length > 0 && !summaries.Contains(summary, StringComparer.OrdinalIgnoreCase))
                {
                    summaries.Add(summary);
                }
            }

            return string.Join(Environment.NewLine, summaries);
        }

        public static string HideEditFailureContext(string result)
        {
            if (string.IsNullOrEmpty(result))
            {
                return string.Empty;
            }

            int markerIndex = result.IndexOf(
                EditFailureContextStartMarker,
                StringComparison.Ordinal);
            if (markerIndex < 0)
            {
                return result;
            }

            return result.Substring(0, markerIndex).TrimEnd();
        }

        public static string AppendToolStatusMessage(string result, string message)
        {
            string trimmedResult = (result ?? string.Empty).TrimEnd();
            if (string.IsNullOrWhiteSpace(message) ||
                trimmedResult.EndsWith(message, StringComparison.Ordinal))
            {
                return trimmedResult;
            }

            return $"{trimmedResult}\n{message}";
        }

        public static string BuildToolInvocationKey(string normalizedToolName, JsonElement arguments)
        {
            if (normalizedToolName == "run_powershell")
            {
                return normalizedToolName + ":" + NormalizePowerShellForDuplicateCheck(GetStringArgument(arguments, "command"));
            }

            var builder = new StringBuilder(normalizedToolName);
            builder.Append(':');
            AppendCanonicalJson(builder, arguments);
            return builder.ToString();
        }

        public static string GetFirstStringArgument(JsonElement arguments, params string[] names)
        {
            foreach (string name in names)
            {
                string value = GetStringArgument(arguments, name);
                if (!string.IsNullOrEmpty(value))
                {
                    return value;
                }
            }

            return string.Empty;
        }

        public static string NormalizeToolName(string toolName)
        {
            string normalized = (toolName ?? string.Empty)
                .Trim()
                .Replace("-", "_", StringComparison.Ordinal)
                .Replace(" ", "_", StringComparison.Ordinal)
                .ToLowerInvariant();

            return normalized switch
            {
                "replace_text" => "search_replace",
                "replace" => "search_replace",
                "edit_file" => "search_replace",
                "search_replace" => "search_replace",
                "search_and_replace" => "search_replace",
                "find_replace" => "search_replace",
                "find_and_replace" => "search_replace",
                "regex_replace" => "search_replace",
                "write_file" => "overwrite_file",
                "append" => "append_to_file",
                "append_file" => "append_to_file",
                "append_to_file" => "append_to_file",
                "merge" => "merge_files",
                "merge_file" => "merge_files",
                "merge_files" => "merge_files",
                "split" => "split_file",
                "split_file" => "split_file",
                "split_files" => "split_file",
                "write_text" => "overwrite_file",
                "insert" => "insert_text",
                "insert_into_editor" => "insert_text",
                "insert_text_into_editor" => "insert_text",
                "paste_text" => "insert_text",
                "new_tab" => "create_tab",
                "open_new_tab" => "create_tab",
                "create_new_tab" => "create_tab",
                "insert_text_new_tab" => "create_tab",
                "insert_into_new_tab" => "create_tab",
                "paste_text_new_tab" => "create_tab",
                "edit_tab" => "edit_tab",
                "modify_tab" => "edit_tab",
                "update_tab" => "edit_tab",
                "overwrite_tab" => "edit_tab",
                "save" => "save_tab",
                "save_file" => "save_tab",
                "save_tab" => "save_tab",
                "read" => "read_file",
                "skill" => "skill_use",
                "use_skill" => "skill_use",
                "skill_use" => "skill_use",
                "read_skill" => "skill_use",
                "load_skill" => "skill_use",
                "read_image" => "read_image",
                "view_image" => "read_image",
                "image" => "read_image",
                "inspect_image" => "read_image",
                "analyze_image" => "read_image",
                "search" => "search_text",
                "powershell" => "run_powershell",
                "rg" => "run_rg",
                "rga" => "run_rga",
                "pdftotext" => "extract_document",
                "run_pdftotext" => "extract_document",
                "extract" => "extract_document",
                "extract_text" => "extract_document",
                "extract_document_text" => "extract_document",
                "document_text" => "extract_document",
                "read_document" => "extract_document",
                "convert_document_to_text" => "extract_document",
                "extract_document" => "extract_document",
                "web_search_exa" or "search_exa" or "exa_search" or "exa" => "web_search",
                "fetch_exa" => "web_fetch_exa",
                "exa_fetch" => "web_fetch_exa",
                "fetch" => "web_fetch",
                "web_fetch" => "web_fetch",
                "insert_to_file" => "insert_to_file",
                "insert_to_file_with_context" => "insert_to_file",
                "insert_into_file" => "insert_to_file",
                "file_insert" => "insert_to_file",
                "patch" => "apply_patch",
                "apply_diff" => "apply_patch",
                "open" => "open_file",
                "open_in_editor" => "open_file",
                "open_tab" => "open_file",
                "make_plan" => "make_plan",
                "create_plan" => "make_plan",
                "save_plan" => "make_plan",
                "plan" => "make_plan",
                _ => normalized
            };
        }

        public static int GetIntArgument(JsonElement arguments, string name, int fallback)
        {
            return TryGetIntArgument(arguments, name, out int value) ? value : fallback;
        }

        public static bool GetBoolArgument(JsonElement arguments, string name, bool fallback)
        {
            if (arguments.ValueKind != JsonValueKind.Object)
            {
                return fallback;
            }

            if (!arguments.TryGetProperty(name, out var prop))
            {
                return fallback;
            }

            if (prop.ValueKind == JsonValueKind.True)
            {
                return true;
            }

            if (prop.ValueKind == JsonValueKind.False)
            {
                return false;
            }

            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int number))
            {
                return number != 0;
            }

            if (prop.ValueKind == JsonValueKind.String)
            {
                string value = prop.GetString()?.Trim() ?? string.Empty;
                if (bool.TryParse(value, out bool parsed))
                {
                    return parsed;
                }

                return value.Equals("1", StringComparison.OrdinalIgnoreCase) ||
                    value.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                    value.Equals("y", StringComparison.OrdinalIgnoreCase) ||
                    value.Equals("on", StringComparison.OrdinalIgnoreCase);
            }

            return fallback;
        }

        public static bool TryGetIntArgument(JsonElement arguments, string name, out int value)
        {
            value = 0;
            if (arguments.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!arguments.TryGetProperty(name, out var prop))
            {
                return false;
            }

            if (prop.ValueKind == JsonValueKind.Number)
            {
                return prop.TryGetInt32(out value);
            }

            if (prop.ValueKind == JsonValueKind.String)
            {
                return int.TryParse(prop.GetString(), out value);
            }

            return false;
        }

        private static bool IsSingleStringArgumentName(string name)
        {
            return name is "arguments"
                or "command"
                or "query"
                or "url"
                or "uri"
                or "address"
                or "name"
                or "skill"
                or "path"
                or "markdown"
                or "md"
                or "plan"
                or "content"
                or "text";
        }

        private static string NormalizePowerShellForDuplicateCheck(string command)
        {
            string normalized = Regex.Replace(command ?? string.Empty, @"\s+", " ").Trim();
            normalized = Regex.Replace(normalized, @"\s+2>\s*&\s*1\s*$", string.Empty, RegexOptions.IgnoreCase).Trim();
            return normalized.ToLowerInvariant();
        }

        private static string MaskPowerShellStringLiterals(string command)
        {
            var builder = new StringBuilder(command);
            int index = 0;
            while (index < command.Length)
            {
                char current = command[index];
                if (current is not ('\'' or '"'))
                {
                    index++;
                    continue;
                }

                int end = FindPowerShellStringLiteralEnd(command, index, current);
                bool evaluatesSubExpression = current == '"' &&
                    command.IndexOf("$(", index + 1, end - index - 1, StringComparison.Ordinal) >= 0;
                if (!evaluatesSubExpression)
                {
                    for (int i = index + 1; i < end; i++)
                    {
                        builder[i] = ' ';
                    }
                }

                index = end + 1;
            }

            return builder.ToString();
        }

        private static int FindPowerShellStringLiteralEnd(string command, int startIndex, char quote)
        {
            int index = startIndex + 1;
            while (index < command.Length)
            {
                if (quote == '"' && command[index] == '`' && index + 1 < command.Length)
                {
                    index += 2;
                    continue;
                }

                if (command[index] == quote)
                {
                    if (index + 1 < command.Length && command[index + 1] == quote)
                    {
                        index += 2;
                        continue;
                    }

                    return index;
                }

                index++;
            }

            return command.Length;
        }

        private static void AppendCanonicalJson(StringBuilder builder, JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    builder.Append('{');
                    bool firstProperty = true;
                    foreach (var property in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                    {
                        if (!firstProperty)
                        {
                            builder.Append(',');
                        }

                        firstProperty = false;
                        builder.Append(JsonSerializer.Serialize(property.Name));
                        builder.Append(':');
                        AppendCanonicalJson(builder, property.Value);
                    }
                    builder.Append('}');
                    break;

                case JsonValueKind.Array:
                    builder.Append('[');
                    bool firstItem = true;
                    foreach (var item in element.EnumerateArray())
                    {
                        if (!firstItem)
                        {
                            builder.Append(',');
                        }

                        firstItem = false;
                        AppendCanonicalJson(builder, item);
                    }
                    builder.Append(']');
                    break;

                case JsonValueKind.String:
                    builder.Append(JsonSerializer.Serialize(element.GetString() ?? string.Empty));
                    break;

                default:
                    builder.Append(element.GetRawText());
                    break;
            }
        }
    }
}
