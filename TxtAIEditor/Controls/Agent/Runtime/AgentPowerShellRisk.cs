using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text.RegularExpressions;
using static TxtAIEditor.Controls.PowerShellRiskKind;

namespace TxtAIEditor.Controls
{
    internal enum PowerShellRiskKind
    {
        Delete, Disk, Network, Execution, SystemChange, SensitiveData, Home, Write, Git, Dynamic, Parse
    }

    internal sealed record PowerShellRisk(PowerShellRiskKind Kind, string Keyword, params Range[] Highlights);

    // Parse only. Never evaluate arguments, import commands or create a runspace for approval.
    internal static class AgentPowerShellRisk
    {
        internal static PowerShellRiskKind? CommandKind(string name) => name switch
        {
            "rm" or "rmdir" or "rmi" or "ri" or "del" or "delete" or "erase" or "rd" or "remove-item" or
            "clear-content" or "clc" or "clear-item" or "cli" or "clear-recyclebin" or "remove-itemproperty" => Delete,
            "format" or "format-volume" or "diskpart" or "clear-disk" or "initialize-disk" or "resize-partition" or
            "set-disk" or "set-partition" or "new-partition" or "mount-diskimage" or "bcdedit" => Disk,
            "curl" or "wget" or "iwr" or "irm" or "invoke-webrequest" or "invoke-restmethod" or "start-bitstransfer" or
            "bitsadmin" or "certutil" or "ssh" or "scp" or "sftp" or "ftp" or "telnet" or "send-mailmessage" or
            "invoke-command" or "icm" or "enter-pssession" or "new-pssession" or "test-netconnection" => Network,
            "invoke-expression" or "iex" or "invoke-item" or "ii" or "add-type" or "start-process" or "start" or "saps" or
            "start-job" or "start-threadjob" or "register-objectevent" or "register-engineevent" or
            "import-module" or "ipmo" or "install-module" or "install-script" or "powershell" or "pwsh" or "cmd" or
            "bash" or "sh" or "wsl" or "mshta" or "wscript" or "cscript" or "rundll32" or "regsvr32" or "msiexec" => Execution,
            "reg" or "regedit" or "sc" or "schtasks" or "netsh" or "net" or "icacls" or "cacls" or "takeown" or "set-acl" or
            "set-executionpolicy" or "setx" or "shutdown" or "restart-computer" or "stop-computer" => SystemChange,
            "stop-process" or "kill" or "taskkill" or "clear-itemproperty" => SystemChange,
            "get-credential" or "get-secret" or "get-secretinfo" => SensitiveData,
            _ when SystemChanges.IsMatch(name) => SystemChange,
            _ => null
        };

        private static readonly Regex SystemChanges = new(
            @"^(?:new|set|remove|enable|disable|start|stop|restart|register|unregister|add|update|clear|reset|suspend|resume)-(?:service|netfirewall\w*|netadapter\w*|netip\w*|scheduledtask\w*|mp\w*|localuser|localgroup\w*|psdrive|computer\w*|windowsoptionalfeature|partition|volume)$",
            RegexOptions.CultureInvariant);

        internal static async Task<(PowerShellRisk[] Risks, string[] SessionCommands, string[] GrantOnly)> AnalyzeAsync(string command, string root,
            CancellationToken cancellationToken, bool reviewWorkspaceTmp)
        {
            var nodes = await AgentPowerShellParser.ParseAsync(command, cancellationToken).ConfigureAwait(false);
            int setupEnd = EncodingSetup.Match(command).Length;
            var risks = FindRisks(command, root, reviewWorkspaceTmp, nodes, out var keys, out var candidates);
            if (keys.Length > 0 && !(nodes is [{ Kind: "CommandAst" } single] &&
                single.Text == command.Trim() && HasReusableArguments(single)))
            {
                // Validate control flow from the full AST, never by stripping braces or condition text.
                var tree = await AgentPowerShellParser.ParseAsync(command, cancellationToken, tree: true).ConfigureAwait(false);
                if (tree == null || !IsSessionScript(tree, setupEnd))
                    keys = [];
            }
            // Unsupported surrounding syntax still needs review on every invocation. Only the
            // individually identified command keywords may be remembered for future calls.
            return (risks, keys, keys.Length == 0 ? candidates : []);
        }

