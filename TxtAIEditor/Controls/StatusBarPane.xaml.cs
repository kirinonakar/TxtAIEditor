using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using TxtAIEditor.Core.Models;
using TxtAIEditor.Core.Services.LLM;
using Windows.Foundation;

namespace TxtAIEditor.Controls
{
    public sealed partial class StatusBarPane : UserControl
    {
        public StatusBarPane()
        {
            InitializeComponent();
            AttachArrowCursorReset(LineEndingButton);
            AttachArrowCursorReset(LanguageButton);
            InitializeChatGptUsageTooltip(ChatGptFiveHourUsageLink);
            InitializeChatGptUsageTooltip(ChatGptWeeklyUsageLink);
            Loaded += OnChatGptUsageLoaded;
            Unloaded += OnChatGptUsageUnloaded;
            ActualThemeChanged += (_, _) => UpdateChatGptUsageIndicators();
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
        private int _chatGptSignInRefreshVersion;
        private bool _chatGptSignedIn;
        private bool _showUsageIndicators = true;
        private CancellationTokenSource? _codexUsageLifetime;
        private CodexUsageLimits? _codexUsage;
        private bool _codexDetected;
        private Func<string, string, string>? _usageGetString;
        private static readonly TimeSpan CodexUsageMinimumRefreshInterval = TimeSpan.FromSeconds(15);
        private const double UsageCriticalThresholdPercent = 5;
        private readonly SemaphoreSlim _codexUsageReadGate = new(1, 1);
        private DateTimeOffset _codexUsageReadAt;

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

        private async void OnChatGptUsageLoaded(object sender, RoutedEventArgs args)
        {
            OpenAIChatGptSession.Shared.SignInStateChanged += OnChatGptSignInChanged;
            _codexUsageLifetime = new CancellationTokenSource();
            _ = WatchCodexUsageAsync(_codexUsageLifetime.Token);
            await RefreshChatGptSignInAsync();
        }

        private void OnChatGptUsageUnloaded(object sender, RoutedEventArgs args)
        {
            OpenAIChatGptSession.Shared.SignInStateChanged -= OnChatGptSignInChanged;
            _chatGptSignInRefreshVersion++;
            _codexUsageLifetime?.Cancel();
            _codexUsageLifetime?.Dispose();
            _codexUsageLifetime = null;
            _chatGptSignedIn = false;
            _codexDetected = false;
            _codexUsage = null;
            _codexUsageReadAt = default;
            ChatGptUsageIndicators.Visibility = Visibility.Collapsed;
        }

        private void OnChatGptSignInChanged()
        {
            DispatcherQueue.TryEnqueue(async () =>
            {
                if (IsLoaded) await RefreshChatGptSignInAsync();
            });
        }

        private async Task RefreshChatGptSignInAsync()
        {
            int version = ++_chatGptSignInRefreshVersion;
            bool isSignedIn = false;
            try
            {
                isSignedIn = await OpenAIChatGptSession.Shared.IsSignedInAsync();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to read ChatGPT sign-in status: {ex.GetType().Name}");
            }

            if (version == _chatGptSignInRefreshVersion)
            {
                _chatGptSignedIn = isSignedIn;
                UpdateChatGptUsageIndicators();
            }
        }

        private async Task WatchCodexUsageAsync(CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    if (_showUsageIndicators)
                    {
                        await RefreshCodexUsageAsync(token);
                    }

                    // While the rings are hidden the Codex CLI is not launched; the short
                    // idle delay only re-checks the preference.
                    await Task.Delay(
                        _showUsageIndicators ? TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(30),
                        token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        /// <summary>
        /// Reads the Codex rate limits once and repaints the rings. Reads are serialized
        /// because every read launches the Codex CLI, and a reading younger than
        /// <see cref="CodexUsageMinimumRefreshInterval"/> is reused.
        /// </summary>
        private async Task RefreshCodexUsageAsync(CancellationToken token)
        {
            await _codexUsageReadGate.WaitAsync(token);
            try
            {
                if (!_showUsageIndicators ||
                    DateTimeOffset.UtcNow - _codexUsageReadAt < CodexUsageMinimumRefreshInterval)
                {
                    return;
                }

                var limits = await Task.Run(() => CodexUsageService.ReadAsync(token), token);
                token.ThrowIfCancellationRequested();
                if (limits != null)
                {
                    _codexDetected = true;
                }

                _codexUsage = limits;
                _codexUsageReadAt = DateTimeOffset.UtcNow;
                UpdateChatGptUsageIndicators();
            }
            finally
            {
                _codexUsageReadGate.Release();
            }
        }

        /// <summary>
        /// Shows or hides the usage rings in the status bar. Hiding keeps the last reading
        /// so re-enabling repaints immediately, and a fresh reading is requested right away
        /// instead of waiting for the next poll tick.
        /// </summary>
        internal void ApplyUsageIndicatorsVisibility(bool show)
        {
            _showUsageIndicators = show;
            UpdateChatGptUsageIndicators();
            if (show && _codexUsageLifetime is { IsCancellationRequested: false } lifetime)
            {
                _ = RefreshCodexUsageSafeAsync(lifetime.Token);
            }
        }

        private async Task RefreshCodexUsageSafeAsync(CancellationToken token)
        {
            try
            {
                await RefreshCodexUsageAsync(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        private void UpdateChatGptUsageIndicators()
        {
            // Keep the Codex labels once Codex was detected: a missing or failed
            // reading must not fall back to the ChatGPT plan wording.
            bool usingCodex = _codexDetected || _codexUsage != null;
            // Until the first Codex probe finishes, stay hidden instead of painting the
            // ChatGPT fallback with empty values.
            bool waitingForFirstReading = !usingCodex && _codexUsageReadAt == default;
            bool showUsage = _showUsageIndicators && !waitingForFirstReading && (usingCodex || _chatGptSignedIn);
            ChatGptUsageIndicators.Visibility = showUsage ? Visibility.Visible : Visibility.Collapsed;
            if (!showUsage) return;

            var now = DateTimeOffset.UtcNow;
            var usageUri = new Uri(OpenAIChatGptOAuth.UsageUrl);
            string fiveHourTitle = usingCodex
                ? GetUsageString("StatusCodexFiveHourUsage", "Codex 5-hour limit")
                : GetUsageString("StatusChatGptFiveHourUsage", "ChatGPT 5-hour limit");
            string weeklyTitle = usingCodex
                ? GetUsageString("StatusCodexWeeklyUsage", "Codex weekly limit")
                : GetUsageString("StatusChatGptWeeklyUsage", "ChatGPT weekly limit");
            string openSettings = usingCodex
                ? GetUsageString("StatusCodexOpenUsage", "Open Codex usage settings")
                : GetUsageString("ChatGptOAuthManageUsage", "Manage ChatGPT usage");
            string fiveHourDetails = UpdateUsageLink(ChatGptFiveHourUsageLink, ChatGptFiveHourRemainingArc, ChatGptFiveHourUnknownMark,
                fiveHourTitle, usageUri, _codexUsage?.FiveHour, now);
            string weeklyDetails = UpdateUsageLink(ChatGptWeeklyUsageLink, ChatGptWeeklyRemainingArc, ChatGptWeeklyUnknownMark,
                weeklyTitle, usageUri, _codexUsage?.Weekly, now);

            string? codexTooltip = usingCodex
                ? $"{fiveHourTitle}\n{fiveHourDetails}\n\n{weeklyTitle}\n{weeklyDetails}\n\n{openSettings}"
                : null;
            ((ToolTip)ToolTipService.GetToolTip(ChatGptFiveHourUsageLink)).Content =
                codexTooltip ?? $"{fiveHourTitle}\n{fiveHourDetails}\n{openSettings}";
            ((ToolTip)ToolTipService.GetToolTip(ChatGptWeeklyUsageLink)).Content =
                codexTooltip ?? $"{weeklyTitle}\n{weeklyDetails}\n{openSettings}";
        }

        private string UpdateUsageLink(HyperlinkButton link, Path arc, Rectangle unknownMark, string title,
            Uri usageUri, CodexUsageWindow? window, DateTimeOffset now)
        {
            // Once a window has expired, wait for the next server reading before filling the ring again.
            if (window?.ResetsAt is { } oldReset && oldReset <= now) window = null;

            link.NavigateUri = usageUri;
            arc.Data = CreateUsageArc(window?.RemainingPercent ?? 0);
            if (window is { RemainingPercent: <= UsageCriticalThresholdPercent })
            {
                arc.Stroke = GetUsageCriticalBrush();
            }
            else
            {
                arc.ClearValue(Shape.StrokeProperty);
            }
            unknownMark.Visibility = window == null ? Visibility.Visible : Visibility.Collapsed;
            string unknown = GetUsageString("StatusChatGptUsageUnavailable", "Unavailable");
            string remaining = window == null ? unknown : $"{window.RemainingPercent:0.#}%";
            var resetAt = window?.ResetsAt;
            string timeUntilReset = resetAt is { } reset ? FormatTimeUntilReset(reset - now) : unknown;
            string scheduledReset = resetAt?.ToLocalTime() is { } localReset
                ? $"{localReset:g} ({localReset:dddd})"
                : unknown;
            string details = string.Format(GetUsageString("StatusChatGptUsageDetailsFormat",
                "Remaining quota · {0}\nTime until reset · {1}\nScheduled reset · {2}"),
                remaining, timeUntilReset, scheduledReset);
            AutomationProperties.SetName(link, title);
            AutomationProperties.SetHelpText(link, details);
            return details;
        }

        private void InitializeChatGptUsageTooltip(HyperlinkButton link)
        {
            var tooltip = new ToolTip();
            tooltip.Opened += (_, _) => UpdateChatGptUsageIndicators();
            ToolTipService.SetToolTip(link, tooltip);
        }

        private string FormatTimeUntilReset(TimeSpan remaining)
        {
            var rounded = TimeSpan.FromMinutes(Math.Ceiling(remaining.TotalMinutes));
            return rounded.Days > 0
                ? string.Format(GetUsageString("StatusChatGptResetDaysFormat", "{0}d {1}h {2}m"), rounded.Days, rounded.Hours, rounded.Minutes)
                : string.Format(GetUsageString("StatusChatGptResetHoursFormat", "{0}h {1}m"), rounded.Hours, rounded.Minutes);
        }

        private string GetUsageString(string key, string fallback) => _usageGetString?.Invoke(key, fallback) ?? fallback;

        /// <summary>
        /// Resolves the theme-aware brush shown when the remaining quota is
        /// <see cref="UsageCriticalThresholdPercent"/> or below.
        /// </summary>
        private Brush GetUsageCriticalBrush()
        {
            const string key = "StatusBarUsageCriticalBrush";
            string themeName = ActualTheme == ElementTheme.Dark ||
                (ActualTheme == ElementTheme.Default && Application.Current.RequestedTheme == ApplicationTheme.Dark)
                    ? "Dark"
                    : "Light";

            if (Application.Current.Resources.ThemeDictionaries.TryGetValue(themeName, out object? theme) &&
                theme is ResourceDictionary themeResources &&
                themeResources.TryGetValue(key, out object? resource) &&
                resource is Brush brush)
            {
                return brush;
            }

            return new SolidColorBrush(Microsoft.UI.Colors.Red);
        }

        private static Geometry? CreateUsageArc(double percent)
        {
            const double center = 8;
            const double radius = 7;
            if (percent <= 0) return null;
            if (percent >= 100) return new EllipseGeometry { Center = new Point(center, center), RadiusX = radius, RadiusY = radius };

            double angle = percent / 100 * 2 * Math.PI;
            var figure = new PathFigure { StartPoint = new Point(center, center - radius) };
            figure.Segments.Add(new ArcSegment
            {
                Point = new Point(center + radius * Math.Sin(angle), center - radius * Math.Cos(angle)),
                Size = new Size(radius, radius),
                IsLargeArc = percent > 50,
                SweepDirection = SweepDirection.Clockwise
            });
            var geometry = new PathGeometry();
            geometry.Figures.Add(figure);
            return geometry;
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
            _usageGetString = getString;
            UpdateChatGptUsageIndicators();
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
