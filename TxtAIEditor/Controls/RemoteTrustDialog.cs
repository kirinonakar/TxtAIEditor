using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TxtAIEditor.Core.Services;

namespace TxtAIEditor.Controls
{
    internal static class RemoteTrustDialog
    {
        private static readonly SemaphoreSlim Gate = new(1, 1);

        internal static Task<bool> ConfirmSshAsync(FrameworkElement owner, Func<string, string, string> get,
            SshHostKeyChallenge challenge, CancellationToken token) =>
            ShowAsync(owner, get, "RemoteSshKeyTitle",
                challenge.Previous == null ? "RemoteSshFirstKey" : "RemoteSshChangedKey",
                "RemoteSshTrust", [challenge.Endpoint, challenge.Algorithm, challenge.Fingerprint, challenge.Previous], token);

        internal static async Task<bool> ShowAsync(FrameworkElement owner, Func<string, string, string> get,
            string title, string format, string accept, object?[] values, CancellationToken cancellationToken)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!owner.DispatcherQueue.TryEnqueue(async () =>
            {
                try
                {
                    await Gate.WaitAsync(cancellationToken);
                    try
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var dialog = new ContentDialog
                        {
                            XamlRoot = owner.XamlRoot,
                            RequestedTheme = owner.ActualTheme,
                            Title = get(title, string.Empty),
                            Content = new TextBlock
                            {
                                Text = string.Format(get(format, string.Empty), values),
                                IsTextSelectionEnabled = true,
                                TextWrapping = TextWrapping.Wrap
                            },
                            PrimaryButtonText = get(accept, string.Empty),
                            CloseButtonText = get("CommonCancel", string.Empty),
                            DefaultButton = ContentDialogButton.Close
                        };
                        using var registration = cancellationToken.Register(() =>
                            owner.DispatcherQueue.TryEnqueue(() => dialog.Hide()));
                        ContentDialogResult result = await dialog.ShowAsync();
                        cancellationToken.ThrowIfCancellationRequested();
                        completion.TrySetResult(result == ContentDialogResult.Primary);
                    }
                    finally
                    {
                        Gate.Release();
                    }
                }
                catch (OperationCanceledException)
                {
                    completion.TrySetCanceled(cancellationToken);
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
            }))
            {
                return false;
            }

            return await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
