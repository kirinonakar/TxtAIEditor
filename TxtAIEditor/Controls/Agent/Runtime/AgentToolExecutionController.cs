using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TxtAIEditor.Core.Interfaces;
using TxtAIEditor.Core.Services;
using TxtAIEditor.Core.Services.LLM;
using static TxtAIEditor.Controls.AgentToolHelpers;

namespace TxtAIEditor.Controls
{
    internal sealed class AgentToolExecutionController
    {
        private readonly ILLMService _llmService;
        private readonly AgentFileToolService _fileTools;
        private readonly AgentFileToolController _fileToolController;
        private readonly AgentTabToolController _tabToolController;
        private readonly AgentSkillController _skillController;
        private readonly AgentMcpController _mcpController;
        private readonly AgentWaitToolService _waitToolService;
        private readonly Action<LlmMessageAttachment> _addImageAttachment;
        private readonly Func<JsonElement, CancellationToken, Task<string>>? _makePlanAsync;
        private readonly Action<string> _appendActivity;
        private readonly Func<string, string, string> _getString;

        public AgentToolExecutionController(
            ILLMService llmService,
            AgentFileToolService fileTools,
            AgentFileToolController fileToolController,
            AgentTabToolController tabToolController,
            AgentSkillController skillController,
            AgentMcpController mcpController,
            Action<LlmMessageAttachment> addImageAttachment,
            Func<JsonElement, CancellationToken, Task<string>>? makePlanAsync,
            Action<string> appendActivity,
            Func<string, string, string> getString)
        {
            _llmService = llmService;
            _fileTools = fileTools;
            _fileToolController = fileToolController;
            _tabToolController = tabToolController;
            _skillController = skillController;
            _mcpController = mcpController;
            _waitToolService = new AgentWaitToolService(fileTools, getString);
            _addImageAttachment = addImageAttachment;
            _makePlanAsync = makePlanAsync;
            _appendActivity = appendActivity;
            _getString = getString;
        }

        public bool IsFileRead(string name) =>
            !_mcpController.TryGetToolAlias(name, out _) &&
            name is "list_files" or "search_text" or "run_rg" or "run_rga" or "search_document" or "read_file" or "read_image"
                or "skill_use";

        public bool IsWebRead(string name) =>
            !_mcpController.TryGetToolAlias(name, out _) && name is "web_search" or "web_fetch" or "web_fetch_exa";

        public bool CanRunInReadBatch(string name) => name is not ("read_image" or "skill_use") && IsFileRead(name);

        public string? GetFileReadLockPath(string name, JsonElement arguments)
        {
            if (name is not ("read_file" or "read_image"))
            {
                return null;
            }

            string path = name == "read_file" ? GetStringArgument(arguments, "path") : GetImagePath(arguments);
            try
            {
                return _fileTools.ResolveToolPath(path);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // An unresolved target uses the workspace read scope. The tool reports the path error.
                return null;
            }
        }

        public void TrackFileToolPath(string name, JsonElement arguments, string result) =>
            _fileToolController.TrackSuccessfulFileToolPath(name, arguments, result);

        public string[] GetFileMutationLockPaths(string name, ref JsonElement arguments)
        {
            try
            {
                return ResolveFileMutationLockPaths(name, ref arguments);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or NotSupportedException or JsonException)
            {
                // The tool itself reports invalid paths or arguments in its normal result format.
                return [];
            }
        }

        private string[] ResolveFileMutationLockPaths(string name, ref JsonElement arguments)
        {
            if (_mcpController.TryGetToolAlias(name, out _))
            {
                return [];
            }

            string[] paths;
            if (name == "merge_files")
            {
                paths = _fileToolController.GetMergeFilePaths(arguments, out string target).Append(target).ToArray();
            }
            else if (name is "search_replace" or "replace_range" or "insert_to_file" or "overwrite_file" or "append_to_file" or "apply_patch")
            {
                string path = _fileToolController.GetEditPathArgument(arguments);
                if (!string.IsNullOrWhiteSpace(path) && _fileToolController.GetPathArgument(arguments).Length == 0)
                {
                    // Pin the inferred target before waiting for its lock.
                    var pinned = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(arguments.GetRawText())!;
                    pinned["path"] = JsonSerializer.SerializeToElement(path);
                    arguments = JsonSerializer.SerializeToElement(pinned);
                }

                paths = name == "apply_patch"
                    ? AgentFileEditToolService.GetPatchPaths(path, GetFirstStringArgument(arguments, "patch", "patchText", "diff", "content"))
                    : [path];
            }
            else
            {
                // UI, shell, MCP and operations with calculated output paths need exclusive mutation access.
                return [];
            }

            return paths.Select(_fileTools.ResolveEditLockPath).ToArray();
        }

