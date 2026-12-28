using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;

namespace TxtAIEditor.Controls
{
    // Optional fast path for a machine-wide PowerShell 7 installation. Do not probe the
    // workspace, user modules or PATH for assemblies loaded into the editor process.
    internal static class InstalledPowerShellParser
    {
        private sealed record ParserApi(MethodInfo ParseInput, PropertyInfo Text, PropertyInfo Start);
        private static readonly Lazy<ParserApi?> Api = new(FindParser);
        private static int _incompatible;

        private static ParserApi? FindParser()
        {
            string directory = AgentPowerShellParser.PowerShell7;
            string path = Path.Combine(directory, "System.Management.Automation.dll");
            if (!Path.IsPathFullyQualified(path) || !File.Exists(path) ||
                !File.Exists(Path.Combine(directory, "pwsh.exe"))) return null;

            var context = new AssemblyLoadContext("PowerShell syntax");
            context.Resolving += (loader, name) =>
            {
                if (string.IsNullOrEmpty(name.Name) || Path.GetFileName(name.Name) != name.Name) return null;
                string file = Path.Combine(directory, name.Name + ".dll");
                return File.Exists(file) ? loader.LoadFromAssemblyPath(file) : null;
            };
            var assembly = context.LoadFromAssemblyPath(path);
            var parser = assembly.GetType("System.Management.Automation.Language.Parser", true)!;
            var parse = parser.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Single(m => m.Name == "ParseInput" && m.GetParameters().Length == 3);
            // The concrete extent class is internal. Access it through its public interface.
            var extent = assembly.GetType("System.Management.Automation.Language.IScriptExtent", true)!;
            return new(parse, extent.GetProperty("Text")!, extent.GetProperty("StartOffset")!);
        }

        // False means the installed API is unavailable. A syntax error is a completed
        // parse with a null result and must still require manual approval.
        internal static bool TryParse(string command, out PowerShellNode[]? nodes, bool tree)
        {
            nodes = null;
            if (Volatile.Read(ref _incompatible) != 0) return false;
            try
            {
                if (Api.Value is not { } api) return false;
                object?[] args = [command, null, null];
                object script = api.ParseInput.Invoke(null, args)!;
                if (((Array)args[2]!).Length != 0) return true;
                if (tree)
                {
                    if (Read(script, "ScriptRequirements") == null) nodes = ProjectTree(script);
                    return true;
                }
                var result = new List<PowerShellNode>();
                if (Read(script, "ScriptRequirements") != null)
                {
                    foreach (object token in (Array)args[1]!)
                        if (Read(token, "Kind").ToString() == "Comment" &&
                            ((string)Read(token, "Text")).StartsWith("#requires", StringComparison.OrdinalIgnoreCase))
                            result.Add(Project(token) with { Kind = "Token" });
                }
                Func<object, bool> include = node => node.GetType().Name is "CommandAst" or "FileRedirectionAst" or
                    "InvokeMemberExpressionAst" or "VariableExpressionAst" or "UsingStatementAst" or
                    "FunctionDefinitionAst" or "TypeDefinitionAst" or "AssignmentStatementAst";
                var matches = (IEnumerable)script.GetType().GetMethod("FindAll")!.Invoke(script, [include, true])!;
                foreach (object node in matches) result.Add(Project(node));
                nodes = result.ToArray();
                return true;
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("Using the standalone PowerShell parser ({0}).", ex.GetType().Name);
                Interlocked.Exchange(ref _incompatible, 1);
                return false;
            }
        }

        // Preserve parent links for scope and pipeline analysis, without recursively
        // serializing nested scripts or duplicating the risk scanner's projections.
        private static PowerShellNode[] ProjectTree(object script)
        {
            var result = new List<PowerShellNode>();
            var indices = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
            Func<object, bool> all = _ => true;
            foreach (object ast in (IEnumerable)script.GetType().GetMethod("FindAll")!.Invoke(script, [all, true])!)
            {
                var node = ProjectExtent(ast);
                object? parent = Read(ast, "Parent");
                indices.Add(ast, result.Count);
                node = node with { Parent = parent == null ? -1 : indices[parent] };
                result.Add(node.Kind switch
                {
                    "CommandAst" => node with
                    {
                        Name = (string?)ast.GetType().GetMethod("GetCommandName")!.Invoke(ast, null),
                        Operator = Read(ast, "InvocationOperator").ToString()
                    },
                    "CommandParameterAst" => node with { Name = (string)Read(ast, "ParameterName") },
                    "VariableExpressionAst" or "StringConstantExpressionAst" => Project(ast) with { Parent = node.Parent },
                    "AssignmentStatementAst" or "BinaryExpressionAst" => node with { Operator = Read(ast, "Operator").ToString() },
                    "UnaryExpressionAst" => node with { Operator = Read(ast, "TokenKind").ToString() },
                    _ => node
                });
            }
            return result.ToArray();
        }

