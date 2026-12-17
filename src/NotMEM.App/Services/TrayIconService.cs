using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using NotMEM.App.Interop;
using WinForms = System.Windows.Forms;

namespace NotMEM.App.Services;

public sealed class TrayIconService : IDisposable
{
    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly WinForms.ContextMenuStrip _menu;
    private readonly WinForms.ToolStripMenuItem _toggleOverlayItem;
    private readonly IntPtr _hIcon;
    private readonly Icon _icon;
    private bool _disposed;

    public event Action? OpenOrExpandRequested;
    public event Action? VoiceRecordToggleRequested;
    public event Action? OpenFileDialogRequested;
    public event Action? PasteImageRequested;
    public event Action? ToggleOverlaysRequested;
    public event Action? OpenDataFolderRequested;
    public event Action? ExitRequested;

    public TrayIconService()
    {
        (_icon, _hIcon) = LoadAppOrFallbackIcon();

        _menu = new WinForms.ContextMenuStrip();
        _menu.Items.Add("แสดงแถบประวัติ NotMEM", null, (_, _) => OpenOrExpandRequested?.Invoke());
        _menu.Items.Add("อัดเสียง / หยุดบันทึกเสียง (NotMEM)", null, (_, _) => VoiceRecordToggleRequested?.Invoke());
        _menu.Items.Add("เปิด / สร้างไฟล์ .txt...", null, (_, _) => OpenFileDialogRequested?.Invoke());
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add("แปะรูปจากคลิปบอร์ด", null, (_, _) => PasteImageRequested?.Invoke());
        _toggleOverlayItem = new WinForms.ToolStripMenuItem("ซ่อน / แสดงรูปทั้งหมด", null, (_, _) => ToggleOverlaysRequested?.Invoke());
        _menu.Items.Add(_toggleOverlayItem);
        _menu.Items.Add("เปิดโฟลเดอร์เก็บประวัติ (data)", null, (_, _) => OpenDataFolderRequested?.Invoke());
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add("ออกจาก NotMEM", null, (_, _) => ExitRequested?.Invoke());

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _icon,
            Text = "NotMEM — ทำงานเบื้องหลัง (รอ Notepad)",
            ContextMenuStrip = _menu,
            Visible = true
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left)
            {
                OpenOrExpandRequested?.Invoke();
            }
        };

        _notifyIcon.DoubleClick += (_, _) => OpenOrExpandRequested?.Invoke();
    }

    public void UpdateTooltip(string text)
    {
        if (_disposed)
            return;

        // NotifyIcon.Text limit is 127 characters on Windows
        _notifyIcon.Text = text.Length <= 127 ? text : text[..124] + "...";
    }

    public void UpdateOverlayMenuText(bool visible)
    {
        if (_disposed)
            return;

        _toggleOverlayItem.Text = visible ? "ซ่อนรูปที่วางทั้งหมด" : "แสดงรูปที่วางทั้งหมด";
    }

    private static (Icon Icon, IntPtr HIcon) LoadAppOrFallbackIcon()
    {
        try
        {
            var res = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/NotMEM.ico"));
            if (res?.Stream is not null)
            {
                using var s = res.Stream;
                return (new Icon(s, new Size(32, 32)), IntPtr.Zero);
            }
        }
        catch
        {
        }

        return CreateTrayIcon();
    }

    private static (Icon Icon, IntPtr HIcon) CreateTrayIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        // Rounded muted dark notepad sheet
        using var bgBrush = new SolidBrush(Color.FromArgb(46, 46, 46));
        using var borderPen = new Pen(Color.FromArgb(190, 190, 190), 2f);
        using var path = RoundedRect(new RectangleF(3, 3, 22, 26), 4f);
        g.FillPath(bgBrush, path);
        g.DrawPath(borderPen, path);

        // Text lines inside sheet
        using var linePen = new Pen(Color.FromArgb(215, 215, 215), 2f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };
        g.DrawLine(linePen, 8, 10, 20, 10);
        g.DrawLine(linePen, 8, 15, 18, 15);
        g.DrawLine(linePen, 8, 20, 14, 20);

        // Small clock badge at bottom-right
        using var badgeBrush = new SolidBrush(Color.FromArgb(72, 72, 72));
        using var badgePen = new Pen(Color.FromArgb(230, 230, 230), 1.8f);
        g.FillEllipse(badgeBrush, 16, 16, 13, 13);
        g.DrawEllipse(badgePen, 16, 16, 13, 13);
        g.DrawLine(badgePen, 22.5f, 19.5f, 22.5f, 22.5f);
        g.DrawLine(badgePen, 22.5f, 22.5f, 25f, 24f);

        IntPtr hIcon = bmp.GetHicon();
        Icon icon = Icon.FromHandle(hIcon);
        return (icon, hIcon);
    }

    private static GraphicsPath RoundedRect(RectangleF bounds, float radius)
    {
        float d = radius * 2f;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
        _icon.Dispose();
        if (_hIcon != IntPtr.Zero)
        {
            NativeMethods.DestroyIcon(_hIcon);
        }
    }
}
