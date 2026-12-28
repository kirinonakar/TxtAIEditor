using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Text.RegularExpressions;

namespace TxtAIEditor.Controls
{
    internal readonly record struct PowerShellApproval(bool Approved, AgentSafeNativeCommand? Native = null,
        string? ExternalReadPath = null, AgentPowerShellListing? Listing = null);
    internal enum PowerShellApprovalRoute { HighRisk, Safe, Review, Manual }

    internal static class AgentPowerShellSafety
    {
        internal static PowerShellApprovalRoute ChooseRoute(PowerShellRisk[] findings, string command, string root,
            bool approveSafe, bool review, out AgentSafeNativeCommand? native)
        {
            native = null;
            // A parse failure is inconclusive. The independent literal grammar can still
            // prove a command Safe, but can never override a confirmed high-risk action.
            if (Array.Exists(findings, risk => risk.Kind != PowerShellRiskKind.Parse))
                return PowerShellApprovalRoute.HighRisk;
            if (approveSafe && TryApprove(command, root, out native)) return PowerShellApprovalRoute.Safe;
            return review ? PowerShellApprovalRoute.Review : PowerShellApprovalRoute.Manual;
        }

        // Only simple literal tokens. Even quoted interpolation, escapes and script blocks
        // fall back to review. Session listings can also use a wildcard in the final path component.
        private static readonly Regex Token = new(
            """\G +(?:'[\p{L}\p{M}0-9_. /:\\*?=+-]+'|"[\p{L}\p{M}0-9_. /:\\*?=+-]+"|[\p{L}\p{M}0-9_./:\\*?=+-]+)(?= |\z)""",
            RegexOptions.CultureInvariant);

        internal static readonly string[] SensitiveNames =
        [
            ".env*", "*.env", ".git", ".ssh", ".aws", ".azure", ".kube", ".gnupg", ".npmrc",
            ".netrc", ".pypirc", ".docker", "id_rsa*", "id_dsa*", "id_ecdsa*", "id_ed25519*",
            "*secret*", "*credential*", "*password*", "*passwd*", "*token*", "*private*key*", "*api*key*",
            "appsettings*.json", "*.pem", "*.key", "*.pfx", "*.p12", "*.ppk", "*.kdbx", "*.keystore", "*.jks", "*.config"
        ];

        internal static bool TryApprove(string command, string workspaceRoot, out AgentSafeNativeCommand? native) =>
            CheckCommand(command, workspaceRoot, false, out _, out native);

        internal static string? ExternalReadPath(string command, string workspaceRoot, out AgentSafeNativeCommand? native) =>
            CheckCommand(command, workspaceRoot, true, out var path, out native) ? path : null;

