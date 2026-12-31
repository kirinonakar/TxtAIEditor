using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TxtAIEditor.Core.Interfaces;
using TxtAIEditor.Core.Services.LLM;

namespace TxtAIEditor.Controls
{
    internal sealed class AgentMcpToolService
    {
        private readonly AgentMcpRegistry _registry;
        private readonly AgentMcpConnectionService _connections;
        private readonly AgentMcpCredentialStore _credentialStore;
        private readonly AgentSessionSelectionContext _selections;
        private HashSet<string> _selectedServerIds => _selections.Current.McpServers;
        private readonly AgentMcpPluginManagerTool _pluginManagerTool;
        private readonly AgentMcpComfyUiTool _comfyUiTool;
        private readonly AgentMcpBrowserUseTool _browserUseTool;
        private readonly ISettingsService _settingsService;
        private readonly Action<LlmMessageAttachment>? _addImageAttachment;
        private readonly ConditionalWeakTable<AgentSessionSelections, Dictionary<string, AgentMcpToolAlias>> _aliasesBySession = new();
        private Dictionary<string, AgentMcpToolAlias> _toolAliases => _aliasesBySession.GetValue(_selections.Current,
            _ => new(StringComparer.OrdinalIgnoreCase));

        public AgentMcpToolService(
            AgentMcpRegistry registry,
            AgentMcpConnectionService connections,
            AgentMcpCredentialStore credentialStore,
            AgentSessionSelectionContext selections,
            AgentMcpPluginManagerTool pluginManagerTool,
            AgentMcpComfyUiTool comfyUiTool,
            AgentMcpBrowserUseTool browserUseTool,
            ISettingsService settingsService,
            Action<LlmMessageAttachment>? addImageAttachment)
        {
            _registry = registry;
            _connections = connections;
            _credentialStore = credentialStore;
            _selections = selections;
            _pluginManagerTool = pluginManagerTool;
            _comfyUiTool = comfyUiTool;
            _browserUseTool = browserUseTool;
            _settingsService = settingsService;
            _addImageAttachment = addImageAttachment;
        }

        public string BuildSelectedMcpSection(bool includeTextTools, bool planningMode)
        {
            var selectedServers = GetSelectedServers();
            bool hasPluginManager = _selectedServerIds.Contains(AgentMcpPluginManagerTool.ServerId);
            bool hasComfyUi = _selectedServerIds.Contains(_comfyUiTool.ServerId);
            bool hasBrowserUse = _selectedServerIds.Contains(_browserUseTool.ServerId);
            if (selectedServers.Count == 0 && !hasComfyUi && !hasBrowserUse && !hasPluginManager)
            {
                return string.Empty;
            }

            RebuildAliases();
            var builder = new StringBuilder();
            builder.AppendLine("[Enabled MCP servers]");
            builder.AppendLine();

            if (hasPluginManager)
            {
                AgentMcpPluginManagerTool.AppendPromptContext(builder, includeTextTools, planningMode);
            }

            if (hasComfyUi)
            {
                AppendMcpAliasSection(builder, _comfyUiTool.ServerName, _comfyUiTool.ServerId, includeTextTools);
                _comfyUiTool.AppendWorkflowContext(builder);
            }

            if (hasBrowserUse)
            {
                AppendMcpAliasSection(builder, _browserUseTool.ServerName, _browserUseTool.ServerId, includeTextTools);
                builder.AppendLine("Use refs from the latest snapshot, search or interaction result. For a known label or a truncated tree, try mcp_browser_use_search_elements before estimating coordinates. Use role=hyperlink for links.");
                if (_settingsService.CurrentSettings.BrowserUseUiaDirectExecution)
                {
                    builder.AppendLine("For a browser form, use type_text with the writable field ref and replace=true. Pass submitRef when the snapshot already shows a separate submit button or link. Otherwise, fill the field, then click the submit button or matching suggestion in the returned snapshot. If submit_status is requires_click, the text was already written. If submission is unconfirmed, inspect before retrying. Read the page after confirming the results appeared.");
                    builder.AppendLine("UIA background mode keeps the user's foreground window and pointer available. Prefer current refs for click and scroll. Coordinate clicks and native key messages do not establish browser-field focus. Use the controls exposed in the selected window. Select an open target with list_windows and focus_window when available. Explicit app launches request background showing, and the application may activate itself.");
                }
                if (_settingsService.CurrentSettings.BrowserUseComputerUseEnabled && _settingsService.CurrentSettings.BrowserUseAllowInteraction)
                {
                    builder.AppendLine("For drawing in Paint, activate the selected application with focus_window, its exact windowId, and foreground=true. Inspect the canvas, drawing tool and color. Use drag with the same windowId and foreground=true. Put all lines, including a single line, in strokes as arrays of [x,y] screenshot points. Omit unused fields. Split drawings into calls of up to 8 strokes and 128 points each. Verify the marks in the returned image before reporting success. If visual_change_along_path is not_detected, check the tool, color, and coordinates before retrying.");
                }
                if (!_settingsService.CurrentSettings.BrowserUseCaptureEnabled)
                {
                    builder.AppendLine("Capture is disabled. Use accessibility refs.");
                }
                else if (_settingsService.CurrentSettings.BrowserUseAutoCaptureAfterAction)
                {
                    builder.AppendLine("Auto capture after action is enabled. Each action result includes an attached screenshot of the target window taken after the action. Inspect that screenshot to verify results instead of calling capture or capture_target again only for confirmation.");
                }
                builder.AppendLine();
            }

            foreach (var server in selectedServers)
            {
                AppendMcpAliasSection(builder, server.Name, server.Id, includeTextTools);
            }

            return builder.ToString().Trim();
        }