        public async Task<string> ExecuteAsync(
            string toolName,
            JsonElement arguments,
            bool verbose,
            CancellationToken cancellationToken,
            bool trackFilePath = true,
            Task? followUpRequested = null,
            AgentWaitLiveActivity? waitLiveActivity = null)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                string normalizedToolName = NormalizeToolName(toolName);
                bool isMcpTool = _mcpController.TryGetToolAlias(normalizedToolName, out _);

                // The wait tool shows its own live countdown line instead of a static start line.
                if (normalizedToolName != "wait" || waitLiveActivity == null)
                {
                    _appendActivity(GetToolStartMessage(normalizedToolName, arguments, verbose));
                }

                string result;
                if (normalizedToolName == "search_replace")
                {
                    result = await _fileToolController.SearchReplaceAsync(arguments);
                }
                else if (isMcpTool)
                {
                    result = await _mcpController.ExecuteToolAsync(normalizedToolName, arguments, cancellationToken);
                }
                else
                {
                    result = normalizedToolName switch
                    {
                        "list_files" => await _fileTools.ListFilesAsync(
                            GetStringArgument(arguments, "glob"),
                            GetIntArgument(arguments, "maxResults", 80),
                            cancellationToken),
                        "search_text" => await _fileTools.SearchTextAsync(
                            GetStringArgument(arguments, "query"),
                            GetStringArgument(arguments, "glob"),
                            GetIntArgument(arguments, "maxResults", 80),
                            cancellationToken),
                        "run_rg" => await _fileTools.RunRgAsync(
                            GetStringArgument(arguments, "arguments"),
                            GetIntArgument(arguments, "timeoutMs", 10000),
                            cancellationToken),
                        "search_document" => await _fileTools.SearchDocumentAsync(
                            GetStringArgument(arguments, "query"),
                            arguments.ValueKind == JsonValueKind.String ? string.Empty : GetStringArgument(arguments, "path"),
                            GetStringArgument(arguments, "glob"),
                            GetBoolArgument(arguments, "useRegex", true),
                            GetBoolArgument(arguments, "matchCase", false),
                            GetIntArgument(arguments, "timeoutMs", RSeekLite.DefaultTimeoutMs),
                            cancellationToken),
                        "run_rga" => await _fileTools.RunRgaAsync(
                            GetStringArgument(arguments, "arguments"),
                            GetIntArgument(arguments, "timeoutMs", 10000),
                            cancellationToken,
                            GetBoolArgument(arguments, "includeNotebooks", false),
                            GetBoolArgument(arguments, "includeArchives", false)),
                        "run_powershell" => await _fileTools.RunPowerShellAsync(
                            GetStringArgument(arguments, "command"),
                            GetIntArgument(arguments, "timeoutMs", AgentProcessToolService.DefaultPowerShellTimeoutMs),
                            cancellationToken),
                        "wait" => await _waitToolService.WaitAsync(
                            arguments,
                            followUpRequested,
                            cancellationToken,
                            waitLiveActivity),
                        "read_file" => await _fileTools.ReadFileAsync(
                            GetStringArgument(arguments, "path"),
                            GetIntArgument(arguments, "startLine", 1),
                            GetIntArgument(arguments, "lineCount", 160),
                            cancellationToken),
                        "skill_use" => await _skillController.UseSkillAsync(
                            GetFirstStringArgument(arguments, "name", "skill", "skillName", "skill_name", "path", "filePath", "file_path")),
                        "read_image" => await ReadImageToolAsync(arguments),
                        "extract_document" => await _fileTools.ExtractDocumentAsync(
                            GetExtractDocumentInputPathArgument(arguments),
                            GetExtractDocumentOutputPathArgument(arguments),
                            GetFirstStringArgument(arguments, "sheet", "sheetName", "sheet_name", "worksheet")),
                        "create_file" => await _fileToolController.CreateFileAsync(arguments),
                        "overwrite_file" => await _fileToolController.OverwriteFileAsync(arguments),
                        "append_to_file" => await _fileToolController.AppendToFileAsync(arguments),
                        "merge_files" => await _fileToolController.MergeFilesAsync(arguments),
                        "split_file" => await _fileToolController.SplitFileAsync(arguments),
                        "replace_range" => await _fileToolController.ReplaceRangeAsync(arguments),
                        "apply_patch" => await _fileToolController.ApplyPatchAsync(arguments),
                        "insert_to_file" => await _fileToolController.InsertIntoFileAsync(arguments),
                        "insert_text" => await _tabToolController.InsertTextAsync(
                            GetFirstStringArgument(arguments, "content", "text", "newText", "new_text")),
                        "create_tab" => await _tabToolController.CreateTabAsync(arguments),
                        "edit_tab" => await _tabToolController.EditTabAsync(arguments),
                        "save_tab" => await _tabToolController.SaveTabAsync(arguments),
                        "open_file" => await _fileToolController.OpenFileAsync(arguments),
                        "make_plan" => _makePlanAsync != null
                            ? await _makePlanAsync(arguments, cancellationToken)
                            : "make_plan failed: planning tool is not available.",
                        "web_search" => await _llmService.SearchWebAsync(
                            GetStringArgument(arguments, "query"),
                            GetIntArgument(arguments, "numResults", 5),
                            cancellationToken),
                        "web_fetch" => await _llmService.FetchExaAsync(
                            GetUrlsArgument(arguments),
                            cancellationToken),
                        "web_fetch_exa" => await _llmService.FetchExaAsync(
                            GetUrlsArgument(arguments),
                            cancellationToken),
                        _ => $"Unknown tool: {toolName}"
                    };
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (trackFilePath)
                {
                    TrackFileToolPath(normalizedToolName, arguments, result);
                }

                return result;
            }
            catch (OperationCanceledException)
            {
                _appendActivity(_getString("AgentActivityToolCancelled", "도구 실행 중단됨"));
                throw;
            }
            catch (McpToolRateLimitException ex)
            {
                string result = string.Format(
                    _getString(
                        "AgentExaMcpRateLimitHistoryFormat",
                        "Tool failed: Exa MCP request unavailable.\nYou've hit Exa's free MCP rate limit.\nApproximately {0} hours until the next reset."),
                    ex.GetApproximateRemainingHours());
                _appendActivity(string.Format(
                    _getString("AgentActivityToolFailedFormat", "도구 실패: {0}"),
                    toolName));
                return result;
            }
            catch (Exception ex)
            {
                string result = $"Tool failed: {ex.Message}";
                _appendActivity(string.Format(
                    _getString("AgentActivityToolFailedFormat", "도구 실패: {0}"),
                    toolName));
                return result;
            }
        }

