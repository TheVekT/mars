using System;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Avalonia.Input.Platform;
using Avalonia.Threading;

namespace Mars.UI.Services;

public class RemoteControlService : IRemoteControlService
{
    private ClientWebSocket? _videoWs;
    private ClientWebSocket? _audioWs;
    private ClientWebSocket? _clipboardWs;
    private CancellationTokenSource? _cts;
    private ChannelWriter<byte[]>? _commandWriter;
    
    private VideoFrameDecoder? _decoder;
    private AudioPcmPlayer? _audioPlayer;

    private bool _isAudioEnabled;
    private volatile bool _isClipboardSyncEnabled;
    private volatile string _lastClipboardText = "";
    private string? _serverAddress;
    private string? _serverQuery;

    public bool IsConnected => _videoWs?.State == WebSocketState.Open;
    
    public event Action<byte[], int, int>? OnVideoFrame;

    public async Task ConnectAsync(string ip, string port, string token)
    {
        Disconnect();
        var cts = new CancellationTokenSource();
        _cts = cts;
        var ct = cts.Token;
        var address = _serverAddress = $"{ip}:{port}";
        var query = _serverQuery = string.IsNullOrEmpty(token) ? "" : $"?token={Uri.EscapeDataString(token)}";

        try
        {
            var decoder = _decoder = new VideoFrameDecoder();
            decoder.OnFrame += (data, w, h) =>
            {
                if (!ct.IsCancellationRequested) OnVideoFrame?.Invoke(data, w, h);
            };
            decoder.Start();

            var audio = _audioPlayer = new AudioPcmPlayer();
            audio.Start();
            audio.SetMuted(!_isAudioEnabled);

            var video = _videoWs = new ClientWebSocket();
            await video.ConnectAsync(new Uri($"ws://{address}/ws/v1/remote/stream{query}"), ct);
            ct.ThrowIfCancellationRequested();
            var commands = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(256)
            {
                SingleReader = true,
                FullMode = BoundedChannelFullMode.Wait
            });
            _commandWriter = commands.Writer;
            _ = SendCommandsAsync(video, commands, ct);
            _ = Task.Run(() => ReceiveVideoLoop(video, decoder, ct), ct);

            var audioSocket = _audioWs = new ClientWebSocket();
            await audioSocket.ConnectAsync(new Uri($"ws://{address}/ws/v1/remote/audio{query}"), ct);
            ct.ThrowIfCancellationRequested();
            _ = Task.Run(() => ReceiveAudioLoop(audioSocket, audio, ct), ct);
        }
        catch
        {
            if (ReferenceEquals(_cts, cts)) Disconnect();
            throw;
        }
    }

    private async Task ReceiveVideoLoop(ClientWebSocket ws, VideoFrameDecoder decoder, CancellationToken ct)
    {
        var buffer = new byte[65536];
        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                    break;
                
                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    decoder.Feed(buffer, 0, result.Count);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException) { }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(_videoWs, ws)) Disconnect();
                });
            }
        }
    }

    private async Task ReceiveAudioLoop(ClientWebSocket ws, AudioPcmPlayer audio, CancellationToken ct)
    {
        var buffer = new byte[4096];
        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                    break;
                
                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    audio.Feed(buffer, 0, result.Count);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { }
    }

    public void Disconnect()
    {
        var cts = _cts;
        _cts = null;
        cts?.Cancel();
        _commandWriter?.TryComplete();
        _commandWriter = null;
        _videoWs?.Dispose();
        _audioWs?.Dispose();
        _clipboardWs?.Dispose();
        _videoWs = _audioWs = _clipboardWs = null;
        _serverAddress = _serverQuery = null;
        _lastClipboardText = "";
        cts?.Dispose();

        var decoder = _decoder;
        var audio = _audioPlayer;
        _decoder = null;
        _audioPlayer = null;
        if (decoder != null || audio != null)
        {
            _ = Task.Run(() =>
            {
                decoder?.Dispose();
                audio?.Dispose();
            });
        }
    }

    public void SendCommand(object command)
    {
        if (IsConnected && _commandWriter is { } writer &&
            !writer.TryWrite(JsonSerializer.SerializeToUtf8Bytes(command)))
        {
            // Closing the session is safer than delivering an incomplete sequence of input events.
            Disconnect();
        }
    }

    private async Task SendCommandsAsync(ClientWebSocket socket, Channel<byte[]> commands, CancellationToken ct)
    {
        try
        {
            await foreach (var command in commands.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                await socket.SendAsync(new ArraySegment<byte>(command), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException) { }
        finally
        {
            commands.Writer.TryComplete();
            if (!ct.IsCancellationRequested)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(_videoWs, socket)) Disconnect();
                });
            }
        }
    }

    public void SetQuality(string mode) => SendCommand(new { action = "set_quality", mode });
    public void ToggleCursor(bool state) => SendCommand(new { action = "toggle_cursor", state });
    
    public void SetAudioStream(bool state)
    {
        _isAudioEnabled = state;
        _audioPlayer?.SetMuted(!state);
    }

    public void SetClipboardSync(bool enabled)
    {
        _isClipboardSyncEnabled = enabled;
        if (!enabled)
        {
            _clipboardWs?.Dispose();
            _clipboardWs = null;
            return;
        }

        if (_clipboardWs == null && _serverAddress != null && _cts is { } cts)
        {
            var socket = new ClientWebSocket();
            _clipboardWs = socket;
            _ = RunClipboardAsync(socket, $"ws://{_serverAddress}/ws/v1/clipboard/stream{_serverQuery}", cts.Token);
        }
    }

    private async Task RunClipboardAsync(ClientWebSocket socket, string uri, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await socket.ConnectAsync(new Uri(uri), lifetime.Token);
            lifetime.Token.ThrowIfCancellationRequested();
            var receive = ClipboardReceiveLoop(socket, lifetime.Token);
            var send = ClipboardSendLoop(socket, lifetime.Token);
            await Task.WhenAny(receive, send);
            lifetime.Cancel();
            await Task.WhenAll(receive, send);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException) { }
        catch (Exception ex) { Console.Error.WriteLine($"[Clipboard] Synchronization stopped: {ex.GetType().Name}"); }
        finally
        {
            if (ReferenceEquals(_clipboardWs, socket)) _clipboardWs = null;
            socket.Dispose();
        }
    }

    private Task ClipboardReceiveLoop(ClientWebSocket ws, CancellationToken ct) =>
        ReceiveClipboardUpdatesAsync(ws, async newText =>
        {
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (ct.IsCancellationRequested || !ReferenceEquals(_clipboardWs, ws)) return;
                _lastClipboardText = newText;
                var clipboard = Avalonia.Application.Current?.ApplicationLifetime is
                    Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop
                    ? desktop.MainWindow?.Clipboard : null;
                if (clipboard != null)
                    await clipboard.SetTextAsync(newText);
            });
        }, ct);

    internal static async Task ReceiveClipboardUpdatesAsync(WebSocket socket, Func<string, Task> apply, CancellationToken ct)
    {
        const int maxMessageBytes = 1024 * 1024;
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        bool oversized = false;

        while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            var result = await socket.ReceiveAsync(buffer.AsMemory(), ct);
            if (result.MessageType == WebSocketMessageType.Close) return;

            if (result.MessageType == WebSocketMessageType.Text && !oversized)
            {
                if (message.Length + result.Count > maxMessageBytes)
                    oversized = true;
                else
                    message.Write(buffer, 0, result.Count);
            }

            if (!result.EndOfMessage) continue;
            var update = !oversized && result.MessageType == WebSocketMessageType.Text
                ? ParseClipboardUpdate(message.GetBuffer().AsMemory(0, (int)message.Length)) : null;
            message.SetLength(0);
            oversized = false;
            if (update != null) await apply(update);
        }
    }

    private static string? ParseClipboardUpdate(ReadOnlyMemory<byte> message)
    {
        try
        {
            using var doc = JsonDocument.Parse(message);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("action", out var action) && action.ValueKind == JsonValueKind.String && action.ValueEquals("update") &&
                root.TryGetProperty("text", out var text))
                return text.ValueKind switch { JsonValueKind.String => text.GetString(), JsonValueKind.Null => "", _ => null };
        }
        catch (JsonException) { }
        return null;
    }

    private async Task ClipboardSendLoop(ClientWebSocket ws, CancellationToken ct)
    {
        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested && _isClipboardSyncEnabled)
            {
                await Task.Delay(1000, ct);
                string? currentText = null;
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    var clipboard = Avalonia.Application.Current?.ApplicationLifetime is
                        Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop
                        ? desktop.MainWindow?.Clipboard : null;
                    if (clipboard != null)
                        currentText = await clipboard.TryGetTextAsync();
                });
                
                if (ct.IsCancellationRequested || !ReferenceEquals(_clipboardWs, ws)) return;
                if (currentText != null && currentText != _lastClipboardText)
                {
                    _lastClipboardText = currentText;
                    string json = JsonSerializer.Serialize(new { action = "update", text = currentText });
                    var bytes = Encoding.UTF8.GetBytes(json);
                    await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    public void Dispose()
    {
        Disconnect();
    }
}
