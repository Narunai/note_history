using System;

namespace NotMEM.Core.Services;

public enum ResizeHandle
{
    NorthWest,
    North,
    NorthEast,
    East,
    SouthEast,
    South,
    SouthWest,
    West
}

public readonly record struct RectD(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
}

public readonly record struct DockPlacement(RectD Bounds, bool IsOutsideRight);

public static class GeometryMath
{
    public const double MinOverlaySize = 36.0;

    /// <summary>
    /// Computes rotation angle in degrees [0, 360) where straight UP (12 o'clock) is 0 degrees,
    /// increasing clockwise.
    /// </summary>
    public static double ComputeRotationDegrees(
        double centerX,
        double centerY,
        double pointerX,
        double pointerY,
        bool snapTo15Degrees = false)
    {
        var dx = pointerX - centerX;
        var dy = pointerY - centerY;
        var radians = Math.Atan2(dx, -dy);
        var degrees = radians * (180.0 / Math.PI);
        degrees = NormalizeAngle(degrees);

        if (snapTo15Degrees)
        {
            degrees = NormalizeAngle(Math.Round(degrees / 15.0) * 15.0);
        }

        return degrees;
    }

    public static double NormalizeAngle(double degrees)
    {
        var mod = degrees % 360.0;
        return mod < 0 ? mod + 360.0 : mod;
    }

    /// <summary>
    /// Converts a screen-space delta (dx, dy) into local unrotated coordinates for an element rotated by angleDegrees.
    /// </summary>
    public static (double LocalDx, double LocalDy) ScreenDeltaToLocal(double dx, double dy, double angleDegrees)
    {
        var rad = -angleDegrees * (Math.PI / 180.0);
        var cos = Math.Cos(rad);
        var sin = Math.Sin(rad);
        return (dx * cos - dy * sin, dx * sin + dy * cos);
    }

    /// <summary>
    /// Computes a new unrotated rect after dragging a resize handle by local (dx, dy).
    /// </summary>
    public static RectD ComputeResizedRect(
        RectD startRect,
        ResizeHandle handle,
        double localDx,
        double localDy,
        bool preserveAspectRatio = false,
        double minSize = MinOverlaySize)
    {
        double x = startRect.X;
        double y = startRect.Y;
        double w = startRect.Width;
        double h = startRect.Height;

        bool affectsLeft = handle is ResizeHandle.NorthWest or ResizeHandle.West or ResizeHandle.SouthWest;
        bool affectsRight = handle is ResizeHandle.NorthEast or ResizeHandle.East or ResizeHandle.SouthEast;
        bool affectsTop = handle is ResizeHandle.NorthWest or ResizeHandle.North or ResizeHandle.NorthEast;
        bool affectsBottom = handle is ResizeHandle.SouthWest or ResizeHandle.South or ResizeHandle.SouthEast;

        if (affectsLeft)
        {
            var newW = Math.Max(minSize, w - localDx);
            x += w - newW;
            w = newW;
        }
        else if (affectsRight)
        {
            w = Math.Max(minSize, w + localDx);
        }

        if (affectsTop)
        {
            var newH = Math.Max(minSize, h - localDy);
            y += h - newH;
            h = newH;
        }
        else if (affectsBottom)
        {
            h = Math.Max(minSize, h + localDy);
        }

        bool isCorner = (affectsLeft || affectsRight) && (affectsTop || affectsBottom);
        if (preserveAspectRatio && isCorner && startRect.Width > 0 && startRect.Height > 0)
        {
            double aspect = startRect.Width / startRect.Height;
            double scaleW = w / startRect.Width;
            double scaleH = h / startRect.Height;

            if (Math.Abs(scaleW - 1.0) >= Math.Abs(scaleH - 1.0))
            {
                var targetH = Math.Max(minSize, w / aspect);
                if (affectsTop)
                    y = startRect.Bottom - targetH;
                h = targetH;
                w = h * aspect;
                if (affectsLeft)
                    x = startRect.Right - w;
            }
            else
            {
                var targetW = Math.Max(minSize, h * aspect);
                if (affectsLeft)
                    x = startRect.Right - targetW;
                w = targetW;
                h = w / aspect;
                if (affectsTop)
                    y = startRect.Bottom - h;
            }
        }

        return new RectD(x, y, w, h);
    }

    /// <summary>
    /// Computes the right-side dock bounds attached to Notepad.
    /// Places the dock flush outside Notepad's right edge when space permits;
    /// otherwise docks cleanly inside the right edge (e.g. when Notepad is maximized).
    /// Supports bottom-right anchoring (above Notepad's status bar) when collapsed.
    /// </summary>
    public static DockPlacement ComputeRightDockPlacement(
        RectD notepadRect,
        RectD workArea,
        double dockWidth,
        double? maxHeight = null,
        double topCaptionClearance = 80.0,
        double bottomStatusClearance = 32.0,
        bool anchorBottom = false)
    {
        double left;
        bool isOutsideRight;
        double minTop = Math.Max(notepadRect.Y + topCaptionClearance, workArea.Y);
        double maxBottom = Math.Min(notepadRect.Bottom - bottomStatusClearance, workArea.Bottom);

        if (notepadRect.Right + dockWidth <= workArea.Right)
        {
            left = notepadRect.Right;
            isOutsideRight = true;
        }
        else
        {
            // Notepad is maximized or touching right screen edge: sit cleanly inside the right edge
            left = Math.Max(workArea.X, Math.Min(notepadRect.Right, workArea.Right) - dockWidth);
            isOutsideRight = false;
        }

        double availableHeight = Math.Max(160.0, maxBottom - minTop);
        double height = maxHeight.HasValue
            ? Math.Min(availableHeight, Math.Max(160.0, maxHeight.Value))
            : availableHeight;

        double top = anchorBottom
            ? Math.Max(minTop, maxBottom - height)
            : minTop;

        return new DockPlacement(new RectD(left, top, dockWidth, height), isOutsideRight);
    }

    public static RectD ComputeRightDockBounds(
        RectD notepadRect,
        RectD workArea,
        double dockWidth,
        double? maxHeight = null,
        double topCaptionClearance = 80.0,
        double bottomStatusClearance = 32.0,
        bool anchorBottom = false) =>
        ComputeRightDockPlacement(
            notepadRect,
            workArea,
            dockWidth,
            maxHeight,
            topCaptionClearance,
            bottomStatusClearance,
            anchorBottom).Bounds;

    public static string? ParseNotepadTitleFileName(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return null;

        var trimmed = title.Trim(' ', '\t', '\u00A0', '\u200E', '\u200F');
        string[] suffixes = [" - Notepad", " – Notepad", " - โน้ตแพด", " – โน้ตแพด"];
        foreach (var suffix in suffixes)
        {
            if (trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed[..^suffix.Length].Trim(' ', '\t', '\u00A0', '\u200E', '\u200F');
                break;
            }
        }

        trimmed = trimmed.TrimStart('*').Trim(' ', '\t', '\u00A0', '\u200E', '\u200F');
        if (string.IsNullOrWhiteSpace(trimmed) ||
            string.Equals(trimmed, "Untitled", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "ไม่มีชื่อ", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "Notepad", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return trimmed;
    }

    public static (double ViewX, double ViewY) DocumentToViewport(double docX, double docY, double scrollX, double scrollY) =>
        (docX - scrollX, docY - scrollY);

    public static (double DocX, double DocY) ViewportToDocument(double viewX, double viewY, double scrollX, double scrollY) =>
        (viewX + scrollX, viewY + scrollY);
}