        public string FormatDisplayResult(
            string normalizedToolName,
            JsonElement arguments,
            string toolResult,
            bool skippedDuplicateTool,
            bool verbose)
        {
            if (skippedDuplicateTool)
            {
                return _getString(
                    "AgentDuplicateToolReused",
                    "동일한 도구 호출이 이미 성공해 재실행하지 않았습니다.");
            }

            string displayToolResult = verbose
                ? toolResult
                : HideEditFailureContext(toolResult);

            bool successful = IsSuccessfulToolResult(toolResult);

            if (!verbose && normalizedToolName == "apply_patch")
            {
                string partialSummary = ExtractPartialApplyPatchSummary(toolResult);
                if (!string.IsNullOrWhiteSpace(partialSummary))
                {
                    return partialSummary;
                }
            }

            if (!verbose && normalizedToolName == "web_search" &&
                toolResult.StartsWith(WebSearchService.ResultHeaderPrefix, StringComparison.Ordinal) &&
                FormatExaRateLimitNotice(toolResult) is { } rateLimitNotice)
            {
                return rateLimitNotice;
            }

            if (!verbose && IsDocumentNoMatch(normalizedToolName, toolResult))
            {
                return _getString("AgentDocumentNoMatch", "검색 결과가 없습니다 (종료 코드 1).");
            }

            if (!verbose && !successful)
            {
                return _getString("AgentVerboseToolFailedOnly", "도구 실행에 실패했습니다");
            }

            if (verbose && normalizedToolName == "read_file")
            {
                string path = GetStringArgument(arguments, "path");
                string? skillName = TryGetSkillNameFromPath(path);
                if (skillName != null)
                {
                    return string.Format(_getString("AgentVerboseReadSkillOnly", "{0} 스킬을 참고합니다."), skillName);
                }
            }
            else if (verbose && normalizedToolName == "skill_use")
            {
                string skillName = _skillController.GetSkillDisplayName(
                    GetFirstStringArgument(arguments, "name", "skill", "skillName", "skill_name", "path", "filePath", "file_path"));
                return string.Format(_getString("AgentVerboseReadSkillOnly", "{0} 스킬을 참고합니다."), skillName);
            }
            else if (verbose && normalizedToolName == "run_powershell")
            {
                string command = GetStringArgument(arguments, "command");
                string? path = TryGetPathFromGetContent(command);
                if (path != null)
                {
                    string? skillName = TryGetSkillNameFromPath(path);
                    if (skillName != null)
                    {
                        return string.Format(_getString("AgentVerboseReadSkillOnly", "{0} 스킬을 참고합니다."), skillName);
                    }
                }
            }

            if (_mcpController.TryGetToolAlias(normalizedToolName, out _))
            {
                if (verbose)
                {
                    return displayToolResult;
                }

                return string.Empty;
            }

            if (verbose)
            {
                return displayToolResult;
            }

            return string.Empty;
        }