        // Only process-local encoding declarations at the start of a tool call. Never rewrite strings,
        // command arguments, arbitrary assignments or the body of the script.
        private static readonly Regex EncodingSetup = new(
            """
            \A (?: \s* (?:
                \$env:PYTHONIOENCODING \s* = \s* (?: 'utf-?8' | "utf-?8" )
              | \$env:PYTHONUTF8 \s* = \s* (?: '1' | "1" | 1 )
              | (?: (?: \$OutputEncoding | \[(?:System\.)?Console\]\\?::(?:Output|Input)Encoding ) \s* = \s* )+
                \[(?:System\.)?Text\.Encoding\]\\?::UTF8
            ) [ \t]* (?: ; | \r?\n ) )+
            """,
            RegexOptions.IgnorePatternWhitespace | RegexOptions.IgnoreCase |
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

        private static bool IsSessionScript(PowerShellNode[] tree, int setupEnd)
        {
            // The command pass covers every invocation, including nested ones. This pass
            // checks data flow independently of command order, pipeline shape and separators.
            var locals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < tree.Length; i++)
            {
                var node = tree[i];
                if (node.Start + node.Text.Length <= setupEnd) continue;
                var parent = node.Parent >= 0 ? tree[node.Parent] : null;
                switch (node.Kind)
                {
                    case "AssignmentStatementAst" when node.Operator == "Equals":
                    case "ForEachStatementAst":
                        if (i + 1 >= tree.Length || tree[i + 1].Parent != i ||
                            !AgentPowerShellListing.IsLocalBinding(tree[i + 1])) return false;
                        locals.Add(tree[i + 1].Name!);
                        break;
                    case "VariableExpressionAst":
                        if (node.Splatted || node.Name == null ||
                            !(IsStatusVariable(node) || IsNullVariable(node) || locals.Contains(node.Name) ||
                              node.Name == "_" || node.Name.Equals("PSItem", StringComparison.OrdinalIgnoreCase))) return false;
                        break;
                    case "FileRedirectionAst":
                        if (i + 1 >= tree.Length || tree[i + 1].Parent != i || !IsNullVariable(tree[i + 1])) return false;
                        break;
                    case "MemberExpressionAst":
                        // Property reads only. Method calls and writes have distinct node kinds.
                        if (i + 1 >= tree.Length || tree[i + 1].Kind == "TypeExpressionAst") return false;
                        break;
                    case "SubExpressionAst" when parent?.Kind == "ExpandableStringExpressionAst":
                        // Interpolate a value or its properties, never a nested command.
                        for (int j = i + 1; j < tree.Length && tree[j].Start < node.Start + node.Text.Length; j++)
                            if (tree[j].Kind is "CommandAst" or "AssignmentStatementAst") return false;
                        break;
                    case "ScriptBlockExpressionAst" when parent?.Kind == "CommandAst" &&
                        parent.Name?.ToLowerInvariant() is "where-object" or "?" or "foreach-object" or "%":
                    case "ArrayExpressionAst" or "IndexExpressionAst":
                    case "ScriptBlockAst" or "NamedBlockAst" or "StatementBlockAst" or "IfStatementAst":
                    case "PipelineAst" or "PipelineChainAst" or "CommandAst" or "CommandParameterAst":
                    case "CommandExpressionAst" or "StringConstantExpressionAst" or "ExpandableStringExpressionAst":
                    // Operators have no effects of their own. Every operand and both branches
                    // still go through the normal command, variable and redirection checks.
                    case "ParenExpressionAst":
                    case "UnaryExpressionAst" when node.Operator is "Not" or "Exclaim":
                    case "BinaryExpressionAst" when node.Operator is
                        "Ieq" or "Ine" or "Ilt" or "Ile" or "Igt" or "Ige" or
                        "Ceq" or "Cne" or "Clt" or "Cle" or "Cgt" or "Cge" or
                        "And" or "Or" or "Xor" or "Ilike" or "Clike" or "Inotlike" or "Cnotlike" or
                        "Imatch" or "Cmatch" or "Inotmatch" or "Cnotmatch" or "Icontains" or "Ccontains" or
                        "Iin" or "Cin" or "Join" or "Format":
                    case "ArrayLiteralAst" when node.Parent >= 0 && tree[node.Parent].Kind == "CommandAst":
                    case "ConstantExpressionAst" when node.Parent >= 0 && tree[node.Parent].Kind != "CommandExpressionAst":
                    case "MergingRedirectionAst": // Redirects between streams, never to a file.
                        break;
                    default:
                        return false;
                }
            }
            return true;
        }

        private static bool IsNullVariable(PowerShellNode node) => node.Kind == "VariableExpressionAst" &&
            !node.Splatted && string.Equals(node.Name, "null", StringComparison.OrdinalIgnoreCase);

        private static bool IsStatusVariable(PowerShellNode node) => !node.Splatted &&
            node.Name?.ToLowerInvariant() is "lastexitcode" or "?" or "true" or "false";

        private static bool IsOutputCommand(string key) =>
            key is "write-output" or "write-host" or "echo" or "write-verbose" or "write-warning";

        private static bool IsLocalLocationChange(PowerShellNode call, string key)
        {
            if (key is not ("set-location" or "cd" or "chdir" or "sl") ||
                !key.Equals(call.Name, StringComparison.OrdinalIgnoreCase)) return false;
            var args = call.Elements;
            if (args.Length != 2 && !(args.Length == 3 &&
                args[1].Name?.ToLowerInvariant() is "path" or "literalpath")) return false;
            if (args[^1] is not { Kind: "StringConstantExpressionAst", Name: { } path }) return false;
            return !Regex.IsMatch(path, @"\A[\\/]{2}") &&
                !path.AsSpan(Path.GetPathRoot(path)?.Length ?? 0).Contains(':');
        }

        private static bool IsPipelineStage(string command, PowerShellNode call)
        {
            var prefix = command.AsSpan(0, call.Start).TrimEnd();
            return prefix.EndsWith("|") && !prefix.EndsWith("||");
        }

