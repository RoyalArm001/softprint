using System.Drawing.Drawing2D;

namespace EpsonAM5000Monitor;

internal static class AppLogo
{
    public static void Draw(Graphics graphics, Rectangle bounds)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;

        var size = Math.Min(bounds.Width, bounds.Height);
        var x = bounds.X + (bounds.Width - size) / 2f;
        var y = bounds.Y + (bounds.Height - size) / 2f;
        var rect = new RectangleF(x, y, size, size);
        var radius = size * 0.22f;

        using (var bgPath = RoundedRect(rect, radius))
        using (var bgBrush = new LinearGradientBrush(
            rect,
            Color.FromArgb(24, 72, 134),
            Color.FromArgb(46, 118, 192),
            LinearGradientMode.ForwardDiagonal))
        {
            graphics.FillPath(bgBrush, bgPath);
            using var borderPen = new Pen(Color.FromArgb(70, 255, 255, 255), Math.Max(1f, size * 0.025f));
            graphics.DrawPath(borderPen, bgPath);
        }

        // Top paper feed sheet
        var topPaper = new RectangleF(x + size * 0.29f, y + size * 0.16f, size * 0.42f, size * 0.20f);
        using (var topPaperPath = RoundedRect(topPaper, size * 0.05f))
        using (var paperBrush = new SolidBrush(Color.FromArgb(236, 245, 255)))
            graphics.FillPath(paperBrush, topPaperPath);

        // Main printer body
        var body = new RectangleF(x + size * 0.16f, y + size * 0.33f, size * 0.68f, size * 0.33f);
        using (var bodyPath = RoundedRect(body, size * 0.10f))
        using (var whiteBrush = new SolidBrush(Color.White))
            graphics.FillPath(whiteBrush, bodyPath);

        // Live online green indicator dot
        var dotSize = Math.Max(3f, size * 0.095f);
        using (var greenBrush = new SolidBrush(Color.FromArgb(34, 197, 94)))
            graphics.FillEllipse(greenBrush, x + size * 0.70f, y + size * 0.39f, dotSize, dotSize);

        // Output slot
        var slot = new RectangleF(x + size * 0.25f, y + size * 0.55f, size * 0.50f, size * 0.07f);
        using (var slotBrush = new SolidBrush(Color.FromArgb(29, 78, 137)))
            graphics.FillRectangle(slotBrush, slot);

        // Printed output report sheet
        var outPaper = new RectangleF(x + size * 0.28f, y + size * 0.58f, size * 0.44f, size * 0.27f);
        using (var outPath = RoundedRect(outPaper, size * 0.05f))
        using (var outBrush = new SolidBrush(Color.FromArgb(245, 250, 255)))
        using (var outPen = new Pen(Color.FromArgb(28, 76, 138), Math.Max(1f, size * 0.028f)))
        {
            graphics.FillPath(outBrush, outPath);
            graphics.DrawPath(outPen, outPath);
        }

        // Report lines on output sheet
        using var linePen = new Pen(Color.FromArgb(36, 98, 168), Math.Max(1.2f, size * 0.042f))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };
        graphics.DrawLine(linePen, x + size * 0.35f, y + size * 0.67f, x + size * 0.65f, y + size * 0.67f);
        graphics.DrawLine(linePen, x + size * 0.35f, y + size * 0.76f, x + size * 0.57f, y + size * 0.76f);
    }

    public static Icon CreateAppIcon()
    {
        try
        {
            var extracted = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (extracted is not null) return extracted;
        }
        catch { }

        using var bitmap = new Bitmap(64, 64);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.Clear(Color.Transparent);
            Draw(g, new Rectangle(0, 0, 64, 64));
        }
        var hIcon = bitmap.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath RoundedRect(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        var d = Math.Min(radius * 2f, Math.Min(rect.Width, rect.Height));
        if (d <= 0.1f)
        {
            path.AddRectangle(rect);
            return path;
        }
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
