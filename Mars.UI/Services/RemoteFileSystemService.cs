using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Mars.UI.Services;

public class RemoteFileSystemService : IDisposable
{
    private sealed class Connection
    {
        public ClientWebSocket Socket { get; } = new();
        public CancellationTokenSource Lifetime { get; } = new();
        public PendingRequest? Pending { get; set; }
    }

    private sealed class PendingRequest(string action) : IDisposable
    {
        public string Action { get; } = action;
        public TaskCompletionSource<JsonElement> Response { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public MemoryStream? Download { get; set; }
        public string? DownloadName { get; set; }
        public bool DownloadIsZip { get; set; }

        public void Dispose() => Download?.Dispose();
    }

    private Connection? _connection;
    private Uri? _uri;
    private readonly SemaphoreSlim _requestLock = new(1, 1);

    public bool IsConnected => _connection?.Socket.State == WebSocketState.Open;

    public async Task ConnectAsync(string ip, string port, string token)
    {
        Disconnect();
        var query = string.IsNullOrEmpty(token) ? "" : $"?token={Uri.EscapeDataString(token)}";
        _uri = new Uri($"ws://{ip}:{port}/ws/v1/explorer/stream{query}");
        await OpenConnectionAsync(CancellationToken.None);
    }

    private async Task<Connection> OpenConnectionAsync(CancellationToken ct)
    {
        var uri = _uri ?? throw new InvalidOperationException("Not connected");
        var connection = new Connection();
        _connection = connection;
        var lifetime = connection.Lifetime.Token;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime);
        try
        {
            await connection.Socket.ConnectAsync(uri, linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            _ = ReceiveLoopAsync(connection, lifetime);
            return connection;
        }
        catch
        {
            CloseConnection(connection);
            throw;
        }
    }

    public async Task<(string resolvedPath, List<FileItemInfo> items)> ListDirectoryAsync(string? path, bool showHidden = false)
    {
        var response = await SendAndWaitAsync("list_dir", new { path, show_hidden = showHidden });
        var items = new List<FileItemInfo>();
        
        string resolvedPath = response.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "";
        
        if (response.TryGetProperty("items", out var arr))
        {
            foreach (var item in arr.EnumerateArray())
            {
                items.Add(new FileItemInfo
                {
                    Name = item.GetProperty("name").GetString() ?? "",
                    Path = item.GetProperty("path").GetString() ?? "",
                    IsDirectory = GetBool(item.GetProperty("is_dir")),
                    Size = item.GetProperty("size").GetInt64(),
                    ModifiedDate = DateTimeOffset.FromUnixTimeSeconds((long)item.GetProperty("mtime").GetDouble()).LocalDateTime,
                    IsHidden = GetBool(item.GetProperty("hidden"))
                });
            }
        }
        
        return (resolvedPath, items);
    }

    public async Task DeleteAsync(List<string> paths)
    {
        await SendAndWaitAsync("delete", new { paths });
    }

    public async Task RenameAsync(string path, string newName)
    {
        await SendAndWaitAsync("rename", new { path, new_name = newName });
    }

    public async Task CreateDirectoryAsync(string path)
    {
        await SendAndWaitAsync("create_dir", new { path });
    }

    public async Task TransferLocalAsync(List<string> sources, string destFolder, string mode, bool overwrite = false)
    {
        await SendAndWaitAsync("transfer_local", new { sources, dest_folder = destFolder, mode, overwrite });
    }

    public async Task UploadAsync(string localPath, string remoteDest, bool overwrite, IProgress<double>? progress, CancellationToken ct)
    {
        string name = Path.GetFileName(localPath);
        bool isDir = Directory.Exists(localPath);
        progress?.Report(0);
        byte[] data;
        if (isDir)
        {
            data = await Task.Run(() =>
            {
                using var mem = new MemoryStream();
                using (var zip = new ZipArchive(mem, ZipArchiveMode.Create, true))
                    AddDirectoryToZip(zip, localPath, "", ct);
                return mem.ToArray();
            }, ct);
        }
        else
        {
            data = await File.ReadAllBytesAsync(localPath, ct);
        }

        await WithRequestAsync("upload_request", ct, async (socket, pending, requestToken) =>
        {
            await SendActionAsync(socket, pending.Action, new
            {
                dest_folder = remoteDest,
                name,
                is_zip = isDir,
                overwrite,
                total_size = data.Length
            }, requestToken);

            var firstReply = await Task.WhenAny((Task)pending.Ready.Task, pending.Response.Task)
                .WaitAsync(TimeSpan.FromSeconds(15), requestToken);
            await firstReply;

            const int chunkSize = 64 * 1024;
            int sent = 0;
            while (sent < data.Length)
            {
                if (pending.Response.Task.IsCompleted) await pending.Response.Task;
                int size = Math.Min(chunkSize, data.Length - sent);
                await socket.SendAsync(new ArraySegment<byte>(data, sent, size), WebSocketMessageType.Binary, true, requestToken);
                sent += size;
                progress?.Report((double)sent / data.Length * 100);
            }
            return await pending.Response.Task.WaitAsync(TimeSpan.FromSeconds(30), requestToken);
        });
    }

