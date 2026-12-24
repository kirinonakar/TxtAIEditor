using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace TxtAIEditor.Controls
{
    internal sealed class AgentPaneOutputController
    {
        private const string OutputLineBreak = "\r\n";
        private const int MaxOutputFlushChars = 8_000;
        private const int OutputFlushIntervalMs = 100;
        private const int MaxTailChecks = 10;
        private const int ThinkingLabelMinIntervalMs = 200;
        private const int OutputRenderResumeIntervalMs = 150;
        private const int AutoCopySelectionDelayMs = 200;

        private readonly ItemsRepeater _outputPages;
        private readonly ScrollViewer _outputScrollViewer;
        private readonly FrameworkElement _resourceOwner;
        private readonly Dictionary<RichTextBlock, AgentOutputRenderer> _renderers = new();
        private readonly AgentOutputPageIndex _pages = new();
        private readonly PointerEventHandler _pointerPressedHandler;
        private readonly PointerEventHandler _pointerMovedHandler;
        private readonly PointerEventHandler _pointerReleasedHandler;
        private ObservableCollection<int> _pageItems = new();
        private Func<string, string, string>? _getString;
        private FontFamily _fontFamily = new("Segoe UI, Segoe UI Emoji, Segoe UI Symbol");
        private double _fontSize = 13;
        private int _pageReindexOffset = int.MaxValue;
        private readonly StringBuilder _pendingOutputText = new StringBuilder();
        private AgentDisplayLocalizer _displayText = AgentDisplayLocalizer.CreateWithResourceLoader();
        private int _outputLength;
        private string _rawOutputText = string.Empty;
        private bool _outputScrollQueued;
        private bool _outputFlushQueued;
        private bool _userScrolledUp;
        private bool _tailNeedsAnchor;
        private DispatcherTimer? _tailCheckTimer;
        private int _remainingTailChecks;
        private bool _aligningTail;
        private double _lastVerticalOffset;
        private double _lastScrollableHeight;
        private DispatcherTimer? _outputFlushTimer;
        private string _explicitSelectedOutputText = string.Empty;
        private RichTextBlock? _selectionBlock;
        private Windows.Foundation.Point? _outputPointerDownPoint;
        private bool _outputPointerSelectionGesture;
        private bool _hasExplicitOutputSelection;
        private DispatcherTimer? _thinkingTimer;
        private DispatcherTimer? _thinkingLabelFlushTimer;
        private bool _thinkingLineActive;
        private int _thinkingLineStart;
        private int _thinkingDotCount;
        private string _thinkingLinePrefix = string.Empty;
        private string _thinkingLineTimestamp = string.Empty;
        private Func<string>? _liveThinkingLabel;
        private string? _pendingThinkingLabel;
        private DateTimeOffset _lastThinkingLabelRender = DateTimeOffset.MinValue;
        private bool _outputRenderDeferred;
        private bool _themeRenderQueued;
        private bool _forceOutputRender;
        private bool _outputSelectionLostByRender;
        private DispatcherTimer? _outputRenderResumeTimer;
        private DispatcherTimer? _autoCopySelectionTimer;

        public AgentPaneOutputController(
            ItemsRepeater outputPages,
            ScrollViewer outputScrollViewer,
            FrameworkElement resourceOwner)
        {
            _outputPages = outputPages;
            _outputScrollViewer = outputScrollViewer;
            _resourceOwner = resourceOwner;
            _outputPages.Layout = new AgentOutputStackLayout();
            _lastScrollableHeight = _outputScrollViewer.ScrollableHeight;
            _pointerPressedHandler = OnOutputPointerPressed;
            _pointerMovedHandler = OnOutputPointerMoved;
            _pointerReleasedHandler = OnOutputPointerReleased;
            _outputPages.ElementPrepared += OnOutputPagePrepared;
            _outputPages.ElementClearing += OnOutputPageClearing;
            _outputPages.Loaded += (_, _) => QueueOutputScrollToEnd();
            _outputPages.SizeChanged += (_, _) => QueueOutputScrollToEnd();
            _outputScrollViewer.RegisterPropertyChangedCallback(ScrollViewer.ScrollableHeightProperty,
                (_, _) => QueueOutputScrollToEnd());
            _outputScrollViewer.AddHandler(UIElement.PointerWheelChangedEvent,
                new PointerEventHandler((_, _) => StopTailChecks()), true);
            _outputScrollViewer.AddHandler(UIElement.PointerPressedEvent,
                new PointerEventHandler((_, _) => StopTailChecks()), true);
            _outputScrollViewer.AddHandler(UIElement.KeyDownEvent,
                new KeyEventHandler((_, e) =>
                {
                    if (e.Key is VirtualKey.Up or VirtualKey.PageUp or VirtualKey.Home)
                    {
                        StopTailChecks();
                    }
                }), true);
            _outputPages.Unloaded += (_, _) => StopTailChecks();
            _resourceOwner.ActualThemeChanged += OnActualThemeChanged;
        }

        private void OnActualThemeChanged(FrameworkElement sender, object args)
        {
            if (_themeRenderQueued)
            {
                return;
            }

            // Rebuilding rich text while XAML propagates a theme can reenter layout.
            _themeRenderQueued = _resourceOwner.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                _themeRenderQueued = false;
                RenderFullOutputText(force: true);
            });
        }

        public string RawOutputText
        {
            get
            {
                FlushAllPendingOutputText();
                return _rawOutputText;
            }
        }

        public string SelectedOutputText
        {
            get
            {
                if (_hasExplicitOutputSelection)
                {
                    CaptureExplicitOutputSelection();
                }

                return _explicitSelectedOutputText;
            }
        }

        private bool _hideHtmlCodeBlocks;
        public bool HideHtmlCodeBlocks
        {
            get => _hideHtmlCodeBlocks;
            set
            {
                if (_hideHtmlCodeBlocks == value)
                {
                    return;
                }

                FlushAllPendingOutputText();
                _hideHtmlCodeBlocks = value;
                RenderFullOutputText(force: true);
            }
        }

        public bool IsThinkingActivityActive => _thinkingLineActive;
        public Func<string>? LiveThinkingLabel => _liveThinkingLabel;

        public void Localize(Func<string, string, string> getString)
        {
            _displayText = new AgentDisplayLocalizer(getString);
            _getString = getString;
            foreach (var renderer in _renderers.Values)
            {
                renderer.Localize(getString);
            }
            if (_displayText.IsOutputPlaceholder(_rawOutputText.TrimStart()))
            {
                ResetOutput(_displayText.OutputPlaceholder);
            }
            else
            {
                RenderFullOutputText(force: true);
            }
        }

        public void SetFont(string fontFamily, double fontSize)
        {
            if (_fontFamily.Source == fontFamily && _fontSize == fontSize)
            {
                return;
            }

            _fontFamily = new FontFamily(fontFamily);
            _fontSize = fontSize;
            foreach (var block in _renderers.Keys)
            {
                block.FontFamily = _fontFamily;
                block.FontSize = _fontSize;
            }
        }

        public void AppendOutputText(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            CompleteThinkingLine();
            ClearOutputPlaceholder();
            QueueOutputText(text);
        }

        public int AppendOutputLine(string line)
        {
            FlushAllPendingOutputText();
            CompleteThinkingLine();
            ClearOutputPlaceholder();

            if (!string.IsNullOrEmpty(_rawOutputText) && !EndsWithLineBreak(_rawOutputText))
            {
                AppendText(OutputLineBreak);
            }

            int start = _rawOutputText.Length;
            AppendText(line + OutputLineBreak);
            ScrollOutputToEnd();
            return start;
        }

        public void AppendActivityLinePreservingThinking(string line)
        {
            FlushAllPendingOutputText();
            ClearOutputPlaceholder();
            if (!_thinkingLineActive ||
                _thinkingLineStart < 0 ||
                _thinkingLineStart > _rawOutputText.Length)
            {
                AppendOutputLine(line);
                return;
            }

            // 진행 중인 thinking/도구 호출 상태 라인은 그대로 두고 안내 라인만 위에 삽입한다.
            string thinkingLine = _rawOutputText.Substring(_thinkingLineStart);
            string head = _rawOutputText.Substring(0, _thinkingLineStart);
            string prefix = !string.IsNullOrEmpty(head) && !EndsWithLineBreak(head)
                ? OutputLineBreak
                : string.Empty;
            string inserted = prefix + line + OutputLineBreak;

            _pageReindexOffset = Math.Min(_pageReindexOffset, _thinkingLineStart);
            _rawOutputText = head + inserted + thinkingLine;
            _outputLength = _rawOutputText.Length;
            _thinkingLineStart += inserted.Length;
            RenderFullOutputText();
            ScrollOutputToEnd();
        }

        public int BeginOutputBlock(string title)
        {
            FlushAllPendingOutputText();
            CompleteThinkingLine();
            ClearOutputPlaceholder();

            if (!string.IsNullOrWhiteSpace(_rawOutputText) && !EndsWithBlankLine(_rawOutputText))
            {
                AppendText(EndsWithLineBreak(_rawOutputText)
                    ? OutputLineBreak
                    : OutputLineBreak + OutputLineBreak);
            }

            int start = _rawOutputText.Length;
            AppendText(title + OutputLineBreak);
            ScrollOutputToEnd(true);
            return start;
        }

        public void BeginThinkingActivity(string label, Func<string>? liveLabel)
        {
            FlushAllPendingOutputText();
            CompleteThinkingLine();
            ClearOutputPlaceholder();

            string currentText = _rawOutputText;
            int lineBreakLength = 0;
            if (!string.IsNullOrEmpty(currentText) && !EndsWithLineBreak(currentText))
            {
                AppendText(OutputLineBreak);
                lineBreakLength = OutputLineBreak.Length;
            }

            _thinkingLineTimestamp = DateTime.Now.ToString("HH:mm:ss");
            _thinkingLinePrefix = $"{_thinkingLineTimestamp}  {label}";
            _liveThinkingLabel = liveLabel;
            _pendingThinkingLabel = null;
            _lastThinkingLabelRender = DateTimeOffset.Now;
            _thinkingLineStart = currentText.Length + lineBreakLength;
            _thinkingDotCount = 0;
            _thinkingLineActive = true;
            AppendText(BuildThinkingLine());
            ScrollOutputToEnd(true);

            _thinkingTimer ??= CreateThinkingTimer();
            _thinkingTimer.Start();
        }

        public void UpdateThinkingActivity(string label)
        {
            if (!_thinkingLineActive)
            {
                return;
            }

            _pendingThinkingLabel = label;
            DateTimeOffset now = DateTimeOffset.Now;
            if ((now - _lastThinkingLabelRender).TotalMilliseconds >= ThinkingLabelMinIntervalMs)
            {
                FlushPendingThinkingLabel(now);
                return;
            }

            _thinkingLabelFlushTimer ??= CreateThinkingLabelFlushTimer();
            if (!_thinkingLabelFlushTimer.IsEnabled)
            {
                _thinkingLabelFlushTimer.Start();
            }
        }

        public void StopThinkingActivity()
        {
            CompleteThinkingLine();
        }

        public void ResumeThinkingActivityFromOutput(string timestamp, Func<string>? liveLabel)
        {
            FlushAllPendingOutputText();
            ResetThinkingState();
            if (string.IsNullOrEmpty(_rawOutputText))
            {
                return;
            }

            int lineStart = FindLastLineStart(_rawOutputText);
            string line = _rawOutputText.Substring(lineStart).TrimEnd('\r', '\n');
            if (string.IsNullOrWhiteSpace(line))
            {
                return;
            }

            int trailingDotCount = CountTrailingThinkingDots(line);
            _thinkingLineStart = lineStart;
            _thinkingDotCount = trailingDotCount;
            _thinkingLinePrefix = trailingDotCount > 0
                ? line.Substring(0, line.Length - trailingDotCount)
                : line;
            _thinkingLineTimestamp = timestamp;
            _liveThinkingLabel = liveLabel;
            _thinkingLineActive = true;
            ReplaceThinkingLine(BuildThinkingLine());

            _thinkingTimer ??= CreateThinkingTimer();
            _thinkingTimer.Start();
        }

        public void ResetOutput(string text)
        {
            ResetThinkingState();
            ClearPendingOutputText();
            ClearExplicitOutputSelection();
            _rawOutputText = text ?? string.Empty;
            _outputRenderDeferred = false;
            _forceOutputRender = false;
            _outputSelectionLostByRender = false;
            _outputRenderResumeTimer?.Stop();
            _pages.Reset();
            _pages.Update(_rawOutputText);
            _pageReindexOffset = int.MaxValue;
            _tailNeedsAnchor = true;
            _pageItems = new ObservableCollection<int>(Enumerable.Range(0, _pages.LastPage + 1));
            _outputPages.ItemsSource = _pageItems;
            _outputLength = _rawOutputText.Length;

            // 세션 전환·기록 복원 시 스크롤을 항상 맨 아래(최신)로 맞춘다.
            ScrollOutputToEnd(force: true);
        }

        public void FlushPendingOutput()
        {
            FlushAllPendingOutputText();
        }

        public void ScrollToEnd(bool force = false)
        {
            ScrollOutputToEnd(force);
        }

        public void OnScrollViewerViewChanged()
        {
            double offset = _outputScrollViewer.VerticalOffset;
            double maxOffset = _outputScrollViewer.ScrollableHeight;

            // 내용 교체로 맨 아래에 붙은 오프셋은 사용자 스크롤로 보지 않는다.
            if (_tailNeedsAnchor || _aligningTail)
            {
                _lastVerticalOffset = offset;
                _lastScrollableHeight = maxOffset;
                return;
            }

            bool contentExtentChanged = Math.Abs(maxOffset - _lastScrollableHeight) > 1.0;
            if (offset >= maxOffset - 5.0)
            {
                _userScrolledUp = false;
            }
            else if (!contentExtentChanged && offset < _lastVerticalOffset - 1.0)
            {
                _userScrolledUp = true;
            }

            _lastVerticalOffset = offset;
            _lastScrollableHeight = maxOffset;
        }

        private int UpdatePages()
        {
            if (_pageReindexOffset != int.MaxValue)
            {
                _pages.DiscardPageStartsAfter(_pageReindexOffset);
                _pageReindexOffset = int.MaxValue;
            }

            int firstChangedPage = _pages.LastPage;
            _pages.Update(_rawOutputText);
            while (_pageItems.Count > _pages.LastPage + 1)
            {
                _pageItems.RemoveAt(_pageItems.Count - 1);
            }
            while (_pageItems.Count <= _pages.LastPage)
            {
                _pageItems.Add(_pageItems.Count);
            }
            return firstChangedPage;
        }

        private void OnOutputPagePrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
        {
            var block = (RichTextBlock)args.Element;
            block.FontFamily = _fontFamily;
            block.FontSize = _fontSize;
            var renderer = new AgentOutputRenderer(block, _resourceOwner, text =>
            {
                _selectionBlock = block;
                _hasExplicitOutputSelection = true;
                _explicitSelectedOutputText = text;
                QueueSelectionAutoCopy();
            });
            if (_getString != null)
            {
                renderer.Localize(_getString);
            }
            _renderers[block] = renderer;
            RenderPage(renderer, args.Index, force: true);
            block.SelectionChanged += OnOutputSelectionChanged;
            block.DoubleTapped += OnOutputDoubleTapped;
            block.KeyDown += CopySelectionOrAll;
            block.AddHandler(UIElement.PointerPressedEvent, _pointerPressedHandler, true);
            block.AddHandler(UIElement.PointerMovedEvent, _pointerMovedHandler, true);
            block.AddHandler(UIElement.PointerReleasedEvent, _pointerReleasedHandler, true);
        }

        private void OnOutputPageClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
        {
            var block = (RichTextBlock)args.Element;
            if (ReferenceEquals(_selectionBlock, block))
            {
                _selectionBlock = null;
                _outputPointerDownPoint = null;
                _outputPointerSelectionGesture = false;
                _outputSelectionLostByRender = true;
            }

            _renderers.Remove(block);
            block.SelectionChanged -= OnOutputSelectionChanged;
            block.DoubleTapped -= OnOutputDoubleTapped;
            block.KeyDown -= CopySelectionOrAll;
            block.RemoveHandler(UIElement.PointerPressedEvent, _pointerPressedHandler);
            block.RemoveHandler(UIElement.PointerMovedEvent, _pointerMovedHandler);
            block.RemoveHandler(UIElement.PointerReleasedEvent, _pointerReleasedHandler);
            block.Blocks.Clear();
        }

        private void RenderRealizedPages(int firstChangedPage, bool force = false)
        {
            foreach (var (block, renderer) in _renderers.ToArray())
            {
                int page = _outputPages.GetElementIndex(block);
                if (page >= firstChangedPage && page <= _pages.LastPage)
                {
                    RenderPage(renderer, page, force);
                }
            }
        }

        private void RenderPage(AgentOutputRenderer renderer, int page, bool force)
        {
            renderer.HideHtmlCodeBlocks = HideHtmlCodeBlocks;
            string text = _pages.GetText(_rawOutputText, page, HideHtmlCodeBlocks);
            if (page < _pages.LastPage && EndsWithLineBreak(text))
            {
                // The page boundary already separates the last line from the next block.
                text = text[..^(text.EndsWith("\r\n", StringComparison.Ordinal) ? 2 : 1)];
            }
            renderer.UpdateRichText(text, force);
        }

        private AgentOutputRenderer? GetTailRenderer() =>
            _outputPages.TryGetElement(_pages.LastPage) is RichTextBlock block ? _renderers.GetValueOrDefault(block) : null;

        private void OnOutputDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
        {
            _selectionBlock = (RichTextBlock)sender;
            _hasExplicitOutputSelection = true;
            QueueCaptureExplicitOutputSelection();
        }

        private void OnOutputSelectionChanged(object sender, RoutedEventArgs e)
        {
            var block = (RichTextBlock)sender;
            string selectedText = block.SelectedText;
            if (string.IsNullOrEmpty(selectedText))
            {
                return;
            }

            _selectionBlock = block;
            _hasExplicitOutputSelection = true;
            _explicitSelectedOutputText = selectedText;
            QueueSelectionAutoCopy();
        }

        private void QueueSelectionAutoCopy()
        {
            _autoCopySelectionTimer ??= CreateSelectionAutoCopyTimer();
            _autoCopySelectionTimer.Stop();
            _autoCopySelectionTimer.Start();
        }

        private DispatcherTimer CreateSelectionAutoCopyTimer()
        {
            var timer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(AutoCopySelectionDelayMs)
            };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                CopySelectedOutputToClipboard();
            };
            return timer;
        }

        private void CopySelectedOutputToClipboard()
        {
            if (string.IsNullOrEmpty(_explicitSelectedOutputText))
            {
                return;
            }

            var dataPackage = new Windows.ApplicationModel.DataTransfer.DataPackage();
            dataPackage.SetText(_explicitSelectedOutputText);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dataPackage);
            Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
        }

        private void CopySelectionOrAll(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key != VirtualKey.C || !IsControlDown())
            {
                return;
            }

            var block = (RichTextBlock)sender;
            if (!ReferenceEquals(_selectionBlock, block))
            {
                ClearExplicitOutputSelection();
                _selectionBlock = block;
            }
            _hasExplicitOutputSelection = true;
            CaptureExplicitOutputSelection();
            string textToCopy = string.IsNullOrEmpty(_explicitSelectedOutputText)
                ? RawOutputText
                : _explicitSelectedOutputText;
            if (string.IsNullOrEmpty(textToCopy))
            {
                return;
            }

            var dataPackage = new Windows.ApplicationModel.DataTransfer.DataPackage();
            dataPackage.SetText(textToCopy);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dataPackage);
            Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
            e.Handled = true;
        }

        private void AppendText(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            int currentLength = _rawOutputText.Length;
            if (_outputLength < 0 || _outputLength > currentLength)
            {
                _outputLength = currentLength;
            }

            if (_outputLength == currentLength)
            {
                text = CollapseExcessBlankLinesForAppend(_rawOutputText, text);
                if (string.IsNullOrEmpty(text))
                {
                    return;
                }

                _rawOutputText += text;
                _outputLength += text.Length;
                if (!HideHtmlCodeBlocks)
                {
                    RenderAppendedOutputText(text);
                }
                else
                {
                    RenderFullOutputText();
                }
            }
            else
            {
                _pageReindexOffset = Math.Min(_pageReindexOffset, _outputLength);
                _rawOutputText = _rawOutputText.Insert(_outputLength, text);
                _outputLength += text.Length;
                RenderFullOutputText();
            }
        }

        private void ClearOutputPlaceholder()
        {
            if (_rawOutputText.Length > 100)
            {
                return;
            }

            if (_displayText.IsOutputPlaceholder(_rawOutputText.TrimStart()))
            {
                _rawOutputText = string.Empty;
                RenderFullOutputText();
                _outputLength = 0;
            }
            else
            {
                _outputLength = _rawOutputText.Length;
            }
        }

        private void QueueOutputText(string text)
        {
            _pendingOutputText.Append(text);
            _outputFlushTimer ??= CreateOutputFlushTimer();
            if (!_outputFlushTimer.IsEnabled)
            {
                _outputFlushTimer.Start();
            }
        }

        private DispatcherTimer CreateOutputFlushTimer()
        {
            var timer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(OutputFlushIntervalMs)
            };
            timer.Tick += (_, _) => QueuePendingOutputFlush();
            return timer;
        }

        private void QueuePendingOutputFlush()
        {
            if (_outputFlushQueued)
            {
                return;
            }

            if (_pendingOutputText.Length == 0)
            {
                _outputFlushTimer?.Stop();
                return;
            }

            _outputFlushQueued = true;
            if (_resourceOwner.DispatcherQueue.TryEnqueue(
                Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () =>
                {
                    _outputFlushQueued = false;
                    FlushPendingOutputText();
                }))
            {
                return;
            }

            _outputFlushQueued = false;
            FlushPendingOutputText();
        }

        private void FlushPendingOutputText()
        {
            _outputFlushQueued = false;
            if (_pendingOutputText.Length == 0)
            {
                _outputFlushTimer?.Stop();
                return;
            }

            int take = Math.Min(_pendingOutputText.Length, MaxOutputFlushChars);
            string text = _pendingOutputText.ToString(0, take);
            _pendingOutputText.Remove(0, take);
            AppendText(text);
            ScrollOutputToEnd();

            if (_pendingOutputText.Length == 0)
            {
                _outputFlushTimer?.Stop();
            }
        }

        private void FlushAllPendingOutputText()
        {
            if (_pendingOutputText.Length == 0)
            {
                return;
            }

            // Commit the whole backlog with one string copy and one page render. Flushing it in
            // MaxOutputFlushChars slices repeated the copy, page scan and page render for every
            // slice, which stalled the UI thread while a large backlog of output drained.
            string text = _pendingOutputText.ToString();
            _pendingOutputText.Clear();
            _outputFlushTimer?.Stop();
            AppendText(text);
            ScrollOutputToEnd();
        }

        private void ClearPendingOutputText()
        {
            _pendingOutputText.Clear();
            _outputFlushQueued = false;
            _outputFlushTimer?.Stop();
        }

        private void ScrollOutputToEnd(bool force = false)
        {
            if (force)
            {
                _userScrolledUp = false;
            }

            if (!_userScrolledUp)
            {
                _tailNeedsAnchor = true;
                _remainingTailChecks = MaxTailChecks;
            }

            int currentLength = _rawOutputText.Length;
            if (_outputLength < 0 || _outputLength > currentLength)
            {
                _outputLength = currentLength;
            }

            QueueOutputScrollToEnd();
        }

        private void QueueOutputScrollToEnd()
        {
            if (_userScrolledUp || _outputScrollQueued)
            {
                return;
            }

            // The virtualized extent can change again after the queued scroll runs.
            // ScrollableHeight notifications schedule another pass when layout publishes it.
            _outputScrollQueued = _resourceOwner.DispatcherQueue.TryEnqueue(
                Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () =>
                {
                    _outputScrollQueued = false;
                    ChangeOutputViewToEnd();
                });
        }

        private void ChangeOutputViewToEnd()
        {
            if (_aligningTail)
            {
                return;
            }

            if (_userScrolledUp || IsOutputSelectionInteractionActive() ||
                !_outputPages.IsLoaded || _outputPages.XamlRoot == null ||
                _outputScrollViewer.ViewportHeight <= 0 || _pageItems.Count == 0)
            {
                StopTailChecks();
                return;
            }

            _aligningTail = true;
            try
            {
                // ChangeView can complete after this callback, and the repeater's
                // estimated extent can change while it realizes the last page.
                double bottom = _outputScrollViewer.ScrollableHeight;
                bool needsScroll = _outputScrollViewer.VerticalOffset < bottom - 0.5;
                if (needsScroll)
                {
                    _outputScrollViewer.ChangeView(null, bottom, null, true);
                }

                if (_remainingTailChecks > 0 && (_tailNeedsAnchor || needsScroll ||
                    _outputPages.TryGetElement(_pages.LastPage) == null))
                {
                    _tailNeedsAnchor = true;
                    _tailCheckTimer ??= CreateTailCheckTimer();
                    if (!_tailCheckTimer.IsEnabled)
                    {
                        _tailCheckTimer.Start();
                    }
                }
                else
                {
                    StopTailChecks();
                }
            }
            finally
            {
                _aligningTail = false;
                _lastVerticalOffset = _outputScrollViewer.VerticalOffset;
            }
        }

        private DispatcherTimer CreateTailCheckTimer()
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (!_tailNeedsAnchor)
                {
                    return;
                }

                _remainingTailChecks--;
                _tailNeedsAnchor = false;
                ChangeOutputViewToEnd();
            };
            return timer;
        }

        private void StopTailChecks()
        {
            _tailCheckTimer?.Stop();
            _tailNeedsAnchor = false;
            _remainingTailChecks = 0;
            // A new extent may already be published before the first wheel/drag
            // ViewChanged. Compare that movement against the current viewport.
            _lastScrollableHeight = _outputScrollViewer.ScrollableHeight;
            _lastVerticalOffset = _outputScrollViewer.VerticalOffset;
        }

        private DispatcherTimer CreateThinkingTimer()
        {
            var timer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(450)
            };
            timer.Tick += (_, _) =>
            {
                if (!_thinkingLineActive)
                {
                    timer.Stop();
                    return;
                }

                _thinkingDotCount = (_thinkingDotCount + 1) % 4;
                ReplaceThinkingLine(BuildThinkingLine());
            };
            return timer;
        }

        private DispatcherTimer CreateThinkingLabelFlushTimer()
        {
            var timer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(ThinkingLabelMinIntervalMs)
            };
            timer.Tick += (_, _) =>
            {
                if (!_thinkingLineActive || string.IsNullOrEmpty(_pendingThinkingLabel))
                {
                    timer.Stop();
                    return;
                }

                FlushPendingThinkingLabel(DateTimeOffset.Now);
                timer.Stop();
            };
            return timer;
        }

        private void FlushPendingThinkingLabel(DateTimeOffset now)
        {
            if (string.IsNullOrEmpty(_pendingThinkingLabel))
            {
                return;
            }

            _thinkingLinePrefix = $"{_thinkingLineTimestamp}  {_pendingThinkingLabel}";
            _liveThinkingLabel = null;
            _pendingThinkingLabel = null;
            _lastThinkingLabelRender = now;
            ReplaceThinkingLine(BuildThinkingLine());
        }

        private void CompleteThinkingLine()
        {
            if (!_thinkingLineActive)
            {
                return;
            }

            if (!string.IsNullOrEmpty(_pendingThinkingLabel))
            {
                _thinkingLinePrefix = $"{_thinkingLineTimestamp}  {_pendingThinkingLabel}";
                _liveThinkingLabel = null;
                _pendingThinkingLabel = null;
            }

            _thinkingTimer?.Stop();
            _thinkingLabelFlushTimer?.Stop();
            ReplaceThinkingLine(BuildThinkingLine());
            if (!EndsWithLineBreak(_rawOutputText))
            {
                AppendText(OutputLineBreak);
            }

            _thinkingLineActive = false;
            _liveThinkingLabel = null;
            ScrollOutputToEnd();
        }

        private void ResetThinkingState()
        {
            _thinkingTimer?.Stop();
            _thinkingLabelFlushTimer?.Stop();
            _thinkingLineActive = false;
            _thinkingLineStart = 0;
            _thinkingDotCount = 0;
            _thinkingLinePrefix = string.Empty;
            _thinkingLineTimestamp = string.Empty;
            _liveThinkingLabel = null;
            _pendingThinkingLabel = null;
            _lastThinkingLabelRender = DateTimeOffset.MinValue;
        }

        private string BuildThinkingLine()
        {
            string prefix = _liveThinkingLabel is { } liveLabel
                ? $"{_thinkingLineTimestamp}  {liveLabel()}"
                : _thinkingLinePrefix;
            return prefix + new string('.', _thinkingDotCount);
        }

        private void ReplaceThinkingLine(string text)
        {
            int currentLength = _rawOutputText.Length;
            if (_thinkingLineStart < 0 || _thinkingLineStart > currentLength)
            {
                return;
            }

            _rawOutputText = _rawOutputText.Substring(0, _thinkingLineStart) + text;
            _outputLength = _thinkingLineStart + text.Length;
            _pageReindexOffset = Math.Min(_pageReindexOffset, _thinkingLineStart);
            if (!TryDeferOutputRenderForSelection())
            {
                if (_outputRenderDeferred)
                {
                    ResumeDeferredOutputRender(false);
                    return;
                }

                int previousLastPage = _pages.LastPage;
                int firstChangedPage = UpdatePages();
                if (HideHtmlCodeBlocks || firstChangedPage != previousLastPage || _pages.LastPage != previousLastPage ||
                    GetTailRenderer()?.TrySetLastLine(text) != true)
                {
                    RenderRealizedPages(firstChangedPage);
                }
            }

            ScrollOutputToEnd();
        }

        private void OnOutputPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            _selectionBlock = (RichTextBlock)sender;
            _outputPointerDownPoint = e.GetCurrentPoint(_outputPages).Position;
            _outputPointerSelectionGesture = false;
            _outputSelectionLostByRender = false;
        }

        private void OnOutputPointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (_outputPointerDownPoint == null)
            {
                return;
            }

            var currentPoint = e.GetCurrentPoint(_outputPages);
            if (!currentPoint.Properties.IsLeftButtonPressed)
            {
                // A release outside the output can leave the pressed state behind.
                _outputPointerDownPoint = null;
                ResumeDeferredOutputRender(false);
                return;
            }

            var startPoint = _outputPointerDownPoint.Value;
            double dx = currentPoint.Position.X - startPoint.X;
            double dy = currentPoint.Position.Y - startPoint.Y;
            if ((dx * dx) + (dy * dy) > 16)
            {
                _outputPointerSelectionGesture = true;
            }
        }

        private void OnOutputPointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (_outputPointerSelectionGesture)
            {
                _hasExplicitOutputSelection = true;
                QueueCaptureExplicitOutputSelection();
            }
            else
            {
                ClearExplicitOutputSelection();
            }

            _outputPointerDownPoint = null;
            _outputPointerSelectionGesture = false;
        }

        private void QueueCaptureExplicitOutputSelection()
        {
            _resourceOwner.DispatcherQueue.TryEnqueue(
                Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                CaptureExplicitOutputSelection);
        }

        private void CaptureExplicitOutputSelection()
        {
            if (!_hasExplicitOutputSelection)
            {
                return;
            }

            string? selectedText = _selectionBlock?.SelectedText;
            if (string.IsNullOrEmpty(selectedText) && _outputSelectionLostByRender)
            {
                // Keep the last capture when a streaming re-render consumed the live selection.
                return;
            }

            _explicitSelectedOutputText = selectedText ?? string.Empty;
        }

        private void ClearExplicitOutputSelection()
        {
            _explicitSelectedOutputText = string.Empty;
            _hasExplicitOutputSelection = false;
            _selectionBlock = null;
            _outputSelectionLostByRender = false;
            _outputPointerDownPoint = null;
            _outputPointerSelectionGesture = false;
            _autoCopySelectionTimer?.Stop();
        }

        private static bool IsControlDown()
        {
            return IsKeyDown(VirtualKey.Control) ||
                   IsKeyDown(VirtualKey.LeftControl) ||
                   IsKeyDown(VirtualKey.RightControl);
        }

        private static bool IsKeyDown(VirtualKey key)
        {
            return (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key) &
                    Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
        }

        private static int FindLastLineStart(string text)
        {
            int lastLf = text.LastIndexOf('\n');
            if (lastLf >= 0)
            {
                return lastLf + 1;
            }

            int lastCr = text.LastIndexOf('\r');
            return lastCr >= 0 ? lastCr + 1 : 0;
        }

        private static int CountTrailingThinkingDots(string line)
        {
            int count = 0;
            for (int i = line.Length - 1; i >= 0 && line[i] == '.' && count < 3; i--)
            {
                count++;
            }

            return count;
        }

        private static bool EndsWithLineBreak(string text)
        {
            return text.EndsWith("\r\n", StringComparison.Ordinal) ||
                   text.EndsWith("\n", StringComparison.Ordinal) ||
                   text.EndsWith("\r", StringComparison.Ordinal);
        }

        private static bool EndsWithBlankLine(string text)
        {
            return text.EndsWith("\r\n\r\n", StringComparison.Ordinal) ||
                   text.EndsWith("\n\n", StringComparison.Ordinal);
        }

        private static string CollapseExcessBlankLinesForAppend(string existingText, string text)
        {
            string normalized = CollapseLineBreakRuns(NormalizeOutputLineBreaks(text));
            int trailingBreaks = CountTrailingLineBreaks(existingText);
            int leadingBreaks = CountLeadingLineBreaks(normalized);
            int allowedLeadingBreaks = Math.Max(0, 2 - trailingBreaks);
            if (leadingBreaks > allowedLeadingBreaks)
            {
                normalized = normalized.Substring(leadingBreaks - allowedLeadingBreaks);
            }

            return normalized.Replace("\n", OutputLineBreak, StringComparison.Ordinal);
        }

        private static string NormalizeOutputLineBreaks(string text)
        {
            return (text ?? string.Empty)
                .Replace("\r\n", "\n", StringComparison.Ordinal)
                .Replace('\r', '\n');
        }

        private static string CollapseLineBreakRuns(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            var builder = new StringBuilder(text.Length);
            int lineBreakRun = 0;
            foreach (char ch in text)
            {
                if (ch == '\n')
                {
                    if (lineBreakRun < 2)
                    {
                        builder.Append(ch);
                    }

                    lineBreakRun++;
                }
                else
                {
                    builder.Append(ch);
                    lineBreakRun = 0;
                }
            }

            return builder.ToString();
        }

        private static int CountLeadingLineBreaks(string text)
        {
            int count = 0;
            while (count < text.Length && text[count] == '\n')
            {
                count++;
            }

            return count;
        }

        private static int CountTrailingLineBreaks(string text)
        {
            int count = 0;
            for (int i = text.Length - 1; i >= 0 && (text[i] == '\n' || text[i] == '\r'); i--)
            {
                count++;
                if (text[i] == '\n' && i > 0 && text[i - 1] == '\r')
                {
                    i--;
                }
            }

            return count;
        }

        private bool TryDeferOutputRenderForSelection()
        {
            if (!IsOutputSelectionInteractionActive())
            {
                return false;
            }

            _outputRenderDeferred = true;
            EnsureOutputRenderResumeTimer();
            return true;
        }

        private void RenderAppendedOutputText(string text)
        {
            if (TryDeferOutputRenderForSelection())
            {
                return;
            }

            if (_outputRenderDeferred)
            {
                ResumeDeferredOutputRender(false);
                return;
            }

            int lastPage = _pages.LastPage;
            int firstChangedPage = UpdatePages();
            if (firstChangedPage == lastPage && _pages.LastPage == lastPage)
            {
                GetTailRenderer()?.AppendText(text);
            }
            else
            {
                RenderRealizedPages(firstChangedPage);
            }
        }

        private void RenderFullOutputText(bool force = false)
        {
            _forceOutputRender |= force;
            if (TryDeferOutputRenderForSelection())
            {
                return;
            }

            int firstChangedPage = UpdatePages();
            RenderRealizedPages(_forceOutputRender ? 0 : firstChangedPage, _forceOutputRender);
            _forceOutputRender = false;
            _outputRenderDeferred = false;
            _outputRenderResumeTimer?.Stop();
        }

        private bool IsOutputSelectionInteractionActive()
        {
            if (_outputPointerDownPoint != null || _outputPointerSelectionGesture)
            {
                return true;
            }

            return HasLiveOutputSelection();
        }

        private bool HasLiveOutputSelection()
        {
            // Rebuilding the blocks resets the selection anchor, so only defer while the
            // output still owns keyboard focus and the user's selection is alive.
            var block = _selectionBlock;
            XamlRoot? xamlRoot = block?.XamlRoot;
            if (xamlRoot == null ||
                !ReferenceEquals(FocusManager.GetFocusedElement(xamlRoot), block))
            {
                return false;
            }

            return !string.IsNullOrEmpty(block?.SelectedText);
        }

        private void EnsureOutputRenderResumeTimer()
        {
            if (_outputRenderResumeTimer == null)
            {
                var timer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(OutputRenderResumeIntervalMs)
                };
                timer.Tick += (_, _) => ResumeDeferredOutputRender(false);
                _outputRenderResumeTimer = timer;
            }

            if (!_outputRenderResumeTimer.IsEnabled)
            {
                _outputRenderResumeTimer.Start();
            }
        }

        private void ResumeDeferredOutputRender(bool force)
        {
            if (!_outputRenderDeferred)
            {
                _outputRenderResumeTimer?.Stop();
                return;
            }

            if (_outputPointerDownPoint != null || _outputPointerSelectionGesture)
            {
                return;
            }

            if (!force && HasLiveOutputSelection())
            {
                return;
            }

            _outputSelectionLostByRender = HasLiveOutputSelection();
            _outputRenderDeferred = false;
            _outputRenderResumeTimer?.Stop();
            int firstChangedPage = UpdatePages();
            RenderRealizedPages(_forceOutputRender ? 0 : firstChangedPage, _forceOutputRender);
            _forceOutputRender = false;
            _outputLength = _rawOutputText.Length;
            ScrollOutputToEnd();
        }

        public void ResumeDeferredOutputRendering()
        {
            ResumeDeferredOutputRender(true);
        }
    }
}