        private static object Read(object source, string property) =>
            source.GetType().GetProperty(property)!.GetValue(source)!;

        private static PowerShellNode ProjectExtent(object ast)
        {
            object extent = Read(ast, "Extent");
            var api = Api.Value!;
            return new PowerShellNode
            {
                Kind = ast.GetType().Name,
                Text = (string)api.Text.GetValue(extent)!,
                Start = (int)api.Start.GetValue(extent)!
            };
        }

        private static PowerShellNode Project(object ast)
        {
            var node = ProjectExtent(ast);
            return node.Kind switch
            {
                "CommandAst" => node with
                {
                    Name = (string?)ast.GetType().GetMethod("GetCommandName")!.Invoke(ast, null),
                    Operator = Read(ast, "InvocationOperator").ToString(),
                    Elements = ((IEnumerable)Read(ast, "CommandElements")).Cast<object>().Select(Project).ToArray()
                },
                "CommandParameterAst" => node with
                {
                    Name = (string)Read(ast, "ParameterName"),
                    Argument = Read(ast, "Argument") is { } argument ? Project(argument) : null
                },
                // StringConstantExpressionAst hides the object-valued base property.
                "ArrayLiteralAst" => node with
                {
                    Elements = ((IEnumerable)Read(ast, "Elements")).Cast<object>()
                        .Select(e => e.GetType().Name == "StringConstantExpressionAst" ? Project(e) : ProjectExtent(e)).ToArray()
                },
                "StringConstantExpressionAst" => node with
                {
                    Name = (string)ast.GetType().GetProperty("Value", typeof(string))!.GetValue(ast)!
                },
                "FileRedirectionAst" => node with
                {
                    Operator = (bool)Read(ast, "Append") ? ">>" : ">",
                    Argument = Project(Read(ast, "Location"))
                },
                "VariableExpressionAst" => node with
                {
                    Name = (string)Read(Read(ast, "VariablePath"), "UserPath"),
                    IsVariable = (bool)Read(Read(ast, "VariablePath"), "IsVariable"),
                    Splatted = (bool)Read(ast, "Splatted")
                },
                "UsingStatementAst" => node with { Name = Read(ast, "UsingStatementKind").ToString() },
                "AssignmentStatementAst" => ProjectAssignment(ast, node),
                "InvokeMemberExpressionAst" => ProjectInvocation(ast, node),
                _ => node
            };
        }

        private static PowerShellNode ProjectAssignment(object ast, PowerShellNode node)
        {
            object left = Read(ast, "Left");
            if (left.GetType().Name != "VariableExpressionAst") return node;
            node = node with { Name = (string)Read(Read(left, "VariablePath"), "UserPath") };
            object parent = Read(ast, "Parent");
            object right = Read(ast, "Right");
            if (Read(ast, "Operator").ToString() == "Equals" && parent.GetType().Name == "NamedBlockAst" &&
                Read(Read(parent, "Parent"), "Parent") == null && right.GetType().Name == "CommandExpressionAst" &&
                Read(right, "Expression") is { } call && call.GetType().Name == "InvokeMemberExpressionAst")
                return node with { AssignedCall = ProjectExtent(call).Start };
            return node;
        }

        private static PowerShellNode ProjectInvocation(object ast, PowerShellNode node)
        {
            object receiver = Read(ast, "Expression");
            var args = Read(ast, "Arguments") as IEnumerable;
            return node with
            {
                Static = (bool)Read(ast, "Static"), Argument = Project(Read(ast, "Member")),
                Name = receiver.GetType().Name == "TypeExpressionAst"
                    ? (string)Read(Read(receiver, "TypeName"), "FullName") : null,
                Receiver = receiver.GetType().Name == "VariableExpressionAst"
                    ? (string)Read(Read(receiver, "VariablePath"), "UserPath") : null,
                // Nested calls are visited by FindAll. Only literal arguments need their decoded value here.
                Elements = args?.Cast<object>().Select(a => a.GetType().Name == "StringConstantExpressionAst"
                    ? Project(a) : ProjectExtent(a)).ToArray() ?? []
            };
        }
    }
}