        private static bool IsPipelineFilter(string command, PowerShellNode call)
        {
            if (!string.Equals(call.Name, "Select-String", StringComparison.OrdinalIgnoreCase) ||
                !IsPipelineStage(command, call)) return false;
            // A second positional argument can be a file. Accept only one pattern and filter switches.
            bool hasPattern = false;
            for (int i = 1; i < call.Elements.Length; i++)
            {
                var element = call.Elements[i];
                if (element is { Kind: "CommandParameterAst", Argument: null })
                {
                    switch (element.Name?.ToLowerInvariant())
                    {
                        case "notmatch" or "casesensitive" or "simplematch" or "allmatches" or
                             "quiet" or "list" or "raw" or "noemphasis":
                            continue;
                        case "pattern" when i + 1 < call.Elements.Length:
                            element = call.Elements[++i];
                            break;
                        default:
                            return false;
                    }
                }
                if (hasPattern || element.Kind != "StringConstantExpressionAst") return false;
                hasPattern = true;
            }
            return hasPattern;
        }

        private static bool IsWorkspaceListing(PowerShellNode call, string root)
        {
            if (call.Name?.ToLowerInvariant() is not ("get-childitem" or "gci" or "dir" or "ls")) return false;
            // A wildcard in the leaf selects entries in one directory. Never expand a wildcard directory.
            string? pattern = null;
            foreach (var arg in call.Elements.Skip(1))
            {
                if (arg is { Kind: "CommandParameterAst", Argument: null } &&
                    arg.Name?.ToLowerInvariant() is "path" or "file" or "directory" or "name" or "force") continue;
                if (pattern != null || arg.Kind != "StringConstantExpressionAst") return false;
                pattern = arg.Name;
            }
            if (pattern == null || pattern.IndexOfAny(['*', '?']) < 0 ||
                !AgentPowerShellSafety.IsFileFilter(Path.GetFileName(pattern))) return false;
            string? directory = Path.GetDirectoryName(pattern);
            try
            {
                // An earlier command may create the output directory. Validate the existing
                // ancestors and all remaining path components just as for Test-Path.
                return AgentPowerShellSafety.IsLocalWorkspacePath(root,
                    string.IsNullOrEmpty(directory) ? "." : directory, allowMissing: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return false;
            }
        }

        private static bool IsReadOnlyCompanion(string command, string root, PowerShellNode call, bool workspaceLocation)
        {
            if (call.Name == null || call.Operator == "Dot") return false;
            string name = call.Name.ToLowerInvariant();
            if (IsOutputCommand(name) || IsDisplayStage(name, call)) return true;
            if (IsPipelineStage(command, call))
                return IsPipelineFilter(command, call);

            // Reuse the same literal grammar and physical workspace checks as standalone reads.
            // Native approvals depend on a separately constructed process and cannot transfer to a shell.
            if (!workspaceLocation || !HasReusableArguments(call)) return false;
            return (AgentPowerShellSafety.TryApprove(call.Text, root, out var native) && native == null) ||
                IsWorkspaceListing(call, root);
        }

        private static bool IsDisplayStage(string name, PowerShellNode call)
        {
            if (name is "where-object" or "?" or "foreach-object" or "%" &&
                call.Elements is [_, { Kind: "ScriptBlockExpressionAst" }]) return true;
            if (!AgentPowerShellListing.IsOutputStage(name) && name is not ("where-object" or "?")) return false;
            foreach (var arg in call.Elements.Skip(1))
            {
                // The script pass checks expressions independently of the output format.
                if (arg.Kind != "CommandParameterAst") continue;
                if (arg.Argument != null || !(AgentPowerShellListing.IsOutputOption(arg.Name) ||
                    string.Equals(arg.Name, "InputObject", StringComparison.OrdinalIgnoreCase))) return false;
            }
            return true;
        }

        private static string[] SessionCommands(string command, string root, PowerShellNode[] nodes,
            List<PowerShellRisk?> commandRisks)
        {
            if (commandRisks.Count == 0) return [];
            var keys = new List<string>();
            int index = 0;
            bool workspaceLocation = true;
            foreach (var call in nodes)
            {
                if (call.Kind != "CommandAst") continue;
                var risk = commandRisks[index++];
                if (risk == null && commandRisks.Count > 1 &&
                    IsReadOnlyCompanion(command, root, call, workspaceLocation)) continue;
                string? key = SessionKeyword(call, risk);
                if (key == null || !HasReusableArguments(call)) return [];
                if (commandRisks.Count > 1 && risk == null)
                {
                    if (IsLocalLocationChange(call, key))
                    {
                        workspaceLocation = false;
                        continue;
                    }
                    if (IsInterpreter(key) && call.Elements.Length == 2 && Value(call.Elements[1]) == "--version") continue;
                }
                keys.Add(key);
            }
            return keys.Distinct(StringComparer.Ordinal).ToArray();
        }

        private static bool HasReusableArguments(PowerShellNode call)
        {
            bool output = IsOutputCommand(call.Name!.ToLowerInvariant());
            foreach (var element in call.Elements)
            {
                if (element.Kind is "StringConstantExpressionAst" or "ConstantExpressionAst") continue;
                if (output && element.Kind is "ExpandableStringExpressionAst" or "VariableExpressionAst") continue;
                if (element.Kind == "CommandParameterAst" &&
                    element.Argument is null or { Kind: "StringConstantExpressionAst" or "ConstantExpressionAst" }) continue;
                return false;
            }
            return true;
        }

        private static string? SessionKeyword(PowerShellNode call, PowerShellRisk? risk)
        {
            if (call.Name is not { } invoked || call.Operator == "Dot") return null;

            // Match the executable keyword used by CommandRisk, including quoted virtualenv paths.
            string name = Path.GetFileName(invoked);
            if (name != invoked && (!Path.HasExtension(name) ||
                Regex.IsMatch(invoked, @"\A[\\/]{2}") || invoked.AsSpan(Path.GetPathRoot(invoked)?.Length ?? 0).Contains(':')))
                return null;
            if (!Regex.IsMatch(name, @"\A[\p{L}0-9_][\p{L}0-9_.+-]*\z"))
                return null;

            // Windows command names ignore case. Preserve the exact risk suffix (e.g. git branch -d vs -D).
            string key = name.ToLowerInvariant();
            if (key.EndsWith(".exe", StringComparison.Ordinal)) key = key[..^4];
            if (risk == null) return key;

            if (risk.Kind is Parse or Dynamic or SensitiveData or Home) return null;
            int split = risk.Keyword.IndexOf(' ');
            string verb = split < 0 ? risk.Keyword : risk.Keyword[..split];
            if (!verb.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                !verb.Equals(key, StringComparison.OrdinalIgnoreCase)) return null;
            return split < 0 ? key : key + risk.Keyword[split..];
        }

        private static PowerShellRisk[] FindRisks(string command, string root, bool reviewWorkspaceTmp, PowerShellNode[]? nodes,
            out string[] keys, out string[] candidates)
        {
            keys = [];
            candidates = [];
            var keywords = new List<string>();
            var findings = new List<PowerShellRisk>();
            var commandRisks = new List<PowerShellRisk?>();
            if (nodes == null) return Fallback(command, findings);
            try
            {
                var methods = new AgentPowerShellMethods(root, reviewWorkspaceTmp);
                foreach (var node in nodes)
                {
                    switch (node.Kind)
                    {
                        case "Token":
                            if (Regex.IsMatch(node.Text, @"(?i)-(modules?|runasadministrator|pssnapin)\b"))
                                findings.Add(At(Execution, "#requires", node));
                            break;
                        case "CommandAst":
                            var risk = CommandRisk(node, root);
                            commandRisks.Add(risk);
                            if (risk != null &&
                                !(reviewWorkspaceTmp && risk.Kind == Delete && IsWorkspaceTmpCleanup(node, root)))
                            {
                                findings.Add(risk.Highlights.Length > 0 ? risk : LocateCommand(node, risk));
                                if (SessionKeyword(node, risk) is { } key) keywords.Add(key);
                            }
                            break;
                        case "FileRedirectionAst":
                            if (PathRisk(node.Argument!) is { } pathRisk) findings.Add(pathRisk);
                            else if (IsExternalWrite(node.Argument!, root))
                                findings.Add(At(Write, node.Operator!, node));
                            break;
                        case "UsingStatementAst" when node.Name == "Namespace":
                        case "FunctionDefinitionAst":
                        case "TypeDefinitionAst":
                            // The parser also returns the calls inside the definition.
                            break;
                        case "UsingStatementAst":
                            findings.Add(At(Execution, node.Text.Split(' ', '\t', '\r', '\n')[0], node));
                            break;
                        case "VariableExpressionAst":
                            string name = node.Name!;
                            if (name.Equals("HOME", StringComparison.OrdinalIgnoreCase))
                                findings.Add(At(Home, node.Text, node));
                            else if (name.StartsWith("env:", StringComparison.OrdinalIgnoreCase) &&
                                Regex.IsMatch(name, "(?i)secret|password|passwd|token|api.?key|credential|private.?key"))
                                findings.Add(At(SensitiveData, node.Text, node));
                            break;
                        case "AssignmentStatementAst":
                            methods.TrackAssignment(node);
                            break;
                        case "InvokeMemberExpressionAst":
                            if (methods.Classify(node) is { } category)
                                findings.Add(At(category, node.Argument!.Text, node.Argument));
                            break;
                        default:
                            return Fallback(command, findings);
                    }
                }
                // Display grouping combines same-category keywords. Grants need each original keyword.
                keys = SessionCommands(command, root, nodes, commandRisks);
                candidates = keywords.Distinct(StringComparer.Ordinal).ToArray();
                return GroupFindings(findings);
            }
            catch (Exception)
            {
                // Preserve confirmed findings even if a later path could not be checked.
                return Fallback(command, findings);
            }
        }

        private static PowerShellRisk[] Fallback(string command, List<PowerShellRisk> findings)
        {
            findings.AddRange(AgentPowerShellFallback.Scan(command));
            if (findings.Count == 0) findings.Add(new(Parse, string.Empty));
            return GroupFindings(findings);
        }

        private static PowerShellRisk[] GroupFindings(List<PowerShellRisk> findings) =>
            findings.GroupBy(r => r.Kind)
                .Select(group => new PowerShellRisk(group.Key,
                    string.Join(", ", group.Select(r => r.Keyword).Where(k => k.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)),
                    group.SelectMany(r => r.Highlights).Distinct().OrderBy(span => span.Start.Value).ToArray()))
                .ToArray();

        private static PowerShellRisk At(PowerShellRiskKind kind, string keyword, PowerShellNode node)
        {
            int offset = node.Text.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
            if (offset < 0) return new(kind, keyword);
            int start = node.Start + offset;
            return new(kind, keyword, start..(start + keyword.Length));
        }

        // Match each word to its own command element. Options can be separated by other
        // arguments, and the same text elsewhere in a string or comment is not a hit.
        private static PowerShellRisk LocateCommand(PowerShellNode call, PowerShellRisk risk)
        {
            if (risk.Keyword is "&" or ".")
                return At(risk.Kind, risk.Keyword, call);

            var spans = new List<Range>();
            var words = risk.Keyword.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int next = 0;
            foreach (var element in call.Elements)
            {
                if (next == words.Length) break;
                string word = words[next];
                string value = Value(element);
                if (element == call.Elements[0])
                {
                    value = Path.GetFileName(value);
                    if (value.Equals(word + ".exe", StringComparison.OrdinalIgnoreCase)) value = word;
                }
                if (!value.Equals(word, StringComparison.OrdinalIgnoreCase) &&
                    !value.StartsWith(word + "=", StringComparison.OrdinalIgnoreCase) &&
                    !value.StartsWith(word + ":", StringComparison.OrdinalIgnoreCase)) continue;
                int offset = element.Text.LastIndexOf(word, StringComparison.OrdinalIgnoreCase);
                if (offset < 0) continue;
                int start = element.Start + offset;
                spans.Add(start..(start + word.Length));
                next++;
            }
            return risk with { Highlights = spans.ToArray() };
        }

        internal static IEnumerable<(string Text, bool Highlight)> CommandParts(string command, IEnumerable<PowerShellRisk> risks)
        {
            int position = 0;
            foreach (var span in risks.SelectMany(r => r.Highlights).OrderBy(s => s.Start.Value))
            {
                int start = Math.Max(position, span.Start.Value);
                int end = span.End.Value;
                if (end <= start || end > command.Length) continue;
                if (position < start) yield return (command[position..start], false);
                yield return (command[start..end], true);
                position = end;
            }
            if (position < command.Length) yield return (command[position..], false);
        }

        private static string Value(PowerShellNode element) =>
            element.Kind == "StringConstantExpressionAst" ? element.Name! : element.Text;

        // Only relax mandatory confirmation. Deletions remain ineligible for the Safe fast path.
        private static bool IsWorkspaceTmpCleanup(PowerShellNode call, string root)
        {
            if (call.Name?.ToLowerInvariant() is not ("remove-item" or "rm" or "rmdir" or "rmi" or "ri" or
                "del" or "erase" or "rd" or "clear-content" or "clc" or "clear-item" or "cli")) return false;
            PowerShellNode? target = null;
            for (int i = 1; i < call.Elements.Length; i++)
            {
                var arg = call.Elements[i];
                if (arg.Kind == "CommandParameterAst")
                {
                    switch (arg.Name?.ToLowerInvariant())
                    {
                        case "force" or "recurse" or "confirm":
                            continue;
                        case "erroraction":
                            if (arg.Argument == null) i++;
                            continue;
                        case "path" or "literalpath":
                            if (arg.Argument != null) arg = arg.Argument;
                            else if (++i < call.Elements.Length) arg = call.Elements[i];
                            else return false;
                            break;
                        default:
                            return false;
                    }
                }
                if (target != null) return false;
                target = arg;
            }
            return target != null && IsWorkspaceTmp(target, root);
        }

        internal static bool IsWorkspaceTmp(PowerShellNode target, string root)
        {
            string path = Value(target);
            if (target.Kind != "StringConstantExpressionAst")
            {
                var joined = Regex.Match(path,
                    """(?i)\A\(\s*Join-Path\s+(?:-Path\s+)?(?:\$PWD|\.)\s+(?:-ChildPath\s+)?(?:'([^']+)'|"([^"]+)"|([\w.\\/-]+))\s*\)\z""");
                if (!joined.Success) return false;
                path = joined.Groups[1].Value + joined.Groups[2].Value + joined.Groups[3].Value;
                if (Path.IsPathRooted(path)) return false;
            }
            path = path.Replace('/', '\\');
            if (path.EndsWith(@"\*", StringComparison.Ordinal)) path = path[..^2];
            if (path.Length == 0 || path.StartsWith('\\') || path.IndexOfAny(['*', '?', '[', ']', '$']) >= 0 ||
                path.Split('\\').Contains("..") || !Path.IsPathFullyQualified(root)) return false;
            try
            {
                string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path, root));
                return AgentWorkspaceFileResolver.IsInsidePhysicalRoot(Path.Combine(root, "tmp"), full) &&
                    AgentPowerShellSafety.IsLocalWorkspacePath(root, full, allowMissing: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return false;
            }
        }

