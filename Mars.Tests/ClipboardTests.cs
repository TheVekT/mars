using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text;
using Mars.UI.Services;
using Xunit;

namespace Mars.Tests;

public sealed class ClipboardTests
{
    [Fact]
    public async Task FragmentedUnicodeUpdateDoesNotBreakFollowingUpdate()
    {
        using var frames = new MemoryStream();
        var message = Encoding.UTF8.GetBytes("{\"action\":\"update\",\"text\":\"Zażółć\"}");
        int split = Array.IndexOf(message, (byte)0xc5) + 1;
        WriteFrame(frames, 0x01, message.AsSpan(0, split));
        WriteFrame(frames, 0x80, message.AsSpan(split));
        WriteFrame(frames, 0x81, "{\"action\":\"update\",\"text\":\"next\"}"u8);

        Assert.Equal(new[] { "Zażółć", "next" }, await ReadUpdatesAsync(frames));
    }

    [Fact]
    public async Task OversizedMessageIsDiscardedWithoutEndingTheStream()
    {
        using var frames = new MemoryStream();
        var json = Encoding.UTF8.GetBytes($$"""{"action":"update","text":"{{new string('x', 1024 * 1024)}}"}""");
        WriteFrame(frames, 0x81, json);
        WriteFrame(frames, 0x81, "{\"action\":\"update\",\"text\":\"next\"}"u8);

        Assert.Equal(new[] { "next" }, await ReadUpdatesAsync(frames));
    }

    private static async Task<List<string>> ReadUpdatesAsync(MemoryStream frames)
    {
        WriteFrame(frames, 0x88, []);
        frames.Position = 0;
        using var socket = WebSocket.CreateFromStream(frames, isServer: false, subProtocol: null, Timeout.InfiniteTimeSpan);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var updates = new List<string>();
        await RemoteControlService.ReceiveClipboardUpdatesAsync(socket, text =>
        {
            updates.Add(text);
            return Task.CompletedTask;
        }, deadline.Token);
        return updates;
    }

    private static void WriteFrame(Stream stream, byte opcode, ReadOnlySpan<byte> payload)
    {
        stream.WriteByte(opcode);
        if (payload.Length <= 125)
            stream.WriteByte((byte)payload.Length);
        else
        {
            stream.WriteByte(127);
            Span<byte> length = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(length, (ulong)payload.Length);
            stream.Write(length);
        }
        stream.Write(payload);
    }
}
