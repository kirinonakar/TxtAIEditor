#:property PublishAot=false
// After an x64 Debug build, run from the repository root:
// dotnet run --file Tests/RuntimeSafety/PowerShellRiskTests.cs
// Test the packaged parser and actual approval rules without invoking any input command.
using System.Reflection;
using System.Runtime.Loader;

string root = Directory.GetCurrentDirectory();
string output = Path.Combine(root, @"TxtAIEditor\bin\x64\Debug\net11.0-windows10.0.26100.0\win-x64");
AssemblyLoadContext.Default.Resolving += (context, name) =>
{
    string path = Path.Combine(output, name.Name + ".dll");
    return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
};
var app = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(output, "TxtAIEditor.dll"));
MethodInfo Rule(string type, string method) =>
    app.GetType("TxtAIEditor.Controls." + type, true)!.GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic)!;
var findings = Rule("AgentPowerShellRisk", "FindRisks");
var parts = Rule("AgentPowerShellRisk", "CommandParts");
var normalize = Rule("AgentPowerShellRisk", "NormalizeTextWrites");
var safe = Rule("AgentPowerShellSafety", "TryApprove");

string[] dangerous =
[
    "Remove-Item file.txt", "rm file.txt", "Clear-Content file.txt", "Get-Item a | Remove-Item",
    "git reset --hard", "git clean -fd", "git push", "git push --force", "git restore .",
    "git checkout -- README.md", "git branch -D old", "git fetch", "git --no-pager diff --output=report.txt",
    "Get-Content .env", "Get-Content -LiteralPath '.ssh/id_rsa'", "Get-Content key.pem",
    "rg hello .env", "Select-String -Pattern test -Path .env", "Write-Output $env:API_TOKEN",
    "Invoke-WebRequest https://example.org", "curl.exe https://example.org", "Invoke-Expression $text",
    "Set-Content ../outside.txt example", "Set-Content -Path ../outside.txt -Value example",
    "Copy-Item README.md ../copy.md", "Write-Output text > ../log.txt", "Out-File $destination",
    "Copy-Item -Path README.md -Destination ../copy.md", "cp -LiteralPath README.md ../copy.md",
    "Copy-Item -Destination ../copy.md README.md", "Rename-Item README.md ../new.md",
    "New-Item -ItemType SymbolicLink -Path temp -Value ../elsewhere", "rg -f .env .",
    "Set-ItemProperty HKCU:\\Software\\Example -Name Value -Value 1", "Set-Service Demo -Status Stopped",
    "Format-Volume -DriveLetter Z", "Set-ExecutionPolicy Restricted", "Start-Process app.exe",
    ".\\script.ps1", "pwsh -File test.ps1", "& $command", "if ($true) { Remove-Item demo.txt }",
    "Write-Output $(Remove-Item demo.txt)", "Get-Content 'unterminated"
];
string[] ordinary =
[
    "git status", "git diff --stat", "git diff -- README.md", "git clean -n", "git add README.md",
    "git commit -m 'remove old files'", "git log --grep=remove", "dotnet build", "cargo test",
    "Set-Content README.md example", "Set-Content -Value 'Remove-Item' -Path README.md",
    "Copy-Item README.md local.md", "Copy-Item -Destination local.md -Path README.md",
    "Set-Content README.md 'token example'", "git clean -nd", "git remote -v",
    "Get-Content ../notes.txt", "Get-Content README.md -Encoding UTF8", "Get-Content ./remove.txt",
    "rg remove src", "rg delete src", "rg 'Remove-Item' .", "rg -n token README.md",
    "Select-String -Path README.md -Pattern 'Remove-Item'", "Get-ChildItem | Format-Table",
    "Write-Output 'git reset --hard'", "pwd # Remove-Item", "Get-Content README.md 2>&1",
    "Get-Content README.md | Select-Object -First 10", "Get-Content README.md > $null"
];
int checks = 0;
var failures = new List<string>();
void Check(bool result, string description)
{
    checks++;
    if (!result) failures.Add(description);
}
foreach (string command in dangerous.Concat(ordinary))
{
    string normalized = (string)normalize.Invoke(null, [command])!;
    bool red = ((Array)findings.Invoke(null, [normalized, root])!).Length > 0;
    Check(red == dangerous.Contains(command), $"Unexpected high risk = {red} for {command}");
}
foreach (string command in new[] { "Get-Content README.md -Encoding UTF8", "Get-Content README.md | Select-Object -First 3" })
    Check((bool)safe.Invoke(null, [command, root, null])!, "Expected Safe for " + command);
foreach (string command in new[] { "rg Set-Content README.md", "Write-Output 'Set-Content'", "pwd # Set-Content" })
    Check((string)normalize.Invoke(null, [command])! == command, "Unexpected rewrite of " + command);
Check((string)normalize.Invoke(null, ["Get-Content a | Set-Content b"])! ==
    "Get-Content -Raw a | Set-Content -NoNewline b", "Expected write normalization");
foreach (var (command, kind, keyword) in new[]
{
    ("Remove-Item old.txt", "Delete", "Remove-Item"),
    ("Write-Output $Home", "Home", "$Home"),
    ("Get-ChildItem $home", "Home", "$home"),
    ("git reset --hard", "Git", "git reset --hard"),
    ("git push --force", "Network", "git push --force"),
    ("git clean -fd", "Delete", "git clean -fd"),
    ("Get-Content .env", "SensitiveData", ".env"),
    ("Copy-Item README.md ../copy.md", "Write", "Copy-Item"),
    ("Get-Content 'unfinished", "Parse", ""),
    ("Remove-Item old.txt; curl https://example.org", "Network", "curl"),
    ("Remove-Item old.txt; curl https://example.org", "Delete", "Remove-Item")
})
{
    var results = (object[])findings.Invoke(null, [command, root])!;
    Check(results.Any(result => result.GetType().GetProperty("Kind")!.GetValue(result)!.ToString() == kind &&
        (string)result.GetType().GetProperty("Keyword")!.GetValue(result)! == keyword), $"Missing {kind} / {keyword} for {command}");
}
foreach (string marked in new[]
{
    "Write-Output [$Home] [$home] [$HOME] [${HOME}]",
    "Get-Content \"[$hOmE]\\notes.txt\"",
    "Write-Output '$Home' $homework # $HOME",
    "rg Remove-Item .; [Remove-Item] old.txt # Remove-Item",
    "[rm] a; [rm] b",
    "git reset.txt",
    "[git]  [reset]  [--hard] HEAD",
    "[git] [push] origin main [--force]",
    "rg '.env' './[.env]'",
    "Get-Content -LiteralPath '[.ssh]/id_rsa'",
    "Write-Output '한글'\r\n[curl] https://example.org",
    "Get-Content 'unfinished",
    "Write-Output 'hello' [>] ../outside.txt"
})
{
    string command = marked.Replace("[", "").Replace("]", "");
    var risks = findings.Invoke(null, [command, root])!;
    var runs = ((IEnumerable<(string Text, bool Highlight)>)parts.Invoke(null, [command, risks])!).ToArray();
    Check(string.Concat(runs.Select(r => r.Text)) == command, "Command changed " + command);
    string actual = string.Concat(runs.Select(r => r.Highlight ? $"[{r.Text}]" : r.Text));
    Check(actual == marked, $"Expected {marked}, got {actual}");
}
foreach (string failure in failures) Console.Error.WriteLine(failure);
Console.WriteLine($"{checks} checks, {failures.Count} failures");
return failures.Count == 0 ? 0 : 1;
