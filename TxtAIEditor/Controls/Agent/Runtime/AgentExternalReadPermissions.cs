using System;
using System.Collections.Concurrent;
using System.IO;

namespace TxtAIEditor.Controls
{
    // Owned by one open session, never serialized. The resolver supplies physical paths.
    internal sealed class AgentExternalReadPermissions
    {
        private readonly ConcurrentDictionary<string, byte> _paths = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, byte> _folders = new(StringComparer.Ordinal);

        internal static string? FolderFor(string path)
        {
            if (Directory.Exists(path)) return Path.TrimEndingDirectorySeparator(path);
            return File.Exists(path) ? Path.GetDirectoryName(path) : null;
        }

        internal void AllowPath(string path) => _paths.TryAdd(path, 0);
        internal void AllowFolder(string folder) => _folders.TryAdd(folder, 0);

        internal void Clear()
        {
            _paths.Clear();
            _folders.Clear();
        }

        internal bool Allows(string path, bool includeExact = true)
        {
            if (includeExact && _paths.ContainsKey(path)) return true;
            foreach (var folder in _folders)
            {
                if (AgentWorkspaceFileResolver.IsInsidePhysicalRoot(folder.Key, path)) return true;
            }
            return false;
        }
    }
}
