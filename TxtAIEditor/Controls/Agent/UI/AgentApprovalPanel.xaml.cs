using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace TxtAIEditor.Controls
{
    public sealed partial class AgentApprovalPanel : UserControl
    {
        private string _approveText = string.Empty;

        public AgentApprovalPanel()
        {
            InitializeComponent();
            Visibility = Visibility.Collapsed;
        }

        internal void Connect(AgentPane owner)
        {
            AgentPowerShellCopyButton.Style = (Style)owner.Resources["AgentOverlayButtonStyle"];
            AgentDiffCancelButton.Style = AgentExternalFolderButton.Style = AgentPowerShellReviewButton.Style =
                (Style)owner.Resources["AgentButtonStyle"];
            AgentDiffApproveButton.Click += owner.OnDiffApproveClick;
            AgentExternalFolderButton.Click += owner.OnExternalFolderApproveClick;
            AgentDiffCancelButton.Click += owner.OnDiffCancelClick;
            AgentPowerShellCopyButton.Click += owner.OnPowerShellCopyClick;
            AgentPowerShellReviewButton.Click += owner.OnPowerShellReviewClick;
        }

        // Only the chat instance adopts the composer's palette and rounded controls.
        internal void ApplyChatAppearance(bool dark, bool custom, uint accent, uint onAccent)
        {
            RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light;
            SolidColorBrush BrushFor(uint rgb, double tint = 0)
            {
                byte Channel(int shift)
                {
                    double channel = (rgb >> shift) & 255;
                    return (byte)Math.Round(channel + (((accent >> shift) & 255) - channel) * tint);
                }
                return new SolidColorBrush(Windows.UI.Color.FromArgb(255, Channel(16), Channel(8), Channel(0)));
            }

            var card = dark ? BrushFor(custom ? 0x23272au : 0x262d30u, custom ? .05 : 0) :
                BrushFor(0xffffff, custom ? .01 : 0);
            var line = dark ? BrushFor(custom ? 0x363b3eu : 0x3b4a4fu, custom ? .09 : 0) :
                BrushFor(custom ? 0xdde3e5u : 0xd7e1e3u, custom ? .08 : 0);
            var code = dark ? BrushFor(custom ? 0x121517u : 0x14191cu, custom ? .03 : 0) :
                BrushFor(custom ? 0xeef2f3u : 0xedf1f3u, custom ? .03 : 0);
            var text = BrushFor(dark ? 0xedf3f4u : 0x202628u);
            ApprovalCard.Background = card;
            ApprovalCard.BorderBrush = line;
            ApprovalCard.CornerRadius = new CornerRadius(17);
            ApprovalCard.Padding = new Thickness(14, 12, 14, 12);
            AgentDiffConfirmHeader.Foreground = text;
            AgentDiffConfirmHeader.FontSize = 14;
            AgentDiffConfirmHeader.TextWrapping = TextWrapping.Wrap;
            AgentDiffConfirmDescription.Foreground = BrushFor(dark ? 0xaab9bdu : 0x55666bu);
            AgentDiffConfirmDescription.FontSize = 13;
            AgentPowerShellConfirmCommand.Foreground = AgentPowerShellReviewText.Foreground = text;
            AgentPowerShellConfirmCommand.FontSize = AgentPowerShellReviewText.FontSize = 12;
            foreach (var box in new[] { AgentPowerShellCommandPanel, AgentPowerShellReviewPanel })
            {
                box.CornerRadius = new CornerRadius(10);
                box.Background = code;
                box.BorderBrush = line;
                box.Padding = new Thickness(10, 7, 10, 7);
            }
            foreach (var button in new[] { AgentDiffApproveButton, AgentPowerShellReviewButton, AgentDiffCancelButton, AgentExternalFolderButton })
            {
                button.CornerRadius = new CornerRadius(10);
                button.FontSize = 13;
                button.MinHeight = 35;
                button.Height = double.NaN;
                button.Background = button == AgentDiffApproveButton ? BrushFor(accent) : code;
                button.Foreground = button == AgentDiffApproveButton ? BrushFor(onAccent) : text;
                button.BorderThickness = new Thickness(0);
            }
            AgentExternalFolderText.FontSize = 12;
        }

        internal void Localize(Func<string, string, string> getString)
        {
            _approveText = getString("AgentDiffApplyButton", "승인");
            AgentDiffCancelButton.Content = getString("AgentDiffCancelButton", "취소");
            string powerShellCopyTooltip = getString("AgentPowerShellCopyTooltip", "명령 복사");
            ToolTipService.SetToolTip(AgentPowerShellCopyButton, powerShellCopyTooltip);
            AutomationProperties.SetName(AgentPowerShellCopyButton, powerShellCopyTooltip);
            AgentPowerShellReviewButton.Content = getString("AgentPowerShellReviewButton", "리뷰");
            if (Visibility != Visibility.Visible)
            {
                AgentDiffApproveButton.Content = _approveText;
                AgentDiffConfirmHeader.Text = getString("AgentDiffConfirmHeaderDefault", "파일 변경 확인");
                AgentDiffConfirmDescription.Text = getString("AgentDiffConfirmDescriptionDefault", "파일을 수정하시겠습니까?");
            }
        }

        private void SetExternalFolderButton(string? text)
        {
            AgentExternalFolderText.Text = text ?? string.Empty;
            AgentExternalFolderButton.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
        }

        internal void ShowDiffConfirm(string header, string description, string? approveText = null, string? folderText = null)
        {
            if (approveText != null) AgentDiffApproveButton.Content = approveText;
            AgentDiffConfirmDescription.IsTextSelectionEnabled = approveText != null;
            SetExternalFolderButton(folderText);
            AgentDiffConfirmHeader.Text = header;
            AgentDiffConfirmDescription.Text = description;
            AgentPowerShellCopyButton.Visibility = Visibility.Collapsed;
            AgentPowerShellReviewButton.Visibility = Visibility.Collapsed;
            AgentPowerShellReviewColumn.Width = new GridLength(0);
            PowerShellCommand = string.Empty;
            AgentPowerShellConfirmCommand.Inlines.Clear();
            AgentPowerShellCommandPanel.Visibility = Visibility.Collapsed;
            ResetPowerShellReview();
            Visibility = Visibility.Visible;
        }

        internal void ShowPowerShellConfirm(string header, string description, string command,
            IReadOnlyList<(string Reason, PowerShellRisk Risk)> reasons, string? folderText, bool allowReview)
        {
            SetExternalFolderButton(folderText);
            Brush warning = GetAgentBrush("AgentPowerShellConfirmDangerForeground", Microsoft.UI.Colors.Red);
            AgentDiffConfirmHeader.Text = header;
            var lines = AgentDiffConfirmDescription.Inlines;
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
            AgentPowerShellConfirmCommand.Inlines.Clear();
            foreach (var (text, highlight) in AgentPowerShellRisk.CommandParts(command, reasons.Select(r => r.Risk)))
            {
                var run = new Run { Text = text };
                if (highlight) run.Foreground = warning;
                AgentPowerShellConfirmCommand.Inlines.Add(run);
            }
            AgentPowerShellCopyButton.Visibility = Visibility.Visible;
            AgentPowerShellReviewButton.Visibility = allowReview ? Visibility.Visible : Visibility.Collapsed;
            AgentPowerShellReviewColumn.Width = allowReview ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            ResetPowerShellReview();
            AgentPowerShellCommandPanel.Visibility = Visibility.Visible;
            Visibility = Visibility.Visible;
        }

        internal string PowerShellCommand { get; private set; } = string.Empty;

        internal void ShowPowerShellReview(string? text, bool busy)
        {
            string reviewText = text ?? string.Empty;
            RenderPowerShellReview(reviewText);
            AgentPowerShellReviewPanel.Visibility = string.IsNullOrEmpty(reviewText)
                ? Visibility.Collapsed
                : Visibility.Visible;
            AgentPowerShellReviewButton.IsEnabled = !busy;
        }

        private void RenderPowerShellReview(string markdown)
        {
            AgentPowerShellReviewText.Inlines.Clear();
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
                    AgentPowerShellReviewText.Inlines.Add(new LineBreak());
                }

                AppendMarkdownLine(AgentPowerShellReviewText.Inlines, lines[i], codeBrush);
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

        internal void HideDiffConfirm()
        {
            SetExternalFolderButton(null);
            AgentDiffApproveButton.Content = _approveText;
            AgentDiffConfirmDescription.IsTextSelectionEnabled = false;
            PowerShellCommand = string.Empty;
            AgentPowerShellConfirmCommand.Inlines.Clear();
            AgentDiffConfirmDescription.Inlines.Clear();
            ResetPowerShellReview();
            AgentPowerShellReviewColumn.Width = new GridLength(0);
            Visibility = Visibility.Collapsed;
        }

        private Brush GetAgentBrush(string key, Windows.UI.Color fallbackColor)
        {
            string themeName = this.ActualTheme == ElementTheme.Default
                ? (Application.Current.RequestedTheme == ApplicationTheme.Dark ? "Dark" : "Light")
                : (this.ActualTheme == ElementTheme.Dark ? "Dark" : "Light");

            if (this.Resources.ThemeDictionaries.TryGetValue(themeName, out object? dictionary) &&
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

            if (this.Resources.TryGetValue(key, out resource) && resource is Brush localBrush)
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
