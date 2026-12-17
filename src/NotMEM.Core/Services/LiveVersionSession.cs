using System;
using System.Linq;
using NotMEM.Core.Models;
using NotMEM.Core.Storage;

namespace NotMEM.Core.Services;

public sealed record CtrlSCaptureResult(VersionEntry? SavedEntry, string StatusMessage);

public sealed class LiveVersionSession
{
    private readonly HistoryStore _store;
    private string? _contextPath;
    private byte[] _baselineBytes = [];

    public string? ContextPath => _contextPath;

    public LiveVersionSession(HistoryStore store)
    {
        _store = store;
    }

    public void SwitchContext(string contextPath, byte[] initialLiveBytes)
    {
        _contextPath = HistoryStore.NormalizePath(contextPath);
        _baselineBytes = initialLiveBytes;
    }

    public void UpdateBaseline(byte[] currentBytes)
    {
        _baselineBytes = currentBytes;
    }

    public CtrlSCaptureResult HandleCtrlS(byte[] currentLiveBytes)
    {
        if (string.IsNullOrWhiteSpace(_contextPath))
            return new CtrlSCaptureResult(null, "ยังไม่พบแท็บ Notepad ที่เปิดอยู่");

        var currentHash = HistoryStore.ComputeSha256Hex(currentLiveBytes);
        var baselineHash = HistoryStore.ComputeSha256Hex(_baselineBytes);
        var versions = _store.GetVersions(_contextPath);
        var latest = versions.FirstOrDefault();

        if (!string.Equals(currentHash, baselineHash, StringComparison.Ordinal))
        {
            // Text changed since baseline: save the OLD version (_baselineBytes) unless already latest
            if (latest is null || !string.Equals(latest.Sha256, baselineHash, StringComparison.Ordinal))
            {
                var savedOld = _store.SaveVersionSnapshot(_contextPath, _baselineBytes);
                _baselineBytes = currentLiveBytes;
                return new CtrlSCaptureResult(savedOld, $"บันทึกเวอร์ชันเก่า v{savedOld.VersionNumber} แล้ว (Ctrl+S)");
            }

            // Old baseline was already saved as the latest version; advance baseline to new saved content
            _baselineBytes = currentLiveBytes;
            return new CtrlSCaptureResult(null, $"บันทึกแล้ว (เวอร์ชันก่อนหน้าอยู่ที่ v{latest.VersionNumber})");
        }

        // Content unchanged from baseline: on very first Ctrl+S for a tab with 0 versions, capture initial v1
        if (versions.Count == 0)
        {
            var initial = _store.SaveVersionSnapshot(_contextPath, currentLiveBytes, note: "เวอร์ชันเริ่มต้น");
            _baselineBytes = currentLiveBytes;
            return new CtrlSCaptureResult(initial, $"บันทึกเวอร์ชันเริ่มต้น v{initial.VersionNumber} แล้ว (Ctrl+S)");
        }

        return new CtrlSCaptureResult(null, $"ไม่มีการเปลี่ยนแปลงจากรอบก่อนหน้า (v{latest!.VersionNumber})");
    }

    public VersionEntry? HandleManualSnapshot(byte[] currentLiveBytes)
    {
        if (string.IsNullOrWhiteSpace(_contextPath))
            return null;

        var saved = _store.SaveVersionSnapshot(_contextPath, currentLiveBytes, note: "บันทึกด้วยตนเอง");
        _baselineBytes = currentLiveBytes;
        return saved;
    }
}
