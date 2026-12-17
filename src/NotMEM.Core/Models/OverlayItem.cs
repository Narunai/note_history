using System;

namespace NotMEM.Core.Models;

public sealed class OverlayItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string ImageFileName { get; set; } = string.Empty;
    public double X { get; set; } = 60;
    public double Y { get; set; } = 80;
    public double Width { get; set; } = 240;
    public double Height { get; set; } = 180;
    public double RotationDegrees { get; set; } = 0;
    public double Opacity { get; set; } = 1.0;
    public int ZIndex { get; set; } = 0;
    public bool IsLocked { get; set; } = false;
    public bool IsVisible { get; set; } = true;

    public OverlayItem Clone() => new()
    {
        Id = Id,
        ImageFileName = ImageFileName,
        X = X,
        Y = Y,
        Width = Width,
        Height = Height,
        RotationDegrees = RotationDegrees,
        Opacity = Opacity,
        ZIndex = ZIndex,
        IsLocked = IsLocked,
        IsVisible = IsVisible
    };
}
