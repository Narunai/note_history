using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using NotMEM.App.Interop;
using NotMEM.App.Windows;
using NotMEM.Core.Models;
using NotMEM.Core.Services;
using NotMEM.Core.Storage;

namespace NotMEM.App.Services;

public sealed class AppCoordinator : IDisposable
{
    private const double NotepadTopToolbarInset = 80.0;
    private const double NotepadBottomStatusInset = 32.0;

    private readonly string _dataRoot;
    private readonly HistoryStore _store;
    private readonly LiveVersionSession _liveSession;
    private readonly NotepadTracker _tracker;
    private readonly KeyboardHookService _keyboardHook;
    private readonly TrayIconService _trayIcon;
    private readonly RightDockWindow _dockWindow;
    private readonly ImageOverlayWindow _overlayWindow;
    private readonly AudioRecorderService _audioRecorder;
    private readonly LocalTranscriberService _transcriber;
    private readonly DispatcherTimer _backgroundScanTimer;
    private readonly DispatcherTimer _selectionPollTimer;
    private readonly DispatcherTimer _blinkHighlightTimer;
    private readonly DispatcherTimer _recordingUiTimer;

    private FileSaveWatcher? _watcher;
    private System.Media.SoundPlayer? _soundPlayer;
    private string? _trackedFilePath;
    private string? _fallbackOverlayKeyPath;
    private NotepadWindowSnapshot? _lastSnapshot;
    private IntPtr _hiddenForNotepadHwnd;
    private string _lastNonEmptySelection = string.Empty;
    private long _lastSelectionTicks;
    private float _latestMicLevel;
    private bool _isTranscribing;
    private string? _transcribingVoiceId;
    private string? _playingVoiceId;
    private DateTime _playingUntilUtc;
    private System.Collections.Generic.List<BlinkHighlightBox> _lastBlinkHighlights = [];
    private bool _isShuttingDown;

    public AppCoordinator(string dataRoot)
    {
        _dataRoot = dataRoot;
        _store = new HistoryStore(dataRoot);
        _liveSession = new LiveVersionSession(_store);
        _tracker = new NotepadTracker();
        _keyboardHook = new KeyboardHookService(() =>
            _tracker.TargetHandle != IntPtr.Zero &&
            NativeMethods.GetForegroundWindow() == _tracker.TargetHandle);
        _trayIcon = new TrayIconService();
        _dockWindow = new RightDockWindow();
        _overlayWindow = new ImageOverlayWindow();
        _audioRecorder = new AudioRecorderService();
        _transcriber = new LocalTranscriberService(AppContext.BaseDirectory, _store.GetModelsDirectory());
        _backgroundScanTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _backgroundScanTimer.Tick += OnBackgroundScanTick;

        _selectionPollTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(180)
        };
        _selectionPollTimer.Tick += OnSelectionPollTick;

