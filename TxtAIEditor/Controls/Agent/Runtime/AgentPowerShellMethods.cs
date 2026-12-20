using System;
using System.Collections.Generic;
using System.Linq;
using static TxtAIEditor.Controls.PowerShellRiskKind;

namespace TxtAIEditor.Controls
{
    // A null result only removes mandatory high-risk confirmation. These calls still
    // go through ordinary approval. Nested commands and arguments are separate AST nodes.
    internal sealed class AgentPowerShellMethods(string root, bool reviewWorkspaceTmp)
    {
        // Follow direct assignments so a network client's GetAsync can be distinguished
        // from a similarly named method on a local collection or cache.
        private readonly Dictionary<string, int> _assignments = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<int, string> _constructedTypes = new();

        internal void TrackAssignment(PowerShellNode assignment)
        {
            if (assignment.Name == null) return;
            if (assignment.AssignedCall is int position) _assignments[assignment.Name] = position;
            else _assignments.Remove(assignment.Name);
        }

        internal static bool IsFrameworkReference(PowerShellNode call) =>
            call.Elements is [_, { Kind: "CommandParameterAst", Name: { } key, Argument: null },
                { Kind: "StringConstantExpressionAst", Name: { } assembly }] &&
            key.Equals("AssemblyName", StringComparison.OrdinalIgnoreCase) &&
            assembly.ToLowerInvariant() is "system.drawing" or "system.drawing.common" or "system.numerics" or
                "system.io.compression" or "system.io.compression.filesystem" or "system.xml" or "system.data";

        internal PowerShellRiskKind? Classify(PowerShellNode call)
        {
            if (call.Argument is not { Kind: "StringConstantExpressionAst", Name: { } name }) return Dynamic;
            string method = name.ToLowerInvariant();
            string type = call.Name?.ToLowerInvariant() ?? "";
            if (type.StartsWith("system.", StringComparison.Ordinal)) type = type[7..];
            if (call.Static && method == "new") _constructedTypes[call.Start] = type;
            if (!call.Static && call.Receiver != null && _assignments.TryGetValue(call.Receiver, out int source))
                type = _constructedTypes.GetValueOrDefault(source, "");

            // Classify concrete effects, not unfamiliar types or method names. Nested
            // expressions are inspected independently, even for a routine outer call.
            if (reviewWorkspaceTmp && call.Static && type is "io.file" or "io.directory" &&
                method == "delete" && call.Elements.Length > 0 && AgentPowerShellRisk.IsWorkspaceTmp(call.Elements[0], root))
                return null;
            if (method is "delete" or "deletefile" or "deletedirectory" or "deletesubkey" or "deletesubkeytree")
                return Delete;
            if (method is "invoke" or "invokemember" or "invokecommand" or "invokescript" or "dynamicinvoke" or
                "createinstance" or "loadfrom" or "loadfile" or "loadlibrary" or "compileassemblyfromsource")
                return Execution;
            if (method is "kill" or "setaccesscontrol" or "setenvironmentvariable" or "setsecuritydescriptor")
                return SystemChange;
            if (method.StartsWith("download", StringComparison.Ordinal) || method.StartsWith("upload", StringComparison.Ordinal) ||
                method is "sendmailasync" or "connectasync" or "postasync" or "putasync" or "getstringasync" or "getbytearrayasync")
                return Network;

            switch (type)
            {
                case "diagnostics.process" when method == "start":
                case "management.automation.scriptblock" or "scriptblock" when method == "create":
                case "reflection.assembly" or "assembly" when method.StartsWith("load", StringComparison.Ordinal):
                case "runtime.interopservices.marshal" when method == "getdelegateforfunctionpointer":
                    return Execution;
                case "microsoft.win32.registry" or "microsoft.win32.registrykey" when method is "setvalue" or "createsubkey":
                    return SystemChange;
                case "net.webrequest" or "net.httpwebrequest" or "net.webclient" or "net.http.httpclient" or
                     "net.sockets.tcpclient" or "net.sockets.udpclient" or "net.sockets.socket" or "net.mail.smtpclient"
                    when method is "getasync" or "deleteasync" or "send" or "sendasync" or "connect" or "openread" or
                         "openwrite" or "getresponse" or "getresponseasync" or "getstreamasync":
                    return Network;
                case "io.file" or "io.directory" when method is "move" or "replace":
                    return Delete;
                case "io.file" or "io.directory" when method == "copy":
                    return FileArgument(call, 0, false) ?? FileArgument(call, 1, true);
                case "io.file" or "io.directory" or "io.fileinfo" or "io.directoryinfo" or "io.filestream" or
                    "io.streamreader" or "io.streamwriter" or "drawing.image" or "drawing.bitmap" or
                    "io.compression.zipfile":
                    bool writes = method.StartsWith("write", StringComparison.Ordinal) ||
                        method.StartsWith("append", StringComparison.Ordinal) || method.StartsWith("create", StringComparison.Ordinal) ||
                        method is "openwrite" or "save" or "setattributes" || type == "io.streamwriter";
                    if (method == "extracttodirectory") return FileArgument(call, 0, false) ?? FileArgument(call, 1, true);
                    if (method == "createfromdirectory") return FileArgument(call, 0, false) ?? FileArgument(call, 1, true);
                    return FileArgument(call, 0, writes);
            }
            return method is "save" or "saveas" or "savetofile" ? FileArgument(call, 0, true) : null;
        }

        private PowerShellRiskKind? FileArgument(PowerShellNode call, int index, bool write)
        {
            if (index >= call.Elements.Length) return null;
            var target = call.Elements[index];
            return AgentPowerShellRisk.PathRisk(target)?.Kind ??
                (write && AgentPowerShellRisk.IsExternalWrite(target, root) ? Write : null);
        }
    }
}
