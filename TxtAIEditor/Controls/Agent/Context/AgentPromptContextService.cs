using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TxtAIEditor.Core.Models;
using TxtAIEditor.Core.Services.LLM;

namespace TxtAIEditor.Controls
{
    internal sealed class AgentPromptContextService
    {
        private const string ChatRenderingGuidance = """
            [Chat rendering]
            Use when helpful: LaTeX $...$ inline or $$ on separate lines; ```mermaid for diagrams; ```svg for self-contained SVG with viewBox. Workspace images: ![alt](path.png) or ![[path.svg]].
            ```chart: YAML with type, labels, series [{title,data}], optional beginAtZero. ```advanced-chart: Chart.js 4 JSON with type, data, optional options.
            Either chart fence: type=function with expression (e.g. a*sin(x)) or series [{title,expression}], params {name:{value,min,max,step}} for sliders, optional xMin/xMax and yMin/yMax. linear-function takes a,b. Advanced line/function also supports data.datasets[].expression.
            """;

        private const string FollowUpSteeringGuidance = """
            [Follow-up steering rule]
            This message arrived while the previous request was still running, so it adds to the previous request instead of replacing it.
            Before you finish, recheck the previous request and complete any part of it that is still unfinished or unverified.
            The final answer must report the outcome of the previous request together with the outcome of this follow-up instruction.
            """;

        private readonly AgentPane _agentPane;
        private readonly AgentFileToolService _fileTools;
        private readonly AgentPresetController _presetController;
        private readonly AgentSkillController _skillController;
        private readonly AgentMcpController _mcpController;
        private readonly AgentWorkspaceContextBuilder _workspaceContextBuilder;
        private readonly Func<OpenedTab?> _activeTabProvider;
        private readonly Func<AgentSelectionSnapshot> _selectionSnapshotProvider;
        private readonly Func<EditorSettings> _settingsProvider;
        private readonly Func<string> _sessionHistoryProvider;
        private readonly Func<string, string, string> _getString;
        private readonly Dictionary<(bool PlanningMode, bool HasEnabledSkills), double> _baseToolTokenCache = new();

        public AgentPromptContextService(
            AgentPane agentPane,
            AgentFileToolService fileTools,
            AgentPresetController presetController,
            AgentSkillController skillController,
            AgentMcpController mcpController,
            AgentWorkspaceContextBuilder workspaceContextBuilder,
            Func<OpenedTab?> activeTabProvider,
            Func<AgentSelectionSnapshot> selectionSnapshotProvider,
            Func<EditorSettings> settingsProvider,
            Func<string> sessionHistoryProvider,
            Func<string, string, string> getString)
        {
            _agentPane = agentPane;
            _fileTools = fileTools;
            _presetController = presetController;
            _skillController = skillController;
            _mcpController = mcpController;
            _workspaceContextBuilder = workspaceContextBuilder;
            _activeTabProvider = activeTabProvider;
            _selectionSnapshotProvider = selectionSnapshotProvider;
            _settingsProvider = settingsProvider;
            _sessionHistoryProvider = sessionHistoryProvider;
            _getString = getString;
        }

        public string BuildInstructionDisplay(string userInstruction)
        {
            var labels = new List<string>();
            string presetLabel = _presetController.GetSelectedPresetLabel();
            if (!string.IsNullOrEmpty(presetLabel))
            {
                labels.Add(presetLabel);
            }

            string mcpLabel = _mcpController.GetSelectedMcpLabel();
            if (!string.IsNullOrEmpty(mcpLabel))
            {
                labels.Add(string.Format(_getString("AgentMcpDisplayLabelFormat", "MCP: {0}"), mcpLabel));
            }

            string skillLabel = _skillController.GetSelectedSkillLabel();
            if (!string.IsNullOrEmpty(skillLabel))
            {
                labels.Add(string.Format(_getString("AgentSkillDisplayLabelFormat", "Skill: {0}"), skillLabel));
            }

            if (labels.Count == 0)
            {
                return userInstruction;
            }

            string prefix = $"[{string.Join(" · ", labels)}]";
            if (string.IsNullOrWhiteSpace(userInstruction))
            {
                return prefix;
            }

            return $"{prefix} {userInstruction}";
        }

