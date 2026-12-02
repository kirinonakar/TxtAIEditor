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

        public EditorLinkNavigationController(
            Func<OpenedTab?> activeTabProvider,
            Func<string, Task> navigateExplorerToFolderAsync)
        {
            _activeTabProvider = activeTabProvider;
            _navigateExplorerToFolderAsync = navigateExplorerToFolderAsync;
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
                if (Uri.TryCreate(text, UriKind.Absolute, out var uri))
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