        private void AppendMcpAliasSection(StringBuilder builder, string serverName, string serverId, bool includeTextTools)
        {
            builder.AppendLine($"## {serverName}");
            string serverInstructions = _connections.GetInstructions(serverId);
            if (!string.IsNullOrWhiteSpace(serverInstructions))
            {
                builder.AppendLine("Server instructions:");
                builder.AppendLine(serverInstructions);
                builder.AppendLine();
            }

            var aliases = _toolAliases.Values
                .Where(alias => alias.ServerId.Equals(serverId, StringComparison.OrdinalIgnoreCase))
                .OrderBy(alias => alias.Alias, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (aliases.Count == 0)
            {
                builder.AppendLine("Status: tools not available");
                builder.AppendLine();
                return;
            }

            // Native calls already carry the descriptions and schemas in the tool catalog.
            if (!includeTextTools)
            {
                builder.AppendLine();
                return;
            }

            foreach (var alias in aliases)
            {
                builder.AppendLine($"- {alias.Alias}: {alias.Description}");
                if (!alias.IsBuiltIn)
                {
                    builder.AppendLine($"  Original MCP tool: {alias.ToolName}");
                }
                builder.AppendLine($"  Arguments JSON schema: {alias.InputSchemaJson}");
            }

            builder.AppendLine();
        }

        public bool TryGetToolAlias(string aliasName, out AgentMcpToolAlias alias)
        {
            lock (_toolAliases)
            {
                return _toolAliases.TryGetValue(aliasName, out alias!);
            }
        }

        public IReadOnlyList<AgentMcpToolAlias> GetActiveToolAliases()
        {
            lock (_toolAliases)
            {
                return _toolAliases.Values.ToList();
            }
        }

        public async Task<string> ExecuteToolAsync(string aliasName, JsonElement arguments, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryGetToolAlias(aliasName, out var alias))
            {
                return $"MCP tool failed: unknown MCP tool alias: {aliasName}";
            }

            if (alias.IsBuiltIn)
            {
                return await ExecuteBuiltInToolAsync(alias, arguments, cancellationToken);
            }

            var server = _registry.Servers.FirstOrDefault(item => item.Id.Equals(alias.ServerId, StringComparison.OrdinalIgnoreCase));
            if (server == null || !_selectedServerIds.Contains(server.Id))
            {
                return $"MCP tool failed: server not found for {aliasName}.";
            }

            using JsonDocument response = await _connections.ExecuteToolAsync(
                server,
                alias.ToolName,
                arguments,
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            if (AgentMcpRuntime.TryGetRpcError(response.RootElement, out string error))
            {
                return $"MCP tool failed: {_credentialStore.RedactServerSecrets(server, error)}";
            }

            if (!AgentMcpRuntime.TryGetResult(response.RootElement, out var result))
            {
                return "MCP tool returned no result.";
            }

            string formattedResult = await AgentMcpToolResultFormatter.FormatAsync(alias.Alias, result, _addImageAttachment);
            return _credentialStore.RedactServerSecrets(server, formattedResult);
        }

        private async Task<string> ExecuteBuiltInToolAsync(
            AgentMcpToolAlias alias,
            JsonElement arguments,
            CancellationToken cancellationToken)
        {
            if (alias.ServerId.Equals(AgentMcpPluginManagerTool.ServerId, StringComparison.OrdinalIgnoreCase))
            {
                return await _pluginManagerTool.ExecuteAsync(alias.ToolName, arguments, cancellationToken);
            }

            if (_comfyUiTool.CanHandleAlias(alias))
            {
                return await _comfyUiTool.ExecuteAsync(alias, arguments, cancellationToken);
            }

            if (_browserUseTool.CanHandleAlias(alias))
            {
                return await _browserUseTool.ExecuteAsync(alias, arguments, cancellationToken);
            }

            return $"MCP tool failed: unknown built-in MCP tool alias: {alias.Alias}";
        }

        public void RebuildAliases()
        {
            lock (_toolAliases)
            {
                _toolAliases.Clear();
                var usedAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (_selectedServerIds.Contains(AgentMcpPluginManagerTool.ServerId))
                {
                    foreach (AgentMcpToolAlias alias in AgentMcpPluginManagerTool.CreateAliases())
                    {
                        usedAliases.Add(alias.Alias);
                        _toolAliases[alias.Alias] = alias;
                    }
                }
                if (_selectedServerIds.Contains(_comfyUiTool.ServerId))
                {
                    foreach (AgentMcpToolAlias alias in _comfyUiTool.CreateAliases())
                    {
                        usedAliases.Add(alias.Alias);
                        _toolAliases[alias.Alias] = alias;
                    }
                }

                if (_selectedServerIds.Contains(_browserUseTool.ServerId))
                {
                    foreach (AgentMcpToolAlias alias in _browserUseTool.CreateAliases())
                    {
                        usedAliases.Add(alias.Alias);
                        _toolAliases[alias.Alias] = alias;
                    }
                }

                foreach (var server in GetSelectedServers())
                {
                    IReadOnlyList<AgentMcpTool> tools = _connections.GetTools(server.Id);
                    if (tools.Count == 0)
                    {
                        continue;
                    }

                    foreach (var tool in tools)
                    {
                        string baseAlias = "mcp_" + SanitizeToolSegment(server.Name) + "_" + SanitizeToolSegment(tool.Name);
                        string alias = baseAlias;
                        int suffix = 2;
                        while (!usedAliases.Add(alias))
                        {
                            alias = baseAlias + "_" + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
                            suffix++;
                        }

                        _toolAliases[alias] = new AgentMcpToolAlias
                        {
                            Alias = alias,
                            ServerId = server.Id,
                            ServerName = server.Name,
                            ToolName = tool.Name,
                            Description = string.IsNullOrWhiteSpace(tool.Description) ? "(No description provided.)" : tool.Description,
                            InputSchemaJson = string.IsNullOrWhiteSpace(tool.InputSchemaJson) ? "{}" : tool.InputSchemaJson
                        };
                    }
                }
            }
        }

        private List<AgentMcpServer> GetSelectedServers()
        {
            return _registry.Servers
                .Where(server => _selectedServerIds.Contains(server.Id))
                .ToList();
        }

        private static string SanitizeToolSegment(string value)
        {
            string normalized = Regex.Replace(value ?? string.Empty, @"[^A-Za-z0-9_]+", "_").Trim('_').ToLowerInvariant();
            normalized = Regex.Replace(normalized, @"_+", "_");
            return string.IsNullOrWhiteSpace(normalized) ? "server" : normalized;
        }
    }
}
