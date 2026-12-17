using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using NotMEM.App.Interop;
using NotMEM.App.Services;
using NotMEM.Core.Models;
using NotMEM.Core.Services;

namespace NotMEM.App.Windows;

public sealed class VersionListItemVm
{
    public required VersionEntry Entry { get; init; }
    public string VersionTag => $"v{Entry.VersionNumber}";
    public string TimeDisplay => Entry.SavedAt.ToLocalTime().ToString("dd/MM HH:mm:ss", CultureInfo.InvariantCulture);
    public string MetaSummary => Entry.OverlayCount > 0
        ? $"{Entry.LineCount} บรรทัด · {Entry.OverlayCount} รูป"
        : $"{Entry.LineCount} บรรทัด";
    public string NoteDisplay => Entry.Note ?? string.Empty;
    public Visibility NoteVisibility => string.IsNullOrWhiteSpace(Entry.Note) ? Visibility.Collapsed : Visibility.Visible;
    public string Preview => Entry.Preview;
}

public sealed class OverlayListItemVm
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string TransformSummary { get; init; }
    public required bool IsLocked { get; init; }
    public string LockLabel => IsLocked ? "ปลดล็อก" : "ล็อก";
}

public sealed class BlinkListItemVm
{
    public required BlinkLink Link { get; init; }
    public string Id => Link.Id;
    public string Keyword => Link.Keyword;
    public string TargetSummary => $"↗ {Link.TargetTabName}";
}

public sealed class VoiceAttemptItemVm
{
    public required VoiceNoteEntry ParentEntry { get; init; }
    public required VoiceTranscriptAttempt Attempt { get; init; }
    public required int Index { get; init; }

    public string HeaderLabel
    {
        get
        {
            var modelName = !string.IsNullOrWhiteSpace(Attempt.ModelLabel)
                ? Attempt.ModelLabel
                : LocalTranscriberService.GetShortModelName(Attempt.ModelId);
            var device = string.IsNullOrWhiteSpace(Attempt.DeviceUsed) ? "Local" : Attempt.DeviceUsed;
            var timePart = Attempt.ElapsedMs > 0 ? $" · {Attempt.ElapsedMs / 1000.0:0.1} วิ" : string.Empty;
            return $"#{Index} · {modelName} · {device}{timePart}";
        }
    }

    public string DisplayText => !string.IsNullOrWhiteSpace(Attempt.Transcript)
        ? Attempt.Transcript
        : Attempt.FormattedText;
}

public sealed class VoiceNoteItemVm
{
    public required VoiceNoteEntry Entry { get; init; }
    public required List<VoiceAttemptItemVm> Attempts { get; init; }
    public bool IsTranscribing { get; init; }
    public bool IsAnyTranscribing { get; init; }
    public string Id => Entry.Id;

    public string HeaderMeta
    {
        get
        {
            var dur = $"{Math.Max(1, (int)Math.Round(Entry.DurationSeconds))} วิ";
            var status = IsTranscribing
                ? "กำลังถอดเสียง..."
                : Attempts.Count switch
                {
                    0 => "รอถอดเสียง",
                    1 => "1 ผลลัพธ์",
                    _ => $"{Attempts.Count} ผลลัพธ์"
                };
            return $"{Entry.CreatedAt.ToLocalTime():HH:mm:ss} · {dur} · {status}";
        }
    }

    public Brush StatusAccentBrush => IsTranscribing || Attempts.Count == 0
        ? new SolidColorBrush(Color.FromRgb(0xD8, 0xB5, 0x74))
        : new SolidColorBrush(Color.FromRgb(0x9E, 0x9E, 0x9E));

    public string TranscribeButtonText => IsTranscribing
        ? "กำลังถอด..."
        : (Attempts.Count == 0 ? "ถอดเสียง" : "ถอดเทียบ");

    public bool IsTranscribeEnabled => !IsAnyTranscribing;
    public Visibility PendingHintVisibility => Attempts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility AttemptsVisibility => Attempts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
}

public partial class RightDockWindow : Window
{
    public const double CollapsedWidth = 48.0;
    public const double CollapsedHeight = 482.0;
    public const double ExpandedWidth = 326.0;

    private bool _isExpanded;
    private bool? _isOutsideRight;
    private bool _overlaysVisible = true;
    private VersionEntry? _selectedVersion;