        private string? FormatExaRateLimitNotice(string toolResult)
        {
            string[] lines = toolResult.Split('\n', 4);
            if (lines.Length < 4 ||
                !lines[1].StartsWith(McpToolRateLimitException.ExaFreeMcpRateLimitMarker, StringComparison.Ordinal))
            {
                return null;
            }

            string header = lines[0].TrimEnd('\r');
            string provider = header[WebSearchService.ResultHeaderPrefix.Length..^1];
            return string.Join(
                Environment.NewLine,
                lines[1].TrimEnd('\r'),
                lines[2].TrimEnd('\r'),
                string.Format(_getString("AgentWebSearchFallbackFormat", "대체 웹 검색에 {0} 사용"), provider));
        }

        private static string GetImagePath(JsonElement arguments) =>
            GetFirstStringArgument(arguments, "path", "file", "filePath", "file_path");

        private async Task<string> ReadImageToolAsync(JsonElement arguments)
        {
            AgentReadImageResult imageResult = await _fileTools.ReadImageAsync(
                GetImagePath(arguments),
                GetBoolArgument(arguments, "original", false));

            if (imageResult.Attachment != null)
            {
                _addImageAttachment(imageResult.Attachment);
            }

            return imageResult.TranscriptText;
        }

        private string GetToolStartMessage(string toolName, JsonElement arguments, bool verbose)
        {
            string detailedMessage = GetDetailedToolStartMessage(toolName, arguments);
            if (verbose)
            {
                return detailedMessage;
            }

            string invocation = toolName;
            int separatorIndex = detailedMessage.IndexOf(':');
            if (separatorIndex >= 0 && separatorIndex + 1 < detailedMessage.Length)
            {
                string detail = detailedMessage[(separatorIndex + 1)..].Trim();
                if (!string.IsNullOrWhiteSpace(detail) &&
                    !string.Equals(detail, toolName, StringComparison.OrdinalIgnoreCase))
                {
                    invocation = $"{toolName}: {detail}";
                }
            }

            return string.Format(
                _getString("AgentActivityUnknownToolFormat", "도구 실행 중: {0}"),
                invocation);
        }