        private static bool CheckCommand(string command, string workspaceRoot, bool externalOnly,
            out string? externalPath, out AgentSafeNativeCommand? native)
        {
            native = null;
            externalPath = null;
            string[] stages = command.Split('|');
            if (stages.Length > 2 || (stages.Length == 2 &&
                !Regex.IsMatch(stages[1], @"\A *Select-Object +-(First|Last|Skip) +[0-9]{1,6} *\z",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))) return false;

            string text = stages[0].Trim(' ');
            int offset = text.IndexOf(' ');
            if (offset < 0) offset = text.Length;
            string verb = text[..offset].ToLowerInvariant();
            var args = new List<string>();
            while (offset < text.Length)
            {
                Match match = Token.Match(text, offset);
                if (!match.Success) return false;
                offset += match.Length;
                string raw = match.Value.TrimStart(' ');
                string value = raw.Trim('\'', '"');
                if (value.Trim() != value || (value.StartsWith('-') && raw != value)) return false;
                args.Add(value);
            }

            try
            {
                if (verb is "git" or "rg")
                {
                    if (stages.Length != 1 || !IsLocalWorkspacePath(workspaceRoot, ".")) return false;
                    if (externalOnly)
                    {
                        if (verb != "rg") return false;
                        string? target = null;
                        native = AgentSafeNativeCommand.Create(verb, args, workspaceRoot, path =>
                        {
                            if (target != null) return null;
                            return target = ResolveExternalRead(workspaceRoot, path, false);
                        });
                        externalPath = target;
                        return native != null && target != null;
                    }
                    native = AgentSafeNativeCommand.Create(verb, args, workspaceRoot);
                    return native != null;
                }

                if (verb is "pwd" or "get-location")
                    return !externalOnly && args.Count == 0 && IsLocalWorkspacePath(workspaceRoot, ".");

                return CheckFileCommand(verb, args, workspaceRoot, externalOnly, out externalPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return false;
            }
        }

        private static string? ResolveExternalRead(string root, string path, bool requireFile)
        {
            if (Path.IsPathRooted(path) && !Path.IsPathFullyQualified(path)) return null;
            string full = Path.GetFullPath(path, root);
            string? drive = Path.GetPathRoot(full);
            if (drive == null || AgentWorkspaceFileResolver.IsInsidePhysicalRoot(root, full) ||
                !IsLocalWorkspacePath(drive, full, requireFile)) return null;
            return full;
        }

        private static bool CheckFileCommand(string verb, List<string> args, string root, bool externalOnly,
            out string? externalPath)
        {
            externalPath = null;
            bool list = verb is "get-childitem" or "gci" or "dir" or "ls";
            bool read = verb is "get-content" or "gc";
            bool search = verb == "select-string";
            bool hash = verb == "get-filehash";
            if (!list && !read && !search && !hash && verb is not ("get-item" or "test-path")) return false;

            string? path = null;
            string? pattern = null;
            for (int i = 0; i < args.Count; i++)
            {
                string arg = args[i];
                if (!arg.StartsWith('-'))
                {
                    if (search && pattern == null) pattern = arg;
                    else if (path == null) path = arg;
                    else return false;
                    continue;
                }

                switch (arg.ToLowerInvariant())
                {
                    case "-file" or "-directory" or "-name" or "-force" when list:
                    case "-raw" when read:
                    case "-simplematch" or "-casesensitive" or "-list" or "-quiet" or "-notmatch" when search:
                        continue;
                }

                if (++i >= args.Count || args[i].StartsWith('-')) return false;
                string value = args[i];
                switch (arg.ToLowerInvariant())
                {
                    case "-literalpath" or "-path" when path == null:
                        path = value;
                        break;
                    case "-pattern" when search && pattern == null:
                        pattern = value;
                        break;
                    case "-filter" when list && IsFileFilter(value):
                        break;
                    case "-encoding" when (read || search) && value.ToUpperInvariant() is
                        "UTF8" or "UTF8BOM" or "UTF8NOBOM" or "UNICODE" or "ASCII" or "UTF32" or "BIGENDIANUNICODE":
                        break;
                    case "-algorithm" when hash && value.ToUpperInvariant() is "SHA256" or "SHA384" or "SHA512" or "SHA1" or "MD5":
                        break;
                    case "-totalcount" or "-first" or "-tail" when read && uint.TryParse(value, out _):
                        break;
                    default:
                        return false;
                }
            }

            if ((search && pattern == null) || (path == null && !list)) return false;
            if (externalOnly)
            {
                if (path == null) return false;
                externalPath = ResolveExternalRead(root, path, read || search || hash);
                return externalPath != null;
            }
            return IsLocalWorkspacePath(root, path ?? ".", read || search || hash, verb == "test-path");
        }

        internal static bool IsSessionContentPath(string path, string root, IReadOnlyCollection<string> locations)
        {
            try
            {
                if (Path.IsPathFullyQualified(path)) return IsLocalWorkspacePath(root, path, requireFile: true);
                // A location change can be conditional or fail. Check every possible base.
                if (locations.Count == 0 || Path.IsPathRooted(path)) return false;
                foreach (string location in locations)
                    if (!IsLocalWorkspacePath(location, path, requireFile: true)) return false;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return false;
            }
        }

        // Only metadata queries may inspect explicit paths on other local folders.
        // Content reads stay within the workspace.
        internal static bool IsSessionMetadataPath(string path, IReadOnlyCollection<string> locations)
        {
            if (path.Length == 0 || path.StartsWith('~') || path.StartsWith('\\') || path.StartsWith('/')) return false;
            try
            {
                if (path.IndexOfAny(['*', '?']) >= 0)
                {
                    if (!IsFileFilter(Path.GetFileName(path))) return false;
                    string? directory = Path.GetDirectoryName(path);
                    path = string.IsNullOrEmpty(directory) ? "." : directory;
                }
                if (Path.IsPathFullyQualified(path))
                    return IsLocalWorkspacePath(Path.GetPathRoot(path)!, path, allowMissing: true);
                if (locations.Count == 0 || Path.IsPathRooted(path)) return false;
                foreach (string location in locations)
                    if (!IsLocalWorkspacePath(location, path, allowMissing: true)) return false;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return false;
            }
        }

        internal static bool IsFileFilter(string value) =>
            Regex.IsMatch(value, @"\A[\p{L}\p{M}0-9_.*?-]+\z") && !value.Contains("..");

        internal static bool IsLocalWorkspacePath(string root, string path, bool requireFile = false, bool allowMissing = false)
        {
            if (path.Length == 0 || path.IndexOfAny(['*', '?', '+', '=']) >= 0) return false;
            // Check each component before touching the next one, including the root's
            // ancestors. A junction or cloud placeholder must never trigger a remote read.
            if (!Path.IsPathFullyQualified(root) || root.StartsWith('\\')) return false;
            string drive = Path.GetPathRoot(root)!;
            if (new DriveInfo(drive).DriveType != DriveType.Fixed) return false;

            path = path.Replace('/', '\\');
            string prefix = Path.EndsInDirectorySeparator(root) ? root : root + "\\";
            if (path.Equals(root, StringComparison.Ordinal)) path = ".";
            else if (path.StartsWith(prefix, StringComparison.Ordinal)) path = path[prefix.Length..];
            if (Path.IsPathRooted(path) || path.Contains(':')) return false;

            string current = drive;
            foreach (string part in root[drive.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                if (IsIndirect(File.GetAttributes(current))) return false;
            }

            FileAttributes attributes = FileAttributes.Directory;
            foreach (string part in path.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part == ".") continue;
                if (part.TrimEnd(' ', '.') != part ||
                    SensitiveNames.Any(glob => FileSystemName.MatchesSimpleExpression(glob, part))) return false;
                current = Path.Combine(current, part);
                try
                {
                    attributes = File.GetAttributes(current);
                }
                catch (Exception ex) when (allowMissing && ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    // Still check every remaining component for traversal and sensitive names.
                    continue;
                }
                if (IsIndirect(attributes)) return false;
            }

            return !requireFile || (attributes & FileAttributes.Directory) == 0;
        }

        private static bool IsIndirect(FileAttributes attributes) =>
            (attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0;
    }
}
