using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace WattScope.UI.Services;

public static class TrayIconGenerator
{
    public static Icon CreateWattScopeTrayIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var bgBrush = new SolidBrush(Color.FromArgb(255, 11, 15, 20));
            using var ringPen = new Pen(Color.FromArgb(255, 16, 185, 129), 2.5f);
            g.FillEllipse(bgBrush, 2, 2, 28, 28);
            g.DrawEllipse(ringPen, 2, 2, 28, 28);

            // Stylized emerald/teal lightning bolt
            var bolt = new[]
            {
                new PointF(18f, 6f),
                new PointF(10f, 17f),
                new PointF(16f, 17f),
                new PointF(14f, 26f),
                new PointF(22f, 14f),
                new PointF(16f, 14f)
            };
            using var boltBrush = new SolidBrush(Color.FromArgb(255, 20, 184, 166));
            g.FillPolygon(boltBrush, bolt);
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var tempIcon = Icon.FromHandle(hIcon);
            return (Icon)tempIcon.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
