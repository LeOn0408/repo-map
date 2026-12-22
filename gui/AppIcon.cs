using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace RepoMap;

/// <summary>Иконка приложения: градиентный скруглённый квадрат с «картой» из трёх узлов.
/// Рисуется кодом; app.ico для exe собирается командой <c>RepoMap.exe --make-icon app.ico</c>.</summary>
internal static class AppIcon
{
    private static readonly int[] Sizes = { 16, 20, 24, 32, 40, 48, 64, 128, 256 };

    public static Bitmap Render(int size)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);

        float s = size;
        var pad = Math.Max(0.5f, s * 0.03f);
        var rect = new RectangleF(pad, pad, s - pad * 2, s - pad * 2);
        using (var path = RoundF(rect, s * 0.23f))
        using (var br = new LinearGradientBrush(rect, Color.FromArgb(34, 211, 238), Color.FromArgb(139, 92, 246), 45f))
            g.FillPath(br, path);

        // узлы карты и связи между ними
        var dark = Color.FromArgb(10, 14, 24);
        var a = new PointF(s * 0.30f, s * 0.32f);
        var b = new PointF(s * 0.70f, s * 0.32f);
        var c = new PointF(s * 0.70f, s * 0.70f);
        var d = new PointF(s * 0.30f, s * 0.70f);
        using (var pen = new Pen(Color.FromArgb(230, dark), Math.Max(1.2f, s * 0.07f)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            g.DrawLine(pen, a, b);
            g.DrawLine(pen, a, d);
            g.DrawLine(pen, d, c);
        }
        var r = Math.Max(1.6f, s * 0.11f);
        using (var nb = new SolidBrush(dark))
        {
            foreach (var p in new[] { a, b, d })
                g.FillEllipse(nb, p.X - r, p.Y - r, r * 2, r * 2);
        }
        // «найденный» узел — светлый
        using (var hb = new SolidBrush(Color.White))
            g.FillEllipse(hb, c.X - r * 1.15f, c.Y - r * 1.15f, r * 2.3f, r * 2.3f);
        using (var hp = new Pen(dark, Math.Max(1f, s * 0.035f)))
            g.DrawEllipse(hp, c.X - r * 1.15f, c.Y - r * 1.15f, r * 2.3f, r * 2.3f);
        return bmp;
    }

    private static GraphicsPath RoundF(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        var d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    /// <summary>ICO из PNG-кадров всех размеров.</summary>
    public static byte[] IcoBytes()
    {
        var frames = Sizes.Select(sz =>
        {
            using var bmp = Render(sz);
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            return (sz, data: ms.ToArray());
        }).ToList();

        using var outMs = new MemoryStream();
        using var w = new BinaryWriter(outMs);
        w.Write((short)0);              // reserved
        w.Write((short)1);              // icon
        w.Write((short)frames.Count);
        var offset = 6 + 16 * frames.Count;
        foreach (var (sz, data) in frames)
        {
            w.Write((byte)(sz >= 256 ? 0 : sz));
            w.Write((byte)(sz >= 256 ? 0 : sz));
            w.Write((byte)0);           // палитра
            w.Write((byte)0);
            w.Write((short)1);          // planes
            w.Write((short)32);         // bpp
            w.Write(data.Length);
            w.Write(offset);
            offset += data.Length;
        }
        foreach (var (_, data) in frames) w.Write(data);
        w.Flush();
        return outMs.ToArray();
    }

    public static Icon Create() => new(new MemoryStream(IcoBytes()));
}
