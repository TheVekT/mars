using System.Diagnostics;

namespace Mars.Daemon.Services;

internal static class ChildProcess
{
    public static async Task<(int ExitCode, string Output)> RunAsync(
        ProcessStartInfo startInfo, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        deadline.Token.ThrowIfCancellationRequested();

        startInfo.UseShellExecute = false;
        startInfo.CreateNoWindow = true;
        startInfo.RedirectStandardError = true;
        startInfo.RedirectStandardOutput = true;
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start {startInfo.FileName}.");

        var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var drainErrors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, deadline.Token);
        try
        {
            await Task.WhenAll(output, drainErrors, process.WaitForExitAsync(deadline.Token)).ConfigureAwait(false);
            return (process.ExitCode, await output.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            await KillAsync(process).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"{startInfo.FileName} did not finish within {timeout.TotalSeconds} seconds.");
        }
        catch
        {
            await KillAsync(process).ConfigureAwait(false);
            throw;
        }
    }

    public static async Task KillAsync(Process process)
    {
        if (process.HasExited) return;

        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) when (process.HasExited)
        {
            return;
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
    }
}