        private string GetDetailedToolStartMessage(string toolName, JsonElement arguments)
        {
            if (_mcpController.TryGetToolAlias(toolName, out var mcpAlias))
            {
                return string.Format(
                    _getString("AgentActivityMcpToolFormat", "MCP 도구 실행 중: {0} ({1})"),
                    mcpAlias.ToolName,
                    mcpAlias.ServerName);
            }

            return toolName switch
            {
                "list_files" => string.Format(
                    _getString("AgentActivityListFilesFormat", "파일 목록 조회 중: {0}"),
                    GetStringArgument(arguments, "glob")),
                "search_text" => string.Format(
                    _getString("AgentActivitySearchTextFormat", "텍스트 검색 중: {0}"),
                    GetStringArgument(arguments, "query")),
                "run_rg" => string.Format(
                    _getString("AgentActivityRunRgFormat", "rg 실행 중: {0}"),
                    TruncateForActivity(GetStringArgument(arguments, "arguments"))),
                "search_document" => string.Format(
                    _getString("AgentActivitySearchDocumentFormat", "문서 검색 중: {0}"),
                    TruncateForActivity(GetStringArgument(arguments, "query"))),
                "run_rga" => string.Format(
                    _getString("AgentActivityRunRgaFormat", "rga 실행 중: {0}"),
                    TruncateForActivity(GetStringArgument(arguments, "arguments"))),
                "run_powershell" => string.Format(
                    _getString("AgentActivityRunPowerShellFormat", "PowerShell 실행 중: {0}"),
                    TruncateForActivity(GetStringArgument(arguments, "command"))),
                "wait" => AgentWaitToolService.DescribeWait(arguments) is { Length: > 0 } waitDescription
                    ? string.Format(_getString("AgentActivityWaitFormat", "대기 중: {0}"), waitDescription)
                    : _getString("AgentActivityWait", "대기 중"),
                "read_file" => string.Format(
                    _getString("AgentActivityReadFileFormat", "파일 읽는 중: {0} ({1}줄부터 {2}줄)"),
                    GetStringArgument(arguments, "path"),
                    GetIntArgument(arguments, "startLine", 1),
                    GetIntArgument(arguments, "lineCount", 160)),
                "skill_use" => string.Format(
                    _getString("AgentActivitySkillUseFormat", "스킬 참고 중: {0}"),
                    _skillController.GetSkillDisplayName(GetFirstStringArgument(arguments, "name", "skill", "skillName", "skill_name", "path", "filePath", "file_path"))),
                "read_image" => string.Format(
                    _getString("AgentActivityReadImageFormat", "이미지 읽는 중: {0}"),
                    GetFirstStringArgument(arguments, "path", "file", "filePath", "file_path")),
                "extract_document" => string.Format(
                    _getString("AgentActivityExtractDocumentFormat", "문서 텍스트 추출 중: {0}"),
                    GetExtractDocumentInputPathArgument(arguments)),
                "create_file" => string.Format(
                    _getString("AgentActivityCreateFileFormat", "파일 만드는 중: {0}"),
                    GetStringArgument(arguments, "path")),
                "search_replace" => string.Format(
                    _getString("AgentActivitySearchReplaceFormat", "검색/치환 중: {0}"),
                    _fileToolController.GetEditPathArgument(arguments)),
                "replace_range" => string.Format(
                    _getString("AgentActivityReplaceRangeFormat", "파일 범위 수정 중: {0} ({1}줄부터 {2}줄)"),
                    _fileToolController.GetEditPathArgument(arguments),
                    _fileToolController.GetReplaceRangeStartLineArgument(arguments, _fileToolController.GetEditPathArgument(arguments)),
                    _fileToolController.GetReplaceRangeEndLineArgument(arguments, _fileToolController.GetEditPathArgument(arguments))),
                "insert_to_file" => string.Format(
                    _getString("AgentActivityInsertIntoFileFormat", "파일에 내용 삽입 중: {0}"),
                    _fileToolController.GetEditPathArgument(arguments)),
                "apply_patch" => string.Format(
                    _getString("AgentActivityApplyPatchFormat", "파일 패치 적용 중: {0}"),
                    _fileToolController.GetEditPathArgument(arguments)),
                "overwrite_file" => string.Format(
                    _getString("AgentActivityOverwriteFileFormat", "파일 덮어쓰는 중: {0}"),
                    _fileToolController.GetEditPathArgument(arguments)),
                "append_to_file" => string.Format(
                    _getString("AgentActivityAppendFileFormat", "파일 덧붙이는 중: {0}"),
                    _fileToolController.GetEditPathArgument(arguments)),
                "merge_files" => string.Format(
                    _getString("AgentActivityMergeFilesFormat", "파일 합치는 중: {0}"),
                    GetFirstStringArgument(arguments, "targetPath", "target_path", "path", "target")),
                "split_file" => string.Format(
                    _getString("AgentActivitySplitFileFormat", "파일 분리하는 중: {0}"),
                    _fileToolController.GetEditPathArgument(arguments)),
                "insert_text" => _getString("AgentActivityInsertText", "현재 편집기에 입력 중"),
                "create_tab" => string.Format(
                    _getString("AgentActivityCreateTabFormat", "새 탭에 입력 중: {0}"),
                    TruncateForActivity(GetFirstStringArgument(arguments, "title", "name", "fileName", "file_name"))),
                "save_tab" => string.Format(
                    _getString("AgentActivitySaveTabFormat", "탭 저장 중: {0}"),
                    TruncateForActivity(GetFirstStringArgument(arguments, "title", "id", "tabId", "tab_id", "path", "filePath", "file_path"))),
                "edit_tab" => string.Format(
                    _getString("AgentActivityEditTabFormat", "탭 수정 중: {0}"),
                    TruncateForActivity(GetFirstStringArgument(arguments, "title", "id", "tabId", "tab_id"))),
                "open_file" => string.Format(
                    _getString("AgentActivityOpenFileFormat", "파일 여는 중: {0}"),
                    GetStringArgument(arguments, "path")),
                "make_plan" => _getString("AgentActivityMakePlan", "계획서 저장 중"),
                "web_search" => string.Format(
                    _getString("AgentActivityWebSearchFormat", "웹 검색 중: {0}"),
                    GetStringArgument(arguments, "query")),
                "web_fetch" => string.Format(
                    _getString("AgentActivityWebFetchFormat", "웹 페이지 읽는 중: {0}"),
                    string.Join(", ", GetUrlsArgument(arguments))),
                "web_fetch_exa" => string.Format(
                    _getString("AgentActivityWebFetchExaFormat", "Exa 웹 페이지 읽는 중: {0}"),
                    string.Join(", ", GetUrlsArgument(arguments))),
                _ => string.Format(
                    _getString("AgentActivityUnknownToolFormat", "도구 실행 중: {0}"),
                    toolName)
            };
        }

