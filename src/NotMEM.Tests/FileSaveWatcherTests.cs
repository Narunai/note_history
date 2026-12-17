using System;
using System.IO;
using System.Text;
using System.Threading;
using NotMEM.Core.Models;
using NotMEM.Core.Services;
using NotMEM.Core.Storage;
using Xunit;

namespace NotMEM.Tests;

public sealed class FileSaveWatcherTests : IDisposable
{
    private readonly string _tempDir;
    private readonly HistoryStore _store;

    public FileSaveWatcherTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "NotMEM_WatcherTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _store = new HistoryStore(Path.Combine(_tempDir, "data"));
    }

    [Fact]
    public void DiskWrite_TriggersOldVersionCapture()
    {
        var notePath = Path.Combine(_tempDir, "watched.txt");
        File.WriteAllText(notePath, "Version Alpha", Encoding.UTF8);

        using var capturedSignal = new ManualResetEventSlim(false);
        VersionEntry? captured = null;

        using var watcher = new FileSaveWatcher(_store, notePath, debounceMs: 80);
        watcher.VersionCaptured += entry =>
        {
            captured = entry;
            capturedSignal.Set();
        };

        File.WriteAllText(notePath, "Version Beta", Encoding.UTF8);

        Assert.True(capturedSignal.Wait(TimeSpan.FromSeconds(5)), "Expected watcher to capture previous version after save.");
        Assert.NotNull(captured);
        Assert.Equal("Version Alpha", _store.ReadVersionText(notePath, captured!.Id));
    }

    [Fact]
    public void RunSuppressed_DoesNotCaptureDuplicateVersion()
    {
        var notePath = Path.Combine(_tempDir, "suppressed.txt");
        File.WriteAllText(notePath, "Initial", Encoding.UTF8);

        int eventCount = 0;
        using var watcher = new FileSaveWatcher(_store, notePath, debounceMs: 60);
        watcher.VersionCaptured += _ => Interlocked.Increment(ref eventCount);

        watcher.RunSuppressed(() => File.WriteAllText(notePath, "Restored Content", Encoding.UTF8));
        Thread.Sleep(350);

        Assert.Equal(0, Volatile.Read(ref eventCount));
        Assert.Empty(_store.GetVersions(notePath));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }
}
