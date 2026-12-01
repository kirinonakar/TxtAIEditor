using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using TxtAIEditor.Core.Models;
using TxtAIEditor.Core.Services;
using TxtAIEditor.Editor;
using Windows.ApplicationModel.DataTransfer;

namespace TxtAIEditor.Controls
{
    public sealed partial class TerminalPane : UserControl
    {
        private const int MaximumPendingOutputLength = 1_000_000;
        private const int MaximumOutputBatchLength = 16 * 1024;

        public event Action<Windows.System.VirtualKey>? FunctionKeyShortcutPressed;

        private readonly ObservableCollection<TerminalSession> _terminalSessions = new ObservableCollection<TerminalSession>();
        private readonly DispatcherQueue _dispatcherQueue;
        private readonly DispatcherQueueTimer _outputFlushTimer;
        private readonly object _outputLock = new object();
        private readonly Queue<string> _pendingOutput = new Queue<string>();
        private int _pendingOutputOffset;
        private int _pendingOutputLength;
        private int _pendingReplayLength;
        private bool _outputReplayPending;
        private bool _outputFlushStartQueued;
        private TerminalSession? _activeTerminalSession;
        private Func<string, string, string>? _getString;
        private bool _webViewReady;
        private bool _webViewInitializing;
        private bool _resizeQueued;
        private bool _themeUpdateQueued;
        private string _terminalProfileId = "PowerShell";
        private string _terminalFontFamily = "Consolas";
        private double _terminalFontSize = 13.0;

        public TerminalPane()
        {
            InitializeComponent();
            _dispatcherQueue = DispatcherQueue;
            _outputFlushTimer = _dispatcherQueue.CreateTimer();
            _outputFlushTimer.Interval = TimeSpan.FromMilliseconds(16);
            _outputFlushTimer.IsRepeating = true;
            _outputFlushTimer.Tick += OnOutputFlushTick;
            TerminalSessionsList.ItemsSource = _terminalSessions;
            Unloaded += OnUnloaded;
            ActualThemeChanged += OnActualThemeChanged;
        }

        public event EventHandler? SessionsEmptied;
        public event EventHandler? CloseRequested;
        public event EventHandler<string>? PathOpenRequested;

        public Func<string>? WorkingDirectoryProvider { get; set; }
        public bool HasSessions => _terminalSessions.Count > 0;
        internal WebView2 TerminalWebViewControl => TerminalWebView;

        public void AttachOwner(Window ownerWindow)
        {
        }

        public void ApplySettings(EditorSettings settings)
        {
            _terminalProfileId = TerminalShellProfile.NormalizeId(settings.TerminalProfile);
            _terminalFontFamily = string.IsNullOrWhiteSpace(settings.TerminalFontFamily)
                ? "Consolas"
                : settings.TerminalFontFamily.Trim();
            _terminalFontSize = Math.Clamp(settings.TerminalFontSize, 8.0, 36.0);
            UpdateAllTerminalThemes();
        }

        public void Localize(Func<string, string, string> getString)
        {
            _getString = getString;
            UpdateTitle();
            NewTerminalButton.Content = getString("NewTerminal", "새 터미널");
            CloseTerminalButton.Content = getString("CloseTerminal", "닫기");
            BuildNewTerminalFlyout();
        }

        public void OpenTerminal(string workingDirectory)
        {
            OpenTerminal(workingDirectory, (string?)null);
        }

        public void OpenTerminal(string workingDirectory, string? profileId)
        {
            if (string.IsNullOrWhiteSpace(workingDirectory))
            {
                return;
            }

            string resolvedDirectory;
            try
            {
                resolvedDirectory = Path.GetFullPath(workingDirectory);
            }
            catch
            {
                return;
            }

            if (!Directory.Exists(resolvedDirectory))
            {
                return;
            }

            _ = StartTerminalAsync(resolvedDirectory, profileId);
        }

        public void OpenTerminal(string workingDirectory, TerminalShellProfile shellProfile)
        {
            OpenTerminal(workingDirectory, shellProfile, null);
        }

