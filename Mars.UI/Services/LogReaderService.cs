using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;

namespace Mars.UI.Services;

public interface ILogReaderService
{
    /// <summary>
    /// Reads the entire content of the log file.
    /// </summary>
    Task<string> ReadAllAsync(string path);

    /// <summary>
    /// Continuously monitors the log file for new entries and notifies via callback.
    /// </summary>
    void StartTail(string path, Action<string> onNewLines, CancellationToken ct);
}

public class LogReaderService : ILogReaderService
{
    private const long MaxTailReadBytes = 400_000;
    public async Task<string> ReadAllAsync(string path)
    {
        if (!File.Exists(path)) return string.Empty;

        try
        {
            // Use FileShare.ReadWrite to allow reading while the daemon is writing
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return await reader.ReadToEndAsync();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[LogReaderService] Error reading log: {ex.Message}");
            return string.Empty;
        }
    }

    public void StartTail(string path, Action<string> onNewLines, CancellationToken ct)
    {
        _ = Task.Run(async () =>
        {
            long lastPosition = 0;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        long length = stream.Length;
                        if (length < lastPosition) lastPosition = 0;
                        stream.Position = Math.Max(lastPosition, length - MaxTailReadBytes);
                        using var reader = new StreamReader(stream, Encoding.UTF8);
                        var content = await reader.ReadToEndAsync(ct);
                        lastPosition = stream.Position;
                        if (content.Length != 0)
                        {
                            Dispatcher.UIThread.Post(() =>
                            {
                                if (!ct.IsCancellationRequested) onNewLines(content);
                            });
                        }
                    }
                    else
                    {
                        lastPosition = 0;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[LogReaderService] Tail error: {ex.Message}");
                }

                await Task.Delay(1000, ct);
            }
        }, ct);
    }
}
