using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace RogxPowerDaemon;

internal enum OrbitGlyph
{
    Leaf, Waves, Bolt, Sliders, Timer, Close, Moon, Battery, Grid, Graph, Apps, Cpu,
    History, Auto, Pause, Screen, Check, Back, Pin, More, Power, Play, Clock, Eye,
    Reset, Keyboard, Home, Gear, Chart, Sun, Manual, Cancel, Refresh, Info, Usb, Trash, Forward, Wifi, Plus
}

internal static class OrbitArt
{
    private static readonly OrbitGlyph[] Modes = { OrbitGlyph.Leaf, OrbitGlyph.Waves, OrbitGlyph.Bolt };
    internal static OrbitGlyph Mode(int index) => Modes[Math.Clamp(index, 0, Modes.Length - 1)];

    internal static void Dot(Graphics g, PointF center, float radius, Color color)
    {
        using var brush = new SolidBrush(color);
        g.FillEllipse(brush, center.X - radius, center.Y - radius, radius * 2, radius * 2);
    }

    internal static void FocusArc(Graphics g, RectangleF bounds, Color color)
    {
        var rect = RectangleF.Inflate(bounds, -2, -2);
        using var pen = new Pen(color, Math.Max(1.6f, bounds.Width / 92f)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawArc(pen, rect, 203, 134);
    }

    private static void RoundRect(Graphics g, Pen pen, RectangleF r, float radius)
    {
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        using var path = new GraphicsPath();
        path.AddArc(r.Left, r.Top, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        g.DrawPath(pen, path);
    }

    // Keep one raster per visible view. The live marks and power halo are drawn separately.
    private static readonly List<(int Size, int Phase, bool Silk, Bitmap Image)> Surfaces = new(3);
    private static readonly float[] Terrain = CreateTerrain();

    private static float[] CreateTerrain()
    {
        var seed = new Random(7635);
        var field = new float[256 * 256];
        for (int i = 0; i < field.Length; i++) field[i] = seed.NextSingle();
        return field;
    }

    private static float Noise(float x, float y)
    {
        int i = (int)MathF.Floor(x), j = (int)MathF.Floor(y);
        float u = x - i, v = y - j;
        int a = i & 255, b = (i + 1) & 255, p = (j & 255) << 8, q = ((j + 1) & 255) << 8;
        return (1 - v) * ((1 - u) * Terrain[p + a] + u * Terrain[p + b]) +
            v * ((1 - u) * Terrain[q + a] + u * Terrain[q + b]);
    }

    private static Bitmap Moon(int size, int phase, bool silk)
    {
        int index = Surfaces.FindIndex(entry => entry.Size == size && entry.Phase == phase && entry.Silk == silk);
        if (index >= 0)
        {
            var cached = Surfaces[index];
            Surfaces.RemoveAt(index);
            Surfaces.Add(cached);
            return cached.Image;
        }
        var bitmap = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
        var data = bitmap.LockBits(new Rectangle(0, 0, size, size), ImageLockMode.WriteOnly, bitmap.PixelFormat);
        try { WriteMoon(data, size, phase, silk); }
        finally { bitmap.UnlockBits(data); }
        if (Surfaces.Count == 3)
        {
            Surfaces[0].Image.Dispose();
            Surfaces.RemoveAt(0);
        }
        Surfaces.Add((size, phase, silk, bitmap));
        return bitmap;
    }

    // A single scanline avoids a second, full-size allocation on the large object heap.
    private static void WriteMoon(BitmapData data, int size, int phase, bool silk)
    {
        var pixels = new int[size];
        float radius = size * .366f, half = (size - 1) / 2f;
        float art = silk ? .38f : .35f;
        float fraction = phase / 100f;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float a = (x - half) / radius, b = (y - half) / radius;
                float d = MathF.Sqrt(a * a + b * b), edge = d - 1;
                if (edge > .35f)
                {
                    pixels[x] = 0;
                    continue;
                }
                float sun = (.73f * a - .683f * b) / Math.Max(d, .001f);
                float lit = Math.Max(0, sun);
                float flare = MathF.Pow(lit, 45);
                float intensity;
                if (edge > 0)
                {
                    float veil = .78f + .42f * Noise(85 * a, 85 * b);
                    intensity = ((9 + lit * 70 + flare * 155) * MathF.Exp(-edge * 14) +
                        (14 + lit * 180) * MathF.Exp(-edge * 78)) * veil * (1 - edge / .35f);
                }
                else
                {
                    float z = MathF.Sqrt(Math.Max(0, 1 - d * d));
                    float p = 6 * a + 2 * z, q = 6 * b + 4 * z;
                    float rough = .31f * Noise(p, q) + .32f * Noise(3 * p, 3 * q) +
                        .21f * Noise(12 * p, 12 * q) + .16f * Terrain[(y & 255) * 256 + (x & 255)];
                    float crescent = Math.Max(0, sun - z * (2.95f - 1.94f * fraction + .62f * rough));
                    intensity = (14 * (1 - z) + crescent * crescent * (240 + fraction * 245) +
                        14 * lit * lit * lit * MathF.Pow(1 - z, 3)) * (.18f + 1.52f * rough);
                    if (silk)
                    {
                        float strand = 0;
                        for (int k = -3; k <= 3; k++)
                        {
                            float dist = b + .24f * a - .23f * MathF.Sin(3.7f * a + k * .22f) - k * .046f;
                            strand += MathF.Exp(-MathF.Abs(dist) * 104);
                        }
                        intensity = intensity * .54f + strand * 239 * z;
                    }
                }
                intensity += (42 + 148 * lit + 153 * flare) * MathF.Exp(-MathF.Abs(edge) * radius * 1.38f);
                float luminance = intensity * art;
                int red = Math.Clamp((int)(luminance * (silk ? 1 : .86f)), 0, 255);
                int green = Math.Clamp((int)(luminance * .946f), 0, 255);
                int blue = Math.Clamp((int)(luminance * (silk ? .87f : 1.04f)), 0, 255);
                int alpha = edge < 0 ? 255 : Math.Max(red, blue);
                pixels[x] = (alpha << 24) | (red << 16) | (green << 8) | blue;
            }
            Marshal.Copy(pixels, 0, data.Scan0 + y * data.Stride, size);
        }
    }

