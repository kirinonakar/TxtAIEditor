using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TxtAIEditor.Controls
{
    internal sealed class AgentPaneReviewController
    {
        private const double MinimizedPanelVerticalPadding = 2;

        private readonly StackPanel _reviewPanelsHost;
        private readonly AgentApprovalPanel _diffConfirmPanel;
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
            StackPanel reviewPanelsHost,
            AgentApprovalPanel diffConfirmPanel,
            Border modifiedFilesPanel,
            StackPanel modifiedFilesContent,
            ListView modifiedFilesList,
            FontIcon modifiedFilesToggleIcon,
            Action<AgentFileEditPreview> fileDiffRequested,
            Action<AgentFileEditPreview> fileRevertRequested)
        {
            _reviewPanelsHost = reviewPanelsHost;
            _diffConfirmPanel = diffConfirmPanel;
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

        internal void UpdateHostVisibility()
        {
            bool hasVisiblePanel =
                _diffConfirmPanel.Visibility == Visibility.Visible ||
                _modifiedFilesPanel.Visibility == Visibility.Visible;
            _reviewPanelsHost.Visibility = hasVisiblePanel ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
