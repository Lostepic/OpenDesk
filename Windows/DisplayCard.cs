using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace OpenDesk;

internal sealed class DisplayCard : RadioButton
{
    private static readonly Color Accent = Color.FromArgb(186, 174, 255);
    private static readonly Color Muted = Color.FromArgb(165, 170, 186);
    private ConnectedDevice? device;
    private byte[]? lastJpeg;
    private Bitmap? preview;
    private bool decoding;
    private long nextPreview;

    internal ConnectedDevice? Device => device;

    internal DisplayCard()
    {
        Appearance = Appearance.Button;
        AutoSize = false;
        Dock = DockStyle.Fill;
        TextAlign = ContentAlignment.MiddleLeft;
        DoubleBuffered = true;
        Cursor = Cursors.Hand;
        BackColor = Color.FromArgb(19, 21, 30);
    }

    internal void SetDevice(ConnectedDevice? value)
    {
        if (Equals(device, value)) return;
        if (device?.Id != value?.Id)
        {
            preview?.Dispose();
            preview = null;
            lastJpeg = null;
            nextPreview = 0;
        }
        device = value;
        Text = value?.Name ?? "";
        AccessibleName = value?.Name;
        AccessibleDescription = value is null ? "" :
            $"{value.Display}, {value.DisplaySize.Width} by {value.DisplaySize.Height}, " +
            (value.Live ? "streaming" : "waiting for video");
        Invalidate();
    }

    internal async void RefreshPreview(DeviceConnections connections)
    {
        if (decoding || device is not { Live: true } current || Environment.TickCount64 < nextPreview) return;
        nextPreview = Environment.TickCount64 + 1000;
        byte[]? jpeg = connections.Preview(current.Id);
        if (jpeg is null || ReferenceEquals(jpeg, lastJpeg)) return;
        lastJpeg = jpeg;
        decoding = true;
        try
        {
            var image = await Task.Run(() =>
            {
                using var source = new MemoryStream(jpeg, writable: false);
                using var photo = Image.FromStream(source);
                var thumbnail = new Bitmap(320, Math.Clamp(320 * photo.Height / photo.Width, 1, 640),
                    PixelFormat.Format24bppRgb);
                using var graphics = Graphics.FromImage(thumbnail);
                graphics.DrawImage(photo, 0, 0, thumbnail.Width, thumbnail.Height);
                return thumbnail;
            });
            if (IsDisposed || current.Id != device?.Id)
            {
                image.Dispose();
                return;
            }
            preview?.Dispose();
            preview = image;
            Invalidate();
        }
        catch (Exception ex) when (ex is ArgumentException or System.Runtime.InteropServices.ExternalException)
        {
            // A later frame can replace an unavailable preview.
        }
        finally { decoding = false; }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        float scale = DeviceDpi / 96f;
        g.ScaleTransform(scale, scale);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float w = Width / scale, h = Height / scale;
        if (w < 20 || h < 50) return;
        var panel = new RectangleF(1, 1, w - 2, h - 2);
        using var shape = Rounded(panel, 14);
        using var wash = new LinearGradientBrush(panel,
            Checked ? Color.FromArgb(49, 46, 71) : Color.FromArgb(40, 43, 57),
            Checked ? Color.FromArgb(31, 30, 47) : Color.FromArgb(27, 30, 41), 70f);
        g.FillPath(wash, shape);
        using var border = new Pen(Checked ? Accent : Color.FromArgb(66, 70, 87), Checked ? 2 : 1);
        g.DrawPath(border, shape);
        if (device is not { } d) return;

        using var indicator = new SolidBrush(d.Live ? Color.FromArgb(130, 223, 186) : Color.FromArgb(235, 192, 127));
        g.FillEllipse(indicator, 16, 17, 7, 7);
        using var small = new Font(Font.FontFamily, 11, FontStyle.Regular, GraphicsUnit.Pixel);
        using var title = new Font(Font.FontFamily, 17, FontStyle.Bold, GraphicsUnit.Pixel);
        using var secondary = new SolidBrush(Muted);
        using var primary = new SolidBrush(Color.FromArgb(242, 242, 250));
        g.DrawString(d.Live ? "Streaming" : "Connecting", small, secondary, 27, 13);
        using var selectionPen = new Pen(Checked ? Accent : Muted, 1.25f);
        g.DrawEllipse(selectionPen, w - 30, 14, 13, 13);
        if (Checked)
        {
            using var selected = new SolidBrush(Accent);
            g.FillEllipse(selected, w - 27, 17, 7, 7);
        }

        DrawChassis(g, w, h - 94, d);
        using var textFormat = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
        g.DrawString(d.Name, title, primary, new RectangleF(14, h - 54, w - 28, 23), textFormat);
        g.DrawString($"{d.DisplaySize.Width} × {d.DisplaySize.Height}    ·    {d.Display}", small, secondary,
            new RectangleF(15, h - 28, w - 30, 17), textFormat);
        if (Focused && ShowFocusCues)
        {
            using var focus = new Pen(Color.White) { DashStyle = DashStyle.Dot };
            g.DrawRectangle(focus, 6, 6, w - 12, h - 12);
        }
    }

