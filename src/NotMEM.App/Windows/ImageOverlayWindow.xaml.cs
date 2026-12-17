using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using NotMEM.App.Controls;
using NotMEM.App.Interop;
using NotMEM.App.Services;
using NotMEM.Core.Models;
using NotMEM.Core.Services;

namespace NotMEM.App.Windows;

public partial class ImageOverlayWindow : Window
{
    private readonly List<OverlayImageControl> _controls = [];
    private OverlayImageControl? _selectedControl;
    private bool _suppressOpacitySlider;
    private bool _allVisible = true;
    private double _scrollX;
    private double _scrollY;

    private string _pendingBlinkKeyword = string.Empty;
    private BlinkLink? _pendingNavigateBlink;

    public double ScrollX => _scrollX;
    public double ScrollY => _scrollY;

    public event Action<List<OverlayItem>>? OverlaysChanged;
    public event Action? ReturnFocusToNotepadRequested;
    public event Action<string>? CreateBlinkFromSelectionRequested;
    public event Action<BlinkLink>? NavigateBlinkRequested;

    public ImageOverlayWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            NativeMethods.ApplyToolWindowStyle(hwnd);
        };
    }

    public IntPtr Hwnd => new WindowInteropHelper(this).Handle;

    public List<OverlayItem> GetCurrentItems() => _controls.Select(c => c.Item.Clone()).ToList();

    public void SetScrollOffset(double scrollX, double scrollY)
    {
        if (Math.Abs(_scrollX - scrollX) < 0.01 && Math.Abs(_scrollY - scrollY) < 0.01)
            return;

        _scrollX = scrollX;
        _scrollY = scrollY;
        foreach (var ctrl in _controls)
        {
            ctrl.SetScrollOffset(_scrollX, _scrollY);
        }

        if (_selectedControl is not null)
        {
            PositionFloatingToolbar();
        }
    }

    public void LoadOverlays(IEnumerable<OverlayItem> items, Func<string, string> resolveImagePath)
    {
        ClearSelection();
        foreach (var ctrl in _controls)
        {
            RootCanvas.Children.Remove(ctrl);
        }
        _controls.Clear();

        foreach (var item in items.OrderBy(i => i.ZIndex))
        {
            var clone = item.Clone();
            var fullPath = resolveImagePath(clone.ImageFileName);
            AddControlInternal(clone, fullPath);
        }

        ApplyGlobalVisibility();
    }

    public void AddOverlay(OverlayItem item, string imageFullPath, bool selectImmediately = true)
    {
        item.ZIndex = _controls.Count == 0 ? 1 : _controls.Max(c => c.Item.ZIndex) + 1;
        var ctrl = AddControlInternal(item.Clone(), imageFullPath);
        ApplyGlobalVisibility();
        if (selectImmediately && _allVisible)
        {
            SelectControl(ctrl);
        }
        RaiseOverlaysChanged();
    }

    public void SetAllVisible(bool visible)
    {
        _allVisible = visible;
        if (!visible)
            ClearSelection();
        ApplyGlobalVisibility();
    }

    public void SelectById(string id)
    {
        var ctrl = _controls.FirstOrDefault(c => c.Item.Id == id);
        if (ctrl is null)
            return;

        if (ctrl.Item.IsLocked)
        {
            ctrl.Item.IsLocked = false;
            ctrl.ApplyItemVisuals();
            RaiseOverlaysChanged();
        }

        if (!_allVisible)
        {
            _allVisible = true;
            ApplyGlobalVisibility();
        }

        SelectControl(ctrl);
    }

    public void ToggleLockById(string id)
    {
        var ctrl = _controls.FirstOrDefault(c => c.Item.Id == id);
        if (ctrl is null)
            return;

        ctrl.Item.IsLocked = !ctrl.Item.IsLocked;
        if (ctrl.Item.IsLocked && _selectedControl == ctrl)
            ClearSelection();
        ctrl.ApplyItemVisuals();
        RaiseOverlaysChanged();
    }

    public void ResetRotationById(string id)
    {
        var ctrl = _controls.FirstOrDefault(c => c.Item.Id == id);
        if (ctrl is null)
            return;

        ctrl.Item.RotationDegrees = 0;
        ctrl.ApplyItemVisuals();
        if (_selectedControl == ctrl)
            PositionFloatingToolbar();
        RaiseOverlaysChanged();
    }

    public void DeleteById(string id)
    {
        var ctrl = _controls.FirstOrDefault(c => c.Item.Id == id);
        if (ctrl is null)
            return;

        DeleteControl(ctrl);
    }

    public void ClearSelection()
    {
        if (_selectedControl is not null)
        {
            _selectedControl.IsSelected = false;
            _selectedControl = null;
        }
        FloatingToolbar.Visibility = Visibility.Collapsed;
    }

    public void UpdateBlinkPill(string? selectedText, BlinkLink? matchedBlink, RectD? selectionScreenBoundsDip)
    {
        if (string.IsNullOrWhiteSpace(selectedText) || ActualWidth < 60 || ActualHeight < 40)
        {
            HideBlinkPill();
            return;
        }

        _pendingBlinkKeyword = selectedText.Trim();
        _pendingNavigateBlink = matchedBlink;

        if (matchedBlink is not null)
        {
            BlinkPillIcon.Text = "↗";
            BlinkPillText.Text = $"Blink → {matchedBlink.TargetTabName}";
            BlinkFloatingPill.ToolTip = "คลิกเพื่อสลับไปยังแท็บ Notepad หรือเปิดไฟล์นี้ขึ้นมา";
        }
        else
        {
            BlinkPillIcon.Text = "+";
            BlinkPillText.Text = "Blink";
            BlinkFloatingPill.ToolTip = "ผูกข้อความที่เลือกนี้เข้ากับแท็บ Notepad อื่น";
        }

        BlinkFloatingPill.Visibility = Visibility.Visible;
        BlinkFloatingPill.UpdateLayout();

        double pillW = BlinkFloatingPill.ActualWidth > 10 ? BlinkFloatingPill.ActualWidth : 90;
        double pillH = BlinkFloatingPill.ActualHeight > 10 ? BlinkFloatingPill.ActualHeight : 26;

        double left;
        double top;
        if (selectionScreenBoundsDip is { } r && r.Width >= 0 && r.Height >= 0)
        {
            double localX = r.X - Left;
            double localY = r.Y - Top;
            left = localX;
            top = localY - pillH - 6;
            if (top < 6)
                top = localY + r.Height + 6;
        }
        else
        {
            left = Math.Max(12, ActualWidth - pillW - 18);
            top = 10;
        }

        left = Math.Clamp(left, 8, Math.Max(8, ActualWidth - pillW - 8));
        top = Math.Clamp(top, 6, Math.Max(6, ActualHeight - pillH - 6));

        Canvas.SetLeft(BlinkFloatingPill, left);
        Canvas.SetTop(BlinkFloatingPill, top);
    }

    public void HideBlinkPill()
    {
        _pendingBlinkKeyword = string.Empty;
        _pendingNavigateBlink = null;
        if (BlinkFloatingPill.Visibility != Visibility.Collapsed)
            BlinkFloatingPill.Visibility = Visibility.Collapsed;
    }

    public void UpdateBlinkHighlights(IReadOnlyList<BlinkHighlightBox> boxes)
    {
        BlinkHighlightsCanvas.Children.Clear();
        if (boxes.Count == 0 || ActualWidth < 40 || ActualHeight < 20)
            return;

        var tintBg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x38, 0xC8, 0xA2, 0x5A));
        var underlineBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC8, 0xA2, 0x5A));
        var badgeBg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0xEA, 0x2B, 0x2B, 0x2B));
        var badgeBorder = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x9E, 0x82, 0x4A));
        var arrowBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE6, 0xC5, 0x7E));

        foreach (var box in boxes)
        {
            double x = box.ScreenBoundsDip.X - Left;
            double y = box.ScreenBoundsDip.Y - Top;
            double w = box.ScreenBoundsDip.Width;
            double h = box.ScreenBoundsDip.Height;

            if (x + w < 0 || y + h < 0 || x > ActualWidth || y > ActualHeight)
                continue;

            // Colored translucent highlight + crisp underline over the linked text (click-through so editing still works)
            var highlight = new Border
            {
                Width = Math.Max(8, w),
                Height = Math.Max(14, h),
                Background = tintBg,
                BorderBrush = underlineBrush,
                BorderThickness = new Thickness(0, 0, 0, 2),
                CornerRadius = new CornerRadius(3, 3, 0, 0),
                IsHitTestVisible = false
            };
            Canvas.SetLeft(highlight, x);
            Canvas.SetTop(highlight, y);
            BlinkHighlightsCanvas.Children.Add(highlight);

            // Tiny clickable jump badge right next to the linked word
            var linkRef = box.Link;
            var jumpBtn = new Button
            {
                Width = 15,
                Height = 15,
                Padding = new Thickness(0),
                Background = badgeBg,
                BorderBrush = badgeBorder,
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
                ToolTip = $"Blink → {linkRef.TargetTabName} (คลิกเพื่อเปิด/สลับแท็บ)",
                Content = new TextBlock
                {
                    Text = "↗",
                    FontSize = 9.5,
                    FontWeight = FontWeights.Bold,
                    Foreground = arrowBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, -1, 0, 0)
                }
            };
            jumpBtn.Click += (_, _) => NavigateBlinkRequested?.Invoke(linkRef);
            Canvas.SetLeft(jumpBtn, Math.Min(ActualWidth - 18, x + w + 2));
            Canvas.SetTop(jumpBtn, Math.Max(2, y + 1));
            BlinkHighlightsCanvas.Children.Add(jumpBtn);
        }
    }

    private void BlinkFloatingPill_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingNavigateBlink is not null)
        {
            var target = _pendingNavigateBlink;
            HideBlinkPill();
            NavigateBlinkRequested?.Invoke(target);
        }
        else if (!string.IsNullOrWhiteSpace(_pendingBlinkKeyword))
        {
            var kw = _pendingBlinkKeyword;
            HideBlinkPill();
            CreateBlinkFromSelectionRequested?.Invoke(kw);
        }
    }

    private OverlayImageControl AddControlInternal(OverlayItem item, string imageFullPath)
    {
        var ctrl = new OverlayImageControl(item, imageFullPath, RootCanvas, _scrollX, _scrollY);
        ctrl.Selected += SelectControl;
        ctrl.TransformChanged += _ => PositionFloatingToolbar();
        ctrl.TransformCommitted += _ => RaiseOverlaysChanged();
        ctrl.DeleteRequested += DeleteControl;

        _controls.Add(ctrl);
        RootCanvas.Children.Add(ctrl);
        return ctrl;
    }

    private void SelectControl(OverlayImageControl ctrl)
    {
        if (_selectedControl == ctrl)
        {
            PositionFloatingToolbar();
            return;
        }

        if (_selectedControl is not null)
            _selectedControl.IsSelected = false;

        _selectedControl = ctrl;
        _selectedControl.IsSelected = true;

        _suppressOpacitySlider = true;
        OpacitySlider.Value = Math.Clamp(ctrl.Item.Opacity, 0.2, 1.0);
        _suppressOpacitySlider = false;

        FloatingToolbar.Visibility = Visibility.Visible;
        FloatingToolbar.UpdateLayout();
        PositionFloatingToolbar();
    }

    private void PositionFloatingToolbar()
    {
        if (_selectedControl is null || FloatingToolbar.Visibility != Visibility.Visible)
            return;

        var bounds = _selectedControl.GetCanvasBounds();
        double tbWidth = FloatingToolbar.ActualWidth > 10 ? FloatingToolbar.ActualWidth : 340;
        double tbHeight = FloatingToolbar.ActualHeight > 10 ? FloatingToolbar.ActualHeight : 36;

        double left = bounds.X + (bounds.Width - tbWidth) / 2.0;
        double top = bounds.Bottom + 10;

        // Flip above the image if there isn't room below
        if (top + tbHeight + 8 > ActualHeight)
        {
            top = bounds.Y - tbHeight - 48; // clear the rotation handle too
        }

        left = Math.Clamp(left, 8, Math.Max(8, ActualWidth - tbWidth - 8));
        top = Math.Clamp(top, 8, Math.Max(8, ActualHeight - tbHeight - 8));

        Canvas.SetLeft(FloatingToolbar, left);
        Canvas.SetTop(FloatingToolbar, top);
    }

    private void ApplyGlobalVisibility()
    {
        foreach (var ctrl in _controls)
        {
            ctrl.Visibility = (_allVisible && ctrl.Item.IsVisible) ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void DeleteControl(OverlayImageControl ctrl)
    {
        if (_selectedControl == ctrl)
            ClearSelection();
        _controls.Remove(ctrl);
        RootCanvas.Children.Remove(ctrl);
        RaiseOverlaysChanged();
    }

    private void RaiseOverlaysChanged()
    {
        OverlaysChanged?.Invoke(GetCurrentItems());
    }

    private void RotateLeft90_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedControl is null) return;
        _selectedControl.Item.RotationDegrees = (_selectedControl.Item.RotationDegrees + 270) % 360;
        _selectedControl.ApplyItemVisuals();
        PositionFloatingToolbar();
        RaiseOverlaysChanged();
    }

    private void RotateRight90_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedControl is null) return;
        _selectedControl.Item.RotationDegrees = (_selectedControl.Item.RotationDegrees + 90) % 360;
        _selectedControl.ApplyItemVisuals();
        PositionFloatingToolbar();
        RaiseOverlaysChanged();
    }

    private void ResetAngle_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedControl is null) return;
        _selectedControl.Item.RotationDegrees = 0;
        _selectedControl.ApplyItemVisuals();
        PositionFloatingToolbar();
        RaiseOverlaysChanged();
    }

    private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressOpacitySlider || _selectedControl is null)
            return;

        _selectedControl.Item.Opacity = e.NewValue;
        _selectedControl.ApplyItemVisuals();
        RaiseOverlaysChanged();
    }

    private void LockSelected_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedControl is null) return;
        _selectedControl.Item.IsLocked = true;
        _selectedControl.ApplyItemVisuals();
        ClearSelection();
        RaiseOverlaysChanged();
        ReturnFocusToNotepadRequested?.Invoke();
    }

    private void BringFront_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedControl is null) return;
        int topZ = _controls.Count == 0 ? 1 : _controls.Max(c => c.Item.ZIndex) + 1;
        _selectedControl.Item.ZIndex = topZ;
        _selectedControl.ApplyItemVisuals();
        RaiseOverlaysChanged();
    }

    private void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedControl is not null)
            DeleteControl(_selectedControl);
    }

    private void Deselect_Click(object sender, RoutedEventArgs e)
    {
        ClearSelection();
        ReturnFocusToNotepadRequested?.Invoke();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            ClearSelection();
            ReturnFocusToNotepadRequested?.Invoke();
            e.Handled = true;
        }
    }
}