        internal static bool IsExternalWrite(PowerShellNode target, string root)
        {
            if (target.Kind != "StringConstantExpressionAst") return false;
            string path = target.Name!;
            if (path.Length == 0) return false;
            if (path.StartsWith('~') || (Path.IsPathRooted(path) && !Path.IsPathFullyQualified(path)) ||
                path.Contains(':') && !Path.IsPathFullyQualified(path)) return true;
            string fullPath = Path.GetFullPath(path, root);
            if (!AgentWorkspaceFileResolver.IsInsidePhysicalRoot(root, fullPath)) return true;
            AgentWorkspaceFileResolver.VerifyPhysicalPath(fullPath);
            return false;
        }

        private static bool IsPreviewOrQuery(string name, PowerShellNode[] elements, string[] args)
        {
            if (args.Length == 1 && args[0] is "--version" or "--help" or "-?" or "/?" &&
                name is "pwsh" or "powershell" or "bash" or "sh" or "wsl" or "curl" or "wget" or "ssh" or "reg" or "netsh")
                return true;

            // Only a real switch on a known ShouldProcess cmdlet counts. A string
            // containing '-WhatIf' or a switch explicitly set to false is not a preview.
            if (name is "remove-item" or "rm" or "ri" or "del" or "clear-content" or "clear-item" or
                "move-item" or "copy-item" or "rename-item" or "set-content" or "new-item" or "stop-process" &&
                elements.Any(e => e.Kind == "CommandParameterAst" &&
                    string.Equals(e.Name, "WhatIf", StringComparison.OrdinalIgnoreCase) &&
                    (e.Argument == null || e.Argument.Text.Equals("$true", StringComparison.OrdinalIgnoreCase))))
                return true;

            string first = args.FirstOrDefault()?.ToLowerInvariant() ?? "";
            return name switch
            {
                "reg" => first is "query" or "compare",
                "sc" => first is "query" or "queryex" or "qc" or "qdescription",
                "schtasks" => first == "/query",
                "certutil" => first is "-hashfile" or "-dump" && !elements.Skip(1).Any(e => PathRisk(e) != null),
                "netsh" => first == "show" || args.ElementAtOrDefault(1)?.ToLowerInvariant() == "show",
                "bcdedit" => first is "" or "/enum",
                _ => false
            };
        }