        public void OpenTerminal(
            string workingDirectory,
            TerminalShellProfile shellProfile,
            string? authenticationPassword)
        {
            ArgumentNullException.ThrowIfNull(shellProfile);

            string resolvedDirectory;
            try
            {
                resolvedDirectory = Path.GetFullPath(workingDirectory);
            }
            catch
            {
                return;
            }

            if (!Directory.Exists(resolvedDirectory))
            {
                return;
            }

            _ = StartTerminalAsync(resolvedDirectory, shellProfile, authenticationPassword);
        }

        public void OpenTerminalWithCommand(string workingDirectory, string command, bool activateVenv = false)
        {
            if (string.IsNullOrWhiteSpace(workingDirectory) || string.IsNullOrWhiteSpace(command))
            {
                return;
            }

            string resolvedDirectory;
            try
            {
                resolvedDirectory = Path.GetFullPath(workingDirectory);
            }
            catch
            {
                return;
            }

            if (!Directory.Exists(resolvedDirectory))
            {
                return;
            }

            var shellProfile = TerminalShellProfile.Resolve(_terminalProfileId);
            _ = StartTerminalAsync(resolvedDirectory, shellProfile, null, command, activateVenv);
        }

        public void RunCommandInWorkingDirectory(string workingDirectory, string command, bool activateVenv = false)
        {
            if (string.IsNullOrWhiteSpace(workingDirectory) || string.IsNullOrWhiteSpace(command))
            {
                return;
            }

            string resolvedDirectory;
            try
            {
                resolvedDirectory = Path.GetFullPath(workingDirectory);
            }
            catch
            {
                return;
            }

            if (!Directory.Exists(resolvedDirectory))
            {
                return;
            }

            if (_activeTerminalSession?.Terminal == null ||
                _activeTerminalSession.ShellProfile.Id.StartsWith("SSH:", StringComparison.OrdinalIgnoreCase))
            {
                OpenTerminalWithCommand(resolvedDirectory, command, activateVenv);
                return;
            }

            string? activateCommand = activateVenv
                ? GetVenvActivationCommand(resolvedDirectory, _activeTerminalSession.ShellProfile)
                : null;
            string commandLine = BuildCommandInWorkingDirectory(
                resolvedDirectory,
                command,
                activateCommand,
                _activeTerminalSession.ShellProfile);

            _activeTerminalSession.SetWorkingDirectory(resolvedDirectory);
            UpdateTitle();
            WriteCommandToActiveSession(commandLine);
        }

        public void WriteCommandToActiveSession(string command)
        {
            if (string.IsNullOrWhiteSpace(command) || _activeTerminalSession?.Terminal == null)
            {
                return;
            }

            _ = _activeTerminalSession.Terminal.WriteAsync(command + "\r");
            FocusActiveTerminal();
        }

        public bool TryActivateProfile(string profileId)
        {
            TerminalSession? session = _terminalSessions.FirstOrDefault(
                item => item.ShellProfile.Id.Equals(profileId, StringComparison.OrdinalIgnoreCase));
            if (session == null)
            {
                return false;
            }

            SetActiveTerminalSession(session);
            return true;
        }

        public void SuspendNativeWindows()
        {
        }

        public void ResumeNativeWindows()
        {
            QueueEmbeddedTerminalResize();
            FocusActiveTerminal();
        }

        public void StopAllSessions()
        {
            foreach (var session in _terminalSessions.ToList())
            {
                StopTerminalSession(session);
            }

            _terminalSessions.Clear();
            lock (_outputLock)
            {
                _activeTerminalSession = null;
                ClearPendingOutput();
                _outputFlushStartQueued = false;
            }
            _outputFlushTimer.Stop();
            ShowEmptyState();
        }

        public void ResizeEmbeddedTerminal()
        {
            PostTerminalMessage(new { type = "fit" });
            if (_activeTerminalSession != null)
            {
                _activeTerminalSession.Terminal?.Resize(
                    (short)Math.Clamp(_activeTerminalSession.Columns, 2, short.MaxValue),
                    (short)Math.Clamp(_activeTerminalSession.Rows, 1, short.MaxValue));
            }
        }

