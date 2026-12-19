using System;
using System.IO;
using System.Text.RegularExpressions;

namespace TxtAIEditor.Controls
{
    internal static class AgentPowerShellSafety
    {
        // Accept only a single built-in cmdlet with literal arguments. Anything outside
        // this small grammar goes through the normal AI or manual approval path.
        private static readonly Regex Token = new(
            """\G +(?:'([\p{L}\p{M}0-9_. /:\\-]+)'|"([\p{L}\p{M}0-9_. /:\\-]+)"|([\p{L}\p{M}0-9_./:\\-]+))(?= |\z)""",
            RegexOptions.CultureInvariant);

        private static readonly Regex SensitiveName = new(
            @"(?:^\.env|\.env$|^\.git$|^\.ssh$|^\.aws$|^\.azure$|^\.kube$|^\.gnupg$|^\.npmrc$|^\.netrc$|^\.pypirc$|^\.docker$|^id_(rsa|dsa|ecdsa|ed25519)|secret|credential|password|passwd|token|private[-_]?key|api[-_]?key|^appsettings.*\.json$|\.(pem|key|pfx|p12|ppk|kdbx|keystore|jks|config)$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static bool IsClearlySafePowerShell(string command, string workspaceRoot)
        {
            string text = command.Trim(' ');
            int offset = text.IndexOf(' ');
            if (offset < 0) offset = text.Length;
            string verb = text[..offset].ToLowerInvariant();
            bool list = verb is "get-childitem" or "gci" or "dir" or "ls";
            bool read = verb is "get-content" or "gc";
            if (!list && !read && verb is not ("get-item" or "test-path"))
            {
                return false;
            }

            string? path = null;
            bool expectPath = false;
            bool expectCount = false;
            while (offset < text.Length)
            {
                Match match = Token.Match(text, offset);
                if (!match.Success) return false;
                offset += match.Length;
                string value = match.Value.TrimStart(' ').Trim('\'', '"');
                if (expectCount)
                {
                    if (!uint.TryParse(value, out _)) return false;
                    expectCount = false;
                }
                else if (value.StartsWith('-'))
                {
                    if (expectPath || !match.Groups[3].Success) return false;
                    switch (value.ToLowerInvariant())
                    {
                        case "-literalpath" or "-path" when path == null:
                            expectPath = true;
                            break;
                        case "-file" or "-directory" or "-name" or "-force" when list:
                        case "-raw" when read:
                            break;
                        case "-totalcount" or "-first" or "-tail" when read:
                            expectCount = true;
                            break;
                        default:
                            return false;
                    }
                }
                else
                {
                    if (path != null || value.Trim() != value) return false;
                    path = value;
                    expectPath = false;
                }
            }

            if (expectPath || expectCount || (path == null && !list)) return false;
            try
            {
                return IsLocalWorkspacePath(workspaceRoot, path ?? ".", read);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return false;
            }
        }

        private static bool IsLocalWorkspacePath(string root, string path, bool read)
        {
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
                if (part.TrimEnd(' ', '.') != part || SensitiveName.IsMatch(part)) return false;
                current = Path.Combine(current, part);
                attributes = File.GetAttributes(current);
                if (IsIndirect(attributes)) return false;
            }

            return !read || (attributes & FileAttributes.Directory) == 0;
        }

        private static bool IsIndirect(FileAttributes attributes) =>
            (attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0;
    }
}