        private static bool IsInterpreter(string name) =>
            name is "python" or "python3" or "py" or "node" or "ruby" or "perl" or "php" or "deno" or "bun";

        private static PowerShellRisk? CommandRisk(PowerShellNode call, string root)
        {
            string? invoked = call.Name;
            // Review variable paths and simple Get-Command property access with the
            // full script. Keep computed members and chained expressions high risk.
            if (call.Operator == "Ampersand" &&
                call.Elements is [var executable, ..] &&
                (executable is { Kind: "VariableExpressionAst", Splatted: false } ||
                 executable.Kind == "MemberExpressionAst" &&
                 Regex.IsMatch(executable.Text, @"\A\$\w+\.(Source|Path)\z",
                     RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
            {
                foreach (var argument in call.Elements.Skip(1))
                {
                    if (PathRisk(argument) is { } risk) return risk;
                }
                return null;
            }
            if (string.IsNullOrWhiteSpace(invoked) || call.Operator == "Dot")
                return new(Dynamic, call.Operator switch
                {
                    "Ampersand" => "&",
                    "Dot" => ".",
                    _ => call.Elements[0].Text
                });
            string keyword = Path.GetFileName(invoked);
            string name = keyword.ToLowerInvariant();
            if (name.EndsWith(".exe", StringComparison.Ordinal)) name = name[..^4];
            var elements = call.Elements.Skip(1).ToArray();
            string[] args = elements.Select(Value).ToArray();
            if (invoked.StartsWith(@"\\", StringComparison.Ordinal) || invoked.StartsWith("//", StringComparison.Ordinal))
                return new(Network, keyword);
            if (IsPreviewOrQuery(name, elements, args)) return null;
            if (name == "add-type" && invoked.Equals("Add-Type", StringComparison.OrdinalIgnoreCase) &&
                AgentPowerShellMethods.IsFrameworkReference(call)) return null;
            if (CommandKind(name) is { } kind) return new(kind, keyword);
            if (Regex.IsMatch(name, @"\.(?:ps1|psm1|bat|cmd|vbs|js|wsf|sh|py)$")) return new(Execution, keyword);
            if (name == "git") return DangerousGit(args, elements, root);
            if (name == "rg") return DangerousSearch(args, elements);
            if (IsInterpreter(name))
                return args.Length == 1 && args[0] is "--version" or "-v" or "-V" or "--help" ? null : new(Execution, keyword);
            if (name is "npm" or "yarn" or "pnpm" or "cargo" or "dotnet" or "nuget")
            {
                string? action = args.FirstOrDefault();
                if (name == "dotnet" && action == "nuget") action = args.ElementAtOrDefault(1);
                if (action is "push" or "upload" or "login" or "deploy" || name != "dotnet" && action == "publish")
                    return new(Network, keyword + " " + action);
            }
            if (name == "new-object" && args.Any(a => Regex.IsMatch(a, @"(?i)^-comobject$|^(?:system\.)?(?:net\.sockets\.|io\.(?:streamwriter|filestream))")))
                return new(Execution, keyword);
            if (name is "write-output" or "write-host" or "echo" or "write-verbose" or "write-warning") return null;

            bool move = name is "move-item" or "mv" or "mi" or "move";
            if ((move || name is "rename-item" or "ren" or "rni") &&
                elements.Any(e => e.Kind == "CommandParameterAst" && e.Name?.Equals("Force", StringComparison.OrdinalIgnoreCase) == true))
                return new(Delete, keyword + " -Force");
            if (name == "robocopy" && args.Any(a => a.ToLowerInvariant() is "/mir" or "/purge" or "/mov" or "/move"))
                return new(Delete, keyword);
            bool copy = name is "copy-item" or "copy" or "cp" or "cpi" or "robocopy";
            bool rename = name is "rename-item" or "ren" or "rni";
            bool write = name is "set-content" or "add-content" or "ac" or "out-file" or
                "new-item" or "ni" or "set-item" or "si" or "set-itemproperty" or "sp" or "new-itemproperty" or
                "tee-object" or "tee" or "compress-archive" or "expand-archive" || copy || move || rename ||
                name.StartsWith("export-", StringComparison.Ordinal);
            bool search = name is "select-string" or "sls";
            bool patternSeen = false;
            bool pathSeen = false;
            bool destinationSeen = false;
            for (int i = 0; i < elements.Length; i++)
            {
                if (elements[i] is { Kind: "CommandParameterAst" } parameter)
                {
                    string key = parameter.Name!.ToLowerInvariant();
                    if (key is "path" or "literalpath" or "destination" or "destinationpath" or "filepath" or "newname" or "outfile")
                    {
                        bool destination = key is "destination" or "destinationpath" or "newname";
                        PowerShellNode? target = parameter.Argument ?? (++i < elements.Length ? elements[i] : null);
                        bool writesHere = destination || key == "outfile" || (write && !copy);
                        if (target == null) continue;
                        if (PathRisk(target) is { } targetRisk) return targetRisk;
                        if (writesHere && IsExternalWrite(target, root)) return new(Write, keyword + " -" + parameter.Name!);
                        if (destination) destinationSeen = true;
                        else pathSeen = true;
                    }
                    else if (key is "value" or "encoding" or "filter" or "algorithm" or "pattern" or "name" or "itemtype")
                    {
                        if (key == "pattern") patternSeen = true;
                        PowerShellNode? value = parameter.Argument ?? (++i < elements.Length ? elements[i] : null);
                        if (key == "name" && write && value != null && IsExternalWrite(value, root)) return new(Write, keyword + " -Name");
                        if (key == "itemtype" && value != null && Value(value).ToLowerInvariant() is "symboliclink" or "junction" or "hardlink")
                            return new(Write, keyword + " -ItemType");
                    }
                    continue;
                }

                if (search && !patternSeen)
                {
                    patternSeen = true;
                    continue;
                }
                if (!write || !pathSeen)
                {
                    if (PathRisk(elements[i]) is { } pathRisk) return pathRisk;
                    if (write && !copy && IsExternalWrite(elements[i], root)) return new(Write, keyword);
                    pathSeen = true;
                }
                else if (!destinationSeen && (copy || move || rename || name is "compress-archive" or "expand-archive"))
                {
                    if (PathRisk(elements[i]) is { } destinationRisk) return destinationRisk;
                    if (IsExternalWrite(elements[i], root)) return new(Write, keyword);
                    destinationSeen = true;
                }
            }
            return null;
        }

        // Broader name patterns still exclude ambiguous files from Safe. Only likely
        // credentials and private stores require mandatory confirmation here.
        private static readonly string[] ProtectedNames =
        [
            ".env", ".env.*", "*.env", ".ssh", ".aws", ".azure", ".kube", ".gnupg", ".npmrc", ".netrc",
            ".pypirc", ".git-credentials", "id_rsa", "id_dsa", "id_ecdsa", "id_ed25519", "*.pem", "*.key",
            "*.pfx", "*.p12", "*.ppk", "*.kdbx", "*.keystore", "*.jks", "passwd", "shadow", "credentials",
            "secrets", "appsettings*.json", "web.config", "nuget.config", "auth.json"
        ];

        private static bool ProtectedName(string part)
        {
            if (part.ToLowerInvariant() is ".env.example" or ".env.sample" or ".env.template") return false;
            if (ProtectedNames.Any(glob => FileSystemName.MatchesSimpleExpression(glob, part))) return true;
            return Regex.IsMatch(part, @"(?i)(?:secret|credential|password|passwd|token|private[-_]?key|api[-_]?key).*\.(?:json|txt|xml|config|ya?ml|toml|ini|csv|db|dat)$");
        }

        internal static PowerShellRisk? PathRisk(PowerShellNode element)
        {
            string path = Value(element);
            if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
                return At(Network, path[..2], element);
            string? matched = path.Split(['/', '\\', ':', ','], StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(ProtectedName);
            return matched == null ? null : At(SensitiveData, matched, element);
        }

        private static PowerShellRisk? DangerousGit(string[] args, PowerShellNode[] elements, string root)
        {
            int index = 0;
            while (index < args.Length)
            {
                if (args[index] is "--no-pager" or "--no-optional-locks" or "--literal-pathspecs" or "-P") index++;
                else if (args[index] == "-C" && index + 1 < args.Length)
                {
                    if (PathRisk(elements[index + 1]) is { } pathRisk) return pathRisk;
                    index += 2;
                }
                else break;
            }
            if (index == args.Length) return null;
            string verb = args[index++];
            string keyword = "git " + verb.Split('=')[0];
            var options = args.Skip(index).TakeWhile(a => a != "--").ToArray();
            if (verb is "--version" or "--help" or "-v" or "-h") return null;
            if (verb.StartsWith('-') || verb.StartsWith('$')) return new(Dynamic, keyword);
            string? subcommand = options.FirstOrDefault(a => !a.StartsWith('-'));
            if (verb == "remote" && subcommand is null or "get-url") return null;
            if (verb == "remote") return new(Git, keyword);
            if (verb == "submodule" && subcommand is null or "status" or "summary") return null;
            if (verb == "worktree" && subcommand == "list") return null;
            if (verb is "push" or "pull" or "fetch" or "clone" or "send-email" or "submodule")
            {
                string? force = options.FirstOrDefault(a => a is "-f" or "--force" or "--force-with-lease");
                return new(Network, force == null ? keyword : keyword + " " + force);
            }
            bool forced = options.Any(a => a is "-f" or "--force" or "--discard-changes");
            if (verb == "switch" && !forced && !options.Contains("-C")) return null;
            if (verb == "checkout" && !forced && !args.Contains("--") && !options.Contains("-B") &&
                !options.Any(a => a is "." or "--ours" or "--theirs" or "-p" or "--patch") &&
                options.Count(a => !a.StartsWith('-')) <= 1 &&
                (subcommand == null || options.Contains("-b") ||
                 (index == 1 && Regex.IsMatch(subcommand, @"^[a-zA-Z0-9_-]+$") &&
                  !Path.Exists(Path.Combine(root, subcommand))))) return null;
            if (verb == "restore" && options.Any(a => a is "-S" or "--staged") &&
                !options.Any(a => a is "-W" or "--worktree" or "-SW" or "-WS")) return null;
            if (verb == "rm" && options.Any(a => a is "--cached" or "-n" or "--dry-run")) return null;
            if (verb is "rm" or "restore" or "checkout" or "switch" or "rebase" or "revert" or "merge" or
                "cherry-pick" or "prune" or "filter-branch" or "update-ref" or "worktree") return new(Git, keyword);
            if (verb == "clean")
            {
                if (options.Any(a => a == "--dry-run" || Regex.IsMatch(a, @"^-[fdxXqi]*n[fdxXqi]*$"))) return null;
                return new(Delete, string.Join(" ", options.Where(a => Regex.IsMatch(a, @"^-[fdxXqi]+$")).Prepend(keyword)));
            }
            if (verb == "reset")
                return options.FirstOrDefault(a => a is "--hard" or "--merge" or "--keep") is { } reset
                    ? new(Git, keyword + " " + reset) : null;
            if (verb == "stash") return subcommand is "drop" or "clear" or "pop" ? new(Git, keyword) : null;
            if (verb is "branch" or "tag" && options.FirstOrDefault(a => a is "-d" or "-D" or "-f" or "--delete" or "--force") is { } flag)
                return new(Git, keyword + " " + flag);
            if (verb == "config" && !options.Any(a => a is "--get" or "--list" or "--get-all" or "--get-regexp" or "-l" or "get" or "list") &&
                (options.Count(a => !a.StartsWith('-')) > 1 || options.Any(a => a is "--unset" or "--unset-all" or "--remove-section" or "--edit")))
                return new(Git, keyword);
            for (int i = index; i < args.Length; i++)
            {
                string arg = args[i];
                if (arg is "--output" || arg.StartsWith("--output=", StringComparison.Ordinal)) return new(Write, keyword + " --output");
                if (arg is "--ext-diff" or "--textconv" or "--exec" || arg.StartsWith("--exec=", StringComparison.Ordinal))
                    return new(Execution, keyword + " " + arg.Split('=')[0]);
                if (verb is "diff" or "show" or "add" or "status" && PathRisk(elements[i]) is { } pathRisk) return pathRisk;
            }
            return null;
        }

        private static PowerShellRisk? DangerousSearch(string[] args, PowerShellNode[] elements)
        {
            bool patternSeen = false;
            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (arg == "--pre" || arg.StartsWith("--pre=", StringComparison.Ordinal)) return new(Execution, "rg --pre");
                if (arg is "-f" or "--file" or "--ignore-file")
                {
                    if (++i >= args.Length) return new(Dynamic, "rg " + arg);
                    if (PathRisk(elements[i]) is { } fileRisk) return fileRisk;
                    if (arg != "--ignore-file") patternSeen = true;
                    continue;
                }
                if (arg.StartsWith("--regexp=", StringComparison.Ordinal)) patternSeen = true;
                if (arg is "--files") patternSeen = true;
                if (arg is "-e" or "--regexp")
                {
                    patternSeen = true;
                    i++;
                    continue;
                }
                if (arg is "-g" or "--glob" or "-t" or "--type" or "-m" or "--max-count" or "-A" or "-B" or "-C" or "--context" or "--max-depth")
                {
                    i++;
                    continue;
                }
                if (arg.StartsWith('-')) continue;
                if (patternSeen && PathRisk(elements[i]) is { } pathRisk) return pathRisk;
                patternSeen = true;
            }
            return null;
        }

        internal static async Task<string> NormalizeCommandAsync(string command, CancellationToken cancellationToken)
        {
            if (command.Contains(@"\::", StringComparison.Ordinal))
                command = EncodingSetup.Replace(command, match => match.Value.Replace(@"\::", "::"), 1);
            if (!command.Contains("Set-Content", StringComparison.OrdinalIgnoreCase)) return command;
            var nodes = await AgentPowerShellParser.ParseAsync(command, cancellationToken).ConfigureAwait(false);
            if (nodes == null) return command;
            var calls = nodes.Where(n => n.Kind == "CommandAst").ToArray();
            if (!calls.Any(c => c.Name?.Equals("Set-Content", StringComparison.OrdinalIgnoreCase) == true))
                return command;

            foreach (var call in calls.OrderByDescending(c => c.Elements[0].Start))
            {
                string? option = call.Name?.ToLowerInvariant() switch
                {
                    "get-content" => "Raw",
                    "set-content" => "NoNewline",
                    _ => null
                };
                if (option != null && !call.Elements.Any(p => p.Kind == "CommandParameterAst" &&
                    option.Equals(p.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    var first = call.Elements[0];
                    command = command.Insert(first.Start + first.Text.Length, " -" + option);
                }
            }
            return command;
        }
    }
}
