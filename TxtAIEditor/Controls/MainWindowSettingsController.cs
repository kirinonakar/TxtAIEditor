using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TxtAIEditor.Core.Interfaces;
using TxtAIEditor.Core.Models;
using TxtAIEditor.Core.Services;
using TxtAIEditor.Editor;

namespace TxtAIEditor.Controls
{
    public sealed class MainWindowSettingsController
    {
        private readonly AppWindow _appWindow;
        private readonly Func<FrameworkElement?> _rootElementProvider;
        private readonly Func<XamlRoot> _xamlRootProvider;
        private readonly Func<ElementTheme> _getCurrentElementTheme;
        private readonly ISettingsService _settingsService;
        private readonly ISettingsDialogService _settingsDialogService;
        private readonly IUiPersonalizationService _uiPersonalizationService;
        private readonly ILocalizationService _localizationService;
        private readonly TopCommandBarPane _topToolbar;
        private readonly MarkdownToolbarControl _markdownToolbar;
        private readonly Grid _markdownToolbarHost;
        private readonly EditorWorkspacePane _editorWorkspace;
        private readonly LeftSidebarPane _leftSidebar;
        private readonly StatusBarPane _statusBarPane;
        private readonly RightSidebarPane _rightSidebar;
        private readonly StickyNoteBar _stickyNoteBar;
        private readonly CustomSplitter _leftSplitter;
        private readonly CustomSplitter _rightSplitter;
        private readonly IDictionary<string, (WebView2 WebView, CustomEditorBridge Bridge)> _tabBridges;
        private readonly TabDirtyStateController _tabDirtyStateController;
        private readonly PdfViewerController _pdfViewerController;
        private readonly OfficeDocumentViewerController _officeDocumentViewerController;
        private readonly JupyterNotebookViewerController? _notebookViewerController;
        private readonly StatusBarController _statusBarController;
        private readonly LivePreviewController _livePreviewController;
        private readonly IAgentUiCommands _agentCommands;
        private readonly Func<OpenedTab?> _getActiveTab;
        private readonly Func<string> _getCurrentFolderPath;
        private readonly Func<string, string, string> _getLocalizedString;
        private readonly Func<bool> _isTerminalVisible;
        private readonly Action _suspendTerminal;
        private readonly Action _resumeTerminal;
        private readonly Action<bool> _applyPreviewVisibility;
        private readonly Action<EditorSettings> _applyPreviewToggleWidths;
        private readonly Action _updateAutoSaveStatus;
        private readonly Action _cleanupBeforeRestart;
        private readonly Action _refreshEditorWorkspaceSplitters;
        private readonly Action<object> _initializePickerWindow;
        private readonly Action<string, string> _openTextInEditor;
        private bool _themeToggleInProgress;