    public bool IsExpanded => _isExpanded;
    public bool IsOverlaysVisible => _overlaysVisible;
    public double DesiredWidth => _isExpanded ? ExpandedWidth : CollapsedWidth;

    public event Action? ExpandStateChanged;
    public event Action? OpenFileRequested;
    public event Action? OpenDataFolderRequested;
    public event Action? ManualSnapshotRequested;
    public event Action? AddImageFromFileRequested;
    public event Action? PasteImageRequested;
    public event Action<bool>? ToggleOverlaysVisibilityRequested;
    public event Action<string>? FileDropped;
    public event Action<string>? ImageFileDropped;
    public event Action<VersionEntry>? CopyVersionRequested;
    public event Action<VersionEntry>? RestoreVersionRequested;
    public event Action<VersionEntry>? DeleteVersionRequested;
    public event Func<VersionEntry, string>? ReadVersionTextRequested;
    public event Action<string>? SelectOverlayRequested;
    public event Action<string>? ToggleLockOverlayRequested;
    public event Action<string>? ResetRotationOverlayRequested;
    public event Action<string>? DeleteOverlayRequested;
    public event Action? CreateBlinkRequested;
    public event Action<BlinkLink>? NavigateBlinkRequested;
    public event Action<string>? DeleteBlinkRequested;
    public event Action? VoiceRecordToggleRequested;
    public event Action? VoiceCancelRequested;
    public event Action? ImportAudioRequested;
    public event Action? InstallVoiceModelRequested;
    public event Action<WhisperModelOption>? VoiceModelChanged;
    public event Action<string>? VoiceDeviceChanged;
    public event Action<VoiceAppendFormat>? VoiceFormatChanged;
    public event Action<bool>? AutoAppendChanged;
    public event Action<VoiceNoteEntry>? PlayVoiceNoteRequested;
    public event Action<VoiceNoteEntry>? TranscribeVoiceNoteRequested;
    public event Action<VoiceNoteEntry, VoiceTranscriptAttempt>? CopyVoiceAttemptRequested;
    public event Action<VoiceNoteEntry, VoiceTranscriptAttempt>? AppendVoiceAttemptRequested;
    public event Action<string, string>? DeleteVoiceAttemptRequested;
    public event Action<string>? DeleteVoiceNoteRequested;
    public event Action? CloseWrapperRequested;

    private enum DockTab { History, Blink, Voice, Images }
    private bool _suppressVoiceOptionEvents;

