using System;
using System.IO;
using System.Threading.Tasks;
using TxtAIEditor.Core.Models;

namespace TxtAIEditor.Controls
{
    public sealed class EditorLinkNavigationController
    {
        private readonly Func<OpenedTab?> _activeTabProvider;
        private readonly Func<string, Task> _navigateExplorerToFolderAsync;
        private readonly Func<string, Task> _openFileAsync;

        public EditorLinkNavigationController(
            Func<OpenedTab?> activeTabProvider,
            Func<string, Task> navigateExplorerToFolderAsync,
            Func<string, Task> openFileAsync)
        {
            _activeTabProvider = activeTabProvider;
            _navigateExplorerToFolderAsync = navigateExplorerToFolderAsync;
            _openFileAsync = openFileAsync;
        }

        public async Task OpenMarkdownFileLinkAsync(string? sourceFilePath, string href)
        {
            try
            {
                int suffix = href.IndexOfAny(['?', '#']);
                string target = suffix < 0 ? href : href[..suffix];
                if (string.IsNullOrWhiteSpace(target)) return;

                string path;
                if (target.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                {
                    if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) || !uri.IsFile) return;
                    path = uri.LocalPath;
                }
                else
                {
                    path = Uri.UnescapeDataString(target);
                    int colon = path.IndexOf(':');
                    if (colon >= 0 && (colon != 1 || !Path.IsPathFullyQualified(path) ||
                        !char.IsAsciiLetter(path[0]))) return;
                }

                if (!Path.IsPathFullyQualified(path))
                {
                    if (string.IsNullOrEmpty(sourceFilePath)) return;
                    string? sourceFolder = Path.GetDirectoryName(Path.GetFullPath(sourceFilePath));
                    if (sourceFolder == null) return;
                    path = Path.GetFullPath(path, sourceFolder);
                }

                if (await Task.Run(() => File.Exists(path)))
                {
                    await _openFileAsync(path);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to open Markdown file link: {ex.Message}");
            }
        }

        public async Task HandleCtrlClickAsync(string text, bool isUrl, bool isPath)
        {
            if (isUrl)
            {
                await LaunchUrlAsync(text);
                return;
            }

            if (isPath)
            {
                await NavigateToPathAsync(text);
            }
        }

        public async Task<bool> CanOpenAsync(string text, bool isUrl, bool isPath)
        {
            if (isUrl)
            {
                return Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
                    (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
            }

            if (!isPath)
            {
                return false;
            }

            try
            {
                string resolvedPath = ResolvePath(text);
                return await Task.Run(() => File.Exists(resolvedPath) || Directory.Exists(resolvedPath));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to validate openable path: {ex.Message}");
                return false;
            }
        }

        private static async Task LaunchUrlAsync(string text)
        {
            try
            {
                if (Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
                    (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                {
                    _ = await Windows.System.Launcher.LaunchUriAsync(uri);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to open URL in browser: {ex.Message}");
            }
        }

        private async Task NavigateToPathAsync(string text)
        {
            try
            {
                string resolvedPath = ResolvePath(text);
                string? targetFolder = await Task.Run(() => Directory.Exists(resolvedPath)
                    ? resolvedPath
                    : File.Exists(resolvedPath) ? Path.GetDirectoryName(resolvedPath) : null);
                if (!string.IsNullOrEmpty(targetFolder))
                {
                    await _navigateExplorerToFolderAsync(targetFolder);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to resolve and open path: {ex.Message}");
            }
        }

        private string ResolvePath(string text)
        {
            string resolvedPath = Environment.ExpandEnvironmentVariables(text);
            var activeTab = _activeTabProvider();
            if (!Path.IsPathRooted(resolvedPath) &&
                activeTab != null &&
                !string.IsNullOrEmpty(activeTab.FilePath))
            {
                string? currentDir = Path.GetDirectoryName(activeTab.FilePath);
                if (!string.IsNullOrEmpty(currentDir))
                {
                    resolvedPath = Path.GetFullPath(Path.Combine(currentDir, resolvedPath));
                }
            }

            return resolvedPath;
        }
    }
}
