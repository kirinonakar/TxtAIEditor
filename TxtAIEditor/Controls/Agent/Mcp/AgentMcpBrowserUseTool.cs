using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using TxtAIEditor.Core.Models;
using TxtAIEditor.Core.Services.LLM;

namespace TxtAIEditor.Controls
{
    internal sealed class AgentMcpBrowserUseTool
    {
        private const int MaxPageTextLength = 60_000;
        private const int DefaultAccessibilityNodeLimit = 180;
        internal const int MaxDragPoints = 128;
        private const int MaxDragStrokes = 8;

        private static readonly HashSet<string> AutoCaptureToolNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "open_url", "click", "drag", "type_text", "key", "scroll", "navigate", "tab", "find", "focus_window", "open_app"
        };

        private readonly Func<EditorSettings> _settingsProvider;
        private readonly Func<string, string, CancellationToken, Task<bool>> _confirmShellLaunchAsync;
        private readonly AgentBrowserAccessibilityService _accessibility = new();
        private readonly AgentBrowserCaptureService _captureService;
        private readonly AgentWindowsInputService _inputService = new();
        private readonly SemaphoreSlim _executionGate = new(1, 1);
        private IntPtr _browserWindow;
        private uint _controlledProcessId;
        private bool _controlledWindowIsBrowser = true;
        private string _defaultBrowserProcessName = string.Empty;
        private string _defaultBrowserExecutablePath = string.Empty;
        private AgentBrowserCapture? _lastCapture;
        private int _snapshotNodeLimit = DefaultAccessibilityNodeLimit;
        private bool _skipAutoCapture;

        public AgentMcpBrowserUseTool(Func<EditorSettings> settingsProvider,
            Func<string, string, CancellationToken, Task<bool>> confirmShellLaunchAsync,
            Action<LlmMessageAttachment>? addImageAttachment = null)
        {
            _settingsProvider = settingsProvider;
            _confirmShellLaunchAsync = confirmShellLaunchAsync;
            _captureService = new AgentBrowserCaptureService(addImageAttachment);
        }

        public string ServerId => AgentMcpBrowserUseCatalog.ServerId;

        public string ServerName => AgentMcpBrowserUseCatalog.ServerName;

        public bool IsServerName(string serverName)
        {
            return serverName.Equals(AgentMcpBrowserUseCatalog.ServerName, StringComparison.OrdinalIgnoreCase);
        }

        public bool IsServerId(string serverId)
        {
            return serverId.Equals(AgentMcpBrowserUseCatalog.ServerId, StringComparison.OrdinalIgnoreCase);
        }

        public bool CanHandleAlias(AgentMcpToolAlias alias)
        {
            return alias.ServerId.Equals(AgentMcpBrowserUseCatalog.ServerId, StringComparison.OrdinalIgnoreCase);
        }

        public AgentMcpItem CreateMenuItem(bool isSelected, Func<string, string, string> getString)
        {
            return AgentMcpBrowserUseCatalog.CreateMenuItem(isSelected, getString);
        }

        public IReadOnlyList<AgentMcpToolAlias> CreateAliases()
        {
            return AgentMcpBrowserUseCatalog.CreateAliases(_settingsProvider());
        }

        public async Task<string> ExecuteAsync(AgentMcpToolAlias alias, JsonElement arguments, CancellationToken cancellationToken)
        {
            await _executionGate.WaitAsync(cancellationToken);
            try
            {
                _skipAutoCapture = false;
                string result = alias.ToolName switch
                {
                    "open_url" => await OpenUrlAsync(arguments, cancellationToken),
                    "status" => await GetStatusAsync(cancellationToken),
                    "snapshot" => await SnapshotAsync(arguments, cancellationToken),
                    "search_elements" => await SearchElementsAsync(arguments, cancellationToken),
                    "capture" => await CaptureAsync(cancellationToken),
                    "capture_target" => await CaptureTargetAsync(arguments, cancellationToken),
                    "read_page" => await ReadPageAsync(arguments, cancellationToken),
                    "click" => await ClickAsync(arguments, cancellationToken),
                    "drag" => await DragAsync(arguments, cancellationToken),
                    "type_text" => await TypeTextAsync(arguments, cancellationToken),
                    "key" => await PressKeyAsync(arguments, cancellationToken),
                    "scroll" => await ScrollAsync(arguments, cancellationToken),
                    "navigate" => await NavigateAsync(arguments, cancellationToken),
                    "tab" => await TabAsync(arguments, cancellationToken),
                    "find" => await FindAsync(arguments, cancellationToken),
                    "list_windows" => ListWindows(arguments),
                    "focus_window" => await FocusWindowAsync(arguments, cancellationToken),
                    "open_app" => await OpenAppAsync(arguments, cancellationToken),
                    _ => $"MCP tool failed: unknown Browser Use tool: {alias.ToolName}"
                };
                return await AppendAutoCaptureResultAsync(alias.ToolName, result, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return $"MCP tool failed: Browser Use: {ex.Message}";
            }
            finally
            {
                _executionGate.Release();
            }
        }

        private async Task<string> OpenUrlAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            string url = AgentToolHelpers.GetFirstStringArgument(arguments, "url", "uri", "address").Trim();
            ValidateUrl(url);
            bool newWindow = AgentToolHelpers.GetBoolArgument(arguments, "newWindow", false);
            EnsureForegroundMode("open_url", "Use snapshot and click a link by ref in the selected browser.");

            if (TryGetBrowserWindow(out IntPtr browserWindow, requireBrowser: true))
            {
                FocusBrowserWindow(browserWindow);
                if (newWindow)
                {
                    SendShortcut(0x11, 0x4E); // Ctrl+N
                    await Task.Delay(300, cancellationToken);
                    IntPtr foreground = GetForegroundWindow();
                    GetWindowThreadProcessId(browserWindow, out uint originalProcessId);
                    GetWindowThreadProcessId(foreground, out uint foregroundProcessId);
                    IntPtr newHandle = foreground != IntPtr.Zero &&
                        IsWindowVisible(foreground) &&
                        TryGetProcessName(foregroundProcessId).Equals(TryGetProcessName(originalProcessId), StringComparison.OrdinalIgnoreCase)
                            ? foreground
                            : IntPtr.Zero;
                    SetControlledWindow(newHandle, newHandle == IntPtr.Zero ? 0 : foregroundProcessId, isBrowser: true);
                    browserWindow = await EnsureBrowserWindowAsync(cancellationToken, requireBrowser: true);
                    FocusBrowserWindow(browserWindow);
                }

                await NavigateAddressBarAsync(url, cancellationToken);
            }
            else
            {
                LaunchDefaultBrowser(url);
                browserWindow = await WaitForBrowserWindowAsync(cancellationToken);
            }

            await Task.Delay(350, cancellationToken);
            _lastCapture = null;
            return await BuildStatusResultAsync("MCP tool result: Browser Use opened URL.", browserWindow, includeUrl: true, cancellationToken);
        }

        private async Task<string> GetStatusAsync(CancellationToken cancellationToken)
        {
            IntPtr browserWindow = await EnsureBrowserWindowAsync(cancellationToken);
            return await BuildStatusResultAsync(
                "MCP tool result: Browser Use status.",
                browserWindow,
                includeUrl: _controlledWindowIsBrowser,
                cancellationToken);
        }

        private string ListWindows(JsonElement arguments)
        {
            EnsureComputerUseEnabled();
            int maxResults = Math.Clamp(AgentToolHelpers.GetIntArgument(arguments, "maxResults", 40), 1, 100);
            List<WindowInfo> windows = EnumerateControllableWindows()
                .Take(maxResults)
                .ToList();
            if (windows.Count == 0)
            {
                return "MCP tool result: Computer Use found no controllable application windows.";
            }

            var builder = new StringBuilder();
            builder.AppendLine("MCP tool result: Computer Use visible application windows.");
            foreach (WindowInfo window in windows)
            {
                builder.AppendLine($"- windowId: {FormatWindowId(window.Handle)}");
                builder.AppendLine($"  process: {window.ProcessName}");
                builder.AppendLine($"  title: {SanitizeWindowTitle(window.Title)}");
                builder.AppendLine($"  bounds: x={window.Bounds.Left}, y={window.Bounds.Top}, width={window.Bounds.Right - window.Bounds.Left}, height={window.Bounds.Bottom - window.Bounds.Top}");
            }

            return builder.ToString();
        }

        private async Task<string> FocusWindowAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            EnsureComputerUseEnabled();
            bool foreground = AgentToolHelpers.GetBoolArgument(arguments, "foreground", false);
            IntPtr foregroundTarget = IntPtr.Zero;
            if (foreground)
            {
                EnsureInteractionAllowed();
                foregroundTarget = ReadForegroundWindowId(arguments);
            }

            string windowId = AgentToolHelpers.GetFirstStringArgument(arguments, "windowId", "window_id", "id").Trim();
            string title = AgentToolHelpers.GetFirstStringArgument(arguments, "title", "windowTitle", "window_title").Trim();
            string processName = AgentToolHelpers.GetFirstStringArgument(arguments, "process", "processName", "process_name").Trim();
            if (string.IsNullOrWhiteSpace(windowId) && string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(processName))
            {
                throw new InvalidOperationException("focus_window requires windowId, title, or process.");
            }

            List<WindowInfo> windows = EnumerateControllableWindows();
            WindowInfo? selected = null;
            if (foreground)
            {
                selected = windows.FirstOrDefault(item => item.Handle == foregroundTarget);
            }
            else if (!string.IsNullOrWhiteSpace(windowId))
            {
                if (!TryParseWindowId(windowId, out IntPtr handle))
                {
                    throw new InvalidOperationException($"Invalid Computer Use windowId: {windowId}");
                }

                selected = windows.FirstOrDefault(item => item.Handle == handle);
            }
            else
            {
                IEnumerable<WindowInfo> matches = windows;
                if (!string.IsNullOrWhiteSpace(processName))
                {
                    matches = matches.Where(item => item.ProcessName.Contains(processName, StringComparison.OrdinalIgnoreCase));
                }

                if (!string.IsNullOrWhiteSpace(title))
                {
                    matches = matches.Where(item => item.Title.Contains(title, StringComparison.OrdinalIgnoreCase));
                }

                IntPtr activeWindow = GetForegroundWindow();
                selected = matches.FirstOrDefault(item => item.Handle == activeWindow) ?? matches.FirstOrDefault();
            }

            if (selected == null)
            {
                throw new InvalidOperationException("The requested application window is not open or controllable.");
            }

