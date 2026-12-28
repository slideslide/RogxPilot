using System.Drawing.Drawing2D;
using System.Text.Json.Nodes;

namespace RogxPowerDaemon;

internal sealed class HistoryGraph : Control
{
    private List<PowerPoint> _samples = new();
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal bool SupplyView { get; init; }
    private (bool External, float? Percent, double? Limit, double? Charge) _supply;
    private int _cursor = -1;
    private Rectangle _plot;
    private double _seconds;
    private double _ceiling = 20;
    private static readonly Color Trace = Color.FromArgb(192, 219, 252);

    internal HistoryGraph()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        BackColor = Style.Card;
        ForeColor = Style.Dim;
        AccessibleName = "整机放电趋势，按左右键查看采样点";
        AccessibleRole = AccessibleRole.Chart;
        Font = new Font("Segoe UI", 9);
        TabStop = true;
    }

    internal void SetHistory(JsonNode? history)
    {
        var next = (SupplyView && Readings.External, Readings.Battery, Readings.Value("Diagnostics.ChargeLimit"), Readings.ChargingWatts);
        var points = next.Item1 ? new List<PowerPoint>() : Readings.History(history);
        if (_supply == next && _samples.SequenceEqual(points)) return;
        _supply = next;
        TabStop = !next.Item1 && points.Count > 0;
        AccessibleName = next.Item1 ? "电量与充电上限" : "整机放电趋势，按左右键查看采样点";
        DateTimeOffset? selected = _cursor >= 0 ? _samples[_cursor].Time : null;
        _samples = points;
        _cursor = _samples.FindIndex(point => point.Time == selected);
        _seconds = _samples.Count < 2 ? 0 : (_samples[^1].Time - _samples[0].Time).TotalSeconds;
        double max = _samples.Count == 0 ? 0 : _samples.Max(point => point.Watts ?? 0);
        _ceiling = Math.Max(20, 20 * Math.Ceiling(max / 20));
        AccessibleDescription = Description();
        Invalidate();
    }

    private string Description()
    {
        if (_supply.External) return Readings.Readout;
        if (_cursor < 0) return "整机放电";
        var sample = _samples[_cursor];
        string reading = sample.Watts is double watts ? $"{watts:0.0} W" : "无放电读数";
        return $"{sample.Time.ToLocalTime():HH:mm:ss}   {reading}   {sample.Action}".TrimEnd();
    }
    private float X(PowerPoint sample) => _seconds <= 0 ? _plot.Right :
        _plot.Left + (float)((sample.Time - _samples[0].Time).TotalSeconds / _seconds) * _plot.Width;
    private void MoveTo(int cursor)
    {
        if (_cursor == cursor) return;
        _cursor = cursor;
        AccessibleDescription = Description();
        Invalidate();
    }
    protected override bool IsInputKey(Keys keyData) => keyData is Keys.Left or Keys.Right || base.IsInputKey(keyData);
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (_samples.Count > 0 && e.KeyCode is Keys.Left or Keys.Right)
        {
            int next = _cursor < 0 ? _samples.Count - 1 : _cursor + (e.KeyCode == Keys.Left ? -1 : 1);
            MoveTo(Math.Clamp(next, 0, _samples.Count - 1));
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_samples.Count > 0) MoveTo(Enumerable.Range(0, _samples.Count).MinBy(index => Math.Abs(X(_samples[index]) - e.X)));
        base.OnMouseMove(e);
    }
    protected override void OnMouseLeave(EventArgs e) { MoveTo(-1); base.OnMouseLeave(e); }
    protected override void OnLeave(EventArgs e) { MoveTo(-1); base.OnLeave(e); }
    protected override void OnEnter(EventArgs e) { MoveTo(_samples.Count - 1); base.OnEnter(e); }
    private void DrawCharge(Graphics g, float percent, int space)
    {
        float cy = Height / 2f;
        float scale = DeviceDpi / 96f * UiScale.PreviewFactor;
        var label = _supply.Charge > 0 ? "电池充电中" : _supply.Limit is >= 50 and <= 100 && percent >= _supply.Limit ? "已达到上限" : "电池电量";
        TextRenderer.DrawText(g, label, Font, new Point(0, (int)cy - space * 2), ForeColor);
        float current = _plot.Left + _plot.Width * percent / 100;
        using var stroke = new Pen(Eclipse.Line, Math.Max(1, 1.6f * scale));
        g.DrawLine(stroke, _plot.Left, cy, _plot.Right, cy);
        stroke.Color = Trace;
        g.DrawLine(stroke, _plot.Left, cy, current, cy);
        OrbitArt.Dot(g, new PointF(current, cy), 6 * scale, Color.FromArgb(42, Trace));
        OrbitArt.Dot(g, new PointF(current, cy), 3 * scale, Trace);
        if (_supply.Limit is double cap && cap is >= 50 and <= 100)
        {
            float x = _plot.Left + (float)(_plot.Width * cap / 100);
            g.DrawLine(stroke, x, cy - scale * 10, x, cy + scale * 10);
            string text = $"上限 {cap:0}%";
            int width = TextRenderer.MeasureText(text, Font).Width;
            TextRenderer.DrawText(g, text, Font, new Point(Math.Clamp((int)x - width / 2, 0, Math.Max(0, Width - width)), (int)cy + space), ForeColor);
        }
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int U(int dip) => UiScale.Units(this, dip);
        int space = Math.Max(Font.Height, U(17));
        _plot = Rectangle.FromLTRB(U(4), space + U(7), Math.Max(1, Width - U(6)), Math.Max(space + U(8), Height - space - U(8)));
        if (_supply.External && _supply.Percent is float percent)
        {
            DrawCharge(g, percent, space);
            return;
        }
        if (_samples.All(point => point.Watts == null))
        {
            string empty = Readings.External ? "离电后开始记录放电趋势" : "等待整机放电采样";
            TextRenderer.DrawText(g, empty, Font, ClientRectangle, Style.Dim, TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
            return;
        }
        void Caption(string text, int top, bool right = false)
        {
            var rect = new Rectangle(0, top, Width, space);
            TextRenderer.DrawText(g, text, Font, rect, Style.Dim, TextFormatFlags.VerticalCenter | (right ? TextFormatFlags.Right : TextFormatFlags.Left));
        }
        Caption(Description(), 0);
        Caption($"{_ceiling:0} W", 0, true);
        Caption(_samples[0].Time.ToLocalTime().ToString("HH:mm:ss"), Height - space);
        if (_samples.Count > 1) Caption(_samples[^1].Time.ToLocalTime().ToString("HH:mm:ss"), Height - space, true);
        using var baseline = new Pen(Eclipse.Line, 1);
        for (int i = 0; i <= 2; i++)
        {
            int y = _plot.Top + i * _plot.Height / 2;
            g.DrawLine(baseline, _plot.Left, y, _plot.Right, y);
        }
        using var stroke = new Pen(Trace, Math.Max(1.4f, U(2) * .8f)) { LineJoin = LineJoin.Round };
        using var fill = new LinearGradientBrush(_plot, Color.FromArgb(53, Trace), Color.FromArgb(1, Trace), 90f);
        var segment = new List<PointF>();
        void FinishSegment()
        {
            if (segment.Count > 1)
            {
                using var path = new GraphicsPath();
                path.AddLines(segment.ToArray());
                g.DrawPath(stroke, path);
                path.AddLine(segment[^1].X, _plot.Bottom, segment[0].X, _plot.Bottom);
                path.CloseFigure();
                g.FillPath(fill, path);
            }
            if (segment.Count > 0) OrbitArt.Dot(g, segment[^1], U(3), Trace);
            segment.Clear();
        }
        for (int i = 0; i < _samples.Count; i++)
        {
            var point = _samples[i];
            if (point.Watts == null || (i > 0 && (point.Time - _samples[i - 1].Time).TotalSeconds > 25)) FinishSegment();
            if (point.Watts is double watts) segment.Add(new PointF(X(point), _plot.Bottom - (float)(watts / _ceiling * _plot.Height)));
        }
        FinishSegment();
        if (_cursor >= 0)
        {
            var selected = _samples[_cursor];
            float x = X(selected);
            using var guide = new Pen(Style.Dim, 1) { DashStyle = DashStyle.Dash };
            g.DrawLine(guide, x, _plot.Top, x, _plot.Bottom);
            if (selected.Watts is double value)
                OrbitArt.Dot(g, new PointF(x, _plot.Bottom - (float)(value / _ceiling * _plot.Height)), U(4), Color.White);
        }
    }
}