        _blinkHighlightTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(260)
        };
        _blinkHighlightTimer.Tick += (_, _) => RefreshBlinkHighlights();

        _recordingUiTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(120)
        };
        _recordingUiTimer.Tick += (_, _) =>
        {
            if (_audioRecorder.IsRecording)
                _dockWindow.SetRecordingState(true, _audioRecorder.Elapsed, _latestMicLevel);
        };

        WireEvents();
        RefreshVoiceEngineStatusUi();
        _keyboardHook.Start();
        _backgroundScanTimer.Start();
        _selectionPollTimer.Start();
        _blinkHighlightTimer.Start();

        // Pre-warm local OpenVINO Whisper pipeline quietly in background when ready
        _ = PreWarmVoiceWorkerAsync();
    }

    public async Task StartAsync(string[] args)
    {
        TerminatePreviousInstances();

        string? initialFile = args.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a));

        if (!string.IsNullOrWhiteSpace(initialFile))
        {
            var full = Path.GetFullPath(initialFile);
            if (!File.Exists(full))
            {
                var dir = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllText(full, string.Empty, new UTF8Encoding(false));
            }

            await OpenFileInNotepadAsync(full);
            return;
        }

        // If Notepad is already open on desktop, attach to it immediately;
        // otherwise remain running quietly in the System Tray waiting for Notepad to open.
        var existingNotepads = NotepadTracker.FindAllNotepadWindows();
        if (existingNotepads.Count > 0)
        {
            await AttachToExistingNotepadAsync(existingNotepads[0].Handle, existingNotepads[0].Title, bringToFront: true);
        }
        else
        {
            _trayIcon.UpdateTooltip("NotMEM — ทำงานเบื้องหลัง (รอเปิด Notepad)");
        }
    }

    private async Task AttachToExistingNotepadAsync(IntPtr hwnd, string title, bool bringToFront)
    {
        _hiddenForNotepadHwnd = IntPtr.Zero;

        if (bringToFront)
        {
            NativeMethods.RestoreAndActivateWindow(hwnd);
            for (int i = 0; i < 10 && NativeMethods.IsIconic(hwnd); i++)
            {
                await Task.Delay(50);
            }
        }

        ShowWrapperWindows();
        if (bringToFront)
            _dockWindow.Activate();

        _tracker.Attach(hwnd);
        _tracker.ForceRefresh();

        var titleName = NotepadTracker.ParseFileNameFromNotepadTitle(title);
        TryAutoMatchTitleFile(titleName);
        if (_trackedFilePath is null)
        {
            SetUnlinkedContext(titleName);
        }
    }

    private static void TerminatePreviousInstances()
    {
        try
        {
            int myPid = Environment.ProcessId;
            foreach (var proc in Process.GetProcessesByName("NotMEM"))
            {
                if (proc.Id == myPid)
                    continue;
                try { proc.Kill(); } catch { }
            }
        }
        catch
        {
        }
    }

    private void WireEvents()
    {
        _tracker.LayoutUpdated += OnNotepadLayoutUpdated;
        _tracker.TitleFileNameChanged += OnNotepadTitleChanged;
        _tracker.ForegroundChanged += OnForegroundChanged;
        _tracker.NotepadClosed += DetachToBackground;
        _keyboardHook.CtrlSPressed += OnCtrlSPressedInNotepad;

        _trayIcon.OpenOrExpandRequested += async () => await HandleTrayActivateAsync();
        _trayIcon.VoiceRecordToggleRequested += async () =>
        {
            await HandleTrayActivateAsync();
            _dockWindow.ShowVoiceTab();
            await ToggleVoiceRecordingAsync();
        };
        _trayIcon.OpenFileDialogRequested += async () => await PromptAndOpenFileAsync();
        _trayIcon.PasteImageRequested += PasteImageFromClipboard;
        _trayIcon.ToggleOverlaysRequested += () =>
        {
            bool next = !_dockWindow.IsOverlaysVisible;
            _dockWindow.SetOverlaysVisibleState(next);
            _overlayWindow.SetAllVisible(next);
            _trayIcon.UpdateOverlayMenuText(next);
        };
        _trayIcon.OpenDataFolderRequested += OpenDataFolder;
        _trayIcon.ExitRequested += Shutdown;

        _dockWindow.ExpandStateChanged += () =>
        {
            if (_lastSnapshot is not null)
                ApplyWindowPositions(_lastSnapshot);
        };
        _dockWindow.OpenFileRequested += async () => await PromptAndOpenFileAsync();
        _dockWindow.OpenDataFolderRequested += OpenDataFolder;
        _dockWindow.ManualSnapshotRequested += TakeManualSnapshot;
        _dockWindow.AddImageFromFileRequested += AddImageFromFilePicker;
        _dockWindow.PasteImageRequested += PasteImageFromClipboard;
        _dockWindow.ToggleOverlaysVisibilityRequested += visible =>
        {
            _overlayWindow.SetAllVisible(visible);
            _trayIcon.UpdateOverlayMenuText(visible);
        };
        _dockWindow.FileDropped += async path => await OpenFileInNotepadAsync(path);
        _dockWindow.ImageFileDropped += AddImageFromPath;

        _dockWindow.ReadVersionTextRequested += entry =>
        {
            try { return _store.ReadVersionText(ActiveContextPath, entry.Id); }
            catch { return "(ไม่สามารถอ่านไฟล์เวอร์ชันนี้ได้)"; }
        };
        _dockWindow.CopyVersionRequested += CopyVersionToClipboard;
        _dockWindow.RestoreVersionRequested += RestoreVersion;
        _dockWindow.DeleteVersionRequested += DeleteVersion;

        _dockWindow.SelectOverlayRequested += id => _overlayWindow.SelectById(id);
        _dockWindow.ToggleLockOverlayRequested += id => _overlayWindow.ToggleLockById(id);
        _dockWindow.ResetRotationOverlayRequested += id => _overlayWindow.ResetRotationById(id);
        _dockWindow.DeleteOverlayRequested += id => _overlayWindow.DeleteById(id);
        _dockWindow.CreateBlinkRequested += () => OpenCreateBlinkDialog();
        _dockWindow.NavigateBlinkRequested += async link => await NavigateBlinkAsync(link);
        _dockWindow.DeleteBlinkRequested += DeleteBlink;
        _dockWindow.VoiceRecordToggleRequested += async () => await ToggleVoiceRecordingAsync();
        _dockWindow.VoiceCancelRequested += async () => await CancelVoiceRecordingAsync();
        _dockWindow.ImportAudioRequested += async () => await ImportAudioOnlyAsync();
        _dockWindow.InstallVoiceModelRequested += async () => await InstallSelectedVoiceModelAsync();
        _dockWindow.VoiceModelChanged += _ => RefreshVoiceEngineStatusUi();
        _dockWindow.VoiceDeviceChanged += _ => RefreshVoiceEngineStatusUi();
        _dockWindow.PlayVoiceNoteRequested += PlayVoiceNote;
        _dockWindow.TranscribeVoiceNoteRequested += async entry => await TranscribeVoiceNoteAsync(entry);
        _dockWindow.CopyVoiceAttemptRequested += CopyVoiceAttempt;
        _dockWindow.AppendVoiceAttemptRequested += async (entry, attempt) => await AppendVoiceAttemptAsync(entry, attempt);
        _dockWindow.DeleteVoiceAttemptRequested += DeleteVoiceAttempt;
        _dockWindow.DeleteVoiceNoteRequested += DeleteVoiceNote;
        _dockWindow.CloseWrapperRequested += HideWrapperToTray;

        _audioRecorder.LevelChanged += level => _latestMicLevel = level;
        _audioRecorder.RecordingError += err =>
        {
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                _recordingUiTimer.Stop();
                _dockWindow.SetRecordingState(false, TimeSpan.Zero);
                _dockWindow.ShowStatus($"ไมโครโฟนขัดข้อง: {err}");
            });
        };
        _transcriber.StatusChanged += msg =>
        {
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                _dockWindow.UpdateVoiceModelStatus(
                    _transcriber.IsRuntimeReady() && _transcriber.IsModelDownloaded(_dockWindow.SelectedVoiceModel),
                    msg);
                _dockWindow.ShowStatus(msg, isHighlight: true);
            });
        };
        _dockWindow.Activated += (_, _) =>
        {
            if (_tracker.TargetHandle != IntPtr.Zero && NativeMethods.IsIconic(_tracker.TargetHandle))
            {
                NativeMethods.RestoreAndActivateWindow(_tracker.TargetHandle);
            }
        };

        _overlayWindow.OverlaysChanged += OnOverlaysChanged;
        _overlayWindow.ReturnFocusToNotepadRequested += FocusNotepad;
        _overlayWindow.CreateBlinkFromSelectionRequested += kw => OpenCreateBlinkDialog(kw);
        _overlayWindow.NavigateBlinkRequested += async link => await NavigateBlinkAsync(link);
    }

    private void ShowWrapperWindows()
    {
        if (!_overlayWindow.IsVisible)
            _overlayWindow.Show();
        if (!_dockWindow.IsVisible)
            _dockWindow.Show();
    }

    private async Task OpenFileInNotepadAsync(string filePath)
    {
        _hiddenForNotepadHwnd = IntPtr.Zero;
        var full = HistoryStore.NormalizePath(filePath);
        ShowWrapperWindows();
        BindTrackedFile(full);

        var hwnd = await _tracker.LaunchAndAttachAsync(full);
        if (hwnd == IntPtr.Zero)
        {
            MessageBox.Show("ไม่พบหน้าต่าง Windows Notepad ที่เปิดขึ้น", "NotMEM", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else
        {
            NativeMethods.RestoreAndActivateWindow(hwnd);
            _tracker.ForceRefresh();
            _dockWindow.ShowStatus($"กำลังติดตาม: {Path.GetFileName(full)} (กด Ctrl+S เพื่อเก็บเวอร์ชัน)");
        }
    }

    private async Task PromptAndOpenFileAsync()
    {
        var dlg = new StartupDialog(_store.GetRecentFiles(), _dataRoot);
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.SelectedFilePath))
        {
            await OpenFileInNotepadAsync(dlg.SelectedFilePath);
        }
    }

    private void BindTrackedFile(string filePath)
    {
        var normalized = HistoryStore.NormalizePath(filePath);
        if (string.Equals(_trackedFilePath, normalized, StringComparison.OrdinalIgnoreCase) && _watcher is not null)
            return;

        _watcher?.Dispose();
        _watcher = null;

        _trackedFilePath = normalized;
        _fallbackOverlayKeyPath = null;
        _store.RegisterFile(normalized);

        _watcher = new FileSaveWatcher(_store, normalized, debounceMs: 220);
        _watcher.VersionCaptured += entry =>
        {
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (File.Exists(normalized))
                {
                    try { _liveSession.UpdateBaseline(File.ReadAllBytes(normalized)); } catch { }
                }
                RefreshHistoryUi();
                _dockWindow.ShowStatus($"บันทึกเวอร์ชันเก่า v{entry.VersionNumber} แล้ว (Ctrl+S)", isHighlight: true);
            });
        };

        var initialBytes = File.Exists(normalized) ? File.ReadAllBytes(normalized) : (ReadLiveEditorBytes() ?? []);
        _liveSession.SwitchContext(normalized, initialBytes);

        _dockWindow.SetTrackedFileDisplay(normalized);
        RefreshHistoryUi();
        ReloadOverlaysForActiveContext();
        RefreshBlinksUi();
        RefreshVoiceNotesUi();
        _dockWindow.ShowStatus($"พร้อมติดตาม Ctrl+S · {Path.GetFileName(normalized)}");
        _trayIcon.UpdateTooltip($"NotMEM — {Path.GetFileName(normalized)}");
    }

    private void SetUnlinkedContext(string? titleName)
    {
        _watcher?.Dispose();
        _watcher = null;
        _trackedFilePath = null;

        var safeName = string.IsNullOrWhiteSpace(titleName)
            ? "_unsaved_notepad.txt"
            : $"_unlinked_{SanitizeFileToken(titleName)}";
        _fallbackOverlayKeyPath = Path.Combine(_dataRoot, "unlinked", safeName);

        var liveBytes = ReadLiveEditorBytes() ?? [];
        _liveSession.SwitchContext(_fallbackOverlayKeyPath, liveBytes);

        _dockWindow.SetTrackedFileDisplay(null, titleName);
        RefreshHistoryUi();
        ReloadOverlaysForActiveContext();
        RefreshBlinksUi();
        RefreshVoiceNotesUi();
        var displayName = string.IsNullOrWhiteSpace(titleName) ? "แท็บปัจจุบัน" : titleName;
        _dockWindow.ShowStatus($"พร้อมเก็บเวอร์ชัน Ctrl+S · {displayName}");
        _trayIcon.UpdateTooltip($"NotMEM — {displayName}");
    }

    private string ActiveContextPath =>
        _trackedFilePath ?? _fallbackOverlayKeyPath ?? Path.Combine(_dataRoot, "unlinked", "_default.txt");

    private static string SanitizeFileToken(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
            sb.Append(invalid.Contains(ch) ? '_' : ch);
        return sb.ToString().Trim();
    }

    private byte[]? ReadLiveEditorBytes()
    {
        var text = _tracker.ReadActiveEditorText();
        if (text is null)
            return null;

        // Normalize RichEdit CR-only line breaks to standard Windows CRLF
        var normalized = text.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\r\n");
        return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(normalized);
    }

    private void OnCtrlSPressedInNotepad()
    {
        var liveBytes = ReadLiveEditorBytes();
        if (liveBytes is null)
        {
            _watcher?.PollNow();
            return;
        }

        // Ensure context is synced to current tab title before saving
        var title = NativeMethods.ReadWindowTitle(_tracker.TargetHandle);
        var parsedName = NotepadTracker.ParseFileNameFromNotepadTitle(title);
        if (_liveSession.ContextPath is null)
        {
            SetUnlinkedContext(parsedName);
        }

        var result = _liveSession.HandleCtrlS(liveBytes);

        // If a disk FileSaveWatcher is also active for this file, sync its baseline slightly after Notepad writes
        if (_watcher is not null)
        {
            var watcherRef = _watcher;
            _ = Task.Delay(350).ContinueWith(_ => watcherRef.UpdateBaselineFromDisk());
        }

        RefreshHistoryUi();
        _dockWindow.ShowStatus(result.StatusMessage, isHighlight: result.SavedEntry is not null);
    }

    private void TryAutoMatchTitleFile(string? parsedFileName)
    {
        if (string.IsNullOrWhiteSpace(parsedFileName))
            return;

        var resolved = RecentFileResolver.ResolveFilePath(parsedFileName, _store);
        if (resolved is not null && File.Exists(resolved))
        {
            BindTrackedFile(resolved);
        }
    }

    private void OnNotepadTitleChanged(string? parsedFileName)
    {
        if (_trackedFilePath is not null && !string.IsNullOrWhiteSpace(parsedFileName))
        {
            var currentName = Path.GetFileName(_trackedFilePath);
            var currentStem = Path.GetFileNameWithoutExtension(_trackedFilePath);
            if (string.Equals(currentName, parsedFileName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(currentStem, parsedFileName, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        // User switched tabs in Windows 11 Notepad: match tracked/Recent file or switch live tab context!
        if (!string.IsNullOrWhiteSpace(parsedFileName))
        {
            var resolved = RecentFileResolver.ResolveFilePath(parsedFileName, _store);
            if (resolved is not null && File.Exists(resolved))
            {
                BindTrackedFile(resolved);
                return;
            }
        }

        SetUnlinkedContext(parsedFileName);
    }

    private void OnForegroundChanged(IntPtr fg)
    {
        if (fg == _tracker.TargetHandle)
        {
            // User clicked back into Notepad to type: hide selection handles & floating menu so text is unobstructed
            _overlayWindow.ClearSelection();
        }
    }

    private void OnNotepadLayoutUpdated(NotepadWindowSnapshot snapshot)
    {
        _lastSnapshot = snapshot;

        if (!snapshot.IsVisibleAndRestored || snapshot.Handle == _hiddenForNotepadHwnd)
        {
            if (_overlayWindow.IsVisible) _overlayWindow.Hide();
            if (_dockWindow.IsVisible) _dockWindow.Hide();
            return;
        }

        ShowWrapperWindows();
        ApplyWindowPositions(snapshot);
        NotepadTracker.SyncZOrder(snapshot.Handle, _overlayWindow.Hwnd, _dockWindow.Hwnd);
        RefreshBlinkHighlights();
    }

    private async void OnBackgroundScanTick(object? sender, EventArgs e)
    {
        if (_isShuttingDown)
            return;

        if (_tracker.TargetHandle == IntPtr.Zero)
        {
            var notepads = NotepadTracker.FindAllNotepadWindows();
            var candidate = notepads.FirstOrDefault(w => w.Handle != _hiddenForNotepadHwnd);
            if (candidate.Handle != IntPtr.Zero)
            {
                await AttachToExistingNotepadAsync(candidate.Handle, candidate.Title, bringToFront: false);
            }
            return;
        }

        // If user switches focus to another Notepad window, follow that active Notepad window automatically
        var fg = NativeMethods.GetForegroundWindow();
        if (fg != IntPtr.Zero &&
            fg != _tracker.TargetHandle &&
            fg != _hiddenForNotepadHwnd &&
            NativeMethods.IsWindowVisible(fg) &&
            string.Equals(NativeMethods.ReadClassName(fg), "Notepad", StringComparison.OrdinalIgnoreCase))
        {
            var title = NativeMethods.ReadWindowTitle(fg);
            await AttachToExistingNotepadAsync(fg, title, bringToFront: false);
        }
    }

    private async Task HandleTrayActivateAsync()
    {
        _hiddenForNotepadHwnd = IntPtr.Zero;

        if (_tracker.TargetHandle != IntPtr.Zero && NativeMethods.IsWindow(_tracker.TargetHandle))
        {
            NativeMethods.RestoreAndActivateWindow(_tracker.TargetHandle);
            ShowWrapperWindows();
            _dockWindow.SetExpanded(true);
            _tracker.ForceRefresh();
            _dockWindow.Activate();
            return;
        }

        var existing = NotepadTracker.FindAllNotepadWindows();
        if (existing.Count > 0)
        {
            await AttachToExistingNotepadAsync(existing[0].Handle, existing[0].Title, bringToFront: true);
            _dockWindow.SetExpanded(true);
            return;
        }

        await PromptAndOpenFileAsync();
    }

    private void HideWrapperToTray()
    {
        _hiddenForNotepadHwnd = _tracker.TargetHandle;
        if (_overlayWindow.IsVisible) _overlayWindow.Hide();
        if (_dockWindow.IsVisible) _dockWindow.Hide();
        _trayIcon.UpdateTooltip("NotMEM — ซ่อนอยู่ในถาดระบบ (คลิกไอคอนเพื่อเปิดกลับ)");
    }

    private void DetachToBackground()
    {
        _watcher?.Dispose();
        _watcher = null;
        _trackedFilePath = null;
        _fallbackOverlayKeyPath = null;
        _lastSnapshot = null;
        _hiddenForNotepadHwnd = IntPtr.Zero;

        if (_overlayWindow.IsVisible) _overlayWindow.Hide();
        if (_dockWindow.IsVisible) _dockWindow.Hide();
        _overlayWindow.HideBlinkPill();
        _lastBlinkHighlights = [];
        _overlayWindow.UpdateBlinkHighlights([]);

        _trayIcon.UpdateTooltip("NotMEM — ทำงานเบื้องหลัง (รอเปิด Notepad)");
    }

    private void OnSelectionPollTick(object? sender, EventArgs e)
    {
        if (_isShuttingDown || _tracker.TargetHandle == IntPtr.Zero || !_overlayWindow.IsVisible)
            return;

        var fg = NativeMethods.GetForegroundWindow();
        if (fg != _tracker.TargetHandle)
        {
            if (fg != _overlayWindow.Hwnd)
                _overlayWindow.HideBlinkPill();
            return;
        }

        var sel = NotepadUiaService.GetSelectionInfo(_tracker.TargetHandle, _tracker.GetActiveEditorHandle());
        var text = sel.SelectedText.Trim();

        if (string.IsNullOrWhiteSpace(text))
        {
            // Check if the user placed the caret directly inside one of the colored Blink words!
            if (sel.CaretBoundsDip is { } caret)
            {
                var hit = _lastBlinkHighlights.FirstOrDefault(b =>
                    caret.X + caret.Width >= b.ScreenBoundsDip.X - 2 &&
                    caret.X <= b.ScreenBoundsDip.Right + 2 &&
                    caret.Y + caret.Height >= b.ScreenBoundsDip.Y - 2 &&
                    caret.Y <= b.ScreenBoundsDip.Bottom + 2);
                if (hit is not null)
                {
                    _overlayWindow.UpdateBlinkPill(hit.Link.Keyword, hit.Link, hit.ScreenBoundsDip);
                    return;
                }
            }

            _overlayWindow.HideBlinkPill();
            return;
        }

        if (text.Length > 150 || text.Contains('\n') || text.Contains('\r'))
        {
            _overlayWindow.HideBlinkPill();
            return;
        }

        _lastNonEmptySelection = text;
        _lastSelectionTicks = Environment.TickCount64;

        var matched = _store.FindMatchingBlink(ActiveContextPath, text);
        _overlayWindow.UpdateBlinkPill(text, matched, sel.ScreenBoundsDip);
    }

    private void RefreshBlinkHighlights()
    {
        if (_isShuttingDown || _tracker.TargetHandle == IntPtr.Zero || !_overlayWindow.IsVisible)
        {
            _lastBlinkHighlights = [];
            _overlayWindow.UpdateBlinkHighlights([]);
            return;
        }

        var blinks = _store.LoadBlinks(ActiveContextPath);
        if (blinks.Count == 0)
        {
            _lastBlinkHighlights = [];
            _overlayWindow.UpdateBlinkHighlights([]);
            return;
        }

        _lastBlinkHighlights = NotepadUiaService.FindVisibleBlinkHighlights(_tracker.TargetHandle, blinks);
        _overlayWindow.UpdateBlinkHighlights(_lastBlinkHighlights);
    }

    private void RefreshBlinksUi()
    {
        var blinks = _store.LoadBlinks(ActiveContextPath);
        _dockWindow.UpdateBlinksList(blinks);
        RefreshBlinkHighlights();
    }

    private void OpenCreateBlinkDialog(string? prefilledKeyword = null)
    {
        string initialKeyword = !string.IsNullOrWhiteSpace(prefilledKeyword) ? prefilledKeyword.Trim() : string.Empty;
        if (string.IsNullOrEmpty(initialKeyword) && _tracker.TargetHandle != IntPtr.Zero)
        {
            var sel = NotepadUiaService.GetSelectionInfo(_tracker.TargetHandle, _tracker.GetActiveEditorHandle());
            if (!string.IsNullOrWhiteSpace(sel.SelectedText))
                initialKeyword = sel.SelectedText.Trim();
        }
        if (string.IsNullOrEmpty(initialKeyword) && Environment.TickCount64 - _lastSelectionTicks < 10_000)
        {
            initialKeyword = _lastNonEmptySelection;
        }

        if (initialKeyword.Length > 150)
            initialKeyword = initialKeyword[..150];

        var options = new System.Collections.Generic.List<BlinkTargetOptionVm>();
        var openTabs = NotepadUiaService.GetOpenTabs(_tracker.TargetHandle);

        foreach (var tab in openTabs)
        {
            var resolved = RecentFileResolver.ResolveFilePath(tab.TabTitle, _store);
            options.Add(new BlinkTargetOptionVm
            {
                TabName = tab.TabTitle,
                FilePath = resolved,
                IsCurrentlyOpen = true
            });
        }

        foreach (var rec in _store.GetRecentFiles())
        {
            if (!File.Exists(rec.FullPath))
                continue;
            bool alreadyInTabs = options.Any(o =>
                string.Equals(o.FilePath, rec.FullPath, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(o.TabName, rec.FileName, StringComparison.OrdinalIgnoreCase));
            if (!alreadyInTabs)
            {
                options.Add(new BlinkTargetOptionVm
                {
                    TabName = rec.FileName,
                    FilePath = rec.FullPath,
                    IsCurrentlyOpen = false
                });
            }
        }

        var dlg = new BlinkTargetDialog(initialKeyword, options);
        if (dlg.ShowDialog() != true || dlg.SelectedTarget is null)
            return;

        var target = dlg.SelectedTarget;
        var link = new BlinkLink
        {
            Keyword = dlg.Keyword,
            TargetTabName = target.TabName,
            TargetFilePath = target.FilePath
        };

        var saved = _store.AddOrUpdateBlink(ActiveContextPath, link);
        RefreshBlinksUi();
        _dockWindow.ShowBlinkTab();
        _dockWindow.ShowStatus($"ผูก Blink '{saved.Keyword}' → {saved.TargetTabName} แล้ว", isHighlight: true);
    }

    private async Task NavigateBlinkAsync(BlinkLink link)
    {
        // 1. Try switching directly to the open Notepad tab if still open
        if (_tracker.TargetHandle != IntPtr.Zero &&
            NotepadUiaService.TryActivateTab(_tracker.TargetHandle, link.TargetTabName))
        {
            _dockWindow.ShowStatus($"สลับไปยังแท็บ {link.TargetTabName} แล้ว", isHighlight: true);
            return;
        }

        // 2. If closed (or not in this Notepad window), open the real file on disk in Notepad
        string? fileToOpen = !string.IsNullOrWhiteSpace(link.TargetFilePath) && File.Exists(link.TargetFilePath)
            ? link.TargetFilePath
            : RecentFileResolver.ResolveFilePath(link.TargetTabName, _store);

        if (!string.IsNullOrWhiteSpace(fileToOpen) && File.Exists(fileToOpen))
        {
            if (!string.Equals(link.TargetFilePath, fileToOpen, StringComparison.OrdinalIgnoreCase))
            {
                link.TargetFilePath = fileToOpen;
                _store.AddOrUpdateBlink(ActiveContextPath, link);
                RefreshBlinksUi();
            }

            await OpenFileInNotepadAsync(fileToOpen);
            _dockWindow.ShowStatus($"เปิด Notepad: {Path.GetFileName(fileToOpen)} แล้ว", isHighlight: true);
            return;
        }

        // 3. Fallback: check if we have saved version history for that unlinked tab name
        var unlinkedTabKey = Path.Combine(_dataRoot, "unlinked", $"_unlinked_{SanitizeFileToken(link.TargetTabName)}");
        var unlinkedVersions = _store.GetVersions(unlinkedTabKey);
        if (unlinkedVersions.Count > 0)
        {
            var latestText = _store.ReadVersionText(unlinkedTabKey, unlinkedVersions[0].Id);
            var reopenDir = Path.Combine(_dataRoot, "reopened");
            Directory.CreateDirectory(reopenDir);
            var safeName = SanitizeFileToken(link.TargetTabName);
            if (!safeName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                safeName += ".txt";
            var reopenPath = Path.Combine(reopenDir, safeName);
            File.WriteAllText(reopenPath, latestText, new UTF8Encoding(false));

            await OpenFileInNotepadAsync(reopenPath);
            _dockWindow.ShowStatus($"เปิดแท็บที่เคยบันทึกไว้: {safeName}", isHighlight: true);
            return;
        }

        // 4. Ask user once to locate the closed file if it was never tracked/saved in Recent
        var dlg = new OpenFileDialog
        {
            Title = $"ไม่พบไฟล์ของแท็บ '{link.TargetTabName}' — เลือกไฟล์เพื่อเปิดและจำตำแหน่ง",
            Filter = "Text Files (*.txt;*.md;*.log;*.csv;*.json)|*.txt;*.md;*.log;*.csv;*.json|All Files (*.*)|*.*"
        };

        if (dlg.ShowDialog() == true && File.Exists(dlg.FileName))
        {
            link.TargetFilePath = dlg.FileName;
            _store.AddOrUpdateBlink(ActiveContextPath, link);
            RefreshBlinksUi();
            await OpenFileInNotepadAsync(dlg.FileName);
        }
    }

    private void DeleteBlink(string blinkId)
    {
        if (_store.DeleteBlink(ActiveContextPath, blinkId))
        {
            RefreshBlinksUi();
            _dockWindow.ShowStatus("ลบ Blink แล้ว");
        }
    }

    private void RefreshVoiceNotesUi()
    {
        var notes = _store.LoadVoiceNotes(ActiveContextPath);
        _dockWindow.UpdateVoiceNotesList(notes, _transcribingVoiceId);
    }

    private void RefreshVoiceEngineStatusUi()
    {
        var model = _dockWindow.SelectedVoiceModel;
        var dev = _dockWindow.SelectedVoiceDevice;
        bool runtimeOk = _transcriber.IsRuntimeReady();
        bool modelOk = _transcriber.IsModelDownloaded(model);

        if (runtimeOk && modelOk)
        {
            var devLabel = _transcriber.ActiveDevice ?? dev;
            _dockWindow.UpdateVoiceModelStatus(true, $"Offline พร้อมใช้ ({devLabel}) · {model.FolderName}");
        }
        else if (!runtimeOk)
        {
            _dockWindow.UpdateVoiceModelStatus(false, "กด 'ติดตั้งโมเดล' เพื่อติดตั้ง OpenVINO (~1.6 GB)");
        }
        else
        {
            _dockWindow.UpdateVoiceModelStatus(false, $"ยังไม่ได้โหลด {model.FolderName} ({model.SizeHint})");
        }
    }

    private async Task PreWarmVoiceWorkerAsync()
    {
        try
        {
            await Task.Delay(2500);
            var model = _dockWindow.SelectedVoiceModel;
            var dev = _dockWindow.SelectedVoiceDevice;
            if (_isShuttingDown || !_transcriber.IsRuntimeReady() || !_transcriber.IsModelDownloaded(model))
                return;

            var active = await _transcriber.EnsureWorkerInitializedAsync(model, dev);
            await Application.Current.Dispatcher.InvokeAsync(() =>
                _dockWindow.UpdateVoiceModelStatus(true, $"พร้อมถอดเสียง Offline ({active})"));
        }
        catch
        {
        }
    }

    private async Task InstallSelectedVoiceModelAsync()
    {
        var model = _dockWindow.SelectedVoiceModel;
        var dev = _dockWindow.SelectedVoiceDevice;
        _dockWindow.SetVoiceSetupBusy(true, $"กำลังเตรียมติดตั้ง {model.FolderName}...");
        try
        {
            await _transcriber.EnsureRuntimeAndModelAsync(model);
            var used = await _transcriber.EnsureWorkerInitializedAsync(model, dev);
            _dockWindow.UpdateVoiceModelStatus(true, $"พร้อมใช้บน {used} (Offline 100%)");
            _dockWindow.ShowStatus($"ติดตั้งโมเดล {model.FolderName} บน {used} สำเร็จ", isHighlight: true);
        }
        catch (Exception ex)
        {
            _dockWindow.UpdateVoiceModelStatus(false, $"ติดตั้งไม่สำเร็จ: {ex.Message}");
            MessageBox.Show($"ติดตั้งโมเดลไม่สำเร็จ:\n{ex.Message}", "NotMEM", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _dockWindow.SetVoiceSetupBusy(false);
            RefreshVoiceEngineStatusUi();
        }
    }

    private async Task ToggleVoiceRecordingAsync()
    {
        if (_audioRecorder.IsRecording)
        {
            await StopAndSaveRecordingAsync();
            return;
        }

        try
        {
            var tempDir = Path.Combine(_dataRoot, "temp");
            Directory.CreateDirectory(tempDir);
            var wavPath = Path.Combine(tempDir, $"rec_{DateTime.Now:yyyyMMdd_HHmmss_fff}.wav");

            _latestMicLevel = 0f;
            _audioRecorder.StartRecording(wavPath);
            _recordingUiTimer.Start();
            _dockWindow.SetRecordingState(true, TimeSpan.Zero, 0f);
            _dockWindow.ShowStatus("กำลังอัดเสียง... กดหยุดเพื่อบันทึกไฟล์เสียงไว้ก่อน (ยังไม่ถอดเสียง)", isHighlight: true);
        }
        catch (Exception ex)
        {
            _recordingUiTimer.Stop();
            _dockWindow.SetRecordingState(false, TimeSpan.Zero);
            MessageBox.Show($"ไม่สามารถเริ่มอัดเสียงได้:\n{ex.Message}", "NotMEM", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task CancelVoiceRecordingAsync()
    {
        _recordingUiTimer.Stop();
        await _audioRecorder.CancelRecordingAsync();
        _dockWindow.SetRecordingState(false, TimeSpan.Zero);
        _dockWindow.ShowStatus("ยกเลิกการอัดเสียงแล้ว");
    }

    private async Task StopAndSaveRecordingAsync()
    {
        var elapsed = _audioRecorder.Elapsed;
        _recordingUiTimer.Stop();
        var wavPath = await _audioRecorder.StopRecordingAsync();
        _dockWindow.SetRecordingState(false, TimeSpan.Zero);

        if (string.IsNullOrWhiteSpace(wavPath) || !File.Exists(wavPath))
            return;

        string targetContextPath = ActiveContextPath;
        try
        {
            double duration = ReadWavDurationSeconds(wavPath);
            if (duration <= 0)
                duration = elapsed.TotalSeconds;

            _store.SaveVoiceNote(targetContextPath, wavPath, new VoiceNoteEntry
            {
                CreatedAt = DateTimeOffset.Now,
                DurationSeconds = duration
            });

            if (string.Equals(targetContextPath, ActiveContextPath, StringComparison.OrdinalIgnoreCase))
            {
                RefreshVoiceNotesUi();
            }

            _dockWindow.ShowVoiceTab();
            _dockWindow.ShowStatus(
                $"บันทึกเสียงแล้ว ({Math.Max(1, (int)Math.Round(duration))} วิ) — เลือกโมเดลแล้วกด 'ถอดเสียง' เพื่อเทียบคุณภาพ",
                isHighlight: true);
        }
        catch (Exception ex)
        {
            _dockWindow.ShowStatus($"บันทึกไฟล์เสียงไม่สำเร็จ: {ex.Message}");
            MessageBox.Show($"บันทึกไฟล์เสียงไม่สำเร็จ:\n{ex.Message}", "NotMEM", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (File.Exists(wavPath))
            {
                try { File.Delete(wavPath); } catch { }
            }
        }
    }

    private async Task ImportAudioOnlyAsync()
    {
        if (_audioRecorder.IsRecording)
            return;

        var dlg = new OpenFileDialog
        {
            Title = "นำเข้าไฟล์เสียงเพื่อเก็บไว้ถอดข้อความเทียบคุณภาพ",
            Filter = "Audio Files (*.wav;*.mp3;*.m4a;*.aac;*.ogg;*.flac)|*.wav;*.mp3;*.m4a;*.aac;*.ogg;*.flac|All Files (*.*)|*.*"
        };

        if (dlg.ShowDialog() != true || !File.Exists(dlg.FileName))
            return;

        string targetContextPath = ActiveContextPath;
        string? wavPath = null;
        try
        {
            _dockWindow.ShowVoiceTab();
            _dockWindow.ShowStatus("กำลังแปลงไฟล์เสียงเป็น 16 kHz WAV...", isHighlight: true);
            var tempDir = Path.Combine(_dataRoot, "temp");
            Directory.CreateDirectory(tempDir);
            wavPath = Path.Combine(tempDir, $"imp_{DateTime.Now:yyyyMMdd_HHmmss_fff}.wav");
            await AudioRecorderService.ConvertTo16kMonoWavAsync(dlg.FileName, wavPath);

            double durationSec = ReadWavDurationSeconds(wavPath);
            _store.SaveVoiceNote(targetContextPath, wavPath, new VoiceNoteEntry
            {
                CreatedAt = DateTimeOffset.Now,
                DurationSeconds = durationSec
            });

            if (string.Equals(targetContextPath, ActiveContextPath, StringComparison.OrdinalIgnoreCase))
            {
                RefreshVoiceNotesUi();
            }

            _dockWindow.ShowVoiceTab();
            _dockWindow.ShowStatus("นำเข้าไฟล์เสียงแล้ว — เลือกโมเดลแล้วกด 'ถอดเสียง' เพื่อเทียบคุณภาพ", isHighlight: true);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"นำเข้าไฟล์เสียงไม่สำเร็จ:\n{ex.Message}", "NotMEM", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(wavPath) && File.Exists(wavPath))
            {
                try { File.Delete(wavPath); } catch { }
            }
        }
    }

    private async Task TranscribeVoiceNoteAsync(VoiceNoteEntry entry)
    {
        if (_isTranscribing)
        {
            _dockWindow.ShowStatus("กำลังถอดเสียงอีกรายการอยู่ กรุณารอสักครู่...");
            return;
        }

        string targetContextPath = ActiveContextPath;
        var wavPath = _store.ResolveVoiceAudioPath(targetContextPath, entry.AudioFileName);
        if (string.IsNullOrWhiteSpace(entry.AudioFileName) || !File.Exists(wavPath))
        {
            _dockWindow.ShowStatus("ไม่พบไฟล์เสียงของรายการนี้");
            return;
        }

        var model = _dockWindow.SelectedVoiceModel;
        var preferredDevice = _dockWindow.SelectedVoiceDevice;
        var format = _dockWindow.SelectedVoiceFormat;
        bool autoAppend = _dockWindow.IsAutoAppendEnabled;

        _isTranscribing = true;
        _transcribingVoiceId = entry.Id;
        RefreshVoiceNotesUi();
        _dockWindow.SetVoiceSetupBusy(true, $"กำลังถอดเสียง ({model.ShortName} · {preferredDevice})...");
        _dockWindow.ShowStatus($"กำลังถอดเสียงแบบ Local ({model.ShortName} · {preferredDevice})...", isHighlight: true);

        try
        {
            if (!_transcriber.IsRuntimeReady() || !_transcriber.IsModelDownloaded(model))
            {
                var confirm = MessageBox.Show(
                    $"ยังไม่ได้ติดตั้งโมเดล Local ({model.FolderName}, {model.SizeHint})\n" +
                    "ต้องการดาวน์โหลดและติดตั้งตอนนี้เลยหรือไม่? (โหลดครั้งเดียว ใช้งาน Offline ตลอดไป)",
                    "ติดตั้งโมเดลถอดเสียง Offline — NotMEM",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);

                if (confirm != MessageBoxResult.Yes)
                {
                    _dockWindow.ShowStatus("ยกเลิกการถอดเสียง — ไฟล์เสียงยังถูกเก็บไว้อยู่");
                    return;
                }

                await _transcriber.EnsureRuntimeAndModelAsync(model);
            }

            var result = await _transcriber.TranscribeAsync(wavPath, model, language: "th", preferredDevice: preferredDevice);
            var rawText = result.Text.Trim();
            if (string.IsNullOrWhiteSpace(rawText))
            {
                _dockWindow.ShowStatus($"ไม่พบเสียงพูดในคลิปนี้ ({model.ShortName} · {result.DeviceUsed} · {result.ElapsedMs / 1000.0:0.1} วิ)");
                return;
            }

            var formatted = VoiceTextFormatter.FormatForWorkPlan(rawText, format, entry.CreatedAt);
            bool appended = false;
            if (autoAppend)
            {
                appended = await AppendTextToActiveNotepadAsync(formatted);
            }

            var attempt = new VoiceTranscriptAttempt
            {
                CreatedAt = DateTimeOffset.Now,
                ModelId = model.RepoId,
                ModelLabel = model.ShortName,
                DeviceUsed = result.DeviceUsed,
                ElapsedMs = result.ElapsedMs,
                Transcript = rawText,
                FormattedText = formatted
            };

            _store.AddVoiceTranscriptAttempt(targetContextPath, entry.Id, attempt, appended);

            var appendNote = appended ? "และแทรกลง Notepad แล้ว" : "บันทึกผลไว้เปรียบเทียบแล้ว";
            _dockWindow.ShowStatus(
                $"ถอดเสียงสำเร็จ ({model.ShortName} · {result.DeviceUsed} · {result.ElapsedMs / 1000.0:0.1} วิ) {appendNote}",
                isHighlight: true);
            _dockWindow.UpdateVoiceModelStatus(true, $"Offline พร้อมใช้ ({result.DeviceUsed}) · {model.FolderName}");
        }
        catch (Exception ex)
        {
            _dockWindow.ShowStatus($"ถอดเสียงไม่สำเร็จ: {ex.Message}");
            MessageBox.Show($"ถอดเสียงไม่สำเร็จ:\n{ex.Message}", "NotMEM", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _isTranscribing = false;
            _transcribingVoiceId = null;
            _dockWindow.SetVoiceSetupBusy(false);
            if (string.Equals(targetContextPath, ActiveContextPath, StringComparison.OrdinalIgnoreCase))
            {
                RefreshVoiceNotesUi();
            }
            RefreshVoiceEngineStatusUi();
        }
    }

    private async Task<bool> AppendTextToActiveNotepadAsync(string formattedLine)
    {
        if (string.IsNullOrWhiteSpace(formattedLine) || _tracker.TargetHandle == IntPtr.Zero)
            return false;

        var editorHwnd = _tracker.GetActiveEditorHandle();
        if (editorHwnd == IntPtr.Zero)
            return false;

        var existing = _tracker.ReadActiveEditorText() ?? string.Empty;
        var payload = VoiceTextFormatter.BuildAppendPayload(existing, formattedLine);
        if (string.IsNullOrEmpty(payload))
            return false;

        string? previousClipboard = null;
        bool hadClipboardText = false;
        try
        {
            if (Clipboard.ContainsText())
            {
                previousClipboard = Clipboard.GetText();
                hadClipboardText = true;
            }
        }
        catch
        {
        }

        try
        {
            Clipboard.SetText(payload);
            bool pasted = NativeMethods.SendPasteAtEnd(editorHwnd);
            await Task.Delay(140);
            return pasted;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (hadClipboardText && previousClipboard is not null)
            {
                try { Clipboard.SetText(previousClipboard); } catch { }
            }
        }
    }

    private void PlayVoiceNote(VoiceNoteEntry entry)
    {
        try
        {
            if (_playingVoiceId == entry.Id && DateTime.UtcNow < _playingUntilUtc)
            {
                _soundPlayer?.Stop();
                _playingVoiceId = null;
                _dockWindow.ShowStatus("หยุดเล่นเสียงแล้ว");
                return;
            }

            var path = _store.ResolveVoiceAudioPath(ActiveContextPath, entry.AudioFileName);
            if (!File.Exists(path))
            {
                _dockWindow.ShowStatus("ไม่พบไฟล์เสียงของรายการนี้");
                return;
            }

            _soundPlayer?.Stop();
            _soundPlayer?.Dispose();
            _soundPlayer = new System.Media.SoundPlayer(path);
            _soundPlayer.Play();
            _playingVoiceId = entry.Id;
            _playingUntilUtc = DateTime.UtcNow.AddSeconds(Math.Max(1.0, entry.DurationSeconds));

            var label = string.IsNullOrWhiteSpace(entry.Transcript)
                ? $"เสียงบันทึกเวลา {entry.CreatedAt.ToLocalTime():HH:mm:ss} ({Math.Max(1, (int)Math.Round(entry.DurationSeconds))} วิ)"
                : entry.Transcript[..Math.Min(35, entry.Transcript.Length)] + "...";
            _dockWindow.ShowStatus($"กำลังเล่นเสียง: {label}");
        }
        catch (Exception ex)
        {
            _playingVoiceId = null;
            _dockWindow.ShowStatus($"ไม่สามารถเล่นเสียงได้: {ex.Message}");
        }
    }

    private string FormatAttemptForCurrentStyle(VoiceNoteEntry entry, VoiceTranscriptAttempt attempt)
    {
        if (!string.IsNullOrWhiteSpace(attempt.Transcript))
        {
            var formatted = VoiceTextFormatter.FormatForWorkPlan(
                attempt.Transcript,
                _dockWindow.SelectedVoiceFormat,
                entry.CreatedAt);
            if (!string.IsNullOrWhiteSpace(formatted))
                return formatted;
        }
        return attempt.FormattedText;
    }

    private void CopyVoiceAttempt(VoiceNoteEntry entry, VoiceTranscriptAttempt attempt)
    {
        var text = FormatAttemptForCurrentStyle(entry, attempt);
        try
        {
            Clipboard.SetText(text);
            _dockWindow.ShowStatus("คัดลอกข้อความที่ถอดเสียงแล้ว", isHighlight: true);
        }
        catch
        {
        }
    }

    private async Task AppendVoiceAttemptAsync(VoiceNoteEntry entry, VoiceTranscriptAttempt attempt)
    {
        var text = FormatAttemptForCurrentStyle(entry, attempt);
        if (await AppendTextToActiveNotepadAsync(text))
        {
            _dockWindow.ShowStatus("แทรกข้อความต่อท้าย Notepad แล้ว", isHighlight: true);
        }
        else
        {
            _dockWindow.ShowStatus("ไม่พบแท็บ Notepad ที่เปิดอยู่ — กรุณาเปิดแท็บก่อน");
        }
    }

    private void DeleteVoiceAttempt(string voiceId, string attemptId)
    {
        if (_store.DeleteVoiceTranscriptAttempt(ActiveContextPath, voiceId, attemptId))
        {
            RefreshVoiceNotesUi();
            _dockWindow.ShowStatus("ลบผลถอดเสียงรอบนี้แล้ว (ไฟล์เสียงยังอยู่)");
        }
    }

    private void DeleteVoiceNote(string voiceId)
    {
        if (_store.DeleteVoiceNote(ActiveContextPath, voiceId))
        {
            RefreshVoiceNotesUi();
            _dockWindow.ShowStatus("ลบบันทึกเสียงแล้ว");
        }
    }

    private static double ReadWavDurationSeconds(string wavPath)
    {
        try
        {
            using var reader = new NAudio.Wave.WaveFileReader(wavPath);
            return reader.TotalTime.TotalSeconds;
        }
        catch
        {
            return 0;
        }
    }

    private void ApplyWindowPositions(NotepadWindowSnapshot snapshot)
    {
        // Align transparent image canvas to exact Notepad RichEditD2DPT text viewport so images clip
        // cleanly under the toolbar & status bar and scroll in exact pixel lockstep with document text
        _overlayWindow.Left = snapshot.EditorViewportDip.X;
        _overlayWindow.Top = snapshot.EditorViewportDip.Y;
        _overlayWindow.Width = Math.Max(120, snapshot.EditorViewportDip.Width);
        _overlayWindow.Height = Math.Max(80, snapshot.EditorViewportDip.Height);
        _overlayWindow.SetScrollOffset(snapshot.ScrollXDip, snapshot.ScrollYDip);

        // Collapsed rail anchors cleanly at bottom-right above Notepad's status bar;
        // Expanded panel fills cleanly between Notepad's top toolbar and bottom status bar
        double topClearance = Math.Max(NotepadTopToolbarInset, snapshot.EditorViewportDip.Y - snapshot.BoundsDip.Y);
        double bottomClearance = Math.Max(NotepadBottomStatusInset, snapshot.BoundsDip.Bottom - snapshot.EditorViewportDip.Bottom);

        var placement = GeometryMath.ComputeRightDockPlacement(
            snapshot.BoundsDip,
            snapshot.WorkAreaDip,
            _dockWindow.DesiredWidth,
            maxHeight: _dockWindow.IsExpanded ? null : RightDockWindow.CollapsedHeight,
            topCaptionClearance: topClearance,
            bottomStatusClearance: bottomClearance,
            anchorBottom: !_dockWindow.IsExpanded);

        _dockWindow.SetDockSide(placement.IsOutsideRight);
        _dockWindow.Left = placement.Bounds.X;
        _dockWindow.Top = placement.Bounds.Y;
        _dockWindow.Width = placement.Bounds.Width;
        _dockWindow.Height = placement.Bounds.Height;
    }

    private void RefreshHistoryUi()
    {
        var versions = _store.GetVersions(ActiveContextPath);
        _dockWindow.UpdateVersions(versions);
    }

    private void ReloadOverlaysForActiveContext()
    {
        var contextPath = ActiveContextPath;
        var items = _store.LoadOverlays(contextPath);
        _overlayWindow.LoadOverlays(items, fileName => _store.ResolveImageAssetPath(contextPath, fileName));
        _dockWindow.UpdateOverlaysList(items);
    }

    private void OnOverlaysChanged(System.Collections.Generic.List<OverlayItem> items)
    {
        var contextPath = ActiveContextPath;
        _store.SaveOverlays(contextPath, items);
        _dockWindow.UpdateOverlaysList(items);
    }

    private void TakeManualSnapshot()
    {
        byte[]? bytes = ReadLiveEditorBytes();
        if (bytes is null && _trackedFilePath is not null && File.Exists(_trackedFilePath))
        {
            bytes = File.ReadAllBytes(_trackedFilePath);
        }

        if (bytes is null)
        {
            MessageBox.Show("ไม่พบเนื้อหาในหน้าต่าง Notepad ปัจจุบัน", "NotMEM", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (_liveSession.ContextPath is null)
        {
            _liveSession.SwitchContext(ActiveContextPath, bytes);
        }

        var entry = _liveSession.HandleManualSnapshot(bytes);
        if (entry is not null)
        {
            _watcher?.UpdateBaselineFromDisk();
            RefreshHistoryUi();
            _dockWindow.ShowStatus($"เก็บเวอร์ชัน v{entry.VersionNumber} เรียบร้อย", isHighlight: true);
        }
    }

    private void CopyVersionToClipboard(VersionEntry entry)
    {
        try
        {
            var text = _store.ReadVersionText(ActiveContextPath, entry.Id);
            Clipboard.SetText(text);
            _dockWindow.ShowStatus($"คัดลอกข้อความ v{entry.VersionNumber} แล้ว", isHighlight: true);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"ไม่สามารถคัดลอกได้: {ex.Message}", "NotMEM", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RestoreVersion(VersionEntry entry)
    {
        var contextPath = ActiveContextPath;
        var confirm = MessageBox.Show(
            $"ต้องการกู้คืนเวอร์ชัน v{entry.VersionNumber} หรือไม่?\n\n(เนื้อหาปัจจุบันจะถูกสำรองเก็บไว้ในประวัติก่อนอัตโนมัติ)",
            "ยืนยันการกู้คืนเวอร์ชัน — NotMEM",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
            return;

        try
        {
            var restoredBytes = _store.ReadVersionBytes(contextPath, entry.Id);
            var restoredText = HistoryStore.DecodeText(restoredBytes);

            if (_trackedFilePath is not null && File.Exists(_trackedFilePath))
            {
                void DoRestore()
                {
                    _store.RestoreVersion(_trackedFilePath, entry.Id, restoreOverlays: true);
                }

                if (_watcher is not null)
                    _watcher.RunSuppressed(DoRestore);
                else
                    DoRestore();
            }
            else
            {
                // Unlinked open Notepad tab: back up live Notepad text first & restore overlays
                var currentLive = ReadLiveEditorBytes();
                if (currentLive is not null)
                {
                    _store.CapturePreviousVersionIfChanged(
                        contextPath,
                        currentLive,
                        restoredBytes,
                        $"สำรองก่อนกู้คืน v{entry.VersionNumber}");
                }

                var restoredOverlays = _store.ReadVersionOverlays(contextPath, entry.Id);
                _store.SaveOverlays(contextPath, restoredOverlays);
            }

            _liveSession.UpdateBaseline(restoredBytes);
            RefreshHistoryUi();
            ReloadOverlaysForActiveContext();

            try { Clipboard.SetText(restoredText); } catch { }

            _dockWindow.ShowStatus($"กู้คืน v{entry.VersionNumber} แล้ว (คัดลอกไว้ในคลิปบอร์ด — กด Ctrl+A แล้ว Ctrl+V ใน Notepad ได้ทันที)", isHighlight: true);
            MessageBox.Show(
                $"กู้คืนเวอร์ชัน v{entry.VersionNumber} เรียบร้อยแล้ว (และสำรองของเดิมไว้ในประวัติแล้ว)\n\n" +
                "คัดลอกข้อความเวอร์ชันนี้ไว้ในคลิปบอร์ดให้แล้ว สามารถคลิกใน Notepad แล้วกด Ctrl+A ตามด้วย Ctrl+V ได้ทันทีครับ",
                "กู้คืนสำเร็จ — NotMEM",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"กู้คืนไม่สำเร็จ: {ex.Message}", "NotMEM", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void DeleteVersion(VersionEntry entry)
    {
        var confirm = MessageBox.Show(
            $"ต้องการลบประวัติเวอร์ชัน v{entry.VersionNumber} ใช่หรือไม่?",
            "ลบเวอร์ชัน — NotMEM",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes)
            return;

        _store.DeleteVersion(ActiveContextPath, entry.Id);
        RefreshHistoryUi();
        _dockWindow.ShowStatus($"ลบเวอร์ชัน v{entry.VersionNumber} แล้ว");
    }

    private void AddImageFromFilePicker()
    {
        var dlg = new OpenFileDialog
        {
            Title = "เลือกรูปภาพมาวางทับหน้า Notepad",
            Filter = "Image Files (*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp)|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp|All Files (*.*)|*.*"
        };

        if (dlg.ShowDialog() == true)
        {
            AddImageFromPath(dlg.FileName);
        }
    }

    private void AddImageFromPath(string imagePath)
    {
        if (!File.Exists(imagePath))
            return;

        try
        {
            var contextPath = ActiveContextPath;
            var assetName = _store.SaveImageAssetFromFile(contextPath, imagePath);
            var fullAsset = _store.ResolveImageAssetPath(contextPath, assetName);
            PlaceImageAssetOnCanvas(assetName, fullAsset);
            _dockWindow.ShowStatus("วางรูปทับหน้าแล้ว — ลาก ย่อขยาย หรือหมุนได้อิสระ", isHighlight: true);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"ไม่สามารถวางรูปได้: {ex.Message}", "NotMEM", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void PasteImageFromClipboard()
    {
        try
        {
            if (Clipboard.ContainsImage())
            {
                var source = Clipboard.GetImage();
                if (source is null)
                    return;

                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(source));
                using var ms = new MemoryStream();
                encoder.Save(ms);

                var contextPath = ActiveContextPath;
                var assetName = _store.SaveImageAssetBytes(contextPath, ms.ToArray(), ".png");
                var fullAsset = _store.ResolveImageAssetPath(contextPath, assetName);
                PlaceImageAssetOnCanvas(assetName, fullAsset);
                _dockWindow.ShowStatus("แปะรูปจากคลิปบอร์ดแล้ว — ลาก/ย่อขยาย/หมุนได้เลย", isHighlight: true);
                return;
            }

            if (Clipboard.ContainsFileDropList())
            {
                var files = Clipboard.GetFileDropList();
                foreach (string? f in files)
                {
                    if (!string.IsNullOrEmpty(f) && File.Exists(f))
                    {
                        AddImageFromPath(f);
                        return;
                    }
                }
            }

            _dockWindow.ShowStatus("ไม่พบรูปภาพในคลิปบอร์ด (ลองแคปหน้าจอ Win+Shift+S หรือ Copy รูปก่อน)");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"แปะรูปไม่สำเร็จ: {ex.Message}", "NotMEM", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void PlaceImageAssetOnCanvas(string assetFileName, string fullAssetPath)
    {
        double targetW = 260;
        double targetH = 190;

        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(fullAssetPath, UriKind.Absolute);
            bmp.EndInit();

            if (bmp.PixelWidth > 0 && bmp.PixelHeight > 0)
            {
                double maxDim = Math.Min(340, Math.Max(180, _overlayWindow.ActualWidth * 0.45));
                double scale = Math.Min(1.0, maxDim / Math.Max(bmp.PixelWidth, bmp.PixelHeight));
                targetW = Math.Max(80, bmp.PixelWidth * scale);
                targetH = Math.Max(60, bmp.PixelHeight * scale);
            }
        }
        catch
        {
        }

        // Anchor newly placed image in document coordinates at center of current scrolled viewport
        double viewX = Math.Max(24, (_overlayWindow.ActualWidth - targetW) / 2.0);
        double viewY = Math.Max(24, (_overlayWindow.ActualHeight - targetH) / 2.0);
        var (docX, docY) = GeometryMath.ViewportToDocument(viewX, viewY, _overlayWindow.ScrollX, _overlayWindow.ScrollY);

        var item = new OverlayItem
        {
            ImageFileName = assetFileName,
            X = docX,
            Y = docY,
            Width = targetW,
            Height = targetH,
            RotationDegrees = 0,
            Opacity = 1.0,
            IsLocked = false,
            IsVisible = true
        };

        _overlayWindow.SetAllVisible(true);
        _dockWindow.SetOverlaysVisibleState(true);
        _overlayWindow.AddOverlay(item, fullAssetPath, selectImmediately: true);
    }

    private void OpenDataFolder()
    {
        Directory.CreateDirectory(_dataRoot);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_dataRoot}\"") { UseShellExecute = true });
    }

    private void FocusNotepad()
    {
        if (_tracker.TargetHandle != IntPtr.Zero && NativeMethods.IsWindow(_tracker.TargetHandle))
        {
            NativeMethods.SetForegroundWindow(_tracker.TargetHandle);
        }
    }

    private void Shutdown()
    {
        if (_isShuttingDown)
            return;
        _isShuttingDown = true;

        Dispose();
        Application.Current?.Shutdown();
    }

    public void Dispose()
    {
        _recordingUiTimer.Stop();
        _blinkHighlightTimer.Stop();
        _selectionPollTimer.Stop();
        _backgroundScanTimer.Stop();
        _soundPlayer?.Dispose();
        _audioRecorder.Dispose();
        _transcriber.Dispose();
        _trayIcon.Dispose();
        _keyboardHook.Dispose();
        _watcher?.Dispose();
        _tracker.Dispose();
        try { _overlayWindow.Close(); } catch { }
        try { _dockWindow.Close(); } catch { }
    }
}
