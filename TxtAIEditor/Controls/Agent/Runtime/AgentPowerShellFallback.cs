using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using static TxtAIEditor.Controls.PowerShellRiskKind;

namespace TxtAIEditor.Controls
{
    // Used only when the AST is unavailable. Keep masked text the same length as
    // the original so the confirmation panel can highlight the exact match.
    internal static class AgentPowerShellFallback
    {
        private static readonly Regex DangerousPowerShellCommandRegex = new(
            @"(?:\$home\b|\$\{home\}|\bgit\s+(?:reset\s+--hard|clean\s+-[dfx]*f[dfx]*|push)\b|(?<!\$)\b(Remove\w*(?:-[\w-]+)?|rm(?:dir|i)?|Clear-Content|Clear-Disk|Initialize-Disk|Resize-Partition|Set-Disk|(?<!message-)format(?!-(?:table|list)\b|=)|diskpart|del|delete|erase|rd|ri|mv|curl|wget|iwr|irm|Invoke-WebRequest|Invoke-RestMethod|Invoke-Expression|iex|EncodedCommand|mshta|bitsadmin|Start-BitsTransfer|Download(?:File|String|Data)\w*|Upload(?:File|String|Data|Values)\w*|certutil)\b|(?<![A-Za-z0-9_])-enc(?!oding\b)\w*\b)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex HomeReference = new(@"\$(?:home\b|\{home\})",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex PowerShellPathTokenRegex = new(
            @"[^\s""'`;|&(){}\[\],]*[\\/][^\s""'`;|&(){}\[\],]*",
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

        private static readonly Regex PowerShellStringEvaluatingCommandRegex = new(
            @"\b(?:iex|Invoke-Expression|Invoke-Command|icm|powershell|pwsh|cmd|scriptblock)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static IEnumerable<PowerShellRisk> Scan(string command)
        {
            string paths = PowerShellPathTokenRegex.Replace(command, match => MaskExceptHome(match.Value));
            string code = MaskPowerShellStringLiterals(paths);
            if (PowerShellStringEvaluatingCommandRegex.IsMatch(code)) code = paths;

            foreach (Match match in DangerousPowerShellCommandRegex.Matches(code))
            {
                string keyword = match.Value;
                string name = keyword.ToLowerInvariant();
                var kind = name switch
                {
                    "$home" or "${home}" => Home,
                    _ when name.StartsWith("git", StringComparison.Ordinal) =>
                        name.EndsWith("push", StringComparison.Ordinal) ? Network : Git,
                    _ when name.StartsWith("download", StringComparison.Ordinal) ||
                        name.StartsWith("upload", StringComparison.Ordinal) => Network,
                    _ when name.StartsWith("remove", StringComparison.Ordinal) => Delete,
                    _ => AgentPowerShellRisk.CommandKind(name) ?? Execution
                };
                yield return new(kind, keyword, match.Index..(match.Index + match.Length));
            }
        }

        private static string MaskExceptHome(string text)
        {
            var masked = new StringBuilder(new string(' ', text.Length));
            foreach (Match home in HomeReference.Matches(text))
                for (int i = home.Index; i < home.Index + home.Length; i++) masked[i] = text[i];
            return masked.ToString();
        }

        private static string MaskPowerShellStringLiterals(string command)
        {
            var builder = new StringBuilder(command);
            int index = 0;
            while (index < command.Length)
            {
                char current = command[index];
                if (current is not ('\'' or '"'))
                {
                    index++;
                    continue;
                }

                int end = FindPowerShellStringLiteralEnd(command, index, current);
                bool evaluatesSubExpression = current == '"' &&
                    command.IndexOf("$(", index + 1, end - index - 1, StringComparison.Ordinal) >= 0;
                if (!evaluatesSubExpression)
                {
                    string content = command[(index + 1)..end];
                    string masked = current == '"' ? MaskExceptHome(content) : new string(' ', content.Length);
                    for (int i = 0; i < masked.Length; i++) builder[index + 1 + i] = masked[i];
                }

                index = end + 1;
            }

            return builder.ToString();
        }

        private static int FindPowerShellStringLiteralEnd(string command, int startIndex, char quote)
        {
            int index = startIndex + 1;
            while (index < command.Length)
            {
                if (quote == '"' && command[index] == '`' && index + 1 < command.Length)
                {
                    index += 2;
                    continue;
                }

                if (command[index] == quote)
                {
                    if (index + 1 < command.Length && command[index + 1] == quote)
                    {
                        index += 2;
                        continue;
                    }

                    return index;
                }

                index++;
            }

            return command.Length;
        }
    }
}
