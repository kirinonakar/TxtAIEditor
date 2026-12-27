using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TxtAIEditor.Controls
{
    // Only scripts with a complete, bounded read plan can reuse a session folder grant.
    internal sealed record AgentPowerShellListing(string Folder, string Script, string[] Directories)
    {
        internal static async Task<AgentPowerShellListing?> TryCreateAsync(
            string command, string workspace, CancellationToken cancellationToken)
        {
            if (command.Length > 12000 || !Regex.IsMatch(command,
                @"(?i)\b(Get-ChildItem|Get-Content|Get-Item|Get-FileHash|Test-Path|Select-String|Import-Csv|gci|gc|ls|dir|cat|gi|sls|ReadAllText|ReadAllLines|ReadAllBytes)\b"))
                return null;

            var nodes = await AgentPowerShellParser.ParseAsync(command, cancellationToken, tree: true).ConfigureAwait(false);
            if (nodes == null || nodes.Length is 0 or > 2048 || nodes[0].Kind != "ScriptBlockAst") return null;
            try
            {
                var children = Enumerable.Range(1, nodes.Length - 1).ToLookup(i => nodes[i].Parent);
                for (int i = nodes.Length - 1; i >= 0; i--)
                {
                    if (i != 0 && (nodes[i].Parent < 0 || nodes[i].Parent >= i)) return null;
                    nodes[i] = nodes[i] with { Elements = children[i].Select(j => nodes[j]).ToArray() };
                }
                return new Analysis(workspace).Build(nodes[0], command);
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
            {
                return null;
            }
        }

        internal void VerifyPaths()
        {
            AgentWorkspaceFileResolver.VerifyPhysicalPath(Folder);
            foreach (string path in Directories) AgentWorkspaceFileResolver.VerifyPhysicalPath(path);
        }

        // Shared by folder reports and session approval. Argument expressions still need
        // validation by the caller, since a formatting argument can contain executable code.
        internal static bool IsOutputStage(string name) => name is
            "select-object" or "select" or "sort-object" or "sort" or "measure-object" or "measure" or
            "group-object" or "group" or "format-table" or "ft" or "format-list" or "fl" or
            "write-output" or "echo" or "write-host" or "out-string" or "convertto-json" or
            "convertto-csv" or "out-null";

        internal static bool IsOutputOption(string? name) => name?.ToLowerInvariant() is
            "first" or "last" or "skip" or "unique" or "property" or "expandproperty" or
            "descending" or "ascending" or "stable" or "casesensitive" or "autosize" or "wrap" or
            "hidetableheaders" or "line" or "word" or "character" or "sum" or "minimum" or
            "maximum" or "average" or "count" or "depth" or "compress" or "notypeinformation" or
            "width" or "stream" or "nonewline" or "separator" or "eq" or "ne" or "gt" or "ge" or
            "lt" or "le" or "match" or "notmatch" or "like" or "notlike";

        internal static bool IsLocalBinding(PowerShellNode variable) =>
            variable is { Kind: "VariableExpressionAst", Splatted: false, Name: { } name } &&
            Regex.IsMatch(name, @"\A[A-Za-z][A-Za-z0-9_]*\z") &&
            !name.StartsWith("PS", StringComparison.OrdinalIgnoreCase) &&
            !name.EndsWith("Preference", StringComparison.OrdinalIgnoreCase);

        private sealed class Analysis(string workspace)
        {
            // Literal paths and filesystem items have distinct origins. Text read from
            // a file or produced by a formatter never becomes a trusted input path.
            private readonly record struct Value(string? Literal = null, string? Items = null, bool FullName = false,
                string[]? Children = null);
            private readonly Dictionary<string, Value> _variables = new(StringComparer.OrdinalIgnoreCase);
            private readonly HashSet<string> _bases = new(StringComparer.Ordinal);
            private readonly HashSet<string> _folders = new(StringComparer.Ordinal);
            private readonly HashSet<string> _paths = new(StringComparer.Ordinal);
            private readonly List<(int Start, int Length, string Replacement)> _edits = new();
            private bool _guard;
            private int _depth;

            private static void Require(bool condition)
            {
                if (!condition) throw new NotSupportedException();
            }

            internal AgentPowerShellListing? Build(PowerShellNode script, string command)
            {
                Visit(script);
                if (_edits.Count == 0 || _folders.Count == 0) return null;
                // Never widen unrelated reads to their drive or user profile. Only a
                // directory actually read or explicitly bound by the script is eligible.
                var folder = _folders.Concat(_bases).OrderByDescending(p => p.Length).FirstOrDefault(candidate =>
                    _folders.All(path => AgentWorkspaceFileResolver.IsInsidePhysicalRoot(candidate, path)));
                if (folder == null || Path.GetPathRoot(folder) == folder ||
                    AgentWorkspaceFileResolver.IsInsidePhysicalRoot(workspace, folder) ||
                    AgentWorkspaceFileResolver.IsInsidePhysicalRoot(folder, workspace) || !Directory.Exists(folder)) return null;

                var result = new StringBuilder(command);
                int boundary = command.Length;
                foreach (var edit in _edits.OrderByDescending(e => e.Start))
                {
                    Require(edit.Start >= 0 && edit.Start + edit.Length <= boundary);
                    result.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.Replacement);
                    boundary = edit.Start;
                }
                if (_guard)
                {
                    var exclusions = string.Join(" -or ", AgentPowerShellSafety.SensitiveNames.Select(s => "$part -like " + Quote(s)));
                    result.Insert(0, Guard.Replace("__sensitive__", exclusions) + "\n");
                }
                Require(result.Length <= 11000);
                return new(folder, result.ToString(), _paths.ToArray());
            }

            private Value Visit(PowerShellNode node, Value input = default)
            {
                Require(++_depth <= 64);
                var args = node.Elements;
                Value result = default;
                switch (node.Kind)
                {
                    case "ScriptBlockAst":
                    case "NamedBlockAst":
                    case "StatementBlockAst":
                    case "ScriptBlockExpressionAst":
                    case "SubExpressionAst":
                    case "ArrayExpressionAst":
                    case "CommandExpressionAst":
                    case "ParenExpressionAst":
                        foreach (var child in args) result = Visit(child);
                        if (args.Length != 1) result = default;
                        break;
                    case "PipelineAst":
                        Require(!node.Text.TrimEnd().EndsWith('&'));
                        foreach (var stage in args) result = Visit(stage, result);
                        break;
                    case "AssignmentStatementAst":
                        Require(node.Operator == "Equals" && args.Length == 2);
                        Value assigned = Visit(args[1]);
                        Bind(args[0], assigned);
                        if (assigned.Literal is { } path && Path.IsPathFullyQualified(path) && !path.StartsWith('\\'))
                            _bases.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
                        break;
                    case "ForEachStatementAst":
                        Require(args.Length == 3);
                        Value collection = Visit(args[1]);
                        Bind(args[0], collection);
                        VisitBlock(args[2]);
                        _variables.Remove(args[0].Name!);
                        break;
                    case "IfStatementAst":
                        foreach (var part in args) VisitBlock(part);
                        break;
                    case "CommandAst":
                        result = Command(node, input);
                        break;
                    case "VariableExpressionAst":
                        Require(!node.Splatted && node.Name != null);
                        if (node.Name!.ToLowerInvariant() is "env:userprofile" or "env:localappdata" or
                            "env:appdata" or "env:programdata" or "env:programfiles" or "env:temp" or "env:tmp")
                            result = new(Environment.GetEnvironmentVariable(node.Name[4..]));
                        else if (node.Name.ToLowerInvariant() is not ("true" or "false" or "null"))
                            Require(_variables.TryGetValue(node.Name, out result));
                        break;
                    case "StringConstantExpressionAst":
                        result = new(node.Name);
                        break;
                    case "ExpandableStringExpressionAst":
                        result = Expand(node);
                        break;
                    case "MemberExpressionAst":
                        Require(args.Length == 2 && args[1].Kind == "StringConstantExpressionAst");
                        Value receiver = Visit(args[0]);
                        if (args[1].Name!.Equals("FullName", StringComparison.OrdinalIgnoreCase) && receiver.Items != null)
                            result = receiver with { FullName = true };
                        break;
                    case "InvokeMemberExpressionAst":
                        result = Method(node);
                        break;
                    case "BinaryExpressionAst":
                        Require(args.Length == 2);
                        Value left = Visit(args[0]), right = Visit(args[1]);
                        if (node.Operator == "Plus" && left.Literal != null && right.Literal != null)
                            result = new(left.Literal + right.Literal);
                        break;
                    case "ArrayLiteralAst":
                        var values = args.Select(a => Visit(a).Literal).ToArray();
                        if (values.All(v => !string.IsNullOrEmpty(v)))
                            result = new(Children: values.Select(v => v!).ToArray());
                        break;
                    case "IndexExpressionAst":
                    case "HashtableAst":
                        foreach (var child in args) Visit(child);
                        break;
                    case "UnaryExpressionAst":
                        Require(!node.Text.Contains("++") && !node.Text.Contains("--"));
                        foreach (var child in args) Visit(child);
                        break;
                    case "ConstantExpressionAst":
                        break;
                    default:
                        // Includes redirections, declarations and
                        // unsupported syntax. Unknown constructs never inherit permission.
                        throw new NotSupportedException();
                }
                _depth--;
                return result;
            }

            // A branch or loop can execute zero times. Values assigned in it must not
            // be treated as unconditional paths in the following statements.
            private Value VisitBlock(PowerShellNode block)
            {
                var before = new Dictionary<string, Value>(_variables, StringComparer.OrdinalIgnoreCase);
                var result = Visit(block);
                foreach (var (key, value) in _variables.ToArray())
                    if (!before.TryGetValue(key, out var previous) || previous != value) _variables.Remove(key);
                return result;
            }

            private Value Method(PowerShellNode node)
            {
                var args = node.Elements;
                Require(args.Length >= 2 && args[1].Kind == "StringConstantExpressionAst");
                string method = args[1].Name!.ToLowerInvariant();
                if (args[0].Kind != "TypeExpressionAst")
                {
                    Require(method is "trim" or "split" or "substring" or "contains" or "startswith" or
                        "endswith" or "tolower" or "toupper" or "tostring" or "indexof");
                    foreach (var part in args) Visit(part);
                    return default;
                }
                string type = args[0].Text.ToLowerInvariant();
                if (type is "[math]" or "[system.math]" && method is "round" or "floor" or "ceiling" or "min" or "max")
                {
                    foreach (var part in args.Skip(2)) Visit(part);
                    return default;
                }
                if (type is "[io.path]" or "[system.io.path]" && method == "combine")
                {
                    Require(args.Length >= 4);
                    string path = Visit(args[2]).Literal ?? throw new NotSupportedException();
                    foreach (var child in args.Skip(3))
                    {
                        string value = Visit(child).Literal ?? throw new NotSupportedException();
                        Require(Relative(value));
                        path = Path.Combine(path, value);
                    }
                    return new(path);
                }
                Require(type is "[io.file]" or "[system.io.file]" &&
                    method is "readalltext" or "readalllines" or "readallbytes" && args.Length == 3);
                string literal = Visit(args[2]).Literal ?? throw new NotSupportedException();
                string full = Pin(literal, false);
                _edits.Add((node.Start, node.Text.Length, "[System.IO.File]::" + method + "(" + Quote(full) + ")"));
                return default;
            }

            private void Bind(PowerShellNode variable, Value value)
            {
                Require(IsLocalBinding(variable));
                _variables[variable.Name!] = value;
            }

            private Value Expand(PowerShellNode node)
            {
                bool literal = node.Text.StartsWith('"') && node.Text.EndsWith('"') && !node.Text.Contains('`');
                var text = new StringBuilder();
                int offset = 1;
                foreach (var child in node.Elements)
                {
                    Value part = Visit(child);
                    literal &= part.Literal != null && child.Kind == "VariableExpressionAst";
                    if (!literal) continue;
                    int start = child.Start - node.Start;
                    text.Append(node.Text, offset, start - offset).Append(part.Literal);
                    offset = start + child.Text.Length;
                }
                return literal ? new(text.Append(node.Text, offset, node.Text.Length - offset - 1).ToString()) : default;
            }

            private Value Command(PowerShellNode call, Value input)
            {
                Require(call.Operator == "Unknown" && call.Name != null && call.Elements.Length != 0);
                string name = call.Name!.ToLowerInvariant();
                var args = call.Elements.Skip(1).ToArray();
                switch (name)
                {
                    case "join-path":
                        return Join(args);
                    case "get-childitem": case "gci": case "ls": case "dir":
                    case "get-item": case "gi": case "get-content": case "gc": case "cat":
                    case "get-filehash": case "test-path": case "select-string": case "sls": case "import-csv":
                        return Read(call, name, args, input);
                    case "foreach-object": case "%": case "where-object": case "?":
                        if (args is [{ Kind: "ScriptBlockExpressionAst" } block])
                        {
                            bool hadPrevious = _variables.TryGetValue("_", out var previous);
                            _variables["_"] = input;
                            Value output = VisitBlock(block);
                            if (hadPrevious) _variables["_"] = previous;
                            else _variables.Remove("_");
                            return name is "where-object" or "?" ? input : output;
                        }
                        Require(name is "where-object" or "?");
                        break;
                    case var _ when IsOutputStage(name):
                        break;
                    default:
                        throw new NotSupportedException();
                }

                foreach (var arg in args)
                {
                    if (arg.Kind == "CommandParameterAst")
                    {
                        Require(arg.Elements.Length == 0 && IsOutputOption(arg.Name));
                    }
                    else Visit(arg);
                }
                if (name is "sort-object" or "sort" or "where-object" or "?") return input;
                if (name is "select-object" or "select" && input.Items != null)
                {
                    if (args.All(a => a.Kind is "ConstantExpressionAst" or "CommandParameterAst")) return input;
                    if (args is [{ Name: { } flag }, { Name: { } property }] &&
                        flag.Equals("ExpandProperty", StringComparison.OrdinalIgnoreCase) &&
                        property.Equals("FullName", StringComparison.OrdinalIgnoreCase)) return input with { FullName = true };
                }
                return default;
            }

            private Value Join(PowerShellNode[] args)
            {
                string? parent = null, child = null;
                string[]? children = null;
                for (int i = 0; i < args.Length; i++)
                {
                    string? key = null;
                    if (args[i].Kind == "CommandParameterAst")
                    {
                        key = args[i].Name!.ToLowerInvariant();
                        Require(args[i].Elements.Length == 0 && key is "path" or "childpath" && ++i < args.Length);
                    }
                    var part = Visit(args[i]);
                    if (key == "path" || key == null && parent == null)
                    {
                        Require(parent == null && part.Literal != null);
                        parent = part.Literal;
                    }
                    else
                    {
                        Require(child == null && children == null);
                        child = part.Literal;
                        children = part.Children;
                    }
                }
                Require(parent != null && Path.IsPathFullyQualified(parent) && !parent.StartsWith('\\') && !parent.StartsWith('/'));
                if (children != null)
                {
                    Require(children.Length > 0 && children.All(Relative));
                    foreach (string leaf in children) Pin(Path.Combine(parent!, leaf), false);
                    return new(Items: Pin(parent!, true), FullName: true);
                }
                Require(child != null && Relative(child));
                return new(Path.Combine(parent!, child!));
            }

            private static bool Relative(string value) => !string.IsNullOrWhiteSpace(value) &&
                !Path.IsPathRooted(value) && !value.Contains(':') && !value.Split(['/', '\\']).Contains("..");

            private string Pin(string literal, bool list)
            {
                Require(!string.IsNullOrWhiteSpace(literal) && !literal.StartsWith('\\') && !literal.StartsWith("//"));
                string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(literal, workspace));
                string drive = Path.GetPathRoot(full) ?? throw new NotSupportedException();
                Require(!AgentWorkspaceFileResolver.IsInsidePhysicalRoot(workspace, full) &&
                    AgentPowerShellSafety.IsLocalWorkspacePath(drive, full, allowMissing: true));
                _folders.Add(FolderOf(full, list));
                _paths.Add(full);
                return full;
            }

            private static string FolderOf(string full, bool list) =>
                Directory.Exists(full) || list && !File.Exists(full) ? full :
                    Path.GetDirectoryName(full) ?? throw new NotSupportedException();

            private static string Quote(string value)
            {
                Require(value.IndexOfAny(['\0', '\r', '\n', '\u2018', '\u2019', '\u201a', '\u201b']) < 0);
                return "'" + value.Replace("'", "''") + "'";
            }

            private Value Read(PowerShellNode call, string name, PowerShellNode[] args, Value input)
            {
                string verb = name switch
                {
                    "gci" or "ls" or "dir" => "get-childitem", "gc" or "cat" => "get-content",
                    "gi" => "get-item", "sls" => "select-string", _ => name
                };
                bool list = verb == "get-childitem", search = verb == "select-string";
                var options = new StringBuilder();
                PowerShellNode? path = null;
                bool pattern = false, filter = false, names = false;
                for (int i = 0; i < args.Length; i++)
                {
                    var arg = args[i];
                    if (arg.Kind != "CommandParameterAst")
                    {
                        if (search && !pattern)
                        {
                            options.Append(" -Pattern ").Append(Quote(Visit(arg).Literal ?? throw new NotSupportedException()));
                            pattern = true;
                        }
                        else
                        {
                            Require(path == null);
                            path = arg;
                        }
                        continue;
                    }

                    string key = arg.Name!.ToLowerInvariant();
                    Require(arg.Elements.Length == 0);
                    if (key is "literalpath" or "path")
                    {
                        Require(path == null && ++i < args.Length);
                        path = args[i];
                        continue;
                    }
                    options.Append(" -").Append(key);
                    if (key is "file" or "directory" or "force" or "name" && list)
                    {
                        names |= key == "name";
                        continue;
                    }
                    if (key == "raw" && verb == "get-content" ||
                        search && key is "simplematch" or "casesensitive" or "allmatches" or "list" or "quiet" or "notmatch") continue;
                    Require(++i < args.Length);
                    var value = args[i];
                    string text = value.Kind == "ConstantExpressionAst" ? value.Text :
                        Visit(value).Literal ?? throw new NotSupportedException();
                    switch (key)
                    {
                        case "filter" when list && !filter && AgentPowerShellSafety.IsFileFilter(text):
                            filter = true;
                            break;
                        case "pattern" when search && !pattern:
                            pattern = true;
                            break;
                        case "erroraction" when text.ToLowerInvariant() is "silentlycontinue" or "stop" or "ignore" or "continue":
                        case "encoding" when text.ToLowerInvariant() is "utf8" or "utf8bom" or "utf8nobom" or "ascii" or "unicode" or "utf32":
                        case "totalcount" or "first" or "tail" when verb == "get-content" && uint.TryParse(text, out _):
                        case "algorithm" when verb == "get-filehash" && text.ToLowerInvariant() is "sha256" or "sha384" or "sha512" or "sha1" or "md5":
                        case "pathtype" when verb == "test-path" && text.ToLowerInvariant() is "leaf" or "container" or "any":
                            break;
                        default:
                            throw new NotSupportedException();
                    }
                    options.Append(' ').Append(Quote(text));
                }
                Require(!search || pattern);
                Value source = path == null ? input : Visit(path);
                string operand;
                string scope;
                if (source.Literal is { } literal)
                {
                    Require(!string.IsNullOrWhiteSpace(literal) && !literal.StartsWith('\\') && !literal.StartsWith("//"));
                    string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(literal, workspace));
                    if (list && !filter && full.IndexOfAny(['*', '?']) >= 0)
                    {
                        string leaf = Path.GetFileName(full);
                        Require(AgentPowerShellSafety.IsFileFilter(leaf));
                        options.Append(" -Filter ").Append(Quote(leaf));
                        full = Path.GetDirectoryName(full) ?? throw new NotSupportedException();
                    }
                    Pin(full, list);
                    scope = FolderOf(full, list);
                    operand = Quote(full);
                }
                else
                {
                    scope = source.Items ?? throw new NotSupportedException();
                    Require(path == null || path.Kind is "VariableExpressionAst" or "MemberExpressionAst" or "ParenExpressionAst");
                    string variable = path?.Text ?? "$_";
                    if (!source.FullName) variable += ".FullName";
                    operand = "(Resolve-AgentReadPath " + Quote(scope) + " (" + variable + "))";
                    _guard = true;
                }

                string replacement = verb + " -LiteralPath " + operand + options;
                if (path == null) replacement = "ForEach-Object { " + replacement + " }";
                _edits.Add((call.Start, call.Text.Length, replacement));
                return (list && !names || verb == "get-item") ? new(Items: scope) : default;
            }
        }

        // A pipeline item may have changed since the prompt. Check containment and
        // each component before a second read, even if the item is a junction.
        private const string Guard = """
            function Resolve-AgentReadPath([string]$basePath, [string]$candidate) {
                $prefix = $basePath.TrimEnd('\') + '\'
                $full = [IO.Path]::GetFullPath($candidate)
                if (!$full.StartsWith($prefix, [StringComparison]::Ordinal)) { throw 'Invalid read scope' }
                $current = $basePath
                foreach ($part in $full.Substring($prefix.Length).Split('\')) {
                    if (!$part -or $part.Contains(':') -or __sensitive__) { throw 'Invalid read path' }
                    $current = [IO.Path]::Combine($current, $part)
                    if ([IO.File]::GetAttributes($current) -band ([IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::Offline -bor [IO.FileAttributes]::Device)) { throw 'Linked path' }
                }
                $full
            }
            """;

    }
}
