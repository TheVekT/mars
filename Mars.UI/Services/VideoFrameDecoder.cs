using System;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Mars.UI.Services;

/// <summary>
/// Decodes raw H264 NAL units via FFmpeg process, outputting BGRA frames.
/// </summary>
public class VideoFrameDecoder : IDisposable
{
    private Process? _ffmpeg;
    private readonly TaskCompletionSource<(int w, int h)> _resolutionTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _cts;

    /// <summary>
    /// Fired when a decoded BGRA frame is ready. Args: (pixelData, width, height)
    /// </summary>
    public event Action<byte[], int, int>? OnFrame;

    public void Start()
    {
        _cts = new CancellationTokenSource();

        var psi = new ProcessStartInfo
        {
            FileName = InstalledTools.MediaExecutable("ffmpeg"),
            Arguments = "-f h264 -probesize 32768 -analyzeduration 0 -fflags nobuffer+fastseek -flags low_delay -flags2 fast " +
                        "-i pipe:0 -f rawvideo -pix_fmt bgra -threads 1 -vsync passthrough pipe:1",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        var process = _ffmpeg = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start FFmpeg.");
        var ct = _cts.Token;
        _ = Task.Run(() => ParseStderr(process, ct), ct);
        _ = Task.Run(() => ReadFrames(process, ct), ct);
    }

    /// <summary>
    /// Feed raw H264 data from WebSocket into FFmpeg's stdin.
    /// </summary>
    public void Feed(byte[] data, int offset, int count)
    {
        try
        {
            var stream = _ffmpeg?.StandardInput.BaseStream;
            stream?.Write(data, offset, count);
            stream?.Flush();
        }
        catch { }
    }

    private async Task ParseStderr(Process process, CancellationToken ct)
    {
        try
        {
            var reader = process.StandardError;
            while (!ct.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(ct);
                if (line == null) break;

                var match = Regex.Match(line, @"(\d{3,5})x(\d{3,5})");
                if (match.Success && !_resolutionTcs.Task.IsCompleted)
                {
                    int w = int.Parse(match.Groups[1].Value);
                    int h = int.Parse(match.Groups[2].Value);
                    if (w >= 160 && h >= 120) // Skip small or invalid matches
                    {
                        _resolutionTcs.TrySetResult((w, h));
                    }
                }
            }
        }
        catch { }
        finally { _resolutionTcs.TrySetCanceled(ct); }
    }

    private async Task ReadFrames(Process process, CancellationToken ct)
    {
        try
        {
            var (w, h) = await _resolutionTcs.Task.WaitAsync(ct);
            int frameSize = w * h * 4; // BGRA = 4 bytes per pixel
            byte[] frameBuffer = new byte[frameSize];
            var stdout = process.StandardOutput.BaseStream;

            while (!ct.IsCancellationRequested)
            {
                int totalRead = 0;
                while (totalRead < frameSize)
                {
                    int read = await stdout.ReadAsync(frameBuffer, totalRead, frameSize - totalRead, ct);
                    if (read == 0) return;
                    totalRead += read;
                }

                byte[] frameCopy = new byte[frameSize];
                Buffer.BlockCopy(frameBuffer, 0, frameCopy, 0, frameSize);
                OnFrame?.Invoke(frameCopy, w, h);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    public void Dispose()
    {
        using var cts = Interlocked.Exchange(ref _cts, null);
        cts?.Cancel();
        using var process = Interlocked.Exchange(ref _ffmpeg, null);
        if (process == null) return;
        try
        {
            if (process.HasExited) return;
            try { process.StandardInput.Close(); } catch { }
            if (!process.WaitForExit(1000)) process.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }
}
