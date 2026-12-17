using System;
using System.IO;
using System.Text;
using NotMEM.Core.Services;
using NotMEM.Core.Storage;
using Xunit;

namespace NotMEM.Tests;

public sealed class LiveVersionSessionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly HistoryStore _store;

    public LiveVersionSessionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "NotMEM_LiveSession_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _store = new HistoryStore(Path.Combine(_tempDir, "data"));
    }

    [Fact]
    public void CtrlS_AfterEdits_SavesOldVersionEachTime()
    {
        var session = new LiveVersionSession(_store);
        var ctx = Path.Combine(_tempDir, "unlinked", "_unlinked_งาน พน..txt");

        var t0 = Encoding.UTF8.GetBytes("ข้อความรอบแรก T0");
        var t1 = Encoding.UTF8.GetBytes("ข้อความรอบสอง T1");
        var t2 = Encoding.UTF8.GetBytes("ข้อความรอบสาม T2");

        session.SwitchContext(ctx, t0);

        // User edits T0 -> T1 and presses Ctrl+S => saves OLD version T0 as v1
        var r1 = session.HandleCtrlS(t1);
        Assert.NotNull(r1.SavedEntry);
        Assert.Equal(1, r1.SavedEntry!.VersionNumber);
        Assert.Equal("ข้อความรอบแรก T0", _store.ReadVersionText(ctx, r1.SavedEntry.Id));

        // User presses Ctrl+S again without editing => no duplicate
        var rDup = session.HandleCtrlS(t1);
        Assert.Null(rDup.SavedEntry);

        // User edits T1 -> T2 and presses Ctrl+S => saves OLD version T1 as v2
        var r2 = session.HandleCtrlS(t2);
        Assert.NotNull(r2.SavedEntry);
        Assert.Equal(2, r2.SavedEntry!.VersionNumber);
        Assert.Equal("ข้อความรอบสอง T1", _store.ReadVersionText(ctx, r2.SavedEntry.Id));

        var all = _store.GetVersions(ctx);
        Assert.Equal(2, all.Count);
    }

    [Fact]
    public void CtrlS_OnFirstPressWithoutEdit_CapturesInitialVersionThenTracksNextEdits()
    {
        var session = new LiveVersionSession(_store);
        var ctx = Path.Combine(_tempDir, "unlinked", "_unlinked_note.txt");

        var t0 = Encoding.UTF8.GetBytes("ต้นฉบับ T0");
        var t1 = Encoding.UTF8.GetBytes("แก้รอบหนึ่ง T1");
        var t2 = Encoding.UTF8.GetBytes("แก้รอบสอง T2");

        session.SwitchContext(ctx, t0);

        // Immediate Ctrl+S when history is empty => captures v1 = T0
        var r0 = session.HandleCtrlS(t0);
        Assert.NotNull(r0.SavedEntry);
        Assert.Equal(1, r0.SavedEntry!.VersionNumber);
        Assert.Equal("ต้นฉบับ T0", _store.ReadVersionText(ctx, r0.SavedEntry.Id));

        // Edit T0 -> T1 and Ctrl+S => v1 already holds T0, baseline advances to T1 without duplicating T0
        var r1 = session.HandleCtrlS(t1);
        Assert.Null(r1.SavedEntry);

        // Edit T1 -> T2 and Ctrl+S => saves T1 as v2
        var r2 = session.HandleCtrlS(t2);
        Assert.NotNull(r2.SavedEntry);
        Assert.Equal(2, r2.SavedEntry!.VersionNumber);
        Assert.Equal("แก้รอบหนึ่ง T1", _store.ReadVersionText(ctx, r2.SavedEntry.Id));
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
