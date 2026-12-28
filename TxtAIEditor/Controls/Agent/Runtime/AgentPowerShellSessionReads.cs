using System;
using System.Collections.Generic;
using System.Linq;

namespace TxtAIEditor.Controls
{
    // Used only for companions of a session-approved command. Never run Get-Command
    // or import modules to classify names: an arbitrary executable can also be named Get-*.
    internal static class AgentPowerShellSessionReads
    {
        private enum Effect { Unknown, Metadata, Content, Search, LocalQuery, Output }

        private static Effect Classify(string name) => name switch
        {
            "get-childitem" or "gci" or "dir" or "ls" or "get-item" or "gi" or
                "test-path" or "resolve-path" or "rvpa" => Effect.Metadata,
            "get-content" or "gc" or "cat" or "type" or "get-filehash" or "import-csv" or "ipcsv" => Effect.Content,
            "select-string" or "sls" => Effect.Search,
            "get-location" or "pwd" or "gl" or "get-date" or "get-timezone" or "get-culture" or
                "get-uiculture" or "get-host" or "get-command" or "gcm" or "get-alias" or "gal" or
                "get-process" or "gps" or "ps" or "get-service" or "gsv" or "get-uptime" or
                "get-verb" or "split-path" or "join-path" => Effect.LocalQuery,
            "where-object" or "where" or "?" or "foreach-object" or "%" or "foreach" or
                "format-wide" or "fw" or "get-unique" or "gu" or "get-member" or "gm" or
                "convertfrom-json" or "convertfrom-csv" or "convertto-html" or "out-host" or
                "write-verbose" or "write-warning" or "write-information" or "write-debug" => Effect.Output,
            _ when AgentPowerShellListing.IsOutputStage(name) => Effect.Output,
            _ => Effect.Unknown
        };

        internal static bool IsReadOnly(PowerShellNode call, bool pipeline, string root, IReadOnlyCollection<string> locations)
        {
            if (call.Name == null || call.Operator == "Dot") return false;
            string name = call.Name.ToLowerInvariant();
            Effect effect = Classify(name);
            if (effect == Effect.Unknown) return false;
            if (effect == Effect.Output) return IsOutput(call, name);
            // Pipeline data must not become an implicit file path. A pattern alone
            // filters text, while an explicit file argument needs its own path check.
            if (pipeline && effect != Effect.Search) return false;

            bool hasPath = false, hasPattern = false;
            var args = call.Elements;
            for (int i = 1; i < args.Length; i++)
            {
                var arg = args[i];
                string? option = null;
                if (arg.Kind == "CommandParameterAst")
                {
                    if (arg.Argument != null || arg.Name == null) return false;
                    option = arg.Name.ToLowerInvariant();
                    if (option is "erroraction" or "warningaction" or "informationaction")
                    {
                        if (++i == args.Length || args[i].Kind != "StringConstantExpressionAst" ||
                            args[i].Name?.ToLowerInvariant() is not ("silentlycontinue" or "stop" or "ignore" or "continue"))
                            return false;
                        continue;
                    }
                    if (IsSwitch(effect, option)) continue;
                    if (++i == args.Length) return false;
                    arg = args[i];
                }

                PowerShellNode[] values = arg.Kind == "ArrayLiteralAst" ? arg.Elements : [arg];
                if (values.Length == 0 || values.Any(v => v.Kind is not ("StringConstantExpressionAst" or "ConstantExpressionAst")))
                    return false;
                if (effect == Effect.LocalQuery)
                {
                    if (option is not (null or "name" or "id" or "displayname" or "commandtype" or "verb" or
                        "noun" or "definition" or "format" or "uformat" or "date" or "minimum" or "maximum" or
                        "path" or "childpath" or "additionalchildpath")) return false;
                    if (name is "join-path" or "split-path")
                    {
                        if (values.Any(v => v.Name == null ||
                            !AgentPowerShellSafety.IsSessionMetadataPath(v.Name, locations))) return false;
                    }
                    else if (name != "get-date" && values.Any(v => (v.Name ?? v.Text).IndexOfAny([':', '\\', '/']) >= 0))
                        return false;
                    continue;
                }

                if (effect == Effect.Search && (option == "pattern" || (option == null && !hasPattern)))
                {
                    if (hasPattern) return false;
                    hasPattern = true;
                    continue;
                }
                if (option is not (null or "path" or "literalpath"))
                {
                    if (!IsReadOption(effect, option, values)) return false;
                    continue;
                }
                if (pipeline || hasPath) return false;
                hasPath = true;
                foreach (var value in values)
                {
                    if (value.Name is not { } path || AgentPowerShellRisk.PathRisk(value) != null) return false;
                    if (effect == Effect.Metadata
                        ? !AgentPowerShellSafety.IsSessionMetadataPath(path, locations)
                        : !AgentPowerShellSafety.IsSessionContentPath(path, root, locations)) return false;
                }
            }

            return effect switch
            {
                Effect.LocalQuery => true,
                Effect.Metadata => hasPath || locations.Count > 0,
                Effect.Search => hasPattern && (hasPath || pipeline),
                _ => hasPath
            };
        }

