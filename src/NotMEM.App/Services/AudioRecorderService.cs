using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using NAudio.Wave;

namespace NotMEM.App.Services;

public sealed class AudioRecorderService : IDisposable
{
    private readonly object _sync = new();
    private WaveInEvent? _waveIn;
    private WaveFileWriter? _writer;
    private string? _activePath;
    private DateTimeOffset _startedAt;
    private TaskCompletionSource<string?>? _stopTcs;
    private bool _cancelRequested;
    private bool _disposed;

    public bool IsRecording
    {
        get { lock (_sync) { return _waveIn is not null; } }
    }

    public TimeSpan Elapsed
    {
        get { lock (_sync) { return _waveIn is null ? TimeSpan.Zero : DateTimeOffset.Now - _startedAt; } }
    }

    public event Action<float>? LevelChanged;
    public event Action<string>? RecordingError;

    public void StartRecording(string outputWavPath)
    {
        lock (_sync)
        {
            if (_waveIn is not null)
                throw new InvalidOperationException("กำลังอัดเสียงอยู่แล้ว");

            var dir = Path.GetDirectoryName(outputWavPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            if (WaveInEvent.DeviceCount <= 0)
                throw new InvalidOperationException("ไม่พบไมโครโฟนที่เชื่อมต่ออยู่กับเครื่อง");

            _cancelRequested = false;
            _activePath = outputWavPath;
            _startedAt = DateTimeOffset.Now;
            _stopTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

            var format = new WaveFormat(16000, 16, 1);
            var waveIn = new WaveInEvent
            {
                DeviceNumber = 0,
                WaveFormat = format,
                BufferMilliseconds = 60
            };
            var writer = new WaveFileWriter(outputWavPath, format);

            waveIn.DataAvailable += OnDataAvailable;
            waveIn.RecordingStopped += OnRecordingStopped;

            _waveIn = waveIn;
            _writer = writer;

            try
            {
                waveIn.StartRecording();
            }
            catch
            {
                CleanupWritersUnsafe(deleteFile: true);
                throw;
            }
        }
    }

    public Task<string?> StopRecordingAsync()
    {
        lock (_sync)
        {
            if (_waveIn is null || _stopTcs is null)
                return Task.FromResult<string?>(null);

            _cancelRequested = false;
            try { _waveIn.StopRecording(); } catch { }
            return _stopTcs.Task;
        }
    }

    public Task CancelRecordingAsync()
    {
        lock (_sync)
        {
            if (_waveIn is null || _stopTcs is null)
                return Task.CompletedTask;

            _cancelRequested = true;
            try { _waveIn.StopRecording(); } catch { }
            return _stopTcs.Task;
        }
    }

    public static async Task<string> ConvertTo16kMonoWavAsync(string sourceAudioPath, string outputWavPath)
    {
        var ext = Path.GetExtension(sourceAudioPath);
        if (string.Equals(ext, ".wav", StringComparison.OrdinalIgnoreCase))
        {
            // Still normalize to 16k mono if ffmpeg exists; otherwise copy directly
            var dir = Path.GetDirectoryName(outputWavPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
        }

        var ffmpegPath = FindFfmpeg();
        if (ffmpegPath is null)
        {
            if (string.Equals(ext, ".wav", StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(sourceAudioPath, outputWavPath, overwrite: true);
                return outputWavPath;
            }
            throw new FileNotFoundException("ไม่พบโปรแกรม ffmpeg สำหรับแปลงไฟล์เสียง (รองรับ .wav โดยตรง)");
        }

        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            Arguments = $"-y -i \"{sourceAudioPath}\" -ar 16000 -ac 1 -c:a pcm_s16le \"{outputWavPath}\"",
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardError = true
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("ไม่สามารถเปิด ffmpeg ได้");
        await proc.WaitForExitAsync();
        if (proc.ExitCode != 0 || !File.Exists(outputWavPath))
        {
            var err = await proc.StandardError.ReadToEndAsync();
            throw new InvalidOperationException($"แปลงไฟล์เสียงไม่สำเร็จ: {err}");
        }
        return outputWavPath;
    }

    private static string? FindFfmpeg()
    {
        try
        {
            var local = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
            if (File.Exists(local))
                return local;

            var wingetGlob = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(wingetGlob))
            {
                foreach (var dir in Directory.GetDirectories(wingetGlob, "*FFmpeg*"))
                {
                    var found = Directory.GetFiles(dir, "ffmpeg.exe", SearchOption.AllDirectories);
                    if (found.Length > 0)
                        return found[0];
                }
            }
        }
        catch
        {
        }
        return "ffmpeg";
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        float peak = 0f;
        lock (_sync)
        {
            if (_writer is null || _cancelRequested)
                return;

            _writer.Write(e.Buffer, 0, e.BytesRecorded);
            for (int i = 0; i + 1 < e.BytesRecorded; i += 2)
            {
                short sample = (short)(e.Buffer[i] | (e.Buffer[i + 1] << 8));
                float abs = Math.Abs(sample / 32768f);
                if (abs > peak)
                    peak = abs;
            }
        }

        LevelChanged?.Invoke(peak);
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        string? resultPath;
        TaskCompletionSource<string?>? tcs;
        bool canceled;

        lock (_sync)
        {
            canceled = _cancelRequested;
            resultPath = _activePath;
            tcs = _stopTcs;
            CleanupWritersUnsafe(deleteFile: canceled || e.Exception is not null);
        }

        if (e.Exception is not null)
        {
            RecordingError?.Invoke(e.Exception.Message);
        }

        tcs?.TrySetResult(canceled || e.Exception is not null ? null : resultPath);
    }

    private void CleanupWritersUnsafe(bool deleteFile)
    {
        try { _writer?.Dispose(); } catch { }
        _writer = null;

        try
        {
            if (_waveIn is not null)
            {
                _waveIn.DataAvailable -= OnDataAvailable;
                _waveIn.RecordingStopped -= OnRecordingStopped;
                _waveIn.Dispose();
            }
        }
        catch
        {
        }
        _waveIn = null;

        if (deleteFile && !string.IsNullOrWhiteSpace(_activePath))
        {
            try { if (File.Exists(_activePath)) File.Delete(_activePath); } catch { }
        }
        _activePath = null;
        _stopTcs = null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        lock (_sync)
        {
            _cancelRequested = true;
            try { _waveIn?.StopRecording(); } catch { }
            CleanupWritersUnsafe(deleteFile: true);
        }
    }
}
