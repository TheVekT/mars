using System.IO.Pipes;
using System.Text.Json;
using Mars.Shared.Ipc;
using Mars.Shared.Models;
using Xunit;

namespace Mars.Tests;

public class DaemonPipeClientTests
{
    [Fact]
    public async Task SendsOneJsonLineAndReadsTheResponse()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pipeName = Guid.NewGuid().ToString("N");
        await using var server = CreateServer(pipeName);
        var pending = new DaemonPipeClient(pipeName).SendAsync(
            new IpcRequest { Command = "SET-HOST", Payload = "example\nvalue" }, deadline.Token);
        await server.WaitForConnectionAsync(deadline.Token);
        using var reader = new StreamReader(server, leaveOpen: true);
        var request = JsonSerializer.Deserialize<IpcRequest>((await reader.ReadLineAsync(deadline.Token))!)!;
        Assert.Equal("SET-HOST", request.Command);
        Assert.Equal("example\nvalue", request.Payload);
        using var writer = new StreamWriter(server, leaveOpen: true);
        await writer.WriteLineAsync("{\"IsSuccess\":true,\"Data\":\"updated\"}".AsMemory(), deadline.Token);
        await writer.FlushAsync(deadline.Token);

        var response = await pending;
        Assert.True(response.IsSuccess);
        Assert.Equal("updated", response.Data);
    }

    [Fact]
    public async Task CancellationInterruptsAConnectedDaemonThatDoesNotRespond()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancelRequest = new CancellationTokenSource();
        var pipeName = Guid.NewGuid().ToString("N");
        await using var server = CreateServer(pipeName);
        var pending = new DaemonPipeClient(pipeName).SendAsync(new IpcRequest { Command = "STATUS" }, cancelRequest.Token);
        await server.WaitForConnectionAsync(deadline.Token);
        using var reader = new StreamReader(server, leaveOpen: true);
        Assert.NotNull(await reader.ReadLineAsync(deadline.Token));

        cancelRequest.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public async Task ReportsAClosedPipeWithoutAResponse()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pipeName = Guid.NewGuid().ToString("N");
        Task<IpcResponse> pending;
        await using (var server = CreateServer(pipeName))
        {
            pending = new DaemonPipeClient(pipeName).SendAsync(new IpcRequest { Command = "STATUS" }, deadline.Token);
            await server.WaitForConnectionAsync(deadline.Token);
            using var reader = new StreamReader(server, leaveOpen: true);
            Assert.NotNull(await reader.ReadLineAsync(deadline.Token));
        }

        await Assert.ThrowsAsync<IOException>(() => pending);
    }

    private static NamedPipeServerStream CreateServer(string name) =>
        new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
}
