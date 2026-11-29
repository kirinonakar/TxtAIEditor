using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using TxtAIEditor.Core.Models;

namespace TxtAIEditor.Controls
{
    public sealed partial class StatusBarPane : UserControl
    {
        public StatusBarPane()
        {
            InitializeComponent();
            AttachArrowCursorReset(LineEndingButton);
            AttachArrowCursorReset(LanguageButton);
        }

        public event RoutedEventHandler? LeftPanelToggleClick;
        public event RoutedEventHandler? RightPanelToggleClick;
        public event RoutedEventHandler? ExpandPreviewClick;
        public event SelectionChangedEventHandler? EncodingSelectionChanged;
        public event RoutedEventHandler? LineNumberClick;
        public event RoutedEventHandler? LineEndingClick;
        public event RoutedEventHandler? LanguageClick;
        public event RoutedEventHandler? DocumentZoomOutClick;
        public event RoutedEventHandler? DocumentZoomInClick;
        public event Action<double>? DocumentZoomValueChanged;

        public ToggleButton LeftPanelToggleButton => LeftPanelToggle;
        public ToggleButton RightPanelToggleButton => RightPanelToggle;
        public ToggleButton ChatTabToggleButton => ChatTabToggle;
        public Button ExpandPreviewBtn => ExpandPreviewButton;
        public TextBlock LineText => StatusLine;
        public TextBlock LineLabelText => StatusLineLabel;
        public TextBlock LineColumnSeparatorText => StatusLineColumnSeparator;
        public TextBlock ColumnText => StatusCol;
        public TextBlock ColumnLabelText => StatusColumnLabel;
        public TextBlock TotalLinesText => StatusTotalLines;
        public TextBlock StatusSelectionStatsText => StatusSelectionStats;
        public TextBlock FileStatsText => StatusFileStats;
        public TextBlock GitBranchText => StatusGitBranch;
        public TextBlock LanguageText => StatusLanguage;
        public Button LanguageButtonControl => LanguageButton;
        public ComboBox EncodingCombo => StatusEncodingCombo;
        public TextBlock LineEndingText => StatusLineEnding;
        public Button LineNumberButtonControl => LineNumberButton;
        public Button LineEndingButtonControl => LineEndingButton;
        public Slider DocumentZoomSliderControl => DocumentZoomSlider;

        private bool _isSyncingDocumentZoom;

        /// <summary>
        /// Mirrors the host-owned zoom level into the slider without re-raising
        /// <see cref="DocumentZoomValueChanged"/>.
        /// </summary>
        internal void SetDocumentZoomPercent(double percent)
        {
            if (!double.IsFinite(percent))
            {
                return;
            }

            _isSyncingDocumentZoom = true;
            try
            {
                DocumentZoomSlider.Value = Math.Clamp(
                    percent,
                    DocumentZoomSlider.Minimum,
                    DocumentZoomSlider.Maximum);
            }
            finally
            {
                _isSyncingDocumentZoom = false;
            }
        }

        internal void UpdateChatTabToggle(bool isActive, bool showOutline)
        {
            ChatTabToggle.IsChecked = isActive;
            ChatTabOutline.Visibility = showOutline ? Visibility.Visible : Visibility.Collapsed;
        }

        public void Localize(Func<string, string, string> getString)
        {
            StatusLineLabel.Text = getString("StatusLineLabel", "줄");
            StatusColumnLabel.Text = getString("StatusColumnLabel", "열");
            if (GitBranchStatus.IsNotDetectedTag(StatusGitBranch.Tag))
            {
                StatusGitBranch.Text = getString("GitNotDetected", "Git: 감지 안됨");
            }

            ToolTipService.SetToolTip(LeftPanelToggle, getString("StatusLeftPanelTooltip", "좌측 패널") + " (Ctrl+1)");
            ToolTipService.SetToolTip(RightPanelToggle, getString("StatusRightPanelTooltip", "우측 패널") + " (Ctrl+2)");
            ToolTipService.SetToolTip(ExpandPreviewButton, getString("ExpandPreviewTooltip", "프리뷰 늘리기") + " (Ctrl+3)");
            string chatTabText = getString("AgentStreamToTab", "채팅 탭");
            ToolTipService.SetToolTip(ChatTabToggle, chatTabText + " (Ctrl+4)");
            AutomationProperties.SetName(ChatTabToggle, chatTabText);
            ToolTipService.SetToolTip(LineNumberButton, getString("StatusGoToLineTooltip", "클릭하여 줄 이동"));
            ToolTipService.SetToolTip(LineEndingButton, getString("StatusLineEndingTooltip", "클릭하여 줄 끝 방식 변경"));
            ToolTipService.SetToolTip(LanguageButton, getString("StatusLanguageTooltip", "파일 유형 변경"));
            ToolTipService.SetToolTip(StatusEncodingCombo, getString("StatusEncodingTooltip", "파일 인코딩 선택"));
            ToolTipService.SetToolTip(StatusProgressCancelButton, getString("StatusProgressCancelTooltip", "작업 중단"));
            ToolTipService.SetToolTip(DocumentZoomSlider, getString("StatusDocumentZoomTooltip", "문서 확대/축소") + " (Ctrl+휠)");
            ToolTipService.SetToolTip(DocumentZoomOutButton, getString("StatusDocumentZoomOutTooltip", "축소") + " (Ctrl+휠)");
            ToolTipService.SetToolTip(DocumentZoomInButton, getString("StatusDocumentZoomInTooltip", "확대") + " (Ctrl+휠)");
        }

