using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using BassSplit.Audio;

namespace BassSplit;

/// <summary>
/// Tray icons drawn at runtime from the app mark (three bars):
/// Bass = teal bars falling off to the right, Full = level amber bars, Off = dim grey.
/// Muted adds a red slash; a yellow dot means the engine is waiting or has a problem.
/// </summary>
internal static class TrayIcons
{
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr h);

    private static readonly Dictionary<string, Icon> Cache = new();
    private static readonly Color Teal = Color.FromArgb(79, 209, 189);
    private static readonly Color Amber = Color.FromArgb(240, 178, 74);
    private static readonly Color Grey = Color.FromArgb(150, 156, 166);

    public static Icon Get(SplitMode mode, bool muted, bool problem)
    {
        var size = SystemInformation.SmallIconSize;
        string key = $"{mode}{muted}{problem}{size.Width}";
        if (Cache.TryGetValue(key, out var ic)) return ic;
        int s = size.Width;
        using var bmp = new Bitmap(s, s);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);

            var (color, heights, alphas) = mode switch
            {
                SplitMode.Bass => (Teal, new[] { 1.0, 0.62, 0.34 }, new[] { 255, 215, 170 }),
                SplitMode.Full => (Amber, new[] { 0.86, 0.86, 0.86 }, new[] { 255, 255, 255 }),
                _ => (Grey, new[] { 1.0, 0.62, 0.34 }, new[] { 150, 120, 95 }),
            };
            if (muted) alphas = alphas.Select(a => a * 45 / 100).ToArray();

            // Pixel-aligned bars: 3 bars, 2 gaps, centred.
            int pad = Math.Max(1, (int)Math.Round(s * 0.09));
            int avail = s - 2 * pad;
            int gap = Math.Max(1, (int)Math.Round(avail * 0.13));
            int bw = (avail - 2 * gap) / 3;
            int x0 = (s - (3 * bw + 2 * gap)) / 2;
            int baseY = s - pad;
            for (int i = 0; i < 3; i++)
            {
                int h = Math.Max(2, (int)Math.Round(avail * heights[i]));
                using var b = new SolidBrush(Color.FromArgb(alphas[i], color));
                using var path = Rounded(new RectangleF(x0 + i * (bw + gap), baseY - h, bw, h), Math.Min(bw / 2f, s * 0.08f));
                g.FillPath(b, path);
            }

            if (muted)
            {
                float w = Math.Max(2f, s / 7.5f);
                using var pen = new Pen(Color.FromArgb(239, 107, 107), w) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawLine(pen, s * 0.16f, s * 0.84f, s * 0.84f, s * 0.16f);
            }
            if (problem)
            {
                float d = s * 0.44f;
                using var ring = new SolidBrush(Color.FromArgb(230, 20, 22, 26));
                g.FillEllipse(ring, s - d - 0.5f, -0.5f, d + 1, d + 1);
                using var dot = new SolidBrush(Color.FromArgb(242, 193, 78));
                g.FillEllipse(dot, s - d + 1, 1, d - 2, d - 2);
            }
        }
        IntPtr hIcon = bmp.GetHicon();
        var icon = (Icon)Icon.FromHandle(hIcon).Clone();
        DestroyIcon(hIcon);
        Cache[key] = icon;
        return icon;
    }

    private static GraphicsPath Rounded(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
        if (d < 0.5f) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}
