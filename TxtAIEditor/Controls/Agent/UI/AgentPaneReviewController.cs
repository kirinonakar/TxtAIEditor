using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace TxtAIEditor.Controls
{
    internal sealed class AgentPaneReviewController
    {
        private const double MinimizedPanelVerticalPadding = 2;

        private readonly FrameworkElement _resourceOwner;
        private readonly StackPanel _reviewPanelsHost;
        private readonly Border _diffConfirmPanel;
        private readonly TextBlock _diffConfirmHeader;
        private readonly TextBlock _diffConfirmDescription;
        private readonly Border _powerShellCommandPanel;
        private readonly TextBlock _powerShellConfirmCommand;
        private readonly Button _powerShellCopyButton;
        private readonly Button _powerShellReviewButton;
        private readonly Border _powerShellReviewPanel;
        private readonly TextBlock _powerShellReviewText;
        private readonly ColumnDefinition _powerShellReviewColumn;
        private readonly Border _modifiedFilesPanel;
        private readonly StackPanel _modifiedFilesContent;
        private readonly ListView _modifiedFilesList;
        private readonly FontIcon _modifiedFilesToggleIcon;
        private readonly Thickness _modifiedFilesNormalPadding;
        private readonly Thickness _modifiedFilesMinimizedPadding;
        private readonly Action<AgentFileEditPreview> _fileDiffRequested;
        private readonly Action<AgentFileEditPreview> _fileRevertRequested;

        public bool IsModifiedFilesMinimized { get; private set; }

        public AgentPaneReviewController(
            FrameworkElement resourceOwner,
            StackPanel reviewPanelsHost,
            Border diffConfirmPanel,
            TextBlock diffConfirmHeader,
            TextBlock diffConfirmDescription,
            Border powerShellCommandPanel,
            TextBlock powerShellConfirmCommand,
            Button powerShellCopyButton,
            Button powerShellReviewButton,
            Border powerShellReviewPanel,
            TextBlock powerShellReviewText,
            ColumnDefinition powerShellReviewColumn,
            Border modifiedFilesPanel,
            StackPanel modifiedFilesContent,
            ListView modifiedFilesList,
            FontIcon modifiedFilesToggleIcon,
            Action<AgentFileEditPreview> fileDiffRequested,
            Action<AgentFileEditPreview> fileRevertRequested)
        {
            _resourceOwner = resourceOwner;
            _reviewPanelsHost = reviewPanelsHost;
            _diffConfirmPanel = diffConfirmPanel;
            _diffConfirmHeader = diffConfirmHeader;
            _diffConfirmDescription = diffConfirmDescription;
            _powerShellCommandPanel = powerShellCommandPanel;
            _powerShellConfirmCommand = powerShellConfirmCommand;
            _powerShellCopyButton = powerShellCopyButton;
            _powerShellReviewButton = powerShellReviewButton;
            _powerShellReviewPanel = powerShellReviewPanel;
            _powerShellReviewText = powerShellReviewText;
            _powerShellReviewColumn = powerShellReviewColumn;
            _modifiedFilesPanel = modifiedFilesPanel;
            _modifiedFilesContent = modifiedFilesContent;
            _modifiedFilesList = modifiedFilesList;
            _modifiedFilesToggleIcon = modifiedFilesToggleIcon;
            _modifiedFilesNormalPadding = modifiedFilesPanel.Padding;
            _modifiedFilesMinimizedPadding = new Thickness(
                modifiedFilesPanel.Padding.Left,
                MinimizedPanelVerticalPadding,
                modifiedFilesPanel.Padding.Right,
                MinimizedPanelVerticalPadding);
            _fileDiffRequested = fileDiffRequested;
            _fileRevertRequested = fileRevertRequested;
        }

        public void ShowDiffConfirm(string header, string description)
        {
            _diffConfirmHeader.Text = header;
            _diffConfirmDescription.Text = description;
            _powerShellCopyButton.Visibility = Visibility.Collapsed;
            _powerShellReviewButton.Visibility = Visibility.Collapsed;
            _powerShellReviewColumn.Width = new GridLength(0);
            PowerShellCommand = string.Empty;
            _powerShellConfirmCommand.Inlines.Clear();
            _powerShellCommandPanel.Visibility = Visibility.Collapsed;
            ResetPowerShellReview();
            _diffConfirmPanel.Visibility = Visibility.Visible;
            UpdateHostVisibility();
        }

        public void ShowPowerShellConfirm(string header, string description, string command,
            IReadOnlyList<(string Reason, PowerShellRisk Risk)> reasons)
        {
            Brush warning = GetAgentBrush("AgentPowerShellConfirmDangerForeground", Microsoft.UI.Colors.Red);
            _diffConfirmHeader.Text = header;
            var lines = _diffConfirmDescription.Inlines;
            lines.Clear();
            foreach (var (reason, risk) in reasons)
            {
                string keyword = risk.Keyword;
                lines.Add(new Run { Text = "• " + reason });
                if (!string.IsNullOrWhiteSpace(keyword))
                {
                    lines.Add(new Run { Text = "  " });
                    lines.Add(new Bold { Inlines = { new Run { Text = keyword, Foreground = warning } } });
                }
                lines.Add(new LineBreak());
            }
            lines.Add(new Run { Text = description });
            PowerShellCommand = command;
            _powerShellConfirmCommand.Inlines.Clear();
            foreach (var (text, highlight) in AgentPowerShellRisk.CommandParts(command, reasons.Select(r => r.Risk)))
            {
                var run = new Run { Text = text };
                if (highlight) run.Foreground = warning;
                _powerShellConfirmCommand.Inlines.Add(run);
            }
            _powerShellCopyButton.Visibility = Visibility.Visible;
            _powerShellReviewButton.Visibility = Visibility.Visible;
            _powerShellReviewColumn.Width = new GridLength(1, GridUnitType.Star);
            ResetPowerShellReview();
            _powerShellCommandPanel.Visibility = Visibility.Visible;
            _diffConfirmPanel.Visibility = Visibility.Visible;
            UpdateHostVisibility();
        }

        public string PowerShellCommand { get; private set; } = string.Empty;

        public void ShowPowerShellReview(string? text, bool busy)
        {
            string reviewText = text ?? string.Empty;
            RenderPowerShellReview(reviewText);
            _powerShellReviewPanel.Visibility = string.IsNullOrEmpty(reviewText)
                ? Visibility.Collapsed
                : Visibility.Visible;
            _powerShellReviewButton.IsEnabled = !busy;
        }

        private void RenderPowerShellReview(string markdown)
        {
            _powerShellReviewText.Inlines.Clear();
            if (string.IsNullOrEmpty(markdown))
            {
                return;
            }

            Brush codeBrush = GetAgentBrush("AgentCodeForeground", Microsoft.UI.Colors.DarkRed);
            string normalized = markdown.Replace("\r\n", "\n").Replace('\r', '\n');
            string[] lines = normalized.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (i > 0)
                {
                    _powerShellReviewText.Inlines.Add(new LineBreak());
                }

                AppendMarkdownLine(_powerShellReviewText.Inlines, lines[i], codeBrush);
            }
        }

        private static void AppendMarkdownLine(InlineCollection inlines, string line, Brush codeBrush)
        {
            string content = line.Trim();
            if (content.Length == 0)
            {
                return;
            }

            if (TryStripBulletPrefix(content, out string bulletText))
            {
                inlines.Add(new Run { Text = "• " });
                content = bulletText;
            }

            AppendInlineRuns(inlines, content, codeBrush);
        }

        private static bool TryStripBulletPrefix(string content, out string text)
        {
            if (content.Length >= 2 &&
                (content[0] == '-' || content[0] == '*' || content[0] == '+' || content[0] == '•') &&
                (content[1] == ' ' || content[1] == '\t'))
            {
                text = content.Substring(2).TrimStart();
                return true;
            }

            text = content;
            return false;
        }

        private static void AppendInlineRuns(InlineCollection inlines, string text, Brush codeBrush)
        {
            int index = 0;
            bool bold = false;
            bool code = false;
            var segment = new StringBuilder();

            void FlushSegment()
            {
                if (segment.Length == 0)
                {
                    return;
                }

                string value = segment.ToString();
                segment.Clear();
                if (code)
                {
                    AddInlineRun(inlines, "[" + value + "]", bold, codeBrush);
                }
                else
                {
                    AddInlineRun(inlines, value, bold, null);
                }
            }

            while (index < text.Length)
            {
                char current = text[index];
                if (current == '`')
                {
                    FlushSegment();
                    code = !code;
                    index++;
                    continue;
                }

                if (!code && current == '*' && index + 1 < text.Length && text[index + 1] == '*')
                {
                    FlushSegment();
                    bold = !bold;
                    index += 2;
                    continue;
                }

                segment.Append(current);
                index++;
            }

            FlushSegment();
        }

        private static void AddInlineRun(InlineCollection inlines, string text, bool bold, Brush? foreground)
        {
            if (text.Length == 0)
            {
                return;
            }

            var run = new Run { Text = text };
            if (foreground != null)
            {
                run.Foreground = foreground;
            }

            if (bold)
            {
                inlines.Add(new Bold { Inlines = { run } });
                return;
            }

            inlines.Add(run);
        }

        private void ResetPowerShellReview()
        {
            ShowPowerShellReview(string.Empty, false);
        }

        public void HideDiffConfirm()
        {
            ResetPowerShellReview();
            _powerShellReviewColumn.Width = new GridLength(0);
            _diffConfirmPanel.Visibility = Visibility.Collapsed;
            UpdateHostVisibility();
        }

        public void UpdateModifiedFiles(IReadOnlyList<AgentFileEditPreview> edits)
        {
            _modifiedFilesList.ItemsSource = edits;
            _modifiedFilesPanel.Visibility = edits.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateHostVisibility();
        }

        public void OpenFileDiff(object clickedItem)
        {
            if (clickedItem is not AgentFileEditPreview preview)
            {
                return;
            }

            _modifiedFilesList.SelectedItem = preview;
            _fileDiffRequested(preview);
        }

        public void RevertFile(object sender)
        {
            if (sender is Button button && button.Tag is AgentFileEditPreview preview)
            {
                _fileRevertRequested(preview);
            }
        }

        public void CloseModifiedFiles()
        {
            _modifiedFilesPanel.Visibility = Visibility.Collapsed;
            UpdateHostVisibility();
        }

        public void ToggleModifiedFiles()
        {
            IsModifiedFilesMinimized = !IsModifiedFilesMinimized;
            _modifiedFilesContent.Visibility = IsModifiedFilesMinimized
                ? Visibility.Collapsed
                : Visibility.Visible;
            _modifiedFilesPanel.Padding = IsModifiedFilesMinimized
                ? _modifiedFilesMinimizedPadding
                : _modifiedFilesNormalPadding;
            _modifiedFilesToggleIcon.Glyph = IsModifiedFilesMinimized
                ? "\uE70E"
                : "\uE70D";
        }

        private void UpdateHostVisibility()
        {
            bool hasVisiblePanel =
                _diffConfirmPanel.Visibility == Visibility.Visible ||
                _modifiedFilesPanel.Visibility == Visibility.Visible;
            _reviewPanelsHost.Visibility = hasVisiblePanel ? Visibility.Visible : Visibility.Collapsed;
        }

        private Brush GetAgentBrush(string key, Windows.UI.Color fallbackColor)
        {
            string themeName = _resourceOwner.ActualTheme == ElementTheme.Default
                ? (Application.Current.RequestedTheme == ApplicationTheme.Dark ? "Dark" : "Light")
                : (_resourceOwner.ActualTheme == ElementTheme.Dark ? "Dark" : "Light");

            if (_resourceOwner.Resources.ThemeDictionaries.TryGetValue(themeName, out object? dictionary) &&
                dictionary is ResourceDictionary themeDictionary &&
                themeDictionary.TryGetValue(key, out object? resource) &&
                resource is Brush localThemeBrush)
            {
                return localThemeBrush;
            }

            if (Application.Current.Resources.ThemeDictionaries.TryGetValue(themeName, out dictionary) &&
                dictionary is ResourceDictionary appThemeDictionary &&
                appThemeDictionary.TryGetValue(key, out resource) &&
                resource is Brush appThemeBrush)
            {
                return appThemeBrush;
            }

            if (_resourceOwner.Resources.TryGetValue(key, out resource) && resource is Brush localBrush)
            {
                return localBrush;
            }

            if (Application.Current.Resources.TryGetValue(key, out resource) && resource is Brush appBrush)
            {
                return appBrush;
            }

            return new SolidColorBrush(fallbackColor);
        }
    }
}