        private string GetExtractDocumentInputPathArgument(JsonElement arguments)
        {
            string explicitPath = GetFirstStringArgument(arguments, "path", "file", "filePath", "file_path", "source", "input");
            if (!string.IsNullOrWhiteSpace(explicitPath))
            {
                return explicitPath;
            }

            string legacyArguments = GetStringArgument(arguments, "arguments");
            if (string.IsNullOrWhiteSpace(legacyArguments))
            {
                return string.Empty;
            }

            foreach (string token in SplitCommandLineArguments(legacyArguments))
            {
                if (IsSupportedDocumentPathToken(token))
                {
                    return token;
                }
            }

            return string.Empty;
        }

        private string GetExtractDocumentOutputPathArgument(JsonElement arguments)
        {
            string explicitOutput = GetFirstStringArgument(arguments, "outputPath", "output_path", "targetPath", "target_path", "target", "output");
            if (!string.IsNullOrWhiteSpace(explicitOutput))
            {
                return explicitOutput;
            }

            string legacyArguments = GetStringArgument(arguments, "arguments");
            if (string.IsNullOrWhiteSpace(legacyArguments))
            {
                return string.Empty;
            }

            var tokens = SplitCommandLineArguments(legacyArguments);
            int sourceIndex = tokens.FindIndex(IsSupportedDocumentPathToken);
            if (sourceIndex < 0)
            {
                return string.Empty;
            }

            for (int i = sourceIndex + 1; i < tokens.Count; i++)
            {
                string token = tokens[i];
                if (string.IsNullOrWhiteSpace(token) ||
                    token.StartsWith("-", StringComparison.Ordinal))
                {
                    continue;
                }

                return token;
            }

            return string.Empty;
        }

