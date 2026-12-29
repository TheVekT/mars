using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Mars.Shared.Models;

namespace Mars.Shared.Ipc;

public sealed class DaemonPipeClient(string pipeName = DaemonPipeClient.PipeName)
{
    public const string PipeName = "MarsDaemonPipe";

    public async Task<IpcResponse> SendAsync(IpcRequest request, CancellationToken cancellationToken = default)
    {
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(3000, cancellationToken).ConfigureAwait(false);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(request.Command == "INSTALL-MODULE" ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(30));
        var token = deadline.Token;

        try
        {
            using var reader = new StreamReader(pipe, leaveOpen: true);
            var requestLine = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request) + "\n");
            await pipe.WriteAsync(requestLine, token).ConfigureAwait(false);

            var line = await reader.ReadLineAsync(token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(line))
                throw new IOException("The daemon closed the connection without a response.");

            return JsonSerializer.Deserialize<IpcResponse>(line)
                ?? throw new JsonException("The daemon returned an empty response.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The daemon did not respond in time.");
        }
    }
}
