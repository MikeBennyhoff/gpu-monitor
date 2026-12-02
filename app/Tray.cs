// Tray.cs - Windows tray icon: a rounded tile colored by temperature, with the temperature in F
// as the number; a thin bar along the bottom shows GPU busy %. Tooltip has the details.
// Menu: Show, Unload all idle models, Exit. Closing the window hides it to the tray.
using System.Runtime.InteropServices;
using Drw = System.Drawing;
using Wf = System.Windows.Forms;

namespace GpuMonitor;

public sealed class Tray : IDisposable
{
    readonly Wf.NotifyIcon _icon = new() { Visible = true, Text = "GPU Monitor" };
    Drw.Icon? _current;

    public Tray(Action show, Action unloadIdle, Action exit)
    {
        var menu = new Wf.ContextMenuStrip();
        menu.Items.Add("Show GPU Monitor", null, (_, _) => show());
        menu.Items.Add("Unload idle models", null, (_, _) => unloadIdle());
        menu.Items.Add(new Wf.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => exit());
        _icon.ContextMenuStrip = menu;
        _icon.MouseClick += (_, e) => { if (e.Button == Wf.MouseButtons.Left) show(); };
        Update("", null, 0, 0, 0, 0);
    }

    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

    /// <summary>tempF null = no reading yet.</summary>
    public void Update(string card, int? tempF, int busy, int memUsedMB, int memTotalMB, int models)
    {
        var tile = tempF is null ? Drw.Color.FromArgb(0x6B, 0x71, 0x7C)
                 : tempF >= 176 ? Drw.Color.FromArgb(0xE5, 0x48, 0x48)     // 80 C
                 : tempF >= 158 ? Drw.Color.FromArgb(0xE0, 0x9A, 0x1F)     // 70 C
                 : Drw.Color.FromArgb(0x2F, 0x9E, 0x6B);
        using var bmp = new Drw.Bitmap(32, 32);
        using (var g = Drw.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drw.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = Drw.Text.TextRenderingHint.AntiAliasGridFit;
            using var path = Round(new Drw.RectangleF(0, 0, 32, 32), 7);
            using (var b = new Drw.SolidBrush(tile)) g.FillPath(b, path);
            g.SetClip(path);
            using (var track = new Drw.SolidBrush(Drw.Color.FromArgb(90, 0, 0, 0))) g.FillRectangle(track, 0, 26, 32, 6);
            using (var bar = new Drw.SolidBrush(Drw.Color.White)) g.FillRectangle(bar, 0, 26, 32f * Math.Clamp(busy, 0, 100) / 100f, 6);
            g.ResetClip();
            var text = tempF?.ToString() ?? "--";
            using var font = new Drw.Font("Segoe UI", text.Length >= 3 ? 14f : 17f, Drw.FontStyle.Bold, Drw.GraphicsUnit.Pixel);
            var sz = g.MeasureString(text, font);
            using var white = new Drw.SolidBrush(Drw.Color.White);
            g.DrawString(text, font, white, (32 - sz.Width) / 2f + 1, (26 - sz.Height) / 2f + 1);
        }
        var h = bmp.GetHicon();
        var next = (Drw.Icon)Drw.Icon.FromHandle(h).Clone();
        DestroyIcon(h);
        _icon.Icon = next;
        _current?.Dispose();
        _current = next;

        var tip = tempF is null ? "GPU Monitor: no reading"
            : $"{card}  {tempF}°F  {busy}% busy\n{memUsedMB / 1024.0:N1} of {memTotalMB / 1024.0:N0} GB  ·  {models} model(s) loaded";
        _icon.Text = tip.Length > 63 ? tip[..63] : tip;   // NotifyIcon limit
    }

    static Drw.Drawing2D.GraphicsPath Round(Drw.RectangleF r, float rad)
    {
        float d = rad * 2;
        var p = new Drw.Drawing2D.GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _current?.Dispose();
    }
}
