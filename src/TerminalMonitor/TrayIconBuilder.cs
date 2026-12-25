using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace TerminalMonitor;

public static class TrayIconBuilder
{
    public static Icon CreateIcon(bool hasActiveSessions)
    {
        const int size = 32;
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);

            // Dark slate rounded terminal badge
            using (var bgPath = RoundedRect(new Rectangle(1, 1, size - 2, size - 2), 6))
            using (var bgBrush = new SolidBrush(Color.FromArgb(255, 30, 41, 59)))
            using (var borderPen = new Pen(Color.FromArgb(255, 71, 85, 105), 1.5f))
            {
                g.FillPath(bgBrush, bgPath);
                g.DrawPath(borderPen, bgPath);
            }

            // Crisp >_ prompt glyph
            using (var font = new Font("Consolas", 11.5f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var textBrush = new SolidBrush(Color.FromArgb(255, 241, 245, 249)))
            {
                g.DrawString(">_", font, textBrush, new PointF(4f, 8f));
            }

            // Active status dot in bottom-right corner
            Color dotColor = hasActiveSessions
                ? Color.FromArgb(255, 16, 185, 129) // Emerald green
                : Color.FromArgb(255, 100, 116, 139); // Muted slate
            using (var dotBrush = new SolidBrush(dotColor))
            using (var ringPen = new Pen(Color.FromArgb(255, 15, 23, 42), 1.5f))
            {
                var dotRect = new Rectangle(21, 21, 8, 8);
                g.FillEllipse(dotBrush, dotRect);
                g.DrawEllipse(ringPen, dotRect);
            }
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var tmp = Icon.FromHandle(hIcon);
            return (Icon)tmp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