            if (foreground || !_settingsProvider().BrowserUseUiaDirectExecution)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ActivatePointerWindow(selected.Handle, foreground, selected.ProcessId);
                await Task.Delay(180, cancellationToken);
                if (GetForegroundWindow() != selected.Handle)
                {
                    throw new InvalidOperationException("The selected application did not stay in the foreground. No pointer input was sent.");
                }
            }

            SelectControlledWindow(selected);
            return await BuildStatusResultAsync(
                foreground ? "MCP tool result: Computer Use activated the selected application window." :
                    "MCP tool result: Computer Use selected an application window.",
                selected.Handle,
                includeUrl: _controlledWindowIsBrowser,
                cancellationToken);
        }

        private async Task<string> OpenAppAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            EnsureComputerUseEnabled();
            string target = AgentToolHelpers.GetFirstStringArgument(arguments, "target", "path", "app", "application").Trim();
            if (string.IsNullOrWhiteSpace(target))
            {
                throw new InvalidOperationException("open_app requires a target.");
            }

            string processArguments = AgentToolHelpers.GetFirstStringArgument(arguments, "arguments", "args");
            string resolvedTarget = AgentWindowsApplicationResolver.Resolve(target);
            if (AgentWindowsApplicationResolver.RequiresShellApproval(target) ||
                AgentWindowsApplicationResolver.RequiresShellApproval(resolvedTarget))
            {
                bool approved = await _confirmShellLaunchAsync(resolvedTarget, processArguments, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (!approved)
                {
                    throw new InvalidOperationException("Shell launch was declined. Do not retry or use another launch method.");
                }
                EnsureComputerUseEnabled();
            }
            bool background = _settingsProvider().BrowserUseUiaDirectExecution;
            string expectedProcessName = Path.GetFileNameWithoutExtension(resolvedTarget);
            if (background && processArguments.Length == 0 && AgentWindowsApplicationResolver.IsCalculatorAlias(target))
            {
                var running = EnumerateControllableWindows()
                    .Where(window => AgentWindowsApplicationResolver.MatchesWindowProcess(expectedProcessName, window.ProcessName))
                    .OrderByDescending(window => window.Handle == _browserWindow)
                    .FirstOrDefault();
                if (running != null)
                {
                    string? result = await DescribeSelectedAppAsync(running,
                        "MCP tool result: Computer Use selected the existing application window.", cancellationToken);
                    if (result != null)
                    {
                        return result;
                    }
                }
            }

            IntPtr foregroundBefore = GetForegroundWindow();
            Process? launchedProcess;
            try
            {
                launchedProcess = background
                    ? AgentWindowsBackgroundInput.LaunchApplication(resolvedTarget, processArguments)
                    : Process.Start(new ProcessStartInfo
                    {
                        FileName = resolvedTarget,
                        Arguments = processArguments,
                        UseShellExecute = true
                    });
            }
            catch (Win32Exception ex) when (!resolvedTarget.Equals(target, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"The application alias '{target}' resolved to '{resolvedTarget}', but Windows could not launch it: {ex.Message}",
                    ex);
            }

            using Process? process = launchedProcess;
            DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(8);
            DateTimeOffset foregroundFallbackAt = DateTimeOffset.UtcNow.AddSeconds(2);
            while (DateTimeOffset.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                IntPtr handle = IntPtr.Zero;
                if (process != null)
                {
                    try
                    {
                        process.Refresh();
                        handle = process.MainWindowHandle;
                    }
                    catch
                    {
                    }
                }

                if (handle == IntPtr.Zero && !string.IsNullOrWhiteSpace(expectedProcessName))
                {
                    handle = EnumerateControllableWindows()
                        .FirstOrDefault(item => AgentWindowsApplicationResolver.MatchesWindowProcess(expectedProcessName, item.ProcessName))
                        ?.Handle ?? IntPtr.Zero;
                }

                if (!background && handle == IntPtr.Zero && DateTimeOffset.UtcNow >= foregroundFallbackAt)
                {
                    IntPtr foreground = GetForegroundWindow();
                    if (foreground != IntPtr.Zero && foreground != foregroundBefore && IsWindowVisible(foreground))
                    {
                        GetWindowThreadProcessId(foreground, out uint foregroundProcessId);
                        if (foregroundProcessId != (uint)Environment.ProcessId)
                        {
                            handle = foreground;
                        }
                    }
                }

                if (handle != IntPtr.Zero && TryCreateWindowInfo(handle, out _))
                {
                    try
                    {
                        if (!background)
                        {
                            FocusBrowserWindow(handle);
                        }
                    }
                    catch
                    {
                        await Task.Delay(150, cancellationToken);
                        continue;
                    }

                    await Task.Delay(300, cancellationToken);
                    if (!TryCreateWindowInfo(handle, out WindowInfo stableWindow))
                    {
                        await Task.Delay(150, cancellationToken);
                        continue;
                    }

                    string? result = await DescribeSelectedAppAsync(stableWindow,
                        "MCP tool result: Computer Use launched and selected an application window.",
                        cancellationToken);
                    if (result != null)
                    {
                        return result;
                    }
                }

                await Task.Delay(150, cancellationToken);
            }

            throw new InvalidOperationException($"The application was launched but no matching visible window was found: {target}. Use list_windows and focus_window to select the opened window.");
        }

        private async Task<string?> DescribeSelectedAppAsync(WindowInfo window, string header, CancellationToken cancellationToken)
        {
            SelectControlledWindow(window);
            string status = await BuildStatusResultAsync(header, window.Handle, _controlledWindowIsBrowser, cancellationToken);
            try
            {
                string snapshot = await CaptureInitialAccessibilitySnapshotAsync(window.Handle, cancellationToken);
                return status + "\n" + snapshot;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return TryCreateWindowInfo(window.Handle, out _)
                    ? status + $"\n(Warning: Initial accessibility snapshot failed: {ex.Message})"
                    : null;
            }
        }

        private async Task<string> CaptureInitialAccessibilitySnapshotAsync(
            IntPtr window,
            CancellationToken cancellationToken)
        {
            Exception? lastError = null;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryCreateWindowInfo(window, out _))
                {
                    throw new InvalidOperationException("The launched application window closed before its accessibility tree became available.");
                }

                try
                {
                    return _accessibility.CaptureSnapshot(window, DefaultAccessibilityNodeLimit);
                }
                catch (Exception ex)
                {
                    lastError = ex;
                }

                await Task.Delay(350, cancellationToken);
            }

            throw new InvalidOperationException(
                "The application window opened, but its accessibility provider was not ready.",
                lastError);
        }

        private async Task<string> CaptureAsync(CancellationToken cancellationToken)
        {
            if (!_settingsProvider().BrowserUseCaptureEnabled)
            {
                throw new InvalidOperationException("Browser image capture is disabled in Browser Use settings.");
            }

            IntPtr browserWindow = await EnsureBrowserWindowAsync(cancellationToken);
            bool background = _settingsProvider().BrowserUseUiaDirectExecution;
            _lastCapture = null;
            if (!background)
            {
                FocusBrowserWindow(browserWindow);
                await Task.Delay(200, cancellationToken);
            }

            _lastCapture = await _captureService.CaptureAsync(browserWindow, background, cancellationToken);

            return
                "MCP tool result: Browser Use captured the current controlled window.\n" +
                $"window_id: {FormatWindowId(browserWindow)}\n" +
                $"window_title: {SanitizeWindowTitle(GetWindowTitle(browserWindow))}\n" +
                $"image_dimensions: {_lastCapture.ImageWidth}x{_lastCapture.ImageHeight}\n" +
                $"controlled_window_dimensions: {_lastCapture.WindowWidth}x{_lastCapture.WindowHeight}\n" +
                $"capture_mode: {(background ? "window" : "foreground")}\n" +
                "next_action: Verify screenshot clicks with mcp_browser_use_capture_target.";
        }

        private async Task<string> SearchElementsAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            string query = AgentToolHelpers.GetFirstStringArgument(arguments, "query").Trim();
            if (query.Length == 0)
            {
                throw new InvalidOperationException("search_elements requires a non-empty query.");
            }

            string role = AgentToolHelpers.GetFirstStringArgument(arguments, "role").Trim();
            int limit = AgentToolHelpers.GetIntArgument(arguments, "maxResults", 20);
            IntPtr window = await EnsureBrowserWindowAsync(cancellationToken);
            return await Task.Run(() => _accessibility.CaptureSnapshot(window, limit, query, role, cancellationToken), cancellationToken);
        }

        private async Task<string> SnapshotAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            IntPtr browserWindow = await EnsureBrowserWindowAsync(cancellationToken);
            int maxNodes = AgentToolHelpers.GetIntArgument(arguments, "maxNodes", DefaultAccessibilityNodeLimit);
            string snapshot = _accessibility.CaptureSnapshot(browserWindow, maxNodes);
            _snapshotNodeLimit = Math.Clamp(maxNodes, 20, 500);
            bool includeScreenshot = AgentToolHelpers.GetBoolArgument(arguments, "includeScreenshot", false);
            if (!includeScreenshot)
            {
                return snapshot;
            }

            if (!_settingsProvider().BrowserUseCaptureEnabled)
            {
                return snapshot + "\n(Warning: Screenshot was requested but Browser Use capture is disabled.)";
            }

            try
            {
                return snapshot + "\n\n" + await CaptureAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && _settingsProvider().BrowserUseUiaDirectExecution)
            {
                return snapshot + $"\n(Warning: Background screenshot unavailable: {ex.Message})";
            }
        }

        private AgentBrowserCapture? CurrentCapture(IntPtr window) =>
            _lastCapture != null && _lastCapture.Window == window &&
            _lastCapture.Background == _settingsProvider().BrowserUseUiaDirectExecution ? _lastCapture : null;

        private async Task<string> CaptureTargetAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            if (!_settingsProvider().BrowserUseCaptureEnabled)
            {
                throw new InvalidOperationException("Browser image capture is disabled in Browser Use settings.");
            }

            IntPtr browserWindow = await EnsureBrowserWindowAsync(cancellationToken);
            AgentBrowserCapture? capture = CurrentCapture(browserWindow);
            if (capture == null)
            {
                throw new InvalidOperationException(
                    "capture_target requires a prior explicit mcp_browser_use_capture result for the current controlled window.");
            }

            if (!TryGetInt(arguments, "x", out int x) || !TryGetInt(arguments, "y", out int y))
            {
                throw new InvalidOperationException("capture_target requires integer x and y screenshot coordinates.");
            }

            Rect rect = ReadWindowBounds(browserWindow);
            TryResolvePoint(string.Empty, true, x, true, y, "screenshot", browserWindow, rect,
                rect.Right - rect.Left, rect.Bottom - rect.Top, out int screenX, out int screenY, out _, requireInside: true);
            bool pointerTarget = AgentWindowsInputService.IsPointerOverWindow(browserWindow, screenX, screenY);

            await _captureService.MarkTargetAsync(capture, x, y, cancellationToken);
            return
                "MCP tool result: Browser Use marked the selected target with a red plus and attached the verification image.\n" +
                $"window_id: {FormatWindowId(browserWindow)}\n" +
                $"target_screenshot_coordinates: ({x}, {y})\n" +
                $"target_screen_coordinates: ({screenX}, {screenY})\n" +
                $"pointer_target_visible: {(pointerTarget ? "true" : "false")}\n" +
                $"image_dimensions: {capture.ImageWidth}x{capture.ImageHeight}\n" +
                "interaction_performed: false\n" +
                "next_action: Adjust and recheck until the red plus is centered on the intended control. Click the same verified x/y with coordinateSpace=screenshot.";
        }

        private async Task<string> ReadPageAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            IntPtr browserWindow = await EnsureBrowserWindowAsync(cancellationToken, requireBrowser: true);
            int requestedLimit = AgentToolHelpers.GetIntArgument(arguments, "maxCharacters", 30_000);
            int limit = Math.Clamp(requestedLimit, 1_000, MaxPageTextLength);
            if (_settingsProvider().BrowserUseUiaDirectExecution)
            {
                string backgroundText = _accessibility.ReadDocumentText(browserWindow, limit + 1)
                    ?? throw new InvalidOperationException("The browser does not expose page text through UIA TextPattern. Use snapshot for the available content.");
                return FormatPageText(browserWindow, backgroundText, limit, url: null);
            }

            FocusBrowserWindow(browserWindow);
            string url = await CopyCurrentUrlAsync(cancellationToken);
            SendVirtualKey(0x1B); // Escape restores the page focus in common browsers.
            await Task.Delay(100, cancellationToken);

            string text;
            try
            {
                text = await CopyFocusedSelectionAsync(selectAll: true, cancellationToken);
                if (string.Equals(text.Trim(), url.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    SendVirtualKey(0x75); // F6: cycle focus from browser chrome to page.
                    await Task.Delay(100, cancellationToken);
                    text = await CopyFocusedSelectionAsync(selectAll: true, cancellationToken);
                }
            }
            finally
            {
                await Task.Delay(80, CancellationToken.None);
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    if (_accessibility.TryCollapseTextSelection(browserWindow))
                    {
                        break;
                    }

                    await Task.Delay(80, CancellationToken.None);
                }
            }

            SendVirtualKey(0x1B);
            return FormatPageText(browserWindow, text, limit, url);
        }

        private static string FormatPageText(IntPtr browserWindow, string text, int limit, string? url)
        {
            bool truncated = text.Length > limit;
            if (truncated)
            {
                text = text[..limit];
            }

            var builder = new StringBuilder();
            builder.AppendLine("MCP tool result: Browser Use page text.");
            builder.AppendLine($"title: {GetWindowTitle(browserWindow)}");
            if (url != null)
            {
                builder.AppendLine($"url: {url}");
            }
            builder.AppendLine($"text_length: {text.Length}");
            builder.AppendLine("page_text:");
            builder.Append(text);
            if (truncated)
            {
                builder.AppendLine();
                builder.Append("[truncated]");
            }

            return builder.ToString();
        }

        private async Task<string> ClickAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            EnsureInteractionAllowed();
            bool foreground = RequestsForegroundPointer(arguments);
            IntPtr browserWindow = await EnsureBrowserWindowAsync(cancellationToken);
            string elementRef = AgentToolHelpers.GetFirstStringArgument(arguments, "ref", "elementRef", "element_ref").Trim();
            bool hasX = TryGetFirstInt(arguments, out int x, "x");
            bool hasY = TryGetFirstInt(arguments, out int y, "y");
            string button = AgentToolHelpers.GetFirstStringArgument(arguments, "button").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(button))
            {
                button = "left";
            }

            if (button is not ("left" or "right" or "middle"))
            {
                throw new InvalidOperationException($"Unsupported mouse button: {button}");
            }

            int clickCount = Math.Clamp(AgentToolHelpers.GetIntArgument(arguments, "clickCount", 1), 1, 3);
            cancellationToken.ThrowIfCancellationRequested();
            bool background = _settingsProvider().BrowserUseUiaDirectExecution && !foreground;
            if (background && elementRef.Length > 0 &&
                button == "left" && clickCount == 1)
            {
                string? pattern = _accessibility.TryClickDirect(elementRef, browserWindow);
                if (pattern != null)
                {
                    await Task.Delay(350, cancellationToken);
                    return $"MCP tool result: Browser Use dispatched {pattern} for ref {elementRef}.\ninput_mode: uia_direct" +
                        BuildPostActionContext(browserWindow);
                }
            }

            Rect rect = ReadWindowBounds(browserWindow);
            int windowWidth = rect.Right - rect.Left;
            int windowHeight = rect.Bottom - rect.Top;
            string coordinateSpace = ReadCoordinateSpace(arguments);
            if (!TryResolvePoint(elementRef, hasX, x, hasY, y, coordinateSpace, browserWindow, rect, windowWidth, windowHeight,
                out int screenX, out int screenY, out string targetDescription, requireInside: foreground))
            {
                throw new InvalidOperationException("click requires a snapshot ref or integer x and y coordinates.");
            }

            if (background)
            {
                string backgroundFailure = string.Empty;
                bool canVerifyFocus = elementRef.Length > 0 && button == "left" && clickCount == 1;
                (bool Focusable, bool HasFocus) focusBefore = default;
                if (canVerifyFocus)
                {
                    focusBefore = TryReadKeyboardFocusState(elementRef, browserWindow);
                }

                try
                {
                    AgentWindowsBackgroundInput.Click(browserWindow, screenX, screenY, button, clickCount);
                }
                catch (InvalidOperationException ex)
                {
                    backgroundFailure = ex.Message;
                }

                if (backgroundFailure.Length == 0)
                {
                    if (canVerifyFocus && focusBefore.Focusable && !focusBefore.HasFocus)
                    {
                        // Posted mouse messages are ignored by some targets, such as Word document canvases.
                        // A focusable target that did not take keyboard focus counts as an ignored click.
                        await Task.Delay(200, cancellationToken);
                        backgroundFailure = TryReadKeyboardFocusState(elementRef, browserWindow).HasFocus
                            ? string.Empty
                            : $"the target reported no keyboard focus after the {button} click";
                    }

                    if (backgroundFailure.Length == 0)
                    {
                        return await BuildBackgroundInputResultAsync($"queued {button} click at {targetDescription}", browserWindow, 350, cancellationToken);
                    }
                }

                return await ClickForegroundAsync(elementRef, coordinateSpace, button, clickCount, browserWindow, rect,
                    screenX, screenY, targetDescription, "foreground_pointer_fallback",
                    $"background input failed ({backgroundFailure}) The window was activated and the pointer click was sent with foreground SendInput.",
                    cancellationToken);
            }

            return await ClickForegroundAsync(elementRef, coordinateSpace, button, clickCount, browserWindow, rect,
                screenX, screenY, targetDescription, "foreground", null, cancellationToken);
        }

        private (bool Focusable, bool HasFocus) TryReadKeyboardFocusState(string elementRef, IntPtr window)
        {
            try
            {
                return _accessibility.ReadKeyboardFocusState(elementRef, window);
            }
            catch (Exception ex) when (ex is InvalidOperationException or COMException or InvalidComObjectException)
            {
                return (false, false);
            }
        }

        private async Task<string> ClickForegroundAsync(
            string elementRef,
            string coordinateSpace,
            string button,
            int clickCount,
            IntPtr browserWindow,
            Rect rect,
            int screenX,
            int screenY,
            string targetDescription,
            string inputMode,
            string? note,
            CancellationToken cancellationToken)
        {
            int windowWidth = rect.Right - rect.Left;
            int windowHeight = rect.Bottom - rect.Top;
            ActivatePointerWindow(browserWindow, true, _controlledProcessId);
            if (elementRef.Length > 0)
            {
                // Activating a window can move its controls; resolve again after activation.
                TryResolvePoint(elementRef, false, 0, false, 0, coordinateSpace, browserWindow, rect,
                    windowWidth, windowHeight, out screenX, out screenY, out targetDescription);
            }
            else
            {
                VerifyUnchangedWindowBounds(browserWindow, rect);
            }

            _inputService.VerifyForegroundPointerTarget(browserWindow, screenX, screenY);
            _inputService.SetCursorPosition(screenX, screenY);
            await Task.Delay(75, cancellationToken);

            for (int i = 0; i < clickCount; i++)
            {
                _inputService.VerifyForegroundPointerTarget(browserWindow, screenX, screenY);
                _inputService.VerifyCursorPosition(screenX, screenY);
                SendMouseClick(button);
                await Task.Delay(80, cancellationToken);
            }

            await Task.Delay(350, cancellationToken);
            var builder = new StringBuilder();
            builder.Append($"MCP tool result: Browser Use clicked {button} at {targetDescription}, mapped to screen ({screenX}, {screenY}).\ninput_mode: {inputMode}");
            if (!string.IsNullOrWhiteSpace(note))
            {
                builder.Append($"\nnote: {note}");
            }

            builder.Append(BuildPostActionContext(browserWindow));
            return builder.ToString();
        }

        private async Task<string> DragAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            EnsureInteractionAllowed();
            bool foreground = RequestsForegroundPointer(arguments);
            if (!foreground)
            {
                EnsureForegroundMode("drag", "For canvas drawing, supply foreground=true and the selected application's windowId.");
            }

            string coordinateSpace = ReadCoordinateSpace(arguments);
            var strokes = ReadDragStrokes(arguments, coordinateSpace == "screenshot" ? CurrentCapture(_browserWindow) : null);
            string button = AgentToolHelpers.GetFirstStringArgument(arguments, "button").Trim().ToLowerInvariant();
            if (button.Length == 0)
            {
                button = "left";
            }

            if (button is not ("left" or "right" or "middle"))
            {
                throw new InvalidOperationException($"Unsupported mouse button: {button}");
            }

            IntPtr browserWindow = await EnsureBrowserWindowAsync(cancellationToken);
            Rect rect = ReadWindowBounds(browserWindow);
            var (paths, description) = ResolveDragPaths(arguments, strokes, browserWindow, rect, coordinateSpace, foreground);
            bool alreadyForeground = GetForegroundWindow() == browserWindow;
            cancellationToken.ThrowIfCancellationRequested();
            ActivatePointerWindow(browserWindow, foreground, _controlledProcessId);
            VerifyUnchangedWindowBounds(browserWindow, rect);
            if (!alreadyForeground && strokes == null)
            {
                // Bringing a window forward can move controls inside unchanged outer bounds.
                (paths, description) = ResolveDragPaths(arguments, strokes, browserWindow, rect, coordinateSpace, foreground);
            }

            bool verify = AgentToolHelpers.GetBoolArgument(arguments, "verify", paths.Length > 1 ||
                GetWindowApplicationProcessName(browserWindow, _controlledProcessId).Equals("mspaint", StringComparison.OrdinalIgnoreCase));
            bool compareFrames = verify && _settingsProvider().BrowserUseCaptureEnabled;
            bool backgroundCapture = _settingsProvider().BrowserUseUiaDirectExecution;
            (AgentBrowserCapture? Frame, string? Error) before = default;
            if (compareFrames)
            {
                before = await TryCaptureStrokeFrameAsync(browserWindow, backgroundCapture, false, cancellationToken);
                VerifyUnchangedWindowBounds(browserWindow, rect);
            }

            await _inputService.DragAsync(browserWindow, paths, button, cancellationToken);
            await Task.Delay(450, cancellationToken);
            string visualResult;
            if (compareFrames)
            {
                var after = await TryCaptureStrokeFrameAsync(browserWindow, backgroundCapture, true, cancellationToken);
                if (after.Frame != null)
                {
                    _lastCapture = after.Frame;
                    _skipAutoCapture = true;
                }

                var windowPaths = paths.Select(path => path.Select(point => (point.X - rect.Left, point.Y - rect.Top)).ToArray()).ToArray();
                bool? changed = before.Frame != null && after.Frame != null
                    ? AgentBrowserCaptureService.HasStrokePixelChanges(before.Frame, after.Frame, windowPaths)
                    : null;
                visualResult = changed switch
                {
                    true => "visual_change_along_path: detected\nnext_action: Inspect the new screenshot for the expected strokes.",
                    false => "visual_change_along_path: not_detected\nnext_action: Inspect the new screenshot, canvas location, active tool, and selected color before retrying.",
                    null => "visual_change_along_path: unverified\nnote: " + (before.Error ?? after.Error ?? "The before and after frames cannot be compared.")
                };
            }
            else
            {
                visualResult = "visual_change_along_path: not_checked";
            }

            return $"MCP tool result: Browser Use sent {button} drag input {description}.\ninput_mode: foreground\n{visualResult}" +
                BuildPostActionContext(browserWindow);
        }

        private async Task<(AgentBrowserCapture? Frame, string? Error)> TryCaptureStrokeFrameAsync(IntPtr window,
            bool background, bool attach, CancellationToken cancellationToken)
        {
            try
            {
                return (await _captureService.CaptureAsync(window, background, cancellationToken, attach), null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return (null, ex.Message);
            }
        }

        private static (int X, int Y)[][]? ReadDragStrokes(JsonElement arguments, AgentBrowserCapture? capture)
        {
            if (arguments.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            bool hasPath = HasDragArray(arguments, "path", out JsonElement path);
            bool hasBatch = HasDragArray(arguments, "strokes", out JsonElement batch);
            if (!hasBatch)
            {
                return hasPath ? [ReadStrokePoints(path, "path")] : null;
            }

            if (batch.GetArrayLength() > MaxDragStrokes)
            {
                throw new InvalidOperationException($"Received {batch.GetArrayLength()} strokes. Split them into drag calls with at most {MaxDragStrokes} strokes each.");
            }

            var strokes = new List<(int X, int Y)[]>(batch.GetArrayLength());
            foreach (JsonElement stroke in batch.EnumerateArray())
            {
                strokes.Add(ReadStrokePoints(stroke, $"strokes[{strokes.Count}]"));
            }

            // Old native schemas could require both fields. Preserve distinct lines,
            // but avoid drawing a filler or the start of an existing stroke twice.
            if (hasPath)
            {
                var legacy = ReadStrokePoints(path, "path");
                if (strokes.Count == 1 && (IsUnusedDragAlternative(strokes[0], capture) ||
                    legacy.AsSpan().StartsWith(strokes[0])))
                {
                    strokes.Clear();
                }

                if (!IsUnusedDragAlternative(legacy, capture) && !strokes.Any(stroke => stroke.AsSpan().StartsWith(legacy)))
                {
                    strokes.Insert(0, legacy);
                }
            }

            if (strokes.Count == 0)
            {
                throw new InvalidOperationException("No drawable points were supplied. Send strokes with at least two points inside the target per stroke.");
            }

            int pointCount = strokes.Sum(stroke => stroke.Length);
            if (strokes.Count > MaxDragStrokes || pointCount > MaxDragPoints)
            {
                throw new InvalidOperationException($"Received {strokes.Count} strokes and {pointCount} points. Split them into calls with at most {MaxDragStrokes} strokes and {MaxDragPoints} points total per call.");
            }

            return strokes.ToArray();
        }

        private static bool HasDragArray(JsonElement arguments, string name, out JsonElement value)
        {
            if (!arguments.TryGetProperty(name, out value) || value.ValueKind == JsonValueKind.Null)
            {
                return false;
            }

            if (value.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException($"{name} must be an array. Omit unused fields or pass [].");
            }

            return value.GetArrayLength() > 0;
        }

        private static bool IsUnusedDragAlternative((int X, int Y)[] points, AgentBrowserCapture? capture)
        {
            if (points.Length != 2)
            {
                return false;
            }

            if (points[0] == default && points[1] == default)
            {
                return true;
            }

            // Only ignore an extra pair entirely in one padding band. A partial
            // out-of-bounds stroke must still fail before any pointer input.
            if (capture == null || points.Any(p => p.X < 0 || p.X >= capture.ImageWidth || p.Y < 0 || p.Y >= capture.ImageHeight))
            {
                return false;
            }

            return points.All(p => p.X < capture.PaddingLeft) ||
                points.All(p => p.X >= capture.PaddingLeft + capture.OriginalImageWidth) ||
                points.All(p => p.Y < capture.PaddingTop) ||
                points.All(p => p.Y >= capture.PaddingTop + capture.OriginalImageHeight);
        }

        private static (int X, int Y)[] ReadStrokePoints(JsonElement path, string field)
        {
            if (path.ValueKind != JsonValueKind.Array || path.GetArrayLength() is < 2 or > MaxDragPoints)
            {
                throw new InvalidOperationException($"{field} must contain 2 to {MaxDragPoints} points. Use strokes=[[[x1,y1],[x2,y2]]] for one line.");
            }

            var points = new (int X, int Y)[path.GetArrayLength()];
            int index = 0;
            foreach (JsonElement point in path.EnumerateArray())
            {
                int x = 0;
                int y = 0;
                bool valid = point.ValueKind == JsonValueKind.Array
                    ? point.GetArrayLength() == 2 &&
                        TryReadCoordinate(point[0], out x) && TryReadCoordinate(point[1], out y)
                    : TryGetInt(point, "x", out x) && TryGetInt(point, "y", out y);
                if (!valid)
                {
                    throw new InvalidOperationException($"{field}[{index}] must be an integer [x, y] pair or an object with integer x and y.");
                }

                points[index++] = (x, y);
            }

            return points;
        }

        private ((int X, int Y)[][] Paths, string Description) ResolveDragPaths(JsonElement arguments,
            (int X, int Y)[][]? strokes, IntPtr window, Rect rect, string coordinateSpace, bool requireInside)
        {
            int width = rect.Right - rect.Left;
            int height = rect.Bottom - rect.Top;
            if (strokes != null)
            {
                var mapped = new (int X, int Y)[strokes.Length][];
                for (int stroke = 0; stroke < strokes.Length; stroke++)
                {
                    var strokePoints = strokes[stroke];
                    var screenPath = new (int X, int Y)[strokePoints.Length];
                    for (int index = 0; index < strokePoints.Length; index++)
                    {
                        TryResolvePoint(string.Empty, true, strokePoints[index].X, true, strokePoints[index].Y, coordinateSpace,
                            window, rect, width, height, out int screenX, out int screenY, out _, requireInside: true);
                        screenPath[index] = (screenX, screenY);
                    }

                    mapped[stroke] = screenPath;
                }

                return (mapped, $"for {strokes.Length} stroke(s) through {strokes.Sum(path => path.Length)} points in {coordinateSpace} coordinates");
            }

            string startRef = AgentToolHelpers.GetFirstStringArgument(arguments, "startRef", "fromRef", "start_ref", "from_ref").Trim();
            string endRef = AgentToolHelpers.GetFirstStringArgument(arguments, "endRef", "toRef", "end_ref", "to_ref", "targetRef", "target_ref").Trim();

            bool hasStartX = TryGetFirstInt(arguments, out int startX, "startX", "fromX", "start_x", "from_x");
            bool hasStartY = TryGetFirstInt(arguments, out int startY, "startY", "fromY", "start_y", "from_y");

            bool hasEndX = TryGetFirstInt(arguments, out int endX, "endX", "toX", "end_x", "to_x", "targetX", "target_x");
            bool hasEndY = TryGetFirstInt(arguments, out int endY, "endY", "toY", "end_y", "to_y", "targetY", "target_y");

            if (string.IsNullOrWhiteSpace(startRef) && !hasStartX && !hasStartY)
            {
                startRef = AgentToolHelpers.GetFirstStringArgument(arguments, "ref", "elementRef", "element_ref").Trim();
                if (string.IsNullOrWhiteSpace(startRef))
                {
                    hasStartX = TryGetFirstInt(arguments, out startX, "x");
                    hasStartY = TryGetFirstInt(arguments, out startY, "y");
                }
            }

            if (startRef.Length == 0 && endRef.Length == 0 && startX == 0 && startY == 0 && endX == 0 && endY == 0)
            {
                throw new InvalidOperationException("Give a nonempty strokes array or actual drag endpoints. All-zero endpoint placeholders cannot draw a line.");
            }

            if (!TryResolvePoint(startRef, hasStartX, startX, hasStartY, startY, coordinateSpace, window, rect, width, height,
                out int startScreenX, out int startScreenY, out string startDesc, requireInside))
            {
                throw new InvalidOperationException("drag requires a valid start location (startRef or startX and startY coordinates).");
            }

            if (!TryResolvePoint(endRef, hasEndX, endX, hasEndY, endY, coordinateSpace, window, rect, width, height,
                out int endScreenX, out int endScreenY, out string endDesc, requireInside))
            {
                throw new InvalidOperationException("drag requires a valid end location (endRef or endX and endY coordinates).");
            }

            const int steps = 15;
            var path = new (int X, int Y)[steps + 1];
            path[0] = (startScreenX, startScreenY);
            for (int step = 1; step <= steps; step++)
            {
                double fraction = (double)step / steps;
                path[step] = (startScreenX + (int)Math.Round((endScreenX - startScreenX) * fraction),
                    startScreenY + (int)Math.Round((endScreenY - startScreenY) * fraction));
            }

            return ([path], $"from {startDesc} to {endDesc}");
        }

        private bool TryResolvePoint(
            string elementRef,
            bool hasX,
            int x,
            bool hasY,
            int y,
            string coordinateSpace,
            IntPtr browserWindow,
            Rect rect,
            int windowWidth,
            int windowHeight,
            out int screenX,
            out int screenY,
            out string description,
            bool requireInside = false)
        {
            screenX = 0;
            screenY = 0;
            description = string.Empty;

            if (!string.IsNullOrWhiteSpace(elementRef))
            {
                var target = _accessibility.ResolveRef(elementRef, browserWindow);

                screenX = target.ScreenX;
                screenY = target.ScreenY;
                description = $"ref {elementRef}";
                return true;
            }

            if (!hasX || !hasY)
            {
                return false;
            }

            if (coordinateSpace == "screenshot")
            {
                AgentBrowserCapture? capture = CurrentCapture(browserWindow);
                if (capture == null)
                {
                    throw new InvalidOperationException("Screenshot coordinates require a prior explicit mcp_browser_use_capture result. Prefer a stable accessibility ref when available.");
                }

                if (capture.Background || requireInside)
                {
                    int imageX = x - capture.PaddingLeft;
                    int imageY = y - capture.PaddingTop;
                    if (capture.WindowWidth != windowWidth || capture.WindowHeight != windowHeight)
                    {
                        throw new InvalidOperationException("The window size changed. Capture it again before using screenshot coordinates.");
                    }

                    if (imageX < 0 || imageX >= capture.OriginalImageWidth || imageY < 0 || imageY >= capture.OriginalImageHeight)
                    {
                        throw new InvalidOperationException("Choose a point inside the captured window, outside the screenshot padding.");
                    }

                    if (capture.Background)
                    {
                        screenX = rect.Left + capture.ContentOffsetX + AgentBrowserCaptureService.ScalePixelCenter(imageX, capture.OriginalImageWidth, capture.ContentWidth);
                        screenY = rect.Top + capture.ContentOffsetY + AgentBrowserCaptureService.ScalePixelCenter(imageY, capture.OriginalImageHeight, capture.ContentHeight);
                        description = $"screenshot ({x}, {y})";
                        return true;
                    }
                }

                x = Math.Clamp(x, 0, capture.ImageWidth - 1);
                y = Math.Clamp(y, 0, capture.ImageHeight - 1);

                int origX = x - capture.PaddingLeft;
                int origY = y - capture.PaddingTop;

                origX = Math.Clamp(origX, 0, capture.OriginalImageWidth - 1);
                origY = Math.Clamp(origY, 0, capture.OriginalImageHeight - 1);

                screenX = rect.Left + Math.Clamp(
                    (int)Math.Round((origX + 0.5) * (windowWidth / (double)capture.OriginalImageWidth)),
                    0,
                    windowWidth - 1);
                screenY = rect.Top + Math.Clamp(
                    (int)Math.Round((origY + 0.5) * (windowHeight / (double)capture.OriginalImageHeight)),
                    0,
                    windowHeight - 1);
                description = $"screenshot ({x}, {y})";
                return true;
            }
            else if (coordinateSpace == "window")
            {
                if (requireInside && (x < 0 || x >= windowWidth || y < 0 || y >= windowHeight))
                {
                    throw new InvalidOperationException("Choose coordinates inside the selected window.");
                }

                x = Math.Clamp(x, 0, windowWidth - 1);
                y = Math.Clamp(y, 0, windowHeight - 1);

                screenX = rect.Left + x;
                screenY = rect.Top + y;
                description = $"window ({x}, {y})";
                return true;
            }

            throw new InvalidOperationException($"Unsupported coordinate space: {coordinateSpace}");
        }

        private static bool TryGetFirstInt(JsonElement arguments, out int value, params string[] names)
        {
            foreach (string name in names)
            {
                if (AgentToolHelpers.TryGetIntArgument(arguments, name, out value))
                {
                    return true;
                }
            }

            value = 0;
            return false;
        }

        private async Task<string> TypeTextAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            EnsureInteractionAllowed();
            string text = AgentToolHelpers.GetFirstStringArgument(arguments, "text", "value", "content");
            string elementRef = AgentToolHelpers.GetFirstStringArgument(arguments, "ref", "elementRef", "element_ref").Trim();
            string submitRef = AgentToolHelpers.GetFirstStringArgument(arguments, "submitRef", "submit_ref").Trim();
            bool replace = AgentToolHelpers.GetBoolArgument(arguments, "replace", false);
            bool pressEnter = AgentToolHelpers.GetBoolArgument(arguments, "pressEnter", false);
            bool background = _settingsProvider().BrowserUseUiaDirectExecution;
            if (submitRef.Length > 0 && (!background || !replace || elementRef.Length == 0 ||
                submitRef.Equals(elementRef, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException("submitRef requires background mode, replace=true, and separate current refs for the text field and submit button or link.");
            }

            IntPtr browserWindow = await EnsureBrowserWindowAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if ((pressEnter || submitRef.Length > 0 || text.Contains('\n') || text.Contains('\r')) &&
                IsLaunchWindow(browserWindow))
            {
                await ConfirmKeyboardLaunchAsync(browserWindow, "type_text + Enter/Submit", text, cancellationToken);
            }
            if (background && elementRef.Length > 0 && replace)
            {
                Action? submit = submitRef.Length > 0 ? _accessibility.PrepareSubmitAction(submitRef, browserWindow) : null;
                var writeResult = _accessibility.TrySetValueDirect(elementRef, browserWindow, text);
                if (writeResult is { } completed)
                {
                    await Task.Delay(150, cancellationToken);
                    var submission = CompleteBackgroundTextSubmission(completed.ValueVerified, pressEnter, submit);
                    if (submission.Dispatched)
                    {
                        await Task.Delay(350, cancellationToken);
                    }

                    string verification = completed.ValueVerified ? "exact_match" : "unconfirmed";
                    return $"MCP tool result: Browser Use completed ValuePattern.SetValue for {text.Length:N0} characters.\ninput_mode: uia_direct\n" +
                        $"text_status: applied\nvalue_verification: {verification}\n{submission.Details}" + BuildPostActionContext(browserWindow);
                }

                if (submit != null)
                {
                    throw new InvalidOperationException("The text field does not support UIA ValuePattern. Neither text input nor submitRef was dispatched. Choose a writable field ref.");
                }
            }

            if (background)
            {
                IntPtr target = elementRef.Length > 0
                    ? _accessibility.ResolveNativeHandle(elementRef, browserWindow)
                    : TryGetFocusedControl(browserWindow);
                string backgroundError = target == IntPtr.Zero
                    ? replace
                        ? "This field exposes neither writable UIA ValuePattern nor native Edit input."
                        : "This field has no native Edit control for caret-based typing."
                    : string.Empty;
                if (target != IntPtr.Zero)
                {
                    try
                    {
                        AgentWindowsBackgroundInput.TypeText(browserWindow, target, text, replace, pressEnter);
                        return await BuildBackgroundInputResultAsync($"sent {text.Length:N0} text characters to a native Edit control", browserWindow, 150, cancellationToken);
                    }
                    catch (InvalidOperationException ex) when (!text.Contains('\0'))
                    {
                        // TypeText validates the target before it queues any message,
                        // so a rejected target has not received input yet.
                        backgroundError = ex.Message;
                    }
                }

                // Word document canvases and similar custom controls expose neither a writable
                // UIA ValuePattern nor a native Edit control, and they ignore posted window messages.
                // Activate the window and inject real keyboard input instead of failing the call.
                return await TypeTextForegroundAsync(text, elementRef, replace, pressEnter, browserWindow,
                    "foreground_keyboard_fallback",
                    $"background input was unavailable ({backgroundError}) The target window was activated and text was injected with foreground SendInput.",
                    cancellationToken);
            }

            return await TypeTextForegroundAsync(text, elementRef, replace, pressEnter, browserWindow,
                "foreground", null, cancellationToken);
        }

        private static IntPtr TryGetFocusedControl(IntPtr window)
        {
            try
            {
                return AgentWindowsBackgroundInput.GetFocusedControl(window);
            }
            catch (InvalidOperationException)
            {
                return IntPtr.Zero;
            }
        }

        private async Task<string> TypeTextForegroundAsync(
            string text,
            string elementRef,
            bool replace,
            bool pressEnter,
            IntPtr browserWindow,
            string inputMode,
            string? note,
            CancellationToken cancellationToken)
        {
            // An explicit ref must target that field even when ValuePattern is absent.
            if (elementRef.Length > 0)
            {
                _accessibility.ResolveRef(elementRef, browserWindow);

                _inputService.FocusWindow(browserWindow);
                if (GetForegroundWindow() != browserWindow)
                {
                    throw new InvalidOperationException("The text target could not be activated and revalidated. No text was sent.");
                }

                var target = _accessibility.ResolveRef(elementRef, browserWindow);
                _inputService.SetCursorPosition(target.ScreenX, target.ScreenY);
                _inputService.VerifyCursorPosition(target.ScreenX, target.ScreenY);
                SendMouseClick("left");
                await Task.Delay(80, cancellationToken);
            }

            // FocusBrowserWindow rejects background mode, so activate the window directly here.
            _inputService.FocusWindow(browserWindow);
            if (GetForegroundWindow() != browserWindow)
            {
                throw new InvalidOperationException("The text target window was not activated. No text was sent.");
            }

            if (replace)
            {
                SendShortcut(0x11, 0x41); // Ctrl+A
            }

            SendUnicodeText(text);
            if (pressEnter)
            {
                SendVirtualKey(0x0D);
            }

            await Task.Delay(150, cancellationToken);
            var builder = new StringBuilder();
            builder.Append($"MCP tool result: Browser Use typed {text.Length:N0} characters.\ninput_mode: {inputMode}");
            if (!string.IsNullOrWhiteSpace(note))
            {
                builder.Append($"\nnote: {note} Inspect the result before retrying.");
            }

            builder.Append(BuildPostActionContext(browserWindow));
            return builder.ToString();
        }

        private static (bool Dispatched, string Details) CompleteBackgroundTextSubmission(bool valueVerified, bool pressEnter, Action? submit)
        {
            if (!valueVerified)
            {
                string status = pressEnter || submit != null ? "not_dispatched" : "not_requested";
                return (false, $"submit_status: {status}\nnext_action: Inspect the fresh snapshot to verify the value before the next action. Avoid repeating a successful write.");
            }

            if (submit == null)
            {
                return pressEnter
                    ? (false, "submit_status: requires_click\nnext_action: The field was filled. Click the submit button or a matching suggestion from the fresh snapshot by ref. Use read_page after results appear.")
                    : (false, "submit_status: not_requested");
            }

            try
            {
                submit();
                return (true, "submit_status: dispatched\nnext_action: Inspect the new page or use read_page after results appear.");
            }
            catch (Exception ex) when (ex is InvalidOperationException or COMException or InvalidComObjectException)
            {
                return (false, $"submit_status: unconfirmed\nsubmit_error: {ex.Message}\nnext_action: The field was filled. Inspect the fresh snapshot for results or a current submit control before trying again.");
            }
        }

        private static bool IsLaunchWindow(IntPtr window)
        {
            GetWindowThreadProcessId(window, out uint processId);
            return TryGetProcessName(processId).ToLowerInvariant() is
                "explorer" or "searchhost" or "searchapp" or "startmenuexperiencehost" or
                "taskmgr" or "powertoys.powerlauncher" or "powertoys.commandpalette";
        }

        private async Task ConfirmKeyboardLaunchAsync(IntPtr window, string shortcut, string text, CancellationToken token)
        {
            EnsureComputerUseEnabled();
            GetWindowThreadProcessId(window, out uint processId);
            string target = $"{shortcut}\n{TryGetProcessName(processId)} — {SanitizeWindowTitle(GetWindowTitle(window))}";
            bool approved = await _confirmShellLaunchAsync(target, text, token);
            token.ThrowIfCancellationRequested();
            if (!approved)
            {
                throw new InvalidOperationException("Keyboard launch declined. Do not retry or use another launch method.");
            }
            EnsureInteractionAllowed();
            EnsureComputerUseEnabled();
            GetWindowThreadProcessId(window, out uint currentId);
            if (processId == 0 || currentId != processId || !IsWindowVisible(window))
            {
                throw new InvalidOperationException("The approved window is no longer available.");
            }
        }

        private async Task<string> PressKeyAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            EnsureInteractionAllowed();
            string[] parts = AgentToolHelpers.GetFirstStringArgument(arguments, "key").Split('+', StringSplitOptions.TrimEntries);
            string key = parts[^1];
            if (!TryMapKey(key, out ushort virtualKey))
            {
                throw new InvalidOperationException($"Unsupported browser key: {key}");
            }

            bool ctrl = AgentToolHelpers.GetBoolArgument(arguments, "ctrl", false);
            bool alt = AgentToolHelpers.GetBoolArgument(arguments, "alt", false);
            bool shift = AgentToolHelpers.GetBoolArgument(arguments, "shift", false);
            bool win = AgentToolHelpers.GetBoolArgument(arguments, "win", false);
            foreach (string modifier in parts[..^1])
            {
                switch (modifier.ToLowerInvariant())
                {
                    case "ctrl": case "control": ctrl = true; break;
                    case "alt": alt = true; break;
                    case "shift": shift = true; break;
                    case "win": case "windows": case "meta": win = true; break;
                    default: throw new InvalidOperationException($"Unsupported key modifier: {modifier}");
                }
            }
            if (win && (ctrl || alt || shift || virtualKey is not ('R' or 'X' or 'S')))
            {
                throw new InvalidOperationException("Only Win+R, Win+X and Win+S are supported Windows shortcuts.");
            }
            bool background = _settingsProvider().BrowserUseUiaDirectExecution;
            if (background && (ctrl || alt || shift || win))
            {
                throw new InvalidOperationException("Background key input supports unmodified keys. Use a UIA ref for the corresponding command.");
            }

            IntPtr browserWindow = await EnsureBrowserWindowAsync(cancellationToken);
            if (AgentWindowsInputService.RequiresShortcutApproval(virtualKey, ctrl, alt, shift, win, _controlledWindowIsBrowser) ||
                (virtualKey == 0x0D && IsLaunchWindow(browserWindow)) ||
                (!_controlledWindowIsBrowser && ctrl && virtualKey is 'T' or 'N' &&
                    AgentWindowsApplicationResolver.RequiresShellApproval(TryGetProcessName(_controlledProcessId))))
            {
                string shortcut = (win ? "Win+" : "") + (ctrl ? "Ctrl+" : "") + (alt ? "Alt+" : "") +
                    (shift ? "Shift+" : "") + (key.Length == 1 ? key.ToUpperInvariant() : key);
                await ConfirmKeyboardLaunchAsync(browserWindow, shortcut, string.Empty, cancellationToken);
            }
            if (background)
            {
                cancellationToken.ThrowIfCancellationRequested();
                AgentWindowsBackgroundInput.PressKey(browserWindow, virtualKey);
                return await BuildBackgroundInputResultAsync($"queued key {key}", browserWindow, 120, cancellationToken);
            }

            FocusBrowserWindow(browserWindow);
            cancellationToken.ThrowIfCancellationRequested();
            _inputService.SendKeyWithModifiers(virtualKey, ctrl, alt, shift, win);
            await Task.Delay(120, cancellationToken);
            return $"MCP tool result: Browser Use pressed {key}." +
                BuildPostActionContext(browserWindow);
        }

        private async Task<string> ScrollAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            EnsureInteractionAllowed();
            IntPtr browserWindow = await EnsureBrowserWindowAsync(cancellationToken);
            int deltaY = AgentToolHelpers.GetIntArgument(arguments, "deltaY", -720);
            int deltaX = AgentToolHelpers.GetIntArgument(arguments, "deltaX", 0);
            if (_settingsProvider().BrowserUseUiaDirectExecution)
            {
                return await ScrollInBackgroundAsync(arguments, browserWindow, deltaX, deltaY, cancellationToken);
            }

            FocusBrowserWindow(browserWindow);
            if (GetWindowRect(browserWindow, out Rect rect))
            {
                _inputService.PositionCursor(
                    rect.Left + ((rect.Right - rect.Left) / 2),
                    rect.Top + ((rect.Bottom - rect.Top) / 2));
            }

            if (deltaY != 0)
            {
                SendMouseWheel(deltaY, horizontal: false);
            }

            if (deltaX != 0)
            {
                SendVirtualKeyDown(0x10);
                SendMouseWheel(deltaX, horizontal: true);
                SendVirtualKeyUp(0x10);
            }

            await Task.Delay(150, cancellationToken);
            return $"MCP tool result: Browser Use scrolled (deltaY: {deltaY}, deltaX: {deltaX})." +
                BuildPostActionContext(browserWindow);
        }

        private async Task<string> ScrollInBackgroundAsync(JsonElement arguments, IntPtr window, int deltaX, int deltaY,
            CancellationToken cancellationToken)
        {
            if (deltaX == 0 && deltaY == 0)
            {
                return "MCP tool result: Browser Use received zero scroll deltas.";
            }

            cancellationToken.ThrowIfCancellationRequested();
            string elementRef = AgentToolHelpers.GetFirstStringArgument(arguments, "ref", "elementRef", "element_ref").Trim();
            int screenX;
            int screenY;
            if (elementRef.Length > 0)
            {
                // A UIA scroll call has discrete steps. Use wheel messages for larger deltas.
                if (Math.Abs((long)deltaX) <= 1200 && Math.Abs((long)deltaY) <= 1200 &&
                    _accessibility.TryScrollDirect(elementRef, window, deltaX, deltaY))
                {
                    await Task.Delay(150, cancellationToken);
                    return $"MCP tool result: Browser Use dispatched ScrollPattern.Scroll for ref {elementRef}.\ninput_mode: uia_direct" +
                        BuildPostActionContext(window);
                }

                var target = _accessibility.ResolveRef(elementRef, window);

                (screenX, screenY) = (target.ScreenX, target.ScreenY);
            }
            else
            {
                if (!GetWindowRect(window, out Rect rect))
                {
                    throw new InvalidOperationException("Cannot read the controlled window bounds.");
                }

                screenX = rect.Left + ((rect.Right - rect.Left) / 2);
                screenY = rect.Top + ((rect.Bottom - rect.Top) / 2);
            }

            AgentWindowsBackgroundInput.Scroll(window, screenX, screenY, deltaX, deltaY);
            return await BuildBackgroundInputResultAsync($"queued wheel input (deltaY: {deltaY}, deltaX: {deltaX})", window, 150, cancellationToken);
        }

        private async Task<string> NavigateAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            EnsureForegroundMode("navigate", "Use an accessible browser navigation button by ref.");
            string action = AgentToolHelpers.GetFirstStringArgument(arguments, "action", "command").Trim().ToLowerInvariant();
            IntPtr browserWindow = await EnsureBrowserWindowAsync(cancellationToken, requireBrowser: true);
            FocusBrowserWindow(browserWindow);
            switch (action)
            {
                case "back": SendShortcut(0x12, 0x25); break; // Alt+Left
                case "forward": SendShortcut(0x12, 0x27); break; // Alt+Right
                case "refresh": SendShortcut(0x11, 0x52); break; // Ctrl+R
                case "stop": SendVirtualKey(0x1B); break;
                case "home": SendShortcut(0x12, 0x24); break; // Alt+Home
                default: throw new InvalidOperationException($"Unsupported navigation action: {action}");
            }

            await Task.Delay(200, cancellationToken);
            return $"MCP tool result: Browser Use navigation action completed: {action}." +
                BuildPostActionContext(browserWindow);
        }

        private async Task<string> TabAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            EnsureForegroundMode("tab", "Use an accessible tab or tab button by ref.");
            string action = AgentToolHelpers.GetFirstStringArgument(arguments, "action", "command").Trim().ToLowerInvariant();
            IntPtr browserWindow = await EnsureBrowserWindowAsync(cancellationToken, requireBrowser: true);
            FocusBrowserWindow(browserWindow);
            switch (action)
            {
                case "new": SendShortcut(0x11, 0x54); break; // Ctrl+T
                case "close": SendShortcut(0x11, 0x57); break; // Ctrl+W
                case "next": SendKeyWithModifiers(0x09, ctrl: true, alt: false, shift: false); break;
                case "previous": SendKeyWithModifiers(0x09, ctrl: true, alt: false, shift: true); break;
                case "reopen": SendKeyWithModifiers(0x54, ctrl: true, alt: false, shift: true); break;
                default: throw new InvalidOperationException($"Unsupported tab action: {action}");
            }

            await Task.Delay(200, cancellationToken);
            return $"MCP tool result: Browser Use tab action completed: {action}." +
                BuildPostActionContext(browserWindow);
        }

        private async Task<string> FindAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            EnsureInteractionAllowed();
            EnsureForegroundMode("find", "Use read_page or snapshot to search exposed page text.");
            string text = AgentToolHelpers.GetFirstStringArgument(arguments, "text", "query", "find");
            if (string.IsNullOrEmpty(text))
            {
                throw new InvalidOperationException("find requires non-empty text.");
            }

            IntPtr browserWindow = await EnsureBrowserWindowAsync(cancellationToken, requireBrowser: true);
            FocusBrowserWindow(browserWindow);
            SendShortcut(0x11, 0x46); // Ctrl+F
            await Task.Delay(100, cancellationToken);
            SendShortcut(0x11, 0x41);
            SendUnicodeText(text);
            if (AgentToolHelpers.GetBoolArgument(arguments, "next", false))
            {
                SendVirtualKey(0x0D);
            }

            await Task.Delay(120, cancellationToken);
            return $"MCP tool result: Browser Use searched the page for: {text}" +
                BuildPostActionContext(browserWindow);
        }

        private async Task<string> BuildBackgroundInputResultAsync(string action, IntPtr window, int delay,
            CancellationToken cancellationToken)
        {
            await Task.Delay(delay, cancellationToken);
            return $"MCP tool result: Browser Use {action}. Inspect the result because the target may ignore window messages.\ninput_mode: window_message" +
                BuildPostActionContext(window);
        }

        private string BuildPostActionContext(IntPtr browserWindow)
        {
            // Keep the last explicit capture so screenshot coordinates stay valid after interactions.
            // It is replaced by a new capture and cleared only when the controlled window changes.
            string context;
            try
            {
                context = "\n" + _accessibility.CaptureSnapshot(browserWindow, _snapshotNodeLimit);
            }
            catch (Exception ex)
            {
                context = $"\n(Warning: Accessibility snapshot after interaction failed: {ex.Message})";
            }

            return context;
        }

        private async Task<string> AppendAutoCaptureResultAsync(string toolName, string result, CancellationToken cancellationToken)
        {
            if (_skipAutoCapture || !AutoCaptureToolNames.Contains(toolName))
            {
                return result;
            }

            EditorSettings settings = _settingsProvider();
            if (!settings.BrowserUseAutoCaptureAfterAction)
            {
                return result;
            }

            if (!settings.BrowserUseCaptureEnabled)
            {
                return result.TrimEnd() + "\n(Warning: Auto capture after action is enabled, but image capture is disabled in Browser Use settings.)";
            }

            IntPtr browserWindow = _browserWindow;
            if (browserWindow == IntPtr.Zero || !IsWindow(browserWindow) || !IsWindowVisible(browserWindow))
            {
                return result.TrimEnd() + "\n(Warning: Auto capture after action was skipped because the controlled window is no longer available.)";
            }

            GetWindowThreadProcessId(browserWindow, out uint processId);
            if (processId == 0 || processId != _controlledProcessId)
            {
                return result.TrimEnd() + "\n(Warning: Auto capture after action was skipped because the controlled window changed.)";
            }

            try
            {
                AgentBrowserCapture capture = await _captureService.CaptureAsync(
                    browserWindow,
                    settings.BrowserUseUiaDirectExecution,
                    cancellationToken);
                _lastCapture = capture;

                var builder = new StringBuilder(result.TrimEnd());
                builder.AppendLine();
                builder.AppendLine(capture.ImageAttached
                    ? $"auto_capture_after_action: attached ({capture.ImageWidth}x{capture.ImageHeight}, available to the next model call)"
                    : $"auto_capture_after_action: captured ({capture.ImageWidth}x{capture.ImageHeight}, image not attached)");
                if (capture.ImageAttached)
                {
                    builder.AppendLine("next_action: Inspect the attached screenshot to verify the action result. Do not call capture or capture_target again only to confirm this action.");
                }

                return builder.ToString().TrimEnd();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return result.TrimEnd() + $"\n(Warning: Auto capture after action failed: {ex.Message})";
            }
        }

        private static List<WindowInfo> EnumerateControllableWindows()
        {
            var windows = new List<WindowInfo>();
            EnumWindows((handle, _) =>
            {
                if (TryCreateWindowInfo(handle, out WindowInfo window))
                {
                    windows.Add(window);
                }

                return true;
            }, IntPtr.Zero);

            IntPtr foreground = GetForegroundWindow();
            return windows
                .OrderByDescending(item => item.Handle == foreground)
                .ThenBy(item => item.ProcessName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        private static bool TryCreateWindowInfo(IntPtr handle, out WindowInfo window)
        {
            window = new WindowInfo();
            if (handle == IntPtr.Zero || !IsWindowVisible(handle))
            {
                return false;
            }

            string title = GetWindowTitle(handle);
            if (string.IsNullOrWhiteSpace(title))
            {
                return false;
            }

            GetWindowThreadProcessId(handle, out uint processId);
            if (processId == 0 || processId == (uint)Environment.ProcessId || !GetWindowRect(handle, out Rect bounds))
            {
                return false;
            }

            if (bounds.Right <= bounds.Left || bounds.Bottom <= bounds.Top)
            {
                return false;
            }

            window = new WindowInfo
            {
                Handle = handle,
                ProcessId = processId,
                ProcessName = GetWindowApplicationProcessName(handle, processId),
                Title = title,
                Bounds = bounds
            };
            return true;
        }

        private static string GetWindowApplicationProcessName(IntPtr window, uint processId)
        {
            string processName = TryGetProcessName(processId);
            if (!processName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
            {
                return processName;
            }

            // UWP windows keep a shell-owned top-level HWND and a child owned by the actual app.
            var className = new StringBuilder(64);
            EnumChildWindows(window, (child, _) =>
            {
                GetWindowThreadProcessId(child, out uint childProcessId);
                if (childProcessId != 0 && childProcessId != processId &&
                    GetClassName(child, className, className.Capacity) > 0 &&
                    className.ToString().Equals("Windows.UI.Core.CoreWindow", StringComparison.Ordinal))
                {
                    string appName = TryGetProcessName(childProcessId);
                    if (appName.Length > 0)
                    {
                        processName = appName;
                        return false;
                    }
                }

                return true;
            }, IntPtr.Zero);
            return processName;
        }

        private void SelectControlledWindow(WindowInfo window)
        {
            SetControlledWindow(window.Handle, window.ProcessId, IsDefaultBrowserProcess(window.ProcessName));
        }

        private void SetControlledWindow(IntPtr window, uint processId, bool isBrowser)
        {
            _browserWindow = window;
            _controlledProcessId = processId;
            _controlledWindowIsBrowser = isBrowser;
            _lastCapture = null;
            _snapshotNodeLimit = DefaultAccessibilityNodeLimit;
        }

        private bool IsDefaultBrowserProcess(string processName)
        {
            string defaultBrowser = GetDefaultBrowserProcessName();
            return !string.IsNullOrWhiteSpace(defaultBrowser) &&
                processName.Equals(defaultBrowser, StringComparison.OrdinalIgnoreCase);
        }

        private static string FormatWindowId(IntPtr handle)
        {
            return $"0x{handle.ToInt64():X}";
        }

        private static bool TryParseWindowId(string value, out IntPtr handle)
        {
            handle = IntPtr.Zero;
            string text = value.Trim();
            try
            {
                long numeric = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    ? Convert.ToInt64(text[2..], 16)
                    : Convert.ToInt64(text, System.Globalization.CultureInfo.InvariantCulture);
                handle = new IntPtr(numeric);
                return handle != IntPtr.Zero;
            }
            catch
            {
                return false;
            }
        }

        private static string SanitizeWindowTitle(string title)
        {
            return title.Replace('\r', ' ').Replace('\n', ' ').Trim();
        }

        private async Task<IntPtr> EnsureBrowserWindowAsync(
            CancellationToken cancellationToken,
            bool requireBrowser = false)
        {
            if (_settingsProvider().BrowserUseUiaDirectExecution && requireBrowser && !_controlledWindowIsBrowser)
            {
                throw new InvalidOperationException("The selected window is an application. Select a browser window to use this command.");
            }

            if (TryGetBrowserWindow(out IntPtr browserWindow, requireBrowser))
            {
                return browserWindow;
            }

            if (!requireBrowser && _browserWindow != IntPtr.Zero && !_controlledWindowIsBrowser)
            {
                throw new InvalidOperationException(
                    "The selected Computer Use application window is no longer available. Use list_windows, focus_window, or open_app to select it again.");
            }

            if (_settingsProvider().BrowserUseUiaDirectExecution)
            {
                throw new InvalidOperationException("No matching window is available for background control. Use list_windows and focus_window to select an open window, or open_app to launch one explicitly.");
            }

            LaunchDefaultBrowser("about:blank");
            return await WaitForBrowserWindowAsync(cancellationToken);
        }

        private bool TryGetBrowserWindow(out IntPtr browserWindow, bool requireBrowser = false)
        {
            if (_browserWindow != IntPtr.Zero &&
                IsWindow(_browserWindow) &&
                IsWindowVisible(_browserWindow) &&
                (!requireBrowser || _controlledWindowIsBrowser))
            {
                GetWindowThreadProcessId(_browserWindow, out uint processId);
                if (processId != 0 && processId == _controlledProcessId)
                {
                    browserWindow = _browserWindow;
                    return true;
                }
            }

            if (_browserWindow != IntPtr.Zero && (_settingsProvider().BrowserUseUiaDirectExecution ||
                (!requireBrowser && !_controlledWindowIsBrowser)))
            {
                browserWindow = IntPtr.Zero;
                return false;
            }

            string processName = GetDefaultBrowserProcessName();
            if (!string.IsNullOrWhiteSpace(processName))
            {
                List<Process> processes = Process.GetProcessesByName(processName)
                    .Where(item => item.MainWindowHandle != IntPtr.Zero && IsWindowVisible(item.MainWindowHandle))
                    .ToList();
                IntPtr foreground = GetForegroundWindow();
                Process? process = processes.FirstOrDefault(item => item.MainWindowHandle == foreground) ??
                    processes.FirstOrDefault();
                if (process != null)
                {
                    SetControlledWindow(process.MainWindowHandle, (uint)process.Id, isBrowser: true);
                    browserWindow = _browserWindow;
                    return true;
                }
            }

            browserWindow = IntPtr.Zero;
            return false;
        }

        private async Task<IntPtr> WaitForBrowserWindowAsync(CancellationToken cancellationToken)
        {
            DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(8);
            while (DateTimeOffset.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TryGetBrowserWindow(out IntPtr browserWindow, requireBrowser: true))
                {
                    return browserWindow;
                }

                IntPtr foreground = GetForegroundWindow();
                if (foreground != IntPtr.Zero && IsWindowVisible(foreground))
                {
                    GetWindowThreadProcessId(foreground, out uint processId);
                    if (processId != (uint)Environment.ProcessId)
                    {
                        string defaultProcess = GetDefaultBrowserProcessName();
                        string foregroundProcess = TryGetProcessName(processId);
                        if (string.IsNullOrWhiteSpace(defaultProcess) ||
                            foregroundProcess.Equals(defaultProcess, StringComparison.OrdinalIgnoreCase))
                        {
                            SetControlledWindow(foreground, processId, isBrowser: true);
                            return foreground;
                        }
                    }
                }

                await Task.Delay(150, cancellationToken);
            }

            throw new InvalidOperationException("The Windows default browser window could not be found after launch.");
        }

        private void LaunchDefaultBrowser(string url)
        {
            string executable = GetDefaultBrowserExecutablePath();
            if (!string.IsNullOrWhiteSpace(executable))
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = executable,
                        Arguments = url,
                        UseShellExecute = true
                    });
                    return;
                }
                catch
                {
                    // Fall back to general shell launch if executable launch fails
                }
            }

            string launchUrl = url;
            if (url.Equals("about:blank", StringComparison.OrdinalIgnoreCase))
            {
                launchUrl = "https://www.google.com";
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = launchUrl,
                UseShellExecute = true
            });
        }

        private async Task NavigateAddressBarAsync(string url, CancellationToken cancellationToken)
        {
            SendShortcut(0x11, 0x4C); // Ctrl+L
            await Task.Delay(80, cancellationToken);
            SendUnicodeText(url);
            SendVirtualKey(0x0D);
        }

        private async Task<string> CopyCurrentUrlAsync(CancellationToken cancellationToken)
        {
            SendShortcut(0x11, 0x4C);
            await Task.Delay(80, cancellationToken);
            return await CopyFocusedSelectionAsync(selectAll: false, cancellationToken);
        }

        private async Task<string> CopyFocusedSelectionAsync(bool selectAll, CancellationToken cancellationToken)
        {
            if (selectAll)
            {
                SendShortcut(0x11, 0x41);
                await Task.Delay(80, cancellationToken);
            }

            uint sequence = _inputService.GetClipboardSequence();
            SendShortcut(0x11, 0x43);
            DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(2);
            while (DateTimeOffset.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_inputService.GetClipboardSequence() != sequence && TryReadClipboardText(out string text))
                {
                    return text;
                }

                await Task.Delay(40, cancellationToken);
            }

            return string.Empty;
        }

        private async Task<string> BuildStatusResultAsync(string header, IntPtr browserWindow, bool includeUrl, CancellationToken cancellationToken)
        {
            var builder = new StringBuilder();
            builder.AppendLine(header);
            builder.AppendLine($"window_id: {FormatWindowId(browserWindow)}");
            builder.AppendLine($"window_type: {(_controlledWindowIsBrowser ? "browser" : "application")}");
            builder.AppendLine($"input_mode: {(_settingsProvider().BrowserUseUiaDirectExecution ? "background" : "foreground")}");
            builder.AppendLine($"window_foreground: {(GetForegroundWindow() == browserWindow ? "true" : "false")}");
            builder.AppendLine($"title: {GetWindowTitle(browserWindow)}");
            GetWindowThreadProcessId(browserWindow, out uint processId);
            builder.AppendLine($"process: {GetWindowApplicationProcessName(browserWindow, processId)}");
            if (GetWindowRect(browserWindow, out Rect rect))
            {
                builder.AppendLine($"window_bounds: x={rect.Left}, y={rect.Top}, width={rect.Right - rect.Left}, height={rect.Bottom - rect.Top}");
                builder.AppendLine("click_coordinates: relative to the controlled window top-left when coordinateSpace is window");
            }

            if (includeUrl && !_settingsProvider().BrowserUseUiaDirectExecution)
            {
                FocusBrowserWindow(browserWindow);
                string url = await CopyCurrentUrlAsync(cancellationToken);
                SendVirtualKey(0x1B);
                builder.AppendLine($"url: {url}");
            }
            else if (includeUrl)
            {
                builder.AppendLine("url: not copied while UIA direct execution is enabled (copying requires foreground keyboard input)");
            }

            return builder.ToString().TrimEnd();
        }

        private void EnsureInteractionAllowed()
        {
            if (!_settingsProvider().BrowserUseAllowInteraction)
            {
                throw new InvalidOperationException("Click, typing, key, and scroll actions are disabled in Browser Use settings.");
            }
        }

        private void EnsureComputerUseEnabled()
        {
            if (!_settingsProvider().BrowserUseComputerUseEnabled)
            {
                throw new InvalidOperationException("Computer Use is disabled in Browser Use settings.");
            }
        }

        private bool RequestsForegroundPointer(JsonElement arguments)
        {
            if (!AgentToolHelpers.GetBoolArgument(arguments, "foreground", false))
            {
                return false;
            }

            EnsureComputerUseEnabled();
            if (ReadForegroundWindowId(arguments) != _browserWindow || _controlledProcessId == 0)
            {
                throw new InvalidOperationException("The windowId must match the selected application window. Use open_app or focus_window to select it first.");
            }

            return true;
        }

        private static IntPtr ReadForegroundWindowId(JsonElement arguments)
        {
            string id = AgentToolHelpers.GetFirstStringArgument(arguments, "windowId", "window_id", "id");
            if (!TryParseWindowId(id, out IntPtr window))
            {
                throw new InvalidOperationException("foreground=true requires an exact windowId returned by open_app, list_windows, or capture.");
            }

            return window;
        }

        private static string ReadCoordinateSpace(JsonElement arguments)
        {
            string space = AgentToolHelpers.GetFirstStringArgument(arguments, "coordinateSpace", "coordinate_space").Trim().ToLowerInvariant();
            return space.Length == 0 ? "screenshot" : space;
        }

        private static Rect ReadWindowBounds(IntPtr window)
        {
            if (!GetWindowRect(window, out Rect bounds) || bounds.Left >= bounds.Right || bounds.Top >= bounds.Bottom)
            {
                throw new InvalidOperationException("Cannot read the controlled window bounds.");
            }

            return bounds;
        }

        private static void VerifyUnchangedWindowBounds(IntPtr window, Rect previous)
        {
            Rect current = ReadWindowBounds(window);
            if (current.Left != previous.Left || current.Top != previous.Top ||
                current.Right != previous.Right || current.Bottom != previous.Bottom)
            {
                throw new InvalidOperationException("The window moved or resized during activation. Capture it again before sending a pointer gesture.");
            }
        }

        private void ActivatePointerWindow(IntPtr window, bool explicitForeground, uint expectedProcessId)
        {
            GetWindowThreadProcessId(window, out uint processId);
            if (processId == 0 || processId != expectedProcessId)
            {
                throw new InvalidOperationException("The selected window is no longer available. Select it again before sending foreground input.");
            }

            if (explicitForeground)
            {
                _inputService.FocusWindow(window);
            }
            else
            {
                FocusBrowserWindow(window);
            }
        }

        private void FocusBrowserWindow(IntPtr browserWindow)
        {
            EnsureForegroundMode("window activation", "Select the window with focus_window for background control.");
            _inputService.FocusWindow(browserWindow);
        }

        private void EnsureForegroundMode(string action, string guidance)
        {
            if (_settingsProvider().BrowserUseUiaDirectExecution)
            {
                throw new InvalidOperationException($"{action} requires foreground input. {guidance}");
            }
        }

        private string GetDefaultBrowserExecutablePath()
        {
            if (!string.IsNullOrWhiteSpace(_defaultBrowserExecutablePath))
            {
                return _defaultBrowserExecutablePath;
            }

            try
            {
                using RegistryKey? userChoice = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice");
                string progId = userChoice?.GetValue("ProgId") as string ?? string.Empty;
                if (string.IsNullOrWhiteSpace(progId))
                {
                    return string.Empty;
                }

                using RegistryKey? commandKey = Registry.ClassesRoot.OpenSubKey(progId + @"\shell\open\command");
                string command = commandKey?.GetValue(null) as string ?? string.Empty;
                _defaultBrowserExecutablePath = ExtractExecutablePath(command);
            }
            catch
            {
                _defaultBrowserExecutablePath = string.Empty;
            }

            return _defaultBrowserExecutablePath;
        }

        private string GetDefaultBrowserProcessName()
        {
            if (!string.IsNullOrWhiteSpace(_defaultBrowserProcessName))
            {
                return _defaultBrowserProcessName;
            }

            string executable = GetDefaultBrowserExecutablePath();
            if (!string.IsNullOrWhiteSpace(executable))
            {
                _defaultBrowserProcessName = System.IO.Path.GetFileNameWithoutExtension(executable);
            }

            return _defaultBrowserProcessName;
        }

        private static string ExtractExecutablePath(string command)
        {
            string trimmed = command.Trim();
            if (trimmed.StartsWith('"'))
            {
                int endQuote = trimmed.IndexOf('"', 1);
                return endQuote > 1 ? trimmed[1..endQuote] : string.Empty;
            }

            int exeEnd = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            return exeEnd >= 0 ? trimmed[..(exeEnd + 4)].Trim() : string.Empty;
        }

        private static string TryGetProcessName(uint processId)
        {
            try
            {
                return Process.GetProcessById((int)processId).ProcessName;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string GetWindowTitle(IntPtr browserWindow)
        {
            int length = GetWindowTextLength(browserWindow);
            var title = new StringBuilder(Math.Max(length + 1, 256));
            GetWindowText(browserWindow, title, title.Capacity);
            return title.ToString();
        }

        private static void ValidateUrl(string url)
        {
            if (url.Equals("about:blank", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeFile))
            {
                throw new InvalidOperationException("Browser Use URL must use http, https, or file, or be about:blank.");
            }
        }

        private static bool TryGetInt(JsonElement arguments, string propertyName, out int value)
        {
            value = 0;
            return arguments.ValueKind == JsonValueKind.Object &&
                arguments.TryGetProperty(propertyName, out JsonElement element) &&
                TryReadCoordinate(element, out value);
        }

        private static bool TryReadCoordinate(JsonElement element, out int value)
        {
            value = 0;
            return element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out value);
        }

        private bool TryMapKey(string key, out ushort virtualKey)
        {
            return _inputService.TryMapKey(key, out virtualKey);
        }

        private void SendUnicodeText(string text)
        {
            _inputService.SendUnicodeText(text);
        }

        private void SendShortcut(ushort modifier, ushort key)
        {
            _inputService.SendShortcut(modifier, key);
        }

        private void SendKeyWithModifiers(ushort key, bool ctrl, bool alt, bool shift)
        {
            _inputService.SendKeyWithModifiers(key, ctrl, alt, shift);
        }

        private void SendVirtualKey(ushort key)
        {
            _inputService.SendVirtualKey(key);
        }

        private void SendVirtualKeyDown(ushort key)
        {
            _inputService.SendVirtualKeyDown(key);
        }

        private void SendVirtualKeyUp(ushort key)
        {
            _inputService.SendVirtualKeyUp(key);
        }

        private void SendMouseClick(string button)
        {
            _inputService.SendMouseClick(button);
        }

        private void SendMouseWheel(int delta, bool horizontal)
        {
            _ = horizontal;
            _inputService.SendMouseWheel(delta);
        }

        private bool TryReadClipboardText(out string text)
        {
            return _inputService.TryReadClipboardText(out text);
        }

        private sealed class WindowInfo
        {
            public IntPtr Handle { get; set; }
            public uint ProcessId { get; set; }
            public string ProcessName { get; set; } = string.Empty;
            public string Title { get; set; } = string.Empty;
            public Rect Bounds { get; set; }
        }

        private delegate bool EnumWindowsCallback(IntPtr window, IntPtr parameter);

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr parameter);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsCallback callback, IntPtr parameter);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr window, StringBuilder className, int maxCount);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr window, out Rect rect);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr window, StringBuilder text, int maxCount);

        [DllImport("user32.dll")]
        private static extern int GetWindowTextLength(IntPtr window);

    }
}