        private static List<string> SplitCommandLineArguments(string arguments)
        {
            var tokens = new List<string>();
            if (string.IsNullOrWhiteSpace(arguments))
            {
                return tokens;
            }

            var builder = new StringBuilder();
            char quote = '\0';

            foreach (char ch in arguments)
            {
                if ((ch == '"' || ch == '\'') && (quote == '\0' || quote == ch))
                {
                    quote = quote == '\0' ? ch : '\0';
                    continue;
                }

                if (char.IsWhiteSpace(ch) && quote == '\0')
                {
                    if (builder.Length > 0)
                    {
                        tokens.Add(builder.ToString());
                        builder.Clear();
                    }
                    continue;
                }

                builder.Append(ch);
            }

            if (builder.Length > 0)
            {
                tokens.Add(builder.ToString());
            }

            return tokens;
        }

        private static bool IsSupportedDocumentPathToken(string token)
        {
            if (string.IsNullOrWhiteSpace(token) || token.StartsWith("-", StringComparison.Ordinal))
            {
                return false;
            }

            string extension = Path.GetExtension(token);
            return extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".docx", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".pptx", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".xlsx", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".hwpx", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".doc", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".xls", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".ppt", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".rtf", StringComparison.OrdinalIgnoreCase);
        }

        private string? TryGetSkillNameFromPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;

            string normPath = path.Replace('/', '\\');

            int skillIdx = normPath.LastIndexOf(@"\skills\", StringComparison.OrdinalIgnoreCase);
            if (skillIdx >= 0)
            {
                string sub = normPath.Substring(skillIdx + @"\skills\".Length);
                string[] parts = sub.Split('\\', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 0)
                {
                    string candidate = parts[0];
                    if (candidate.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                    {
                        return Path.GetFileNameWithoutExtension(candidate);
                    }
                    return candidate;
                }
            }

            int agentIdx = normPath.LastIndexOf(@"\.agents\", StringComparison.OrdinalIgnoreCase);
            if (agentIdx >= 0)
            {
                string sub = normPath.Substring(agentIdx + @"\.agents\".Length);
                string[] parts = sub.Split('\\', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 0)
                {
                    return Path.GetFileNameWithoutExtension(parts[0]);
                }
            }

            if (Path.GetFileName(normPath).Equals("SKILL.md", StringComparison.OrdinalIgnoreCase))
            {
                string? dirName = Path.GetFileName(Path.GetDirectoryName(normPath));
                if (!string.IsNullOrEmpty(dirName))
                {
                    return dirName;
                }
            }

            return null;
        }

        private static string? TryGetPathFromGetContent(string command)
        {
            if (string.IsNullOrWhiteSpace(command)) return null;

            string lower = command.ToLowerInvariant();
            
            bool hasGetContent = Regex.IsMatch(lower, @"\b(get-content|gc|cat)\b");
            if (!hasGetContent) return null;

            var matches = Regex.Matches(command, @"[""']([^""']+)[""']");
            foreach (Match match in matches)
            {
                string path = match.Groups[1].Value;
                if (path.Contains('\\') || path.Contains('/') || path.Contains('.'))
                {
                    return path;
                }
            }

            string[] tokens = command.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string token in tokens)
            {
                if (token.StartsWith('-')) continue;
                if (token.Contains('\\') || token.Contains('/') || token.Contains('.'))
                {
                    return token;
                }
            }

            return null;
        }
    }
}