        private Action? _cancelAction;
        private int _currentProgressSessionId;
        private int _progressDispatchGeneration;
        private bool _isProgressActive;

        public void ShowProgress(string statusText, double value, Action? cancelAction = null)
        {
            int dispatchGeneration = System.Threading.Volatile.Read(
                ref _progressDispatchGeneration);
            void DoShow()
            {
                if (dispatchGeneration != System.Threading.Volatile.Read(
                        ref _progressDispatchGeneration))
                {
                    return;
                }

                if (!_isProgressActive)
                {
                    _currentProgressSessionId++;
                    _isProgressActive = true;
                }
                UpdateProgressUi(_currentProgressSessionId, statusText, value, cancelAction);
            }

            if (DispatcherQueue.HasThreadAccess)
            {
                DoShow();
            }
            else
            {
                DispatcherQueue.TryEnqueue(DoShow);
            }
        }

        private void UpdateProgressUi(int sessionId, string statusText, double value, Action? cancelAction)
        {
            if (!_isProgressActive || sessionId != _currentProgressSessionId || _currentProgressSessionId == 0)
            {
                return;
            }

            _cancelAction = cancelAction;
            double boundedValue = double.IsFinite(value)
                ? Math.Clamp(value, 0.0, 100.0)
                : 0.0;
            StatusProgressText.Text = statusText;
            StatusProgressBar.Value = boundedValue;
            StatusProgressPercent.Text = $"{(int)boundedValue}%";
            StatusProgressCancelButton.Visibility = cancelAction != null ? Visibility.Visible : Visibility.Collapsed;
            StatusProgressPanel.Visibility = Visibility.Visible;
        }

        public void HideProgress()
        {
            int dispatchGeneration = System.Threading.Interlocked.Increment(
                ref _progressDispatchGeneration);
            void DoHide()
            {
                if (dispatchGeneration != System.Threading.Volatile.Read(
                        ref _progressDispatchGeneration))
                {
                    return;
                }

                _currentProgressSessionId++;
                _isProgressActive = false;
                _cancelAction = null;
                StatusProgressPanel.Visibility = Visibility.Collapsed;
            }

            if (DispatcherQueue.HasThreadAccess)
            {
                DoHide();
            }
            else
            {
                DispatcherQueue.TryEnqueue(DoHide);
            }
        }

        private void HandleLeftPanelToggleClick(object sender, RoutedEventArgs e)
        {
            LeftPanelToggleClick?.Invoke(sender, e);
        }

        private void HandleRightPanelToggleClick(object sender, RoutedEventArgs e)
        {
            RightPanelToggleClick?.Invoke(sender, e);
        }

        private void HandleExpandPreviewClick(object sender, RoutedEventArgs e)
        {
            ExpandPreviewClick?.Invoke(sender, e);
        }

        private void HandleEncodingSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            EncodingSelectionChanged?.Invoke(sender, e);
        }

        private void HandleLineNumberClick(object sender, RoutedEventArgs e)
        {
            LineNumberClick?.Invoke(sender, e);
        }

        private void HandleLineEndingClick(object sender, RoutedEventArgs e)
        {
            LineEndingClick?.Invoke(sender, e);
        }

        private void HandleLanguageClick(object sender, RoutedEventArgs e)
        {
            LanguageClick?.Invoke(sender, e);
        }

        private void HandleDocumentZoomOutClick(object sender, RoutedEventArgs e)
        {
            DocumentZoomOutClick?.Invoke(sender, e);
        }

        private void HandleDocumentZoomInClick(object sender, RoutedEventArgs e)
        {
            DocumentZoomInClick?.Invoke(sender, e);
        }

        private void HandleDocumentZoomSliderValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (_isSyncingDocumentZoom)
            {
                return;
            }

            DocumentZoomValueChanged?.Invoke(e.NewValue);
        }

        private void HandleCancelClick(object sender, RoutedEventArgs e)
        {
            _cancelAction?.Invoke();
        }

        private void AttachArrowCursorReset(FrameworkElement element)
        {
            element.PointerEntered += ResetPointerCursor;
            element.PointerMoved += ResetPointerCursor;
            element.PointerPressed += ResetPointerCursor;
            element.PointerReleased += ResetPointerCursor;
        }

        private void ResetPointerCursor(object sender, PointerRoutedEventArgs e)
        {
            CursorResetHelper.ResetToArrow(sender as FrameworkElement ?? this);
        }
    }
}
