using System;
using System.IO;

namespace TxtAIEditor.Core.Services
{
    internal static class RSeekLite
    {
        public const int DefaultTimeoutMs = 30000;

        public static string? FindExecutable()
        {
            string path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (string entry in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string directory = entry.Trim('"');
                if (!Path.IsPathFullyQualified(directory)) continue;

                string candidate = Path.Combine(directory, "rsl.exe");
                if (File.Exists(candidate)) return candidate;
            }
            return null;
        }
    }
}
