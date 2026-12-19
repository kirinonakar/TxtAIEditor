using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace TxtAIEditor.Controls
{
    // A single-root directory report, not a general PowerShell interpreter. Every
    // statement must be recognized. Only the generated, literal-path listing runs
    // under a folder grant; unrecognized scripts retain normal command approval.
    internal sealed record AgentPowerShellListing(string Folder, string Script, string[] Directories)
    {
        private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        private const string Variable = @"\$[a-zA-Z][a-zA-Z0-9_]*";
        private const string Literal = """(?:"(?<value>[\p{L}\p{M}0-9_. /:\\-]+)"|'(?<value>[\p{L}\p{M}0-9_. /:\\-]+)')""";
        private const string Join = @"Join-Path\s+(?:-Path\s+)?";
        private const string Child = @"\s+(?:-ChildPath\s+)?";
        private const string List = @"(?:Get-ChildItem|gci|ls|dir)\s+(?:-(?:Literal)?Path\s+)?";
        private const string Flags = @"(?<flags>(?:\s+-(?:File|Directory|Force|ErrorAction\s+SilentlyContinue))*)";
        private static readonly Regex Init = new(
            $@"\A(?<root>{Variable})\s*=\s*(?:{Join}(?<profile>\$env:USERPROFILE){Child})?{Literal}\z", Options);
        private static readonly Regex Direct = new(
            $@"\A{List}\(\s*{Join}\$env:USERPROFILE{Child}{Literal}\s*\)(?<suffix>.*)\z", Options);
        private static readonly Regex Listing = new(
            $@"\A{List}(?:(?<base>{Variable})|\(\s*{Join}(?<base>{Variable}){Child}{Literal}\s*\)){Flags}" +
            @"(?:\s*\|\s*(?:(?<loop>ForEach-Object\s*\{)|(?<select>Select-Object\s+(?:-Property\s+)?(?:Name|FullName|Length|LastWriteTime)(?:\s*,\s*(?:Name|FullName|Length|LastWriteTime))*)))?\z", Options);
        private static readonly Regex BindItem = new($@"\A(?<var>{Variable})\s*=\s*\$_\z", Options);
        private static readonly Regex Children = new(
            $@"\A(?<var>{Variable})\s*=\s*{List}(?<item>{Variable}|\$_)\.FullName{Flags}\z", Options);
        private static readonly Regex Summary = new(
            """\A(?<format>"[\p{L}0-9 .:{}_-]*"|'[\p{L}0-9 .:{}_-]*')\s+-f\s+""" +
            $@"(?<item>{Variable}|\$_)\.Name\s*,\s*(?<items>{Variable})\.Count\z", Options);
        private static readonly Regex Names = new(
            $@"\A(?<items>{Variable})\s*\|\s*(?:Select-Object\s+-First\s+(?<count>[0-9]{{1,6}})\s*\|\s*)?" +
            """ForEach-Object\s*\{\s*(?:(?<prefix>"[ ._-]*"|'[ ._-]*')\s*\+\s*)?\$_\.Name\s*\}\z""", Options);
        private static readonly Regex Header = new("""\A(?:"[\p{L}0-9 .:=_-]*"|'[\p{L}0-9 .:=_-]*')\z""", Options);

        internal static AgentPowerShellListing? TryCreate(string command, string workspace)
        {
            if (!command.Contains("ChildItem", StringComparison.OrdinalIgnoreCase) &&
                !Regex.IsMatch(command, @"(?i)\b(gci|ls|dir)\b")) return null;
            try
            {
                return Parse(command, workspace);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return null;
            }
        }

        private static AgentPowerShellListing? Parse(string command, string workspace)
        {
            string[] lines = command.Split(['\r', '\n', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return null;
            Match init = Init.Match(lines[0]);
            bool direct = !init.Success;
            if (direct)
            {
                init = Direct.Match(lines[0]);
                if (!init.Success) return null;
                lines[0] = "Get-ChildItem $listingRoot" + init.Groups["suffix"].Value;
            }
            string rootVar = direct ? "$listingRoot" : init.Groups["root"].Value;
            string path = init.Groups["value"].Value;
            if (direct || init.Groups["profile"].Success)
            {
                string? profile = Environment.GetEnvironmentVariable("USERPROFILE");
                if (string.IsNullOrEmpty(profile) || !Relative(path)) return null;
                path = Path.Combine(profile, path);
            }
            if (!Path.IsPathFullyQualified(path) || path.StartsWith('\\') || path.StartsWith('/') ||
                path.IndexOfAny(['\u2018', '\u2019', '\u201a', '\u201b']) >= 0) return null;
            string folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            string? drive = Path.GetPathRoot(folder);
            if (drive == null || drive == folder || AgentWorkspaceFileResolver.IsInsidePhysicalRoot(workspace, folder) ||
                !AgentPowerShellSafety.IsLocalWorkspacePath(drive, folder) || !Directory.Exists(folder)) return null;

            var script = new StringBuilder();
            var directories = new HashSet<string>(StringComparer.Ordinal);
            bool loop = false;
            string? item = null, items = null;
            foreach (string line in lines.Skip(direct ? 0 : 1))
            {
                if (!loop)
                {
                    if (Header.IsMatch(line))
                    {
                        script.AppendLine(line);
                        continue;
                    }
                    if (direct && directories.Count != 0) return null;
                    Match list = Listing.Match(line);
                    if (!list.Success || !Same(rootVar, list.Groups["base"].Value)) return null;
                    string child = list.Groups["value"].Value;
                    if (child.Length > 0 && !Relative(child)) return null;
                    string target = Path.GetFullPath(Path.Combine(folder, child));
                    if (!AgentWorkspaceFileResolver.IsInsidePhysicalRoot(folder, target) ||
                        !AgentPowerShellSafety.IsLocalWorkspacePath(folder, target, allowMissing: true)) return null;
                    directories.Add(target);
                    script.Append("Get-ChildItem -LiteralPath '").Append(target.Replace("'", "''"))
                        .Append('\'').Append(list.Groups["flags"].Value);
                    if (list.Groups["select"].Success) script.Append(" | ").Append(list.Groups["select"].Value);
                    loop = list.Groups["loop"].Success;
                    if (loop)
                    {
                        item = "$_";
                        items = null;
                        script.Append(" | ForEach-Object {");
                        script.AppendLine().Append("$listingItem = $_");
                    }
                    script.AppendLine();
                }
                else if (line == "}")
                {
                    loop = false;
                    script.AppendLine("}");
                }
                else if (BindItem.Match(line) is { Success: true } bind)
                {
                    item = bind.Groups["var"].Value;
                    if (Same(item, rootVar) || Same(item, items)) return null;
                }
                else if (Children.Match(line) is { Success: true } children)
                {
                    if (!Same(item, children.Groups["item"].Value)) return null;
                    items = children.Groups["var"].Value;
                    if (Same(items, rootVar) || Same(items, item)) return null;
                    // A child returned by the first listing can be a junction or symlink.
                    // Never enumerate through it or interpret a filename as a wildcard.
                    script.AppendLine("if ($listingItem.Attributes -band [IO.FileAttributes]::ReparsePoint) { return }");
                    script.Append("$listingChildren = Get-ChildItem -LiteralPath $listingItem.FullName")
                        .AppendLine(children.Groups["flags"].Value);
                }
                else if (Summary.Match(line) is { Success: true } summary)
                {
                    if (!Same(item, summary.Groups["item"].Value) || !Same(items, summary.Groups["items"].Value)) return null;
                    script.Append(summary.Groups["format"].Value).AppendLine(" -f $listingItem.Name, $listingChildren.Count");
                }
                else if (Names.Match(line) is { Success: true } names)
                {
                    if (!Same(items, names.Groups["items"].Value)) return null;
                    script.Append("$listingChildren");
                    if (names.Groups["count"].Success) script.Append(" | Select-Object -First ").Append(names.Groups["count"].Value);
                    script.Append(" | ForEach-Object { ");
                    if (names.Groups["prefix"].Success) script.Append(names.Groups["prefix"].Value).Append(" + ");
                    script.AppendLine("$_.Name }");
                }
                else return null;
            }
            return loop || directories.Count == 0 ? null : new(folder, script.ToString(), directories.ToArray());
        }

        private static bool Same(string? left, string? right) =>
            string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

        private static bool Relative(string path) =>
            !Path.IsPathRooted(path) && !path.Contains(':') &&
            path.Split(['/', '\\']).All(part => part.Length > 0 && part.TrimEnd(' ', '.') == part);

        internal void VerifyPaths()
        {
            AgentWorkspaceFileResolver.VerifyPhysicalPath(Folder);
            foreach (string path in Directories) AgentWorkspaceFileResolver.VerifyPhysicalPath(path);
        }
    }
}
