using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace TxtAIEditor.Controls
{
    // The approved argv is passed directly to ProcessStartInfo, never back through a shell.
    internal sealed record AgentSafeNativeCommand(string Executable, IReadOnlyList<string> Arguments, bool IsGit)
    {
        internal static AgentSafeNativeCommand? Create(string verb, List<string> args, string root,
            Func<string, string?>? resolveExternalRead = null)
        {
            bool git = verb == "git";
            var argv = git ? GitArguments(args, root) : RgArguments(args, root, resolveExternalRead);
            if (argv == null) return null;

            string? exe = FindInstalledTool(verb, root);
            return exe == null ? null : new(exe, argv, git);
        }

        private static string? FindInstalledTool(string verb, string root)
        {
            // Never search the working directory or execute a workspace-supplied shim.
            string scoop = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop");
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string[] installs =
            [
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Path.Combine(local, "Programs"), Path.Combine(local, "Microsoft", "WinGet", "Packages"),
                Path.Combine(scoop, "apps")
            ];
            foreach (string entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                string dir = entry.Trim().Trim('"');
                if (!Path.IsPathFullyQualified(dir) || dir.StartsWith('\\') ||
                    new DriveInfo(Path.GetPathRoot(dir)!).DriveType != DriveType.Fixed) continue;
                string path = Path.GetFullPath(verb + ".exe", dir);
                if (!File.Exists(path)) continue;
                if (dir.Equals(Path.Combine(scoop, "shims"), StringComparison.OrdinalIgnoreCase))
                    path = Path.Combine(scoop, "apps", verb == "rg" ? @"ripgrep\current\rg.exe" : @"git\current\cmd\git.exe");
                string exe = AgentWorkspaceFileResolver.ResolvePhysicalPath(path);
                if (!File.Exists(exe) || !Path.GetFileName(exe).Equals(verb + ".exe", StringComparison.OrdinalIgnoreCase) ||
                    AgentWorkspaceFileResolver.IsInsidePhysicalRoot(root, exe) ||
                    !installs.Any(folder => Path.IsPathFullyQualified(folder) &&
                        AgentWorkspaceFileResolver.IsInsidePhysicalRoot(folder, exe))) return null;
                return exe;
            }
            return null;
        }

        private static List<string>? RgArguments(List<string> args, string root, Func<string, string?>? resolveExternalRead)
        {
            var argv = new List<string> { "--no-config", "--no-follow", "--no-ignore-parent", "--no-ignore-global" };
            bool files = false;
            string? pattern = null;
            var paths = new List<string>();
            bool options = true;
            for (int i = 0; i < args.Count; i++)
            {
                string arg = args[i];
                if (options && arg == "--")
                {
                    options = false;
                    continue;
                }
                if (options && arg.StartsWith('-'))
                {
                    if (arg == "--files") files = true;
                    else if (arg is "-g" or "--glob" or "-t" or "--type" or "-m" or "--max-count" or
                             "-A" or "-B" or "-C" or "--context" or "--max-depth" or "-e" or "--regexp")
                    {
                        if (++i >= args.Count) return null;
                        string value = args[i];
                        if (arg is "-e" or "--regexp")
                        {
                            if (files || pattern != null) return null;
                            pattern = value;
                            continue;
                        }

                        bool valid = arg switch
                        {
                            "-g" or "--glob" => AgentPowerShellSafety.IsFileFilter(value) && !value.StartsWith('-'),
                            "-t" or "--type" => Regex.IsMatch(value, @"\A[a-zA-Z0-9_]+\z"),
                            _ => Regex.IsMatch(value, @"\A[0-9]{1,6}\z")
                        };
                        if (!valid) return null;
                        argv.Add(arg);
                        argv.Add(value);
                        continue;
                    }
                    else if (arg is not ("--no-config" or "--line-number" or "--ignore-case" or "--smart-case" or
                        "--fixed-strings" or "--word-regexp" or "--count" or "--files-with-matches" or
                        "--no-heading" or "--only-matching" or "--column" or "--stats" or "--color=never") &&
                        !Regex.IsMatch(arg, @"\A-[niSFwxlcoH]+\z")) return null;

                    argv.Add(arg);
                }
                else if (!files && pattern == null) pattern = arg;
                else
                {
                    if (arg == "-") return null;
                    if (resolveExternalRead != null)
                    {
                        if (resolveExternalRead(arg) is not { } path) return null;
                        paths.Add(path);
                    }
                    else
                    {
                        if (!AgentPowerShellSafety.IsLocalWorkspacePath(root, arg)) return null;
                        paths.Add(arg);
                    }
                }
            }
            if (files == (pattern != null)) return null;

            // Apply exclusions last so a user-supplied include glob cannot undo them.
            foreach (string name in AgentPowerShellSafety.SensitiveNames)
            {
                argv.Add("--iglob=!" + name);
                argv.Add("--iglob=!**/" + name + "/**");
            }
            if (pattern != null)
            {
                argv.Add("-e");
                argv.Add(pattern);
            }
            argv.Add("--");
            if (paths.Count == 0) paths.Add(".");
            argv.AddRange(paths);
            return argv;
        }

        private static List<string>? GitArguments(List<string> args, string root)
        {
            if (args.Count == 0 || args[0] is not ("status" or "diff")) return null;
            bool diff = args[0] == "diff";
            var argv = new List<string>
            {
                "--no-pager", "--no-optional-locks", "--no-lazy-fetch",
                "-c", "core.fsmonitor=false", "-c", "core.hooksPath=NUL", "-c", "diff.autoRefreshIndex=false",
                "-c", "core.excludesFile=NUL", "-c", "core.attributesFile=NUL", args[0], "--ignore-submodules=all"
            };
            if (diff) argv.AddRange(new[] { "--no-ext-diff", "--no-textconv" });
            var paths = new List<string>();
            bool options = true;
            foreach (string arg in args.Skip(1))
            {
                if (options && arg == "--")
                {
                    options = false;
                    continue;
                }
                if (options && arg.StartsWith('-'))
                {
                    bool allowed = diff
                        ? arg is "--stat" or "--name-only" or "--name-status" or "--shortstat" or "--numstat" or
                            "--check" or "--cached" or "--staged" or "--no-color" or "--no-renames" or
                            "-p" or "--patch" or "-w" or "--ignore-space-change" or "--ignore-all-space" ||
                            Regex.IsMatch(arg, @"\A(-U|--unified=)[0-9]{1,4}\z")
                        : arg is "-s" or "-b" or "-sb" or "-bs" or "--short" or "--branch" or "--porcelain" or
                            "--porcelain=v1" or "--porcelain=v2" or "-uno" or "--untracked-files=no" or
                            "--untracked-files=normal" or "--untracked-files=all";
                    if (!allowed) return null;
                    argv.Add(arg);
                }
                else
                {
                    if (!AgentPowerShellSafety.IsLocalWorkspacePath(root, arg)) return null;
                    paths.Add(":(literal)" + Path.GetRelativePath(root, Path.GetFullPath(arg, root)).Replace('\\', '/'));
                }
            }
            if (!HasSimpleRepository(root, out bool hasAutoCrlf)) return null;
            // System config is disabled. Preserve the usual Git for Windows checkout
            // convention unless the repository explicitly specifies its own conversion.
            if (!hasAutoCrlf) argv.InsertRange(3, new[] { "-c", "core.autocrlf=true" });
            argv.Add("--");
            argv.AddRange(paths);
            if (diff)
            {
                foreach (string name in AgentPowerShellSafety.SensitiveNames)
                {
                    argv.Add(":(exclude,glob,icase)**/" + name);
                    argv.Add(":(exclude,glob,icase)**/" + name + "/**");
                }
            }
            return argv;
        }

        // Only ordinary repositories rooted here. Do not let local config supply includes,
        // clean filters, external drivers or alternate worktrees even for a read operation.
        private static bool HasSimpleRepository(string root, out bool hasAutoCrlf)
        {
            hasAutoCrlf = false;
            string git = Path.Combine(root, ".git");
            AgentWorkspaceFileResolver.VerifyPhysicalPath(git);
            if (!Directory.Exists(git)) return false;
            foreach (string entry in new[] { "config", "HEAD", "index", "objects", "refs", "info", "commondir",
                         "config.worktree", "objects/info/alternates", "objects/info/http-alternates" })
            {
                string path = Path.GetFullPath(entry, git);
                AgentWorkspaceFileResolver.VerifyPhysicalPath(path);
                if ((entry is "commondir" or "config.worktree" or "objects/info/alternates" or "objects/info/http-alternates")
                    && File.Exists(path)) return false;
            }
            string config = Path.Combine(git, "config");
            if (new FileInfo(config).Length > 65536 || !File.Exists(Path.Combine(git, "HEAD"))) return false;
            foreach (string line in File.ReadLines(config))
            {
                string value = line.Trim();
                if (value.StartsWith("autocrlf", StringComparison.OrdinalIgnoreCase)) hasAutoCrlf = true;
                if (value.Contains('\0') || value.EndsWith('\\')) return false;
                if (value.Length == 0 || value.StartsWith('#') || value.StartsWith(';')) continue;
                if (!Regex.IsMatch(value,
                    """\A(?:\[core\]|\[(?:remote|branch) "[^"\\]+"\]|(?:repositoryformatversion|filemode|bare|logallrefupdates|symlinks|ignorecase|autocrlf|url|fetch|remote|merge|vscode-merge-base)\s*=.*)\z""",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return false;
            }
            return true;
        }

        internal static void ConfigureGitEnvironment(ProcessStartInfo startInfo)
        {
            foreach (string name in startInfo.Environment.Keys.Where(k =>
                k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
                startInfo.Environment.Remove(name);
            startInfo.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            startInfo.Environment["GIT_CONFIG_GLOBAL"] = "NUL";
            startInfo.Environment["GIT_ATTR_NOSYSTEM"] = "1";
            startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
            startInfo.Environment["GIT_ALLOW_PROTOCOL"] = "";
            startInfo.Environment["GIT_DIR"] = Path.Combine(startInfo.WorkingDirectory, ".git");
            startInfo.Environment["GIT_WORK_TREE"] = startInfo.WorkingDirectory;
        }
    }
}