        public (string Display, string Model) BuildConversationTurn(string userInstruction)
        {
            return BuildConversationTurn(userInstruction, string.Empty);
        }

        public (string Display, string Model) BuildFollowUpConversationTurn(string userInstruction)
        {
            return BuildConversationTurn(userInstruction, FollowUpSteeringGuidance);
        }

        private (string Display, string Model) BuildConversationTurn(string userInstruction, string steeringGuidance)
        {
            string presetSection = _presetController.BuildSelectedPresetSection();
            if (string.IsNullOrWhiteSpace(presetSection) &&
                string.IsNullOrWhiteSpace(userInstruction))
            {
                return (string.Empty, string.Empty);
            }

            var builder = new StringBuilder();
            builder.AppendLine("[user]");
            if (!string.IsNullOrWhiteSpace(steeringGuidance))
            {
                builder.AppendLine(steeringGuidance);
                builder.AppendLine();
            }

            // Only the display history needs selection labels. Keep user and preset text verbatim.
            int labelsStart = builder.Length;
            string skillSection = _skillController.BuildSelectedSkillSection(namesOnly: true);
            if (!string.IsNullOrWhiteSpace(skillSection))
            {
                builder.AppendLine("[Current Skill]");
                builder.AppendLine(skillSection);
                builder.AppendLine();
            }

            string mcpLabel = _mcpController.GetSelectedMcpLabel();
            if (!string.IsNullOrWhiteSpace(mcpLabel))
            {
                builder.AppendLine("[Current MCP]");
                builder.AppendLine(mcpLabel);
                builder.AppendLine();
            }

            int labelsLength = builder.Length - labelsStart;
            if (!string.IsNullOrWhiteSpace(presetSection))
            {
                builder.AppendLine("[Current Preset]");
                builder.AppendLine(presetSection);
                builder.AppendLine();
            }

            if (!string.IsNullOrWhiteSpace(userInstruction))
            {
                builder.AppendLine("[User Prompt]:");
                builder.Append(userInstruction);
            }

            string display = builder.ToString().Trim();
            return (display, labelsLength == 0 ? display : display.Remove(labelsStart, labelsLength));
        }

        private string BuildFixedPromptContext(
            string? workspaceRoot, bool includeMcp, EditorSettings settings, bool planningMode)
        {
            bool includeTextTools = AgentPromptBuilder.RequiresTextTools(settings);
            string mcpSection = includeMcp
                ? _mcpController.BuildSelectedMcpSection(includeTextTools, planningMode)
                : string.Empty;
            string globalAgentsMdSection = BuildGlobalAgentsMdSection();
            string agentsMdSection = BuildWorkspaceAgentsMdSection(workspaceRoot);
            if (string.IsNullOrWhiteSpace(mcpSection) &&
                string.IsNullOrWhiteSpace(globalAgentsMdSection) &&
                string.IsNullOrWhiteSpace(agentsMdSection))
            {
                return string.Empty;
            }

            var builder = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(mcpSection))
            {
                builder.AppendLine("[MCP context]");
                builder.AppendLine(mcpSection);
                builder.AppendLine();
            }

            if (!string.IsNullOrWhiteSpace(globalAgentsMdSection))
            {
                builder.AppendLine(globalAgentsMdSection);
                builder.AppendLine();
            }

            if (!string.IsNullOrWhiteSpace(agentsMdSection))
            {
                builder.AppendLine(agentsMdSection);
            }

            return builder.ToString().Trim();
        }

        public string BuildGlobalAgentsMdLogSection()
        {
            string section = BuildGlobalAgentsMdSection();
            if (string.IsNullOrWhiteSpace(section))
            {
                return string.Empty;
            }

            return section + Environment.NewLine + "[End global agent rules]";
        }

