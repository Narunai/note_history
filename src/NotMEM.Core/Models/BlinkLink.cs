using System;

namespace NotMEM.Core.Models;

public sealed class BlinkLink
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Keyword { get; set; } = string.Empty;
    public string TargetTabName { get; set; } = string.Empty;
    public string? TargetFilePath { get; set; }
    public string? FallbackSnapshotFileName { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    public BlinkLink Clone() => new()
    {
        Id = Id,
        Keyword = Keyword,
        TargetTabName = TargetTabName,
        TargetFilePath = TargetFilePath,
        FallbackSnapshotFileName = FallbackSnapshotFileName,
        CreatedAt = CreatedAt
    };
}
