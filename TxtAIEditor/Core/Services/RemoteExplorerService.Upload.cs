using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using FluentFTP;
using Renci.SshNet;
using TxtAIEditor.Core.Models;

namespace TxtAIEditor.Core.Services
{
    internal sealed class RemoteFileConflictException() : IOException(
        LocalizedServiceMessages.Get("RemoteSaveConflict", "The remote file changed or was deleted. Your changes were not uploaded."));

    public sealed partial class RemoteExplorerService
    {
        private sealed record Revision(byte[] Hash, string? ETag);
        private readonly ConcurrentDictionary<(string Local, Guid Server, string Path), Revision> _revisions = new();

        private static (string, Guid, string) RevisionKey(string localPath, RemoteConnectionSettings connection, string path) =>
            (Path.GetFullPath(localPath).ToUpperInvariant(), connection.Profile.Id, path);

        internal bool HasRevision(string localPath, RemoteConnectionSettings connection, string path) =>
            connection.Profile.ServerType == RemoteServerType.Wsl ||
            _revisions.ContainsKey(RevisionKey(localPath, connection, path));

        private async Task UploadStagedAsync(RemoteConnectionSettings connection,
            string localPath, string path, IProgress<double>? progress, CancellationToken token)
        {
            // Hold the same file open through upload and hashing. A fresh explorer
            // upload has no prior revision, unlike a save from an editor cache.
            await using FileStream input = File.OpenRead(localPath);
            var key = RevisionKey(localPath, connection, path);
            _revisions.TryGetValue(key, out Revision? previous);

            byte[] hash = await SHA256.HashDataAsync(input, token);
            input.Position = 0;
            string temp = CombineRemotePath(GetParentPath(path), $"._{Guid.NewGuid():N}.tmp");
            string? etag = null;
            switch (connection.Profile.ServerType)
            {
                case RemoteServerType.Ssh:
                    await UploadScpAsync(connection, input, path, temp, previous, hash, progress, token);
                    break;
                case RemoteServerType.Sftp:
                    await RunSftpAsync(connection, client =>
                        UploadSftp(client, input, path, temp, previous, progress, token), token);
                    break;
                case RemoteServerType.Ftps:
                    await RunFtpsAsync(connection, client =>
                        UploadFtps(client, input, path, temp, previous, progress, token), token);
                    break;
                case RemoteServerType.WebDav:
                    using (HttpClient client = CreateWebDavClient(connection))
                    {
                        etag = await UploadWebDavAsync(client, BuildWebDavUri(connection, path), input, previous, progress, token);
                    }
                    break;
                default:
                    throw new NotSupportedException();
            }

            _revisions[key] = new(hash, etag);
        }

        private static void UploadSftp(SftpClient client, FileStream input, string path, string temp,
            Revision? previous, IProgress<double>? progress, CancellationToken token)
        {
            bool staged = false;
            try
            {
                using (Stream output = client.Open(temp, FileMode.CreateNew, FileAccess.Write))
                {
                    staged = true;
                    client.ChangePermissions(temp, 600);
                    byte[] buffer = new byte[81920];
                    int read;
                    while ((read = input.Read(buffer)) != 0)
                    {
                        token.ThrowIfCancellationRequested();
                        output.Write(buffer, 0, read);
                        progress?.Report(input.Position * 100d / input.Length);
                    }
                }

                if (client.GetAttributes(temp).Size != input.Length) throw new EndOfStreamException();
                bool exists = client.Exists(path);
                if (previous != null && !exists) throw new RemoteFileConflictException();
                if (exists)
                {
                    var target = client.Get(path);
                    if (target.IsSymbolicLink || !target.IsRegularFile) throw new RemoteFileConflictException();
                    var before = target.Attributes;
                    if (previous != null)
                    {
                        using Stream current = client.OpenRead(path);
                        if (!previous.Hash.AsSpan().SequenceEqual(SHA256.HashData(current)))
                            throw new RemoteFileConflictException();
                    }
                    var mode = client.GetAttributes(temp);
                    mode.OwnerCanRead = before.OwnerCanRead;
                    mode.OwnerCanWrite = before.OwnerCanWrite;
                    mode.OwnerCanExecute = before.OwnerCanExecute;
                    mode.GroupCanRead = before.GroupCanRead;
                    mode.GroupCanWrite = before.GroupCanWrite;
                    mode.GroupCanExecute = before.GroupCanExecute;
                    mode.OthersCanRead = before.OthersCanRead;
                    mode.OthersCanWrite = before.OthersCanWrite;
                    mode.OthersCanExecute = before.OthersCanExecute;
                    client.SetAttributes(temp, mode);
                    var latest = client.GetAttributes(path);
                    if (latest.Size != before.Size || latest.LastWriteTimeUtc != before.LastWriteTimeUtc)
                        throw new RemoteFileConflictException();
                }
                token.ThrowIfCancellationRequested();
                // Never emulate overwrite by deleting the original on servers without posix-rename.
                client.RenameFile(temp, path, isPosix: exists);
                staged = false;
            }
            finally
            {
                if (staged) TryCleanUp(() => client.DeleteFile(temp));
            }
        }

