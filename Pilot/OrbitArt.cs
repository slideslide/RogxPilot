using System.Drawing.Drawing2D;

namespace RogxPowerDaemon;

internal enum OrbitGlyph
{
    Leaf, Waves, Bolt, Sliders, Timer, Close, Moon, Battery, Grid, Graph, Apps, Cpu,
    History, Auto, Pause, Screen, Check, Back, Pin, More, Power, Play, Clock, Eye,
    Reset, Keyboard, Home, Gear, Chart, Sun, Manual, Cancel, Refresh, Info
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

    internal static void Disc(Graphics g, RectangleF bounds, float? battery, float? watts, bool silk = false)
    {
        if (bounds.Width <= 1 || bounds.Height <= 1) return;
        var state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float side = Math.Min(bounds.Width, bounds.Height);
        float stroke = Math.Max(.65f, side / 300f);
        float artLevel = silk ? .38f : .35f;
        var accent = battery is <= 20
            ? Color.FromArgb(220, 194, 163)
            : silk ? Color.FromArgb(219, 222, 210) : Color.FromArgb(199, 218, 244);
        float cx = bounds.Left + bounds.Width / 2, cy = bounds.Top + bounds.Height / 2;
        float outer = side * .492f, radius = side * .382f;
        using (var track = new Pen(Color.FromArgb((int)(48 * artLevel), accent), stroke))
        {
            g.DrawEllipse(track, cx - outer, cy - outer, outer * 2, outer * 2);
            g.DrawEllipse(track, cx - radius, cy - radius, radius * 2, radius * 2);
        }

        const int ticks = 96;
        int lit = battery.HasValue ? (int)Math.Round(ticks * Math.Clamp(battery.Value, 0, 100) / 100f) : 0;
        for (int i = 0; i < ticks; i++)
        {
            float angle = (i / (float)ticks * 360f - 90) * MathF.PI / 180;
            float major = i % 8 == 0 ? 5.5f : i % 4 == 0 ? 3.8f : 2f;
            float opacity = (battery.HasValue ? (i < lit ? (i % 8 == 0 ? .87f : .57f) : .17f) : .32f) * artLevel;
            using var pen = new Pen(Color.FromArgb((int)(accent.A * opacity), accent), i % 8 == 0 ? stroke * 1.16f : stroke * .78f);
            float x1 = cx + MathF.Cos(angle) * (outer - major), y1 = cy + MathF.Sin(angle) * (outer - major);
            float x2 = cx + MathF.Cos(angle) * (outer - 1), y2 = cy + MathF.Sin(angle) * (outer - 1);
            g.DrawLine(pen, x1, y1, x2, y2);
        }

        var globe = new RectangleF(cx - radius, cy - radius, radius * 2, radius * 2);
        using (var path = new GraphicsPath())
        {
            path.AddEllipse(globe);
            var previous = g.Clip;
            g.SetClip(path);
            using (var baseBrush = new SolidBrush(Color.FromArgb(5, 7, 11))) g.FillEllipse(baseBrush, globe);
            float power = Math.Clamp((watts ?? 8) / 42f, 0, 1);
            var glowRect = new RectangleF(cx - radius * .24f, cy - radius * .91f, radius * 1.72f, radius * 1.72f);
            using (var glow = new PathGradientBrush(path) { CenterPoint = new PointF(cx + radius * .34f, cy - radius * .30f) })
            {
                glow.CenterColor = Color.FromArgb((int)((44 + power * 40) * artLevel), accent);
                glow.SurroundColors = new[] { Color.FromArgb(0, 0, 0, 0) };
                using var cap = new SolidBrush(Color.FromArgb((int)((48 + power * 32) * artLevel), accent));
                g.FillEllipse(cap, glowRect);
                g.FillEllipse(glow, globe);
            }
            using (var shade = new LinearGradientBrush(globe, Color.FromArgb((int)(20 * artLevel), 224, 235, 249), Color.FromArgb(0, 20, 28, 45), 20f))
                g.FillEllipse(shade, globe);
            g.Clip = previous;
        }

        using (var edge = new Pen(Color.FromArgb((int)(76 * artLevel), accent), stroke * .8f)) g.DrawEllipse(edge, globe);
        float markerAngle = (-90 + 360 * lit / ticks) * MathF.PI / 180;
        float mx = cx + MathF.Cos(markerAngle) * outer, my = cy + MathF.Sin(markerAngle) * outer;
        using (var halo = new SolidBrush(Color.FromArgb((int)(28 * artLevel), accent))) g.FillEllipse(halo, mx - side * .021f, my - side * .021f, side * .042f, side * .042f);
        using (var dot = new SolidBrush(Color.FromArgb((int)(accent.A * artLevel), accent))) g.FillEllipse(dot, mx - side * .007f, my - side * .007f, side * .014f, side * .014f);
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
                g.DrawBezier(pen, -14, -7, -6, -20, 5, 7, 14, -6); g.DrawBezier(pen, -14, 3, -6, -10, 5, 17, 14, 4); g.DrawBezier(pen, -11, 12, -4, 2, 5, 21, 12, 11); break;
            case OrbitGlyph.Bolt: g.DrawPolygon(pen, new[] { new PointF(3,-15), new PointF(-10,2), new PointF(-1,2), new PointF(-3,15), new PointF(11,-4), new PointF(2,-4) }); break;
            case OrbitGlyph.Sliders:
                foreach (float x in new[] { -10f, 0f, 10f }) g.DrawLine(pen, x, -12, x, 12);
                g.FillEllipse(fill, -13, -5, 6, 6); g.FillEllipse(fill, -3, 5, 6, 6); g.FillEllipse(fill, 7, -8, 6, 6); break;
            case OrbitGlyph.Timer: case OrbitGlyph.Clock:
                g.DrawEllipse(pen, -12, -12, 24, 24); g.DrawLine(pen, 0, 0, 0, -7); g.DrawLine(pen, 0, 0, 7, 3);
                if (glyph == OrbitGlyph.Timer) { g.DrawLine(pen, -4, -16, 4, -16); g.DrawLine(pen, 0, -16, 0, -12); } break;
            case OrbitGlyph.Close: case OrbitGlyph.Cancel: g.DrawLine(pen, -8, -8, 8, 8); g.DrawLine(pen, 8, -8, -8, 8); break;
            case OrbitGlyph.Moon: g.DrawArc(pen, -11, -13, 24, 26, -72, 280); g.DrawArc(pen, -5, -10, 16, 20, 108, 144); break;
            case OrbitGlyph.Battery:
                RoundRect(g, pen, new RectangleF(-12, -8, 22, 16), 2); g.DrawRectangle(pen, 10, -4, 3, 8); g.DrawLine(pen, -8, 0, 5, 0); break;
            case OrbitGlyph.Grid: case OrbitGlyph.Apps:
                foreach (int x in new[] { -10, 2 }) foreach (int y in new[] { -10, 2 }) RoundRect(g, pen, new RectangleF(x, y, 8, 8), 2); break;
            case OrbitGlyph.Graph: case OrbitGlyph.Chart:
                g.DrawLine(pen, -12, 12, -12, -11); g.DrawLine(pen, -12, 12, 13, 12); g.DrawLines(pen, new[] { new PointF(-8,7), new PointF(-2,1), new PointF(3,4), new PointF(11,-7) }); break;
            case OrbitGlyph.Cpu:
                RoundRect(g, pen, new RectangleF(-9,-9,18,18),3); g.DrawRectangle(pen, -4,-4,8,8);
                foreach (int i in new[] { -5, 1, 7 }) { g.DrawLine(pen, i,-14,i,-9); g.DrawLine(pen,i,9,i,14); g.DrawLine(pen,-14,i,-9,i); g.DrawLine(pen,9,i,14,i); } break;
            case OrbitGlyph.History: case OrbitGlyph.Reset:
                g.DrawArc(pen, -11, -11, 23, 23, 205, 285); g.DrawLines(pen, new[] { new PointF(-13,-3), new PointF(-12,-12), new PointF(-4,-9) }); g.DrawLine(pen,0,0,0,-7); g.DrawLine(pen,0,0,6,4); break;
            case OrbitGlyph.Auto:
                g.DrawArc(pen, -12, -12, 24, 24, 35, 285); g.DrawLines(pen, new[] { new PointF(8,-12), new PointF(13,-9), new PointF(9,-4) }); break;
            case OrbitGlyph.Pause: g.DrawLine(pen,-5,-9,-5,9); g.DrawLine(pen,5,-9,5,9); break;
            case OrbitGlyph.Screen:
                RoundRect(g, pen, new RectangleF(-13,-10,26,19),3); g.DrawLine(pen,0,9,0,13); g.DrawLine(pen,-6,13,6,13); break;
            case OrbitGlyph.Check: g.DrawLines(pen, new[] { new PointF(-11,0), new PointF(-3,8), new PointF(12,-9) }); break;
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
        }
        g.Restore(state);
    }
}
