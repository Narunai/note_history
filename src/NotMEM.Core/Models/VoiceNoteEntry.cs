using System;
using System.Collections.Generic;
using System.Linq;

namespace NotMEM.Core.Models;

public sealed class VoiceTranscriptAttempt
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public string ModelId { get; set; } = string.Empty;
    public string ModelLabel { get; set; } = string.Empty;
    public string DeviceUsed { get; set; } = string.Empty;
    public int ElapsedMs { get; set; }
    public string Transcript { get; set; } = string.Empty;
    public string FormattedText { get; set; } = string.Empty;

    public VoiceTranscriptAttempt Clone() => new()
    {
        Id = Id,
        CreatedAt = CreatedAt,
        ModelId = ModelId,
        ModelLabel = ModelLabel,
        DeviceUsed = DeviceUsed,
        ElapsedMs = ElapsedMs,
        Transcript = Transcript,
        FormattedText = FormattedText
    };
}

public sealed class VoiceNoteEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public double DurationSeconds { get; set; }
    public string AudioFileName { get; set; } = string.Empty;
    public string Transcript { get; set; } = string.Empty;
    public string FormattedText { get; set; } = string.Empty;
    public string ModelId { get; set; } = string.Empty;
    public string DeviceUsed { get; set; } = string.Empty;
    public bool AppendedToNotepad { get; set; }
    public List<VoiceTranscriptAttempt> Attempts { get; set; } = [];

    public List<VoiceTranscriptAttempt> GetEffectiveAttempts()
    {
        if (Attempts is { Count: > 0 })
            return Attempts.Select(a => a.Clone()).ToList();

        if (!string.IsNullOrWhiteSpace(Transcript) || !string.IsNullOrWhiteSpace(FormattedText))
        {
            return
            [
                new VoiceTranscriptAttempt
                {
                    Id = "legacy",
                    CreatedAt = CreatedAt,
                    ModelId = ModelId,
                    ModelLabel = string.Empty,
                    DeviceUsed = DeviceUsed,
                    ElapsedMs = 0,
                    Transcript = Transcript,
                    FormattedText = FormattedText
                }
            ];
        }

        return [];
    }

    public VoiceNoteEntry Clone() => new()
    {
        Id = Id,
        CreatedAt = CreatedAt,
        DurationSeconds = DurationSeconds,
        AudioFileName = AudioFileName,
        Transcript = Transcript,
        FormattedText = FormattedText,
        ModelId = ModelId,
        DeviceUsed = DeviceUsed,
        AppendedToNotepad = AppendedToNotepad,
        Attempts = (Attempts ?? []).Select(a => a.Clone()).ToList()
    };
}
