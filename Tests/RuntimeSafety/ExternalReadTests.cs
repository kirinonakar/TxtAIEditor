#:property PublishAot=false
// Run after the x64 Debug build with dotnet run --file Tests/RuntimeSafety/ExternalReadTests.cs
// Use the real path resolver with a test approval callback. No shell commands are run.
using System.Reflection;

var app = Assembly.LoadFrom(Path.GetFullPath(@"TxtAIEditor\bin\x64\Debug\net11.0-windows10.0.26100.0\win-x64\TxtAIEditor.dll"));
Type Get(string name) => app.GetType("TxtAIEditor.Controls." + name, true)!;
const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
const BindingFlags statics = BindingFlags.Static | BindingFlags.NonPublic;
var permissions = Get("AgentExternalReadPermissions");
var first = Activator.CreateInstance(permissions)!;
var second = Activator.CreateInstance(permissions)!;
var allows = permissions.GetMethod("Allows", instance)!;
var folderFor = permissions.GetMethod("FolderFor", statics)!;
bool Allowed(object session, string path, bool exact = true) =>
    (bool)allows.Invoke(session, [path, exact])!;
int checks = 0;
void Check(bool condition, string test)
{
    if (!condition) throw new Exception(test);
    checks++;
}

string workspace = Path.GetFullPath("TxtAIEditor/Strings");
string folder = Path.GetFullPath("TxtAIEditor/Controls/Agent");
string file = Path.Combine(folder, "Runtime", "AgentConfirmationController.cs");
string sibling = Path.Combine(folder, "Runtime", "AgentRunCoordinator.cs");
string other = Path.GetFullPath("TxtAIEditor/Core/Models/EditorSettings.cs");
Check((string?)folderFor.Invoke(null, [file]) == Path.GetDirectoryName(file), "File scope");
Check((string?)folderFor.Invoke(null, [folder]) == folder, "Directory scope");
permissions.GetMethod("AllowPath", instance)!.Invoke(first, [file]);
Check(Allowed(first, file) && !Allowed(first, sibling), "Exact grant cannot include another file");
Check(!Allowed(first, file, false), "Exact grant cannot auto-approve a PowerShell invocation");
permissions.GetMethod("AllowFolder", instance)!.Invoke(first, [folder]);
Check(Allowed(first, folder) && Allowed(first, sibling, false), "Folder and descendants");
Check(!Allowed(first, folder + "Other") && !Allowed(first, folder + "Other/file"), "Directory boundary");
Check(!Allowed(first, Path.GetDirectoryName(folder)!) && !Allowed(first, other), "Parent and unrelated paths");
Check(!Allowed(second, file) && !Allowed(second, sibling), "Session isolation");
Check(!Allowed(first, Path.Combine(folder, "..", "..", "Core", "Models", "EditorSettings.cs")), "Traversal");

var resolverType = Get("AgentWorkspaceFileResolver");
Func<string> root = () => workspace;
Func<string, CancellationToken, Task<bool>> approve = (path, _) => Task.FromResult(Allowed(first, path));
var resolver = Activator.CreateInstance(resolverType, root, null, approve)!;
foreach (string name in new[] { "ResolveReadPathAsync", "ResolveSearchReadPathAsync" })
{
    var method = resolverType.GetMethod(name, instance)!;
    Task<string> Resolve(string path) => (Task<string>)method.Invoke(resolver, [path, CancellationToken.None])!;
    Check(await Resolve(sibling) == sibling, name);
    try { await Resolve(other); throw new Exception("Unrelated path granted"); }
    catch (UnauthorizedAccessException) { checks++; }
}
try
{
    resolverType.GetMethod("ResolveInsideWorkspace", instance)!.Invoke(resolver, [file]);
    throw new Exception("Folder read permission must not allow a write");
}
catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException) { checks++; }

var identify = Get("AgentPowerShellSafety").GetMethod("ExternalReadPath", statics)!;
string? External(string command) => (string?)identify.Invoke(null, [command, workspace, null]);
Check(External($"Get-Content -Raw -LiteralPath '{sibling}'") == sibling, "File read");
Check(External($"Get-ChildItem '{folder}' -File") == folder, "Folder listing");
Check(External(@"Get-Item '..\Controls\Agent\Runtime\AgentRunCoordinator.cs'") == sibling, "Relative external file");
Check(External("Get-Content ko-KR/Resources.resw") == null, "Workspace read");
foreach (var command in new[]
{
    $"Set-Content '{sibling}' x", $"Get-Content '{file}' > out.txt", $"Get-Content '{file}' '{other}'",
    $"Get-Content '{file}'; pwd", $"Get-Content '{file}' | Set-Content x", "Get-Content $HOME",
    $"Get-ChildItem '{folder}' -Recurse", $"rg needle '{file}' '{other}'", $"git diff -- '{file}'"
})
    Check(External(command) == null, command);
permissions.GetMethod("Clear", instance)!.Invoke(first, null);
Check(!Allowed(first, file) && !Allowed(first, sibling), "Session close clears both types of grant");
Console.WriteLine($"{checks} external read permission checks passed.");
