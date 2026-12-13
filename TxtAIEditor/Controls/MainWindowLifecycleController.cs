using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TxtAIEditor.Core.Services;
using TxtAIEditor.Editor;

namespace TxtAIEditor.Controls
{
    public sealed class MainWindowLifecycleController
    {
        private readonly Window _window;
        private readonly UIElement _titleBar;
        private readonly TerminalShortcutService _terminalShortcutService;
        private readonly FunctionKeyShortcutService _functionKeyShortcutService;
        private readonly IAutoSaveLifecycle _autoSaveLifecycle;
        private readonly GitStatusRefreshController _gitStatusRefresh;
        private readonly EditorWorkspacePane _editorWorkspace;
        private readonly IDictionary<string, (WebView2 WebView, CustomEditorBridge Bridge)> _tabBridges;
        private readonly LivePreviewController _livePreviewController;

        public MainWindowLifecycleController(
            Window window,
            UIElement titleBar,
            TerminalShortcutService terminalShortcutService,
            FunctionKeyShortcutService functionKeyShortcutService,
            IAutoSaveLifecycle autoSaveLifecycle,
            GitStatusRefreshController gitStatusRefresh,
            EditorWorkspacePane editorWorkspace,
            IDictionary<string, (WebView2 WebView, CustomEditorBridge Bridge)> tabBridges,
            LivePreviewController livePreviewController)
        {
            _window = window;
            _titleBar = titleBar;
            _terminalShortcutService = terminalShortcutService;
            _functionKeyShortcutService = functionKeyShortcutService;
            _autoSaveLifecycle = autoSaveLifecycle;
            _gitStatusRefresh = gitStatusRefresh;
            _editorWorkspace = editorWorkspace;
            _tabBridges = tabBridges;
            _livePreviewController = livePreviewController;
        }

        public void InitializeTitleBar()
        {
            _window.ExtendsContentIntoTitleBar = true;
            _window.SetTitleBar(_titleBar);
        }

        public void StartShortcuts()
        {
            _terminalShortcutService.Start();
            _functionKeyShortcutService.Start();
        }

        public void HandleActivationChanged(object sender, WindowActivatedEventArgs e)
        {
            _gitStatusRefresh.SetWindowActive(e.WindowActivationState != WindowActivationState.Deactivated);
            if (e.WindowActivationState == WindowActivationState.Deactivated)
            {
                StopShortcuts();
            }
            else
            {
                TextInputModeService.EnsureInsertMode();
                StartShortcuts();
            }
        }

        public void HandleWindowClosed(object sender, WindowEventArgs args)
        {
            CleanupCore(suppressErrors: true);

            if (Application.Current is not App)
            {
                Environment.Exit(0);
            }
        }

        public void CleanupBeforeRestart()
        {
            CleanupCore(suppressErrors: false);
        }

        private void CleanupCore(bool suppressErrors)
        {
            RunCleanup(StopShortcuts, suppressErrors);
            RunCleanup(() =>
            {
                _autoSaveLifecycle.Stop();
                _gitStatusRefresh.Stop();
            }, suppressErrors);
            RunCleanup(_editorWorkspace.StopAllTerminalSessions, suppressErrors);
            RunCleanup(CloseEditorBridges, suppressErrors);
            RunCleanup(_livePreviewController.Close, suppressErrors);
        }

        private void StopShortcuts()
        {
            _terminalShortcutService.Stop();
            _functionKeyShortcutService.Stop();
        }

        private void CloseEditorBridges()
        {
            foreach (var bridge in _tabBridges.Values)
            {
                try { bridge.WebView.Close(); }
                catch { }
            }

            _tabBridges.Clear();
        }

        private static void RunCleanup(Action cleanup, bool suppressErrors)
        {
            if (!suppressErrors)
            {
                cleanup();
                return;
            }

            try
            {
                cleanup();
            }
            catch { }
        }
    }
}
