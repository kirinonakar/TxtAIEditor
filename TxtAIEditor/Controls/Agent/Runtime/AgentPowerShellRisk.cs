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
        private static PowerShellRiskKind? CommandKind(string name) => name switch
        {
            "rm" or "rmdir" or "rmi" or "ri" or "del" or "delete" or "erase" or "rd" or "mv" or "mi" or "move" or "move-item" or
            "clear-content" or "clc" or "clear-item" or "cli" or "clear-recyclebin" or "robocopy" => Delete,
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
            "stop-process" or "kill" or "taskkill" or "set-alias" or "sal" or "new-alias" or "nal" or "clear-itemproperty" => SystemChange,
            "get-credential" or "get-secret" or "get-secretinfo" => SensitiveData,
            _ when name.StartsWith("remove-", StringComparison.Ordinal) => Delete,
            _ when SystemChanges.IsMatch(name) => SystemChange,
            _ => null
        };

        private static readonly Regex SystemChanges = new(
            @"^(?:new|set|enable|disable|start|stop|restart|register|unregister|add|update|clear|reset|suspend|resume)-(?:service|netfirewall\w*|netadapter\w*|netip\w*|scheduledtask\w*|mp\w*|localuser|localgroup\w*|psdrive|computer\w*|windowsoptionalfeature)$",
            RegexOptions.CultureInvariant);

        internal static async Task<PowerShellRisk[]> FindRisksAsync(string command, string root, CancellationToken cancellationToken)
        {
            var nodes = await AgentPowerShellParser.ParseAsync(command, cancellationToken).ConfigureAwait(false);
            if (nodes == null) return [new(Parse, string.Empty)];
            try
            {
                var findings = new List<PowerShellRisk>();
                foreach (var node in nodes)
                {
                    switch (node.Kind)
                    {
                        case "Token":
                            findings.Add(At(Execution, "#requires", node));
                            break;
                        case "CommandAst":
                            if (CommandRisk(node, root) is { } risk)
                                findings.Add(risk.Highlights.Length > 0 ? risk : LocateCommand(node, risk));
                            break;
                        case "FileRedirectionAst":
                            if (!IsNull(node.Argument!) && !LocalWrite(node.Argument!, root))
                                findings.Add(At(Write, node.Operator!, node));
                            break;
                        case "UsingStatementAst" when node.Name == "Namespace":
                            break;
                        case "UsingStatementAst":
                        case "FunctionDefinitionAst":
                        case "TypeDefinitionAst":
                            findings.Add(At(Execution, node.Text.Split(' ', '\t', '\r', '\n')[0], node));
                            break;
                        case "VariableExpressionAst":
                            string name = node.Name!;
                            if (name.Equals("HOME", StringComparison.OrdinalIgnoreCase))
                                findings.Add(At(Home, node.Text, node));
                            else if (node.Splatted || (name.Contains(':') && !node.IsVariable &&
                                (!name.StartsWith("env:", StringComparison.OrdinalIgnoreCase) ||
                                 Regex.IsMatch(name, "(?i)secret|password|passwd|token|api.?key|credential|private.?key"))))
                                findings.Add(At(node.Splatted ? Dynamic : SensitiveData, node.Text, node));
                            break;
                        case "InvokeMemberExpressionAst":
                            var member = node.Argument!;
                            if (IsNumericRound(node)) break;
                            if (node.Static || member.Kind != "StringConstantExpressionAst" ||
                                member.Name!.ToLowerInvariant() is not ("tostring" or "contains" or "containskey" or "startswith" or "endswith" or
                                "tolower" or "toupper" or "trim" or "split" or "replace" or "substring" or "indexof"))
                                findings.Add(At(Execution, member.Text, member));
                            break;
                        default:
                            return [new(Parse, string.Empty)];
                    }
                }
                return findings.GroupBy(r => (r.Kind, r.Keyword))
                    .Select(group => group.First() with { Highlights = group.SelectMany(r => r.Highlights).ToArray() })
                    .ToArray();
            }
            catch (Exception)
            {
                // Parser or path validation failure must never grant automatic approval.
                return [new(Parse, string.Empty)];
            }
        }

        private static bool IsNumericRound(PowerShellNode invoke) =>
            invoke.Static && invoke.Argument is { Kind: "StringConstantExpressionAst", Name: { } method } &&
            method.Equals("Round", StringComparison.OrdinalIgnoreCase) &&
            invoke.Name?.ToLowerInvariant() is "math" or "system.math" or "mathf" or "system.mathf" or
                "decimal" or "system.decimal" or "double" or "system.double" or "single" or "system.single" or "float";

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
            if (call.Operator is "Ampersand" or "Dot")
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

        private static bool IsNull(PowerShellNode expression) =>
            expression.Kind == "VariableExpressionAst" && expression.Name!.Equals("null", StringComparison.OrdinalIgnoreCase);

        private static string Value(PowerShellNode element) =>
            element.Kind == "StringConstantExpressionAst" ? element.Name! : element.Text;

        private static bool LocalWrite(PowerShellNode target, string root) =>
            target.Kind == "StringConstantExpressionAst" &&
            AgentPowerShellSafety.IsLocalWorkspacePath(root, target.Name!, allowMissing: true);

        private static PowerShellRisk? CommandRisk(PowerShellNode call, string root)
        {
            string? invoked = call.Name;
            if (string.IsNullOrWhiteSpace(invoked) || call.Operator is "Dot" or "Ampersand")
                return new(Dynamic, call.Operator switch
                {
                    "Ampersand" => "&",
                    "Dot" => ".",
                    _ => call.Elements[0].Text
                });
            string keyword = Path.GetFileName(invoked);
            string name = keyword.ToLowerInvariant();
            if (name.EndsWith(".exe", StringComparison.Ordinal)) name = name[..^4];
            if (CommandKind(name) is { } kind) return new(kind, keyword);
            if (Regex.IsMatch(name, @"\.(?:ps1|psm1|bat|cmd|vbs|js|wsf|sh|py)$")) return new(Execution, keyword);
            if (invoked.StartsWith(@"\\", StringComparison.Ordinal) || invoked.StartsWith("//", StringComparison.Ordinal))
                return new(Network, keyword);

            var elements = call.Elements.Skip(1).ToArray();
            string[] args = elements.Select(Value).ToArray();
            if (name == "git") return DangerousGit(args, elements);
            if (name == "rg") return DangerousSearch(args, elements);
            if (name is "python" or "python3" or "py" or "node" or "ruby" or "perl" or "php" or "deno" or "bun")
                return args.Length == 1 && args[0] is "--version" or "-v" or "-V" or "--help" ? null : new(Execution, keyword);
            if (name is "npm" or "yarn" or "pnpm" or "cargo" or "dotnet" or "nuget")
                return args.FirstOrDefault(arg => arg is "publish" or "push" or "upload" or "login" or "deploy") is { } action
                    ? new(Network, keyword + " " + action) : null;
            if (name == "new-object" && args.Any(a => Regex.IsMatch(a, @"(?i)^(?:system\.)?(?:net\.|io\.|diagnostics\.process)|^-comobject$")))
                return new(Execution, keyword);
            if (name is "write-output" or "write-host" or "echo" or "write-verbose" or "write-warning") return null;

            bool copy = name is "copy-item" or "copy" or "cp" or "cpi";
            bool rename = name is "rename-item" or "ren" or "rni";
            bool write = name is "set-content" or "add-content" or "ac" or "out-file" or
                "new-item" or "ni" or "set-item" or "si" or "set-itemproperty" or "sp" or "new-itemproperty" or
                "tee-object" or "tee" or "compress-archive" or "expand-archive" || copy || rename ||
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
                        if (target == null) return new(Dynamic, parameter.Text);
                        if (PathRisk(target) is { } targetRisk) return targetRisk;
                        if (writesHere && !LocalWrite(target, root)) return new(Write, keyword + " -" + parameter.Name!);
                        if (destination) destinationSeen = true;
                        else pathSeen = true;
                    }
                    else if (key is "value" or "encoding" or "filter" or "algorithm" or "pattern" or "name" or "itemtype")
                    {
                        if (key == "pattern") patternSeen = true;
                        PowerShellNode? value = parameter.Argument ?? (++i < elements.Length ? elements[i] : null);
                        if (key == "name" && write && (value == null || !LocalWrite(value, root))) return new(Write, keyword + " -Name");
                        if (key == "itemtype" && (value == null || Value(value).ToLowerInvariant() is not ("file" or "directory")))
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
                    if (write && !copy && !LocalWrite(elements[i], root)) return new(Write, keyword);
                    pathSeen = true;
                }
                else if (copy || rename || name is "compress-archive" or "expand-archive")
                {
                    if (destinationSeen || !LocalWrite(elements[i], root)) return new(Write, keyword);
                    destinationSeen = true;
                }
            }
            return write && !pathSeen ? new(Write, keyword) : null;
        }

        private static PowerShellRisk? PathRisk(PowerShellNode element)
        {
            string path = Value(element);
            if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
                return At(Network, path[..2], element);
            string? matched = path.Split(['/', '\\', ':', ','], StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(part => AgentPowerShellSafety.SensitiveNames.Any(glob => FileSystemName.MatchesSimpleExpression(glob, part)));
            return matched == null ? null : At(SensitiveData, matched, element);
        }

        private static PowerShellRisk? DangerousGit(string[] args, PowerShellNode[] elements)
        {
            int index = 0;
            while (index < args.Length && args[index] is "--no-pager" or "--no-optional-locks" or "--literal-pathspecs") index++;
            if (index == args.Length) return null;
            string verb = args[index++];
            string keyword = "git " + verb.Split('=')[0];
            var options = args.Skip(index).TakeWhile(a => a != "--").ToArray();
            if (verb.StartsWith('-') || verb.StartsWith('$')) return new(Dynamic, keyword);
            if (verb == "remote") return options.Any(a => a is not ("-v" or "--verbose")) ? new(Git, keyword) : null;
            if (verb is "push" or "pull" or "fetch" or "clone" or "send-email" or "submodule")
            {
                string? force = options.FirstOrDefault(a => a is "-f" or "--force" or "--force-with-lease");
                return new(Network, force == null ? keyword : keyword + " " + force);
            }
            if (verb is "rm" or "mv" or "restore" or "checkout" or "switch" or "rebase" or "revert" or "merge" or
                "cherry-pick" or "gc" or "prune" or "filter-branch" or "update-ref" or "worktree") return new(Git, keyword);
            if (verb == "clean")
            {
                if (options.Any(a => a == "--dry-run" || Regex.IsMatch(a, @"^-[fdxXqi]*n[fdxXqi]*$"))) return null;
                return new(Delete, string.Join(" ", options.Where(a => Regex.IsMatch(a, @"^-[fdxXqi]+$")).Prepend(keyword)));
            }
            if (verb == "reset")
                return options.FirstOrDefault(a => a is "--hard" or "--merge" or "--keep") is { } reset
                    ? new(Git, keyword + " " + reset) : null;
            if (verb == "stash") return options.Any(a => a is "list" or "show") ? null : new(Git, keyword);
            if (verb is "branch" or "tag" && options.FirstOrDefault(a => a is "-d" or "-D" or "-f" or "--delete" or "--force") is { } flag)
                return new(Git, keyword + " " + flag);
            if (verb == "config") return options.Any(a => a is "--get" or "--list" or "-l" or "get" or "list") ? null : new(Git, keyword);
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

        internal static async Task<string> NormalizeTextWritesAsync(string command, CancellationToken cancellationToken)
        {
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