    public RightDockWindow()
    {
        InitializeComponent();
        Width = CollapsedWidth;
        Height = CollapsedHeight;
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            NativeMethods.ApplyToolWindowStyle(hwnd);
        };
        InitializeVoiceSelectors();
        SwitchExpandedTab(DockTab.History);
    }

    private void InitializeVoiceSelectors()
    {
        _suppressVoiceOptionEvents = true;
        VoiceModelCombo.ItemsSource = LocalTranscriberService.AvailableModels;
        VoiceModelCombo.DisplayMemberPath = nameof(WhisperModelOption.DisplayName);
        VoiceModelCombo.SelectedIndex = 0;
        _suppressVoiceOptionEvents = false;
    }

    public IntPtr Hwnd => new WindowInteropHelper(this).Handle;

    public void SetDockSide(bool isOutsideRight)
    {
        if (_isOutsideRight == isOutsideRight)
            return;

        _isOutsideRight = isOutsideRight;
        if (isOutsideRight)
        {
            // Attached outside Notepad's right edge: flat left edge against Notepad, rounded outer right corners
            RootBorder.CornerRadius = new CornerRadius(0, 8, 8, 0);
            RootBorder.BorderThickness = new Thickness(0, 1, 1, 1);
            ExpandedStatusBar.CornerRadius = new CornerRadius(0, 0, 8, 0);
            CollapseBtnLabel.Text = "◀ พับ";
        }
        else
        {
            // Tucked inside Notepad's right edge: rounded inner left corners, flush against screen right edge
            RootBorder.CornerRadius = new CornerRadius(8, 0, 0, 8);
            RootBorder.BorderThickness = new Thickness(1, 1, 0, 1);
            ExpandedStatusBar.CornerRadius = new CornerRadius(0, 0, 0, 8);
            CollapseBtnLabel.Text = "พับ ▸";
        }
    }

    public void SetExpanded(bool expanded)
    {
        if (_isExpanded == expanded)
            return;

        _isExpanded = expanded;
        CollapsedRail.Visibility = _isExpanded ? Visibility.Collapsed : Visibility.Visible;
        ExpandedPanel.Visibility = _isExpanded ? Visibility.Visible : Visibility.Collapsed;
        Width = DesiredWidth;
        ExpandStateChanged?.Invoke();
    }

    public void SetTrackedFileDisplay(string? filePath, string? notepadTitleFileName = null)
    {
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            FileNameText.Text = Path.GetFileName(filePath);
            FileNameText.ToolTip = filePath;
        }
        else if (!string.IsNullOrWhiteSpace(notepadTitleFileName))
        {
            FileNameText.Text = notepadTitleFileName;
            FileNameText.ToolTip = $"กำลังติดตามแท็บ Notepad: {notepadTitleFileName} (กด Ctrl+S เพื่อเก็บเวอร์ชัน)";
        }
        else
        {
            FileNameText.Text = "Notepad (กด Ctrl+S เก็บเวอร์ชัน)";
            FileNameText.ToolTip = null;
        }
    }

    public void UpdateVersions(IReadOnlyList<VersionEntry> versions)
    {
        CollapsedCountText.Text = versions.Count.ToString(CultureInfo.InvariantCulture);
        TabHistoryLabel.Text = $"ประวัติ ({versions.Count})";

        var previouslySelectedId = _selectedVersion?.Id;
        var items = versions.Select(v => new VersionListItemVm { Entry = v }).ToList();
        VersionListBox.ItemsSource = items;
        EmptyHistoryHint.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (previouslySelectedId is not null)
        {
            var match = items.FirstOrDefault(i => i.Entry.Id == previouslySelectedId);
            if (match is not null)
            {
                VersionListBox.SelectedItem = match;
            }
            else
            {
                ClosePreviewDrawer();
            }
        }
    }

    public void UpdateOverlaysList(IReadOnlyList<OverlayItem> overlays)
    {
        TabImagesLabel.Text = $"รูป ({overlays.Count})";
        var vms = overlays.Select((item, idx) => new OverlayListItemVm
        {
            Id = item.Id,
            Title = $"รูป #{idx + 1}" + (item.IsLocked ? " (ล็อก)" : ""),
            TransformSummary = $"{Math.Round(item.Width)}×{Math.Round(item.Height)} · {Math.Round(item.RotationDegrees)}° · โปร่ง {(int)Math.Round(item.Opacity * 100)}%",
            IsLocked = item.IsLocked
        }).ToList();

        ImagesListBox.ItemsSource = vms;
        EmptyImagesHint.Visibility = vms.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public void UpdateBlinksList(IReadOnlyList<BlinkLink> links)
    {
        TabBlinkLabel.Text = $"Blink ({links.Count})";
        var vms = links.Select(l => new BlinkListItemVm { Link = l }).ToList();
        BlinkListBox.ItemsSource = vms;
        EmptyBlinkHint.Visibility = vms.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public void ShowBlinkTab()
    {
        SetExpanded(true);
        SwitchExpandedTab(DockTab.Blink);
    }

    public void ShowVoiceTab()
    {
        SetExpanded(true);
        SwitchExpandedTab(DockTab.Voice);
    }

    public void UpdateVoiceNotesList(IReadOnlyList<VoiceNoteEntry> notes, string? transcribingVoiceId = null)
    {
        TabVoiceLabel.Text = $"เสียง ({notes.Count})";
        bool anyTranscribing = !string.IsNullOrWhiteSpace(transcribingVoiceId);
        var vms = notes.Select(n =>
        {
            var attempts = n.GetEffectiveAttempts()
                .Select((a, idx) => new VoiceAttemptItemVm
                {
                    ParentEntry = n,
                    Attempt = a,
                    Index = idx + 1
                })
                .ToList();
            return new VoiceNoteItemVm
            {
                Entry = n,
                Attempts = attempts,
                IsTranscribing = string.Equals(transcribingVoiceId, n.Id, StringComparison.Ordinal),
                IsAnyTranscribing = anyTranscribing
            };
        }).ToList();
        VoiceNotesListBox.ItemsSource = vms;
        EmptyVoiceHint.Visibility = vms.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public void SetRecordingState(bool isRecording, TimeSpan elapsed, float rmsLevel = 0f)
    {
        if (isRecording)
        {
            var timeStr = $"{(int)elapsed.TotalMinutes:D2}:{elapsed.Seconds:D2}";
            VoiceRailBtn.Background = new SolidColorBrush(Color.FromRgb(0x4D, 0x2B, 0x2B));
            VoiceRailBtn.BorderBrush = new SolidColorBrush(Color.FromRgb(0xA8, 0x54, 0x54));
            VoiceRailLabel.Text = timeStr;
            VoiceRailLabel.Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0xB8, 0xB8));
            MicIconPath.Stroke = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x9E));

            VoiceRecordBtn.Background = new SolidColorBrush(Color.FromRgb(0x5A, 0x2D, 0x2D));
            VoiceRecordBtn.BorderBrush = new SolidColorBrush(Color.FromRgb(0xA8, 0x54, 0x54));
            VoiceRecordBtnLabel.Text = $"⏹ หยุดและบันทึกเสียง ({timeStr})";
            VoiceCancelBtn.Visibility = Visibility.Visible;
            VoiceLevelBar.Visibility = Visibility.Visible;
            VoiceLevelBar.Value = Math.Clamp(rmsLevel * 3.0, 0.03, 1.0);
        }
        else
        {
            VoiceRailBtn.Background = Brushes.Transparent;
            VoiceRailBtn.BorderBrush = Brushes.Transparent;
            VoiceRailLabel.Text = "เสียง";
            VoiceRailLabel.Foreground = new SolidColorBrush(Color.FromRgb(0x9E, 0x9E, 0x9E));
            MicIconPath.Stroke = new SolidColorBrush(Color.FromRgb(0xD6, 0xD6, 0xD6));

            VoiceRecordBtn.Background = new SolidColorBrush(Color.FromRgb(0x3E, 0x3E, 0x3E));
            VoiceRecordBtn.BorderBrush = new SolidColorBrush(Color.FromRgb(0x4A, 0x4A, 0x4A));
            VoiceRecordBtnLabel.Text = "🎙 อัดเสียง";
            VoiceCancelBtn.Visibility = Visibility.Collapsed;
            VoiceLevelBar.Visibility = Visibility.Collapsed;
            VoiceLevelBar.Value = 0;
        }
    }

    public void UpdateVoiceModelStatus(bool isReady, string statusMessage)
    {
        VoiceEngineStatusText.Text = statusMessage;
        InstallModelBtnLabel.Text = isReady ? "พร้อมใช้" : "ติดตั้งโมเดล";
        InstallModelBtn.IsEnabled = !isReady;
    }

    public void SetVoiceSetupBusy(bool busy, string? statusMessage = null)
    {
        VoiceRecordBtn.IsEnabled = !busy;
        InstallModelBtn.IsEnabled = !busy;
        if (!string.IsNullOrWhiteSpace(statusMessage))
            VoiceEngineStatusText.Text = statusMessage;
    }

    public WhisperModelOption SelectedVoiceModel =>
        VoiceModelCombo.SelectedItem as WhisperModelOption ?? LocalTranscriberService.AvailableModels[0];

    public string SelectedVoiceDevice =>
        (VoiceDeviceCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "NPU";

    public VoiceAppendFormat SelectedVoiceFormat
    {
        get
        {
            if (VoiceFormatCombo.SelectedItem is ComboBoxItem { Tag: string tag } &&
                Enum.TryParse<VoiceAppendFormat>(tag, out var fmt))
            {
                return fmt;
            }
            return VoiceAppendFormat.Checklist;
        }
    }

    public bool IsAutoAppendEnabled => AutoAppendCheckBox.IsChecked == true;

    public void SetOverlaysVisibleState(bool visible)
    {
        _overlaysVisible = visible;
        EyeSlashCollapsed.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        ToggleOverlayLabelCollapsed.Text = visible ? "ซ่อนรูป" : "โชว์รูป";
        ToggleAllImagesLabel.Text = visible ? "ซ่อนรูปทั้งหมด" : "แสดงรูปทั้งหมด";
    }

    public void ShowStatus(string message, bool isHighlight = false)
    {
        StatusText.Text = message;
        StatusDot.Fill = new SolidColorBrush(isHighlight
            ? Color.FromRgb(0xB8, 0xB8, 0xB8)
            : Color.FromRgb(0x78, 0xA8, 0x7A));
    }

    private void ToggleExpand_Click(object sender, RoutedEventArgs e)
    {
        SetExpanded(!_isExpanded);
    }

    private void AddImageMenu_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        var fromClip = new MenuItem { Header = "แปะรูปจากคลิปบอร์ด (Screenshot / Copy)" };
        fromClip.Click += (_, _) => PasteImageRequested?.Invoke();
        var fromFile = new MenuItem { Header = "เลือกไฟล์รูปจากเครื่อง..." };
        fromFile.Click += (_, _) => AddImageFromFileRequested?.Invoke();
        menu.Items.Add(fromClip);
        menu.Items.Add(fromFile);
        menu.PlacementTarget = sender as UIElement;
        menu.IsOpen = true;
    }

    private void AddImageFromFile_Click(object sender, RoutedEventArgs e) => AddImageFromFileRequested?.Invoke();
    private void PasteImageQuick_Click(object sender, RoutedEventArgs e) => PasteImageRequested?.Invoke();
    private void OpenFile_Click(object sender, RoutedEventArgs e) => OpenFileRequested?.Invoke();
    private void OpenDataFolder_Click(object sender, RoutedEventArgs e) => OpenDataFolderRequested?.Invoke();
    private void ManualSnapshot_Click(object sender, RoutedEventArgs e) => ManualSnapshotRequested?.Invoke();
    private void CloseWrapper_Click(object sender, RoutedEventArgs e) => CloseWrapperRequested?.Invoke();

    private void ToggleOverlaysVisibility_Click(object sender, RoutedEventArgs e)
    {
        _overlaysVisible = !_overlaysVisible;
        SetOverlaysVisibleState(_overlaysVisible);
        ToggleOverlaysVisibilityRequested?.Invoke(_overlaysVisible);
    }

    private void ShowHistoryTab_Click(object sender, RoutedEventArgs e) => SwitchExpandedTab(DockTab.History);
    private void ShowBlinkTab_Click(object sender, RoutedEventArgs e) => SwitchExpandedTab(DockTab.Blink);
    private void ShowVoiceTab_Click(object sender, RoutedEventArgs e) => SwitchExpandedTab(DockTab.Voice);
    private void ShowImagesTab_Click(object sender, RoutedEventArgs e) => SwitchExpandedTab(DockTab.Images);

    private void VoiceRecordToggle_Click(object sender, RoutedEventArgs e) => VoiceRecordToggleRequested?.Invoke();
    private void VoiceCancel_Click(object sender, RoutedEventArgs e) => VoiceCancelRequested?.Invoke();
    private void ImportAudioFile_Click(object sender, RoutedEventArgs e) => ImportAudioRequested?.Invoke();
    private void InstallModel_Click(object sender, RoutedEventArgs e) => InstallVoiceModelRequested?.Invoke();

    private void VoiceModelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressVoiceOptionEvents)
            return;
        if (VoiceModelCombo.SelectedItem is WhisperModelOption opt)
            VoiceModelChanged?.Invoke(opt);
    }

    private void VoiceDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressVoiceOptionEvents || !IsLoaded)
            return;
        VoiceDeviceChanged?.Invoke(SelectedVoiceDevice);
    }

    private void VoiceFormatCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressVoiceOptionEvents || !IsLoaded)
            return;
        VoiceFormatChanged?.Invoke(SelectedVoiceFormat);
    }

    private void AutoAppendCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressVoiceOptionEvents || !IsLoaded)
            return;
        AutoAppendChanged?.Invoke(IsAutoAppendEnabled);
    }

    private void PlayVoiceNote_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VoiceNoteEntry entry })
            PlayVoiceNoteRequested?.Invoke(entry);
    }

    private void TranscribeVoiceNote_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VoiceNoteEntry entry })
            TranscribeVoiceNoteRequested?.Invoke(entry);
    }

    private void CopyVoiceAttempt_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VoiceAttemptItemVm vm })
            CopyVoiceAttemptRequested?.Invoke(vm.ParentEntry, vm.Attempt);
    }

    private void AppendVoiceAttempt_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VoiceAttemptItemVm vm })
            AppendVoiceAttemptRequested?.Invoke(vm.ParentEntry, vm.Attempt);
    }

    private void DeleteVoiceAttempt_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: VoiceAttemptItemVm vm })
            DeleteVoiceAttemptRequested?.Invoke(vm.ParentEntry.Id, vm.Attempt.Id);
    }

    private void DeleteVoiceNote_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id })
            DeleteVoiceNoteRequested?.Invoke(id);
    }

    private void BlinkRail_Click(object sender, RoutedEventArgs e) => CreateBlinkRequested?.Invoke();
    private void CreateBlink_Click(object sender, RoutedEventArgs e) => CreateBlinkRequested?.Invoke();

    private void NavigateBlinkItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: BlinkLink link })
            NavigateBlinkRequested?.Invoke(link);
    }

    private void DeleteBlinkItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id })
            DeleteBlinkRequested?.Invoke(id);
    }

    private void SwitchExpandedTab(DockTab tab)
    {
        HistoryTabView.Visibility = tab == DockTab.History ? Visibility.Visible : Visibility.Collapsed;
        BlinkTabView.Visibility = tab == DockTab.Blink ? Visibility.Visible : Visibility.Collapsed;
        VoiceTabView.Visibility = tab == DockTab.Voice ? Visibility.Visible : Visibility.Collapsed;
        ImagesTabView.Visibility = tab == DockTab.Images ? Visibility.Visible : Visibility.Collapsed;

        if (tab != DockTab.History)
            ClosePreviewDrawer();

        var activeBg = new SolidColorBrush(Color.FromRgb(0x3B, 0x3B, 0x3B));
        var activeBorder = new SolidColorBrush(Color.FromRgb(0x5A, 0x5A, 0x5A));
        var inactiveBg = new SolidColorBrush(Color.FromRgb(0x2B, 0x2B, 0x2B));
        var inactiveBorder = new SolidColorBrush(Color.FromRgb(0x3D, 0x3D, 0x3D));

        TabHistoryBtn.Background = tab == DockTab.History ? activeBg : inactiveBg;
        TabHistoryBtn.BorderBrush = tab == DockTab.History ? activeBorder : inactiveBorder;
        TabBlinkBtn.Background = tab == DockTab.Blink ? activeBg : inactiveBg;
        TabBlinkBtn.BorderBrush = tab == DockTab.Blink ? activeBorder : inactiveBorder;
        TabVoiceBtn.Background = tab == DockTab.Voice ? activeBg : inactiveBg;
        TabVoiceBtn.BorderBrush = tab == DockTab.Voice ? activeBorder : inactiveBorder;
        TabImagesBtn.Background = tab == DockTab.Images ? activeBg : inactiveBg;
        TabImagesBtn.BorderBrush = tab == DockTab.Images ? activeBorder : inactiveBorder;
    }

    private void VersionListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (VersionListBox.SelectedItem is not VersionListItemVm vm)
        {
            ClosePreviewDrawer();
            return;
        }

        _selectedVersion = vm.Entry;
        PreviewHeaderText.Text = $"ตัวอย่าง {vm.VersionTag} ({vm.TimeDisplay})";
        PreviewTextBox.Text = ReadVersionTextRequested?.Invoke(vm.Entry) ?? vm.Preview;
        VersionPreviewDrawer.Visibility = Visibility.Visible;
    }

    private void ClosePreview_Click(object sender, RoutedEventArgs e)
    {
        VersionListBox.SelectedItem = null;
        ClosePreviewDrawer();
    }

    private void ClosePreviewDrawer()
    {
        _selectedVersion = null;
        VersionPreviewDrawer.Visibility = Visibility.Collapsed;
    }

    private void CopyVersion_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedVersion is not null)
            CopyVersionRequested?.Invoke(_selectedVersion);
    }

    private void RestoreVersion_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedVersion is not null)
            RestoreVersionRequested?.Invoke(_selectedVersion);
    }

    private void DeleteVersion_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedVersion is not null)
            DeleteVersionRequested?.Invoke(_selectedVersion);
    }

    private void SelectOverlayItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id })
            SelectOverlayRequested?.Invoke(id);
    }

    private void ToggleLockOverlayItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id })
            ToggleLockOverlayRequested?.Invoke(id);
    }

    private void ResetRotationOverlayItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id })
            ResetRotationOverlayRequested?.Invoke(id);
    }

    private void DeleteOverlayItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id })
            DeleteOverlayRequested?.Invoke(id);
    }

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff"
    };

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return;

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0)
            return;

        foreach (var f in files)
        {
            if (!File.Exists(f))
                continue;
            var ext = Path.GetExtension(f);
            if (ImageExtensions.Contains(ext))
            {
                ImageFileDropped?.Invoke(f);
            }
            else
            {
                FileDropped?.Invoke(f);
                break;
            }
        }
    }
}