        public string BuildFixedPromptContextForRun(
            string? workspaceRoot = null, bool includeMcp = true, EditorSettings? settings = null, bool? planningMode = null,
            bool includeChatRendering = false)
        {
            string skills = _skillController.BuildSelectedSkillSection();
            return BuildFixedPromptContext(workspaceRoot, includeMcp, settings ?? _settingsProvider(), planningMode ?? _agentPane.PlanningMode) +
                Environment.NewLine + Environment.NewLine +
                "[Current plugin selection for this model turn]" + Environment.NewLine +
                "This turn's MCP tools and enabled skills override past selections." + Environment.NewLine +
                (string.IsNullOrWhiteSpace(skills) ? "No agent skills are currently enabled." : skills) +
                (includeChatRendering ? Environment.NewLine + Environment.NewLine + ChatRenderingGuidance : string.Empty);
        }

        public string BuildSessionHistoryForPrompt(
            string instruction,
            string workspaceContext,
            string selectedText)
        {
            string history = _sessionHistoryProvider();
            if (string.IsNullOrEmpty(history))
            {
                return string.Empty;
            }

            return PrepareSessionHistoryForPrompt(history);
        }

        // Older sessions stored selection labels in both histories. Match only the generated
        // header before a preset or prompt, leaving mentions in messages and tool calls alone.
        private static readonly Regex LegacySelectionHeader = new(
            @"^(\[user\]\r?\n(?:\[Follow-up steering rule\]\r?\n(?:[^\r\n]+\r?\n){3}\r?\n)?)" +
            @"(?:\[Skill application rule\]\r?\nThe skill metadata below[^\r\n]*\r?\n\r?\n)?" +
            @"(?:\[Current Skill\]\r?\n(?:\[Enabled agent skills\]\r?\n)?" +
            @"(?:(?:## [^\r\n]+\r?\n)+\r?\n|" +
            @"(?>## [^\r\n]+\r?\nDescription: [\s\S]{0,510}?\r?\nUse tool: skill_use [^\r\n]+\r?\n\r?\n)+))?" +
            @"(?:\[Current MCP\]\r?\n[^\r\n]+\r?\n\r?\n)?" +
            @"(?=\[Current Preset\]|\[User Prompt\]:|\[User request\])",
            RegexOptions.Multiline | RegexOptions.CultureInvariant);

        public string PrepareSessionHistoryForPrompt(string history)
        {
            history = AgentRunTranscriptService.RemoveRetryDebugDetails(history);
            history = AgentRunTranscriptService.RemoveApiTypeMarkers(history);
            if (history.Contains("[Current Skill]", StringComparison.Ordinal) ||
                history.Contains("[Current MCP]", StringComparison.Ordinal))
            {
                history = LegacySelectionHeader.Replace(history, "$1");
            }
            if (!_settingsProvider().LlmRetainThinking)
            {
                history = AgentThinkingTranscriptFormatter.RemoveRetainedThinkingSections(history);
            }
            if (string.IsNullOrEmpty(history))
            {
                return string.Empty;
            }

            return history;
        }

        public string BuildWorkspaceContext(string instruction)
        {
            return _workspaceContextBuilder.Build(
                instruction,
                _activeTabProvider(),
                true,
                _selectionSnapshotProvider().HasLineRange);
        }

        public Task<string> BuildWorkspaceContextAsync(
            string instruction,
            OpenedTab? activeTab,
            AgentSelectionSnapshot selectionSnapshot,
            IEnumerable<AgentAttachmentState> attachments,
            string workspaceRoot,
            CancellationToken cancellationToken,
            bool includeOpenTabs = true)
        {
            return _workspaceContextBuilder.BuildAsync(
                instruction,
                activeTab,
                true,
                selectionSnapshot.HasLineRange,
                attachments,
                workspaceRoot,
                cancellationToken,
                includeOpenTabs);
        }

        public IReadOnlyList<LlmMessageAttachment> GetImageAttachmentsForRun(AgentRunContext context)
        {
            var attachments = new List<LlmMessageAttachment>();
            attachments.AddRange(context.Attachments
                .Select(attachment => attachment.ImageContent)
                .Where(attachment => attachment != null)
                .Cast<LlmMessageAttachment>());
            attachments.AddRange(context.ImageToolAttachments);
            return attachments;
        }

