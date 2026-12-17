using System;
using System.IO;
using System.Threading;
using NotMEM.Core.Models;
using NotMEM.Core.Storage;

namespace NotMEM.Core.Services;

public sealed class FileSaveWatcher : IDisposable
{
    private readonly HistoryStore _store;
    private readonly string _filePath;
    private readonly string _fileName;
    private readonly int _debounceMs;
    private readonly FileSystemWatcher _watcher;
    private readonly Timer _debounceTimer;
    private readonly object _sync = new();

    private byte[] _baselineBytes;
    private int _suppressCount;
    private bool _disposed;

    public string FilePath => _filePath;
    public event Action<VersionEntry>? VersionCaptured;
    public event Action<byte[]>? FileContentUpdated;

    public FileSaveWatcher(HistoryStore store, string filePath, int debounceMs = 220)
    {
        _store = store;
        _filePath = HistoryStore.NormalizePath(filePath);
        _fileName = Path.GetFileName(_filePath);
        _debounceMs = Math.Max(40, debounceMs);

        _store.RegisterFile(_filePath);
        _baselineBytes = ReadFileWithRetry(_filePath) ?? [];

        _debounceTimer = new Timer(_ => HandleDebouncedChange(), null, Timeout.Infinite, Timeout.Infinite);

        var dir = Path.GetDirectoryName(_filePath)
            ?? throw new InvalidOperationException("Target file has no parent directory.");

        _watcher = new FileSystemWatcher(dir)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
            IncludeSubdirectories = false,
            EnableRaisingEvents = true
        };

        _watcher.Changed += OnFsEvent;
        _watcher.Created += OnFsEvent;
        _watcher.Renamed += OnRenamedEvent;
    }

    public void RunSuppressed(Action action)
    {
        Interlocked.Increment(ref _suppressCount);
        try
        {
            action();
            UpdateBaselineFromDisk();
        }
        finally
        {
            // Keep suppression slightly past OS notification flush
            var timer = new Timer(_ => Interlocked.Decrement(ref _suppressCount), null, _debounceMs + 150, Timeout.Infinite);
            _ = timer;
        }
    }

    public void UpdateBaselineFromDisk()
    {
        var current = ReadFileWithRetry(_filePath);
        if (current is not null)
        {
            lock (_sync)
            {
                _baselineBytes = current;
            }
        }
    }

    public VersionEntry? PollNow()
    {
        return EvaluateDiskChange();
    }

    private void OnFsEvent(object sender, FileSystemEventArgs e)
    {
        if (!string.Equals(Path.GetFileName(e.FullPath), _fileName, StringComparison.OrdinalIgnoreCase))
            return;

        ScheduleDebounce();
    }

    private void OnRenamedEvent(object sender, RenamedEventArgs e)
    {
        if (!string.Equals(Path.GetFileName(e.FullPath), _fileName, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(Path.GetFileName(e.OldFullPath), _fileName, StringComparison.OrdinalIgnoreCase))
            return;

        ScheduleDebounce();
    }

    private void ScheduleDebounce()
    {
        if (_disposed || Volatile.Read(ref _suppressCount) > 0)
            return;

        try
        {
            _debounceTimer.Change(_debounceMs, Timeout.Infinite);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void HandleDebouncedChange()
    {
        if (_disposed || Volatile.Read(ref _suppressCount) > 0)
            return;

        EvaluateDiskChange();
    }

    private VersionEntry? EvaluateDiskChange()
    {
        var newBytes = ReadFileWithRetry(_filePath);
        if (newBytes is null)
            return null;

        VersionEntry? captured;
        lock (_sync)
        {
            captured = _store.CapturePreviousVersionIfChanged(_filePath, _baselineBytes, newBytes);
            if (captured is not null)
            {
                _baselineBytes = newBytes;
            }
        }

        if (captured is not null)
        {
            VersionCaptured?.Invoke(captured);
            FileContentUpdated?.Invoke(newBytes);
        }

        return captured;
    }

    private static byte[]? ReadFileWithRetry(string path)
    {
        for (int attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                if (!File.Exists(path))
                    return null;

                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var ms = new MemoryStream();
                fs.CopyTo(ms);
                return ms.ToArray();
            }
            catch (IOException)
            {
                Thread.Sleep(50);
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(50);
            }
        }
        return null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _watcher.EnableRaisingEvents = false;
        _watcher.Dispose();
        _debounceTimer.Dispose();
    }
}
