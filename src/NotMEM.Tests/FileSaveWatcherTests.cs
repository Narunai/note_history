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

    [Fact]
    public void CtrlS_WithSuppressExpectedSave_CapturesOnlyOnceAndKeepsTrackingSubsequentSaves()
    {
        var notePath = Path.Combine(_tempDir, "ctrl_s_dedup.txt");
        var initialBytes = Encoding.UTF8.GetBytes("Version 0");
        File.WriteAllBytes(notePath, initialBytes);

        var session = new LiveVersionSession(_store);
        session.SwitchContext(notePath, initialBytes);

        int watcherEvents = 0;
        using var watcher = new FileSaveWatcher(_store, notePath, debounceMs: 80);
        watcher.VersionCaptured += _ => Interlocked.Increment(ref watcherEvents);

        // Simulate Ctrl+S: live editor has "Version 1", LiveVersionSession captures "Version 0",
        // SuppressExpectedSave suppresses the watcher's disk-flush race, then Notepad writes disk 20ms later.
        var editedBytes = Encoding.UTF8.GetBytes("Version 1");
        watcher.SuppressExpectedSave(editedBytes, suppressMs: 500, diskSyncDelayMs: 200);
        var ctrlSResult = session.HandleCtrlS(editedBytes);
        Assert.NotNull(ctrlSResult.SavedEntry);
        Assert.Equal(1, ctrlSResult.SavedEntry!.VersionNumber);

        Thread.Sleep(20);
        File.WriteAllBytes(notePath, editedBytes);

        // Wait past debounce + suppression + diskSyncDelay
        Thread.Sleep(650);

        Assert.Equal(0, Volatile.Read(ref watcherEvents));
        var versionsAfterCtrlS = _store.GetVersions(notePath);
        Assert.Single(versionsAfterCtrlS);
        Assert.Equal("Version 0", _store.ReadVersionText(notePath, versionsAfterCtrlS[0].Id));

        // Subsequent external save after suppression window must still capture "Version 1" -> v2
        using var nextSignal = new ManualResetEventSlim(false);
        watcher.VersionCaptured += _ => nextSignal.Set();
        File.WriteAllBytes(notePath, Encoding.UTF8.GetBytes("Version 2"));

        Assert.True(nextSignal.Wait(TimeSpan.FromSeconds(5)), "Expected watcher to resume capturing after Ctrl+S suppression window.");
        var versionsAfterNext = _store.GetVersions(notePath);
        Assert.Equal(2, versionsAfterNext.Count);
        Assert.Equal("Version 1", _store.ReadVersionText(notePath, versionsAfterNext[0].Id));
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
