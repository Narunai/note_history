using NotMEM.Core.Services;
using Xunit;

namespace NotMEM.Tests;

public sealed class GeometryMathTests
{
    [Theory]
    [InlineData(100, 100, 100, 0, false, 0)]
    [InlineData(100, 100, 200, 100, false, 90)]
    [InlineData(100, 100, 100, 200, false, 180)]
    [InlineData(100, 100, 0, 100, false, 270)]
    [InlineData(100, 100, 120, 0, true, 15)]
    public void ComputeRotationDegrees_ReturnsExpectedClockwiseAngle(
        double cx, double cy, double px, double py, bool snap, double expected)
    {
        var angle = GeometryMath.ComputeRotationDegrees(cx, cy, px, py, snap);
        Assert.Equal(expected, angle, precision: 1);
    }

    [Fact]
    public void ComputeResizedRect_PreservesAspectRatioOnCornerDrag()
    {
        var start = new RectD(10, 20, 200, 100); // 2:1 aspect ratio
        var resized = GeometryMath.ComputeResizedRect(start, ResizeHandle.SouthEast, localDx: 100, localDy: 10, preserveAspectRatio: true);

        Assert.Equal(10, resized.X, 1);
        Assert.Equal(20, resized.Y, 1);
        Assert.Equal(300, resized.Width, 1);
        Assert.Equal(150, resized.Height, 1);
    }

    [Fact]
    public void ComputeResizedRect_EnforcesMinimumSize()
    {
        var start = new RectD(50, 50, 100, 100);
        var resized = GeometryMath.ComputeResizedRect(start, ResizeHandle.NorthWest, localDx: 500, localDy: 500, preserveAspectRatio: false);

        Assert.Equal(GeometryMath.MinOverlaySize, resized.Width, 1);
        Assert.Equal(GeometryMath.MinOverlaySize, resized.Height, 1);
        Assert.Equal(150 - GeometryMath.MinOverlaySize, resized.X, 1);
        Assert.Equal(150 - GeometryMath.MinOverlaySize, resized.Y, 1);
    }

    [Fact]
    public void ComputeRightDockBounds_AnchorsBottomRightWhenCollapsedAndFillsBetweenBarsWhenExpanded()
    {
        var workArea = new RectD(0, 0, 1920, 1040);

        // Normal Notepad window with room on right (expanded)
        var normalNotepad = new RectD(100, 100, 800, 600);
        var outsidePlacement = GeometryMath.ComputeRightDockPlacement(normalNotepad, workArea, dockWidth: 300, maxHeight: null, topCaptionClearance: 80, bottomStatusClearance: 32, anchorBottom: false);
        Assert.True(outsidePlacement.IsOutsideRight);
        Assert.Equal(900, outsidePlacement.Bounds.X);
        Assert.Equal(180, outsidePlacement.Bounds.Y);
        Assert.Equal(488, outsidePlacement.Bounds.Height);

        // Maximized Notepad touching right screen edge (collapsed at bottom-right above status bar)
        var maxNotepad = new RectD(0, 0, 1920, 1040);
        var insidePlacement = GeometryMath.ComputeRightDockPlacement(maxNotepad, workArea, dockWidth: 46, maxHeight: 300, topCaptionClearance: 80, bottomStatusClearance: 32, anchorBottom: true);
        Assert.False(insidePlacement.IsOutsideRight);
        Assert.Equal(1874, insidePlacement.Bounds.X);
        Assert.Equal(708, insidePlacement.Bounds.Y); // 1040 - 32 - 300
        Assert.Equal(300, insidePlacement.Bounds.Height);
    }

    [Theory]
    [InlineData("*168 Main App เสร็จแล้วนะครับ\u00A0 - Notepad", "168 Main App เสร็จแล้วนะครับ")]
    [InlineData("งาน พน..txt - Notepad", "งาน พน..txt")]
    [InlineData("Untitled - Notepad", null)]
    public void ParseNotepadTitleFileName_HandlesWindows11Titles(string title, string? expected)
    {
        Assert.Equal(expected, GeometryMath.ParseNotepadTitleFileName(title));
    }

    [Fact]
    public void DocumentViewportTransform_RoundTripsWithScrollOffset()
    {
        var (vx, vy) = GeometryMath.DocumentToViewport(docX: 300, docY: 450, scrollX: 20, scrollY: 130);
        Assert.Equal(280, vx);
        Assert.Equal(320, vy);

        var (dx, dy) = GeometryMath.ViewportToDocument(vx, vy, scrollX: 20, scrollY: 130);
        Assert.Equal(300, dx);
        Assert.Equal(450, dy);
    }
}