    internal static int HaloAlpha(float? watts, bool silk = false)
    {
        if (watts is not > 0) return 0;
        float magnitude = Math.Clamp(watts.Value / 32f, 0, 1);
        return (int)((silk ? .38f : .35f) * (25 + 125 * magnitude));
    }

    internal static void Disc(Graphics g, RectangleF bounds, float? battery, float? watts, bool silk = false)
    {
        float side = Math.Min(bounds.Width, bounds.Height);
        if (side < 4) return;
        var state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float cx = bounds.Left + bounds.Width / 2, cy = bounds.Top + bounds.Height / 2;
        float r = side * .424f, stroke = Math.Max(.9f, side / 248f);
        Color accent = battery is <= 20 ? Color.FromArgb(244, 187, 130) :
            silk ? Color.FromArgb(251, 228, 201) : Color.FromArgb(211, 231, 255);
        int alpha = HaloAlpha(watts, silk);
        if (alpha > 0)
        {
            using var path = new GraphicsPath();
            path.AddEllipse(bounds);
            using var haze = new PathGradientBrush(path)
            {
                CenterPoint = new PointF(cx + side * .239f, cy - side * .239f),
                CenterColor = Color.FromArgb(alpha, accent),
                SurroundColors = new[] { Color.FromArgb(0, accent) }
            };
            g.FillPath(haze, path);
        }
        using var transform = g.Transform;
        int size = Math.Clamp((int)Math.Round(side * transform.Elements[0]), 72, 720);
        var texture = Moon(size, (int)Math.Round(battery ?? 0), silk);
        g.DrawImage(texture, cx - side / 2, cy - side / 2, side, side);
        var track = new RectangleF(cx - r, cy - r, r * 2, r * 2);
        using var ring = new Pen(Color.FromArgb(55, accent), stroke);
        if (battery == null) ring.DashPattern = new[] { 8f, 7f };
        g.DrawEllipse(ring, track);
        if (battery is float percent)
        {
            float sweep = percent * 3.6f;
            using var arc = new Pen(Color.FromArgb(185, accent), stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            if (sweep > 0) g.DrawArc(arc, track, -90, sweep);
            using var tick = new Pen(accent, stroke * .85f);
            for (int i = 0; i < 100; i++)
            {
                bool major = i % 5 == 0;
                float angle = (i * 3.6f - 90) * MathF.PI / 180f;
                float x = MathF.Cos(angle), y = MathF.Sin(angle);
                float inner = r + side * .017f, outer = inner + side * (major ? .022f : .010f);
                tick.Color = Color.FromArgb(i < percent ? (major ? 178 : 78) : (major ? 58 : 30), accent);
                g.DrawLine(tick, cx + x * inner, cy + y * inner, cx + x * outer, cy + y * outer);
            }
            float end = (sweep - 90) * MathF.PI / 180;
            var point = new PointF(cx + MathF.Cos(end) * r, cy + MathF.Sin(end) * r);
            Dot(g, point, side * .030f, Color.FromArgb(25, accent));
            Dot(g, point, side * .019f, Color.FromArgb(72, accent));
            Dot(g, point, Math.Max(2, side * .012f), accent);
        }
        g.Restore(state);
    }
    // The veil is static. Moving the light boundary and the charge marker only composites the cached image.
    private const int AuroraSize = 640;
    private static readonly Lazy<int[][]> AuroraTexture = new(CreateAurora);
    private static Bitmap? _litAurora;
    private static int _litPhase = -2;

    private static Bitmap LitAurora(int phase)
    {
        if (_litAurora != null && _litPhase == phase) return _litAurora;
        const int size = AuroraSize;
        var image = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
        var data = image.LockBits(new Rectangle(0, 0, size, size), ImageLockMode.WriteOnly, image.PixelFormat);
        try
        {
            var gain = new int[size];
            float boundary = .03f + .0094f * phase;
            for (int x = 0; x < size; x++)
            {
                float t = Math.Clamp(.5f + (x / (float)size - boundary) / .18f, 0, 1);
                float brightness = phase <= 0 ? .2f : phase == 100 ? 1 : 1 - .8f * t * t * (3 - 2 * t);
                gain[x] = (int)Math.Round(256 * brightness);
            }
            var row = new int[size];
            var texture = AuroraTexture.Value;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    int color = texture[y][x];
                    int light = gain[x];
                    int red = ((color >> 16) & 255) * light >> 8;
                    int green = ((color >> 8) & 255) * light >> 8;
                    int blue = (color & 255) * light >> 8;
                    int alpha = Math.Max(red, Math.Max(green, blue));
                    row[x] = (alpha << 24) | (red << 16) | (green << 8) | blue;
                }
                Marshal.Copy(row, 0, data.Scan0 + y * data.Stride, size);
            }
        }
        finally { image.UnlockBits(data); }
        _litAurora?.Dispose();
        _litAurora = image;
        _litPhase = phase;
        return image;
    }

    private static int[][] CreateAurora()
    {
        const int size = AuroraSize;
        var texture = new int[size][];
        for (int y = 0; y < size; y++)
        {
            var row = texture[y] = new int[size];
            float height = .62f - y / (float)size;
            if (height > .57f || height < -.28f) continue;
            float sky = Math.Clamp((.55f - height) / .17f, 0, 1);
            bool reflection = height < 0;
            for (int x = 0; x < size; x++)
            {
                float u = x / (float)size;
                float ripple = Noise(9 * u, y * .88f);
                float v = reflection ? -height * 1.82f + .09f * (ripple - .5f) : height;
                float envelope = MathF.Sin(u * MathF.PI);
                float fold = MathF.Sin(6.2f * u - .64f);
                float arc = .064f + envelope * (.16f + .065f * fold - .085f * MathF.Sin(10 * u + .23f));
                float width = .021f + .13f * envelope;
                float t = (v - arc) / width;
                float weave = .36f * Noise(u * 70, t * 3) + .64f * Noise(u * 230, t);
                float light = MathF.Exp(-1.2f * MathF.Abs(t)) * (.32f + .44f * weave);
                float ridge = 0;
                for (int layer = 0; layer < 3; layer++)
                {
                    float f = u + layer * .043f;
                    float wave = MathF.Sin(f * 10 - layer * 1.8f + .4f);
                    float z = .05f + envelope * (.19f - .051f * layer - .113f * wave + .034f * MathF.Sin(15 * f));
                    float d = (v - z) / width;
                    float strand = .5f + .5f * MathF.Cos(65 * MathF.Log(1 + MathF.Abs(d)));
                    float shade = d < 0 ? 10 : 3.7f;
                    light += (.13f + .29f * strand) * MathF.Exp(-MathF.Abs(d) * shade);
                    ridge += MathF.Exp(-MathF.Abs(d) * 92) * (1 - layer * .19f);
                }
                float glimmer = MathF.Exp(-MathF.Abs(height) * 21);
                float fade = envelope * (reflection ? (.05f + .29f * ripple) * Math.Clamp(1 + height * 4, 0, 1) : sky * sky);
                float glow = fade * (light + .21f * glimmer);
                float white = fade * (.52f * ridge + .36f * glow * glow);
                float violet = Math.Clamp(.94f - 1.55f * u + v, 0, 1);
                int red = (int)Math.Clamp(255 * (glow * (.04f + .44f * violet) + white), 0, 255);
                int green = (int)Math.Clamp(255 * (glow * (1.04f - .79f * violet) + white), 0, 255);
                int blue = (int)Math.Clamp(255 * (glow * (.71f + .65f * violet) + white), 0, 255);
                row[x] = (red << 16) | (green << 8) | blue;
            }
        }
        return texture;
    }

    internal static void Aurora(Graphics g, RectangleF bounds, float? battery, int limit, bool charging, bool expanded)
    {
        float side = Math.Min(bounds.Width, bounds.Height);
        if (side < 4) return;
        var state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float left = bounds.Left + (bounds.Width - side) / 2;
        float top = bounds.Top + (bounds.Height - side) / 2 - (expanded ? .09f * side : 0);
        float horizon = top + .62f * side;
        float start = left + side * .03f, width = side * .94f;
        float x = start + width * (battery ?? 0) / 100;
        var texture = LitAurora((int)Math.Round(battery ?? -1));
        g.DrawImage(texture, new RectangleF(left, top, side, side));
        Color ice = battery <= 20 ? Style.Amber : Color.FromArgb(193, 255, 246);
        float fine = Math.Max(1, .003f * side);
        using var line = new Pen(Color.FromArgb(78, ice), fine);
        g.DrawLine(line, start, horizon, start + width, horizon);
        if (battery.HasValue)
        {
            line.Color = Color.FromArgb(187, ice);
            g.DrawLine(line, start, horizon, x, horizon);
            float r = side * (charging ? .085f : .048f);
            using var path = new GraphicsPath();
            path.AddEllipse(x - r, horizon - r, r * 2, r * 2);
            using var halo = new PathGradientBrush(path)
            {
                CenterColor = ice, SurroundColors = new[] { Color.FromArgb(0, ice) },
                Blend = new Blend { Positions = new[] { 0f, .4f, .8f, 1f }, Factors = new[] { 0f, .08f, .36f, 1f } }
            };
            g.FillPath(halo, path);
            g.DrawLine(line, x, horizon - r * .55f, x, horizon + r * .55f);
            Dot(g, new PointF(x, horizon), Math.Max(1.6f, side * .009f), Color.White);
            if (charging) Draw(g, OrbitGlyph.Bolt, new RectangleF(x - side * .035f, horizon - r - side * .086f, side * .07f, side * .07f), ice);
        }
        if (limit is >= 50 and <= 100)
        {
            float cap = start + width * limit / 100;
            float mark = Math.Max(2, .014f * side);
            float y = horizon + side * .087f;
            using var ink = new SolidBrush(Style.Fg);
            g.FillPolygon(ink, new[] { new PointF(cap, y), new PointF(cap - mark, y + mark * 1.4f), new PointF(cap + mark, y + mark * 1.4f) });
        }
        g.Restore(state);
    }

    internal static void Draw(Graphics g, OrbitGlyph glyph, RectangleF bounds, Color color)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        var state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float side = Math.Min(bounds.Width, bounds.Height);
        g.TranslateTransform(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
        g.ScaleTransform(side / 32f, side / 32f);
        using var pen = new Pen(color, 1.65f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var fill = new SolidBrush(color);
        switch (glyph)
        {
            case OrbitGlyph.Leaf:
                using (var leaf = new GraphicsPath()) { leaf.AddBezier(-12, 10, -13, -4, 0, -15, 13, -11); leaf.AddBezier(13, -11, 14, 3, 3, 14, -12, 10); g.DrawPath(pen, leaf); }
                g.DrawBezier(pen, -10, 10, -3, 5, 3, -4, 11, -10); g.DrawLine(pen, -2, 1, 2, 8); break;
            case OrbitGlyph.Waves:
                g.DrawBezier(pen, -14, -3, -7, -15, 5, 8, 14, -6);
                g.DrawBezier(pen, -13, 5, -5, -7, 5, 16, 13, 2);
                break;
            case OrbitGlyph.Bolt: g.DrawPolygon(pen, new[] { new PointF(3,-15), new PointF(-10,2), new PointF(-1,2), new PointF(-3,15), new PointF(11,-4), new PointF(2,-4) }); break;
            case OrbitGlyph.Sliders:
                foreach (float x in new[] { -10f, 0f, 10f }) g.DrawLine(pen, x, -12, x, 12);
                g.FillEllipse(fill, -13, -5, 6, 6); g.FillEllipse(fill, -3, 5, 6, 6); g.FillEllipse(fill, 7, -8, 6, 6); break;
            case OrbitGlyph.Timer: case OrbitGlyph.Clock:
                g.DrawEllipse(pen, -12, -12, 24, 24); g.DrawLine(pen, 0, 0, 0, -7); g.DrawLine(pen, 0, 0, 7, 3);
                if (glyph == OrbitGlyph.Timer) { g.DrawLine(pen, -4, -16, 4, -16); g.DrawLine(pen, 0, -16, 0, -12); } break;
            case OrbitGlyph.Trash:
                g.DrawLine(pen, -12, -8, 12, -8);
                g.DrawArc(pen, -4, -12, 8, 8, 180, 180);
                g.DrawBezier(pen, -9, -8, -7, 12, -9, 12, 0, 12);
                g.DrawBezier(pen, 9, -8, 7, 12, 9, 12, 0, 12);
                g.DrawLine(pen, -3, -3, -2.5f, 6);
                g.DrawLine(pen, 3, -3, 2.5f, 6);
                break;
            case OrbitGlyph.Close: case OrbitGlyph.Cancel: g.DrawLine(pen, -8, -8, 8, 8); g.DrawLine(pen, 8, -8, -8, 8); break;
            case OrbitGlyph.Moon: g.DrawArc(pen, -11, -13, 24, 26, -72, 280); g.DrawArc(pen, -5, -10, 16, 20, 108, 144); break;
            case OrbitGlyph.Usb:
                RoundRect(g, pen, new RectangleF(-14, -7, 28, 14), 7);
                g.DrawLine(pen, -7, 0, 7, 0);
                break;
            case OrbitGlyph.Battery:
                RoundRect(g, pen, new RectangleF(-12, -8, 22, 16), 2); g.DrawRectangle(pen, 10, -4, 3, 8); g.DrawLine(pen, -8, 0, 5, 0); break;
            case OrbitGlyph.Grid: case OrbitGlyph.Apps:
                foreach (int x in new[] { -10, 2 }) foreach (int y in new[] { -10, 2 }) RoundRect(g, pen, new RectangleF(x, y, 8, 8), 2); break;
            case OrbitGlyph.Graph: case OrbitGlyph.Chart:
                g.DrawLine(pen, -12, 12, -12, -11); g.DrawLine(pen, -12, 12, 13, 12); g.DrawLines(pen, new[] { new PointF(-8,7), new PointF(-2,1), new PointF(3,4), new PointF(11,-7) }); break;
            case OrbitGlyph.Cpu:
                RoundRect(g, pen, new RectangleF(-9,-9,18,18),3); g.DrawRectangle(pen, -4,-4,8,8);
                foreach (int i in new[] { -5, 1, 7 }) { g.DrawLine(pen, i,-14,i,-9); g.DrawLine(pen,i,9,i,14); g.DrawLine(pen,-14,i,-9,i); g.DrawLine(pen,9,i,14,i); } break;
            case OrbitGlyph.Reset:
                g.DrawLines(pen, new[] { new PointF(-5,-12), new PointF(-12,-5), new PointF(-5,2) });
                g.DrawLine(pen,-12,-5,4,-5);
                g.DrawArc(pen,-4,-5,16,16,-90,180);
                g.DrawLine(pen,4,11,-4,11);
                break;
            case OrbitGlyph.History:
                g.DrawArc(pen, -11, -11, 23, 23, 205, 285); g.DrawLines(pen, new[] { new PointF(-13,-3), new PointF(-12,-12), new PointF(-4,-9) }); g.DrawLine(pen,0,0,0,-7); g.DrawLine(pen,0,0,6,4); break;
            case OrbitGlyph.Auto:
                g.DrawArc(pen, -12, -12, 24, 24, 35, 285); g.DrawLines(pen, new[] { new PointF(8,-12), new PointF(13,-9), new PointF(9,-4) }); break;
            case OrbitGlyph.Pause: g.DrawLine(pen,-5,-9,-5,9); g.DrawLine(pen,5,-9,5,9); break;
            case OrbitGlyph.Screen:
                RoundRect(g, pen, new RectangleF(-13,-10,26,19),3); g.DrawLine(pen,0,9,0,13); g.DrawLine(pen,-6,13,6,13); break;
            case OrbitGlyph.Check: g.DrawLines(pen, new[] { new PointF(-11,0), new PointF(-3,8), new PointF(12,-9) }); break;
            case OrbitGlyph.Forward:
                g.ScaleTransform(-1, 1);
                goto case OrbitGlyph.Back;
            case OrbitGlyph.Back: g.DrawLines(pen, new[] { new PointF(5,-11), new PointF(-5,0), new PointF(5,11) }); g.DrawLine(pen,-5,0,13,0); break;
            case OrbitGlyph.Pin: g.DrawEllipse(pen,-8,-12,16,16); g.DrawLine(pen,0,4,0,14); g.DrawLine(pen,-5,1,5,1); break;
            case OrbitGlyph.More: foreach (int x in new[] { -8,0,8 }) g.FillEllipse(fill,x-1.7f,-1.7f,3.4f,3.4f); break;
            case OrbitGlyph.Power: g.DrawArc(pen,-11,-10,22,22,132,276); g.DrawLine(pen,0,-15,0,-2); break;
            case OrbitGlyph.Play: g.DrawPolygon(pen,new[] { new PointF(-7,-11), new PointF(10,0), new PointF(-7,11) }); break;
            case OrbitGlyph.Eye: g.DrawBezier(pen,-14,0,-6,-10,6,-10,14,0); g.DrawBezier(pen,14,0,6,10,-6,10,-14,0); g.DrawEllipse(pen,-3,-3,6,6); break;
            case OrbitGlyph.Keyboard:
                RoundRect(g, pen, new RectangleF(-14,-9,28,18),3); foreach(int x in new[] {-8,-2,4,10}) g.FillEllipse(fill,x-1,-4,2,2); g.DrawLine(pen,-7,4,7,4); break;
            case OrbitGlyph.Home:
                g.DrawLines(pen,new[] {new PointF(-13,0),new PointF(0,-12),new PointF(13,0)}); g.DrawLines(pen,new[] {new PointF(-9,-3),new PointF(-9,11),new PointF(9,11),new PointF(9,-3)}); g.DrawLine(pen,-3,11,-3,3); g.DrawLine(pen,3,11,3,3); break;
            case OrbitGlyph.Gear:
                g.DrawEllipse(pen,-7,-7,14,14); g.DrawEllipse(pen,-2,-2,4,4);
                for(int i=0;i<8;i++){float a=i*45*MathF.PI/180;g.DrawLine(pen,MathF.Cos(a)*8,MathF.Sin(a)*8,MathF.Cos(a)*13,MathF.Sin(a)*13);} break;
            case OrbitGlyph.Sun:
                g.DrawEllipse(pen,-6,-6,12,12); for(int i=0;i<8;i++){float a=i*45*MathF.PI/180;g.DrawLine(pen,MathF.Cos(a)*9,MathF.Sin(a)*9,MathF.Cos(a)*14,MathF.Sin(a)*14);} break;
            case OrbitGlyph.Manual:
                RoundRect(g,pen,new RectangleF(-11,-12,22,24),4); g.DrawLine(pen,-6,-6,6,-6); g.DrawLine(pen,-6,0,6,0); g.DrawLine(pen,-6,6,3,6); break;
            case OrbitGlyph.Refresh:
                g.DrawArc(pen,-11,-11,22,22,195,255); g.DrawLines(pen,new[] {new PointF(9,-11),new PointF(12,-4),new PointF(4,-5)}); break;
            case OrbitGlyph.Info:
                g.DrawEllipse(pen,-12,-12,24,24); g.DrawLine(pen,0,-1,0,7); Dot(g,new PointF(0,-6),1,color); break;
            case OrbitGlyph.Plus:
                g.DrawLine(pen, -10, 0, 10, 0);
                g.DrawLine(pen, 0, -10, 0, 10);
                break;
            case OrbitGlyph.Wifi:
                g.DrawArc(pen, -13, -7, 26, 26, 215, 110);
                g.DrawArc(pen, -8, -2, 16, 16, 215, 110);
                g.DrawArc(pen, -3, 3, 6, 6, 215, 110);
                Dot(g, new PointF(0, 9), 1.4f, color);
                break;
        }
        g.Restore(state);
    }
}
