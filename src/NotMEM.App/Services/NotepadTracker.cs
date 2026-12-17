using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using NotMEM.App.Interop;
using NotMEM.Core.Services;

namespace NotMEM.App.Services;

public sealed record NotepadWindowSnapshot(
    IntPtr Handle,
    RectD BoundsDip,
    RectD EditorViewportDip,
    RectD WorkAreaDip,
    double ScrollXDip,
    double ScrollYDip,
    bool IsVisibleAndRestored,
    string WindowTitle,
    string? ParsedFileName,
    IntPtr ForegroundHandle);

public sealed class NotepadTracker : IDisposable
{
    private readonly DispatcherTimer _timer;
    private IntPtr _targetHwnd;
    private IntPtr _cachedEditorHwnd;
    private string? _lastParsedFileName;
    private RectD _lastBounds;
    private RectD _lastEditorViewport;
    private RectD _lastWorkArea;
    private double _lastScrollX;
    private double _lastScrollY;
    private bool _lastVisible;
    private IntPtr _lastForeground;
    private bool _disposed;

    public IntPtr TargetHandle => _targetHwnd;

    public event Action<NotepadWindowSnapshot>? LayoutUpdated;
    public event Action<string?>? TitleFileNameChanged;
    public event Action<IntPtr>? ForegroundChanged;
    public event Action? NotepadClosed;

    public NotepadTracker()
    {
        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _timer.Tick += OnTick;
    }

