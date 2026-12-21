using System;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TxtAIEditor.Core.Services.LLM;

namespace TxtAIEditor.Controls
{
    internal sealed class AgentPaneVoiceController : IDisposable
    {
        private const int VoiceLiveSilenceMs = 1000;

        private readonly TextBox _prompt;
        private readonly Button _button;
        private readonly Border _outline;
        private readonly TextBlock _status;
        private readonly DispatcherQueue _dispatcher;
        private readonly DispatcherQueueTimer _silenceTimer;
        private readonly Action _requestRun;
        private Func<string, string, string> _getString = (_, fallback) => fallback;
        private GeminiLiveTranscription? _voice;
        private int _utteranceStart;
        private int _utteranceEnd;
        private bool _finishing;
        private bool _isEnabled = true;

        public AgentPaneVoiceController(TextBox prompt, Button button, Border outline, TextBlock status, Action requestRun)
        {
            _prompt = prompt;
            _button = button;
            _outline = outline;
            _status = status;
            _requestRun = requestRun;
            _dispatcher = prompt.DispatcherQueue;
            _silenceTimer = _dispatcher.CreateTimer();
            _silenceTimer.Interval = TimeSpan.FromMilliseconds(VoiceLiveSilenceMs);
            _silenceTimer.IsRepeating = false;
            _silenceTimer.Tick += (_, _) => SubmitLivePrompt();
            _button.Click += OnButtonClick;
        }

        public Func<Task<string>>? GetApiKey { get; set; }

        public bool VoiceLive { get; set; }

        public void Localize(Func<string, string, string> getString)
        {
            _getString = getString;
            UpdateButtonState();
        }

        public void SetEnabled(bool isEnabled)
        {
            _isEnabled = isEnabled;
            if (!isEnabled)
            {
                Cancel();
                return;
            }

            UpdateButtonState();
        }

        public void OnPromptSubmitted()
        {
            if (_voice == null)
            {
                return;
            }

            if (!VoiceLive || _finishing)
            {
                Cancel();
                return;
            }

            // Voice Input Live keeps the microphone open so the next utterance becomes the next prompt.
            _utteranceStart = _utteranceEnd = 0;
            _silenceTimer.Stop();
        }

        public void Cancel()
        {
            _voice?.Cancel();
            _voice = null;
            _finishing = false;
            _silenceTimer.Stop();
            ShowStatus(string.Empty, false);
            UpdateButtonState();
        }

        public void Dispose()
        {
            _button.Click -= OnButtonClick;
            Cancel();
        }

        private void OnButtonClick(object sender, RoutedEventArgs e)
        {
            if (!_isEnabled)
            {
                return;
            }

            if (_voice is { } voice)
            {
                _finishing = true;
                ShowStatus(_getString("AgentChatVoiceFinishing", "음성 입력 마무리 중…"), false);
                voice.Stop();
                _prompt.Focus(FocusState.Programmatic);
                UpdateButtonState();
                return;
            }

            string current = _prompt.Text ?? string.Empty;
            _utteranceStart = Math.Clamp(_prompt.SelectionStart, 0, current.Length);
            _utteranceEnd = Math.Clamp(_utteranceStart + _prompt.SelectionLength, _utteranceStart, current.Length);
            _finishing = false;
            _ = StartVoiceAsync();
        }

        private async Task StartVoiceAsync()
        {
            Cancel();
            using var voice = new GeminiLiveTranscription();
            _voice = voice;
            ShowStatus(_getString("AgentChatVoiceConnecting", "Gemini에 연결 중…"), false);
            UpdateButtonState();
            string? error = null;

            void Report(string kind, string? text = null, bool final = false) =>
                _dispatcher.TryEnqueue(() =>
                {
                    if (_voice != voice)
                    {
                        return;
                    }

                    if (kind == "listening")
                    {
                        ShowListening();
                    }
                    else if (text != null)
                    {
                        ApplyTranscript(text, final);
                    }
                });

            try
            {
                string key = GetApiKey == null ? string.Empty : await GetApiKey();
                if (_voice != voice)
                {
                    return;
                }

                if (string.IsNullOrWhiteSpace(key))
                {
                    error = _getString("AgentChatVoiceMissingKey", "설정에서 Google 제공업체의 API 키를 저장하세요.");
                    return;
                }

                await Task.Run(() => voice.RunAsync(key.Trim(), () => Report("listening"),
                    (text, final) => Report("text", text, final)));
            }
            catch (Exception ex)
            {
                // Keep credentials, service payloads and microphone data out of logs.
                error = ex is NAudio.MmException or UnauthorizedAccessException
                    ? _getString("AgentChatVoiceMicrophoneError", "기본 마이크와 Windows 마이크 접근 권한을 확인하세요.")
                    : _getString("AgentChatVoiceError", "음성 인식에 실패했습니다. Google API 키와 네트워크 연결을 확인하세요.");
            }
            finally
            {
                if (_voice == voice)
                {
                    _voice = null;
                    _finishing = false;
                    _silenceTimer.Stop();
                    ShowStatus(error ?? string.Empty, false);
                    UpdateButtonState();
                }
            }
        }