        private string BuildGlobalAgentsMdSection()
        {
            return BuildAgentsMdSection(
                Path.Combine(AgentSkillDirectories.UserSettingsDirectory, "AGENTS.md"),
                "[Global agent rules]");
        }

        private string BuildWorkspaceAgentsMdSection(string? workspaceRoot)
        {
            workspaceRoot ??= _fileTools.WorkspaceRoot;
            if (string.IsNullOrWhiteSpace(workspaceRoot))
            {
                return string.Empty;
            }

            try
            {
                AgentWorkspaceFileResolver.VerifyPhysicalPath(workspaceRoot);
                var workspace = new AgentWorkspaceFileResolver(() => workspaceRoot);
                string path = workspace.ResolveInsideWorkspace("AGENTS.md");
                workspace.VerifyResolvedPath(path);
                return BuildAgentsMdSection(path, "[Workspace agent rules]");
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                return string.Empty;
            }
        }

        private static string BuildAgentsMdSection(string agentsMdPath, string header)
        {
            if (!File.Exists(agentsMdPath))
            {
                return string.Empty;
            }

            try
            {
                string content = File.ReadAllText(agentsMdPath);
                if (string.IsNullOrWhiteSpace(content))
                {
                    return string.Empty;
                }

                var builder = new StringBuilder();
                builder.AppendLine(header);
                builder.AppendLine($"Source: {agentsMdPath}");
                builder.AppendLine(content.Trim());
                return builder.ToString().Trim();
            }
            catch
            {
                return string.Empty;
            }
        }

        public double EstimateToolCatalogTokens()
        {
            if (!AgentPromptBuilder.SupportsNativeToolCatalog(_settingsProvider()))
            {
                return 0;
            }

            bool planningMode = _agentPane.PlanningMode;
            bool hasEnabledSkills = _skillController.HasSelectedSkills();
            var baseCacheKey = (planningMode, hasEnabledSkills);
            if (!_baseToolTokenCache.TryGetValue(baseCacheKey, out double tokens))
            {
                var baseTools = new AgentLlmToolCatalog().Build(
                    planningMode,
                    Array.Empty<AgentMcpToolAlias>(),
                    hasEnabledSkills);
                tokens = AgentTokenEstimator.EstimateToolsTokens(baseTools);
                _baseToolTokenCache[baseCacheKey] = tokens;
            }

            var mcpAliases = _mcpController.GetActiveToolAliases();
            foreach (AgentMcpToolAlias alias in mcpAliases)
            {
                if (planningMode && AgentMcpPluginManagerTool.IsInstallAlias(alias.Alias))
                {
                    continue;
                }

                tokens += 12;
                tokens += AgentTokenEstimator.Estimate(alias.Alias);
                tokens += AgentTokenEstimator.Estimate(string.IsNullOrEmpty(alias.Description)
                    ? $"MCP tool '{alias.ToolName}' from server '{alias.ServerName}'."
                    : alias.Description);
                tokens += EstimateCompactJsonTokens(alias.InputSchemaJson);
            }

            if (_agentPane.UseSubagents)
            {
                tokens += AgentTokenEstimator.EstimateToolsTokens(AgentSubagentCoordinator.Tools);
            }

            return tokens;
        }

        private static double EstimateCompactJsonTokens(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return AgentTokenEstimator.Estimate("{\"type\":\"object\",\"properties\":{}}");
            }

            double tokens = 0;
            bool insideString = false;
            bool escaped = false;
            foreach (char character in json)
            {
                if (!insideString && character is ' ' or '\t' or '\r' or '\n')
                {
                    continue;
                }

                tokens += character <= 127 ? 0.25 : 0.7;
                if (!insideString)
                {
                    if (character == '"')
                    {
                        insideString = true;
                    }
                    continue;
                }

                if (escaped)
                {
                    escaped = false;
                }
                else if (character == '\\')
                {
                    escaped = true;
                }
                else if (character == '"')
                {
                    insideString = false;
                }
            }

            return tokens;
        }

    }
}
