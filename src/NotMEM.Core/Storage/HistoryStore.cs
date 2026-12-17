using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NotMEM.Core.Models;

namespace NotMEM.Core.Storage;

public sealed class HistoryStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _sync = new();

    public string DataRoot { get; }
    private string RegistryPath => Path.Combine(DataRoot, "registry.json");
    private string FilesRoot => Path.Combine(DataRoot, "files");

    public HistoryStore(string dataRoot)
    {
        DataRoot = Path.GetFullPath(dataRoot);
        Directory.CreateDirectory(DataRoot);
        Directory.CreateDirectory(FilesRoot);
    }

    public static string NormalizePath(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("File path cannot be empty.", nameof(filePath));
        return Path.GetFullPath(filePath);
    }

    public static string ComputeFileId(string filePath)
    {
        var normalized = NormalizePath(filePath);
        var hash = ComputeSha256Hex(Encoding.UTF8.GetBytes(normalized.ToLowerInvariant()))[..10];
        var stem = Path.GetFileNameWithoutExtension(normalized);
        var safeStem = SanitizeDirectoryToken(stem);
        if (string.IsNullOrEmpty(safeStem))
            safeStem = "note";
        if (safeStem.Length > 28)
            safeStem = safeStem[..28];
        return $"{safeStem}_{hash}";
    }

    public static string ComputeSha256Hex(byte[] bytes)
    {
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string DecodeText(byte[] bytes)
    {
        if (bytes.Length == 0)
            return string.Empty;

        // Detect BOMs first
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        try
        {
            var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            return strictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.UTF8.GetString(bytes);
        }
    }

    public TrackedFileRecord RegisterFile(string filePath)
    {
        var normalized = NormalizePath(filePath);
        var fileId = ComputeFileId(normalized);
        var fileName = Path.GetFileName(normalized);

        lock (_sync)
        {
            EnsureFileDirectories(fileId);
            var records = LoadRegistryUnsafe();
            var existing = records.FirstOrDefault(r =>
                string.Equals(r.FullPath, normalized, StringComparison.OrdinalIgnoreCase));

            if (existing is null)
            {
                existing = new TrackedFileRecord
                {
                    FileId = fileId,
                    FullPath = normalized,
                    FileName = fileName,
                    LastOpenedAt = DateTimeOffset.Now
                };
                records.Add(existing);
            }
            else
            {
                existing.FileId = fileId;
                existing.FileName = fileName;
                existing.LastOpenedAt = DateTimeOffset.Now;
            }

            SaveRegistryUnsafe(records);
            return existing;
        }
    }

    public IReadOnlyList<TrackedFileRecord> GetRecentFiles()
    {
        lock (_sync)
        {
            return LoadRegistryUnsafe()
                .OrderByDescending(r => r.LastOpenedAt)
                .ToList();
        }
    }

    public TrackedFileRecord? FindTrackedFileByTitleName(string titleFileName)
    {
        if (string.IsNullOrWhiteSpace(titleFileName))
            return null;

        var cleaned = titleFileName.Trim().TrimStart('*').Trim();
        lock (_sync)
        {
            var records = LoadRegistryUnsafe()
                .OrderByDescending(r => r.LastOpenedAt)
                .ToList();

            var exact = records.FirstOrDefault(r =>
                string.Equals(r.FileName, cleaned, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
                return exact;

            var stemMatch = records.FirstOrDefault(r =>
                string.Equals(Path.GetFileNameWithoutExtension(r.FileName), cleaned, StringComparison.OrdinalIgnoreCase));
            return stemMatch;
        }
    }

    public string GetFileDataDirectory(string filePath)
    {
        var fileId = ComputeFileId(filePath);
        var dir = Path.Combine(FilesRoot, fileId);
        EnsureFileDirectories(fileId);
        return dir;
    }

    public string GetImagesDirectory(string filePath)
    {
        return Path.Combine(GetFileDataDirectory(filePath), "images");
    }

    public VersionEntry? CapturePreviousVersionIfChanged(
        string filePath,
        byte[] previousBytes,
        byte[] newBytes,
        string? note = null,
        DateTimeOffset? timestamp = null)
    {
        var prevHash = ComputeSha256Hex(previousBytes);
        var newHash = ComputeSha256Hex(newBytes);
        if (string.Equals(prevHash, newHash, StringComparison.Ordinal))
            return null;

        var normalized = NormalizePath(filePath);
        var fileId = ComputeFileId(normalized);
        lock (_sync)
        {
            var fileDir = Path.Combine(FilesRoot, fileId);
            var latest = LoadVersionsUnsafe(fileDir)
                .OrderByDescending(v => v.VersionNumber)
                .FirstOrDefault();
            if (latest is not null &&
                string.Equals(latest.Sha256, prevHash, StringComparison.Ordinal) &&
                string.Equals(latest.Note ?? string.Empty, note ?? string.Empty, StringComparison.Ordinal))
            {
                return null;
            }
        }

        return SaveVersionSnapshot(normalized, previousBytes, note, timestamp);
    }

    public VersionEntry SaveVersionSnapshot(
        string filePath,
        byte[] contentBytes,
        string? note = null,
        DateTimeOffset? timestamp = null)
    {
        var record = RegisterFile(filePath);
        var when = timestamp ?? DateTimeOffset.Now;

        lock (_sync)
        {
            var fileDir = Path.Combine(FilesRoot, record.FileId);
            var versionsDir = Path.Combine(fileDir, "versions");
            Directory.CreateDirectory(versionsDir);

            var versions = LoadVersionsUnsafe(fileDir);
            var nextNumber = versions.Count == 0 ? 1 : versions.Max(v => v.VersionNumber) + 1;
            var stamp = when.ToLocalTime().ToString("yyyyMMdd_HHmmss_fff");
            var snapshotName = $"v{nextNumber:D4}_{stamp}.txt";
            var snapshotPath = Path.Combine(versionsDir, snapshotName);

            File.WriteAllBytes(snapshotPath, contentBytes);

            var overlays = LoadOverlaysUnsafe(fileDir);
            string? overlaySnapshotName = null;
            if (overlays.Count > 0)
            {
                overlaySnapshotName = $"v{nextNumber:D4}_{stamp}.overlays.json";
                var overlaySnapshotPath = Path.Combine(versionsDir, overlaySnapshotName);
                File.WriteAllText(overlaySnapshotPath, JsonSerializer.Serialize(overlays, JsonOptions), Encoding.UTF8);
            }

            var decoded = DecodeText(contentBytes);
            var entry = new VersionEntry
            {
                Id = $"v{nextNumber:D4}_{stamp}",
                VersionNumber = nextNumber,
                SavedAt = when,
                Sha256 = ComputeSha256Hex(contentBytes),
                ByteLength = contentBytes.LongLength,
                LineCount = CountLines(decoded),
                Preview = BuildPreview(decoded),
                SnapshotFileName = snapshotName,
                OverlaySnapshotFileName = overlaySnapshotName,
                OverlayCount = overlays.Count,
                Note = note
            };

            versions.Add(entry);
            SaveVersionsUnsafe(fileDir, versions);
            return entry;
        }
    }

    public IReadOnlyList<VersionEntry> GetVersions(string filePath)
    {
        var fileId = ComputeFileId(filePath);
        lock (_sync)
        {
            var fileDir = Path.Combine(FilesRoot, fileId);
            return LoadVersionsUnsafe(fileDir)
                .OrderByDescending(v => v.VersionNumber)
                .ToList();
        }
    }

    public byte[] ReadVersionBytes(string filePath, string versionId)
    {
        var fileId = ComputeFileId(filePath);
        lock (_sync)
        {
            var fileDir = Path.Combine(FilesRoot, fileId);
            var entry = LoadVersionsUnsafe(fileDir).FirstOrDefault(v => v.Id == versionId)
                ?? throw new FileNotFoundException($"Version '{versionId}' not found.");
            var path = Path.Combine(fileDir, "versions", entry.SnapshotFileName);
            return File.ReadAllBytes(path);
        }
    }

    public string ReadVersionText(string filePath, string versionId)
    {
        return DecodeText(ReadVersionBytes(filePath, versionId));
    }

    public List<OverlayItem> ReadVersionOverlays(string filePath, string versionId)
    {
        var fileId = ComputeFileId(filePath);
        lock (_sync)
        {
            var fileDir = Path.Combine(FilesRoot, fileId);
            var entry = LoadVersionsUnsafe(fileDir).FirstOrDefault(v => v.Id == versionId);
            if (entry?.OverlaySnapshotFileName is null)
                return [];

            var path = Path.Combine(fileDir, "versions", entry.OverlaySnapshotFileName);
            if (!File.Exists(path))
                return [];

            var json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<List<OverlayItem>>(json, JsonOptions) ?? [];
        }
    }

    public (byte[] RestoredBytes, List<OverlayItem> RestoredOverlays, VersionEntry? BackupEntry) RestoreVersion(
        string filePath,
        string versionId,
        bool restoreOverlays = true)
    {
        var normalized = NormalizePath(filePath);
        var targetBytes = ReadVersionBytes(normalized, versionId);
        var targetOverlays = ReadVersionOverlays(normalized, versionId);

        VersionEntry? backupEntry = null;
        if (File.Exists(normalized))
        {
            var currentBytes = File.ReadAllBytes(normalized);
            var targetEntry = GetVersions(normalized).FirstOrDefault(v => v.Id == versionId);
            var note = targetEntry is not null
                ? $"สำรองก่อนกู้คืน v{targetEntry.VersionNumber}"
                : "สำรองก่อนกู้คืน";
            backupEntry = CapturePreviousVersionIfChanged(normalized, currentBytes, targetBytes, note);
        }

        File.WriteAllBytes(normalized, targetBytes);

        if (restoreOverlays)
        {
            SaveOverlays(normalized, targetOverlays);
        }

        return (targetBytes, restoreOverlays ? targetOverlays : LoadOverlays(normalized), backupEntry);
    }

    public bool DeleteVersion(string filePath, string versionId)
    {
        var fileId = ComputeFileId(filePath);
        lock (_sync)
        {
            var fileDir = Path.Combine(FilesRoot, fileId);
            var versions = LoadVersionsUnsafe(fileDir);
            var target = versions.FirstOrDefault(v => v.Id == versionId);
            if (target is null)
                return false;

            versions.Remove(target);
            SaveVersionsUnsafe(fileDir, versions);

            var snapPath = Path.Combine(fileDir, "versions", target.SnapshotFileName);
            if (File.Exists(snapPath))
                File.Delete(snapPath);

            if (!string.IsNullOrEmpty(target.OverlaySnapshotFileName))
            {
                var ovPath = Path.Combine(fileDir, "versions", target.OverlaySnapshotFileName);
                if (File.Exists(ovPath))
                    File.Delete(ovPath);
            }

            return true;
        }
    }

    public string SaveImageAssetFromFile(string filePath, string sourceImagePath)
    {
        var ext = Path.GetExtension(sourceImagePath);
        if (string.IsNullOrWhiteSpace(ext))
            ext = ".png";
        var bytes = File.ReadAllBytes(sourceImagePath);
        return SaveImageAssetBytes(filePath, bytes, ext);
    }

    public string SaveImageAssetBytes(string filePath, byte[] imageBytes, string extension = ".png")
    {
        var record = RegisterFile(filePath);
        var cleanExt = extension.StartsWith('.') ? extension.ToLowerInvariant() : "." + extension.ToLowerInvariant();
        var fileName = $"{Guid.NewGuid():N}{cleanExt}";

        lock (_sync)
        {
            var imagesDir = Path.Combine(FilesRoot, record.FileId, "images");
            Directory.CreateDirectory(imagesDir);
            var destPath = Path.Combine(imagesDir, fileName);
            File.WriteAllBytes(destPath, imageBytes);
            return fileName;
        }
    }

    public string ResolveImageAssetPath(string filePath, string imageFileName)
    {
        var fileId = ComputeFileId(filePath);
        return Path.Combine(FilesRoot, fileId, "images", imageFileName);
    }

    public List<OverlayItem> LoadOverlays(string filePath)
    {
        var fileId = ComputeFileId(filePath);
        lock (_sync)
        {
            var fileDir = Path.Combine(FilesRoot, fileId);
            return LoadOverlaysUnsafe(fileDir);
        }
    }

    public void SaveOverlays(string filePath, IEnumerable<OverlayItem> items)
    {
        var record = RegisterFile(filePath);
        lock (_sync)
        {
            var fileDir = Path.Combine(FilesRoot, record.FileId);
            Directory.CreateDirectory(fileDir);
            var path = Path.Combine(fileDir, "overlays.json");
            var list = items.Select(i => i.Clone()).ToList();
            File.WriteAllText(path, JsonSerializer.Serialize(list, JsonOptions), Encoding.UTF8);
        }
    }

    public List<BlinkLink> LoadBlinks(string filePath)
    {
        var fileId = ComputeFileId(filePath);
        lock (_sync)
        {
            var fileDir = Path.Combine(FilesRoot, fileId);
            return LoadBlinksUnsafe(fileDir);
        }
    }

    public void SaveBlinks(string filePath, IEnumerable<BlinkLink> links)
    {
        var record = RegisterFile(filePath);
        lock (_sync)
        {
            var fileDir = Path.Combine(FilesRoot, record.FileId);
            Directory.CreateDirectory(fileDir);
            var path = Path.Combine(fileDir, "blinks.json");
            var list = links.Select(l => l.Clone()).ToList();
            File.WriteAllText(path, JsonSerializer.Serialize(list, JsonOptions), Encoding.UTF8);
        }
    }

    public BlinkLink AddOrUpdateBlink(string filePath, BlinkLink link)
    {
        var record = RegisterFile(filePath);
        var normalizedKeyword = link.Keyword.Trim();
        if (string.IsNullOrEmpty(normalizedKeyword))
            throw new ArgumentException("Blink keyword cannot be empty.", nameof(link));

        lock (_sync)
        {
            var fileDir = Path.Combine(FilesRoot, record.FileId);
            Directory.CreateDirectory(fileDir);
            var list = LoadBlinksUnsafe(fileDir);

            var existing = list.FirstOrDefault(b =>
                b.Id == link.Id ||
                string.Equals(b.Keyword.Trim(), normalizedKeyword, StringComparison.OrdinalIgnoreCase));

            var clone = link.Clone();
            clone.Keyword = normalizedKeyword;

            if (existing is not null)
            {
                clone.Id = existing.Id;
                var idx = list.IndexOf(existing);
                list[idx] = clone;
            }
            else
            {
                list.Insert(0, clone);
            }

            var path = Path.Combine(fileDir, "blinks.json");
            File.WriteAllText(path, JsonSerializer.Serialize(list, JsonOptions), Encoding.UTF8);
            return clone;
        }
    }

    public bool DeleteBlink(string filePath, string blinkId)
    {
        var fileId = ComputeFileId(filePath);
        lock (_sync)
        {
            var fileDir = Path.Combine(FilesRoot, fileId);
            var list = LoadBlinksUnsafe(fileDir);
            var target = list.FirstOrDefault(b => b.Id == blinkId);
            if (target is null)
                return false;

            list.Remove(target);
            var path = Path.Combine(fileDir, "blinks.json");
            File.WriteAllText(path, JsonSerializer.Serialize(list, JsonOptions), Encoding.UTF8);
            return true;
        }
    }

    public BlinkLink? FindMatchingBlink(string filePath, string? selectedText)
    {
        if (string.IsNullOrWhiteSpace(selectedText))
            return null;

        var trimmed = selectedText.Trim();
        var list = LoadBlinks(filePath);

        return list.FirstOrDefault(b =>
            string.Equals(b.Keyword.Trim(), trimmed, StringComparison.OrdinalIgnoreCase));
    }

    public string SaveBlinkFallbackSnapshot(string filePath, string blinkId, string content)
    {
        var record = RegisterFile(filePath);
        lock (_sync)
        {
            var dir = Path.Combine(FilesRoot, record.FileId, "blinks_cache");
            Directory.CreateDirectory(dir);
            var fileName = $"{blinkId}.txt";
            File.WriteAllText(Path.Combine(dir, fileName), content, new UTF8Encoding(false));
            return fileName;
        }
    }

    public string ResolveBlinkFallbackSnapshotPath(string filePath, string fileName)
    {
        var fileId = ComputeFileId(filePath);
        return Path.Combine(FilesRoot, fileId, "blinks_cache", fileName);
    }

    public string GetModelsDirectory()
    {
        var dir = Path.Combine(DataRoot, "models");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public List<VoiceNoteEntry> LoadVoiceNotes(string filePath)
    {
        var fileId = ComputeFileId(filePath);
        lock (_sync)
        {
            var fileDir = Path.Combine(FilesRoot, fileId);
            return LoadVoiceNotesUnsafe(fileDir)
                .OrderByDescending(v => v.CreatedAt)
                .ToList();
        }
    }

    public VoiceNoteEntry SaveVoiceNote(string filePath, string sourceWavPath, VoiceNoteEntry entry)
    {
        var record = RegisterFile(filePath);
        var clone = entry.Clone();
        clone.Attempts ??= [];
        if (string.IsNullOrWhiteSpace(clone.Id))
            clone.Id = Guid.NewGuid().ToString("N")[..12];

        lock (_sync)
        {
            var fileDir = Path.Combine(FilesRoot, record.FileId);
            var voiceDir = Path.Combine(fileDir, "voice");
            Directory.CreateDirectory(voiceDir);

            if (File.Exists(sourceWavPath))
            {
                var stamp = clone.CreatedAt.ToLocalTime().ToString("yyyyMMdd_HHmmss");
                var ext = Path.GetExtension(sourceWavPath);
                if (string.IsNullOrWhiteSpace(ext)) ext = ".wav";
                var audioName = $"voice_{stamp}_{clone.Id}{ext.ToLowerInvariant()}";
                var destPath = Path.Combine(voiceDir, audioName);
                if (!string.Equals(Path.GetFullPath(sourceWavPath), Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase))
                {
                    File.Copy(sourceWavPath, destPath, overwrite: true);
                }
                clone.AudioFileName = audioName;
            }

            var list = LoadVoiceNotesUnsafe(fileDir);
            var idx = list.FindIndex(v => v.Id == clone.Id);
            if (idx >= 0)
                list[idx] = clone;
            else
                list.Insert(0, clone);

            File.WriteAllText(Path.Combine(fileDir, "voice_notes.json"), JsonSerializer.Serialize(list, JsonOptions), Encoding.UTF8);
            return clone;
        }
    }

    public VoiceNoteEntry? AddVoiceTranscriptAttempt(
        string filePath,
        string voiceId,
        VoiceTranscriptAttempt attempt,
        bool appendedToNotepad = false)
    {
        var fileId = ComputeFileId(filePath);
        lock (_sync)
        {
            var fileDir = Path.Combine(FilesRoot, fileId);
            var list = LoadVoiceNotesUnsafe(fileDir);
            var target = list.FirstOrDefault(v => v.Id == voiceId);
            if (target is null)
                return null;

            target.Attempts ??= [];
            if (target.Attempts.Count == 0 &&
                (!string.IsNullOrWhiteSpace(target.Transcript) || !string.IsNullOrWhiteSpace(target.FormattedText)))
            {
                target.Attempts.Add(new VoiceTranscriptAttempt
                {
                    Id = Guid.NewGuid().ToString("N")[..8],
                    CreatedAt = target.CreatedAt,
                    ModelId = target.ModelId,
                    ModelLabel = string.Empty,
                    DeviceUsed = target.DeviceUsed,
                    ElapsedMs = 0,
                    Transcript = target.Transcript,
                    FormattedText = target.FormattedText
                });
            }

            var cloneAttempt = attempt.Clone();
            if (string.IsNullOrWhiteSpace(cloneAttempt.Id))
                cloneAttempt.Id = Guid.NewGuid().ToString("N")[..8];

            target.Attempts.Add(cloneAttempt);
            target.Transcript = cloneAttempt.Transcript;
            target.FormattedText = cloneAttempt.FormattedText;
            target.ModelId = cloneAttempt.ModelId;
            target.DeviceUsed = cloneAttempt.DeviceUsed;
            if (appendedToNotepad)
                target.AppendedToNotepad = true;

            File.WriteAllText(Path.Combine(fileDir, "voice_notes.json"), JsonSerializer.Serialize(list, JsonOptions), Encoding.UTF8);
            return target.Clone();
        }
    }

    public bool DeleteVoiceTranscriptAttempt(string filePath, string voiceId, string attemptId)
    {
        var fileId = ComputeFileId(filePath);
        lock (_sync)
        {
            var fileDir = Path.Combine(FilesRoot, fileId);
            var list = LoadVoiceNotesUnsafe(fileDir);
            var target = list.FirstOrDefault(v => v.Id == voiceId);
            if (target is null)
                return false;

            if (target.Attempts is null || target.Attempts.Count == 0)
            {
                if (attemptId == "legacy")
                {
                    target.Transcript = string.Empty;
                    target.FormattedText = string.Empty;
                    target.ModelId = string.Empty;
                    target.DeviceUsed = string.Empty;
                    File.WriteAllText(Path.Combine(fileDir, "voice_notes.json"), JsonSerializer.Serialize(list, JsonOptions), Encoding.UTF8);
                    return true;
                }
                return false;
            }

            int removed = target.Attempts.RemoveAll(a => a.Id == attemptId);
            if (removed == 0)
                return false;

            if (target.Attempts.Count > 0)
            {
                var latest = target.Attempts[^1];
                target.Transcript = latest.Transcript;
                target.FormattedText = latest.FormattedText;
                target.ModelId = latest.ModelId;
                target.DeviceUsed = latest.DeviceUsed;
            }
            else
            {
                target.Transcript = string.Empty;
                target.FormattedText = string.Empty;
                target.ModelId = string.Empty;
                target.DeviceUsed = string.Empty;
            }

            File.WriteAllText(Path.Combine(fileDir, "voice_notes.json"), JsonSerializer.Serialize(list, JsonOptions), Encoding.UTF8);
            return true;
        }
    }

    public bool DeleteVoiceNote(string filePath, string voiceId)
    {
        var fileId = ComputeFileId(filePath);
        lock (_sync)
        {
            var fileDir = Path.Combine(FilesRoot, fileId);
            var list = LoadVoiceNotesUnsafe(fileDir);
            var target = list.FirstOrDefault(v => v.Id == voiceId);
            if (target is null)
                return false;

            list.Remove(target);
            File.WriteAllText(Path.Combine(fileDir, "voice_notes.json"), JsonSerializer.Serialize(list, JsonOptions), Encoding.UTF8);

            if (!string.IsNullOrWhiteSpace(target.AudioFileName))
            {
                var audioPath = Path.Combine(fileDir, "voice", target.AudioFileName);
                if (File.Exists(audioPath))
                    File.Delete(audioPath);
            }
            return true;
        }
    }

    public string ResolveVoiceAudioPath(string filePath, string audioFileName)
    {
        var fileId = ComputeFileId(filePath);
        return Path.Combine(FilesRoot, fileId, "voice", audioFileName);
    }

    private void EnsureFileDirectories(string fileId)
    {
        var fileDir = Path.Combine(FilesRoot, fileId);
        Directory.CreateDirectory(fileDir);
        Directory.CreateDirectory(Path.Combine(fileDir, "versions"));
        Directory.CreateDirectory(Path.Combine(fileDir, "images"));
    }

    private List<TrackedFileRecord> LoadRegistryUnsafe()
    {
        if (!File.Exists(RegistryPath))
            return [];

        try
        {
            var json = File.ReadAllText(RegistryPath, Encoding.UTF8);
            return JsonSerializer.Deserialize<List<TrackedFileRecord>>(json, JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private void SaveRegistryUnsafe(List<TrackedFileRecord> records)
    {
        File.WriteAllText(RegistryPath, JsonSerializer.Serialize(records, JsonOptions), Encoding.UTF8);
    }

    private static List<VersionEntry> LoadVersionsUnsafe(string fileDir)
    {
        var path = Path.Combine(fileDir, "versions.json");
        if (!File.Exists(path))
            return [];

        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<List<VersionEntry>>(json, JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static void SaveVersionsUnsafe(string fileDir, List<VersionEntry> versions)
    {
        var path = Path.Combine(fileDir, "versions.json");
        File.WriteAllText(path, JsonSerializer.Serialize(versions, JsonOptions), Encoding.UTF8);
    }

    private static List<OverlayItem> LoadOverlaysUnsafe(string fileDir)
    {
        var path = Path.Combine(fileDir, "overlays.json");
        if (!File.Exists(path))
            return [];

        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<List<OverlayItem>>(json, JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static List<BlinkLink> LoadBlinksUnsafe(string fileDir)
    {
        var path = Path.Combine(fileDir, "blinks.json");
        if (!File.Exists(path))
            return [];

        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<List<BlinkLink>>(json, JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static List<VoiceNoteEntry> LoadVoiceNotesUnsafe(string fileDir)
    {
        var path = Path.Combine(fileDir, "voice_notes.json");
        if (!File.Exists(path))
            return [];

        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<List<VoiceNoteEntry>>(json, JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static string SanitizeDirectoryToken(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (invalid.Contains(ch) || char.IsControl(ch))
                sb.Append('_');
            else
                sb.Append(ch);
        }
        return sb.ToString().Trim().Trim('.');
    }

    private static int CountLines(string text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        int lines = 1;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
                lines++;
        }
        return lines;
    }

    private static string BuildPreview(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "(ไฟล์ว่าง)";

        var lines = text
            .Replace("\r\n", "\n")
            .Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .Take(2)
            .ToArray();

        var joined = string.Join(" · ", lines);
        if (joined.Length > 90)
            return joined[..87] + "...";
        return joined;
    }
}
