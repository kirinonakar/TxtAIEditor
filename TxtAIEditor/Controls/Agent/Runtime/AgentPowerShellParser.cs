using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TxtAIEditor.Controls
{
    // Both local and out-of-process parsing project only the fields used by the risk rules.
    internal sealed record PowerShellNode
    {
        public required string Kind { get; init; }
        public required int Start { get; init; }
        public required string Text { get; init; }
        public int Parent { get; init; } = -1;
        public string? Name { get; init; }
        public string? Operator { get; init; }
        public string? Receiver { get; init; }
        public int? AssignedCall { get; init; }
        public bool Static { get; init; }
        public bool Splatted { get; init; }
        public bool IsVariable { get; init; }
        public PowerShellNode? Argument { get; init; }
        public PowerShellNode[] Elements { get; init; } = [];
    }

    internal static class AgentPowerShellParser
    {
        internal static readonly string PowerShell7 = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7");

        // The host receives only this fixed program. User input is data on stdin, never
        // part of the program, the process arguments, or a script block to execute.
        private const string Program = """
            $ErrorActionPreference = 'Stop'
            $ProgressPreference = 'SilentlyContinue'
            function Node($a) {
                $n = @{ Kind = $a.GetType().Name; Start = $a.Extent.StartOffset; Text = $a.Extent.Text }
                switch ($n.Kind) {
                    'CommandAst' {
                        $n.Name = $a.GetCommandName()
                        $n.Operator = $a.InvocationOperator.ToString()
                        $n.Elements = @(foreach ($e in $a.CommandElements) { Node $e })
                    }
                    'CommandParameterAst' {
                        $n.Name = $a.ParameterName
                        if ($null -ne $a.Argument) { $n.Argument = Node $a.Argument }
                    }
                    'StringConstantExpressionAst' { $n.Name = $a.Value }
                    'ArrayLiteralAst' {
                        $n.Elements = @(foreach ($e in $a.Elements) {
                            if ($e -is [System.Management.Automation.Language.StringConstantExpressionAst]) { Node $e }
                            else { @{ Kind = $e.GetType().Name; Start = $e.Extent.StartOffset; Text = $e.Extent.Text } }
                        })
                    }
                    'FileRedirectionAst' {
                        $n.Operator = if ($a.Append) { '>>' } else { '>' }
                        $n.Argument = Node $a.Location
                    }
                    'VariableExpressionAst' {
                        $n.Name = $a.VariablePath.UserPath
                        $n.IsVariable = $a.VariablePath.IsVariable
                        $n.Splatted = $a.Splatted
                    }
                    'UsingStatementAst' { $n.Name = $a.UsingStatementKind.ToString() }
                    'AssignmentStatementAst' {
                        if ($a.Left -is [System.Management.Automation.Language.VariableExpressionAst]) {
                            $n.Name = $a.Left.VariablePath.UserPath
                            if ($a.Operator -eq 'Equals' -and $a.Parent.GetType().Name -eq 'NamedBlockAst' -and
                                $null -eq $a.Parent.Parent.Parent -and
                                $a.Right.Expression -is [System.Management.Automation.Language.InvokeMemberExpressionAst]) {
                                $n.AssignedCall = $a.Right.Expression.Extent.StartOffset
                            }
                        }
                    }
                    'InvokeMemberExpressionAst' {
                        $n.Static = $a.Static
                        $n.Argument = Node $a.Member
                        if ($a.Expression -is [System.Management.Automation.Language.TypeExpressionAst]) {
                            $n.Name = $a.Expression.TypeName.FullName
                        } elseif ($a.Expression -is [System.Management.Automation.Language.VariableExpressionAst]) {
                            $n.Receiver = $a.Expression.VariablePath.UserPath
                        }
                        $n.Elements = @(foreach ($arg in $a.Arguments) {
                            if ($arg -is [System.Management.Automation.Language.StringConstantExpressionAst]) { Node $arg }
                            else { @{ Kind = $arg.GetType().Name; Start = $arg.Extent.StartOffset; Text = $arg.Extent.Text } }
                        })
                    }
                }
                return $n
            }
            $kinds = 'CommandAst','FileRedirectionAst','InvokeMemberExpressionAst','VariableExpressionAst',
                     'UsingStatementAst','FunctionDefinitionAst','TypeDefinitionAst','AssignmentStatementAst'
            while ($null -ne ($line = [Console]::ReadLine())) {
                $tree = $line.StartsWith('tree:')
                if ($tree) { $line = $line.Substring(5) }
                $source = [Text.Encoding]::Unicode.GetString([Convert]::FromBase64String($line))
                $tokens = $errorsFound = $null
                $ast = [System.Management.Automation.Language.Parser]::ParseInput($source,[ref]$tokens,[ref]$errorsFound)
                if ($errorsFound.Count) { [Console]::WriteLine('ERROR'); continue }
                if ($tree) {
                    if ($null -ne $ast.ScriptRequirements) { [Console]::WriteLine('ERROR'); continue }
                    $indices = @{}
                    $nodes = @(foreach ($a in $ast.FindAll({$true}, $true)) {
                        $kind = $a.GetType().Name
                        $parent = if ($null -eq $a.Parent) { -1 } else { $indices[$a.Parent] }
                        $indices[$a] = $indices.Count
                        $n = @{ Kind = $kind; Parent = $parent; Start = $a.Extent.StartOffset; Text = $a.Extent.Text }
                        switch ($kind) {
                            'CommandAst' { $n.Name = $a.GetCommandName(); $n.Operator = $a.InvocationOperator.ToString() }
                            'CommandParameterAst' { $n.Name = $a.ParameterName }
                            'StringConstantExpressionAst' { $n.Name = $a.Value }
                            'VariableExpressionAst' { $n.Name = $a.VariablePath.UserPath; $n.Splatted = $a.Splatted }
                            'AssignmentStatementAst' { $n.Operator = $a.Operator.ToString() }
                            'BinaryExpressionAst' { $n.Operator = $a.Operator.ToString() }
                            'UnaryExpressionAst' { $n.Operator = $a.TokenKind.ToString() }
                        }
                        $n
                    })
                } else {
                $nodes = @(
                    if ($null -ne $ast.ScriptRequirements) {
                        foreach ($t in $tokens) {
                            if ($t.Kind -eq 'Comment' -and $t.Text -like '#requires*') { Node $t }
                        }
                    }
                    foreach ($a in $ast.FindAll({param($item) $item.GetType().Name -in $kinds}, $true)) { Node $a }
                )
                }
                $json = ConvertTo-Json -InputObject $nodes -Depth 12 -Compress
                [Console]::WriteLine([Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($json)))
            }
            """;

        private static readonly SemaphoreSlim Gate = new(1, 1);
        private static Process? _host;
        private static readonly Timer Idle = new(_ =>
        {
            if (!Gate.Wait(0)) return;
            try { Stop(); }
            finally { Gate.Release(); }
        });

        private static Process Start()
        {
            string shell = Path.Combine(PowerShell7, "pwsh.exe");
            if (!Path.IsPathFullyQualified(shell) || !File.Exists(shell))
                shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

            string directory = Path.GetDirectoryName(shell)!;
            var start = new ProcessStartInfo(shell)
            {
                WorkingDirectory = directory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                StandardInputEncoding = Encoding.ASCII,
                StandardOutputEncoding = Encoding.ASCII
            };
            start.Environment["PSModulePath"] = Path.Combine(directory, "Modules");
            start.Environment["POWERSHELL_TELEMETRY_OPTOUT"] = "1";
            start.ArgumentList.Add("-NoLogo");
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-NonInteractive");
            start.ArgumentList.Add("-EncodedCommand");
            start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(Program)));
            return Process.Start(start) ?? throw new IOException("PowerShell parser unavailable.");
        }

        private static void Stop()
        {
            using var host = _host;
            _host = null;
            if (host == null) return;
            try { if (!host.HasExited) host.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }

        internal static async Task<PowerShellNode[]?> ParseAsync(string command, CancellationToken cancellationToken, bool tree = false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (InstalledPowerShellParser.TryParse(command, out var nodes, tree)) return nodes;

            await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                Idle.Change(Timeout.Infinite, Timeout.Infinite);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                if (_host is { HasExited: true }) Stop();
                var host = _host ??= Start();
                string data = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
                if (tree) data = "tree:" + data;
                await host.StandardInput.WriteLineAsync(data).WaitAsync(timeout.Token).ConfigureAwait(false);
                string? result = await host.StandardOutput.ReadLineAsync().WaitAsync(timeout.Token).ConfigureAwait(false);
                if (result == "ERROR") return null;
                if (string.IsNullOrEmpty(result)) throw new IOException("Missing parser response.");
                return JsonSerializer.Deserialize<PowerShellNode[]>(Convert.FromBase64String(result));
            }
            catch (Exception)
            {
                // Never reuse a pipe after a cancelled or incomplete request.
                Stop();
                cancellationToken.ThrowIfCancellationRequested();
                return null;
            }
            finally
            {
                Idle.Change(15000, Timeout.Infinite);
                Gate.Release();
            }
        }
    }
}