        public MainWindowSettingsController(
            AppWindow appWindow,
            Func<FrameworkElement?> rootElementProvider,
            Func<XamlRoot> xamlRootProvider,
            Func<ElementTheme> getCurrentElementTheme,
            ISettingsService settingsService,
            ISettingsDialogService settingsDialogService,
            IUiPersonalizationService uiPersonalizationService,
            ILocalizationService localizationService,
            TopCommandBarPane topToolbar,
            MarkdownToolbarControl markdownToolbar,
            Grid markdownToolbarHost,
            EditorWorkspacePane editorWorkspace,
            LeftSidebarPane leftSidebar,
            StatusBarPane statusBarPane,
            RightSidebarPane rightSidebar,
            StickyNoteBar stickyNoteBar,
            CustomSplitter leftSplitter,
            CustomSplitter rightSplitter,
            IDictionary<string, (WebView2 WebView, CustomEditorBridge Bridge)> tabBridges,
            TabDirtyStateController tabDirtyStateController,
            PdfViewerController pdfViewerController,
            OfficeDocumentViewerController officeDocumentViewerController,
            JupyterNotebookViewerController? notebookViewerController,
            StatusBarController statusBarController,
            LivePreviewController livePreviewController,
            IAgentUiCommands agentCommands,
            Func<OpenedTab?> getActiveTab,
            Func<string> getCurrentFolderPath,
            Func<string, string, string> getLocalizedString,
            Func<bool> isTerminalVisible,
            Action suspendTerminal,
            Action resumeTerminal,
            Action<bool> applyPreviewVisibility,
            Action<EditorSettings> applyPreviewToggleWidths,
            Action updateAutoSaveStatus,
            Action cleanupBeforeRestart,
            Action refreshEditorWorkspaceSplitters,
            Action<object> initializePickerWindow,
            Action<string, string> openTextInEditor)
        {
            _appWindow = appWindow;
            _rootElementProvider = rootElementProvider;
            _xamlRootProvider = xamlRootProvider;
            _getCurrentElementTheme = getCurrentElementTheme;
            _settingsService = settingsService;
            _settingsDialogService = settingsDialogService;
            _uiPersonalizationService = uiPersonalizationService;
            _localizationService = localizationService;
            _topToolbar = topToolbar;
            _markdownToolbar = markdownToolbar;
            _markdownToolbarHost = markdownToolbarHost;
            _editorWorkspace = editorWorkspace;
            _leftSidebar = leftSidebar;
            _statusBarPane = statusBarPane;
            _rightSidebar = rightSidebar;
            _stickyNoteBar = stickyNoteBar;
            _leftSplitter = leftSplitter;
            _rightSplitter = rightSplitter;
            _tabBridges = tabBridges;
            _tabDirtyStateController = tabDirtyStateController;
            _pdfViewerController = pdfViewerController;
            _officeDocumentViewerController = officeDocumentViewerController;
            _notebookViewerController = notebookViewerController;
            _statusBarController = statusBarController;
            _livePreviewController = livePreviewController;
            _agentCommands = agentCommands;
            _getActiveTab = getActiveTab;
            _getCurrentFolderPath = getCurrentFolderPath;
            _getLocalizedString = getLocalizedString;
            _isTerminalVisible = isTerminalVisible;
            _suspendTerminal = suspendTerminal;
            _resumeTerminal = resumeTerminal;
            _applyPreviewVisibility = applyPreviewVisibility;
            _applyPreviewToggleWidths = applyPreviewToggleWidths;
            _updateAutoSaveStatus = updateAutoSaveStatus;
            _cleanupBeforeRestart = cleanupBeforeRestart;
            _refreshEditorWorkspaceSplitters = refreshEditorWorkspaceSplitters;
            _initializePickerWindow = initializePickerWindow;
            _openTextInEditor = openTextInEditor;
        }

        public async Task ToggleThemeAsync()
        {
            if (_themeToggleInProgress)
            {
                return;
            }

            _themeToggleInProgress = true;
            try
            {
                var settings = _settingsService.CurrentSettings;
                settings.Theme = settings.Theme switch
                {
                    "Light" => "Dark",
                    "Dark" => "PastelDark",
                    _ => "Light"
                };
                await _settingsService.SaveSettingsAsync(settings);

                ApplyUiPersonalization(settings);
                ApplyWebViewColorScheme(settings.Theme);
                await ApplySettingsToEditorTabsAsync(settings);
                _livePreviewController.RenderActiveTab();
            }
            finally
            {
                _themeToggleInProgress = false;
            }
        }

        public async Task ShowSettingsAsync(string? initialTab = null)
        {
            bool terminalWasSuspended = SuspendTerminalIfVisible();
            var settings = _settingsService.CurrentSettings;
            string oldLanguage = settings.Language;

            var result = await _settingsDialogService.ShowAsync(settings, _xamlRootProvider(), _appWindow.Id, _getLocalizedString, _initializePickerWindow, initialTab, _openTextInEditor);
            ResumeTerminalIfNeeded(terminalWasSuspended);
            if (result.SettingsImported)
            {
                await _settingsService.LoadSettingsAsync();
                bool restarted = await ApplyRuntimeSettingsAsync(_settingsService.CurrentSettings, oldLanguage);
                if (!restarted)
                {
                    await ShowSettingsImportedDialogAsync();
                }

                return;
            }

            if (!result.Saved)
            {
                return;
            }

            await _settingsService.SaveSettingsAsync(settings);
            await ApplyRuntimeSettingsAsync(settings, oldLanguage);
        }

