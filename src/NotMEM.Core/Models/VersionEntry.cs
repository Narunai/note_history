using System;

namespace NotMEM.Core.Models;

public sealed class VersionEntry
{
    public string Id { get; set; } = string.Empty;
    public int VersionNumber { get; set; }
    public DateTimeOffset SavedAt { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public long ByteLength { get; set; }
    public int LineCount { get; set; }
    public string Preview { get; set; } = string.Empty;
    public string SnapshotFileName { get; set; } = string.Empty;
    public string? OverlaySnapshotFileName { get; set; }
    public int OverlayCount { get; set; }
    public string? Note { get; set; }
}