    public static List<(IntPtr Handle, string Title)> FindAllNotepadWindows()
    {
        var results = new List<(IntPtr, string)>();
        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (!NativeMethods.IsWindowVisible(hwnd))
                return true;
            var cls = NativeMethods.ReadClassName(hwnd);
            if (string.Equals(cls, "Notepad", StringComparison.OrdinalIgnoreCase))
            {
                results.Add((hwnd, NativeMethods.ReadWindowTitle(hwnd)));
            }
            return true;
        }, IntPtr.Zero);
        return results;
    }

    public static string? ParseFileNameFromNotepadTitle(string title) =>
        GeometryMath.ParseNotepadTitleFileName(title);

    public async Task<IntPtr> LaunchAndAttachAsync(string filePath)
    {
        var fileName = Path.GetFileName(filePath);
        var stem = Path.GetFileNameWithoutExtension(filePath);
        var before = FindAllNotepadWindows().Select(x => x.Handle).ToHashSet();

        Process.Start(new ProcessStartInfo
        {
            FileName = "notepad.exe",
            Arguments = $"\"{filePath}\"",
            UseShellExecute = true
        });

        IntPtr found = IntPtr.Zero;
        for (int i = 0; i < 60; i++)
        {
            await Task.Delay(80);
            var current = FindAllNotepadWindows();

            // Prefer window whose title matches the opened filename
            var titleMatch = current.FirstOrDefault(w =>
                w.Title.Contains(fileName, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(stem) && w.Title.Contains(stem, StringComparison.OrdinalIgnoreCase)));
            if (titleMatch.Handle != IntPtr.Zero)
            {
                found = titleMatch.Handle;
                break;
            }

            // Or newly spawned Notepad window
            var newlySpawned = current.FirstOrDefault(w => !before.Contains(w.Handle));
            if (newlySpawned.Handle != IntPtr.Zero)
            {
                found = newlySpawned.Handle;
                break;
            }
        }

        if (found == IntPtr.Zero)
        {
            found = FindAllNotepadWindows().FirstOrDefault().Handle;
        }

        if (found != IntPtr.Zero)
        {
            Attach(found);
        }

        return found;
    }

    public void Attach(IntPtr notepadHwnd)
    {
        _targetHwnd = notepadHwnd;
        _cachedEditorHwnd = IntPtr.Zero;
        _lastBounds = default;
        _lastEditorViewport = default;
        _lastWorkArea = default;
        _lastScrollX = double.NaN;
        _lastScrollY = double.NaN;
        _lastVisible = false;
        _lastParsedFileName = null;
        _lastForeground = IntPtr.Zero;
        _timer.Start();
        ForceRefresh();
    }

    private IntPtr ResolveActiveEditorHwnd(IntPtr notepadHwnd)
    {
        if (_cachedEditorHwnd != IntPtr.Zero &&
            NativeMethods.IsWindow(_cachedEditorHwnd) &&
            NativeMethods.IsWindowVisible(_cachedEditorHwnd))
        {
            return _cachedEditorHwnd;
        }

        IntPtr found = IntPtr.Zero;
        NativeMethods.EnumChildWindows(notepadHwnd, (child, _) =>
        {
            if (!NativeMethods.IsWindowVisible(child))
                return true;
            var cls = NativeMethods.ReadClassName(child);
            if (cls.Contains("RichEdit", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cls, "Edit", StringComparison.OrdinalIgnoreCase))
            {
                found = child;
                return false;
            }
            return true;
        }, IntPtr.Zero);

        _cachedEditorHwnd = found;
        return found;
    }

    private static (double ScrollXDip, double ScrollYDip) ReadEditorScrollDip(IntPtr editorHwnd, double scale)
    {
        if (editorHwnd == IntPtr.Zero)
            return (0, 0);

        double sx = 0;
        double sy = 0;

        var siV = new NativeMethods.SCROLLINFO
        {
            cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.SCROLLINFO>(),
            fMask = NativeMethods.SIF_ALL
        };
        if (NativeMethods.GetScrollInfo(editorHwnd, NativeMethods.SB_VERT, ref siV))
        {
            sy = Math.Max(0, siV.nPos) * scale;
        }

        var siH = new NativeMethods.SCROLLINFO
        {
            cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.SCROLLINFO>(),
            fMask = NativeMethods.SIF_ALL
        };
        if (NativeMethods.GetScrollInfo(editorHwnd, NativeMethods.SB_HORZ, ref siH))
        {
            sx = Math.Max(0, siH.nPos) * scale;
        }

        return (sx, sy);
    }

    public void Detach()
    {
        _timer.Stop();
        _targetHwnd = IntPtr.Zero;
    }

    public void ForceRefresh()
    {
        OnTick(this, EventArgs.Empty);
    }

    public string? ReadActiveEditorText()
    {
        if (_targetHwnd == IntPtr.Zero || !NativeMethods.IsWindow(_targetHwnd))
            return null;

        var editorHwnd = ResolveActiveEditorHwnd(_targetHwnd);
        return editorHwnd == IntPtr.Zero ? null : NativeMethods.ReadControlText(editorHwnd);
    }

    public IntPtr GetActiveEditorHandle()
    {
        if (_targetHwnd == IntPtr.Zero || !NativeMethods.IsWindow(_targetHwnd))
            return IntPtr.Zero;

        return ResolveActiveEditorHwnd(_targetHwnd);
    }

    public static void SyncZOrder(IntPtr notepadHwnd, IntPtr overlayHwnd, IntPtr dockHwnd)
    {
        if (notepadHwnd == IntPtr.Zero || !NativeMethods.IsWindow(notepadHwnd))
            return;

        // Check if already ordered: dock -> overlay -> notepad
        bool overlayAboveNotepad = overlayHwnd == IntPtr.Zero ||
                                   NativeMethods.GetWindow(overlayHwnd, NativeMethods.GW_HWNDNEXT) == notepadHwnd;
        bool dockAboveOverlay = dockHwnd == IntPtr.Zero ||
                                (overlayHwnd != IntPtr.Zero
                                    ? NativeMethods.GetWindow(dockHwnd, NativeMethods.GW_HWNDNEXT) == overlayHwnd
                                    : NativeMethods.GetWindow(dockHwnd, NativeMethods.GW_HWNDNEXT) == notepadHwnd);

        if (overlayAboveNotepad && dockAboveOverlay)
            return;

        // Find the first visible non-NotMEM window directly ABOVE Notepad
        IntPtr insertAfter = NativeMethods.HWND_TOP;
        IntPtr probe = NativeMethods.GetWindow(notepadHwnd, NativeMethods.GW_HWNDPREV);
        int guard = 0;
        while (probe != IntPtr.Zero && guard++ < 64)
        {
            if (probe != overlayHwnd && probe != dockHwnd && NativeMethods.IsWindowVisible(probe))
            {
                insertAfter = probe;
                break;
            }
            probe = NativeMethods.GetWindow(probe, NativeMethods.GW_HWNDPREV);
        }

        const uint flags = NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE;

        if (dockHwnd != IntPtr.Zero)
        {
            NativeMethods.SetWindowPos(dockHwnd, insertAfter, 0, 0, 0, 0, flags);
            insertAfter = dockHwnd;
        }

        if (overlayHwnd != IntPtr.Zero)
        {
            NativeMethods.SetWindowPos(overlayHwnd, insertAfter, 0, 0, 0, 0, flags);
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_disposed || _targetHwnd == IntPtr.Zero)
            return;

        if (!NativeMethods.IsWindow(_targetHwnd))
        {
            _timer.Stop();
            _targetHwnd = IntPtr.Zero;
            NotepadClosed?.Invoke();
            return;
        }

        bool visible = NativeMethods.IsWindowVisible(_targetHwnd) && !NativeMethods.IsIconic(_targetHwnd);
        var title = NativeMethods.ReadWindowTitle(_targetHwnd);
        var parsedFile = ParseFileNameFromNotepadTitle(title);
        var fg = NativeMethods.GetForegroundWindow();

        RectD boundsDip = _lastBounds;
        RectD editorViewportDip = _lastEditorViewport;
        RectD workAreaDip = _lastWorkArea;
        double scrollXDip = double.IsNaN(_lastScrollX) ? 0 : _lastScrollX;
        double scrollYDip = double.IsNaN(_lastScrollY) ? 0 : _lastScrollY;

        if (visible && NativeMethods.TryGetExtendedBounds(_targetHwnd, out var rect))
        {
            uint dpi = NativeMethods.GetDpiForWindow(_targetHwnd);
            if (dpi == 0) dpi = 96;
            double scale = 96.0 / dpi;

            boundsDip = new RectD(
                rect.Left * scale,
                rect.Top * scale,
                rect.Width * scale,
                rect.Height * scale);

            var editorHwnd = ResolveActiveEditorHwnd(_targetHwnd);
            if (editorHwnd != IntPtr.Zero && NativeMethods.GetWindowRect(editorHwnd, out var edRect) && edRect.Width > 40 && edRect.Height > 40)
            {
                editorViewportDip = new RectD(
                    edRect.Left * scale,
                    edRect.Top * scale,
                    edRect.Width * scale,
                    edRect.Height * scale);
                (scrollXDip, scrollYDip) = ReadEditorScrollDip(editorHwnd, scale);
            }
            else
            {
                editorViewportDip = new RectD(
                    boundsDip.X,
                    boundsDip.Y + 66,
                    boundsDip.Width,
                    Math.Max(80, boundsDip.Height - 98));
                scrollXDip = 0;
                scrollYDip = 0;
            }

            var monitor = NativeMethods.MonitorFromWindow(_targetHwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
            var mi = new NativeMethods.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFO>() };
            if (monitor != IntPtr.Zero && NativeMethods.GetMonitorInfo(monitor, ref mi))
            {
                workAreaDip = new RectD(
                    mi.rcWork.Left * scale,
                    mi.rcWork.Top * scale,
                    mi.rcWork.Width * scale,
                    mi.rcWork.Height * scale);
            }
            else
            {
                workAreaDip = new RectD(0, 0, 1920, 1040);
            }
        }

        bool layoutChanged =
            visible != _lastVisible ||
            Math.Abs(boundsDip.X - _lastBounds.X) > 0.5 ||
            Math.Abs(boundsDip.Y - _lastBounds.Y) > 0.5 ||
            Math.Abs(boundsDip.Width - _lastBounds.Width) > 0.5 ||
            Math.Abs(boundsDip.Height - _lastBounds.Height) > 0.5 ||
            Math.Abs(editorViewportDip.X - _lastEditorViewport.X) > 0.5 ||
            Math.Abs(editorViewportDip.Y - _lastEditorViewport.Y) > 0.5 ||
            Math.Abs(editorViewportDip.Width - _lastEditorViewport.Width) > 0.5 ||
            Math.Abs(editorViewportDip.Height - _lastEditorViewport.Height) > 0.5 ||
            Math.Abs(workAreaDip.Width - _lastWorkArea.Width) > 0.5 ||
            double.IsNaN(_lastScrollX) ||
            Math.Abs(scrollXDip - _lastScrollX) > 0.25 ||
            Math.Abs(scrollYDip - _lastScrollY) > 0.25 ||
            fg != _lastForeground;

        bool titleChanged = !string.Equals(parsedFile, _lastParsedFileName, StringComparison.OrdinalIgnoreCase);
        bool fgChanged = fg != _lastForeground;

        _lastVisible = visible;
        _lastBounds = boundsDip;
        _lastEditorViewport = editorViewportDip;
        _lastWorkArea = workAreaDip;
        _lastScrollX = scrollXDip;
        _lastScrollY = scrollYDip;
        _lastParsedFileName = parsedFile;
        _lastForeground = fg;

        if (layoutChanged)
        {
            LayoutUpdated?.Invoke(new NotepadWindowSnapshot(
                _targetHwnd,
                boundsDip,
                editorViewportDip,
                workAreaDip,
                scrollXDip,
                scrollYDip,
                visible,
                title,
                parsedFile,
                fg));
        }

        if (titleChanged)
        {
            TitleFileNameChanged?.Invoke(parsedFile);
        }

        if (fgChanged)
        {
            ForegroundChanged?.Invoke(fg);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _timer.Stop();
    }
}
