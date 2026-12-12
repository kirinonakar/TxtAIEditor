using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;

namespace TxtAIEditor.Core.Services
{
    internal sealed record SshHostKeyChallenge(string Endpoint, string Algorithm, string Fingerprint, string? Previous);

    internal sealed class SshHostKeyStore(string directory)
    {
        private static readonly SemaphoreSlim ApprovalGate = new(1, 1);
        internal Func<SshHostKeyChallenge, CancellationToken, Task<bool>>? ConfirmAsync { get; set; }

        // Called on a transfer worker. Reject the initial handshake before prompting so
        // neither credentials nor the SSH handshake timeout are involved in the dialog.
        internal T Connect<T>(Func<T> create, CancellationToken token) where T : BaseClient
        {
            string? approved = null;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                T client = create();
                SshHostKeyChallenge? challenge = null;
                try
                {
                    string endpoint = $"[{client.ConnectionInfo.Host.ToLowerInvariant()}]:{client.ConnectionInfo.Port}";
                    string? pinned = Read(endpoint);
                    client.HostKeyReceived += (_, args) =>
                    {
                        args.CanTrust = false;
                        string fingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData(args.HostKey)).TrimEnd('=');
                        if (!token.IsCancellationRequested && fingerprint == pinned &&
                            (approved == null || fingerprint == approved))
                        {
                            args.CanTrust = true;
                        }
                        else
                        {
                            challenge = new(endpoint, args.HostKeyName, fingerprint, pinned);
                        }
                    };
                    client.Connect();
                    return client;
                }
                catch
                {
                    client.Dispose();
                    token.ThrowIfCancellationRequested();
                    if (challenge == null || approved != null)
                    {
                        throw;
                    }
                    if (!ApproveAsync(challenge, token).GetAwaiter().GetResult())
                    {
                        throw new OperationCanceledException(token);
                    }
                    approved = challenge.Fingerprint;
                }
            }
        }

        private string KeyPath(string endpoint) =>
            Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint))) + ".sha256");

        internal string? Read(string endpoint)
        {
            try { return File.ReadAllText(KeyPath(endpoint)); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        internal async Task<bool> ApproveAsync(SshHostKeyChallenge challenge, CancellationToken token)
        {
            await ApprovalGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                string? current = Read(challenge.Endpoint);
                if (current == challenge.Fingerprint) return true;
                if (current != challenge.Previous || ConfirmAsync is not { } confirm ||
                    !await confirm(challenge, token).ConfigureAwait(false)) return false;

                token.ThrowIfCancellationRequested();
                Directory.CreateDirectory(directory);
                string path = KeyPath(challenge.Endpoint);
                using var gate = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write,
                    FileShare.None, 1, FileOptions.DeleteOnClose);
                if (Read(challenge.Endpoint) != current) return false;

                string temp = path + "." + Guid.NewGuid().ToString("N");
                try
                {
                    File.WriteAllText(temp, challenge.Fingerprint);
                    token.ThrowIfCancellationRequested();
                    File.Move(temp, path, overwrite: true);
                    return true;
                }
                finally
                {
                    File.Delete(temp);
                }
            }
            finally
            {
                ApprovalGate.Release();
            }
        }
    }
}
