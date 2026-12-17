using System;

namespace NotMEM.Core.Models;

public sealed class TrackedFileRecord
{
    public string FileId { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public DateTimeOffset LastOpenedAt { get; set; }
}