        private static bool IsSwitch(Effect effect, string option) => effect switch
        {
            Effect.Metadata => option is "file" or "directory" or "name" or "force" or "recurse" or
                "hidden" or "system" or "readonly" or "archive" or "relative" or "isvalid",
            Effect.Content => option is "raw" or "asbytestream" or "force" or "useculture",
            Effect.Search => option is "notmatch" or "casesensitive" or "simplematch" or "allmatches" or
                "quiet" or "list" or "raw" or "noemphasis",
            Effect.LocalQuery => option is "all" or "asutc" or "listavailable" or "nameonly" or
                "leaf" or "leafbase" or "parent" or "extension" or "qualifier" or "noqualifier" or "isabsolute",
            _ => false
        };

        private static bool IsReadOption(Effect effect, string option, PowerShellNode[] values) => option switch
        {
            "filter" or "include" or "exclude" or "attributes" or "pathtype" when effect == Effect.Metadata =>
                values.All(v => v.Name != null && AgentPowerShellRisk.PathRisk(v) == null),
            "depth" when effect == Effect.Metadata => values.Length == 1 && uint.TryParse(values[0].Text, out _),
            "totalcount" or "first" or "tail" or "last" or "readcount" when effect == Effect.Content =>
                values.Length == 1 && uint.TryParse(values[0].Text, out _),
            "context" when effect == Effect.Search => values.Length <= 2 && values.All(v => uint.TryParse(v.Text, out _)),
            "encoding" or "algorithm" or "delimiter" when effect is Effect.Content or Effect.Search =>
                values.Length == 1 && values[0].Name != null,
            _ => false
        };

        private static bool IsOutput(PowerShellNode call, string name)
        {
            // The full script pass inspects every expression, including filter bodies.
            if (name is "foreach-object" or "foreach" or "%")
                return call.Elements is [_, { Kind: "ScriptBlockExpressionAst" }];
            foreach (var arg in call.Elements.Skip(1))
            {
                if (arg.Kind != "CommandParameterAst") continue;
                if (arg.Argument != null || !(AgentPowerShellListing.IsOutputOption(arg.Name) ||
                    arg.Name?.ToLowerInvariant() is "inputobject" or "column" or "excludeproperty" or
                    "groupby" or "asstring" or "ashashtable" or "noenumerate" or "delimiter" or
                    "useculture" or "header" or "foregroundcolor" or "backgroundcolor" or "tags" or
                    "verbose" or "debug" or "force" or "fragment" or "title" or "membertype" or "name" or
                    "erroraction" or "warningaction" or "informationaction")) return false;
            }
            return true;
        }
    }
}
