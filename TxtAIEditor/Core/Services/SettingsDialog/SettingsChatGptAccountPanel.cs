using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TxtAIEditor.Core.Services.LLM;

namespace TxtAIEditor.Core.Services
{
    internal sealed class SettingsChatGptAccountPanel : UserControl
    {
        private readonly Func<string, string, string> _getString;
        private readonly OpenAIChatGptSession _session = OpenAIChatGptSession.Shared;
        private readonly ComboBox _accounts = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
        private readonly TextBlock _status;
        private readonly Button _connect;
        private readonly Button _useSaved = new();
        private readonly Button _signOut;
        private CancellationTokenSource? _operation;

        public SettingsChatGptAccountPanel(Func<string, string, string> getString, Func<Task> onChanged)
        {
            _getString = getString;
            _status = SettingsDialogUi.CreateMutedTextBlock(getString("ChatGptOAuthDisconnected", "No ChatGPT account is connected."));
            _connect = new Button { Content = getString("ChatGptOAuthContinue", "Continue with ChatGPT") };
            _signOut = new Button { Content = getString("ChatGptOAuthSignOut", "Sign out") };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            buttons.Children.Add(_useSaved);
            buttons.Children.Add(_signOut);
            var content = new StackPanel { Spacing = 6 };
            content.Children.Add(_status);
            content.Children.Add(_accounts);
            content.Children.Add(buttons);
            content.Children.Add(_connect);
            content.Children.Add(CreateUsageLink(getString));
            Content = content;

            AutomationProperties.SetName(_accounts, getString("ChatGptOAuthAccount", "ChatGPT account"));
            _accounts.SelectionChanged += (_, _) => UpdateButtons();
            _connect.Click += async (_, _) =>
            {
                if (_operation != null) _operation.Cancel();
                else await RunAsync(token => _session.SignInAsync(null, false, token), onChanged, usesBrowser: true);
            };
            _useSaved.Click += async (_, _) =>
            {
                if (SelectedAccount is not { } account) return;
                bool useSession = account.IsSignedIn && account.HasPlanPermission && account.ClientId != ActiveClientId;
                await RunAsync(token => useSession
                    ? _session.UseAccountAsync(account.ClientId, token)
                    : _session.SignInAsync(account.ClientId, account.IsSignedIn && !account.HasPlanPermission, token),
                    onChanged, usesBrowser: !useSession);
            };
            _signOut.Click += async (_, _) =>
            {
                if (SelectedAccount is not { } account) return;
                bool revoked = false;
                await RunAsync(async token => revoked = await _session.SignOutAsync(account.ClientId, token), async () =>
                {
                    if (!revoked) _status.Text = getString("ChatGptOAuthRevokeUnconfirmed",
                        "Signed out on this device. Manage usage in ChatGPT to disconnect the app there.");
                    await onChanged();
                });
            };
            Unloaded += (_, _) => _operation?.Cancel();
            UpdateButtons();
        }

        private ChatGptAccount? SelectedAccount => (_accounts.SelectedItem as ComboBoxItem)?.Tag as ChatGptAccount;
        private string? ActiveClientId { get; set; }
        public bool CanUsePlan { get; private set; }

        public async Task UpdateAsync()
        {
            try
            {
                var accounts = await _session.GetAccountsAsync();
                var active = accounts.Saved.FirstOrDefault(account => account.ClientId == accounts.ActiveClientId);
                ActiveClientId = active?.ClientId;
                CanUsePlan = active is { IsSignedIn: true, HasPlanPermission: true };
                string? selectedId = ActiveClientId ?? SelectedAccount?.ClientId;
                _accounts.Items.Clear();
                foreach (var account in accounts.Saved)
                {
                    var item = new ComboBoxItem { Content = account.Label, Tag = account };
                    _accounts.Items.Add(item);
                    if (account.ClientId == selectedId) _accounts.SelectedItem = item;
                }
                if (_accounts.SelectedIndex < 0 && _accounts.Items.Count > 0) _accounts.SelectedIndex = 0;

                _status.Text = active is not { IsSignedIn: true }
                    ? _getString("ChatGptOAuthDisconnected", "No ChatGPT account is connected.")
                    : string.Format(CanUsePlan
                        ? _getString("ChatGptOAuthConnected", "Using ChatGPT plan · {0}")
                        : _getString("ChatGptOAuthConnectedWithoutPlan", "ChatGPT plan usage is disabled · {0}"), active.Label);
            }
            catch (Exception)
            {
                CanUsePlan = false;
                _status.Text = _getString("ChatGptOAuthReadFailed", "Could not read the saved ChatGPT connection.");
            }
            UpdateButtons();
        }

        public static HyperlinkButton CreateUsageLink(Func<string, string, string> getString) => new()
        {
            Content = getString("ChatGptOAuthManageUsage", "Manage ChatGPT usage"),
            NavigateUri = new Uri(OpenAIChatGptOAuth.UsageUrl)
        };

        public void ShowModelError(string error) => _status.Text = string.Format(
            _getString("SettingsLlmLoadModelsFailedFormat", "Could not load {0} models · {1}"), OpenAIChatGptOAuth.ProviderName, error);

        private async Task RunAsync(Func<CancellationToken, Task> action, Func<Task> onChanged, bool usesBrowser = false)
        {
            if (_operation != null) return;
            using var operation = new CancellationTokenSource();
            _operation = operation;
            _connect.IsEnabled = usesBrowser;
            if (usesBrowser)
            {
                _connect.Content = _getString("ChatGptOAuthCancel", "Cancel sign-in");
                _status.Text = _getString("ChatGptOAuthWaiting", "Finish signing in through your browser.");
            }
            UpdateButtons();
            try
            {
                await action(operation.Token);
                await UpdateAsync();
                await onChanged();
            }
            catch (OperationCanceledException) when (operation.IsCancellationRequested)
            {
                await UpdateAsync();
            }
            catch (Exception ex)
            {
                _status.Text = string.Format(_getString("ChatGptOAuthActionFailed", "ChatGPT connection error · {0}"), ex.Message);
            }
            finally
            {
                _operation = null;
                _connect.IsEnabled = true;
                _connect.Content = _getString("ChatGptOAuthContinue", "Continue with ChatGPT");
                UpdateButtons();
            }
        }

        private void UpdateButtons()
        {
            var selected = SelectedAccount;
            _accounts.Visibility = _accounts.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            _accounts.IsEnabled = _operation == null;
            _useSaved.Visibility = selected != null ? Visibility.Visible : Visibility.Collapsed;
            _useSaved.IsEnabled = _operation == null;
            _useSaved.Content = selected switch
            {
                { IsSignedIn: true, HasPlanPermission: false } => _getString("ChatGptOAuthEnablePlan", "Enable ChatGPT plan usage"),
                { IsSignedIn: true, HasPlanPermission: true } when selected.ClientId != ActiveClientId => _getString("ChatGptOAuthUseAccount", "Use account"),
                _ => _getString("ChatGptOAuthSignInAgain", "Sign in again")
            };
            _signOut.Visibility = selected?.IsSignedIn == true ? Visibility.Visible : Visibility.Collapsed;
            _signOut.IsEnabled = _operation == null;
        }
    }
}