    private void DrawChassis(Graphics g, float width, float space, ConnectedDevice d)
    {
        bool show = d.Name.Contains("Echo Show", StringComparison.OrdinalIgnoreCase);
        bool compact = show && d.Name.Contains("Show 5", StringComparison.OrdinalIgnoreCase);
        float aspect = Math.Clamp(d.DisplaySize.Width / (float)Math.Max(1, d.DisplaySize.Height), .48f, 3.2f);
        float bezel = compact ? 7 : 6;
        float frameWidth = Math.Min(width * .77f, (space - 8) * aspect);
        if (compact) frameWidth *= .72f;
        float faceHeight = (frameWidth - 2 * bezel) / aspect + 2 * bezel;
        float depth = show ? frameWidth * .073f : 3;
        float x = (width - frameWidth - depth) / 2, y = 34 + (space - faceHeight) / 2;
        var face = new RectangleF(x, y, frameWidth, faceHeight);
        using var shade = new SolidBrush(Color.FromArgb(65, 0, 0, 0));
        g.FillEllipse(shade, x - 6, face.Bottom - 5, frameWidth + depth + 13, 12);

        if (show)
        {
            using var side = new GraphicsPath();
            side.AddPolygon([new PointF(face.Right - 5, y + 1), new PointF(face.Right + depth, y + 13),
                new PointF(face.Right + depth * .80f, face.Bottom - 10), new PointF(face.Right - 5, face.Bottom - 1)]);
            using var cloth = new HatchBrush(HatchStyle.SmallConfetti, Color.FromArgb(90, 92, 96), Color.FromArgb(46, 47, 52));
            g.FillPath(cloth, side);
        }

        using var rim = Rounded(face, 7);
        using var plastic = new LinearGradientBrush(face, Color.FromArgb(45, 46, 50), Color.FromArgb(10, 11, 14), 100f);
        using var edge = new Pen(Color.FromArgb(101, 102, 110), 1);
        g.FillPath(plastic, rim);
        g.DrawPath(edge, rim);
        RectangleF glass = RectangleF.Inflate(face, -bezel, -bezel);
        using var screen = Rounded(glass, 2);
        var saved = g.Save();
        g.SetClip(screen);
        g.FillRectangle(Brushes.Black, glass);
        if (preview is not null)
        {
            float fit = Math.Min(glass.Width / preview.Width, glass.Height / preview.Height);
            float pw = preview.Width * fit, ph = preview.Height * fit;
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.DrawImage(preview, glass.X + (glass.Width - pw) / 2, glass.Y + (glass.Height - ph) / 2, pw, ph);
        }
        g.Restore(saved);
        if (show)
        {
            g.FillEllipse(Brushes.Black, face.Right - 14, y + 1.5f, 3.5f, 3.5f);
            using var lens = new SolidBrush(Color.FromArgb(85, 106, 131));
            g.FillEllipse(lens, face.Right - 13.4f, y + 2, 1.6f, 1.6f);
        }
    }

    private static GraphicsPath Rounded(RectangleF r, float radius)
    {
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) preview?.Dispose();
        base.Dispose(disposing);
    }
}
