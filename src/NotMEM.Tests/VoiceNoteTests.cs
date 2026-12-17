using System;
using System.IO;
using NotMEM.Core.Models;
using NotMEM.Core.Services;
using NotMEM.Core.Storage;
using Xunit;

namespace NotMEM.Tests;

public sealed class VoiceNoteTests : IDisposable
{
    private readonly string _tempDir;
    private readonly HistoryStore _store;

    public VoiceNoteTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "NotMEM_VoiceTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _store = new HistoryStore(Path.Combine(_tempDir, "data"));
    }

    [Fact]
    public void FormatForWorkPlan_FormatsChecklistTimestampAndPlain()
    {
        var when = new DateTimeOffset(2026, 12, 12, 16, 5, 0, TimeSpan.FromHours(7));

        Assert.Equal("- [ ] แก้หน้าจอรับเข้าคลัง", VoiceTextFormatter.FormatForWorkPlan("  แก้หน้าจอรับเข้าคลัง  ", VoiceAppendFormat.Checklist, when));
        Assert.Equal("- [16:05] แก้หน้าจอรับเข้าคลัง", VoiceTextFormatter.FormatForWorkPlan("แก้หน้าจอรับเข้าคลัง", VoiceAppendFormat.Timestamped, when));
        Assert.Equal("แก้หน้าจอรับเข้าคลัง", VoiceTextFormatter.FormatForWorkPlan("แก้หน้าจอรับเข้าคลัง", VoiceAppendFormat.Plain, when));
        Assert.Equal(string.Empty, VoiceTextFormatter.FormatForWorkPlan("   ", VoiceAppendFormat.Checklist, when));
    }

    [Fact]
    public void BuildAppendPayload_RespectsTrailingNewlinesAndEmptyDocument()
    {
        Assert.Equal("- [ ] งานแรก", VoiceTextFormatter.BuildAppendPayload(string.Empty, "- [ ] งานแรก"));
        Assert.Equal("\r\n- [ ] งานสอง", VoiceTextFormatter.BuildAppendPayload("งานเดิม", "- [ ] งานสอง"));
        Assert.Equal("- [ ] งานสอง", VoiceTextFormatter.BuildAppendPayload("งานเดิม\r\n", "- [ ] งานสอง"));
        Assert.Equal("- [ ] งานสอง", VoiceTextFormatter.BuildAppendPayload("งานเดิม\n", "- [ ] งานสอง"));
    }

    [Fact]
    public void VoiceNotes_SaveLoadAndDelete_PersistsAudioAndMetadata()
    {
        var notePath = Path.Combine(_tempDir, "workplan.txt");
        var wavBytes = new byte[] { 82, 73, 70, 70, 1, 2, 3, 4 };
        var tempWav = Path.Combine(_tempDir, "sample.wav");
        File.WriteAllBytes(tempWav, wavBytes);

        var entry = _store.SaveVoiceNote(notePath, tempWav, new VoiceNoteEntry
        {
            DurationSeconds = 4.2,
            Transcript = "สรุปงานพรุ่งนี้",
            FormattedText = "- [ ] สรุปงานพรุ่งนี้",
            ModelId = "OpenVINO/whisper-large-v3-turbo-fp16-ov",
            DeviceUsed = "NPU",
            AppendedToNotepad = true
        });

        var loaded = _store.LoadVoiceNotes(notePath);
        Assert.Single(loaded);
        Assert.Equal("สรุปงานพรุ่งนี้", loaded[0].Transcript);
        Assert.Equal("NPU", loaded[0].DeviceUsed);
        Assert.True(File.Exists(_store.ResolveVoiceAudioPath(notePath, loaded[0].AudioFileName)));

        Assert.True(_store.DeleteVoiceNote(notePath, entry.Id));
        Assert.Empty(_store.LoadVoiceNotes(notePath));
        Assert.False(File.Exists(_store.ResolveVoiceAudioPath(notePath, entry.AudioFileName)));
    }

    [Fact]
    public void GetModelsDirectory_CreatesAndResolvesUnderDataRoot()
    {
        var modelsDir = _store.GetModelsDirectory();
        Assert.True(Directory.Exists(modelsDir));
        Assert.Equal(Path.Combine(_store.DataRoot, "models"), modelsDir);
    }

    [Fact]
    public void AudioOnlyNote_ThenMultipleAttempts_PreservesComparisonHistory()
    {
        var notePath = Path.Combine(_tempDir, "compare.txt");
        var tempWav = Path.Combine(_tempDir, "clip.wav");
        File.WriteAllBytes(tempWav, [82, 73, 70, 70, 9, 8, 7, 6]);

        var saved = _store.SaveVoiceNote(notePath, tempWav, new VoiceNoteEntry
        {
            DurationSeconds = 5.4
        });

        Assert.Empty(saved.GetEffectiveAttempts());
        Assert.True(File.Exists(_store.ResolveVoiceAudioPath(notePath, saved.AudioFileName)));

        var afterFirst = _store.AddVoiceTranscriptAttempt(notePath, saved.Id, new VoiceTranscriptAttempt
        {
            ModelId = "OpenVINO/whisper-large-v3-turbo-int8-ov",
            ModelLabel = "Turbo INT8",
            DeviceUsed = "GPU",
            ElapsedMs = 1200,
            Transcript = "ทดสอบรอบแรก",
            FormattedText = "- [ ] ทดสอบรอบแรก"
        });

        Assert.NotNull(afterFirst);
        Assert.Single(afterFirst!.Attempts);
        Assert.Equal("ทดสอบรอบแรก", afterFirst.Transcript);

        var afterSecond = _store.AddVoiceTranscriptAttempt(notePath, saved.Id, new VoiceTranscriptAttempt
        {
            ModelId = "OpenVINO/whisper-large-v3-fp16-ov",
            ModelLabel = "Large v3 FP16",
            DeviceUsed = "NPU",
            ElapsedMs = 3100,
            Transcript = "ทดสอบรอบสองชัดเจนกว่า",
            FormattedText = "- [ ] ทดสอบรอบสองชัดเจนกว่า"
        }, appendedToNotepad: true);

        Assert.NotNull(afterSecond);
        Assert.Equal(2, afterSecond!.Attempts.Count);
        Assert.Equal("Turbo INT8", afterSecond.Attempts[0].ModelLabel);
        Assert.Equal("Large v3 FP16", afterSecond.Attempts[1].ModelLabel);
        Assert.Equal("ทดสอบรอบสองชัดเจนกว่า", afterSecond.Transcript);
        Assert.True(afterSecond.AppendedToNotepad);
    }

    [Fact]
    public void LegacyVoiceNote_AddingAttempt_PreservesLegacyAndAllowsDeletingAttemptWithoutRemovingAudio()
    {
        var notePath = Path.Combine(_tempDir, "legacy.txt");
        var tempWav = Path.Combine(_tempDir, "legacy.wav");
        File.WriteAllBytes(tempWav, [82, 73, 70, 70, 1, 1, 1, 1]);

        var legacy = _store.SaveVoiceNote(notePath, tempWav, new VoiceNoteEntry
        {
            DurationSeconds = 3.0,
            Transcript = "ข้อความเดิม",
            FormattedText = "- [ ] ข้อความเดิม",
            ModelId = "OpenVINO/whisper-large-v3-turbo-fp16-ov",
            DeviceUsed = "GPU"
        });

        var legacyEffective = legacy.GetEffectiveAttempts();
        Assert.Single(legacyEffective);
        Assert.Equal("legacy", legacyEffective[0].Id);

        var updated = _store.AddVoiceTranscriptAttempt(notePath, legacy.Id, new VoiceTranscriptAttempt
        {
            ModelId = "OpenVINO/whisper-large-v3-fp16-ov",
            ModelLabel = "Large v3 FP16",
            DeviceUsed = "CPU",
            ElapsedMs = 4500,
            Transcript = "ข้อความใหม่",
            FormattedText = "- [ ] ข้อความใหม่"
        });

        Assert.NotNull(updated);
        Assert.Equal(2, updated!.Attempts.Count);
        Assert.Equal("ข้อความเดิม", updated.Attempts[0].Transcript);
        Assert.Equal("ข้อความใหม่", updated.Attempts[1].Transcript);

        var firstAttemptId = updated.Attempts[0].Id;
        var secondAttemptId = updated.Attempts[1].Id;

        Assert.True(_store.DeleteVoiceTranscriptAttempt(notePath, legacy.Id, secondAttemptId));
        var afterDeleteSecond = _store.LoadVoiceNotes(notePath)[0];
        Assert.Single(afterDeleteSecond.Attempts);
        Assert.Equal("ข้อความเดิม", afterDeleteSecond.Transcript);

        Assert.True(_store.DeleteVoiceTranscriptAttempt(notePath, legacy.Id, firstAttemptId));
        var afterDeleteAll = _store.LoadVoiceNotes(notePath)[0];
        Assert.Empty(afterDeleteAll.Attempts);
        Assert.Empty(afterDeleteAll.GetEffectiveAttempts());
        Assert.Equal(string.Empty, afterDeleteAll.Transcript);
        Assert.True(File.Exists(_store.ResolveVoiceAudioPath(notePath, legacy.AudioFileName)));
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