        private async Task<bool> ApplyRuntimeSettingsAsync(EditorSettings settings, string oldLanguage)
        {
            _agentCommands.ApplyRuntimeSettings();
            ApplyResourceLanguage();
            _applyPreviewVisibility(settings.DefaultMarkdownEnabled);
            _applyPreviewToggleWidths(settings);
            _topToolbar.MarkdownToolbarIsChecked = settings.DefaultMarkdownToolbarEnabled;
            _markdownToolbar.Visibility = settings.DefaultMarkdownToolbarEnabled ? Visibility.Visible : Visibility.Collapsed;
            _updateAutoSaveStatus();
            _topToolbar.WordWrapIsChecked = settings.WordWrap;
            ApplyUiPersonalization(settings);
            ApplyWebViewColorScheme(settings.Theme);
            _editorWorkspace.ApplyTerminalSettings(settings);
            _rightSidebar.AgentPane.ApplySettings(settings);
            ApplyStatusBarUsageSettings(settings);
            LocalizeUi();
            ApplyToolbarSettings(settings);

            if (oldLanguage != settings.Language && await ConfirmRestartForLanguageChangeAsync())
            {
                _cleanupBeforeRestart();
                Microsoft.Windows.AppLifecycle.AppInstance.Restart("");
                return true;
            }

            await ApplySettingsToOpenEditorsAsync(settings);
            if (settings.ShowDirtyLines)
            {
                _tabDirtyStateController.RefreshAllDirtyLineMarkers();
            }
            _livePreviewController.RenderActiveTab();
            (Application.Current as App)?.UpdateTrayIconVisibility();
            return false;
        }

        private async Task ShowSettingsImportedDialogAsync()
        {
            bool terminalWasSuspended = SuspendTerminalIfVisible();
            var dialog = new ContentDialog
            {
                Title = _getLocalizedString("SettingsBackupImportedTitle", "Settings Imported"),
                Content = _getLocalizedString("SettingsBackupImportedMessage", "All settings were imported. Current settings were reloaded, and some items may require a restart."),
                CloseButtonText = _getLocalizedString("Ok", "OK"),
                XamlRoot = _xamlRootProvider(),
                RequestedTheme = _getCurrentElementTheme()
            };

            await dialog.ShowAsync();
            ResumeTerminalIfNeeded(terminalWasSuspended);
        }

        public async Task ApplySettingsToOpenEditorsAsync(EditorSettings settings)
        {
            await ApplySettingsToEditorTabsAsync(settings);
            if (_notebookViewerController != null)
            {
                await _notebookViewerController.ApplySettingsAsync(settings);
            }
        }

        private async Task ApplySettingsToEditorTabsAsync(EditorSettings settings)
        {
            foreach (var grp in _tabBridges.Values)
            {
                if (grp.Bridge != null)
                {
                    await grp.Bridge.UpdateOptionsAsync(settings);
                }
                else if (grp.WebView?.CoreWebView2 != null)
                {
                    grp.WebView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(CreateEditorOptionsMessage(settings)));
                }
            }
        }

        public void ApplyUiPersonalization(EditorSettings settings)
        {
            _uiPersonalizationService.Apply(
                settings,
                _appWindow,
                _rootElementProvider(),
                ApplyMarkdownToolbarBackground);
            (Application.Current as App)?.UpdateQuickNotesTheme(_getCurrentElementTheme());
            ApplyEditorSurfaceBackground(settings);
            RefreshAllSplitters();
        }

        public void ApplyToolbarSettings(EditorSettings settings)
        {
            _topToolbar.ApplySettings(settings, _getLocalizedString);
        }

        public void ApplyStatusBarUsageSettings(EditorSettings settings)
        {
            _statusBarPane.ApplyUsageIndicatorsVisibility(settings.ShowCodexUsageInStatusBar);
        }

        public void ApplyResourceLanguage()
        {
            _localizationService.ApplyResourceLanguage();
        }

        public void LocalizeUi()
        {
            try
            {
                ApplyResourceLanguage();

                _topToolbar.Localize(_getLocalizedString);
                _editorWorkspace.Localize(_getLocalizedString);
                _leftSidebar.Localize(_getLocalizedString, string.IsNullOrEmpty(_getCurrentFolderPath()));
                _statusBarPane.Localize(_getLocalizedString);
                _rightSidebar.Localize(_getLocalizedString);
                _rightSidebar.UpdateTranslateLanguage(_settingsService.CurrentSettings?.ResolveTargetLanguage() ?? "Korean");
                _markdownToolbar.LocalizeTooltips(_getLocalizedString);
                _stickyNoteBar.Localize(_getLocalizedString);

                var activeTab = _getActiveTab();
                if (activeTab != null)
                {
                    _statusBarController.UpdateTotalLines(activeTab);
                }

                _agentCommands.RefreshLocalizedModelDisplay();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to localize UI: {ex.Message}");
            }
        }

