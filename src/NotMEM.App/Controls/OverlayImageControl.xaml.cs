using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using NotMEM.Core.Models;
using NotMEM.Core.Services;

namespace NotMEM.App.Controls;

public partial class OverlayImageControl : UserControl
{
    private readonly Canvas _parentCanvas;
    private bool _isSelected;
    private bool _isDragging;
    private bool _isResizing;
    private bool _isRotating;

    private Point _dragStartCanvas;
    private RectD _startRect;
    private ResizeHandle _activeHandle;
    private double _scrollX;
    private double _scrollY;

    public OverlayItem Item { get; }

    public event Action<OverlayImageControl>? Selected;
    public event Action<OverlayImageControl>? TransformChanged;
    public event Action<OverlayImageControl>? TransformCommitted;
    public event Action<OverlayImageControl>? DeleteRequested;

    public OverlayImageControl(OverlayItem item, string imageFullPath, Canvas parentCanvas, double scrollX = 0, double scrollY = 0)
    {
        InitializeComponent();
        Item = item;
        _parentCanvas = parentCanvas;
        _scrollX = scrollX;
        _scrollY = scrollY;

        LoadImage(imageFullPath);
        ApplyItemVisuals();
    }

    public void SetScrollOffset(double scrollX, double scrollY)
    {
        if (Math.Abs(_scrollX - scrollX) < 0.01 && Math.Abs(_scrollY - scrollY) < 0.01)
            return;

        _scrollX = scrollX;
        _scrollY = scrollY;
        var (vx, vy) = GeometryMath.DocumentToViewport(Item.X, Item.Y, _scrollX, _scrollY);
        Canvas.SetLeft(this, vx);
        Canvas.SetTop(this, vy);
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            _isSelected = value && !Item.IsLocked;
            SelectionChrome.Visibility = _isSelected ? Visibility.Visible : Visibility.Collapsed;
            if (_isSelected)
                Focus();
        }
    }

    public void ApplyItemVisuals()
    {
        var (vx, vy) = GeometryMath.DocumentToViewport(Item.X, Item.Y, _scrollX, _scrollY);
        Canvas.SetLeft(this, vx);
        Canvas.SetTop(this, vy);
        Width = Math.Max(GeometryMath.MinOverlaySize, Item.Width);
        Height = Math.Max(GeometryMath.MinOverlaySize, Item.Height);
        ImageRotateTransform.Angle = Item.RotationDegrees;
        Picture.Opacity = Math.Clamp(Item.Opacity, 0.15, 1.0);
        Panel.SetZIndex(this, Item.ZIndex);
        IsHitTestVisible = !Item.IsLocked;
        Visibility = Item.IsVisible ? Visibility.Visible : Visibility.Collapsed;
        if (Item.IsLocked && _isSelected)
        {
            IsSelected = false;
        }
    }

    public RectD GetCanvasBounds()
    {
        // Compute rotated AABB in viewport (canvas) coordinates so floating toolbar tracks scrolled image accurately
        var (vx, vy) = GeometryMath.DocumentToViewport(Item.X, Item.Y, _scrollX, _scrollY);
        double cx = vx + Item.Width / 2.0;
        double cy = vy + Item.Height / 2.0;
        double rad = Item.RotationDegrees * (Math.PI / 180.0);
        double cos = Math.Abs(Math.Cos(rad));
        double sin = Math.Abs(Math.Sin(rad));
        double boundW = Item.Width * cos + Item.Height * sin;
        double boundH = Item.Width * sin + Item.Height * cos;
        return new RectD(cx - boundW / 2.0, cy - boundH / 2.0, boundW, boundH);
    }

    private void LoadImage(string fullPath)
    {
        if (!File.Exists(fullPath))
            return;

        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(fullPath, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            Picture.Source = bmp;
        }
        catch
        {
        }
    }

    private void ImageBody_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (Item.IsLocked)
            return;

        Selected?.Invoke(this);
        _isDragging = true;
        _dragStartCanvas = e.GetPosition(_parentCanvas);
        _startRect = new RectD(Item.X, Item.Y, Item.Width, Item.Height);
        ImageHitArea.CaptureMouse();
        e.Handled = true;
    }

    private void ImageBody_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDragging)
            return;

        var pos = e.GetPosition(_parentCanvas);
        Item.X = _startRect.X + (pos.X - _dragStartCanvas.X);
        Item.Y = _startRect.Y + (pos.Y - _dragStartCanvas.Y);
        ApplyItemVisuals();
        TransformChanged?.Invoke(this);
        e.Handled = true;
    }

    private void ImageBody_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging)
            return;

        _isDragging = false;
        ImageHitArea.ReleaseMouseCapture();
        TransformCommitted?.Invoke(this);
        e.Handled = true;
    }

    private void ImageBody_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_isSelected || (Keyboard.Modifiers & ModifierKeys.Control) == 0)
            return;

        double factor = e.Delta > 0 ? 1.08 : 0.92;
        double newW = Math.Max(GeometryMath.MinOverlaySize, Item.Width * factor);
        double newH = Math.Max(GeometryMath.MinOverlaySize, Item.Height * factor);
        double cx = Item.X + Item.Width / 2.0;
        double cy = Item.Y + Item.Height / 2.0;

        Item.Width = newW;
        Item.Height = newH;
        Item.X = cx - newW / 2.0;
        Item.Y = cy - newH / 2.0;
        ApplyItemVisuals();
        TransformChanged?.Invoke(this);
        TransformCommitted?.Invoke(this);
        e.Handled = true;
    }

    private void ResizeHandle_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag } el)
            return;
        if (!Enum.TryParse<ResizeHandle>(tag, out var handle))
            return;

        Selected?.Invoke(this);
        _isResizing = true;
        _activeHandle = handle;
        _dragStartCanvas = e.GetPosition(_parentCanvas);
        _startRect = new RectD(Item.X, Item.Y, Item.Width, Item.Height);
        el.CaptureMouse();
        e.Handled = true;
    }

    private void ResizeHandle_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isResizing)
            return;

        var pos = e.GetPosition(_parentCanvas);
        var screenDx = pos.X - _dragStartCanvas.X;
        var screenDy = pos.Y - _dragStartCanvas.Y;
        var (localDx, localDy) = GeometryMath.ScreenDeltaToLocal(screenDx, screenDy, Item.RotationDegrees);

        // Preserve aspect ratio by default on corners; hold Shift for free stretch
        bool preserveAspect = (Keyboard.Modifiers & ModifierKeys.Shift) == 0;
        var resized = GeometryMath.ComputeResizedRect(_startRect, _activeHandle, localDx, localDy, preserveAspect);

        // Rotate center displacement back to canvas space so opposite handle stays anchored while rotated
        double oldLocalCx = _startRect.X + _startRect.Width / 2.0;
        double oldLocalCy = _startRect.Y + _startRect.Height / 2.0;
        double newLocalCx = resized.X + resized.Width / 2.0;
        double newLocalCy = resized.Y + resized.Height / 2.0;
        double dlx = newLocalCx - oldLocalCx;
        double dly = newLocalCy - oldLocalCy;
        double rad = Item.RotationDegrees * (Math.PI / 180.0);
        double dcx = dlx * Math.Cos(rad) - dly * Math.Sin(rad);
        double dcy = dlx * Math.Sin(rad) + dly * Math.Cos(rad);

        double finalCx = oldLocalCx + dcx;
        double finalCy = oldLocalCy + dcy;
        Item.X = finalCx - resized.Width / 2.0;
        Item.Y = finalCy - resized.Height / 2.0;
        Item.Width = resized.Width;
        Item.Height = resized.Height;

        ApplyItemVisuals();
        TransformChanged?.Invoke(this);
        e.Handled = true;
    }

    private void ResizeHandle_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isResizing)
            return;

        _isResizing = false;
        if (sender is UIElement el)
            el.ReleaseMouseCapture();
        TransformCommitted?.Invoke(this);
        e.Handled = true;
    }

    private void RotateHandle_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        Selected?.Invoke(this);
        _isRotating = true;
        AngleBadge.Visibility = Visibility.Visible;
        AngleBadgeText.Text = $"{Math.Round(Item.RotationDegrees)}°";
        RotateHandle.CaptureMouse();
        e.Handled = true;
    }

    private void RotateHandle_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isRotating)
            return;

        var pos = e.GetPosition(_parentCanvas);
        var (vx, vy) = GeometryMath.DocumentToViewport(Item.X, Item.Y, _scrollX, _scrollY);
        double cx = vx + Item.Width / 2.0;
        double cy = vy + Item.Height / 2.0;
        bool snap = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        Item.RotationDegrees = GeometryMath.ComputeRotationDegrees(cx, cy, pos.X, pos.Y, snap);
        AngleBadgeText.Text = $"{Math.Round(Item.RotationDegrees)}°";
        ApplyItemVisuals();
        TransformChanged?.Invoke(this);
        e.Handled = true;
    }

    private void RotateHandle_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isRotating)
            return;

        _isRotating = false;
        AngleBadge.Visibility = Visibility.Collapsed;
        RotateHandle.ReleaseMouseCapture();
        TransformCommitted?.Invoke(this);
        e.Handled = true;
    }

    private void UserControl_KeyDown(object sender, KeyEventArgs e)
    {
        if (!_isSelected)
            return;

        if (e.Key == Key.Delete)
        {
            DeleteRequested?.Invoke(this);
            e.Handled = true;
        }
    }
}
