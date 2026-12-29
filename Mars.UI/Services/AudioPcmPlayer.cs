using System;
using System.Diagnostics;
using System.Threading;

namespace Mars.UI.Services;

/// <summary>
/// Plays raw PCM audio (s16le, mono, 22050Hz) by piping it to FFmpeg/ffplay.
/// </summary>
public class AudioPcmPlayer : IDisposable
{
    private Process? _ffplay;
    private volatile bool _isMuted = true;

    public void Start()
    {
        try
        {
            _ffplay = Process.Start(new ProcessStartInfo
            {
                FileName = InstalledTools.MediaExecutable("ffplay"),
                Arguments = "-f s16le -ar 22050 -ac 1 -nodisp -autoexit -loglevel quiet -probesize 1024 -analyzeduration 0 -fflags nobuffer+fastseek -flags low_delay -i pipe:0",
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
        }
        catch
        {
            _ffplay = null;
        }
    }

    /// <summary>
    /// Feed raw PCM s16le audio data.
    /// </summary>
    public void Feed(byte[] data, int offset, int count)
    {
        var process = _ffplay;
        if (_isMuted || process == null) return;
        
        try
        {
            process.StandardInput.BaseStream.Write(data, offset, count);
            process.StandardInput.BaseStream.Flush();
        }
        catch { }
    }

    public void SetMuted(bool muted)
    {
        _isMuted = muted;
    }

    public void Dispose()
    {
        using var process = Interlocked.Exchange(ref _ffplay, null);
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