    public async Task DownloadAsync(string remotePath, string localDest, IProgress<double>? progress, CancellationToken ct)
    {
        var download = await WithRequestAsync("download_request", ct, async (socket, pending, requestToken) =>
        {
            await SendActionAsync(socket, pending.Action, new { path = remotePath }, requestToken);
            await pending.Response.Task.WaitAsync(requestToken);
            return (Data: pending.Download?.ToArray() ?? Array.Empty<byte>(), pending.DownloadIsZip, pending.DownloadName);
        });
        ct.ThrowIfCancellationRequested();

        if (download.DownloadIsZip)
        {
            var extractDir = File.Exists(localDest) ? Path.GetDirectoryName(localDest)! : localDest;
            await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                using var mem = new MemoryStream(download.Data);
                using var zip = new ZipArchive(mem, ZipArchiveMode.Read);
                zip.ExtractToDirectory(extractDir, true);
            }, ct);
        }
        else
        {
            string targetPath = Path.Combine(localDest, download.DownloadName ?? "download");
            await File.WriteAllBytesAsync(targetPath, download.Data, ct);
        }

        progress?.Report(100);
    }

    public void Disconnect()
    {
        _uri = null;
        if (_connection is { } connection) CloseConnection(connection);
    }

    private void CloseConnection(Connection connection)
    {
        if (!ReferenceEquals(_connection, connection)) return;
        _connection = null;
        connection.Lifetime.Cancel();
        connection.Socket.Dispose();
        connection.Lifetime.Dispose();
    }

    private static Task SendActionAsync(ClientWebSocket socket, string action, object payload, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { action, payload });
        return socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
    }

    private Task<JsonElement> SendAndWaitAsync(string action, object payload) =>
        WithRequestAsync(action, CancellationToken.None, async (socket, pending, ct) =>
        {
            await SendActionAsync(socket, action, payload, ct);
            return await pending.Response.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        });

    private async Task<TResult> WithRequestAsync<TResult>(string action, CancellationToken ct,
        Func<ClientWebSocket, PendingRequest, CancellationToken, Task<TResult>> request)
    {
        await _requestLock.WaitAsync(ct);
        try
        {
            var connection = IsConnected ? _connection! : await OpenConnectionAsync(ct);
            using var pending = new PendingRequest(action);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, connection.Lifetime.Token);
            connection.Pending = pending;
            try
            {
                return await request(connection.Socket, pending, linked.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or WebSocketException)
            {
                // Replies have no IDs. A late reply must not be consumed by the next request.
                CloseConnection(connection);
                throw;
            }
            finally
            {
                connection.Pending = null;
            }
        }
        finally
        {
            _requestLock.Release();
        }
    }

    private async Task ReceiveLoopAsync(Connection connection, CancellationToken ct)
    {
        var buffer = new byte[128 * 1024];
        using var text = new MemoryStream();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var result = await connection.Socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                if (result.MessageType == WebSocketMessageType.Close) break;

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    text.Write(buffer, 0, result.Count);
                    if (result.EndOfMessage)
                    {
                        using var doc = JsonDocument.Parse(text.GetBuffer().AsMemory(0, checked((int)text.Length)));
                        HandleReply(connection.Pending, doc.RootElement);
                        text.SetLength(0);
                    }
                }
                else
                {
                    connection.Pending?.Download?.Write(buffer, 0, result.Count);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            connection.Pending?.Response.TrySetException(ex);
        }
        finally
        {
            if (!ct.IsCancellationRequested)
                connection.Pending?.Response.TrySetException(new IOException("The remote file connection closed."));
            CloseConnection(connection);
        }
    }

    private static void HandleReply(PendingRequest? pending, JsonElement root)
    {
        if (pending == null) return;
        var status = root.GetProperty("status").GetString();
        switch (status)
        {
            case "error":
                var message = root.TryGetProperty("message", out var error) ? error.GetString() : null;
                pending.Response.TrySetException(new InvalidOperationException(message ?? "Remote file request failed."));
                break;
            case "exists":
                var name = root.TryGetProperty("name", out var value) ? value.GetString() : null;
                pending.Response.TrySetException(new FileExistsException(name ?? ""));
                break;
            case "ready_for_bytes" when pending.Action == "upload_request":
                pending.Ready.TrySetResult(true);
                break;
            case "incoming_binary" when pending.Action == "download_request":
                pending.DownloadName = root.TryGetProperty("name", out var fileName) ? fileName.GetString() : null;
                pending.DownloadIsZip = root.TryGetProperty("is_zip", out var isZip) && GetBool(isZip);
                pending.Download?.Dispose();
                pending.Download = new MemoryStream();
                break;
            case "ok":
                var action = root.TryGetProperty("action", out var replyAction) ? replyAction.GetString() : null;
                if ((pending.Action != "upload_request" || action == "upload_success") &&
                    (pending.Action != "download_request" || action == "download_complete"))
                    pending.Response.TrySetResult(root.Clone());
                break;
        }
    }

    private void AddDirectoryToZip(ZipArchive zip, string sourceDir, string entryPrefix, CancellationToken ct)
    {
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            string entryName = string.IsNullOrEmpty(entryPrefix) 
                ? System.IO.Path.GetFileName(file) 
                : $"{entryPrefix}/{System.IO.Path.GetFileName(file)}";
            zip.CreateEntryFromFile(file, entryName);
        }
        foreach (var dir in Directory.GetDirectories(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            string dirName = System.IO.Path.GetFileName(dir);
            string prefix = string.IsNullOrEmpty(entryPrefix) ? dirName : $"{entryPrefix}/{dirName}";
            AddDirectoryToZip(zip, dir, prefix, ct);
        }
    }

    public void Dispose() => Disconnect();

    private static bool GetBool(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.True) return true;
        if (el.ValueKind == JsonValueKind.False) return false;
        if (el.ValueKind == JsonValueKind.Number) return el.GetDouble() != 0;
        if (el.ValueKind == JsonValueKind.String)
        {
            var s = el.GetString()?.ToLower();
            return s == "true" || s == "1" || s == "yes" || s == "on";
        }
        return false;
    }
}

public class FileExistsException : Exception
{
    public FileExistsException(string fileName) : base(fileName) { }
}