        private void ShowListening()
        {
            if (_voice == null || _finishing)
            {
                return;
            }

            string label = VoiceLive
                ? _getString("AgentChatVoiceListeningLive", "듣고 있습니다. 1초 무음이면 자동 전송됩니다. 마이크를 누르면 종료됩니다.")
                : _getString("AgentChatVoiceListening", "듣고 있습니다. 마이크를 다시 누르면 종료됩니다.");
            ShowStatus(label, true);
        }

        private void ApplyTranscript(string text, bool final)
        {
            string current = _prompt.Text ?? string.Empty;
            int start = Math.Clamp(_utteranceStart, 0, current.Length);
            int end = Math.Clamp(_utteranceEnd, start, current.Length);
            _utteranceStart = start;
            _utteranceEnd = end;

            // Partial hypotheses replace only the current utterance. Preserve text on either side.
            string prefix = current[..start];
            string suffix = current[end..];
            string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
            bool needsSpace = prefix.Length > 0 && !char.IsWhiteSpace(prefix[^1]) &&
                normalized.Length > 0 && char.IsLetterOrDigit(normalized[0]) && !IsNoSpaceScript(prefix[^1]);
            string insertion = (needsSpace ? " " : string.Empty) + normalized;
            string updated = prefix + insertion + suffix;
            if (!string.Equals(current, updated, StringComparison.Ordinal))
            {
                _prompt.Text = updated;
            }

            _utteranceEnd = start + insertion.Length;
            if (final)
            {
                _utteranceStart = _utteranceEnd;
            }

            _prompt.SelectionStart = _utteranceEnd;
            _prompt.SelectionLength = 0;
            ScheduleLiveSubmit();
        }

        private static bool IsNoSpaceScript(char value) =>
            value is >= '\u3040' and <= '\u30FF' ||
            value is >= '\u3400' and <= '\u4DBF' ||
            value is >= '\u4E00' and <= '\u9FFF' ||
            value is >= '\uF900' and <= '\uFAFF';

        // Restart the silence window on every transcript so a pause ends the utterance.
        private void ScheduleLiveSubmit()
        {
            _silenceTimer.Stop();
            if (!VoiceLive || _voice == null || _finishing)
            {
                return;
            }

            _silenceTimer.Start();
        }

        private void SubmitLivePrompt()
        {
            if (!VoiceLive || _voice == null || _finishing)
            {
                return;
            }

            if (_prompt.IsReadOnly || string.IsNullOrWhiteSpace(_prompt.Text))
            {
                return;
            }

            _requestRun();
            if (string.IsNullOrEmpty(_prompt.Text))
            {
                _utteranceStart = _utteranceEnd = 0;
            }
        }

        private void ShowStatus(string text, bool listening)
        {
            if (!string.Equals(_status.Text, text, StringComparison.Ordinal))
            {
                _status.Text = text;
            }

            Visibility visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
            if (_status.Visibility != visibility)
            {
                _status.Visibility = visibility;
            }
        }

        private void UpdateButtonState()
        {
            _button.IsEnabled = _isEnabled && !_finishing;
            string label = _voice != null
                ? _getString("AgentChatVoiceStop", "음성 입력 중지")
                : _getString("AgentChatVoiceStart", "음성 입력 시작 (Gemini Transcribe Live 1)");
            ToolTipService.SetToolTip(_button, label);
            AutomationProperties.SetName(_button, label);
            if (_outline != null)
            {
                Visibility outlineVisibility = _voice != null ? Visibility.Visible : Visibility.Collapsed;
                if (_outline.Visibility != outlineVisibility)
                {
                    _outline.Visibility = outlineVisibility;
                }
            }
        }
    }
}
