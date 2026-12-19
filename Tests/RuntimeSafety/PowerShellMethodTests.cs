#:property PublishAot=false
// Run after an x64 Debug build from the repository root:
// dotnet run --file Tests/RuntimeSafety/PowerShellMethodTests.cs
// These strings are passed only to the classifier, never executed.
using System.Reflection;

string root = Environment.CurrentDirectory;
var app = Assembly.LoadFrom(Path.Combine(root, @"TxtAIEditor\bin\x64\Debug\net11.0-windows10.0.26100.0\win-x64\TxtAIEditor.dll"));
const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
Type Get(string name) => app.GetType("TxtAIEditor.Controls." + name, true)!;
var local = Get("InstalledPowerShellParser").GetField("_incompatible", flags)!;
var classify = Get("AgentPowerShellRisk").GetMethod("FindRisksAsync", flags)!;
var parts = Get("AgentPowerShellRisk").GetMethod("CommandParts", flags)!;
var safe = Get("AgentPowerShellSafety").GetMethod("TryApprove", flags)!;
var route = Get("AgentPowerShellSafety").GetMethod("ChooseRoute", flags)!;
string image = """
    Add-Type -AssemblyName System.Drawing
    $img = [System.Drawing.Image]::FromFile('D:\ASUNA\test\asset_trend.png')
    "Width: $($img.Width) / Height: $($img.Height) / DPI: $($img.HorizontalResolution) x $($img.VerticalResolution) / Format: $($img.PixelFormat)"
    $img.Dispose()
    Get-Item 'D:\ASUNA\test\asset_trend.png' | Select-Object Name, Length, LastWriteTime
    """.Replace(@"D:\ASUNA\test", Path.GetPathRoot(root)! + "Example");