        private async Task<bool> ConfirmRestartForLanguageChangeAsync()
        {
            bool terminalWasSuspended = SuspendTerminalIfVisible();
            var restartDialog = new ContentDialog
            {
                Title = _getLocalizedString("LanguageChangedTitle", "Language Change"),
                Content = _getLocalizedString("LanguageChangedMessage", "You must restart the application to apply the language settings. Would you like to restart now?"),
                PrimaryButtonText = _getLocalizedString("Restart", "Restart"),
                CloseButtonText = _getLocalizedString("No", "Later"),
                XamlRoot = _xamlRootProvider(),
                RequestedTheme = _getCurrentElementTheme()
            };

            bool result = await restartDialog.ShowAsync() == ContentDialogResult.Primary;
            ResumeTerminalIfNeeded(terminalWasSuspended);
            return result;
        }

        private void ApplyWebViewColorScheme(string theme)
        {
            _livePreviewController.ApplyPreferredColorScheme(theme);
            foreach (var grp in _tabBridges.Values)
            {
                WebViewAppearanceService.ApplyPreferredColorScheme(grp.WebView?.CoreWebView2, theme);
            }
            _pdfViewerController.ApplyPreferredColorScheme(theme);
            _officeDocumentViewerController.ApplyPreferredColorScheme(theme);
            _notebookViewerController?.ApplyPreferredColorScheme(theme);
        }

        private void ApplyMarkdownToolbarBackground(Windows.UI.Color color)
        {
            var brush = new SolidColorBrush(color);
            _markdownToolbarHost.Background = brush;
            _markdownToolbar.SetToolbarBackground(color);
        }

        public void ApplyEditorSurfaceBackground(EditorSettings settings)
        {
            var editorBgColor = WebViewAppearanceService.ResolveEditorBackgroundColor(settings);
            _editorWorkspace.SetEditorSurfaceBackground(editorBgColor);

            foreach (var grp in _tabBridges.Values)
            {
                WebViewAppearanceService.ApplyEditorHostBackground(grp.WebView, editorBgColor);
            }

            ApplyImageViewerBackgroundToOpenTabs(editorBgColor);
        }

        private void ApplyImageViewerBackgroundToOpenTabs(Windows.UI.Color editorBgColor)
        {
            ApplyImageViewerBackgroundToTabView(_editorWorkspace.EditorTabViewControl, editorBgColor);
            ApplyImageViewerBackgroundToTabView(_editorWorkspace.EditorTabView2Control, editorBgColor);
        }

        private static void ApplyImageViewerBackgroundToTabView(TabView tabView, Windows.UI.Color editorBgColor)
        {
            foreach (var item in tabView.TabItems)
            {
                if (item is TabViewItem tabItem)
                {
                    EditorTabViewItemFactory.ApplyImageViewerBackground(tabItem, editorBgColor);
                }
            }
        }

        private void RefreshAllSplitters()
        {
            _leftSplitter.RefreshTheme();
            _rightSplitter.RefreshTheme();
            _refreshEditorWorkspaceSplitters();
        }

        private bool SuspendTerminalIfVisible()
        {
            if (!_isTerminalVisible())
            {
                return false;
            }

            _suspendTerminal();
            return true;
        }

        private void ResumeTerminalIfNeeded(bool terminalWasSuspended)
        {
            if (terminalWasSuspended)
            {
                _resumeTerminal();
            }
        }

        private static object CreateEditorOptionsMessage(EditorSettings settings)
        {
            return new
            {
                action = "updateOptions",
                theme = settings.Theme,
                wordWrap = settings.WordWrap,
                usePele = settings.UsePele,
                showDirtyLines = settings.ShowDirtyLines,
                bracketPairColorization = settings.BracketPairColorization,
                fontSize = settings.FontSize,
                fontFamily = settings.FontFamily,
                tabSize = settings.TabSize,
                customBackgroundColor = settings.CustomBackgroundColor,
                customForegroundColor = settings.CustomForegroundColor,
                autocompleteOnEnter = settings.AutocompleteOnEnter,
                autocompleteOnTab = settings.AutocompleteOnTab,
                readOnly = true
            };
        }
    }
}