        public void QueueEmbeddedTerminalResize()
        {
            if (_resizeQueued)
            {
                return;
            }

            _resizeQueued = true;
            bool queued = _dispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    ResizeEmbeddedTerminal();
                }
                finally
                {
                    _resizeQueued = false;
                }
            });

            if (!queued)
            {
                _resizeQueued = false;
            }
        }

        private void QueueDelayedEmbeddedTerminalResize() =>
            _ = AppErrorHandler.RunAsync(ResizeEmbeddedTerminalAfterDelayAsync);

        private async Task ResizeEmbeddedTerminalAfterDelayAsync()
        {
            await Task.Delay(80);
            ResizeEmbeddedTerminal();
        }

        public void UpdateAllTerminalThemes()
        {
            PostTerminalMessage(new
            {
                type = "settings",
                theme = ResolveThemeName(),
                fontFamily = BuildTerminalFontFamily(),
                fontSize = _terminalFontSize
            });
            ApplyWebViewBackground();
        }

        private async Task StartTerminalAsync(string workingDirectory, string? profileId = null)
        {
            var shellProfile = TerminalShellProfile.Resolve(string.IsNullOrWhiteSpace(profileId) ? _terminalProfileId : profileId);
            await StartTerminalAsync(workingDirectory, shellProfile);
        }

        private async Task StartTerminalAsync(string workingDirectory, TerminalShellProfile shellProfile)
        {
            await StartTerminalAsync(workingDirectory, shellProfile, null);
        }

        private async Task StartTerminalAsync(
            string workingDirectory,
            TerminalShellProfile shellProfile,
            string? authenticationPassword,
            string? initialCommand = null,
            bool activateVenv = true)
        {
            await EnsureTerminalWebViewAsync();

            var session = new TerminalSession(workingDirectory, shellProfile);
            _terminalSessions.Add(session);
            RenumberTerminalSessions();
            SetActiveTerminalSession(session);

            try
            {
                short columns = (short)Math.Clamp(session.Columns, 2, short.MaxValue);
                short rows = (short)Math.Clamp(session.Rows, 1, short.MaxValue);
                var terminal = ConPtyTerminal.Start(shellProfile, workingDirectory, columns, rows);
                session.Terminal = terminal;
                session.Process = terminal.Process;
                string? pendingPassword = authenticationPassword;
                string authenticationPromptBuffer = string.Empty;
                object authenticationLock = new();
                terminal.OutputReceived += text =>
                {
                    AppendTerminalOutput(session, text);

                    string? response = null;
                    lock (authenticationLock)
                    {
                        if (!string.IsNullOrEmpty(pendingPassword))
                        {
                            authenticationPromptBuffer = (authenticationPromptBuffer + text);
                            if (authenticationPromptBuffer.Length > 512)
                            {
                                authenticationPromptBuffer = authenticationPromptBuffer[^512..];
                            }

                            if (Regex.IsMatch(
                                authenticationPromptBuffer,
                                @"(?i)password:\s*(?:\x1b\[[0-9;?]*[ -/]*[@-~]\s*)*$"))
                            {
                                response = pendingPassword;
                                pendingPassword = null;
                                authenticationPromptBuffer = string.Empty;
                            }
                        }
                    }

                    if (response != null)
                    {
                        _ = terminal.WriteAsync(response + "\r");
                    }
                };
                terminal.Exited += () => CloseExitedTerminalSession(session);

                if (activateVenv)
                {
                    TryAutoActivateVenv(terminal, workingDirectory, shellProfile);
                }

                if (!string.IsNullOrEmpty(initialCommand))
                {
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(1000));
                        await terminal.WriteAsync(initialCommand + "\r");
                    });
                }

                if (!string.IsNullOrEmpty(authenticationPassword))
                {
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(TimeSpan.FromSeconds(30));
                        lock (authenticationLock)
                        {
                            pendingPassword = null;
                            authenticationPromptBuffer = string.Empty;
                        }
                    });
                }
            }
            catch (Exception ex)
            {
                AppendTerminalOutput(session, $"{_getString?.Invoke("TerminalStartFailed", "터미널을 시작하지 못했습니다") ?? "터미널을 시작하지 못했습니다"}: {ex.Message}\r\n");
            }
        }

        private async Task EnsureTerminalWebViewAsync()
        {
            if (_webViewReady || _webViewInitializing)
            {
                return;
            }

            _webViewInitializing = true;
            try
            {
                var env = await WebViewEnvironmentProvider.GetSharedAsync();
                await TerminalWebView.EnsureCoreWebView2Async(env);
                TerminalWebView.CoreWebView2.Settings.IsWebMessageEnabled = true;
                TerminalWebView.CoreWebView2.Settings.IsScriptEnabled = true;
                TerminalWebView.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = false;
                TerminalWebView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                TerminalWebView.CoreWebView2.Settings.AreDevToolsEnabled = false;
                TerminalWebView.CoreWebView2.WebMessageReceived += OnTerminalWebMessageReceived;
                TerminalWebView.NavigationCompleted += OnTerminalNavigationCompleted;

                string webResourcesPath = Path.Combine(AppContext.BaseDirectory, "WebResources");
                TerminalWebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                    "TxtAIEditor-terminal.local",
                    webResourcesPath,
                    CoreWebView2HostResourceAccessKind.Allow);
                TerminalWebView.Source = new Uri($"https://TxtAIEditor-terminal.local/terminal.html?v={Environment.TickCount64}");
                ApplyWebViewBackground();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Terminal WebView2 initialization failed: {ex.Message}");
            }
            finally
            {
                _webViewInitializing = false;
            }
        }

        private void OnTerminalNavigationCompleted(WebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            _webViewReady = args.IsSuccess;
            UpdateAllTerminalThemes();
            if (_activeTerminalSession != null)
            {
                PostActiveSession();
            }
        }

        private void OnTerminalWebMessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
        {
            try
            {
                using var document = JsonDocument.Parse(args.WebMessageAsJson);
                var root = document.RootElement;
                string type = root.TryGetProperty("type", out var typeElement) ? typeElement.GetString() ?? string.Empty : string.Empty;

                if (type.Equals("ready", StringComparison.OrdinalIgnoreCase))
                {
                    _webViewReady = true;
                    UpdateDimensionsFromMessage(root);
                    PostActiveSession();
                    return;
                }

                if (type.Equals("input", StringComparison.OrdinalIgnoreCase))
                {
                    if (_activeTerminalSession?.Terminal == null)
                    {
                        return;
                    }

                    string data = root.TryGetProperty("data", out var dataElement) ? dataElement.GetString() ?? string.Empty : string.Empty;
                    _ = _activeTerminalSession.Terminal.WriteAsync(data);
                    return;
                }

                if (type.Equals("resize", StringComparison.OrdinalIgnoreCase))
                {
                    UpdateDimensionsFromMessage(root);
                    return;
                }

                if (type.Equals("copy", StringComparison.OrdinalIgnoreCase))
                {
                    string text = root.TryGetProperty("text", out var textElement) ? textElement.GetString() ?? string.Empty : string.Empty;
                    WriteClipboardText(text);
                    return;
                }

                if (type.Equals("paste", StringComparison.OrdinalIgnoreCase))
                {
                    _ = PasteClipboardIntoActiveTerminalAsync();
                    return;
                }

                if (type.Equals("openPath", StringComparison.OrdinalIgnoreCase))
                {
                    string path = root.TryGetProperty("path", out var pathElement) ? pathElement.GetString() ?? string.Empty : string.Empty;
                    RequestPathOpen(path);
                    return;
                }

                if (type.Equals("openUrl", StringComparison.OrdinalIgnoreCase))
                {
                    string url = root.TryGetProperty("url", out var urlElement) ? urlElement.GetString() ?? string.Empty : string.Empty;
                    if (!string.IsNullOrWhiteSpace(url))
                    {
                        _ = Windows.System.Launcher.LaunchUriAsync(new Uri(url));
                    }
                    return;
                }

                if (type.Equals("shortcut", StringComparison.OrdinalIgnoreCase) &&
                    root.TryGetProperty("name", out var shortcutNameElement))
                {
                    string shortcutName = shortcutNameElement.GetString() ?? string.Empty;
                    if (shortcutName.Equals("f3", StringComparison.OrdinalIgnoreCase))
                    {
                        FunctionKeyShortcutPressed?.Invoke(Windows.System.VirtualKey.F3);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Terminal WebView message failed: {ex.Message}");
            }
        }

        private void UpdateDimensionsFromMessage(JsonElement root)
        {
            int columns = root.TryGetProperty("cols", out var colsElement) ? colsElement.GetInt32() : 80;
            int rows = root.TryGetProperty("rows", out var rowsElement) ? rowsElement.GetInt32() : 24;
            columns = Math.Clamp(columns, 2, short.MaxValue);
            rows = Math.Clamp(rows, 1, short.MaxValue);

            if (_activeTerminalSession == null)
            {
                return;
            }

            _activeTerminalSession.Columns = columns;
            _activeTerminalSession.Rows = rows;
            _activeTerminalSession.Terminal?.Resize((short)columns, (short)rows);
        }

        private void StopTerminalSession(TerminalSession session)
        {
            try
            {
                session.Terminal?.Dispose();
                session.Terminal = null;
                session.Process = null;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error in StopTerminalSession: {ex.Message}");
            }
        }

        private void AppendTerminalOutput(TerminalSession session, string? text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            bool queueTimerStart = false;
            lock (_outputLock)
            {
                session.AppendOutput(text);
                if (_activeTerminalSession != session)
                {
                    return;
                }

                if (!_outputReplayPending)
                {
                    _pendingOutput.Enqueue(text);
                    _pendingOutputLength += text.Length;
                    if (_pendingOutputLength > MaximumPendingOutputLength)
                    {
                        ClearPendingOutput();
                        _outputReplayPending = true;
                    }
                }
                if (!_outputFlushStartQueued)
                {
                    _outputFlushStartQueued = true;
                    queueTimerStart = true;
                }
            }

            if (queueTimerStart && !_dispatcherQueue.TryEnqueue(() =>
            {
                lock (_outputLock)
                {
                    if ((_pendingOutputLength > 0 || _outputReplayPending) && _webViewReady)
                    {
                        _outputFlushTimer.Start();
                    }
                    else
                    {
                        _outputFlushStartQueued = false;
                    }
                }
            }))
            {
                lock (_outputLock)
                {
                    _outputFlushStartQueued = false;
                }
            }
        }

        private void OnOutputFlushTick(DispatcherQueueTimer sender, object args)
        {
            TerminalSession? session;
            string output;
            bool resetTerminal;
            bool scrollToBottom;
            lock (_outputLock)
            {
                session = _activeTerminalSession;
                resetTerminal = _outputReplayPending;
                if (session != null && resetTerminal)
                {
                    string snapshot = session.GetOutputSnapshot();
                    ClearPendingOutput();
                    _pendingOutput.Enqueue(snapshot);
                    _pendingOutputLength = snapshot.Length;
                    _pendingReplayLength = snapshot.Length;
                }

                if (session == null || _pendingOutputLength == 0 || !_webViewReady)
                {
                    _outputFlushTimer.Stop();
                    _outputFlushStartQueued = false;
                    return;
                }

                var batch = new StringBuilder(Math.Min(_pendingOutputLength, MaximumOutputBatchLength));
                while (batch.Length < MaximumOutputBatchLength && _pendingOutput.Count > 0)
                {
                    string chunk = _pendingOutput.Peek();
                    int length = Math.Min(chunk.Length - _pendingOutputOffset, MaximumOutputBatchLength - batch.Length);
                    if (_pendingOutputOffset + length < chunk.Length &&
                        char.IsHighSurrogate(chunk[_pendingOutputOffset + length - 1]) &&
                        char.IsLowSurrogate(chunk[_pendingOutputOffset + length]))
                    {
                        length++;
                    }
                    batch.Append(chunk, _pendingOutputOffset, length);
                    _pendingOutputOffset += length;
                    _pendingOutputLength -= length;
                    if (_pendingOutputOffset == chunk.Length)
                    {
                        _pendingOutput.Dequeue();
                        _pendingOutputOffset = 0;
                    }
                }
                output = batch.ToString();
                scrollToBottom = _pendingReplayLength > 0 && output.Length >= _pendingReplayLength;
                _pendingReplayLength = Math.Max(0, _pendingReplayLength - output.Length);
            }

            if (resetTerminal)
            {
                PostTerminalSessionSettings(session);
            }
            PostTerminalMessage(new { type = "output", sessionId = session.WindowTitle, data = output, scrollToBottom });
        }

        private void ClearPendingOutput()
        {
            _pendingOutput.Clear();
            _pendingOutputOffset = 0;
            _pendingOutputLength = 0;
            _pendingReplayLength = 0;
            _outputReplayPending = false;
        }

        private void SetActiveTerminalSession(TerminalSession session)
        {
            lock (_outputLock)
            {
                _activeTerminalSession = session;
                ClearPendingOutput();
            }
            UpdateTitle();

            if (TerminalSessionsList.SelectedItem != session)
            {
                TerminalSessionsList.SelectedItem = session;
            }

            PostActiveSession();
            FocusActiveTerminal();
        }

        private void PostActiveSession()
        {
            TerminalSession? session;
            string existingOutput;
            lock (_outputLock)
            {
                session = _activeTerminalSession;
                if (session == null)
                {
                    return;
                }

                existingOutput = session.GetOutputSnapshot();
                ClearPendingOutput();
                if (!string.IsNullOrEmpty(existingOutput))
                {
                    _pendingOutput.Enqueue(existingOutput);
                    _pendingOutputLength = existingOutput.Length;
                    _pendingReplayLength = existingOutput.Length;
                    _outputFlushStartQueued = true;
                }
            }

            PostTerminalSessionSettings(session);

            if (_webViewReady && !string.IsNullOrEmpty(existingOutput))
            {
                _outputFlushTimer.Start();
            }
        }

        private void PostTerminalSessionSettings(TerminalSession session)
        {
            PostTerminalMessage(new
            {
                type = "setSession",
                sessionId = session.WindowTitle,
                theme = ResolveThemeName(),
                fontFamily = BuildTerminalFontFamily(),
                fontSize = _terminalFontSize
            });
        }

        private void PostTerminalMessage(object message)
        {
            try
            {
                if (!_webViewReady || TerminalWebView.CoreWebView2 == null)
                {
                    return;
                }

                string json = JsonSerializer.Serialize(message);
                TerminalWebView.CoreWebView2.PostWebMessageAsJson(json);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to post terminal message: {ex.Message}");
            }
        }

        private void FocusActiveTerminal()
        {
            TerminalWebView.Focus(FocusState.Programmatic);
            PostTerminalMessage(new { type = "focus" });
        }

        private void RequestClose()
        {
            CloseRequested?.Invoke(this, EventArgs.Empty);
        }

        private void CloseTerminalSession(TerminalSession session)
        {
            int index = _terminalSessions.IndexOf(session);
            if (index < 0)
            {
                return;
            }

            StopTerminalSession(session);
            _terminalSessions.Remove(session);
            RenumberTerminalSessions();

            if (_terminalSessions.Count == 0)
            {
                lock (_outputLock)
                {
                    _activeTerminalSession = null;
                    ClearPendingOutput();
                    _outputFlushStartQueued = false;
                }
                _outputFlushTimer.Stop();
                ShowEmptyState();
                SessionsEmptied?.Invoke(this, EventArgs.Empty);
                return;
            }

            int nextIndex = Math.Clamp(index, 0, _terminalSessions.Count - 1);
            SetActiveTerminalSession(_terminalSessions[nextIndex]);
        }

        private void RenumberTerminalSessions()
        {
            for (int i = 0; i < _terminalSessions.Count; i++)
            {
                _terminalSessions[i].SetDisplayNumber(i + 1);
            }
        }

        private void CloseExitedTerminalSession(TerminalSession session)
        {
            _dispatcherQueue.TryEnqueue(() => CloseTerminalSession(session));
        }

        private string GetWorkingDirectoryOrDefault()
        {
            string? workingDirectory = WorkingDirectoryProvider?.Invoke();
            if (!string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory))
            {
                return workingDirectory;
            }

            if (_activeTerminalSession != null && Directory.Exists(_activeTerminalSession.WorkingDirectory))
            {
                return _activeTerminalSession.WorkingDirectory;
            }

            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        private void ShowEmptyState()
        {
            UpdateTitle();
            PostTerminalMessage(new
            {
                type = "setSession",
                sessionId = string.Empty,
                theme = ResolveThemeName(),
                fontFamily = BuildTerminalFontFamily(),
                fontSize = _terminalFontSize
            });
        }

        private void UpdateTitle()
        {
            string title = _getString?.Invoke("TerminalTitle", "터미널") ?? "터미널";
            TerminalTitleText.Text = _activeTerminalSession == null
                ? title
                : $"{title} - {_activeTerminalSession.ShellProfile.DisplayName} - {_activeTerminalSession.WorkingDirectory}";
        }

        private string ResolveThemeName()
        {
            return ActualTheme == ElementTheme.Light ? "Dark" : "Dark";
        }

        private string BuildTerminalFontFamily()
        {
            string fontFamily = string.IsNullOrWhiteSpace(_terminalFontFamily) ? "Consolas" : _terminalFontFamily.Trim();
            return $"{fontFamily}, Consolas, Cascadia Mono, Courier New, monospace";
        }

        private void ApplyWebViewBackground()
        {
            TerminalWebView.DefaultBackgroundColor = ActualTheme == ElementTheme.Light
                ? Windows.UI.Color.FromArgb(255, 255, 255, 255)
                : Windows.UI.Color.FromArgb(255, 30, 30, 30);
        }

        private void BuildNewTerminalFlyout()
        {
            var flyout = new MenuFlyout();
            foreach (var profile in TerminalShellProfile.GetProfiles())
            {
                var item = new MenuFlyoutItem
                {
                    Text = profile.IsAvailable
                        ? profile.DisplayName
                        : $"{profile.DisplayName} ({_getString?.Invoke("SettingsTerminalNotFound", "설치되지 않음") ?? "설치되지 않음"})",
                    Tag = profile.Id,
                    IsEnabled = profile.IsAvailable
                };
                item.Click += OnNewTerminalProfileClick;
                flyout.Items.Add(item);
            }

            NewTerminalButton.Flyout = flyout;
        }

        private static void WriteClipboardText(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            Clipboard.Flush();
        }

        private async Task PasteClipboardIntoActiveTerminalAsync()
        {
            try
            {
                if (_activeTerminalSession?.Terminal == null)
                {
                    return;
                }

                var content = Clipboard.GetContent();
                if (!content.Contains(StandardDataFormats.Text))
                {
                    return;
                }

                string text = await content.GetTextAsync();
                if (!string.IsNullOrEmpty(text))
                {
                    await _activeTerminalSession.Terminal.WriteAsync(text);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Terminal paste failed: {ex.Message}");
            }
        }

        private void RequestPathOpen(string rawPath)
        {
            string baseDirectory = _activeTerminalSession?.WorkingDirectory ?? GetWorkingDirectoryOrDefault();
            string path = NormalizeTerminalPath(rawPath, baseDirectory);
            if (!string.IsNullOrWhiteSpace(path))
            {
                PathOpenRequested?.Invoke(this, path);
            }
        }

        private static string NormalizeTerminalPath(string rawPath, string baseDirectory)
        {
            string value = (rawPath ?? string.Empty).Trim().Trim('"', '\'', '`');
            value = value.TrimEnd('.', ',', ';', ')', ']', '}');
            if (value.StartsWith("file://", StringComparison.OrdinalIgnoreCase) &&
                Uri.TryCreate(value, UriKind.Absolute, out var fileUri) &&
                fileUri.IsFile)
            {
                value = fileUri.LocalPath;
            }

            string lineSuffix = "";
            var lineMatch = Regex.Match(value, @"^(?<path>.+?)(?<suffix>:(?<line>\d+)(?::\d+)?)$");
            if (lineMatch.Success)
            {
                value = lineMatch.Groups["path"].Value;
                lineSuffix = lineMatch.Groups["suffix"].Value;
            }

            if (!Path.IsPathRooted(value) &&
                !string.IsNullOrWhiteSpace(baseDirectory) &&
                Directory.Exists(baseDirectory))
            {
                value = Path.GetFullPath(Path.Combine(baseDirectory, value));
            }

            return value + lineSuffix;
        }

        private static void TryAutoActivateVenv(ConPtyTerminal terminal, string workingDirectory, TerminalShellProfile shellProfile)
        {
            string? activateCommand = GetVenvActivationCommand(workingDirectory, shellProfile);

            if (!string.IsNullOrEmpty(activateCommand))
            {
                _ = terminal.WriteAsync(activateCommand + "\r");
            }
        }

        private static string? GetVenvActivationCommand(string workingDirectory, TerminalShellProfile shellProfile)
        {
            if (shellProfile.Id.StartsWith("SSH:", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            foreach (string name in new[] { ".venv", "venv" })
            {
                string venvPath = Path.Combine(workingDirectory, name);
                string? activateCommand = shellProfile.Id switch
                {
                    "PowerShell" => File.Exists(Path.Combine(venvPath, "Scripts", "Activate.ps1"))
                        ? $". {QuotePowerShellLiteral(Path.Combine(venvPath, "Scripts", "Activate.ps1"))}"
                        : null,
                    "Cmd" => File.Exists(Path.Combine(venvPath, "Scripts", "activate.bat"))
                        ? $"call {QuoteCmdArgument(Path.Combine(venvPath, "Scripts", "activate.bat"))}"
                        : null,
                    "GitBash" => File.Exists(Path.Combine(venvPath, "Scripts", "activate"))
                        ? $"source {QuotePosixLiteral(venvPath.Replace('\\', '/') + "/Scripts/activate")}"
                        : null,
                    "WSL" => File.Exists(Path.Combine(venvPath, "bin", "activate"))
                        ? $"source \"$(wslpath -u -- {QuotePosixLiteral(Path.Combine(venvPath, "bin", "activate"))})\""
                        : null,
                    _ => null
                };

                if (!string.IsNullOrEmpty(activateCommand))
                {
                    return activateCommand;
                }
            }

            return null;
        }

        private static string BuildCommandInWorkingDirectory(
            string workingDirectory,
            string command,
            string? activateCommand,
            TerminalShellProfile shellProfile)
        {
            if (shellProfile.Id.Equals("PowerShell", StringComparison.OrdinalIgnoreCase))
            {
                string runCommand = string.IsNullOrEmpty(activateCommand)
                    ? command
                    : $"{activateCommand}; if ($?) {{ {command} }}";
                return $"Set-Location -LiteralPath {QuotePowerShellLiteral(workingDirectory)}; if ($?) {{ {runCommand} }}";
            }

            if (shellProfile.Id.Equals("Cmd", StringComparison.OrdinalIgnoreCase))
            {
                string runCommand = string.IsNullOrEmpty(activateCommand)
                    ? command
                    : $"{activateCommand} && {command}";
                return $"cd /d {QuoteCmdArgument(workingDirectory)} && {runCommand}";
            }

            string shellDirectory = shellProfile.Id.Equals("WSL", StringComparison.OrdinalIgnoreCase)
                ? $"\"$(wslpath -u -- {QuotePosixLiteral(workingDirectory)})\""
                : QuotePosixLiteral(workingDirectory.Replace('\\', '/'));
            string shellRunCommand = string.IsNullOrEmpty(activateCommand)
                ? command
                : $"{activateCommand} && {command}";
            return $"cd -- {shellDirectory} && {shellRunCommand}";
        }

        private static string QuotePowerShellLiteral(string value)
        {
            return "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
        }

        private static string QuoteCmdArgument(string value)
        {
            return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        }

        private static string QuotePosixLiteral(string value)
        {
            return "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
        }

        private void OnActualThemeChanged(FrameworkElement sender, object args)
        {
            if (_themeUpdateQueued)
            {
                return;
            }

            _themeUpdateQueued = _dispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                _themeUpdateQueued = false;
                UpdateAllTerminalThemes();
            });
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            StopAllSessions();
        }

        private void OnTerminalWebViewSizeChanged(object sender, SizeChangedEventArgs e)
        {
            QueueEmbeddedTerminalResize();
            QueueDelayedEmbeddedTerminalResize();
        }

        private void OnNewTerminalClick(SplitButton sender, SplitButtonClickEventArgs args)
        {
            OpenTerminal(GetWorkingDirectoryOrDefault());
        }

        private void OnNewTerminalProfileClick(object sender, RoutedEventArgs e)
        {
            if (sender is MenuFlyoutItem item && item.Tag is string profileId)
            {
                OpenTerminal(GetWorkingDirectoryOrDefault(), profileId);
            }
        }

        private void OnCloseTerminalClick(object sender, RoutedEventArgs e)
        {
            RequestClose();
        }

        private void OnCloseSessionItemClick(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.DataContext is TerminalSession session)
            {
                CloseTerminalSession(session);
            }
        }

        private void OnTerminalSessionsListSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (TerminalSessionsList.SelectedItem is TerminalSession session && _activeTerminalSession != session)
            {
                SetActiveTerminalSession(session);
            }
        }
    }
}
