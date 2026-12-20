using System;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace TxtAIEditor.Controls
{
    // The WebView supplies layout only. All approval actions stay on the native panel.
    internal sealed class AgentChatApprovalHost : IDisposable
    {
        private const double Gap = 8;
        private readonly WebView2 _webView;
        private readonly AgentApprovalPanel _panel;
        private readonly Action<double> _reserveSpace;
        private readonly long _visibilityToken;
        private readonly TranslateTransform _slide = new();
        private readonly Storyboard _entrance = new();
        private double _left, _width, _top;
        private bool _menuOpen;
        private double _reserved = -1;
        private (bool Dark, bool Custom, uint Accent, uint OnAccent)? _palette;

        internal ScrollViewer View { get; }

        internal AgentChatApprovalHost(WebView2 webView, AgentApprovalPanel panel, Action<double> reserveSpace)
        {
            _webView = webView;
            _panel = panel;
            _reserveSpace = reserveSpace;
            View = new ScrollViewer
            {
                Content = panel,
                Visibility = Visibility.Collapsed,
                VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                RenderTransform = _slide
            };
            Animate(_slide, "Y", 14, 0);
            Animate(View, "Opacity", 0, 1);
            _visibilityToken = panel.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => Place());
            webView.SizeChanged += OnSizeChanged;
            View.SizeChanged += OnSizeChanged;
        }

        private void Animate(DependencyObject target, string property, double from, double to)
        {
            var animation = new DoubleAnimation
            {
                From = from, To = to, Duration = new Duration(TimeSpan.FromMilliseconds(180)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, property);
            _entrance.Children.Add(animation);
        }

        internal void Update(JsonElement message)
        {
            static bool Ratio(JsonElement data, string key, out double result)
            {
                result = 0;
                return data.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.Number &&
                    item.TryGetDouble(out result) && result is >= 0 and <= 1.001;
            }
            static bool Flag(JsonElement data, string key) =>
                data.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.True;
            static uint Color(JsonElement data, string key, uint fallback) =>
                data.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String &&
                item.GetString() is { Length: 7 } hex && hex[0] == '#' &&
                uint.TryParse(hex.AsSpan(1), System.Globalization.NumberStyles.HexNumber, null, out var value)
                    ? value : fallback;

            if (!Ratio(message, "left", out var left) || !Ratio(message, "width", out var width) ||
                !Ratio(message, "top", out var top) || width <= 0 || left + width > 1.001) return;
            _left = left;
            _width = width;
            _top = top;
            _menuOpen = Flag(message, "menuOpen");
            bool dark = Flag(message, "dark");
            var palette = (Dark: dark, Custom: Flag(message, "custom"), Accent: Color(message, "accent", dark ? 0x91d7d1u : 0x146262u),
                OnAccent: Color(message, "onAccent", dark ? 0x122b2au : 0xffffffu));
            if (_palette != palette)
            {
                _palette = palette;
                _panel.ApplyChatAppearance(palette.Dark, palette.Custom, palette.Accent, palette.OnAccent);
            }
            Place();
        }

        private void OnSizeChanged(object sender, SizeChangedEventArgs args) => Place();

        private void Place()
        {
            double w = _webView.ActualWidth, h = _webView.ActualHeight;
            if (_panel.Visibility != Visibility.Visible || _menuOpen || _width == 0 || w <= 0 || h <= 0)
            {
                _entrance.Stop();
                View.Visibility = Visibility.Collapsed;
                Reserve(0);
                return;
            }

            double bottom = Math.Clamp(h * (1 - _top) + Gap, 0, Math.Max(0, h - 100));
            View.Margin = new Thickness(w * _left, 0, Math.Max(0, w * (1 - _left - _width)), bottom);
            View.MaxHeight = Math.Max(0, h - bottom - Gap);
            if (View.Visibility != Visibility.Visible)
            {
                View.Visibility = Visibility.Visible;
                View.ChangeView(null, 0, null, true);
                if (new Windows.UI.ViewManagement.UISettings().AnimationsEnabled) _entrance.Begin();
            }
            Reserve(Math.Min(View.ActualHeight / h, 1));
        }

        private void Reserve(double fraction)
        {
            if (_reserved == fraction) return;
            _reserved = fraction;
            _reserveSpace(fraction);
        }

        public void Dispose()
        {
            _panel.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, _visibilityToken);
            _webView.SizeChanged -= OnSizeChanged;
            View.SizeChanged -= OnSizeChanged;
            _entrance.Stop();
            View.Content = null;
        }
    }
}
