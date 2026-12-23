using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TxtAIEditor.Controls
{
    // A small literal grammar, never a shell program. Unknown flags/stages fail closed.
    internal sealed class RgCommandPlan
    {
        private const string ArchiveExtensions = "zip,7z,rar,tar,gz,bz2,xz,zst,tgz,tbz,tbz2,jar,xpi,kra,snagx,als,lz4,br";
        private static readonly HashSet<string> Switches = new(StringComparer.Ordinal)
        {
            "--no-config", "--files", "--hidden", "--no-hidden", "--no-ignore", "--no-ignore-vcs",
            "--no-ignore-parent", "--no-ignore-global", "--no-ignore-dot", "--ignore-case", "--case-sensitive",
            "--smart-case", "--fixed-strings", "--line-number", "--no-line-number", "--with-filename",
            "--no-filename", "--only-matching", "--invert-match", "--word-regexp", "--line-regexp",
            "--count", "--count-matches", "--files-with-matches", "--files-without-match", "--quiet",
            "--json", "--vimgrep", "--heading", "--no-heading", "--trim", "--stats", "--no-messages",
            "--text", "--binary", "--multiline", "--multiline-dotall", "--pcre2",
            "--crlf", "--null", "--null-data", "--byte-offset", "--column", "--passthru",
            "--line-buffered", "--block-buffered", "--no-unicode", "--unicode", "--type-list",
            "--help", "--version", "--no-require-git", "--glob-case-insensitive", "--ignore-file-case-insensitive",
            "--max-columns-preview", "--no-max-columns-preview"
        };
        private static readonly HashSet<string> ValueOptions = new(StringComparer.Ordinal)
        {
            "--regexp", "--file", "--glob", "--iglob", "--type", "--type-not", "--type-add", "--type-clear",
            "--max-count", "--max-depth", "--max-filesize", "--max-columns", "--after-context", "--before-context",
            "--context", "--context-separator", "--field-match-separator", "--field-context-separator",
            "--color", "--colors", "--encoding", "--engine", "--threads", "--sort", "--sortr",
            "--replace", "--ignore-file", "--path-separator", "--regex-size-limit", "--dfa-size-limit"
        };
        private const string ShortSwitches = "nNiIsSFwxcClqovHh0aUbupP.";
        private const string ShortValues = "egtfmABCjMTr";
        private readonly List<Func<IEnumerable<string>, IEnumerable<string>>> _filters = new();
        private readonly List<(Func<string, bool>? Match, int Count)> _streamStages = new();
        internal bool StreamsOutput => _centerPreview || _streamStages.Count != 0;
        private bool _centerPreview;
        private Regex? _lastPositiveFilter;
        private Dictionary<string, (int Prefix, int Start, int Length)>? _bufferedSpans;
        internal bool HasFilters => _filters.Count > 0;
        internal List<string> Arguments { get; } = new() { "--no-config" };
        private int? _patternIndex;

        internal bool TryRepairEscapedParentheses(string result)
        {
            // Retry only a rejected positional regex. Valid literal backslashes,
            // fixed strings, option values and authorized paths stay untouched.
            if (_patternIndex is not int index ||
                !result.Contains("\n[stderr]\nrg: regex parse error:", StringComparison.Ordinal) ||
                !result.Contains("error: unclosed group", StringComparison.Ordinal) ||
                !result.EndsWith("[exit_code] 2", StringComparison.Ordinal)) return false;
            string pattern = Arguments[index];
            string repaired = Regex.Replace(pattern, @"(?<!\\)\\\\(?=[()])", @"\");
            if (pattern == repaired) return false;
            Arguments[index] = repaired;
            return true;
        }
        internal string? ScopeNote { get; private set; }
        private readonly List<string> _excludedExplicitPaths = new();
        private readonly List<PathArgument> _pathArguments = new();
        private IReadOnlyCollection<string>? _resolvedReadPaths;

        private readonly record struct PathArgument(int Index, int ValueOffset, string Value);
        private readonly record struct IncludeGlob(int Index, bool Inline, string Prefix, bool IgnoreCase, string Value);

        internal async Task<bool> AuthorizeReadPathsAsync(string workspaceRoot, AgentWorkspaceFileResolver workspace,
            CancellationToken cancellationToken)
        {
            var resolvedPaths = new Dictionary<string, string>(StringComparer.Ordinal);
            bool hasExternalPaths = false;
            foreach (PathArgument path in _pathArguments)
            {
                if (!resolvedPaths.TryGetValue(path.Value, out string? resolved))
                {
                    resolved = await workspace.ResolveSearchReadPathAsync(path.Value, cancellationToken).ConfigureAwait(false);
                    resolvedPaths.Add(path.Value, resolved);
                }

                bool isExternal = !AgentWorkspaceFileResolver.IsInsidePhysicalRoot(workspaceRoot, resolved);
                hasExternalPaths |= isExternal;
                if (isExternal || !string.Equals(resolved, Path.GetFullPath(path.Value, workspaceRoot), StringComparison.Ordinal))
                {
                    Arguments[path.Index] = Arguments[path.Index][..path.ValueOffset] + resolved;
                }
            }
            _resolvedReadPaths = resolvedPaths.Values;
            return hasExternalPaths;
        }

        internal void ValidateExplicitPaths(string workspaceRoot, Action<string> validatePath)
        {
            if (_resolvedReadPaths != null)
            {
                foreach (string path in _resolvedReadPaths)
                {
                    AgentWorkspaceFileResolver.VerifyPhysicalPath(path);
                }
                return;
            }
            foreach (PathArgument path in _pathArguments)
            {
                validatePath(path.Value);
            }
            foreach (string path in _excludedExplicitPaths)
            {
                // ripgrep bypasses glob exclusions for explicit file operands.
                // Preserve real directories whose names happen to have an excluded suffix.
                if (!Directory.Exists(Path.GetFullPath(path, workspaceRoot)))
                    throw new ArgumentException("The explicit file is outside the default rga scope: " + path +
                        ". Set includeNotebooks=true for .ipynb or includeArchives=true for archives.");
            }
        }

        internal static RgCommandPlan Parse(string input, bool rga = false,
            bool includeNotebooks = false, bool includeArchives = false, string? workspaceRoot = null)
        {
            var stages = Tokenize(input);
            var plan = new RgCommandPlan();
            plan._centerPreview = !rga;
            if (!rga) plan.Arguments.Add("--max-columns-preview");
            if (rga)
            {
                // rga extracts its own flags even after -- or in an rg option value.
                if (stages.SelectMany(stage => stage).Any(arg => arg.StartsWith("--rga-", StringComparison.Ordinal)))
                    throw new ArgumentException("rga configuration options are not allowed.");
                plan.Arguments.Insert(0, "--rga-config-file=" + Path.Combine(AppContext.BaseDirectory, "Assets", "SafeRgaConfig.json"));
                // User -M/--max-columns and preview switches later in argv override these defaults.
                plan.Arguments.Add("--max-columns=300");
                plan.Arguments.Add("--max-columns-preview");
            }
            bool positionalOnly = false;
            int? optionInsertionIndex = null;
            var positionalArguments = new List<PathArgument>();
            var includeGlobs = new List<IncludeGlob>();
            bool hasExplicitPattern = false;
            bool listsFiles = false;
            List<string> arguments = stages[0];
            for (int i = 0; i < arguments.Count; i++)
            {
                string arg = arguments[i];
                if (positionalOnly || !arg.StartsWith('-') || arg == "-")
                {
                    positionalArguments.Add(new PathArgument(plan.Arguments.Count, 0, arg));
                    plan.Arguments.Add(arg);
                    continue;
                }
                if (arg == "--")
                {
                    positionalOnly = true;
                    optionInsertionIndex = plan.Arguments.Count;
                    plan.Arguments.Add(arg);
                    continue;
                }
                bool takesValue = false;
                bool inlineValue = false;
                int pathValueOffset = 0;
                bool readsPath = false;
                bool acceptsStdin = false;
                int globOffset = -1;
                string globPrefix = "";
                if (arg.StartsWith("--", StringComparison.Ordinal))
                {
                    int equal = arg.IndexOf('=');
                    string name = equal < 0 ? arg : arg[..equal];
                    // Plain output is already the default. Internal match markers
                    // are removed before any downstream filter sees the line.
                    if (!rga && name == "--color" && (equal < 0 ? arguments.ElementAtOrDefault(i + 1) : arg[(equal + 1)..]) is "never" or "auto")
                    {
                        if (equal < 0) i++;
                        continue;
                    }
                    if (name is "--max-columns" or "--json" or "--null-data" or "--null" or "--files" or
                        "--files-with-matches" or "--files-without-match" or "--count" or "--count-matches" or
                        "--color" or "--colors" or "--help" or "--version" or "--type-list")
                        plan._centerPreview = false;
                    hasExplicitPattern |= name is "--regexp" or "--file";
                    listsFiles |= name == "--files";
                    takesValue = ValueOptions.Contains(name);
                    inlineValue = equal >= 0;
                    readsPath = name is "--file" or "--ignore-file";
                    acceptsStdin = name == "--file";
                    if (name is "--glob" or "--iglob") globOffset = equal + 1;
                    if (readsPath && inlineValue) pathValueOffset = equal + 1;
                    if (!takesValue && (!Switches.Contains(name) || inlineValue))
                        throw new ArgumentException($"Option is not allowed: {name}");
                }
                else
                {
                    for (int j = 1; j < arg.Length; j++)
                    {
                        if (ShortValues.Contains(arg[j]))
                        {
                            if (arg[j] == 'M') plan._centerPreview = false;
                            hasExplicitPattern |= arg[j] is 'e' or 'f';
                            takesValue = true;
                            inlineValue = j + 1 < arg.Length;
                            readsPath = arg[j] == 'f';
                            acceptsStdin = readsPath;
                            if (arg[j] == 'g')
                            {
                                globOffset = inlineValue && arg[j + 1] == '=' ? j + 2 : j + 1;
                                if (j > 1) globPrefix = arg[..j];
                            }
                            if (readsPath && inlineValue) pathValueOffset = arg[j + 1] == '=' ? j + 2 : j + 1;
                            break;
                        }
                        if (arg[j] is 'c' or 'l' or '0' or 'h') plan._centerPreview = false;
                        if (!ShortSwitches.Contains(arg[j]))
                            throw new ArgumentException($"Option is not allowed: -{arg[j]}");
                    }
                }
                plan.Arguments.Add(arg);
                if (takesValue && !inlineValue)
                {
                    if (++i == arguments.Count) throw new ArgumentException($"Missing value for {arg}.");
                    plan.Arguments.Add(arguments[i]);
                }
                if (readsPath)
                {
                    string pathValue = plan.Arguments[^1][pathValueOffset..];
                    if (!acceptsStdin || pathValue != "-")
                        plan._pathArguments.Add(new PathArgument(plan.Arguments.Count - 1, pathValueOffset, pathValue));
                }
                if (!rga && globOffset >= 0)
                {
                    string glob = inlineValue ? arg[globOffset..] : arguments[i];
                    if (!glob.StartsWith('!'))
                        includeGlobs.Add(new IncludeGlob(plan.Arguments.Count - (inlineValue ? 1 : 2),
                            inlineValue, globPrefix, arg.StartsWith("--iglob", StringComparison.Ordinal), glob));
                }
            }
            if (!rga && !hasExplicitPattern && !listsFiles && positionalArguments.Count > 0)
                plan._patternIndex = positionalArguments[0].Index;
            var searchPaths = positionalArguments.Skip(hasExplicitPattern || listsFiles ? 0 : 1).Where(path => path.Value != "-").ToArray();
            if (!rga && searchPaths.Any(path => path.Value.IndexOfAny(['*', '?']) >= 0))
                searchPaths = plan.NormalizeWildcards(searchPaths, includeGlobs, workspaceRoot ?? Environment.CurrentDirectory);
            plan._pathArguments.AddRange(searchPaths);
            if (rga)
            {
                var scopeOptions = new List<string>();
                if (!includeNotebooks)
                    scopeOptions.Add("--iglob=!*.ipynb");
                else
                    // Search notebook JSON literally instead of using incompatible pandoc readers.
                    // This pre-glob is app-owned; user preprocessor/executable options remain blocked.
                    scopeOptions.Add("--pre-glob=!*.[iI][pP][yY][nN][bB]");
                if (!includeArchives)
                    scopeOptions.Add("--iglob=!*.{" + ArchiveExtensions + "}");
                foreach (PathArgument path in searchPaths)
                {
                    string extension = Path.GetExtension(path.Value).TrimStart('.').ToLowerInvariant();
                    if ((!includeNotebooks && extension == "ipynb") ||
                        (!includeArchives && ArchiveExtensions.Split(',').Contains(extension, StringComparer.Ordinal)))
                        plan._excludedExplicitPaths.Add(path.Value);
                }
                // Apply the explicit scope after user globs, before a real -- delimiter.
                // A regex/option value equal to -- must not be mistaken for that delimiter.
                plan.Arguments.InsertRange(optionInsertionIndex ?? plan.Arguments.Count, scopeOptions);
                plan.ScopeNote = "[rga_scope] " +
                    (includeNotebooks ? "Notebooks included as raw JSON. " : "Notebooks excluded (includeNotebooks=false). ") +
                    (includeArchives ? "Archives included." : "Archives excluded (includeArchives=false).");
            }
            foreach (List<string> stage in stages.Skip(1))
            {
                string kind = stage[0].ToLowerInvariant();
                if (kind == "rg")
                {
                    var (regex, invert) = ParseLineMatch(stage);
                    if (!invert) plan._lastPositiveFilter = regex;
                    bool match(string line) => regex.IsMatch(line) != invert;
                    if (plan.HasFilters)
                    {
                        if (plan._centerPreview) plan._bufferedSpans ??= new(StringComparer.Ordinal);
                        plan._filters.Add(lines => lines.Where(match));
                    }
                    else plan._streamStages.Add((match, 0));
                }
                else if (kind == "sort")
                    plan._filters.Add(ParseSort(stage));
                else if (kind == "sort-object" && stage.Count == 1)
                    plan._filters.Add(lines => lines.Order(StringComparer.Ordinal));
                else if (kind == "wc" && stage.Count == 2 && stage[1] == "-l")
                    plan._filters.Add(lines => new[] { lines.Count().ToString(CultureInfo.InvariantCulture) });
                else
                {
                    string? count = null;
                    if (kind is "head" or "tail")
                    {
                        count = stage.Count == 1 ? "10" : stage.Count == 2 ? stage[1] :
                            stage.Count == 3 && stage[1] == "-n" ? stage[2] : null;
                        if (stage.Count == 2 && count?.StartsWith('-') == true) count = count[1..];
                    }
                    else if ((kind is "select-object" or "select") && stage.Count == 3)
                    {
                        kind = stage[1].Equals("-First", StringComparison.OrdinalIgnoreCase) ? "head" :
                            stage[1].Equals("-Last", StringComparison.OrdinalIgnoreCase) ? "tail" : "invalid";
                        count = stage[2];
                    }
                    if (count == null || !int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out int size) ||
                        size < 0 || size > 100000 || kind is not ("head" or "tail"))
                        throw new ArgumentException("Unsupported pipeline. Use rg [-iFv] PATTERN, head/tail [N or -n N], sort [-t CHAR] [-k N] [-n] [-r], wc -l, or Select-Object -First/-Last N. Use run_powershell for other commands.");
                    if (kind == "head" && !plan.HasFilters) plan._streamStages.Add((null, size));
                    else plan._filters.Add(kind == "head" ? lines => lines.Take(size) : lines => lines.TakeLast(size));
                }
            }
            if (plan._centerPreview)
            {
                // Use rg's own match spans, including PCRE2 and multiple -e patterns.
                string[] markers = ["--color=always", "--colors=match:none", "--colors=match:fg:red"];
                plan.Arguments.InsertRange(1, markers);
                plan._patternIndex += markers.Length;
                for (int i = 0; i < plan._pathArguments.Count; i++)
                    plan._pathArguments[i] = plan._pathArguments[i] with { Index = plan._pathArguments[i].Index + markers.Length };
            }
            return plan;
        }

        private PathArgument[] NormalizeWildcards(PathArgument[] paths, List<IncludeGlob> includes, string root)
        {
            // rg combines positive globs with OR across all roots. Anchor each one
            // to its own operand so a second directory cannot widen the first.
            var globs = new HashSet<string>(StringComparer.Ordinal);
            var roots = new Dictionary<string, PathArgument>(StringComparer.Ordinal);
            var removed = new HashSet<int>();
            foreach (var path in paths)
            {
                string value = path.Value.Replace('\\', '/');
                int wildcard = value.IndexOfAny(['*', '?']);
                int split = wildcard < 0 ? value.Length : value.LastIndexOf('/', wildcard) + 1;
                string directory = split == 0 ? "." : value[..split];
                string pattern = wildcard < 0 ? "**/*" : value[split..];
                string full = Path.GetFullPath(directory, root);
                string relative = Path.GetRelativePath(root, full).Replace('\\', '/');
                if (relative.IndexOfAny(['[', ']', '{', '}']) >= 0 || pattern.Split('/').Contains(".."))
                    throw new ArgumentException("Use a literal directory and --glob for this search path.");
                string prefix = relative == "." ? "/" : "/" + relative.TrimEnd('/') + "/";
                if (includes.Count == 0) globs.Add("--glob=" + prefix + pattern);
                foreach (var include in includes)
                {
                    string glob = include.Value;
                    string option = include.IgnoreCase ? "--iglob=" : "--glob=";
                    if (pattern.EndsWith('*') && glob.StartsWith('*') && !glob.Contains('/'))
                        globs.Add(option + prefix + pattern[..^1] + glob);
                    else if (glob.StartsWith('*') && pattern.EndsWith(glob[1..], include.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                        globs.Add(option + prefix + pattern);
                    else
                        throw new ArgumentException("Use explicit directories and --glob instead of overlapping wildcard patterns.");
                }
                directory = Path.TrimEndingDirectorySeparator(directory);
                // Replacing an operand must never introduce a command option or stdin.
                if (directory.StartsWith('-')) directory = "./" + directory;
                Arguments[path.Index] = directory;
                if (!roots.TryAdd(full, path with { Value = directory })) removed.Add(path.Index);
            }

            // Keep option values paired and insert generated globs before any exclusions or --.
            foreach (var include in includes)
            {
                if (!include.Inline) removed.Add(include.Index + 1);
                if (include.Prefix.Length == 0) removed.Add(include.Index);
                else Arguments[include.Index] = include.Prefix;
            }
            int Shift(int index) => index + globs.Count - removed.Count(i => i < index);
            foreach (int index in removed.OrderDescending()) Arguments.RemoveAt(index);
            Arguments.InsertRange(1, globs);
            if (_patternIndex is int patternIndex) _patternIndex = Shift(patternIndex);
            for (int i = 0; i < _pathArguments.Count; i++)
                _pathArguments[i] = _pathArguments[i] with { Index = Shift(_pathArguments[i].Index) };
            return roots.Values.Select(path => path with { Index = Shift(path.Index) }).ToArray();
        }

        private static (Regex Pattern, bool Invert) ParseLineMatch(List<string> stage)
        {
            const string usage = "Use | rg [-iFv] PATTERN with one pattern and no paths.";
            bool ignoreCase = false, literal = false, invert = false;
            int i = 1;
            for (; i < stage.Count && stage[i].StartsWith('-'); i++)
            {
                string option = stage[i];
                if (option == "--") { i++; break; }
                if (option == "--ignore-case") ignoreCase = true;
                else if (option == "--fixed-strings") literal = true;
                else if (option == "--invert-match") invert = true;
                else if (option.Length > 1 && option[1..].All(c => "iFv".Contains(c)))
                {
                    ignoreCase |= option.Contains('i');
                    literal |= option.Contains('F');
                    invert |= option.Contains('v');
                }
                else throw new ArgumentException(usage);
            }
            if (i != stage.Count - 1) throw new ArgumentException(usage);
            string pattern = stage[i];
            if (literal) pattern = Regex.Escape(pattern);
            try
            {
                var regex = new Regex(pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant |
                    (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None), TimeSpan.FromSeconds(1));
                return (regex, invert);
            }
            catch (NotSupportedException ex) { throw new ArgumentException(ex.Message, ex); }
        }

        internal async Task<(byte[] Head, byte[] Tail, bool Truncated)> CaptureAsync(
            StreamReader reader, CancellationToken token)
        {
            if (!_centerPreview && _streamStages.All(stage => stage.Match == null))
                return await AgentProcessOutputCapture.ReadAsync(reader.BaseStream, token,
                    _streamStages.Min(stage => stage.Count)).ConfigureAwait(false);

            // Bound both the pending line and the filtered output. Continue draining
            // stdout after head completes so the process can exit with its real status.
            var pipe = new Pipe();
            await using var output = pipe.Reader.AsStream();
            // The writer closes on cancellation. Keep its consumer alive through disposal.
            var capture = AgentProcessOutputCapture.ReadAsync(output, CancellationToken.None);
            var remaining = _streamStages.Select(stage => stage.Count).ToArray();
            bool done = _streamStages.Any(stage => stage.Match == null && stage.Count == 0);
            var pending = new StringBuilder();
            int bufferedChars = 0;
            var buffer = new char[8192];
            await using var sink = pipe.Writer.AsStream();
            try
            {
                await using var writer = new StreamWriter(sink, new UTF8Encoding(false));
                int read;
                while (!done && (read = await reader.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    int start = 0;
                    while (!done && start < read)
                    {
                        int end = Array.IndexOf(buffer, '\n', start, read - start);
                        pending.Append(buffer, start, (end < 0 ? read : end) - start);
                        if (pending.Length > 4 * 1024 * 1024)
                            throw new ArgumentException("Pipeline line exceeds 4 Mi characters. Use --max-columns with --max-columns-preview.");
                        if (end < 0) break;
                        await EmitAsync(writer).ConfigureAwait(false);
                        start = end + 1;
                    }
                }
                if (!done && pending.Length > 0) await EmitAsync(writer).ConfigureAwait(false);
            }
            finally
            {
                if (!token.IsCancellationRequested)
                    await reader.BaseStream.CopyToAsync(Stream.Null, token).ConfigureAwait(false);
            }
            return await capture.ConfigureAwait(false);

            async Task EmitAsync(StreamWriter writer)
            {
                if (pending.Length > 0 && pending[^1] == '\r') pending.Length--;
                string line = pending.ToString();
                pending.Clear();
                var span = _centerPreview ? ReadMatchMarkers(ref line) : default;
                for (int i = 0; i < _streamStages.Count; i++)
                {
                    var match = _streamStages[i].Match;
                    if (match != null)
                    {
                        if (!match(line)) return;
                    }
                    else if (--remaining[i] == 0) done = true;
                }
                if (_bufferedSpans != null)
                {
                    // A later rg must see the original line. Keep metadata only
                    // within the capture budget for buffered stages.
                    bufferedChars += line.Length + 1;
                    if (bufferedChars <= AgentProcessOutputCapture.MaximumCapturedBytes && line.Length > 300)
                        _bufferedSpans[line] = span;
                }
                else if (_centerPreview) line = Preview(line, span);
                await writer.WriteLineAsync(line.AsMemory(), token).ConfigureAwait(false);
            }
        }

        private static (int Prefix, int Start, int Length) ReadMatchMarkers(ref string line)
        {
            const string reset = "\x1b[0m";
            const string match = reset + "\x1b[31m";
            int offset = 0;
            var prefix = new StringBuilder();
            // rg wraps the path, line, column and byte offset separately.
            while (line.AsSpan(offset).StartsWith(reset, StringComparison.Ordinal) &&
                !line.AsSpan(offset).StartsWith(match, StringComparison.Ordinal))
            {
                int start = offset + reset.Length;
                if (line.AsSpan(start).StartsWith("\x1b[36m", StringComparison.Ordinal) ||
                    line.AsSpan(start).StartsWith("\x1b[32m", StringComparison.Ordinal)) start += 5;
                int end = line.IndexOf(reset, start, StringComparison.Ordinal);
                if (end < 0) break;
                prefix.Append(line, start, end - start);
                offset = end + reset.Length;
                if (offset < line.Length && line[offset] is ':' or '-' or '=') prefix.Append(line[offset++]);
            }
            string body = line[offset..];
            int first = body.IndexOf(match, StringComparison.Ordinal);
            int after = first < 0 ? -1 : body.IndexOf(reset, first + match.Length, StringComparison.Ordinal);
            int length = after < 0 ? 0 : after - first - match.Length;
            int prefixLength = prefix.Length;
            line = prefix.Append(body.Replace(match, "").Replace(reset, "")).ToString();
            return (prefixLength, first < 0 ? -1 : prefixLength + first, length);
        }

        private string Preview(string line, (int Prefix, int Start, int Length) span)
        {
            const int context = 150;
            var (prefix, start, length) = span;
            if (line.Length - prefix <= context * 2) return line;
            if (_lastPositiveFilter?.Match(line) is { Success: true } hit && hit.Index >= prefix)
                (start, length) = (hit.Index, hit.Length);
            int Before(int index, int minimum)
            {
                for (int i = 0; i < context && index > minimum; i++)
                {
                    index--;
                    if (index > minimum && char.IsSurrogatePair(line, index - 1)) index--;
                }
                return index;
            }
            int After(int index, int maximum)
            {
                for (int i = 0; i < context && index < maximum; i++)
                    index += char.IsSurrogatePair(line, index) ? 2 : 1;
                return index;
            }
            if (start < prefix || start > line.Length - length)
                (start, length) = (prefix, After(prefix, line.Length) - prefix);
            int end = start + length;
            int left = Before(start, prefix);
            int right = After(end, line.Length);
            int matchHead = After(start, end);
            int matchTail = Before(end, start);
            string excerpt = matchHead < matchTail
                ? line[left..matchHead] + " … " + line[matchTail..right]
                : line[left..right];
            return line[..prefix] + (left > prefix ? "… " : "") + excerpt + (right < line.Length ? " …" : "");
        }

        internal string ApplyFilters(string stdout)
        {
            if (_filters.Count == 0) return stdout;
            var lines = new List<string>();
            using (var reader = new StringReader(stdout))
                while (reader.ReadLine() is string line) lines.Add(line);
            foreach (var filter in _filters)
                lines = filter(lines).ToList();
            if (_bufferedSpans != null)
                return string.Join(Environment.NewLine, lines.Select(line =>
                    _bufferedSpans.TryGetValue(line, out var span) ? Preview(line, span) : line));
            return string.Join(Environment.NewLine, lines);
        }

        private static Func<IEnumerable<string>, IEnumerable<string>> ParseSort(IReadOnlyList<string> stage)
        {
            const string syntax = "Use sort [-t CHAR] [-k N] [-n] [-r], for example sort -t: -k2 -nr.";
            char? separator = null;
            int? field = null;
            bool numeric = false;
            bool reverse = false;

            for (int i = 1; i < stage.Count; i++)
            {
                string option = stage[i];
                switch (option)
                {
                    case "-n":
                        numeric = true;
                        continue;
                    case "-r":
                        reverse = true;
                        continue;
                    case "-nr":
                    case "-rn":
                        numeric = reverse = true;
                        continue;
                }

                if (option.StartsWith("-t", StringComparison.Ordinal) || option.StartsWith("-k", StringComparison.Ordinal))
                {
                    string value = option.Length > 2 ? option[2..] : ++i < stage.Count ? stage[i] : string.Empty;
                    if (option[1] == 't' && separator == null && value.Length == 1)
                    {
                        separator = value[0];
                        continue;
                    }
                    if (option[1] == 'k' && field == null &&
                        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int number) && number > 0)
                    {
                        field = number;
                        continue;
                    }
                }

                throw new ArgumentException($"Unsupported sort option: {option}. {syntax}");
            }

            string Key(string line) => GetSortKey(line, separator, field ?? 1);
            return lines =>
            {
                var ordered = numeric
                    ? lines.OrderBy(line => GetNumericSortKey(Key(line)))
                    : lines.OrderBy(Key, StringComparer.Ordinal);
                var withTieBreak = ordered.ThenBy(line => line, StringComparer.Ordinal);
                return reverse ? withTieBreak.Reverse() : withTieBreak;
            };
        }

        private static string GetSortKey(string line, char? separator, int field)
        {
            int start = 0;
            for (int i = 1; i < field; i++)
            {
                if (separator is char delimiter)
                {
                    int next = line.IndexOf(delimiter, start);
                    if (next < 0) return string.Empty;
                    start = next + 1;
                }
                else
                {
                    while (start < line.Length && char.IsWhiteSpace(line[start])) start++;
                    while (start < line.Length && !char.IsWhiteSpace(line[start])) start++;
                    if (start == line.Length) return string.Empty;
                }
            }
            return line[start..];
        }

        private static double GetNumericSortKey(string key)
        {
            // A key can include later fields. Read only its leading number.
            var match = Regex.Match(key.TrimStart(), @"^-?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)");
            double.TryParse(match.ValueSpan, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out double number);
            return number;
        }

        private static List<List<string>> Tokenize(string input)
        {
            var stages = new List<List<string>> { new() };
            var token = new StringBuilder();
            char quote = '\0';
            bool started = false;
            void Flush()
            {
                if (started) { stages[^1].Add(token.ToString()); token.Clear(); started = false; }
            }
            for (int i = 0; i < input.Length; i++)
            {
                char c = input[i];
                if (c == '\0' || c is '\r' or '\n') throw new ArgumentException("Control characters are not allowed.");
                if (quote != '\0')
                {
                    if (c == quote) quote = '\0';
                    else if (quote == '"' && c == '\\' && i + 1 < input.Length && input[i + 1] == '"') token.Append(input[++i]);
                    else token.Append(c);
                }
                else if (c is '\'' or '"') { quote = c; started = true; }
                else if (char.IsWhiteSpace(c)) Flush();
                else if (!started && stages.Count == 1 && c == '2' &&
                    input.AsSpan(i).StartsWith("2>$null", StringComparison.OrdinalIgnoreCase) &&
                    (i + 7 == input.Length || char.IsWhiteSpace(input[i + 7]) || input[i + 7] == '|'))
                {
                    // Only accept the literal null sink at the end of the search.
                    var rest = input.AsSpan(i + 7).TrimStart();
                    if (!rest.IsEmpty && rest[0] != '|') throw new ArgumentException("Expected a pipeline after 2>$null.");
                    stages[0].Insert(0, "--no-messages");
                    i += 6;
                }
                else if (c == '|')
                {
                    Flush();
                    if (stages[^1].Count == 0) throw new ArgumentException("Empty pipeline stage.");
                    stages.Add(new());
                }
                else if (c is ';' or '&' or '<' or '>' or '`' or '$' or '{' or '}')
                    throw new ArgumentException("Shell syntax is not supported. Quote literal search text or use run_powershell.");
                else { started = true; token.Append(c); }
            }
            if (quote != '\0') throw new ArgumentException("Unclosed quote.");
            Flush();
            if (stages[^1].Count == 0) throw new ArgumentException("Empty arguments or pipeline stage.");
            return stages;
        }
    }
}