string[] ordinary =
[
    image, "Add-Type -AssemblyName System.Drawing", "[Math]::Round(1.234,2)", "[math]::Abs(-1)",
    "[Math]::Max([Math]::Floor(1.2), [Math]::Ceiling(2.3))", "[System.MathF]::Sqrt(4)",
    "[double]::IsNaN($n)", "[int]::Parse('12')", "[decimal]::Divide(1,2)", "[Convert]::ToInt32(42)",
    "[DateTime]::Parse('2024-12-31').AddDays(1).ToString('yyyy')", "[TimeSpan]::FromMinutes(5)",
    "[string]::Join(',', $names)", "[string]::IsNullOrWhiteSpace($x)", "[char]::IsDigit('3')",
    "' test '.TrimStart().TrimEnd().ToUpperInvariant().Substring(1)", "$s.LastIndexOf('.')",
    "$snap1 = @{}; $snap1.ContainsKey($_.Id)", "$array.GetLength(0)", "$data.GetType().GetProperties()",
    "[regex]::Matches('abc','a')", "[System.Text.RegularExpressions.Regex]::Escape('a')",
    "[IO.Path]::GetFileName('report.csv')", "[IO.File]::Exists('README.md')",
    "$f = [IO.File]::OpenRead('README.md'); $f.Close()", "[Text.Encoding]::UTF8.GetBytes('한글')",
    "Get-Content README.md -Encoding UTF8", "rg remove .", "git status", "git diff --stat",
    "$table.Clone()", "[System.Diagnostics.Stopwatch]::StartNew()", "Get-Content src/TokenCounter.cs",
    "Get-Content App.config", "function Measure-Count { param($s) $s.Length }; Measure-Count test",
    "& git status", "git worktree list", "git submodule status", "git switch main", "git -C . status",
    "dotnet publish -c Release", "Remove-Item temp.txt -WhatIf", "Remove-Variable temp",
    @"reg query HKCU\Software", "Set-Content $path -Value demo", "[IO.File]::ReadAllText($file)",
    "$obj.Round(1)", "[Other]::Round(1)", "$img.Dispose()", "[Drawing.Image]::FromFile($file)",
    "[IO.File]::WriteAllText('a','b')", "$img.Save('a.png')", "git --version", "git remote get-url origin",
    "git restore --staged -- README.md", "git clean -nd", "git checkout main", "Get-Content .env.example",
    "Get-Content src/PasswordValidator.cs", "Remove-Item temp.txt -WhatIf:$true", "git config user.name"
];
(string Command, string Expected)[] risky =
[
    ("[math]::$name(1)", "Dynamic:$name"), ("& $cmd", "Dynamic:&"),
    ("[IO.File]::Delete('test')", "Delete:Delete"), ("[IO.File]::WriteAllText('../a','b')", "Write:WriteAllText"),
    ("$c = [Net.Http.HttpClient]::new(); $c.GetAsync('https://example.org')", "Network:GetAsync"),
    ("[Diagnostics.Process]::Start('foo')", "Execution:Start"),
    ("Remove-Item -WhatIf:$false demo", "Delete:Remove-Item"), ("Remove-Item '-WhatIf'", "Delete:Remove-Item"),
    ("function demo { Remove-Item a }", "Delete:Remove-Item"), ("& 'Remove-Item' demo", "Delete:Remove-Item"),
    ("Copy-Item README.md ../copy.md", "Write:Copy-Item"), ("git -C . push", "Network:git push"),
    ("git checkout -- README.md", "Git:git checkout"), ("git switch --force main", "Git:git switch"),
    ("git clean -fd", "Delete:git clean -fd"), ("dotnet nuget push file", "Network:dotnet push"),
    ("Get-Content .env", "SensitiveData:.env"), ("Get-Content access_token.json", "SensitiveData:access_token.json"),
    ("Add-Type -Path 'library.dll'", "Execution:Add-Type"), ("Add-Type -AssemblyName $assembly", "Execution:Add-Type"),
    ("Add-Type -TypeDefinition 'class Sample {}'", "Execution:Add-Type"),
    (@"[Drawing.Image]::FromFile('\\server\share\a.png')", "Network:FromFile"),
    ("[IO.File]::ReadAllText('.env')", "SensitiveData:ReadAllText"),
    ("[Math]::Min($HOME.Length,2)", "Home:$HOME"),
    ("[String]::Join(',', $(Remove-Item demo))", "Delete:Remove-Item"),
    ("git reset --hard", "Git:git reset --hard"), ("Get-Content 'unfinished", "Parse:"),
    ("Remove-Item demo; Get-Content 'unfinished", "Delete:Remove-Item"),
    ("git reset --hard; (", "Git:git reset --hard"), ("Get-Content \"$Home\\x\"; (", "Home:$Home"),
    ("Write-Output 'Remove-Item'; (", "Parse:"), ("Get-Content ./remove.txt; (", "Parse:"),
    ("Get-Content README.md -Encoding UTF8; (", "Parse:"), ("curl https://example.org; (", "Network:curl"),
    ("Add-Type -Path 'a.dll'; [Diagnostics.Process]::Start('x'); $obj.Invoke(); $obj.invoke(); $Home",
        "Execution:Add-Type, Start, Invoke|Home:$Home")
];
foreach (bool forceWorker in new[] { false, true })
{
    if (forceWorker) local.SetValue(null, 1);
    foreach (var (input, expected) in ordinary.Select(s => (s, "")).Concat(risky))
    {
        var task = (Task)classify.Invoke(null, [input, root, CancellationToken.None])!;
        await task;
        var results = (object[])task.GetType().GetProperty("Result")!.GetValue(task)!;
        string actual = string.Join("|", results.Select(r =>
            $"{r.GetType().GetProperty("Kind")!.GetValue(r)}:{r.GetType().GetProperty("Keyword")!.GetValue(r)}"));
        if (actual != expected) throw new Exception($"{input} expected {expected}, got {actual}");
        string Route(string command, bool fast, bool ai) =>
            route.Invoke(null, [results, command, root, fast, ai, null])!.ToString()!;
        if (expected == "Parse:")
        {
            if (Route(input, true, true) != "Review" || Route(input, true, false) != "Manual" ||
                Route("pwd", true, true) != "Safe" || Route("pwd", false, true) != "Review")
                throw new Exception("Unexpected fallback route");
        }
        else if (expected != "" && Route("pwd", true, true) != "HighRisk")
            throw new Exception($"High risk must take priority: {input}");
        if (expected == "" && Route(input, false, true) != "Review")
            throw new Exception($"Expected ordinary AI review: {input}");
        if (input == image && (bool)safe.Invoke(null, [input, root, null])!) throw new Exception("Image requires normal review");
        if (input == risky[^1].Command)
        {
            var runs = (IEnumerable<(string Text, bool Highlight)>)parts.Invoke(null, [input, results])!;
            string matches = string.Join("|", runs.Where(r => r.Highlight).Select(r => r.Text));
            if (matches != "Add-Type|Start|Invoke|invoke|$Home") throw new Exception(matches);
        }
    }
    if (!forceWorker && (int)local.GetValue(null)! != 0) throw new Exception("Local API failed");
    Console.WriteLine($"{(forceWorker ? "Worker" : "Default")}: {ordinary.Length + risky.Length} passed");
}
