using System;
using System.IO;
using System.Linq;
using System.Text;
using NotMEM.Core.Models;
using NotMEM.Core.Storage;
using Xunit;

namespace NotMEM.Tests;

public sealed class HistoryStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly HistoryStore _store;

    public HistoryStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "NotMEM_Tests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _store = new HistoryStore(Path.Combine(_tempDir, "data"));
    }

    [Fact]
    public void CapturePreviousVersionIfChanged_SavesOldContentAndSkipsIdentical()
    {
        var notePath = Path.Combine(_tempDir, "งานพรุ่งนี้.txt");
        var v0 = Encoding.UTF8.GetBytes("บรรทัดแรก เวอร์ชัน 0");
        var v1 = Encoding.UTF8.GetBytes("บรรทัดแรก เวอร์ชัน 1\r\nเพิ่มบรรทัดสอง");

        var skipped = _store.CapturePreviousVersionIfChanged(notePath, v0, v0);
        Assert.Null(skipped);
        Assert.Empty(_store.GetVersions(notePath));

        var captured = _store.CapturePreviousVersionIfChanged(notePath, v0, v1);
        Assert.NotNull(captured);
        Assert.Equal(1, captured!.VersionNumber);
        Assert.Contains("เวอร์ชัน 0", _store.ReadVersionText(notePath, captured.Id));
        Assert.Equal(1, captured.LineCount);

        var v2 = Encoding.UTF8.GetBytes("บรรทัดสุดท้าย เวอร์ชัน 2");
        var captured2 = _store.CapturePreviousVersionIfChanged(notePath, v1, v2);
        Assert.NotNull(captured2);
        Assert.Equal(2, captured2!.VersionNumber);

        // Consecutive race with identical previousBytes must be deduplicated
        var v3 = Encoding.UTF8.GetBytes("บรรทัดสุดท้าย เวอร์ชัน 3");
        var duplicateRace = _store.CapturePreviousVersionIfChanged(notePath, v1, v3);
        Assert.Null(duplicateRace);

        var list = _store.GetVersions(notePath);
        Assert.Equal(2, list.Count);
        Assert.Equal(2, list[0].VersionNumber); // Newest first
        Assert.Equal(1, list[1].VersionNumber);
    }

    [Fact]
    public void RestoreVersion_BacksUpCurrentAndRestoresTextAndOverlays()
    {
        var notePath = Path.Combine(_tempDir, "restore_test.txt");
        var originalBytes = Encoding.UTF8.GetBytes("ข้อความเดิมก่อนแก้");
        var editedBytes = Encoding.UTF8.GetBytes("ข้อความใหม่ที่อยากย้อนกลับ");
        File.WriteAllBytes(notePath, editedBytes);

        // Save an overlay at v0 state
        var assetName = _store.SaveImageAssetBytes(notePath, [1, 2, 3, 4], ".png");
        _store.SaveOverlays(notePath, [
            new OverlayItem { Id = "img1", ImageFileName = assetName, X = 120, Y = 90, Width = 200, Height = 150, RotationDegrees = 45 }
        ]);

        var v1 = _store.CapturePreviousVersionIfChanged(notePath, originalBytes, editedBytes)!;

        // Clear overlays after saving v1
        _store.SaveOverlays(notePath, []);
        Assert.Empty(_store.LoadOverlays(notePath));

        var (restoredBytes, restoredOverlays, backup) = _store.RestoreVersion(notePath, v1.Id, restoreOverlays: true);

        Assert.Equal(originalBytes, restoredBytes);
        Assert.Equal(originalBytes, File.ReadAllBytes(notePath));
        Assert.NotNull(backup);
        Assert.Contains("สำรองก่อนกู้คืน", backup!.Note);
        Assert.Single(restoredOverlays);
        Assert.Equal(45, restoredOverlays[0].RotationDegrees);
        Assert.Single(_store.LoadOverlays(notePath));
    }

    [Fact]
    public void FindTrackedFileByTitleName_MatchesExactAndStem()
    {
        var notePath = Path.Combine(_tempDir, "งาน พน..txt");
        File.WriteAllText(notePath, "test", Encoding.UTF8);
        _store.RegisterFile(notePath);

        var matchWithStar = _store.FindTrackedFileByTitleName("*งาน พน..txt");
        Assert.NotNull(matchWithStar);
        Assert.Equal(notePath, matchWithStar!.FullPath);

        var matchStem = _store.FindTrackedFileByTitleName("งาน พน.");
        Assert.NotNull(matchStem);
        Assert.Equal(notePath, matchStem!.FullPath);
    }

    [Fact]
    public void DeleteVersion_RemovesSnapshotAndMetadata()
    {
        var notePath = Path.Combine(_tempDir, "del.txt");
        var v1 = _store.SaveVersionSnapshot(notePath, Encoding.UTF8.GetBytes("one"));
        var v2 = _store.SaveVersionSnapshot(notePath, Encoding.UTF8.GetBytes("two"));

        Assert.True(_store.DeleteVersion(notePath, v1.Id));
        var remaining = _store.GetVersions(notePath);
        Assert.Single(remaining);
        Assert.Equal(v2.Id, remaining[0].Id);
    }

    [Fact]
    public void Blinks_AddMatchAndDelete_PersistsPerNote()
    {
        var notePath = Path.Combine(_tempDir, "source.txt");
        var targetPath = Path.Combine(_tempDir, "capa ปุ่ม.txt");

        var saved = _store.AddOrUpdateBlink(notePath, new BlinkLink
        {
            Keyword = "  capa ปุ่ม  ",
            TargetTabName = "capa ปุ่ม.txt",
            TargetFilePath = targetPath
        });

        Assert.Equal("capa ปุ่ม", saved.Keyword);
        Assert.Single(_store.LoadBlinks(notePath));

        var matched = _store.FindMatchingBlink(notePath, "CAPA ปุ่ม");
        Assert.NotNull(matched);
        Assert.Equal(targetPath, matched!.TargetFilePath);

        Assert.True(_store.DeleteBlink(notePath, saved.Id));
        Assert.Empty(_store.LoadBlinks(notePath));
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