        private static void UploadFtps(FtpClient client, FileStream input, string path, string temp,
            Revision? previous, IProgress<double>? progress, CancellationToken token)
        {
            bool staged = true;
            try
            {
                FtpStatus status = client.UploadStream(input, temp, FtpRemoteExists.Skip, false,
                    value => progress?.Report(value.Progress));
                if (status != FtpStatus.Success)
                {
                    staged = status != FtpStatus.Skipped;
                    throw new IOException($"FTPS upload failed: {status}");
                }
                long size = client.GetFileSize(temp);
                if (size >= 0 && size != input.Length) throw new EndOfStreamException();
                token.ThrowIfCancellationRequested();
                if (previous != null)
                {
                    if (!client.FileExists(path)) throw new RemoteFileConflictException();
                    using var sha = SHA256.Create();
                    using var sink = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write);
                    if (!client.DownloadStream(sink, path)) throw new IOException("FTPS download failed.");
                    sink.FlushFinalBlock();
                    if (!previous.Hash.AsSpan().SequenceEqual(sha.Hash)) throw new RemoteFileConflictException();
                }
                token.ThrowIfCancellationRequested();
                // RNFR/RNTO can fail when overwrite is unsupported. Preserve the original.
                client.Rename(temp, path);
                staged = false;
            }
            finally
            {
                if (staged) TryCleanUp(() => client.DeleteFile(temp));
            }
        }

        private async Task UploadScpAsync(RemoteConnectionSettings connection, FileStream input,
            string path, string temp, Revision? previous, byte[] hash, IProgress<double>? progress, CancellationToken token)
        {
            string target = QuoteShellArgument(NormalizeRemotePath(path));
            string directory = QuoteShellArgument(temp);
            string file = QuoteShellArgument(temp + "/data");
            await Task.Run(() =>
            {
                using SshClient shell = HostKeys.Connect(() => CreateSshClient(connection), token);
                using ScpClient scp = HostKeys.Connect(() => CreateScpClient(connection), token);
                scp.Uploading += (_, e) =>
                {
                    if (e.Size > 0) progress?.Report(e.Uploaded * 100d / e.Size);
                };
                using var create = shell.RunCommand($"mkdir -m 700 -- {directory}");
                if (create.ExitStatus != 0) throw new IOException(create.Error);
                try
                {
                    token.ThrowIfCancellationRequested();
                    scp.Upload(input, temp + "/data");
                    string check = previous == null ? string.Empty :
                        $"[ \"$(sha256sum < {target})\" = '{Convert.ToHexStringLower(previous.Hash)}  -' ] || exit 73; ";
                    token.ThrowIfCancellationRequested();
                    using var commit = shell.RunCommand(
                        $"[ \"$(sha256sum < {file})\" = '{Convert.ToHexStringLower(hash)}  -' ] || exit 74; " +
                        $"[ ! -L {target} ] || exit 73; " +
                        $"if [ -e {target} ]; then [ -f {target} ] && chmod --reference={target} -- {file} || exit 74; fi; " +
                        check + $"mv -fT -- {file} {target}");
                    if (commit.ExitStatus == 73) throw new RemoteFileConflictException();
                    if (commit.ExitStatus != 0) throw new IOException($"SSH upload failed ({commit.ExitStatus}). {commit.Error}");
                }
                finally
                {
                    TryCleanUp(() => shell.RunCommand($"rm -f -- {file}; rmdir -- {directory}").Dispose());
                }
            }, token);
        }

        private static string? StrongETag(HttpResponseMessage response) =>
            response.Headers.ETag is { IsWeak: false } tag ? tag.ToString() : null;

        private static async Task<string?> UploadWebDavAsync(HttpClient client, Uri uri, FileStream input,
            Revision? previous, IProgress<double>? progress, CancellationToken token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, uri);
            string? etag = previous?.ETag;
            if (previous != null && etag == null)
            {
                using var current = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token);
                if (current.StatusCode == HttpStatusCode.NotFound) throw new RemoteFileConflictException();
                current.EnsureSuccessStatusCode();
                await using Stream contents = await current.Content.ReadAsStreamAsync(token);
                byte[] hash = await SHA256.HashDataAsync(contents, token);
                if (!hash.AsSpan().SequenceEqual(previous.Hash)) throw new RemoteFileConflictException();
                etag = StrongETag(current);
                if (etag == null)
                {
                    if (current.Content.Headers.LastModified is { } modified)
                        request.Headers.IfUnmodifiedSince = modified;
                    else
                        request.Headers.IfMatch.Add(EntityTagHeaderValue.Any);
                }
            }
            if (etag != null) request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
            request.Content = new ProgressHttpContent(input, progress);
            using HttpResponseMessage response = await client.SendAsync(request, token);
            if (response.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict)
                throw new RemoteFileConflictException();
            response.EnsureSuccessStatusCode();
            return StrongETag(response);
        }

        private static void TryCleanUp(Action cleanup)
        {
            try { cleanup(); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
        }
    }
}
